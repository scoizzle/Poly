using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;

namespace Poly.Tests.TestHelpers;

/// <summary>Assertions for the removed operation <c>bind</c> form (<c>DMCON029</c>).</summary>
public static class OperationBindRemoval {
    public static IReadOnlyList<Diagnostic> Errors(IEnumerable<Diagnostic> diagnostics) =>
        diagnostics.Where(d => d.Code == DomainModelDiagnosticCodes.ContractOperationBindRemoved && d.Severity == DiagnosticSeverity.Error).ToList();

    public static async Task AssertRemoved(IEnumerable<Diagnostic> diagnostics, int count = 1) {
        var all = diagnostics.ToList();
        var errors = Errors(all);
        await Assert.That(errors.Count).IsEqualTo(count);
        await Assert.That(errors.All(d =>
            d.Message.Contains("bind", StringComparison.Ordinal)
            && d.Message.Contains("removed", StringComparison.Ordinal)
            && d.Message.Contains("invoke", StringComparison.Ordinal)
            && d.Message.Contains("relationship", StringComparison.Ordinal)
            && d.Message.Contains("<Entity>Ref", StringComparison.Ordinal))).IsTrue();
        await Assert.That(all.Any(d =>
            d.Code == "DMCON021")).IsFalse();
    }
}
