using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.Extensions.CSharp;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Hosting;

/// <summary>The generated Poly.Runtime tracing helper: stable source name, listener-gated starts, safe tags.</summary>
public sealed class GeneratedTracingHelperTests {
    private static string HelperSection(string runtime) {
        var classAt = runtime.IndexOf("public static class PolyRuntimeTracing", StringComparison.Ordinal);
        if (classAt < 0)
            return "";
        var start = runtime.LastIndexOf('\n', classAt) + 1;
        while (start > 0) {
            var previousEnd = start - 1;
            var previousStart = runtime.LastIndexOf('\n', Math.Max(previousEnd - 1, 0)) + 1;
            if (!runtime[previousStart..previousEnd].TrimStart().StartsWith("///", StringComparison.Ordinal))
                break;
            start = previousStart;
        }
        return runtime[start..];
    }

    [Test]
    public async Task RuntimeSource_EmitsPolyRuntimeTracingOnBothCacheVariants() {
        foreach (var runtime in new[] { CSharpEmit.RuntimeSource(true), CSharpEmit.RuntimeSource(false) }) {
            var helper = HelperSection(runtime);
            await Assert.That(helper).Contains("public static class PolyRuntimeTracing");
            await Assert.That(helper).Contains("""public const string SourceName = "Poly.Generated";""");
            await Assert.That(helper.Split("System.Diagnostics.ActivitySource", StringSplitOptions.None).Length - 1)
                .IsEqualTo(1);
            await Assert.That(helper).Contains("public static System.Diagnostics.ActivitySource Source { get; } = new(SourceName);");
            await Assert.That(helper).Contains("""AddSource("Poly.Generated")""");
        }
    }

    [Test]
    public async Task Helper_FastPathChecksListenersAndTraceMethodsExist() {
        var helper = HelperSection(CSharpEmit.RuntimeSource());
        await Assert.That(helper).Contains("public readonly struct Scope");
        await Assert.That(helper).Contains("public static bool IsEnabled() => Source.HasListeners();");
        foreach (var method in new[] {
            "TraceActionAsync<T>", "TraceCommitAsync<T>", "TraceCrossDomainCallAsync<T>", "TraceSubscriptionAsync<T>",
        }) {
            await Assert.That(helper).Contains(method);
        }
        foreach (var method in new[] { "StartCommit", "StartOutboxDrain" }) {
            var signature = $"public static Scope {method}(";
            var start = helper.IndexOf(signature, StringComparison.Ordinal);
            await Assert.That(start).IsGreaterThan(-1);
            var end = helper.IndexOf(';', start);
            await Assert.That(end).IsGreaterThan(start);
            var body = helper[start..end];
            await Assert.That(body).Contains("Source.HasListeners()");
            await Assert.That(body).Contains("default");
        }
        await Assert.That(helper).Contains("using var activity = Begin(");
        await Assert.That(helper).Contains("activity.Complete(await body().ConfigureAwait(false))");
        await Assert.That(helper).Contains("activity.Dispose();");
        await Assert.That(helper).DoesNotContain("__activity");
    }

    [Test]
    public async Task RuntimeSource_HasNoPackageDependencyOrUnsafeTags() {
        var runtime = CSharpEmit.RuntimeSource();
        var helper = HelperSection(runtime);
        await Assert.That(runtime).DoesNotContain("PackageReference");
        await Assert.That(helper).DoesNotContain("using OpenTelemetry");
        await Assert.That(helper).DoesNotContain("OpenTelemetry.");
        await Assert.That(helper).DoesNotContain("exception.message");
        await Assert.That(helper).DoesNotContain(".SetTag(\"id\"");
        await Assert.That(helper).DoesNotContain("SetTag(\"exception");
    }

    private static Func<Task<T>> ConstantBody<T>(Task<T> task) => () => task;

    private static Task<T> TaskOf<T>(T value) => Task.FromResult(value);

    private static Task<T> FaultedTask<T>(Exception exception) => Task.FromException<T>(exception);

    [Test]
    [NotInParallel]
    public async Task CompiledRuntime_TracesSpansAndFailuresWithoutUserText() {
        var tree = CSharpSyntaxTree.ParseText(CSharpEmit.RuntimeSource(false));
        var compilation = CSharpCompilation.Create(
            "GeneratedTracingRuntime",
            [tree],
            RoslynReferences.Host,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var pe = new MemoryStream();
        TestTimingCounters.RecordRoslynEmit();
        var emit = compilation.Emit(pe);
        await Assert.That(emit.Success).IsTrue().Because(string.Join("\n",
            emit.Diagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)));

        pe.Position = 0;
        var assembly = new AssemblyLoadContext("GeneratedTracingRuntime", isCollectible: true).LoadFromStream(pe);
        try {
            var tracing = assembly.GetType("Poly.Runtime.PolyRuntimeTracing")!;
            await Assert.That(tracing.GetField("SourceName")!.GetRawConstantValue()).IsEqualTo("Poly.Generated");
            var isEnabled = tracing.GetMethod("IsEnabled", BindingFlags.Public | BindingFlags.Static)!;

            var resultType = assembly.GetType("Poly.Runtime.DomainResult")!;
            var failureType = assembly.GetType("Poly.Runtime.DomainFailure")!;
            var genericResultType = assembly.GetType("Poly.Runtime.DomainResult`1")!.MakeGenericType(typeof(string));
            var traceAction = tracing.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(method => method.Name == "TraceActionAsync" && method.IsGenericMethodDefinition);
            var constantBody = typeof(GeneratedTracingHelperTests).GetMethod(
                nameof(ConstantBody), BindingFlags.NonPublic | BindingFlags.Static)!;
            var taskOf = typeof(GeneratedTracingHelperTests).GetMethod(
                nameof(TaskOf), BindingFlags.NonPublic | BindingFlags.Static)!;
            var faultedTask = typeof(GeneratedTracingHelperTests).GetMethod(
                nameof(FaultedTask), BindingFlags.NonPublic | BindingFlags.Static)!;

            object MakeBody(object task, Type type) => constantBody.MakeGenericMethod(type).Invoke(null, [task])!;
            Task<object?> Invoke(string domain, string entity, string action, Type type, object task, CancellationToken ct = default) {
                var body = MakeBody(task, type);
                var call = traceAction.MakeGenericMethod(type).Invoke(null, [domain, entity, action, ct, body])!;
                return AwaitResult((Task)call);
            }
            object MakeTask(Type type, object? value) =>
                taskOf.MakeGenericMethod(type).Invoke(null, [value])!;
            object MakeFaulted(Type type, Exception exception) =>
                faultedTask.MakeGenericMethod(type).Invoke(null, [exception])!;

            var success = resultType.GetMethod("Success", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null);
            var failure = failureType.GetMethod("Constraint", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, ["secret user text", null, null, null]);
            var failureResult = resultType.GetMethod("Failure", BindingFlags.Public | BindingFlags.Static,
                [failureType])!.Invoke(null, [failure]);

            await Assert.That((bool)isEnabled.Invoke(null, null)!).IsFalse();
            var inactiveResult = await Invoke("Shop", "Order", "Place", resultType, MakeTask(resultType, success));
            await Assert.That(inactiveResult).IsSameReferenceAs(success);

            var stopped = new List<Activity>();
            using var listener = new ActivityListener {
                ShouldListenTo = static source => source.Name == "Poly.Generated",
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity => stopped.Add(activity),
            };
            ActivitySource.AddActivityListener(listener);
            await Assert.That((bool)isEnabled.Invoke(null, null)!).IsTrue();

            var tracedResult = await Invoke("Shop", "Order", "Place", resultType, MakeTask(resultType, success));
            await Assert.That(tracedResult).IsSameReferenceAs(success);
            var successSpan = stopped[^1];
            await Assert.That(successSpan.DisplayName).IsEqualTo("Order.Place");
            await Assert.That(successSpan.GetTagItem("domain")).IsEqualTo("Shop");
            await Assert.That(successSpan.GetTagItem("entity")).IsEqualTo("Order");
            await Assert.That(successSpan.GetTagItem("action")).IsEqualTo("Place");
            await Assert.That(successSpan.GetTagItem("outcome")).IsEqualTo("success");
            await Assert.That(successSpan.Status).IsNotEqualTo(ActivityStatusCode.Error);
            await Assert.That(successSpan.IsStopped).IsTrue();

            var failedResult = await Invoke("Shop", "Order", "Place", resultType, MakeTask(resultType, failureResult));
            await Assert.That(failedResult).IsSameReferenceAs(failureResult);
            await Assert.That(stopped[^1].GetTagItem("outcome")).IsEqualTo("Constraint");
            await Assert.That(stopped[^1].Status).IsEqualTo(ActivityStatusCode.Error);
            await Assert.That(stopped[^1].StatusDescription).IsEqualTo("Constraint");

            var genericSuccess = genericResultType.GetMethod("Success", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, ["value"]);
            var genericResult = await Invoke("Shop", "Order", "Read", genericResultType,
                MakeTask(genericResultType, genericSuccess));
            await Assert.That(genericResult).IsSameReferenceAs(genericSuccess);
            await Assert.That(stopped[^1].GetTagItem("outcome")).IsEqualTo("success");

            var thrown = false;
            try {
                await Invoke("Shop", "Order", "Throw", resultType,
                    MakeFaulted(resultType, new InvalidOperationException("secret user text")));
            }
            catch (InvalidOperationException) {
                thrown = true;
            }
            await Assert.That(thrown).IsTrue();
            await Assert.That(stopped[^1].GetTagItem("outcome")).IsEqualTo("exception");
            await Assert.That(stopped[^1].Status).IsEqualTo(ActivityStatusCode.Error);
            await Assert.That(stopped[^1].StatusDescription).IsEqualTo("exception");
            await Assert.That(stopped[^1].Events.Any()).IsFalse();

            var canceledToken = new CancellationToken(canceled: true);
            var canceled = false;
            try {
                await Invoke("Shop", "Order", "Cancel", resultType,
                    MakeFaulted(resultType, new OperationCanceledException(canceledToken)), canceledToken);
            }
            catch (OperationCanceledException) {
                canceled = true;
            }
            await Assert.That(canceled).IsTrue();
            await Assert.That(stopped[^1].GetTagItem("outcome")).IsEqualTo("canceled");
            await Assert.That(stopped[^1].Status).IsNotEqualTo(ActivityStatusCode.Error);
            await Assert.That(stopped[^1].StatusDescription).IsNull();

            foreach (var activity in stopped) {
                foreach (var tag in activity.TagObjects)
                    await Assert.That(tag.Value?.ToString()?.Contains("secret user text", StringComparison.Ordinal) ?? false).IsFalse();
                await Assert.That(activity.StatusDescription?.Contains("secret user text", StringComparison.Ordinal) ?? false).IsFalse();
            }
        }
        finally {
            RoslynReferences.Unload(assembly);
        }
    }

    private static async Task<object?> AwaitResult(Task task) {
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task);
    }
}