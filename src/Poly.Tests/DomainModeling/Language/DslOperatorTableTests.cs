using Poly.DomainModeling.Ontology;
using Poly.Grammar;

namespace Poly.Tests.DomainModeling.Language;

/// <summary>
/// G-10: the operator table is where the expression driver reads precedence and associativity, so
/// adding an operator is a row and not a grammar edit (F-04's unary minus, F-05's <c>%</c>).
/// </summary>
public sealed class DslOperatorTableTests {
    private static BinaryRow Binary(DslOperatorTable table, DslTokenKind op, DslTokenKind? follow = null) =>
        table.BinaryRows.Single(r => r.Op == op && r.Follow == follow);

    [Test]
    public async Task Core_HasEveryProductBinaryRowAndTheNotPrefix() {
        var table = DslOperatorTable.Core();

        var binary = table.BinaryRows.Select(r => (r.Op, r.Follow)).ToHashSet();
        foreach (var op in new[] {
                     DslTokenKind.Or, DslTokenKind.And, DslTokenKind.Plus, DslTokenKind.Minus, DslTokenKind.Star,
                     DslTokenKind.Slash, DslTokenKind.Percent, DslTokenKind.Is, DslTokenKind.Eq, DslTokenKind.Neq,
                     DslTokenKind.Gt, DslTokenKind.Gte, DslTokenKind.Lt, DslTokenKind.Lte,
                 })
            await Assert.That(binary.Contains((op, null))).IsTrue();
        await Assert.That(binary.Contains((DslTokenKind.Is, DslTokenKind.Not))).IsTrue();
        // Two prefix rows and no others: `not` (operand = the compare level) and unary minus (#501, operand = a primary).
        await Assert.That(table.PrefixRows.Select(r => r.Op).OrderBy(op => op))
            .IsEquivalentTo(new[] { DslTokenKind.Minus, DslTokenKind.Not });
    }

    [Test]
    public async Task Core_PrecedenceOrder_OrAndCompareAddMul() {
        var table = DslOperatorTable.Core();

        var or = Binary(table, DslTokenKind.Or).Precedence;
        var and = Binary(table, DslTokenKind.And).Precedence;
        var compare = Binary(table, DslTokenKind.Gt).Precedence;
        var add = Binary(table, DslTokenKind.Plus).Precedence;
        var mul = Binary(table, DslTokenKind.Star).Precedence;

        await Assert.That(or).IsLessThan(and);
        await Assert.That(and).IsLessThan(compare);
        await Assert.That(compare).IsLessThan(add);
        await Assert.That(add).IsLessThan(mul);
        await Assert.That(Binary(table, DslTokenKind.Minus).Precedence).IsEqualTo(add);
        await Assert.That(Binary(table, DslTokenKind.Slash).Precedence).IsEqualTo(mul);
        await Assert.That(Binary(table, DslTokenKind.Percent).Precedence).IsEqualTo(mul);
        await Assert.That(table.Levels.Select(l => l.Precedence).SequenceEqual([or, and, compare, add, mul])).IsTrue();
    }

    [Test]
    public async Task Core_CompareIsNonAssociative_EveryOtherRowIsLeft() {
        var table = DslOperatorTable.Core();

        foreach (var op in new[] { DslTokenKind.Is, DslTokenKind.Eq, DslTokenKind.Neq, DslTokenKind.Gt, DslTokenKind.Gte, DslTokenKind.Lt, DslTokenKind.Lte })
            await Assert.That(Binary(table, op).Assoc).IsEqualTo(Assoc.None);
        foreach (var op in new[] { DslTokenKind.Or, DslTokenKind.And, DslTokenKind.Plus, DslTokenKind.Minus, DslTokenKind.Star, DslTokenKind.Slash, DslTokenKind.Percent })
            await Assert.That(Binary(table, op).Assoc).IsEqualTo(Assoc.Left);
        await Assert.That(Binary(table, DslTokenKind.Is, DslTokenKind.Not).Assoc).IsEqualTo(Assoc.None);
    }

    /// <summary><c>not</c> takes a comparison-level operand (comparisons bind tighter than <c>not</c>) and applies at that same head, so the result is an operand of <c>and</c>/<c>or</c> (#1526).</summary>
    [Test]
    public async Task Core_NotOperandIsTheCompareLevel_AndItAppliesThere() {
        var table = DslOperatorTable.Core();
        var not = table.PrefixRows.Single(r => r.Op == DslTokenKind.Not);

        await Assert.That(not.OperandPrecedence).IsEqualTo(Binary(table, DslTokenKind.Gt).Precedence);
        await Assert.That(table.HeadLevel(not)).IsEqualTo(table.LevelOf(DslTokenKind.Gt));
        await Assert.That(table.HeadLevel(not)).IsGreaterThan(table.LevelOf(DslTokenKind.And));
    }

    /// <summary>
    /// Unary minus (#501): its operand is a primary (a precedence above every binary level) and it applies at no
    /// level head, so it starts only where a primary starts and <c>-x * y</c> is <c>(-x) * y</c>.
    /// </summary>
    [Test]
    public async Task Core_MinusPrefixTakesAPrimaryOperand_AndHasNoHeadLevel() {
        var table = DslOperatorTable.Core();
        var minus = table.PrefixRows.Single(r => r.Op == DslTokenKind.Minus);
        var add = Binary(table, DslTokenKind.Plus).Precedence;
        var mul = Binary(table, DslTokenKind.Star).Precedence;

        await Assert.That(minus.OperandPrecedence).IsGreaterThan(mul);
        await Assert.That(minus.OperandPrecedence).IsGreaterThan(add);
        await Assert.That(table.HeadLevel(minus)).IsEqualTo(-1);
    }

    [Test]
    public async Task With_DuplicateRow_Throws() {
        var table = DslOperatorTable.Core();
        var again = new BinaryRow(DslTokenKind.Plus, 50, Assoc.Left, DomainExpression.Add);

        await Assert.That(() => table.With(again)).Throws<InvalidOperationException>();
        await Assert.That(() => table.With(new PrefixRow(DslTokenKind.Not, 50, DomainExpression.Not))).Throws<InvalidOperationException>();
    }

    /// <summary>A row registered on a copy of the table parses with no grammar change: <c>in</c> binds tighter than a sum and looser than a product.</summary>
    [Test]
    public async Task With_ExtraRow_ParsesWithNoGrammarEdit() {
        var table = DslOperatorTable.Core().With(new BinaryRow(
            DslTokenKind.In, 55, Assoc.Left, (left, right) => DomainExpression.Equal(left, right)));

        var reader = new DslTokenReader("a in b * c");
        var cursor = new DslCursor(reader, new Matcher<DslToken, DslTokenKind>(DslGrammar.Core, reader));
        var parsed = new DslExpressionParser(cursor, operators: table).ParseExpression();

        await Assert.That(cursor.Current.Kind).IsEqualTo(DslTokenKind.EndOfFile);
        var comparison = (Comparison)parsed;
        await Assert.That(comparison.Kind).IsEqualTo(ComparisonKind.Equal);
        await Assert.That(((PropertyAccess)comparison.Left).Name).IsEqualTo("a");
        await Assert.That(comparison.Right).IsTypeOf<Poly.DomainModeling.Ontology.Multiply>();
    }

    /// <summary>
    /// The prefix-row guard is still live: a binary row that changes the head level of a prefix with a precedence
    /// between levels (here a custom prefix at 45) is refused. A row tighter than comparison (55) is part of the
    /// <c>not</c> operand, and <c>not a in b</c> parses as <c>not (a in b)</c>.
    /// </summary>
    [Test]
    public async Task With_RowInsideACustomPrefixOperandGap_IsRefused_AndNotTakesATighterRow() {
        var custom = DslOperatorTable.Core().With(new PrefixRow(DslTokenKind.Plus, 45, DomainExpression.Not));
        var refused = Assert.Throws<InvalidOperationException>(() => custom.With(new BinaryRow(
            DslTokenKind.In, 45, Assoc.Left, DomainExpression.Equal)));
        await Assert.That(refused.Message).Contains("precedence 45");
        await Assert.That(refused.Message).Contains("would change how prefix 'Plus' binds");

        var table = DslOperatorTable.Core().With(new BinaryRow(DslTokenKind.In, 55, Assoc.Left, DomainExpression.Equal));
        var reader = new DslTokenReader("not a in b");
        var cursor = new DslCursor(reader, new Matcher<DslToken, DslTokenKind>(DslGrammar.Core, reader));
        var parsed = new DslExpressionParser(cursor, operators: table).ParseExpression();

        await Assert.That(parsed).IsTypeOf<Poly.DomainModeling.Ontology.Not>();
        await Assert.That(cursor.Current.Kind).IsEqualTo(DslTokenKind.EndOfFile);
    }

    private static ExpressionFormRegistry TemporalClaims() {
        var forms = new ExpressionFormRegistry();
        forms.RegisterBinaryClaim(DslTokenKind.Plus, DateOperationFold.Plus);
        forms.RegisterBinaryClaim(DslTokenKind.Minus, DateOperationFold.Minus);
        return forms;
    }

    private static readonly Duration TwoHours = new(2, DurationUnit.Hours);

    /// <summary>G-20: a library claims <c>+</c>/<c>-</c> as a claim on the operator table's own row, and the row fold returns the claim.</summary>
    [Test]
    public async Task TemporalClaim_IsARowOfTheOperatorTable() {
        var table = DslOperatorTable.Core(TemporalClaims());

        var claimed = table.Claim(DslTokenKind.Plus, new Now(), TwoHours);
        await Assert.That(claimed).IsTypeOf<DateOperation>();
        await Assert.That(((DateOperation)claimed!).Kind).IsEqualTo(DateOperationKind.AddHours);
        await Assert.That(((Literal)((DateOperation)claimed).Offset).Value).IsEqualTo(2L);

        var viaRow = (DateOperation)Binary(table, DslTokenKind.Plus).Fold(new Now(), TwoHours);
        await Assert.That(viaRow.Kind).IsEqualTo(DateOperationKind.AddHours);
        await Assert.That(((Literal)viaRow.Offset).Value).IsEqualTo(2L);
        var minus = (DateOperation)Binary(table, DslTokenKind.Minus).Fold(new Now(), TwoHours);
        await Assert.That(((Literal)minus.Offset).Value).IsEqualTo(-2L);
        var viaFold = (DateOperation)table.Fold(DslTokenKind.Plus, new Now(), TwoHours);
        await Assert.That(viaFold.Kind).IsEqualTo(DateOperationKind.AddHours);
    }

    /// <summary>An unclaimed pair is the row's own fallback, in one place: <c>Claim</c> is null and the row folds to the plain node.</summary>
    [Test]
    public async Task UnclaimedPair_ClaimIsNull_AndTheRowFoldsToPlainAdd() {
        var table = DslOperatorTable.Core(TemporalClaims());
        var age = DomainExpression.Property("Age");
        var one = DomainExpression.Literal(1L, new DomainTypeReference("Number"));

        await Assert.That(table.Claim(DslTokenKind.Plus, age, one)).IsNull();
        var add = (Poly.DomainModeling.Ontology.Add)Binary(table, DslTokenKind.Plus).Fold(age, one);
        await Assert.That(add.Left).IsSameReferenceAs(age);
        await Assert.That(add.Right).IsSameReferenceAs(one);
        var subtract = (Poly.DomainModeling.Ontology.Subtract)table.Fold(DslTokenKind.Minus, age, one);
        await Assert.That(subtract.Left).IsSameReferenceAs(age);
        await Assert.That(subtract.Right).IsSameReferenceAs(one);
    }

    [Test]
    public async Task Core_WithNoClaims_PlusIsPlainAdd() {
        var table = DslOperatorTable.Core();

        await Assert.That(table.Claim(DslTokenKind.Plus, new Now(), TwoHours)).IsNull();
        var now = new Now();
        var add = (Poly.DomainModeling.Ontology.Add)Binary(table, DslTokenKind.Plus).Fold(now, TwoHours);
        await Assert.That(add.Left).IsSameReferenceAs(now);
        await Assert.That(add.Right).IsSameReferenceAs(TwoHours);
    }

    /// <summary>Claims survive <c>With</c> (F-04 and F-05 add rows through it): the copy still claims and its <c>+</c> row still folds the claim.</summary>
    [Test]
    public async Task CoreWithRow_StillClaims() {
        var table = DslOperatorTable.Core(TemporalClaims())
            .With(new BinaryRow(DslTokenKind.In, 55, Assoc.Left, DomainExpression.Equal))
            .With(new PrefixRow(DslTokenKind.Plus, 50, DomainExpression.Not));

        await Assert.That(table.Claim(DslTokenKind.Plus, new Now(), TwoHours)).IsTypeOf<DateOperation>();
        await Assert.That(Binary(table, DslTokenKind.Plus).Fold(new Now(), TwoHours)).IsTypeOf<DateOperation>();
    }

    /// <summary>A claim may sit on any binary row of the core table, not just <c>+</c>/<c>-</c>: <c>Core</c> wraps every row.</summary>
    [Test]
    public async Task ClaimOnAnotherRow_WrapsThatRow() {
        var forms = new ExpressionFormRegistry();
        forms.RegisterBinaryClaim(DslTokenKind.Star, (l, r) => l is Duration ? DomainExpression.Literal(0L) : null);
        var table = DslOperatorTable.Core(forms);

        await Assert.That(Binary(table, DslTokenKind.Star).Fold(TwoHours, new Now())).IsTypeOf<Literal>();
        await Assert.That(Binary(table, DslTokenKind.Star).Fold(new Now(), TwoHours)).IsTypeOf<Poly.DomainModeling.Ontology.Multiply>();
    }

    /// <summary>A claim wraps the plain row of an operator, not its follow-word variants: a claim on <c>is</c> leaves <c>is not</c> alone.</summary>
    [Test]
    public async Task ClaimOnIs_DoesNotAffectIsNot() {
        var forms = new ExpressionFormRegistry();
        forms.RegisterBinaryClaim(DslTokenKind.Is, (l, r) => DomainExpression.Literal(true));
        var table = DslOperatorTable.Core(forms);

        await Assert.That(Binary(table, DslTokenKind.Is).Fold(TwoHours, new Now())).IsTypeOf<Literal>();
        await Assert.That(Binary(table, DslTokenKind.Is, DslTokenKind.Not).Fold(TwoHours, new Now())).IsTypeOf<Comparison>();
    }

    /// <summary>A table snapshots the claims when <c>Core</c> builds it: a claim registered afterwards is ignored.</summary>
    [Test]
    public async Task ClaimRegisteredAfterCore_IsIgnoredByThatTable() {
        var forms = new ExpressionFormRegistry();
        var table = DslOperatorTable.Core(forms);
        forms.RegisterBinaryClaim(DslTokenKind.Plus, DateOperationFold.Plus);

        await Assert.That(table.Claim(DslTokenKind.Plus, new Now(), TwoHours)).IsNull();
        await Assert.That(DslOperatorTable.Core(forms).Claim(DslTokenKind.Plus, new Now(), TwoHours)).IsNotNull();
    }

    [Test]
    public async Task Claim_ForOpWithoutRow_Throws() {
        var table = DslOperatorTable.Core(TemporalClaims());

        var ex = Assert.Throws<InvalidOperationException>(() => table.Claim(DslTokenKind.In, new Now(), TwoHours));
        await Assert.That(ex.Message).Contains("In");
    }

    [Test]
    public async Task RegisterBinaryClaim_ForOpWithoutRow_Throws() {
        var forms = new ExpressionFormRegistry();

        var ex = Assert.Throws<InvalidOperationException>(() =>
            forms.RegisterBinaryClaim(DslTokenKind.In, (l, r) => null));
        await Assert.That(ex.Message).Contains("In");
    }

    /// <summary>
    /// G-20: the binary-fold bridge is gone; a library claims <c>+</c>/<c>-</c> through the operator table.
    /// Reflection by full name, so this compiles whether or not the symbols exist; the guard names the replacements.
    /// </summary>
    [Test]
    public async Task BinaryFoldBridge_IsRetired() {
        var dsl = typeof(DslOperatorTable).Assembly;
        var domain = typeof(Poly.DomainModeling.Meaning.ExpressionFormRegistry).Assembly;
        var registry = typeof(Poly.DomainModeling.Meaning.ExpressionFormRegistry);

        await Assert.That(domain.GetType("Poly.DomainModeling.Meaning.IBinaryExpressionFold")).IsNull();
        await Assert.That(registry.GetMethod("RegisterBinaryFold")).IsNull();
        await Assert.That(registry.GetMethod("TryFoldBinary")).IsNull();

        await Assert.That(dsl.GetType("Poly.Extensions.Dsl.ExpressionFormRegistryDslExtensions")!.GetMethod("RegisterBinaryClaim")).IsNotNull();
        await Assert.That(domain.GetType("Poly.DomainModeling.Libraries.Temporal.DateOperationFold")).IsNotNull();
    }

    /// <summary>The same token with no row is not an operator: the default table does not know <c>in</c>.</summary>
    [Test]
    public async Task Core_DoesNotKnowAnUnregisteredOperator() {
        await Assert.That(() => DslExpressionFragment.ParseExpressionFragment("a in b")).Throws<FormatException>();
    }
}