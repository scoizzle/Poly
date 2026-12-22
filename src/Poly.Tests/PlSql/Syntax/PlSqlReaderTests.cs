using System.Text;

using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql.Syntax;

using static Poly.Tests.PlSql.Syntax.PlSqlSyntaxInspection;

namespace Poly.Tests.PlSql.Syntax;

/// <summary>
/// Tests the reader's internal output, because no public surface reaches it yet: the front end that will (P12b) needs the
/// binder, and one without conversions would claim a coverage it lacks. The tree is what the next slices build on, and
/// the token account is a property no outside surface could check.
/// </summary>
public class PlSqlReaderTests {
    private static PlSqlDocument Read(string text) => PlSqlSourceSet.Read([("a.pkb", text)]).Documents.Single();

    /// <summary>A package body with one procedure that holds the statements.</summary>
    private static string InProcedure(string statements, string declarations = "") => $"""
        CREATE PACKAGE BODY k IS
          PROCEDURE p IS
        {declarations}
          BEGIN
        {statements}
          END p;
          PROCEDURE q IS BEGIN last_one := 1; END q;
        END k;
        /
        """;

    private static PlSqlSubprogram Member(PlSqlDocument document, string name) =>
        document.Subprograms.Single(site => site.Name == name).Subprogram;

    private static string Codes(PlSqlDocument document) => string.Join(",", document.Entries.Select(static entry => entry.Code));

    private static T Expression<T>(string text) where T : PlSqlExpression {
        var document = Read(InProcedure($"x := {text};"));
        if (!document.Entries.IsEmpty)
            throw new InvalidOperationException($"'{text}' was not read: {document.Entries[0]}");
        return (T)((PlSqlAssignment)Member(document, "P").Body!.Statements.Single()).Value;
    }

    private static string Shape(PlSqlExpression expression) => expression switch {
        PlSqlNameExpression name => name.Name.Folded,
        PlSqlNumberLiteral number => number.Text,
        PlSqlUnary unary => $"({unary.Operator} {Shape(unary.Operand)})",
        PlSqlBinary binary => $"({Shape(binary.Left)} {binary.Operator} {Shape(binary.Right)})",
        PlSqlBetween between => $"({Shape(between.Operand)} Between {Shape(between.Low)} {Shape(between.High)})",
        PlSqlIsNull test => $"({Shape(test.Operand)} {(test.IsNegated ? "IsNotNull" : "IsNull")})",
        _ => expression.GetType().Name,
    };

    [Test]
    public async Task Read_DemoFixture_LedgersOnlySqlAndDynamicSql() {
        var document = Read(PlSqlFixtures.Demo);

        await Assert.That(document.Entries.Select(static entry => (entry.Code, entry.Construct, entry.Member!))).IsEquivalentTo([
            ("PLSQL0204", "SELECT", "DEMO_PKG.FIND_BY_CODE"),
            ("PLSQL0204", "SELECT", "DEMO_PKG.SINCE"),
            ("PLSQL0201", "dynamic SQL", "DEMO_PKG.DYN"),
            ("PLSQL0204", "UPDATE", "DEMO_PKG.DYN"),
        ]);
        var dynamic = document.Entries.Single(static entry => entry.Code == "PLSQL0201");
        await Assert.That(dynamic.Kind).IsEqualTo(CoverageEntryKind.ConstructNotWalked);
        await Assert.That(dynamic.Span).IsEqualTo(new SourceSpan("a.pkb", 30, 5, 30, 47));
        await Assert.That(document.Subprograms.Select(static site => site.Name)).IsEquivalentTo(["FIND_BY_CODE", "SINCE", "NARROW", "DYN"]);
        await Assert.That(Member(document, "NARROW").Body!.Declarations.Length).IsEqualTo(6);
        await Assert.That(AccountErrors(document)).IsEmpty();
    }

    [Test]
    public async Task Read_DemoFixture_PositionsMatchTheSource() {
        var document = Read(PlSqlFixtures.Demo);
        var narrow = Member(document, "NARROW").Body!;
        var initializer = ((PlSqlVariable)narrow.Declarations[3]).Initializer!;
        await Assert.That(document.SpanOf(initializer.Range)).IsEqualTo(new SourceSpan("a.pkb", 19, 23, 19, 27));
        var assignment = (PlSqlAssignment)narrow.Statements[0];
        await Assert.That(document.SpanOf(assignment.Value.Range)).IsEqualTo(new SourceSpan("a.pkb", 23, 16, 23, 22));
        var execute = (PlSqlExecuteImmediate)Member(document, "DYN").Body!.Statements[0];
        await Assert.That(TextOf(document, execute.Text.Range)).IsEqualTo("'DELETE FROM ' || p_tab");
    }

    [Test]
    public async Task Read_EveryAcceptedForm_HasNoEntry() {
        foreach (var fixture in new[] { PlSqlFixtures.Everything, PlSqlFixtures.Context }) {
            var document = Read(fixture);
            await Assert.That(string.Join("\n", document.Entries)).IsEmpty();
            await Assert.That(AccountErrors(document)).IsEmpty();
        }
    }

    [Test]
    public async Task Read_EveryFormType_OccursInTheFixtures() {
        var seen = new[] { PlSqlFixtures.Everything, PlSqlFixtures.Sql }.SelectMany(static text => Forms(Read(text))).Select(static form => form.GetType()).ToHashSet();
        var missing = typeof(PlSqlSyntax).Assembly.GetTypes().Where(type => type.IsAssignableTo(typeof(PlSqlSyntax)) && !type.IsAbstract
            && !seen.Contains(type) && !type.Name.StartsWith("PlSqlUnread", StringComparison.Ordinal));
        await Assert.That(string.Join(", ", missing.Select(static type => type.Name))).IsEmpty();
    }

    [Test]
    public async Task ChildrenOf_EveryForm_LeavesNoPropertyOut() {
        foreach (var form in Fixtures.SelectMany(static text => Forms(Read(text)))) {
            var children = PlSqlTokenAccount.ChildrenOf(form);
            var expected = ChildrenOf(form);
            await Assert.That(children.Count == expected.Count && children.Zip(expected).All(static pair => ReferenceEquals(pair.First, pair.Second)))
                .IsTrue().Because(form.GetType().Name);
        }
    }

    [Test]
    public async Task ErrorsOf_TokenWithoutAHolder_IsFound() {
        var document = Read("<<a>> BEGIN NULL; END;");
        var block = (PlSqlAnonymousBlock)document.Units.Single();
        PlSqlDocument With(PlSqlUnit unit) => new(document.Path, document.Source, document.Tokens, [unit], [], document.Entries, document.Uses);
        await Assert.That(AccountErrors(With(block))).IsEmpty();
        await Assert.That(AccountErrors(With(block with { Labels = [] }))).IsNotEmpty();
        await Assert.That(AccountErrors(With(new PlSqlUnreadUnit(block.Range)))).IsNotEmpty();
    }

    [Test]
    public async Task Read_SqlForms_AreOpaqueAndSeparatelyFound() {
        var document = Read(PlSqlFixtures.Sql);
        await Assert.That(AccountErrors(document)).IsEmpty();
        var forms = Forms(document).OfType<PlSqlSqlForm>().Select(form => (form.Keyword, TextOf(document, form.Range))).ToList();
        await Assert.That(forms).IsEquivalentTo([
            (PlSqlSqlKeyword.Select, "SELECT id, CASE WHEN a = 1 THEN 2 END FROM t WHERE id = p FOR UPDATE"),
            (PlSqlSqlKeyword.With, "WITH q AS (SELECT 1 FROM dual) SELECT * FROM q"),
            (PlSqlSqlKeyword.Select, "SELECT a BULK COLLECT INTO l FROM t@remote"),
            (PlSqlSqlKeyword.Insert, "INSERT INTO t (a) VALUES (1) RETURNING a INTO v"),
            (PlSqlSqlKeyword.Delete, "DELETE FROM t WHERE a = 1"),
            (PlSqlSqlKeyword.Delete, "DELETE t"),
            (PlSqlSqlKeyword.With, "WITH q AS (SELECT 1 a FROM dual) SELECT a INTO v FROM q"),
            (PlSqlSqlKeyword.Merge, "MERGE INTO t USING s ON (t.a = s.a) WHEN MATCHED THEN UPDATE SET t.b = s.b"),
            (PlSqlSqlKeyword.Open, "OPEN c_one(1)"),
            (PlSqlSqlKeyword.Open, "OPEN rc FOR SELECT a FROM t"),
            (PlSqlSqlKeyword.Open, "OPEN rc FOR (SELECT a FROM t)"),
            (PlSqlSqlKeyword.Fetch, "FETCH c_one INTO v"),
            (PlSqlSqlKeyword.Close, "CLOSE c_one"),
            (PlSqlSqlKeyword.ForAll, "FORALL i IN 1..l.COUNT INSERT INTO t VALUES l(i)"),
            (PlSqlSqlKeyword.Select, "SELECT a FROM t"),
            (PlSqlSqlKeyword.CursorName, "c_one(1)"),
            (PlSqlSqlKeyword.ForAll, "FORALL i IN INDICES OF l SAVE EXCEPTIONS"),
        ]);
        await Assert.That(document.Entries.CountBy(static entry => entry.Code).Select(static pair => (pair.Key, pair.Value)))
            .IsEquivalentTo([("PLSQL0204", 15), ("PLSQL0202", 1), ("PLSQL0201", 4)]);
        var statements = Member(document, "P").Body!.Statements;
        await Assert.That(statements.OfType<PlSqlCursorFor>().All(static loop => loop.Statements.Single() is PlSqlAssignment)).IsTrue();
        await Assert.That(statements.OfType<PlSqlUnreadStatement>()).IsEmpty();
        var execute = statements.OfType<PlSqlExecuteImmediate>().Single();
        await Assert.That(execute.Into!.IsBulkCollect).IsTrue();
        await Assert.That(execute.Using.Select(static argument => argument.Mode)).IsEquivalentTo([PlSqlParameterMode.In, PlSqlParameterMode.Out, PlSqlParameterMode.InOut], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    // One row per construct in the "not accepted" column of the v1 grammar.
    [Test]
    [Arguments("x := a MULTISET UNION b;", "PLSQL0101", "MULTISET")]
    [Arguments("IF a MEMBER OF b THEN before_last := 1; END IF;", "PLSQL0101", "MEMBER OF")]
    [Arguments("x := TREAT(a AS t).y;", "PLSQL0101", "TREAT")]
    [Arguments("remote_call@link(1);", "PLSQL0101", "remote call")]
    [Arguments("x := remote_f@link;", "PLSQL0101", "remote call")]
    [Arguments("PIPE ROW (x);", "PLSQL0101", "PIPE ROW")]
    [Arguments("$IF $$debug $THEN log(1); y := 2; $ELSE z; $END", "PLSQL0103", "conditional compilation")]
    [Arguments("x := $IF $$debug $THEN 1; $ELSE 2; $END;", "PLSQL0103", "conditional compilation")]
    [Arguments("x := &var;", "PLSQL0103", "substitution variable")]
    [Arguments("EXECUTE IMMEDIATE 'x';", "PLSQL0201", "dynamic SQL")]
    [Arguments("EXECUTE IMMEDIATE 'x' oops;", "PLSQL0201", "dynamic SQL")]
    [Arguments("OPEN c FOR 'select 1 from dual';", "PLSQL0201", "dynamic SQL")]
    [Arguments("MERGE INTO t USING s ON (a = b) WHEN MATCHED THEN DELETE;", "PLSQL0202", "MERGE")]
    [Arguments("x := := 1;", "PLSQL0101", "statement")]
    [Arguments("IF a b THEN y := 1; END IF;", "PLSQL0101", "condition")]
    [Arguments("WHILE a b LOOP y := 1; END LOOP;", "PLSQL0101", "condition")]
    [Arguments("FOR i IN 1 2..3 LOOP y := 1; END LOOP;", "PLSQL0101", "FOR bounds")]
    [Arguments("FOR i 1..3 LOOP y := 1; END LOOP;", "PLSQL0101", "FOR head")]
    [Arguments("CASE a b WHEN 1 THEN y := 1; END CASE;", "PLSQL0101", "CASE selector")]
    [Arguments("ELSE y := 1;", "PLSQL0101", "ELSE outside its statement")]
    [Arguments("END LOOP;", "PLSQL0101", "END without a beginning")]
    [Arguments("IF a THEN y := 1; END;", "PLSQL0101", "end of IF")]
    public async Task Read_UnreadStatement_HasOneEntryAndTheNextIsRead(string statement, string code, string construct) {
        var document = Read(InProcedure(statement + "\nnext_one := 1;"));
        await Assert.That(document.Entries.Select(static entry => (entry.Code, entry.Construct, entry.Member!))).IsEquivalentTo([(code, construct, "K.P")]);
        await Assert.That(Member(document, "P").Body!.Statements[^1]).IsTypeOf<PlSqlAssignment>();
        await Assert.That(TextOf(document, Member(document, "P").Body!.Statements[^1].Range)).IsEqualTo("next_one := 1;");
        await Assert.That(TextOf(document, Member(document, "Q").Body!.Statements[^1].Range)).IsEqualTo("last_one := 1;");
        await Assert.That(AccountErrors(document)).IsEmpty();
    }

    [Test]
    [Arguments("TYPE t IS OBJECT (a NUMBER);", "PLSQL0101", "object type")]
    [Arguments("v NUMBER NUMBER;", "PLSQL0101", "declaration")]
    [Arguments("v &type;", "PLSQL0103", "substitution variable")]
    [Arguments("FUNCTION x RETURN NUMBER IS LANGUAGE JAVA NAME 'A.b() return int';", "PLSQL0102", "external call specification")]
    [Arguments("PROCEDURE x AS EXTERNAL LIBRARY l NAME \"n\" LANGUAGE C;", "PLSQL0102", "external call specification")]
    [Arguments("FUNCTION x(t TABLE) RETURN TABLE PIPELINED ROW POLYMORPHIC USING impl;", "PLSQL0102", "subprogram header")]
    [Arguments("FUNCTION x RETURN VARCHAR2 AGGREGATE USING impl;", "PLSQL0102", "subprogram header")]
    public async Task Read_UnreadDeclaration_HasOneEntryAndTheNextIsRead(string declaration, string code, string construct) {
        var document = Read(InProcedure("NULL;", declaration + "\nnext_one NUMBER;"));
        await Assert.That(document.Entries.Select(static entry => (entry.Code, entry.Construct))).IsEquivalentTo([(code, construct)]);
        await Assert.That(((PlSqlVariable)Member(document, "P").Body!.Declarations[^1]).Name.Folded).IsEqualTo("NEXT_ONE");
        await Assert.That(Member(document, "Q").Body!.Statements.Length).IsEqualTo(1);
        await Assert.That(AccountErrors(document)).IsEmpty();
    }

    [Test]
    [Arguments("CREATE OR REPLACE TRIGGER t BEFORE INSERT ON x FOR EACH ROW BEGIN :new.a := 1; END;", "CREATE TRIGGER")]
    [Arguments("CREATE TYPE BODY t AS MEMBER FUNCTION f RETURN NUMBER IS BEGIN RETURN 1; END; END;", "CREATE TYPE")]
    [Arguments("CREATE OR REPLACE AND RESOLVE JAVA SOURCE NAMED \"A\" AS\nclass A { char c = '\"'; /* don't */ int a() { return 1; } } // it's", "CREATE JAVA")]
    [Arguments("CREATE VIEW v AS SELECT 'a;b' x FROM t;", "CREATE VIEW")]
    [Arguments("GRANT EXECUTE ON a TO b;", "GRANT")]
    public async Task Read_UnitOutsideScope_HasOneExclusionAndTheNextIsRead(string unit, string construct) {
        var document = Read(unit + "\n/\n" + InProcedure("NULL;"));
        await Assert.That(document.Entries.Select(static entry => (entry.Kind, entry.Code, entry.Construct)))
            .IsEquivalentTo([(CoverageEntryKind.Excluded, "PLSQL0106", construct)]);
        await Assert.That(document.Subprograms.Length).IsEqualTo(2);
        await Assert.That(AccountErrors(document)).IsEmpty();
    }

    [Test]
    [Arguments("CREATE OR REPLACE PACKAGE BODY w wrapped\na000000\nb2\nabcd\n/x+ 'y\n/\n")]
    [Arguments("CREATE FUNCTION w wrapped abcd ef\n/\n")]
    public async Task Read_WrappedUnit_IsADocumentEntryAndTheNextUnitIsRead(string unit) {
        var document = Read(unit + InProcedure("NULL;"));
        await Assert.That(document.Entries.Select(static entry => (entry.Kind, entry.Code))).IsEquivalentTo([(CoverageEntryKind.DocumentNotRead, "PLSQL0104")]);
        await Assert.That(document.Subprograms.Length).IsEqualTo(2);
        await Assert.That(AccountErrors(document)).IsEmpty();
    }

    [Test]
    public async Task Read_SqlPlusCommandsBetweenUnits_AreEntriesAndTheirTextOpensNoLiteral() {
        var document = Read("SET DEFINE OFF\nREM it's a comment\nPROMPT don't stop\n@other.sql\n" + InProcedure("NULL;") + "\nSHOW ERRORS\n");
        await Assert.That(document.Entries.Select(static entry => (entry.Code, entry.Span!.Line))).IsEquivalentTo(
            [("PLSQL0103", 1), ("PLSQL0103", 3), ("PLSQL0103", 4), ("PLSQL0103", 14)]);
        await Assert.That(document.Subprograms.Length).IsEqualTo(2);
    }

    [Test]
    [Arguments("")]
    [Arguments("  -- only a comment\n/\n")]
    [Arguments("\uFEFF")]
    public async Task Read_NothingToRead_IsADocumentEntry(string text) {
        var entry = Read(text).Entries.Single();
        await Assert.That((entry.Kind, entry.Code, entry.Document)).IsEqualTo((CoverageEntryKind.DocumentNotRead, "PLSQL0104", "a.pkb"));
    }

    [Test]
    [Arguments("CREATE PROCEDURE p IS BEGIN x := 'abc;\nEND;\n/\n", 1)]
    [Arguments("CREATE PROCEDURE p IS BEGIN x := q'[abc';\nEND;\n/\n", 1)]
    [Arguments("CREATE PROCEDURE p IS BEGIN x := \"abc;\nEND;\n/\n", 1)]
    [Arguments("CREATE PROCEDURE p IS BEGIN x := 1; /* abc;\nEND;\n/\n", 1)]
    [Arguments("CREATE PROCEDURE p IS BEGIN x := 1;\n", 1)]
    [Arguments("CREATE PROCEDURE p IS BEGIN SELECT 1 INTO x FROM dual;\n", 2)]
    [Arguments("CREATE PROCEDURE p IS BEGIN IF a THEN LOOP x := 1;\n/\n", 1)]
    public async Task Read_UnterminatedText_IsLedgered(string text, int entries) {
        var document = Read(text);
        await Assert.That(document.Entries.Length).IsEqualTo(entries).Because(string.Join("\n", document.Entries));
        await Assert.That(document.Entries[^1].Code).IsEqualTo("PLSQL0101");
        await Assert.That(AccountErrors(document)).IsEmpty();
    }

    [Test]
    [Arguments("parentheses")]
    [Arguments("signs")]
    [Arguments("blocks")]
    [Arguments("ifs")]
    [Arguments("cases")]
    [Arguments("subprograms")]
    public async Task Read_NestingPastTheLimit_IsLedgeredAndTheNextMemberIsRead(string shape) {
        const int Depth = 20_000;
        static string Times(string text) => string.Concat(Enumerable.Repeat(text, Depth));
        var statement = shape switch {
            "parentheses" => $"x := {Times("(")}1{Times(")")};",
            "signs" => $"x := {Times("NOT ")}y;",
            "blocks" => $"{Times("BEGIN ")}NULL;{Times(" END;")}",
            "ifs" => $"{Times("IF a THEN ")}NULL;{Times(" END IF;")}",
            "cases" => $"x := {Times("CASE WHEN a THEN ")}1{Times(" END")};",
            _ => "NULL;",
        };
        var declarations = shape == "subprograms" ? $"{Times("PROCEDURE n IS ")}{Times("BEGIN NULL; END;")}" : "";
        var document = Read(InProcedure(statement, declarations));
        await Assert.That(document.Entries.Any(static entry => entry.Code == "PLSQL0105")).IsTrue();
        if (shape != "subprograms")
            await Assert.That(document.Entries.Length).IsEqualTo(1);
        await Assert.That(Member(document, "Q").Body!.Statements.Length).IsEqualTo(1);
    }

    [Test]
    public async Task Read_NestingAtTheLimit_IsRead() {
        static string Times(string text, int count) => string.Concat(Enumerable.Repeat(text, count));
        var expression = $"x := {Times("(NOT f(", 80)}1{Times("))", 80)};";
        var blocks = PlSqlReader.NestingLimit - 3;
        var document = Read(InProcedure(Times("IF a THEN ", blocks) + expression + Times(" END IF;", blocks)));
        await Assert.That(document.Entries).IsEmpty();
    }

    [Test]
    public async Task Read_LongConcatenation_IsNotNesting() {
        var document = Read(InProcedure($"x := a{string.Concat(Enumerable.Repeat(" || 'b'", 5000))};"));
        await Assert.That(document.Entries).IsEmpty();
    }

    [Test]
    public async Task Read_AnyLetterCase_GivesTheSameTreeAndSpans() {
        foreach (var fixture in Fixtures) {
            // A quoted name is the one place where the case has a meaning.
            var text = fixture.Replace("\"Mixed Case\"", "\"MIXED CASE\"", StringComparison.Ordinal);
            var expected = Read(text);
            string[] variants = [
                text.ToUpperInvariant(),
                text.ToLowerInvariant().Replace("\"mixed case\"", "\"MIXED CASE\"", StringComparison.Ordinal),
                string.Concat(text.Select(static (ch, index) => index % 2 == 0 ? char.ToUpperInvariant(ch) : char.ToLowerInvariant(ch)))
                    .Replace("\"mixed case\"", "\"MIXED CASE\"", StringComparison.OrdinalIgnoreCase),
            ];
            foreach (var variant in variants) {
                var actual = Read(variant);
                await Assert.That(Dump(actual)).IsEqualTo(Dump(expected));
                await Assert.That(string.Join("\n", actual.Entries)).IsEqualTo(string.Join("\n", expected.Entries));
            }
        }
    }

    [Test]
    public async Task Read_WordsOracleDoesNotReserve_AreNames() {
        string[] words = ["loop", "return", "constant", "body", "date", "count", "exit", "raise", "while", "open", "close", "delete",
            "merge", "execute", "forall", "pipe", "commit", "rollback", "savepoint", "continue", "language", "external", "record", "package",
            "true", "wrapped", "pragma", "out", "timestamp", "interval", "cast", "immediate"];
        foreach (var word in words) {
            var document = Read(InProcedure($"{word} := 1; {word}.x := {word}; {word}(1).y := 2; {word}(1); r.{word} := 3; x := r.{word} + 1;", $"{word} NUMBER(5);"));
            await Assert.That(string.Join("\n", document.Entries)).IsEmpty().Because(word);
            await Assert.That(((PlSqlVariable)Member(document, "P").Body!.Declarations[0]).Name.Folded).IsEqualTo(word.ToUpperInvariant());
            await Assert.That(Member(document, "P").Body!.Statements.Select(static statement => statement.GetType() == typeof(PlSqlCall)))
                // RETURN (1), OPEN (1) and the like: only RETURN takes a parenthesized value.
                .IsEquivalentTo([false, false, false, word != "return", false, false], TUnit.Assertions.Enums.CollectionOrdering.Matching).Because(word);
        }
        await Assert.That(Read(InProcedure("elsif := 1; x := elsif(1);")).Entries).IsEmpty();
        // A reserved word is a name only after a dot.
        await Assert.That(Read(InProcedure("x := r.type;")).Entries).IsEmpty();
        await Assert.That(Codes(Read(InProcedure("x := type;")))).IsEqualTo("PLSQL0101");
    }

    [Test]
    [Arguments("a OR b AND NOT c = d", "(A Or (B And (Not (C Equal D))))")]
    [Arguments("a - b - c * d / e", "((A Subtract B) Subtract ((C Multiply D) Divide E))")]
    [Arguments("a || b + c", "((A Concatenate B) Add C)")]
    [Arguments("-a ** b * c", "((Minus (A Power B)) Multiply C)")]
    [Arguments("a ** -b ** c", "((A Power (Minus B)) Power C)")]
    [Arguments("(a + b) * c", "((A Add B) Multiply C)")]
    [Arguments("a BETWEEN b AND c AND d", "((A Between B C) And D)")]
    [Arguments("a + 1 IS NOT NULL", "((A Add 1) IsNotNull)")]
    public async Task Read_Expression_FollowsOraclePrecedence(string text, string shape) =>
        await Assert.That(Shape(Expression<PlSqlExpression>(text))).IsEqualTo(shape);

    [Test]
    public async Task Read_Parentheses_DoNotShiftTheInnerSpan() {
        var document = Read(InProcedure("x := ((a + b)) * c;"));
        var product = (PlSqlBinary)((PlSqlAssignment)Member(document, "P").Body!.Statements[0]).Value;
        await Assert.That(TextOf(document, product.Range)).IsEqualTo("((a + b)) * c");
        await Assert.That(TextOf(document, product.Left.Range)).IsEqualTo("a + b");
    }

    [Test]
    public async Task Read_CallArguments_KeepTheirNamesAndStayUndecided() {
        var call = Expression<PlSqlCallOrIndex>("pkg.f(1, P_x => 2)");
        await Assert.That(call.Arguments.Select(static argument => argument.Name?.Folded)).IsEquivalentTo([null, "P_X"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(call.Arguments[1].Name!.Written).IsEqualTo("P_x");
        await Assert.That(call.Target).IsTypeOf<PlSqlMemberAccess>();
    }

    [Test]
    public async Task Read_SpecificationAndBodyInEitherOrder_GiveTheSameMembers() {
        const string Specification = "CREATE PACKAGE k IS\n PROCEDURE a(x NUMBER := 1);\n PROCEDURE a(x VARCHAR2);\n FUNCTION gone RETURN NUMBER;\nEND k;\n/\n";
        const string Body = "CREATE PACKAGE BODY k IS\n PROCEDURE own;\n PROCEDURE a(X varchar2) IS\n  PROCEDURE i IS BEGIN NULL; END;\n BEGIN NULL; END;\n"
            + " PROCEDURE a(x number) IS BEGIN NULL; END;\n PROCEDURE own IS BEGIN NULL; END;\nEND k;\n/\n";
        static IEnumerable<string> Members(PlSqlSourceSet set) => set.Members.Select(static member =>
            $"{member.Package}.{member.Name}({string.Join(",", member.Header.Parameters.Select(static p => ((PlSqlNamedType)p.Type).Name.Folded))}) {member.IsPublic} {member.Specification is not null} {member.Body is not null}");
        string[] expected = ["K.A(NUMBER) True True True", "K.A(VARCHAR2) True True True", "K.GONE() True True False", "K.A.I() False False True", "K.OWN() False False True"];

        foreach (var documents in new (string, string)[][] {
            [("a.sql", Specification + Body)], [("a.sql", Body + Specification)],
            [("a.pks", Specification), ("b.pkb", Body)], [("a.pkb", Body), ("b.pks", Specification)] }) {
            var set = PlSqlSourceSet.Read(documents);
            await Assert.That(Members(set)).IsEquivalentTo(expected);
            var entry = set.Coverage.Entries.Single();
            await Assert.That((entry.Kind, entry.Code, entry.Member)).IsEqualTo((CoverageEntryKind.MemberNotUnderstood, "PLSQL0110", "K.GONE"));
        }

        var specificationOnly = PlSqlSourceSet.Read([("a.pks", Specification)]);
        await Assert.That(specificationOnly.Coverage.IsComplete).IsTrue();
        await Assert.That(specificationOnly.Members.Length).IsEqualTo(3);
        await Assert.That(PlSqlSourceSet.Read([("a.pkb", Body)]).Coverage.IsComplete).IsTrue().Because("every member of a lone body is read");
    }

    private static readonly string[] Fixtures = [PlSqlFixtures.Demo, PlSqlFixtures.Everything, PlSqlFixtures.Sql, PlSqlFixtures.Context];

    private static string Without(string text, PlSqlToken token) =>
        text.Remove(token.Start, token.Length).Insert(token.Start, new string(' ', token.Length));

    [Test]
    public async Task Read_AnySingleTokenDeleted_KeepsTheAccountAndNeverThrows() {
        foreach (var fixture in Fixtures) {
            var errors = Read(fixture).Tokens.SkipLast(1).AsParallel()
                .Select(token => (token, Errors: AccountErrors(Read(Without(fixture, token)))))
                .Where(static result => result.Errors.Length > 0)
                .Select(static result => $"without '{result.token.Text}' at {result.token.Start}: {result.Errors}").ToList();
            await Assert.That(string.Join("\n", errors)).IsEmpty();
        }
    }

    [Test]
    [Arguments(PlSqlFixtures.Demo)]
    [Arguments(PlSqlFixtures.Context)]
    public async Task Read_AnySingleTokenDeleted_LosesNoOtherMember(string fixture) {
        var original = Read(fixture);
        var lost = new List<string>();
        var members = original.Subprograms.Where(static site => site is { Package: not null, IsNested: false }).ToList();
        // Without its header there is no package to find members in.
        foreach (var token in original.Tokens.SkipLast(1).SkipWhile(static token => token.Kind != PlSqlTokenKind.Procedure)) {
            var document = Read(Without(fixture, token));
            foreach (var (_, name, _, member) in members) {
                if (token.Index >= member.Range.Start && token.Index < member.Range.End)
                    continue;
                var found = document.Subprograms.Where(site => site.Name == name && site.Subprogram.Body is not null).ToList();
                if (found.Count != 1 || found[0].Subprogram.Body!.Statements.Length != member.Body!.Statements.Length)
                    lost.Add($"{name} without '{token.Text}' at {document.SpanOf(new(token.Index, token.Index))}");
            }
        }
        await Assert.That(string.Join("\n", lost)).IsEmpty();
    }

    [Test]
    public async Task Read_AnyTruncation_KeepsTheAccountAndSaysSo() {
        foreach (var fixture in Fixtures) {
            // The start of each token and a place inside it, up to the last unit's END.
            var lengths = Read(fixture).Tokens.SelectMany(static token => new[] { token.Start, token.Start + ((token.Length + 1) / 2) }).Distinct();
            var errors = lengths.AsParallel()
                .Select(length => (length, Document: Read(fixture[..length])))
                .Select(static result => (result.length, Errors: AccountErrors(result.Document)))
                .Where(static result => result.Errors.Length > 0)
                .Select(static result => $"the first {result.length} characters: {result.Errors}").ToList();
            await Assert.That(string.Join("\n", errors)).IsEmpty();
        }
        var end = PlSqlFixtures.Demo.LastIndexOf("END", StringComparison.Ordinal);
        var silent = Enumerable.Range(0, end).AsParallel()
            .Where(static length => Read(PlSqlFixtures.Demo[..length]).Entries.All(static entry => entry.Code is "PLSQL0204" or "PLSQL0201"));
        await Assert.That(string.Join(", ", silent)).IsEmpty();
    }

    [Test]
    public async Task Read_AnySuffix_KeepsTheAccountAndNeverThrows() {
        foreach (var fixture in Fixtures) {
            var errors = Read(fixture).Tokens.Select(static token => token.Start).Distinct().AsParallel()
                .Select(start => (start, Errors: AccountErrors(Read(fixture[start..]))))
                .Where(static result => result.Errors.Length > 0)
                .Select(static result => $"from character {result.start}: {result.Errors}").ToList();
            await Assert.That(string.Join("\n", errors)).IsEmpty();
        }
    }

    [Test]
    public async Task Read_TokensInAnyOrder_KeepTheAccountAndNeverThrow() {
        var words = Fixtures.SelectMany(static fixture => Read(fixture).Tokens.SkipLast(1)).Select(static token => token.Text.ToString()).ToArray();
        var errors = Enumerable.Range(0, 400).AsParallel().Select(seed => {
            var random = new Random(seed);
            var text = "CREATE PACKAGE BODY k IS " + string.Join(seed % 2 == 0 ? " " : "\n", Enumerable.Range(0, 200).Select(_ => words[random.Next(words.Length)]));
            return AccountErrors(Read(text)) is { Length: > 0 } wrong ? $"seed {seed}: {wrong}" : "";
        }).Where(static error => error.Length > 0).ToList();
        await Assert.That(string.Join("\n", errors)).IsEmpty();
    }

    [Test]
    public async Task Read_OneTokenRepeated_IsReadInOnePass() {
        // A rescan at each token would take minutes here, not milliseconds.
        var words = Fixtures.SelectMany(static fixture => Read(fixture).Tokens.SkipLast(1))
            .Where(static token => token.IsReserved || token.Kind is not (PlSqlTokenKind.Identifier or PlSqlTokenKind.Number or PlSqlTokenKind.String))
            .Select(static token => token.Text.ToString()).Concat(["LOOP", "WHILE", "ELSIF", "FORALL", "OPEN", "EXECUTE", "$IF", "$END", "x"]).Distinct();
        foreach (var word in words) {
            var document = Read("CREATE PROCEDURE p IS BEGIN " + string.Concat(Enumerable.Repeat(word + " ", 20_000)));
            await Assert.That(document.Uses.Contains(default)).IsFalse();
        }
    }

    [Test]
    public async Task Read_TenThousandLinePackage_ReportsItsParseTime() {
        var text = new StringBuilder("CREATE PACKAGE BODY big IS\n");
        var lines = 1;
        for (var member = 0; lines < 10_000; member++) {
            var procedure = $"""
                PROCEDURE p{member}(p_id IN NUMBER, p_out OUT VARCHAR2) IS
                  v_count PLS_INTEGER := 0;
                  v_text VARCHAR2(200) := 'start' || p_id;
                BEGIN
                  FOR i IN 1..p_id LOOP
                    IF v_count > 10 AND MOD(i, 2) = 0 OR p_id IS NULL THEN
                      v_text := v_text || ', ' || TO_CHAR(i * 2 + v_count) || CASE WHEN i = 1 THEN 'a' ELSE 'b' END;
                    ELSE
                      v_count := v_count + NVL(LENGTH(v_text), 0) - 1;
                    END IF;
                  END LOOP;
                  UPDATE t SET a = v_text WHERE id = p_id;
                  p_out := pkg.f(p_a => v_text, p_b => v_count);
                EXCEPTION
                  WHEN OTHERS THEN
                    RAISE_APPLICATION_ERROR(-20001, 'failed: ' || SQLERRM);
                END p{member};

                """;
            text.Append(procedure);
            lines += procedure.Count(static ch => ch == '\n');
        }
        text.Append("END big;\n/\n");

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var document = Read(text.ToString());
        watch.Stop();
        TestContext.Current!.Output.WriteLine($"{lines} lines, {document.Tokens.Length} tokens: {watch.ElapsedMilliseconds} ms");
        await Assert.That(document.Entries.All(static entry => entry.Code == "PLSQL0204")).IsTrue();
    }
}
