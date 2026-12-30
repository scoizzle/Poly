using System.Collections;
using System.Reflection;

using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.Extensions.CSharp;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// A <c>many</c> navigation is printed as <c>IReadOnlyList&lt;T&gt;</c>. The getter must not hand out the
/// live private <c>List&lt;T&gt;</c>: a caller can downcast that and mutate the aggregate, skipping every
/// generated guard, subscription registration and constraint (#556, #541).
/// </summary>
public sealed class CollectionNavigationReadOnlyTests {
    private const string Dsl = """
        domain Shop
        Line: entity {
          Qty: Number
        }
        Cart: entity {
          lines: many Line
          Add: action { create in lines { Qty: 1 } }
        }
        """;

    private static Assembly Print() => PrintedModule.For(Dsl).Assembly.Value;

    [Test]
    public async Task CollectionNavigation_Getter_ReturnsACopyThatCannotMutateTheAggregate() {
        var asm = Print();
        var line = ExportedCSharp.CreateEntity(asm, "Line", ("qty", 1L));
        var cart = ExportedCSharp.CreateEntity(asm, "Cart");
        var property = asm.GetType("Cart")!.GetProperty("Lines", PrintedMembers.Any)!;
        await Assert.That(property.GetMethod!.IsAssembly).IsTrue().Because("create-in makes the collection write-only internal");
        var lines = (IList)property.GetValue(cart)!;

        lines.Add(line);

        var after = (IEnumerable)property.GetValue(cart)!;
        await Assert.That(after.Cast<object>().Count()).IsEqualTo(0);
    }

    [Test]
    public async Task CollectionNavigation_Getter_StillExposesTheAttachedChildren() {
        var asm = Print();
        var cart = ExportedCSharp.CreateEntity(asm, "Cart");
        var created = asm.GetType("Cart")!
            .GetMethod("CreateLines", PrintedMembers.Any)!
            .Invoke(cart, [1L])!;
        await Assert.That((bool)created.GetType().GetProperty("IsSuccess")!.GetValue(created)!).IsTrue();

        var lines = (IEnumerable)asm.GetType("Cart")!
            .GetProperty("Lines", PrintedMembers.Any)!.GetValue(cart)!;

        await Assert.That(lines.Cast<object>().Count()).IsEqualTo(1);
    }
}