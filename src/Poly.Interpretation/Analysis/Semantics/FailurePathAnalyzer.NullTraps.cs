using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;

namespace Poly.Interpretation.Analysis.Semantics;

internal sealed partial class FailurePathAnalyzer {
    private static void AnalyzeNullTrapNode(
        AnalysisContext context, Node node, FailurePathWalk walk, IFailurePathRules rules) {
        var anySupported = false;
        foreach (var candidate in NullTrapRules.All) {
            if (rules.Supports(candidate.Kind)) {
                anySupported = true;
                break;
            }
        }
        if (!anySupported)
            return;
        var ancestors = walk.Ancestors.ToArray();
        var matchContext = new PatternMatchContext(context, ancestors, walk.Parent) {
            UnknownNullability = (site, construct) => walk.NullabilityCoverage.Add(
                new NullabilityCoverageSite(site, construct, NullTrapRules.UnknownNullabilityCode)),
        };
        foreach (var rule in NullTrapRules.All) {
            if (!rules.Supports(rule.Kind))
                continue;
            var bindings = new PatternBindings();
            if (!rule.Pattern.Match(node, matchContext, bindings))
                continue;
            if (rule.Evaluate(matchContext, node, bindings) is not { } verdict)
                continue;
            var metadata = new FailurePathMetadata(
                node, rule.Kind, rule.Site, rule.Category, verdict.Severity, rule.Code, verdict.Message,
                Handler: null, FailurePropagation.Unknown, new FailureCrossing(false), FailurePathTraits.None) {
                Caller = walk.CurrentCallableId,
            };
            RecordFinding(context, node, walk, metadata);
        }
    }
}
