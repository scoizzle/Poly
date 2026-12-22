using Poly.Extensions.PlSql.Syntax;

using static Poly.Tests.PlSql.Syntax.PlSqlSyntaxInspection;

namespace Poly.Tests.PlSql.Syntax;

/// <summary>
/// What only the context decides: whether a word is a keyword or a name, and what can see a subprogram. Internal for the
/// same reason as <see cref="PlSqlReaderTests"/>.
/// </summary>
public class PlSqlReaderContextTests {
    private static PlSqlSourceSet ReadSet(string text) => PlSqlSourceSet.Read([("a.sql", text)]);

    private static PlSqlDocument Read(string text) => ReadSet(text).Documents.Single();

    private static string InProcedure(string statements, string declarations = "") =>
        $"CREATE PROCEDURE p IS {declarations} BEGIN\n{statements}\nnext_one := 1;\nEND p;\n/\n";

    private static PlSqlBody BodyOf(PlSqlDocument document) => ((PlSqlStandaloneSubprogram)document.Units[0]).Subprogram.Body!;

    private static string Statements(PlSqlDocument document) =>
        string.Join(" ", BodyOf(document).Statements.Select(static statement => statement.GetType().Name["PlSql".Length..]));

    private static string Entries(PlSqlDocument document) => string.Join("\n", document.Entries);

    // LOOP and ELSIF are not reserved, so each is a name wherever an operand must stand.
    [Test]
    [Arguments("FOR i IN 1..loop LOOP x := 1; END LOOP;", "NumericFor")]
    [Arguments("FOR i IN REVERSE loop..3 LOOP x := 1; END LOOP;", "NumericFor")]
    [Arguments("FOR i IN REVERSE 1..loop + loop LOOP x := 1; END LOOP;", "NumericFor")]
    [Arguments("FOR loop IN 1..3 LOOP x := loop; END LOOP;", "NumericFor")]
    [Arguments("WHILE loop > 0 LOOP x := 1; END LOOP;", "While")]
    [Arguments("WHILE loop LOOP LOOP x := 1; END LOOP; END LOOP;", "While")]
    [Arguments("WHILE NOT loop LOOP x := 1; END LOOP loop;", "While")]
    [Arguments("WHILE while LOOP x := 1; END LOOP;", "While")]
    [Arguments("WHILE a LIKE loop ESCAPE loop LOOP x := 1; END LOOP;", "While")]
    [Arguments("WHILE CASE WHEN a THEN loop ELSE loop END LOOP x := 1; END LOOP;", "While")]
    [Arguments("WHILE CASE WHEN a THEN b END LOOP x := 1; END LOOP;", "While")]
    [Arguments("WHILE f(loop, a => loop) = r.loop LOOP x := 1; END LOOP;", "While")]
    [Arguments("WHILE elsif > 0 LOOP x := elsif; END LOOP;", "While")]
    [Arguments("IF elsif = 1 THEN x := 1; ELSIF elsif > loop THEN x := elsif + 1; END IF;", "If")]
    [Arguments("IF a THEN elsif(1); elsif(1).b := 2; ELSIF (b) THEN x := 1; END IF;", "If")]
    [Arguments("CASE loop WHEN loop THEN LOOP EXIT loop WHEN loop; END LOOP; ELSE loop := 1; END CASE;", "CaseStatement")]
    [Arguments("<<loop>> LOOP EXIT loop; END LOOP loop;", "Label Loop")]
    [Arguments("loop; loop(1); loop := loop; GOTO loop; RAISE loop;", "Call Call Assignment Goto Raise")]
    [Arguments("SELECT a loop, b elsif INTO x, y FROM t loop WHERE loop.a = 1;", "SelectInto")]
    [Arguments("SELECT a INTO x FROM t loop JOIN u ON loop.a = u.a;", "SelectInto")]
    public async Task Read_ContextWordAsAName_IsRead(string text, string statements) {
        var document = Read(InProcedure(text));
        await Assert.That(Entries(document)).IsEmpty();
        await Assert.That(Statements(document)).IsEqualTo(statements + " Assignment");
    }

    [Test]
    [Arguments("x := loop + ;")]
    [Arguments("x := elsif + ;")]
    [Arguments("x := a loop;")]
    [Arguments("f(loop loop);")]
    [Arguments("WHILE a > LOOP x := 1; END LOOP;")]
    [Arguments("WHILE (a LOOP x := 1; END LOOP;")]
    [Arguments("EXECUTE IMMEDIATE loop USING loop;")]
    [Arguments("x := 1 2 CASE WHEN a THEN loop END;")]
    public async Task Read_ContextWordInAnUnreadStatement_HasOneEntryAndTheNextIsRead(string text) {
        var document = Read(InProcedure(text));
        await Assert.That(document.Entries.Length).IsEqualTo(1).Because(Entries(document));
        await Assert.That(TextOf(document, BodyOf(document).Statements[^1].Range)).IsEqualTo("next_one := 1;");
    }

    [Test]
    [Arguments("CREATE PROCEDURE loop IS BEGIN NULL; END loop;\n/\n")]
    [Arguments("CREATE PROCEDURE loop IS BEGIN LOOP NULL; END LOOP; IF a THEN LOOP NULL; END LOOP; END IF; END loop;\n/\n")]
    [Arguments("CREATE PACKAGE BODY loop IS PROCEDURE loop IS BEGIN LOOP NULL; END LOOP; END loop; END loop;\n/\n")]
    [Arguments("CREATE PROCEDURE p IS loop loop; x loop := 1; BEGIN <<loop>> BEGIN NULL; END loop; END p;\n/\n")]
    [Arguments("CREATE FUNCTION f RETURN wrapped DETERMINISTIC IS BEGIN NULL; END f;\n/\n")]
    [Arguments("CREATE PROCEDURE p IS language java; external library; BEGIN NULL; END p;\n/\n")]
    [Arguments("CREATE PACKAGE body IS PROCEDURE p; END body;\n/\n")]
    [Arguments("CREATE PACKAGE BODY body IS PROCEDURE body IS BEGIN NULL; END body; END body;\n/\n")]
    public async Task Read_MemberOrTypeNamedAfterAWord_IsRead(string text) {
        var document = Read(text);
        await Assert.That(Entries(document)).IsEmpty();
        await Assert.That(document.Units.Length).IsEqualTo(1);
    }

    [Test]
    [Arguments("CREATE PACKAGE BODY k IS PROCEDURE loop IS BEGIN x := := 1; IF a b; END loop; PROCEDURE q IS BEGIN last_one := 1; END q; END k;\n/\n")]
    [Arguments("CREATE PACKAGE BODY k IS PROCEDURE loop IS BEGIN IF a THEN x := 1; END loop; PROCEDURE q IS BEGIN last_one := 1; END q; END k;\n/\n")]
    [Arguments("CREATE PACKAGE BODY k IS x loop := 1 2; PROCEDURE q IS BEGIN last_one := 1; END q; END k;\n/\n")]
    public async Task Read_DamageAroundTheNameLoop_LosesNoOtherMember(string text) {
        var document = Read(text);
        await Assert.That(document.Entries.IsEmpty).IsFalse();
        await Assert.That(document.Subprograms.Single(static site => site.Name == "Q").Subprogram.Body!.Statements.Length).IsEqualTo(1);
    }

    [Test]
    [Arguments("1..10", "", true, "1")]
    [Arguments("reverse..10", "", true, "reverse")]
    [Arguments("a..10", "", true, "a")]
    [Arguments("-1..10", "", true, "-1")]
    [Arguments("+1..10", "", true, "+1")]
    [Arguments("(a)..10", "", true, "a")]
    [Arguments("..10", "", false, "REVERSE")]
    [Arguments(".x..10", "", false, "REVERSE.x")]
    [Arguments("* 2..10", "", false, "REVERSE* 2")]
    [Arguments("|| 2..10", "", false, "REVERSE|| 2")]
    // A sign or a parenthesis fits both readings, so what is declared decides.
    [Arguments("+ 1 .. 10", "reverse NUMBER;", false, "REVERSE+ 1")]
    [Arguments("- 1 .. 10", "reverse NUMBER;", false, "REVERSE- 1")]
    [Arguments("(a)..10", "FUNCTION reverse(a NUMBER) RETURN NUMBER;", false, "REVERSE(a)")]
    [Arguments("1..10", "reverse NUMBER;", true, "1")]
    public async Task Read_Reverse_IsAWordOnlyWhereNoVariableFits(string rest, string declarations, bool isReverse, string low) {
        var document = Read(InProcedure($"FOR i IN REVERSE{(rest[0] is >= '0' and <= '9' or 'r' or 'a' ? " " : "")}{rest} LOOP x := 1; END LOOP;", declarations));
        await Assert.That(Entries(document)).IsEmpty();
        var loop = (PlSqlNumericFor)BodyOf(document).Statements[0];
        await Assert.That(loop.IsReverse).IsEqualTo(isReverse);
        await Assert.That(TextOf(document, loop.Low.Range)).IsEqualTo(low);
    }

    [Test]
    public async Task Read_ReverseAsAParameterOrALoopIndex_IsTheVariable() {
        var document = Read("CREATE PROCEDURE p(reverse NUMBER) IS BEGIN FOR i IN reverse + 1..10 LOOP NULL; END LOOP; END;\n/\n"
            + "BEGIN FOR reverse IN 1..3 LOOP FOR i IN reverse - 1..10 LOOP NULL; END LOOP; END LOOP; FOR i IN REVERSE -1..10 LOOP NULL; END LOOP; END;\n/\n");
        await Assert.That(Entries(document)).IsEmpty();
        await Assert.That(Forms(document).OfType<PlSqlNumericFor>().Select(static loop => loop.IsReverse))
            .IsEquivalentTo([false, false, false, true], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments("CREATE PROCEDURE p IS BEGIN reverse := 1; FOR i IN REVERSE +1..10 LOOP NULL; END LOOP; END;\n/\n")]
    [Arguments("CREATE PROCEDURE p IS BEGIN BEGIN reverse; END; FOR i IN REVERSE +1..10 LOOP NULL; END LOOP; END;\n/\n")]
    [Arguments("CREATE PROCEDURE p IS x NUMBER; BEGIN reverse.y := 1; FOR i IN REVERSE +1..10 LOOP NULL; END LOOP; END;\n/\n")]
    public async Task Read_ReverseUsedButNotDeclared_DoesNotMakeTheWordAVariable(string text) {
        var document = Read(text);
        await Assert.That(Entries(document)).IsEmpty();
        await Assert.That(Forms(document).OfType<PlSqlNumericFor>().Single().IsReverse).IsTrue();
    }

    [Test]
    [Arguments("reverse := 1;")]
    [Arguments("reverse;")]
    [Arguments("reverse.x := 1;")]
    [Arguments("reverse%x;")]
    [Arguments("loop;")]
    [Arguments("elsif;")]
    public async Task Read_ContextWordFirstInADocument_IsLedgered(string text) {
        var document = Read(text);
        await Assert.That(document.Entries.Length).IsGreaterThan(0);
        await Assert.That(document.Uses.All(static use => use == PlSqlTokenUse.Ledger)).IsTrue();
    }

    [Test]
    public async Task Read_LabelsBeforeATopLevelBlock_AreInTheTree() {
        var document = Read("<<one>> <<two>>\nBEGIN NULL; END two;\n/\n");
        await Assert.That(Entries(document)).IsEmpty();
        var block = (PlSqlAnonymousBlock)document.Units.Single();
        await Assert.That(block.Labels.Select(static label => label.Name.Folded)).IsEquivalentTo(["ONE", "TWO"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments("<<orphan>>\n/\n")]
    [Arguments("<<orphan>>")]
    [Arguments("<<orphan>> <<other>> x := 1;\n/\n")]
    public async Task Read_LabelWithoutABlock_IsInsideOneEntry(string text) {
        var document = Read(text);
        var entry = document.Entries.Single();
        await Assert.That((entry.Code, entry.Span!.Column)).IsEqualTo(("PLSQL0101", 1));
        await Assert.That(document.Uses[..3].All(static use => use == PlSqlTokenUse.Ledger)).IsTrue();
        await Assert.That(entry.Span.EndColumn).IsGreaterThanOrEqualTo("<<orphan>>".Length + 1);
    }

    [Test]
    public async Task Read_SubprogramInAnAnonymousBlock_IsLocalToIt() {
        const string Block = "DECLARE PROCEDURE hidden; PROCEDURE hidden IS BEGIN NULL; END; BEGIN hidden; END;\n/\n";
        var set = ReadSet(Block + Block);
        await Assert.That(set.Coverage.IsComplete).IsTrue();
        await Assert.That(set.Members.Select(static member => (member.Name, member.IsPublic, member.Body!.Subprogram.Body is not null)))
            .IsEquivalentTo([("HIDDEN", false, true), ("HIDDEN", false, true)]);
        var blocks = set.Documents[0].Units.Cast<PlSqlAnonymousBlock>().ToList();
        for (var i = 0; i < 2; i++)
            await Assert.That(ReferenceEquals(set.Members[i].LocalTo, blocks[i].Block.Body)).IsTrue();
    }

    [Test]
    public async Task Read_SubprogramInANestedBlock_KnowsTheBlockThatDeclaresIt() {
        var set = ReadSet("""
            CREATE PACKAGE k IS PROCEDURE outer_p; PROCEDURE init_only; END k;
            /
            CREATE PACKAGE BODY k IS
              PROCEDURE outer_p IS
                PROCEDURE inner_p IS BEGIN NULL; END;
              BEGIN
                DECLARE PROCEDURE inner_p; BEGIN NULL; END;
                DECLARE PROCEDURE inner_p IS BEGIN NULL; END; BEGIN NULL; END;
              END;
            BEGIN
              DECLARE PROCEDURE init_only IS BEGIN NULL; END; BEGIN NULL; END;
            END k;
            /
            """);
        var body = ((PlSqlPackage)set.Documents[0].Units[1]).Body;
        var outer = (PlSqlSubprogram)body.Declarations[0];
        var inner = set.Members.Where(static member => member.Name == "OUTER_P.INNER_P").ToList();
        await Assert.That(inner.Count).IsEqualTo(3);
        await Assert.That(inner.Count(member => ReferenceEquals(member.LocalTo, outer.Body))).IsEqualTo(1);
        await Assert.That(inner.Select(static member => member.LocalTo).Distinct(ReferenceEqualityComparer.Instance).Count()).IsEqualTo(3);
        // Neither the other block's body nor the initialization's own procedure defines what was only declared.
        await Assert.That(set.Coverage.Entries.Select(static entry => (entry.Code, entry.Member!)))
            .IsEquivalentTo([("PLSQL0110", "K.OUTER_P.INNER_P"), ("PLSQL0110", "K.INIT_ONLY")]);
        await Assert.That(set.Members.Where(static member => member.LocalTo is null).Select(static member => member.Name)).IsEquivalentTo(["OUTER_P", "INIT_ONLY"]);
        await Assert.That(set.Members.Where(static member => member.LocalTo is not null).Any(static member => member.IsPublic)).IsFalse();
    }

    [Test]
    public async Task Read_SubprogramInsideAnUnnamedOne_IsNotPublic() {
        var set = ReadSet("CREATE PROCEDURE (x NUMBER) IS PROCEDURE i IS BEGIN NULL; END i; BEGIN NULL; END;\n/\n");
        var member = set.Members.Single();
        await Assert.That((member.Name, member.IsPublic, member.LocalTo is null)).IsEqualTo(("I", false, false));
    }

    [Test]
    // A forward declaration, a specification's member, and both.
    [Arguments("CREATE PACKAGE BODY k IS PROCEDURE a(x &t); END k;\n/\n", 1)]
    [Arguments("CREATE PACKAGE k IS PROCEDURE a(x &t); END k;\n/\nCREATE PACKAGE BODY k IS END k;\n/\n", 1)]
    [Arguments("CREATE PACKAGE k IS PROCEDURE a(x NUMBER); END k;\n/\nCREATE PACKAGE BODY k IS PROCEDURE a(x &t); END k;\n/\n", 1)]
    [Arguments("CREATE PACKAGE k IS PROCEDURE a(x &t); END k;\n/\nCREATE PACKAGE BODY k IS PROCEDURE a(x &t); END k;\n/\n", 2)]
    [Arguments("CREATE PACKAGE k IS PROCEDURE a(x NUMBER); END k;\n/\nCREATE PACKAGE BODY k IS PROCEDURE &a(x NUMBER) IS BEGIN NULL; END; END k;\n/\n", 1)]
    public async Task Read_UnreadHeader_GivesNoMissingBodyEntry(string text, int entries) {
        var coverage = ReadSet(text).Coverage;
        await Assert.That(coverage.Entries.Count).IsEqualTo(entries).Because(string.Join("\n", coverage.Entries));
        await Assert.That(coverage.Entries.Any(static entry => entry.Code == "PLSQL0110")).IsFalse();
    }
}
