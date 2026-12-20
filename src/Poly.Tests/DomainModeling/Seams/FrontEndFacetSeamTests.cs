using System.Reflection;

using Poly.Compilation;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.Introspection;
using Poly.Grammar;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.Tests.DomainModeling.Seams;

/// <summary>
/// Slice 10 front-end/facet seam: a library registers a facet syntax through the public
/// <see cref="SessionBuilder.Annotations"/> contract, the DSL front end honours its target scope
/// and round-trips the facet, and facets stay metadata on domain types and their members only.
/// </summary>
public sealed class FrontEndFacetSeamTests {
    private sealed class ProvenanceSyntax : IAnnotationSyntax {
        public string Keyword => "provenance";

        public FacetTargets Targets => FacetTargets.DomainType | FacetTargets.Property;

        public bool TryPrint(Facet facet, out string text) {
            text = null!;
            if (facet is not Annotation annotation
                || !string.Equals(annotation.Name, Keyword, StringComparison.Ordinal)
                || annotation.Arguments.Count != 1
                || !annotation.Arguments.TryGetValue("0", out var raw)
                || raw is not AnnotationString value) {
                return false;
            }
            text = $"provenance(\"{StructuralExpressionPrinter.EscapeStringLiteral(value.Value)}\")";
            return true;
        }
    }

    private sealed class ProvenanceLibrary : IDomainLibrary {
        public string Id => "provenance";

        public void Register(SessionBuilder builder) =>
            builder.Annotations.Register(new ProvenanceSyntax());
    }

    private sealed class ScopedSyntax(string keyword, FacetTargets targets) : IAnnotationSyntax {
        public string Keyword { get; } = keyword;

        public FacetTargets Targets { get; } = targets;

        public bool TryPrint(Facet facet, out string text) {
            text = null!;
            return false;
        }
    }

    private sealed class ScopedLibrary(string id, IAnnotationSyntax syntax) : IDomainLibrary {
        public string Id { get; } = id;

        public void Register(SessionBuilder builder) =>
            builder.Annotations.Register(syntax);
    }

    private static DomainSession SessionWithSyntax(string id, string keyword, FacetTargets targets) {
        var catalog = new LibraryCatalog()
            .With(new ScopedLibrary(id, new ScopedSyntax(keyword, targets)))
            .WithTargetTypeSystem(CSharpTypeSystem.Shared);
        return DomainSession.ForExtensions([id], catalog);
    }

    private static DomainSession ProvenanceSession() {
        var catalog = new LibraryCatalog()
            .With(new ProvenanceLibrary())
            .WithTargetTypeSystem(CSharpTypeSystem.Shared);
        return DomainSession.ForExtensions(["provenance"], catalog);
    }

    [Test]
    public async Task LibraryRegistration_ThroughPublicContract_RegistersFacetAndTargetScope() {
        var session = ProvenanceSession();

        await Assert.That(session.Annotations.CanAccept("provenance")).IsTrue();
        await Assert.That(session.Annotations.CanAccept("provenance", FacetTargets.DomainType)).IsTrue();
        await Assert.That(session.Annotations.CanAccept("provenance", FacetTargets.Property)).IsTrue();
        await Assert.That(session.Annotations.CanAccept("provenance", FacetTargets.EnumMember)).IsFalse();
        await Assert.That(session.Extensions).Contains("provenance");
    }

    [Test]
    public async Task RegisteredFacet_RoundTripsAndIsPreservedThroughEvolutionAndAnalysis() {
        const string poly = """
            domain ProvenanceTest

            Sample: entity provenance("source") {
              Reading: Number provenance("reading")
            }
            """;
        var session = ProvenanceSession();
        var changes = new PolyDslParser(poly, session).Parse();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(changes, session: session);

        await Assert.That(result.Succeeded).IsTrue()
            .Because(string.Join("; ", result.Analysis.Diagnostics.Select(d => d.Message)));
        var sample = result.Root!.Types.OfType<Entity>().Single();
        var entityFacet = (Annotation)sample.Facets.Single();
        var propertyFacet = (Annotation)sample.Properties.Single().Facets.Single();
        await Assert.That(entityFacet.Name).IsEqualTo("provenance");
        await Assert.That(((AnnotationString)entityFacet.Arguments["0"]).Value).IsEqualTo("source");
        await Assert.That(propertyFacet.Name).IsEqualTo("provenance");
        await Assert.That(((AnnotationString)propertyFacet.Arguments["0"]).Value).IsEqualTo("reading");

        var printed = new DomainDslPrinter(session).Print(result.Root);
        await Assert.That(printed).Contains("Sample: entity provenance(\"source\")");
        await Assert.That(printed).Contains("Reading: Number provenance(\"reading\")");

        var reparsed = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(new PolyDslParser(printed, session).Parse(), session: session);
        await Assert.That(reparsed.Succeeded).IsTrue();
        var roundTripped = reparsed.Root!.Types.OfType<Entity>().Single();
        await Assert.That(roundTripped.Facets.SequenceEqual(sample.Facets)).IsTrue();
        await Assert.That(roundTripped.Properties.Single().Facets.SequenceEqual(sample.Properties.Single().Facets)).IsTrue();
    }

    [Test]
    public async Task RegisteredFacet_PropertyOnlyFacetOnEntity_IsRefusedAtKeyword() {
        const string header = "Sample: entity ";
        var poly = "domain TargetTest\n\n" + header + "propertyOnly(\"x\") {\n  Value: Number\n}\n";
        var session = SessionWithSyntax("property-only", "propertyOnly", FacetTargets.Property);

        var ex = Assert.Throws<GrammarException>(() => new PolyDslParser(poly, session).Parse());

        await Assert.That(ex!.Line).IsEqualTo(3);
        await Assert.That(ex.Column).IsEqualTo(header.Length + 1);
    }

    [Test]
    public async Task RegisteredFacet_DomainTypeOnlyFacetOnProperty_IsRefusedAtKeyword() {
        const string propertyHeader = "  Value: Number ";
        var poly = "domain TargetTest\n\nSample: entity {\n" + propertyHeader + "typeOnly(\"x\")\n}\n";
        var session = SessionWithSyntax("type-only", "typeOnly", FacetTargets.DomainType);

        var ex = Assert.Throws<GrammarException>(() => new PolyDslParser(poly, session).Parse());

        await Assert.That(ex!.Line).IsEqualTo(4);
        await Assert.That(ex.Column).IsEqualTo(propertyHeader.Length + 1);
    }

    [Test]
    public async Task AnnotationRegistry_Register_RefusesNoneAndOutOfRangeTargets() {
        var registry = new AnnotationRegistry();

        await Assert.That(() => registry.Register(new ScopedSyntax("none", FacetTargets.None)))
            .Throws<ArgumentException>();
        await Assert.That(() => registry.Register(new ScopedSyntax("unknown", (FacetTargets)8)))
            .Throws<ArgumentException>();
        await Assert.That(registry.CanAccept("none")).IsFalse();
        await Assert.That(registry.CanAccept("unknown")).IsFalse();

        registry.Register(new ScopedSyntax("valid", FacetTargets.Property));
        await Assert.That(registry.CanAccept("valid", FacetTargets.Property)).IsTrue();
        await Assert.That(registry.CanAccept("valid", FacetTargets.DomainType)).IsFalse();
    }

    [Test]
    public async Task Facets_AreStoredOnlyOnDomainTypesPropertiesAndEnumMembers() {
        await Assert.That(FacetPropertiesOf(typeof(DomainType))).Contains("Facets");
        await Assert.That(FacetPropertiesOf(typeof(Property))).Contains("Facets");
        await Assert.That(FacetPropertiesOf(typeof(EnumType))).Contains("MemberFacets");
        foreach (var forbidden in new[] {
            typeof(Action), typeof(Stage), typeof(Relationship), typeof(RelationshipNavigation), typeof(Domain),
        }) {
            await Assert.That(FacetPropertiesOf(forbidden)).IsEmpty()
                .Because($"{forbidden.Name} carries no facet bag");
        }
    }

    private static List<string> FacetPropertiesOf(Type type) =>
        type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(property => property.Name.Contains("Facet", StringComparison.Ordinal))
            .Select(property => property.Name)
            .ToList();
}

/// <summary>
/// Slice 10 not-understood ledger: a generic front end emits a domain AST without DSL text,
/// records unsupported constructs per member, and the ledger travels as metadata that is never
/// lowered or generated.
/// </summary>
public sealed class NotUnderstoodLedgerSeamTests {
    private sealed class OpaqueFrontEnd(FrontEndChanges changes) : IFrontEnd {
        public FrontEndDocumentResult ParseHeader(string text) =>
            new FrontEndDocument("Imported", [], [], []);

        public FrontEndResolveResult Resolve(
            FrontEndDocument document,
            IReadOnlyList<string> uses,
            IReadOnlyList<string?> versions,
            DomainSession session) => changes;

        public FrontEndLocation? Locate(FrontEndDocument document, string text, string elementPath) => null;
    }

    private static FrontEndChanges EmittedChanges(NotUnderstoodLedger? ledger = null) =>
        new([
            new SetDomainNameChange("Imported"),
            new AddPrimitiveTypeChange("Number", PrimitiveSemantics.Number, []),
            new AddEntityChange("Observation", [
                new Property("Reading", new DomainTypeReference("Number"), [new RangeConstraint(0L, 100L)]),
            ]),
        ]) {
            NotUnderstood = ledger ?? NotUnderstoodLedger.Empty,
        };

    [Test]
    public async Task GenericFrontEnd_LedgerEntry_TravelsAsMetadataAndIsNeverGenerated() {
        var ledger = new NotUnderstoodLedger([
            new NotUnderstoodEntry(
                "Observation.LegacyRule",
                "legacy rule clause",
                "this front end does not understand it",
                new Poly.AbstractSyntax.SourceLocation(4, 7)),
        ]);
        var frontEnd = new OpaqueFrontEnd(EmittedChanges(ledger));
        var compiler = new PolyCompiler(
            TestCatalogs.Core,
            new SessionOptions(TestCatalogs.Core, []),
            frontEnd);

        var compiled = compiler.Compile("opaque source text", "imported.opaque");

        await Assert.That(compiled.Succeeded).IsTrue()
            .Because(string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
        await Assert.That(compiled.Domain!.NotUnderstood.Entries.Count).IsEqualTo(1);
        await Assert.That(compiled.Domain.NotUnderstood.Entries[0]).IsEqualTo(ledger.Entries[0]);
        var emitted = string.Join("\n", compiled.Files.Select(file => file.Source));
        await Assert.That(emitted).Contains("class Observation");
        await Assert.That(emitted).DoesNotContain("LegacyRule")
            .Because("nothing in the ledger is executed or generated");
    }

    [Test]
    public async Task GenericFrontEnd_EmittedContradiction_ReachesAnalysisUnmodified() {
        var changes = new FrontEndChanges([
            new SetDomainNameChange("Imported"),
            new AddPrimitiveTypeChange("Number", PrimitiveSemantics.Number, []),
            new AddEntityChange("Observation", [
                new Property("Reading", new DomainTypeReference("Number"), [new RangeConstraint(10L, 1L)]),
            ]),
        ]);
        var frontEnd = new OpaqueFrontEnd(changes);
        var compiler = new PolyCompiler(
            TestCatalogs.Core,
            new SessionOptions(TestCatalogs.Core, []),
            frontEnd);

        var compiled = compiler.Analyze("not a .poly document at all", "imported.opaque");

        await Assert.That(compiled.Succeeded).IsFalse();
        await Assert.That(compiled.Diagnostics.Any(d =>
            d.IsError && d.Code == DomainModelDiagnosticCodes.ConstraintSatisfiability)).IsTrue()
            .Because("the standard contradiction analysis runs unmodified on a front-end-emitted domain AST");
    }

    [Test]
    public async Task DslFrontEnd_CurrentBehaviour_LeavesLedgerEmpty() {
        var compiled = new PolyCompiler(
            ProductCatalog.Catalog,
            new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile("domain D\nA: entity { N: Number }");

        await Assert.That(compiled.Succeeded).IsTrue();
        await Assert.That(compiled.Domain!.NotUnderstood.IsEmpty).IsTrue();
    }

    [Test]
    public async Task Ledger_ComparesByEntriesInOrder() {
        var entry = new NotUnderstoodEntry("Sample.LegacyRule", "legacy rule clause", "not understood");
        var same = new NotUnderstoodEntry("Sample.LegacyRule", "legacy rule clause", "not understood");
        var different = new NotUnderstoodEntry("Sample.OtherRule", "legacy rule clause", "not understood");

        var first = new NotUnderstoodLedger([entry]);
        var second = new NotUnderstoodLedger([same]);
        var other = new NotUnderstoodLedger([different]);

        await Assert.That(first.Equals(second)).IsTrue();
        await Assert.That(first == second).IsTrue();
        await Assert.That(first != other).IsTrue();
        await Assert.That(first.GetHashCode()).IsEqualTo(second.GetHashCode());
    }

    [Test]
    public async Task Ledger_RejectsBlankMemberFields() {
        await Assert.That(() => new NotUnderstoodLedger([
            new NotUnderstoodEntry(" ", "construct", "reason"),
        ])).Throws<ArgumentException>();
        await Assert.That(() => new NotUnderstoodLedger([
            new NotUnderstoodEntry("Member", "", "reason"),
        ])).Throws<ArgumentException>();
        await Assert.That(() => new NotUnderstoodLedger([
            new NotUnderstoodEntry("Member", "construct", " "),
        ])).Throws<ArgumentException>();
    }

    [Test]
    public async Task NeutralDomain_WithoutCSharpSqlOrDslVocabulary_AnalyzesWithNeutralClrSystem() {
        var catalog = LibraryCatalog.Core.WithTargetTypeSystem(ClrTypeSystem.Shared);
        var session = DomainSession.ForExtensions([], catalog);
        var domain = new Domain("Measurements", [
            new PrimitiveType("Quantity", PrimitiveSemantics.Number, []),
            new Entity("Reading", [
                new Property("Amount", new DomainTypeReference("Quantity"), [new RangeConstraint(0L, 100L)]),
            ], [], [], []),
        ]);

        var analysis = session.Analyze(domain);

        await Assert.That(analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty()
            .Because(string.Join("; ", analysis.Diagnostics.Select(d => d.Message)));
    }
}
