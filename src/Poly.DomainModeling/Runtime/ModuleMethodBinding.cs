using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Runtime;

/// <summary>
/// Module method bodies hold name-only <see cref="Parameter"/> nodes. Binding swaps in the
/// method's typed parameters so analysis resolves them as real VM slots after
/// <c>SetArgs(this, …)</c>. Shared by every host that executes a module method.
/// </summary>
internal static class ModuleMethodBinding {

    internal static (Node Tree, IReadOnlyList<Parameter> RootParameters) BindTypedParameters(
        string entityName,
        MethodDefinitionNode method) =>
        TryBindTypedParameters(entityName, method) switch {
            ModuleParametersBound bound => (bound.Tree, bound.RootParameters),
            ModuleParametersUnbound unbound => throw new InvalidOperationException(unbound.Error),
        };

    /// <summary>
    /// The failure-returning form of <see cref="BindTypedParameters"/>: the bound tree and its root parameters, or
    /// the reason a body cannot be bound, instead of throwing it past this entry.
    /// </summary>
    internal static ModuleMethodBindingResult TryBindTypedParameters(
        string entityName,
        MethodDefinitionNode method) {
        var body = method.Body;
        if (body is null)
            return new ModuleParametersUnbound($"Module method '{method.Name}' on '{entityName}' has no body.");
        // C1a: action parameters are real VM slots after SetArgs(this, …).
        // Body Parameter nodes are name-only; swap in the method's typed Parameters
        // so analysis resolves them. Still Parameter nodes — not Member(this, name).
        var parameters = method.Parameters ?? [];
        if (parameters.Count == 0)
            return new ModuleParametersBound(body, parameters);
        var typed = parameters.ToDictionary(p => p.Name, StringComparer.Ordinal);
        string? problem = null;
        Node Fail(Node node) {
            problem ??= $"Cannot bind typed parameters on {node.GetType().Name}.";
            return node;
        }

        Node BindTyped(Node node) {
            if (problem is not null)
                return node;
            Node Recurse(Node n) => BindTyped(n);
            var rebuilt = node switch {
                Block b => new Block(
                    b.Nodes.Select(Recurse),
                    b.Variables.Select(Recurse)),
                IfStatement i => new IfStatement(
                    Recurse(i.Condition),
                    Recurse(i.ThenBranch),
                    i.ElseBranch is null ? null : Recurse(i.ElseBranch)),
                Return r => r.Value is null ? r : new Return(Recurse(r.Value)),
                Assignment a => a with { Destination = Recurse(a.Destination), Value = Recurse(a.Value) },
                Invoke inv => new Invoke(
                    Recurse(inv.Delegate),
                    [.. inv.Arguments.Select(Recurse)]) {
                    TypeArguments = inv.TypeArguments
                },
                Member m => new Member(Recurse(m.Value), m.MemberName),
                Poly.AbstractSyntax.Nodes.Not n => new Poly.AbstractSyntax.Nodes.Not(Recurse(n.Value)),
                Equal e => new Equal(Recurse(e.LeftHandValue), Recurse(e.RightHandValue)),
                NotEqual ne => new NotEqual(Recurse(ne.LeftHandValue), Recurse(ne.RightHandValue)),
                LessThan lt => new LessThan(Recurse(lt.LeftHandValue), Recurse(lt.RightHandValue)),
                LessThanOrEqual le => new LessThanOrEqual(Recurse(le.LeftHandValue), Recurse(le.RightHandValue)),
                GreaterThan gt => new GreaterThan(Recurse(gt.LeftHandValue), Recurse(gt.RightHandValue)),
                GreaterThanOrEqual ge => new GreaterThanOrEqual(Recurse(ge.LeftHandValue), Recurse(ge.RightHandValue)),
                Poly.AbstractSyntax.Nodes.Add add => new Poly.AbstractSyntax.Nodes.Add(Recurse(add.LeftHandValue), Recurse(add.RightHandValue)),
                Poly.AbstractSyntax.Nodes.Subtract sub => new Poly.AbstractSyntax.Nodes.Subtract(Recurse(sub.LeftHandValue), Recurse(sub.RightHandValue)),
                Poly.AbstractSyntax.Nodes.Multiply mul => new Poly.AbstractSyntax.Nodes.Multiply(Recurse(mul.LeftHandValue), Recurse(mul.RightHandValue)),
                Poly.AbstractSyntax.Nodes.Divide div => new Poly.AbstractSyntax.Nodes.Divide(Recurse(div.LeftHandValue), Recurse(div.RightHandValue)),
                Poly.AbstractSyntax.Nodes.Modulo mod => new Poly.AbstractSyntax.Nodes.Modulo(Recurse(mod.LeftHandValue), Recurse(mod.RightHandValue)),
                Poly.AbstractSyntax.Nodes.And and => new Poly.AbstractSyntax.Nodes.And(Recurse(and.LeftHandValue), Recurse(and.RightHandValue)),
                Poly.AbstractSyntax.Nodes.Or or => new Poly.AbstractSyntax.Nodes.Or(Recurse(or.LeftHandValue), Recurse(or.RightHandValue)),
                Coalesce c => new Coalesce(Recurse(c.LeftHandValue), Recurse(c.RightHandValue)),
                TypeCast tc => new TypeCast(
                    Recurse(tc.Operand), Recurse(tc.TargetTypeReference), tc.IsChecked),
                New n => new New(Recurse(n.Type), [.. n.Arguments.Select(Recurse)]),
                ThrowStatement ts => new ThrowStatement(Recurse(ts.Exception)) { IsRethrow = ts.IsRethrow },
                TryCatchFinally t => new TryCatchFinally(
                    Recurse(t.TryBlock),
                    t.CatchClauses?.Select(cc => cc with {
                        ExceptionType = cc.ExceptionType is null ? null : Recurse(cc.ExceptionType),
                        Filter = cc.Filter is null ? null : Recurse(cc.Filter),
                        AlsoCatches = cc.AlsoCatches is null ? null : [.. cc.AlsoCatches.Select(Recurse)],
                        Body = Recurse(cc.Body)
                    }).ToList(),
                    t.FinallyBlock is null ? null : Recurse(t.FinallyBlock)),
                ForEachLoop f => new ForEachLoop(
                    f.LoopVariable, Recurse(f.Collection), Recurse(f.Body), f.Label,
                    f.DeclaredType is null ? null : Recurse(f.DeclaredType)),
                ContinueStatement or BreakStatement => node,
                LabelDeclaration ld => new LabelDeclaration(ld.Name, Recurse(ld.Statement)),
                Conditional cond => new Conditional(
                    Recurse(cond.Condition), Recurse(cond.IfTrue), Recurse(cond.IfFalse)),
                UnaryMinus um => new UnaryMinus(Recurse(um.Operand)),
                NullForgiving nf => new NullForgiving(Recurse(nf.Operand)),
                Parameter p when typed.TryGetValue(p.Name, out var bound) => bound,
                ThisReference or Parameter or Variable or Constant
                    or NamedTypeReference or TypeReference
                    or OptionalTypeReference or CollectionTypeReference or MapTypeReference => node,
                _ => Fail(node),
            };
            // A rebuilt statement keeps where it was read from; a bound parameter is the method's own node.
            return ReferenceEquals(rebuilt, node) || node.Location is null || rebuilt is Parameter
                ? rebuilt
                : rebuilt with { Location = node.Location };
        }
        var bound = BindTyped(body);
        if (problem is not null)
            return new ModuleParametersUnbound(problem);
        return new ModuleParametersBound(bound, parameters);
    }
}

/// <summary>The result of <see cref="ModuleMethodBinding.TryBindTypedParameters"/>: the bound body, or the
/// reason it could not bind.</summary>
internal union ModuleMethodBindingResult(ModuleParametersBound, ModuleParametersUnbound);

/// <summary>The body with the method's typed parameters swapped in, plus the root parameters analysis declares.</summary>
internal sealed record ModuleParametersBound(Node Tree, IReadOnlyList<Parameter> RootParameters);

/// <summary>The bind refusal; <paramref name="Error"/> is the message the throwing form carries.</summary>
internal sealed record ModuleParametersUnbound(string Error);