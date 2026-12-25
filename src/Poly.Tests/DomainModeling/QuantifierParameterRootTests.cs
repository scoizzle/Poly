using Poly.AbstractSyntax.Analysis;
using Poly.Compilation;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Dsl;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling;

/// <summary>
/// #1527: an in-scope entity-typed action parameter is a path-prefix root inside
/// <c>none</c>/<c>any</c>/<c>all</c>/<c>count ... where</c> predicates, for property reads, multi-hop
/// paths, named-policy leaves and both sides of comparisons. Analysis, the interpreter and printed C#
/// agree, optional hops stay absent-aware, and an inline-guard collision stays fail-closed (DMSEM007).
/// </summary>
public sealed class QuantifierParameterRootTests {
    private const string Dsl = """
        domain QuantifierParamRoot
        Org: entity {
          Id: Text default("")
          Label: Text default("")
          Blocked: Boolean default(false)
          Good: policy { not Blocked }
        }
        Caller: entity {
          Id: Text default("")
          org: Org optional
          Blocked: Boolean default(false)
          Open: policy { not Blocked }
        }
        Ref: entity {
          Id: Text default("")
          caller: Caller
        }
        Ledger: entity {
          Id: Text default("")
          refs: many Ref
          N: Number default(0)
          Add(callerDoc: Caller): action
            require none refs where caller Id == callerDoc Id
          { create in refs { caller: callerDoc } }
          CheckAny(callerDoc: Caller): action { if (any refs where caller Id == callerDoc Id) { assign N to 1 } }
          CheckAll(callerDoc: Caller): action { if (all refs where caller Id == callerDoc Id) { assign N to 2 } }
          CheckNone(callerDoc: Caller): action { if (none refs where caller Id == callerDoc Id) { assign N to 3 } }
          CheckCount(callerDoc: Caller): action { if ((count refs where caller Id == callerDoc Id) > 0) { assign N to 4 } }
          CheckBothSides(callerDoc: Caller): action { if (any refs where callerDoc Id == caller Id) { assign N to 5 } }
          CheckMulti(callerDoc: Caller): action { if (any refs where caller org Label == callerDoc org Label) { assign N to 6 } }
          CheckParamOrg(callerDoc: Caller): action { if (callerDoc org Label == "X") { assign N to 7 } }
          CheckParamOrgPolicy(callerDoc: Caller): action { if (callerDoc org Good) { assign N to 8 } }
          CheckPolicyRoots(callerDoc: Caller): action {
            if (any refs where caller Id == callerDoc Id and caller Open and callerDoc Open) { assign N to 9 }
          }
          CheckPolicyNone(callerDoc: Caller): action {
            if (none refs where caller Id == callerDoc Id and caller Open and callerDoc Open) { assign N to 10 }
          }
        }
        """;

    [Test]
    public async Task IssueRepro_RequireNoneWhereParameterId_AcceptsDistinctCaller_OnBothHosts() {
        var scenario = ParityScenario.FromDsl(Dsl, "QuantifierParamRepro");
        var outcomes = await scenario.AssertAgree(side => {
            var callerA = side.Create("Caller", ("Id", "a"));
            var callerB = side.Create("Caller", ("Id", "b"));
            side.Create("Ledger");
            side.Invoke("Add", ("callerDoc", callerA));
            side.Invoke("Add", ("callerDoc", callerA));
            side.Invoke("Add", ("callerDoc", callerB));
        });

        // 0 callerA, 1 callerB, 2 ledger, 3 Add A (ok), 4 Add A again (blocked), 5 Add B (ok).
        await Assert.That(outcomes[3].Success).IsTrue();
        await Assert.That(outcomes[3].State["refs"]).IsEqualTo("1");
        await Assert.That(outcomes[4].Success).IsFalse();
        await Assert.That(outcomes[4].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[4].State["refs"]).IsEqualTo("1");
        await Assert.That(outcomes[5].Success).IsTrue();
        await Assert.That(outcomes[5].State["refs"]).IsEqualTo("2");
    }

    [Test]
    public async Task NoneAnyAllCount_ResolveParameterRoot_OnBothHosts() {
        var scenario = ParityScenario.FromDsl(Dsl, "QuantifierParamForms");
        var outcomes = await scenario.AssertAgree(side => {
            var callerA = side.Create("Caller", ("Id", "a"));
            var callerB = side.Create("Caller", ("Id", "b"));
            var refA = side.Create("Ref", ("caller", callerA));
            side.Create("Ledger", ("refs", new[] { refA! }));
            side.Invoke("CheckAny", ("callerDoc", callerA));
            side.Invoke("CheckAll", ("callerDoc", callerA));
            side.Invoke("CheckCount", ("callerDoc", callerA));
            side.Invoke("CheckNone", ("callerDoc", callerA));
            side.Invoke("CheckNone", ("callerDoc", callerB));
            side.Invoke("CheckAny", ("callerDoc", callerB));
            side.Invoke("CheckBothSides", ("callerDoc", callerA));
        });

        // 0 callerA, 1 callerB, 2 refA, 3 ledger,
        // 4 any(a) -> 1, 5 all(a) -> 2, 6 count(a) -> 4, 7 none(a) false -> 4,
        // 8 none(b) true -> 3, 9 any(b) false -> 3, 10 both-sides(a) -> 5.
        await Assert.That(outcomes[4].State["N"]).IsEqualTo("1");
        await Assert.That(outcomes[5].State["N"]).IsEqualTo("2");
        await Assert.That(outcomes[6].State["N"]).IsEqualTo("4");
        await Assert.That(outcomes[7].State["N"]).IsEqualTo("4");
        await Assert.That(outcomes[8].State["N"]).IsEqualTo("3");
        await Assert.That(outcomes[9].State["N"]).IsEqualTo("3");
        await Assert.That(outcomes[10].State["N"]).IsEqualTo("5");
    }

    [Test]
    public async Task MultiHopPolicyAndOptionalParameterPaths_AgreeAcrossHosts() {
        var scenario = ParityScenario.FromDsl(Dsl, "QuantifierParamPaths");
        var outcomes = await scenario.AssertAgree(side => {
            var orgX = side.Create("Org", ("Id", "x"), ("Label", "X"), ("Blocked", false));
            var orgY = side.Create("Org", ("Id", "y"), ("Label", "Y"), ("Blocked", true));
            var callerA = side.Create("Caller", ("Id", "a"), ("org", orgX));
            var callerB = side.Create("Caller", ("Id", "b"), ("org", orgX));
            var callerD = side.Create("Caller", ("Id", "d"), ("org", orgY));
            var callerE = side.Create("Caller", ("Id", "e")); // no org: optional hop is absent
            var callerC = side.Create("Caller", ("Id", "c"), ("org", orgX), ("Blocked", true));
            var refA = side.Create("Ref", ("caller", callerA));
            var refC = side.Create("Ref", ("caller", callerC));

            // Matching org label on both sides (target scope and parameter root).
            side.Create("Ledger", ("refs", new[] { refA!, refC! }));
            side.Invoke("CheckMulti", ("callerDoc", callerA));
            side.Invoke("CheckPolicyRoots", ("callerDoc", callerA));

            // Different org label on the parameter root.
            side.Create("Ledger", ("refs", new[] { refA! }));
            side.Invoke("CheckMulti", ("callerDoc", callerD));
            side.Invoke("CheckParamOrg", ("callerDoc", callerD));
            side.Invoke("CheckParamOrg", ("callerDoc", callerE));
            side.Invoke("CheckParamOrgPolicy", ("callerDoc", callerD));

            // Same label on a different caller: the label path still matches.
            side.Create("Ledger", ("refs", new[] { refA! }));
            side.Invoke("CheckMulti", ("callerDoc", callerB));

            // Parameter-root property and policy leaves.
            side.Create("Ledger");
            side.Invoke("CheckParamOrg", ("callerDoc", callerA));
            side.Invoke("CheckParamOrgPolicy", ("callerDoc", callerA));

            // Policy leaves on both the quantified target and the parameter root.
            side.Create("Ledger", ("refs", new[] { refC! }));
            side.Invoke("CheckPolicyRoots", ("callerDoc", callerC));
            side.Invoke("CheckPolicyNone", ("callerDoc", callerC));
        });

        // 0 orgX, 1 orgY, 2 callerA, 3 callerB, 4 callerD, 5 callerE, 6 callerC,
        // 7 refA, 8 refC,
        // 9 ledger(refA,refC), 10 CheckMulti(a) -> 6, 11 CheckPolicyRoots(a) -> 9,
        // 12 ledger(refA), 13 CheckMulti(d) false -> 0, 14 CheckParamOrg(d) false -> 0,
        // 15 CheckParamOrg(e) absent hop false -> 0, 16 CheckParamOrgPolicy(d) false -> 0,
        // 17 ledger(refA), 18 CheckMulti(b) -> 6,
        // 19 ledger, 20 CheckParamOrg(a) -> 7, 21 CheckParamOrgPolicy(a) -> 8,
        // 22 ledger(refC), 23 CheckPolicyRoots(c) false -> 0, 24 CheckPolicyNone(c) true -> 10.
        await Assert.That(outcomes[10].State["N"]).IsEqualTo("6");
        await Assert.That(outcomes[11].State["N"]).IsEqualTo("9");
        await Assert.That(outcomes[13].State["N"]).IsEqualTo("0");
        await Assert.That(outcomes[14].State["N"]).IsEqualTo("0");
        await Assert.That(outcomes[15].State["N"]).IsEqualTo("0");
        await Assert.That(outcomes[16].State["N"]).IsEqualTo("0");
        await Assert.That(outcomes[18].State["N"]).IsEqualTo("6");
        await Assert.That(outcomes[20].State["N"]).IsEqualTo("7");
        await Assert.That(outcomes[21].State["N"]).IsEqualTo("8");
        await Assert.That(outcomes[23].State["N"]).IsEqualTo("0");
        await Assert.That(outcomes[24].State["N"]).IsEqualTo("10");
    }

    private const string ShadowDsl = """
        domain QuantifierParamScope
        Caller: entity {
          Flag: Boolean default(false)
        }
        Ref: entity {
          callerDoc: Caller
        }
        Ledger: entity {
          refs: many Ref
          N: Number default(0)
          Go(callerDoc: Caller): action {
            if (any refs where callerDoc Flag) { assign N to 1 }
          }
          Guard(callerDoc: Caller): action require none refs where callerDoc Flag { assign N to 2 }
        }
        """;

    [Test]
    public async Task PathRootCollision_RelatedNavigationWinsOverParameter_OnBothHosts() {
        var scenario = ParityScenario.FromDsl(ShadowDsl, "QuantifierParamNavWins");
        var outcomes = await scenario.AssertAgree(side => {
            var target = side.Create("Caller", ("Flag", true));
            var parameter = side.Create("Caller", ("Flag", false));
            var reference = side.Create("Ref", ("callerDoc", target));
            side.Create("Ledger", ("refs", new[] { reference! }));
            side.Invoke("Go", ("callerDoc", parameter));
            side.Invoke("Guard", ("callerDoc", parameter));
        });

        // The related entity's own navigation wins the name collision (the pre-#1527 lowering too):
        // the target nav Flag is true, so Go assigns N=1 and the none-guard refuses.
        await Assert.That(outcomes[^2].State["N"]).IsEqualTo("1");
        await Assert.That(outcomes[^1].Success).IsFalse();
        await Assert.That(outcomes[^1].FailureKind).IsEqualTo("Policy");
    }

    [Test]
    public async Task NonEntityParameterNamedLikeNavigation_KeepsTheNavigationRead() {
        var dsl = """
            domain QuantifierParamNonEntity
            Tag: entity { Label: Text default("") }
            Doc: entity {
              status: Tag optional
              N: Number default(0)
              Go(status: Text): action
                require status Label == "x"
              { assign N to 1 }
            }
            """;
        var (domain, analysis) = EvolvedDomain.FromDsl(dsl);
        await Assert.That(analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();

        var scenario = ParityScenario.FromDsl(dsl, "QuantifierParamNonEntityParity");
        var outcomes = await scenario.AssertAgree(side => {
            var tag = side.Create("Tag", ("Label", "y"));
            side.Create("Doc", ("status", tag));
            side.Invoke("Go", ("status", "ignored"));
            var tagX = side.Create("Tag", ("Label", "x"));
            side.Create("Doc", ("status", tagX));
            side.Invoke("Go", ("status", "ignored"));
        });
        await Assert.That(outcomes[2].Success).IsFalse();
        await Assert.That(outcomes[5].Success).IsTrue();
        await Assert.That(outcomes[5].State["N"]).IsEqualTo("1");
    }

    [Test]
    public async Task ParameterRootQuantifiers_PrintAndRoundTripCleanly() {
        var (domain, analysis) = EvolvedDomain.FromDsl(Dsl);
        await Assert.That(analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();

        var printed = new DomainDslPrinter().Print(domain);
        var (reparsed, reparsedAnalysis) = EvolvedDomain.FromDsl(printed);
        await Assert.That(reparsedAnalysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();
        await Assert.That(new DomainDslPrinter().Print(reparsed)).IsEqualTo(printed);

        var session = DomainSession.ForSource(DslFrontEnd.Instance, Dsl,
            ProductCatalog.AuthoringSeed, TestCatalogs.Core);
        var changes = DomainCompilation.WithSeed(new PolyDslParser(Dsl, session).Parse(), ProductCatalog.AuthoringSeed);
        var outcome = new DomainEvolution(TestCatalogs.Core, new Domain("_", [])).ApplyAndAnalyze(changes, session: session);
        if (!outcome.Succeeded)
            throw new InvalidOperationException(string.Join("; ", outcome.Analysis.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .Select(d => d.Message)));
        var files = session.Emit(outcome.Root, outcome.Analysis.RequireClean());
        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors("QuantifierParamPrint", files);
        await Assert.That(diagnostics.Select(d => d.ToString())).IsEmpty();
    }
}
