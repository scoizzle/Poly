using System.Text.Json.Nodes;

using Poly.Diagnostics;
using Poly.Hosting;
using Poly.Hosting.Tracing;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Hosting;

public class PolyTracingTests {
    private static (int Exit, string Out, string Err) Run(string[] args, string? stdin = null) {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = PolyApp.Run(args, stdin is null ? TextReader.Null : new StringReader(stdin), stdin is not null, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static Func<string, string?> Env(params (string Key, string Value)[] pairs) {
        var values = pairs.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        return key => values.TryGetValue(key, out var value) ? value : null;
    }

    private static List<JsonObject> ReadTrace(string path) =>
        File.ReadLines(path).Select(line => JsonNode.Parse(line)!.AsObject()).ToList();

    private static JsonObject? Span(IEnumerable<JsonObject> rows, string name) =>
        rows.FirstOrDefault(row => row["name"]?.GetValue<string>() == name);

    private static List<JsonObject> Spans(IEnumerable<JsonObject> rows, string name) =>
        rows.Where(row => row["name"]?.GetValue<string>() == name).ToList();

    private static List<JsonObject> SpanRows(IEnumerable<JsonObject> rows) =>
        rows.Where(row => row["type"]?.GetValue<string>() != "summary").ToList();

    private static string? ParentOf(JsonObject span) =>
        span["parent"]?.GetValue<string>();

    private static string? TagString(JsonObject span, string key) =>
        span["tags"]?[key]?.GetValue<string>();

    private static bool? TagBool(JsonObject span, string key) =>
        span["tags"]?[key]?.GetValue<bool>();

    private static int? TagInt(JsonObject span, string key) =>
        span["tags"]?[key]?.GetValue<int>();

    [Test]
    public async Task Options_Parse_SwitchesEnvironmentAndStandardOtlpVariables() {
        var disabled = HostTracingOptions.Create(false, null, false, Env());
        await Assert.That(disabled.Enabled).IsFalse();
        await Assert.That(disabled.TraceFile).IsNull();
        await Assert.That(disabled.UseOtlp).IsFalse();

        var trace = HostTracingOptions.Create(true, null, false, Env());
        await Assert.That(trace.Enabled).IsTrue();
        await Assert.That(Path.GetFileName(trace.TraceFile)).IsEqualTo($"poly-trace-{Environment.ProcessId}.jsonl");
        await Assert.That(trace.IncludeVm).IsFalse();
        await Assert.That(trace.UseOtlp).IsFalse();

        var file = HostTracingOptions.Create(false, "custom.jsonl", false, Env());
        await Assert.That(file.Enabled).IsTrue();
        await Assert.That(file.TraceFile).IsEqualTo(Path.GetFullPath("custom.jsonl"));

        var env = HostTracingOptions.Create(false, null, false, Env(("POLY_TRACE", "1"), ("POLY_TRACE_FILE", "env.jsonl")));
        await Assert.That(env.Enabled).IsTrue();
        await Assert.That(env.TraceFile).IsEqualTo(Path.GetFullPath("env.jsonl"));

        var vm = HostTracingOptions.Create(true, null, true, Env());
        await Assert.That(vm.IncludeVm).IsTrue();

        var otlp = HostTracingOptions.Create(false, null, false, Env(
            ("POLY_TRACE", "1"),
            ("OTEL_EXPORTER_OTLP_ENDPOINT", "http://localhost:4317"),
            ("OTEL_SERVICE_NAME", "poly-test")));
        await Assert.That(otlp.UseOtlp).IsTrue();
        await Assert.That(otlp.TraceFile).IsNull();
        await Assert.That(otlp.ServiceName).IsEqualTo("poly-test");

        var both = HostTracingOptions.Create(false, "both.jsonl", false, Env(("OTEL_EXPORTER_OTLP_ENDPOINT", "http://localhost:4317")));
        await Assert.That(both.UseOtlp).IsTrue();
        await Assert.That(both.TraceFile).IsEqualTo(Path.GetFullPath("both.jsonl"));

        var none = HostTracingOptions.Create(false, null, false, Env(
            ("POLY_TRACE", "1"),
            ("OTEL_EXPORTER_OTLP_ENDPOINT", "http://localhost:4317"),
            ("OTEL_TRACES_EXPORTER", "none")));
        await Assert.That(none.UseOtlp).IsFalse();
        await Assert.That(Path.GetFileName(none.TraceFile)).IsEqualTo($"poly-trace-{Environment.ProcessId}.jsonl");

        var consoleOnly = HostTracingOptions.Create(false, null, false, Env(
            ("POLY_TRACE", "1"),
            ("OTEL_EXPORTER_OTLP_ENDPOINT", "http://localhost:4317"),
            ("OTEL_TRACES_EXPORTER", "console")));
        await Assert.That(consoleOnly.UseOtlp).IsFalse();

        var sdkDisabled = HostTracingOptions.Create(false, null, false, Env(
            ("POLY_TRACE", "1"),
            ("OTEL_EXPORTER_OTLP_ENDPOINT", "http://localhost:4317"),
            ("OTEL_SDK_DISABLED", "true")));
        await Assert.That(sdkDisabled.UseOtlp).IsFalse();

        var cliWins = HostTracingOptions.Create(true, null, false, Env(("POLY_TRACE", "false")));
        await Assert.That(cliWins.Enabled).IsTrue();
        var envFalse = HostTracingOptions.Create(false, null, false, Env(("POLY_TRACE", "false")));
        await Assert.That(envFalse.Enabled).IsFalse();
    }

    [Test]
    [NotInParallel]
    public async Task VmSource_IsCapturedOnlyWhenTraceVmEnabled() {
        var dir = HostingTestSupport.TempDir();
        var withoutVm = Path.Combine(dir, "without-vm.jsonl");
        using (var tracing = HostTracing.Start(new HostTracingOptions(true, withoutVm, false, false, "poly"), new StringWriter())) {
            using var vm = VmTracer.Source.StartActivity("vm.run");
        }
        await Assert.That(Span(ReadTrace(withoutVm), "vm.run")).IsNull();

        var withVm = Path.Combine(dir, "with-vm.jsonl");
        using (var tracing = HostTracing.Start(new HostTracingOptions(true, withVm, true, false, "poly"), new StringWriter())) {
            using var vm = VmTracer.Source.StartActivity("vm.run");
            await Assert.That(vm).IsNotNull();
        }
        await Assert.That(Span(ReadTrace(withVm), "vm.run")).IsNotNull();
    }

    [Test]
    [NotInParallel]
    public async Task CliCheck_TraceFile_HasRootStagesPassesSummaryAndNoStdoutOutput() {
        var dir = HostingTestSupport.TempDir();
        var poly = Path.Combine(dir, "shop.poly");
        File.WriteAllText(poly, "domain Shop\nProduct: entity {\n  Name: Text\n}\n");
        var trace = Path.Combine(dir, "trace.jsonl");

        var run = Run(["check", poly, "--trace", "--trace-file", trace]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Out + run.Err);
        await Assert.That(run.Out).DoesNotContain("traceId");
        await Assert.That(run.Out).DoesNotContain("compile.document");
        await Assert.That(run.Err).IsEmpty();

        var rows = ReadTrace(trace);
        var summary = rows.Last();
        await Assert.That(summary["type"]?.GetValue<string>()).IsEqualTo("summary");
        var spans = SpanRows(rows);
        await Assert.That(summary["spanCount"]?.GetValue<long>()).IsEqualTo(spans.Count);
        var slowest = summary["slowest"]!.AsArray();
        await Assert.That(slowest.Count).IsGreaterThan(0);
        var slowestDurations = slowest.Select(item => item!["durationMs"]!.GetValue<double>()).ToList();
        await Assert.That(slowestDurations.SequenceEqual(slowestDurations.OrderByDescending(duration => duration))).IsTrue();

        var names = spans.Select(span => span["name"]!.GetValue<string>()).ToHashSet();
        foreach (var expected in new[] {
            "cli.check", "compile.document", "compile.parse", "compile.resolve", "compile.load",
            "compile.evolve", "compile.analysis", "compile.analysis.pass", "compile.lower",
            "compile.module_analysis", "compile.module_analysis.pass", "compile.print", "compile.generate",
        })
            await Assert.That(names.Contains(expected)).IsTrue().Because($"missing span {expected}; have {string.Join(", ", names)}");

        var root = Span(spans, "cli.check")!;
        await Assert.That(ParentOf(root)).IsNull();
        await Assert.That(TagString(root, "command")).IsEqualTo("check");
        await Assert.That(TagInt(root, "exit_code")).IsEqualTo(0);
        await Assert.That(root["status"]?.GetValue<string>()).IsEqualTo("ok");

        var document = Span(spans, "compile.document")!;
        await Assert.That(ParentOf(document)).IsEqualTo(root["spanId"]!.GetValue<string>());
        await Assert.That(TagString(document, "domain")).IsEqualTo("Shop");
        await Assert.That(TagString(document, "file")).IsEqualTo(poly);

        var evolve = Span(spans, "compile.evolve")!;
        await Assert.That(ParentOf(evolve)).IsEqualTo(document["spanId"]!.GetValue<string>());
        var analysis = Span(spans, "compile.analysis")!;
        await Assert.That(ParentOf(analysis)).IsEqualTo(evolve["spanId"]!.GetValue<string>());
        await Assert.That(TagInt(analysis, "passes") ?? -1).IsGreaterThan(20);
        var analysisPasses = Spans(spans, "compile.analysis.pass");
        await Assert.That(analysisPasses.Count).IsEqualTo(TagInt(analysis, "passes"));
        await Assert.That(analysisPasses.All(pass => ParentOf(pass) == analysis["spanId"]!.GetValue<string>())).IsTrue();
        await Assert.That(analysisPasses.All(pass => TagString(pass, "pass.name") is { Length: > 0 } && TagString(pass, "domain") == "Shop")).IsTrue();

        var moduleAnalysis = Span(spans, "compile.module_analysis")!;
        await Assert.That(ParentOf(moduleAnalysis)).IsEqualTo(document["spanId"]!.GetValue<string>());
        var modulePasses = Spans(spans, "compile.module_analysis.pass");
        await Assert.That(modulePasses.Count).IsEqualTo(TagInt(moduleAnalysis, "passes"));
        await Assert.That(modulePasses.All(pass => ParentOf(pass) == moduleAnalysis["spanId"]!.GetValue<string>())).IsTrue();

        await Assert.That(TagInt(Span(spans, "compile.lower")!, "module.types") ?? -1).IsGreaterThan(0);
        await Assert.That(TagInt(Span(spans, "compile.print")!, "files") ?? -1).IsGreaterThan(0);
        await Assert.That(TagInt(Span(spans, "compile.generate")!, "files") ?? -1).IsGreaterThan(0);
    }

    [Test]
    [NotInParallel]
    public async Task CliCheck_Refusal_MarksRootDocumentAndStageErrors() {
        var dir = HostingTestSupport.TempDir();
        var poly = Path.Combine(dir, "broken.poly");
        File.WriteAllText(poly, "domain Broken\nThing: entity { Name: Text @\n");
        var trace = Path.Combine(dir, "broken.jsonl");

        var run = Run(["check", poly, "--trace", "--trace-file", trace]);

        await Assert.That(run.Exit).IsEqualTo(1);
        var spans = SpanRows(ReadTrace(trace));
        var root = Span(spans, "cli.check")!;
        await Assert.That(root["status"]?.GetValue<string>()).IsEqualTo("error");
        await Assert.That(TagInt(root, "exit_code")).IsEqualTo(1);
        var document = Span(spans, "compile.document")!;
        await Assert.That(document["status"]?.GetValue<string>()).IsEqualTo("error");
        var parse = Span(spans, "compile.parse")!;
        await Assert.That(parse["status"]?.GetValue<string>()).IsEqualTo("error");
    }

    [Test]
    [NotInParallel]
    public async Task CliCheck_OptionsAfterSubcommand_AndEnvironmentVariable_EnableTracing() {
        var dir = HostingTestSupport.TempDir();
        var poly = Path.Combine(dir, "simple.poly");
        File.WriteAllText(poly, "domain Simple\nThing: entity {\n  Name: Text\n}\n");

        var fileFirst = Path.Combine(dir, "option.jsonl");
        var optionRun = Run(["check", poly, "--trace-file", fileFirst]);
        await Assert.That(optionRun.Exit).IsEqualTo(0);
        await Assert.That(Span(SpanRows(ReadTrace(fileFirst)), "cli.check")).IsNotNull();

        var fileColon = Path.Combine(dir, "colon.jsonl");
        var colonRun = Run(["check", poly, "--trace-file:" + fileColon]);
        await Assert.That(colonRun.Exit).IsEqualTo(0);
        await Assert.That(Span(SpanRows(ReadTrace(fileColon)), "cli.check")).IsNotNull();

        var fileEnv = Path.Combine(dir, "env.jsonl");
        Environment.SetEnvironmentVariable("POLY_TRACE", "1");
        Environment.SetEnvironmentVariable("POLY_TRACE_FILE", fileEnv);
        try {
            var envRun = Run(["check", poly]);
            await Assert.That(envRun.Exit).IsEqualTo(0);
        }
        finally {
            Environment.SetEnvironmentVariable("POLY_TRACE", null);
            Environment.SetEnvironmentVariable("POLY_TRACE_FILE", null);
        }
        await Assert.That(Span(SpanRows(ReadTrace(fileEnv)), "cli.check")).IsNotNull();
    }

    [Test]
    [NotInParallel]
    public async Task UnknownCommand_RootSpanNameIsBounded() {
        var dir = HostingTestSupport.TempDir();
        var trace = Path.Combine(dir, "unknown.jsonl");
        var run = Run(["chekc", "--trace", "--trace-file", trace]);
        await Assert.That(run.Exit).IsNotEqualTo(0);
        var spans = SpanRows(ReadTrace(trace));
        var root = spans.Single(span => span["parent"] is null);
        await Assert.That(root["name"]?.GetValue<string>()).IsEqualTo("cli.poly");
    }

    [Test]
    [NotInParallel]
    public async Task AnalysisPassSpans_ReuseTelemetryPasses() {
        var dir = HostingTestSupport.TempDir();
        var trace = Path.Combine(dir, "passes.jsonl");
        List<string> expected;
        using (var tracing = HostTracing.Start(new HostTracingOptions(true, trace, false, false, "poly"), new StringWriter())) {
            var compiler = Options.CreateCompiler(seed: null);
            var result = compiler.Compile("domain PassTrace\nThing: entity {\n  Name: Text\n}\n", "passes.poly");
            await Assert.That(result.Succeeded).IsTrue();
            expected = result.Analysis!.Telemetry.Passes.Select(pass => pass.PassName).ToList();
        }
        var rows = SpanRows(ReadTrace(trace));
        var analysis = Span(rows, "compile.analysis")!;
        var actual = Spans(rows, "compile.analysis.pass").Select(pass => TagString(pass, "pass.name")!).ToList();
        await Assert.That(actual.SequenceEqual(expected)).IsTrue();
        await Assert.That(Spans(rows, "compile.analysis.pass").All(pass => ParentOf(pass) == analysis["spanId"]!.GetValue<string>())).IsTrue();
    }

    [Test]
    [NotInParallel]
    public async Task InspectionCommands_EmitQuerySpansAndSimulateSpan() {
        var dir = HostingTestSupport.TempDir();
        var source = Path.Combine(dir, "Simple.cs");
        File.WriteAllText(source, "namespace Demo;\npublic static class Sample {\n    public static int Value(int x) => x + 1;\n    public static int Caller() => Value(1);\n}\n");
        var project = Path.Combine(dir, "A.csproj");
        File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>\n</Project>\n");
        var poly = Path.Combine(dir, "Simple.poly");
        File.WriteAllText(poly, "domain Simple\nThing: entity {\n  Name: Text\n}\n");

        async Task<List<JsonObject>> Traced(string name, string[] args) {
            var trace = Path.Combine(dir, name + ".jsonl");
            var run = Run([.. args, "--trace", "--trace-file", trace]);
            await Assert.That(run.Exit).IsEqualTo(0).Because(run.Out + run.Err);
            return ReadTrace(trace);
        }

        var graph = await Traced("graph", ["graph", project]);
        var graphSpan = Span(SpanRows(graph), "query.graph")!;
        await Assert.That(TagInt(graphSpan, "projects")).IsEqualTo(1);
        await Assert.That(graphSpan["status"]?.GetValue<string>()).IsEqualTo("ok");

        var conversions = await Traced("conversions", ["conversions", source]);
        var conversionsSpan = Span(SpanRows(conversions), "query.conversions")!;
        await Assert.That(TagString(conversionsSpan, "path")).IsEqualTo(source);
        await Assert.That(TagInt(conversionsSpan, "conversions")).IsEqualTo(0);

        var analyze = await Traced("analyze", ["analyze", source]);
        var analyzeSpan = Span(SpanRows(analyze), "query.analyze")!;
        await Assert.That(TagString(analyzeSpan, "path")).IsEqualTo(source);
        await Assert.That(TagInt(analyzeSpan, "findings")).IsEqualTo(0);

        var refs = await Traced("refs", ["refs", "Value", source]);
        var impactSpan = Span(SpanRows(refs), "query.impact")!;
        await Assert.That(TagString(impactSpan, "symbol")).IsEqualTo("Value");
        await Assert.That(TagString(impactSpan, "status")).IsEqualTo("resolved");
        await Assert.That(TagInt(impactSpan, "references")).IsEqualTo(2);

        var simulate = await Traced("simulate", ["simulate", poly, "--steps", "[{\"op\":\"create\",\"entity\":\"Thing\",\"properties\":{\"Name\":\"a\"}}]"]);
        var simulateSpan = Span(SpanRows(simulate), "simulate")!;
        await Assert.That(TagInt(simulateSpan, "steps")).IsEqualTo(1);
        await Assert.That(TagInt(simulateSpan, "domains")).IsEqualTo(1);
        await Assert.That(TagInt(simulateSpan, "step.results")).IsEqualTo(1);
        var workspace = Span(SpanRows(simulate), "compile.workspace")!;
        await Assert.That(TagInt(workspace, "documents")).IsEqualTo(1);
    }

    [Test]
    [NotInParallel]
    public async Task FailedSimulate_MarksSimulationSpanError() {
        var dir = HostingTestSupport.TempDir();
        var poly = Path.Combine(dir, "Simple.poly");
        File.WriteAllText(poly, "domain Simple\nThing: entity {\n  Name: Text\n}\n");
        var trace = Path.Combine(dir, "failed-sim.jsonl");

        var run = Run(["simulate", poly, "--steps", "[{\"op\":\"create\",\"entity\":\"Missing\"}]", "--trace", "--trace-file", trace]);

        await Assert.That(run.Exit).IsEqualTo(1);
        var spans = SpanRows(ReadTrace(trace));
        await Assert.That(Span(spans, "simulate")!["status"]?.GetValue<string>()).IsEqualTo("error");
        await Assert.That(Span(spans, "cli.simulate")!["status"]?.GetValue<string>()).IsEqualTo("error");
    }
}
