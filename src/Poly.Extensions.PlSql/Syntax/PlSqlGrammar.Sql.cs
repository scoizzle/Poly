using Poly.Grammar;

using static Poly.Extensions.PlSql.Syntax.PlSqlTokenKind;

namespace Poly.Extensions.PlSql.Syntax;

/// <summary>
/// SQL statements, queries and what works with cursors. A value in SQL is a sum: 19c has no truth value that a statement can select or
/// store. A form with no row here (<see cref="PlSqlReason.UnreadSql"/>) fails the match, which must reach the end of its text.
/// </summary>
internal static partial class PlSqlGrammar {
    private static void DefineSql(GrammarBuilder<PlSqlToken, PlSqlTokenKind> table) {
        table.Define("unread-query").Pattern("unread").Kind(UnreadQuery).Repeat("unread-rest").Commit();
        table.Define("unread-expression").Pattern("unread").Kind(UnreadExpression).Repeat("unread-rest").Commit();
        table.Define("unread-rest").Pattern("rest").Kind(UnreadRest).Commit();
        table.Define("remote").Pattern("remote").Ref("qualified-name").Kind(RemoteMark).Ref("qualified-name").Commit();
        DefineQuery(table);
        DefineTables(table);
        DefineCursorStatements(table);

        table.Define("sql-statement")
            .Pattern("select-into").Ref("select-into").Kind(Semicolon).Commit()
            .Pattern("insert-values").Kind(Insert).Kind(Into).Ref("table").OptionalRef("column-list").Kind(Values).Ref("value-list").OptionalRef("returning").Kind(Semicolon).Commit()
            .Pattern("insert-record").Kind(Insert).Kind(Into).Ref("table").Kind(Values).Ref("designator").OptionalRef("returning").Kind(Semicolon).Commit()
            .Pattern("insert-query").Kind(Insert).Kind(Into).Ref("table").OptionalRef("column-list").Ref("whole-query").Kind(Semicolon).Commit()
            .Pattern("update").Kind(Update).Ref("table").Word("SET").Ref("set").Repeat("next-set").OptionalRef("dml-where").OptionalRef("returning").Kind(Semicolon).Commit()
            // ROW is no column's name, so this is the only meaning.
            .Pattern("update-row", priority: 1).Kind(Update).Ref("table").Word("SET").Word("ROW").Kind(Equal).Ref("designator").OptionalRef("dml-where").OptionalRef("returning").Kind(Semicolon).Commit()
            .Pattern("delete").Word("DELETE").Optional(From).Ref("table").OptionalRef("dml-where").OptionalRef("returning").Kind(Semicolon).Commit()
            .Pattern("open-for").Word("OPEN").Ref("designator").Kind(For).Ref("whole-query").Kind(Semicolon).Commit();
        table.Define("returning").Pattern("returning").Kind(ReturningMark).Ref("sum").Repeat("next-sum").Ref("into").Commit();

        table.Define("column-list").Pattern("columns").Kind(LeftParen).Ref("column-name").Repeat("next-column").Kind(RightParen).Commit();
        table.Define("next-column").Pattern("next").Kind(Comma).Ref("column-name").Commit();
        table.Define("column-value")
            .Pattern("value").Ref("sum").Commit()
            .Pattern("default").Kind(Default).Commit();
        table.Define("next-column-value").Pattern("next").Kind(Comma).Ref("column-value").Commit();
        table.Define("value-list").Pattern("values").Kind(LeftParen).Ref("column-value").Repeat("next-column-value").Kind(RightParen).Commit();
        table.Define("set")
            .Pattern("column").Ref("column-name").Kind(Equal).Ref("column-value").Commit()
            .Pattern("columns").Ref("column-list").Kind(Equal).Ref("subquery").Commit();
        table.Define("next-set").Pattern("next").Kind(Comma).Ref("set").Commit();
        table.Define("dml-where")
            .Pattern("where").Kind(Where).Ref("expression").Commit()
            .Pattern("current").Kind(Where).Word("CURRENT").Kind(Of).Ref("qualified-name").Commit();
    }

    private static void DefineQuery(GrammarBuilder<PlSqlToken, PlSqlTokenKind> table) {
        table.Define("select-into").Pattern("into").Ref("select-list").Ref("into").Ref("query-rest").Commit();
        table.Define("whole-query")
            .Pattern("query").Ref("query").Commit()
            .Pattern("marked").Kind(QueryMark).Ref("query").Kind(RightParen).Commit()
            .Pattern("nested").Kind(LeftParen).Ref("whole-query").Kind(RightParen).Commit();
        table.Define("subquery")
            .Pattern("query").Kind(QueryMark).Ref("query").Kind(RightParen).Commit()
            .Pattern("unread").Ref("unread-query").Commit()
            .Pattern("nested").Kind(LeftParen).Ref("subquery").Kind(RightParen).Commit();
        table.Define("query-quantifier").Pattern("quantifier").Predicate(static token => token.Kind is Any or All || token.IsWord("SOME"), "quantifier").Commit();
        table.Define("query").Pattern("query").Ref("select-list").Ref("query-rest").Commit();
        table.Define("select-list").Pattern("items").Kind(Select).OptionalRef("quantifier").Ref("select-item").Repeat("next-select-item").Commit();
        table.Define("quantifier").Pattern("quantifier").Predicate(static token => token.Kind is Distinct or Unique or All, "quantifier").Commit();
        table.Define("select-item")
            .Pattern("all").Kind(Star).Commit()
            .Pattern("all-of-table").Ref("qualified-name").Kind(Dot).Kind(Star).Commit()
            .Pattern("value").Ref("sum").OptionalRef("alias").Commit();
        table.Define("next-select-item").Pattern("next").Kind(Comma).Ref("select-item").Commit();
        table.Define("alias").Pattern("alias").Optional(As).Ref("any-name").Commit();
        table.Define("query-rest").Pattern("rest").Kind(From).Ref("table-tree").Repeat("next-table-tree")
            .OptionalRef("where").OptionalRef("group-by").OptionalRef("having").OptionalRef("order-by").OptionalRef("for-update").Commit();
        table.Define("where").Pattern("where").Kind(Where).Ref("expression").Commit();
        table.Define("group-by").Pattern("group").Kind(Group).Kind(By).Ref("sum").Repeat("next-sum").Commit();
        table.Define("next-sum").Pattern("next").Kind(Comma).Ref("sum").Commit();
        table.Define("having").Pattern("having").Kind(Having).Ref("expression").Commit();
        table.Define("order-by").Pattern("order").Kind(Order).Kind(By).Ref("order-item").Repeat("next-order-item").Commit();
        table.Define("next-order-item").Pattern("next").Kind(Comma).Ref("order-item").Commit();
        table.Define("order-item").Pattern("item").Ref("sum").OptionalRef("direction").OptionalRef("nulls").Commit();
        table.Define("direction").Pattern("direction").Predicate(static token => token.Kind is Asc or Desc, "direction").Commit();
        table.Define("nulls").Pattern("nulls").Word("NULLS").Predicate(static token => token.IsWord("FIRST") || token.IsWord("LAST"), "position").Commit();
        table.Define("for-update").Pattern("lock").Kind(For).Kind(Update).OptionalRef("lock-columns").OptionalRef("lock-wait").Commit();
        table.Define("lock-columns").Pattern("of").Kind(Of).Ref("column-name").Repeat("next-column").Commit();
        table.Define("lock-wait")
            .Pattern("no-wait").Kind(Nowait).Commit()
            .Pattern("wait").Word("WAIT").Kind(Number).Commit()
            .Pattern("skip").Word("SKIP").Word("LOCKED").Commit();
    }

    private static void DefineCursorStatements(GrammarBuilder<PlSqlToken, PlSqlTokenKind> table) {
        table.Define("cursor-statement")
            .Pattern("open").Word("OPEN").Ref("designator").Kind(Semicolon).Commit()
            .Pattern("fetch").Kind(Fetch).Ref("designator").Ref("into").OptionalRef("limit").Kind(Semicolon).Commit()
            .Pattern("close").Word("CLOSE").Ref("designator").Kind(Semicolon).Commit();
        table.Define("limit").Pattern("limit").Word("LIMIT").Ref("sum").Commit();
        // The statement it repeats is read on its own.
        table.Define("forall-head").Pattern("head").Word("FORALL").Name().Kind(In).Ref("forall-bounds").OptionalRef("save-exceptions").Commit();
        table.Define("forall-bounds")
            .Pattern("range").Ref("bounds").Commit()
            .Pattern("indices").Word("INDICES").Kind(Of).Ref("designator").OptionalRef("between-bounds").Commit()
            .Pattern("values").Kind(Values).Kind(Of).Ref("designator").Commit();
        table.Define("between-bounds").Pattern("between").Kind(Between).Ref("sum").Kind(And).Ref("sum").Commit();
        table.Define("save-exceptions").Pattern("save").Word("SAVE").Word("EXCEPTIONS").Commit();
    }

    private static void DefineTables(GrammarBuilder<PlSqlToken, PlSqlTokenKind> table) {
        table.Define("table-tree").Pattern("tree").Ref("table").Repeat("join").Commit();
        table.Define("next-table-tree").Pattern("next").Kind(Comma).Ref("table-tree").Commit();
        table.Define("table")
            .Pattern("local").Ref("qualified-name").OptionalRef("partition").OptionalRef("sample").OptionalRef("table-alias").Commit()
            .Pattern("remote").Ref("remote").OptionalRef("table-alias").Commit();
        table.Define("partition").Pattern("partition").Predicate(static token => token.IsWord("PARTITION") || token.IsWord("SUBPARTITION"), "partition")
            .Kind(LeftParen).Name().Kind(RightParen).Commit();
        table.Define("sample").Pattern("sample").Word("SAMPLE").OptionalWord("BLOCK").Kind(LeftParen).Ref("sum").Kind(RightParen).Commit();
        table.Define("table-alias").Pattern("alias").Predicate(static token => token.IsName && !GoesOnAfterTable(token), "name").Commit();
        table.Define("join")
            .Pattern("on").OptionalRef("join-kind").Word("JOIN").Ref("table").Kind(On).Ref("expression").Commit()
            .Pattern("using").OptionalRef("join-kind").Word("JOIN").Ref("table").Word("USING").Kind(LeftParen).Ref("any-name").Repeat("next-name").Kind(RightParen).Commit()
            .Pattern("cross").Word("CROSS").Word("JOIN").Ref("table").Commit();
        table.Define("next-name").Pattern("next").Kind(Comma).Ref("any-name").Commit();
        table.Define("join-kind")
            .Pattern("inner").Word("INNER").Commit()
            .Pattern("left").Word("LEFT").OptionalWord("OUTER").Commit()
            .Pattern("right").Word("RIGHT").OptionalWord("OUTER").Commit()
            .Pattern("full").Word("FULL").OptionalWord("OUTER").Commit();
    }

    /// <summary>Oracle takes these after a table for what they start, not for its alias.</summary>
    private static bool GoesOnAfterTable(PlSqlToken token) =>
        token.IsWord("JOIN") || token.IsWord("INNER") || token.IsWord("LEFT") || token.IsWord("RIGHT") || token.IsWord("FULL") || token.IsWord("CROSS")
        || token.IsWord("NATURAL") || token.IsWord("OUTER") || token.IsWord("USING") || token.IsWord("SET");
}
