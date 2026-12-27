using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Libraries.Temporal;
using Poly.Extensions.CSharp;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// A4: bare names in create-initializer slots bind to the action owner on both hosts, an ambiguous
/// parameter/member name is a positioned compile error, and <c>x == x</c> is a lint warning.
/// </summary>
public sealed class A4CreateInitializerBindingTests {
    [Test]
    public async Task CreateInitializer_BareNameResolvesToActionOwner_OnBothHosts() {
        const string dsl = """
            domain Test
            Creator: entity {
              Amount: Number
              Make: action { create Item { Amount: Amount } }
            }
            Item: entity {
              Amount: Number
            }
            """;
        var (domain, analysis) = EvolvedDomain.FromDsl(dsl);
        var source = new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean()));
        await Assert.That(source).Contains("Item.Create(this.Amount)");

        var (_, _, exec) = EvolvedDomain.Executable(dsl);
        var creator = exec.Create("Creator", new Dictionary<string, object?> { ["Amount"] = 7L }).Instance!;
        var made = exec.Invoke(creator, "Make");
        await Assert.That(made.Succeeded).IsTrue().Because(made.Error ?? "");
        await Assert.That(made.CreatedChildren.Count).IsEqualTo(1);
        await Assert.That(made.CreatedChildren[0].Bag["Amount"]).IsEqualTo(7L);
    }

    [Test]
    public async Task CreateInitializer_ParameterAndOwnerMember_IsAmbiguousCompileError() {
        const string dsl = """
            domain Test
            Creator: entity {
              Amount: Number
              Make(Amount: Number): action { create Item { Amount: Amount } }
            }
            Item: entity {
              Amount: Number
            }
            """;
        var errors = EvolvedDomain.ErrorsOf(dsl);
        var ambiguity = errors.Where(diagnostic => diagnostic.Code == DomainModelDiagnosticCodes.AmbiguousGuardName).ToList();
        await Assert.That(ambiguity).HasSingleItem();
        await Assert.That(ambiguity[0].Node).IsTypeOf<Poly.DomainModeling.Ontology.PropertyAccess>();
        await Assert.That(((Poly.DomainModeling.Ontology.PropertyAccess)ambiguity[0].Node).Name).IsEqualTo("Amount");
        await Assert.That(errors.Any(diagnostic =>
            diagnostic.Code == DomainModelDiagnosticCodes.SemanticReferenceResolution)).IsFalse();
    }

    [Test]
    public async Task Comparison_SameExpressionOnBothSides_IsDmsem009Warning() {
        var (_, analysis) = EvolvedDomain.FromDsl("""
            domain Test
            Item: entity {
              Amount: Number
              Same: policy { Amount == Amount }
              Different: policy { Amount != 1 }
            }
            """);
        var warnings = analysis.Diagnostics
            .Where(diagnostic => diagnostic.Code == DomainModelDiagnosticCodes.SelfComparison
                && diagnostic.Severity == DiagnosticSeverity.Warning)
            .ToList();
        await Assert.That(warnings).HasSingleItem();
        await Assert.That(warnings[0].Node).IsTypeOf<Poly.DomainModeling.Ontology.Comparison>();
    }

    [Test]
    public async Task Comparison_UnprintableLibraryOperands_AreNotDmsem009SelfComparison() {
        static DateOperation DateOp() => new(
            DomainExpression.Property("DueDate"),
            DomainExpression.Property("Offset"),
            DateOperationKind.AddDays);
        var entity = new Entity(
            "Item",
            [
                new Property("DueDate", new DomainTypeReference("DateTime"), []),
                new Property("Offset", new DomainTypeReference("Number"), []),
            ],
            [],
            [new Policy("Same", new Comparison(DateOp(), DateOp(), ComparisonKind.Equal))],
            []);
        var domain = DomainTestFactory.Create("Test", [entity]);
        var analysis = TestCatalogs.Analyze(domain);
        var warnings = analysis.Diagnostics
            .Where(diagnostic => diagnostic.Code == DomainModelDiagnosticCodes.SelfComparison)
            .ToList();
        await Assert.That(warnings).IsEmpty();
    }

    [Test]
    public async Task QuantifierBodyBareName_DoesNotCollideWithOwnerMemberAndParameterAsDmsem007() {
        var (_, analysis) = EvolvedDomain.FromDsl("""
            domain QuantifierNames
            Owner: entity {
              Flag: Boolean default(false)
              Children: many Child
              Make(Flag: Boolean): action {
                create Record { HasFlag: any Children where Flag }
              }
            }
            Child: entity {
              Flag: Boolean default(false)
              parent: Owner
            }
            Record: entity {
              HasFlag: Boolean default(false)
            }
            """);
        var ambiguity = analysis.Diagnostics
            .Where(diagnostic => diagnostic.Code == DomainModelDiagnosticCodes.AmbiguousGuardName)
            .ToList();
        await Assert.That(ambiguity).IsEmpty();
        await Assert.That(analysis.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)).IsEmpty();
    }
}
