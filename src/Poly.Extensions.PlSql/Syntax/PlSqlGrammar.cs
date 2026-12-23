using Poly.Grammar;

using static Poly.Extensions.PlSql.Syntax.PlSqlTokenKind;

namespace Poly.Extensions.PlSql.Syntax;

/// <summary>
/// The table for one item at a time: a unit or subprogram header, a declaration, a statement without a body, an expression.
/// <see cref="PlSqlReader"/> owns everything that nests, because the table cannot resume after an error.
/// </summary>
internal static partial class PlSqlGrammar {
    public static Grammar<PlSqlToken, PlSqlTokenKind> Rules { get; } = Build();

    private static Grammar<PlSqlToken, PlSqlTokenKind> Build() {
        var table = new GrammarBuilder<PlSqlToken, PlSqlTokenKind>();
        DefineNames(table);
        DefineExpressions(table);
        DefinePrimaries(table);
        DefineTypes(table);
        DefineHeaders(table);
        DefineDeclarations(table);
        DefineStatements(table);
        DefineDynamicSql(table);
        DefineSql(table);
        return table.Build();
    }

    private static PatternBuilder<PlSqlToken, PlSqlTokenKind> Word(this PatternBuilder<PlSqlToken, PlSqlTokenKind> row, string word) =>
        row.Word(Identifier, word, token => token.IsWord(word));

    private static PatternBuilder<PlSqlToken, PlSqlTokenKind> OptionalWord(this PatternBuilder<PlSqlToken, PlSqlTokenKind> row, string word) =>
        row.Optional(new Word<PlSqlToken, PlSqlTokenKind>(Identifier, word, token => token.IsWord(word)));

    private static PatternBuilder<PlSqlToken, PlSqlTokenKind> OptionalRef(this PatternBuilder<PlSqlToken, PlSqlTokenKind> row, string rule) =>
        row.Optional(new Ref<PlSqlToken, PlSqlTokenKind>(rule));

    private static PatternBuilder<PlSqlToken, PlSqlTokenKind> Name(this PatternBuilder<PlSqlToken, PlSqlTokenKind> row) => row.Ref("name");

    private static void DefineNames(GrammarBuilder<PlSqlToken, PlSqlTokenKind> table) {
        table.Define("name").Pattern("name").Predicate(static token => token.IsName, "name").Commit();
        // After a dot nothing but a name can follow, so a reserved word is one there: user_errors.type.
        // TYPE and SUBTYPE start a declaration and nothing else, so elsewhere each is a name. Table D-1 reserves them, yet Oracle
        // compiles them as fields and columns.
        table.Define("any-name").Pattern("name").Predicate(static token => IsAnyName(token), "name").Commit();
        table.Define("column-name").Pattern("name").Ref("any-name").Repeat("name-part").Commit();
        table.Define("name-part").Pattern("part").Kind(Dot).Predicate(static token => token.IsName || token.IsReserved, "name").Commit();
        table.Define("qualified-name").Pattern("name").Name().Repeat("name-part").Commit();
    }

    private static bool IsAnyName(PlSqlToken token) => token.IsName || token.Kind is PlSqlTokenKind.Type or Subtype;

    // One rule per precedence level, loosest first.
    private static void DefineExpressions(GrammarBuilder<PlSqlToken, PlSqlTokenKind> table) {
        table.Define("expression").Pattern("or").LeftAssoc("conjunction", Or).Commit();
        table.Define("conjunction").Pattern("and").LeftAssoc("negation", And).Commit();
        table.Define("negation")
            .Pattern("not").Kind(Not).Ref("negation").Commit()
            .Pattern("comparison").Ref("comparison").Commit();
        // The operands are sums, so the AND of BETWEEN never reaches the conjunction level.
        table.Define("comparison")
            .Pattern("value").Ref("sum").Commit()
            .Pattern("relation", priority: 1).Ref("sum").Ref("relation-operator").Ref("sum").Commit()
            .Pattern("is-null").Ref("sum").Kind(Is).Optional(Not).Kind(Null).Commit()
            .Pattern("like").Ref("sum").Optional(Not).Kind(Like).Ref("sum").OptionalRef("escape").Commit()
            .Pattern("between").Ref("sum").Optional(Not).Kind(Between).Ref("sum").Kind(And).Ref("sum").Commit()
            .Pattern("in").Ref("sum").Optional(Not).Kind(In).Ref("expression-list").Commit()
            // (a) is a list too.
            .Pattern("in-query", priority: 1).Ref("sum").Optional(Not).Kind(In).Ref("subquery").Commit()
            .Pattern("row-in-query").Ref("expression-list").Optional(Not).Kind(In).Ref("subquery").Commit()
            .Pattern("quantified-query", priority: 1).Ref("sum").Ref("relation-operator").Ref("query-quantifier").Ref("subquery").Commit()
            .Pattern("row-query").Ref("expression-list").Ref("relation-operator").OptionalRef("query-quantifier").Ref("subquery").Commit();
        table.Define("relation-operator").Pattern("operator")
            .Predicate(static token => token.Kind is Equal or NotEqual or Less or LessOrEqual or Greater or GreaterOrEqual, "operator").Commit();
        table.Define("escape").Pattern("escape").Word("ESCAPE").Ref("sum").Commit();
        table.Define("expression-list").Pattern("list").Kind(LeftParen).Ref("expression").Repeat("next-expression").Kind(RightParen).Commit();
        table.Define("next-expression").Pattern("next").Kind(Comma).Ref("expression").Commit();
        table.Define("sum").Pattern("sum").LeftAssoc("product", Plus, Minus, Concat).Commit();
        table.Define("product").Pattern("product").Ref("signed").Repeat("factor").Commit();
        // MOD is a word, so no kind says that it is an operator.
        table.Define("factor")
            .Pattern("multiply").Kind(Star).Ref("signed").Commit()
            .Pattern("divide").Kind(Slash).Ref("signed").Commit()
            .Pattern("modulo").Word("MOD").Ref("signed").Commit();
        table.Define("signed")
            .Pattern("plus").Kind(Plus).Ref("signed").Commit()
            .Pattern("minus").Kind(Minus).Ref("signed").Commit()
            .Pattern("power").Ref("primary").Repeat("exponent").Commit();
        // ** binds tighter than a sign before it, and its exponent may have a sign of its own.
        table.Define("exponent").Pattern("exponent").Kind(Power).Ref("exponent-value").Commit();
        table.Define("exponent-value")
            .Pattern("plus").Kind(Plus).Ref("exponent-value").Commit()
            .Pattern("minus").Kind(Minus).Ref("exponent-value").Commit()
            .Pattern("value").Ref("primary").Commit();
    }

    private static void DefinePrimaries(GrammarBuilder<PlSqlToken, PlSqlTokenKind> table) {
        table.Define("primary")
            .Pattern("number").Kind(Number).Commit()
            .Pattern("string").Kind(PlSqlTokenKind.String).Commit()
            .Pattern("null").Kind(Null).Commit()
            // TRUE and FALSE are not reserved: true.x is a member of something named TRUE, and the longer row wins.
            .Pattern("true", priority: 1).Word("TRUE").Commit()
            .Pattern("false", priority: 1).Word("FALSE").Commit()
            .Pattern("date").Word("DATE").Kind(PlSqlTokenKind.String).Commit()
            .Pattern("timestamp").Word("TIMESTAMP").Kind(PlSqlTokenKind.String).Commit()
            .Pattern("interval").Word("INTERVAL").Kind(PlSqlTokenKind.String).Ref("interval-field").OptionalRef("to-interval-field").Commit()
            .Pattern("parentheses").Kind(LeftParen).Ref("expression").Kind(RightParen).Commit()
            .Pattern("searched-case").Kind(Case).Repeat("case-arm", min: 1).OptionalRef("case-else").Kind(End).Commit()
            .Pattern("simple-case").Kind(Case).Ref("expression").Repeat("case-arm", min: 1).OptionalRef("case-else").Kind(End).Commit()
            .Pattern("cast").Word("CAST").Kind(LeftParen).Ref("expression").Kind(As).Ref("type").Kind(RightParen).Commit()
            .Pattern("designator").Ref("designator").Commit()
            .Pattern("outer-join").Ref("designator").Kind(OuterJoinMark).Kind(Plus).Kind(RightParen).Commit()
            .Pattern("unread").Ref("unread-expression").Commit()
            // Only a SQL statement has marked its subqueries.
            .Pattern("subquery", priority: 1).Ref("subquery").Commit()
            .Pattern("exists").Word("EXISTS").Ref("subquery").Commit();
        table.Define("case-arm").Pattern("arm").Kind(When).Ref("expression").Kind(Then).Ref("expression").Commit();
        table.Define("case-else").Pattern("else").Kind(Else).Ref("expression").Commit();
        table.Define("interval-field").Pattern("field")
            .Predicate(static token => token.IsWord("YEAR") || token.IsWord("MONTH") || token.IsWord("DAY") || token.IsWord("HOUR")
                || token.IsWord("MINUTE") || token.IsWord("SECOND"), "name")
            .OptionalRef("expression-list").Commit();
        table.Define("to-interval-field").Pattern("to").Kind(To).Ref("interval-field").Commit();

        table.Define("designator").Pattern("designator")
            .Predicate(static token => IsAnyName(token) || token.Kind is Bind or Sql, "head").Repeat("suffix").Commit()
            .Pattern("remote").Ref("remote").Repeat("suffix").Commit();
        table.Define("suffix")
            .Pattern("member").Kind(Dot).Predicate(static token => token.IsName || token.IsReserved, "name").Commit()
            .Pattern("attribute").Kind(Percent).Value(Identifier, "name").Commit()
            .Pattern("no-arguments").Kind(LeftParen).Kind(RightParen).Commit()
            .Pattern("arguments").Kind(LeftParen).Ref("argument").Repeat("next-argument").Kind(RightParen).Commit()
            .Pattern("all-rows").Kind(LeftParen).Kind(AllRowsMark).Kind(RightParen).Commit()
            .Pattern("quantified").Kind(LeftParen).Kind(QuantifierMark).Ref("argument").Kind(RightParen).Commit();
        table.Define("argument")
            .Pattern("positional").Ref("expression").Commit()
            .Pattern("named").Ref("any-name").Kind(Arrow).Ref("expression").Commit();
        table.Define("next-argument").Pattern("next").Kind(Comma).Ref("argument").Commit();
    }

    private static void DefineTypes(GrammarBuilder<PlSqlToken, PlSqlTokenKind> table) {
        table.Define("type")
            .Pattern("named").Ref("qualified-name").OptionalRef("type-constraint").Commit()
            .Pattern("type-anchor").Ref("qualified-name").Kind(Percent).Kind(PlSqlTokenKind.Type).Commit()
            .Pattern("row-anchor").Ref("qualified-name").Kind(Percent).Word("ROWTYPE").Commit()
            .Pattern("double-precision").Word("DOUBLE").Word("PRECISION").Commit()
            .Pattern("long-raw").Word("LONG").Word("RAW").Commit()
            .Pattern("zoned-timestamp").Word("TIMESTAMP").OptionalRef("expression-list").Kind(With).OptionalWord("LOCAL").Word("TIME").Word("ZONE").Commit()
            .Pattern("interval").Word("INTERVAL").Ref("interval-field").Ref("to-interval-field").Commit();
        table.Define("type-constraint")
            .Pattern("size").Kind(LeftParen).Ref("size").OptionalRef("next-expression").Kind(RightParen).Commit()
            .Pattern("range").Word("RANGE").Ref("sum").Kind(DotDot).Ref("sum").Commit();
        table.Define("size")
            .Pattern("any").Kind(Star).Commit()
            .Pattern("size").Ref("expression").Commit()
            .Pattern("bytes").Ref("expression").Word("BYTE").Commit()
            .Pattern("characters").Ref("expression").Word("CHAR").Commit();
    }

    private static void DefineHeaders(GrammarBuilder<PlSqlToken, PlSqlTokenKind> table) {
        table.Define("create").Pattern("create").Kind(Create).OptionalRef("or-replace").OptionalRef("editionable").Commit();
        table.Define("or-replace").Pattern("replace").Kind(Or).Word("REPLACE").Commit();
        table.Define("editionable")
            .Pattern("editionable").Word("EDITIONABLE").Commit()
            .Pattern("noneditionable").Word("NONEDITIONABLE").Commit();
        table.Define("package-header")
            .Pattern("specification").Ref("create").Word("PACKAGE").Ref("qualified-name").Repeat("header-property").Commit()
            .Pattern("body").Ref("create").Word("PACKAGE").Word("BODY").Ref("qualified-name").Repeat("header-property").Commit();
        table.Define("subprogram-header")
            .Pattern("procedure").Kind(Procedure).Ref("qualified-name").OptionalRef("parameters").Repeat("header-property").Commit()
            .Pattern("function").Kind(Function).Ref("qualified-name").OptionalRef("parameters").Ref("return-type").Repeat("header-property").Commit();
        table.Define("return-type").Pattern("return").Word("RETURN").Ref("type").Commit();
        table.Define("header-property")
            .Pattern("authid").Word("AUTHID").Predicate(static token => token.IsWord("DEFINER") || token.IsWord("CURRENT_USER"), "rights").Commit()
            .Pattern("accessible-by").Word("ACCESSIBLE").Kind(By).Balanced(LeftParen, RightParen).Commit()
            .Pattern("deterministic").Word("DETERMINISTIC").Commit()
            .Pattern("pipelined").Word("PIPELINED").Commit()
            .Pattern("result-cache").Word("RESULT_CACHE").Commit()
            .Pattern("result-cache-relies-on").Word("RESULT_CACHE").Word("RELIES_ON").Balanced(LeftParen, RightParen).Commit()
            .Pattern("parallel").Word("PARALLEL_ENABLE").Optional(new Balanced<PlSqlToken, PlSqlTokenKind>(LeftParen, RightParen)).Commit();
        table.Define("parameters").Pattern("parameters").Kind(LeftParen).Ref("parameter").Repeat("next-parameter").Kind(RightParen).Commit();
        table.Define("next-parameter").Pattern("next").Kind(Comma).Ref("parameter").Commit();
        table.Define("parameter")
            .Pattern("in").Ref("any-name").Optional(In).Ref("type").OptionalRef("initializer").Commit()
            .Pattern("out").Ref("any-name").Word("OUT").OptionalWord("NOCOPY").Ref("type").Commit()
            .Pattern("in-out").Ref("any-name").Kind(In).Word("OUT").OptionalWord("NOCOPY").Ref("type").Commit();
        table.Define("initializer")
            .Pattern("assign").Kind(Assign).Ref("expression").Commit()
            .Pattern("default").Kind(Default).Ref("expression").Commit();
    }

    private static void DefineDeclarations(GrammarBuilder<PlSqlToken, PlSqlTokenKind> table) {
        table.Define("not-null").Pattern("not-null").Kind(Not).Kind(Null).Commit();
        table.Define("declaration")
            .Pattern("variable").Name().Ref("type").OptionalRef("not-null").OptionalRef("initializer").Kind(Semicolon).Commit()
            .Pattern("constant").Name().Word("CONSTANT").Ref("type").OptionalRef("not-null").Ref("initializer").Kind(Semicolon).Commit()
            .Pattern("exception").Name().Kind(PlSqlTokenKind.Exception).Kind(Semicolon).Commit()
            .Pattern("subtype").Kind(Subtype).Name().Kind(Is).Ref("type").OptionalRef("not-null").Kind(Semicolon).Commit()
            .Pattern("record").Kind(PlSqlTokenKind.Type).Name().Kind(Is).Word("RECORD").Kind(LeftParen).Ref("field").Repeat("next-field").Kind(RightParen).Kind(Semicolon).Commit()
            .Pattern("table").Kind(PlSqlTokenKind.Type).Name().Kind(Is).Kind(Table).Kind(Of).Ref("type").OptionalRef("not-null").OptionalRef("index-by").Kind(Semicolon).Commit()
            .Pattern("varray").Kind(PlSqlTokenKind.Type).Name().Kind(Is).Ref("varray").Kind(LeftParen).Ref("expression").Kind(RightParen).Kind(Of).Ref("type").OptionalRef("not-null").Kind(Semicolon).Commit()
            .Pattern("ref-cursor").Kind(PlSqlTokenKind.Type).Name().Kind(Is).Word("REF").Kind(Cursor).OptionalRef("return-type").Kind(Semicolon).Commit()
            .Pattern("pragma").Ref("pragma").Kind(Semicolon).Commit()
            // It also reads as a variable, PRAGMA, of that type; PRAGMA is not reserved, so a variable can have the name.
            .Pattern("known-pragma", priority: 1).Ref("known-pragma").Kind(Semicolon).Commit();
        table.Define("field").Pattern("field").Ref("any-name").Ref("type").OptionalRef("not-null").OptionalRef("initializer").Commit();
        table.Define("next-field").Pattern("next").Kind(Comma).Ref("field").Commit();
        table.Define("index-by").Pattern("index").Kind(PlSqlTokenKind.Index).Kind(By).Ref("type").Commit();
        table.Define("varray")
            .Pattern("varray").Word("VARRAY").Commit()
            .Pattern("varying-array").Word("VARYING").Word("ARRAY").Commit();
        table.Define("pragma").Pattern("pragma").Word("PRAGMA").Name().Optional(new Balanced<PlSqlToken, PlSqlTokenKind>(LeftParen, RightParen)).Commit();
        table.Define("known-pragma").Pattern("pragma").Word("PRAGMA").Ref("pragma-name").Optional(new Balanced<PlSqlToken, PlSqlTokenKind>(LeftParen, RightParen)).Commit();
        table.Define("pragma-name").Pattern("name")
            .Predicate(static token => token.IsWord("AUTONOMOUS_TRANSACTION") || token.IsWord("EXCEPTION_INIT") || token.IsWord("SERIALLY_REUSABLE")
                || token.IsWord("RESTRICT_REFERENCES") || token.IsWord("INLINE") || token.IsWord("UDF") || token.IsWord("DEPRECATE") || token.IsWord("COVERAGE"), "name").Commit();
        // The query is SQL, which the reader marks first.
        table.Define("cursor-head").Pattern("cursor").Kind(Cursor).Name().OptionalRef("parameters").OptionalRef("return-type").Commit();
    }

    // A call of a routine named after a statement matches both rows with the same length, so the statement has the priority.
    private static void DefineStatements(GrammarBuilder<PlSqlToken, PlSqlTokenKind> table) {
        table.Define("statement")
            .Pattern("assignment").Ref("designator").Kind(Assign).Ref("expression").Kind(Semicolon).Commit()
            .Pattern("call").Ref("designator").Kind(Semicolon).Commit()
            .Pattern("null").Kind(Null).Kind(Semicolon).Commit()
            .Pattern("return", priority: 1).Word("RETURN").OptionalRef("expression").Kind(Semicolon).Commit()
            .Pattern("raise", priority: 1).Word("RAISE").OptionalRef("qualified-name").Kind(Semicolon).Commit()
            .Pattern("exit", priority: 1).Word("EXIT").OptionalRef("name").OptionalRef("when").Kind(Semicolon).Commit()
            .Pattern("continue", priority: 1).Word("CONTINUE").OptionalRef("name").OptionalRef("when").Kind(Semicolon).Commit()
            .Pattern("goto").Kind(Goto).Name().Kind(Semicolon).Commit()
            .Pattern("label").Kind(LabelOpen).Name().Kind(LabelClose).Commit()
            .Pattern("commit", priority: 1).Word("COMMIT").OptionalWord("WORK").Kind(Semicolon).Commit()
            .Pattern("rollback", priority: 1).Word("ROLLBACK").OptionalWord("WORK").OptionalRef("to-savepoint").Kind(Semicolon).Commit()
            .Pattern("savepoint", priority: 1).Word("SAVEPOINT").Name().Kind(Semicolon).Commit()
            .Pattern("pragma").Ref("pragma").Kind(Semicolon).Commit();
        table.Define("when").Pattern("when").Kind(When).Ref("expression").Commit();
        table.Define("to-savepoint")
            .Pattern("name").Kind(To).Name().Commit()
            .Pattern("savepoint").Kind(To).Word("SAVEPOINT").Name().Commit();
        table.Define("bounds").Pattern("bounds").Ref("sum").Kind(DotDot).Ref("sum").Commit();
        table.Define("exception-names").Pattern("names").Ref("qualified-name").Repeat("or-exception-name").Commit();
        table.Define("or-exception-name").Pattern("or").Kind(Or).Ref("qualified-name").Commit();
    }

    private static void DefineDynamicSql(GrammarBuilder<PlSqlToken, PlSqlTokenKind> table) {
        table.Define("execute-immediate").Pattern("execute").Word("EXECUTE").Word("IMMEDIATE").Ref("expression")
            .OptionalRef("into").OptionalRef("using").OptionalRef("returning-into").Kind(Semicolon).Commit();
        table.Define("open-dynamic").Pattern("open").Word("OPEN").Ref("designator").Kind(For).Ref("expression").OptionalRef("using").Kind(Semicolon).Commit();
        table.Define("into")
            .Pattern("into").Kind(Into).Ref("designator").Repeat("next-designator").Commit()
            .Pattern("bulk").Predicate(static token => token.Kind == BulkMark || token.IsWord("BULK"), "bulk").Word("COLLECT").Kind(Into).Ref("designator").Repeat("next-designator").Commit();
        table.Define("next-designator").Pattern("next").Kind(Comma).Ref("designator").Commit();
        table.Define("returning-into")
            .Pattern("returning").Word("RETURNING").Ref("into").Commit()
            .Pattern("return").Word("RETURN").Ref("into").Commit();
        table.Define("using").Pattern("using").Word("USING").Ref("using-argument").Repeat("next-using-argument").Commit();
        table.Define("next-using-argument").Pattern("next").Kind(Comma).Ref("using-argument").Commit();
        table.Define("using-argument")
            .Pattern("in").Optional(In).Ref("expression").Commit()
            .Pattern("out").Word("OUT").Ref("expression").Commit()
            .Pattern("in-out").Kind(In).Word("OUT").Ref("expression").Commit();
    }
}
