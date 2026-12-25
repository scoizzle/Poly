using System.Reflection;

using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Queries;
using Poly.Extensions.CSharp;
using Poly.Extensions.Dsl;

namespace Poly.Tests.DomainModeling;

/// <summary>
/// Regressions found modeling the poly-platform customer-facing authoring backend:
/// LHS path-prefix comparisons, subscription peer binder values/enums/if scope, and
/// <c>poly dead</c> on create-initialized immutable properties.
/// </summary>
public class DogfoodAuthoringDslFixesTests {
    private static readonly Dictionary<string, object?> NoArgs = new(StringComparer.Ordinal);

    private const string AuthoringDomain = """
        domain Authoring
        uses persistence

        OperationKind: enum { Create, Replace, Edit }

        Document: entity key(Id) {
          Id: Text unique
          revision: Number default(1)
          proposals: many Proposal

          Propose: action (proposalId: Text, baseRevision: Number, payloadKind: OperationKind) -> Proposal {
            create in proposals {
              Id: proposalId
              baseRevision: baseRevision
              payloadKind: payloadKind
            }
          }

          when proposals Accepted as p {
            if (p payloadKind is Replace) {
              create in revisions {
                proposal: p
                kind: p payloadKind
                isReplace: p payloadKind is Replace
              }
            }
          }
          revisions: many Revision
        }

        Proposal: entity key(Id) {
          Id: Text unique
          baseRevision: Number
          payloadKind: OperationKind
          isNoOp: Boolean default(false)
          document: Document
          AtHead: policy { document revision == baseRevision }
          Reversed: policy { baseRevision == document revision }

          Open: stage {
            Accept: action {
              if (not isNoOp) {
                transition to Accepted
              }
            }
          }
          Accepted: stage {}
        }

        Revision: entity {
          proposal: Proposal
          kind: OperationKind
          isReplace: Boolean
          document: Document
        }
        """;

    private static (Domain Domain, AnalysisResult Analysis) Analyze(string poly) {
        var uses = DslSyntaxTree.Parse(poly).Uses;
        var session = ParitySessions.Create(uses);
        var changes = new PolyDslParser(poly).Parse();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(changes, session: session);
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                result.Analysis.Diagnostics
                    .Where(d => d.Severity == DiagnosticSeverity.Error)
                    .Select(d => d.Message)));
        return (result.Root!, result.Analysis);
    }

    private static Entity E(Domain domain, string name) =>
        domain.Types.OfType<Entity>().Single(e => e.Name == name);

    // ── Bug 1: LHS path-prefix comparison ─────────────────────────────

    [Test]
    public async Task Policy_LhsPathPrefixComparison_ResolvesRightOperandInCallerScope() {
        var (domain, analysis) = Analyze(AuthoringDomain);

        await Assert.That(analysis.Diagnostics.Any(d =>
            d.Severity == DiagnosticSeverity.Error)).IsFalse();
        var proposal = E(domain, "Proposal");
        await Assert.That(proposal.Policies.Select(p => p.Name).ToList())
            .Contains("AtHead");
    }

    [Test]
    public async Task Policy_LhsPathPrefixComparison_SimulationAndPrintedCSharpAgree() {
        var (domain, analysis, exec) = EvolvedDomain.Executable(AuthoringDomain);
        var document = exec.Create("Document", new Dictionary<string, object?> { ["Id"] = "d1", ["revision"] = 2L }).Instance!;
        var proposal = exec.Create("Proposal", new Dictionary<string, object?> {
            ["Id"] = "p1",
            ["baseRevision"] = 2L,
            ["payloadKind"] = "Replace",
            ["document"] = document,
        }).Instance!;
        var policy = E(domain, "Proposal").Policies.Single(p => p.Name == "AtHead");

        await Assert.That(exec.EvaluatePolicy(proposal, policy.Name)).IsTrue();

        var asm = ExportedCSharp.CompileAndLoad(
            new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean())));
        var printedDocument = ExportedCSharp.CreateEntity(asm, "Document", ("id", "d1"), ("revision", 2L));
        var enumValue = Enum.Parse(asm.GetTypes().Single(t => t.IsEnum && t.Name == "OperationKind"), "Replace");
        var printedProposal = ExportedCSharp.CreateEntity(asm, "Proposal",
            ("id", "p1"), ("baseRevision", 2L), ("payloadKind", enumValue), ("document", printedDocument));
        var result = (bool)printedProposal.GetType().GetMethod("AtHead", PrintedMembers.Any)!
            .Invoke(printedProposal, null)!;

        await Assert.That(result).IsTrue();
    }

    // ── Bug 2: peer binder as navigation initializer / inside if ───────

    [Test]
    public async Task Subscription_PeerBinderAsNavigationInitializer_InsideIf_LowersAndRuns() {
        var (domain, _, exec) = EvolvedDomain.Executable(AuthoringDomain);
        var document = exec.Create("Document", new Dictionary<string, object?> { ["Id"] = "d1" }).Instance!;
        var proposalResult = exec.Invoke(document, "Propose", new Dictionary<string, object?> {
            ["proposalId"] = "p1",
            ["baseRevision"] = 1L,
            ["payloadKind"] = "Replace",
        });
        await Assert.That(proposalResult.Succeeded).IsTrue();
        var proposal = proposalResult.Instance!;
        exec.Link("proposals", document, proposal);

        var accept = exec.Invoke(proposal, "Accept");
        await Assert.That(accept.Succeeded).IsTrue();

        var revisions = ModuleReads.Related(exec, "revisions", document)
            .Where(r => r.EntityName == "Revision")
            .ToList();
        await Assert.That(revisions.Count).IsEqualTo(1);
        await Assert.That((bool)revisions[0].Bag["isReplace"]!).IsTrue();
    }

    // ── Bug 3: peer enum comparison in subscription effect ────────────

    [Test]
    public async Task Subscription_PeerEnumComparison_IsAcceptedWithoutBindingWarning() {
        var (domain, analysis) = Analyze(AuthoringDomain);

        await Assert.That(analysis.Diagnostics.Any(d =>
            d.Code == DomainModelDiagnosticCodes.SubscriptionEffectBinding
            || d.Code == DomainModelDiagnosticCodes.SemanticReferenceResolution)).IsFalse();
        await Assert.That(domain.Types.OfType<Entity>().Single(e => e.Name == "Document")
            .Subscriptions.Count).IsEqualTo(1);
    }

    // ── Bug 4: poly dead false positives ──────────────────────────────

    [Test]
    public async Task Dead_DoesNotFlagRequiredDefaultOrCreateInitializedProperties() {
        var (domain, _) = Analyze("""
            domain DeadProbe
            uses persistence

            Defaulted: entity key(Id) {
              Id: Text unique
              Name: Text
              Kind: Text default("x")
              OptionalBound: Text optional
              OptionalUnset: Text optional
              children: many Child
              MakeChild: action (label: Text) {
                create in children { Label: label  Bound: "b" }
              }
            }

            Child: entity {
              Label: Text
              Bound: Text optional
              parent: Defaulted
            }
            """);

        var report = DomainDeadQueries.Analyze(domain);
        var flagged = report.NeverAssignedProperties
            .Select(issue => $"{issue.Entity}.{issue.Property}")
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        await Assert.That(flagged).IsEquivalentTo(new[] {
            "Defaulted.OptionalBound",
            "Defaulted.OptionalUnset",
        });
    }

    [Test]
    public async Task Policy_PathComparisonBareEnumMember_KeepsPrecedenceOverEnclosingProperty() {
        var (_, analysis) = Analyze("""
            domain EnumPrecedence
            uses persistence

            Status: enum { Open, Closed }
            Advisor: entity {
              Status: Status
            }
            Customer: entity key(Id) {
              Id: Text unique
              Open: Text
              advisor: Advisor optional
              Allowed: policy { advisor Status is Open }
            }
            """);

        await Assert.That(analysis.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error)).IsFalse();
    }

    [Test]
    public async Task Subscription_PeerComparisonRightOperand_ResolvesOnPeerFirst() {
        var (_, analysis) = Analyze("""
            domain PeerRight
            uses persistence

            Doc: entity key(Id) {
              Id: Text unique
              items: many Item
              Seen: Boolean default(false)
              when items Done as p {
                if (p Left < Right) {
                  assign Seen to true
                }
              }
            }
            Item: entity key(Id) {
              Id: Text unique
              Left: Number
              Right: Number
              doc: Doc
              Done: stage {}
            }
            """);

        await Assert.That(analysis.Diagnostics.Any(d =>
            d.Severity == DiagnosticSeverity.Error
            || d.Code == DomainModelDiagnosticCodes.SubscriptionEffectBinding)).IsFalse();
    }
}
