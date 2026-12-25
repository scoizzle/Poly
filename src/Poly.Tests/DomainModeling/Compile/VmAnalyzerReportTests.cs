namespace Poly.Tests.DomainModeling.Compile;

/// <summary>
/// Pins that every maintained non-invalid sample domain is VM-clean: VM analysis
/// reports 0 Errors and 0 Warnings. The two invalid-by-design probes still fail
/// domain analysis. <see cref="ReportVmAnalysis"/> prints the table and asserts nothing, so it is
/// <c>[Explicit]</c>: run it by name with <c>--output Detailed</c>. The corpus is
/// walked once, in <see cref="MaintainedSamples"/>, with <see cref="SampleRoslynGateTests"/>.
/// </summary>
public sealed class VmAnalyzerReportTests {
    // Invalid by design: the domain analyzer rejects these. The same list is in ParityTests.
    private static readonly string[] InvalidProbes = [
        "nested-invoke-type-mismatch.poly",
        "restaurant.poly",
    ];

    // Rejected by domain analysis (not just VM analysis). restaurant.poly stores a
    // domain `value` type as an entity property (DMSTR006).
    private static readonly string[] DomainErrorSamples = [
        "docs/probes/dogfood/nested-invoke-type-mismatch.poly",
        "docs/probes/scratch-2026-10-14/restaurant.poly",
    ];

    [Test]
    public async Task SampleDomains_FindsTheSamples() =>
        await Assert.That(MaintainedSamples.Paths().Count()).IsGreaterThanOrEqualTo(10);

    [Test]
    public async Task MaintainedNonInvalidSamples_AreVmClean() {
        var rows = MaintainedSamples.All;
        var invalid = DomainErrorSamples.ToHashSet(StringComparer.Ordinal);
        var notClean = rows
            .Where(r => !invalid.Contains(r.Path))
            .Where(r => r.Outcome != "VM clean")
            .Select(r => $"{r.Path}: {r.Outcome} (errors {r.VmErrors}, warnings {r.VmWarnings}) [{r.VmErrorMessages}]")
            .ToArray();

        await Assert.That(notClean).IsEmpty();
        await Assert.That(rows.Where(r => invalid.Contains(r.Path)).All(r => r.Outcome == "domain has Errors")).IsTrue();
    }

    [Test]
    [Explicit]
    public void ReportVmAnalysis() {
        var rows = MaintainedSamples.All;

        Console.WriteLine("VM analyzer over sample domains");
        Console.WriteLine("| domain | outcome | VM errors | VM warnings | distinct errors |");
        Console.WriteLine("|---|---|---|---|---|");
        foreach (var r in rows) {
            var label = InvalidProbes.Contains(Path.GetFileName(r.Path))
                ? r.Path + " (invalid by design)"
                : r.Path;
            Console.WriteLine($"| {label} | {r.Outcome} | {r.VmErrors} | {r.VmWarnings} | {r.VmErrorMessages} |");
        }
        Console.WriteLine();
        Console.WriteLine($"sample domains: {rows.Count}");
        foreach (var group in rows.GroupBy(r => r.Outcome).OrderBy(g => g.Key, StringComparer.Ordinal))
            Console.WriteLine($"  {group.Key}: {group.Count()}");
    }
}
