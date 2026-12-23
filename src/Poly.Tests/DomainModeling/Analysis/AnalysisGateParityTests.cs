using System.Reflection;

using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.Introspection.CommonLanguageRuntime;

using Assignment = Poly.AbstractSyntax.Nodes.Assignment;
using Constant = Poly.AbstractSyntax.Nodes.Constant;
using DmPrimitive = Poly.DomainModeling.Ontology.PrimitiveType;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// GateParity (#679, T-05): a document analysis accepts is accepted by every door, the VM, the generated C# and
/// <c>poly check</c>. <see cref="GateParity"/> runs them; each row here is a document and the steps it simulates.
/// </summary>
public class AnalysisGateParityTests {
    private static bool Evaluated(HarnessStep step) =>
        step.Data?["result"] is { } result
            ? result.GetValue<bool>()
            : throw new InvalidOperationException($"Evaluate step {step.Index} has no 'result': {step.Data?.ToJsonString()} ({step.Summary})");

    private static readonly SimStep[] OpenTwiceThenEvaluate = [
        SimStep.Create("Cust", alias: "c"),
        SimStep.Invoke("c", "Open"),
        SimStep.Invoke("c", "Open"),
        SimStep.Evaluate("Cust", "Big", "c"),
        SimStep.Evaluate("Cust", "Exact", "c"),
    ];

    private sealed record GateCase(
        string Id, string Input, string Expected, Func<Task<CaseObservation>> Run);

    private static async Task RunGateCases(string suite, params GateCase[] cases) {
        var tests = cases.Select(c => new TestCase(c.Id, c.Input, c.Expected, async _ => await c.Run())).ToList();
        await CaseRunner.RunAsync(suite, tests, expectedCount: cases.Length);
    }

    private static CaseObservation GateVerdict(GateParityResult result, string expected) {
        var problems = new List<string>();
        if (result.Analysis != expected.StartsWith("accepted", StringComparison.Ordinal))
            problems.Add($"analysis={result.Analysis}");
        if (expected.StartsWith("accepted", StringComparison.Ordinal) && !result.Holds)
            problems.Add($"doors disagree: {result}");
        if (expected.StartsWith("refused", StringComparison.Ordinal) && result.AnalysisSummary.Length == 0)
            problems.Add("refusal has no summary");
        return problems.Count == 0
            ? CaseObservation.Pass(result.ToString())
            : CaseObservation.Fail($"{result}; {string.Join("; ", problems)}", [result.ToString(), .. problems]);
    }

    private static string Bank(string balanceType, string exact) => $$"""
        domain T
        Cust: entity {
          accounts: many Acct
          Big: policy { sum accounts Bal > 100 }
          Exact: policy { sum accounts Bal == {{exact}} }
          Open: action { create in accounts { Bal: {{(balanceType == "Decimal" ? "1.5" : "2")}} } }
        }
        Acct: entity {
          Bal: {{balanceType}}
        }
        """;

    /// <summary>The control row: the same aggregate over a Number property, every door agrees on master.</summary>
    [Test]
    public async Task SumOverNumberProperty_AnalysesAndSimulatesAndExportsAgree() {
        var result = GateParity.Check(Bank("Number", "4"), OpenTwiceThenEvaluate);

        await Assert.That(result.Analysis).IsTrue().Because(result.ToString());
        await Assert.That(result.Holds).IsTrue().Because(result.ToString());
    }

    /// <summary>
    /// #510: <c>sum accounts Bal</c> over a Decimal property analyses clean, so every door must run it, and the
    /// sum is the exact Decimal sum (1.5 + 1.5 == 3.0), not an Int64 accumulator the VM refuses.
    /// </summary>
    [Test]
    public async Task SumOverDecimalProperty_AnalysesAndSimulatesAndExportsAgree() {
        var result = GateParity.Check(Bank("Decimal", "3.0"), OpenTwiceThenEvaluate);

        await Assert.That(result.Analysis).IsTrue().Because(result.ToString());
        await Assert.That(result.Holds).IsTrue().Because(result.ToString());

        var surface = PolySurfaceHarness.New();
        var workspace = surface.Open("Bank");
        await Assert.That(surface.Define(workspace, Bank("Decimal", "3.0")).Success).IsTrue();
        var run = surface.Simulate(workspace, OpenTwiceThenEvaluate);
        await Assert.That(Evaluated(run.Step(3))).IsFalse();
        await Assert.That(Evaluated(run.Step(4))).IsTrue();
    }

    /// <summary>#510 as filed: the issue's document and its simulate steps, through every door.</summary>
    [Test]
    public async Task Issue510_TheFiledDocument_EveryDoorAccepts() {
        var result = GateParity.Check("""
            domain T
            Cust: entity {
              accounts: many Acct
              Big: policy { sum accounts Bal > 100 }
              Open: action { create in accounts { Bal: 1.5 } }
            }
            Acct: entity {
              Bal: Decimal
            }
            """,
            SimStep.Create("Cust", alias: "c"), SimStep.Invoke("c", "Open"), SimStep.Evaluate("Cust", "Big", "c"));

        await Assert.That(result.Analysis).IsTrue().Because(result.ToString());
        await Assert.That(result.Holds).IsTrue().Because(result.ToString());
    }

    /// <summary>
    /// Seam N1 (lock #679 6841065713, amendment 10): <c>null</c> compared with a value type is accepted by analysis
    /// through T-05 (the leniency for entity, value type and Binary against <c>null</c>); T-06 owns removing that
    /// allowance. Pinned here: the VM and the generated C# both accept it too, so no door disagrees today (no
    /// CS0019: the generated value type compares with <c>null</c>). A value type cannot be a stored property
    /// (DMSTR006), so the reachable shapes are an action parameter and a function parameter.
    /// </summary>
    private async Task ValueTypeComparedToNull_N1_IsAcceptedByEveryDoor_UntilT06(string shape, string dsl, bool invoke) {
        SimStep[] steps = invoke
            ? [SimStep.Create("Acct", """{"N":0}""", "a"), SimStep.Invoke("a", "Set", """{"m":{"Amount":2}}""")]
            : [SimStep.Create("Acct", """{"N":0}""", "a")];
        var result = GateParity.Check(dsl, steps);

        await Assert.That(result.Analysis).IsTrue().Because($"{shape}: {result}");
        await Assert.That(result.Simulate is true).IsTrue().Because($"{shape}: {result}");
        await Assert.That(result.CSharp is true).IsTrue().Because($"{shape}: {result}");
        await Assert.That(result.PolyCheck is true).IsTrue().Because($"{shape}: {result}");
    }

    private const string OrderingDomain = """
        domain T
        uses temporal
        Level: enum { Low, High }
        Money: value {
          Amount: Number
        }
        Other: entity {
          X: Number
        }
        Item: entity {
          A: Number
          B: Number
          S: Text
          U: Text
          F: Boolean
          G: Boolean
          L: Level
          M: Level
          Due: Date
          Gap: Duration optional
          Dc: Decimal
          Tm: Time
          Stamp: DateTime
          Opt: Number optional
          U1: Uuid
          U2: Uuid
          peer: Other optional
          MEMBERS
        }
        """;

    /// <summary>
    /// T-07a (#631): ordering is defined for numbers, dates and durations, and for nothing else the provider declares
    /// no ordering for. A document that orders Text, Boolean, an enum, an entity or a value type is refused with
    /// DMSEM003, where it used to pass analysis and fail the generated C# (CS0019).
    /// </summary>
    [Test]
    public async Task Ordering_OfAFamilyWithNoOrdering_IsDmsem003() =>
        await RunGateCases("analysis-gate/ordering-refused",
            new("Text", "P: policy { S < U }", "refused for Text", () => Run("Text", "P: policy { S < U }", "Text")),
            new("Boolean", "P: policy { F >= G }", "refused for Boolean", () => Run("Boolean", "P: policy { F >= G }", "Boolean")),
            new("Binary", "Blob: Binary\n  Blob2: Binary\n  P: policy { Blob > Blob2 }", "refused for Binary",
                () => Run("Binary", "Blob: Binary\n  Blob2: Binary\n  P: policy { Blob > Blob2 }", "Binary")),
            new("enum", "P: policy { L > M }", "refused for enum Level", () => Run("enum", "P: policy { L > M }", "enum Level")),
            new("entity", "P: policy { peer <= peer }", "refused for entity Other", () => Run("entity", "P: policy { peer <= peer }", "entity Other")),
            new("value type", "Cmp: action (a: Money, b: Money) { if (a < b) { assign A to 1 } }", "refused for value Money",
                () => Run("value type", "Cmp: action (a: Money, b: Money) { if (a < b) { assign A to 1 } }", "value Money")));

    static Task<CaseObservation> Run(string shape, string members, string described) {
        var result = GateParity.Check(OrderingDomain.Replace("MEMBERS", members, StringComparison.Ordinal));
        if (result.Analysis)
            return Task.FromResult(CaseObservation.Fail(result.ToString(), [$"analysis accepted; expected refusal for '{described}'"]));
        var ok = result.AnalysisSummary.Contains($"ordering is not defined for '{described}'", StringComparison.Ordinal);
        return Task.FromResult(ok
            ? CaseObservation.Pass(result.ToString())
            : CaseObservation.Fail(result.ToString(), [$"{shape}: summary did not name '{described}': {result.AnalysisSummary}"]));
    }

    /// <summary>
    /// The rule's regression rows: what the provider orders stays accepted and agrees on every door (numbers, Decimal
    /// against Number, Date, Time, DateTime, Duration, Uuid, an optional operand, a <c>match</c> result, the clock
    /// values). Every row is accepted and runs on every door.
    /// </summary>
    [Test]
    public async Task Ordering_WhatTheProviderOrders_StaysAcceptedByEveryDoor() =>
        await RunGateCases("analysis-gate/ordering-accepted",
            new("Number", "P: policy { A < B and A >= B }", "accepted by analysis and agrees on every door", () => RunAccepted("Number", "P: policy { A < B and A >= B }")),
            new("Decimal against Number", "P: policy { Dc > A }", "accepted by analysis and agrees on every door", () => RunAccepted("Decimal against Number", "P: policy { Dc > A }")),
            new("Date", "P: policy { Due > Due }", "accepted by analysis and agrees on every door", () => RunAccepted("Date", "P: policy { Due > Due }")),
            new("Date against Today", "P: policy { Due < Today }", "accepted by analysis and agrees on every door", () => RunAccepted("Date against Today", "P: policy { Due < Today }")),
            new("Time", "P: policy { Tm <= Tm }", "accepted by analysis and agrees on every door", () => RunAccepted("Time", "P: policy { Tm <= Tm }")),
            new("DateTime against Now", "P: policy { Stamp < Now }", "accepted by analysis and agrees on every door", () => RunAccepted("DateTime against Now", "P: policy { Stamp < Now }")),
            new("Duration", "P: policy { Gap <= Gap }", "accepted by analysis and agrees on every door", () => RunAccepted("Duration", "P: policy { Gap <= Gap }")),
            new("Uuid", "P: policy { U1 < U2 }", "accepted by analysis and agrees on every door", () => RunAccepted("Uuid", "P: policy { U1 < U2 }")),
            new("optional operand", "P: policy { Opt > A }", "accepted by analysis and agrees on every door", () => RunAccepted("optional operand", "P: policy { Opt > A }")),
            new("match result", "P: policy { (match { A > 1 -> 1, else -> 2 }) > B }", "accepted by analysis and agrees on every door", () => RunAccepted("match result", "P: policy { (match { A > 1 -> 1, else -> 2 }) > B }")));

    static Task<CaseObservation> RunAccepted(string shape, string members) {
        var result = GateParity.Check(OrderingDomain.Replace("MEMBERS", members, StringComparison.Ordinal),
            SimStep.Create("Item", """{"A":1,"B":2,"S":"a","U":"b","F":true,"G":false,"L":"Low","M":"High","Due":"2026-01-01","Dc":1.5,"Tm":"10:00:00","Stamp":"2026-01-01T00:00:00Z","U1":"00000000-0000-0000-0000-000000000001","U2":"00000000-0000-0000-0000-000000000002"}""", "i"));
        var problems = new List<string>();
        if (!result.Analysis) problems.Add("analysis rejected");
        if (!result.Holds) problems.Add("doors disagree");
        return Task.FromResult(problems.Count == 0
            ? CaseObservation.Pass(result.ToString())
            : CaseObservation.Fail(result.ToString(), [result.ToString(), .. problems]));
    }

    /// <summary>
    /// The optional-operand row above, evaluated (T-06a): <c>Opt &gt; A</c> is the lifted comparison, false when Opt is
    /// absent and the ordering's answer when it is present, on the simulator and on the generated C#.
    /// </summary>
    [Test]
    public async Task Ordering_OfAnOptionalOperand_IsFalseWhenAbsent_OnBothHosts() =>
        await RunGateCases("analysis-gate/optional-ordering",
            new("absent", "Opt absent", "P=False", () => RunOptionalOrdering(null, "False")),
            new("present 5", "Opt=5", "P=True", () => RunOptionalOrdering(5L, "True")),
            new("present 0", "Opt=0", "P=False", () => RunOptionalOrdering(0L, "False")));

    static async Task<CaseObservation> RunOptionalOrdering(long? opt, string answer) {
        var outcomes = await ParityScenario.FromDsl("""
            domain T
            OptOrderItem: entity {
              A: Number
              Opt: Number optional
              P: policy { Opt > A }
            }
            """, "OrderingOptionalOperand").AssertAgree(side => {
            if (opt is { } present)
                side.Create("OptOrderItem", ("A", 1L), ("Opt", present));
            else
                side.Create("OptOrderItem", ("A", 1L));
            side.EvaluatePolicy("P");
        });
        var actual = outcomes[^1].State["P"];
        return actual == answer
            ? CaseObservation.Pass($"P={actual}")
            : CaseObservation.Fail($"P={actual}", [$"expected P={answer}, got P={actual}"]);
    }

    private const string ValueEqualityDomain = """
        domain T
        Money: value {
          Amount: Number
        }
        Pair: value {
          X: Number
          Y: Number
        }
        Dec: value {
          D: Decimal
        }
        Acct: entity {
          N: Number
          Hit: policy { N == 1 }
          EqM: action (a: Money, b: Money) { if (a == b) { assign N to 1 } }
          NeM: action (a: Money, b: Money) { if (a != b) { assign N to 1 } }
          EqP: action (a: Pair, b: Pair) { if (a == b) { assign N to 1 } }
          EqD: action (a: Dec, b: Dec) { if (a == b) { assign N to 1 } }
        }
        """;

    private static bool SimulatedHit(string action, string json) {
        var surface = PolySurfaceHarness.New();
        var workspace = surface.Open("ValueEquality");
        var define = surface.Define(workspace, ValueEqualityDomain);
        if (!define.Success)
            throw new InvalidOperationException(define.Summary);
        var run = surface.Simulate(workspace, [
            SimStep.Create("Acct", """{"N":0}""", "a"), SimStep.Invoke("a", action, json), SimStep.Evaluate("Acct", "Hit", "a")]);
        return run.Step(1).Ok ? Evaluated(run.Step(2)) : throw new InvalidOperationException(run.Step(1).Summary);
    }

    private static string PrintedN(string action, Dictionary<string, object?> a, Dictionary<string, object?> b) {
        var (_, printed) = ParityScenario.FromDsl(ValueEqualityDomain, "ValueEquality").Run(side => {
            side.Create("Acct", ("N", 0L));
            side.Invoke(action, ("a", a), ("b", b));
        });
        return printed[^1].State["N"]!;
    }

    private static Dictionary<string, object?> Amount(long amount) => new() { ["Amount"] = amount };

    /// <summary>
    /// T-07a: a value type has value equality (the provider declares <c>==</c> and <c>!=</c> for it). The branch taken is
    /// observed, not acceptance: an equal pair and an unequal pair, each way round, on the simulator (the
    /// <c>poly_simulate</c> door) and on the generated C# (a record).
    /// </summary>
    [Test]
    public async Task ValueType_Equality_TakesTheBranchByValueOnEveryDoor() =>
        await RunGateCases("analysis-gate/value-equality",
            new("EqM 2 2", "EqM 2 == 2", "taken=True", () => RunValueEquality("EqM", 2L, 2L, true)),
            new("EqM 2 3", "EqM 2 == 3", "taken=False", () => RunValueEquality("EqM", 2L, 3L, false)),
            new("NeM 2 2", "NeM 2 != 2", "taken=False", () => RunValueEquality("NeM", 2L, 2L, false)),
            new("NeM 2 3", "NeM 2 != 3", "taken=True", () => RunValueEquality("NeM", 2L, 3L, true)));

    static Task<CaseObservation> RunValueEquality(string action, long left, long right, bool taken) {
        var problems = new List<string>();
        if (!GateParity.Check(ValueEqualityDomain).Holds) problems.Add("GateParity doors disagree");
        var simulated = SimulatedHit(action, "{\"a\":{\"Amount\":" + left + "},\"b\":{\"Amount\":" + right + "}}");
        if (simulated != taken) problems.Add($"simulated={simulated}");
        var printed = PrintedN(action, Amount(left), Amount(right));
        if (printed != (taken ? "1" : "0")) problems.Add($"printed={printed}");
        return Task.FromResult(problems.Count == 0
            ? CaseObservation.Pass($"simulated={simulated} printed={printed}")
            : CaseObservation.Fail(string.Join("; ", problems), problems));
    }

    /// <summary>
    /// Known wrong, owner X-06 (value-type payloads built through the lowered factory): the simulator carries a value-type
    /// argument as the JSON text of the payload (<c>RuntimeTool.JsonElementToValue</c>, kept as is by
    /// <c>ModuleInstanceExecutor.Coercion</c>) and compares it with <c>object.Equals</c> (<c>AbiEmitter.Expressions</c>), so
    /// two equal values written with the fields in another order, or <c>2</c> against <c>2.0</c> for a Decimal field, are
    /// unequal there and equal on the generated C#. Whitespace is not a difference (the surface re-serialises compactly).
    /// A .NET caller that passes equal values as dictionaries to <c>ModuleInstanceExecutor.Invoke</c> gets them unequal on
    /// the simulator too.
    /// </summary>
    private async Task ValueType_EqualityOfEqualValuesWrittenDifferently_DiffersOnTheSimulator_UntilX06(string action, string sameText, string differentText) {
        await Assert.That(SimulatedHit(action, sameText)).IsTrue();
        await Assert.That(SimulatedHit(action, differentText)).IsFalse();
        static Dictionary<string, object?> Fields(params (string Name, object Value)[] fields) => fields.ToDictionary(f => f.Name, f => (object?)f.Value);
        var (left, right) = action == "EqP"
            ? (Fields(("X", 1L), ("Y", 2L)), Fields(("Y", 2L), ("X", 1L)))
            : (Fields(("D", 2m)), Fields(("D", 2.0m)));
        await Assert.That(PrintedN(action, left, right)).IsEqualTo("1");
    }

    private static string DateDocument(string members) => $$"""
        domain T
        uses temporal
        Part: entity {
          Due: Date
          Stamp: DateTime
        }
        Item: entity {
          A: Number
          Due: Date
          Stamp: DateTime
          Gap: Duration optional
          part: Part optional
          {{members}}
        }
        """;

    /// <summary>
    /// Review F1 (fix round 1). A date minus a date is a difference only as two properties: that is the shape lowering
    /// rewrites to <c>left.Subtract(right)</c> (<c>TemporalLowering.DateAddDaysLowering</c>). Any other shape lowers
    /// to a raw subtraction, and the VM refuses it. With the analyzer's exemption widened to every date-typed operand
    /// (this round, then reverted), GateParity recorded these rows: <c>part Stamp - Stamp</c> and
    /// <c>(Stamp + A) - Stamp</c> failed <c>poly check</c> ("arithmetic operand is not numeric (got 'DateTime' and
    /// 'DateTime')"), and <c>part Due - Due</c> also failed the generated C# (CS0019 on <c>DateOnly - DateOnly</c>).
    /// So analysis rejects them, and the two-property DateTime control passes every door. T-10b owns deciding a date
    /// difference on types, in analysis and lowering together (removing row of the two-property shape rule).
    /// </summary>
    private async Task DateDifference_AnalysisAcceptsOnlyTheShapeLoweringLowers_UntilT10b(string row, string members, bool accepted) {
        var result = GateParity.Check(DateDocument(members),
            SimStep.Create("Item", """{"A":1,"Due":"2026-01-01","Stamp":"2026-01-01T00:00:00Z"}""", "i"));

        await Assert.That(result.Analysis).IsEqualTo(accepted).Because($"{row}: {result}");
        await Assert.That(result.Holds).IsTrue().Because($"{row}: {result}");
    }

    private static IReadOnlyList<string> Errors(string members) =>
        [.. new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(new PolyDslParser(DateDocument(members)).Parse()).Analysis.Diagnostics
            .Where(d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error)
            .Select(d => $"{d.Code}: {d.Message}")];

    /// <summary>
    /// Closing round, item 1: a same-family date difference of another shape is rejected with the reason, the shape
    /// lowering supports, naming the two operands the user wrote, not "arithmetic operand is not numeric".
    /// </summary>
    [Test]
    public async Task DateDifference_OfAnotherShape_SaysOnlyTwoPropertiesAreSupported() {
        await Assert.That(string.Join(" | ", Errors("Close: action { assign Gap to part Stamp - Stamp }"))).IsEqualTo(
            "DMSEM003: a date difference is supported only between two properties of the same entity " +
            "(got 'part Stamp' - 'Stamp')");
        await Assert.That(string.Join(" | ", Errors("Close: action { assign Gap to (Stamp + A) - Stamp }"))).IsEqualTo(
            "DMSEM003: a date difference is supported only between two properties of the same entity " +
            "(got '(Stamp + A)' - 'Stamp')");
        await Assert.That(Errors("Close: action { assign Gap to Stamp - Stamp }").Count).IsEqualTo(0);
    }

    private static string OffsetDocument(string members) => $$"""
        domain T
        uses temporal
        Part: entity {
          Due: Date
          Stamp: DateTime
          Len: Duration
        }
        Item: entity {
          A: Number
          D: Decimal
          Due: Date
          Due2: Date
          Stamp: DateTime
          Stamp2: DateTime
          Len: Duration
          OptDue: Date optional
          OptStamp: DateTime optional
          OptA: Number optional
          OptD: Decimal optional
          Opens: Time
          OutM: Time optional
          OutD: Date optional
          OutT: DateTime optional
          Gap: Duration optional
          part: Part optional
          {{members}}
        }
        """;

    private const string OffsetItem =
        """{"A":1,"D":2.5,"Due":"2026-01-01","Due2":"2026-01-05","Stamp":"2026-01-01T00:00:00Z","Stamp2":"2026-01-02T00:00:00Z","Len":"01:00:00","Opens":"09:00:00","OptDue":"2026-02-01","OptStamp":"2026-02-01T00:00:00Z","OptA":2,"OptD":1.5}""";

    /// <summary>
    /// T-10a: every temporal expression a DSL author can write means the same on the simulator, the generated C# and
    /// <c>poly check</c>, or is a positioned analysis error. An empty <c>refusal</c> row is a GateParity pass (analysis
    /// accepts, every door runs it); any other row is refused at analysis and its message contains the text. Probed on
    /// the base, <c>origin/stream/types</c> @ 0235f244: the refused rows failed on at least one door or the doors
    /// disagreed (the C# did not compile where the simulator ran).
    /// </summary>
    // runs on every door today
    private async Task TemporalOffset_EveryDoorAgreesOrAnalysisRefuses(string row, string members, string? args, string refusal) {
        var result = refusal.Length == 0 && !HasParameters(members) && AcceptedOffsets.Value.Holds
            ? AcceptedOffsets.Value
            : GateParity.Check(OffsetDocument(members), OffsetSteps(members, "Go", args));

        if (refusal.Length == 0) {
            await Assert.That(result.Analysis).IsTrue().Because($"{row}: {result}");
            await Assert.That(result.Holds).IsTrue().Because($"{row}: {result}");
        }
        else {
            await Assert.That(result.Analysis).IsFalse().Because($"{row}: {result}");
            await Assert.That(result.AnalysisSummary).Contains(refusal).Because($"{row}: {result}");
        }
    }

    private static bool HasParameters(string members) => members.StartsWith("Go: action (", StringComparison.Ordinal);

    private static SimStep[] OffsetSteps(string members, string name, string? args) =>
        members.Contains("policy", StringComparison.Ordinal)
            ? [SimStep.Create("Item", OffsetItem, "i"), SimStep.Evaluate("Item", name, "i")]
            : [SimStep.Create("Item", OffsetItem, "i"), SimStep.Invoke("i", name, args)];

    /// <summary>
    /// Every accepted <see cref="TemporalOffset_EveryDoorAgreesOrAnalysisRefuses"/> row without action parameters in one
    /// document, the row's member renamed <c>R{i}</c>, with the row's steps after one create. Built once for those rows.
    /// Rows with parameters keep their own document: with all of them in one, the VM refused <c>s + l</c> as
    /// <c>DateTime</c> and <c>TimeSpan</c>, which none of them does alone. When it holds,
    /// every row's member was accepted and ran on every door; when it does not, each accepted row checks its own
    /// document instead, so a failure names its row.
    /// </summary>
    private static readonly Lazy<GateParityResult> AcceptedOffsets = new(() => {
        var rows = TemporalOffsetRows!
            .Where(r => r.Refusal.Length == 0 && !HasParameters(r.Members))
            .ToArray();
        var members = rows.Select((r, i) => $"R{i}:" + r.Members["Go:".Length..]);
        var steps = rows.SelectMany((r, i) => OffsetSteps(r.Members, $"R{i}", r.Args).Skip(1));
        return GateParity.Check(OffsetDocument(string.Join("\n  ", members)),
            [SimStep.Create("Item", OffsetItem, "i"), .. steps]);
    });

    /// <summary>R6: two Date properties subtracted lower to <c>TimeSpan.FromDays(l.DayNumber - r.DayNumber)</c>; both hosts answer the day count.</summary>
    [Test]
    public async Task DateOnlyDifference_BothHostsAnswerTheDayCount() {
        const string dsl = """
            domain Span
            uses temporal
            Job: entity {
              Started: Date
              Finished: Date
              Elapsed: Duration optional
              Close: action { assign Elapsed to Finished - Started }
            }
            """;
        var outcomes = await ParityScenario.FromDsl(dsl, "T10aDateDifference").AssertAgree(side => {
            side.Create("Job", ("Started", new DateOnly(2026, 1, 1)), ("Finished", new DateOnly(2026, 1, 5)));
            side.Invoke("Close");
        });

        await Assert.That(outcomes[^1].Success).IsTrue();
        await Assert.That(outcomes[^1].State["Elapsed"]).IsEqualTo(TimeSpan.FromDays(4).ToString());
    }

    /// <summary>
    /// A read through a to-one link: an optional member compared with a bare duration is C#'s lifted comparison on every door
    /// (<c>advisor Gap</c> is 2 hours here: both orders are true), and a required member runs as before. An offset read
    /// through a link is still refused (the left of an offset must be a property).
    /// </summary>
    private async Task OptionalDurationThroughALink_RunsLifted_OffsetStaysRefused(string row, string members, string refusal, bool expected) {
        var dsl = $$"""
            domain T
            uses temporal
            Person: entity {
              Due: Date
              Len: Duration
              Gap: Duration optional
            }
            Job: entity {
              advisor: Person optional
              OutD: Date optional
              {{members}}
            }
            """;
        const string person = """{"Due":"2026-01-01","Len":"01:00:00","Gap":"02:00:00"}""";
        SimStep[] steps = [
            SimStep.Create("Person", person, "p"), SimStep.Create("Job", null, "j"), SimStep.Link("j", "advisor", "p"),
            members.Contains("policy", StringComparison.Ordinal) ? SimStep.Evaluate("Job", "Go", "j") : SimStep.Invoke("j", "Go"),
        ];
        var result = GateParity.Check(dsl, steps);

        if (refusal.Length == 0) {
            await Assert.That(result.Analysis).IsTrue().Because($"{row}: {result}");
            await Assert.That(result.Holds).IsTrue().Because($"{row}: {result}");
            // advisor Len is exactly 1 hour, so only the optional rows are strictly greater than it
            var surface = PolySurfaceHarness.New();
            var workspace = surface.Open("Link");
            await Assert.That(surface.Define(workspace, dsl).Success).IsTrue();
            var run = surface.Simulate(workspace, steps);
            await Assert.That(Evaluated(run.Step(3))).IsEqualTo(expected).Because(row);
        }
        else {
            await Assert.That(result.Analysis).IsFalse().Because($"{row}: {result}");
            await Assert.That(result.AnalysisSummary).Contains(refusal).Because($"{row}: {result}");
        }
    }

    /// <summary>
    /// T-21d (#484): an optional Date, DateTime, Time or Duration beside a REQUIRED value of the same type is C#'s lifted
    /// comparison on every door: an absent operand makes <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c>, <c>&gt;=</c> and <c>==</c>
    /// false and <c>!=</c> true. Each row is one document of twelve policies (six operators, the optional on either side) run
    /// with the optional present and absent; the simulator and the printed C# must agree (<c>AssertAgree</c>) AND equal the
    /// answer C#'s own lambdas give (<c>Cmp</c>), and <c>poly check</c> accepts the document.
    /// </summary>
    private async Task OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison(string family, string optional, string required) {
        string[] ops = ["<", "<=", ">", ">=", "==", "!="];
        var policies = ops.SelectMany((op, i) => new[] { $"P{i * 2}: policy {{ {optional} {op} {required} }}", $"P{i * 2 + 1}: policy {{ {required} {op} {optional} }}" });
        var dsl = $$"""
            domain T
            uses temporal
            Item: entity {
              Due: Date
              OptDue: Date optional
              Stamp: DateTime
              Stamp2: DateTime
              OptStamp: DateTime optional
              Opens: Time
              OptOpens: Time optional
              Len: Duration
              OptLen: Duration optional
              {{string.Join("\n  ", policies)}}
            }
            """;
        var due = new DateOnly(2026, 1, 5);
        var stamp = new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc);
        var stamp2 = new DateTime(2026, 1, 6, 0, 0, 0, DateTimeKind.Utc);
        object requiredValue = required switch {
            "Due" => due,
            "Today" => DateOnly.FromDateTime(DateTime.UtcNow),
            "(Due + 3 Days)" => due.AddDays(3),
            "Stamp" => stamp,
            "Now" => DateTime.UtcNow,
            "(Stamp + 3 Hours)" => stamp.AddHours(3),
            "Opens" => new TimeOnly(9, 0),
            "(Opens + 2 Hours)" => new TimeOnly(11, 0),
            "Len" or "1 Hours" => TimeSpan.FromHours(1),
            _ => stamp2 - stamp,
        };
        var gate = GateParity.Check(dsl, SimStep.Create("Item", """{"Due":"2026-01-05","Stamp":"2026-01-05T00:00:00Z","Stamp2":"2026-01-06T00:00:00Z","Opens":"09:00:00","Len":"01:00:00"}""", "i"), SimStep.Evaluate("Item", "P0", "i"));
        await Assert.That(gate.Analysis).IsTrue().Because(gate.ToString());
        await Assert.That(gate.Holds).IsTrue().Because(gate.ToString());

        // The optional value takes every position against the required one: less, EQUAL and greater, and absent. `Now` cannot be
        // equal (the clock moves between the host's read and the test's), so it has less and greater only; the other
        // required values are constants of the document or fixed offsets from them, and `Today` is equal within a UTC day.
        object?[] presentValues = [Shift(requiredValue, -1), .. required == "Now" ? [] : new[] { requiredValue }, Shift(requiredValue, 1), null];
        var scenario = gate.Scenario!;
        foreach (var opt in presentValues) {
            var outcomes = await scenario.AssertAgree(side => {
                var props = new List<(string, object?)> { ("Due", due), ("Stamp", stamp), ("Stamp2", stamp2), ("Opens", new TimeOnly(9, 0)), ("Len", TimeSpan.FromHours(1)) };
                if (opt is not null) props.Add((optional, opt));
                side.Create("Item", [.. props]);
                for (var i = 0; i < ops.Length * 2; i++) side.EvaluatePolicy("P" + i);
            });
            for (var i = 0; i < ops.Length * 2; i++) {
                var op = ops[i / 2];
                var optionalLeft = i % 2 == 0;
                var expected = LiftedByCSharp(opt, requiredValue, op, optionalLeft);
                await Assert.That(outcomes[i + 1].State["P" + i]).IsEqualTo(expected.ToString())
                    .Because($"{(optionalLeft ? optional + " " + op + " " + required : required + " " + op + " " + optional)} value={opt ?? "absent"}");
            }
        }
    }

    /// <summary>A value of the family one step below (-1) or above (+1) <paramref name="value"/>.</summary>
    private static object Shift(object value, int direction) => value switch {
        DateOnly d => d.AddDays(direction * 2),
        DateTime t => t.AddDays(direction * 2),
        TimeOnly t => t.AddHours(direction),
        _ => (TimeSpan)value + TimeSpan.FromMinutes(direction * 10),
    };

    /// <summary>C#'s lifted comparison of an optional with a required value, from the lambdas C# binds.</summary>
    private static bool LiftedByCSharp(object? optional, object required, string op, bool optionalLeft) {
        static bool Of<T>(Poly.Tests.Interpretation.Vm.Abi.AbiEmitterCompareDomainTests.Cmp<T> cmp, object? o, object r, string op, bool optionalLeft) where T : struct {
            T? opt = (T?)o;
            return optionalLeft ? cmp.Lifted(op, opt, (T)r) : cmp.Lifted(op, (T)r, opt);
        }
        return required switch {
            DateOnly => Of(Poly.Tests.Interpretation.Vm.Abi.AbiEmitterCompareDomainTests.DateOnlyOps, optional, required, op, optionalLeft),
            DateTime => Of(Poly.Tests.Interpretation.Vm.Abi.AbiEmitterCompareDomainTests.DateTimeOps, optional, required, op, optionalLeft),
            TimeOnly => Of(Poly.Tests.Interpretation.Vm.Abi.AbiEmitterCompareDomainTests.TimeOnlyOps, optional, required, op, optionalLeft),
            _ => Of(Poly.Tests.Interpretation.Vm.Abi.AbiEmitterCompareDomainTests.TimeSpanOps, optional, required, op, optionalLeft),
        };
    }

    private static readonly string[] Ops = ["<", "<=", ">", ">=", "==", "!="];

    /// <summary>
    /// An optional Duration reached through a to-one link, with the link present and the leaf less, equal and greater than the
    /// bare duration and absent: both hosts answer C#'s lifted comparison, in both operand orders. With the link ABSENT
    /// (<c>advisor</c> unlinked) the read is absent (#936), so the comparison answers the same rule as an absent leaf:
    /// <c>!=</c> is true and every other operator false, in both operand orders.
    /// </summary>
    [Test]
    public async Task OptionalDurationThroughALink_BothHostsAnswerTheAbsentRule() {
        var policies = Ops.SelectMany((op, i) => new[] { $"P{i * 2}: policy {{ advisor Gap {op} 1 Hours }}", $"P{i * 2 + 1}: policy {{ 1 Hours {op} advisor Gap }}" });
        var dsl = $$"""
            domain T
            uses temporal
            Person: entity {
              Gap: Duration optional
            }
            Job: entity {
              advisor: Person optional
              {{string.Join("\n  ", policies)}}
            }
            """;
        var scenario = ParityScenario.FromDsl(dsl, "T21dLink");
        var one = TimeSpan.FromHours(1);
        foreach (var gap in new TimeSpan?[] { TimeSpan.FromMinutes(30), one, TimeSpan.FromHours(2), null })
            foreach (var linked in new[] { true, false }) {
                var outcomes = await scenario.AssertAgree(side => {
                    var person = side.Create("Person", gap is { } g ? [("Gap", (object?)g)] : []);
                    side.Create("Job", linked ? [("advisor", person)] : []);
                    for (var i = 0; i < Ops.Length * 2; i++) side.EvaluatePolicy("P" + i);
                });
                for (var i = 0; i < Ops.Length * 2; i++) {
                    var op = Ops[i / 2];
                    var expected = linked
                        ? (i % 2 == 0
                            ? Poly.Tests.Interpretation.Vm.Abi.AbiEmitterCompareDomainTests.TimeSpanOps.Lifted(op, gap, one)
                            : Poly.Tests.Interpretation.Vm.Abi.AbiEmitterCompareDomainTests.TimeSpanOps.Lifted(op, one, gap))
                        : op == "!=";
                    await Assert.That(outcomes[i + 2].State["P" + i]).IsEqualTo(expected.ToString())
                        .Because($"advisor Gap {op} 1 Hours (order {i % 2}) gap={gap?.ToString() ?? "absent"} linked={linked}");
                }
            }
    }

    /// <summary>A quantifier body reads the item's optional date: an absent one is false, a present one compares.</summary>
    [Test]
    public async Task OptionalDate_InAQuantifierBody_BothHostsAnswerCSharp() {
        const string dsl = """
            domain T
            uses temporal
            Person: entity {
              OptDue: Date optional
            }
            Job: entity {
              parts: many Person
              Overdue: policy { any parts where OptDue < Today }
            }
            """;
        var scenario = ParityScenario.FromDsl(dsl, "T21dQuantifier");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var cmp = Poly.Tests.Interpretation.Vm.Abi.AbiEmitterCompareDomainTests.DateOnlyOps;
        DateOnly?[][] sets = [[null], [new DateOnly(2000, 1, 1)], [today.AddDays(30)], [null, new DateOnly(2000, 1, 1)], [null, today.AddDays(30)], []];
        foreach (var items in sets) {
            var outcomes = await scenario.AssertAgree(side => {
                var people = items.Select(d => side.Create("Person", d is { } v ? [("OptDue", (object?)v)] : [])).ToList();
                side.Create("Job", people.Count == 0 ? [] : [("parts", people)]);
                side.EvaluatePolicy("Overdue");
            });
            await Assert.That(outcomes[^1].State["Overdue"]).IsEqualTo(items.Any(d => cmp.Lifted("<", d, today)).ToString())
                .Because(string.Join(",", items.Select(d => d?.ToString() ?? "absent")));
        }
    }

    /// <summary>
    /// (The required date is named <c>Opened</c>: a property named <c>Created</c> makes the generated <c>Create</c> factory declare a
    /// local and a parameter both called <c>created</c>, CS0136, an existing generator defect unrelated to temporals.)
    /// An action gated by <c>require P</c> where <c>P</c> compares an optional date is refused while the date is absent (the
    /// comparison is false), on both hosts with the same failure kind and guard, and runs once the date is present and later;
    /// <c>not (OptDue &lt; Today)</c> is true while it is absent (the lifted <c>&lt;</c> is false and <c>not</c> flips it).
    /// </summary>
    [Test]
    public async Task OptionalDate_InARequireGateAndNegated_BothHostsAgree() {
        const string dsl = """
            domain T
            uses temporal
            Item: entity {
              Opened: Date
              OptDue: Date optional
              N: Number optional
              P: policy { OptDue >= Opened }
              Q: policy { not (OptDue < Today) }
              Go: action require P { assign N to 1 }
            }
            """;
        var scenario = ParityScenario.FromDsl(dsl, "T21dRequire");
        var opened = new DateOnly(2026, 1, 5);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var cmp = Poly.Tests.Interpretation.Vm.Abi.AbiEmitterCompareDomainTests.DateOnlyOps;

        var absent = await scenario.AssertAgree(side => {
            side.Create("Item", ("Opened", opened));
            side.Invoke("Go");
            side.EvaluatePolicy("Q");
        });
        await Assert.That(absent[1].Success).IsFalse();
        await Assert.That(absent[1].FailureGuard).IsEqualTo("P");
        await Assert.That(absent[1].FailureKind).IsNotNull();
        await Assert.That(absent[2].State["Q"]).IsEqualTo((!cmp.Lifted("<", (DateOnly?)null, today)).ToString());

        foreach (var due in new[] { opened, opened.AddDays(3) }) {
            var present = await scenario.AssertAgree(side => {
                side.Create("Item", ("Opened", opened), ("OptDue", due));
                side.Invoke("Go");
                side.EvaluatePolicy("Q");
            });
            await Assert.That(present[1].Success).IsEqualTo(cmp.Lifted(">=", (DateOnly?)due, opened)).Because($"due {due}");
            await Assert.That(present[2].State["Q"]).IsEqualTo((!cmp.Lifted("<", (DateOnly?)due, today)).ToString());
        }
        var earlier = await scenario.AssertAgree(side => {
            side.Create("Item", ("Opened", opened), ("OptDue", opened.AddDays(-1)));
            side.Invoke("Go");
        });
        await Assert.That(earlier[1].Success).IsEqualTo(cmp.Lifted(">=", (DateOnly?)opened.AddDays(-1), opened));
    }

    /// <summary>
    /// Two optional dates in a document: both absent, either absent, and both present (equal, less, greater) answer C#'s lifted
    /// comparison on both hosts. Both absent is <c>==</c> but not <c>&lt;=</c> or <c>&gt;=</c> (C#: <c>null &lt;= null</c> is false).
    /// </summary>
    [Test]
    public async Task OptionalDate_AgainstAnotherOptional_BothHostsAnswerCSharp() {
        var policies = Ops.Select((op, i) => $"P{i}: policy {{ OptDue {op} OptDue2 }}");
        var dsl = $$"""
            domain T
            uses temporal
            Item: entity {
              OptDue: Date optional
              OptDue2: Date optional
              {{string.Join("\n  ", policies)}}
            }
            """;
        var scenario = ParityScenario.FromDsl(dsl, "T21dOptOpt");
        var a = new DateOnly(2026, 1, 5);
        var cmp = Poly.Tests.Interpretation.Vm.Abi.AbiEmitterCompareDomainTests.DateOnlyOps;
        DateOnly?[][] pairs = [[null, null], [a, null], [null, a], [a, a], [a, a.AddDays(2)], [a.AddDays(2), a]];
        foreach (var pair in pairs) {
            var outcomes = await scenario.AssertAgree(side => {
                var props = new List<(string, object?)>();
                if (pair[0] is { } l) props.Add(("OptDue", l));
                if (pair[1] is { } r) props.Add(("OptDue2", r));
                side.Create("Item", [.. props]);
                for (var i = 0; i < Ops.Length; i++) side.EvaluatePolicy("P" + i);
            });
            for (var i = 0; i < Ops.Length; i++)
                await Assert.That(outcomes[i + 1].State["P" + i]).IsEqualTo(cmp.LiftedBoth(Ops[i], pair[0], pair[1]).ToString())
                    .Because($"OptDue {Ops[i]} OptDue2 {pair[0]?.ToString() ?? "absent"}/{pair[1]?.ToString() ?? "absent"}");
        }
    }

    /// <summary>The guarded forms agree with C#: the guard changes nothing (an absent optional is false).</summary>
    private async Task OptionalDate_GuardedComparison_BothHostsAgree(string condition, bool present, bool expected) {
        var dsl = $$"""
            domain T
            uses temporal
            Item: entity {
              Due: Date
              OptDue: Date optional
              P: policy { {{condition}} }
            }
            """;
        var outcomes = await ParityScenario.FromDsl(dsl, "T21dGuard" + condition.GetHashCode().ToString("X") + present).AssertAgree(side => {
            var props = new List<(string, object?)> { ("Due", new DateOnly(2026, 1, 5)) };
            if (present) props.Add(("OptDue", condition.Contains("Today", StringComparison.Ordinal) ? new DateOnly(2000, 1, 1) : new DateOnly(2026, 1, 9)));
            side.Create("Item", [.. props]);
            side.EvaluatePolicy("P");
        });

        await Assert.That(outcomes[1].State["P"]).IsEqualTo(expected.ToString());
    }

    /// <summary>R6: the earlier date on the left is a negative difference, the same on both hosts.</summary>
    [Test]
    public async Task DateOnlyDifference_Negative_BothHostsAnswerMinusTheDayCount() {
        const string dsl = """
            domain Span
            uses temporal
            Job: entity {
              Started: Date
              Finished: Date
              Elapsed: Duration optional
              Close: action { assign Elapsed to Finished - Started }
            }
            """;
        var outcomes = await ParityScenario.FromDsl(dsl, "T10aDateDifferenceNegative").AssertAgree(side => {
            side.Create("Job", ("Started", new DateOnly(2026, 1, 5)), ("Finished", new DateOnly(2026, 1, 1)));
            side.Invoke("Close");
        });

        await Assert.That(outcomes[^1].State["Elapsed"]).IsEqualTo(TimeSpan.FromDays(-4).ToString());
    }

    /// <summary>
    /// The lowering of a bare duration runs on the VM and in the printed C# for every unit with a fixed length: the same
    /// <c>TimeSpan</c>, computed here from the platform.
    /// </summary>
    private async Task BareDuration_EveryFixedUnit_BothHostsAssignTheSameTimeSpan(string unit, long amount) {
        var dsl = $$"""
            domain Sla
            uses temporal
            Job: entity {
              Budget: Duration optional
              Set: action { assign Budget to {{amount}} {{unit}} }
            }
            """;
        var expected = unit switch {
            "Milliseconds" => TimeSpan.FromMilliseconds(amount),
            "Seconds" => TimeSpan.FromSeconds(amount),
            "Minutes" => TimeSpan.FromMinutes(amount),
            "Hours" => TimeSpan.FromHours(amount),
            "Days" => TimeSpan.FromDays(amount),
            _ => TimeSpan.FromDays(amount * 7),
        };
        var outcomes = await ParityScenario.FromDsl(dsl, "T10aUnit" + unit).AssertAgree(side => {
            side.Create("Job");
            side.Invoke("Set");
        });

        await Assert.That(outcomes[^1].Success).IsTrue().Because(unit);
        await Assert.That(outcomes[^1].State["Budget"]).IsEqualTo(expected.ToString()).Because(unit);
    }

    /// <summary>
    /// The product round trip the round-trip matrix cannot make: define, export the DSL, define that text in a fresh workspace,
    /// export again. The two texts and the two models are equal, and the reread document runs.
    /// </summary>
    [Test]
    public async Task BareDurationAssign_ProductRoundTrip_RereadsAsTheSameModel() {
        const string dsl = """
            domain Sla
            uses temporal
            Job: entity {
              Len: Duration
              Fast: policy { Len < 1 Hours }
              Set: action { assign Len to 30 Minutes }
            }
            """;
        var surface = PolySurfaceHarness.New();
        var first = surface.Open("RoundTrip1");
        await Assert.That(surface.Define(first, dsl).Success).IsTrue();
        var text = surface.Export(first, "dsl").Content;
        var second = surface.Open("RoundTrip2");
        await Assert.That(surface.Define(second, text).Success).IsTrue().Because(text);

        await Assert.That(surface.Export(second, "dsl").Content).IsEqualTo(text);
        await Assert.That(surface.Inspect(second, detail: "full").Summary).IsEqualTo(surface.Inspect(first, detail: "full").Summary);
        await Assert.That(text).Contains("assign Len to 30 Minutes").And.Contains("Len < 1 Hours");
        var run = surface.Simulate(second, SimStep.Create("Job", """{"Len":"02:00:00"}""", "j"), SimStep.Invoke("j", "Set"), SimStep.Evaluate("Job", "Fast", "j"));
        await Assert.That(run.Success).IsTrue().Because(run.Summary);
    }

    /// <summary>R1: a bare duration assigned to a Duration property and compared with one answers the same value on both hosts.</summary>
    [Test]
    public async Task BareDuration_AssignedAndCompared_BothHostsAnswerTheValue() {
        const string dsl = """
            domain Sla
            uses temporal
            Job: entity {
              Budget: Duration
              Fast: policy { Budget < 1 Hours }
              Set: action { assign Budget to 30 Minutes }
            }
            """;
        var outcomes = await ParityScenario.FromDsl(dsl, "T10aDuration").AssertAgree(side => {
            side.Create("Job", ("Budget", TimeSpan.FromHours(2)));
            side.EvaluatePolicy("Fast");
            side.Invoke("Set");
            side.EvaluatePolicy("Fast");
        });

        await Assert.That(outcomes[1].State["Fast"]).IsEqualTo("False");
        await Assert.That(outcomes[3].State["Fast"]).IsEqualTo("True");
        await Assert.That(outcomes[3].State["Budget"]).IsEqualTo(TimeSpan.FromMinutes(30).ToString());
    }

    /// <summary>
    /// Probed on the base: <c>default(Now + 7 Days)</c> analysed clean and the simulator ran it, but the generated C#
    /// did not compile (CS1737, a default the printed factory cannot carry). No default lowering exists for a date
    /// operation, so analysis refuses it; <c>default(Now)</c> and <c>default(Today)</c> keep working.
    /// </summary>
    private async Task DefaultOfADateOperation_IsRefusedAtAnalysis_ClockDefaultsStay(string members, string refusal) {
        var result = GateParity.Check(OffsetDocument(members), SimStep.Create("Item", OffsetItem, "i"));

        if (refusal.Length == 0) {
            await Assert.That(result.Holds).IsTrue().Because(result.ToString());
            await Assert.That(result.Analysis).IsTrue().Because(result.ToString());
        }
        else {
            await Assert.That(result.Analysis).IsFalse().Because(result.ToString());
            await Assert.That(result.AnalysisSummary).Contains(refusal).Because(result.ToString());
        }
    }

    /// <summary>
    /// Re-probed on the base after negation became arithmetic (#1033): <c>-(match { … })</c> over a match that may be
    /// absent analysed clean, and the printed C# did not compile (CS0266, <c>long?</c> into <c>long</c>). Negation is
    /// the same arithmetic spine as <c>+ - * / %</c>, so analysis refuses it at the match and no door prints it.
    /// </summary>
    [Test]
    public async Task NegatedAbsentMatchIntoRequiredNumber_IsRefusedAtAnalysis_NotPrintedAsCS0266() {
        const string dsl = """
            domain T
            Flag: entity {
              On: Boolean default(true)
              N: Number default(0)
              Go: action { assign N to -(match { On -> 1, else -> null }) }
            }
            """;
        var result = GateParity.Check(dsl, SimStep.Create("Flag", """{"On":true}""", "f"));

        await Assert.That(result.Analysis).IsFalse().Because(result.ToString());
        await Assert.That(result.Holds).IsTrue().Because(result.ToString());
    }

    private static (Domain Domain, SumExpr Sum) SumDomain() {
        var sum = (SumExpr)DomainExpression.Sum("items", "Amount");
        var item = new Entity("Item", [new Property("Amount", new DomainTypeReference("Decimal"), [])], [], [], []);
        var host = new Entity("Host", [],
            [], [new Policy("Big", DomainExpression.GreaterThan(sum, DomainExpression.Literal(100L)))], []);
        var domain = DomainTestFactory.Create("T", [
            new DmPrimitive("Decimal", PrimitiveSemantics.Decimal, []), item, host,
        ], [new Relationship("items", new DomainTypeReference("Host"), new DomainTypeReference("Item"), RelationshipCardinality.OneToMany, [])]);
        return (domain, sum);
    }

    /// <summary>The seed lowering gives the sum's accumulator, read from the lowered policy body.</summary>
    private static object? LoweredSeed(Domain domain, AnalysisResult analysis, SumExpr sum) {
        var lowered = new DomainExpressionLoweringPass(new LoweringContext(
                new Poly.AbstractSyntax.Nodes.Parameter("this"), analysis, domain, SourceEntityName: "Host"))
            .LowerExpression(sum, new Poly.AbstractSyntax.Nodes.Parameter("this"));
        var seed = lowered.Statements.OfType<Assignment>().FirstOrDefault()
            ?? throw new InvalidOperationException("The lowered sum has no accumulator assignment.");
        return seed.Value is Constant constant
            ? constant.Value
            : throw new InvalidOperationException($"The sum's seed is not a constant: {seed.Value}.");
    }

    /// <summary>
    /// Fork B (honoured): a pack that maps <c>Decimal</c> to <c>double</c> changes the sum's type for analysis and
    /// lowering alike. Analysis types <c>sum items Amount</c> as Float64 and lowering seeds the accumulator 0.0.
    /// </summary>
    [Test]
    public async Task Sum_UnderClrOverride_AnalysisAndLoweringAgree() {
        var (domain, sum) = SumDomain();
        var builder = SessionBuilder.CreateEmpty().WithHostTargetTypeSystem(CSharpTypeSystem.Shared).LoadCore();
        builder.TypeMaps.Override("Decimal", "double");
        var analysis = builder.Build().Analyze(domain);

        var typed = analysis.GetMetadata<TypedExpressionMetadata>(sum);
        await Assert.That(typed).IsNotNull().Because("analysis states the sum's type on the node");
        await Assert.That(typed!.Type.Definition?.GetRuntimeType()).IsEqualTo(typeof(double));
        await Assert.That(LoweredSeed(domain, analysis, sum)).IsEqualTo(0.0);
    }

    /// <summary>Without an override the same sum is Decimal for both, and the seed is 0m.</summary>
    [Test]
    public async Task Sum_WithoutOverride_AnalysisAndLoweringAgreeOnDecimal() {
        var (domain, sum) = SumDomain();
        var analysis = SessionBuilder.CreateEmpty().WithHostTargetTypeSystem(CSharpTypeSystem.Shared).LoadCore().Build().Analyze(domain);

        var typed = analysis.GetMetadata<TypedExpressionMetadata>(sum);
        await Assert.That(typed).IsNotNull().Because("analysis states the sum's type on the node");
        await Assert.That(typed!.Type.Definition?.GetRuntimeType()).IsEqualTo(typeof(decimal));
        await Assert.That(LoweredSeed(domain, analysis, sum)).IsEqualTo(0m);
    }

    /// <summary>
    /// T-05b (row T-05's red test): an expression the analyzer cannot type is an analysis error, DMSEM006, not silently
    /// accepted; on master this document passes analysis and the VM refuses it. The typed control passes every door.
    /// </summary>
    [Test]
    public async Task UnresolvableExpression_IsAnalysisError() {
        const string dsl = """
            domain T
            Book: entity {
              Qty: Number default(2)
            }
            Order: entity {
              N: Number default(0)
              books: many Book
              book: Book optional
              Go: action { assign N to READ }
            }
            """;
        var untyped = GateParity.Check(dsl.Replace("READ", "books Qty", StringComparison.Ordinal),
            SimStep.Create("Order", alias: "o"), SimStep.Invoke("o", "Go"));
        await Assert.That(untyped.Analysis).IsFalse().Because(untyped.ToString());
        await Assert.That(untyped.AnalysisSummary).Contains("cannot determine the type of 'books Qty'");

        var typed = GateParity.Check(dsl.Replace("READ", "book Qty", StringComparison.Ordinal), SimStep.Create("Order", alias: "o"));
        await Assert.That(typed.Analysis).IsTrue().Because(typed.ToString());
        await Assert.That(typed.Holds).IsTrue().Because(typed.ToString());
    }

    // ValueType_EqualityOfEqualValuesWrittenDifferently_DiffersOnTheSimulator_UntilX06: every Arguments row is a case of this combined suite.
    [Test]
    public async Task ValueType_EqualityOfEqualValuesWrittenDifferently_DiffersOnTheSimulator_UntilX06_Cases() {
        var cases = new List<TestCase> {
            new("AnalysisGateParityTests/ValueType_EqualityOfEqualValuesWrittenDifferently_DiffersOnTheSimulator_UntilX06/0", "\"EqP\", \"\"\"{\"a\":{\"X\":1,\"Y\":2},\"b\":{\"X\":1,\"Y\":2}}\"\"\", \"\"\"{\"a\":{\"X\":1,\"Y\":2},\"b\":{\"Y\":2,\"X\":1}}\"\"\"", "existing assertions pass", async _ => { await ValueType_EqualityOfEqualValuesWrittenDifferently_DiffersOnTheSimulator_UntilX06("EqP", """{"a":{"X":1,"Y":2},"b":{"X":1,"Y":2}}""", """{"a":{"X":1,"Y":2},"b":{"Y":2,"X":1}}"""); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/ValueType_EqualityOfEqualValuesWrittenDifferently_DiffersOnTheSimulator_UntilX06/1", "\"EqD\", \"\"\"{\"a\":{\"D\":2},\"b\":{\"D\":2}}\"\"\", \"\"\"{\"a\":{\"D\":2},\"b\":{\"D\":2.0}}\"\"\"", "existing assertions pass", async _ => { await ValueType_EqualityOfEqualValuesWrittenDifferently_DiffersOnTheSimulator_UntilX06("EqD", """{"a":{"D":2},"b":{"D":2}}""", """{"a":{"D":2},"b":{"D":2.0}}"""); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("analysis-gate/ValueType_EqualityOfEqualValuesWrittenDifferently_DiffersOnTheSimulator_UntilX06", cases, expectedCount: 2);
    }

    // DateDifference_AnalysisAcceptsOnlyTheShapeLoweringLowers_UntilT10b: every Arguments row is a case of this combined suite.
    [Test]
    public async Task DateDifference_AnalysisAcceptsOnlyTheShapeLoweringLowers_UntilT10b_Cases() {
        var cases = new List<TestCase> {
            new("AnalysisGateParityTests/DateDifference_AnalysisAcceptsOnlyTheShapeLoweringLowers_UntilT10b/0", "\"the review's repro\", \"Ok: policy { (part Due - Due) == (Due - Due) }\", false", "existing assertions pass", async _ => { await DateDifference_AnalysisAcceptsOnlyTheShapeLoweringLowers_UntilT10b("the review's repro", "Ok: policy { (part Due - Due) == (Due - Due) }", false); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/DateDifference_AnalysisAcceptsOnlyTheShapeLoweringLowers_UntilT10b/1", "\"a path-prefixed operand\", \"Close: action { assign Gap to part Stamp - Stamp }\", false", "existing assertions pass", async _ => { await DateDifference_AnalysisAcceptsOnlyTheShapeLoweringLowers_UntilT10b("a path-prefixed operand", "Close: action { assign Gap to part Stamp - Stamp }", false); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/DateDifference_AnalysisAcceptsOnlyTheShapeLoweringLowers_UntilT10b/2", "\"a parenthesised operand\", \"Close: action { assign Gap to (Stamp + A) - Stamp }\", false", "existing assertions pass", async _ => { await DateDifference_AnalysisAcceptsOnlyTheShapeLoweringLowers_UntilT10b("a parenthesised operand", "Close: action { assign Gap to (Stamp + A) - Stamp }", false); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/DateDifference_AnalysisAcceptsOnlyTheShapeLoweringLowers_UntilT10b/3", "\"control: two DateTime properties\", \"Close: action { assign Gap to Stamp - Stamp }\", true", "existing assertions pass", async _ => { await DateDifference_AnalysisAcceptsOnlyTheShapeLoweringLowers_UntilT10b("control: two DateTime properties", "Close: action { assign Gap to Stamp - Stamp }", true); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("analysis-gate/DateDifference_AnalysisAcceptsOnlyTheShapeLoweringLowers_UntilT10b", cases, expectedCount: 4);
    }

    // OptionalDurationThroughALink_RunsLifted_OffsetStaysRefused: every Arguments row is a case of this combined suite.
    [Test]
    public async Task OptionalDurationThroughALink_RunsLifted_OffsetStaysRefused_Cases() {
        var cases = new List<TestCase> {
            new("AnalysisGateParityTests/OptionalDurationThroughALink_RunsLifted_OffsetStaysRefused/0", "\"a required Duration through a to-one link\", \"Go: policy { advisor Len > 1 Hours }\", \"\", false", "existing assertions pass", async _ => { await OptionalDurationThroughALink_RunsLifted_OffsetStaysRefused("a required Duration through a to-one link", "Go: policy { advisor Len > 1 Hours }", "", false); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/OptionalDurationThroughALink_RunsLifted_OffsetStaysRefused/1", "\"an optional Duration through a to-one link\", \"Go: policy { advisor Gap > 1 Hours }\", \"\", true", "existing assertions pass", async _ => { await OptionalDurationThroughALink_RunsLifted_OffsetStaysRefused("an optional Duration through a to-one link", "Go: policy { advisor Gap > 1 Hours }", "", true); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/OptionalDurationThroughALink_RunsLifted_OffsetStaysRefused/2", "\"the duration on the left\", \"Go: policy { 1 Hours < advisor Gap }\", \"\", true", "existing assertions pass", async _ => { await OptionalDurationThroughALink_RunsLifted_OffsetStaysRefused("the duration on the left", "Go: policy { 1 Hours < advisor Gap }", "", true); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/OptionalDurationThroughALink_RunsLifted_OffsetStaysRefused/3", "\"a Date offset read through a link\", \"Go: action { assign OutD to advisor Due + 3 Days }\", \"a date offset by a Duration value is supported only on a date property\", false", "existing assertions pass", async _ => { await OptionalDurationThroughALink_RunsLifted_OffsetStaysRefused("a Date offset read through a link", "Go: action { assign OutD to advisor Due + 3 Days }", "a date offset by a Duration value is supported only on a date property", false); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("analysis-gate/OptionalDurationThroughALink_RunsLifted_OffsetStaysRefused", cases, expectedCount: 4);
    }

    // OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison: every Arguments row is a case of this combined suite.
    [Test]
    public async Task OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison_Cases() {
        var cases = new List<TestCase> {
            new("AnalysisGateParityTests/OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison/0", "\"Date\", \"OptDue\", \"Due\"", "existing assertions pass", async _ => { await OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison("Date", "OptDue", "Due"); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison/1", "\"Date\", \"OptDue\", \"Today\"", "existing assertions pass", async _ => { await OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison("Date", "OptDue", "Today"); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison/2", "\"Date\", \"OptDue\", \"(Due + 3 Days)\"", "existing assertions pass", async _ => { await OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison("Date", "OptDue", "(Due + 3 Days)"); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison/3", "\"DateTime\", \"OptStamp\", \"Stamp\"", "existing assertions pass", async _ => { await OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison("DateTime", "OptStamp", "Stamp"); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison/4", "\"DateTime\", \"OptStamp\", \"Now\"", "existing assertions pass", async _ => { await OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison("DateTime", "OptStamp", "Now"); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison/5", "\"DateTime\", \"OptStamp\", \"(Stamp + 3 Hours)\"", "existing assertions pass", async _ => { await OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison("DateTime", "OptStamp", "(Stamp + 3 Hours)"); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison/6", "\"Time\", \"OptOpens\", \"Opens\"", "existing assertions pass", async _ => { await OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison("Time", "OptOpens", "Opens"); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison/7", "\"Time\", \"OptOpens\", \"(Opens + 2 Hours)\"", "existing assertions pass", async _ => { await OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison("Time", "OptOpens", "(Opens + 2 Hours)"); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison/8", "\"Duration\", \"OptLen\", \"Len\"", "existing assertions pass", async _ => { await OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison("Duration", "OptLen", "Len"); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison/9", "\"Duration\", \"OptLen\", \"1 Hours\"", "existing assertions pass", async _ => { await OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison("Duration", "OptLen", "1 Hours"); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison/10", "\"Duration\", \"OptLen\", \"(Stamp2 - Stamp)\"", "existing assertions pass", async _ => { await OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison("Duration", "OptLen", "(Stamp2 - Stamp)"); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("analysis-gate/OptionalTemporal_AgainstARequiredValue_BothHostsAnswerCSharpsLiftedComparison", cases, expectedCount: 11);
    }

    // OptionalDate_GuardedComparison_BothHostsAgree: every Arguments row is a case of this combined suite.
    [Test]
    public async Task OptionalDate_GuardedComparison_BothHostsAgree_Cases() {
        var cases = new List<TestCase> {
            new("AnalysisGateParityTests/OptionalDate_GuardedComparison_BothHostsAgree/0", "\"OptDue is not null and OptDue > Due\", true, true", "existing assertions pass", async _ => { await OptionalDate_GuardedComparison_BothHostsAgree("OptDue is not null and OptDue > Due", true, true); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/OptionalDate_GuardedComparison_BothHostsAgree/1", "\"OptDue is not null and OptDue > Due\", false, false", "existing assertions pass", async _ => { await OptionalDate_GuardedComparison_BothHostsAgree("OptDue is not null and OptDue > Due", false, false); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/OptionalDate_GuardedComparison_BothHostsAgree/2", "\"OptDue != null and OptDue < Today\", true, true", "existing assertions pass", async _ => { await OptionalDate_GuardedComparison_BothHostsAgree("OptDue != null and OptDue < Today", true, true); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/OptionalDate_GuardedComparison_BothHostsAgree/3", "\"OptDue != null and OptDue < Today\", false, false", "existing assertions pass", async _ => { await OptionalDate_GuardedComparison_BothHostsAgree("OptDue != null and OptDue < Today", false, false); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("analysis-gate/OptionalDate_GuardedComparison_BothHostsAgree", cases, expectedCount: 4);
    }

    // BareDuration_EveryFixedUnit_BothHostsAssignTheSameTimeSpan: every Arguments row is a case of this combined suite.
    [Test]
    public async Task BareDuration_EveryFixedUnit_BothHostsAssignTheSameTimeSpan_Cases() {
        var cases = new List<TestCase> {
            new("AnalysisGateParityTests/BareDuration_EveryFixedUnit_BothHostsAssignTheSameTimeSpan/0", "\"Milliseconds\", 1500L", "existing assertions pass", async _ => { await BareDuration_EveryFixedUnit_BothHostsAssignTheSameTimeSpan("Milliseconds", 1500L); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/BareDuration_EveryFixedUnit_BothHostsAssignTheSameTimeSpan/1", "\"Seconds\", 90L", "existing assertions pass", async _ => { await BareDuration_EveryFixedUnit_BothHostsAssignTheSameTimeSpan("Seconds", 90L); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/BareDuration_EveryFixedUnit_BothHostsAssignTheSameTimeSpan/2", "\"Minutes\", 30L", "existing assertions pass", async _ => { await BareDuration_EveryFixedUnit_BothHostsAssignTheSameTimeSpan("Minutes", 30L); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/BareDuration_EveryFixedUnit_BothHostsAssignTheSameTimeSpan/3", "\"Hours\", 5L", "existing assertions pass", async _ => { await BareDuration_EveryFixedUnit_BothHostsAssignTheSameTimeSpan("Hours", 5L); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/BareDuration_EveryFixedUnit_BothHostsAssignTheSameTimeSpan/4", "\"Days\", 3L", "existing assertions pass", async _ => { await BareDuration_EveryFixedUnit_BothHostsAssignTheSameTimeSpan("Days", 3L); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/BareDuration_EveryFixedUnit_BothHostsAssignTheSameTimeSpan/5", "\"Weeks\", 2L", "existing assertions pass", async _ => { await BareDuration_EveryFixedUnit_BothHostsAssignTheSameTimeSpan("Weeks", 2L); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("analysis-gate/BareDuration_EveryFixedUnit_BothHostsAssignTheSameTimeSpan", cases, expectedCount: 6);
    }

    // DefaultOfADateOperation_IsRefusedAtAnalysis_ClockDefaultsStay: every Arguments row is a case of this combined suite.
    [Test]
    public async Task DefaultOfADateOperation_IsRefusedAtAnalysis_ClockDefaultsStay_Cases() {
        var cases = new List<TestCase> {
            new("AnalysisGateParityTests/DefaultOfADateOperation_IsRefusedAtAnalysis_ClockDefaultsStay/0", "\"Stamp3: DateTime default(Now + 7 Days)\", \"no default lowering\"", "existing assertions pass", async _ => { await DefaultOfADateOperation_IsRefusedAtAnalysis_ClockDefaultsStay("Stamp3: DateTime default(Now + 7 Days)", "no default lowering"); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/DefaultOfADateOperation_IsRefusedAtAnalysis_ClockDefaultsStay/1", "\"Stamp3: Date default(Today + 7 Days)\", \"no default lowering\"", "existing assertions pass", async _ => { await DefaultOfADateOperation_IsRefusedAtAnalysis_ClockDefaultsStay("Stamp3: Date default(Today + 7 Days)", "no default lowering"); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/DefaultOfADateOperation_IsRefusedAtAnalysis_ClockDefaultsStay/2", "\"Stamp3: DateTime optional default(Now + 7 Days)\", \"no default lowering\"", "existing assertions pass", async _ => { await DefaultOfADateOperation_IsRefusedAtAnalysis_ClockDefaultsStay("Stamp3: DateTime optional default(Now + 7 Days)", "no default lowering"); return CaseObservation.Pass("passed"); }),
            new("AnalysisGateParityTests/DefaultOfADateOperation_IsRefusedAtAnalysis_ClockDefaultsStay/3", "\"Stamp3: DateTime default(Now)\", \"\"", "existing assertions pass", async _ => { await DefaultOfADateOperation_IsRefusedAtAnalysis_ClockDefaultsStay("Stamp3: DateTime default(Now)", ""); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("analysis-gate/DefaultOfADateOperation_IsRefusedAtAnalysis_ClockDefaultsStay", cases, expectedCount: 4);
    }

    // ValueTypeComparedToNull_N1_IsAcceptedByEveryDoor_UntilT06: every row is a case of this combined suite.
    [Test]
    public async Task ValueTypeComparedToNull_N1_IsAcceptedByEveryDoor_UntilT06_Cases() {
        var cases = ValueTypeComparedRows.Select((row, index) => new TestCase(
            $"AnalysisGateParityTests/ValueTypeComparedToNull_N1_IsAcceptedByEveryDoor_UntilT06/{index:000}",
            row.Shape + ": " + row.Dsl,
            "existing assertions pass",
            async _ => {
                await ValueTypeComparedToNull_N1_IsAcceptedByEveryDoor_UntilT06(row.Shape, row.Dsl, row.Invoke);
                return CaseObservation.Pass("passed");
            })).ToList();
        await CaseRunner.RunAsync("analysis-gate/ValueTypeComparedToNull_N1_IsAcceptedByEveryDoor_UntilT06", cases, expectedCount: ValueTypeComparedRows.Length);
    }

    // TemporalOffset_EveryDoorAgreesOrAnalysisRefuses: every row is a case of this combined suite.
    [Test]
    public async Task TemporalOffset_EveryDoorAgreesOrAnalysisRefuses_Cases() {
        var cases = TemporalOffsetRows.Select((row, index) => new TestCase(
            $"AnalysisGateParityTests/TemporalOffset_EveryDoorAgreesOrAnalysisRefuses/{index:000}",
            row.Row + ": " + row.Members,
            "existing assertions pass",
            async _ => {
                await TemporalOffset_EveryDoorAgreesOrAnalysisRefuses(row.Row, row.Members, row.Args, row.Refusal);
                return CaseObservation.Pass("passed");
            })).ToList();
        await CaseRunner.RunAsync("analysis-gate/TemporalOffset_EveryDoorAgreesOrAnalysisRefuses", cases, expectedCount: TemporalOffsetRows.Length);
    }

    private static readonly (string Shape, string Dsl, bool Invoke)[] ValueTypeComparedRows = [
    ("action parameter", """
        domain T
        Money: value {
          Amount: Number
        }
        Acct: entity {
          N: Number
          Set: action (m: Money) { if (m == null) { assign N to 1 } }
        }
        """, true),
    ("function parameter", """
        domain T
        Money: value {
          Amount: Number
        }
        Acct: entity {
          N: Number
        }
        function IsNone(m: Money): Boolean = m == null
        """, false),
    ];

    private static readonly (string Row, string Members, string? Args, string Refusal)[] TemporalOffsetRows = [
        ("Date + literal", "Go: action { assign OutD to Due + 3 Days }", null, ""),
        ("Date - literal", "Go: action { assign OutD to Due - 3 Days }", null, ""),
        ("DateTime + literal", "Go: action { assign OutT to Stamp + 3 Hours }", null, ""),
        ("Today + literal", "Go: action { assign OutD to Today + 3 Days }", null, ""),
        ("Now + literal", "Go: action { assign OutT to Now + 3 Hours }", null, ""),
        ("Date + Number", "Go: action { assign OutD to Due + A }", null, ""),
        ("Date - Number", "Go: action { assign OutD to Due - A }", null, ""),
        ("DateTime + Number", "Go: action { assign OutT to Stamp + A }", null, ""),
        ("DateTime - Number", "Go: action { assign OutT to Stamp - A }", null, ""),
        ("Date + integer literal", "Go: action { assign OutD to Due + 1 }", null, ""),
        ("Date + optional Number", "Go: action { assign OutD to Due + OptA }", null, ""),
        ("Date parameter + Number", "Go: action (s: Date, n: Number) { assign OutD to s + n }", """{"s":"2026-01-01","n":2}""", ""),
        ("Date parameter + literal", "Go: action (s: Date) { assign OutD to s + 3 Days }", """{"s":"2026-01-01"}""", ""),
        ("Duration assign (R1)", "Go: action { assign Len to 30 Minutes }", null, ""),
        ("optional Duration assign (R1)", "Go: action { assign Gap to 2 Hours }", null, ""),
        ("Duration compared (R1)", "Go: policy { Len > 1 Hours }", null, ""),
        ("the duration on the left (R1)", "Go: policy { 1 Hours < Len }", null, ""),
        ("Duration equality (R1)", "Go: policy { Len == 60 Minutes }", null, ""),
        ("DateTime difference compared with a duration", "Go: policy { (Stamp2 - Stamp) > 1 Hours }", null, ""),
        ("two duration literals compared", "Go: policy { 1 Hours < 2 Hours }", null, ""),
        ("Date + a calendar literal (unchanged)", "Go: action { assign OutD to Due + 2 Months }", null, ""),
        ("Time + a literal (unchanged)", "Go: action { assign OutM to Opens + 2 Hours }", null, ""),
        ("Time - a literal (unchanged)", "Go: action { assign OutM to Opens - 30 Minutes }", null, ""),
    // #501 moved the refusal from the parser to the analysis: unary minus parses, and a duration operand is refused.
        ("a negated duration literal is refused", "Go: action { assign Len to -5 Minutes }", null, "unary '-' requires a Number or Decimal operand"),
        ("DateTime - DateTime", "Go: action { assign Gap to Stamp - Stamp2 }", null, ""),
        ("Date - Date (R6)", "Go: action { assign Gap to Due2 - Due }", null, ""),
        ("Date - Date in a policy (R6)", "Go: policy { (Due - Due2) == (Due - Due2) }", null, ""),
        ("Date parameters - Date parameters (R6)", "Go: action (s: Date, t: Date) { assign Gap to s - t }", """{"s":"2026-01-05","t":"2026-01-01"}""", ""),
        ("Date difference compared with a duration (R1, R6)", "Go: policy { (Due2 - Due) > 1 Days }", null, ""),
    // R3 (#648): an optional date has nothing to offset when it is unset
        ("optional Date + literal", "Go: action { assign OutD to OptDue + 3 Days }", null, "optional"),
        ("optional DateTime + literal", "Go: action { assign OutT to OptStamp + 3 Hours }", null, "optional"),
        ("optional Date + Number", "Go: action { assign OutD to OptDue + A }", null, "optional"),
        ("optional DateTime + Number", "Go: action { assign OutT to OptStamp + A }", null, "optional"),
        ("optional Date - Date", "Go: action { assign Gap to OptDue - Due }", null, "optional"),
        ("optional DateTime - DateTime", "Go: action { assign Gap to OptStamp - Stamp }", null, "optional"),
        ("DateTime - optional DateTime", "Go: action { assign Gap to Stamp - OptStamp }", null, "optional"),
        ("optional Date + literal in a policy", "Go: policy { OptDue + 1 Days > Today }", null, "optional"),
    // R5 (OQ-7): a Duration value runs on a DateTime left (#654: the Duration is a TimeSpan on the C# surface);
    // a Date left has no TimeSpan addition, so it still fails closed naming the operand.
        ("DateTime + Duration value", "Go: action { assign OutT to Stamp + Len }", null, ""),
        ("DateTime - Duration value", "Go: action { assign OutT to Stamp - Len }", null, ""),
        ("Date + Duration value", "Go: action { assign OutD to Due + Len }", null, "a Date plus or minus a Duration"),
        ("Date - Duration value", "Go: action { assign OutD to Due - Len }", null, "a Date plus or minus a Duration"),
        ("DateTime + a difference", "Go: action { assign OutT to Stamp + (Stamp2 - Stamp) }", null, ""),
        ("DateTime parameter + Duration parameter", "Go: action (s: DateTime, l: Duration) { assign OutT to s + l }", """{"s":"2026-01-01T00:00:00Z","l":"01:00:00"}""", ""),
        ("Now + Duration value", "Go: action { assign OutT to Now + Len }", null, ""),
        ("Today + Duration value", "Go: action { assign OutD to Today + Len }", null, "a Date plus or minus a Duration"),
        ("optional DateTime + Duration value", "Go: action { assign OutT to OptStamp + Len }", null, "optional"),
        ("optional DateTime - Duration value", "Go: action { assign OutT to OptStamp - Len }", null, "optional"),
        ("a Duration value read through a link", "Go: action { assign OutT to Stamp + part Len }", null, "Duration offset operand must be"),
    // R4 (owner ruling 2026-11-13): every Decimal day count is refused. Date + Decimal ran and silently dropped the
    // fraction; DateTime + Decimal and the non-property lefts failed on a host.
        ("Date + Decimal property", "Go: action { assign OutD to Due + D }", null, "Decimal day count"),
        ("Date - Decimal property", "Go: action { assign OutD to Due - D }", null, "Decimal day count"),
        ("Date + Decimal literal", "Go: action { assign OutD to Due + 1.5 }", null, "Decimal day count"),
        ("Date - Decimal literal", "Go: action { assign OutD to Due - 1.5 }", null, "Decimal day count"),
        ("Date parameter + Decimal parameter", "Go: action (s: Date, n: Decimal) { assign OutD to s + n }", """{"s":"2026-01-01","n":2.5}""", "Decimal day count"),
        ("Date parameter - Decimal property", "Go: action (s: Date) { assign OutD to s - D }", """{"s":"2026-01-01"}""", "Decimal day count"),
        ("Date + optional Decimal", "Go: action { assign OutD to Due + OptD }", null, "Decimal day count"),
        ("DateTime + Decimal property", "Go: action { assign OutT to Stamp + D }", null, "Decimal day count"),
        ("DateTime - Decimal property", "Go: action { assign OutT to Stamp - D }", null, "Decimal day count"),
        ("DateTime + Decimal literal", "Go: action { assign OutT to Stamp + 1.5 }", null, "Decimal day count"),
        ("DateTime parameter + Decimal parameter", "Go: action (s: DateTime, n: Decimal) { assign OutT to s + n }", """{"s":"2026-01-01T00:00:00Z","n":2.5}""", "Decimal day count"),
        ("Now + Decimal", "Go: action { assign OutT to Now + D }", null, "Decimal day count"),
        ("Now - Decimal", "Go: action { assign OutT to Now - D }", null, "Decimal day count"),
        ("Today + Decimal", "Go: action { assign OutD to Today + D }", null, "Decimal day count"),
        ("Today - Decimal", "Go: action { assign OutD to Today - D }", null, "Decimal day count"),
        ("a date expression + Decimal", "Go: action { assign OutD to (Due + 1) + D }", null, "Decimal day count"),
        ("a path-prefixed Date + Decimal", "Go: action { assign OutD to part Due + D }", null, "Decimal day count"),
    // a count offset with a left that is not a property or parameter read: the simulator ran it, the C# did not compile
        ("Now + Number", "Go: action { assign OutT to Now + A }", null, "date property or parameter"),
        ("Now - Number", "Go: action { assign OutT to Now - A }", null, "date property or parameter"),
        ("Today + Number", "Go: action { assign OutD to Today + A }", null, "date property or parameter"),
        ("Today - Number", "Go: action { assign OutD to Today - A }", null, "date property or parameter"),
        ("Today + integer literal", "Go: action { assign OutD to Today + 1 }", null, "date property or parameter"),
        ("a date expression + Number", "Go: action { assign OutD to (Due + 1) + A }", null, "date property or parameter"),
        ("a chained integer offset", "Go: action { assign OutD to Due + 1 + 1 }", null, "date property or parameter"),
        ("a literal offset + Number", "Go: action { assign OutD to (Due + 3 Days) + A }", null, "date property or parameter"),
        ("a path-prefixed Date + Number", "Go: action { assign OutD to part Due + A }", null, "date property or parameter"),
        ("a path-prefixed DateTime + Number", "Go: action { assign OutT to part Stamp + A }", null, "date property or parameter"),
    ];
}
