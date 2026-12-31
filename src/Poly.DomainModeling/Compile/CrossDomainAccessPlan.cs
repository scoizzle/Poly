using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Lowering;
using Poly.Interpretation.Analysis.Semantics;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

namespace Poly.DomainModeling.Compile;

/// <summary>
/// Print-only async plan for direct cross-domain access. The VM module stays synchronous; the
/// printed C# host awaits the access interface's async methods, propagates async through module
/// method calls, and exposes the transitive cross-domain mutation fact the generated handlers use
/// to share the caller's transaction.
/// </summary>
public sealed class CrossDomainAccessPlan {
    /// <summary>One direct-call access interface member referenced by a lowered module.</summary>
    public sealed record AccessMemberReference(string InterfaceName, string InterfaceMethodName);

    private sealed record PortBinding(string AsyncName, bool Mutates, bool Cached, IReadOnlyList<bool> NullableKeyArguments);
    private sealed record MethodKey(string TypeName, string MethodName);
    private sealed record ModuleTarget(string TypeName, string MethodName);

    private readonly Dictionary<string, Dictionary<string, PortBinding>> _portMethods;
    private readonly Dictionary<string, HashSet<string>> _methodNamesByType;
    private readonly AnalysisResult _moduleAnalysis;
    private readonly HashSet<MethodKey> _asyncMethods;
    private readonly HashSet<MethodKey> _mutatingMethods;
    private readonly Dictionary<MethodKey, HashSet<string>> _mutatingAccessByMethod;
    private readonly IReadOnlySet<string> _asyncSubscriptionInterfaces;
    private readonly HashSet<AccessMemberReference> _referencedMembers;
    private readonly HashSet<MethodKey> _cacheReadingMethods;

    private CrossDomainAccessPlan(
        Dictionary<string, Dictionary<string, PortBinding>> portMethods,
        Dictionary<string, HashSet<string>> methodNamesByType,
        IReadOnlyList<TypeDefinitionNode> moduleTypes,
        AnalysisResult moduleAnalysis,
        HashSet<MethodKey> asyncMethods,
        HashSet<MethodKey> mutatingMethods,
        Dictionary<MethodKey, HashSet<string>> mutatingAccessByMethod,
        IReadOnlySet<string> asyncSubscriptionInterfaces,
        HashSet<AccessMemberReference> referencedMembers,
        HashSet<MethodKey> cacheReadingMethods) {
        _portMethods = portMethods;
        _methodNamesByType = methodNamesByType;
        _moduleTypes = moduleTypes;
        _moduleAnalysis = moduleAnalysis;
        _asyncMethods = asyncMethods;
        _mutatingMethods = mutatingMethods;
        _mutatingAccessByMethod = mutatingAccessByMethod;
        _asyncSubscriptionInterfaces = asyncSubscriptionInterfaces;
        _referencedMembers = referencedMembers;
        _cacheReadingMethods = cacheReadingMethods;
    }

    /// <summary>
    /// Builds the plan from the lowered module and its already-computed VM analysis. Every call and
    /// receiver type comes from that analysis metadata; the plan never re-infers module types.
    /// </summary>
    public static CrossDomainAccessPlan Create(
        Domain domain,
        IReadOnlyList<TypeDefinitionNode> moduleTypes,
        IReadOnlySet<string> asyncSubscriptionInterfaces,
        AnalysisResult moduleAnalysis) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(moduleTypes);
        ArgumentNullException.ThrowIfNull(asyncSubscriptionInterfaces);
        ArgumentNullException.ThrowIfNull(moduleAnalysis);

        var portMethods = new Dictionary<string, Dictionary<string, PortBinding>>(StringComparer.Ordinal);
        foreach (var contract in domain.ImportedContracts) {
            foreach (var surface in contract.EntitySurfaces) {
                var key = contract.EntityKeys.FirstOrDefault(candidate =>
                    string.Equals(candidate.Entity, surface.Entity, StringComparison.Ordinal));
                if (key is null)
                    continue;
                var interfaceName = CrossDomainPorts.InterfaceName(contract, surface);
                if (portMethods.ContainsKey(interfaceName))
                    continue;
                var methods = new Dictionary<string, PortBinding>(StringComparer.Ordinal);
                var nullableKeyArguments = key.KeyFields
                    .Select(field => ContractValueShape.IsBuiltInClrType(field.TypeName)
                        && ContractValueShape.ClrTypeName(field.TypeName) is "string" or "byte[]")
                    .ToList();
                foreach (var action in surface.Actions) {
                    methods[CrossDomainPorts.ActionMethodName(action.Name)] =
                        new PortBinding(CrossDomainPorts.ActionAsyncMethodName(action.Name), !action.IsReadOnly, Cached: false, nullableKeyArguments);
                }
                foreach (var field in surface.Fields) {
                    methods[CrossDomainPorts.FieldMethodName(field.Name)] =
                        new PortBinding(CrossDomainPorts.FieldAsyncMethodName(field.Name), Mutates: false, Cached: true, nullableKeyArguments);
                }
                foreach (var policy in surface.Policies) {
                    methods[CrossDomainPorts.PolicyMethodName(policy)] =
                        new PortBinding(CrossDomainPorts.PolicyAsyncMethodName(policy), Mutates: false, Cached: true, nullableKeyArguments);
                }
                portMethods[interfaceName] = methods;
            }
        }

        var methodNamesByType = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var type in moduleTypes) {
            if (!methodNamesByType.TryGetValue(type.Name, out var names))
                methodNamesByType[type.Name] = names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var method in type.Methods ?? [])
                names.Add(method.Name);
        }

        var resolveMemberType = (Node? node) =>
            node is null ? null : moduleAnalysis.GetResolvedType(node)?.Name;
        PortBinding? ClassifyPort(Member member, out string? interfaceName) {
            interfaceName = resolveMemberType(member.Value);
            if (interfaceName is not null
                && portMethods.TryGetValue(interfaceName, out var interfaceMethods)
                && interfaceMethods.TryGetValue(member.MemberName, out var binding))
                return binding;
            return null;
        }
        string? ModuleReceiverType(Member member) {
            var receiver = resolveMemberType(member.Value);
            return receiver is not null
                && methodNamesByType.TryGetValue(receiver, out var methods)
                && methods.Contains(member.MemberName)
                    ? receiver
                    : null;
        }

        bool IsHookInterface(string name) =>
            asyncSubscriptionInterfaces.Contains(name)
            || (moduleTypes.FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.Ordinal)) is { } hookType
                && (hookType.Methods ?? []).Any(method =>
                    string.Equals(method.Name, SubscriptionHookFacts.HandlerMethodName, StringComparison.Ordinal)));

        var edges = new Dictionary<MethodKey, HashSet<MethodKey>>();
        var directAsync = new HashSet<MethodKey>();
        var directMutation = new HashSet<MethodKey>();
        var directMutatingAccess = new Dictionary<MethodKey, HashSet<string>>();
        var directCacheRead = new HashSet<MethodKey>();
        var referencedMembers = new HashSet<AccessMemberReference>();
        foreach (var type in moduleTypes) {
            foreach (var method in type.Methods ?? []) {
                if (method.Body is null)
                    continue;
                var key = new MethodKey(type.Name, method.Name);
                var methodEdges = new HashSet<MethodKey>();
                var portHit = false;
                var mutationHit = false;
                HashSet<string>? mutatingInterfaces = null;
                var cacheReadHit = false;
                var pending = new Stack<Node>();
                pending.Push(method.Body);
                while (pending.Count > 0) {
                    var node = pending.Pop();
                    if (node is Invoke invoke && invoke.Delegate is Member member) {
                        if (invoke.Delegate is Member { MemberName: SubscriptionHookFacts.HandlerMethodName, Value: Parameter eventPort }
                            && (resolveMemberType(eventPort) ?? ModuleTypeName(eventPort.TypeReference)) is { } eventInterface
                            && IsHookInterface(eventInterface)) {
                            portHit = true;
                        }
                        if (ClassifyPort(member, out var portInterface) is { } port) {
                            portHit = true;
                            if (port.Mutates) {
                                mutationHit = true;
                                mutatingInterfaces ??= new HashSet<string>(StringComparer.Ordinal);
                                mutatingInterfaces.Add(portInterface!);
                            }
                            if (port.Cached)
                                cacheReadHit = true;
                            referencedMembers.Add(new AccessMemberReference(portInterface!, member.MemberName));
                        }
                        else if (ModuleReceiverType(member) is { } targetType) {
                            methodEdges.Add(new MethodKey(targetType, member.MemberName));
                        }
                    }
                    foreach (var child in node.Children) {
                        if (child is not null)
                            pending.Push(child);
                    }
                }
                edges[key] = methodEdges;
                if (portHit)
                    directAsync.Add(key);
                if (mutationHit) {
                    directMutation.Add(key);
                    directMutatingAccess[key] = mutatingInterfaces!;
                }
                if (cacheReadHit)
                    directCacheRead.Add(key);
            }
        }

        var asyncMethods = Fixpoint(directAsync, edges);
        var mutatingMethods = Fixpoint(directMutation, edges);
        var mutatingAccessByMethod = FixpointInterfaces(directMutatingAccess, edges);
        var cacheReadingMethods = Fixpoint(directCacheRead, edges);
        return new CrossDomainAccessPlan(
            portMethods, methodNamesByType, moduleTypes, moduleAnalysis, asyncMethods, mutatingMethods,
            mutatingAccessByMethod, asyncSubscriptionInterfaces, referencedMembers, cacheReadingMethods);
    }

    private static Dictionary<MethodKey, HashSet<string>> FixpointInterfaces(
        Dictionary<MethodKey, HashSet<string>> seed, Dictionary<MethodKey, HashSet<MethodKey>> edges) {
        var result = new Dictionary<MethodKey, HashSet<string>>();
        foreach (var (method, interfaces) in seed)
            result[method] = new HashSet<string>(interfaces, StringComparer.Ordinal);
        var changed = true;
        while (changed) {
            changed = false;
            foreach (var (method, targets) in edges) {
                foreach (var target in targets) {
                    if (!result.TryGetValue(target, out var targetInterfaces))
                        continue;
                    if (!result.TryGetValue(method, out var current)) {
                        current = new HashSet<string>(StringComparer.Ordinal);
                        result[method] = current;
                    }
                    foreach (var interfaceName in targetInterfaces) {
                        if (current.Add(interfaceName))
                            changed = true;
                    }
                }
            }
        }
        return result;
    }

    private static HashSet<MethodKey> Fixpoint(HashSet<MethodKey> seed, Dictionary<MethodKey, HashSet<MethodKey>> edges) {
        var result = new HashSet<MethodKey>(seed);
        var changed = true;
        while (changed) {
            changed = false;
            foreach (var (method, targets) in edges) {
                if (result.Contains(method))
                    continue;
                if (targets.Any(result.Contains)) {
                    result.Add(method);
                    changed = true;
                }
            }
        }
        return result;
    }

    /// <summary>True when the named interface is one of this domain's direct-call access ports.</summary>
    public bool IsAccessInterface(string interfaceName) =>
        _portMethods.ContainsKey(interfaceName);

    /// <summary>True when the named module method on <paramref name="typeName"/> becomes async in printed C#.</summary>
    public bool IsAsync(string typeName, string methodName) =>
        _asyncMethods.Contains(new MethodKey(typeName, methodName));

    /// <summary>Every access interface member actually invoked by this domain's lowered module.</summary>
    public IReadOnlySet<AccessMemberReference> ReferencedMembers => _referencedMembers;

    /// <summary>True when any lowered module method invokes a cross-domain access port.</summary>
    public bool HasCrossDomainCalls => _referencedMembers.Count > 0;

    /// <summary>True when any lowered module method reaches a cached cross-domain field or policy read.</summary>
    public bool HasCacheableReads => _cacheReadingMethods.Count > 0;

    /// <summary>
    /// True when the named module method can reach a direct-call cross-domain field or policy read
    /// (one backed by the per-action read cache), directly or through local module calls.
    /// </summary>
    public bool MethodReadsCached(string typeName, string methodName) =>
        _cacheReadingMethods.Contains(new MethodKey(typeName, methodName));

    /// <summary>
    /// True when the named action method can reach a non-read-only cross-domain invoke, directly or
    /// through local module calls.
    /// </summary>
    public bool ActionMayMutateAcrossDomain(string entityName, string actionName) =>
        _mutatingMethods.Contains(new MethodKey(entityName, actionName));

    /// <summary>
    /// The direct-call access interfaces whose mutating actions the named module method can reach,
    /// directly or through local module calls.
    /// </summary>
    public IReadOnlyList<string> MutatingAccessInterfaces(string typeName, string methodName) =>
        _mutatingAccessByMethod.TryGetValue(new MethodKey(typeName, methodName), out var interfaces)
            ? [.. interfaces.OrderBy(name => name, StringComparer.Ordinal)]
            : [];

    /// <summary>The direct-call access interfaces required as parameters by the named module method.</summary>
    public IReadOnlyList<string> RequiredAccessInterfaces(string typeName, string methodName) {
        if (!_methodNamesByType.ContainsKey(typeName))
            return [];
        var result = new SortedSet<string>(StringComparer.Ordinal);
        var moduleType = _moduleAnalysis;
        // The declaration walk is over parameter lists only; no body type inference is done here.
        foreach (var type in _moduleTypesFor(typeName)) {
            foreach (var candidate in type.Methods ?? []) {
                if (!string.Equals(candidate.Name, methodName, StringComparison.Ordinal))
                    continue;
                foreach (var parameter in candidate.Parameters ?? []) {
                    var resolved = moduleType.GetResolvedType(parameter)?.Name
                        ?? ModuleTypeName(parameter.TypeReference);
                    if (resolved is not null && _portMethods.ContainsKey(resolved))
                        result.Add(resolved);
                }
            }
        }
        return [.. result];
    }

    private IEnumerable<TypeDefinitionNode> _moduleTypesFor(string typeName) {
        // Parameters are resolved through analysis; the lookup only avoids depending on a caller map.
        foreach (var type in _moduleTypes) {
            if (string.Equals(type.Name, typeName, StringComparison.Ordinal))
                yield return type;
        }
    }

    private readonly IReadOnlyList<TypeDefinitionNode> _moduleTypes;

    /// <summary>The Async-suffixed name of a generated async module method.</summary>
    public static string AsyncName(string methodName) => CrossDomainPorts.AsyncName(methodName);

    /// <summary>Returns the transformed copy of <paramref name="type"/>; the input is unchanged.</summary>
    public TypeDefinitionNode TransformType(TypeDefinitionNode type) {
        ArgumentNullException.ThrowIfNull(type);
        if (type.Form == TypeDeclarationForm.Interface
            && _portMethods.TryGetValue(type.Name, out var interfacePorts)) {
            if (type.Methods is not { Count: > 0 } interfaceMethods)
                return type;
            var rewrittenInterface = new List<MethodDefinitionNode>(interfaceMethods.Count);
            var changed = false;
            foreach (var method in interfaceMethods) {
                if (!interfacePorts.TryGetValue(method.Name, out var binding)) {
                    rewrittenInterface.Add(method);
                    continue;
                }
                changed = true;
                rewrittenInterface.Add(method with {
                    Name = binding.AsyncName,
                    ReturnType = WrapTask(method.ReturnType),
                    Parameters = AddCtParameter(method.Parameters),
                });
            }
            return changed ? type with { Methods = rewrittenInterface } : type;
        }
        if (type.Form == TypeDeclarationForm.Interface
            && (type.Methods ?? []).Any(method =>
                string.Equals(method.Name, SubscriptionHookFacts.HandlerMethodName, StringComparison.Ordinal)
                || string.Equals(method.Name, "Handle", StringComparison.Ordinal))) {
            var rewrittenHandlers = new List<MethodDefinitionNode>(type.Methods!.Count);
            var changed = false;
            foreach (var method in type.Methods!) {
                if (!string.Equals(method.Name, SubscriptionHookFacts.HandlerMethodName, StringComparison.Ordinal)
                    && !string.Equals(method.Name, "Handle", StringComparison.Ordinal)) {
                    rewrittenHandlers.Add(method);
                    continue;
                }
                var methodParameters = new List<Parameter>(method.Parameters ?? []);
                if (!methodParameters.Any(parameter => string.Equals(parameter.Name, "ct", StringComparison.Ordinal)))
                    methodParameters.Add(new Parameter("ct", new NamedTypeReference("CancellationToken"), new Default()));
                rewrittenHandlers.Add(method with {
                    Name = SubscriptionHookFacts.HandlerMethodName,
                    ReturnType = WrapTask(method.ReturnType),
                    Parameters = methodParameters,
                });
                changed = true;
            }
            if (changed)
                return type with { Methods = rewrittenHandlers };
        }
        if (type.Methods is not { Count: > 0 } methods)
            return type;
        var rewritten = new List<MethodDefinitionNode>(methods.Count);
        var typeChanged = false;
        foreach (var method in methods) {
            var key = new MethodKey(type.Name, method.Name);
            var isAsync = _asyncMethods.Contains(key);
            IReadOnlyList<Parameter>? parameters = method.Parameters;
            string cancellationTokenName = "ct";
            if (isAsync) {
                var list = new List<Parameter>(method.Parameters ?? []);
                var usedNames = list.Select(parameter => parameter.Name).ToHashSet(StringComparer.Ordinal);
                for (var suffix = 2; usedNames.Contains(cancellationTokenName); suffix++)
                    cancellationTokenName = "ct" + suffix;
                list.Add(new Parameter(cancellationTokenName, new NamedTypeReference("CancellationToken"), new Default()));
                parameters = list;
            }
            if (method.Body is null) {
                if (isAsync) {
                    rewritten.Add(method with {
                        Name = AsyncName(method.Name),
                        ReturnType = WrapTask(method.ReturnType),
                        Parameters = parameters,
                        IsAsync = true,
                    });
                    typeChanged = true;
                }
                else {
                    rewritten.Add(method);
                }
                continue;
            }
            var body = Rewrite(method.Body, cancellationTokenName);
            var collapsedBody = body;
            var forwarding = isAsync && TryCollapseForwardingBody(body, out collapsedBody);
            if (forwarding)
                body = collapsedBody;
            if (!isAsync && ReferenceEquals(body, method.Body)) {
                rewritten.Add(method);
                continue;
            }
            typeChanged = true;
            rewritten.Add(method with {
                Name = isAsync ? AsyncName(method.Name) : method.Name,
                Body = body,
                Parameters = parameters,
                IsAsync = forwarding ? false : isAsync || method.IsAsync,
                ReturnType = isAsync ? WrapTask(method.ReturnType) : method.ReturnType,
            });
        }
        return typeChanged ? type with { Methods = rewritten } : type;
    }

    private static bool TryCollapseForwardingBody(Node body, out Node collapsed) {
        collapsed = body;
        if (body is Block block) {
            if (block.Nodes.Count == 0 || block.Nodes[^1] is not Return { Value: { } lastValue }
                || !TryUnwrapAwaitedTask(lastValue, out var taskCall)
                || block.Nodes.Take(block.Nodes.Count - 1).Any(ContainsAwait))
                return false;
            var nodes = new List<Node>(block.Nodes);
            nodes[^1] = new Return(taskCall);
            collapsed = new Block(nodes, block.Variables);
            return true;
        }
        if (body is Return { Value: { } value } && TryUnwrapAwaitedTask(value, out var directCall)) {
            collapsed = new Return(directCall);
            return true;
        }
        return false;
    }

    private static bool TryUnwrapAwaitedTask(Node node, out Node taskCall) {
        if (node is Await { Operand: var awaited }) {
            if (awaited is Invoke { Delegate: Member { MemberName: "ConfigureAwait", Value: var target } }
                && target is Invoke)
                taskCall = target;
            else
                taskCall = awaited;
            return taskCall is Invoke;
        }
        taskCall = node;
        return false;
    }

    private static bool ContainsAwait(Node node) {
        if (node is Await || node is Lambda)
            return false;
        foreach (var child in node.Children) {
            if (child is not null && (child is Await || ContainsAwait(child)))
                return true;
        }
        return false;
    }

    private static List<Parameter> AddCtParameter(IReadOnlyList<Parameter>? existing) {
        var parameters = new List<Parameter>(existing ?? []);
        if (parameters.Any(parameter => string.Equals(parameter.Name, "ct", StringComparison.Ordinal)))
            return parameters;
        parameters.Add(new Parameter("ct", new NamedTypeReference("CancellationToken"), new Default()));
        return parameters;
    }

    private static Node WrapTask(Node returnType) {
        if (returnType is NamedTypeReference named
            && (named.FullName is "Task" or "System.Threading.Tasks.Task"
                || named.FullName.EndsWith(".Task", StringComparison.Ordinal)))
            return returnType;
        return new NamedTypeReference("Task", TypeArguments: [returnType]);
    }

    private static string? ModuleTypeName(Node? type) => type switch {
        OptionalTypeReference optional => ModuleTypeName(optional.InnerType),
        NamedTypeReference named => named.TypeName,
        TypeReference reference => reference.TypeName,
        _ => null,
    };

    private Node Rewrite(Node node, string ctName) {
        switch (node) {
            case Invoke invoke:
                return RewriteInvoke(invoke, ctName);
            case Block block: {
                var nodes = MapList(block.Nodes, child => Rewrite(child, ctName));
                return ReferenceEquals(nodes, block.Nodes) ? block : new Block(nodes, block.Variables);
            }
            case IfStatement ifStatement:
                return RewriteIf(ifStatement, ctName);
            case Return ret: {
                if (ret.Value is null)
                    return ret;
                var value = Rewrite(ret.Value, ctName);
                return ReferenceEquals(value, ret.Value) ? ret : new Return(value);
            }
            case Assignment assignment: {
                var destination = Rewrite(assignment.Destination, ctName);
                var value = Rewrite(assignment.Value, ctName);
                if (ReferenceEquals(destination, assignment.Destination) && ReferenceEquals(value, assignment.Value))
                    return assignment;
                return assignment with { Destination = destination, Value = value };
            }
            case Member member: {
                var value = Rewrite(member.Value, ctName);
                return ReferenceEquals(value, member.Value) ? member : new Member(value, member.MemberName);
            }
            case Await awaitNode: {
                var operand = Rewrite(awaitNode.Operand, ctName);
                return ReferenceEquals(operand, awaitNode.Operand) ? awaitNode : new Await(operand);
            }
            case NullForgiving forgiving: {
                var operand = Rewrite(forgiving.Operand, ctName);
                return ReferenceEquals(operand, forgiving.Operand) ? forgiving : new NullForgiving(operand);
            }
            case ForEachLoop loop: {
                var collection = Rewrite(loop.Collection, ctName);
                var body = Rewrite(loop.Body, ctName);
                var declaredType = loop.DeclaredType is null ? null : Rewrite(loop.DeclaredType, ctName);
                if (ReferenceEquals(collection, loop.Collection) && ReferenceEquals(body, loop.Body)
                    && ReferenceEquals(declaredType, loop.DeclaredType))
                    return loop;
                return new ForEachLoop(loop.LoopVariable, collection, body, loop.Label, declaredType);
            }
            case WhileLoop loop: {
                var condition = Rewrite(loop.Condition, ctName);
                var body = Rewrite(loop.Body, ctName);
                if (ReferenceEquals(condition, loop.Condition) && ReferenceEquals(body, loop.Body))
                    return loop;
                return new WhileLoop(condition, body, loop.Label);
            }
            case DoWhileLoop loop: {
                var body = Rewrite(loop.Body, ctName);
                var condition = Rewrite(loop.Condition, ctName);
                if (ReferenceEquals(body, loop.Body) && ReferenceEquals(condition, loop.Condition))
                    return loop;
                return new DoWhileLoop(body, condition, loop.Label);
            }
            case ForLoop loop: {
                var initializer = loop.Initializer is null ? null : Rewrite(loop.Initializer, ctName);
                var condition = loop.Condition is null ? null : Rewrite(loop.Condition, ctName);
                var increment = loop.Increment is null ? null : Rewrite(loop.Increment, ctName);
                var body = Rewrite(loop.Body, ctName);
                if (ReferenceEquals(initializer, loop.Initializer)
                    && ReferenceEquals(condition, loop.Condition)
                    && ReferenceEquals(increment, loop.Increment)
                    && ReferenceEquals(body, loop.Body))
                    return loop;
                return new ForLoop(initializer, condition, increment, body, loop.Label, loop.DeclaredVariables);
            }
            case UsingStatement usingStatement: {
                var resource = Rewrite(usingStatement.Resource, ctName);
                var body = Rewrite(usingStatement.Body, ctName);
                if (ReferenceEquals(resource, usingStatement.Resource) && ReferenceEquals(body, usingStatement.Body))
                    return usingStatement;
                return new UsingStatement(resource, body);
            }
            case TryCatchFinally tryCatch:
                return RewriteTry(tryCatch, ctName);
            case SwitchStatement switchStatement:
                return RewriteSwitch(switchStatement, ctName);
            case Conditional conditional: {
                var condition = Rewrite(conditional.Condition, ctName);
                var ifTrue = Rewrite(conditional.IfTrue, ctName);
                var ifFalse = Rewrite(conditional.IfFalse, ctName);
                if (ReferenceEquals(condition, conditional.Condition)
                    && ReferenceEquals(ifTrue, conditional.IfTrue)
                    && ReferenceEquals(ifFalse, conditional.IfFalse))
                    return conditional;
                return new Conditional(condition, ifTrue, ifFalse);
            }
            case SwitchExpression switchExpression:
                return RewriteSwitchExpression(switchExpression, ctName);
            case Lambda lambda: {
                var body = Rewrite(lambda.Body, ctName);
                return ReferenceEquals(body, lambda.Body) ? lambda : lambda with { Body = body };
            }
            case TypeCast cast: {
                var operand = Rewrite(cast.Operand, ctName);
                var target = Rewrite(cast.TargetTypeReference, ctName);
                if (ReferenceEquals(operand, cast.Operand) && ReferenceEquals(target, cast.TargetTypeReference))
                    return cast;
                return new TypeCast(operand, target, cast.IsChecked);
            }
            case New n: {
                var type = Rewrite(n.Type, ctName);
                var arguments = MapList(n.Arguments, argument => Rewrite(argument, ctName));
                if (ReferenceEquals(type, n.Type) && ReferenceEquals(arguments, n.Arguments))
                    return n;
                return new New(type, [.. arguments]);
            }
            case NewArray array: {
                var elementType = Rewrite(array.ElementType, ctName);
                var length = Rewrite(array.Length, ctName);
                if (ReferenceEquals(elementType, array.ElementType) && ReferenceEquals(length, array.Length))
                    return array;
                return new NewArray(elementType, length);
            }
            case TargetTypedNew n: {
                var arguments = MapList(n.Arguments, argument => Rewrite(argument, ctName));
                return ReferenceEquals(arguments, n.Arguments) ? n : new TargetTypedNew([.. arguments]);
            }
            case CollectionExpression expression: {
                var changed = false;
                var elements = new CollectionElement[expression.Elements.Count];
                for (var i = 0; i < elements.Length; i++) {
                    var element = expression.Elements[i];
                    var value = Rewrite(element.Value, ctName);
                    if (!ReferenceEquals(value, element.Value))
                        changed = true;
                    elements[i] = ReferenceEquals(value, element.Value) ? element : element with { Value = value };
                }
                return changed ? new CollectionExpression(elements) : expression;
            }
            case WithExpression withExpression: {
                var target = Rewrite(withExpression.Target, ctName);
                var changed = !ReferenceEquals(target, withExpression.Target);
                var assignments = new WithMemberAssignment[withExpression.Assignments.Count];
                for (var i = 0; i < assignments.Length; i++) {
                    var assignment = withExpression.Assignments[i];
                    var value = Rewrite(assignment.Value, ctName);
                    if (!ReferenceEquals(value, assignment.Value))
                        changed = true;
                    assignments[i] = new WithMemberAssignment(assignment.Name, value);
                }
                return changed ? new WithExpression(target, assignments) : withExpression;
            }
            case InterpolatedString interpolated: {
                var holes = new Poly.AbstractSyntax.Nodes.Expression[interpolated.Holes.Count];
                var changed = false;
                for (var i = 0; i < holes.Length; i++) {
                    holes[i] = (Poly.AbstractSyntax.Nodes.Expression)Rewrite(interpolated.Holes[i], ctName);
                    changed |= !ReferenceEquals(holes[i], interpolated.Holes[i]);
                }
                return changed ? new InterpolatedString(interpolated.Literals, holes) : interpolated;
            }
            case IndexAccess index: {
                var value = Rewrite(index.Value, ctName);
                var arguments = MapList(index.Arguments, argument => Rewrite(argument, ctName));
                if (ReferenceEquals(value, index.Value) && ReferenceEquals(arguments, index.Arguments))
                    return index;
                return new IndexAccess(value, [.. arguments]);
            }
            case IsPattern isPattern: {
                var operand = Rewrite(isPattern.Operand, ctName);
                var pattern = (Pattern)RewritePattern(isPattern.Pattern, ctName);
                if (ReferenceEquals(operand, isPattern.Operand) && ReferenceEquals(pattern, isPattern.Pattern))
                    return isPattern;
                return new IsPattern(operand, pattern);
            }
            case TypeAs typeAs: {
                var operand = Rewrite(typeAs.Operand, ctName);
                var target = Rewrite(typeAs.TargetTypeReference, ctName);
                if (ReferenceEquals(operand, typeAs.Operand) && ReferenceEquals(target, typeAs.TargetTypeReference))
                    return typeAs;
                return new TypeAs(operand, target);
            }
            case TypeIs typeIs: {
                var operand = Rewrite(typeIs.Operand, ctName);
                var target = Rewrite(typeIs.TargetTypeReference, ctName);
                if (ReferenceEquals(operand, typeIs.Operand) && ReferenceEquals(target, typeIs.TargetTypeReference))
                    return typeIs;
                return new TypeIs(operand, target) { VariableName = typeIs.VariableName };
            }
            case Poly.AbstractSyntax.Nodes.Not n: {
                var value = Rewrite(n.Value, ctName);
                return ReferenceEquals(value, n.Value) ? n : new Poly.AbstractSyntax.Nodes.Not(value);
            }
            case BitwiseNot n: {
                var operand = Rewrite(n.Operand, ctName);
                return ReferenceEquals(operand, n.Operand) ? n : new BitwiseNot(operand);
            }
            case UnaryMinus n: {
                var operand = Rewrite(n.Operand, ctName);
                return ReferenceEquals(operand, n.Operand) ? n : new UnaryMinus(operand);
            }
            case PopCount n: {
                var operand = Rewrite(n.Operand, ctName);
                return ReferenceEquals(operand, n.Operand) ? n : new PopCount(operand);
            }
            case Equal n: return Binary(n, n.LeftHandValue, n.RightHandValue, ctName, (l, r) => new Equal(l, r));
            case NotEqual n: return Binary(n, n.LeftHandValue, n.RightHandValue, ctName, (l, r) => new NotEqual(l, r));
            case LessThan n: return Binary(n, n.LeftHandValue, n.RightHandValue, ctName, (l, r) => new LessThan(l, r));
            case LessThanOrEqual n: return Binary(n, n.LeftHandValue, n.RightHandValue, ctName, (l, r) => new LessThanOrEqual(l, r));
            case GreaterThan n: return Binary(n, n.LeftHandValue, n.RightHandValue, ctName, (l, r) => new GreaterThan(l, r));
            case GreaterThanOrEqual n: return Binary(n, n.LeftHandValue, n.RightHandValue, ctName, (l, r) => new GreaterThanOrEqual(l, r));
            case Poly.AbstractSyntax.Nodes.Add n: return Binary(n, n.LeftHandValue, n.RightHandValue, ctName, (l, r) => new Poly.AbstractSyntax.Nodes.Add(l, r));
            case Poly.AbstractSyntax.Nodes.Subtract n: return Binary(n, n.LeftHandValue, n.RightHandValue, ctName, (l, r) => new Poly.AbstractSyntax.Nodes.Subtract(l, r));
            case Poly.AbstractSyntax.Nodes.Multiply n: return Binary(n, n.LeftHandValue, n.RightHandValue, ctName, (l, r) => new Poly.AbstractSyntax.Nodes.Multiply(l, r));
            case Poly.AbstractSyntax.Nodes.Divide n: return Binary(n, n.LeftHandValue, n.RightHandValue, ctName, (l, r) => new Poly.AbstractSyntax.Nodes.Divide(l, r));
            case Poly.AbstractSyntax.Nodes.Modulo n: return Binary(n, n.LeftHandValue, n.RightHandValue, ctName, (l, r) => new Poly.AbstractSyntax.Nodes.Modulo(l, r));
            case Poly.AbstractSyntax.Nodes.And n: return Binary(n, n.LeftHandValue, n.RightHandValue, ctName, (l, r) => new Poly.AbstractSyntax.Nodes.And(l, r));
            case Poly.AbstractSyntax.Nodes.Or n: return Binary(n, n.LeftHandValue, n.RightHandValue, ctName, (l, r) => new Poly.AbstractSyntax.Nodes.Or(l, r));
            case Coalesce n: return Binary(n, n.LeftHandValue, n.RightHandValue, ctName, (l, r) => new Coalesce(l, r));
            case BitwiseAnd n: return Binary(n, n.LeftHandValue, n.RightHandValue, ctName, (l, r) => new BitwiseAnd(l, r));
            case BitwiseOr n: return Binary(n, n.LeftHandValue, n.RightHandValue, ctName, (l, r) => new BitwiseOr(l, r));
            case BitwiseXor n: return Binary(n, n.LeftHandValue, n.RightHandValue, ctName, (l, r) => new BitwiseXor(l, r));
            case ShiftLeft n: return Binary(n, n.LeftHandValue, n.RightHandValue, ctName, (l, r) => new ShiftLeft(l, r));
            case ShiftRight n: return Binary(n, n.LeftHandValue, n.RightHandValue, ctName, (l, r) => new ShiftRight(l, r));
            case ThrowStatement throwStatement: {
                var exception = Rewrite(throwStatement.Exception, ctName);
                return ReferenceEquals(exception, throwStatement.Exception)
                    ? throwStatement
                    : new ThrowStatement(exception) { IsRethrow = throwStatement.IsRethrow };
            }
            case ThrowExpression throwExpression: {
                var value = Rewrite(throwExpression.Value, ctName);
                return ReferenceEquals(value, throwExpression.Value)
                    ? throwExpression
                    : new ThrowExpression((Poly.AbstractSyntax.Nodes.Expression)value);
            }
            case StridedSetBits strided: {
                var array = Rewrite(strided.Array, ctName);
                var start = Rewrite(strided.StartValue, ctName);
                var step = Rewrite(strided.Step, ctName);
                var limit = Rewrite(strided.Limit, ctName);
                if (ReferenceEquals(array, strided.Array) && ReferenceEquals(start, strided.StartValue)
                    && ReferenceEquals(step, strided.Step) && ReferenceEquals(limit, strided.Limit))
                    return strided;
                return new StridedSetBits(array, start, step, limit);
            }
            case LabelDeclaration label: {
                var statement = Rewrite(label.Statement, ctName);
                return ReferenceEquals(statement, label.Statement)
                    ? label
                    : new LabelDeclaration(label.Name, statement);
            }
            case ContinueStatement loopContinue: {
                var label = loopContinue.Label;
                if (label is null)
                    return loopContinue;
                return loopContinue;
            }
            case BreakStatement or Constant or Variable or Parameter or ThisReference
                or NamedTypeReference or TypeReference or OptionalTypeReference or Default
                or TypeDefinitionReference or TypeOf or ParameterReference or ResolvedTypeReference:
                return node;
            default:
                throw new InvalidOperationException(
                    $"Cross-domain async printing cannot rewrite node '{node.GetType().Name}'.");
        }
    }

    private bool IsAsyncSubscriptionInterface(string name) =>
        _asyncSubscriptionInterfaces.Contains(name)
        || (_moduleTypes.FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.Ordinal)) is { } hookType
            && (hookType.Methods ?? []).Any(method =>
                string.Equals(method.Name, SubscriptionHookFacts.HandlerMethodName, StringComparison.Ordinal)
                || string.Equals(method.Name, "Handle", StringComparison.Ordinal)));

    private Node RewriteInvoke(Invoke invoke, string ctName) {
        PortBinding? portBinding = null;
        ModuleTarget? moduleTarget = null;
        if (invoke.Delegate is Member member) {
            var receiverType = _moduleAnalysis.GetResolvedType(member.Value)?.Name
                ?? ModuleTypeName(member.Value is Parameter p ? p.TypeReference : null);
            if (receiverType is not null
                && _portMethods.TryGetValue(receiverType, out var interfaceMethods)
                && interfaceMethods.TryGetValue(member.MemberName, out var binding)) {
                portBinding = binding;
            }
            else if (receiverType is not null
                && _methodNamesByType.TryGetValue(receiverType, out var methodNames)
                && methodNames.Contains(member.MemberName)) {
                moduleTarget = new ModuleTarget(receiverType, member.MemberName);
            }
        }

        var delegateNode = Rewrite(invoke.Delegate, ctName);
        var eventHook = invoke.Delegate is Member { MemberName: SubscriptionHookFacts.HandlerMethodName } eventMember
            && (_moduleAnalysis.GetResolvedType(eventMember.Value)?.Name
                ?? ModuleTypeName(eventMember.Value is Parameter ep ? ep.TypeReference : null)) is { } eventType
            && IsAsyncSubscriptionInterface(eventType);
        if (portBinding is not null && delegateNode is Member portMember) {
            delegateNode = new Member(portMember.Value, portBinding.AsyncName);
        }
        else if (eventHook && delegateNode is Member eventMemberNode) {
            delegateNode = new Member(eventMemberNode.Value, SubscriptionHookFacts.HandlerMethodName);
        }
        var moduleIsAsync = moduleTarget is { } target
            && _asyncMethods.Contains(new MethodKey(target.TypeName, target.MethodName));
        if (moduleIsAsync && delegateNode is Member moduleMember)
            delegateNode = new Member(moduleMember.Value, CrossDomainPorts.AsyncName(moduleMember.MemberName));
        var appendsCt = portBinding is not null || eventHook || moduleIsAsync;
        var rewriteArgsCount = invoke.Arguments.Length + (appendsCt ? 1 : 0);
        var arguments = new Node[rewriteArgsCount];
        var argumentsSame = invoke.Arguments.Length == rewriteArgsCount;
        for (var i = 0; i < invoke.Arguments.Length; i++) {
            arguments[i] = Rewrite(invoke.Arguments[i], ctName);
            if (portBinding is { } keyedBinding
                && i < keyedBinding.NullableKeyArguments.Count
                && keyedBinding.NullableKeyArguments[i]
                && arguments[i] is not NullForgiving) {
                arguments[i] = new NullForgiving(arguments[i]);
            }
            argumentsSame &= ReferenceEquals(arguments[i], invoke.Arguments[i]);
        }
        if (appendsCt)
            arguments[^1] = new Variable(ctName);
        var typeArguments = invoke.TypeArguments;
        List<Node>? rewrittenTypeArguments = null;
        for (var i = 0; i < typeArguments.Count; i++) {
            var rewritten = Rewrite(typeArguments[i], ctName);
            if (ReferenceEquals(rewritten, typeArguments[i]))
                continue;
            rewrittenTypeArguments ??= [.. typeArguments];
            rewrittenTypeArguments[i] = rewritten;
        }
        var updated = invoke;
        if (!ReferenceEquals(delegateNode, invoke.Delegate) || !argumentsSame || rewrittenTypeArguments is not null) {
            updated = new Invoke(delegateNode, arguments);
            if (rewrittenTypeArguments is not null || typeArguments.Count > 0)
                updated = updated with { TypeArguments = rewrittenTypeArguments ?? typeArguments };
        }

        if (appendsCt)
            return ConfiguredAwait(updated);
        return updated;
    }

    private static Node ConfiguredAwait(Node awaitable) =>
        new Await(new Invoke(new Member(awaitable, "ConfigureAwait"), new Constant(false)));

    private IfStatement RewriteIf(IfStatement statement, string ctName) {
        var condition = Rewrite(statement.Condition, ctName);
        var then = Rewrite(statement.ThenBranch, ctName);
        var otherwise = statement.ElseBranch is null ? null : Rewrite(statement.ElseBranch, ctName);
        if (ReferenceEquals(condition, statement.Condition)
            && ReferenceEquals(then, statement.ThenBranch)
            && ReferenceEquals(otherwise, statement.ElseBranch))
            return statement;
        return new IfStatement(condition, then, otherwise);
    }

    private Node Binary(Node node, Node left, Node right, string ctName, Func<Node, Node, Node> create) {
        var mappedLeft = Rewrite(left, ctName);
        var mappedRight = Rewrite(right, ctName);
        return ReferenceEquals(mappedLeft, left) && ReferenceEquals(mappedRight, right)
            ? node
            : create(mappedLeft, mappedRight);
    }

    private TryCatchFinally RewriteTry(TryCatchFinally statement, string ctName) {
        var tryBlock = Rewrite(statement.TryBlock, ctName);
        var finallyBlock = statement.FinallyBlock is null ? null : Rewrite(statement.FinallyBlock, ctName);
        IReadOnlyList<CatchClause>? catches = statement.CatchClauses;
        if (statement.CatchClauses is not null) {
            List<CatchClause>? rewritten = null;
            for (var i = 0; i < statement.CatchClauses.Count; i++) {
                var clause = statement.CatchClauses[i];
                var exceptionType = clause.ExceptionType is null ? null : Rewrite(clause.ExceptionType, ctName);
                var filter = clause.Filter is null ? null : Rewrite(clause.Filter, ctName);
                var body = Rewrite(clause.Body, ctName);
                IReadOnlyList<Node>? alsoCatches = clause.AlsoCatches;
                if (alsoCatches is not null) {
                    List<Node>? rewrittenAlso = null;
                    for (var j = 0; j < alsoCatches.Count; j++) {
                        var mapped = Rewrite(alsoCatches[j], ctName);
                        if (ReferenceEquals(mapped, alsoCatches[j]))
                            continue;
                        rewrittenAlso ??= [.. alsoCatches];
                        rewrittenAlso[j] = mapped;
                    }
                    if (rewrittenAlso is not null)
                        alsoCatches = rewrittenAlso;
                }
                if (ReferenceEquals(exceptionType, clause.ExceptionType)
                    && ReferenceEquals(filter, clause.Filter)
                    && ReferenceEquals(body, clause.Body)
                    && ReferenceEquals(alsoCatches, clause.AlsoCatches))
                    continue;
                rewritten ??= [.. statement.CatchClauses];
                rewritten[i] = clause with {
                    ExceptionType = exceptionType,
                    Filter = filter,
                    AlsoCatches = alsoCatches,
                    Body = body,
                };
            }
            catches = rewritten ?? statement.CatchClauses;
        }
        if (ReferenceEquals(tryBlock, statement.TryBlock)
            && ReferenceEquals(finallyBlock, statement.FinallyBlock)
            && ReferenceEquals(catches, statement.CatchClauses))
            return statement;
        return new TryCatchFinally(tryBlock, catches, finallyBlock);
    }

    private SwitchStatement RewriteSwitch(SwitchStatement statement, string ctName) {
        var value = Rewrite(statement.Value, ctName);
        var defaultCase = statement.DefaultCase is null ? null : Rewrite(statement.DefaultCase, ctName);
        List<SwitchCase>? cases = null;
        for (var i = 0; i < statement.Cases.Count; i++) {
            var item = statement.Cases[i];
            var pattern = Rewrite(item.Pattern, ctName);
            var guard = item.Guard is null ? null : Rewrite(item.Guard, ctName);
            var body = Rewrite(item.Body, ctName);
            if (ReferenceEquals(pattern, item.Pattern)
                && ReferenceEquals(guard, item.Guard)
                && ReferenceEquals(body, item.Body))
                continue;
            cases ??= [.. statement.Cases];
            cases[i] = new SwitchCase(pattern, body, guard);
        }
        if (ReferenceEquals(value, statement.Value)
            && ReferenceEquals(defaultCase, statement.DefaultCase)
            && cases is null)
            return statement;
        return new SwitchStatement(value, cases ?? statement.Cases, defaultCase);
    }

    private SwitchExpression RewriteSwitchExpression(SwitchExpression expression, string ctName) {
        var subject = Rewrite(expression.Subject, ctName);
        var changed = !ReferenceEquals(subject, expression.Subject);
        var arms = new SwitchExpressionArm[expression.Arms.Count];
        for (var i = 0; i < arms.Length; i++) {
            var arm = expression.Arms[i];
            var pattern = (Pattern)RewritePattern(arm.Pattern, ctName);
            var guard = arm.Guard is null ? null : Rewrite(arm.Guard, ctName);
            var value = Rewrite(arm.Value, ctName);
            var armSame = ReferenceEquals(pattern, arm.Pattern)
                && ReferenceEquals(guard, arm.Guard)
                && ReferenceEquals(value, arm.Value);
            changed |= !armSame;
            arms[i] = armSame ? arm : new SwitchExpressionArm(pattern, guard, value);
        }
        return changed ? new SwitchExpression(subject, arms) : expression;
    }

    private Node RewritePattern(Node pattern, string ctName) => pattern switch {
        ConstantPattern constant => RewriteConstantPattern(constant, ctName),
        RelationalPattern relational => RewriteRelationalPattern(relational, ctName),
        TypePattern typePattern => RewriteTypePattern(typePattern, ctName),
        LogicalPattern logical => RewriteLogicalPattern(logical, ctName),
        PropertyPattern property => RewritePropertyPattern(property, ctName),
        ListPattern list => RewriteListPattern(list, ctName),
        _ => pattern,
    };

    private Pattern RewriteConstantPattern(ConstantPattern constant, string ctName) {
        var value = Rewrite(constant.Value, ctName);
        return ReferenceEquals(value, constant.Value) ? constant : new ConstantPattern(value);
    }

    private Pattern RewriteRelationalPattern(RelationalPattern relational, string ctName) {
        var value = Rewrite(relational.Value, ctName);
        return ReferenceEquals(value, relational.Value)
            ? relational
            : new RelationalPattern(relational.Operator, value);
    }

    private Pattern RewriteTypePattern(TypePattern typePattern, string ctName) {
        var target = Rewrite(typePattern.TargetTypeReference, ctName);
        return ReferenceEquals(target, typePattern.TargetTypeReference)
            ? typePattern
            : new TypePattern(target, typePattern.VariableName);
    }

    private Pattern RewriteLogicalPattern(LogicalPattern logical, string ctName) {
        var left = (Pattern)RewritePattern(logical.Left, ctName);
        var right = logical.Right is null ? null : (Pattern)RewritePattern(logical.Right, ctName);
        if (ReferenceEquals(left, logical.Left) && ReferenceEquals(right, logical.Right))
            return logical;
        return new LogicalPattern(logical.Kind, left, right);
    }

    private Pattern RewritePropertyPattern(PropertyPattern property, string ctName) {
        var target = property.TargetTypeReference is null ? null : Rewrite(property.TargetTypeReference, ctName);
        List<PatternProperty>? properties = null;
        for (var i = 0; i < property.Properties.Count; i++) {
            var member = property.Properties[i];
            var pattern = (Pattern)RewritePattern(member.Pattern, ctName);
            if (ReferenceEquals(pattern, member.Pattern))
                continue;
            properties ??= [.. property.Properties];
            properties[i] = new PatternProperty(member.Name, pattern);
        }
        if (ReferenceEquals(target, property.TargetTypeReference) && properties is null)
            return property;
        return new PropertyPattern(target, property.VariableName, properties ?? property.Properties);
    }

    private Pattern RewriteListPattern(ListPattern list, string ctName) {
        var elements = new Pattern[list.Elements.Count];
        var same = true;
        for (var i = 0; i < elements.Length; i++) {
            elements[i] = (Pattern)RewritePattern(list.Elements[i], ctName);
            same &= ReferenceEquals(elements[i], list.Elements[i]);
        }
        return same ? list : new ListPattern(elements);
    }

    private static IReadOnlyList<Node> MapList(IReadOnlyList<Node> nodes, Func<Node, Node> map) {
        List<Node>? rewritten = null;
        for (var i = 0; i < nodes.Count; i++) {
            var next = map(nodes[i]);
            if (ReferenceEquals(next, nodes[i]))
                continue;
            rewritten ??= [.. nodes];
            rewritten[i] = next;
        }
        return rewritten ?? nodes;
    }
}
