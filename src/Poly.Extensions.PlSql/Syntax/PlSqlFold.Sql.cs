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
        var table = Table(Child(match, "table"));
        var where = Find(match, "dml-where");
        var condition = where is { PatternName: "where" } ? ExpressionIn(where) : null;
        var currentOf = where is { PatternName: "current" } ? QualifiedName(Child(where, "qualified-name")) : null;
        return match.PatternName switch {
            "insert-values" => new PlSqlInsert(range, table, Columns(match), List(Child(match, "value-list"), "column-value", "next-column-value", ColumnValue), Record: null, Query: null),
            "insert-record" => new PlSqlInsert(range, table, [], Values: null, Expression(Child(match, "designator")), Query: null),
            "insert-query" => new PlSqlInsert(range, table, Columns(match), Values: null, Record: null, Query(Child(match, "query"))),
            "update" => new PlSqlUpdate(range, table, List(match, "set", "next-set", SetClause), Record: null, condition, currentOf),
            "update-row" => new PlSqlUpdate(range, table, [], Expression(Child(match, "designator")), condition, currentOf),
            "delete" => new PlSqlDelete(range, table, condition, currentOf),
            _ => throw Unknown(match),
        };
    }

    private static ImmutableArray<PlSqlQualifiedName> Columns(Match match) =>
        Find(match, "column-list") is { } list ? List(list, "qualified-name", "next-column", QualifiedName) : [];

    private static PlSqlExpression ColumnValue(Match match) =>
        match.PatternName == "default" ? new PlSqlDefaultValue(RangeOf(match)) : Expression(match.Children[0]);

    private static PlSqlSetClause SetClause(Match match) => match.PatternName switch {
        "column" => new(RangeOf(match), [QualifiedName(match.Children[0])], ColumnValue(match.Children[1])),
        "columns" => new(RangeOf(match), Columns(match), Unread(match.Children[1])),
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
