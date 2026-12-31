using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// #1511: inline action-parameter <c>require</c> guards (<c>Policy.IsInlineGuard</c>) refine action parameters (and
/// entity properties) through the one shared refiner, so constrained assigns and create / create-in initializers
/// compile without <c>DMCS003</c> when the guard proves the bound and still warn when it does not.
/// </summary>
public sealed class InlineActionGuardNarrowingTests {
    private static (Domain Domain, AnalysisResult Analysis) Analyze(string dsl) => EvolvedDomain.FromDsl(dsl);

    private static WriteVerificationFacts Facts(Domain domain, AnalysisResult analysis) =>
        analysis.GetMetadata<WriteVerificationFacts>(domain)
        ?? throw new InvalidOperationException("no write-verification facts were recorded");

    private static List<Diagnostic> ConstraintFindings(AnalysisResult analysis) =>
        analysis.Diagnostics
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .Where(d => d.Code is DomainModelDiagnosticCodes.ConstraintUndecided
                or DomainModelDiagnosticCodes.EffectConstraintViolation
                or DomainModelDiagnosticCodes.ConstraintSatisfiability)
            .ToList();

    private static bool HasConstraintFinding(AnalysisResult analysis) =>
        ConstraintFindings(analysis).Count > 0;

    // ── #1511 repro: Length guards on an action parameter ───────────────

    [Test]
    public async Task Issue1511_Assign_LengthGuardsDischargeDmcs003() {
        var (domain, analysis) = Analyze("""
            domain Repro
            uses persistence

            Item: entity {
              Id: Text unique prefixed("item_")
              Name: Text length(1, 1024)

              Rename(name: Text): action
                require Length(name) > 0
                require Length(name) <= 1024
              {
                assign Name to name
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsEmpty().Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(1);
    }

    [Test]
    public async Task Issue1511_Create_LengthGuardsDischargeDmcs003() {
        var (domain, analysis) = Analyze("""
            domain Repro

            Item: entity {
              Label: Text length(1, 1024)
            }

            Batch: entity {
              Add(label: Text): action
                require Length(label) > 0
                require Length(label) <= 1024
              {
                create Item { Label: label }
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsEmpty().Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(1);
    }

    [Test]
    public async Task Issue1511_CreateIn_LengthGuardsDischargeDmcs003() {
        var (domain, analysis) = Analyze("""
            domain Repro

            Item: entity {
              Label: Text length(1, 1024)
            }

            Batch: entity {
              items: many Item

              Add(label: Text): action
                require Length(label) > 0
                require Length(label) <= 1024
              {
                create in items { Label: label }
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsEmpty().Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(1);
    }

    // ── numeric range / equality inline parameter guards ────────────────

    [Test]
    public async Task NumericRangeGuards_OnParameter_DischargeDmcs003() {
        var (domain, analysis) = Analyze("""
            domain Numeric

            Order: entity {
              Total: Number range(1, 100)

              Set(amount: Number): action
                require amount > 0
                require amount <= 100
              {
                assign Total to amount
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsEmpty().Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(1);
    }

    [Test]
    public async Task NumericRangeGuards_OnParameter_CreateInitializerIsVerified() {
        var (domain, analysis) = Analyze("""
            domain Numeric

            Item: entity {
              Qty: Number range(1, 100)
            }

            Batch: entity {
              Make(amount: Number): action
                require amount > 0
                require amount <= 100
              {
                create Item { Qty: amount }
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsEmpty().Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(1);
    }

    [Test]
    public async Task EqualityGuard_OnParameter_PointRangeDischargesDmcs003() {
        var (domain, analysis) = Analyze("""
            domain Numeric

            Item: entity {
              Kind: Number range(5, 5)

              Set(kind: Number): action
                require kind == 5
              {
                assign Kind to kind
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsEmpty().Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(1);
    }

    [Test]
    public async Task NotEqualGuard_AfterLowerBound_NarrowsIntegralParameterEndpoint() {
        var (domain, analysis) = Analyze("""
            domain Numeric

            Item: entity {
              Count: Number range(1, 100)

              Set(amount: Number): action
                require amount >= 0
                require amount != 0
                require amount <= 100
              {
                assign Count to amount
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsEmpty().Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(1);
    }

    [Test]
    public async Task LengthGuard_StrictEndpoints_OnParameter_AreVerified() {
        var (domain, analysis) = Analyze("""
            domain Repro

            Item: entity {
              Name: Text length(1, 1024)

              Rename(name: Text): action
                require Length(name) >= 1
                require Length(name) < 1025
              {
                assign Name to name
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsEmpty().Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(1);
    }

    [Test]
    public async Task LengthEqualityGuard_OnParameter_IsVerified() {
        var (domain, analysis) = Analyze("""
            domain Repro

            Item: entity {
              Name: Text length(1, 1024)

              Rename(name: Text): action
                require Length(name) == 5
              {
                assign Name to name
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsEmpty().Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(1);
    }

    [Test]
    public async Task LengthNotEqualZeroGuard_ExcludesEmpty_AndConjunctionIsVerified() {
        var (domain, analysis) = Analyze("""
            domain Repro

            Item: entity {
              Name: Text length(1, 1024)

              Rename(name: Text): action
                require Length(name) != 0
                require Length(name) <= 1024
              {
                assign Name to name
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsEmpty().Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(1);
    }

    [Test]
    public async Task LengthNotEqualNegatedEquality_ExcludesEmpty_AndConjunctionIsVerified() {
        var (domain, analysis) = Analyze("""
            domain Repro

            Item: entity {
              Name: Text length(1, 1024)

              Rename(name: Text): action
                require not (Length(name) == 0)
                require Length(name) <= 1024
              {
                assign Name to name
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsEmpty().Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(1);
    }

    // ── entity property Length guard uses the same refiner ──────────────

    [Test]
    public async Task LengthGuard_OnProperty_NarrowsDeclaredLength() {
        var (domain, analysis) = Analyze("""
            domain Repro

            Item: entity {
              Source: Text length(1, 2048)
              Target: Text length(1, 1024)

              Copy: action
                require Length(Source) > 0
                require Length(Source) <= 1024
              {
                assign Target to Source
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsEmpty().Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(1);
    }

    // ── soundness: weak or partial guards keep the warning ──────────────

    [Test]
    public async Task LengthGuard_UpperBoundWiderThanTarget_StillWarnsDmcs003() {
        var (domain, analysis) = Analyze("""
            domain Repro

            Item: entity {
              Name: Text length(1, 1024)

              Rename(name: Text): action
                require Length(name) > 0
                require Length(name) <= 2048
              {
                assign Name to name
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings.Any(f => f.Code == DomainModelDiagnosticCodes.ConstraintUndecided
            && f.Severity == DiagnosticSeverity.Warning)).IsTrue()
            .Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(0);
    }

    [Test]
    public async Task LengthGuard_MissingLowerBound_StillWarnsDmcs003() {
        var (domain, analysis) = Analyze("""
            domain Repro

            Item: entity {
              Name: Text length(1, 1024)

              Rename(name: Text): action
                require Length(name) <= 1024
              {
                assign Name to name
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings.Any(f => f.Code == DomainModelDiagnosticCodes.ConstraintUndecided
            && f.Severity == DiagnosticSeverity.Warning)).IsTrue()
            .Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(0);
    }

    [Test]
    public async Task LengthGuard_MissingUpperBound_StillWarnsDmcs003() {
        var (domain, analysis) = Analyze("""
            domain Repro

            Item: entity {
              Name: Text length(1, 1024)

              Rename(name: Text): action
                require Length(name) > 0
              {
                assign Name to name
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings.Any(f => f.Code == DomainModelDiagnosticCodes.ConstraintUndecided
            && f.Severity == DiagnosticSeverity.Warning)).IsTrue()
            .Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(0);
    }

    [Test]
    public async Task LengthGuard_Disjunction_DoesNotGuaranteeBounds_StillWarnsDmcs003() {
        var (domain, analysis) = Analyze("""
            domain Repro

            Item: entity {
              Name: Text length(1, 1024)

              Rename(name: Text): action
                require Length(name) > 0 or Length(name) <= 1024
              {
                assign Name to name
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings.Any(f => f.Code == DomainModelDiagnosticCodes.ConstraintUndecided
            && f.Severity == DiagnosticSeverity.Warning)).IsTrue()
            .Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(0);
    }

    [Test]
    public async Task LengthGuard_DisjunctionWhoseHullIsInside_IsVerified() {
        var (domain, analysis) = Analyze("""
            domain Repro

            Item: entity {
              Name: Text length(1, 1024)

              Rename(name: Text): action
                require (Length(name) > 0 and Length(name) <= 1024)
                  or (Length(name) >= 1 and Length(name) <= 512)
              {
                assign Name to name
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsEmpty().Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(1);
    }

    [Test]
    public async Task NumericGuard_WiderThanTarget_StillWarns() {
        var (domain, analysis) = Analyze("""
            domain Numeric

            Order: entity {
              Total: Number range(1, 100)

              Set(amount: Number): action
                require amount > 0
                require amount <= 200
              {
                assign Total to amount
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsNotEmpty()
            .Because("an upper bound of 200 must not discharge range(1, 100)");
        await Assert.That(findings.Any(f => f.Severity is DiagnosticSeverity.Warning or DiagnosticSeverity.Error)).IsTrue();
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(0);
    }

    [Test]
    public async Task NumericGuard_MissingLowerBound_StillWarns() {
        var (domain, analysis) = Analyze("""
            domain Numeric

            Order: entity {
              Total: Number range(1, 100)

              Set(amount: Number): action
                require amount <= 100
              {
                assign Total to amount
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsNotEmpty()
            .Because("an absent lower bound must not discharge range(1, 100)");
        await Assert.That(findings.Any(f => f.Severity is DiagnosticSeverity.Warning or DiagnosticSeverity.Error)).IsTrue();
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(0);
    }

    [Test]
    public async Task LengthGuard_OnOptionalProperty_ThatHoldsForNull_DoesNotEmptyIt() {
        var (_, analysis) = Analyze("""
            domain Repro

            Item: entity {
              Note: Text optional length(5, 5)

              Clear: action
                require Length(Note) <= 0
              {
                assign Note to Note
              }
            }
            """);

        var findings = analysis.Diagnostics
            .Where(d => d.Code == DomainModelDiagnosticCodes.ConstraintSatisfiability)
            .Where(d => d.Message.Contains("unsatisfiable preconditions", StringComparison.Ordinal))
            .Select(d => d.Message)
            .ToList();
        await Assert.That(findings).IsEmpty().Because(string.Join(" | ", findings));
    }

    [Test]
    public async Task ParameterAccess_WithInlineLengthGuard_IsVerifiedThroughPostconditionPath() {
        // Programmatic ParameterAccess (not the DSL's PropertyAccess) exercises the same guard refinement and
        // the guarded-parameter write path.
        var text = new PrimitiveType("Text", PrimitiveSemantics.Text, []);
        var name = DomainExpression.Parameter("name");
        var length = DomainExpression.Call("Length", [name]);
        var guard = new Policy("__require_0", DomainExpression.And(
            DomainExpression.GreaterThan(length, DomainExpression.Literal(0L)),
            DomainExpression.LessThanOrEqual(length, DomainExpression.Literal(1024L)))) { IsInlineGuard = true };
        var rename = new Poly.DomainModeling.Ontology.Action("Rename", InvocationResult.Void,
            [new Property("name", new DomainTypeReference("Text"), [])],
            [new AssignEffect(DomainExpression.Property("Name"), DomainExpression.Parameter("name"))],
            [guard]);
        var item = new Entity("Item",
            [new Property("Name", new DomainTypeReference("Text"), [new LengthConstraint(1, 1024)])],
            [rename], [], []);
        var domain = DomainTestFactory.Create("Repro", [text, item], []);

        var analysis = TestCatalogs.Analyze(domain);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsEmpty().Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(1);
    }

    [Test]
    public async Task BodyCondition_SameNamedDecimalParameterAndIntegralProperty_DoesNotAssumeIntegral() {
        // The parameter shares its name with a Number property; the action body condition reads the Decimal
        // parameter (runtime parameter scope). Its strict comparison must stay inclusive, so 0.5 is possible.
        var (domain, analysis) = Analyze("""
            domain Collision

            Item: entity {
              amount: Number
              Price: Decimal range(1, 1000)

              Set(amount: Decimal): action {
                if (amount > 0 and amount <= 1000) { assign Price to amount }
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsNotEmpty()
            .Because("a Decimal parameter with range (0, 1000] can be 0.5 and fall outside range(1, 1000)");
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(0);
    }

    [Test]
    public async Task SelfInvoke_CalleeInlineGuard_VerifiesCalleeWrite() {
        var (_, analysis) = Analyze("""
            domain Invoke

            Item: entity {
              Name: Text length(1, 1024)

              Rename(name: Text): action
                require Length(name) > 0
                require Length(name) <= 1024
              {
                assign Name to name
              }

              Outer(other: Text): action { invoke Rename(name: other) }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsEmpty().Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
    }

    [Test]
    public async Task CrossEntityInvoke_CalleeInlineGuard_VerifiesCalleeWrite() {
        var (_, analysis) = Analyze("""
            domain Invoke

            Caller: entity {
              target: Target
              Go(other: Text): action { invoke target.Rename(name: other) }
            }

            Target: entity {
              Name: Text length(1, 1024)

              Rename(name: Text): action
                require Length(name) > 0
                require Length(name) <= 1024
              {
                assign Name to name
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsEmpty().Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
    }

    [Test]
    public async Task InlineGuard_OnOneParameter_DoesNotNarrowAnotherParameter() {
        var (domain, analysis) = Analyze("""
            domain Scope

            Item: entity {
              Name: Text length(1, 1024)

              Rename(name: Text, other: Text): action
                require Length(other) > 0
                require Length(other) <= 1024
              {
                assign Name to name
              }
            }
            """);

        await Assert.That(ConstraintFindings(analysis).Any(f =>
            f.Code == DomainModelDiagnosticCodes.ConstraintUndecided
            && f.Severity == DiagnosticSeverity.Warning)).IsTrue();
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(0);
    }

    // ── #1775: guarded parameter and member access after cross-entity invokes ───────────────

    [Test]
    public async Task Issue1775_LimitGuardAfterBranchWithCrossEntityInvokes_IsVerified() {
        var (domain, analysis) = Analyze("""
            domain ReproLimit
            uses persistence

            Target: entity {
              Id: Text unique prefixed("t_")
              CheckValue: action (amount: Number)
                require amount >= 0
              {
              }
            }

            Entry: entity {
              Id: Text unique prefixed("e_")
              limit: Number range(0, )
            }

            Holder: entity {
              Id: Text unique prefixed("h_")
              target: Target
              entries: many Entry

              Make: action (limitValue: Number)
                require limitValue >= 0
              {
                if (limitValue > 0) {
                  invoke target.CheckValue(amount: limitValue)
                } else {
                  invoke target.CheckValue(amount: 0)
                }
                create in entries {
                  limit: limitValue
                }
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsEmpty().Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(1);
    }

    [Test]
    public async Task Issue1775_LimitGuardControl_WithoutBranch_IsVerified() {
        var (domain, analysis) = Analyze("""
            domain ReproLimit
            uses persistence

            Target: entity {
              Id: Text unique prefixed("t_")
              CheckValue: action (amount: Number)
                require amount >= 0
              {
              }
            }

            Entry: entity {
              Id: Text unique prefixed("e_")
              limit: Number range(0, )
            }

            Holder: entity {
              Id: Text unique prefixed("h_")
              target: Target
              entries: many Entry

              Make: action (limitValue: Number)
                require limitValue >= 0
              {
                create in entries {
                  limit: limitValue
                }
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsEmpty().Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(1);
    }

    [Test]
    public async Task Issue1775_MemberAccessLengthGuards_AreVerified() {
        var (domain, analysis) = Analyze("""
            domain ReproMember
            uses persistence

            Payload: value {
              Code: Text
            }

            Entry: entity {
              Id: Text unique prefixed("e_")
              label: Text length(1, 128)
            }

            Holder: entity {
              Id: Text unique prefixed("h_")
              entries: many Entry

              Make: action (payload: Payload)
                require Length(payload.Code) > 0
                require Length(payload.Code) <= 128
              {
                create in entries {
                  label: payload.Code
                }
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsEmpty().Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(1);
    }

    [Test]
    public async Task Issue1775_MemberAccessControl_DirectTextParameter_IsVerified() {
        var (domain, analysis) = Analyze("""
            domain ReproMember
            uses persistence

            Entry: entity {
              Id: Text unique prefixed("e_")
              label: Text length(1, 128)
            }

            Holder: entity {
              Id: Text unique prefixed("h_")
              entries: many Entry

              Make: action (labelValue: Text)
                require Length(labelValue) > 0
                require Length(labelValue) <= 128
              {
                create in entries {
                  label: labelValue
                }
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings).IsEmpty().Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(1);
    }

    [Test]
    public async Task Issue1775_InsufficientParameterGuardAfterCrossEntityInvoke_StillWarns() {
        var (_, analysis) = Analyze("""
            domain ReproLimit
            uses persistence

            Target: entity {
              Id: Text unique prefixed("t_")
              CheckValue: action (amount: Number)
                require amount >= 0
              {
              }
            }

            Entry: entity {
              Id: Text unique prefixed("e_")
              limit: Number range(5, )
            }

            Holder: entity {
              Id: Text unique prefixed("h_")
              target: Target
              entries: many Entry

              Make: action (limitValue: Number)
                require limitValue >= 1
              {
                if (limitValue > 0) {
                  invoke target.CheckValue(amount: limitValue)
                } else {
                  invoke target.CheckValue(amount: 0)
                }
                create in entries {
                  limit: limitValue
                }
              }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings.Any(f => f.Severity == DiagnosticSeverity.Warning)).IsTrue()
            .Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
    }

    [Test]
    public async Task Issue1775_CrossEntityInvokeWriteBack_GuardedPropertyStillWarns() {
        var (_, analysis) = Analyze("""
            domain WriteBack

            Item: entity { Qty: Number range(0, 10) }

            Order: entity {
              Qty: Number range(0, 100)
              line: one Line optional
              Small: policy { Qty <= 10 }
              Bump: action { assign Qty to 50 }
              Go: action require Small {
                if (Qty >= 0) { invoke line.Poke } else { invoke line.Poke }
                create Item { Qty: Qty }
              }
            }

            Line: entity {
              order: one Order optional
              Poke: action { invoke order.Bump }
            }
            """);

        var findings = ConstraintFindings(analysis);
        await Assert.That(findings.Any(f => f.Severity == DiagnosticSeverity.Warning)).IsTrue()
            .Because(string.Join(" | ", findings.Select(f => f.Code + ": " + f.Message)));
    }

    [Test]
    public async Task DeclaredFunctionNamedLength_DoesNotNarrowAsTheBuiltin() {
        var (domain, analysis) = Analyze("""
            domain Shadow

            Length: function (t: Text) -> Number = 3

            Item: entity {
              Name: Text length(1, 1024)

              Rename(name: Text): action
                require Length(name) > 0
                require Length(name) <= 1024
              {
                assign Name to name
              }
            }
            """);

        await Assert.That(ConstraintFindings(analysis).Any(f =>
            f.Code == DomainModelDiagnosticCodes.ConstraintUndecided
            && f.Severity == DiagnosticSeverity.Warning)).IsTrue();
        await Assert.That(Facts(domain, analysis).Verified).IsEqualTo(0);
    }
}
