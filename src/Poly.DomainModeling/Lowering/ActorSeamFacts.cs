using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// Facts about the contributed actor seams (#1504) read from the lowered module, so the simulator
/// and every generated host decide from the same body. A seam reaches a method's callees through
/// <c>ContributedMethods</c> threading: create factories, stage entry/exit bodies and subscription
/// handlers a call can run all carry the seam they read, so a walk over threaded calls sees every
/// body the operation runs.
/// </summary>
public static class ActorSeamFacts {
    /// <summary>
    /// True when calling <paramref name="typeName"/>.<paramref name="methodName"/> can store the
    /// resolved <paramref name="actorEntityName"/> row: the seam is handed to a call that does not
    /// thread it (a navigation stamp helper, a create factory slot) or written to a member. A stored
    /// actor row must then exist, so the caller upserts it first; a body that only reads the actor
    /// (its members, identity comparisons) needs no row write.
    /// </summary>
    public static bool StoresActor(
        IReadOnlyList<TypeDefinitionNode> module, string typeName, string methodName, string actorEntityName) {
        ArgumentNullException.ThrowIfNull(module);
        var seam = ActorRuntimeNames.ActorParameter(actorEntityName);
        var visited = new HashSet<MethodDefinitionNode>(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        foreach (var method in Methods(module, typeName, methodName)) {
            if (StoresIn(module, typeName, method, seam, visited))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The first model-derived 401 <c>Unauthenticated</c> and 403 <c>Forbidden</c> failure codes of
    /// <paramref name="domainName"/> that calling <paramref name="typeName"/>.<paramref name="methodName"/>
    /// can return, following the calls that thread the principal seam into a stage body, a create
    /// factory or a subscription handler.
    /// </summary>
    public static (string? Unauthenticated, string? Forbidden) AuthFailureCodes(
        IReadOnlyList<TypeDefinitionNode> module, string typeName, string methodName, string domainName) {
        ArgumentNullException.ThrowIfNull(module);
        string? unauthenticated = null;
        string? forbidden = null;
        var visited = new HashSet<MethodDefinitionNode>(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        var pending = new Stack<(string Type, MethodDefinitionNode Method)>(
            Methods(module, typeName, methodName).Select(method => (typeName, method)));
        while (pending.Count > 0) {
            var (currentType, method) = pending.Pop();
            if (method.Body is null || !visited.Add(method))
                continue;
            Walk(method.Body, currentType);
        }
        return (unauthenticated, forbidden);

        void Walk(Node? node, string currentType) {
            if (node is null)
                return;
            if (node is Invoke { Delegate: Member { Value: var target, MemberName: var kindName }, Arguments: var arguments }) {
                if (arguments.Length == 4
                    && arguments[3] is Constant { Value: string code }
                    && IsFailureFactoryCall(target, kindName)
                    && code.StartsWith(domainName + ".", StringComparison.Ordinal)) {
                    if (kindName == nameof(FailureKind.Unauthenticated))
                        unauthenticated ??= code;
                    else if (kindName == nameof(FailureKind.Forbidden))
                        forbidden ??= code;
                }
                // A policy evaluator's own refusal is mapped by the calling guard, whose code wins.
                if (arguments.Any(static argument => argument is Parameter { Name: ActorRuntimeNames.PrincipalParameter })
                    && !IsPolicyEvaluator(module, target, currentType, kindName)) {
                    foreach (var callee in Callees(module, target, currentType, kindName)) {
                        if (callee.Method.Parameters?.Any(static parameter =>
                                parameter.Name == ActorRuntimeNames.PrincipalParameter) == true)
                            pending.Push(callee);
                    }
                }
            }
            foreach (var child in node.Children)
                Walk(child, currentType);
        }
    }

    private static bool IsFailureFactoryCall(Node target, string kindName) {
        var typeName = target switch {
            TypeReference reference => reference.TypeName,
            NamedTypeReference named => named.FullName,
            _ => null,
        };
        return typeName is "Poly.Runtime.DomainFailure" or "DomainFailure"
            && Enum.TryParse<FailureKind>(kindName, ignoreCase: false, out _);
    }

    private static bool StoresIn(
        IReadOnlyList<TypeDefinitionNode> module, string currentType, MethodDefinitionNode method, string seam,
        HashSet<MethodDefinitionNode> visited) {
        if (method.Body is null || !visited.Add(method))
            return false;
        // A local that holds the seam (a null-safe read through a related navigation) is the seam.
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        return Stores(method.Body);

        bool IsSeam(Node? node) => node switch {
            NullForgiving wrapped => IsSeam(wrapped.Operand),
            Parameter parameter => string.Equals(parameter.Name, seam, StringComparison.Ordinal),
            Variable variable => aliases.Contains(variable.Name),
            _ => false,
        };

        bool Stores(Node? node) {
            switch (node) {
                case null:
                    return false;
                case Assignment { Destination: Variable local, Value: var value } when IsSeam(value):
                    aliases.Add(local.Name);
                    return false;
                case Assignment { Value: var value } when IsSeam(value):
                    return true;
                case Return { Value: var value } when IsSeam(value):
                    return true;
                case Invoke invoke when invoke.Arguments.Any(IsSeam): {
                    var callees = invoke.Delegate is Member member
                        ? Callees(module, member.Value, currentType, member.MemberName).ToList()
                        : [];
                    // A call outside the module keeps what it is handed.
                    if (callees.Count == 0)
                        return true;
                    foreach (var (calleeType, callee) in callees) {
                        var parameters = callee.Parameters ?? [];
                        for (var index = 0; index < invoke.Arguments.Length; index++) {
                            // The seam fills an ordinary slot (a create factory's navigation input, a stamp helper): stored.
                            if (IsSeam(invoke.Arguments[index])
                                && (index >= parameters.Count || !string.Equals(parameters[index].Name, seam, StringComparison.Ordinal)))
                                return true;
                        }
                        if (StoresIn(module, calleeType, callee, seam, visited))
                            return true;
                    }
                    break;
                }
            }
            foreach (var child in node.Children) {
                if (Stores(child))
                    return true;
            }
            return false;
        }
    }

    private static IEnumerable<MethodDefinitionNode> Methods(
        IReadOnlyList<TypeDefinitionNode> module, string typeName, string methodName) {
        foreach (var type in module) {
            if (!string.Equals(type.Name, typeName, StringComparison.Ordinal))
                continue;
            foreach (var method in type.Methods ?? []) {
                if (string.Equals(method.Name, methodName, StringComparison.Ordinal))
                    yield return method;
            }
        }
    }

    /// <summary>
    /// The module methods a call of <paramref name="methodName"/> on <paramref name="target"/> can run:
    /// the named type's for a static or <c>this</c> call, and every type's same-named method when the
    /// receiver is an instance expression whose type the lowered tree does not name.
    /// </summary>
    private static IEnumerable<(string Type, MethodDefinitionNode Method)> Callees(
        IReadOnlyList<TypeDefinitionNode> module, Node target, string currentType, string methodName) {
        var targetType = target switch {
            ThisReference => currentType,
            TypeReference reference => SimpleName(reference.TypeName),
            NamedTypeReference named => SimpleName(named.FullName),
            _ => null,
        };
        foreach (var type in module) {
            if (targetType is not null && !string.Equals(type.Name, targetType, StringComparison.Ordinal))
                continue;
            foreach (var method in type.Methods ?? []) {
                if (string.Equals(method.Name, methodName, StringComparison.Ordinal))
                    yield return (type.Name, method);
            }
        }
    }

    private static bool IsPolicyEvaluator(
        IReadOnlyList<TypeDefinitionNode> module, Node target, string currentType, string methodName) =>
        methodName.StartsWith(DomainModuleLowering.PolicyResultPrefix, StringComparison.Ordinal)
        || Callees(module, target, currentType, DomainModuleLowering.PolicyResultPrefix + methodName).Any();

    private static string SimpleName(string name) => name[(name.LastIndexOf('.') + 1)..];
}
