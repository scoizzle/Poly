using System.Text.Json;

using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.Extensions.Dsl;
using Poly.Extensions.Product;

namespace Poly.Tests.Compilation;

/// <summary>
/// #1504 slice 6b: modeled principal-only actor policy requirements on hubs — parse/print,
/// validation, generated hub/host wiring, JWT query-string hub scoping, and contract metadata.
/// </summary>
public sealed class HubAuthGenerationTests {
    private const string HubDomain = """
        domain Bff
        uses http

        Staff: actor {
          Subject: Text key
          Team: Text claim
          Member: policy { actor has role "Member" }
          Admin: policy { actor has role "Admin" }
        }

        DocumentHub: public hub "/hubs/documents" require Staff.Member {
          group document(documentId: Text)
          subscribe Subscribe(documentId: Text) on document(documentId) require Staff.Member
          subscribe SubscribeAdmin(documentId: Text) on document(documentId) require Staff.Admin, Staff.Member
          unsubscribe Unsubscribe(documentId: Text) on document(documentId)
          presence PresenceEntry(documentId: Text, actorName: Text, proposing: Boolean) on document(documentId) require Staff.Member
        }

        AdminHub: public hub "/hubs/admin" {
          group document(documentId: Text)
          presence AdminPresence(documentId: Text, actorName: Text, proposing: Boolean) on document(documentId) require Staff.Admin
        }
        """;

    private static WorkspaceCompileResult Compile(params string[] documents) =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([.. documents.Select((text, index) => new WorkspaceDocument($"doc{index}.poly", text))]);

    private static string PlanText(WorkspaceCSharpPlan plan, string relativePath) =>
        plan.Files.SingleOrDefault(file => file.RelativePath == relativePath)?.Text ?? "";

    private static string Diagnostics(WorkspaceCompileResult result) =>
        string.Join("; ", result.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));

    [Test]
    public async Task HubRequires_ParseAndPrintRoundTrip() {
        var compiled = Compile(HubDomain);
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));
        var bff = compiled.Documents.Single().Domain!;
        var printed = new DomainDslPrinter().Print(bff);
        await Assert.That(printed).Contains("DocumentHub: public hub \"/hubs/documents\" require Staff.Member {");
        await Assert.That(printed).Contains("subscribe Subscribe(documentId: Text) on document(documentId) require Staff.Member");
        await Assert.That(printed).Contains("subscribe SubscribeAdmin(documentId: Text) on document(documentId) require Staff.Admin, Staff.Member");
        await Assert.That(printed).Contains("presence PresenceEntry(documentId: Text, actorName: Text, proposing: Boolean) on document(documentId) require Staff.Member");
        await Assert.That(printed).Contains("AdminHub: public hub \"/hubs/admin\" {");

        var reparsed = Compile(printed);
        await Assert.That(reparsed.Succeeded).IsTrue().Because(Diagnostics(reparsed));
        var rediscovered = new DomainDslPrinter().Print(reparsed.Documents.Single().Domain!);
        await Assert.That(rediscovered).IsEqualTo(printed);
    }

    [Test]
    public async Task HubRequires_InvalidTargets_ReportHubInvalidPolicy() {
        const string unknownEntity = """
            domain BadHub
            uses http
            Staff: actor { Subject: Text key Member: policy { actor has role "Member" } }
            Hub: public hub "/hubs/x" require Ghost.Member {
              group g(id: Text)
              subscribe Sub(id: Text) on g(id)
            }
            """;
        var unknownResult = Compile(unknownEntity);
        await Assert.That(Diagnostics(unknownResult)).Contains(DomainModelDiagnosticCodes.HubInvalidPolicy);

        const string nonActor = """
            domain BadHub
            uses http
            Other: entity { Name: Text Policy: policy { Name is "x" } }
            Hub: public hub "/hubs/x" require Other.Policy {
              group g(id: Text)
              subscribe Sub(id: Text) on g(id)
            }
            """;
        await Assert.That(Diagnostics(Compile(nonActor))).Contains(DomainModelDiagnosticCodes.HubInvalidPolicy);

        const string resourceBased = """
            domain BadHub
            uses http
            Staff: actor {
              Subject: Text key
              Role: Text claim
              Profile: Text
              Check: policy { actor.Role is "x" }
            }
            Hub: public hub "/hubs/x" require Staff.Check {
              group g(id: Text)
              subscribe Sub(id: Text) on g(id)
            }
            """;
        await Assert.That(Diagnostics(Compile(resourceBased))).Contains(DomainModelDiagnosticCodes.HubInvalidPolicy);

        const string duplicate = """
            domain BadHub
            uses http
            Staff: actor { Subject: Text key Member: policy { actor has role "Member" } }
            Hub: public hub "/hubs/x" require Staff.Member, Staff.Member {
              group g(id: Text)
              subscribe Sub(id: Text) on g(id)
            }
            """;
        await Assert.That(Diagnostics(Compile(duplicate))).Contains(DomainModelDiagnosticCodes.HubInvalidPolicy);

        const string multipleHubLevel = """
            domain BadHub
            uses http
            Staff: actor {
              Subject: Text key
              Member: policy { actor has role "Member" }
              Admin: policy { actor has role "Admin" }
            }
            Hub: public hub "/hubs/x" require Staff.Member, Staff.Admin {
              group g(id: Text)
              subscribe Sub(id: Text) on g(id)
            }
            """;
        await Assert.That(Diagnostics(Compile(multipleHubLevel))).Contains(DomainModelDiagnosticCodes.HubInvalidPolicy);
    }

    [Test]
    public async Task HubAuth_PresenceKeyNamedActorUser_UsesAllocatedLocalName() {
        const string poly = """
            domain Bff
            uses http
            Staff: actor { Subject: Text key Member: policy { actor has role "Member" } }
            Hub: public hub "/hubs/x" require Staff.Member {
              group g(actorUser: Text)
              presence Entry(actorUser: Text, actorName: Text, proposing: Boolean) on g(actorUser) require Staff.Member
            }
            """;
        var compiled = Compile(poly);
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var hubSource = PlanText(plan, "Host/Hub.cs");
        await Assert.That(hubSource).Contains("var actorUser2 = this.Context.User;");
        await Assert.That(hubSource).Contains("_principalMapper.Map(actorUser2)?.Id");
    }

    [Test]
    public async Task JwtQueryToken_IsOnlyEmittedForActorBackedHubs() {
        const string anonymousHub = """
            domain Bff
            uses http
            Hub: public hub "/hubs/x" {
              group g(id: Text)
              subscribe Sub(id: Text) on g(id)
            }
            """;
        var compiled = Compile(anonymousHub);
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var program = PlanText(plan, "Host/CompositionHost.cs");
        await Assert.That(program).DoesNotContain("OnMessageReceived");
        await Assert.That(program).DoesNotContain("access_token");
        await Assert.That(program).Contains("MapHub<global::Poly.Generated.Host.Hub>(\"/hubs/x\");");
    }

    [Test]
    public async Task HubAuth_Generation_EmitsAuthorizationHostWiringAndContractMetadata() {
        var compiled = Compile(HubDomain);
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));

        var bff = compiled.Documents.Single();
        var authorization = bff.Files!.SingleOrDefault(file => file.FileName == "BffAuthorization.cs").Source;
        await Assert.That(authorization ?? "").Contains("options.AddPolicy(\"Bff.Staff.Member\"");
        await Assert.That(authorization ?? "").Contains("options.AddPolicy(\"Bff.Staff.Admin\"");
        await Assert.That(authorization ?? "").Contains("AddActorAuthorization");

        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);

        var documentHub = PlanText(plan, "Host/DocumentHub.cs");
        await Assert.That(documentHub).Contains("private readonly global::Microsoft.AspNetCore.Authorization.IAuthorizationService _authorization;");
        await Assert.That(documentHub).Contains("private readonly global::Poly.Generated.Host.IPrincipalMapper _principalMapper;");
        await Assert.That(documentHub).Contains("AuthorizeAsync(\"Bff.Staff.Member\", \"Bff.DocumentHub.Subscribe.Staff.Member\")");
        await Assert.That(documentHub).Contains("AuthorizeAsync(\"Bff.Staff.Admin\", \"Bff.DocumentHub.SubscribeAdmin.Staff.Admin\")");
        await Assert.That(documentHub).Contains("AuthorizeAsync(\"Bff.Staff.Member\", \"Bff.DocumentHub.SubscribeAdmin.Staff.Member\")");
        await Assert.That(documentHub).Contains("global::Microsoft.AspNetCore.SignalR.HubException");
        await Assert.That(documentHub).Contains("global::Poly.Runtime.DomainFailureStatus.Http(kind)");
        await Assert.That(documentHub).Contains("public async global::System.Threading.Tasks.Task Join(string documentId, bool proposing)");
        await Assert.That(documentHub).DoesNotContain("Join(string documentId, string actorName");
        await Assert.That(documentHub).Contains("_principalMapper.Map(actorUser)?.Id");
        await Assert.That(documentHub).Contains("throw Failure(global::Poly.Runtime.DomainFailureKind.Unauthenticated");
        await Assert.That(documentHub).Contains("public async global::System.Threading.Tasks.Task<global::Bff.PresenceEntry[]> GetPresence(string documentId)");

        var adminHub = PlanText(plan, "Host/AdminHub.cs");
        await Assert.That(adminHub).Contains("public async global::System.Threading.Tasks.Task Join(string documentId, bool proposing)");
        await Assert.That(adminHub).Contains("AuthorizeAsync(\"Bff.Staff.Admin\", \"Bff.AdminHub.AdminPresence.Staff.Admin\")");

        var program = PlanText(plan, "Host/CompositionHost.cs");
        await Assert.That(program).Contains(
            "MapHub<global::Poly.Generated.Host.DocumentHub>(\"/hubs/documents\").RequireAuthorization(\"Bff.Staff.Member\").WithMetadata(new global::Poly.Generated.Host.HostAuthorizationFailure(\"Bff.DocumentHub.Staff.Member\", \"Bff.DocumentHub.Staff.Member\"))");
        await Assert.That(program).Contains(
            "MapHub<global::Poly.Generated.Host.AdminHub>(\"/hubs/admin\").RequireAuthorization().WithMetadata(new global::Poly.Generated.Host.HostAuthorizationFailure(\"Bff.AdminHub.Unauthenticated\", null))");
        await Assert.That(program).Contains("options.Events = new JwtBearerEvents");
        await Assert.That(program).Contains("OnMessageReceived = context =>");
        await Assert.That(program).Contains("path.StartsWithSegments(\"/hubs/admin\") || path.StartsWithSegments(\"/hubs/documents\")");
        await Assert.That(program).Contains("context.Request.Query[\"access_token\"]");
        await Assert.That(program).DoesNotContain("StartsWithSegments(\"/api");

        using var operations = JsonDocument.Parse(PlanText(plan, "ApiContract/operations.json"));
        var manifestHub = operations.RootElement.GetProperty("hubs").EnumerateArray()
            .Single(hub => hub.GetProperty("name").GetString() == "DocumentHub");
        await Assert.That(manifestHub.GetProperty("requiresAuthentication").GetBoolean()).IsTrue();
        await Assert.That(manifestHub.GetProperty("policies").EnumerateArray().Select(item => item.GetString()!).ToArray())
            .IsEquivalentTo(new[] { "Bff.Staff.Member" });
        await Assert.That(manifestHub.GetProperty("unauthenticatedCode").GetString()).IsEqualTo("Bff.DocumentHub.Staff.Member");
        await Assert.That(manifestHub.GetProperty("forbiddenCode").GetString()).IsEqualTo("Bff.DocumentHub.Staff.Member");
        await Assert.That(manifestHub.GetProperty("failureCodes").EnumerateArray().Select(item => item.GetString()!).ToArray())
            .Contains("Bff.DocumentHub.SubscribeAdmin.Staff.Admin");
        var subscribeAdmin = manifestHub.GetProperty("methods").EnumerateArray()
            .Single(method => method.GetProperty("name").GetString() == "SubscribeAdmin");
        await Assert.That(subscribeAdmin.GetProperty("policies").EnumerateArray().Select(item => item.GetString()!).ToArray())
            .IsEquivalentTo(new[] { "Bff.Staff.Admin", "Bff.Staff.Member" });
        await Assert.That(subscribeAdmin.GetProperty("failureCodes").EnumerateArray().Select(item => item.GetString()!).ToArray())
            .IsEquivalentTo(new[] { "Bff.DocumentHub.SubscribeAdmin.Staff.Admin", "Bff.DocumentHub.SubscribeAdmin.Staff.Member" });
        await Assert.That(subscribeAdmin.TryGetProperty("unauthenticatedCode", out _)).IsFalse();
        await Assert.That(subscribeAdmin.TryGetProperty("forbiddenCode", out _)).IsFalse();
        var join = manifestHub.GetProperty("methods").EnumerateArray()
            .Single(method => method.GetProperty("name").GetString() == "Join");
        await Assert.That(join.GetProperty("parameters").EnumerateArray().Select(item => item.GetProperty("name").GetString()!).ToArray())
            .IsEquivalentTo(new[] { "documentId", "proposing" });
        await Assert.That(join.GetProperty("policies").EnumerateArray().Select(item => item.GetString()!).ToArray())
            .IsEquivalentTo(new[] { "Bff.Staff.Member" });
        await Assert.That(join.GetProperty("failureCodes").EnumerateArray().Select(item => item.GetString()!).ToArray())
            .IsEquivalentTo(new[] { "Bff.DocumentHub.PresenceEntry.Staff.Member" });
        var adminHubManifest = operations.RootElement.GetProperty("hubs").EnumerateArray()
            .Single(hub => hub.GetProperty("name").GetString() == "AdminHub");
        await Assert.That(adminHubManifest.GetProperty("requiresAuthentication").GetBoolean()).IsTrue();
        await Assert.That(adminHubManifest.GetProperty("unauthenticatedCode").GetString()).IsEqualTo("Bff.AdminHub.Unauthenticated");
        await Assert.That(adminHubManifest.TryGetProperty("forbiddenCode", out _)).IsFalse();

        using var openApi = JsonDocument.Parse(PlanText(plan, "ApiContract/openapi.json"));
        var openApiHub = openApi.RootElement.GetProperty("x-poly-hubs").EnumerateArray()
            .Single(hub => hub.GetProperty("name").GetString() == "DocumentHub");
        await Assert.That(openApiHub.GetProperty("requiresAuthentication").GetBoolean()).IsTrue();
        await Assert.That(openApiHub.GetProperty("policies").EnumerateArray().Select(item => item.GetString()!).ToArray())
            .IsEquivalentTo(new[] { "Bff.Staff.Member" });
        await Assert.That(openApiHub.GetProperty("failureCodes").EnumerateArray().Select(item => item.GetString()!).ToArray())
            .Contains("Bff.DocumentHub.PresenceEntry.Staff.Member");

        var client = PlanText(plan, "ApiClient/ApiClient.g.cs");
        await Assert.That(client).Contains("public const bool RequiresAuthentication = true;");
        await Assert.That(client).Contains("public const string UnauthenticatedCode = \"Bff.DocumentHub.Staff.Member\";");
        await Assert.That(client).Contains("public const string ForbiddenCode = \"Bff.DocumentHub.Staff.Member\";");
        await Assert.That(client).Contains("public static readonly string[] Policies = new[] { \"Bff.Staff.Member\" };");
        await Assert.That(client).Contains("public static readonly string[] SubscribePolicies = new[] { \"Bff.Staff.Member\" };");
        await Assert.That(client).Contains("public static readonly string[] SubscribeFailureCodes = new[] { \"Bff.DocumentHub.Subscribe.Staff.Member\" };");
        await Assert.That(client).Contains("public static readonly string[] SubscribeAdminPolicies = new[] { \"Bff.Staff.Admin\", \"Bff.Staff.Member\" };");
        await Assert.That(client).Contains("public const string SubscribeUnauthenticatedCode = \"Bff.DocumentHub.Subscribe.Staff.Member\";");
    }
}
