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
            if (StoresIn(module, method, seam, visited))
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
        var pending = new Stack<MethodDefinitionNode>(Methods(module, typeName, methodName));
        while (pending.Count > 0) {
            var method = pending.Pop();
            if (method.Body is null || !visited.Add(method))
                continue;
            Walk(method.Body);
        }
        return (unauthenticated, forbidden);

        void Walk(Node? node) {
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
                if (arguments.Any(static argument => argument is Parameter { Name: ActorRuntimeNames.PrincipalParameter })) {
                    foreach (var callee in ThreadingCallees(module, kindName, ActorRuntimeNames.PrincipalParameter))
                        pending.Push(callee);
                }
            }
            foreach (var child in node.Children)
                Walk(child);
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
        IReadOnlyList<TypeDefinitionNode> module, MethodDefinitionNode method, string seam,
        HashSet<MethodDefinitionNode> visited) {
        if (method.Body is null || !visited.Add(method))
            return false;
        // A local that holds the seam (a null-safe read through a related navigation) is the seam.
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        return Stores(method.Body);

        bool IsSeam(Node? node) => node switch {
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
                    var name = invoke.Delegate is Member member ? member.MemberName : null;
                    var callees = name is null ? [] : ThreadingCallees(module, name, seam).ToList();
                    if (callees.Count == 0)
                        return true;
                    foreach (var callee in callees) {
                        if (StoresIn(module, callee, seam, visited))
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

    /// <summary>Module methods named <paramref name="methodName"/> that take the seam: the calls it is threaded through.</summary>
    private static IEnumerable<MethodDefinitionNode> ThreadingCallees(
        IReadOnlyList<TypeDefinitionNode> module, string methodName, string seam) {
        foreach (var type in module) {
            foreach (var method in type.Methods ?? []) {
                if (string.Equals(method.Name, methodName, StringComparison.Ordinal)
                    && method.Parameters?.Any(parameter => string.Equals(parameter.Name, seam, StringComparison.Ordinal)) == true)
                    yield return method;
            }
        }
    }
}
