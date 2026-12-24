using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;
using Poly.Extensions.PlSql.Binding;
using Poly.Extensions.PlSql.Schema;
using Poly.Extensions.PlSql.Syntax;
using Poly.Introspection;

using static Poly.Tests.PlSql.PlSqlSourcePackage;

namespace Poly.Tests.PlSql;

public class PlSqlFailureShapeLoweringTests {
    private static PlSqlLowered Lower(string source) {
        var set = PlSqlSourceSet.Read([("a.sql", source)]);
        var schema = SchemaCatalog.Read([], OracleLengthSemantics.Byte, CancellationToken.None);
        return PlSqlLowering.Lower(set, schema, OracleLengthSemantics.Byte, CancellationToken.None);
    }

    private static IEnumerable<Node> Descendants(Node node) {
        yield return node;
        foreach (var child in node.Children)
            foreach (var descendant in Descendants(child))
                yield return descendant;
    }

    private const string Handlers = """
        CREATE PROCEDURE p IS
          e1 EXCEPTION;
          e2 EXCEPTION;
          e3 EXCEPTION;
          e4 EXCEPTION;
        BEGIN
          NULL;
        EXCEPTION
          WHEN OTHERS THEN NULL;
          WHEN e1 OR e2 THEN RAISE;
          WHEN e3 THEN RAISE e4;
          WHEN e1 THEN
        END;
        /
        """;

    [Test]
    public async Task Handlers_LowerOthersNamedAndOrList() {
        var lowered = Lower(Handlers);
        var clauses = Descendants(lowered.Root).OfType<TryCatchFinally>().Single().CatchClauses!;
        await Assert.That(clauses.Count).IsEqualTo(4);

        await Assert.That(clauses[0].ExceptionType).IsNull();
        await Assert.That(clauses[0].AlsoCatches).IsNull();

        var first = (TypeReference)clauses[1].ExceptionType!;
        await Assert.That(first.TypeName).IsEqualTo("E1");
        await Assert.That(clauses[1].AlsoCatches).IsNotNull();
        var second = (TypeReference)clauses[1].AlsoCatches!.Single();
        await Assert.That(second.TypeName).IsEqualTo("E2");
        await Assert.That(first.Location).IsNotNull();
        await Assert.That(second.Location).IsNotNull();

        await Assert.That(((TypeReference)clauses[2].ExceptionType!).TypeName).IsEqualTo("E3");
        await Assert.That(clauses[2].AlsoCatches).IsNull();

        var firstDefinition = lowered.Types.Single(pair => ReferenceEquals(pair.Node, first)).Type;
        var repeatedDefinition = lowered.Types.Single(pair => ReferenceEquals(pair.Node, clauses[3].ExceptionType)).Type;
        await Assert.That(firstDefinition).IsTypeOf<PlSqlExceptionDefinition>();
        await Assert.That(ReferenceEquals(firstDefinition, repeatedDefinition)).IsTrue();
        var secondDefinition = lowered.Types.Single(pair => ReferenceEquals(pair.Node, second)).Type;
        await Assert.That(ReferenceEquals(firstDefinition, secondDefinition)).IsFalse();
    }

    [Test]
    public async Task Raise_LowersBareToRethrowAndNamedToFoldedConstant() {
        var lowered = Lower(Handlers);
        var raises = Descendants(lowered.Root).OfType<ThrowStatement>().ToArray();
        var rethrow = raises.Single(static node => node.IsRethrow);
        await Assert.That(rethrow.Exception).IsTypeOf<Constant>();
        await Assert.That(((Constant)rethrow.Exception).Value).IsNull();
        await Assert.That(rethrow.Location).IsNotNull();

        var named = raises.Single(static node => !node.IsRethrow);
        await Assert.That(((Constant)named.Exception).Value).IsEqualTo("E4");
        await Assert.That(named.Location).IsNotNull();

        var failureSites = lowered.FailureSites;
        await Assert.That(failureSites.ContainsKey(rethrow.Id)).IsTrue();
        await Assert.That(failureSites[named.Id].Name).IsEqualTo("raise");
    }

    [Test]
    public async Task NullStatement_IsDistinctFromEmptyHandlerBody() {
        var lowered = Lower(Handlers);
        var clauses = Descendants(lowered.Root).OfType<TryCatchFinally>().Single().CatchClauses!;
        var nullBody = (Block)clauses[0].Body;
        await Assert.That(nullBody.Nodes.Count).IsEqualTo(1);
        await Assert.That(nullBody.Nodes[0]).IsTypeOf<Block>();
        await Assert.That(nullBody.Nodes[0].Location).IsNotNull();
        await Assert.That(lowered.FailureSites[nullBody.Nodes[0].Id].Name).IsEqualTo("null");

        var emptyBody = (Block)clauses[3].Body;
        await Assert.That(emptyBody.Nodes).IsEmpty();
        await Assert.That(emptyBody.Location).IsNotNull();
        await Assert.That(lowered.FailureSites[emptyBody.Id].Name).IsEqualTo("handler");
        await Assert.That(lowered.FailureSites.ContainsKey(clauses[0].Body.Id)).IsTrue();
        await Assert.That(clauses[0].Body.Location).IsNotNull();
    }

    [Test]
    public async Task TransactionControl_LowersToResolvedInvokeWithActionAndSavepoint() {
        const string source = """
            CREATE PROCEDURE p IS
            BEGIN
              COMMIT;
              ROLLBACK;
              ROLLBACK TO SAVEPOINT sp1;
              SAVEPOINT sp2;
            EXCEPTION
              WHEN OTHERS THEN
                COMMIT;
            END;
            /
            """;
        var lowered = Lower(source);
        var transactions = lowered.Members
            .Where(static pair => pair.Member is OracleTransactionMember)
            .Select(static pair => ((Invoke)pair.Node, (OracleTransactionMember)pair.Member))
            .ToArray();
        await Assert.That(transactions.Select(static item => item.Item2.Action).ToArray()).IsEquivalentTo([
            OracleTransactionAction.Commit,
            OracleTransactionAction.Rollback,
            OracleTransactionAction.RollbackToSavepoint,
            OracleTransactionAction.Savepoint,
            OracleTransactionAction.Commit,
        ]);
        await Assert.That(transactions[0].Item1.Arguments).IsEmpty();
        await Assert.That(transactions[1].Item1.Arguments).IsEmpty();
        await Assert.That(((Constant)transactions[2].Item1.Arguments.Single()).Value).IsEqualTo("SP1");
        await Assert.That(((Constant)transactions[3].Item1.Arguments.Single()).Value).IsEqualTo("SP2");
        await Assert.That(transactions[4].Item1.Arguments).IsEmpty();
        foreach (var (invoke, _) in transactions) {
            await Assert.That(invoke.Location).IsNotNull();
            await Assert.That(lowered.FailureSites[invoke.Id].Name).IsEqualTo("transaction");
        }
    }

    [Test]
    public async Task LocalExceptionsInTwoProcedures_AreTwoDefinitions_AndNeverLeakAcrossLowerings() {
        const string source = """
            CREATE PROCEDURE p IS
              e1 EXCEPTION;
            BEGIN
              NULL;
            EXCEPTION
              WHEN e1 THEN NULL;
            END;
            /
            CREATE PROCEDURE q IS
              e1 EXCEPTION;
            BEGIN
              NULL;
            EXCEPTION
              WHEN e1 THEN NULL;
            END;
            /
            """;
        var first = Lower(source);
        var second = Lower(source);
        static (PlSqlExceptionDefinition Definition, Node Node)[] Definitions(PlSqlLowered lowered) {
            var result = new List<(PlSqlExceptionDefinition Definition, Node Node)>();
            foreach (var clause in Descendants(lowered.Root).OfType<TryCatchFinally>()) {
                var node = clause.CatchClauses!.Single().ExceptionType!;
                var definition = (PlSqlExceptionDefinition)lowered.Types.Single(pair => ReferenceEquals(pair.Node, node)).Type;
                result.Add((definition, node));
            }
            return [.. result];
        }

        var firstDefinitions = Definitions(first);
        var secondDefinitions = Definitions(second);
        await Assert.That(firstDefinitions.Length).IsEqualTo(2);
        await Assert.That(firstDefinitions.All(static pair => pair.Definition.Name == "E1")).IsTrue();
        await Assert.That(ReferenceEquals(firstDefinitions[0].Definition, firstDefinitions[1].Definition)).IsFalse();
        await Assert.That(ReferenceEquals(firstDefinitions[0].Definition, secondDefinitions[0].Definition)).IsFalse();
        await Assert.That(ReferenceEquals(firstDefinitions[1].Definition, secondDefinitions[1].Definition)).IsFalse();
    }

    [Test]
    public async Task TransactionTarget_IsResolvedToOracleDefinition() {
        const string source = """
            CREATE PROCEDURE p IS
            BEGIN
              COMMIT;
            EXCEPTION
              WHEN OTHERS THEN
                ROLLBACK TO SAVEPOINT sp1;
            END;
            /
            """;
        var lowered = Lower(source);
        var members = Descendants(lowered.Root).OfType<Invoke>()
            .Select(static invoke => (Invoke: invoke, Member: (Member)invoke.Delegate))
            .ToArray();
        await Assert.That(members.Length).IsEqualTo(2);
        foreach (var (_, member) in members) {
            await Assert.That(member.Value).IsTypeOf<TypeReference>();
            var target = (TypeReference)member.Value;
            await Assert.That(target.TypeName).IsEqualTo("PLSQL");
            await Assert.That(lowered.Types.Any(pair =>
                ReferenceEquals(pair.Node, target) && ReferenceEquals(pair.Type, OracleDefinition.Standard))).IsTrue();
        }
        await Assert.That(lowered.Entries).IsEmpty();
    }
}
