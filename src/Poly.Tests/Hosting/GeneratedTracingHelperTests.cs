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
        await Assert.That(helper.Split("if (!Source.HasListeners())", StringSplitOptions.None).Length - 1)
            .IsEqualTo(starts.Length);
        foreach (var method in starts) {
            var signature = $" System.Diagnostics.Activity? {method}(";
            var start = helper.IndexOf(signature, StringComparison.Ordinal);
            await Assert.That(start).IsGreaterThan(-1);
            var bodyStart = helper.IndexOf('{', start);
            var end = helper.IndexOf("return Start(", bodyStart, StringComparison.Ordinal);
            var check = helper.IndexOf("if (!Source.HasListeners())", bodyStart, StringComparison.Ordinal);
            await Assert.That(check).IsGreaterThan(bodyStart);
            await Assert.That(check).IsLessThan(end);
        }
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
            await Assert.That(startAction.Invoke(null, ["Shop", "Order", "Place"])).IsNull();

            using var listener = new ActivityListener {
                ShouldListenTo = static source => source.Name == "Poly.Generated",
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            };
            ActivitySource.AddActivityListener(listener);

            var activity = (Activity?)startAction.Invoke(null, ["Shop", "Order", "Place"]);
            await Assert.That(activity).IsNotNull();
            await Assert.That(activity!.DisplayName).IsEqualTo("Order.Place");
            await Assert.That(activity.GetTagItem("domain")).IsEqualTo("Shop");
            await Assert.That(activity.GetTagItem("entity")).IsEqualTo("Order");
            await Assert.That(activity.GetTagItem("action")).IsEqualTo("Place");

            var resultType = assembly.GetType("Poly.Runtime.DomainResult")!;
            var failureType = assembly.GetType("Poly.Runtime.DomainFailure")!;
            var completeResult = tracing.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(method => method.Name == "Complete"
                    && method.GetParameters()[1].ParameterType == resultType);
            var success = resultType.GetMethod("Success", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null);
            await Assert.That(completeResult.Invoke(null, [activity, success])).IsSameReferenceAs(success);
            await Assert.That(activity.GetTagItem("outcome")).IsEqualTo("success");
            await Assert.That(activity.Status).IsNotEqualTo(ActivityStatusCode.Error);
            activity.Dispose();

            var failed = (Activity?)startAction.Invoke(null, ["Shop", "Order", "Place"]);
            var failure = failureType.GetMethod("Constraint", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, ["secret user text", null, null]);
            var failureResult = resultType.GetMethod("Failure", BindingFlags.Public | BindingFlags.Static,
                [failureType])!.Invoke(null, [failure]);
            completeResult.Invoke(null, [failed, failureResult]);
            await Assert.That(failed!.GetTagItem("outcome")).IsEqualTo("Constraint");
            await Assert.That(failed.Status).IsEqualTo(ActivityStatusCode.Error);
            await Assert.That(failed.StatusDescription).IsNotEqualTo("secret user text");
            failed.Dispose();

            var exceptionActivity = (Activity?)startAction.Invoke(null, ["Shop", "Order", "Fail"]);
            var completeException = tracing.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(method => method.Name == "Complete"
                    && method.GetParameters()[1].ParameterType == typeof(Exception));
            completeException.Invoke(null, [exceptionActivity, new InvalidOperationException("secret user text")]);
            await Assert.That(exceptionActivity!.GetTagItem("outcome")).IsEqualTo("exception");
            await Assert.That(exceptionActivity.Status).IsEqualTo(ActivityStatusCode.Error);
            await Assert.That(exceptionActivity.StatusDescription).IsEqualTo(typeof(InvalidOperationException).FullName);
            var exceptionEvent = exceptionActivity.Events.Single();
            await Assert.That(exceptionEvent.Name).IsEqualTo("exception");
            var tags = exceptionEvent.Tags.ToList();
            await Assert.That(tags.Count).IsEqualTo(1);
            await Assert.That(tags[0].Key).IsEqualTo("exception.type");
            await Assert.That(tags[0].Value).IsEqualTo(typeof(InvalidOperationException).FullName);
            exceptionActivity.Dispose();

            var canceledActivity = (Activity?)startAction.Invoke(null, ["Shop", "Order", "Cancel"]);
            completeException.Invoke(null, [canceledActivity, new OperationCanceledException("secret user text")]);
            await Assert.That(canceledActivity!.GetTagItem("outcome")).IsEqualTo("canceled");
            await Assert.That(canceledActivity.Status).IsNotEqualTo(ActivityStatusCode.Error);
            await Assert.That(canceledActivity.StatusDescription).IsNull();
            var canceledEvent = canceledActivity.Events.Single();
            await Assert.That(canceledEvent.Name).IsEqualTo("exception");
            var canceledTags = canceledEvent.Tags.ToList();
            await Assert.That(canceledTags.Count).IsEqualTo(1);
            await Assert.That(canceledTags[0].Key).IsEqualTo("exception.type");
            await Assert.That(canceledTags[0].Value).IsEqualTo(typeof(OperationCanceledException).FullName);
            canceledActivity.Dispose();

            var taskCanceledActivity = (Activity?)startAction.Invoke(null, ["Shop", "Order", "TaskCancel"]);
            completeException.Invoke(null, [taskCanceledActivity, new TaskCanceledException("secret user text")]);
            await Assert.That(taskCanceledActivity!.GetTagItem("outcome")).IsEqualTo("canceled");
            await Assert.That(taskCanceledActivity.Status).IsNotEqualTo(ActivityStatusCode.Error);
            var taskCanceledEvent = taskCanceledActivity.Events.Single();
            var taskCanceledTags = taskCanceledEvent.Tags.ToList();
            await Assert.That(taskCanceledTags.Count).IsEqualTo(1);
            await Assert.That(taskCanceledTags[0].Key).IsEqualTo("exception.type");
            await Assert.That(taskCanceledTags[0].Value).IsEqualTo(typeof(TaskCanceledException).FullName);
            taskCanceledActivity.Dispose();
        }
        finally {
            RoslynReferences.Unload(assembly);
        }
    }
}