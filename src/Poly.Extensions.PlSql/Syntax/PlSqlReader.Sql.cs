using static Poly.Extensions.PlSql.Syntax.PlSqlTokenKind;

using Match = Poly.Grammar.MatchResult<Poly.Extensions.PlSql.Syntax.PlSqlToken, Poly.Extensions.PlSql.Syntax.PlSqlTokenKind>;

namespace Poly.Extensions.PlSql.Syntax;

/// <summary>
/// SQL statements. One pass over a statement finds the parts that stay unread, each with its own entry, and marks them and the
/// few tokens whose meaning depends on their surroundings; the table then reads the statement around them. One that
/// it does not match to the semicolon is a single entry, and so is a subquery.
/// </summary>
internal sealed partial class PlSqlReader {
    private readonly record struct UnreadPart(TokenRange Range, PlSqlReason Reason);

    private PlSqlStatement? TryReadSql(PlSqlSqlKeyword keyword, int end) => keyword switch {
        PlSqlSqlKeyword.Select or PlSqlSqlKeyword.Insert or PlSqlSqlKeyword.Update or PlSqlSqlKeyword.Delete =>
            TakeSql("sql-statement", end, keyword) is { } match ? PlSqlFold.SqlStatement(match) : null,
        PlSqlSqlKeyword.Open or PlSqlSqlKeyword.Fetch or PlSqlSqlKeyword.Close =>
            TryMatch("cursor-statement", end) is { } match && match.Consumed == end - _pos ? PlSqlFold.CursorStatement(Form(match))
                : keyword is PlSqlSqlKeyword.Open && TakeSql("sql-statement", end, keyword) is { } open ? PlSqlFold.SqlStatement(open) : null,
        PlSqlSqlKeyword.With or PlSqlSqlKeyword.Merge or PlSqlSqlKeyword.ForAll or PlSqlSqlKeyword.CursorName => null,
    };

    /// <summary>Takes the SQL up to <paramref name="end"/>, each unread part of it as an entry. Null, and nothing taken, when the rule
    /// does not match all of it.</summary>
    private Match? TakeSql(string rule, int end, PlSqlSqlKeyword? keyword) {
        // Each query is found by a call for it, and the table would not read this many.
        if (FirstTooDeep(_pos) < end)
            return null;
        var kinds = new Dictionary<int, PlSqlTokenKind>();
        if (FindUnreadParts(keyword, _pos, end, kinds) is not { } parts || MatchMarked(rule, _pos, end, kinds) is not { } match)
            return null;
        foreach (var part in parts) {
            Use(part.Range.Start, PlSqlTokenUse.Form);
            Skip(part.Range.End, part.Reason);
        }
        Use(end, PlSqlTokenUse.Form);
        return match;
    }

    private Match? MatchMarked(string rule, int start, int end, Dictionary<int, PlSqlTokenKind> kinds) {
        _window.Mark(kinds);
        var match = TryMatch(rule, start, end);
        _window.Mark(null);
        return match?.Consumed == end - start ? match : null;
    }

    /// <summary>The unread parts of a statement or a query, in order. Null when its text is not what Oracle
    /// sees, or when it has a part that would make what is around it wrong.</summary>
    /// <param name="keyword">What the statement starts with; null for a query inside one.</param>
    /// <param name="first">Its first token.</param>
    /// <param name="end">One past its last.</param>
    /// <param name="kinds">Gets the marks.</param>
    private List<UnreadPart>? FindUnreadParts(PlSqlSqlKeyword? keyword, int first, int end, Dictionary<int, PlSqlTokenKind> kinds) {
        var parts = new List<UnreadPart>();
        var depth = 0;
        var isReturning = false;
        for (var i = first; i < end; i++) {
            var next = At(i + 1).Kind;
            switch (_tokens[i].Kind) {
                case Substitution or DirectiveIf or DirectiveError or DirectiveEnd or Directive or Unterminated or Unknown:
                    return null;
                case LeftParen when IsQuery(i):
                    // MULTISET would make the value a collection, so it is left to fail the match.
                    var start = At(i - 1).Kind is Cursor ? i - 1 : i;
                    if (start == i && FindPartsOfQuery(i, kinds) is { } inside) {
                        kinds[i] = QueryMark;
                        parts.AddRange(inside);
                        i = _partner[i];
                    }
                    else if (!Add(start, _partner[i] + 1, UnreadQuery, ReasonForSql(start, _partner[i] + 1, keyword: null)))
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
                    kinds[i] = BulkMark;
                    break;
                case Identifier when depth == 0 && !isReturning && keyword is PlSqlSqlKeyword.Insert or PlSqlSqlKeyword.Update or PlSqlSqlKeyword.Delete
                    && (_tokens[i].IsWord("RETURNING") || _tokens[i].IsWord("RETURN")) && next is not (Equal or Dot or Comma) && NextAtThisDepth(i, end, Into) is not null:
                    kinds[i] = ReturningMark;
                    isReturning = true;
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
                if (stop > end || start <= first || (parts.Count > 0 && start < parts[^1].Range.End))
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

    /// <summary>The unread parts of the query in the parentheses, with its marks added to <paramref name="kinds"/>; null when the
    /// table does not read it.</summary>
    private List<UnreadPart>? FindPartsOfQuery(int open, Dictionary<int, PlSqlTokenKind> kinds) {
        var inside = new Dictionary<int, PlSqlTokenKind>();
        if (FindUnreadParts(keyword: null, open + 1, _partner[open], inside) is not { } parts || MatchMarked("query", open + 1, _partner[open], inside) is null)
            return null;
        foreach (var (index, kind) in inside)
            kinds.Add(index, kind);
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
