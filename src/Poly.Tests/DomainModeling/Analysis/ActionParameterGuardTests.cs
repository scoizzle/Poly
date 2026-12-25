using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.Extensions.Dsl;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// #1496: an action-local <c>require</c> guard reads the enclosing action's parameters. Entity-level
/// policies stay parameter-free; an ambiguous name shared by a parameter and an entity member fails closed.
/// </summary>
public sealed class ActionParameterGuardTests {
    private const string ValidGuards = """
        domain Authoring
        AuthorKind: enum { Human, Bot }
        Draft: entity {
          Revision: Number default(0)
          Reason: Text default("")
          ApprovedBy: AuthorKind default(Bot)
          Open: policy { Revision >= 0 }
          Accept(expectedRevision: Number): action
            require Open
            require expectedRevision == Revision
            require not Revision > 99
          {
            assign Revision to Revision + 1
          }
          Reject(reason: Text): action require Length(reason) > 0 {
            assign Reason to reason
          }
          Approve(authorKind: AuthorKind): action require authorKind is Human {
            assign ApprovedBy to authorKind
          }
        }
        """;

    [Test]
    public async Task InlineGuards_WithActionParameters_AnalyzeAndPrintRoundTrip() {
        var (domain, analysis) = EvolvedDomain.FromDsl(ValidGuards);

        await Assert.That(analysis.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();

        var printed = new DomainDslPrinter().Print(domain);
        var (reparsed, reparsedAnalysis) = EvolvedDomain.FromDsl(printed);

        await Assert.That(reparsedAnalysis.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();
        await Assert.That(new DomainDslPrinter().Print(reparsed)).IsEqualTo(printed);
    }

    [Test]
    public async Task GuardParameter_ShadowingAnEntityProperty_IsDmsem007AtTheName() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain Authoring
            Draft: entity {
              Revision: Number default(0)
              Bump(Revision: Number): action require Revision > 0 {
                assign Revision to Revision + 1
              }
            }
            """);

        var guard = errors.Where(d => d.Code == DomainModelDiagnosticCodes.AmbiguousGuardName).ToList();
        await Assert.That(guard).HasSingleItem();
        await Assert.That(guard[0].Node).IsTypeOf<Poly.DomainModeling.Ontology.PropertyAccess>();
        await Assert.That(((Poly.DomainModeling.Ontology.PropertyAccess)guard[0].Node).Name).IsEqualTo("Revision");
        await Assert.That(errors.Any(d => d.Code == DomainModelDiagnosticCodes.SemanticReferenceResolution)).IsFalse();
    }

    [Test]
    public async Task GuardParameter_InComparison_TypeMismatchIsDmsem003() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain Authoring
            Draft: entity {
              Revision: Number default(0)
              Bump(expected: Text): action require expected == Revision {
                assign Revision to Revision + 1
              }
            }
            """);

        await Assert.That(errors.Any(d => d.Code == DomainModelDiagnosticCodes.SemanticTypeCompatibility)).IsTrue();
        await Assert.That(errors.Any(d => d.Code == DomainModelDiagnosticCodes.AmbiguousGuardName)).IsFalse();
    }

    [Test]
    public async Task GuardParameter_InEnumComparison_ValidatesMember() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain Authoring
            AuthorKind: enum { Human, Bot }
            Draft: entity {
              ApprovedBy: AuthorKind default(Bot)
              Approve(authorKind: AuthorKind): action require authorKind is Robot {
                assign ApprovedBy to authorKind
              }
            }
            """);

        await Assert.That(errors.Any(d => d.Code == DomainModelDiagnosticCodes.SemanticTypeCompatibility)).IsTrue();
    }

    [Test]
    public async Task EntityPolicy_ReferencingAnActionParameter_StillFailsReferenceResolution() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain Authoring
            Draft: entity {
              Revision: Number default(0)
              Expected: policy { expectedRevision == Revision }
              Accept(expectedRevision: Number): action require Expected {
                assign Revision to Revision + 1
              }
            }
            """);

        await Assert.That(errors.Any(d => d.Code == DomainModelDiagnosticCodes.SemanticReferenceResolution)).IsTrue();
        await Assert.That(errors.Any(d => d.Code == DomainModelDiagnosticCodes.AmbiguousGuardName)).IsFalse();
    }

    [Test]
    public async Task GuardParameter_UnknownName_StaysReferenceResolutionError() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain Authoring
            Draft: entity {
              Revision: Number default(0)
              Bump(expectedRevision: Number): action require expectedRevision == missing {
                assign Revision to Revision + 1
              }
            }
            """);

        await Assert.That(errors.Any(d => d.Code == DomainModelDiagnosticCodes.SemanticReferenceResolution)).IsTrue();
        await Assert.That(errors.Any(d => d.Code == DomainModelDiagnosticCodes.AmbiguousGuardName)).IsFalse();
    }
}
