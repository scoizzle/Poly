using Poly.Compilation;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// #604 L-22b, owner ruling on #683: a public entity may navigate to an entity that is internal to the domain
/// (the navigation prints internal and the pack maps it explicitly). <c>DMCON019</c> now covers an
/// entity-typed property of a public entity and a many-to-many navigation to an internal entity (until L-22d). An internal entity may navigate anywhere.
/// </summary>
public sealed class PublicNavigationClosureTests {
    private static IReadOnlyList<Diagnostic> AllErrors(string dsl) =>
        new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(new PolyDslParser(dsl).Parse())
            .Analysis.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();

    private static IReadOnlyList<Diagnostic> Errors(string dsl) =>
        AllErrors(dsl).Where(d => d.Code == "DMCON019").ToList();

    [Test]
    public async Task Analyze_WhenPublicEntityHasManyNavToInternalEntity_ProducesNoDiagnostic() {
        var errors = AllErrors("""
            domain Test

            Line: entity {
              Qty: Number default(1)
            }

            Order: public entity {
              Total: Number default(0)
              lines: many Line
            }
            """);

        await Assert.That(errors.Count(d => d.Code == "DMCON019")).IsEqualTo(0);
        await Assert.That(errors.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Analyze_WhenPublicEntityHasSingularNavToInternalEntity_ProducesNoDiagnostic() {
        var errors = AllErrors("""
            domain Test

            Owner: entity {
              Name: Text
            }

            Pet: public entity {
              Name: Text
              owner: Owner
            }
            """);

        await Assert.That(errors.Count(d => d.Code == "DMCON019")).IsEqualTo(0);
        await Assert.That(errors.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Analyze_WhenInternalEntityNavigatesToInternalEntity_IsClean() {
        await Assert.That(Errors("""
            domain Test

            Line: entity {
              Qty: Number default(1)
            }

            Order: entity {
              lines: many Line
            }
            """)).IsEmpty();
    }

    [Test]
    public async Task Analyze_WhenPublicEntityNavigatesToPublicEntity_IsClean() {
        await Assert.That(Errors("""
            domain Test

            Line: public entity {
              Qty: Number default(1)
            }

            Order: public entity {
              lines: many Line
            }
            """)).IsEmpty();
    }

    [Test]
    public async Task Analyze_WhenInternalEntityNavigatesToPublicEntity_IsClean() {
        await Assert.That(Errors("""
            domain Test

            Line: public entity {
              Qty: Number default(1)
            }

            Order: entity {
              lines: many Line
            }
            """)).IsEmpty();
    }

    // R3 (#683 ruling): a public entity member of a value type cannot reach the printer. Stored state typed by
    // a domain value type is DMSTR006 for any visibility, so DomainAccess.Demote's value-type arm never turns a
    // persisted property internal (no silent-loss shape exists).
    [Test]
    [Arguments("Money: value {")]
    [Arguments("Money: public value {")]
    public async Task Analyze_WhenPublicEntityPropertyIsValueType_IsRejectedAsDMSTR006(string valueHeader) {
        var diagnostics = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(new PolyDslParser($$"""
                domain Test

                {{valueHeader}}
                  Amount: Number
                }

                Order: public entity {
                  Price: Money
                }
                """).Parse())
            .Analysis.Diagnostics;

        await Assert.That(diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error && d.Code == "DMSTR006")).IsTrue();
    }

    // F2 (fix round 1): an entity-typed PROPERTY built through the model API (the DSL reads one as a
    // navigation) reached the printer as CS0053. DMCON019 covers it, positioned on the property.
    [Test]
    public async Task Analyze_WhenPublicEntityHasEntityTypedProperty_ReportsDMCON019OnTheProperty() {
        var owner = new Entity("Owner", [], [], [], []);
        var pet = new Entity("Pet", [new Property("Owner", new DomainTypeReference("Owner"), [])], [], [], [])
            with { Visibility = Visibility.Public };
        var errors = TestCatalogs.Analyze(new Domain("T", [owner, pet])).Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error && d.Code == "DMCON019")
            .ToList();

        await Assert.That(errors.Count).IsEqualTo(1);
        await Assert.That(errors[0].Node is Property { Name: "Owner" }).IsTrue();
        await Assert.That(errors[0].Message).Contains("property 'Owner'");
    }

    // F3 (fix round 1), reshaped by L-22b: with the navigation arm gone the stage group is reported only by the
    // group check, DMCON002, once, on the copy that returns the internal entity. Group coverage also lives in
    // PublicSurfaceClosureTests.PublicStageGroup_*.
    [Test]
    public async Task Analyze_WhenPublicStageGroupVariantReturnsInternalEntity_ReportsDMCON002OnTheCopy() {
        var errors = AllErrors("""
            domain Test

            Receipt: entity {
              Code: Text
            }

            Order: public entity {
              receipts: many Receipt
              A: stage {
                Close: public action { transition to B }
              }
              B: stage {
                Close: action -> Receipt {
                  create in receipts { Code: "x" }
                }
              }
            }
            """);

        await Assert.That(errors.Count(d => d.Code == "DMCON019")).IsEqualTo(0);
        var group = errors.Where(d => d.Code == "DMCON002").ToList();
        await Assert.That(group.Count).IsEqualTo(1);
        await Assert.That(group[0].Node is Poly.DomainModeling.Ontology.Action { Name: "Close" }).IsTrue();
        await Assert.That(group[0].Message).Contains("Receipt");
    }

    [Test]
    public async Task Analyze_WhenPublicEntityHasInternalActionReturningInternalEntity_IsClean() {
        await Assert.That(AllErrors("""
            domain Test

            Receipt: entity {
              Code: Text
            }

            Order: public entity {
              receipts: many Receipt
              Close: action -> Receipt {
                create in receipts { Code: "x" }
              }
            }
            """)).IsEmpty();
    }

    // F4 (fix round 1), reshaped by L-22b: the navigation that used to be DMCON019 now compiles clean.
    [Test]
    public async Task Poly_WhenPublicEntityNavigatesToInternalEntity_CompilesClean() {
        const string Dsl = """
            domain Test

            Line: entity {
              Qty: Number default(1)
            }

            Order: public entity {
              Total: Number default(0)
              lines: many Line
            }
            """;

        var result = new PolyCompiler(ProductCatalog.Catalog, new SessionOptions(ProductCatalog.Catalog, ProductCatalog.AuthoringSeed))
            .Compile(Dsl, "n.poly");

        await Assert.That(result.Diagnostics.Count(d => d.Code == "DMCON019")).IsEqualTo(0);
        await Assert.That(result.Succeeded).IsTrue();
    }

    // L-22d (#807): the navigation prints internal on a public owner (`DomainAccess.NavigationAccess`), so a
    // many-to-many to an internal entity exposes nothing of that entity's shape. The one-to-many case above is
    // accepted for the same reason, and this shape is the same fact.
    [Test]
    public async Task Analyze_WhenPublicEntityHasManyToManyNavToInternalEntity_IsNotReported() {
        var item = new Entity("Item", [], [], [], []);
        var order = new Entity("Order", [], [], [], []) with { Visibility = Visibility.Public };
        var navigation = new Relationship(
            "items", new DomainTypeReference("Order"), new DomainTypeReference("Item"),
            RelationshipCardinality.ManyToMany, []);
        var domain = DomainTestFactory.Create("T", [item, order], [navigation]);

        await Assert.That(TestCatalogs.Analyze(domain).Diagnostics
            .Count(d => d.Code == "DMCON019")).IsEqualTo(0);
    }

    // L-22d (#807): the many-to-many arm of DMCON019 is gone. The shape that replaces it — accepted, and mapped as
    // an EF skip navigation — is Analyze_WhenPublicEntityHasManyToManyNavToInternalEntity_IsNotReported above, and
    // ManyToManySkipNavigationTests proves the mapping and the booted model.

    [Test]
    public async Task Analyze_WhenInternalEntityHasManyToManyNavToInternalEntity_IsNotReported() {
        var item = new Entity("Item", [], [], [], []);
        var order = new Entity("Order", [], [], [], []);
        var navigation = new Relationship(
            "items", new DomainTypeReference("Order"), new DomainTypeReference("Item"),
            RelationshipCardinality.ManyToMany, []);
        var domain = DomainTestFactory.Create("T", [item, order], [navigation]);

        await Assert.That(TestCatalogs.Analyze(domain).Diagnostics
            .Count(d => d.Code == "DMCON019")).IsEqualTo(0);
    }

    [Test]
    [Arguments(true, true)]
    [Arguments(false, true)]
    public async Task Analyze_WhenManyToManyNavTargetsPublicEntity_IsNotReported(bool ownerPublic, bool targetPublic) {
        var item = new Entity("Item", [], [], [], []) with { Visibility = targetPublic ? Visibility.Public : Visibility.Internal };
        var order = new Entity("Order", [], [], [], []) with { Visibility = ownerPublic ? Visibility.Public : Visibility.Internal };
        var navigation = new Relationship(
            "items", new DomainTypeReference("Order"), new DomainTypeReference("Item"),
            RelationshipCardinality.ManyToMany, []);
        var domain = DomainTestFactory.Create("T", [item, order], [navigation]);

        await Assert.That(TestCatalogs.Analyze(domain).Diagnostics
            .Count(d => d.Code == "DMCON019")).IsEqualTo(0);
    }

    // P3: an enum has no visibility mark and is always public, so an enum-typed property on a public entity
    // is not a finding.
    [Test]
    public async Task Analyze_WhenPublicEntityPropertyIsEnum_IsClean() {
        await Assert.That(Errors("""
            domain Test

            Tier: enum { Gold, Silver }

            Member: public entity {
              Level: Tier
            }
            """)).IsEmpty();
    }
}