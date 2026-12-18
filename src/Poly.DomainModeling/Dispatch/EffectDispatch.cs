using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;

namespace Poly.DomainModeling.Dispatch;

/// <summary>
/// Dispatch base for the closed <see cref="Effect"/> hierarchy.
/// Subclasses implement the method for every effect subtype; the abstract methods and the
/// exhaustive <see cref="Route"/> switch make a new effect without a handler a compile error.
/// Methods are named by the type they handle, not by the pattern.
/// The concern (lower, print, execute) lives in the subclass name.
/// </summary>
public abstract class EffectDispatch<TResult> {
    // ── Methods named by the Effect subtype ──

    protected abstract TResult StageTransition(StageTransitionEffect e);
    protected abstract TResult Assign(AssignEffect e);
    protected abstract TResult CreateEntityInstance(CreateEntityInstance e);
    protected abstract TResult CreateEntityInRelationship(CreateEntityInRelationshipEffect e);
    protected abstract TResult InvokeAction(InvokeActionEffect e);
    protected abstract TResult ForEachInvoke(ForEachInvokeEffect e);
    protected abstract TResult ForEach(ForEachEffect e);
    protected abstract TResult Composite(CompositeEffect e);
    protected abstract TResult Conditional(ConditionalEffect e);
    protected abstract TResult Link(LinkEffect e);
    protected abstract TResult Unlink(UnlinkEffect e);

    /// <summary>
    /// Routes an <see cref="Effect"/> to the appropriate handler method. The closed hierarchy
    /// makes the switch exhaustive: a new subtype without an arm does not compile (CS8509).
    /// </summary>
    public TResult Route(Effect effect) {
        ArgumentNullException.ThrowIfNull(effect);
        return effect switch {
            StageTransitionEffect e => StageTransition(e),
            AssignEffect e => Assign(e),
            CreateEntityInstance e => CreateEntityInstance(e),
            CreateEntityInRelationshipEffect e => CreateEntityInRelationship(e),
            InvokeActionEffect e => InvokeAction(e),
            ForEachInvokeEffect e => ForEachInvoke(e),
            ForEachEffect e => ForEach(e),
            CompositeEffect e => Composite(e),
            ConditionalEffect e => Conditional(e),
            LinkEffect e => Link(e),
            UnlinkEffect e => Unlink(e),
        };
    }
}