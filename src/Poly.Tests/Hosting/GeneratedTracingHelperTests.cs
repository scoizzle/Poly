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
    public async Task Helper_StartMethodsCheckListenersBeforeAllocating() {
        var helper = HelperSection(CSharpEmit.RuntimeSource());
        var starts = new[] { "StartAction", "StartCommit", "StartCrossDomainCall", "StartSubscription", "StartOutboxDrain" };
        await Assert.That(helper).Contains("public readonly struct Scope");
        foreach (var method in starts) {
            var signature = $"public static Scope {method}(";
            var start = helper.IndexOf(signature, StringComparison.Ordinal);
            await Assert.That(start).IsGreaterThan(-1);
            var end = helper.IndexOf(';', start);
            await Assert.That(end).IsGreaterThan(start);
            var body = helper[start..end];
            await Assert.That(body).Contains("Source.HasListeners()");
            await Assert.That(body).Contains("default");
        }
        await Assert.That(helper).Contains("public static bool IsEnabled() => Source.HasListeners();");
        await Assert.That(helper).Contains("public static async System.Threading.Tasks.Task<DomainResult> TraceAsync(Scope scope, System.Threading.Tasks.Task<DomainResult> task)");
        await Assert.That(helper).Contains("public static async System.Threading.Tasks.Task<DomainResult<T>> TraceAsync<T>(Scope scope, System.Threading.Tasks.Task<DomainResult<T>> task)");
        await Assert.That(helper).Contains("public static async System.Threading.Tasks.Task<DomainFailure?> TraceAsync(Scope scope, System.Threading.Tasks.Task<DomainFailure?> task)");
        await Assert.That(helper.Split("scope.Complete(await task.ConfigureAwait(false))").Length - 1).IsEqualTo(3);
        await Assert.That(helper.Split("scope.Dispose();").Length - 1).IsEqualTo(3);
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
            var startAction = tracing.GetMethod("StartAction", BindingFlags.Public | BindingFlags.Static)!;
            var isEnabled = tracing.GetMethod("IsEnabled", BindingFlags.Public | BindingFlags.Static)!;
            var scopeType = tracing.GetNestedType("Scope", BindingFlags.Public)!;
            var activityProperty = scopeType.GetProperty("Activity")!;
            var dispose = scopeType.GetMethod("Dispose", BindingFlags.Public | BindingFlags.Instance)!;

            var resultType = assembly.GetType("Poly.Runtime.DomainResult")!;
            var failureType = assembly.GetType("Poly.Runtime.DomainFailure")!;
            var genericResultDefinition = assembly.GetType("Poly.Runtime.DomainResult`1")!;
            var genericResultType = genericResultDefinition.MakeGenericType(typeof(string));
            var traceMethods = tracing.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(method => method.Name == "TraceAsync")
                .ToList();
            var traceResult = traceMethods.Single(method => !method.IsGenericMethod
                && method.GetParameters()[1].ParameterType == typeof(Task<>).MakeGenericType(resultType));
            var traceGeneric = traceMethods.Single(method => method.IsGenericMethod).MakeGenericMethod(typeof(string));
            var traceFailure = traceMethods.Single(method => !method.IsGenericMethod
                && method.GetParameters()[1].ParameterType == typeof(Task<>).MakeGenericType(failureType));

            object MakeTask(Type type, object? value) =>
                typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(type).Invoke(null, [value])!;
            object MakeFaultedTask(Type type, Exception exception) =>
                typeof(Task).GetMethods()
                    .Single(method => method.Name == nameof(Task.FromException) && method.IsGenericMethodDefinition
                        && method.GetParameters().Length == 1
                        && method.GetParameters()[0].ParameterType == typeof(Exception))
                    .MakeGenericMethod(type).Invoke(null, [exception])!;
            async Task<object?> Await(object task) {
                await (Task)task;
                return task.GetType().GetProperty("Result")!.GetValue(task);
            }

            await Assert.That((bool)isEnabled.Invoke(null, null)!).IsFalse();
            var inactive = startAction.Invoke(null, ["Shop", "Order", "Place", CancellationToken.None]);
            await Assert.That(inactive).IsNotNull();
            await Assert.That(activityProperty.GetValue(inactive)).IsNull();

            var success = resultType.GetMethod("Success", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null);
            var inactiveResult = await Await(traceResult.Invoke(null, [inactive, MakeTask(resultType, success)])!);
            await Assert.That(inactiveResult).IsSameReferenceAs(success);
            await Assert.That(activityProperty.GetValue(inactive)).IsNull();

            using var listener = new ActivityListener {
                ShouldListenTo = static source => source.Name == "Poly.Generated",
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            };
            ActivitySource.AddActivityListener(listener);
            await Assert.That((bool)isEnabled.Invoke(null, null)!).IsTrue();

            var failure = failureType.GetMethod("Constraint", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, ["secret user text", null, null]);
            var failureResult = resultType.GetMethod("Failure", BindingFlags.Public | BindingFlags.Static,
                [failureType])!.Invoke(null, [failure]);

            var tracedScope = startAction.Invoke(null, ["Shop", "Order", "Place", CancellationToken.None]);
            var tracedActivity = (Activity?)activityProperty.GetValue(tracedScope);
            var tracedResult = await Await(traceResult.Invoke(null, [tracedScope, MakeTask(resultType, success)])!);
            await Assert.That(tracedResult).IsSameReferenceAs(success);
            await Assert.That(tracedActivity!.GetTagItem("outcome")).IsEqualTo("success");
            await Assert.That(tracedActivity.IsStopped).IsTrue();

            var tracedFailureScope = startAction.Invoke(null, ["Shop", "Order", "Place", CancellationToken.None]);
            var tracedFailureActivity = (Activity?)activityProperty.GetValue(tracedFailureScope);
            var tracedFailureResult = await Await(traceResult.Invoke(null, [tracedFailureScope, MakeTask(resultType, failureResult)])!);
            await Assert.That(tracedFailureResult).IsSameReferenceAs(failureResult);
            await Assert.That(tracedFailureActivity!.GetTagItem("outcome")).IsEqualTo("Constraint");
            await Assert.That(tracedFailureActivity.Status).IsEqualTo(ActivityStatusCode.Error);

            var saveSuccessScope = startAction.Invoke(null, ["Shop", "Order", "Save", CancellationToken.None]);
            var saveSuccessActivity = (Activity?)activityProperty.GetValue(saveSuccessScope);
            var saveNullResult = await Await(traceFailure.Invoke(null, [saveSuccessScope, MakeTask(failureType, null)])!);
            await Assert.That(saveNullResult).IsNull();
            await Assert.That(saveSuccessActivity!.GetTagItem("outcome")).IsEqualTo("success");

            var saveFailureScope = startAction.Invoke(null, ["Shop", "Order", "Save", CancellationToken.None]);
            var saveFailureActivity = (Activity?)activityProperty.GetValue(saveFailureScope);
            var saveFailureResult = await Await(traceFailure.Invoke(null, [saveFailureScope, MakeTask(failureType, failure)])!);
            await Assert.That(saveFailureResult).IsSameReferenceAs(failure);
            await Assert.That(saveFailureActivity!.GetTagItem("outcome")).IsEqualTo("Constraint");
            await Assert.That(saveFailureActivity.Status).IsEqualTo(ActivityStatusCode.Error);

            var genericResult = genericResultType.GetMethod("Success", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, ["value"]);
            var genericScope = startAction.Invoke(null, ["Shop", "Order", "Read", CancellationToken.None]);
            var genericActivity = (Activity?)activityProperty.GetValue(genericScope);
            var genericTraceResult = await Await(traceGeneric.Invoke(null,
                [genericScope, MakeTask(genericResultType, genericResult)])!);
            await Assert.That(genericTraceResult).IsSameReferenceAs(genericResult);
            await Assert.That(genericActivity!.GetTagItem("outcome")).IsEqualTo("success");

            var exceptionTraceScope = startAction.Invoke(null, ["Shop", "Order", "Throw", CancellationToken.None]);
            var exceptionTraceActivity = (Activity?)activityProperty.GetValue(exceptionTraceScope);
            var thrown = false;
            try {
                await Await(traceResult.Invoke(null, [exceptionTraceScope,
                    MakeFaultedTask(resultType, new InvalidOperationException("secret user text"))])!);
            }
            catch (InvalidOperationException) {
                thrown = true;
            }
            await Assert.That(thrown).IsTrue();
            await Assert.That(exceptionTraceActivity!.GetTagItem("outcome")).IsEqualTo("exception");
            await Assert.That(exceptionTraceActivity.Status).IsEqualTo(ActivityStatusCode.Error);
            await Assert.That(exceptionTraceActivity.StatusDescription).IsEqualTo("exception");
            await Assert.That(exceptionTraceActivity.Events.Any()).IsFalse();

            var canceledTraceScope = startAction.Invoke(null,
                ["Shop", "Order", "Cancel", new CancellationToken(canceled: true)]);
            var canceledTraceActivity = (Activity?)activityProperty.GetValue(canceledTraceScope);
            var canceled = false;
            try {
                await Await(traceResult.Invoke(null, [canceledTraceScope,
                    MakeFaultedTask(resultType, new OperationCanceledException())])!);
            }
            catch (OperationCanceledException) {
                canceled = true;
            }
            await Assert.That(canceled).IsTrue();
            await Assert.That(canceledTraceActivity!.GetTagItem("outcome")).IsEqualTo("canceled");
            await Assert.That(canceledTraceActivity.Status).IsNotEqualTo(ActivityStatusCode.Error);
            await Assert.That(canceledTraceActivity.StatusDescription).IsNull();

            var scope = startAction.Invoke(null, ["Shop", "Order", "Place", CancellationToken.None]);
            var activity = (Activity?)activityProperty.GetValue(scope);
            await Assert.That(activity).IsNotNull();
            await Assert.That(activity!.DisplayName).IsEqualTo("Order.Place");
            await Assert.That(activity.GetTagItem("domain")).IsEqualTo("Shop");
            await Assert.That(activity.GetTagItem("entity")).IsEqualTo("Order");
            await Assert.That(activity.GetTagItem("action")).IsEqualTo("Place");

            var completeResult = scopeType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Single(method => method.Name == "Complete"
                    && method.GetParameters()[0].ParameterType == resultType);
            await Assert.That(completeResult.Invoke(scope, [success])).IsSameReferenceAs(success);
            await Assert.That(activity.GetTagItem("outcome")).IsEqualTo("success");
            await Assert.That(activity.Status).IsNotEqualTo(ActivityStatusCode.Error);
            dispose.Invoke(scope, null);

            var failedScope = startAction.Invoke(null, ["Shop", "Order", "Place", CancellationToken.None]);
            var failed = (Activity?)activityProperty.GetValue(failedScope);
            completeResult.Invoke(failedScope, [failureResult]);
            await Assert.That(failed!.GetTagItem("outcome")).IsEqualTo("Constraint");
            await Assert.That(failed.Status).IsEqualTo(ActivityStatusCode.Error);
            await Assert.That(failed.StatusDescription).IsNotEqualTo("secret user text");
            dispose.Invoke(failedScope, null);

            var saveScope = startAction.Invoke(null, ["Shop", "Order", "Save", CancellationToken.None]);
            var saveActivity = (Activity?)activityProperty.GetValue(saveScope);
            var completeFailure = scopeType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Single(method => method.Name == "Complete"
                    && method.GetParameters()[0].ParameterType == failureType);
            await Assert.That(completeFailure.Invoke(saveScope, [null])).IsNull();
            await Assert.That(saveActivity!.GetTagItem("outcome")).IsEqualTo("success");
            dispose.Invoke(saveScope, null);

            var failedSaveScope = startAction.Invoke(null, ["Shop", "Order", "Save", CancellationToken.None]);
            var failedSaveActivity = (Activity?)activityProperty.GetValue(failedSaveScope);
            await Assert.That(completeFailure.Invoke(failedSaveScope, [failure])).IsSameReferenceAs(failure);
            await Assert.That(failedSaveActivity!.GetTagItem("outcome")).IsEqualTo("Constraint");
            await Assert.That(failedSaveActivity.Status).IsEqualTo(ActivityStatusCode.Error);
            dispose.Invoke(failedSaveScope, null);

            var exceptionScope = startAction.Invoke(null, ["Shop", "Order", "Fail", CancellationToken.None]);
            var exceptionActivity = (Activity?)activityProperty.GetValue(exceptionScope);
            dispose.Invoke(exceptionScope, null);
            await Assert.That(exceptionActivity!.GetTagItem("outcome")).IsEqualTo("exception");
            await Assert.That(exceptionActivity.Status).IsEqualTo(ActivityStatusCode.Error);
            await Assert.That(exceptionActivity.StatusDescription).IsEqualTo("exception");
            await Assert.That(exceptionActivity.Events.Any()).IsFalse();

            var canceledScope = startAction.Invoke(null,
                ["Shop", "Order", "Cancel", new CancellationToken(canceled: true)]);
            var canceledActivity = (Activity?)activityProperty.GetValue(canceledScope);
            dispose.Invoke(canceledScope, null);
            await Assert.That(canceledActivity!.GetTagItem("outcome")).IsEqualTo("canceled");
            await Assert.That(canceledActivity.Status).IsNotEqualTo(ActivityStatusCode.Error);
            await Assert.That(canceledActivity.StatusDescription).IsNull();
            await Assert.That(canceledActivity.Events.Any()).IsFalse();
        }
        finally {
            RoslynReferences.Unload(assembly);
        }
    }
}