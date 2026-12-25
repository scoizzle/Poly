using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Queries;
using Poly.Extensions.Dsl;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Analysis;

public class PrefixedIdValidationTests {
    private static IReadOnlyList<string> ErrorCodes(string poly) =>
        [.. EvolvedDomain.ErrorsOf(poly).Select(d => d.Code ?? "")];

    [Test]
    public async Task Prefixed_OnNonTextProperty_ReportsTypeCompatibilityError() {
        var codes = ErrorCodes("""
            domain Ids
            Item: entity {
              Count: Number prefixed("p_")
            }
            """);

        await Assert.That(codes).Contains(DomainModelDiagnosticCodes.SemanticTypeCompatibility);
    }

    [Test]
    public async Task Prefixed_OnEnumProperty_ReportsTypeCompatibilityError() {
        var codes = ErrorCodes("""
            domain Ids
            Color: enum { Red, Green }
            Item: entity {
              Id: Color prefixed("p_")
            }
            """);

        await Assert.That(codes).Contains(DomainModelDiagnosticCodes.SemanticTypeCompatibility);
    }

    [Test]
    public async Task Prefixed_WithLengthTheMintedValueCannotMeet_ReportsSatisfiabilityError() {
        var codes = ErrorCodes("""
            domain Ids
            Item: entity {
              Id: Text length(1, 10) prefixed("item_")
            }
            """);

        await Assert.That(codes).Contains(DomainModelDiagnosticCodes.ConstraintSatisfiability);
    }

    [Test]
    public async Task Prefixed_WithLengthThatAdmitsTheMintedValue_IsClean() {
        const string Poly = """
            domain Ids
            Item: entity {
              Id: Text length(1, 100) prefixed("item_")
            }
            """;
        var changes = new PolyDslParser(Poly).Parse();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(changes);
        var errorCodes = result.Analysis.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.Code ?? "")
            .ToList();

        await Assert.That(errorCodes).IsEmpty();
    }

    [Test]
    public async Task Prefixed_WithPattern_ReportsConstraintSatisfiabilityError() {
        var codes = ErrorCodes("""
            domain Ids
            Item: entity {
              Id: Text prefixed("p_") pattern("^p_[0-9a-f]+$")
            }
            """);

        await Assert.That(codes).Contains(DomainModelDiagnosticCodes.ConstraintSatisfiability);
    }

    [Test]
    public async Task Prefixed_AssignedByInitialStageEntry_ReportsConstraintSatisfiabilityError() {
        var codes = ErrorCodes("""
            domain Ids
            Item: entity {
              Id: Text prefixed("p_")
              Label: Text
              Open: stage {
                entry { assign Id to "fixed" }
              }
            }
            """);

        await Assert.That(codes).Contains(DomainModelDiagnosticCodes.ConstraintSatisfiability);
    }

    [Test]
    public async Task Prefixed_AssignedByAction_ReportsEffectBindingError() {
        var codes = ErrorCodes("""
            domain Ids
            Item: entity {
              Id: Text prefixed("p_")
              Rename: action (v: Text) { assign Id to v }
            }
            """);

        await Assert.That(codes).Contains(DomainModelDiagnosticCodes.EffectBinding);
    }

    [Test]
    public async Task Prefixed_WithDefault_ReportsConstraintSatisfiabilityError() {
        var codes = ErrorCodes("""
            domain Ids
            Item: entity {
              Id: Text prefixed("p_") default("x")
            }
            """);

        await Assert.That(codes).Contains(DomainModelDiagnosticCodes.ConstraintSatisfiability);
    }

    [Test]
    public async Task Prefixed_WithOptional_ReportsConstraintSatisfiabilityError() {
        var codes = ErrorCodes("""
            domain Ids
            Item: entity {
              Id: Text prefixed("p_") optional
            }
            """);

        await Assert.That(codes).Contains(DomainModelDiagnosticCodes.ConstraintSatisfiability);
    }

    [Test]
    public async Task Prefixed_SuppliedByCreateInInitializer_ReportsEffectBindingError() {
        var codes = ErrorCodes("""
            domain Ids
            Box: entity {
              items: many Item
              Add: action {
                create in items { Id: "x" Label: "a" }
              }
            }
            Item: entity {
              Id: Text prefixed("p_")
              Label: Text
            }
            """);

        await Assert.That(codes).Contains(DomainModelDiagnosticCodes.EffectBinding);
    }

    [Test]
    public async Task Prefixed_SuppliedByCreateInitializer_ReportsEffectBindingError() {
        var codes = ErrorCodes("""
            domain Ids
            Host: entity {
              Make: action {
                create Item { Id: "x" Label: "a" }
              }
            }
            Item: entity {
              Id: Text prefixed("p_")
              Label: Text
            }
            """);

        await Assert.That(codes).Contains(DomainModelDiagnosticCodes.EffectBinding);
    }

    [Test]
    public async Task Prefixed_OmittedByCreateIn_IsCleanAndNotMissingRequired() {
        const string Poly = """
            domain Ids
            Box: entity {
              items: many Item
              Add: action (label: Text) {
                create in items { Label: label }
              }
            }
            Item: entity {
              Id: Text prefixed("p_")
              Label: Text
            }
            """;
        var changes = new PolyDslParser(Poly).Parse();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(changes);
        var errorCodes = result.Analysis.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.Code ?? "")
            .ToList();

        await Assert.That(errorCodes).DoesNotContain(DomainModelDiagnosticCodes.CreateMissingRequiredProperty);
        await Assert.That(errorCodes).IsEmpty();
    }

    [Test]
    public async Task DeadQueries_ExcludePrefixedPropertyEvenWhenOptional() {
        const string poly = """
            domain Ids
            Item: entity {
              Id: Text prefixed("p_")
            }
            """;
        var changes = new PolyDslParser(poly).Parse();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(changes);
        var item = result.Root!.Types.OfType<Entity>().Single(e => e.Name == "Item");
        var property = item.Properties.Single();
        var manual = result.Root with {
            Types = [.. result.Root.Types.Select(t => t is Entity e && e.Name == "Item"
                ? e with { Properties = [property with { Constraints = [new PrefixedConstraint("p_"), new OptionalConstraint()] }] }
                : t)]
        };

        var report = DomainDeadQueries.Analyze(manual);

        await Assert.That(report.NeverAssignedProperties.Any(i => i.Property == "Id")).IsFalse();
    }
}
