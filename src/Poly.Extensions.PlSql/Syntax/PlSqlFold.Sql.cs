using System.Collections.Immutable;

using Match = Poly.Grammar.MatchResult<Poly.Extensions.PlSql.Syntax.PlSqlToken, Poly.Extensions.PlSql.Syntax.PlSqlTokenKind>;

namespace Poly.Extensions.PlSql.Syntax;

/// <summary>The SQL statements.</summary>
internal static partial class PlSqlFold {
    private static PlSqlUnreadExpression Unread(Match match) => new(RangeOf(match));

    public static PlSqlStatement SqlStatement(Match match) {
        var range = RangeOf(match);
        if (match.PatternName == "select-into")
            return new PlSqlSelectInto(range, Query(match.Children[0]));
        if (match.PatternName == "open-for")
            return new PlSqlOpenFor(range, Expression(match.Children[0]), WholeQuery(match.Children[1]));
        var table = Table(Child(match, "table"));
        var where = Find(match, "dml-where");
        var condition = where is { PatternName: "where" } ? ExpressionIn(where) : null;
        var currentOf = where is { PatternName: "current" } ? QualifiedName(Child(where, "qualified-name")) : null;
        var returning = Optional(match, "returning", static clause =>
            new PlSqlReturning(RangeOf(clause), List(clause, "sum", "next-sum", Expression), Into(Child(clause, "into"))));
        return match.PatternName switch {
            "insert-values" => new PlSqlInsert(range, table, Columns(match), List(Child(match, "value-list"), "column-value", "next-column-value", ColumnValue), Record: null, Query: null, returning),
            "insert-record" => new PlSqlInsert(range, table, [], Values: null, Expression(Child(match, "designator")), Query: null, returning),
            "insert-query" => new PlSqlInsert(range, table, Columns(match), Values: null, Record: null, WholeQuery(Child(match, "whole-query")), Returning: null),
            "update" => new PlSqlUpdate(range, table, List(match, "set", "next-set", SetClause), Record: null, condition, currentOf, returning),
            "update-row" => new PlSqlUpdate(range, table, [], Expression(Child(match, "designator")), condition, currentOf, returning),
            "delete" => new PlSqlDelete(range, table, condition, currentOf, returning),
            _ => throw Unknown(match),
        };
    }

    public static PlSqlStatement CursorStatement(Match match) {
        var range = RangeOf(match);
        var cursor = Expression(match.Children[0]);
        return match.PatternName switch {
            "open" => new PlSqlOpen(range, cursor),
            "fetch" => new PlSqlFetch(range, cursor, Into(Child(match, "into")), Optional(match, "limit", static limit => Expression(limit.Children[0]))),
            "close" => new PlSqlClose(range, cursor),
            _ => throw Unknown(match),
        };
    }

    /// <summary>A FORALL whose range and statement are still those of its head and an unread one.</summary>
    public static PlSqlForAll ForAllHead(Match match) {
        var bounds = Child(match, "forall-bounds");
        var (low, high) = (Find(bounds, "bounds") ?? Find(bounds, "between-bounds")) is { } between ? Bounds(between) : ((PlSqlExpression?)null, null);
        var range = RangeOf(match);
        return new(range, NameIn(match), bounds.PatternName switch {
            "range" => PlSqlForAllKind.Range,
            "indices" => PlSqlForAllKind.IndicesOf,
            "values" => PlSqlForAllKind.ValuesOf,
            _ => throw Unknown(bounds),
        }, Optional(bounds, "designator", Expression), low, high, new PlSqlUnreadStatement(range));
    }

    /// <summary>A query, whatever parentheses are around it.</summary>
    public static PlSqlQuery WholeQuery(Match match) {
        while (match.RuleName == "whole-query")
            match = match.Children[0];
        return Query(match);
    }

    private static PlSqlExpression Subquery(Match match) => match.PatternName switch {
        "query" => new PlSqlSubquery(RangeOf(match), Query(match.Children[0])),
        "unread" => Unread(match.Children[0]),
        "nested" => Subquery(match.Children[0]),
        _ => throw Unknown(match),
    };

    private static ImmutableArray<PlSqlQualifiedName> Columns(Match match) =>
        Find(match, "column-list") is { } list ? List(list, "qualified-name", "next-column", QualifiedName) : [];

    private static PlSqlExpression ColumnValue(Match match) =>
        match.PatternName == "default" ? new PlSqlDefaultValue(RangeOf(match)) : Expression(match.Children[0]);

    private static PlSqlSetClause SetClause(Match match) => match.PatternName switch {
        "column" => new(RangeOf(match), [QualifiedName(match.Children[0])], ColumnValue(match.Children[1])),
        "columns" => new(RangeOf(match), Columns(match), Subquery(match.Children[1])),
        _ => throw Unknown(match),
    };

    private static PlSqlQuery Query(Match match) {
        var rest = Child(match, "query-rest");
        return new(RangeOf(match), List(Child(match, "select-list"), "select-item", "next-select-item", SelectItem), Optional(match, "into", Into),
            List(rest, "table-tree", "next-table-tree", TableTree), Optional(rest, "where", ExpressionIn),
            Find(rest, "group-by") is { } group ? List(group, "sum", "next-sum", Expression) : [], Optional(rest, "having", ExpressionIn),
            Find(rest, "order-by") is { } order ? List(order, "order-item", "next-order-item", static item => Expression(item.Children[0])) : [],
            Optional(rest, "for-update", ForUpdate));
    }

    private static PlSqlSelectItem SelectItem(Match match) => match.PatternName switch {
        "all" => new(RangeOf(match), Value: null, Qualifier: null, Alias: null),
        "all-of-table" => new(RangeOf(match), Value: null, QualifiedName(match.Children[0]), Alias: null),
        "value" => new(RangeOf(match), Expression(match.Children[0]), Qualifier: null, Optional(match, "alias", NameIn)),
        _ => throw Unknown(match),
    };

    private static PlSqlForUpdate ForUpdate(Match match) => new(RangeOf(match),
        Find(match, "lock-columns") is { } columns ? List(columns, "qualified-name", "next-column", QualifiedName) : [],
        Find(match, "lock-wait") is { PatternName: "wait", Tokens: [_, var seconds] } ? new PlSqlNumberLiteral(new(seconds.Index, seconds.Index + 1), seconds.Text.ToString()) : null);

    private static PlSqlTableTree TableTree(Match match) =>
        new(RangeOf(match), Table(match.Children[0]), [.. match.Children.Skip(1).Select(static join => new PlSqlJoin(RangeOf(join), JoinKind(join), Table(Child(join, "table")),
            Optional(join, "expression", Expression), List(join, "name", "next-name", Name)))]);

    private static PlSqlJoinKind JoinKind(Match join) => join.PatternName == "cross" ? PlSqlJoinKind.Cross : Find(join, "join-kind")?.PatternName switch {
        null or "inner" => PlSqlJoinKind.Inner,
        "left" => PlSqlJoinKind.Left,
        "right" => PlSqlJoinKind.Right,
        "full" => PlSqlJoinKind.Full,
        _ => throw Unknown(join),
    };

    private static PlSqlTable Table(Match match) {
        var isRemote = match.PatternName == "remote";
        return new(RangeOf(match), QualifiedName(isRemote ? match.Children[0].Children[0] : match.Children[0]), isRemote, Optional(match, "partition", NameIn),
            Optional(match, "sample", static sample => Expression(Child(sample, "sum"))), Optional(match, "table-alias", Name));
    }
}
