using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Lowering;

// Direct cross-domain member reads (field and policy) through the threaded access port.
public sealed partial class DomainExpressionLoweringPass {
    private LoweredExpression LowerCrossDomainMemberRead(CrossDomainMemberReadMetadata read) {
        var target = read.Target;
        var surface = target.Surface
            ?? throw new InvalidOperationException(
                $"Cross-domain read on entity '{target.Entity}' has no exported entity surface.");
        var port = CrossDomainPortParameter(target);
        var keyArguments = CrossDomainKeyArguments(target);
        string methodName;
        string memberName;
        if (read.Field is { } field) {
            methodName = CrossDomainPorts.FieldMethodName(field.Name);
            memberName = field.Name;
        }
        else if (read.PolicyName is { } policy) {
            methodName = CrossDomainPorts.PolicyMethodName(policy);
            memberName = policy;
        }
        else {
            throw new InvalidOperationException(
                $"Cross-domain read on entity '{target.Entity}' names neither a field nor a policy.");
        }

        var result = _names.Next("crossResult");
        var statements = new List<Node> {
            new Assignment(result, new Invoke(new Member(port, methodName), [.. keyArguments])),
        };
        var failed = new Poly.AbstractSyntax.Nodes.Not(new Member(result, "IsSuccess"));
        if (_context.ActionResultType is { } resultType) {
            var callerPath = _context.ActionName is { } actionName
                ? $"{_context.ActionEntityName ?? _context.SourceEntityName}.{actionName}"
                : null;
            var failure = _context.ActiveGuard is not null && ElementPath is { } guardPath
                ? FailureLowering.PropagateWithPath(resultType, result, guardPath)
                : FailureLowering.Propagate(resultType, result, callerPath);
            statements.Add(new IfStatement(failed, new Block([failure])));
        }
        else if (_context.BoolPredicateFailsClosed) {
            statements.Add(new IfStatement(failed, new Block([new Return(new Constant(false))])));
        }
        else {
            throw new InvalidOperationException(
                $"Cross-domain read '{target.Entity}.{memberName}' requires a result-returning or bool-predicate lowering context.");
        }
        return new LoweredExpression(statements, [result], new Member(result, "Value"));
    }

    private Parameter CrossDomainPortParameter(CrossDomainAccessTarget target) {
        var surface = target.Surface
            ?? throw new InvalidOperationException(
                $"Cross-domain access on entity '{target.Entity}' has no exported entity surface.");
        var reserved = new HashSet<string>(StringComparer.Ordinal) { "db" };
        if (_context.ActionParameterNames is not null)
            reserved.UnionWith(_context.ActionParameterNames);
        var name = CrossDomainPorts.ParameterName(target.Contract, surface, reserved);
        return new Parameter(name, new NamedTypeReference(CrossDomainPorts.InterfaceName(target.Contract, surface)));
    }

    private IReadOnlyList<Node> CrossDomainKeyArguments(CrossDomainAccessTarget target) {
        if (target.SourceKind == CrossDomainAccessSourceKind.Relationship) {
            if (target.DerivedKeyPropertyName is not { Length: > 0 } derived)
                throw new InvalidOperationException(
                    $"Cross-domain relationship target '{target.Entity}' has no single derived key property.");
            return [new Member(_currentSubject, derived)];
        }
        if (target.SourceKind == CrossDomainAccessSourceKind.RefParameter) {
            var name = target.RefParameterName
                ?? throw new InvalidOperationException(
                    $"Cross-domain reference target '{target.Entity}' has no parameter name.");
            var parameter = ParameterSubject(name);
            return [.. target.KeyFields.Select(field => (Node)new Member(parameter, field.Name))];
        }
        throw new InvalidOperationException(
            $"Cross-domain access source kind '{target.SourceKind}' is not supported.");
    }
}
