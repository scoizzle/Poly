using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Lowering;

/// <summary>The aggregate a <see cref="ActionAggregateFact"/> stands for.</summary>
public enum ActionAggregateFactKind {
    /// <summary><c>count rel</c> (an <c>int</c>, the collection's Count) or <c>count rel where p</c> (a <c>long</c>).</summary>
    Count,
    /// <summary><c>any rel where p</c>.</summary>
    Any,
    /// <summary><c>none rel where p</c>.</summary>
    None,
    /// <summary><c>all rel where p</c> (false over no rows).</summary>
    All,
    /// <summary><c>sum rel prop</c> over a required integral property (a <c>long</c>).</summary>
    Sum,
    /// <summary>A scalar Boolean property or policy read through a required to-one reference.</summary>
    ReferenceScalar,
}

/// <summary>
/// One read-only aggregate over a collection of the acting entity that an action's facts method takes as a
/// parameter instead of reading the loaded collection. <see cref="Occurrences"/> are the aggregate nodes it stands
/// for (compared by reference): structurally equal aggregates the action reads in several places share one fact.
/// <see cref="Expression"/> is the first of them; <see cref="ParameterName"/> is the facts method's parameter.
/// An emptiness test (<c>count rel [where p] == 0</c>, <c>&gt; 0</c> and their equivalents) is a
/// <see cref="ActionAggregateFactKind.None"/> or <see cref="ActionAggregateFactKind.Any"/> fact over the comparison.
/// </summary>
public sealed class ActionAggregateFact {
    /// <summary>Creates a fact standing for every node in <paramref name="occurrences"/>.</summary>
    public ActionAggregateFact(
        IReadOnlyList<DomainExpression> occurrences, ActionAggregateFactKind kind, string relationshipName,
        string parameterName, string? referenceMember = null, bool referenceIsPolicy = false) {
        ArgumentNullException.ThrowIfNull(occurrences);
        ArgumentOutOfRangeException.ThrowIfZero(occurrences.Count);
        ArgumentException.ThrowIfNullOrEmpty(relationshipName);
        ArgumentException.ThrowIfNullOrEmpty(parameterName);
        Occurrences = occurrences;
        Kind = kind;
        RelationshipName = relationshipName;
        ParameterName = parameterName;
        ReferenceMember = referenceMember;
        ReferenceIsPolicy = referenceIsPolicy;
    }

    /// <summary>The first aggregate node the fact stands for.</summary>
    public DomainExpression Expression => Occurrences[0];

    /// <summary>Every aggregate node the fact stands for, compared by reference, in walk order.</summary>
    public IReadOnlyList<DomainExpression> Occurrences { get; }

    /// <summary>The aggregate's kind.</summary>
    public ActionAggregateFactKind Kind { get; }

    /// <summary>The acting entity's collection the aggregate reads.</summary>
    public string RelationshipName { get; }

    /// <summary>The facts method's parameter for the aggregate.</summary>
    public string ParameterName { get; }

    /// <summary>For <see cref="ActionAggregateFactKind.ReferenceScalar"/>, the member read on the referenced entity.</summary>
    public string? ReferenceMember { get; }

    /// <summary>True when <see cref="ReferenceMember"/> names a policy on the referenced entity.</summary>
    public bool ReferenceIsPolicy { get; }
}

/// <summary>
/// The aggregate facts seam between lowering and a storage host. The static planner now lives in the
/// core <see cref="ActionEntryPlanPass"/> (<see cref="ActionEntryPlan.AggregateCandidates"/> and
/// <see cref="ActionEntryPlan.VacuousGuardOperands"/>); these public methods are adapters over that
/// published plan so existing callers keep their behavior.
/// </summary>
public static class ActionAggregateFacts {
    /// <summary>The internal facts method lowering emits for <paramref name="actionName"/>.</summary>
    public static string MethodName(string actionName) {
        ArgumentException.ThrowIfNullOrEmpty(actionName);
        return "__" + actionName + "WithFacts";
    }

    /// <summary>
    /// True when <paramref name="comparison"/> only asks whether a collection count is zero: <c>count rel [where p]</c>
    /// compared with the integer literal 0 or 1 by an operator whose answer is decided by emptiness alone
    /// (<c>== 0</c>, <c>&lt;= 0</c>, <c>&lt; 1</c> are empty; <c>!= 0</c>, <c>&gt; 0</c>, <c>&gt;= 1</c> are non-empty), in
    /// either operand order. <paramref name="nonEmpty"/> is the comparison's answer when a row matches.
    /// </summary>
    public static bool TryGetEmptinessTest(Comparison comparison, out CountExpr count, out bool nonEmpty) =>
        ActionAggregateFactPlanner.TryGetEmptinessTest(comparison, out count, out nonEmpty);

    /// <summary>
    /// The aggregates <paramref name="action"/>'s facts method may take, in parameter order; read from
    /// the published <see cref="ActionEntryPlanMetadata"/> and failing closed when it is absent.
    /// </summary>
    public static IReadOnlyList<ActionAggregateFact> Candidates(
        Domain domain, Entity entity, Action action, INodeMetadataProvider analysis) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(analysis);
        return analysis.RequireActionEntryPlan(action).AggregateCandidates;
    }

    /// <summary>
    /// The guard operands the action method provably never evaluates, read from the published
    /// <see cref="ActionEntryPlanMetadata"/> and failing closed when it is absent.
    /// </summary>
    public static IReadOnlySet<DomainExpression> VacuousGuardOperands(
        Domain domain, Entity entity, Action action, INodeMetadataProvider analysis) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(analysis);
        return analysis.RequireActionEntryPlan(action).VacuousGuardOperands;
    }

    /// <summary>
    /// The relationships an action's effects may change, or <see langword="null"/> when an effect can change state
    /// that cannot be seen from the effect list (an invoked action, a loop, a stage transition or a detached create).
    /// </summary>
    public static IReadOnlySet<string>? EffectMutatedRelationships(IReadOnlyList<Effect> effects) {
        ArgumentNullException.ThrowIfNull(effects);
        return ActionAggregateFactPlanner.EffectMutatedRelationships(effects);
    }
}
