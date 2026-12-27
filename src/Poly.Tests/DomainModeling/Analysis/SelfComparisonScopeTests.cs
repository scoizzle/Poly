using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// DMSEM009 is scope-aware: a path-prefix comparison whose left leaf is reached through a navigation
/// and whose right leaf belongs to the enclosing scope is not a self-comparison, even when both leaves
/// print the same text. A real same-scope <c>Amount == Amount</c> still warns.
/// </summary>
public sealed class SelfComparisonScopeTests {
    private static IReadOnlyList<Diagnostic> SelfComparisonWarnings(string dsl) {
        var (_, analysis) = EvolvedDomain.FromDsl(dsl);
        return [.. analysis.Diagnostics.Where(diagnostic =>
            diagnostic.Code == DomainModelDiagnosticCodes.SelfComparison
            && diagnostic.Severity == DiagnosticSeverity.Warning)];
    }

    [Test]
    public async Task PathPrefixComparison_ThroughMultiHopNavigation_IsNotSelfComparison() {
        const string dsl = """
            domain Billing
            uses persistence

            Meter: enum { Documents, Writes }

            Entitlement: entity key(Id) {
              Id: Text unique prefixed("ent_")
              meter: Meter
              limit: Number
              tenant: Tenant
            }

            Tenant: entity key(Id) {
              Id: Text unique prefixed("ten_")
              entitlements: many Entitlement
              usageLedgers: many UsageLedger

              OpenUsageLedger: action (meterKind: Meter, entitlementRef: Entitlement) -> UsageLedger
                require entitlementRef tenant Id == Id
                require entitlementRef meter == meterKind
              {
                create in usageLedgers {
                  meter: meterKind
                  entitlement: entitlementRef
                }
              }
            }

            UsageLedger: entity key(Id) {
              Id: Text unique prefixed("ul_")
              meter: Meter
              entitlement: Entitlement
            }
            """;
        var warnings = SelfComparisonWarnings(dsl);
        await Assert.That(warnings).IsEmpty();
    }

    [Test]
    public async Task PathPrefixComparison_FromEntityParameter_IsNotSelfComparison() {
        const string dsl = """
            domain Parity
            uses persistence

            PolyRun: entity key(Id) {
              Id: Text unique prefixed("run_")
              provenanceHash: Text default("")
            }

            ExtractedAction: entity key(Id) {
              Id: Text unique prefixed("xact_")
              provenanceHash: Text default("")

              RecordRunCase: action (runInstance: PolyRun)
                require runInstance provenanceHash == provenanceHash
              {
              }
            }
            """;
        var warnings = SelfComparisonWarnings(dsl);
        await Assert.That(warnings).IsEmpty();
    }

    [Test]
    public async Task SameScopeComparison_WithIdenticalOperands_StillReportsSelfComparison() {
        const string dsl = """
            domain Probe
            Item: entity {
              Amount: Number
              Same: policy { Amount == Amount }
              Different: policy { Amount != 1 }
            }
            """;
        var warnings = SelfComparisonWarnings(dsl);
        await Assert.That(warnings).HasSingleItem();
        await Assert.That(warnings[0].Message).Contains("Amount");
    }
}
