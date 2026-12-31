using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// Assigning a Poly-minted unique property still probes <c>IStoragePort.Exists</c> in the lowered
/// module, so the generated DbContext must keep that column's <c>Exists</c> branch.
/// </summary>
public sealed class UniqueProbeAssignmentTests {
    private const string MintedAssign = """
        domain Tok
        uses sqlite

        Account: internal entity key(Id) {
          Id: Text unique prefixed("acc_")
          Token: Text unique default(Guid)
          Rotate: internal action (next: Text) { assign Token to next }
        }
        """;

    [Test]
    public async Task MintedUniquePropertyAssignedByAction_KeepsExistsProbeInDbContext() {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(MintedAssign, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue().Because(
            result.Errors is null ? "" : string.Join("; ", result.Errors));
        var dbContext = result.Files!.Single(file => file.FileName == "TokDbContext.cs").Source;
        var entity = result.Files!.Single(file => file.FileName == "Account.cs").Source;
        await Assert.That(entity).Contains("db.Exists(");
        await Assert.That(entity).Contains("\"Token\"");
        await Assert.That(dbContext).Contains("property == \"Token\"");
    }
}
