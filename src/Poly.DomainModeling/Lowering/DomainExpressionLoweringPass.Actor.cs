using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Lowering;

// The reserved actor expression root (#1504 slice 3): host principal reads, resolved actor row reads
// and D7 auth failures. Actor row reads reference contributed parameters (`principal`, `__actor_X`)
// that the actor contribution pass adds and threads through callers.
public sealed partial class DomainExpressionLoweringPass {
    protected override LoweredExpression ActorReference(ActorReference actor) {
        var entityName = _analysis.GetMetadata<ActorReferenceMetadata>(actor)?.ActorEntityName
            ?? throw new InvalidOperationException("Actor reference has no inferred actor entity type.");
        var statements = new List<Node>();
        GuardPrincipal(statements);
        GuardActor(statements, entityName);
        return new LoweredExpression(
            statements,
            [],
            new Parameter(ActorRuntimeNames.ActorParameter(entityName)));
    }

    protected override LoweredExpression ActorHasRole(ActorHasRole actorRole) {
        var statements = new List<Node>();
        GuardPrincipal(statements);
        var principal = new Parameter(ActorRuntimeNames.PrincipalParameter);
        var value = new Invoke(new Member(principal, "HasRole"), new Constant(actorRole.Role));
        return new LoweredExpression(statements, [], value);
    }

    protected override LoweredExpression QualifiedPolicyReference(QualifiedPolicyReference reference) =>
        throw new InvalidOperationException(
            $"Qualified policy '{reference.EntityName}.{reference.PolicyName}' can only be lowered as a require guard.");

    /// <summary>
    /// A key or claim property read inside an actor entity's own policy body (#1504 slice 5).
    /// The actor key is the principal subject id; a claim reads the host principal first and falls
    /// back to the stored actor row when the actor is stored. A principal-only actor never reads a row.
    /// </summary>
    private LoweredExpression LowerActorSelfProperty(ActorSelfPropertyMetadata metadata) {
        var statements = new List<Node>();
        GuardPrincipal(statements);
        var principal = new Parameter(ActorRuntimeNames.PrincipalParameter);
        if (metadata.IsKey)
            return new LoweredExpression(statements, [], new Member(principal, "Id"));
        var actor = new Parameter(ActorRuntimeNames.ActorParameter(metadata.ActorEntityName));
        if (metadata.IsClaim) {
            var claim = _names.Next("claim");
            var variables = new List<Variable> { claim };
            statements.Add(new Assignment(claim, new Invoke(new Member(principal, "Claim"), new Constant(metadata.PropertyName))));
            if (metadata.PrincipalOnly)
                return new LoweredExpression(statements, variables, claim);
            var fallback = new Conditional(
                new Equal(actor, new Constant(null)),
                new Constant(null),
                new Member(actor, ResolveName(metadata.PropertyName)));
            var value = new Conditional(new Equal(claim, new Constant(null)), fallback, claim);
            return new LoweredExpression(statements, variables, value);
        }
        GuardActor(statements, metadata.ActorEntityName);
        return new LoweredExpression(statements, [], new Member(actor, ResolveName(metadata.PropertyName)));
    }

    private LoweredExpression LowerActorMember(MemberAccess member, ActorMemberMetadata metadata) {
        if (metadata.Kind is ActorMemberKind.RelatedProperty or ActorMemberKind.RelatedNavigation) {
            var target = Route(member.Target);
            var memberName = metadata.Kind == ActorMemberKind.RelatedNavigation
                ? ResolveName(metadata.MemberName)
                : metadata.MemberName;
            if (!metadata.TargetCanBeNull)
                return new LoweredExpression(target.Statements, target.Variables, new Member(target.Value, memberName));
            var related = _names.Next("related");
            var statements2 = new List<Node>(target.Statements) { new Assignment(related, target.Value) };
            var variables2 = new List<Variable>(target.Variables) { related };
            var value2 = new Conditional(
                new Equal(related, new Constant(null)),
                new Constant(null),
                new Member(related, memberName));
            return new LoweredExpression(statements2, variables2, value2);
        }

        var statements = new List<Node>();
        var variables = new List<Variable>();
        GuardPrincipal(statements);
        var principal = new Parameter(ActorRuntimeNames.PrincipalParameter);

        if (metadata.Kind == ActorMemberKind.PrincipalId) {
            return new LoweredExpression(statements, variables, new Member(principal, "Id"));
        }

        var actorEntityName = metadata.ActorEntityName
            ?? throw new InvalidOperationException("Actor member has no inferred actor entity type.");
        if (metadata.Kind == ActorMemberKind.Claim) {
            var claim = _names.Next("claim");
            variables.Add(claim);
            statements.Add(new Assignment(claim, new Invoke(new Member(principal, "Claim"), new Constant(metadata.MemberName))));
            if (!ActorUsesStoredRow(actorEntityName))
                return new LoweredExpression(statements, variables, claim);
            var actor = new Parameter(ActorRuntimeNames.ActorParameter(actorEntityName));
            var fallback = new Conditional(
                new Equal(actor, new Constant(null)),
                new Constant(null),
                new Member(actor, metadata.MemberName));
            var value = new Conditional(new Equal(claim, new Constant(null)), fallback, claim);
            return new LoweredExpression(statements, variables, value);
        }

        GuardActor(statements, actorEntityName);
        var actorValue = new Parameter(ActorRuntimeNames.ActorParameter(actorEntityName));
        var resolvedMember = metadata.Kind == ActorMemberKind.ActorNavigation
            ? ResolveName(metadata.MemberName)
            : metadata.MemberName;
        return new LoweredExpression(statements, variables, new Member(actorValue, resolvedMember));
    }

    private bool ActorUsesStoredRow(string actorEntityName) {
        var entity = _domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, actorEntityName, StringComparison.Ordinal));
        if (entity?.Actor is not { } actor)
            return true;
        var mode = _analysis.GetMetadata<EntityStructureMetadata>(entity)?.ActorStorage
            ?? actor.ClassifyStorage(entity, ActorMetadata.IsReferencedAsEntity(entity, _domain));
        return mode != ActorStorageMode.PrincipalOnly;
    }

    private void GuardPrincipal(List<Node> statements) {
        statements.Add(new IfStatement(
            new Equal(new Parameter(ActorRuntimeNames.PrincipalParameter), new Constant(null)),
            new Block([ActorUnauthenticated("No principal was supplied for an actor expression.")])));
    }

    private void GuardActor(List<Node> statements, string actorEntityName) {
        statements.Add(new IfStatement(
            new Equal(new Parameter(ActorRuntimeNames.ActorParameter(actorEntityName)), new Constant(null)),
            new Block([ActorUnauthenticated(
                $"No '{actorEntityName}' actor could be resolved for the current principal.")])));
    }

    private Node ActorUnauthenticated(string message) {
        var spec = new FailureLowering.Spec(
            FailureKind.Unauthenticated,
            new Constant(message),
            ElementPath,
            _context.ActiveGuard,
            Code: ActorFailureCode());
        if (_context.ActionResultType is { } resultType)
            return FailureLowering.Return(resultType, spec);
        if (_context.BoolPredicateFailsClosed)
            return new Return(new Constant(false));
        return new ThrowStatement(new New(new NamedTypeReference("System.InvalidOperationException"), new Constant(message)));
    }

    private string ActorFailureCode() {
        if (_context.ActiveGuardCodeId is { } guardId)
            return FailureCodes.Element(_domain.Name, ElementPath, guardId);
        return FailureCodes.At(_domain.Name, _context.ActiveFailureCodePath ?? ElementPath, FailureKind.Unauthenticated);
    }
}
