using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// #1513: assigning a declared navigation/relationship names the relationship rule instead of claiming
/// the property does not exist on the entity. The diagnostic stays DMEFF001 and does not make navigation
/// assignment legal.
/// </summary>
public sealed class NavigationAssignDiagnosticTests {
    [Test]
    public async Task AssignToDeclaredNavigation_ReportsRelationshipRuleAsDmeff001() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain Repro
            Goal: entity { Name: Text }
            Item: entity {
              target: Goal optional
              SetTarget: action (g: Goal) require g exists { assign target to g }
            }
            """);

        await Assert.That(errors).HasSingleItem();
        var error = errors[0];
        await Assert.That(error.Code).IsEqualTo(DomainModelDiagnosticCodes.EffectBinding);
        await Assert.That(error.Message).Contains("'target'");
        await Assert.That(error.Message).Contains("relationship/navigation on entity 'Item'");
        await Assert.That(error.Message).DoesNotContain("does not exist");
    }

    [Test]
    public async Task AssignToUnknownProperty_StillReportsMissingPropertyAsDmeff001() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain Repro
            Item: entity {
              Missing: action { assign Nope to 1 }
            }
            """);

        await Assert.That(errors).HasSingleItem();
        await Assert.That(errors[0].Code).IsEqualTo(DomainModelDiagnosticCodes.EffectBinding);
        await Assert.That(errors[0].Message).Contains("'Nope'");
    }
}
