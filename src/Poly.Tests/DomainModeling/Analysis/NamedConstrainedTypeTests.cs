using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.ContractFill;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Contract;
using Poly.Extensions.Dsl;
using Poly.Grammar;
using Poly.Tests.TestHelpers;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// Slice 1 of #1807: named constrained scalar types and property-coupled scalar type
/// references in the domain model, DSL, normalization, diagnostics and shared contracts.
/// </summary>
public sealed class NamedConstrainedTypeTests {
    private static Domain Parse(string poly) => EvolvedDomain.FromDsl(poly).Domain;

    private static IReadOnlyList<Diagnostic> ErrorsOf(string poly) => EvolvedDomain.ErrorsOf(poly);

    private static Entity EntityNamed(Domain domain, string name) =>
        domain.Types.OfType<Entity>().Single(e => e.Name == name);

    private static Property PropertyNamed(Domain domain, string entity, string property) =>
        EntityNamed(domain, entity).Properties.Single(p => p.Name == property);

    private static string Print(Domain domain) => new DomainDslPrinter().Print(domain);

    [Test]
    public async Task NamedTypeAndPropertyReferences_ParsePrintRoundTrip() {
        var input = """
            domain Billing

            ProjectCode: Text length(1, 256)
            PublicCode: public Text length(2, 12)

            Project: entity {
              Code: ProjectCode
              Name: Text length(1, 64)
              Copy: Project.Name
              PublicCopy: PublicCode
            }

            Record: value {
              Code: Project.Code
              Label: ProjectCode
            }

            Echo: function (c: ProjectCode) -> ProjectCode = c
            """;
        var domain = Parse(input);
        var printed = Print(domain);
        var reparsed = Parse(printed);
        await Assert.That(Print(reparsed)).IsEqualTo(printed);
        await Assert.That(printed).Contains("ProjectCode: Text length(1, 256)");
        await Assert.That(printed).Contains("PublicCode: public Text length(2, 12)");
        await Assert.That(printed).Contains("Code: ProjectCode");
        await Assert.That(printed).Contains("Copy: Project.Name");
        await Assert.That(printed).Contains("Code: Project.Code");
        await Assert.That(printed).Contains("Echo: function (c: ProjectCode) -> ProjectCode");
    }

    [Test]
    public async Task PropertyReference_InheritsValueFacetsButNotSlotFacets() {
        var domain = Parse("""
            domain Billing
            uses persistence
            Project: entity {
              Name: Text unique length(1, 40) pattern("[A-Z]+") equals("ABC")
              Amount: Number range(0, 10)
              Note: Text optional default("x")
              Id: Text prefixed("p_")
              Alias: Project.Name length(2, 20)
              AliasAmount: Project.Amount range(2, 5)
              AliasNote: Project.Note
              AliasId: Project.Id
            }
            """);
        var alias = PropertyNamed(domain, "Project", "Alias");
        await Assert.That(alias.Type.TypeName).IsEqualTo("Text");
        await Assert.That(alias.Type.ReferenceOwner).IsEqualTo("Project");
        await Assert.That(alias.Type.ReferenceMember).IsEqualTo("Name");
        await Assert.That(alias.Constraints.OfType<UniqueConstraint>().Count).IsEqualTo(0);
        var length = alias.Constraints.OfType<LengthConstraint>().Single();
        await Assert.That((length.MinLength, length.MaxLength)).IsEqualTo((2, 20));
        await Assert.That(alias.Constraints.OfType<PatternConstraint>().Single().Pattern).IsEqualTo("[A-Z]+");
        await Assert.That(alias.Constraints.OfType<EqualityConstraint>().Single().ExpectedValue).IsEqualTo("ABC");
        await Assert.That(alias.DeclaredConstraints!.OfType<LengthConstraint>().Single().MaxLength).IsEqualTo(20);

        var amount = PropertyNamed(domain, "Project", "AliasAmount");
        var range = amount.Constraints.OfType<RangeConstraint>().Single();
        await Assert.That((range.Minimum, range.Maximum)).IsEqualTo((2L, 5L));

        var note = PropertyNamed(domain, "Project", "AliasNote");
        await Assert.That(note.Constraints.OfType<OptionalConstraint>().Count).IsEqualTo(0);
        await Assert.That(note.Constraints.OfType<DefaultValueConstraint>().Count).IsEqualTo(0);
        var id = PropertyNamed(domain, "Project", "AliasId");
        await Assert.That(id.Constraints.OfType<PrefixedConstraint>().Count).IsEqualTo(0);
    }

    [Test]
    public async Task PropertyReference_BoundCheck_IsIndependentOfDeclarationOrder() {
        const string forward = """
            domain Probe
            Line: entity { Q: Order.Qty range(0, 2.5) }
            Order: entity { Qty: Number }
            """;
        const string backward = """
            domain Probe
            Order: entity { Qty: Number }
            Line: entity { Q: Order.Qty range(0, 2.5) }
            """;
        var forwardError = Assert.Throws<GrammarException>(() => new PolyDslParser(forward).Parse())!;
        var backwardError = Assert.Throws<GrammarException>(() => new PolyDslParser(backward).Parse())!;

        await Assert.That(forwardError.Detail).IsEqualTo("Fractional bound '2.5' is not legal on Number. Use Decimal.");
        await Assert.That(forwardError.Detail).IsEqualTo(backwardError.Detail);
    }

    [Test]
    public async Task NamedType_ChainsAndIntersectsLocalConstraints() {
        var domain = Parse("""
            domain Billing
            BaseCode: Text length(1, 40)
            ShortCode: BaseCode length(2, 12) pattern("[A-Z]+")
            Project: entity {
              Code: ShortCode length(3, 10)
            }
            """);
        var prop = PropertyNamed(domain, "Project", "Code");
        await Assert.That(prop.Type.TypeName).IsEqualTo("Text");
        await Assert.That(prop.Type.NamedType).IsEqualTo("ShortCode");
        var length = prop.Constraints.OfType<LengthConstraint>().Single();
        await Assert.That((length.MinLength, length.MaxLength)).IsEqualTo((3, 10));
        await Assert.That(prop.Constraints.OfType<PatternConstraint>().Single().Pattern).IsEqualTo("[A-Z]+");
        var shortCode = domain.Types.OfType<NamedConstrainedType>().Single(t => t.Name == "ShortCode");
        await Assert.That(shortCode.BaseType.TypeName).IsEqualTo("Text");
        await Assert.That(shortCode.BaseType.NamedType).IsEqualTo("BaseCode");
    }

    [Test]
    public async Task DifferentPatterns_CoexistAsConjunction() {
        var domain = Parse("""
            domain Billing
            Project: entity {
              Name: Text pattern("[A-Z]+")
              Label: Project.Name pattern("[A-Z]{1,4}")
            }
            """);
        var patterns = PropertyNamed(domain, "Project", "Label").Constraints.OfType<PatternConstraint>()
            .Select(p => p.Pattern).ToList();
        await Assert.That(patterns).IsEquivalentTo(["[A-Z]+", "[A-Z]{1,4}"]);
    }

    [Test]
    public async Task ProvablyEmptyIntersection_ReportsDmtype003() {
        var errors = ErrorsOf("""
            domain Billing
            Project: entity {
              Name: Text length(1, 5)
              Narrow: Project.Name length(10, 20)
            }
            """);
        await Assert.That(errors.Any(d => d.Code == DomainModelDiagnosticCodes.UnsatisfiableTypeConstraints)).IsTrue();
    }

    [Test]
    public async Task PropertyReferenceCycle_ReportsDmtype002WithPath() {
        var errors = ErrorsOf("""
            domain Billing
            A: entity {
              x: B.y
            }
            B: entity {
              y: A.x
            }
            """);
        var cycle = errors.Where(d => d.Code == DomainModelDiagnosticCodes.TypeReferenceCycle).ToList();
        await Assert.That(cycle).IsNotEmpty();
        await Assert.That(cycle.Any(d => d.Message.Contains("A.x") && d.Message.Contains("B.y"))).IsTrue();
    }

    [Test]
    public async Task NamedTypeCycle_ReportsDmtype002WithPath() {
        var errors = ErrorsOf("""
            domain Billing
            A: B
            B: A
            Project: entity { Code: A }
            """);
        var cycle = errors.Where(d => d.Code == DomainModelDiagnosticCodes.TypeReferenceCycle).ToList();
        await Assert.That(cycle).IsNotEmpty();
        await Assert.That(cycle.Any(d => d.Message.Contains("A") && d.Message.Contains("B"))).IsTrue();
    }

    [Test]
    public async Task UnknownOrInvalidPropertyReferenceTarget_ReportsDmtype001() {
        var errors = ErrorsOf("""
            domain Billing
            BadBase: Other
            Owner: entity {
              MissingRef: Owner.Missing
              NavRef: Owner.Child
              BadValue: BadBase
              Child: Other optional
            }
            Other: entity {
              Value: Text
            }
            """);
        var invalid = errors.Where(d => d.Code == DomainModelDiagnosticCodes.InvalidTypeReference).ToList();
        await Assert.That(invalid.Count).IsGreaterThanOrEqualTo(3);
    }

    [Test]
    public async Task InvalidNamedTypeFacets_ReportDmtype004() {
        var errors = ErrorsOf("""
            domain Billing
            BadCode: Text optional unique prefixed("p_") default("x") length(1, 10)
            Project: entity { Code: BadCode }
            """);
        var invalid = errors.Where(d => d.Code == DomainModelDiagnosticCodes.InvalidTypeFacet).ToList();
        await Assert.That(invalid.Count).IsEqualTo(4);
    }

    [Test]
    public async Task ActionParameter_ReferenceTypeInheritsAndAddsLocalConstraints() {
        var domain = Parse("""
            domain Billing
            Project: entity {
              Name: Text length(1, 10) pattern("[A-Z ]+")
              Rename: action (nameText: Project.Name length(1, 5), inherited: Project.Name) {
                assign Name to nameText
              }
            }
            """);
        var action = EntityNamed(domain, "Project").Actions.Single(a => a.Name == "Rename");
        var nameText = action.Parameters.Single(p => p.Name == "nameText");
        await Assert.That(nameText.Type.TypeName).IsEqualTo("Text");
        await Assert.That(nameText.Type.ReferenceOwner).IsEqualTo("Project");
        var length = nameText.Constraints.OfType<LengthConstraint>().Single();
        await Assert.That((length.MinLength, length.MaxLength)).IsEqualTo((1, 5));
        await Assert.That(nameText.Constraints.OfType<PatternConstraint>().Single().Pattern).IsEqualTo("[A-Z ]+");
        await Assert.That(nameText.DeclaredConstraints!.OfType<LengthConstraint>().Single().MaxLength).IsEqualTo(5);
        await Assert.That(nameText.DeclaredConstraints!.OfType<PatternConstraint>().Count).IsEqualTo(0);

        var inherited = action.Parameters.Single(p => p.Name == "inherited");
        await Assert.That(inherited.Constraints.OfType<LengthConstraint>().Single().MaxLength).IsEqualTo(10);
        await Assert.That(inherited.Constraints.OfType<PatternConstraint>().Count).IsEqualTo(1);
        await Assert.That(inherited.DeclaredConstraints!.Count).IsEqualTo(0);

        var printed = Print(domain);
        await Assert.That(printed).Contains("nameText: Project.Name length(1, 5)");
        await Assert.That(printed).Contains("inherited: Project.Name)");
        var reparsed = Parse(printed);
        await Assert.That(Print(reparsed)).IsEqualTo(printed);
    }

    [Test]
    public async Task PrefixedAgainstInheritedLength_ReportsExistingConstraintDiagnostic() {
        var errors = ErrorsOf("""
            domain Billing
            LongName: Text length(1, 10)
            Project: entity {
              Id: LongName prefixed("p_")
            }
            """);
        await Assert.That(errors.Any(d => d.Code == DomainModelDiagnosticCodes.ConstraintSatisfiability)).IsTrue();
    }

    private static Domain Producer(
        string range = "range(0, 1000)",
        string namedType = "ProjectCode: public Text length(2, 12) pattern(\"[A-Z]+\")") =>
        Parse($$"""
            domain billing
            {{namedType}}
            Ledger: public entity {
              Total: Number {{range}}
              Good: Boolean
              Post: public action (project: ProjectCode, amount: Number) { }
            }
            """);

    private sealed class SurfaceLibrary(string id, ImportedContract surface) : IDomainLibrary {
        public string Id => id;
        public void Register(SessionBuilder builder) =>
            builder.AddContract(surface, ContractContributions.NoBodies);
    }

    private static EvolutionResult EvolveConsumer(string poly, ImportedContract surface) {
        var library = new SurfaceLibrary("billing", surface);
        var catalog = TestCatalogs.Core.With(library);
        var tree = DslSyntaxTree.Parse(poly);
        var session = DomainSession.Create(tree.Uses, SessionOptions.Bare(catalog));
        var changes = new DomainResolver(tree, session).Resolve();
        return new DomainEvolution(TestCatalogs.Core, new Domain("_", [])).ApplyAndAnalyze(changes, session: session);
    }

    [Test]
    public async Task CrossDomain_PropertyReferenceAndNamedType_ResolveFromContractFacts() {
        var surface = new InternalDomainProducer().Produce(Producer());
        var result = EvolveConsumer("""
            domain consumer
            uses billing

            Order: entity {
              LedgerTotal: Ledger.Total
              LocalCode: ProjectCode
            }
            """, surface);
        await Assert.That(result.Analysis.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();
        var domain = result.Root!;
        var total = PropertyNamed(domain, "Order", "LedgerTotal");
        await Assert.That(total.Type.TypeName).IsEqualTo("Number");
        await Assert.That(total.Type.ReferenceOwner).IsEqualTo("Ledger");
        await Assert.That(total.Type.ReferenceMember).IsEqualTo("Total");
        var range = total.Constraints.OfType<RangeConstraint>().Single();
        await Assert.That((range.Minimum, range.Maximum)).IsEqualTo((0L, 1000L));

        var code = PropertyNamed(domain, "Order", "LocalCode");
        await Assert.That(code.Type.TypeName).IsEqualTo("Text");
        await Assert.That(code.Type.NamedType).IsEqualTo("ProjectCode");
        await Assert.That(code.Constraints.OfType<LengthConstraint>().Single().MaxLength).IsEqualTo(12);
        await Assert.That(code.Constraints.OfType<PatternConstraint>().Single().Pattern).IsEqualTo("[A-Z]+");
    }

    [Test]
    public async Task CrossDomain_UnexportedFieldOrMissingFacts_ReportsDmtype005() {
        var produced = new InternalDomainProducer().Produce(Producer());
        var surface = produced with {
            Entities = ["Ledger"],
            EntitySurfaces = [],
        };
        var result = EvolveConsumer("""
            domain consumer
            uses billing
            Order: entity { Total: Ledger.Total }
            """, surface);
        var errors = result.Analysis.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error
                && d.Code == DomainModelDiagnosticCodes.UnexportedContractTypeReference)
            .ToList();
        await Assert.That(errors.Count).IsEqualTo(1);
    }

    [Test]
    public async Task CrossDomain_MissingFieldFacts_FailsClosedDmtype005() {
        var produced = new InternalDomainProducer().Produce(Producer());
        var surface = produced with {
            EntitySurfaces = [
                .. produced.EntitySurfaces.Select(s => s with {
                    Fields = [.. s.Fields.Select(f => f.Name == "Total" ? f with { Field = null } : f)],
                }),
            ],
        };
        var result = EvolveConsumer("""
            domain consumer
            uses billing
            Order: entity { Total: Ledger.Total }
            """, surface);
        await Assert.That(result.Analysis.Diagnostics.Any(d =>
            d.Code == DomainModelDiagnosticCodes.UnexportedContractTypeReference)).IsTrue();
    }

    [Test]
    public async Task ContractFingerprint_ChangesWithEntityFieldFacetsAndNamedTypes() {
        var baseSurface = new InternalDomainProducer().Produce(Producer());
        var changedField = new InternalDomainProducer().Produce(Producer(range: "range(0, 10)"));
        var changedNamed = new InternalDomainProducer().Produce(Producer(namedType: "ProjectCode: public Text length(2, 20) pattern(\"[A-Z]+\")"));
        await Assert.That(changedField.Fingerprint).IsNotEqualTo(baseSurface.Fingerprint);
        await Assert.That(changedNamed.Fingerprint).IsNotEqualTo(baseSurface.Fingerprint);
    }

    [Test]
    public async Task Producer_ExportsPublicNamedTypesAndActionParameters() {
        var surface = new InternalDomainProducer().Produce(Producer());
        await Assert.That(surface.NamedTypes.Select(n => n.Name)).Contains("ProjectCode");
        var named = surface.NamedTypes.Single(n => n.Name == "ProjectCode");
        await Assert.That(named.BaseTypeName).IsEqualTo("Text");
        await Assert.That(named.Field.MinLength).IsEqualTo(2);
        await Assert.That(named.Field.Bounds.Length).IsEqualTo(12);
        await Assert.That(named.Field.Patterns).IsEquivalentTo(["[A-Z]+"]);
        var action = surface.EntitySurfaces.Single(s => s.Entity == "Ledger").Actions.Single(a => a.Name == "Post");
        await Assert.That(action.Parameters.Single(p => p.Name == "project").TypeName).IsEqualTo("ProjectCode");
    }
}