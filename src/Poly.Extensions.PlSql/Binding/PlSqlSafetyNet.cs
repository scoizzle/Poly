using Poly.AbstractSyntax;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql.Syntax;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>
/// Every expression is in the tree the shared pass reads, and one without a type is NULL or has a ledger entry that says why.
/// An expression that breaks the rule is a defect of the binder, and this turns it into an entry, so that a conversion it
/// hides is never missed in silence.
/// </summary>
internal static class PlSqlSafetyNet {
    /// <summary>The entries for the expressions that are not under <paramref name="root"/>, and for those without a type that
    /// neither <paramref name="entries"/> nor their own declaration explains.</summary>
    public static IReadOnlyList<CoverageLedgerEntry> Check(Node root, IEnumerable<PlSqlOperand> operands, IEnumerable<CoverageLedgerEntry> entries) {
        var explained = entries.Where(static entry => entry.Span is not null).GroupBy(static entry => entry.Document!, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => new Explained(group), StringComparer.Ordinal);
        var missing = new HashSet<CoverageLedgerEntry>();
        var reached = NodesUnder(root);
        foreach (var operand in operands) {
            var isReached = reached.Contains(operand.Node.Id);
            if (isReached && operand is { IsNull: true } or { IsExplainedElsewhere: true } or { Type: not null and not PlSqlUnresolved })
                continue;
            var span = operand.Scope.Document.SpanOf(operand.Range);
            if (!isReached || !explained.TryGetValue(span.Document, out var found) || !found.Touches(span))
                missing.Add(new(PlSqlReason.Untyped.Kind, PlSqlReason.Untyped.Construct, PlSqlReason.Untyped.Code, span.Document, span, operand.Scope.Member));
        }
        return [.. missing];
    }

    private static HashSet<NodeId> NodesUnder(Node root) {
        var reached = new HashSet<NodeId>();
        var pending = new Stack<Node>([root]);
        while (pending.TryPop(out var node)) {
            if (reached.Add(node.Id))
                node.VisitChildren(pending.Push);
        }
        return reached;
    }

    /// <summary>The spans of one document's entries by start, each with the furthest end up to it.</summary>
    private sealed class Explained {
        private readonly List<(int Line, int Column)> _starts = [];
        private readonly List<(int Line, int Column)> _reach = [];

        public Explained(IEnumerable<CoverageLedgerEntry> entries) {
            var reach = (0, 0);
            foreach (var span in entries.Select(static entry => entry.Span!).OrderBy(static span => (span.Line, span.Column))) {
                var end = (span.EndLine, span.EndColumn);
                reach = end.CompareTo(reach) > 0 ? end : reach;
                _starts.Add((span.Line, span.Column));
                _reach.Add(reach);
            }
        }

        public bool Touches(SourceSpan span) {
            var at = _starts.BinarySearch((span.EndLine, span.EndColumn));
            // The last entry that starts at or before the end; several can start at one place.
            at = at < 0 ? ~at - 1 : at;
            while (at + 1 < _starts.Count && _starts[at + 1] == (span.EndLine, span.EndColumn))
                at++;
            return at >= 0 && _reach[at].CompareTo((span.Line, span.Column)) >= 0;
        }
    }
}
