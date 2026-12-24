using Poly.Interpretation;
using Poly.Extensions.CSharp;

namespace Poly.Tests.Grammar;

public class CSharpCatchRoundTripTests {
    private static TryCatchFinally Try(CatchClause clause) =>
        new(new Block([new ThrowStatement(new Constant(null))]), [clause]);

    private static TryCatchFinally ReRead(string printed) =>
        (TryCatchFinally)CSharpLanguage.Read(printed).TopLevelStatements!.Single();

    [Test]
    public async Task FilteredCatch_PrintsFilterOutsideParens_AndRoundTrips() {
        var clause = new CatchClause(
            TypeReference.To(typeof(InvalidOperationException)),
            "ex",
            new Block([new ThrowStatement(new Constant(null)) { IsRethrow = true }])) {
            Filter = new Equal(new Variable("x"), new Constant(1L)),
        };
        var printed = CSharpLanguage.Write(Try(clause));

        await Assert.That(printed).Contains(") when (x == 1L)");
        await Assert.That(printed).DoesNotContain("ex when");
        var reRead = ReRead(printed);
        await Assert.That(CSharpLanguage.Write(reRead)).IsEqualTo(printed);
        var rereadClause = reRead.CatchClauses!.Single();
        await Assert.That(rereadClause.ExceptionType).IsNotNull();
        await Assert.That(rereadClause.VariableName).IsEqualTo("ex");
        await Assert.That(rereadClause.Filter).IsNotNull();
        await Assert.That(rereadClause.Filter!.ToString()).Contains("x ==");
        await Assert.That(((Block)rereadClause.Body).Nodes.Single()).IsTypeOf<ThrowStatement>();
        await Assert.That(((ThrowStatement)((Block)rereadClause.Body).Nodes.Single()).IsRethrow).IsTrue();
    }

    [Test]
    public async Task BareCatch_PrintsWithoutParens_AndRoundTrips() {
        var printed = CSharpLanguage.Write(Try(new CatchClause(null, null, new Block())));

        await Assert.That(printed).Contains("catch");
        await Assert.That(printed).DoesNotContain("catch (");
        var reRead = ReRead(printed);
        await Assert.That(CSharpLanguage.Write(reRead)).IsEqualTo(printed);
        var clause = reRead.CatchClauses!.Single();
        await Assert.That(clause.ExceptionType).IsNull();
        await Assert.That(clause.VariableName).IsNull();
        await Assert.That(clause.Filter).IsNull();
    }

    [Test]
    public async Task TypedCatch_WithVariable_AndRoundTrips() {
        var printed = CSharpLanguage.Write(Try(new CatchClause(
            TypeReference.To(typeof(ArgumentException)),
            "ex",
            new Block([new Return()]))));

        await Assert.That(printed).Contains("catch (");
        await Assert.That(printed).Contains("ex)");
        var reRead = ReRead(printed);
        await Assert.That(CSharpLanguage.Write(reRead)).IsEqualTo(printed);
        var clause = reRead.CatchClauses!.Single();
        await Assert.That(clause.ExceptionType).IsNotNull();
        await Assert.That(clause.VariableName).IsEqualTo("ex");
        await Assert.That(clause.Filter).IsNull();
    }

    [Test]
    public async Task AlsoCatches_PrintsOneCatchPerType_AndRoundTrips() {
        var clause = new CatchClause(
            TypeReference.To(typeof(ArgumentException)),
            null,
            new Block([new Return()])) {
            AlsoCatches = [TypeReference.To(typeof(InvalidOperationException))],
        };
        var printed = CSharpLanguage.Write(Try(clause));

        await Assert.That(printed.Split("catch (").Length - 1).IsEqualTo(2);
        await Assert.That(printed).Contains("ArgumentException");
        await Assert.That(printed).Contains("InvalidOperationException");
        var reRead = ReRead(printed);
        await Assert.That(CSharpLanguage.Write(reRead)).IsEqualTo(printed);
        await Assert.That(reRead.CatchClauses!.Count).IsEqualTo(2);
        await Assert.That(reRead.CatchClauses.All(static c => c.ExceptionType is not null && c.VariableName is null && c.Filter is null)).IsTrue();
    }

    [Test]
    public async Task FilteredCatchWithoutDeclaration_PrintsAndRoundTrips() {
        var clause = new CatchClause(null, null, new Block()) {
            Filter = new Constant(true),
        };
        var printed = CSharpLanguage.Write(Try(clause));

        await Assert.That(printed).Contains("catch when (true)");
        var reRead = ReRead(printed);
        await Assert.That(CSharpLanguage.Write(reRead)).IsEqualTo(printed);
        var rereadClause = reRead.CatchClauses!.Single();
        await Assert.That(rereadClause.ExceptionType).IsNull();
        await Assert.That(rereadClause.VariableName).IsNull();
        await Assert.That(rereadClause.Filter).IsNotNull();
    }
}
