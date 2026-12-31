using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// Slice 3 (#1826 / #1862): composition action route metadata, value requests with property
/// reference constraints, view responses, and action-route analysis failures.
/// </summary>
public sealed class ActionRouteDslTests {
    private const string Authoring = """
        domain Authoring

        Document: public entity key(Id) {
          Id: Text
          Title: Text length(1, 80)
          Rename: public action (title: Text) { assign Title to title }
        }
        """;

    private const string BffRouted = """
        domain Bff

        uses authoring
        uses http

        DraftView: public view (docId: Document.Id) {
          route GET "/api/documents/{docId}/draft"
          document: Document where Id == docId
          id: document.Id
          title: document.Title
        }

        SaveRequest: public value {
          text: Document.Title
        }

        Ops: public entity {
          doc: Document
          Save: public action (request: SaveRequest) -> DraftView {
            route PUT "/api/documents/{docId}/draft"
            invoke doc.Rename(title: request.text)
          }
        }
        """;

    private static WorkspaceCompiler Compiler() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

    private static WorkspaceCompileResult Compile(params (string File, string Text)[] documents) =>
        Compiler().Analyze([.. documents.Select(document => new WorkspaceDocument(document.File, document.Text))]);

    private static CompileResult File(WorkspaceCompileResult result, string name) =>
        result.Documents.Single(document => Path.GetFileName(document.File) == name);

    private static string Diagnostics(WorkspaceCompileResult result) =>
        string.Join("; ", result.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));

    private static IReadOnlyList<string> ErrorCodes(WorkspaceCompileResult result, string file = "bff.poly") =>
        [.. File(result, file).Diagnostics.Where(diagnostic => diagnostic.IsError).Select(diagnostic => diagnostic.Code)];

    private static string Consumer(string action) => $$"""
        domain Bff

        uses authoring
        uses http

        DraftView: public view (docId: Document.Id) {
          route GET "/api/documents/{docId}"
          document: Document where Id == docId
          id: document.Id
          title: document.Title
        }

        SaveRequest: public value {
          text: Document.Title
        }

        Ops: public entity {
          doc: Document
          {{action}}
        }
        """;

    [Test]
    public async Task ParseThenPrint_ActionRouteAndViewResponse_RoundTrip() {
        var result = Compile(("authoring.poly", Authoring), ("bff.poly", BffRouted));
        var document = File(result, "bff.poly");
        await Assert.That(document.Succeeded).IsTrue().Because(Diagnostics(result));

        var entity = document.Domain!.Types.OfType<Entity>().Single(candidate => candidate.Name == "Ops");
        var action = entity.Actions.Single(candidate => candidate.Name == "Save");
        await Assert.That(action.Route).IsEqualTo(new ActionRoute("PUT", "/api/documents/{docId}/draft"));
        await Assert.That(action.Result.Members.Single().Type.TypeName).IsEqualTo("DraftView");

        var printed = new DomainDslPrinter().Print(document.Domain!);
        await Assert.That(printed).Contains("route PUT \"/api/documents/{docId}/draft\"");
        var reprintedResult = Compile(("authoring.poly", Authoring), ("bff.poly", printed));
        await Assert.That(File(reprintedResult, "bff.poly").Succeeded).IsTrue()
            .Because(Diagnostics(reprintedResult));
        var reprinted = new DomainDslPrinter().Print(File(reprintedResult, "bff.poly").Domain!);
        await Assert.That(reprinted).IsEqualTo(printed);
    }

    [Test]
    public async Task Parse_RouteHeaderFormBeforeBody_IsAccepted() {
        var consumer = Consumer("""
            Save: public action (request: SaveRequest) -> DraftView
              route PUT "/api/documents/{docId}"
            {
              invoke doc.Rename(title: "x")
            }
            """);
        var result = Compile(("authoring.poly", Authoring), ("bff.poly", consumer));
        await Assert.That(File(result, "bff.poly").Succeeded).IsTrue().Because(Diagnostics(result));
        var action = File(result, "bff.poly").Domain!.Types.OfType<Entity>().Single()
            .Actions.Single(candidate => candidate.Name == "Save");
        await Assert.That(action.Route).IsEqualTo(new ActionRoute("PUT", "/api/documents/{docId}"));
    }

    [Test]
    public async Task Analyze_BadActionRoutes_ReportDiagnostics() {
        var unknownPlaceholder = Consumer("""
            Save: public action (request: SaveRequest) -> DraftView {
              route PUT "/api/documents/{missing}"
              invoke doc.Rename(title: "x")
            }
            """);
        var duplicateWithView = Consumer("""
            Save: public action (request: SaveRequest) -> DraftView {
              route GET "/api/documents/{docId}"
              invoke doc.Rename(title: "x")
            }
            """);
        var viewMismatch = Consumer("""
            Save: public action (request: SaveRequest) -> DraftView {
              route PUT "/api/items/{otherId}"
              invoke doc.Rename(title: "x")
            }
            """);
        var storageDomain = """
            domain Bff
            uses sqlite
            uses authoring

            Ops: public entity key(Id) {
              Id: Text
              doc: Document
              Save: public action (request: Text) {
                route PUT "/api/documents/{docId}"
              }
            }
            """;

        var unknown = Compile(("authoring.poly", Authoring), ("bff.poly", unknownPlaceholder));
        await Assert.That(ErrorCodes(unknown)).Contains(DomainModelDiagnosticCodes.ActionRouteInvalidRoute)
            .Because(Diagnostics(unknown));

        var duplicate = Compile(("authoring.poly", Authoring), ("bff.poly", duplicateWithView));
        await Assert.That(ErrorCodes(duplicate)).Contains(DomainModelDiagnosticCodes.ActionRouteInvalidRoute)
            .Because(Diagnostics(duplicate));

        var mismatch = Compile(("authoring.poly", Authoring), ("bff.poly", viewMismatch));
        await Assert.That(ErrorCodes(mismatch)).Contains(DomainModelDiagnosticCodes.ActionRouteViewMismatch)
            .Because(Diagnostics(mismatch));

        var storage = Compile(("authoring.poly", Authoring), ("bff.poly", storageDomain));
        await Assert.That(ErrorCodes(storage)).Contains(DomainModelDiagnosticCodes.ActionRouteStorageUnsupported)
            .Because(Diagnostics(storage));
    }

    [Test]
    public async Task Analyze_MultipleBodyParametersAndStageRoute_ReportUnsupportedShape() {
        var twoBodies = Consumer("""
            Save: public action (first: SaveRequest, second: SaveRequest) -> DraftView {
              route PUT "/api/documents/{docId}"
              invoke doc.Rename(title: "x")
            }
            """);
        var twoBodyResult = Compile(("authoring.poly", Authoring), ("bff.poly", twoBodies));
        await Assert.That(ErrorCodes(twoBodyResult)).Contains(DomainModelDiagnosticCodes.ActionRouteRequestUnsupported)
            .Because(Diagnostics(twoBodyResult));

        const string stageRoute = """
            domain Bff
            uses authoring
            uses http

            SaveRequest: public value {
              text: Document.Title
            }

            Ops: public entity {
              doc: Document
              Draft: stage { }
              Later: stage {
                Save: public action (request: SaveRequest) {
                  route PUT "/api/documents/{docId}"
                }
              }
            }
            """;
        var stageResult = Compile(("authoring.poly", Authoring), ("bff.poly", stageRoute));
        await Assert.That(ErrorCodes(stageResult)).Contains(DomainModelDiagnosticCodes.ActionRouteUnsupportedShape)
            .Because(Diagnostics(stageResult));
    }

    [Test]
    public async Task Analyze_RouteWithoutHttpAndHeadMethod_AreRefused() {
        var noHttp = """
            domain Bff
            uses authoring

            Ops: public entity {
              doc: Document
              Touch: public action {
                route POST "/api/documents/{docId}"
              }
            }
            """;
        var noHttpResult = Compile(("authoring.poly", Authoring), ("bff.poly", noHttp));
        await Assert.That(ErrorCodes(noHttpResult)).Contains(DomainModelDiagnosticCodes.ActionRouteHttpRequired)
            .Because(Diagnostics(noHttpResult));

        const string headRoute = """
            domain Bff
            uses authoring
            uses http

            Ops: public entity {
              doc: Document
              Touch: public action {
                route HEAD "/api/documents/{docId}"
              }
            }
            """;
        var headResult = Compile(("authoring.poly", Authoring), ("bff.poly", headRoute));
        await Assert.That(headResult.Diagnostics.Any(diagnostic => diagnostic.IsError)).IsTrue()
            .Because(Diagnostics(headResult));
    }

    [Test]
    public async Task Analyze_DuplicateRouteWithDifferentPlaceholderNames_IsRefused() {
        const string duplicate = """
            domain Bff
            uses authoring
            uses http

            First: public entity {
              doc: Document
              Save: public action (title: Document.Title) {
                route POST "/api/documents/{docId}"
              }
            }
            Second: public entity {
              document: Document
              Save: public action (title: Document.Title) {
                route POST "/api/documents/{documentId}"
              }
            }
            """;
        var result = Compile(("authoring.poly", Authoring), ("bff.poly", duplicate));
        await Assert.That(ErrorCodes(result)).Contains(DomainModelDiagnosticCodes.ActionRouteInvalidRoute)
            .Because(Diagnostics(result));
    }

    [Test]
    public async Task ParseThenPrint_ModeledFailureMappings_RoundTrip() {
        var consumer = Consumer("""
            Save: public action (request: SaveRequest) -> DraftView {
              route PUT "/api/documents/{docId}/draft"
              failure Authoring.Document.Title.Required status 422 alias "bff.missing_title"
              failure MissingTarget status 404 alias "bff.not_found"
              invoke doc.Rename(title: "x")
            }
            """);
        var result = Compile(("authoring.poly", Authoring), ("bff.poly", consumer));
        await Assert.That(File(result, "bff.poly").Succeeded).IsTrue().Because(Diagnostics(result));
        var action = File(result, "bff.poly").Domain!.Types.OfType<Entity>().Single()
            .Actions.Single(candidate => candidate.Name == "Save");
        await Assert.That(action.Route!.Failures).IsEquivalentTo(new[] {
            new FailureContractEntry("Authoring.Document.Title.Required", 422, "bff.missing_title"),
            new FailureContractEntry("MissingTarget", 404, "bff.not_found"),
        });
        var printed = new DomainDslPrinter().Print(File(result, "bff.poly").Domain!);
        await Assert.That(printed).Contains("  failure Authoring.Document.Title.Required status 422 alias \"bff.missing_title\"");
        await Assert.That(printed).Contains("  failure MissingTarget status 404 alias \"bff.not_found\"");
        var reprinted = Compile(("authoring.poly", Authoring), ("bff.poly", printed));
        await Assert.That(File(reprinted, "bff.poly").Succeeded).IsTrue().Because(Diagnostics(reprinted));
        await Assert.That(new DomainDslPrinter().Print(File(reprinted, "bff.poly").Domain!)).IsEqualTo(printed);
    }

    [Test]
    public async Task Analyze_InvalidFailureMappings_ReportDmact007() {
        var badStatus = Consumer("""
            Save: public action (request: SaveRequest) -> DraftView {
              route PUT "/api/documents/{docId}/draft"
              failure MissingTarget status 200 alias "bff.not_found"
              invoke doc.Rename(title: "x")
            }
            """);
        var badStatusResult = Compile(("authoring.poly", Authoring), ("bff.poly", badStatus));
        await Assert.That(File(badStatusResult, "bff.poly").Succeeded).IsFalse();
        await Assert.That(ErrorCodes(badStatusResult)).Contains("DSL0001").Because(Diagnostics(badStatusResult));
        var badCode = Consumer("""
            Save: public action (request: SaveRequest) -> DraftView {
              route PUT "/api/documents/{docId}/draft"
              failure NotAKind status 404 alias "bff.not_found"
              invoke doc.Rename(title: "x")
            }
            """);
        var duplicate = Consumer("""
            Save: public action (request: SaveRequest) -> DraftView {
              route PUT "/api/documents/{docId}/draft"
              failure MissingTarget status 404 alias "bff.first"
              failure MissingTarget status 404 alias "bff.second"
              invoke doc.Rename(title: "x")
            }
            """);
        var unknownCode = Consumer("""
            Save: public action (request: SaveRequest) -> DraftView {
              route PUT "/api/documents/{docId}/draft"
              failure Bff.Ops.Save.Typo status 409 alias "bff.typo"
              invoke doc.Rename(title: "x")
            }
            """);
        foreach (var document in new[] { badCode, duplicate, unknownCode }) {
            var result = Compile(("authoring.poly", Authoring), ("bff.poly", document));
            await Assert.That(ErrorCodes(result)).Contains(DomainModelDiagnosticCodes.ActionRouteInvalidFailure)
                .Because(Diagnostics(result));
        }
    }

}
