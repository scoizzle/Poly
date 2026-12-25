using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.Compilation;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Dsl;
using Poly.Tests.DomainModeling.Parsing;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling;

/// <summary>
/// #1526: unary <c>not</c> binds tighter than <c>and</c>/<c>or</c> and looser than a comparison, in
/// every expression position (require guards, policies, if/else-if, quantifier predicates). The parser,
/// analysis, interpreter and printed C# agree, and round-tripping through the DSL keeps the tree.
/// </summary>
public sealed class BooleanNotPrecedenceTests {
    [Test]
    [Arguments("not A or B", "Or(Not(Prop(A)),Prop(B))")]
    [Arguments("not A and B", "And(Not(Prop(A)),Prop(B))")]
    [Arguments("A or not B", "Or(Prop(A),Not(Prop(B)))")]
    [Arguments("not (A or B)", "Not(Or(Prop(A),Prop(B)))")]
    [Arguments("not a == b or c", "Or(Not(Cmp(Prop(a),Equal,Prop(b))),Prop(c))")]
    [Arguments("not a == b and c", "And(Not(Cmp(Prop(a),Equal,Prop(b))),Prop(c))")]
    [Arguments("not a == b", "Not(Cmp(Prop(a),Equal,Prop(b)))")]
    [Arguments("not a is not b", "Not(Cmp(Prop(a),NotEqual,Prop(b)))")]
    [Arguments("not a > b", "Not(Cmp(Prop(a),GreaterThan,Prop(b)))")]
    [Arguments("not A exists or B", "Or(Not(Exists(Prop(A))),Prop(B))")]
    [Arguments("not parent Open or B", "Or(Not(Nav(parent,Prop(Open))),Prop(B))")]
    [Arguments("not not A", "Not(Not(Prop(A)))")]
    [Arguments("A and not B or C", "Or(And(Prop(A),Not(Prop(B))),Prop(C))")]
    [Arguments("not A or B and C", "Or(Not(Prop(A)),And(Prop(B),Prop(C)))")]
    public async Task Parser_NotBindsTighterThanAndOr_LooserThanComparison(string text, string expected) {
        var parsed = DslExpressionFragment.ParseExpressionFragment(text);
        await Assert.That(DslExprParityTests.Canonical(parsed)).IsEqualTo(expected);
    }

    private const string Dsl = """
        domain NotPrecedence
        Item: entity {
          done: Boolean default(false)
          failed: Boolean default(false)
          ok: Boolean default(false)
          count: Number default(0)
          POr: policy { not failed or done }
          PAnd: policy { not failed and done }
          PRight: policy { done or not failed }
          PGroup: policy { not (failed or done) }
          PCmp: policy { not count == 1 or done }
          RunOr: action (allowed: Boolean) require not done or allowed { assign failed to true }
          RunAnd: action (allowed: Boolean) require not done and allowed { assign count to 1 }
          RunGroup: action (allowed: Boolean) require not (done or allowed) { assign count to 2 }
          RunNotParam: action (allowed: Boolean) require not allowed { assign count to 3 }
          RunNotPolicy: action require not POr { assign count to 4 }
          Flip: action (allowed: Boolean) {
            if (not done or allowed) { assign failed to true }
            else if (not failed and allowed) { assign count to 5 }
          }
        }
        """;

    [Test]
    public async Task PoliciesAndGuards_SimulatorAndPrintedCAgree_WithNaturalPrecedence() {
        var scenario = ParityScenario.FromDsl(Dsl, "NotPrecedenceParity");
        var outcomes = await scenario.AssertAgree(side => {
            // Fresh item: failed=false, done=false, count=0.
            side.Create("Item");
            side.EvaluatePolicy("POr");
            side.EvaluatePolicy("PAnd");
            side.EvaluatePolicy("PRight");
            side.EvaluatePolicy("PGroup");
            side.EvaluatePolicy("PCmp");
            // `not done or ok` passes on a fresh item with ok=true (the issue repro).
            side.Invoke("RunOr", ("allowed", true));
            // `not done and ok` needs both halves: ok=true passes, ok=false fails.
            side.Create("Item");
            side.Invoke("RunAnd", ("allowed", true));
            side.Invoke("RunAnd", ("allowed", false));
            // `not (done or ok)` is true only while both are false.
            side.Create("Item");
            side.Invoke("RunGroup", ("allowed", false));
            side.Create("Item");
            side.Invoke("RunGroup", ("allowed", true));
            // `require not <parameter>` remains a negated parameter guard.
            side.Create("Item");
            side.Invoke("RunNotParam", ("allowed", true));
            side.Invoke("RunNotParam", ("allowed", false));
            // `require not <policy>` remains a negated named policy (guard names the real policy).
            side.Create("Item");
            side.Invoke("RunNotPolicy");
            side.Create("Item", ("failed", true));
            side.Invoke("RunNotPolicy");
            // if condition: not done or ok.
            side.Create("Item");
            side.Invoke("Flip", ("allowed", true));
            // `not count == 1 or done` distinguishes comparison-inside-not from not-of-or.
            side.Create("Item", ("count", 1L), ("done", true));
            side.EvaluatePolicy("PCmp");
        });

        // Fresh item policies: POr true, PAnd false, PRight true, PGroup true, PCmp true.
        await Assert.That(outcomes[1].State["POr"]).IsEqualTo("True");
        await Assert.That(outcomes[2].State["PAnd"]).IsEqualTo("False");
        await Assert.That(outcomes[3].State["PRight"]).IsEqualTo("True");
        await Assert.That(outcomes[4].State["PGroup"]).IsEqualTo("True");
        await Assert.That(outcomes[5].State["PCmp"]).IsEqualTo("True");

        await Assert.That(outcomes[6].Success).IsTrue();
        await Assert.That(outcomes[6].State["failed"]).IsEqualTo("True");

        await Assert.That(outcomes[8].Success).IsTrue();
        await Assert.That(outcomes[8].State["count"]).IsEqualTo("1");
        await Assert.That(outcomes[9].Success).IsFalse();
        await Assert.That(outcomes[9].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[9].State["count"]).IsEqualTo("1");

        await Assert.That(outcomes[11].Success).IsTrue();
        await Assert.That(outcomes[11].State["count"]).IsEqualTo("2");
        await Assert.That(outcomes[13].Success).IsFalse();
        await Assert.That(outcomes[13].State["count"]).IsEqualTo("0");

        await Assert.That(outcomes[15].Success).IsFalse();
        await Assert.That(outcomes[16].Success).IsTrue();
        await Assert.That(outcomes[16].State["count"]).IsEqualTo("3");

        await Assert.That(outcomes[18].Success).IsFalse();
        await Assert.That(outcomes[18].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[18].FailureGuard).IsEqualTo("POr");
        await Assert.That(outcomes[20].Success).IsTrue();
        await Assert.That(outcomes[20].State["count"]).IsEqualTo("4");

        await Assert.That(outcomes[22].State["failed"]).IsEqualTo("True");
        await Assert.That(outcomes[22].State["count"]).IsEqualTo("0");
        await Assert.That(outcomes[24].State["PCmp"]).IsEqualTo("True");
    }

    private const string QuantifierDsl = """
        domain NotQuantifier
        Ref: entity {
          closed: Boolean default(false)
          urgent: Boolean default(false)
          score: Number default(0)
        }
        Holder: entity {
          N: Number default(0)
          refs: many Ref
          CheckNotAnd: action { if (any refs where not closed and urgent) { assign N to 1 } }
          CheckNotCmp: action { if (any refs where not score == 1) { assign N to 2 } }
          CheckGrouped: action { if (any refs where not (closed or urgent)) { assign N to 3 } }
        }
        """;

    [Test]
    public async Task QuantifierWherePredicates_UseSameNotPrecedence_OnBothHosts() {
        var scenario = ParityScenario.FromDsl(QuantifierDsl, "NotQuantifierParity");
        var outcomes = await scenario.AssertAgree(side => {
            var open = side.Create("Ref", ("closed", false), ("urgent", false), ("score", 2L));
            side.Create("Holder", ("refs", new[] { open! }));
            side.Invoke("CheckNotAnd");
            side.Invoke("CheckNotCmp");
            side.Invoke("CheckGrouped");

            var urgentClosed = side.Create("Ref", ("closed", true), ("urgent", true), ("score", 1L));
            side.Create("Holder", ("refs", new[] { urgentClosed! }));
            side.Invoke("CheckNotAnd");
            side.Invoke("CheckNotCmp");
            side.Invoke("CheckGrouped");
        });

        // open: not closed and urgent = true and false = false; not score == 1 = not false = true; grouped true.
        await Assert.That(outcomes[2].State["N"]).IsEqualTo("0");
        await Assert.That(outcomes[3].State["N"]).IsEqualTo("2");
        await Assert.That(outcomes[4].State["N"]).IsEqualTo("3");
        // closed+urgent: not closed and urgent = false; not score == 1 = not true = false; grouped false.
        await Assert.That(outcomes[7].State["N"]).IsEqualTo("0");
        await Assert.That(outcomes[8].State["N"]).IsEqualTo("0");
        await Assert.That(outcomes[9].State["N"]).IsEqualTo("0");
    }

    [Test]
    public async Task RequireNot_StillNegatesNamedPolicy_AndInlineExpressionKeepsThePolicyName() {
        var (domain, analysis) = EvolvedDomain.FromDsl(Dsl);
        await Assert.That(analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();

        var item = domain.Types.OfType<Entity>().Single(e => e.Name == "Item");
        var runOr = item.Actions.Single(a => a.Name == "RunOr").Policies.Single(p => p.IsInlineGuard);
        await Assert.That(runOr.Expression).IsTypeOf<Poly.DomainModeling.Ontology.Or>();
        await Assert.That(((Poly.DomainModeling.Ontology.Or)runOr.Expression).Left).IsTypeOf<Poly.DomainModeling.Ontology.Not>();
        var runNotPolicy = item.Actions.Single(a => a.Name == "RunNotPolicy").Policies.Single();
        await Assert.That(runNotPolicy.IsInlineGuard).IsFalse();
        await Assert.That(runNotPolicy.Name).IsEqualTo("not_POr");
        await Assert.That(runNotPolicy.Expression).IsTypeOf<Poly.DomainModeling.Ontology.Not>();

        var printed = new DomainDslPrinter().Print(domain);
        var (reparsed, reparsedAnalysis) = EvolvedDomain.FromDsl(printed);
        await Assert.That(reparsedAnalysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();
        await Assert.That(new DomainDslPrinter().Print(reparsed)).IsEqualTo(printed);
    }

    [Test]
    public async Task NotPrecedence_PrintsCSharpWithZeroWarnings() {
        var session = DomainSession.ForSource(DslFrontEnd.Instance, Dsl,
            ProductCatalog.AuthoringSeed, TestCatalogs.Core);
        var changes = DomainCompilation.WithSeed(new PolyDslParser(Dsl, session).Parse(), ProductCatalog.AuthoringSeed);
        var outcome = new DomainEvolution(TestCatalogs.Core, new Domain("_", [])).ApplyAndAnalyze(changes, session: session);
        if (!outcome.Succeeded)
            throw new InvalidOperationException(string.Join("; ", outcome.Analysis.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .Select(d => d.Message)));
        var files = session.Emit(outcome.Root, outcome.Analysis.RequireClean());
        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors("NotPrecedencePrint", files);
        await Assert.That(diagnostics.Select(d => d.ToString())).IsEmpty();
    }
}
