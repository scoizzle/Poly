using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Libraries.Http;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Storage.Sqlite;

namespace Poly.Tests.TestHelpers;

/// <summary>
/// The maintained sample corpus (the live probes and the demo; the archive is left out: it is not maintained),
/// walked once per test run: each sample is analysed, emitted, and its emitted files compiled in one
/// CSharpCompilation with warnings as errors. <c>VmAnalyzerReportTests</c> reads the VM analysis Emit ran and
/// <c>SampleRoslynGateTests</c> the compile, from the same walk.
/// </summary>
public static class MaintainedSamples {
    /// <summary>
    /// One sample. <paramref name="Outcome"/> is <c>domain has Errors</c>, <c>load failed: …</c>, or the VM analysis
    /// verdict (<c>VM Errors</c>, <c>VM Warnings</c>, <c>VM clean</c>); <paramref name="Diagnostics"/> is every
    /// reason the sample's emitted files are not clean C#, empty when they compile without a warning.
    /// </summary>
    public sealed record Sample(
        string Path, string Outcome, int VmErrors, int VmWarnings, string VmErrorMessages, string[] Diagnostics);

    private static readonly LibraryCatalog Catalog = TestCatalogs.Core
        .With(new SqliteLibrary())
        .With(new HttpLibrary());

    private static readonly string[] Seed = [.. LibraryCatalog.ProductAuthoring, "sqlite"];

    private static readonly string[] SampleRoots = ["docs/probes", "demo/live"];

    private static readonly Lazy<IReadOnlyList<Sample>> Walked = new(() => [.. Paths().Select(Measure)]);

    /// <summary>Every sample, measured once.</summary>
    public static IReadOnlyList<Sample> All => Walked.Value;

    /// <summary>Every <c>*.poly</c> under the sample roots, repo-relative, in ordinal order.</summary>
    public static IEnumerable<string> Paths() =>
        SampleRoots
            .Select(r => Path.Combine(GoldenDomains.RepoRoot, r))
            .Where(Directory.Exists)
            .SelectMany(dir => Directory.EnumerateFiles(dir, "*.poly", SearchOption.AllDirectories))
            .Select(path => Path.GetRelativePath(GoldenDomains.RepoRoot, path).Replace('\\', '/'))
            .Order(StringComparer.Ordinal);

    private static Sample Measure(string relativePath) {
        try {
            var poly = File.ReadAllText(Path.Combine(GoldenDomains.RepoRoot, relativePath));
            var session = DomainSession.ForSource(DslFrontEnd.Instance, poly, Seed, Catalog);
            var changes = DomainCompilation.WithSeed(new PolyDslParser(poly, session).Parse(), Seed);
            var outcome = new DomainEvolution(TestCatalogs.Core, new Domain("_", [])).ApplyAndAnalyze(changes, session: session);
            // Not Succeeded covers domain analysis Errors and a change that failed to apply.
            if (!outcome.Succeeded) {
                return new Sample(relativePath, "domain has Errors", 0, 0, "", [$"domain has Errors: {string.Join("; ", outcome.Analysis.Diagnostics
                    .Where(d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error)
                    .Select(d => d.Message))}"]);
            }

            // Emit runs the VM analysis of the lowered module and registers its report, also when it refuses the module.
            IReadOnlyList<(string FileName, string Source)>? files = null;
            string? refused = null;
            try {
                files = session.Emit(outcome.Root, outcome.Analysis.RequireClean());
            }
            catch (InvalidOperationException ex) {
                refused = ex.Message;
            }
            if (session.ArtifactCatalog.Find(ArtifactId.Create([outcome.Root.Name], "vm-analysis-report"))?.Payload
                is not AnalysisReport report)
                return new Sample(relativePath, $"load failed: Emit refused before VM analysis: {refused}", 0, 0, "", [$"Emit refused: {refused}"]);

            var errors = report.Findings.Count(f => f.Severity == DiagnosticSeverity.Error);
            var warnings = report.Findings.Count(f => f.Severity == DiagnosticSeverity.Warning);
            var errorMessages = string.Join(" | ", report.Findings
                .Where(f => f.Severity == DiagnosticSeverity.Error)
                .Select(f => f.Message)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal));
            var verdict = errors > 0 ? "VM Errors" : warnings > 0 ? "VM Warnings" : "VM clean";

            string[] diagnostics = refused is not null ? [$"Emit refused: {refused}"]
                : files!.Count == 0 ? ["Emit produced no files."]
                : [.. ExportedCSharp.CompileWithWarningsAsErrors(
                        "Sample_" + Path.GetFileNameWithoutExtension(relativePath), files)
                    .Select(d => d.ToString())];
            return new Sample(relativePath, verdict, errors, warnings, errorMessages, diagnostics);
        }
        catch (Exception ex) {
            // A walk keeps going: the failure shows in this sample's row.
            return new Sample(relativePath, $"load failed: {ex.GetType().Name}", 0, 0, "", [$"load failed: {ex.GetType().Name}: {ex.Message}"]);
        }
    }
}
