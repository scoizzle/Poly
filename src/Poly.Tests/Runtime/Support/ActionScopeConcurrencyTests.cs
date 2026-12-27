using System.Reflection;
using System.Runtime.Loader;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.Tests.TestHelpers;

namespace Poly.Tests.Runtime.Support;

/// <summary>Wave 7A H2: ActionScope no longer holds a process-wide lock; independent flows run concurrently.</summary>
[NotInParallel]
public sealed class ActionScopeConcurrencyTests {
    private const string BlockingScoped = """
        using System;
        using System.Threading;

        namespace Poly.Runtime;

        public sealed class BlockingScoped : IActionScoped
        {
            public readonly ManualResetEventSlim Entered = new ManualResetEventSlim(false);
            public readonly ManualResetEventSlim Release = new ManualResetEventSlim(false);
            public int Snapshots;

            public object __Snapshot()
            {
                this.Snapshots++;
                this.Entered.Set();
                if (!this.Release.IsSet)
                    this.Release.Wait(TimeSpan.FromSeconds(10));
                return new object();
            }

            public void __Restore(object state)
            {
            }
        }
        """;

    private static Assembly CompileBlockingSupport() {
        var references = RoslynReferences.PlatformAndTestOutput;
        var compilation = CSharpCompilation.Create(
            "Wave7ActionScopeSupport",
            [
                CSharpSyntaxTree.ParseText(SupportSides.SupportUnitText(), new CSharpParseOptions(LanguageVersion.Latest)),
                CSharpSyntaxTree.ParseText(BlockingScoped, new CSharpParseOptions(LanguageVersion.Latest)),
            ],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                .WithGeneralDiagnosticOption(ReportDiagnostic.Error)
                .WithNullableContextOptions(NullableContextOptions.Enable));
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        if (!emit.Success) {
            throw new InvalidOperationException("Support did not compile:\n" + string.Join("\n",
                emit.Diagnostics.Where(diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)));
        }
        stream.Position = 0;
        return new AssemblyLoadContext("Wave7ActionScopeSupport", isCollectible: true).LoadFromStream(stream);
    }

    private static object? Call(Type actionScope, string name, params object?[] arguments) {
        try {
            return actionScope.GetMethod(name, BindingFlags.Public | BindingFlags.Static)!.Invoke(null, arguments);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is { } inner) {
            throw inner;
        }
    }

    private static object NewScoped(Assembly assembly) =>
        Activator.CreateInstance(assembly.GetType("Poly.Runtime.BlockingScoped")!)!;

    private static ManualResetEventSlim Event(object scoped, string name) =>
        (ManualResetEventSlim)scoped.GetType().GetField(name)!.GetValue(scoped)!;

    private static int Snapshots(object scoped) =>
        (int)scoped.GetType().GetField("Snapshots")!.GetValue(scoped)!;

    [Test]
    public async Task IndependentFlows_TouchAndCommitConcurrently_WithoutGlobalSerialization() {
        var assembly = CompileBlockingSupport();
        var actionScope = assembly.GetType("Poly.Runtime.ActionScope")!;
        var blocking = NewScoped(assembly);
        var unblocked = NewScoped(assembly);
        Event(unblocked, "Release").Set();

        var first = Task.Run(() => {
            var token = Call(actionScope, "Begin");
            Call(actionScope, "Touch", blocking);
            Call(actionScope, "Commit", token);
        });
        var entered = await Task.Run(() => Event(blocking, "Entered").Wait(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
        await Assert.That(entered).IsTrue();
        try {
            var second = Task.Run(() => {
                var token = Call(actionScope, "Begin");
                Call(actionScope, "Touch", unblocked);
                Call(actionScope, "Commit", token);
            });
            await second.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await Assert.That(first.IsCompleted).IsFalse()
                .Because("the second independent scope must finish while the first is still inside its snapshot");
        }
        finally {
            Event(blocking, "Release").Set();
        }
        await first.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        await Assert.That(Snapshots(blocking)).IsEqualTo(1);
        await Assert.That(Snapshots(unblocked)).IsEqualTo(1);

        const int workers = 8;
        const int iterations = 50;
        var proxies = Enumerable.Range(0, workers).Select(_ => NewScoped(assembly)).ToArray();
        foreach (var proxy in proxies)
            Event(proxy, "Release").Set();
        await Task.WhenAll(proxies.Select(proxy => Task.Run(() => {
            for (var i = 0; i < iterations; i++) {
                var token = Call(actionScope, "Begin");
                Call(actionScope, "Touch", proxy);
                Call(actionScope, "Create", proxy, "Item");
                Call(actionScope, "Commit", token);
                var rolledBack = Call(actionScope, "Begin");
                Call(actionScope, "Touch", proxy);
                Call(actionScope, "Rollback", rolledBack);
            }
        }))).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        foreach (var proxy in proxies)
            await Assert.That(Snapshots(proxy)).IsEqualTo(iterations * 2);
    }
}
