using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.RegularExpressions;

using Poly.AbstractSyntax.Nodes;
using Poly.Compilation;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Lowering;
using Poly.Extensions.Product;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// The domain pattern, the generated DTO [RegularExpression] and the OpenAPI pattern must
/// agree on where a match may occur when a pattern is not anchored at both ends.
/// </summary>
public sealed class PatternBoundaryTests {
    private static CompileResult Compile(string dsl) {
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([new WorkspaceDocument("pattern.poly", dsl)]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        return compiled.Documents.Single();
    }

    private static async Task AssertAgreement(
        string dsl, string domainName, string entityName, string propertyName, params string[] values) {
        var document = Compile(dsl);
        var domain = document.Domain!;
        var analysis = document.Analysis!;
        var catalog = document.Catalog!;
        var generator = new MinimalApiGenerator(
            domain, analysis, DerivedDomainModels.Require(domain, analysis), "sqlite", catalog.Index);
        var units = generator.GenerateHostUnits($"{domainName}DbContext");
        var dto = units.Dtos.Types.Single(type => type.Name == $"{entityName}Dto");
        var property = dto.Properties!.Single(candidate => candidate.Name == propertyName);
        var attribute = property.Attributes.Single(candidate => candidate.Name == "RegularExpression");
        var ruleTypes = ConstraintRules.BuildRuleTypes(domain);
        var hostPattern = ResolveString(attribute.Arguments.Single(), ruleTypes);
        var host = new RegularExpressionAttribute(hostPattern);

        var model = HttpContractModel.FromCatalog(catalog, domainName)!;
        var files = HttpContractEmitter.Plan([model]);
        var openApiText = files.Single(file => file.RelativePath == HttpContractEmitter.OpenApiPath).Text;
        using var openApi = JsonDocument.Parse(openApiText);
        var openApiPattern = openApi.RootElement.GetProperty("components").GetProperty("schemas")
            .GetProperty($"{entityName}Dto").GetProperty("properties")
            .GetProperty(JsonNamingPolicy.CamelCase.ConvertName(propertyName))
            .GetProperty("pattern").GetString()!;

        var entity = domain.Types.OfType<Poly.DomainModeling.Ontology.Entity>()
            .Single(candidate => candidate.Name == entityName);
        var domainPattern = entity.Properties.Single(candidate => candidate.Name == propertyName)
            .Constraints.OfType<Poly.DomainModeling.Ontology.Constraints.PatternConstraint>().Single().Pattern;
        foreach (var value in values) {
            var expected = PatternSemantics.TryMatch(value, domainPattern);
            await Assert.That(host.IsValid(value)).IsEqualTo(expected)
                .Because($"host attribute pattern '{hostPattern}' disagrees with domain pattern '{domainPattern}' on '{value}'");
            await Assert.That(Regex.IsMatch(value, openApiPattern, RegexOptions.ECMAScript)).IsEqualTo(expected)
                .Because($"OpenAPI pattern '{openApiPattern}' disagrees with domain pattern '{domainPattern}' on '{value}'");
        }
    }

    private static string ResolveString(
        Poly.AbstractSyntax.Nodes.Expression expression, IReadOnlyList<TypeDefinitionNode> ruleTypes) {
        return expression switch {
            Constant { Value: string text } => text,
            Member { Value: NamedTypeReference named, MemberName: var fieldName } => ruleTypes
                .Single(type => type.Name == named.TypeName)
                .Fields!.Single(field => field.Name == fieldName)
                .DefaultValue is Constant { Value: string text } ? text : throw new InvalidOperationException("Unresolved rule constant."),
            _ => throw new InvalidOperationException($"Unresolved attribute argument '{expression}'."),
        };
    }

    [Test]
    public async Task UnanchoredPattern_DomainHostAttributeAndOpenApiAgree() {
        const string dsl = """
            domain PatternContracts
            uses sqlite
            uses http

            Code: public entity key(Id) {
              Id: Text
              Value: Text pattern("[A-Z]{3}")
            }
            """;
        await AssertAgreement(dsl, "PatternContracts", "Code", "Value",
            "ABC", "xABCx", "xABx", "xABC", "ABCx", "A1C", "ABC\n");
    }

    [Test]
    public async Task UnanchoredNamedConstrainedPattern_DomainHostAttributeAndOpenApiAgree() {
        const string dsl = """
            domain PatternNamed
            uses sqlite
            uses http

            Sku: public Text pattern("[A-Z]{3}")

            Item: public entity key(Id) {
              Id: Text
              Value: Sku
            }
            """;
        await AssertAgreement(dsl, "PatternNamed", "Item", "Value",
            "ABC", "xABCx", "xABx", "xABC", "ABCx", "A1C", "ABC\n");
    }

    [Test]
    public async Task AnchoredPattern_AttributeStaysAuthoredAndAgrees() {
        const string dsl = """
            domain PatternAnchored
            uses sqlite
            uses http

            Code: public entity key(Id) {
              Id: Text
              Value: Text pattern("^[A-Z]{3}$")
            }
            """;
        var document = Compile(dsl);
        var domain = document.Domain!;
        var analysis = document.Analysis!;
        var generator = new MinimalApiGenerator(
            domain, analysis, DerivedDomainModels.Require(domain, analysis), "sqlite", document.Catalog!.Index);
        var dto = generator.GenerateHostUnits("PatternAnchoredDbContext").Dtos.Types
            .Single(type => type.Name == "CodeDto");
        var attribute = dto.Properties!.Single(candidate => candidate.Name == "Value")
            .Attributes.Single(candidate => candidate.Name == "RegularExpression");
        var pattern = ResolveString(attribute.Arguments.Single(), ConstraintRules.BuildRuleTypes(domain));
        await Assert.That(pattern).IsEqualTo("^[A-Z]{3}$");
        var host = new RegularExpressionAttribute(pattern);
        foreach (var value in new[] { "ABC", "xABC", "ABCx", "AB", "A1C", "ABC\n" })
            await Assert.That(host.IsValid(value)).IsEqualTo(PatternSemantics.TryMatch(value, pattern))
                .Because($"host attribute disagrees on '{value}'");
    }

    [Test]
    public async Task TopLevelAlternation_DomainHostAttributeAndOpenApiAgree() {
        const string dsl = """
            domain PatternAlternation
            uses sqlite
            uses http

            Code: public entity key(Id) {
              Id: Text
              Value: Text pattern("^ABC|XYZ$")
            }
            """;
        await AssertAgreement(dsl, "PatternAlternation", "Code", "Value",
            "ABC", "ABCx", "xABCx", "xXYZ", "xABx", "XYZ");
    }
}