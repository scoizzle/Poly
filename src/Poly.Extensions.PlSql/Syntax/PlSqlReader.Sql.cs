using static Poly.Extensions.PlSql.Syntax.PlSqlTokenKind;

namespace Poly.Extensions.PlSql.Syntax;

/// <summary>
/// SQL statements. One pass over a statement finds the parts that stay unread, each with its own entry, and marks them and the
/// few tokens whose meaning depends on their surroundings; the table then reads the statement around them. One that
/// it does not match to the semicolon is a single entry.
/// </summary>
internal sealed partial class PlSqlReader {
    private readonly record struct UnreadPart(TokenRange Range, PlSqlReason Reason);

    private PlSqlStatement? TryReadSql(PlSqlSqlKeyword keyword, int end) {
        if (keyword is not (PlSqlSqlKeyword.Select or PlSqlSqlKeyword.Insert or PlSqlSqlKeyword.Update or PlSqlSqlKeyword.Delete))
            return null;
        var kinds = new Dictionary<int, PlSqlTokenKind>();
        if (FindUnreadParts(keyword, end - 1, kinds) is not { } parts)
            return null;
        _window.Mark(kinds);
        var match = TryMatch("sql-statement", end);
        _window.Mark(null);
        if (match is null || match.Consumed != end - _pos)
            return null;
        var statement = PlSqlFold.SqlStatement(match);
        foreach (var part in parts) {
            Use(part.Range.Start, PlSqlTokenUse.Form);
            Skip(part.Range.End, part.Reason);
        }
        Use(end, PlSqlTokenUse.Form);
        return statement;
    }

    /// <summary>The unread parts of the statement up to <paramref name="end"/>, in order. Null when its text is not what Oracle
    /// sees, or when it has a part that would make what is around it wrong.</summary>
    private List<UnreadPart>? FindUnreadParts(PlSqlSqlKeyword keyword, int end, Dictionary<int, PlSqlTokenKind> kinds) {
        var parts = new List<UnreadPart>();
        var depth = 0;
        for (var i = _pos; i < end; i++) {
            var next = At(i + 1).Kind;
            switch (_tokens[i].Kind) {
                case Substitution or DirectiveIf or DirectiveError or DirectiveEnd or Directive or Unterminated or Unknown:
                    return null;
                case LeftParen when IsQuery(i):
                    // MULTISET would make the value a collection, so it is left to fail the match.
                    var start = At(i - 1) is var before && (before.Kind is Any or All or Cursor || before.IsWord("EXISTS") || before.IsWord("SOME")) ? i - 1 : i;
                    if (!Add(start, _partner[i] + 1, UnreadQuery, PlSqlReason.Subquery))
                        return null;
                    break;
                case LeftParen when next == Plus && At(i + 2).Kind == RightParen:
                    kinds[i] = OuterJoinMark;
                    i += 2;
                    break;
                case LeftParen: depth++; break;
                case RightParen: depth--; break;
                case PlSqlTokenKind.At:
                    // Its arguments are expressions of this statement, so only the name is unread.
                    if (!At(i + 1).IsName)
                        return null;
                    kinds[i] = RemoteMark;
                    var link = i + 2;
                    while (At(link).Kind == Dot && (At(link + 1).IsName || At(link + 1).IsReserved))
                        link += 2;
                    if (!Add(StartOfName(i - 1), link, kind: null, PlSqlReason.RemoteObject))
                        return null;
                    break;
                // Its groups for the totals have NULL in every column.
                case Identifier when depth == 0 && next == LeftParen && (_tokens[i].IsWord("ROLLUP") || _tokens[i].IsWord("CUBE") || _tokens[i].IsWord("SETS")):
                    return null;
                case Identifier when depth == 0 && keyword is PlSqlSqlKeyword.Select && _tokens[i].IsWord("BULK") && At(i + 1).IsWord("COLLECT"):
                    if (NextAtThisDepth(i, end, From) is not { } from || !Add(i, from, UnreadClause, PlSqlReason.BulkCollect))
                        return null;
                    break;
                case Identifier when depth == 0 && keyword is not PlSqlSqlKeyword.Select && (_tokens[i].IsWord("RETURNING") || _tokens[i].IsWord("RETURN"))
                    && next is not (Equal or Dot or Comma) && NextAtThisDepth(i, end, Into) is not null:
                    if (!Add(i, end, UnreadClause, PlSqlReason.Returning))
                        return null;
                    break;
                case Identifier or QuotedIdentifier when next == LeftParen && _partner[i + 1] > 0:
                    if (UnreadCall(i) is var (callEnd, reason)) {
                        if (!Add(StartOfName(i), callEnd, UnreadExpression, reason))
                            return null;
                    }
                    else if (At(i + 2).Kind is Distinct or Unique or All)
                        kinds[i + 2] = QuantifierMark;
                    else if (_tokens[i].IsWord("COUNT") && At(i + 2).Kind == Star)
                        kinds[i + 2] = AllRowsMark;
                    break;
            }

            bool Add(int start, int stop, PlSqlTokenKind? kind, PlSqlReason reason) {
                if (stop > end || start <= _pos || (parts.Count > 0 && start < parts[^1].Range.End))
                    return false;
                parts.Add(new(new(start, stop), reason));
                for (var at = start; kind is not null && at < stop; at++)
                    kinds[at] = at == start ? kind.Value : UnreadRest;
                i = stop - 1;
                return true;
            }
        }
        return parts;
    }

    /// <summary><c>(SELECT …)</c>, <c>(WITH …)</c>, or a set operation whose first query has parentheses of its own.</summary>
    private bool IsQuery(int open) => _partner[open] > open && QueryKeywordAt(open) is not null
        && (At(open + 1).Kind != LeftParen
            || NextAtThisDepth(open + 1, _partner[open], static token => token.Kind is Union or Intersect or Minus_ || token.IsWord("EXCEPT")) is not null);

    /// <summary>The first token of the kind up to <paramref name="end"/> that no parentheses from here on hold.</summary>
    private int? NextAtThisDepth(int start, int end, PlSqlTokenKind kind) => NextAtThisDepth(start, end, token => token.Kind == kind);

    private int? NextAtThisDepth(int start, int end, Func<PlSqlToken, bool> isIt) {
        for (var i = start; i < end; i = Math.Max(i, _partner[i]) + 1) {
            if (isIt(_tokens[i]))
                return i;
        }
        return null;
    }

    /// <summary>The first part of the dotted name that ends at <paramref name="index"/>.</summary>
    private int StartOfName(int index) {
        while (index > 1 && At(index - 1).Kind == Dot && At(index - 2).IsName)
            index -= 2;
        return index;
    }

    /// <summary>Where a call ends that has a clause the table does not read, and why; null for any other call.</summary>
    private (int End, PlSqlReason Reason)? UnreadCall(int name) {
        var end = _partner[name + 1] + 1;
        var after = end;
        // NTH_VALUE(a, 2) FROM LAST IGNORE NULLS OVER (…)
        if (At(after).Kind == From && (At(after + 1).IsWord("FIRST") || At(after + 1).IsWord("LAST")))
            after += 2;
        if ((At(after).IsWord("IGNORE") || At(after).IsWord("RESPECT")) && At(after + 1).IsWord("NULLS"))
            after += 2;
        var isOrdered = false;
        if (At(after).IsWord("WITHIN") && At(after + 1).Kind == Group)
            isOrdered = Closes(after + 2);
        else if (At(after).IsWord("KEEP"))
            isOrdered = Closes(after + 1);
        if (At(after).IsWord("OVER") && Closes(after + 1))
            return (after, PlSqlReason.AnalyticFunction);
        if (isOrdered)
            return (after, PlSqlReason.NotUnderstood("ordered aggregate"));
        // EXTRACT(YEAR FROM d), TRIM(LEADING '0' FROM s).
        return QueryKeywordAt(name + 2) is null && NextAtThisDepth(name + 2, end - 1, From) is not null
            ? (end, PlSqlReason.NotUnderstood("argument with FROM")) : null;

        bool Closes(int open) {
            if (At(open).Kind != LeftParen || _partner[open] < 0)
                return false;
            after = _partner[open] + 1;
            return true;
        }
    }
}
