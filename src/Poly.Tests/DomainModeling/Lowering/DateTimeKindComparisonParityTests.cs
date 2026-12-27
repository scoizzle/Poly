using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.Extensions.CSharp;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #569: <c>Now</c> is one UTC clock, so a DateTime compared against it is compared as its UTC instant. A value with
/// Kind <c>Local</c> is its <c>ToUniversalTime()</c>; a <c>Utc</c> or <c>Unspecified</c> value keeps its clock time, the
/// same rule the EF column converter writes (#937). The normalization is in the lowered body, which the interpreter
/// and the printed C# both run, so the two sides cannot drift.
/// </summary>
public class DateTimeKindComparisonParityTests {
    const string Dsl = """
        domain Clinic
        uses temporal
        Appointment: entity {
          StartsAt: DateTime
          InFuture: policy { StartsAt > Now }
        }
        """;

    /// <summary>
    /// #1127: the tests build values from one whole-second UTC instant plus whole-minute offsets, so no value depends on
    /// where the wall clock's fractional second was when the test started.
    /// </summary>
    static readonly DateTime T0 = WholeSecondUtc();

    static DateTime WholeSecondUtc() {
        var now = DateTime.UtcNow;
        return new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
    }

    const string ProbeDsl = """
        domain ClinicProbe
        uses temporal
        Appointment: entity {
          StartsAt: DateTime
          Base: DateTime
          Delta: Duration optional
          InFuture: policy { StartsAt > Now }
          Measure: action { assign Delta to StartsAt - Base }
        }
        """;

    /// <summary>
    /// #1127: a value whose sub-second ticks round when one host stores or reads it. The base is a whole second at least
    /// a day ahead, so the policy answer cannot depend on the clock; the rows pin the four tick fractions around the
    /// half-millisecond boundary that a millisecond or coarser conversion rounds. The difference in whole ticks exposes
    /// any rounding below one second that the default DateTime text would hide.
    /// </summary>
    static readonly DateTime ProbeBase = T0.AddDays(1);

    [Test]
    [Arguments(DateTimeKind.Local, 0L)]
    [Arguments(DateTimeKind.Local, 4_999_999L)]
    [Arguments(DateTimeKind.Local, 5_000_000L)]
    [Arguments(DateTimeKind.Local, 9_999_999L)]
    [Arguments(DateTimeKind.Utc, 0L)]
    [Arguments(DateTimeKind.Utc, 4_999_999L)]
    [Arguments(DateTimeKind.Utc, 5_000_000L)]
    [Arguments(DateTimeKind.Utc, 9_999_999L)]
    [Arguments(DateTimeKind.Unspecified, 0L)]
    [Arguments(DateTimeKind.Unspecified, 4_999_999L)]
    [Arguments(DateTimeKind.Unspecified, 5_000_000L)]
    [Arguments(DateTimeKind.Unspecified, 9_999_999L)]
    public async Task SubSecondTicks_RoundTripTickExact_OnBothSides(DateTimeKind kind, long fractionTicks) {
        var startsAt = new DateTime(ProbeBase.Ticks + fractionTicks, kind);
        var outcomes = await ParityScenario.FromDsl(ProbeDsl, "DateTimeKind569SubSecond").AssertAgree(side => {
            side.Create("Appointment", ("StartsAt", startsAt), ("Base", ProbeBase));
            side.Invoke("Measure");
            side.EvaluatePolicy("InFuture");
        });

        var storedStartsAt = startsAt.Kind == DateTimeKind.Local ? startsAt.ToUniversalTime() : startsAt;
        await Assert.That(outcomes[0].State["StartsAt"]).IsEqualTo(storedStartsAt.ToString())
            .Because($"{kind} + {fractionTicks} ticks must round-trip on both hosts as its UTC instant (#1644)");
        await Assert.That(outcomes[1].State["Delta"]).IsEqualTo((storedStartsAt - ProbeBase).ToString())
            .Because($"{kind} + {fractionTicks} ticks must stay tick-exact through the stored value");
        await Assert.That(outcomes[^1].State["InFuture"]).IsEqualTo("True")
            .Because("the probe base is at least a day ahead of the clock");
    }

    /// <summary>A time 30 minutes ahead on the machine's own clock is in the future, whatever zone the machine is in.</summary>
    [Test]
    public async Task LocalFuture_IsInFuture_OnBothSides() {
        var startsAt = DateTime.SpecifyKind(T0.ToLocalTime().AddMinutes(30), DateTimeKind.Local);
        var outcomes = await ParityScenario.FromDsl(Dsl, "DateTimeKind569LocalFuture").AssertAgree(side => {
            side.Create("Appointment", ("StartsAt", startsAt));
            side.EvaluatePolicy("InFuture");
        });

        await Assert.That(outcomes[^1].State["InFuture"]).IsEqualTo("True")
            .Because("30 minutes ahead on the local clock is the same instant 30 minutes ahead in UTC");
    }

    /// <summary>A local time 30 minutes behind the local clock is in the past: the opposite error, for a zone ahead of UTC.</summary>
    [Test]
    public async Task LocalPast_IsNotInFuture_OnBothSides() {
        var startsAt = DateTime.SpecifyKind(T0.ToLocalTime().AddMinutes(-30), DateTimeKind.Local);
        var outcomes = await ParityScenario.FromDsl(Dsl, "DateTimeKind569LocalPast").AssertAgree(side => {
            side.Create("Appointment", ("StartsAt", startsAt));
            side.EvaluatePolicy("InFuture");
        });

        await Assert.That(outcomes[^1].State["InFuture"]).IsEqualTo("False")
            .Because("30 minutes behind the local clock is the same instant 30 minutes behind in UTC");
    }

    /// <summary>
    /// An Unspecified value IS the UTC clock (the rule #937's store converter writes and reads). It is not shifted:
    /// calling <c>ToUniversalTime()</c> on it would treat it as local and move it by the machine's offset.
    /// </summary>
    [Test]
    public async Task Unspecified_IsComparedAsTheUtcClock_OnBothSides() {
        var future = DateTime.SpecifyKind(T0.AddMinutes(30), DateTimeKind.Unspecified);
        var past = DateTime.SpecifyKind(T0.AddMinutes(-90), DateTimeKind.Unspecified);
        var outcomes = await ParityScenario.FromDsl(Dsl, "DateTimeKind569Unspecified").AssertAgree(side => {
            side.Create("Appointment", ("StartsAt", future));
            side.EvaluatePolicy("InFuture");
            side.Create("Appointment", ("StartsAt", past));
            side.EvaluatePolicy("InFuture");
        });

        await Assert.That(outcomes[1].State["InFuture"]).IsEqualTo("True")
            .Because("an Unspecified value 30 minutes ahead of the UTC clock is in the future");
        await Assert.That(outcomes[3].State["InFuture"]).IsEqualTo("False")
            .Because("an Unspecified value 90 minutes behind the UTC clock is not, and a local-time reading would move it");
    }

    /// <summary>#1550: the lowered policy normalizes through the one runtime helper, whose switch arm converts
    /// Local, fixes Unspecified to Utc without shifting ticks, and leaves Utc alone.</summary>
    [Test]
    public async Task LoweredPolicy_ComparesAsAnInstant_ThroughTheOneNormalizer() {
        var domain = EvolvedDomain.FromDsl(Dsl).Domain;
        _ = RuntimeAnalysisCache.GetOrLower(domain);

        await Assert.That(RuntimeAnalysisCache.TryGetPolicyBody(domain, "Appointment", "InFuture", out var body)).IsTrue();
        var members = Nodes(body!).OfType<Member>().Select(m => m.MemberName).ToList();
        await Assert.That(members).Contains("ToUtc");
        await Assert.That(members).Contains("UtcNow");
        var helper = SupportSides.SupportUnitText();
        await Assert.That(helper).Contains("DateTimeInstant");
        await Assert.That(helper).Contains("DateTimeKind.Local");
        await Assert.That(helper).Contains("DateTimeKind.Unspecified");
        await Assert.That(helper).Contains("ToUniversalTime");
        await Assert.That(helper).Contains("SpecifyKind");
    }

    const string NormalizationDsl = """
        domain Clinic1550
        uses temporal
        Appointment: entity {
          StartsAt: DateTime
          Matches: Boolean default(false)
          SameAt: action (at: DateTime, eventAt: DateTime) {
            assign Matches to at == eventAt
          }
          SameStart: action (at: DateTime) {
            assign Matches to at == StartsAt
          }
          AfterStart: action (at: DateTime) {
            assign Matches to at >= StartsAt
          }
          GuardFromStart: action (segStart: DateTime) require segStart >= StartsAt {
            assign Matches to true
          }
          Deadline: DateTime optional
          OptionalSame: action (at: DateTime) {
            assign Matches to Deadline == at
          }
          OptionalAfter: action (at: DateTime) {
            assign Matches to Deadline >= at
          }
        }
        """;

    /// <summary>#1550: every DateTime operand — property, parameter, and both sides of equality or ordering —
    /// normalizes to the UTC instant. The stored property's clock and the caller's parameter are the same
    /// instant with different Kinds, so only symmetric normalization gives the right answer on any zone.</summary>
    [Test]
    public async Task MixedKindPropertyAndParameter_CompareAsTheSameInstant_OnBothHosts() {
        var startUtc = DateTime.SpecifyKind(T0, DateTimeKind.Utc);
        var startLocal = DateTime.SpecifyKind(T0.ToLocalTime(), DateTimeKind.Local);
        var atUnspecified = DateTime.SpecifyKind(T0, DateTimeKind.Unspecified);
        var futureLocal = DateTime.SpecifyKind(T0.ToLocalTime().AddMinutes(30), DateTimeKind.Local);
        var pastLocal = DateTime.SpecifyKind(T0.ToLocalTime().AddMinutes(-30), DateTimeKind.Local);

        var outcomes = await ParityScenario.FromDsl(NormalizationDsl, "DateTimeKind1550Mixed")
            .AssertAgree(side => {
                side.Create("Appointment", ("StartsAt", startLocal));
                side.Invoke("SameStart", ("at", startUtc));
                side.Invoke("SameAt", ("at", startLocal), ("eventAt", startUtc));
                side.Invoke("SameStart", ("at", atUnspecified));
                side.Invoke("AfterStart", ("at", futureLocal));
                side.Invoke("AfterStart", ("at", pastLocal));
                side.Invoke("GuardFromStart", ("segStart", futureLocal));
                side.Create("Appointment", ("StartsAt", startUtc));
                side.Invoke("SameStart", ("at", startLocal));
                side.Invoke("SameAt", ("at", futureLocal), ("eventAt", startUtc));
            });

        await Assert.That(outcomes[1].Success).IsTrue().Because($"{outcomes[1].ExceptionType} {outcomes[1].Message}");
        await Assert.That(outcomes[1].State["Matches"]).IsEqualTo("True");
        await Assert.That(outcomes[2].Success).IsTrue().Because($"{outcomes[2].ExceptionType} {outcomes[2].Message}");
        await Assert.That(outcomes[2].State["Matches"]).IsEqualTo("True");
        await Assert.That(outcomes[3].Success).IsTrue().Because($"{outcomes[3].ExceptionType} {outcomes[3].Message}");
        await Assert.That(outcomes[3].State["Matches"]).IsEqualTo("True");
        await Assert.That(outcomes[4].State["Matches"]).IsEqualTo("True");
        await Assert.That(outcomes[5].State["Matches"]).IsEqualTo("False");
        await Assert.That(outcomes[6].Success).IsTrue().Because($"{outcomes[6].ExceptionType} {outcomes[6].Message}");
        await Assert.That(outcomes[6].State["Matches"]).IsEqualTo("True");
        await Assert.That(outcomes[7].Success).IsTrue().Because($"{outcomes[7].ExceptionType} {outcomes[7].Message}");
        await Assert.That(outcomes[8].State["Matches"]).IsEqualTo("True");
        await Assert.That(outcomes[9].State["Matches"]).IsEqualTo("False");
    }

    /// <summary>#1550: an optional DateTime keeps its lifted null comparison through the nullable
    /// normalizer: absent is not equal to, nor after, a present value; the same instant with Local/Utc
    /// Kinds is equal and ordered on both hosts.</summary>
    [Test]
    public async Task OptionalDateTime_NullPreserved_AndMixedKindsCompareAsInstant() {
        var startUtc = DateTime.SpecifyKind(T0, DateTimeKind.Utc);
        var startLocal = DateTime.SpecifyKind(T0.ToLocalTime(), DateTimeKind.Local);
        var outcomes = await ParityScenario.FromDsl(NormalizationDsl, "DateTimeKind1550Optional")
            .AssertAgree(side => {
                side.Create("Appointment", ("StartsAt", startUtc));
                side.Invoke("OptionalSame", ("at", startUtc));
                side.Invoke("OptionalAfter", ("at", startLocal));
                side.Create("Appointment", ("StartsAt", startUtc), ("Deadline", startLocal));
                side.Invoke("OptionalSame", ("at", startUtc));
                side.Invoke("OptionalAfter", ("at", startUtc));
                side.Invoke("OptionalAfter", ("at", DateTime.SpecifyKind(T0.ToLocalTime().AddMinutes(30), DateTimeKind.Local)));
            });
        await Assert.That(outcomes[1].State["Matches"]).IsEqualTo("False");
        await Assert.That(outcomes[2].State["Matches"]).IsEqualTo("False");
        await Assert.That(outcomes[4].State["Matches"]).IsEqualTo("True");
        await Assert.That(outcomes[5].State["Matches"]).IsEqualTo("True");
        await Assert.That(outcomes[6].State["Matches"]).IsEqualTo("False");
    }

    const string QuantifiedNormalizationDsl = """
        domain Billing1581
        uses temporal
        PlanChange: entity {
          EffectiveFrom: DateTime
        }
        Tenant: entity {
          changes: many PlanChange
          ChangePlan: action (at: DateTime) require none changes where EffectiveFrom >= at {
            create in changes { EffectiveFrom: at }
          }
        }
        UsageEntry: entity {
          At: DateTime
        }
        UsageLedger: entity {
          entries: many UsageEntry
          Replay: action (eventAt: DateTime) require none entries where At == eventAt {
            create in entries { At: eventAt }
          }
        }
        """;

    /// <summary>#1581: a quantified predicate's parameter side must normalize through the same
    /// <c>DateTimeInstant.ToUtc</c> helper as its element side, on both operands.</summary>
    [Test]
    public async Task QuantifiedDateTimes_NormalizeBothOperandsInLoweredCode() {
        var (domain, analysis) = EvolvedDomain.FromDsl(QuantifiedNormalizationDsl);
        var cs = new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean()));
        // The guard is lowered into the __BodyOf method, which carries the loop; the element and parameter
        // operands of both quantified guards each call the one normalizer.
        await Assert.That(System.Text.RegularExpressions.Regex.Matches(cs,
            @"DateTimeInstant\.ToUtc\(").Count).IsGreaterThanOrEqualTo(4);
        await Assert.That(cs).Contains("DateTimeInstant.ToUtc(at)");
        await Assert.That(cs).Contains("DateTimeInstant.ToUtc(eventAt)");
        await Assert.That(cs).Contains("Poly.Runtime.DateTimeInstant.ToUtc(__item");
    }

    /// <summary>#1581: an earlier instant expressed as Local is still earlier inside the none-where guard, so a
    /// back-dated plan change is refused; a later instant is accepted.</summary>
    [Test]
    public async Task QuantifiedOrdering_AcceptsMixedKinds_AndRefusesBackdatedLocalInstant() {
        var existing = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var earlierLocal = existing.AddHours(-3).ToLocalTime();
        var laterLocal = existing.AddHours(1).ToLocalTime();
        var outcomes = await ParityScenario.FromDsl(QuantifiedNormalizationDsl, "DateTimeKind1581Ordering")
            .AssertAgree(side => {
                side.Create("Tenant");
                side.Invoke("ChangePlan", ("at", existing));
                side.Invoke("ChangePlan", ("at", earlierLocal));
                side.Invoke("ChangePlan", ("at", laterLocal));
            });

        await Assert.That(outcomes[1].Success).IsTrue().Because($"{outcomes[1].ExceptionType} {outcomes[1].Message}");
        await Assert.That(outcomes[2].Success).IsFalse().Because("09:00Z is before the existing 12:00Z change");
        await Assert.That(outcomes[3].Success).IsTrue().Because($"{outcomes[3].ExceptionType} {outcomes[3].Message}");
    }

    /// <summary>#1581: an idempotent replay with the same instant expressed as Local matches the stored Utc
    /// entry inside the equality quantifier, so it is refused instead of counted twice.</summary>
    [Test]
    public async Task QuantifiedEquality_MatchesSameInstant_AcrossLocalAndUtc() {
        var existing = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var sameLocal = existing.ToLocalTime();
        var outcomes = await ParityScenario.FromDsl(QuantifiedNormalizationDsl, "DateTimeKind1581Replay")
            .AssertAgree(side => {
                side.Create("UsageLedger");
                side.Invoke("Replay", ("eventAt", existing));
                side.Invoke("Replay", ("eventAt", sameLocal));
            });

        await Assert.That(outcomes[1].Success).IsTrue().Because($"{outcomes[1].ExceptionType} {outcomes[1].Message}");
        await Assert.That(outcomes[2].Success).IsFalse().Because("the same instant is already recorded");
    }

    static IEnumerable<Node> Nodes(Node node) {
        yield return node;
        foreach (var child in node.Children) {
            if (child is null)
                continue;
            foreach (var nested in Nodes(child))
                yield return nested;
        }
    }
}