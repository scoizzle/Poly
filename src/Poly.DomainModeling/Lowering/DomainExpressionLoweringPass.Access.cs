using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Lowering;

// Access: property, parameter, literal and owned-member reads.

public sealed partial class DomainExpressionLoweringPass {
    protected override LoweredExpression PropertyAccess(PropertyAccess p) {
        // Session ident folds (clocks) and Guid through LowerDefaultExpression.
        // Bare fragments without those tables stay Member so analysis can fail
        // closed on unknown property.
        var runtime = EffectLoweringPass.LowerDefaultExpression(
            p, typeHint: null, EffectiveMeaning, EffectiveForms);
        if (runtime is not null) return LoweredExpression.Of(runtime);

        // A name analysis resolved to a named policy is a call to the generated policy method.
        // This precedes the parameter table: a policy wins over a same-named action parameter,
        // matching the named `require` rule (analysis stamped the node).
        if (_analysis.GetMetadata<PolicyReferenceMetadata>(p) is { } policyReference)
            return LoweredExpression.Of(new Invoke(new Member(_currentSubject, policyReference.Policy.Name)));

        // Parameter-backed names (action parameters, peer binders, loop/function binders)
        // render as the bound parameter, never as a member of the current subject.
        if (_parameters.TryGetValue(p.Name, out var bound))
            return LoweredExpression.Of(bound);
        // Action parameters win over a property of the same name, including
        // inside a quantifier body (the nested pass inherits ActionParameterNames).
        if (_actionParameterNames?.Contains(p.Name) == true)
            return LoweredExpression.Of(new Parameter(p.Name));
        return LoweredExpression.Of(new Member(_currentSubject, ResolveName(p.Name)));
    }

    protected override LoweredExpression ParameterAccess(ParameterAccess p)
        => LoweredExpression.Of(
            _parameters.TryGetValue(p.Name, out var param) ? param : new Parameter(p.Name));

    protected override LoweredExpression Literal(Literal l)
        => LoweredExpression.Of(new Constant(l.Value));

    protected override LoweredExpression OwnedAccess(OwnedAccess oa)
        => Route(oa.Inner, new Member(_currentSubject, ResolveName(oa.OwnedName)));

    /// <summary>Applies the navigation name resolver (DSL nav → generated member name).</summary>
    private string ResolveName(string name) => _navigationNameResolver?.Invoke(name) ?? name;
}