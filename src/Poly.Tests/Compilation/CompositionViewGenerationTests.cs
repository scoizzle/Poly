using System.Text.Json;
using System.Text.RegularExpressions;

using Poly.Compilation;
using Poly.Extensions.Product;

namespace Poly.Tests.Compilation;

/// <summary>
/// Slice 2 (#1826 / #1865): a named view in a composition domain emits its DTO in the domain
/// namespace, an HTTP host route that projects each source directly with EF <c>AsNoTracking</c>,
/// and the contract manifest/OpenAPI/client entries for the view operation.
/// </summary>
public sealed class CompositionViewGenerationTests {
    private const string Authoring = """
        domain Authoring
        uses sqlite

        Document: internal entity key(Id) {
          Id: Text
          Title: Text
          Revision: Number
        }
        """;

    private const string BffSingleView = """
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

    private const string Alpha = """
        domain Alpha
        uses sqlite

        Item: internal entity key(Id) {
          Id: Text
          Label: Text
        }
        """;

    private const string Zeta = """
        domain Zeta
        uses sqlite

        Doc: internal entity key(Id) {
          Id: Text
          Count: Number
        }
        """;

    private const string BffTwoSourceView = """
        domain Bff
        uses alpha
        uses zeta
        uses http

        CombinedView: public view (itemKey: Item.Id, docKey: Doc.Id) {
          route GET "/api/items/{itemKey}/docs/{docKey}"
          item: Item where Id == itemKey
          doc: Doc where Id == docKey
          itemLabel: item.Label
          itemId: item.Id
          docCount: doc.Count
        }
        """;

    private static WorkspaceCompileResult Compile(params (string File, string Text)[] documents) =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([.. documents.Select(document => new WorkspaceDocument(document.File, document.Text))]);

    private static CompileResult Document(WorkspaceCompileResult result, string name) =>
        result.Documents.Single(document => Path.GetFileName(document.File) == name);

    private static string Diagnostics(WorkspaceCompileResult result) =>
        string.Join("; ", result.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));

    private static int Occurrences(string source, string value) {
        var count = 0;
        var index = 0;
        while ((index = source.IndexOf(value, index, StringComparison.Ordinal)) >= 0) {
            count++;
            index += value.Length;
        }
        return count;
    }

    private static string StatementAround(string source, int index) {
        var start = source.LastIndexOf(';', index - 1) + 1;
        var end = source.IndexOf(';', index);
        return end < 0 ? source[start..] : source[start..(end + 1)];
    }

    private static string ViewSource(CompileResult bff, WorkspaceCSharpPlan plan, string fileName) {
        var planned = plan.Files.SingleOrDefault(file => file.RelativePath == $"Bff/{fileName}");
        if (planned is not null)
            return planned.Text;
        var compiled = bff.Files.SingleOrDefault(file => file.FileName == fileName);
        return compiled.FileName is null ? "" : compiled.Source;
    }

    private static bool SchemaReferences(JsonElement schema, string typeName) {
        var reference = $"#/components/schemas/{typeName}";
        if (schema.TryGetProperty("$ref", out var direct))
            return direct.GetString() == reference;
        if (schema.TryGetProperty("anyOf", out var anyOf)
            && anyOf.ValueKind == JsonValueKind.Array
            && anyOf.EnumerateArray().Any(candidate => SchemaReferences(candidate, typeName)))
            return true;
        return false;
    }

    private static async Task AssertContractAsync(
        WorkspaceCSharpPlan plan,
        string route,
        string responseType,
        string? notFoundNullAlias,
        IReadOnlyList<string> propertyNames) {
        var operationsFile = plan.Files.SingleOrDefault(file => file.RelativePath == "ApiContract/operations.json");
        await Assert.That(operationsFile).IsNotNull().Because("operations.json must be emitted for the view route");
        using var operations = JsonDocument.Parse(operationsFile!.Text);
        var matchingOperations = operations.RootElement.GetProperty("operations").EnumerateArray()
            .Where(operation => operation.GetProperty("method").GetString() == "GET"
                && operation.GetProperty("path").GetString() == route)
            .ToList();
        await Assert.That(matchingOperations.Count).IsEqualTo(1).Because($"expected one GET {route} operation");
        var operation = matchingOperations[0];
        var operationId = operation.GetProperty("operationId").GetString();
        await Assert.That(operationId).IsNotNull();
        await Assert.That(operationId!).IsNotEmpty();
        var response = operation.GetProperty("response").GetString();
        await Assert.That(response is not null && (response == responseType || response == responseType + "?"))
            .IsTrue().Because($"view response should be {responseType}, got '{response}'");
        var canonicalNotFound = notFoundNullAlias is null ? null : $"Bff.{responseType}.NotFound";
        if (notFoundNullAlias is not null) {
            await Assert.That(operation.GetProperty("notFoundNull").GetString()).IsEqualTo(canonicalNotFound);
            var failure = operation.GetProperty("failures").EnumerateArray()
                .Single(entry => entry.GetProperty("code").GetString() == canonicalNotFound);
            await Assert.That(failure.GetProperty("status").GetInt32()).IsEqualTo(404);
            await Assert.That(failure.GetProperty("alias").GetString()).IsEqualTo(notFoundNullAlias);
        }
        var manifestTypes = operations.RootElement.GetProperty("types").EnumerateArray()
            .Where(type => type.GetProperty("name").GetString() == responseType)
            .ToList();
        await Assert.That(manifestTypes.Count).IsEqualTo(1)
            .Because($"manifest must describe {responseType}");
        var manifestType = manifestTypes[0];
        var declaredProperties = manifestType.GetProperty("properties").EnumerateArray()
            .Select(property => property.GetProperty("name").GetString()!.ToLowerInvariant())
            .ToList();
        await Assert.That(declaredProperties)
            .IsEquivalentTo(propertyNames.Select(name => name.ToLowerInvariant()).ToList());

        var openApiFile = plan.Files.SingleOrDefault(file => file.RelativePath == "ApiContract/openapi.json");
        await Assert.That(openApiFile).IsNotNull();
        using var openApi = JsonDocument.Parse(openApiFile!.Text);
        var paths = openApi.RootElement.GetProperty("paths");
        await Assert.That(paths.TryGetProperty(route, out var pathItem)).IsTrue().Because($"openapi missing {route}");
        await Assert.That(pathItem.TryGetProperty("get", out var get)).IsTrue();
        await Assert.That(get.GetProperty("operationId").GetString()).IsEqualTo(operationId);
        if (notFoundNullAlias is not null) {
            await Assert.That(get.GetProperty("x-poly-notFoundNull").GetString()).IsEqualTo(canonicalNotFound);
            var failure = get.GetProperty("x-poly-failures").EnumerateArray()
                .Single(entry => entry.GetProperty("code").GetString() == canonicalNotFound);
            await Assert.That(failure.GetProperty("status").GetInt32()).IsEqualTo(404);
            await Assert.That(failure.GetProperty("alias").GetString()).IsEqualTo(notFoundNullAlias);
        }
        var successSchema = get.GetProperty("responses").GetProperty("200")
            .GetProperty("content").GetProperty("application/json").GetProperty("schema");
        await Assert.That(SchemaReferences(successSchema, responseType)).IsTrue()
            .Because($"openapi 200 schema must reference {responseType}");
        var schema = openApi.RootElement.GetProperty("components").GetProperty("schemas").GetProperty(responseType);
        var schemaProperties = schema.GetProperty("properties").EnumerateObject()
            .Select(property => property.Name.ToLowerInvariant())
            .ToList();
        await Assert.That(schemaProperties)
            .IsEquivalentTo(propertyNames.Select(name => name.ToLowerInvariant()).ToList());

        var clientFile = plan.Files.SingleOrDefault(file => file.RelativePath == "ApiClient/ApiClient.g.cs");
        await Assert.That(clientFile).IsNotNull();
        var client = clientFile!.Text;
        await Assert.That(client).Contains(operationId!);
        await Assert.That(client).Contains(responseType);
        var literalPrefix = route.Split('{')[0];
        await Assert.That(client).Contains(literalPrefix);
        var parameters = Regex.Matches(route, @"\{([^}]+)\}")
            .Select(match => match.Groups[1].Value)
            .ToList();
        foreach (var parameter in parameters)
            await Assert.That(client).Contains(parameter);
        if (notFoundNullAlias is not null)
            await Assert.That(client).Contains(canonicalNotFound!);
    }

    [Test]
    public async Task View_GeneratesDtoRecord_DirectAsNoTrackingSelect_AndContract() {
        var compiled = Compile(
            ("authoring.poly", Authoring),
            ("bff.poly", BffSingleView));
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));

        var bff = Document(compiled, "bff.poly");
        await Assert.That(bff.Files.Any(file => file.FileName.Contains("DbContext", StringComparison.Ordinal))).IsFalse();
        await Assert.That(bff.Files.Any(file =>
            file.Source.Contains("BffDbContext", StringComparison.Ordinal))).IsFalse();

        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        await Assert.That(plan.Files.Any(file => file.RelativePath.Contains("BffDbContext", StringComparison.Ordinal)))
            .IsFalse();
        await Assert.That(plan.Files.Any(file => file.Text.Contains("BffDbContext", StringComparison.Ordinal)))
            .IsFalse();

        var views = ViewSource(bff, plan, "BffViews.cs");
        await Assert.That(views).IsNotEmpty().Because("Bff must emit its view DTO source file BffViews.cs");
        await Assert.That(views).Contains("namespace Bff;");
        var record = Regex.Match(views, @"public\s+sealed\s+record\s+DocumentView\s*\(([^)]*)\)\s*;");
        await Assert.That(record.Success).IsTrue().Because(views);
        var parameters = record.Groups[1].Value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        await Assert.That(parameters.Length).IsEqualTo(2);
        await Assert.That(parameters[0]).IsEqualTo("string Id");
        await Assert.That(parameters[1]).IsEqualTo("string Title");
        await Assert.That(Occurrences(views, "record DocumentView")).IsEqualTo(1);

        var hostProject = plan.Files.SingleOrDefault(file => file.RelativePath == "Host/Host.csproj");
        await Assert.That(hostProject).IsNotNull();
        await Assert.That(hostProject!.Text).Contains("Microsoft.NET.Sdk.Web");

        var programFile = plan.Files.SingleOrDefault(file => file.RelativePath == "Host/Program.cs");
        await Assert.That(programFile).IsNotNull().Because("Host/Program.cs must be the thin generated entry point");
        await Assert.That(programFile!.Text).Contains("global::Poly.Generated.Host.CompositionHost.Run(args);");
        var hostFile = plan.Files.SingleOrDefault(file => file.RelativePath == "Host/CompositionHost.cs");
        await Assert.That(hostFile).IsNotNull().Because("Host/CompositionHost.cs must map the view route");
        var program = hostFile!.Text;
        await Assert.That(program).Contains("global::Authoring.AuthoringDbContext");
        await Assert.That(program).Contains("AddDbContextFactory");
        await Assert.That(program).Contains("app.MapGet(\"/api/documents/{documentId}\"");
        await Assert.That(program).DoesNotContain("FindAsync");
        await Assert.That(Occurrences(program, ".AsNoTracking()")).IsGreaterThan(0);
        await Assert.That(Occurrences(program, ".SingleOrDefaultAsync(ct)")).IsEqualTo(1);

        var terminalIndex = program.IndexOf("SingleOrDefaultAsync(ct)", StringComparison.Ordinal);
        var terminalStatement = StatementAround(program, terminalIndex);
        await Assert.That(terminalStatement).Contains(".AsNoTracking()");
        await Assert.That(terminalStatement).Contains(".SelectDocumentView()");
        await Assert.That(terminalStatement).Contains(".SingleOrDefaultAsync(ct)");
        await Assert.That(terminalStatement).DoesNotContain("new ");

        var projectionsFile = plan.Files.SingleOrDefault(file => file.RelativePath == "Host/BffProjections.cs");
        await Assert.That(projectionsFile).IsNotNull().Because("view projections live in Host/BffProjections.cs");
        var projections = projectionsFile!.Text;
        await Assert.That(projections).Contains("public static class BffProjections");
        await Assert.That(projections).DoesNotContain("BffProjectionExtensions");
        await Assert.That(projections).Contains(
            "private static readonly Expression<Func<global::Authoring.Document, global::Bff.DocumentView>> ToDocumentViewExpression");
        await Assert.That(Regex.IsMatch(
            projections,
            @"ToDocumentViewExpression\s*=\s*\r?\n\s*x\s*=>\s*new\s+global::Bff\.DocumentView\s*\(\s*x\.Id\s*,\s*x\.Title\s*\)\s*;"))
            .IsTrue().Because(projections);
        await Assert.That(projections).Contains("extension(global::Authoring.Document)");
        await Assert.That(projections).Contains(
            "public static Expression<Func<global::Authoring.Document, global::Bff.DocumentView>> ToDocumentView => ToDocumentViewExpression;");
        await Assert.That(projections).Contains("extension(IQueryable<global::Authoring.Document> source)");
        await Assert.That(projections).Contains(
            "public IQueryable<global::Bff.DocumentView> SelectDocumentView() =>");
        await Assert.That(projections).Contains("source.Select(global::Authoring.Document.ToDocumentView);");
        await Assert.That(projections).DoesNotContain("this IQueryable");
        await Assert.That(projections).DoesNotContain("Compile()");

        await Assert.That(program).Contains("Bff.DocumentView.NotFound");
        await Assert.That(program).Contains("bff.draft_not_found");
        var transport = plan.Files.Single(file => file.RelativePath == "Host/ProblemDetailsTransport.cs").Text;
        await Assert.That(transport).Contains("Results.Problem");
        await Assert.That(Regex.IsMatch(program, @"\b404\b")).IsTrue();

        await AssertContractAsync(plan, "/api/documents/{documentId}", "DocumentView",
            "bff.draft_not_found", ["id", "title"]);
    }

    [Test]
    public async Task View_OverTwoSiblingDomains_ProjectsBothSourcesDirectly() {
        var compiled = Compile(
            ("alpha.poly", Alpha),
            ("zeta.poly", Zeta),
            ("bff.poly", BffTwoSourceView));
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));

        var bff = Document(compiled, "bff.poly");
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var views = ViewSource(bff, plan, "BffViews.cs");
        await Assert.That(views).IsNotEmpty().Because("Bff must emit CombinedView in BffViews.cs");
        await Assert.That(views).Contains("namespace Bff;");
        var record = Regex.Match(views, @"public\s+sealed\s+record\s+CombinedView\s*\(([^)]*)\)\s*;");
        await Assert.That(record.Success).IsTrue().Because(views);
        var parameters = record.Groups[1].Value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        await Assert.That(parameters.Length).IsEqualTo(3);
        await Assert.That(parameters[0]).Contains("ItemLabel", StringComparison.OrdinalIgnoreCase);
        await Assert.That(parameters[1]).Contains("ItemId", StringComparison.OrdinalIgnoreCase);
        await Assert.That(parameters[2]).Contains("DocCount", StringComparison.OrdinalIgnoreCase);

        var hostFile = plan.Files.SingleOrDefault(file => file.RelativePath == "Host/CompositionHost.cs");
        await Assert.That(hostFile).IsNotNull();
        var program = hostFile!.Text;
        await Assert.That(program).Contains("app.MapGet(\"/api/items/{itemKey}/docs/{docKey}\"");
        await Assert.That(program).Contains("global::Alpha.AlphaDbContext");
        await Assert.That(program).Contains("global::Zeta.ZetaDbContext");
        await Assert.That(program).DoesNotContain("FindAsync");
        await Assert.That(Occurrences(program, ".AsNoTracking()")).IsEqualTo(2);
        await Assert.That(Occurrences(program, ".SingleOrDefaultAsync(ct)")).IsEqualTo(2);

        var terminalIndexes = new List<int>();
        var search = 0;
        while ((search = program.IndexOf("SingleOrDefaultAsync(ct)", search, StringComparison.Ordinal)) >= 0) {
            terminalIndexes.Add(search);
            search += "SingleOrDefaultAsync(ct)".Length;
        }
        await Assert.That(terminalIndexes.Count).IsEqualTo(2);
        foreach (var terminalIndex in terminalIndexes) {
            var statement = StatementAround(program, terminalIndex);
            await Assert.That(statement).Contains(".AsNoTracking()");
            await Assert.That(statement).DoesNotContain(".Select(");
            await Assert.That(statement).DoesNotContain("FindAsync");
        }
        await Assert.That(program).Contains(".SelectCombinedViewItem()");
        await Assert.That(program).Contains(".SelectCombinedViewDoc()");
        await Assert.That(program).Contains("CombinedView");
        await Assert.That(Occurrences(program, ".Select(")).IsEqualTo(0);
        await Assert.That(program).Contains("global::Bff.CombinedView");

        var projections = plan.Files.SingleOrDefault(file => file.RelativePath == "Host/BffProjections.cs")?.Text;
        await Assert.That(projections).IsNotNull();
        await Assert.That(projections!).Contains("public sealed record CombinedViewItemPart(string ItemLabel, string ItemId);");
        await Assert.That(projections).Contains("public sealed record CombinedViewDocPart(long DocCount);");
        await Assert.That(projections).Contains(
            "private static readonly Expression<Func<global::Alpha.Item, BffProjections.CombinedViewItemPart>> ToCombinedViewItemExpression");
        await Assert.That(projections).Contains(
            "private static readonly Expression<Func<global::Zeta.Doc, BffProjections.CombinedViewDocPart>> ToCombinedViewDocExpression");
        await Assert.That(projections).Contains("extension(global::Alpha.Item)");
        await Assert.That(projections).Contains("extension(global::Zeta.Doc)");
        await Assert.That(projections).Contains(
            "public static Expression<Func<global::Alpha.Item, BffProjections.CombinedViewItemPart>> ToCombinedViewItem => ToCombinedViewItemExpression;");
        await Assert.That(projections).Contains(
            "public static Expression<Func<global::Zeta.Doc, BffProjections.CombinedViewDocPart>> ToCombinedViewDoc => ToCombinedViewDocExpression;");
        await Assert.That(projections).Contains("source.Select(global::Alpha.Item.ToCombinedViewItem);");
        await Assert.That(projections).Contains("source.Select(global::Zeta.Doc.ToCombinedViewDoc);");
        await Assert.That(projections).DoesNotContain("Compile()");

        await AssertContractAsync(plan, "/api/items/{itemKey}/docs/{docKey}", "CombinedView",
            null, ["itemLabel", "itemId", "docCount"]);
    }

    [Test]
    public async Task View_CompositionHost_ShipsTemplateLogLevels() {
        var compiled = Compile(
            ("authoring.poly", Authoring),
            ("bff.poly", BffSingleView));
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));

        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var settings = plan.Files.SingleOrDefault(file => file.RelativePath == "Host/appsettings.json");
        await Assert.That(settings).IsNotNull();
        using var document = JsonDocument.Parse(settings!.Text);
        var levels = document.RootElement.GetProperty("Logging").GetProperty("LogLevel");
        await Assert.That(levels.GetProperty("Default").GetString()).IsEqualTo("Information");
        await Assert.That(levels.GetProperty("Microsoft.AspNetCore").GetString()).IsEqualTo("Warning");
        await Assert.That(levels.GetProperty("Microsoft.EntityFrameworkCore.Database.Command").GetString()).IsEqualTo("Warning");
    }

    [Test]
    public async Task View_NoCompositionViews_StillScaffoldsExistingHost() {
        var compiled = Compile(("authoring.poly", Authoring));
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));

        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var hostProject = plan.Files.SingleOrDefault(file => file.RelativePath == "Host/Host.csproj");
        await Assert.That(hostProject).IsNotNull();
        await Assert.That(hostProject!.Text).Contains("Microsoft.NET.Sdk");
        await Assert.That(hostProject.Text).DoesNotContain("Microsoft.NET.Sdk.Web");
        await Assert.That(plan.Files.Any(file => file.RelativePath == "Host/Program.cs")).IsFalse();
        await Assert.That(plan.Files.Any(file => file.RelativePath == "Host/CompositionHost.cs")).IsFalse();
        await Assert.That(plan.Files.Any(file => file.RelativePath == "Host/ProblemDetailsTransport.cs")).IsFalse();
        await Assert.That(plan.Files.Any(file => file.RelativePath == "Host/appsettings.json")).IsFalse();
    }
}
