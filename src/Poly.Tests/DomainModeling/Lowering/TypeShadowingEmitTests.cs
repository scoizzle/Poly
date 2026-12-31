using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1574: PascalCase generated properties shadow type names inside the emitted entity class.
/// A property named like an enum shadows <c>Enum.Value</c> in a static factory (CS0120), and a
/// property named like a sibling entity shadows <c>Entity.Create(...)</c> (CS1061). The emitter
/// qualifies only the shadowed references and leaves non-colliding references short.
/// </summary>
public sealed class TypeShadowingEmitTests {
    private const string EnumShadow = """
        domain Authoring

        ActorKind: public enum { Human, Agent, Service }

        ReferenceTransition: public entity key(Id) {
          Id: Text
          actorKind: ActorKind default(Human)
          IsHuman: policy { actorKind is Human }
          Assign: action { assign actorKind to Agent }
        }
        """;

    private const string EntityShadow = """
        domain Authoring

        Document: public entity key(Id) {
          Id: Text
          revision: Number default(0)
          revisions: many Revision
          AddRevision: action -> Revision {
            create in revisions { Number: 1 }
          }
        }

        Revision: public entity {
          Number: Number
          owner: Document
        }
        """;

    private const string RootShadow = """
        domain Authoring

        ActorKind: public enum { Human, Agent, Service }

        RootShadow: public entity key(Id) {
          Id: Text
          authoring: Text
          actorKind: ActorKind default(Human)
          Assign: action { assign actorKind to Agent }
        }
        """;

    [Test]
    public async Task PropertyNamedLikeEnum_StaticCreateAndAction_CompileAndQualifyReferences() {
        var files = Export(EnumShadow);
        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors("EnumShadow", files);
        await Assert.That(diagnostics.Select(d => d.ToString())).IsEmpty();

        var transition = files.Single(file => file.FileName == "ReferenceTransition.cs").Source;
        // Every shadowed enum reference — static Create, policy guard and action — is qualified.
        await Assert.That(transition).Contains("Authoring.ActorKind.Human");
        await Assert.That(transition).Contains("Authoring.ActorKind.Agent");
        await Assert.That(transition).DoesNotContain("!= ActorKind.");
        await Assert.That(transition).DoesNotContain(" = ActorKind.");
        // Non-colliding references stay short and idiomatic.
        await Assert.That(transition).DoesNotContain("global::Authoring");
        await Assert.That(transition).Contains("DomainResult<ReferenceTransition>");
    }

    [Test]
    public async Task DomainTypeNamedLikeNamespace_QualifiesWithGlobalPrefix() {
        const string poly = """
            domain Authoring

            Authoring: public entity key(Id) {
              Id: Text
            }

            Patron: public entity key(Id) {
              Id: Text
            }

            Fine: public entity key(Id) {
              Id: Text
              patron: Patron
              ActorKind: ActorKind default(Human)
            }

            ActorKind: public enum { Human, Agent, Service }
            """;
        var files = Export(poly);
        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors("NamespaceTypeShadow", files);
        await Assert.That(diagnostics.Select(d => d.ToString())).IsEmpty();

        var fine = files.Single(file => file.FileName == "Fine.cs").Source;
        await Assert.That(fine).Contains("global::Authoring.Patron");
        await Assert.That(fine).Contains("global::Authoring.ActorKind.Human");
    }

    [Test]
    public async Task PropertyNamedLikeNamespaceRoot_QualifiesWithGlobalPrefix() {
        var files = Export(RootShadow);
        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors("RootShadow", files);
        await Assert.That(diagnostics.Select(d => d.ToString())).IsEmpty();

        var source = files.Single(file => file.FileName == "RootShadow.cs").Source;
        await Assert.That(source).Contains("global::Authoring.ActorKind.Human");
        await Assert.That(source).Contains("global::Authoring.ActorKind.Agent");
    }

    [Test]
    public async Task ParameterNamedLikeType_IsQualifiedInGeneratedBody() {
        var type = new TypeDefinitionNode(
            "Probe",
            Properties: [
                new PropertyDefinitionNode("ActorKind", new OptionalTypeReference(new NamedTypeReference("ActorKind")))
            ],
            Methods: [
                new MethodDefinitionNode(
                    "Pick",
                    new NamedTypeReference("string"),
                    [new Parameter("ActorKind", new NamedTypeReference("int"))],
                    new Block([new Return(new Invoke(new Member(new NamedTypeReference("ActorKind"), "Parse"), new Parameter("ActorKind", new NamedTypeReference("int"))))]))
            ]) {
            IsStatic = false,
        };
        var unit = new CompilationUnitNode([], "Authoring", [type], null);
        var source = new CSharpWriter(
            static name => name, "Authoring", new HashSet<string>(StringComparer.Ordinal) { "ActorKind" }).Write(unit);
        await Assert.That(source).Contains("Authoring.ActorKind.Parse(ActorKind)");
        await Assert.That(source).Contains("Authoring.ActorKind? ActorKind");
    }

    [Test]
    public async Task PropertyNamedLikeEntity_CreateInChild_CompilesAndQualifiesReferences() {
        var files = Export(EntityShadow);
        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors("EntityShadow", files);
        await Assert.That(diagnostics.Select(d => d.ToString())).IsEmpty();

        var document = files.Single(file => file.FileName == "Document.cs").Source;
        await Assert.That(document).Contains("Authoring.Revision.Create(");
        await Assert.That(document).DoesNotContain(" Revision.Create(");
        await Assert.That(document).DoesNotContain(" Revision.Create(");
        await Assert.That(document).Contains("IReadOnlyList<Authoring.Revision>");
        // The unread singular inverse is dropped; the create parameter still refers to Document only.
        var revision = files.Single(file => file.FileName == "Revision.cs").Source;
        await Assert.That(revision).DoesNotContain("Owner {");
        await Assert.That(revision).Contains("Create(long number, Document owner)");
        await Assert.That(revision).Contains("owner.AttachRevisions(__created);");
        await Assert.That(revision).DoesNotContain("Document? Owner");
        await Assert.That(revision).DoesNotContain("Authoring.Document");
        await Assert.That(revision).DoesNotContain("global::");
    }

    private static IReadOnlyList<(string FileName, string Source)> Export(string poly) {
        var session = DomainSession.ForSource(
            DslFrontEnd.Instance, poly, ProductCatalog.AuthoringSeed, TestCatalogs.Core);
        var changes = DomainCompilation.WithSeed(new PolyDslParser(poly, session).Parse(), ProductCatalog.AuthoringSeed);
        var outcome = new DomainEvolution(TestCatalogs.Core, new Domain("_", [])).ApplyAndAnalyze(changes, session: session);
        if (!outcome.Succeeded)
            throw new InvalidOperationException(string.Join("; ", outcome.Analysis.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .Select(d => d.Message)));
        return session.Emit(outcome.Root, outcome.Analysis.RequireClean());
    }
}
