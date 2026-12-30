using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Dsl;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// The core action-entry plan is the one static plan lowering and hosts read: ordered guards,
/// validation shape, combined constraints/hoists, aggregate candidates/vacuous operands, and
/// fail-closed access when the bag is absent.
/// </summary>
public sealed class ActionEntryPlanPassTests {
    private static (Domain Domain, AnalysisResult Analysis) Analyze(string dsl) =>
        EvolvedDomain.FromDsl(dsl);

    private static Entity EntityNamed(Domain domain, string name) =>
        domain.Types.OfType<Entity>().Single(entity => entity.Name == name);

    private static Action ActionNamed(Entity entity, string name) =>
        entity.Actions.Concat(entity.Stages.SelectMany(stage => stage.Actions))
            .Single(action => action.Name == name);

    private static ActionEntryPlan Plan(AnalysisResult analysis, Action action) =>
        analysis.RequireActionEntryPlan(action);

    [Test]
    public async Task Pass_PublishesPlanForEveryAction_AfterDeclaredProducers() {
        var (domain, analysis) = Analyze("""
            domain P
            Item: entity {
              Name: Text
              Go: action { assign Name to "x" }
            }
            """);
        var action = ActionNamed(EntityNamed(domain, "Item"), "Go");
        var plan = Plan(analysis, action);
        await Assert.That(plan.Action).IsEqualTo(action);
        await Assert.That(plan.IsUniqueDefinition).IsTrue();
        await Assert.That(plan.AggregateRootName).IsEqualTo("Item");
        var order = analysis.Telemetry.Passes.Select(pass => pass.PassName).ToList();
        var index = order.IndexOf(ActionEntryPlanPass.Id);
        await Assert.That(index).IsGreaterThan(order.IndexOf(EffectInvariantAnalyzer.Id));
        await Assert.That(index).IsGreaterThan(order.IndexOf(ImplicitPostconditionAnalyzer.Id));
        await Assert.That(index).IsGreaterThan(order.IndexOf(CapabilityAnalyzer.Id));
        await Assert.That(index).IsGreaterThan(order.IndexOf(OwnershipAggregatePass.Id));
    }

    [Test]
    public async Task Guards_StageGatePolicyOrderAndSuppression_AreExact() {
        var (domain, analysis) = Analyze("""
            domain S
            Order: entity {
              Qty: Number range(0, 100) default(0)
              Note: Text optional
              Small: policy { Qty <= 10 }
              HasNote: policy { Note is not null }
              Open: stage require Small, HasNote {
                Peek: action require not Small { assign Qty to 50 }
                Lift: action require not HasNote { assign Qty to 5 }
                Keep: action require Qty > 0 { assign Qty to 5 }
              }
            }
            """);
        var order = EntityNamed(domain, "Order");
        var peek = Plan(analysis, ActionNamed(order, "Peek"));
        var lift = Plan(analysis, ActionNamed(order, "Lift"));
        var keep = Plan(analysis, ActionNamed(order, "Keep"));

        await Assert.That(keep.StageName).IsEqualTo("Open");
        await Assert.That(keep.StageGateGuard).IsNotNull();
        await Assert.That(keep.StageGateGuard!.Kind).IsEqualTo(ActionEntryGuardKind.StageGate);
        await Assert.That(keep.StageGateGuard.FailureKind).IsEqualTo("Stage");
        await Assert.That(keep.StageGateGuard.Message)
            .IsEqualTo("'Keep' requires stage 'Open' on entity 'Order'.");
        await Assert.That(keep.StageGateGuard.Guard).IsEqualTo("Open");

        var keepContext = keep.StageContexts.Single();
        await Assert.That(keepContext.HasStageGate).IsTrue();
        await Assert.That(keepContext.Guards[0].Kind).IsEqualTo(ActionEntryGuardKind.StageGate);
        await Assert.That(string.Join(",", keepContext.Guards.Skip(1).Select(guard => guard.GuardName)))
            .IsEqualTo("Qty > 0,Small,HasNote");
        await Assert.That(keepContext.Guards[1].FailureKind).IsEqualTo("Policy");
        await Assert.That(keepContext.Guards[1].Message)
            .IsEqualTo("'Keep' blocked by guard 'Qty > 0'.");
        await Assert.That(keepContext.Guards[2].Message)
            .IsEqualTo("'Keep' blocked by policy 'Small'.");

        var peekPolicies = String.Join(",", peek.StageContexts.Single().StagePolicyGuards
            .Select(guard => guard.GuardName));
        var liftPolicies = String.Join(",", lift.StageContexts.Single().StagePolicyGuards
            .Select(guard => guard.GuardName));
        await Assert.That(peekPolicies).IsEqualTo("HasNote");
        await Assert.That(liftPolicies).IsEqualTo("Small");
        await Assert.That(peek.StageContexts.Single().Guards.Any(guard =>
            guard.Policy is not null && guard.Policy.Name == PolicyNegation.NameOf("Small"))).IsTrue();
    }

    [Test]
    public async Task ValidationShape_EntryAndLeadingClientGuards_AndParameterNames() {
        var (domain, analysis) = Analyze("""
            domain V
            Tag: entity { Label: Text }
            Item: entity {
              Qty: Number range(0, 100) default(0)
              Adjust(amount: Number, tag: Tag): action require amount > 0 {
                assign Qty to amount
              }
            }
            """);
        var item = EntityNamed(domain, "Item");
        var adjust = ActionNamed(item, "Adjust");
        var plan = Plan(analysis, adjust);
        await Assert.That(plan.RequiredReferenceParameterNames.SequenceEqual(["tag"])).IsTrue();
        await Assert.That(plan.EntryGuards.Any(guard =>
            guard.Kind == ActionEntryGuardKind.RequiredReference
            && guard.ParameterName == "tag"
            && guard.Message == "'tag' is required.")).IsTrue();
        await Assert.That(plan.ActionPolicyGuards.Single().IsClientOnly).IsTrue();

        var validation = plan.Validation(hasStageGate: false);
        await Assert.That(validation.HasEntryGuards).IsTrue();
        await Assert.That(validation.HasLeadingClientGuards).IsTrue();
        await Assert.That(validation.LeadingClientPolicyCount).IsEqualTo(1);
        await Assert.That(validation.HasEntityReferenceParameters).IsTrue();
        await Assert.That(validation.SeparateClientGuards).IsTrue();
        await Assert.That(validation.PrimaryBeforeReferences).IsTrue();
        await Assert.That(string.Join(",", validation.ParameterNames)).IsEqualTo("amount,tag");
        await Assert.That(plan.Validation(hasStageGate: true).LeadingClientPolicyCount).IsEqualTo(0);

        var ordered = plan.OrderedGuards(null, hasStageGate: false);
        await Assert.That(ordered[0].Kind).IsEqualTo(ActionEntryGuardKind.RequiredReference);
        await Assert.That(ordered[1].Kind).IsEqualTo(ActionEntryGuardKind.LeadingClientPolicy);
        await Assert.That(ordered[1].GuardName).IsEqualTo("amount > 0");

        var surface = ActionArgumentValidation.Plan(item, adjust, domain, analysis, hasStageGate: false);
        await Assert.That(surface.HasEntryGuards).IsTrue();
        await Assert.That(surface.SeparateClientGuards).IsTrue();
        await Assert.That(surface.HasStageGate).IsFalse();
        await Assert.That(string.Join(",", ActionArgumentValidation.ParameterNames(
            item, adjust, domain, analysis, surface))).IsEqualTo("amount,tag");

        var gatedSurface = ActionArgumentValidation.Plan(item, adjust, domain, analysis, hasStageGate: true);
        await Assert.That(gatedSurface.HasStageGate).IsTrue();
        await Assert.That(string.Join(",", ActionArgumentValidation.ParameterNames(
            item, adjust, domain, analysis, gatedSurface))).IsEqualTo("tag");
    }

    [Test]
    public async Task CombinedConstraintsAndHoistedPreconditions_ReadFromInvariantAndPostconditionMetadata() {
        var (domain, analysis) = Analyze("""
            domain H
            Item: entity {
              Qty: Number range(0, 100) default(0)
              Done: Boolean default(false)
              Flag: Boolean default(true)
              Low: policy { Qty <= 10 }
              HasDone: policy { Done }
              DoneOrFlag: policy { Done or Flag }
              Go: action require Low require HasDone require DoneOrFlag {
                assign Qty to Qty - 1
                assign Done to false
              }
            }
            """);
        var item = EntityNamed(domain, "Item");
        var go = ActionNamed(item, "Go");
        var plan = Plan(analysis, go);
        var context = plan.StageContexts.Single();
        await Assert.That(context.RangeOf("Qty")!.Max).IsEqualTo(10);
        await Assert.That(plan.CombinedRanges["Qty"].Max).IsEqualTo(10);
        await Assert.That(plan.CombinedConstraints.ContainsKey("Qty")).IsTrue();
        await Assert.That(context.Preconditions.Count).IsEqualTo(3);
        await Assert.That(plan.HoistedPostconditions.Count).IsGreaterThan(0);
        var hoisted = plan.HoistedPostconditions.Single(item =>
            item.Require.Name == "DoneOrFlag");
        await Assert.That(hoisted.Condition).IsNotNull();
        await Assert.That(context.HoistedPostconditions.Any(entry =>
            ReferenceEquals(entry.Require, hoisted.Require))).IsTrue();
        await Assert.That(plan.Invariants).IsSameReferenceAs(
            analysis.GetMetadata<ActionInvariantMetadata>(go));
    }

    [Test]
    public async Task AggregateCandidatesAndVacuousGuardOperands_ArePublishedAndAdaptersAgree() {
        var (domain, analysis) = Analyze("""
            domain A
            Op: entity { Kind: Text }
            Envelope: entity {
              Code: Text
              Flag: Boolean default(false)
              Ready: Boolean default(true)
              ops: many Op
              Append(kind: Text): action require Flag require Flag or Ready {
                create in ops { Kind: kind }
              }
              CountOps: action require count ops == 0 { assign Flag to true }
            }
            """);
        var envelope = EntityNamed(domain, "Envelope");
        var countOps = ActionNamed(envelope, "CountOps");
        var countPlan = Plan(analysis, countOps);
        await Assert.That(countPlan.AggregateCandidates.Count).IsEqualTo(1);
        await Assert.That(countPlan.AggregateCandidates[0].Kind).IsEqualTo(ActionAggregateFactKind.None);
        await Assert.That(countPlan.AggregateCandidates[0].RelationshipName).IsEqualTo("ops");
        var adapterCandidates = ActionAggregateFacts.Candidates(domain, envelope, countOps, analysis);
        await Assert.That(adapterCandidates).IsSameReferenceAs(countPlan.AggregateCandidates);
        await Assert.That(adapterCandidates[0].Expression).IsSameReferenceAs(countPlan.AggregateCandidates[0].Expression);

        var append = ActionNamed(envelope, "Append");
        var appendPlan = Plan(analysis, append);
        await Assert.That(appendPlan.VacuousGuardOperands.Count).IsEqualTo(1);
        var vacuous = appendPlan.VacuousGuardOperands.Single();
        await Assert.That(vacuous).IsTypeOf<PropertyAccess>();
        await Assert.That(((PropertyAccess)vacuous).Name).IsEqualTo("Ready");
        var adapterVacuous = ActionAggregateFacts.VacuousGuardOperands(domain, envelope, append, analysis);
        await Assert.That(adapterVacuous).IsSameReferenceAs(appendPlan.VacuousGuardOperands);
        await Assert.That(ActionAggregateFacts.EffectMutatedRelationships(append.Effects)!)
            .IsEquivalentTo(appendPlan.EffectMutatedRelationships!);
    }

    [Test]
    public async Task PlanAccess_MissingMetadata_FailsClosedNamingBag() {
        var (domain, analysis) = Analyze("""
            domain F
            Item: entity {
              Name: Text
              Go: action { assign Name to "x" }
            }
            """);
        var item = EntityNamed(domain, "Item");
        var go = ActionNamed(item, "Go");
        var stripped = analysis.WithoutMetadata<ActionEntryPlanMetadata>(go);
        await Assert.That(stripped.GetActionEntryPlan(go)).IsNull();
        var thrown = await Assert.That(() => stripped.RequireActionEntryPlan(go))
            .Throws<InvalidOperationException>();
        await Assert.That(thrown!.Message).Contains(nameof(ActionEntryPlanMetadata));
        var adapter = await Assert.That(() => ActionArgumentValidation.Plan(
            item, go, domain, stripped, hasStageGate: false)).Throws<InvalidOperationException>();
        await Assert.That(adapter!.Message).Contains(nameof(ActionEntryPlanMetadata));
        var facts = await Assert.That(() => ActionAggregateFacts.Candidates(domain, item, go, stripped))
            .Throws<InvalidOperationException>();
        await Assert.That(facts!.Message).Contains(nameof(ActionEntryPlanMetadata));
    }
}
