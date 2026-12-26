using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

using Action = Poly.DomainModeling.Ontology.Action;
using Syntactic = Poly.AbstractSyntax.Nodes;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Lowering;

// Action parameter plumbing: the bound request parameter and contract-body splice.
public sealed partial class DomainModuleLowering {
    /// <summary>The private placeholder method a workspace operation bind calls; the C# printer
    /// replaces its body with the injected <c>I&lt;Provider&gt;Operations</c> port call.</summary>
    internal static string OperationBindMethodName(string bindingName) => $"__BindOperation_{bindingName}";

    /// <summary>Adds the placeholder operation-bind method for each operation bind targeting this entity.
    /// The VM module treats it as success because the simulator dispatches the producer's operation itself;
    /// the printed workspace code replaces the body with the provider port call (#1576).</summary>
    private static void AddOperationBindMethods(
        Entity entity, Domain domain, INodeMetadataProvider analysis, List<MethodDefinitionNode> methods) {
        if (!DomainAccess.WorkspaceDomainApi(domain))
            return;
        foreach (var binding in domain.ContractBindings.OrderBy(b => b.Name, StringComparer.Ordinal)) {
            var fact = analysis.GetMetadata<ContractBindingMetadata>(binding);
            if (fact is null || fact.Status is not ContractBindingStatus.Bound
                || fact.EndpointKind is not ContractEndpointKind.Operation)
                continue;
            var target = FindAction(domain, binding.ActionName);
            if (target is null || !string.Equals(target.Value.Entity.Name, entity.Name, StringComparison.Ordinal))
                continue;
            var bindingAction = target.Value.Action;
            var isVoid = bindingAction.Result is not { Members.Count: > 0 };
            Node returnType = isVoid
                ? new NamedTypeReference("DomainResult")
                : new NamedTypeReference("DomainResult",
                    TypeArguments: [MapDomainTypeRef(bindingAction.Result!.Members[0].Type, domain, analysis)]);
            var parameter = bindingAction.Parameters.FirstOrDefault(p =>
                string.Equals(p.Name, binding.LocalParameterName, StringComparison.Ordinal)) ?? bindingAction.Parameters[0];
            Node success = isVoid
                ? new Invoke(new Member(new NamedTypeReference("DomainResult"), "Success"))
                : new Invoke(new Member(returnType, "Success"),
                    new NullForgiving(new Default(bindingAction.Result!.Members[0].Type is var member
                        ? MapDomainTypeRef(member, domain, analysis)
                        : null)));
            var name = OperationBindMethodName(binding.Name);
            if (methods.Any(m => string.Equals(m.Name, name, StringComparison.Ordinal)))
                continue;
            methods.Add(new MethodDefinitionNode(
                name,
                returnType,
                [new Parameter(binding.LocalParameterName, MapDomainTypeRef(parameter.Type, domain, analysis))],
                new Block([new Return(success)]),
                AccessModifier: AccessModifier.Private));
        }
    }

    private static (Entity Entity, Action Action)? FindAction(Domain domain, string actionName) {
        foreach (var entity in domain.Types.OfType<Entity>().OrderBy(candidate => candidate.Name, StringComparer.Ordinal)) {
            var action = entity.Actions.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, actionName, StringComparison.Ordinal));
            if (action is not null)
                return (entity, action);
            foreach (var stage in entity.Stages) {
                action = stage.Actions.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, actionName, StringComparison.Ordinal));
                if (action is not null)
                    return (entity, action);
            }
        }
        return null;
    }

    /// <summary>
    /// When <paramref name="action"/> is bound to a contract endpoint, splices the library's
    /// contributed body at the bind: the bound `request` parameter, the body's leading statements, then
    /// <c>adapterResult = &lt;final expression&gt;</c> and
    /// <c>if (!adapterResult.IsSuccess)</c> returns that failure rewrapped as the action's result:
    /// <c>Failure(adapterResult.Error!.At("Entity.Action"))</c>, so kind, message and guard survive. A surface-only in-solution
    /// contribution erases the call and leaves the local action body untouched. The resolved
    /// endpoint is the binding fact lowering reads: a missing fact refuses, and a recorded
    /// non-<c>Bound</c> binding fact (#422) refuses instead of silently erasing the call.
    /// </summary>
    private static Node? SpliceContractBody(
        Domain domain, Entity entity, Action action, Node? effectsBody, bool isVoid,
        INodeMetadataProvider analysis, ContractSplicePlan? splice, LocalNames? names) {
        if (splice is null) return effectsBody;
        var binding = domain.ContractBindings.FirstOrDefault(b =>
            string.Equals(b.ActionName, action.Name, StringComparison.Ordinal));
        if (binding is null) return effectsBody;
        // The splice target is the published binding fact. A missing fact refuses: the
        // authored name may differ from the resolved exported identity (#420), so there is
        // nothing safe to guess with. This precedes the contract/endpoint early returns,
        // which would otherwise erase the call silently.
        var fact = analysis.GetMetadata<ContractBindingMetadata>(binding)
            ?? throw new InvalidOperationException(
                $"Contract binding '{binding.Name}' has no recorded binding fact, so the splice target is unknown. " +
                "Re-analyze the domain or remove the bind.");
        // #422: an acknowledged bind failure is stored, not hidden.
        if (fact.Status is not ContractBindingStatus.Bound)
            throw new InvalidOperationException(
                $"Contract binding '{binding.Name}' is recorded as '{fact.Status}' and cannot be lowered. " +
                "Resolve the finding (the contract, endpoint, parameter, or pin) or remove the acknowledgement.");
        var resolvedEndpoint = fact.Endpoint
            ?? throw new InvalidOperationException(
                $"Contract binding '{binding.Name}' is recorded as Bound but has no resolved endpoint. " +
                "Re-analyze the domain or remove the bind.");
        var contract = domain.ImportedContracts.FirstOrDefault(c =>
            string.Equals(c.Name, binding.ContractName, StringComparison.Ordinal));
        if (contract is null) return effectsBody;
        // #420: splice the recorded exported identity only; it may differ from the authored name.
        var endpoint = contract.Endpoints.FirstOrDefault(e =>
            string.Equals(e.Name, resolvedEndpoint, StringComparison.Ordinal));
        if (endpoint is null) return effectsBody;

        var body = splice.BodyFor(contract, endpoint);
        if (body is null) {
            if (endpoint.Kind is not ContractEndpointKind.Operation || !DomainAccess.WorkspaceDomainApi(domain))
                return effectsBody;
            var bindResult = names?.Next("bindResult") ?? new Variable("__bindResult");
            var parameter = action.Parameters.FirstOrDefault(p =>
                string.Equals(p.Name, binding.LocalParameterName, StringComparison.Ordinal))
                ?? action.Parameters.FirstOrDefault()
                ?? throw new InvalidOperationException(
                    $"Contract binding '{binding.Name}' targets action '{action.Name}' with no parameter.");
            var operationPrefix = new List<Node> {
                new Assignment(bindResult, new Invoke(
                    new Member(new ThisReference(), OperationBindMethodName(binding.Name)),
                    [new Parameter(parameter.Name, MapDomainTypeRef(parameter.Type, domain, analysis))])),
                new IfStatement(
                    new Poly.AbstractSyntax.Nodes.Not(new Member(bindResult, "IsSuccess")),
                    new Block([new Return(bindResult)])),
            };
            var operationLocals = new List<Node> { bindResult };
            return effectsBody is Block operationBlock
                ? new Block([.. operationPrefix, .. operationBlock.Nodes], [.. operationLocals, .. operationBlock.Variables])
                : effectsBody is null
                    ? new Block(operationPrefix, operationLocals)
                    : new Block([.. operationPrefix, effectsBody], operationLocals);
        }

        foreach (var local in body.Variables.OfType<Variable>()) {
            if (action.Parameters.Any(p => string.Equals(p.Name, local.Name, StringComparison.Ordinal)))
                throw new InvalidOperationException(
                    $"Contract '{contract.Name}' endpoint '{endpoint.Name}' body local '{local.Name}' collides with a parameter on action '{action.Name}'.");
        }

        var locals = new List<Node>(body.Variables);
        var prefix = new List<Node>();
        if (!string.Equals(binding.LocalParameterName, "request", StringComparison.Ordinal)
            && ReferencesParameter(body, "request")) {
            throw new InvalidOperationException(
                $"Contract '{contract.Name}' endpoint '{endpoint.Name}' body reads 'request', but action '{action.Name}' binds '{binding.LocalParameterName}'. A bound action with a contributed body must name its payload parameter 'request'.");
        }

        var adapterResult = names?.Next("adapterResult") ?? new Variable("__adapterResult");
        if (action.Parameters.Any(p => string.Equals(p.Name, adapterResult.Name, StringComparison.Ordinal))
            || locals.OfType<Variable>().Any(v => string.Equals(v.Name, adapterResult.Name, StringComparison.Ordinal)))
            throw new InvalidOperationException(
                $"Contract '{contract.Name}' endpoint '{endpoint.Name}' body collides with splice local '{adapterResult.Name}' on action '{action.Name}'.");

        var final = (Return)body.Nodes[^1];
        prefix.AddRange(body.Nodes.Take(body.Nodes.Count - 1));
        prefix.Add(new Assignment(adapterResult, final.Value!));

        var failureReturn = FailureLowering.Propagate(
            isVoid
                ? new NamedTypeReference("DomainResult")
                : new NamedTypeReference("DomainResult",
                    TypeArguments: [MapDomainTypeRef(action.Result!.Members[0].Type, domain, analysis)]),
            adapterResult,
            $"{entity.Name}.{action.Name}");
        prefix.Add(new IfStatement(
            new Syntactic.Not(new Member(adapterResult, "IsSuccess")),
            new Block([failureReturn])));
        locals.Add(adapterResult);

        return effectsBody is Block block
            ? new Block([.. prefix, .. block.Nodes], [.. locals, .. block.Variables])
            : effectsBody is null
                ? new Block(prefix, locals)
                : new Block([.. prefix, effectsBody], locals);
    }

    private static bool ReferencesParameter(Node node, string name) {
        if (node is Parameter parameter && string.Equals(parameter.Name, name, StringComparison.Ordinal))
            return true;
        foreach (var child in node.Children) {
            if (ReferencesParameter(child, name))
                return true;
        }
        return false;
    }
}