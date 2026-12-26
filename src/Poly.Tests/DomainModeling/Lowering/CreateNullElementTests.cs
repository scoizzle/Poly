using System.Reflection;
using Poly.Compilation;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;
using Poly.Extensions.Storage;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #526 superseded #564's public collection create argument: child collections are owned by create-in
/// actions, so the public factory no longer accepts them and no unvalidated child collection can enter there.
/// </summary>
public class CreateNullElementTests {
    private const string Poly = """
        domain Logistics
        uses sqlite

        Leg: entity {
          Code: Text length(1, 8)
          shipment: Shipment via legs
        }

        Shipment: entity {
          Reference: Text unique length(4, 20)
          WeightKg: Number range(1, 40000)
          legs: many owned Leg
          HasLegs: policy { count legs > 0 }
        }
        """;

    private static CompileResult Compile() {
        var catalog = ProductCatalog.Create("sqlite").WithSelectionRule(new StorageLibrarySelectionRule("sqlite"));
        var options = new SessionOptions(catalog, ProductCatalog.ImplicitIds);
        var compiled = new PolyCompiler(catalog, options).Compile(Poly);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        return compiled;
    }

    [Test]
    public async Task PublicCreate_DoesNotAcceptTheChildCollection_AndStartsItEmpty() {
        var compiled = Compile();
        var assembly = ExportedCSharp.CompileAndLoad(compiled.Files, "LogisticsDomain");
        var shipment = assembly.GetType("Logistics.Shipment")
            ?? throw new InvalidOperationException("The printed domain has no 'Logistics.Shipment'.");

        var create = shipment.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Single(method => method.Name == "Create");
        await Assert.That(create.GetParameters().Select(parameter => parameter.Name))
            .DoesNotContain("legs");

        var created = ExportedCSharp.CreateEntity(shipment,
            ("weightKg", 5L), ("reference", "SHIP-6"),
            ("db", PrintedSupport.New(assembly, "InMemoryStoragePort")));
        var legs = (System.Collections.IList)shipment.GetProperty("Legs", PrintedMembers.Any)!.GetValue(created)!;
        await Assert.That(legs.Count).IsEqualTo(0);
    }
}
