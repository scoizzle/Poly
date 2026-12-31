using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Extensions.Storage;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// S1: a parameter-only guard or an action whose guard planning ignored no collection terms
/// produces no LINQ query plan, so generated handler files must not gain an unused
/// <c>using System.Linq;</c> merely because guard collection planning ran.
/// </summary>
public sealed class GeneratedHandlerLinqTests {
    private const string Fixture = """
        domain LinqUnused
        uses sqlite

        Item: internal entity key(Id) {
          Id: Text unique prefixed("itm_")
          Name: Text default("")
          Rename(label: Text): action
            require Length(label) > 0
          { assign Name to label }
        }
        """;

    [Test]
    public async Task ParameterOnlyGuard_HasNoGuardCollectionPlan_AndHandlerHasNoSystemLinqUsing() {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(Fixture, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue().Because(result.Errors is null ? "" : string.Join("; ", result.Errors));
        var handlers = result.Files!.Single(file => file.FileName == "LinqUnusedHandlers.cs").Source;
        await Assert.That(handlers).DoesNotContain("using System.Linq;");
    }

    [Test]
    public async Task DomainWithoutGuards_HandlerHasNoSystemLinqUsing() {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile("""
                domain LinqPlain
                uses sqlite

                Item: internal entity key(Id) {
                  Id: Text unique prefixed("itm_")
                  Name: Text default("")
                  Rename(label: Text): action { assign Name to label }
                }
                """, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue().Because(result.Errors is null ? "" : string.Join("; ", result.Errors));
        var handlers = result.Files!.Single(file => file.FileName == "LinqPlainHandlers.cs").Source;
        await Assert.That(handlers).DoesNotContain("using System.Linq;");
    }
}
