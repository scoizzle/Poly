using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;
using Poly.Extensions.Storage.Sqlite;
using Poly.AbstractSyntax.Nodes;

using Poly.Interpretation;

namespace Poly.Tests.TestHelpers;

/// <summary>Lower one DSL source through the product catalog for structural module assertions.</summary>
public static class LoweredModuleTestHelpers {
    static readonly LibraryCatalog ProbeCatalog = TestCatalogs.Core.With(new SqliteLibrary()).With(new Poly.Extensions.Http.HttpLibrary());
    static readonly string[] ProbeSeed = [.. Poly.Extensions.Product.ProductCatalog.AuthoringSeed, "sqlite"];

    public static IEnumerable<TypeDefinitionNode> Lower(string poly) {
        var session = DomainSession.ForSource(DslFrontEnd.Instance, poly, ProbeSeed, ProbeCatalog);
        var changes = DomainCompilation.WithSeed(new PolyDslParser(poly, session).Parse(), ProbeSeed);
        var outcome = new DomainEvolution(TestCatalogs.Core, new Domain("_", [])).ApplyAndAnalyze(changes, session: session);
        if (!outcome.Succeeded)
            throw new InvalidOperationException(string.Join("; ", outcome.Analysis.Diagnostics
                .Where(d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error)
                .Select(d => d.Message)));
        _ = session.Lower(outcome.Root!, outcome.Analysis.RequireClean());
        return session.ArtifactCatalog.Artifacts
            .Where(a => a.Descriptor.Id.Type == DomainSession.EntityType && a.Payload is IEnumerable<TypeDefinitionNode>)
            .SelectMany(a => (IEnumerable<TypeDefinitionNode>)a.Payload!);
    }

    public static IEnumerable<Node> PreOrder(Node node) {
        yield return node;
        foreach (var child in node.Children) {
            if (child is null)
                continue;
            foreach (var descendant in PreOrder(child))
                yield return descendant;
        }
    }
}
