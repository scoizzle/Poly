using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.Interpretation.Analysis;

/// <summary>
/// Walks each <see cref="Lambda"/> and records free <see cref="Variable"/> /
/// <see cref="Parameter"/> bindings in tree-walk order. A <see cref="Variable"/>
/// is a local only when declared by the lambda (<see cref="Block.Variables"/> or
/// a foreach loop variable), not when used as a capture.
/// </summary>
internal static class LambdaCaptureCollector {
    public static void Attach(AnalysisContext context, Node root, VariableAnalysisMetadata meta) {
        Walk(context, root, meta);
    }

    private static void Walk(AnalysisContext context, Node node, VariableAnalysisMetadata meta) {
        if (node is Lambda lambda) {
            var bindings = Collect(lambda, context.GetNodeReplacement, meta);
            context.SetMetadata(lambda, new LambdaCaptureMetadata(bindings));
            foreach (var b in bindings) {
                if (b.Variable is { } v) {
                    if (meta.ParameterReferences.TryGetValue(v, out var bound)) {
                        var declared = context.GetMetadata<ParameterBindingMetadata>(bound)?.Declaration ?? bound;
                        meta.CapturedParameters.Add(declared);
                        context.SetMetadata(declared, new CapturedParameterMetadata());
                    }
                    else if (meta.VariableReferences.TryGetValue(v, out var declaration) && declaration is not null)
                        meta.CapturedVariables.Add(declaration);
                    else
                        meta.CapturedVariables.Add(v);
                }
                if (b.Parameter is { } p) {
                    var declared = context.GetMetadata<ParameterBindingMetadata>(p)?.Declaration ?? p;
                    meta.CapturedParameters.Add(declared);
                    context.SetMetadata(declared, new CapturedParameterMetadata());
                }
            }
            Walk(context, lambda.Body, meta);
            return;
        }
        foreach (var child in node.Children) {
            Walk(context, child, meta);
        }
    }

    internal static IReadOnlyList<LambdaCaptureBinding> Collect(
        Lambda lambda,
        Func<Node, Node?>? replacement = null,
        VariableAnalysisMetadata? meta = null) {
        var declared = new HashSet<Variable>(ReferenceEqualityComparer.Instance);
        CollectDeclaredLocals(lambda.Body, declared, replacement);
        AddScopedDeclarations(lambda.Body, declared, meta);
        var result = new List<LambdaCaptureBinding>();
        var seenVars = new HashSet<Variable>(ReferenceEqualityComparer.Instance);
        var seenParams = new HashSet<Parameter>(ReferenceEqualityComparer.Instance);
        var ownParams = new HashSet<Parameter>(lambda.Parameters, ReferenceEqualityComparer.Instance);
        CollectRecursive(lambda.Body, declared, ownParams, seenVars, seenParams, result, replacement, meta);
        return result;
    }

    internal static void CollectDeclaredLocals(Node node, HashSet<Variable> declared, Func<Node, Node?>? replacement = null) {
        if (node is Lambda || IsTypeNameReplacement(node, replacement))
            return;
        if (node is Block block) {
            foreach (var v in block.Variables) {
                if (v is Variable variable)
                    declared.Add(variable);
            }
        }
        if (node is ForEachLoop fe)
            declared.Add(fe.LoopVariable);
        if (node is ForLoop fl && fl.DeclaredVariables is { } forDeclared) {
            foreach (var variable in forDeclared)
                declared.Add(variable);
        }
        foreach (var child in node.Children) {
            CollectDeclaredLocals(child, declared, replacement);
        }
    }

    /// <summary>Adds declarations the scope pass created without an AST node of their
    /// own (declaration patterns and catch variables) when their scope is in this body.</summary>
    private static void AddScopedDeclarations(Node body, HashSet<Variable> declared, VariableAnalysisMetadata? meta) {
        if (meta is null)
            return;
        foreach (var (declaration, scope) in meta.VariableDeclarationScope) {
            if (scope is Node scopeNode && ContainsNode(body, scopeNode))
                declared.Add(declaration);
        }
    }

    private static bool ContainsNode(Node root, Node target) {
        if (ReferenceEquals(root, target))
            return true;
        foreach (var child in root.Children) {
            if (ContainsNode(child, target))
                return true;
        }
        return false;
    }

    /// <summary>A member chain rewritten to a type reference is a type name, not a value:
    /// its identifier spine is not a capture.</summary>
    private static bool IsTypeNameReplacement(Node node, Func<Node, Node?>? replacement) =>
        replacement?.Invoke(node) is TypeReference or NamedTypeReference;

    private static void CollectRecursive(
        Node node,
        HashSet<Variable> declared,
        HashSet<Parameter> ownParams,
        HashSet<Variable> seenVars,
        HashSet<Parameter> seenParams,
        List<LambdaCaptureBinding> result,
        Func<Node, Node?>? replacement,
        VariableAnalysisMetadata? meta) {
        if (IsTypeNameReplacement(node, replacement))
            return;
        // A `nameof(arg)` argument is a name, not an expression to capture.
        if (node is Invoke { Delegate: TypeReference { TypeName: "nameof" } })
            return;
        if (node is Lambda nested) {
            var nestedOwn = new HashSet<Parameter>(ownParams, ReferenceEqualityComparer.Instance);
            foreach (var np in nested.Parameters)
                nestedOwn.Add(np);
            var nestedDeclared = new HashSet<Variable>(declared, ReferenceEqualityComparer.Instance);
            CollectDeclaredLocals(nested.Body, nestedDeclared, replacement);
            AddScopedDeclarations(nested.Body, nestedDeclared, meta);
            CollectRecursive(nested.Body, nestedDeclared, nestedOwn, seenVars, seenParams, result, replacement, meta);
            return;
        }
        // The reader emits a fresh Variable per identifier, so a body use of a
        // lambda parameter is a Variable whose name matches an own parameter:
        // it is the parameter, not a capture of some outer variable. A body use
        // of a lambda-local variable resolves to its declaration in the body.
        if (node is Variable v && seenVars.Add(v)) {
            if (ownParams.Any(p => p.Name == v.Name))
                return;
            if (meta is not null && meta.ParameterReferences.TryGetValue(v, out var boundParameter)) {
                if (ownParams.Contains(boundParameter) || ownParams.Any(p => p.Name == boundParameter.Name))
                    return;
                result.Add(new LambdaCaptureBinding(v, null));
                return;
            }
            if (meta is not null && meta.VariableReferences.TryGetValue(v, out var declaration)) {
                if (declaration is not null && declared.Contains(declaration))
                    return;
                result.Add(new LambdaCaptureBinding(v, null));
                return;
            }
            if (!declared.Contains(v)) {
                result.Add(new LambdaCaptureBinding(v, null));
                return;
            }
            return;
        }
        if (node is Parameter p && seenParams.Add(p)) {
            if (!ownParams.Contains(p) && ownParams.All(op => op.Name != p.Name))
                result.Add(new LambdaCaptureBinding(null, p));
            return;
        }
        foreach (var child in node.Children) {
            CollectRecursive(child, declared, ownParams, seenVars, seenParams, result, replacement, meta);
        }
    }
}