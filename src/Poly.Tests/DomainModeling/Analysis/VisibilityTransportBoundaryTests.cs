using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.Extensions.Product;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>#1911 D2/D4/D7 boundaries: transport omission, family surface and closure through the DSL.</summary>
public sealed class VisibilityTransportBoundaryTests {
    private static WorkspaceCompileResult Compile(string file, string text) =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([new WorkspaceDocument(file, text)]);

    private static WorkspaceCompileResult Compile(params (string File, string Text)[] documents) =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([.. documents.Select(document => new WorkspaceDocument(document.File, document.Text))]);

    private static string PlanText(WorkspaceCompileResult result, string relativePath) =>
        WorkspaceCSharpGenerator.Plan(result.Documents).Files
            .SingleOrDefault(file => file.RelativePath == relativePath)?.Text ?? "";

    private static IReadOnlyList<string> ErrorCodes(WorkspaceCompileResult result) =>
        [.. result.Diagnostics.Where(diagnostic => diagnostic.IsError).Select(diagnostic => diagnostic.Code)];

    private static IReadOnlyList<string> WorkspaceErrorCodes(WorkspaceCompileResult result) =>
        [.. result.Diagnostics.Where(diagnostic => diagnostic.IsError).Select(diagnostic => diagnostic.Code)];

    // F1: a private entity reached by a public entity's navigation is published on the
    // external HTTP contract (read DTO, OpenAPI, typed client) with no diagnostic.
    [Test]
    public async Task PublicEntity_NavigationToPrivateEntity_PrivateEntityNotOnHttpContract() {
        const string shop = """
            domain Shop
            uses sqlite
            uses http

            Customer: entity {
              Code: Text unique
              Name: Text
            }

            Order: public entity {
              Number: Text unique
              customer: Customer
              Total: Number
            }
            """;
        var compiled = Compile("shop.poly", shop);
        var refused = ErrorCodes(compiled).Count > 0;
        var contract = refused ? "" : PlanText(compiled, "ApiClient/ApiContracts.g.cs");
        await Assert.That(refused || !contract.Contains("CustomerReadDto", StringComparison.Ordinal)).IsTrue()
            .Because(contract);
    }

    // F2: a public port publishes a private request value type on OpenAPI/typed client.
    [Test]
    public async Task PublicPort_PrivateRequestValue_IsRefused() {
        const string bff = """
            domain Bff
            uses http

            CheckRequest: value {
              text: Text
            }

            CheckResult: public value {
              ok: Boolean
            }

            PolyEngine: public port {
              Check: POST "/api/engine/check" (request: CheckRequest) -> CheckResult
            }
            """;
        var compiled = Compile("bff.poly", bff);
        await Assert.That(ErrorCodes(compiled).Count).IsGreaterThan(0)
            .Because(PlanText(compiled, "ApiClient/ApiContracts.g.cs"));
    }

    // F3: an explicitly internal enum named by a public action signature is published
    // externally (OpenAPI/client) with no closure diagnostic.
    [Test]
    public async Task PublicAction_InternalEnumParameter_IsRefused() {
        const string shop = """
            domain Shop
            uses sqlite
            uses http

            Meter: internal enum { A, B }

            Order: public entity {
              Number: Text unique
              Kind: Meter optional
              Pay: public action (m: Meter) {
                assign Kind to m
              }
            }
            """;
        var compiled = Compile("shop.poly", shop);
        await Assert.That(ErrorCodes(compiled))
            .Contains(DomainModelDiagnosticCodes.PublicSurfaceNotClosed)
            .Because(PlanText(compiled, "ApiClient/ApiContracts.g.cs"));
    }

    // D7: functions take no visibility mark; the parser refuses it at the mark.
    [Test]
    public async Task Function_WithVisibilityMark_IsRefusedAtTheMark() {
        const string shop = """
            domain Shop

            Add: public function (x: Number) -> Number = x + 1
            """;
        var compiled = Compile("shop.poly", shop);
        await Assert.That(ErrorCodes(compiled)).IsNotEmpty();
        await Assert.That(compiled.Diagnostics.Any(d => d.IsError && d.Message.Contains("Functions take no visibility"))).IsTrue();
    }

    [Test]
    public async Task SiblingWorkspace_InternalEntityAndAction_AreVisibleToFamily() {
        const string billing = """
            domain Billing

            Ledger: internal entity key(Id) {
              Id: Text
              Draft: stage { }
              Post: internal action { }
            }
            """;
        const string orders = """
            domain Orders
            uses billing

            Order: internal entity {
              Id: Text
              Draft: stage { }
              ledger: Ledger
              Run: internal action { invoke ledger.Post }
            }
            """;
        var compiled = Compile(("billing.poly", billing), ("orders.poly", orders));
        await Assert.That(compiled.Succeeded).IsTrue()
            .Because(string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Test]
    public async Task HttpDomain_OmitsNonPublicEntitiesAndActionsFromClientContract() {
        const string shop = """
            domain Shop
            uses sqlite
            uses http

            Hidden: entity {
              Id: Text
            }

            Shown: public entity {
              Id: Text
              Secret: internal action { }
            }
            """;
        var compiled = Compile("shop.poly", shop);
        await Assert.That(compiled.Succeeded).IsTrue()
            .Because(string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var contract = PlanText(compiled, "ApiClient/ApiContracts.g.cs");
        await Assert.That(contract).DoesNotContain("Hidden");
        await Assert.That(contract).DoesNotContain("Secret");
        await Assert.That(contract).Contains("Shown");
    }
}
