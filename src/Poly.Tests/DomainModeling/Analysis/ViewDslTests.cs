using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;
using Poly.Grammar;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// Slice 2 (#1826 / #1865): named <c>view</c> declarations in the DSL, their round-trip printing,
/// and <see cref="ViewAnalyzer"/>'s fail-closed validation over imported public surfaces.
/// </summary>
public sealed class ViewDslTests {
    private const string Authoring = """
        domain Authoring

        Document: public entity key(Id) {
          Id: Text
          Title: Text
          Revision: Number
        }
        """;

    private const string Bff = """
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

        {{view}}
        """;

    [Test]
    public async Task ParseThenPrint_View_RoundTripsDeterministically() {
        var result = Compile(("authoring.poly", Authoring), ("bff.poly", Bff));
        var document = File(result, "bff.poly");
        await Assert.That(document.Succeeded).IsTrue().Because(Diagnostics(result));

        var domain = document.Domain!;
        await Assert.That(domain.Types.OfType<Entity>()).IsEmpty().Because("a view-only composition domain adds no entity");
        var view = domain.Views.Single();
        await Assert.That(view.Name).IsEqualTo("DocumentView");
        await Assert.That(view.Visibility).IsEqualTo(Visibility.Public);
        await Assert.That(view.RoutePath).IsEqualTo("/api/documents/{documentId}");
        await Assert.That(view.NotFoundNull).IsTrue();
        await Assert.That(view.NotFoundNullAlias).IsEqualTo("bff.draft_not_found");
        await Assert.That(view.Parameters.Count).IsEqualTo(1);
        await Assert.That(view.Parameters[0].Name).IsEqualTo("documentId");
        await Assert.That(view.Parameters[0].Type.TypeName).IsEqualTo("Text");
        await Assert.That(view.Parameters[0].Type.ReferenceOwner).IsEqualTo("Document");
        await Assert.That(view.Parameters[0].Type.ReferenceMember).IsEqualTo("Id");
        var source = view.Sources.Single();
        await Assert.That(source).IsEqualTo(new ViewSource("document", "Document", "Id", "documentId"));
        await Assert.That(view.Fields.Select(field => (field.Name, field.SourceName, field.FieldName)))
            .IsEquivalentTo(new[] { ("id", "document", "Id"), ("title", "document", "Title") });

        var printed = new DomainDslPrinter().Print(domain);
        await Assert.That(printed).Contains("DocumentView: public view (documentId: Document.Id) {");
        await Assert.That(printed).Contains("  route GET \"/api/documents/{documentId}\"");
        await Assert.That(printed).Contains("  notFoundNull \"bff.draft_not_found\"");
        await Assert.That(printed).Contains("  document: Document where Id == documentId");
        await Assert.That(printed).Contains("  id: document.Id");
        await Assert.That(printed).Contains("  title: document.Title");

        var reprintedResult = Compile(("authoring.poly", Authoring), ("bff.poly", printed));
        await Assert.That(File(reprintedResult, "bff.poly").Succeeded).IsTrue()
            .Because(Diagnostics(reprintedResult));
        var reprinted = new DomainDslPrinter().Print(File(reprintedResult, "bff.poly").Domain!);
        await Assert.That(reprinted).IsEqualTo(printed);
    }

    [Test]
    public async Task Parse_InternalViewAndPublicViewKeywordForm_PrintCanonicalForms() {
        const string internalView = """
            domain Bff

            uses authoring

            InternalDocumentView: view (documentId: Text) {
              route GET "/api/internal-documents/{documentId}"
              document: Document where Id == documentId
              id: document.Id
            }
            """;
        const string keywordForm = """
            domain Bff

            uses authoring

            DocumentView: public view (documentId: Text) {
              route GET "/api/documents/{documentId}"
              document: Document where Id == documentId
              id: document.Id
            }
            """;

        var internalResult = Compile(("authoring.poly", Authoring), ("bff.poly", internalView));
        await Assert.That(File(internalResult, "bff.poly").Succeeded).IsTrue()
            .Because(Diagnostics(internalResult));
        var internalDomain = File(internalResult, "bff.poly").Domain!;
        await Assert.That(internalDomain.Views.Single().Visibility).IsEqualTo(Visibility.Internal);
        var internalPrinted = new DomainDslPrinter().Print(internalDomain);
        await Assert.That(internalPrinted).Contains("InternalDocumentView: view (documentId: Text) {");
        await Assert.That(internalPrinted).DoesNotContain("public InternalDocumentView");

        var keywordResult = Compile(("authoring.poly", Authoring), ("bff.poly", keywordForm));
        await Assert.That(File(keywordResult, "bff.poly").Succeeded).IsTrue()
            .Because(Diagnostics(keywordResult));
        var keywordDomain = File(keywordResult, "bff.poly").Domain!;
        await Assert.That(keywordDomain.Views.Single().Visibility).IsEqualTo(Visibility.Public);
        await Assert.That(new DomainDslPrinter().Print(keywordDomain))
            .Contains("DocumentView: public view (documentId: Text) {");
    }

    [Test]
    public async Task Analyze_DuplicateViewName_ReportsDmview001() {
        var consumer = Consumer("""
            DocumentView: view (documentId: Text) {
              route GET "/api/a/{documentId}"
              document: Document where Id == documentId
              id: document.Id
            }

            DocumentView: view (documentId: Text) {
              route GET "/api/b/{documentId}"
              document: Document where Id == documentId
              id: document.Id
            }
            """);
        var result = Compile(("authoring.poly", Authoring), ("bff.poly", consumer));

        await Assert.That(ErrorCodes(result)).Contains(DomainModelDiagnosticCodes.ViewDuplicateName);
    }

    [Test]
    public async Task Analyze_DuplicateParameter_ReportsDmview002() {
        var consumer = Consumer("""
            DocumentView: view (documentId: Text, documentId: Text) {
              route GET "/api/documents/{documentId}"
              document: Document where Id == documentId
              id: document.Id
            }
            """);
        var result = Compile(("authoring.poly", Authoring), ("bff.poly", consumer));

        await Assert.That(ErrorCodes(result)).Contains(DomainModelDiagnosticCodes.ViewDuplicateParameter);
    }

    [Test]
    public async Task Analyze_DuplicateAndCollidingMembers_ReportDmview003() {
        var duplicateSource = Consumer("""
            DocumentView: view (documentId: Text) {
              route GET "/api/documents/{documentId}"
              document: Document where Id == documentId
              document: Document where Id == documentId
              id: document.Id
            }
            """);
        var duplicateField = Consumer("""
            DocumentView: view (documentId: Text) {
              route GET "/api/documents/{documentId}"
              document: Document where Id == documentId
              id: document.Id
              id: document.Title
            }
            """);
        var collidingSource = Consumer("""
            DocumentView: view (documentId: Text) {
              route GET "/api/documents/{documentId}"
              documentId: Document where Id == documentId
              id: document.Id
            }
            """);

        foreach (var consumer in new[] { duplicateSource, duplicateField, collidingSource }) {
            var result = Compile(("authoring.poly", Authoring), ("bff.poly", consumer));
            await Assert.That(ErrorCodes(result)).Contains(DomainModelDiagnosticCodes.ViewDuplicateMember);
        }
    }

    [Test]
    public async Task Analyze_BadRoutePlaceholders_ReportDmview004() {
        var unknownPlaceholder = Consumer("""
            DocumentView: view (documentId: Text) {
              route GET "/api/documents/{other}"
              document: Document where Id == documentId
              id: document.Id
            }
            """);
        var unusedParameter = Consumer("""
            DocumentView: view (documentId: Text, unused: Text) {
              route GET "/api/documents/{documentId}"
              document: Document where Id == documentId
              id: document.Id
            }
            """);
        var malformed = Consumer("""
            DocumentView: view (documentId: Text) {
              route GET "/api/documents/{documentId"
              document: Document where Id == documentId
              id: document.Id
            }
            """);

        foreach (var consumer in new[] { unknownPlaceholder, unusedParameter, malformed }) {
            var result = Compile(("authoring.poly", Authoring), ("bff.poly", consumer));
            await Assert.That(ErrorCodes(result)).Contains(DomainModelDiagnosticCodes.ViewInvalidRoute);
        }
    }

    [Test]
    public async Task Parse_NonGetRouteMethod_FailsClosedWithPosition() {
        const string poly = """
            domain Bff

            DocumentView: view (documentId: Text) {
              route POST "/api/documents/{documentId}"
            }
            """;

        var error = Assert.Throws<GrammarException>(() => new PolyDslParser(poly).Parse())!;

        await Assert.That(error.Line).IsEqualTo(4);
        await Assert.That(error.Column).IsEqualTo(9);
    }

    [Test]
    public async Task Parse_ViewParameterConstraint_FailsClosed() {
        const string poly = """
            domain Bff

            DocumentView: view (documentId: Text optional) {
              route GET "/api/documents/{documentId}"
            }
            """;

        await Assert.That(() => new PolyDslParser(poly).Parse()).Throws<GrammarException>();
    }

    [Test]
    public async Task Analyze_UnknownParameterAndSource_ReportViewCodes() {
        var unknownParameter = Consumer("""
            DocumentView: view (documentId: Text) {
              route GET "/api/documents/{documentId}"
              document: Document where Id == missingParam
            }
            """);
        var unknownSource = Consumer("""
            DocumentView: view (documentId: Text) {
              route GET "/api/documents/{documentId}"
              id: missing.Id
            }
            """);
        var unknownSourceEntity = Consumer("""
            DocumentView: view (documentId: Text) {
              route GET "/api/documents/{documentId}"
              document: Missing where Id == documentId
            }
            """);

        var wrongParamResult = Compile(("authoring.poly", Authoring), ("bff.poly", unknownParameter));
        await Assert.That(ErrorCodes(wrongParamResult)).Contains(DomainModelDiagnosticCodes.ViewUnknownParameter);

        var wrongSourceResult = Compile(("authoring.poly", Authoring), ("bff.poly", unknownSource));
        await Assert.That(ErrorCodes(wrongSourceResult)).Contains(DomainModelDiagnosticCodes.ViewUnknownField);

        var wrongEntityResult = Compile(("authoring.poly", Authoring), ("bff.poly", unknownSourceEntity));
        await Assert.That(ErrorCodes(wrongEntityResult)).Contains(DomainModelDiagnosticCodes.ViewUnknownSource);
    }

    [Test]
    public async Task Analyze_UnknownField_ReportsDmview009() {
        var consumer = Consumer("""
            DocumentView: view (documentId: Text) {
              route GET "/api/documents/{documentId}"
              document: Document where Id == documentId
              missing: document.Nope
            }
            """);
        var result = Compile(("authoring.poly", Authoring), ("bff.poly", consumer));

        await Assert.That(ErrorCodes(result)).Contains(DomainModelDiagnosticCodes.ViewUnknownField);
    }

    [Test]
    public async Task Analyze_CompositeKeySource_ReportsDmview006() {
        const string compositeAuthoring = """
            domain Authoring

            Document: public entity key(Tenant, Id) {
              Tenant: Text
              Id: Text
            }
            """;
        var consumer = Consumer("""
            DocumentView: view (documentId: Text) {
              route GET "/api/documents/{documentId}"
              document: Document where Id == documentId
              id: document.Id
            }
            """);
        var result = Compile(("authoring.poly", compositeAuthoring), ("bff.poly", consumer));

        await Assert.That(ErrorCodes(result)).Contains(DomainModelDiagnosticCodes.ViewCompositeKey);
    }

    [Test]
    public async Task Analyze_KeyFieldMismatch_ReportsDmview007() {
        var consumer = Consumer("""
            DocumentView: view (documentId: Text) {
              route GET "/api/documents/{documentId}"
              document: Document where Title == documentId
              id: document.Id
            }
            """);
        var result = Compile(("authoring.poly", Authoring), ("bff.poly", consumer));

        await Assert.That(ErrorCodes(result)).Contains(DomainModelDiagnosticCodes.ViewInvalidKeyField);
    }

    [Test]
    public async Task Analyze_WrongParameterKeyType_ReportsDmview008() {
        var consumer = Consumer("""
            DocumentView: view (documentId: Number) {
              route GET "/api/documents/{documentId}"
              document: Document where Id == documentId
              id: document.Id
            }
            """);
        var result = Compile(("authoring.poly", Authoring), ("bff.poly", consumer));

        await Assert.That(ErrorCodes(result)).Contains(DomainModelDiagnosticCodes.ViewKeyTypeMismatch);
    }

    [Test]
    public async Task Analyze_BlankNotFoundNullCode_ReportsDmview010() {
        var consumer = Consumer("""
            DocumentView: view (documentId: Text) {
              route GET "/api/documents/{documentId}"
              notFoundNull "   "
              document: Document where Id == documentId
              id: document.Id
            }
            """);
        var result = Compile(("authoring.poly", Authoring), ("bff.poly", consumer));

        await Assert.That(ErrorCodes(result)).Contains(DomainModelDiagnosticCodes.ViewInvalidNotFoundNull);
    }

    [Test]
    public async Task WorkspaceAnalyze_ViewOnlyCompositionDomain_CompilesClean() {
        var result = Compile(("authoring.poly", Authoring), ("bff.poly", Bff));
        var consumer = File(result, "bff.poly");

        await Assert.That(consumer.Succeeded).IsTrue().Because(Diagnostics(result));
        await Assert.That(result.Succeeded).IsTrue().Because(Diagnostics(result));
        await Assert.That(consumer.Domain!.Views.Count).IsEqualTo(1);
        await Assert.That(consumer.Analysis!.HasErrors).IsFalse();
    }

    [Test]
    public async Task WorkspaceProduce_ViewOnlyCompositionDomain_WithHttpEmitsNoRefusal() {
        var result = CompileProduce(("authoring.poly", Authoring), ("bff.poly", Bff));

        await Assert.That(result.Succeeded).IsTrue().Because(Diagnostics(result));
        await Assert.That(File(result, "bff.poly").Domain!.Views.Count).IsEqualTo(1);
    }

    [Test]
    public async Task PolyCompilerAnalyze_ViewOnlyCompositionDomain_CompilesClean() {
        var producerCatalog = ProductCatalog.Catalog;
        var producerOptions = new SessionOptions(producerCatalog, ProductCatalog.ImplicitIds);
        var produced = new PolyCompiler(producerCatalog, producerOptions).Analyze(Authoring, "authoring.poly");
        await Assert.That(produced.Succeeded).IsTrue()
            .Because(string.Join("; ", produced.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var surface = new InternalDomainProducer().Produce(produced.Domain!);
        var catalog = producerCatalog.With(new SurfaceLibrary("authoring", surface));
        var result = new PolyCompiler(catalog, new SessionOptions(catalog, ProductCatalog.ImplicitIds))
            .Analyze(Bff, "bff.poly");

        await Assert.That(result.Succeeded).IsTrue()
            .Because(string.Join("; ", result.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        await Assert.That(result.Domain!.Views.Single().Name).IsEqualTo("DocumentView");
        await Assert.That(result.Analysis!.HasErrors).IsFalse();
    }

    private sealed class SurfaceLibrary(string id, ImportedContract surface) : IDomainLibrary {
        public string Id => id;

        public void Register(SessionBuilder builder) => builder.AddContract(surface, ContractContributions.NoBodies);
    }

    [Test]
    public async Task ParseThenPrint_ViewNotFoundNullBareAndFailureMapping_RoundTrip() {
        const string view = """
            domain Bff
            uses authoring
            uses http

            DocumentView: public view (documentId: Document.Id) {
              route GET "/api/documents/{documentId}"
              notFoundNull
              failure Bff.DocumentView.NotFound status 404 alias "bff.not_found"
              document: Document where Id == documentId
              id: document.Id
            }
            """;
        var result = Compile(("authoring.poly", Authoring), ("bff.poly", view));
        await Assert.That(File(result, "bff.poly").Succeeded).IsTrue().Because(Diagnostics(result));
        var declared = File(result, "bff.poly").Domain!.Views.Single();
        await Assert.That(declared.NotFoundNull).IsTrue();
        await Assert.That(declared.NotFoundNullAlias).IsNull();
        await Assert.That(declared.Failures).IsEquivalentTo(new[] {
            new FailureContractEntry("Bff.DocumentView.NotFound", 404, "bff.not_found"),
        });
        var printed = new DomainDslPrinter().Print(File(result, "bff.poly").Domain!);
        await Assert.That(printed).Contains("  notFoundNull\n");
        await Assert.That(printed).Contains("  failure Bff.DocumentView.NotFound status 404 alias \"bff.not_found\"");
        var reprintedResult = Compile(("authoring.poly", Authoring), ("bff.poly", printed));
        await Assert.That(File(reprintedResult, "bff.poly").Succeeded).IsTrue().Because(Diagnostics(reprintedResult));
        await Assert.That(new DomainDslPrinter().Print(File(reprintedResult, "bff.poly").Domain!)).IsEqualTo(printed);
    }

    [Test]
    public async Task Analyze_InvalidViewFailureMapping_ReportsParseOrDmview013() {
        const string blankAlias = """
            domain Bff
            uses authoring
            uses http

            DocumentView: view (documentId: Text) {
              route GET "/api/documents/{documentId}"
              failure MissingTarget status 404 alias "   "
              document: Document where Id == documentId
              id: document.Id
            }
            """;
        var blankResult = Compile(("authoring.poly", Authoring), ("bff.poly", blankAlias));
        await Assert.That(File(blankResult, "bff.poly").Succeeded).IsFalse();
        await Assert.That(ErrorCodes(blankResult)).Contains("DSL0001").Because(Diagnostics(blankResult));

        const string duplicate = """
            domain Bff
            uses authoring
            uses http

            DocumentView: view (documentId: Text) {
              route GET "/api/documents/{documentId}"
              notFoundNull
              failure Bff.DocumentView.NotFound status 404 alias "bff.first"
              failure Bff.DocumentView.NotFound status 404 alias "bff.second"
              document: Document where Id == documentId
              id: document.Id
            }
            """;
        var duplicateResult = Compile(("authoring.poly", Authoring), ("bff.poly", duplicate));
        await Assert.That(ErrorCodes(duplicateResult)).Contains(DomainModelDiagnosticCodes.ViewInvalidFailure)
            .Because(Diagnostics(duplicateResult));
    }


    [Test]
    public async Task Parse_FieldsNamedFailureStatusAndAlias_AreNotMistakenForFailureSyntax() {
        const string view = """
            domain Bff
            uses authoring
            uses http

            DocumentView: public view (documentId: Document.Id) {
              route GET "/api/documents/{documentId}"
              notFoundNull
              failure Bff.DocumentView.NotFound alias "bff.x"
              status: document.Title
              alias: document.Title
              failure: document.Title
              document: Document where Id == documentId
              documentIdField: document.Id
            }
            """;
        var result = Compile(("authoring.poly", Authoring), ("bff.poly", view));
        await Assert.That(File(result, "bff.poly").Succeeded).IsTrue().Because(Diagnostics(result));
        var declared = File(result, "bff.poly").Domain!.Views.Single();
        await Assert.That(declared.Fields.Select(field => field.Name).ToList())
            .Contains("status");
        await Assert.That(declared.Fields.Select(field => field.Name).ToList())
            .Contains("alias");
        await Assert.That(declared.Fields.Select(field => field.Name).ToList())
            .Contains("failure");
    }


    [Test]
    public async Task Analyze_ViewNotFoundMapping_RequiresNotFoundNullAndStatus404() {
        const string noNotFoundNull = """
            domain Bff
            uses authoring
            uses http

            DocumentView: view (documentId: Text) {
              route GET "/api/documents/{documentId}"
              failure Bff.DocumentView.NotFound alias "bff.missing"
              document: Document where Id == documentId
              id: document.Id
            }
            """;
        var noNotFoundResult = Compile(("authoring.poly", Authoring), ("bff.poly", noNotFoundNull));
        await Assert.That(ErrorCodes(noNotFoundResult)).Contains(DomainModelDiagnosticCodes.ViewInvalidFailure)
            .Because(Diagnostics(noNotFoundResult));

        const string non404 = """
            domain Bff
            uses authoring
            uses http

            DocumentView: view (documentId: Text) {
              route GET "/api/documents/{documentId}"
              notFoundNull
              failure Bff.DocumentView.NotFound status 410 alias "bff.gone"
              document: Document where Id == documentId
              id: document.Id
            }
            """;
        var non404Result = Compile(("authoring.poly", Authoring), ("bff.poly", non404));
        await Assert.That(ErrorCodes(non404Result)).Contains(DomainModelDiagnosticCodes.ViewInvalidFailure)
            .Because(Diagnostics(non404Result));

        const string otherCode = """
            domain Bff
            uses authoring
            uses http

            DocumentView: view (documentId: Text) {
              route GET "/api/documents/{documentId}"
              notFoundNull
              failure MissingTarget status 404 alias "bff.missing"
              document: Document where Id == documentId
              id: document.Id
            }
            """;
        var otherResult = Compile(("authoring.poly", Authoring), ("bff.poly", otherCode));
        await Assert.That(ErrorCodes(otherResult)).Contains(DomainModelDiagnosticCodes.ViewInvalidFailure)
            .Because(Diagnostics(otherResult));
    }

}
