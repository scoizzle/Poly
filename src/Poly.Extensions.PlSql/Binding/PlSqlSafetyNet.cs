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
        var explained = ByDocument(entries);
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

    /// <summary>The entries for the expressions that the lowering did not take, unless one of <paramref name="entries"/> covers them.</summary>
    public static IReadOnlyList<CoverageLedgerEntry> CheckVisited(
        IEnumerable<PlSqlDocument> documents, IReadOnlySet<PlSqlSyntax> visited, IEnumerable<CoverageLedgerEntry> entries) {
        var explained = ByDocument(entries);
        var missing = new List<CoverageLedgerEntry>();
        foreach (var document in documents) {
            var pending = new Stack<PlSqlSyntax>(document.Units);
            while (pending.TryPop(out var form)) {
                foreach (var child in PlSqlTokenAccount.ChildrenOf(form))
                    pending.Push(child);
                if (form is not PlSqlExpression || visited.Contains(form))
                    continue;
                var span = document.SpanOf(form.Range);
                if (!explained.TryGetValue(span.Document, out var found) || !found.Covers(span))
                    missing.Add(new(PlSqlReason.Untyped.Kind, PlSqlReason.Untyped.Construct, PlSqlReason.Untyped.Code, span.Document, span, Member: null));
            }
        }
        return missing;
    }

    private static Dictionary<string, Explained> ByDocument(IEnumerable<CoverageLedgerEntry> entries) =>
        entries.Where(static entry => entry.Span is not null).GroupBy(static entry => entry.Document!, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => new Explained(group), StringComparer.Ordinal);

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

        public bool Touches(SourceSpan span) => Reaches((span.EndLine, span.EndColumn), (span.Line, span.Column));

        public bool Covers(SourceSpan span) => Reaches((span.Line, span.Column), (span.EndLine, span.EndColumn));

        /// <summary>Whether one entry starts at or before <paramref name="start"/> and ends at or after <paramref name="end"/>.</summary>
        private bool Reaches((int Line, int Column) start, (int Line, int Column) end) {
            var at = _starts.BinarySearch(start);
            // The last of them; several can start at one place.
            at = at < 0 ? ~at - 1 : at;
            while (at + 1 < _starts.Count && _starts[at + 1] == start)
                at++;
            return at >= 0 && _reach[at].CompareTo(end) >= 0;
        }
    }
}
