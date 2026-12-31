using System.Text.Json;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;

namespace Poly.Tests.Compilation;

/// <summary>
/// Regression coverage for composition views: route validation, field collisions, storage-domain
/// refusal, provider fallback, enum wire contracts, source-less routes, view-only project output
/// and generated host using/pruning behavior.
/// </summary>
public sealed class CompositionViewRegressionTests {
    private const string AuthoringSqlite = """
        domain Authoring
        uses sqlite

        Document: internal entity key(Id) {
          Id: Text
          Title: Text
          Revision: Number
        }
        """;

    private const string AuthoringNoVendor = """
        domain Authoring

        Document: public entity key(Id) {
          Id: Text
          Title: Text
        }
        """;

    private const string BffView = """
        domain Bff
        uses authoring
        uses http

        DocumentView: public view (documentId: Document.Id) {
          route GET "/api/documents/{documentId}"
          document: Document where Id == documentId
          id: document.Id
          title: document.Title
        }
        """;

    private static WorkspaceCompiler Compiler() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

    private static WorkspaceCompileResult Compile(params (string File, string Text)[] documents) =>
        Compiler().Analyze([.. documents.Select(document => new WorkspaceDocument(document.File, document.Text))]);

    private static WorkspaceCompileResult CompileProduce(params (string File, string Text)[] documents) =>
        Compiler().Compile([.. documents.Select(document => new WorkspaceDocument(document.File, document.Text))]);

    private static CompileResult File(WorkspaceCompileResult result, string name) =>
        result.Documents.Single(document => Path.GetFileName(document.File) == name);

    private static string Diagnostics(WorkspaceCompileResult result) =>
        string.Join("; ", result.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));

    private static IReadOnlyList<string> ErrorCodes(WorkspaceCompileResult result, string file = "bff.poly") =>
        [.. File(result, file).Diagnostics.Where(diagnostic => diagnostic.IsError).Select(diagnostic => diagnostic.Code)];

    private static string Consumer(string view) => $$"""
        domain Bff

        uses authoring
        uses http

        {{view}}
        """;

    private static string PlanText(WorkspaceCSharpPlan plan, string relativePath) {
        var file = plan.Files.SingleOrDefault(candidate => candidate.RelativePath == relativePath);
        return file is null ? "" : file.Text;
    }

    private static string DomainSource(WorkspaceCompileResult result, WorkspaceCSharpPlan plan, string domain, string fileName) {
        var planned = plan.Files.SingleOrDefault(file => file.RelativePath == $"{domain}/{fileName}");
        if (planned is not null)
            return planned.Text;
        var unit = result.Documents.Single(document => string.Equals(document.DomainName, domain, StringComparison.Ordinal));
        var compiled = unit.Files.SingleOrDefault(file => file.FileName == fileName);
        return compiled.FileName is null ? "" : compiled.Source;
    }

    [Test]
    public async Task Analyze_DuplicatePlaceholders_ReportsDmview004() {
        var duplicate = Consumer("""
            DocumentView: public view (documentId: Text) {
              route GET "/api/{documentId}/again/{documentId}"
              document: Document where Id == documentId
              title: document.Title
            }
            """);
        var duplicateCaseInsensitive = Consumer("""
            DocumentView: public view (id: Text, Id: Text) {
              route GET "/a/{id}/b/{Id}"
              document: Document where Id == id
              title: document.Title
            }
            """);
        var adjacent = Consumer("""
            DocumentView: public view (a: Text, b: Text) {
              route GET "/api/{a}{b}"
              document: Document where Id == a
              title: document.Title
            }
            """);

        foreach (var view in new[] { duplicate, duplicateCaseInsensitive, adjacent }) {
            var result = Compile(("authoring.poly", AuthoringSqlite), ("bff.poly", view));
            await Assert.That(ErrorCodes(result)).Contains("DMVIEW004").Because(Diagnostics(result));
        }
    }

    [Test]
    public async Task Analyze_TwoViewsWithSameRoute_ReportsDmview004() {
        var view = Consumer("""
            DocumentView: public view (documentId: Text) {
              route GET "/api/documents/{documentId}"
              document: Document where Id == documentId
              title: document.Title
            }

            OtherView: public view (documentId: Text) {
              route GET "/api/documents/{documentId}"
              document: Document where Id == documentId
              title: document.Title
            }
            """);
        var result = Compile(("authoring.poly", AuthoringSqlite), ("bff.poly", view));

        await Assert.That(ErrorCodes(result)).Contains("DMVIEW004").Because(Diagnostics(result));
    }

    [Test]
    public async Task Compile_TwoViewDomainsWithSameRoute_FailsWithRefusal() {
        var web = """
            domain Web
            uses authoring
            uses http

            DocumentView: public view (documentId: Document.Id) {
              route GET "/api/documents/{documentId}"
              document: Document where Id == documentId
              id: document.Id
              title: document.Title
            }
            """;
        var result = CompileProduce(
            ("authoring.poly", AuthoringSqlite),
            ("bff.poly", BffView),
            ("web.poly", web));

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Diagnostics.Any(diagnostic => diagnostic.IsError && diagnostic.Code == "DSL0004"))
            .IsTrue().Because(Diagnostics(result));
    }

    [Test]
    public async Task Analyze_FieldCSharpNameCollisions_ReportDmview003() {
        var cases = new[] {
            """
            DocumentView: public view (documentId: Text) {
              route GET "/api/documents/{documentId}"
              document: Document where Id == documentId
              id: document.Id
              Id: document.Id
            }
            """,
            """
            DocumentView: public view (documentId: Text) {
              route GET "/api/documents/{documentId}"
              document: Document where Id == documentId
              documentView: document.Title
            }
            """,
            """
            DocumentView: public view (documentId: Text) {
              route GET "/api/documents/{documentId}"
              document: Document where Id == documentId
              toString: document.Title
            }
            """,
        };

        foreach (var view in cases) {
            var analyzed = Compile(("authoring.poly", AuthoringSqlite), ("bff.poly", Consumer(view)));
            await Assert.That(ErrorCodes(analyzed)).Contains("DMVIEW003").Because(Diagnostics(analyzed));

            var produced = CompileProduce(("authoring.poly", AuthoringSqlite), ("bff.poly", Consumer(view)));
            await Assert.That(produced.Succeeded).IsFalse();
            await Assert.That(ErrorCodes(produced)).Contains("DMVIEW003").Because(Diagnostics(produced));
        }
    }

    [Test]
    public async Task Analyze_ViewInStorageDomain_ReportsDmviewError() {
        const string storageConsumer = """
            domain Bff
            uses sqlite
            uses authoring
            uses http

            Note: public entity key(Id) {
              Id: Text
            }

            DocumentView: public view (documentId: Document.Id) {
              route GET "/api/documents/{documentId}"
              document: Document where Id == documentId
              id: document.Id
            }
            """;
        var result = CompileProduce(("authoring.poly", AuthoringSqlite), ("bff.poly", storageConsumer));

        await Assert.That(result.Succeeded).IsFalse().Because(Diagnostics(result));
        await Assert.That(result.Diagnostics.Any(diagnostic =>
            diagnostic.IsError && diagnostic.Code == "DSL0004")).IsTrue().Because(Diagnostics(result));
    }

    [Test]
    public async Task Plan_ProducerWithoutStorageVendor_UsesInMemoryHost() {
        var result = CompileProduce(("authoring.poly", AuthoringNoVendor), ("bff.poly", BffView));
        await Assert.That(result.Succeeded).IsTrue().Because(Diagnostics(result));

        var plan = WorkspaceCSharpGenerator.Plan(result.Documents);
        var program = PlanText(plan, "Host/CompositionHost.cs");
        var hostProject = PlanText(plan, "Host/Host.csproj");

        await Assert.That(program).Contains("UseInMemoryDatabase(\"Authoring\")");
        await Assert.That(hostProject).Contains("Microsoft.EntityFrameworkCore.InMemory");
    }

    [Test]
    public async Task Plan_ImportedEnumView_UsesStringEnumWireContract() {
        const string enumAuthoring = """
            domain Authoring
            uses sqlite

            DocStatus: internal enum { Draft, Published }

            Document: internal entity key(Id) {
              Id: Text
              Status: DocStatus
            }
            """;
        const string enumView = """
            domain Bff
            uses authoring
            uses http

            DocumentStatusView: public view (documentId: Document.Id) {
              route GET "/api/document-status/{documentId}"
              document: Document where Id == documentId
              id: document.Id
              status: document.Status
            }
            """;
        var result = CompileProduce(("authoring.poly", enumAuthoring), ("bff.poly", enumView));
        await Assert.That(result.Succeeded).IsTrue().Because(Diagnostics(result));
        await Assert.That(ErrorCodes(result)).IsEmpty().Because(Diagnostics(result));

        var plan = WorkspaceCSharpGenerator.Plan(result.Documents);
        var views = DomainSource(result, plan, "Bff", "BffViews.cs");
        var program = PlanText(plan, "Host/CompositionHost.cs");
        await Assert.That(views).Contains("DocStatus");
        await Assert.That(program).Contains("JsonStringEnumConverter");
        await Assert.That(program).Contains("ConfigureHttpJsonOptions");

        using var operations = JsonDocument.Parse(PlanText(plan, "ApiContract/operations.json"));
        var enumType = operations.RootElement.GetProperty("types").EnumerateArray()
            .Single(type => type.GetProperty("name").GetString() == "DocStatus");
        await Assert.That(enumType.GetProperty("kind").GetString()).IsEqualTo("enum");
        var members = enumType.GetProperty("members").EnumerateArray()
            .Select(member => member.GetString()!).ToList();
        await Assert.That(members).IsEquivalentTo(new[] { "Draft", "Published" });

        using var openApi = JsonDocument.Parse(PlanText(plan, "ApiContract/openapi.json"));
        var schema = openApi.RootElement.GetProperty("components").GetProperty("schemas").GetProperty("DocStatus");
        await Assert.That(schema.GetProperty("type").GetString()).IsEqualTo("string");
        var enumValues = schema.GetProperty("enum").EnumerateArray()
            .Select(value => value.GetString()!).ToList();
        await Assert.That(enumValues).IsEquivalentTo(new[] { "Draft", "Published" });
    }

    [Test]
    public async Task Plan_NoSourceView_EmitsMinimalWebHostWithoutDatabase() {
        const string ping = """
            domain Bff
            uses http

            Ping: public view () {
              route GET "/api/ping"
            }
            """;
        var result = CompileProduce(("bff.poly", ping));
        await Assert.That(result.Succeeded).IsTrue().Because(Diagnostics(result));

        var plan = WorkspaceCSharpGenerator.Plan(result.Documents);
        var program = PlanText(plan, "Host/CompositionHost.cs");
        var hostProject = PlanText(plan, "Host/Host.csproj");
        var views = DomainSource(result, plan, "Bff", "BffViews.cs");

        await Assert.That(program).Contains("MapGet(\"/api/ping\"");
        await Assert.That(program).DoesNotContain("Microsoft.EntityFrameworkCore");
        await Assert.That(program).DoesNotContain("AddDbContextFactory");
        await Assert.That(hostProject).Contains("Microsoft.NET.Sdk.Web");
        await Assert.That(views).Contains("record Ping");
    }

    [Test]
    public async Task ProjectOutput_ViewOnlyDomain_IsALibraryNotAHost() {
        var result = CompileProduce(("authoring.poly", AuthoringSqlite), ("bff.poly", BffView));
        await Assert.That(result.Succeeded).IsTrue().Because(Diagnostics(result));
        var bff = result.Documents.Single(document => string.Equals(document.DomainName, "Bff", StringComparison.Ordinal));

        var planned = ProjectOutput.Plan(bff, HostingTestSupport.TempDir());
        var output = planned switch {
            ProjectOutput plannedOutput => plannedOutput,
            ProjectOutputRefusal refusal => throw new InvalidOperationException(refusal.Message),
            _ => throw new InvalidOperationException("Unexpected output plan."),
        };

        await Assert.That(output.HasHost).IsFalse();
        await Assert.That(output.ProjectFile).IsNotNull();
        await Assert.That(output.Command).StartsWith("dotnet build");
    }

    [Test]
    public async Task Plan_SingleSourceView_PrunesUnusedProgramUsings() {
        var withoutNotFound = CompileProduce(("authoring.poly", AuthoringSqlite), ("bff.poly", BffView));
        await Assert.That(withoutNotFound.Succeeded).IsTrue().Because(Diagnostics(withoutNotFound));
        var plainProgram = PlanText(WorkspaceCSharpGenerator.Plan(withoutNotFound.Documents), "Host/CompositionHost.cs");
        await Assert.That(plainProgram).DoesNotContain("using System.Threading.Tasks;");
        await Assert.That(plainProgram).DoesNotContain("using Microsoft.AspNetCore.Routing;");

        const string withNotFound = """
            domain Bff
            uses authoring
            uses http

            DocumentView: public view (documentId: Document.Id) {
              route GET "/api/documents/{documentId}"
              notFoundNull "bff.draft_not_found"
              document: Document where Id == documentId
              id: document.Id
              title: document.Title
            }
            """;
        var notFoundResult = CompileProduce(("authoring.poly", AuthoringSqlite), ("bff.poly", withNotFound));
        await Assert.That(notFoundResult.Succeeded).IsTrue().Because(Diagnostics(notFoundResult));
        var notFoundPlan = WorkspaceCSharpGenerator.Plan(notFoundResult.Documents);
        var notFoundProgram = PlanText(notFoundPlan, "Host/CompositionHost.cs");
        await Assert.That(notFoundProgram).DoesNotContain("using System.Collections.Generic;");
        await Assert.That(PlanText(notFoundPlan, "Host/ProblemDetailsTransport.cs")).Contains("System.Collections.Generic.Dictionary");
    }
}
