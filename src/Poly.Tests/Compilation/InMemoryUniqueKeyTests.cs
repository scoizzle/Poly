using System.Reflection;
using System.Runtime.Loader;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.Extensions.CSharp;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>The emitted in-memory unique-key helper must distinguish component boundaries.</summary>
public sealed class InMemoryUniqueKeyTests {
    [Test]
    public async Task EmittedInMemoryUniqueKey_DoesNotCollideAcrossPipeCharacters() {
        var tree = CSharpSyntaxTree.ParseText(CSharpEmit.RuntimeSource(false));
        var compilation = CSharpCompilation.Create(
            "InMemoryUniqueKeyRuntime",
            [tree],
            RoslynReferences.Host,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var pe = new MemoryStream();
        TestTimingCounters.RecordRoslynEmit();
        var emit = compilation.Emit(pe);
        await Assert.That(emit.Success).IsTrue().Because(string.Join("\n",
            emit.Diagnostics.Where(static d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)));

        pe.Position = 0;
        var assembly = new AssemblyLoadContext("InMemoryUniqueKeyRuntime", isCollectible: true).LoadFromStream(pe);
        try {
            var storage = assembly.GetType("Poly.Runtime.PolyRuntimeStorage")!;
            var method = storage.GetMethod("InMemoryUniqueKey", BindingFlags.NonPublic | BindingFlags.Static);
            await Assert.That(method).IsNotNull();
            string Key(params string?[] parts) => (string)method!.Invoke(null, [parts])!;

            var left = Key("Item", "2", "Left", "Right", "a|b", "c");
            var right = Key("Item", "2", "Left", "Right", "a", "b|c");

            await Assert.That(left).IsNotEqualTo(right);
            await Assert.That(Key("a", "bc")).IsNotEqualTo(Key("ab", "c"));
            await Assert.That(Key("a", "bc")).IsEqualTo(Key("a", "bc"));
        }
        finally {
            RoslynReferences.Unload(assembly);
        }
    }
}