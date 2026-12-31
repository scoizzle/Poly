using System.Text.Json;

using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Dsl;
using Poly.Extensions.Product;

namespace Poly.Tests.Compilation;

/// <summary>
/// Slice 5 (#1826 / #1867): a modeled realtime hub emits the generated SignalR hub, typed client and
/// shared contract entries; notice fields bind to routed action inputs and response-view fields.
/// </summary>
public sealed class CompositionHubGenerationTests {
    private const string Authoring = """
        domain Authoring
        uses sqlite

        Document: internal entity key(Id) {
          Id: Text
          Title: Text
          Revision: Number default(1)
          Rename: internal action (title: Text) { assign Title to title }
        }
        """;

    private const string Zeta = """
        domain Zeta
        uses sqlite

        Counter: internal entity key(Id) {
          Id: Text
          Total: Number default(0)
          Empty: policy { Total < 1 }
          Bump: internal action { assign Total to Total + 1 }
          Blocked: internal action require Empty { assign Total to Total + 1 }
        }
        """;

    private const string Bff = """
        domain Bff
        uses authoring
        uses zeta
        uses http

        SaveRequest: public value {
          text: Document.Title
        }

        DraftView: public view (documentId: Document.Id) {
          route GET "/api/documents/{documentId}/draft"
          document: Document where Id == documentId
          id: document.Id
          revision: document.Revision
          title: document.Title
        }

        DocumentHub: public hub "/hubs/documents" {
          group document(documentId: Text)

          subscribe Subscribe(documentId: Text) on document(documentId)
          unsubscribe Unsubscribe(documentId: Text) on document(documentId)

          notice Changed(documentId: Text, revision: Number) on document(documentId) after Ops.Save

          presence PresenceEntry(documentId: Text, actorName: Text, proposing: Boolean) on document(documentId)
        }

        Ops: public entity {
          document: Document
          counter: Counter
          Save: public action (request: SaveRequest) -> DraftView {
            route PUT "/api/documents/{documentId}/counters/{counterId}/save"
            invoke document.Rename(title: request.text)
            invoke counter.Bump
          }
          SaveBlocked: public action (request: SaveRequest) -> DraftView {
            route PUT "/api/documents/{documentId}/counters/{counterId}/blocked"
            invoke document.Rename(title: request.text)
            invoke counter.Blocked
          }
        }
        """;

    private static WorkspaceCompileResult Compile() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("authoring.poly", Authoring),
                new WorkspaceDocument("zeta.poly", Zeta),
                new WorkspaceDocument("bff.poly", Bff),
            ]);

    private static string PlanText(WorkspaceCSharpPlan plan, string relativePath) =>
        plan.Files.SingleOrDefault(file => file.RelativePath == relativePath)?.Text ?? "";

    private static string Diagnostics(WorkspaceCompileResult result) =>
        string.Join("; ", result.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));

    [Test]
    public async Task Compile_ModeledHub_EmitsGeneratedHubContractAndPostCommitPush() {
        var compiled = Compile();
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));

        var bff = compiled.Documents.Single(document =>
            string.Equals(document.DomainName, "Bff", StringComparison.Ordinal));
        var hub = bff.Domain!.Hubs.Single();
        await Assert.That(hub.Name).IsEqualTo("DocumentHub");
        await Assert.That(hub.Path).IsEqualTo("/hubs/documents");
        await Assert.That(hub.Groups.Single().KeyField).IsEqualTo("documentId");
        await Assert.That(hub.Subscriptions.Select(s => (s.Name, s.Subscribe)))
            .IsEquivalentTo(new[] { ("Subscribe", true), ("Unsubscribe", false) });
        await Assert.That(hub.Notices.Single().Name).IsEqualTo("Changed");
        await Assert.That(hub.Notices.Single().AfterAction).IsEqualTo("Save");
        await Assert.That(hub.Presence!.Name).IsEqualTo("PresenceEntry");

        var printed = new DomainDslPrinter().Print(bff.Domain);
        await Assert.That(printed).Contains("DocumentHub: public hub \"/hubs/documents\" {");
        await Assert.That(printed).Contains("  group document(documentId: Text)");
        await Assert.That(printed).Contains("  subscribe Subscribe(documentId: Text) on document(documentId)");
        await Assert.That(printed).Contains("  notice Changed(documentId: Text, revision: Number) on document(documentId) after Ops.Save");
        await Assert.That(printed).Contains("  presence PresenceEntry(documentId: Text, actorName: Text, proposing: Boolean) on document(documentId)");
        var reparsed = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Analyze([
                new WorkspaceDocument("authoring.poly", Authoring),
                new WorkspaceDocument("zeta.poly", Zeta),
                new WorkspaceDocument("bff.poly", printed),
            ]);
        await Assert.That(reparsed.Succeeded).IsTrue().Because(Diagnostics(reparsed));

        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);

        var hubSource = PlanText(plan, "Host/DocumentHub.cs");
        await Assert.That(hubSource).Contains("public sealed class DocumentHub : global::Microsoft.AspNetCore.SignalR.Hub");
        await Assert.That(hubSource).Contains("AddToGroupAsync(this.Context.ConnectionId");
        await Assert.That(hubSource).Contains("RemoveFromGroupAsync(this.Context.ConnectionId");
        await Assert.That(hubSource).Contains("public async global::System.Threading.Tasks.Task Join(");
        await Assert.That(hubSource).Contains("public async global::System.Threading.Tasks.Task SetProposing(");
        await Assert.That(hubSource).Contains("public async global::System.Threading.Tasks.Task Leave(");
        await Assert.That(hubSource).Contains("public global::Bff.PresenceEntry[] GetPresence(");
        await Assert.That(hubSource).Contains("OnDisconnectedAsync");
        await Assert.That(hubSource).Contains("Globalization.CultureInfo.InvariantCulture");
        await Assert.That(hubSource).DoesNotContain("[Authorize]");

        var presenceEntryFile = bff.Files.FirstOrDefault(file => file.FileName == "BffHubs.cs");
        var presenceSource = presenceEntryFile.FileName is null ? "" : presenceEntryFile.Source;
        await Assert.That(presenceSource).Contains("public sealed record PresenceEntry(string DocumentId, string ActorName, bool Proposing, string ConnectionId);");

        var program = PlanText(plan, "Host/CompositionHost.cs");
        await Assert.That(program).Contains("builder.Services.AddSignalR().AddJsonProtocol(options => options.PayloadSerializerOptions.Converters.Add(new global::System.Text.Json.Serialization.JsonStringEnumConverter()));");
        await Assert.That(program).Contains("builder.Services.AddSingleton<global::Poly.Generated.Host.DocumentHubPresenceState>();");
        await Assert.That(program).Contains("app.MapHub<global::Poly.Generated.Host.DocumentHub>(\"/hubs/documents\");");
        await Assert.That(program).Contains("IHubContext<global::Poly.Generated.Host.DocumentHub>");
        await Assert.That(program).Contains("PublishHubNotice(hub");
        await Assert.That(program).Contains("DocumentHubGroups.Document(documentId)");
        await Assert.That(program).Contains("\"Changed\", documentId, row.Revision");
        await Assert.That(program).Contains("ContinueWith(static task => _ = task.Exception");
        await Assert.That(program).Contains("CommitAsync");
        await Assert.That(program.IndexOf("await tx.CommitAsync(ct)", StringComparison.Ordinal))
            .IsLessThan(program.IndexOf("PublishHubNotice(hub", StringComparison.Ordinal));

        var operationsText = PlanText(plan, "ApiContract/operations.json");
        using var operations = JsonDocument.Parse(operationsText);
        var manifestHub = operations.RootElement.GetProperty("hubs").EnumerateArray().Single();
        await Assert.That(manifestHub.GetProperty("name").GetString()).IsEqualTo("DocumentHub");
        await Assert.That(manifestHub.GetProperty("path").GetString()).IsEqualTo("/hubs/documents");
        var methods = manifestHub.GetProperty("methods").EnumerateArray()
            .Select(method => method.GetProperty("name").GetString()!).ToList();
        await Assert.That(methods).Contains("Subscribe");
        await Assert.That(methods).Contains("Unsubscribe");
        await Assert.That(methods).Contains("Join");
        await Assert.That(methods).Contains("SetProposing");
        await Assert.That(methods).Contains("Leave");
        await Assert.That(methods).Contains("GetPresence");
        var messages = manifestHub.GetProperty("messages").EnumerateArray()
            .Select(message => message.GetProperty("name").GetString()!).ToList();
        await Assert.That(messages).IsEquivalentTo(new[] { "Changed", "Presence" });
        var changed = manifestHub.GetProperty("messages").EnumerateArray()
            .Single(message => message.GetProperty("name").GetString() == "Changed");
        await Assert.That(changed.GetProperty("payload").EnumerateArray()
            .Select(field => field.GetProperty("name").GetString()!).ToList())
            .IsEquivalentTo(new[] { "documentId", "revision" });
        var types = operations.RootElement.GetProperty("types").EnumerateArray()
            .Select(type => type.GetProperty("name").GetString()!).ToList();
        await Assert.That(types).Contains("PresenceEntry");

        using var openApi = JsonDocument.Parse(PlanText(plan, "ApiContract/openapi.json"));
        var openApiHub = openApi.RootElement.GetProperty("x-poly-hubs").EnumerateArray().Single();
        await Assert.That(openApiHub.GetProperty("name").GetString()).IsEqualTo("DocumentHub");

        var contracts = PlanText(plan, "ApiClient/ApiContracts.g.cs");
        await Assert.That(contracts).Contains("public sealed record PresenceEntry");
        var client = PlanText(plan, "ApiClient/ApiClient.g.cs");
        await Assert.That(client).Contains("public interface IPolyHubTransport");
        await Assert.That(client).Contains("public sealed class DocumentHubClient");
        await Assert.That(client).Contains("public const string Path = \"/hubs/documents\";");
        await Assert.That(client).Contains("SubscribeAsync(string documentId");
        await Assert.That(client).Contains("GetPresenceAsync(string documentId");
        await Assert.That(client).Contains("public static class DocumentHubMessages");
        await Assert.That(client).Contains("public const string Changed = \"Changed\";");
    }

    [Test]
    public async Task Analyze_UnboundNoticeField_AndMissingGroup_FailClosed() {
        const string broken = """
            domain Bff
            uses authoring
            uses http

            SaveRequest: public value {
              text: Document.Title
            }

            DocumentHub: public hub "/hubs/documents" {
              group document(documentId: Text)
              notice Changed(documentId: Text, missing: Number) on absent(documentId) after Ops.Save
            }

            Ops: public entity {
              document: Document
              Save: public action (request: SaveRequest) {
                route PUT "/api/documents/{documentId}/save"
                invoke document.Rename(title: request.text)
              }
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Analyze([
                new WorkspaceDocument("authoring.poly", Authoring),
                new WorkspaceDocument("bff.poly", broken),
            ]);
        var codes = compiled.Documents.Single(d => d.DomainName == "Bff").Diagnostics
            .Where(d => d.IsError).Select(d => d.Code).ToList();
        await Assert.That(codes).Contains(DomainModelDiagnosticCodes.HubUnknownGroup);
        await Assert.That(codes).Contains(DomainModelDiagnosticCodes.HubUnknownField);
    }
    [Test]
    public async Task Analyze_NoticeTypeMismatch_AndEntityHubField_FailClosed() {
        const string mismatch = """
            domain Bff
            uses authoring
            uses http

            SaveRequest: public value {
              text: Document.Title
            }

            DraftView: public view (documentId: Document.Id) {
              route GET "/api/documents/{documentId}/draft"
              document: Document where Id == documentId
              id: document.Id
              revision: document.Revision
            }

            DocumentHub: public hub "/hubs/documents" {
              group document(documentId: Text)
              notice Changed(documentId: Number, revision: Number) on document(documentId) after Ops.Save
            }

            Ops: public entity {
              document: Document
              Save: public action (request: SaveRequest) -> DraftView {
                route PUT "/api/documents/{documentId}/save"
                invoke document.Rename(title: request.text)
              }
            }
            """;
        var mismatchResult = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Analyze([
                new WorkspaceDocument("authoring.poly", Authoring),
                new WorkspaceDocument("bff.poly", mismatch),
            ]);
        var mismatchCodes = mismatchResult.Documents.Single(d => d.DomainName == "Bff").Diagnostics
            .Where(d => d.IsError).Select(d => d.Code).ToList();
        await Assert.That(mismatchCodes).Contains(DomainModelDiagnosticCodes.HubUnknownField);

        const string entityField = """
            domain Bff
            uses authoring
            uses http

            DocumentHub: public hub "/hubs/documents" {
              group document(documentId: Text)
              subscribe Watch(documentId: Text, document: Document) on document(documentId)
            }
            """;
        var entityResult = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Analyze([
                new WorkspaceDocument("authoring.poly", Authoring),
                new WorkspaceDocument("bff.poly", entityField),
            ]);
        var entityCodes = entityResult.Documents.Single(d => d.DomainName == "Bff").Diagnostics
            .Where(d => d.IsError).Select(d => d.Code).ToList();
        await Assert.That(entityCodes).Contains(DomainModelDiagnosticCodes.HubUnknownField);
    }

    [Test]
    public async Task Compile_HubNamesCollidingWithClientOrHelperClasses_AreDisambiguated() {
        const string alphaBff = """
            domain AlphaBff
            uses authoring
            uses http

            Notifications: public hub "/hubs/alpha" {
              group document(documentId: Text)
              subscribe Subscribe(documentId: Text) on document(documentId)
            }
            """;
        const string betaBff = """
            domain BetaBff
            uses authoring
            uses http

            Notifications: public hub "/hubs/beta" {
              group document(documentId: Text)
              subscribe Subscribe(documentId: Text) on document(documentId)
            }

            PolyApi: public hub "/hubs/poly" {
              group document(documentId: Text)
              subscribe Subscribe(documentId: Text) on document(documentId)
            }

            CompositionHost: public hub "/hubs/composition-host" {
              group document(documentId: Text)
              subscribe Subscribe(documentId: Text) on document(documentId)
            }

            ProblemDetailsTransport: public hub "/hubs/problem-details" {
              group document(documentId: Text)
              subscribe Subscribe(documentId: Text) on document(documentId)
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("authoring.poly", Authoring),
                new WorkspaceDocument("alpha.poly", alphaBff),
                new WorkspaceDocument("beta.poly", betaBff),
            ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var client = PlanText(plan, "ApiClient/ApiClient.g.cs");
        await Assert.That(client).Contains("public sealed class AlphaBffNotificationsClient");
        await Assert.That(client).Contains("public sealed class BetaBffNotificationsClient");
        await Assert.That(client).Contains("public sealed class PolyApi2Client");
        await Assert.That(PlanText(plan, "Host/PolyApi.cs")).Contains("public sealed class PolyApi :");
        await Assert.That(PlanText(plan, "Host/CompositionHost2.cs")).Contains("public sealed class CompositionHost2 :");
        await Assert.That(PlanText(plan, "Host/ProblemDetailsTransport2.cs")).Contains("public sealed class ProblemDetailsTransport2 :");
    }

}
