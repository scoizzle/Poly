using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Dsl;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// #1514: a bare Boolean property or Boolean action parameter in an action's <c>require</c> /
/// <c>require not</c> is an inline guard, not an undefined policy. Named policies keep precedence,
/// non-Boolean names report a type error, and parameter/member ambiguity stays DMSEM007.
/// </summary>
public sealed class BooleanRequireGuardTests {
    private const string Dsl = """
        domain RequireGuards
        Item: entity {
          Flag: Boolean default(false)
          Ready: Boolean default(true)
          Toggle: action require not Flag { assign Flag to true }
          Hold: action require Flag { assign Flag to true }
          Allow: action (allowed: Boolean) require allowed { assign Ready to true }
          Skip: action (dryRun: Boolean) require not dryRun { assign Ready to false }
        }
        """;

    [Test]
    public async Task BooleanPropertyAndParameterRequires_AreInlineGuards_AndRoundTrip() {
        var (domain, analysis) = EvolvedDomain.FromDsl(Dsl);
        await Assert.That(analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();

        var item = domain.Types.OfType<Entity>().Single(e => e.Name == "Item");
        var toggle = item.Actions.Single(a => a.Name == "Toggle");
        var hold = item.Actions.Single(a => a.Name == "Hold");
        var allow = item.Actions.Single(a => a.Name == "Allow");
        var skip = item.Actions.Single(a => a.Name == "Skip");

        var toggleGuard = toggle.Policies.Single();
        await Assert.That(toggleGuard.IsInlineGuard).IsTrue();
        await Assert.That(toggleGuard.Expression).IsTypeOf<Poly.DomainModeling.Ontology.Not>();
        await Assert.That(((Poly.DomainModeling.Ontology.Not)toggleGuard.Expression).Operand)
            .IsTypeOf<PropertyAccess>();
        await Assert.That(((PropertyAccess)((Poly.DomainModeling.Ontology.Not)toggleGuard.Expression).Operand).Name)
            .IsEqualTo("Flag");

        var holdGuard = hold.Policies.Single();
        await Assert.That(holdGuard.IsInlineGuard).IsTrue();
        await Assert.That(holdGuard.Expression).IsTypeOf<PropertyAccess>();
        await Assert.That(((PropertyAccess)holdGuard.Expression).Name).IsEqualTo("Flag");

        await Assert.That(allow.Policies.Single().IsInlineGuard).IsTrue();
        await Assert.That(skip.Policies.Single().IsInlineGuard).IsTrue();

        var printed = new DomainDslPrinter().Print(domain);
        var (reparsed, reparsedAnalysis) = EvolvedDomain.FromDsl(printed);
        await Assert.That(reparsedAnalysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();
        await Assert.That(new DomainDslPrinter().Print(reparsed)).IsEqualTo(printed);
    }

    [Test]
    public async Task NamedPolicy_TakesPrecedenceOverActionParameterOfSameName() {
        var (domain, analysis) = EvolvedDomain.FromDsl("""
            domain Precedence
            Item: entity {
              Count: Number default(0)
              Flag: policy { Count > 5 }
              Go(Flag: Boolean): action require Flag { assign Count to 1 }
              Stop(Flag: Boolean): action require not Flag { assign Count to 2 }
            }
            """);
        await Assert.That(analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();

        var item = domain.Types.OfType<Entity>().Single(e => e.Name == "Item");
        var go = item.Actions.Single(a => a.Name == "Go").Policies.Single();
        var stop = item.Actions.Single(a => a.Name == "Stop").Policies.Single();
        await Assert.That(go.IsInlineGuard).IsFalse();
        await Assert.That(go.Name).IsEqualTo("Flag");
        await Assert.That(stop.IsInlineGuard).IsFalse();
        await Assert.That(stop.Name).IsEqualTo(PolicyNegation.NameOf("Flag"));
    }

    [Test]
    public async Task PropertyAndPolicyWithSameName_StillReportsNameCollision() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain Precedence
            Item: entity {
              Flag: Boolean default(true)
              Count: Number default(0)
              Flag: policy { Count > 5 }
            }
            """);

        await Assert.That(errors.Any(d => d.Code == DomainModelDiagnosticCodes.StructuralDuplicate)).IsTrue();
    }

    [Test]
    public async Task NonBooleanPropertyRequire_ReportsBooleanGuardTypeError() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain RequireGuards
            Item: entity {
              Count: Number default(0)
              Go: action require Count { assign Count to 1 }
            }
            """);

        await Assert.That(errors.Any(d => d.Code == DomainModelDiagnosticCodes.SemanticTypeCompatibility)).IsTrue();
        await Assert.That(errors.Any(d => d.Message.Contains("Boolean"))).IsTrue();
    }

    [Test]
    public async Task NonBooleanParameterRequire_ReportsBooleanGuardTypeError() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain RequireGuards
            Item: entity {
              Count: Number default(0)
              Go(limit: Number): action require limit { assign Count to 1 }
            }
            """);

        await Assert.That(errors.Any(d => d.Code == DomainModelDiagnosticCodes.SemanticTypeCompatibility)).IsTrue();
        await Assert.That(errors.Any(d => d.Message.Contains("Boolean"))).IsTrue();
    }

    [Test]
    public async Task BooleanPropertyAndParameterWithSameName_RemainsAmbiguousAsDmsem007() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain RequireGuards
            Item: entity {
              Flag: Boolean default(false)
              Go(Flag: Boolean): action require not Flag { assign Flag to true }
            }
            """);

        await Assert.That(errors.Any(d => d.Code == DomainModelDiagnosticCodes.AmbiguousGuardName)).IsTrue();
    }

    [Test]
    public async Task StageActionParameterRequires_ResolveAsInlineGuards() {
        var (domain, analysis) = EvolvedDomain.FromDsl("""
            domain RequireGuards
            Item: entity {
              Flag: Boolean default(false)
              Open: stage {
                Allow(ok: Boolean): action require ok { assign Flag to true }
                Deny(ok: Boolean): action require not ok { assign Flag to false }
              }
            }
            """);
        await Assert.That(analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();

        var open = domain.Types.OfType<Entity>().Single(e => e.Name == "Item").Stages.Single(s => s.Name == "Open");
        var allow = open.Actions.Single(a => a.Name == "Allow").Policies.Single();
        var deny = open.Actions.Single(a => a.Name == "Deny").Policies.Single();
        await Assert.That(allow.IsInlineGuard).IsTrue();
        await Assert.That(allow.Expression).IsTypeOf<PropertyAccess>();
        await Assert.That(deny.IsInlineGuard).IsTrue();
        await Assert.That(deny.Expression).IsTypeOf<Poly.DomainModeling.Ontology.Not>();

        var printed = new DomainDslPrinter().Print(domain);
        var (reparsed, reparsedAnalysis) = EvolvedDomain.FromDsl(printed);
        await Assert.That(reparsedAnalysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();
        await Assert.That(new DomainDslPrinter().Print(reparsed)).IsEqualTo(printed);
    }
}
