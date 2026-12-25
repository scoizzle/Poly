using Poly.AbstractSyntax.Analysis;
using Poly.Compilation;
using Poly.DomainModeling;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Dsl;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling;

/// <summary>
/// #1523 and #1524: a named policy is a Boolean expression in an <c>if</c> / <c>else if</c>
/// condition and through a path prefix on a to-one navigation. Analysis accepts it, the DSL
/// round-trips, and the simulator and printed C# agree.
/// </summary>
public sealed class PolicyExpressionReferenceTests {
    private const string DirectPolicies = """
        domain PolicyIf
        Item: entity {
          Flag: Boolean default(false)
          Count: Number default(0)
          Ready: policy { Flag == false }
          Locked: policy { Count > 5 }
          Flip: action { if (Ready) { assign Flag to true } }
          Branch: action {
            if (Ready) { assign Count to 1 }
            else if (Locked) { assign Count to 2 }
            else { assign Count to 3 }
          }
          Both: action { if (Ready and not Locked) { assign Count to 4 } }
          Neither: action { if (not Ready or Locked) { assign Count to 5 } }
          Guard: action require not Ready { assign Count to 6 }
        }
        """;

    [Test]
    public async Task DirectPolicy_InIfElseConditions_AnalyzesAndPrintsRoundTrip() {
        var (domain, analysis) = EvolvedDomain.FromDsl(DirectPolicies);
        await Assert.That(analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();

        var printed = new DomainDslPrinter().Print(domain);
        var (reparsed, reparsedAnalysis) = EvolvedDomain.FromDsl(printed);
        await Assert.That(reparsedAnalysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();
        await Assert.That(new DomainDslPrinter().Print(reparsed)).IsEqualTo(printed);
    }

    [Test]
    public async Task DirectPolicy_InIfElseConditions_SimulatorAndPrintedCAgree() {
        var scenario = ParityScenario.FromDsl(DirectPolicies, "PolicyIfDirect");
        var outcomes = await scenario.AssertAgree(side => {
            side.Create("Item");
            side.Invoke("Both");
            side.EvaluatePolicy("Ready");
            side.EvaluatePolicy("Locked");

            side.Create("Item", ("Flag", true));
            side.Invoke("Both");
            side.Invoke("Neither");
            side.Invoke("Branch");
            side.Invoke("Guard");

            side.Create("Item", ("Flag", true), ("Count", 6L));
            side.Invoke("Branch");
            side.Invoke("Flip");

            side.Create("Item");
            side.Invoke("Guard");
        });

        // Flag false, Count 0: Ready is true and not Locked is true, so Both sets Count 4.
        await Assert.That(outcomes[1].State["Count"]).IsEqualTo("4");
        await Assert.That(outcomes[2].State["Ready"]).IsEqualTo("True");
        await Assert.That(outcomes[3].State["Locked"]).IsEqualTo("False");

        // Flag true, Count 0: Both is false, Neither is true (not Ready); Branch falls to else 3.
        await Assert.That(outcomes[5].State["Flag"]).IsEqualTo("True");
        await Assert.That(outcomes[6].State["Count"]).IsEqualTo("5");
        await Assert.That(outcomes[7].State["Count"]).IsEqualTo("3");
        // Guard requires not Ready, which holds while Flag is true (Ready false).
        await Assert.That(outcomes[8].Success).IsTrue();
        await Assert.That(outcomes[8].State["Count"]).IsEqualTo("6");

        // Flag true, Count 6: Ready false, Locked true, else-if takes Count 2.
        await Assert.That(outcomes[10].State["Count"]).IsEqualTo("2");
        // Flip's if (Ready) is false while Flag is true, so Flag stays true.
        await Assert.That(outcomes[11].State["Flag"]).IsEqualTo("True");

        // Guard on a fresh child (Flag false, Ready true) fails Policy with the real policy name.
        await Assert.That(outcomes[13].Success).IsFalse();
        await Assert.That(outcomes[13].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[13].FailureGuard).IsEqualTo("Ready");
    }

    [Test]
    public async Task NamedPolicy_TakesPrecedenceOverSameNamedActionParameterInIfCondition() {
        var (domain, analysis) = EvolvedDomain.FromDsl("""
            domain PolicyParam
            Item: entity {
              Count: Number default(0)
              Flag: Boolean default(false)
              Ready: policy { Flag == false }
              Go(Ready: Boolean): action {
                if (Ready) { assign Count to 1 }
              }
            }
            """);
        await Assert.That(analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();

        var scenario = ParityScenario.FromDsl("""
            domain PolicyParam
            Item: entity {
              Count: Number default(0)
              Flag: Boolean default(false)
              Ready: policy { Flag == false }
              Go(Ready: Boolean): action {
                if (Ready) { assign Count to 1 }
              }
            }
            """, "PolicyParamPrecedence");
        var outcomes = await scenario.AssertAgree(side => {
            // The parameter argument is false, but the named policy Ready is true (Flag is false).
            side.Create("Item", ("Flag", false));
            side.Invoke("Go", ("Ready", false));
        });
        await Assert.That(outcomes[^1].State["Count"]).IsEqualTo("1");
    }

    private const string PathPolicies = """
        domain PathPolicy
        Grand: entity {
          Flag: Boolean default(false)
          Open: policy { Flag == false }
        }
        Parent: entity {
          locked: Boolean default(false)
          Open: policy { not locked }
          grand: Grand optional
        }
        Child: entity {
          parent: Parent optional
          Flag: Boolean default(false)
          Run: action { if (parent Open) { assign Flag to true } }
          RunNot: action { if (not parent Open) { assign Flag to true } }
          Guard: action require parent Open { assign Flag to true }
          GuardNot: action require not parent Open { assign Flag to true }
          Deep: action require parent grand Open { assign Flag to true }
          DeepIf: action { if (parent grand Open) { assign Flag to true } }
        }
        """;

    [Test]
    public async Task PathPrefixPolicy_AnalyzesAndPrintsRoundTrip() {
        var (domain, analysis) = EvolvedDomain.FromDsl(PathPolicies);
        await Assert.That(analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();

        var printed = new DomainDslPrinter().Print(domain);
        var (reparsed, reparsedAnalysis) = EvolvedDomain.FromDsl(printed);
        await Assert.That(reparsedAnalysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();
        await Assert.That(new DomainDslPrinter().Print(reparsed)).IsEqualTo(printed);
    }

    [Test]
    public async Task PathPrefixPolicy_LinkedUnlinkedAndMultiHop_SimulatorAndPrintedCAgree() {
        var scenario = ParityScenario.FromDsl(PathPolicies, "PathPolicyExpressions");
        var outcomes = await scenario.AssertAgree(side => {
            // Unlinked optional parent: path-prefix predicate is false, its negation is true.
            side.Create("Child");
            side.Invoke("Run");
            side.Invoke("RunNot");
            side.Invoke("Guard");
            side.Invoke("GuardNot");

            // Linked parent Open true (locked false); grand unlinked: shallow passes, deep is false.
            var open = side.Create("Parent", ("locked", false));
            side.Create("Child", ("parent", open));
            side.Invoke("Run");
            side.Create("Child", ("parent", open));
            side.Invoke("RunNot");
            side.Invoke("Guard");
            side.Create("Child", ("parent", open));
            side.Invoke("GuardNot");
            side.Invoke("Deep");
            side.Invoke("DeepIf");

            // Linked parent Open false (locked true): predicate false, require fails Policy.
            var locked = side.Create("Parent", ("locked", true));
            side.Create("Child", ("parent", locked));
            side.Invoke("Run");
            side.Create("Child", ("parent", locked));
            side.Invoke("RunNot");
            side.Invoke("Guard");

            // Multi-hop through parent and grand; both policies true.
            var grand = side.Create("Grand", ("Flag", false));
            var deepParent = side.Create("Parent", ("locked", false), ("grand", grand));
            side.Create("Child", ("parent", deepParent));
            side.Invoke("Deep");
            side.Create("Child", ("parent", deepParent));
            side.Invoke("DeepIf");
        });

        // Unlinked optional parent.
        await Assert.That(outcomes[1].State["Flag"]).IsEqualTo("False");
        await Assert.That(outcomes[2].State["Flag"]).IsEqualTo("True");
        await Assert.That(outcomes[3].Success).IsFalse();
        await Assert.That(outcomes[3].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[3].FailureGuard).IsEqualTo("parent Open");
        await Assert.That(outcomes[4].Success).IsTrue();

        // Linked parent Open true.
        await Assert.That(outcomes[7].State["Flag"]).IsEqualTo("True");
        await Assert.That(outcomes[9].State["Flag"]).IsEqualTo("False");
        await Assert.That(outcomes[10].Success).IsTrue();
        await Assert.That(outcomes[12].Success).IsFalse();
        await Assert.That(outcomes[12].FailureKind).IsEqualTo("Policy");
        // Deep with grand unlinked: false predicate, Policy failure, DeepIf leaves Flag false.
        await Assert.That(outcomes[13].Success).IsFalse();
        await Assert.That(outcomes[13].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[14].State["Flag"]).IsEqualTo("False");

        // Linked parent Open false.
        await Assert.That(outcomes[17].State["Flag"]).IsEqualTo("False");
        await Assert.That(outcomes[19].State["Flag"]).IsEqualTo("True");
        await Assert.That(outcomes[20].Success).IsFalse();
        await Assert.That(outcomes[20].FailureKind).IsEqualTo("Policy");

        // Multi-hop through parent and grand; both policies true.
        await Assert.That(outcomes[24].Success).IsTrue();
        await Assert.That(outcomes[26].State["Flag"]).IsEqualTo("True");

        // Unlinked require not parent Open succeeds on its own.
        var guardNotUnlinked = await scenario.AssertAgree(side => {
            side.Create("Child");
            side.Invoke("GuardNot");
        });
        await Assert.That(guardNotUnlinked[^1].Success).IsTrue();
        await Assert.That(guardNotUnlinked[^1].State["Flag"]).IsEqualTo("True");
    }

    [Test]
    public async Task PathPrefixPolicy_MissingTargetMember_StillReportsDmsem005() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain PathPolicyMissing
            Parent: entity {
              locked: Boolean default(false)
              Open: policy { not locked }
            }
            Child: entity {
              parent: Parent optional
              Missing: action require parent Nope { assign locked to true }
            }
            """);
        await Assert.That(errors.Any(d => d.Code == DomainModelDiagnosticCodes.SemanticReferenceResolution)).IsTrue();
    }

    [Test]
    public async Task PolicyReferenceCycle_DirectAndSelf_IsRefused() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain PolicyCycle
            Item: entity {
              Count: Number default(0)
              A: policy { B }
              B: policy { A }
              Loop: policy { not Loop }
            }
            """);
        var cycles = errors.Where(d => d.Code == DomainModelDiagnosticCodes.PolicyReferenceCycle).ToList();
        await Assert.That(cycles.Count).IsGreaterThanOrEqualTo(1);
        await Assert.That(cycles.Any(c => c.Message.Contains("cycle", StringComparison.OrdinalIgnoreCase))).IsTrue();
    }

    [Test]
    public async Task PolicyReferenceCycle_AcrossPathPrefixAndRecursiveAncestor_IsRefused() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain PathCycle
            Node: entity {
              Flag: Boolean default(false)
              next: Node optional
              P: policy { next P }
            }
            """);
        await Assert.That(errors.Any(d => d.Code == DomainModelDiagnosticCodes.PolicyReferenceCycle)).IsTrue();

        var recursive = EvolvedDomain.ErrorsOf("""
            domain AncestorCycle
            Node: entity {
              Flag: Boolean default(false)
              parent: Node optional
              Up: policy { parent Up or Flag == true }
            }
            """);
        await Assert.That(recursive.Any(d => d.Code == DomainModelDiagnosticCodes.PolicyReferenceCycle)).IsTrue();
    }

    [Test]
    public async Task PolicyInExists_IsRefusedNotLoweredAsAMemberRead() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain PolicyExists
            Item: entity {
              Flag: Boolean default(false)
              Ready: policy { Flag == false }
              Go: action {
                if (Ready exists) { assign Flag to true }
              }
            }
            """);
        await Assert.That(errors.Any(d => d.Code == DomainModelDiagnosticCodes.SemanticTypeCompatibility)).IsTrue();
    }

    [Test]
    public async Task PolicyReferences_PrintCSharpWithZeroWarnings() {
        await AssertPrintsWithZeroWarnings(DirectPolicies, "PolicyIfReferences");
        await AssertPrintsWithZeroWarnings(PathPolicies, "PathPolicyReferences");
    }

    private static async Task AssertPrintsWithZeroWarnings(string dsl, string assemblyName) {
        var session = DomainSession.ForSource(DslFrontEnd.Instance, dsl,
            ProductCatalog.AuthoringSeed, TestCatalogs.Core);
        var changes = DomainCompilation.WithSeed(new PolyDslParser(dsl, session).Parse(), ProductCatalog.AuthoringSeed);
        var outcome = new DomainEvolution(TestCatalogs.Core, new Domain("_", [])).ApplyAndAnalyze(changes, session: session);
        if (!outcome.Succeeded)
            throw new InvalidOperationException(string.Join("; ", outcome.Analysis.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .Select(d => d.Message)));
        var files = session.Emit(outcome.Root, outcome.Analysis.RequireClean());
        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors(assemblyName, files);
        await Assert.That(diagnostics.Select(d => d.ToString())).IsEmpty();
    }
}
