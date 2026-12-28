using System.Collections.Immutable;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// A copy the platform's reader found between two entity properties, as dotted
/// <c>Entity.Property</c> paths. The existing assign checks run over it; it lowers nothing.
/// </summary>
public sealed record ObservedFlow(string SourcePath, string TargetPath);

/// <summary>
/// Acknowledges one diagnostic an <see cref="ObservedFlow"/> check emitted: <see cref="Code"/> plus
/// the finding's <see cref="ElementPath"/> (<c>Domain/Entity/Property</c>). A matching allowance
/// downgrades that diagnostic to a warning, except DMEFF014: a nullable-to-required copy is cleared
/// only by a provable guard, and an allowance naming it is DMALW002. <see cref="ProvenanceIds"/> are
/// the platform's ids, required and non-blank; the engine does not interpret them.
/// </summary>
public sealed record DiagnosticAllowance(
    string Code,
    string ElementPath,
    IReadOnlyList<string> ProvenanceIds);

/// <summary>Allowances a flow diagnostic matched during this analysis; read by the unused check.</summary>
internal sealed record AllowanceLedger(
    ImmutableHashSet<DiagnosticAllowance> Consumed,
    ImmutableHashSet<string> NullabilityPaths) : IAnalysisMetadata {
    private static readonly AllowanceLedger Empty = new(
        ImmutableHashSet.Create<DiagnosticAllowance>(ReferenceEqualityComparer.Instance),
        ImmutableHashSet.Create<string>(StringComparer.Ordinal));

    public static void Update(AnalysisContext context, Domain domain, Func<AllowanceLedger, AllowanceLedger> change) =>
        context.SetMetadata(domain, change(context.GetMetadata<AllowanceLedger>(domain) ?? Empty));
}

/// <summary>
/// What the flow arms (<see cref="EffectAnalyzer"/>, <see cref="ExpressionTypeAnalyzer"/>) and the
/// contract arm (<see cref="ContractIntegrationAnalyzer"/>) share: path resolution, the allowance
/// lookup that picks a finding's severity, and the unused-allowance check. The compatibility
/// decisions stay in those analyzers.
/// </summary>
internal static class ObservedFlowChecks {
    /// <summary>Exactly two segments, the owner an Entity.</summary>
    public static (Entity Entity, Property Property)? Resolve(
        Domain domain, string? path, INodeMetadataProvider? analysis = null) {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        var parts = path.Split('.');
        if (parts.Length != 2)
            return null;
        var entity = domain.Types.OfType<Entity>().FirstOrDefault(e => e.Name == parts[0]);
        if (entity is null || !DirectRelationshipFacts.TryGetProperty(domain, entity, parts[1], analysis, out var property))
            return null;
        return (entity, property);
    }

    /// <summary>
    /// Warning when an acknowledged allowance matches <paramref name="code"/> and the target
    /// property's element path, else Error. A match is recorded so it is not reported unused.
    /// DMEFF014 is never downgraded and never consumes an allowance.
    /// </summary>
    public static DiagnosticSeverity SeverityFor(
        AnalysisContext context, Domain domain, Property target, string code) {
        if (string.Equals(code, DomainModelDiagnosticCodes.ObservedFlowNullability, StringComparison.Ordinal))
            return DiagnosticSeverity.Error;
        return DiagnosticAllowanceMatch.TryConsume(context, domain, target, code)
            ? DiagnosticSeverity.Warning
            : DiagnosticSeverity.Error;
    }

    /// <summary>Records the element path of a DMEFF014 finding so an allowance naming it is DMALW002.</summary>
    public static void NoteNullabilityFinding(AnalysisContext context, Domain domain, Node finding) {
        var path = DomainElementPath.Resolve(domain, finding);
        if (path is not null)
            AllowanceLedger.Update(context, domain, ledger => ledger with { NullabilityPaths = ledger.NullabilityPaths.Add(path) });
    }

    /// <summary>
    /// DMALW001 for each allowance no analysis arm consumed, or DMALW002 when it names a
    /// DMEFF014 finding that was reported. Run after the flow and contract arms.
    /// </summary>
    public static void ReportUnusedAllowances(AnalysisContext context, Domain domain) {
        var allowances = RuntimeAnalysisCache.Session(domain).DiagnosticAllowances;
        if (allowances.Count == 0)
            return;
        var ledger = context.GetMetadata<AllowanceLedger>(domain);
        var consumed = ledger?.Consumed;
        foreach (var allowance in allowances) {
            if (consumed is not null && consumed.Contains(allowance))
                continue;
            if (string.Equals(allowance.Code, DomainModelDiagnosticCodes.ObservedFlowNullability, StringComparison.Ordinal)
                && ledger is not null && ledger.NullabilityPaths.Contains(allowance.ElementPath)) {
                context.ReportError(
                    domain,
                    $"Diagnostic allowance '{allowance.Code}' at '{allowance.ElementPath}' cannot acknowledge a " +
                    "nullable-to-required copy. Guard the copy with an if, a require, or a stage require, " +
                    "or make the target optional.",
                    DomainModelDiagnosticCodes.UnacknowledgeableAllowance);
                continue;
            }
            var why = IsAcknowledged(allowance)
                ? "no diagnostic with that code was reported at that element path"
                : "it carries no non-blank provenance ids";
            context.ReportError(
                domain,
                $"Diagnostic allowance '{allowance.Code}' at '{allowance.ElementPath}' acknowledges nothing: {why}.",
                DomainModelDiagnosticCodes.UnusedDiagnosticAllowance);
        }
    }

    internal static bool IsAcknowledged(DiagnosticAllowance allowance) =>
        allowance.ProvenanceIds is { Count: > 0 } ids && ids.All(id => !string.IsNullOrWhiteSpace(id));
}

/// <summary>
/// The one allowance-match rule: exact code, the finding's element path, and non-blank provenance
/// ids. A match is recorded in <see cref="AllowanceLedger"/> so the unused check does not report
/// it. Code-agnostic by design: each arm asks only about the codes it owns and keeps its own
/// code-specific rules outside this predicate.
/// </summary>
internal static class DiagnosticAllowanceMatch {
    public static bool TryConsume(AnalysisContext context, Domain domain, Node finding, string code) {
        var allowances = RuntimeAnalysisCache.Session(domain).DiagnosticAllowances;
        if (allowances.Count == 0)
            return false;
        var path = DomainElementPath.Resolve(domain, finding);
        foreach (var allowance in allowances) {
            if (!string.Equals(allowance.Code, code, StringComparison.Ordinal)
                || !string.Equals(allowance.ElementPath, path, StringComparison.Ordinal)
                || !ObservedFlowChecks.IsAcknowledged(allowance))
                continue;
            AllowanceLedger.Update(context, domain, ledger => ledger with { Consumed = ledger.Consumed.Add(allowance) });
            return true;
        }
        return false;
    }
}