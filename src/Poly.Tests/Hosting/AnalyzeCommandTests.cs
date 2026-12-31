using System.CommandLine;
using System.Text.Json.Nodes;

using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;
using Poly.Hosting;
using Poly.Hosting.Analyze;
using Poly.Hosting.Conversions;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Tests.PlSql;
using Poly.Tests.PlSql.Syntax;
using AnalysisFinding = Poly.Extensions.Ingestion.AnalysisFinding;

namespace Poly.Tests.Hosting;

public class AnalyzeCommandTests {
    private const string Hash = "0000000000000000000000000000000000000000000000000000000000000000";

    private sealed class FakeFrontEnd(
        IReadOnlyList<ConversionFact> conversions, IReadOnlyList<FailurePathFact> failures,
        params CoverageLedgerEntry[] entries) : ISourcePackageFrontEnd {
        public string Language { get; init; } = "csharp";
        public SourcePackageRequest? Request { get; private set; }

        public IngestResult Ingest(SourcePackageRequest request, CancellationToken cancellationToken = default) {
            Request = request;
            var unread = entries.Where(static entry => entry.Kind == CoverageEntryKind.DocumentNotRead).Select(static entry => entry.Document);
            var findings = new List<AnalysisFinding>();
            foreach (var conversion in conversions.Where(static fact => fact.IsImplicit
                && (fact.Traits.HasFlag(ConversionTraits.Lossy) || fact.Category == "csharp.cross-family"))) {
                findings.Add(AnalysisFinding.ForConversion(conversion, "CNV0001", "information",
                    $"implicit conversion from '{conversion.SourceType}' to '{conversion.TargetType}' is lossy"));
            }
            findings.AddRange(failures.Select(AnalysisFinding.ForFailure));
            return new(
                new SourcePackage(request.Id, Language, request.Root, request.Revision,
                    request.Documents.Except(unread).Select(static path => new SourceDocument(path!, Hash))),
                "fake@1", conversions, new CoverageLedger(entries), members: 3, failures, findings);
        }
    }

    private static readonly ConversionFact[] _conversions = [
        new("csharp", new("a.cs", 1, 5, 1, 6), "long", "float", ConversionKind.Numeric, true, ConversionSites.Return,
            Category: "csharp.numeric.lossy", Traits: ConversionTraits.Lossy, Member: "C.F(long)"),
        new("csharp", new("a.cs", 2, 5, 2, 12), "long", "int", ConversionKind.Numeric, false, ConversionSites.Cast,
            Category: "csharp.numeric", Traits: ConversionTraits.Lossy | ConversionTraits.MayFail),
        new("csharp", new("a.cs", 3, 5, 3, 6), "Money", "List<int>", ConversionKind.Declared, true, ConversionSites.Argument,
            Category: "csharp.numerics", Method: "Money.op_Implicit"),
        new("csharp", new("a.cs", 4, 5, 4, 6), "string", "object", ConversionKind.ReferenceOrBoxing, true, ConversionSites.Argument),
    ];

    private static FailurePathFact Failure(
        int line, string site, FailurePathSeverity severity, FailurePathTraits traits, string member) =>
        new("csharp", new("a.cs", line, 5, line, 9), member, FailurePathKind.SwallowedFailure, site,
            "csharp.swallowed-failure", new FailureHandler(["System.Exception"], true, false, true, FailureHandlerOutcome.ReturnsNormally),
            FailurePropagation.Swallowed, new FailureCrossing(false), traits, "FLP0001", severity,
            "Failure handler completes normally without rethrowing, so the exception is swallowed.");

    private static readonly FailurePathFact[] _failures = [
        Failure(5, "csharp.catch.empty", FailurePathSeverity.Warning, FailurePathTraits.UnsoundRegion, "C.M()"),
        Failure(6, "csharp.catch.returns-normally", FailurePathSeverity.Hint, FailurePathTraits.None, "C.H()"),
    ];

    private static readonly CoverageLedgerEntry[] _entries = [
        new(CoverageEntryKind.ReferenceUnresolved, "Missing.dll", "not-found"),
        new(CoverageEntryKind.Excluded, "generated", "gen", "a.cs", new SourceSpan("a.cs", 1, 1, 1, 2)),
        new(CoverageEntryKind.DocumentNotRead, "document", "unreadable", "b.cs"),
    ];

    private static (int Exit, string Out, string Err) Run(ISourcePackageFrontEnd frontEnd, params string[] args) =>
        Run([frontEnd], args);

    private static (int Exit, string Out, string Err) Run(ISourcePackageFrontEnd[] frontEnds, params string[] args) {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = AnalyzeCommand.Create(frontEnds).Parse(args).Invoke(new InvocationConfiguration {
            Output = stdout, Error = stderr, EnableDefaultExceptionHandler = false,
        });
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static string Package(params (string Path, string Text)[] files) {
        var directory = HostingTestSupport.TempDir();
        foreach (var (path, text) in files) {
            var file = Path.Combine(directory, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }
        return directory;
    }

    private static FakeFrontEnd Fake() => new(_conversions, _failures, _entries);

    private static string LinesOf(string json) =>
        string.Join(' ', JsonNode.Parse(json)!["findings"]!.AsArray().Select(static finding => (int)finding!["line"]!));

    [Test]
    [Arguments("", "1 5 6")]
    [Arguments("--fact conversion", "1")]
    [Arguments("--fact failure-path", "5 6")]
    [Arguments("--fact conversion --fact failure-path", "1 5 6")]
    [Arguments("--kind SwallowedFailure", "5 6")]
    [Arguments("--kind numeric", "1")]
    [Arguments("--kind Numeric --kind SwallowedFailure", "1 5 6")]
    [Arguments("--site csharp.catch.empty", "5")]
    [Arguments("--site csharp.catch.empty --site return", "1 5")]
    [Arguments("--category csharp.numeric", "1")]
    [Arguments("--category csharp.swallowed-failure", "5 6")]
    [Arguments("--category csharp.numeric.lossy", "1")]
    [Arguments("--trait Lossy", "1")]
    [Arguments("--trait unsound-region", "5")]
    [Arguments("--trait UnsoundRegion", "5")]
    [Arguments("--severity warning", "5")]
    [Arguments("--severity hint", "6")]
    [Arguments("--severity information", "1")]
    [Arguments("--severity hint --severity warning", "5 6")]
    [Arguments("--member C.F(long)", "1")]
    [Arguments("--member C.M() --member C.H()", "5 6")]
    [Arguments("--implicit-only", "1")]
    [Arguments("--lossy", "1")]
    [Arguments("--from long", "1")]
    [Arguments("--to float", "1")]
    [Arguments("--to List", "")]
    [Arguments("--from long --site return", "1")]
    [Arguments("--site return --fact failure-path", "")]
    public async Task Filters_ListExpectedFindingsInTextJsonAndSarif(string filter, string lines) {
        var directory = Package(("a.cs", ""), ("b.cs", ""));
        var args = filter.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var expected = lines.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var fake = Fake();

        var jsonRun = Run(fake, [directory, "--json", .. args]);
        await Assert.That(jsonRun.Exit).IsEqualTo(3);
        await Assert.That(LinesOf(jsonRun.Out)).IsEqualTo(lines);
        var json = JsonNode.Parse(jsonRun.Out)!;
        await Assert.That(json["findings"]!.AsArray().Count).IsEqualTo(expected.Length);
        await Assert.That(json["diagnostics"]!.AsArray().Count).IsEqualTo(expected.Length);
        for (var i = 0; i < expected.Length; i++)
            await Assert.That((int)json["diagnostics"]![i]!["line"]!).IsEqualTo(int.Parse(expected[i]));

        var textRun = Run(fake, [directory, .. args]);
        await Assert.That(textRun.Exit).IsEqualTo(3);
        var textLines = textRun.Out.Split('\n').Where(static line => line.StartsWith("a.cs:", StringComparison.Ordinal)).ToList();
        await Assert.That(string.Join(' ', textLines.Select(static line => line.Split(':')[1]))).IsEqualTo(lines);
        await Assert.That(textRun.Out).Contains($"Findings: {expected.Length} matched, 3 found");

        var sarifRun = Run(fake, [directory, "--format", "sarif", .. args]);
        await Assert.That(sarifRun.Exit).IsEqualTo(3);
        var results = JsonNode.Parse(sarifRun.Out)!["runs"]![0]!["results"]!.AsArray();
        await Assert.That(results.Count).IsEqualTo(expected.Length);
    }

    [Test]
    public async Task Json_StatesEveryFieldAndFindsDiagnosticsInOrder() {
        var directory = Package(("a.cs", ""), ("b.cs", ""));

        var (exit, stdout, stderr) = Run(Fake(), directory, "--format", "json");
        var json = JsonNode.Parse(stdout)!;

        await Assert.That(stderr).IsEmpty();
        await Assert.That(exit).IsEqualTo(3);
        await Assert.That(json["package"]!.ToJsonString()).IsEqualTo(new JsonObject {
            ["id"] = Path.GetFileName(directory), ["language"] = "csharp", ["root"] = directory, ["revision"] = null,
        }.ToJsonString());
        await Assert.That((string)json["producer"]!).IsEqualTo("fake@1");
        await Assert.That(json["summary"]!.ToJsonString()).IsEqualTo(
            """{"found":3,"matched":3,"byFactKind":{"failure-path":2,"conversion":1},"byKind":{"SwallowedFailure":2,"Numeric":1},"bySite":{"csharp.catch.empty":1,"csharp.catch.returns-normally":1,"return":1},"byCategory":{"csharp.swallowed-failure":2,"csharp.numeric.lossy":1},"bySeverity":{"hint":1,"information":1,"warning":1},"byTrait":{"Lossy":1,"UnsoundRegion":1}}""");
        var conversion = json["findings"]![0]!.AsObject();
        await Assert.That((string)conversion["id"]!).IsEqualTo(_conversions[0].Id);
        conversion.Remove("id");
        await Assert.That(conversion.ToJsonString()).IsEqualTo(JsonNode.Parse(
            """{"language":"csharp","file":"a.cs","line":1,"column":5,"endLine":1,"endColumn":6,"member":"C.F(long)","factKind":"conversion","kind":"Numeric","site":"return","category":"csharp.numeric.lossy","traits":["Lossy"],"severity":"information","code":"CNV0001","message":"implicit conversion from 'long' to 'float' is lossy","occurrence":0,"source":"long","target":"float","innerKind":"None","implicit":true,"method":null,"constant":null}""")!.ToJsonString());
        var failure = json["findings"]![1]!.AsObject();
        await Assert.That((string)failure["factKind"]!).IsEqualTo("failure-path");
        await Assert.That((string)failure["kind"]!).IsEqualTo("SwallowedFailure");
        await Assert.That((string)failure["severity"]!).IsEqualTo("warning");
        await Assert.That((string)failure["code"]!).IsEqualTo("FLP0001");
        await Assert.That((string)failure["propagation"]!).IsEqualTo("Swallowed");
        await Assert.That((bool)failure["handler"]!["catchesAll"]!).IsTrue();
        await Assert.That(json["diagnostics"]![0]!.ToJsonString()).IsEqualTo(JsonNode.Parse(
            """{"code":"CNV0001","severity":"information","file":"a.cs","line":1,"column":5,"endLine":1,"endColumn":6,"member":"C.F(long)","message":"implicit conversion from 'long' to 'float' is lossy"}""")!.ToJsonString());
        await Assert.That(json["coverage"]!["entries"]!.AsArray().Count).IsEqualTo(3);
        await Assert.That(json["coverage"]!["complete"]!.GetValue<bool>()).IsFalse();
    }

    [Test]
    public async Task Json_FindingsAndDiagnostics_AlwaysSameCountAndOrder() {
        var directory = Package(("a.cs", ""), ("b.cs", ""));
        var stdout = Run(Fake(), directory, "--json").Out;
        var json = JsonNode.Parse(stdout)!;
        var findings = json["findings"]!.AsArray();
        var diagnostics = json["diagnostics"]!.AsArray();
        await Assert.That(diagnostics.Count).IsEqualTo(findings.Count);
        for (var i = 0; i < findings.Count; i++) {
            await Assert.That((string)diagnostics[i]!["code"]!).IsEqualTo((string)findings[i]!["code"]!);
            await Assert.That((int)diagnostics[i]!["line"]!).IsEqualTo((int)findings[i]!["line"]!);
            await Assert.That((string)diagnostics[i]!["message"]!).IsEqualTo((string)findings[i]!["message"]!);
        }
    }

    [Test]
    public async Task Text_ListsFindingsSummaryAndCoverage() {
        var directory = Package(("a.cs", ""), ("b.cs", ""));

        var (exit, stdout, _) = Run(Fake(), directory);

        await Assert.That(exit).IsEqualTo(3);
        await Assert.That(stdout).StartsWith(
            "a.cs:1:5-1:6  information CNV0001  conversion/Numeric  return  csharp.numeric.lossy  [Lossy]  C.F(long)  long -> float [implicit]  implicit conversion from 'long' to 'float' is lossy\n");
        await Assert.That(stdout).Contains("a.cs:5:5-5:9  warning FLP0001  failure-path/SwallowedFailure  csharp.catch.empty  csharp.swallowed-failure  [UnsoundRegion]  C.M()  handler[");
        await Assert.That(stdout).Contains("Findings: 3 matched, 3 found\n");
        await Assert.That(stdout).Contains("By fact kind:\n  2  failure-path\n  1  conversion\n");
        await Assert.That(stdout).Contains("By severity:\n  1  hint\n  1  information\n  1  warning\n");
        await Assert.That(stdout).Contains("By trait:\n  1  Lossy\n  1  UnsoundRegion\n");
        await Assert.That(stdout).Contains("Coverage: partial\n  documents: 1/2 read, 0 with errors\n  members: 3/3 covered\n");
        await Assert.That(stdout).Contains("Entries:\n");
    }

    [Test]
    public async Task Text_CompleteResult_ExitsZero() {
        var directory = Package(("a.cs", ""));
        var frontEnd = new FakeFrontEnd([], []);

        var (exit, stdout, _) = Run(frontEnd, directory);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout).IsEqualTo(
            "Findings: 0 matched, 0 found\n\nCoverage: complete\n  documents: 1/1 read, 0 with errors\n  members: 3/3 covered\n");
    }

    [Test]
    public async Task Sarif_StatesEveryFindingLevelFingerprintAndCoverageEntry() {
        var directory = Package(("a.cs", ""), ("b.cs", ""));
        var json = JsonNode.Parse(Run(Fake(), directory, "--json").Out)!;

        var (exit, stdout, _) = Run(Fake(), directory, "--format", "sarif");
        var sarif = JsonNode.Parse(stdout)!;

        await Assert.That(exit).IsEqualTo(3);
        await Assert.That((string)sarif["version"]!).IsEqualTo("2.1.0");
        var run = sarif["runs"]!.AsArray().Single()!;
        var rules = run["tool"]!["driver"]!["rules"]!.AsArray().Select(static rule => (string)rule!["id"]!).ToList();
        await Assert.That(string.Join(' ', rules)).IsEqualTo("CNV0001 FLP0001");
        var findings = json["findings"]!.AsArray();
        var results = run["results"]!.AsArray();
        await Assert.That(results.Count).IsEqualTo(findings.Count);
        foreach (var (finding, result) in findings.Zip(results)) {
            await Assert.That((string)result!["ruleId"]!).IsEqualTo((string)finding!["code"]!);
            await Assert.That((string)result["level"]!).IsEqualTo((string)finding["severity"]! == "warning" ? "warning" : "note");
            await Assert.That((string)result["partialFingerprints"]!["findingId/v1"]!).IsEqualTo((string)finding["id"]!);
            await Assert.That((string)result["properties"]!["severity"]!).IsEqualTo((string)finding["severity"]!);
            await Assert.That((string)result["properties"]!["factKind"]!).IsEqualTo((string)finding["factKind"]!);
            await Assert.That((string)result["properties"]!["kind"]!).IsEqualTo((string)finding["kind"]!);
            await Assert.That((string)result["properties"]!["site"]!).IsEqualTo((string)finding["site"]!);
        }
        var notifications = run["invocations"]![0]!["toolExecutionNotifications"]!.AsArray();
        await Assert.That(notifications.Count).IsEqualTo(3);
        await Assert.That((string)notifications.Single(static item => (string)item!["descriptor"]!["id"]! == "gen")!["level"]!).IsEqualTo("note");
        await Assert.That((string)notifications.Single(static item => (string)item!["descriptor"]!["id"]! == "not-found")!["level"]!).IsEqualTo("warning");
    }

    [Test]
    public async Task Input_Errors_ExitOneWithoutReading() {
        var directory = Package(("a.cs", ""));
        string[][] invocations = [
            [directory + "/none"],
            [directory, "--kind", "sideways"],
            [directory, "--fact", "smell"],
            [directory, "--severity", "fatal"],
            [directory, "--trait", "unknown"],
            [directory, "--json", "--format", "sarif"],
            [directory, "--framework", "net11.0"],
            [directory, "--configuration", "Release"],
            [directory, "--schema", "x.sql"],
        ];
        foreach (var args in invocations) {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var exit = PolyApp.Run(["analyze", .. args], TextReader.Null, false, stdout, stderr);
            await Assert.That(exit).IsEqualTo(1).Because(string.Join(' ', args));
            await Assert.That(stdout.ToString()).IsEmpty();
            await Assert.That(stderr.ToString()).StartsWith("poly: ");
        }
    }

    [Test]
    public async Task ConversionFinding_IsPresentByDefault_WhileWideningStaysOnlyInConversions() {
        var directory = Package(("a.cs", "class C { float F(long x) => x; long G(int x) => x; }"));

        var analyze = Run(new RoslynCSharpFrontEnd(), directory, "--json");
        var conversions = Run(new RoslynCSharpFrontEnd(), directory, "--json");
        var conversionCommand = new StringWriter();
        var exit = ConversionsCommand.Create(new RoslynCSharpFrontEnd())
            .Parse([directory, "--json"]).Invoke(new() { Output = conversionCommand });
        var analyzeNode = JsonNode.Parse(analyze.Out)!;
        var conversionsNode = JsonNode.Parse(conversionCommand.ToString())!;

        await Assert.That(analyze.Exit).IsEqualTo(0);
        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(conversionsNode["conversions"]!.AsArray().Count).IsEqualTo(2);
        var findings = analyzeNode["findings"]!.AsArray();
        await Assert.That(findings.Count).IsEqualTo(1);
        var finding = findings.Single()!;
        await Assert.That((string)finding["factKind"]!).IsEqualTo("conversion");
        await Assert.That((string)finding["code"]!).IsEqualTo("CNV0001");
        await Assert.That((string)finding["severity"]!).IsEqualTo("information");
        await Assert.That((string)finding["id"]!).IsEqualTo((string)conversionsNode["conversions"]![0]!["id"]!);
        await Assert.That(analyzeNode["diagnostics"]!.AsArray().Single()!["code"]!.GetValue<string>()).IsEqualTo("CNV0001");
        await Assert.That(conversionsNode.AsObject().ContainsKey("findings")).IsFalse();
        await Assert.That(conversionsNode.AsObject().ContainsKey("diagnostics")).IsFalse();
        // The conversions command still prints exactly its own facts and no findings.
        await Assert.That(conversions.Exit).IsEqualTo(0);
    }

    [Test]
    public async Task PackageInput_Parity_WithConversions() {
        var directory = Package(("demo_pkg.pkb", PlSqlFixtures.Demo), ("s.sql", PlSqlSchemaFixture.Ddl));
        string[] args = [directory, "--schema", Path.Combine(directory, "s.sql"), "--json"];
        var analysis = JsonNode.Parse(Run(new PlSqlPackageFrontEnd(), args).Out)!;
        var conversionOut = new StringWriter();
        var exit = ConversionsCommand.Create(new PlSqlPackageFrontEnd()).Parse(args).Invoke(new() { Output = conversionOut });
        var conversions = JsonNode.Parse(conversionOut.ToString())!;

        await Assert.That(exit).IsEqualTo(3);
        await Assert.That(analysis["package"]!.ToJsonString()).IsEqualTo(conversions["package"]!.ToJsonString());
        await Assert.That((string)analysis["producer"]!).IsEqualTo((string)conversions["producer"]!);
        var analyzeCoverage = analysis["coverage"]!.AsObject().DeepClone().AsObject();
        await Assert.That(analyzeCoverage.ContainsKey("summary")).IsTrue();
        analyzeCoverage.Remove("summary");
        await Assert.That(analyzeCoverage.ToJsonString()).IsEqualTo(conversions["coverage"]!.ToJsonString());
        await Assert.That(analysis["findings"]!.AsArray().Count).IsGreaterThan(0);
        var factIds = conversions["conversions"]!.AsArray().Select(static fact => (string)fact!["id"]!).ToHashSet();
        await Assert.That(analysis["findings"]!.AsArray().All(finding => factIds.Contains((string)finding!["id"]!))).IsTrue();
    }

    [Test]
    [Arguments("text")]
    [Arguments("json")]
    [Arguments("sarif")]
    public async Task TwoDirectories_AreTheSameApartFromTheRoot(string format) {
        var outputs = new List<string>();
        foreach (var _ in Enumerable.Range(0, 2)) {
            var outer = HostingTestSupport.TempDir();
            var directory = Path.Combine(outer, "demo");
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(Path.Combine(directory, "demo_pkg.pkb"), PlSqlFixtures.Demo);
            await File.WriteAllTextAsync(Path.Combine(directory, "s.sql"), PlSqlSchemaFixture.Ddl);
            var run = Run(new PlSqlPackageFrontEnd(), directory, "--schema", Path.Combine(directory, "s.sql"), "--format", format);
            await Assert.That(run.Exit).IsEqualTo(3);
            var root = format == "sarif" ? new Uri(directory + "/").AbsoluteUri : directory;
            await Assert.That(run.Out.Split(root).Length - 1).IsEqualTo(format == "text" ? 0 : 1);
            outputs.Add(run.Out.Replace(root, "ROOT"));
        }

        await Assert.That(outputs[1]).IsEqualTo(outputs[0]);
    }

    [Test]
    public async Task PinnedCSharpFixture_ReportsSwallowedFailure() {
        var fixture = Path.Combine(HostingTestSupport.RepoRoot(), "src/Poly.Tests/Fixtures/PublicSources/csharp/Polly/DisposeHelper.cs.txt");
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "DisposeHelper.cs"), await File.ReadAllTextAsync(fixture));

        var (exit, stdout, stderr) = Run(new RoslynCSharpFrontEnd(), directory, "--json");
        var json = JsonNode.Parse(stdout)!;

        await Assert.That(exit).IsEqualTo(3).Because(stderr);
        var failure = json["findings"]!.AsArray().Single(static finding => (string)finding!["factKind"]! == "failure-path")!;
        await Assert.That((string)failure["kind"]!).IsEqualTo("SwallowedFailure");
        await Assert.That((string)failure["site"]!).IsEqualTo("csharp.catch.empty");
        await Assert.That((string)failure["severity"]!).IsEqualTo("warning");
        await Assert.That((string)failure["code"]!).IsEqualTo("FLP0001");
        await Assert.That((string)failure["member"]!).IsEqualTo("Polly.Utils.DisposeHelper.TryDisposeSafeAsync<T>(T, bool)");
        await Assert.That((int)failure["line"]!).IsEqualTo(36);
        await Assert.That(json["diagnostics"]!.AsArray().Count).IsEqualTo(json["findings"]!.AsArray().Count);
        await Assert.That(json["coverage"]!["complete"]!.GetValue<bool>()).IsFalse();
    }


    [Test]
    public async Task InterproceduralTraitAndCrossingCallee_SurfaceInJsonAndSarif() {
        var directory = Package(("a.cs", "class C { void M() { try { } catch (System.Exception) { Helper(); } } void Helper() { } }"));

        var jsonRun = Run(new RoslynCSharpFrontEnd(), directory, "--trait", "Interprocedural", "--json");
        await Assert.That(jsonRun.Exit).IsEqualTo(0).Because(jsonRun.Err);
        var json = JsonNode.Parse(jsonRun.Out)!;
        var finding = json["findings"]!.AsArray().Single()!;
        await Assert.That((string)finding["factKind"]!).IsEqualTo("failure-path");
        await Assert.That((string)finding["kind"]!).IsEqualTo("SwallowedFailure");
        var traits = finding["traits"]!.AsArray().Select(static trait => (string)trait!).ToList();
        await Assert.That(traits.SequenceEqual(["Interprocedural"])).IsTrue();
        await Assert.That((bool)finding["crossing"]!["crossesCall"]!).IsTrue();
        await Assert.That(string.IsNullOrWhiteSpace((string?)finding["crossing"]!["callee"])).IsFalse();

        var sarifRun = Run(new RoslynCSharpFrontEnd(), directory, "--trait", "Interprocedural", "--format", "sarif");
        await Assert.That(sarifRun.Exit).IsEqualTo(0).Because(sarifRun.Err);
        var result = JsonNode.Parse(sarifRun.Out)!["runs"]![0]!["results"]!.AsArray().Single()!;
        await Assert.That(result["properties"]!["traits"]!.AsArray().Select(static trait => (string)trait!)
            .SequenceEqual(["Interprocedural"])).IsTrue();
        await Assert.That((bool)result["properties"]!["crossing"]!["CrossesCall"]!).IsTrue();
        await Assert.That(string.IsNullOrWhiteSpace((string?)result["properties"]!["crossing"]!["Callee"])).IsFalse();
    }

    [Test]
    public async Task FailOnAndRequireComplete_ControlExitCodeByCondition() {
        var partial = Package(("a.cs", ""), ("b.cs", ""));
        await Assert.That(Run(Fake(), partial, "--fail-on", "findings", "--json").Exit).IsEqualTo(1);
        await Assert.That(Run(Fake(), partial, "--fail-on", "coverage", "--json").Exit).IsEqualTo(1);
        await Assert.That(Run(Fake(), partial, "--require-complete", "--json").Exit).IsEqualTo(1);
        await Assert.That(Run(Fake(), partial, "--fail-on", "both", "--json").Exit).IsEqualTo(1);
        var partialNoFindings = new FakeFrontEnd([], [], _entries);
        await Assert.That(Run(partialNoFindings, partial, "--fail-on", "findings", "--json").Exit).IsEqualTo(3);
        await Assert.That(Run(partialNoFindings, partial, "--fail-on", "both", "--json").Exit).IsEqualTo(1);

        var completeWithFindings = Package(("a.cs", ""));
        var completeFake = new FakeFrontEnd(_conversions, _failures);
        await Assert.That(Run(completeFake, completeWithFindings, "--fail-on", "findings", "--json").Exit).IsEqualTo(1);
        await Assert.That(Run(completeFake, completeWithFindings, "--fail-on", "coverage", "--json").Exit).IsEqualTo(0);
        await Assert.That(Run(completeFake, completeWithFindings, "--require-complete", "--json").Exit).IsEqualTo(0);

        var completeEmpty = Package(("a.cs", ""));
        var empty = new FakeFrontEnd([], []);
        await Assert.That(Run(empty, completeEmpty, "--fail-on", "both", "--json").Exit).IsEqualTo(0);
    }

    [Test]
    public async Task SummaryAndLimitAndPath_ShapeTheListedFindings() {
        var directory = Package(("a.cs", ""), ("b.cs", ""));

        var summaryJson = JsonNode.Parse(Run(Fake(), directory, "--summary", "--json").Out)!;
        await Assert.That(summaryJson["findings"]!.AsArray().Count).IsEqualTo(0);
        await Assert.That(summaryJson["coverage"]!["entries"]!.AsArray().Count).IsEqualTo(0);
        await Assert.That(summaryJson["coverage"]!["summary"]!["entries"]!.GetValue<int>()).IsEqualTo(3);
        await Assert.That((int)summaryJson["summary"]!["matched"]!).IsEqualTo(3);
        await Assert.That(summaryJson["coverage"]!["summary"]!["topConstructs"]!.AsArray().Count).IsGreaterThan(0);

        var summaryText = Run(Fake(), directory, "--summary").Out;
        await Assert.That(summaryText).Contains("Findings: 3 matched, 3 found");
        await Assert.That(summaryText).DoesNotContain("\nEntries:");

        var limited = JsonNode.Parse(Run(Fake(), directory, "--limit", "1", "--json").Out)!;
        await Assert.That(limited["findings"]!.AsArray().Count).IsEqualTo(1);
        await Assert.That((int)limited["summary"]!["matched"]!).IsEqualTo(3);

        var filteredJson = JsonNode.Parse(Run(Fake(), directory, "--path", "b.cs", "--json").Out)!;
        await Assert.That(filteredJson["findings"]!.AsArray().Count).IsEqualTo(0);
        var filteredText = Run(Fake(), directory, "--path", "b.cs").Out;
        await Assert.That(filteredText).Contains("Findings: 0 matched, 3 found");
    }

    [Test]
    public async Task Signal_PresetSelectsSeverityAndTestProfile() {
        var directory = Package(("a.cs", ""));
        await Assert.That(LinesOf(Run(Fake(), directory, "--signal", "warning", "--json").Out)).IsEqualTo("5");
        await Assert.That(LinesOf(Run(Fake(), directory, "--signal", "hints", "--json").Out)).IsEqualTo("5 6");
        await Assert.That(LinesOf(Run(Fake(), directory, "--signal", "test", "--json").Out)).IsEqualTo("5");
        await Assert.That(LinesOf(Run(Fake(), directory, "--signal", "all", "--json").Out)).IsEqualTo("1 5 6");
    }

    [Test]
    public async Task AllowProjectEval_IsAcceptedForParityAndDocumented() {
        var directory = Package(("a.cs", "class C { }"));
        var run = Run(new FakeFrontEnd([], []), directory, "--allow-project-eval", "--json");
        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        await Assert.That(run.Err).IsEmpty();

        var help = new StringWriter();
        AnalyzeCommand.Create(new FakeFrontEnd([], [])).Parse(["--help"]).Invoke(new InvocationConfiguration {
            Output = help, Error = TextWriter.Null, EnableDefaultExceptionHandler = false,
        });
        await Assert.That(help.ToString()).Contains("--allow-project-eval");
        await Assert.That(help.ToString()).Contains("always evaluates a .csproj with MSBuild");
    }

    [Test]
    public async Task ProjectWarningOptions_ReachTheCompiler() {
        var directory = Package(("a.cs", "class C { void M() { int x; } }"));
        var corelib = typeof(object).Assembly.Location;
        string Project(string name, string warningOptions) =>
            $$"""
            <Project>
              <PropertyGroup>
                <OutputType>Library</OutputType>
                <LangVersion>preview</LangVersion>
                <Nullable>enable</Nullable>
                {{warningOptions}}
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="a.cs" />
                <ReferencePathWithRefAssemblies Include="{{corelib}}" />
              </ItemGroup>
              <Target Name="ResolveReferences" />
              <Target Name="FindReferenceAssembliesForReferences" />
            </Project>
            """;
        var suppressedPath = Path.Combine(directory, "Suppressed.csproj");
        await File.WriteAllTextAsync(suppressedPath, Project("Suppressed",
            "<TreatWarningsAsErrors>true</TreatWarningsAsErrors><NoWarn>0168</NoWarn>"));
        var evaluated = await ProjectEvaluation.RunAsync(suppressedPath, null, null, default);
        await Assert.That(evaluated.Options[RoslynCSharpFrontEnd.NoWarnOption]).IsEqualTo("0168");
        await Assert.That(evaluated.Options[RoslynCSharpFrontEnd.TreatWarningsAsErrorsOption]).IsEqualTo("true");

        var suppressed = RunAnalyze(suppressedPath);
        await Assert.That(suppressed.Exit).IsEqualTo(0).Because(suppressed.Err);
        await Assert.That(suppressed.Out).DoesNotContain("CS0168");

        var promotedPath = Path.Combine(directory, "Promoted.csproj");
        await File.WriteAllTextAsync(promotedPath, Project("Promoted",
            "<TreatWarningsAsErrors>true</TreatWarningsAsErrors>"));
        var promoted = RunAnalyze(promotedPath);
        await Assert.That(promoted.Exit).IsEqualTo(3).Because(promoted.Err);
        var json = JsonNode.Parse(promoted.Out)!;
        await Assert.That(json["coverage"]!["entries"]!.AsArray().Any(static entry =>
            (string?)entry!["kind"] == "DocumentHasErrors" && (string?)entry["code"] == "CS0168")).IsTrue()
            .Because(promoted.Out);
    }

    private static (int Exit, string Out, string Err) RunAnalyze(string path) {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = PolyApp.Run(["analyze", path, "--json"], TextReader.Null, false, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }
}
