using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Poly.Mcp.Sessions;
using Poly.Mcp.Tools;

namespace Poly.Tests.Mcp;

/// <summary>
/// #1240: the MCP execution overlay comes from the composition root, not hardcoded storage ids.
/// A catalog that supplies no persistence stays usable through define and execution.
/// </summary>
public sealed class McpExecutionOverlayTests {
    private static McpSessionStore Store(LibraryCatalog catalog, string? overlay, LibraryCatalog? gate = null) =>
        new(TimeProvider.System,
            Options.Create(new McpSessionOptions()),
            new McpSessionCatalog(catalog, [], overlay, gate),
            NullLogger<McpSessionStore>.Instance);

    [Test]
    public async Task CustomCatalogWithoutPersistence_DefinesAndExecutesWithoutLoadingPersistence() {
        var store = Store(TestCatalogs.Blank, overlay: null);
        var dsl = new DslTool(store, NullLogger<DslTool>.Instance);
        var (sessionId, _) = store.Create("Custom");
        var applied = dsl.ApplyDsl(sessionId, """
            domain Custom
            Item: entity {
              N: Number
            }
            """);

        await Assert.That(applied.Success).IsTrue().Because(applied.Message);
        await Assert.That(store.TryGet(sessionId, out var state)).IsTrue();

        var execution = state.Execution;
        await Assert.That(execution.Session.Extensions.Contains("persistence")).IsFalse();
        await Assert.That(ReferenceEquals(execution.Session, state.Modeling)).IsTrue();
    }

    [Test]
    public async Task CompositionRootOverlay_IsAppliedOnlyWhenTheDocumentCarriesNoStorageProvider() {
        var store = Store(ProductCatalog.Model, ProductCatalog.GenericStorageId, ProductCatalog.Catalog);
        var dsl = new DslTool(store, NullLogger<DslTool>.Instance);
        var (sessionId, _) = store.Create("Overlay");
        var applied = dsl.ApplyDsl(sessionId, """
            domain Overlay
            uses http
            uses sqlite
            Item: public entity {
              Name: Text
              Bump: public action { assign Name to "x" }
            }
            """);

        await Assert.That(applied.Success).IsTrue().Because(applied.Message);
        await Assert.That(store.TryGet(sessionId, out var state)).IsTrue();
        var execution = state.Execution;
        await Assert.That(execution.Session.Extensions).Contains("sqlite");
        await Assert.That(execution.Session.Extensions).DoesNotContain("persistence");
    }
}
