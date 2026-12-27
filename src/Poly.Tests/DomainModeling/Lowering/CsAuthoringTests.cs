using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Extensions.Product;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// Direct tests for the internal <see cref="Cs"/> authoring layer: its types are the compile-time
/// boundary between expressions and statements, so the emitted node shapes and handle identity are the
/// semantic facts worth pinning here.
/// </summary>
public class CsAuthoringTests {
    [Test]
    public async Task VarRefHandles_ReferenceTheirDeclaredNodesByHandle() {
        var name = Cs.Param("name", Cs.String);
        var first = Cs.Local("value", Cs.String);
        var second = Cs.Local("value", Cs.String);

        var expression = name.Member("Length").Member("ToString").Invoke();
        var assignment = first.Assign(expression);

        await Assert.That(name.Ref.Declaration).IsSameReferenceAs(name.Node);
        await Assert.That(first.Declaration).IsNotSameReferenceAs(second.Declaration);
        await Assert.That(((Invoke)expression.Node).Delegate).IsTypeOf<Member>();
        var outerMember = (Member)((Invoke)expression.Node).Delegate;
        var innerMember = (Member)outerMember.Value;
        await Assert.That(innerMember.Value).IsSameReferenceAs(name.Node);
        await Assert.That(((Assignment)assignment.Node).Destination).IsSameReferenceAs(first.Declaration);
    }

    [Test]
    public async Task Builder_BuildsClassMethodControlFlowAsyncAndObjectCreation() {
        var token = Cs.Param("token", Cs.ClrType(typeof(CancellationToken)));
        var item = Cs.Local("item");
        var pending = Cs.Local("pending");
        var counter = Cs.Local("counter", Cs.Int);

        var method = Cs.Method("LoadAsync", Cs.NamedType("Task", typeArguments: [Cs.Bool]))
            .With(token)
            .Public()
            .Async()
            .Body(Cs.Block(
                [
                    Cs.Assign(counter, Cs.New(Cs.NamedType("Counter"))),
                    Cs.ForEach(
                        item,
                        Cs.This.Member("Items"),
                        Cs.Block(Cs.If(
                            Cs.And(
                                Cs.Not(Cs.Equal(item.Member("Name"), Cs.Null)),
                                Cs.TypeIs(item, Cs.NamedType("Patron"), pending.Name)),
                            Cs.Block(Cs.Assign(pending.Member("Count"), counter))))),
                    Cs.If(
                        Cs.NotEqual(counter.Member("Total"), Cs.IntValue(0)),
                        Cs.Block(Cs.Return(Cs.Await(Cs.Static(Cs.Type("Loader")).Call("LoadAsync", token))))),
                    Cs.Return(Cs.New(Cs.NamedType("Result"), counter)),
                ],
                [counter]))
            .Build();

        var unit = new CompilationUnitNode(
            Usings: ["System.Threading.Tasks"],
            Namespace: "Demo",
            Types: [Cs.Class("Service", method)],
            TopLevelStatements: null);
        var rendered = new CSharpGenerator().Generate(unit);

        await Assert.That(method.IsAsync).IsTrue();
        await Assert.That(method.Parameters!.Count).IsEqualTo(1);
        await Assert.That(method.Parameters![0]).IsSameReferenceAs(token.Node);
        var body = (Block)method.Body!;
        await Assert.That(body.Variables).Contains(counter.Declaration);
        await Assert.That(body.Nodes[1]).IsTypeOf<ForEachLoop>();
        await Assert.That(((ForEachLoop)body.Nodes[1]).LoopVariable).IsSameReferenceAs(item.Declaration);
        var ifStatement = (IfStatement)body.Nodes[2];
        var returned = (Return)((Block)ifStatement.ThenBranch).Nodes[0];
        await Assert.That(returned.Value).IsTypeOf<Await>();
        await Assert.That(((Await)returned.Value!).Operand).IsTypeOf<Invoke>();
        await Assert.That(((Return)body.Nodes[3]).Value).IsTypeOf<New>();
        await Assert.That(rendered).Contains("async");
        await Assert.That(rendered).Contains("foreach");
        await Assert.That(rendered).Contains("await");
        await Assert.That(rendered).Contains("new");
    }
}
