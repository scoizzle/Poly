using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.Interpretation;

using AccessModifier = Poly.Introspection.AccessModifier;
using Syntactic = Poly.AbstractSyntax.Nodes;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Ontology.Constraints;

namespace Poly.DomainModeling.Lowering;

// Invariants: policy methods, unique-property invariants, and entity-level guard methods.
public sealed partial class DomainModuleLowering {
    /// <summary>
    /// Assign of a unique property calls <c>this.EnsureUnique</c>. The same value
    /// already on this instance is Success. A different value fails closed: this method holds
    /// no storage port. It is private because no printed module calls it: the storage library
    /// rewrites every EnsureUnique-then-assign into <c>db.Exists</c>/<c>Release</c>/<c>Record</c>
    /// on the <c>IStoragePort</c> the action receives, and a document whose <c>uses</c> names no
    /// library that compiles <c>unique</c> is DMLIB001. It stays as the fail-closed body the
    /// lowering shape names, never as API a caller could reach (#524).
    /// </summary>
    private static MethodDefinitionNode EnsureUniqueAssignMethod(Entity entity) {
        var propertyName = new Parameter("propertyName", TypeReference.To(typeof(string)));
        var value = new Parameter("value", StoreJobObjectType());
        var nodes = new List<Node> {
            new IfStatement(
                new Equal(value, new Constant(null)),
                new Block([DomainResultSuccess()]))
        };
        foreach (var prop in entity.Properties) {
            if (!prop.Constraints.OfType<UniqueConstraint>().Any())
                continue;
            nodes.Add(new IfStatement(
                new Syntactic.And(
                    new Equal(propertyName, new Constant(prop.Name)),
                    new Invoke(
                        new Member(TypeReference.To(typeof(object)), "Equals"),
                        new Member(new ThisReference(), prop.Name),
                        value)),
                new Block([DomainResultSuccess()])));
        }
        nodes.Add(FailureLowering.Return(new NamedTypeReference("DomainResult"), new FailureLowering.Spec(
            FailureKind.Constraint, new Constant("A unique assign needs the storage port."), entity.Name)));
        return new MethodDefinitionNode(
            "EnsureUnique",
            new NamedTypeReference("DomainResult"),
            Parameters: [propertyName, value],
            Body: new Block(nodes),
            AccessModifier: AccessModifier.Private);
    }

    private static Return DomainResultSuccess() =>
        new(new Invoke(new Member(new NamedTypeReference("DomainResult"), "Success")));

    /// <summary>The internal result-typed policy evaluator; <c>__</c> is the reserved generated surface.</summary>
    internal const string PolicyResultPrefix = "__ResultOf";

    internal static string PolicyResultMethodName(string policyName) => PolicyResultPrefix + policyName;

    internal static Node BoolResultType() =>
        new NamedTypeReference("DomainResult", TypeArguments: [TypeReference.To(typeof(bool))]);

    /// <summary>
    /// Emits one bool method per entity, stage, and action policy. A require copy
    /// (same expression instance as the definition) and a <c>not_</c> use do not emit a
    /// second method; any other name clash throws (analysis reports it first).
    /// </summary>
    private static void AddPolicyMethods(
        Entity entity, Domain domain, INodeMetadataProvider metadata,
        List<MethodDefinitionNode> methods,
        Dictionary<(string Entity, string Policy), Node>? policyBodies,
        LoweringProvenance? provenance = null,
        QuantifierHelperSink? quantifierHelpers = null) {
        // ── Policies as bool methods ──────────────────────────────
        // One unqualified method per policy name. Entity, stage, and action-local
        // definitions share that namespace with the action methods. A require copy
        // (same expression instance as the definition) and a not_ use do not emit a
        // second method, whether the require sits on a stage or an action. Any other
        // name clash throws (analysis reports it first).
        var definedPolicies = new Dictionary<string, Policy>(StringComparer.Ordinal);
        var helperSink = quantifierHelpers ?? new QuantifierHelperSink();
        void AddPolicyMethod(Policy policy) {
            if (policy.IsInlineGuard)
                throw new InvalidOperationException(
                    $"Inline guard '{policy.Name}' on entity '{entity.Name}' is lowered into its action body, not as a policy method.");
            if (methods.Exists(m => string.Equals(m.Name, policy.Name, StringComparison.Ordinal)))
                throw new InvalidOperationException(
                    $"Policy '{policy.Name}' is already defined on entity '{entity.Name}'.");
            definedPolicies.Add(policy.Name, policy);
            var body = LowerExpressionToMethodBody(policy.Expression, entity, domain, analysis: metadata);
            if (body is not null)
                policyBodies?.Add((entity.Name, policy.Name), body);
            var policyPath = LoweringSourceLocations.Path(domain, policy);
            var policyLocation = LoweringSourceLocations.ForPolicy(policy);
            // #1591: an infallible policy (no arithmetic or fallible nested comparison) needs no
            // result-typed wrapper; the bool method is one readable expression (quantifiers stay
            // extracted into shared helpers). Guards call the bool method directly.
            if (IsInfalliblePolicy(entity, policy, domain, metadata)) {
                var directNode = LowerExpressionToMethodBody(
                    policy.Expression, entity, domain, metadata, helperSink, policy.Name);
                var directBody = directNode as Block ?? new Block(directNode is null ? [] : [directNode]);
                methods.Add(new MethodDefinitionNode(
                    policy.Name,
                    TypeReference.To(typeof(bool)),
                    Body: directBody,
                    AccessModifier: AccessModifier.Public));
                provenance?.AddMethod(entity.Name, policy.Name, policyPath, policyLocation);
                provenance?.AnchorSubtree(directBody, policyPath, policyLocation);
                return;
            }
            // #1549: the internal result-typed body is the one evaluation that can distinguish a
            // satisfied predicate from an arithmetic failure. Guards and expression policy references
            // call it and propagate FailureKind.Arithmetic; the public bool method keeps the documented
            // predicate answer (false when the predicate cannot be evaluated) without throwing.
            var resultMethodName = PolicyResultMethodName(policy.Name);
            var resultBody = LowerPolicyResultToMethodBody(
                policy.Expression, entity, domain, metadata, policy.Name, helperSink);
            methods.Add(new MethodDefinitionNode(
                resultMethodName,
                BoolResultType(),
                Body: resultBody,
                AccessModifier: AccessModifier.Internal));
            var resultVar = new Variable("result");
            var boolBody = new Block([
                new Assignment(resultVar, new Invoke(new Member(new ThisReference(), resultMethodName))),
                new Return(new Syntactic.And(
                    new Member(resultVar, "IsSuccess"),
                    new Member(resultVar, "Value")))
            ], [resultVar]);
            methods.Add(new MethodDefinitionNode(
                policy.Name,
                TypeReference.To(typeof(bool)),
                Body: boolBody,
                AccessModifier: AccessModifier.Public
            ));
            provenance?.AddMethod(entity.Name, resultMethodName, policyPath, policyLocation);
            provenance?.AnchorSubtree(resultBody, policyPath, policyLocation);
            provenance?.AddMethod(entity.Name, policy.Name, policyPath, policyLocation);
            provenance?.AnchorSubtree(boolBody, policyPath, policyLocation);
        }

        bool IsRequireUse(Policy policy) =>
            policy.IsInlineGuard
            || PolicyNegation.IsMarker(policy)
            || (definedPolicies.TryGetValue(policy.Name, out var existing)
                && ReferenceEquals(existing.Expression, policy.Expression));

        foreach (var policy in entity.Policies)
            AddPolicyMethod(policy);
        foreach (var stage in entity.Stages)
            foreach (var policy in stage.Policies)
                if (!IsRequireUse(policy))
                    AddPolicyMethod(policy);
        foreach (var action in entity.Actions.Concat(entity.Stages.SelectMany(s => s.Actions)))
            foreach (var policy in action.Policies)
                if (!IsRequireUse(policy))
                    AddPolicyMethod(policy);
        if (quantifierHelpers is null)
            methods.AddRange(helperSink.Methods);
    }
}