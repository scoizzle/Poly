namespace Poly.Tests.DomainModeling.Compile;

/// <summary>
/// Fails closed at the Roslyn boundary: every maintained non-invalid sample's
/// emitted files compile in one CSharpCompilation with warnings-as-errors
/// (0 errors, 0 warnings). Domain-analysis validity is a precondition, already
/// pinned by <see cref="VmAnalyzerReportTests.MaintainedNonInvalidSamples_AreVmClean"/>.
/// The corpus is walked once, in <see cref="MaintainedSamples"/>, for both.
/// </summary>
public sealed class SampleRoslynGateTests {
    // Invalid by design: the domain analyzer rejects these. The same list is in
    // VmAnalyzerReportTests and ParityTests.
    private static readonly string[] InvalidByDesign = [
        "nested-invoke-type-mismatch.poly",
        "restaurant.poly",
    ];

    [Test]
    public async Task MaintainedSamples_CompileWithWarningsAsErrors() {
        var notClean = MaintainedSamples.All
            .Where(r => !InvalidByDesign.Contains(Path.GetFileName(r.Path), StringComparer.Ordinal))
            .Where(r => r.Diagnostics.Length > 0)
            .Select(r => $"{r.Path}: {string.Join(" | ", r.Diagnostics)}")
            .ToArray();

        await Assert.That(notClean).IsEmpty();
        await Assert.That(MaintainedSamples.All.Count).IsGreaterThanOrEqualTo(10);
    }
}
