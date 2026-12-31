using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;

using static Poly.Tests.TestHelpers.ContractContributions;

using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.Tests.DomainModeling.Packs;

/// <summary>
/// #425 (epic #427, spike #413 decision 21): at a resolved contract endpoint call, analysis
/// checks the caller's argument against the endpoint's public payload constraints and the
/// preconditions that reduce to a payload-property comparison. Proven is silent; violated is
/// <c>DMCON014</c>; unknown is <c>DMCON015</c> and does not add a boundary error. The
/// postcondition half walks the contributed body; a surface-only contribution has none and stays
/// unknown and silent.
/// <para>
/// The legacy <c>bind</c> declarations were removed in favour of expression calls on imported
/// endpoints. Every boundary assertion from the former bind suite is expressed through the
/// current call surface. The call itself still reports <c>DMCON016</c> because expression-call
/// lowering is not implemented yet, so these tests assert the boundary facts and diagnostics
/// rather than a successful Lower.
/// </para>
/// </summary>
public sealed class ContractBoundaryConstraintTests {
    private static ImportedContract Surface(
        IReadOnlyList<Constraint>? amountConstraints = null,
        IReadOnlyList<Policy>? preconditions = null,
        ContractSourceKind kind = ContractSourceKind.ExternalProvider) =>
        new(
            "Billing",
            kind,
            "billing",
            "v1",
            [
                new ContractEndpoint(
                    "Charge",
                    ContractEndpointKind.Operation,
                    ContractEndpointDirection.Outbound,
                    new DomainTypeReference("ChargeRequest")) {
                    SourceName = "Charge",
                    Preconditions = preconditions ?? [],
                },
            ]) {
            Types = [
                new ValueType("ChargeRequest", [
                    new Property("Amount", new DomainTypeReference("Number"), amountConstraints ?? []),
                ], []),
            ],
        };

    private static (Domain Domain, DomainSession Session, AnalysisResult Analysis) Analyze(
        string poly,
        ImportedContract surface,
        IReadOnlyDictionary<string, Func<Poly.AbstractSyntax.Nodes.Block>>? bodies = null) {
        var tree = DslSyntaxTree.Parse(poly);
        var session = DomainSession.Create(tree.Uses, SessionOptions.Bare(Catalog(new ContractLibrary("billing", surface, bodies))));
        var changes = new DomainResolver(tree, session).Resolve();
        // Apply without the analysis gate: a test that expects an error still needs the
        // proposed root (and its facts), not the rolled-back seed.
        var applied = new DomainEvolution(TestCatalogs.Core, new Domain("_", [])).Apply(changes, session: session);
        var analysis = session.Analyze(applied.Root);
        return (applied.Root, session, analysis);
    }

    private static IReadOnlyList<Diagnostic> WithCode(AnalysisResult analysis, string code) =>
        analysis.Diagnostics.Where(d => string.Equals(d.Code, code, StringComparison.Ordinal)).ToList();

    private static IEnumerable<FunctionCall> Calls(Node? node) {
        if (node is null)
            yield break;
        if (node is FunctionCall call)
            yield return call;
        foreach (var child in node.Children)
            foreach (var nested in Calls(child))
                yield return nested;
    }

    private static FunctionCall Call(Domain domain) =>
        Calls(domain.Types.OfType<Entity>().Single()).First();

    private static ContractBoundaryMetadata Boundary(Domain domain, AnalysisResult analysis) =>
        analysis.GetMetadata<ContractBoundaryMetadata>(Call(domain))
        ?? throw new InvalidOperationException("No boundary facts were recorded.");

    private static ContractBindingStatus CallStatus(Domain domain, AnalysisResult analysis) =>
        (analysis.GetMetadata<ContractCallMetadata>(Call(domain))
        ?? throw new InvalidOperationException("No call facts were recorded.")).Status;

    private static ImportedContract SurfaceWith(params Property[] properties) =>
        new(
            "Billing",
            ContractSourceKind.ExternalProvider,
            "billing",
            "v1",
            [
                new ContractEndpoint(
                    "Charge",
                    ContractEndpointKind.Operation,
                    ContractEndpointDirection.Outbound,
                    new DomainTypeReference("ChargeRequest")) {
                    SourceName = "Charge",
                },
            ]) {
            Types = [new ValueType("ChargeRequest", properties, [])],
        };

    private static string CallerDsl(string amountConstraints, string uses = "uses billing") => $$"""
        domain Shop
        {{uses}}

        SmallRequest: value {
          Amount: Number {{amountConstraints}}
        }

        Order: entity {
          Paid: Boolean optional
          Pay: action (request: SmallRequest) {
            assign Paid to Charge(request)
          }
        }
        """;

    private static Policy AmountPositive() => new(
        "Positive",
        DomainExpression.GreaterThan(DomainExpression.Property("Amount"), DomainExpression.Literal(0)));

    [Test]
    public async Task CallerNarrowerThanPayload_IsProvenAndBound() {
        var (domain, _, analysis) = Analyze(
            CallerDsl("range(0, 50)"),
            Surface(amountConstraints: [new RangeConstraint(0, 100)], kind: ContractSourceKind.InternalDomain));

        await Assert.That(WithCode(analysis, "DMCON014")).IsEmpty();
        // S1: a proven boundary is silent — no unprovable obligation, so no DMCON015 either.
        await Assert.That(WithCode(analysis, "DMCON015")).IsEmpty();
        var boundary = Boundary(domain, analysis);
        await Assert.That(boundary.Precondition).IsEqualTo(ContractBoundaryVerdict.Proven);
        await Assert.That(boundary.Compatibility).IsEqualTo(ContractCompatibility.Satisfies);
        await Assert.That(CallStatus(domain, analysis)).IsEqualTo(ContractBindingStatus.Bound);
        // Expression-call lowering is pending (#426); the call itself reports DMCON016 only.
        await Assert.That(WithCode(analysis, "DMCON016")).HasSingleItem();
        await Assert.That(analysis.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error && d.Code != "DMCON016")).IsEmpty();
    }

    [Test]
    public async Task CallerDisjointFromPayload_IsViolatedAndReportsDmcon014() {
        var (domain, _, analysis) = Analyze(
            CallerDsl("range(20, 30)"), Surface(amountConstraints: [new RangeConstraint(0, 10)]));

        var finding = WithCode(analysis, "DMCON014").Single();
        await Assert.That(Boundary(domain, analysis).Precondition)
            .IsEqualTo(ContractBoundaryVerdict.Violated);
        await Assert.That(analysis.HasErrors).IsTrue();
        await Assert.That(finding.Severity).IsEqualTo(DiagnosticSeverity.Error);
    }

    [Test]
    public async Task CallerWiderThanPayload_IsUnknownAndReportsDmcon015() {
        var (domain, _, analysis) = Analyze(
            CallerDsl(""), Surface(amountConstraints: [new RangeConstraint(0, 100)], kind: ContractSourceKind.InternalDomain));

        await Assert.That(WithCode(analysis, "DMCON014")).IsEmpty();
        await Assert.That(WithCode(analysis, "DMCON015")).IsNotEmpty();
        await Assert.That(Boundary(domain, analysis).Precondition)
            .IsEqualTo(ContractBoundaryVerdict.Unknown);
    }

    /// <summary>
    /// #442: a constraint pair the merge cannot decide is unknown, never a violation. An
    /// equality cannot be shown to sit inside a range, so <c>MergeResult</c> returns
    /// <c>Unmergeable</c> from its different-types guard; <c>ConstraintObligation</c> treats that
    /// exactly like "no constraint of this kind" and reports unknown. Never <c>Empty</c>, never a
    /// violation.
    /// </summary>
    [Test]
    public async Task CannotDecide_IsUnknownNotViolated() {
        var (domain, _, analysis) = Analyze(
            CallerDsl("equals(5)"), Surface(amountConstraints: [new RangeConstraint(0, 10)]));

        await Assert.That(WithCode(analysis, "DMCON014")).IsEmpty();
        await Assert.That(WithCode(analysis, "DMCON015")).IsNotEmpty();
        await Assert.That(Boundary(domain, analysis).Precondition)
            .IsEqualTo(ContractBoundaryVerdict.Unknown);
    }

    /// <summary>
    /// An exported <c>require</c> is written against the <b>entity</b>, so a bare
    /// <see cref="PropertyAccess"/> in it is entity state, not the argument. Reading it on the
    /// caller's payload turned a legal call into <c>DMCON014</c>. A name collision between
    /// the entity and the payload is undecidable at the call seam, so it is unknown.
    /// </summary>
    [Test]
    public async Task EntityScopedPrecondition_IsUnknownNeverProvenOrViolated() {
        var satisfying = Analyze(CallerDsl("range(1, 10)"), Surface(preconditions: [AmountPositive()]));
        await Assert.That(WithCode(satisfying.Analysis, "DMCON014")).IsEmpty();
        await Assert.That(Boundary(satisfying.Domain, satisfying.Analysis).Precondition)
            .IsEqualTo(ContractBoundaryVerdict.Unknown);

        var violating = Analyze(CallerDsl("range(-5, -1)"), Surface(preconditions: [AmountPositive()]));
        await Assert.That(WithCode(violating.Analysis, "DMCON014")).IsEmpty();
        await Assert.That(Boundary(violating.Domain, violating.Analysis).Precondition)
            .IsEqualTo(ContractBoundaryVerdict.Unknown);
    }

    /// <summary>
    /// The same rule on real <see cref="InternalDomainProducer"/> output — the shape that
    /// caught the bug. The producer exports <c>require Positive</c> where
    /// <c>Positive: policy { Amount &gt; 0 }</c> is about <c>Ledger</c>, while the payload is
    /// <c>ChargeRequest</c> and the caller passes <c>range(-5, -1)</c>. The check must not
    /// report a boundary violation.
    /// </summary>
    [Test]
    public async Task EntityScopedPrecondition_RealProducedContract_IsNeverViolated() {
        var produced = ProduceContract(ProducerDslWithOneRequire);
        await Assert.That(produced.Endpoints.Single(e => e.Name == "Charge").Preconditions.Count).IsEqualTo(1);
        var (domain, _, analysis) = AnalyzeProducedCall(ProducerDslWithOneRequire);

        await Assert.That(WithCode(analysis, "DMCON014")).IsEmpty();
        await Assert.That(Boundary(domain, analysis).Precondition)
            .IsEqualTo(ContractBoundaryVerdict.Unknown);
    }

    /// <summary>
    /// S1: an entity-scoped <c>require</c> cannot be cleared by the caller, so every one of
    /// them is its own <c>DMCON015</c>, and an endpoint carrying none is silent. This is the
    /// noise real models reach — the DSL cannot author a parameter-scoped precondition at all —
    /// so it is pinned here rather than left to the reader.
    /// </summary>
    [Test]
    public async Task EntityScopedPreconditions_AreReportedOncePerRequire() {
        var producedTwo = ProduceContract(ProducerDslWithTwoRequires);
        await Assert.That(producedTwo.Endpoints.Single(e => e.Name == "Charge").Preconditions.Count).IsEqualTo(2);
        var (_, _, twoRequires) = AnalyzeProducedCall(ProducerDslWithTwoRequires);
        await Assert.That(WithCode(twoRequires, "DMCON014")).IsEmpty();
        await Assert.That(WithCode(twoRequires, "DMCON015").Count).IsEqualTo(2);

        var producedNone = ProduceContract(ProducerDslWithoutRequires);
        await Assert.That(producedNone.Endpoints.Single(e => e.Name == "Charge").Preconditions).IsEmpty();
        var (_, _, noRequires) = AnalyzeProducedCall(ProducerDslWithoutRequires);
        await Assert.That(WithCode(noRequires, "DMCON015")).IsEmpty();
    }

    private const string ProducerDslWithOneRequire = """
        domain billing

        ChargeRequest: public value {
          Amount: Number
        }

        Ledger: public entity {
          Amount: Number
          Positive: policy { Amount > 0 }
          Charge: public action (line: ChargeRequest)
            require Positive
          {
          }
        }
        """;

    private const string ProducerDslWithTwoRequires = """
        domain billing

        ChargeRequest: public value {
          Amount: Number
        }

        Ledger: public entity {
          Amount: Number
          Positive: policy { Amount > 0 }
          UnderHundred: policy { Amount < 100 }
          Charge: public action (line: ChargeRequest)
            require Positive, UnderHundred
          {
          }
        }
        """;

    private const string ProducerDslWithoutRequires = """
        domain billing

        ChargeRequest: public value {
          Amount: Number
        }

        Ledger: public entity {
          Amount: Number
          Charge: public action (line: ChargeRequest) {
          }
        }
        """;

    /// <summary>
    /// Produces the contract from a real source document and calls the standard caller to it,
    /// so a test exercises <see cref="InternalDomainProducer"/> output rather than a hand-built
    /// surface. The caller's payload does not share a property obligation with the export, so
    /// the only diagnostics available are the precondition ones.
    /// </summary>
    private const string ProducedCallerDsl = """
        domain Shop
        uses billing

        SmallRequest: value {
          Amount: Number range(-5, -1)
        }

        Order: entity {
          Paid: Boolean optional
          Pay: action (request: SmallRequest) {
            assign Paid to Charge(request)
          }
        }
        """;

    private static ImportedContract ProduceContract(string sourceDsl) {
        var parsed = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(new PolyDslParser(sourceDsl).Parse());
        if (!parsed.Succeeded)
            throw new InvalidOperationException(parsed.FailureSummary ?? "source analysis failed");
        return new InternalDomainProducer().Produce(parsed.Root!);
    }

    private static (Domain Domain, DomainSession Session, AnalysisResult Analysis) AnalyzeProducedCall(
        string sourceDsl) =>
        Analyze(ProducedCallerDsl, ProduceContract(sourceDsl));

    [Test]
    public async Task PreconditionOnAPropertyTheArgumentDoesNotCarry_IsUnknown() {
        var lowQty = new Policy(
            "LowQty",
            DomainExpression.LessThanOrEqual(DomainExpression.Property("Total"), DomainExpression.Literal(80)));
        var (domain, _, analysis) = Analyze(
            CallerDsl("range(0, 10)"), Surface(preconditions: [lowQty]));

        await Assert.That(WithCode(analysis, "DMCON014")).IsEmpty();
        var warning = WithCode(analysis, "DMCON015").Single();
        await Assert.That(warning.Severity).IsEqualTo(DiagnosticSeverity.Warning);
        await Assert.That(Boundary(domain, analysis).Precondition)
            .IsEqualTo(ContractBoundaryVerdict.Unknown);
        await Assert.That(Boundary(domain, analysis).Compatibility)
            .IsEqualTo(ContractCompatibility.Incomparable);
    }

    /// <summary>
    /// The body is walked now: a contributed body that hands the whole payload object to a call
    /// may have it mutated in place, so the postcondition half cannot be proved. It is unknown,
    /// named once, and does not add a boundary error.
    /// </summary>
    [Test]
    public async Task ContributedBody_IsUnknownOnThePostconditionHalf() {
        var bodies = new Dictionary<string, Func<Poly.AbstractSyntax.Nodes.Block>>(StringComparer.Ordinal) {
            ["Charge"] = TraceBody("Billing.Charge"),
        };
        var (domain, _, analysis) = Analyze(
            CallerDsl("range(0, 50)"),
            Surface(amountConstraints: [new RangeConstraint(0, 100)]),
            bodies);

        await Assert.That(WithCode(analysis, "DMCON014")).IsEmpty();
        var boundary = Boundary(domain, analysis);
        await Assert.That(boundary.Precondition).IsEqualTo(ContractBoundaryVerdict.Proven);
        await Assert.That(boundary.Postcondition).IsEqualTo(ContractBoundaryVerdict.Unknown);
        var warning = WithCode(analysis, "DMCON015").Single();
        await Assert.That(warning.Severity).IsEqualTo(DiagnosticSeverity.Warning);
    }

    // ── The postcondition half walks the contributed body ───────────────────

    /// <summary>
    /// The body is the implementation of the surface: a write that provably leaves a declared
    /// payload constraint is a violated postcondition, not an unknown. The value is a literal,
    /// so the check decides it, names the member and the constraint, and reports DMCON014.
    /// </summary>
    [Test]
    public async Task BodyWritingOutsideDeclaredPayloadRange_IsViolated() {
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
            ["Charge"] = () => new Block([
                new Assignment(new Member(new Parameter("request"), "Amount"), new Constant(1000L)),
                new Return(new Invoke(new Member(new NamedTypeReference("DomainResult"), "Success"), [])),
            ]),
        };
        var (domain, _, analysis) = Analyze(
            CallerDsl("range(0, 50)"),
            Surface(amountConstraints: [new RangeConstraint(0, 100)]),
            bodies);

        var finding = WithCode(analysis, "DMCON014").Single();
        await Assert.That(finding.Severity).IsEqualTo(DiagnosticSeverity.Error);
        await Assert.That(Boundary(domain, analysis).Postcondition)
            .IsEqualTo(ContractBoundaryVerdict.Violated);
    }

    /// <summary>
    /// The presence invariant, the DMEFF015-class rule at the contract boundary: a payload
    /// member is required unless marked optional (the DSL cannot mark one optional), so a body
    /// that writes null into it violates the declared invariant even when no other constraint
    /// names the member.
    /// </summary>
    [Test]
    public async Task BodyNullingRequiredPayloadMember_IsViolatedAsAPresenceInvariant() {
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
            ["Charge"] = () => new Block([
                new Assignment(new Member(new Parameter("request"), "Currency"), new Constant(null)),
                new Return(new Invoke(new Member(new NamedTypeReference("DomainResult"), "Success"), [])),
            ]),
        };
        var (domain, _, analysis) = Analyze(
            TwoMemberCallerDsl,
            TwoMemberSurface(),
            bodies);

        var finding = WithCode(analysis, "DMCON014").Single();
        await Assert.That(finding.Severity).IsEqualTo(DiagnosticSeverity.Error);
        await Assert.That(Boundary(domain, analysis).Postcondition)
            .IsEqualTo(ContractBoundaryVerdict.Violated);
    }

    /// <summary>
    /// A write whose value the walk cannot decide is unknown: a warning, not a violation and not
    /// a silent pass.
    /// </summary>
    [Test]
    public async Task BodyWithUndecidableWrite_IsUnknownWarns() {
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
            ["Charge"] = () => new Block([
                new Assignment(
                    new Member(new Parameter("request"), "Amount"),
                    new Member(new Parameter("request"), "Amount")),
                new Return(new Invoke(new Member(new NamedTypeReference("DomainResult"), "Success"), [])),
            ]),
        };
        var (domain, _, analysis) = Analyze(
            CallerDsl("range(0, 50)"),
            Surface(amountConstraints: [new RangeConstraint(0, 100)]),
            bodies);

        await Assert.That(WithCode(analysis, "DMCON014")).IsEmpty();
        var warning = WithCode(analysis, "DMCON015").Single();
        await Assert.That(warning.Severity).IsEqualTo(DiagnosticSeverity.Warning);
        await Assert.That(Boundary(domain, analysis).Postcondition)
            .IsEqualTo(ContractBoundaryVerdict.Unknown);
    }

    /// <summary>
    /// A write that provably satisfies every declared constraint is proven, and a proven
    /// postcondition half is silent: no <c>DMCON014</c> and no <c>DMCON015</c>.
    /// </summary>
    [Test]
    public async Task BodyWritingInsideDeclaredPayloadRange_IsProven() {
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
            ["Charge"] = () => new Block([
                new Assignment(new Member(new Parameter("request"), "Amount"), new Constant(5L)),
                new Return(new Invoke(new Member(new NamedTypeReference("DomainResult"), "Success"), [])),
            ]),
        };
        var (domain, _, analysis) = Analyze(
            CallerDsl("range(0, 50)"),
            Surface(amountConstraints: [new RangeConstraint(0, 100)]),
            bodies);

        await Assert.That(WithCode(analysis, "DMCON014")).IsEmpty();
        await Assert.That(WithCode(analysis, "DMCON015")).IsEmpty();
        await Assert.That(Boundary(domain, analysis).Postcondition)
            .IsEqualTo(ContractBoundaryVerdict.Proven);
    }

    private static Invoke GatewayCharge() =>
        new(new Member(new NamedTypeReference("Gateway"), "Charge"), [new Parameter("request")]);

    private static async Task AssertUnknownOnce(Block body) {
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) { ["Charge"] = () => body };
        var (domain, _, analysis) = Analyze(
            CallerDsl("range(0, 50)"),
            Surface(amountConstraints: [new RangeConstraint(0, 100)]),
            bodies);

        await Assert.That(WithCode(analysis, "DMCON014")).IsEmpty();
        await Assert.That(Boundary(domain, analysis).Postcondition)
            .IsEqualTo(ContractBoundaryVerdict.Unknown);
        await Assert.That(WithCode(analysis, "DMCON015").Count).IsEqualTo(1);
    }

    /// <summary>Hole 1: the final return is the result, but its expression can still escape the payload.</summary>
    [Test]
    public async Task ReturnedCallTakingThePayload_IsUnknownNotProven() =>
        await AssertUnknownOnce(new Block([new Return(GatewayCharge())]));

    /// <summary>Hole 2: the right-hand side of a local assignment can escape the payload.</summary>
    [Test]
    public async Task LocalAssignedFromCallTakingThePayload_IsUnknownNotProven() =>
        await AssertUnknownOnce(new Block([
            new Assignment(new Variable("r"), GatewayCharge()),
            new Return(new Variable("r")),
        ]));

    /// <summary>R1: a body that does not end in a return is not one Lower accepts; never Proven.</summary>
    [Test]
    public async Task BodyNotEndingInReturn_IsUnknownNotProven() {
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
            ["Charge"] = () => new Block([
                new Assignment(new Member(new Parameter("request"), "Amount"), new Constant(5L)),
            ]),
        };
        var (domain, _, analysis) = Analyze(
            CallerDsl("range(0, 50)"),
            Surface(amountConstraints: [new RangeConstraint(0, 100)]),
            bodies);

        await Assert.That(Boundary(domain, analysis).Postcondition)
            .IsEqualTo(ContractBoundaryVerdict.Unknown);
        await Assert.That(WithCode(analysis, "DMCON015").Count).IsEqualTo(1);
    }

    /// <summary>R2: a throwing factory is a warning, not an exception out of Analyze.</summary>
    [Test]
    public async Task ThrowingBodyFactory_IsUnknownWarning() {
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
            ["Charge"] = () => throw new InvalidOperationException("boom"),
        };
        var (domain, _, analysis) = Analyze(
            CallerDsl("range(0, 50)"),
            Surface(amountConstraints: [new RangeConstraint(0, 100)]),
            bodies);

        await Assert.That(Boundary(domain, analysis).Postcondition)
            .IsEqualTo(ContractBoundaryVerdict.Unknown);
        await Assert.That(WithCode(analysis, "DMCON015").Count).IsEqualTo(1);
    }

    private static Return Done() =>
        new(new Invoke(new Member(new NamedTypeReference("DomainResult"), "Success"), []));

    private static Invoke GatewayCall(string method, Node argument) =>
        new(new Member(new NamedTypeReference("Gateway"), method), [argument]);

    /// <summary>T1: a payload alias through a Conditional is undecidable, never proven and never violated.</summary>
    [Test]
    public async Task PayloadAliasedThroughConditional_IsUnknownNotViolated() {
        var body = new Block([
            new Assignment(
                new Variable("p"),
                new Conditional(new Constant(true), new Parameter("request"), new Parameter("request"))),
            new Assignment(new Member(new Variable("p"), "Amount"), new Constant(-1L)),
            Done(),
        ]);
        await AssertUnknownOnce(body);
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) { ["Charge"] = () => body };
        var (_, _, analysis) = Analyze(
            CallerDsl("range(0, 50)"), Surface(amountConstraints: [new RangeConstraint(0, 100)]), bodies);
        await Assert.That(WithCode(analysis, "DMCON014")).IsEmpty();
    }

    /// <summary>T2: a lambda returning the payload, passed to a call, lets the callee mutate it.</summary>
    [Test]
    public async Task LambdaReturningPayloadPassedToCall_IsUnknown() =>
        await AssertUnknownOnce(new Block([
            new Assignment(new Variable("r"), GatewayCall("Run", new Lambda([], new Parameter("request")))),
            Done(),
        ]));

    /// <summary>T3: a cast does not stop the payload object from escaping.</summary>
    [Test]
    public async Task CastPayloadPassedToCall_IsUnknown() =>
        await AssertUnknownOnce(new Block([
            new Assignment(
                new Variable("r"),
                GatewayCall("Charge", new TypeCast(new Parameter("request"), new NamedTypeReference("object")))),
            Done(),
        ]));

    /// <summary>T4: a payload alias through a coalesce.</summary>
    [Test]
    public async Task PayloadAliasedThroughCoalesce_IsUnknown() =>
        await AssertUnknownOnce(new Block([
            new Assignment(new Variable("p"), new Coalesce(new Parameter("request"), new Parameter("other"))),
            new Assignment(new Member(new Variable("p"), "Amount"), new Constant(-1L)),
            Done(),
        ]));

    /// <summary>T5: a nested object taken inside a loop body and mutated.</summary>
    [Test]
    public async Task NestedAssignmentInsideLoop_IsUnknown() =>
        await AssertUnknownOnce(new Block([
            new WhileLoop(
                new Constant(true),
                new Block([
                    new Assignment(new Variable("a"), new Member(new Parameter("request"), "Address")),
                    new Assignment(new Member(new Variable("a"), "City"), new Constant("x")),
                ])),
            Done(),
        ]));

    /// <summary>T6: a payload-member assignment whose right-hand side is a call taking the payload.</summary>
    [Test]
    public async Task PayloadMemberAssignedFromCallTakingPayload_IsUnknown() =>
        await AssertUnknownOnce(new Block([
            new Assignment(new Member(new Parameter("request"), "Amount"), GatewayCharge()),
            Done(),
        ]));

    /// <summary>T7: Lower requires a non-null return value, so Return(null) is the missing-return shape.</summary>
    [Test]
    public async Task FinalReturnWithoutValue_IsUnknownNotProven() =>
        await AssertUnknownOnce(new Block([Write("Amount", 5L), new Return(null)]));

    /// <summary>T8 (R6): an indexed member of the payload handed to a call can be mutated by the callee.</summary>
    [Test]
    public async Task IndexedPayloadMemberPassedToCall_IsUnknown() =>
        await AssertUnknownOnce(new Block([
            new Assignment(
                new Variable("r"),
                GatewayCall(
                    "Charge",
                    new IndexAccess(new Member(new Parameter("request"), "Items"), new Constant(0L)))),
            Done(),
        ]));

    private static IfStatement IfCondition(Node then, Node? otherwise) =>
        new(new Constant(true), then, otherwise);

    /// <summary>#425 early-return hole: Lower refuses a return before the final one, so analysis never says Proven.</summary>
    [Test]
    public async Task EarlyTopLevelReturn_IsUnknownNotProven() =>
        await AssertUnknownOnce(new Block([Done(), Done()]));

    [Test]
    public async Task ReturnInsideIfBranchBeforeFinalReturn_IsUnknownNotProven() =>
        await AssertUnknownOnce(new Block([IfCondition(new Block([Done()]), null), Done()]));

    /// <summary>A return inside a lambda belongs to the lambda; Lower exempts it, so the body is judged normally.</summary>
    [Test]
    public async Task ReturnInsideLambdaBlock_IsExemptAndBodyJudgedOnOtherObligations() {
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
            ["Charge"] = () => new Block([
                Write("Amount", 5L),
                new Assignment(new Variable("f"), new Lambda([], new Block([Done()]))),
                Done(),
            ]),
        };
        var (domain, _, analysis) = Analyze(
            CallerDsl("range(0, 50)"),
            Surface(amountConstraints: [new RangeConstraint(0, 100)]),
            bodies);

        await Assert.That(Boundary(domain, analysis).Postcondition)
            .IsEqualTo(ContractBoundaryVerdict.Proven);
        await Assert.That(WithCode(analysis, "DMCON015")).IsEmpty();
    }

    private static Assignment Write(string member, object? value) =>
        new(new Member(new Parameter("request"), member), new Constant(value));

    /// <summary>F4a: both branches leave the member at the same in-range value, so the merge is proven.</summary>
    [Test]
    public async Task IfBranchesAgreeingOnInRangeValue_IsProven() {
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
            ["Charge"] = () => new Block([
                IfCondition(new Block([Write("Amount", 5L)]), new Block([Write("Amount", 5L)])),
                Done(),
            ]),
        };
        var (domain, _, analysis) = Analyze(
            CallerDsl("range(0, 50)"), Surface(amountConstraints: [new RangeConstraint(0, 100)]), bodies);

        await Assert.That(Boundary(domain, analysis).Postcondition).IsEqualTo(ContractBoundaryVerdict.Proven);
        await Assert.That(WithCode(analysis, "DMCON015")).IsEmpty();
    }

    /// <summary>F4a: branches that disagree, or one that leaves the member alone, are unknown.</summary>
    [Test]
    public async Task IfBranchesDisagreeingOrOneSided_IsUnknown() {
        var disagree = new Block([
            IfCondition(new Block([Write("Amount", 5L)]), new Block([Write("Amount", 6L)])),
            Done(),
        ]);
        var oneSided = new Block([
            IfCondition(new Block([Write("Amount", 5L)]), null),
            Done(),
        ]);
        await AssertUnknownOnce(disagree);
        await AssertUnknownOnce(oneSided);
    }

    /// <summary>F4b: a length violation is DMCON014.</summary>
    [Test]
    public async Task BodyWritingOutsideLength_IsViolated() {
        var surface = SurfaceWith(new Property("Code", new DomainTypeReference("Text"), [new LengthConstraint(1, 3)]));
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
            ["Charge"] = () => new Block([Write("Code", "toolong"), Done()]),
        };
        var (_, _, analysis) = Analyze(CodeCallerDsl("length(1, 3)"), surface, bodies);

        await Assert.That(WithCode(analysis, "DMCON014").Count).IsEqualTo(1);
    }

    /// <summary>F4b: a pattern violation is DMCON014.</summary>
    [Test]
    public async Task BodyWritingOutsidePattern_IsViolated() {
        var surface = SurfaceWith(new Property("Code", new DomainTypeReference("Text"), [new PatternConstraint("^[0-9]+$")]));
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
            ["Charge"] = () => new Block([Write("Code", "abc"), Done()]),
        };
        var (_, _, analysis) = Analyze(CodeCallerDsl("pattern(\"^[0-9]+$\")"), surface, bodies);

        await Assert.That(WithCode(analysis, "DMCON014").Count).IsEqualTo(1);
    }

    /// <summary>L-20b: a trailing unescaped '$' means absolute end, so a final newline is a violation.</summary>
    [Test]
    public async Task BodyWritingAnchoredPatternWithFinalNewline_IsViolated() {
        var surface = SurfaceWith(new Property("Code", new DomainTypeReference("Text"), [new PatternConstraint("^[A-Z]{3}$")]));
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
            ["Charge"] = () => new Block([Write("Code", "ABC\n"), Done()]),
        };
        var (_, _, analysis) = Analyze(CodeCallerDsl("pattern(\"^[A-Z]{3}$\")"), surface, bodies);

        await Assert.That(WithCode(analysis, "DMCON014").Count).IsEqualTo(1);
    }

    /// <summary>L-20b fallback: an unparsable pattern decides nothing, so it is unknown, never violated.</summary>
    [Test]
    public async Task BodyWritingAgainstInvalidPattern_IsUnknown() {
        // Both sides declare the same pattern: the merge is identical, so the obligation
        // exists and the boundary check's own pattern arm is what decides the literal.
        var surface = SurfaceWith(new Property("Code", new DomainTypeReference("Text"), [new PatternConstraint("([")]));
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
            ["Charge"] = () => new Block([Write("Code", "abc"), Done()]),
        };
        var (domain, _, analysis) = Analyze(CodeCallerDsl("pattern(\"([\")"), surface, bodies);

        await Assert.That(WithCode(analysis, "DMCON014")).IsEmpty();
        await Assert.That(Boundary(domain, analysis).Postcondition)
            .IsEqualTo(ContractBoundaryVerdict.Unknown);
    }

    /// <summary>F4b: a numeric equals violation is DMCON014.</summary>
    [Test]
    public async Task BodyWritingOutsideEquals_IsViolated() {
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
            ["Charge"] = () => new Block([Write("Amount", 6L), Done()]),
        };
        var (_, _, analysis) = Analyze(
            CallerDsl("equals(5)"), Surface(amountConstraints: [new EqualityConstraint(5L)]), bodies);

        await Assert.That(WithCode(analysis, "DMCON014").Count).IsEqualTo(1);
    }

    /// <summary>F4c: null into an optional member is not a presence violation.</summary>
    [Test]
    public async Task BodyNullingOptionalMember_IsNotViolated() {
        var surface = SurfaceWith(new Property("Code", new DomainTypeReference("Text"), [new OptionalConstraint()]));
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
            ["Charge"] = () => new Block([Write("Code", null), Done()]),
        };
        var (_, _, analysis) = Analyze(CodeCallerDsl(""), surface, bodies);

        await Assert.That(WithCode(analysis, "DMCON014")).IsEmpty();
    }

    private static string CodeCallerDsl(string constraints) => $$"""
        domain Shop
        uses billing

        SmallCode: value {
          Code: Text {{constraints}}
        }

        Order: entity {
          Paid: Boolean optional
          Pay: action (request: SmallCode) {
            assign Paid to Charge(request)
          }
        }
        """;

    private const string TwoMemberCallerDsl = """
        domain Shop
        uses billing

        SmallRequest: value {
          Amount: Number range(0, 50)
          Currency: Text
        }

        Order: entity {
          Paid: Boolean optional
          Pay: action (request: SmallRequest) {
            assign Paid to Charge(request)
          }
        }
        """;

    /// <summary>A payload whose second member carries no constraint object, only presence.</summary>
    private static ImportedContract TwoMemberSurface() =>
        new(
            "Billing",
            ContractSourceKind.ExternalProvider,
            "billing",
            "v1",
            [
                new ContractEndpoint(
                    "Charge",
                    ContractEndpointKind.Operation,
                    ContractEndpointDirection.Outbound,
                    new DomainTypeReference("ChargeRequest")) {
                    SourceName = "Charge",
                },
            ]) {
            Types = [
                new ValueType("ChargeRequest", [
                    new Property("Amount", new DomainTypeReference("Number"), [new RangeConstraint(0, 100)]),
                    new Property("Currency", new DomainTypeReference("Text"), []),
                ], []),
            ],
        };

    [Test]
    public async Task StaleFingerprintPin_StaysDmcon010AndTheNoteDoesNotClearIt() {
        var stale = new string('0', 64);
        var poly = CallerDsl("range(0, 50)", uses: $"uses billing {stale}");
        var (domain, _, analysis) = Analyze(poly, Surface(amountConstraints: [new RangeConstraint(0, 100)]));

        await Assert.That(WithCode(analysis, "DMCON010")).IsNotEmpty();
        await Assert.That(analysis.HasErrors).IsTrue();
        await Assert.That(CallStatus(domain, analysis)).IsEqualTo(ContractBindingStatus.PinMismatch);
        await Assert.That(Boundary(domain, analysis).Precondition)
            .IsEqualTo(ContractBoundaryVerdict.Proven);
    }

    /// <summary>
    /// Bug 2: <see cref="ConstraintMerge.MergeResult"/> returns <c>Empty</c> for two different
    /// <c>pattern</c> strings, which is not a disjointness proof (both can accept the same
    /// input). It stays on the incompatibility path instead of gaining a false "disjoint" verdict.
    /// </summary>
    [Test]
    public async Task PatternMismatch_StaysOnTheIncompatibilityPath() {
        var surface = SurfaceWith(
            new Property("Code", new DomainTypeReference("Text"), [new PatternConstraint("^[0-9]+$")]));
        var (domain, _, analysis) = Analyze(CodeCallerDsl("pattern(\"^[0-9]{1,6}$\")"), surface);

        await Assert.That(WithCode(analysis, "DMCON014")).IsEmpty();
        await Assert.That(WithCode(analysis, "DMCON001")).IsNotEmpty();
        await Assert.That(CallStatus(domain, analysis)).IsEqualTo(ContractBindingStatus.Incompatible);
        await Assert.That(analysis.GetMetadata<ContractBoundaryMetadata>(Call(domain)) is null).IsTrue();
    }

    /// <summary>
    /// Bug 2, the <c>default</c> arm: two different defaults are not disjoint values either —
    /// a default is not a restriction at all. Same outcome as the pattern arm: <c>DMCON001</c>.
    /// </summary>
    [Test]
    public async Task DefaultMismatch_StaysOnTheIncompatibilityPath() {
        var surface = SurfaceWith(
            new Property("Amount", new DomainTypeReference("Number"),
                [new DefaultValueConstraint(DomainExpression.Literal(5))]));
        var poly = """
            domain Shop
            uses billing

            SmallRequest: value {
              Amount: Number default(6)
            }

            Order: entity {
              Paid: Boolean optional
              Pay: action (request: SmallRequest) {
                assign Paid to Charge(request)
              }
            }
            """;
        var (domain, _, analysis) = Analyze(poly, surface);

        await Assert.That(WithCode(analysis, "DMCON014")).IsEmpty();
        await Assert.That(WithCode(analysis, "DMCON001")).IsNotEmpty();
        await Assert.That(CallStatus(domain, analysis)).IsEqualTo(ContractBindingStatus.Incompatible);
        await Assert.That(analysis.GetMetadata<ContractBoundaryMetadata>(Call(domain)) is null).IsTrue();
    }

    /// <summary>
    /// A shape mismatch is not a constraint question: <see cref="ContractPayloadRelation.SameShape"/>
    /// is false, so no boundary verdict exists and the call stays <c>Incompatible</c>.
    /// </summary>
    [Test]
    public async Task ShapeMismatch_StaysIncompatible() {
        var surface = SurfaceWith(
            new Property("Amount", new DomainTypeReference("Number"), []),
            new Property("Currency", new DomainTypeReference("Text"), []));
        var poly = """
            domain Shop
            uses billing

            SmallRequest: value {
              Amount: Number range(0, 10)
            }

            Order: entity {
              Paid: Boolean optional
              Pay: action (request: SmallRequest) {
                assign Paid to Charge(request)
              }
            }
            """;
        var (domain, _, analysis) = Analyze(poly, surface);

        await Assert.That(WithCode(analysis, "DMCON014")).IsEmpty();
        await Assert.That(WithCode(analysis, "DMCON001")).IsNotEmpty();
        await Assert.That(CallStatus(domain, analysis)).IsEqualTo(ContractBindingStatus.Incompatible);
        await Assert.That(analysis.GetMetadata<ContractBoundaryMetadata>(Call(domain)) is null).IsTrue();
    }

    /// <summary>
    /// A precondition is decided only when it names the bound argument. A strict bound is never
    /// widened into a proof, a non-numeric literal is never a proof, and only a caller bound the
    /// merge can decide is proven or violated.
    /// </summary>
    [Test]
    public async Task ParameterScopedPrecondition_StrictBoundsAreNeverWidenedIntoAProof() {
        static DomainExpression Request() => DomainExpression.Parameter("request");

        static DomainExpression GreaterThan(object value) =>
            DomainExpression.GreaterThan(Request(), DomainExpression.Literal(value));

        var ten = new RangeConstraint(0, 10);

        await Assert.That(ParameterVerdict(GreaterThan(0), [ten]))
            .IsEqualTo(ContractBoundaryVerdict.Unknown);
        await Assert.That(ParameterVerdict(
            DomainExpression.LessThan(Request(), DomainExpression.Literal(10)), [ten]))
            .IsEqualTo(ContractBoundaryVerdict.Unknown);
        await Assert.That(ParameterVerdict(
            DomainExpression.GreaterThanOrEqual(Request(), DomainExpression.Literal(10)), [ten]))
            .IsEqualTo(ContractBoundaryVerdict.Unknown);
        await Assert.That(ParameterVerdict(GreaterThan(0), []))
            .IsEqualTo(ContractBoundaryVerdict.Unknown);
        await Assert.That(ParameterVerdict(GreaterThan(0.5), [ten]))
            .IsEqualTo(ContractBoundaryVerdict.Unknown);
        await Assert.That(ParameterVerdict(
            DomainExpression.Equal(Request(), DomainExpression.Literal(5)), [ten]))
            .IsEqualTo(ContractBoundaryVerdict.Unknown);
        await Assert.That(ParameterVerdict(GreaterThan("abc"), [ten]))
            .IsEqualTo(ContractBoundaryVerdict.Unknown);

        await Assert.That(ContractBoundaryCheck.ComparisonVerdict(
            [new RangeConstraint(5, 5)], ComparisonKind.Equal, 5))
            .IsEqualTo(ContractBoundaryVerdict.Proven);
        await Assert.That(ContractBoundaryCheck.ComparisonVerdict(
            [ten], ComparisonKind.GreaterThan, 10))
            .IsEqualTo(ContractBoundaryVerdict.Violated);
        await Assert.That(ContractBoundaryCheck.ComparisonVerdict(
            [ten], ComparisonKind.GreaterThanOrEqual, 11))
            .IsEqualTo(ContractBoundaryVerdict.Violated);
        await Assert.That(ContractBoundaryCheck.ComparisonVerdict(
            [new RangeConstraint(-5, -1)], ComparisonKind.GreaterThan, 0))
            .IsEqualTo(ContractBoundaryVerdict.Violated);
    }

    /// <summary>
    /// The DSL cannot author constraints on an action parameter, so this builds the caller's
    /// argument with its own constraints the way a narrowed parameter would carry them.
    /// </summary>
    private static (Domain Domain, DomainSession Session, AnalysisResult Analysis) AnalyzeParameterPrecondition(
        DomainExpression precondition,
        IReadOnlyList<Constraint> callerConstraints) {
        var surface = new ImportedContract(
            "Billing",
            ContractSourceKind.ExternalProvider,
            "billing",
            "v1",
            [
                new ContractEndpoint(
                    "Charge",
                    ContractEndpointKind.Operation,
                    ContractEndpointDirection.Outbound,
                    new DomainTypeReference("Number")) {
                    SourceName = "Charge",
                    Preconditions = [new Policy("Positive", precondition)],
                },
            ]) { Types = [] };

        var tree = DslSyntaxTree.Parse("""
            domain Shop
            uses billing

            Order: entity {
              Paid: Boolean optional
              Pay: action (request: Number) {
                assign Paid to Charge(request)
              }
            }
            """);
        var session = DomainSession.Create(tree.Uses, SessionOptions.Bare(Catalog(new ContractLibrary("billing", surface))));
        var changes = new List<DomainChange>(new DomainResolver(tree, session).Resolve());
        changes.Add(new RemoveParameterFromActionChange("Order", "Pay", "request"));
        changes.Add(new AddParameterToActionChange(
            "Order", "Pay", new Property("request", new DomainTypeReference("Number"), callerConstraints)));
        var applied = new DomainEvolution(TestCatalogs.Core, new Domain("_", [])).Apply(changes, session: session);
        return (applied.Root, session, session.Analyze(applied.Root));
    }

    private static ContractBoundaryVerdict? ParameterVerdict(
        DomainExpression precondition,
        IReadOnlyList<Constraint> callerConstraints) {
        var (domain, _, analysis) = AnalyzeParameterPrecondition(precondition, callerConstraints);
        return analysis.GetMetadata<ContractBoundaryMetadata>(Call(domain))
            ?.Precondition;
    }
}
