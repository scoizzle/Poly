using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

namespace Poly.Extensions.CSharp;

/// <summary>
/// Print-only async plan for direct cross-domain access. The VM module stays synchronous; the
/// printed C# host awaits the access interface's async methods, propagates async through module
/// method calls, and exposes the transitive cross-domain mutation fact the generated handlers use
/// to share the caller's transaction.
/// </summary>
public sealed class CrossDomainAccessPlan {
    private sealed record PortBinding(string AsyncName, bool Mutates, IReadOnlyList<bool> NullableKeyArguments);
    private sealed record PropertyShape(string? TypeName, string? ElementType);
    private sealed record MethodKey(string TypeName, string MethodName);
    private sealed record ModuleTarget(string TypeName, string MethodName);

    private readonly Dictionary<string, Dictionary<string, PortBinding>> _portMethods;
    private readonly Dictionary<string, TypeDefinitionNode> _types;
    private readonly Dictionary<string, Dictionary<string, List<MethodDefinitionNode>>> _methodsByType;
    private readonly Dictionary<string, Dictionary<string, PropertyShape>> _properties;
    private readonly HashSet<MethodKey> _asyncMethods;
    private readonly HashSet<MethodKey> _mutatingMethods;
    private readonly IReadOnlySet<string> _asyncSubscriptionInterfaces;

    private CrossDomainAccessPlan(
        Dictionary<string, Dictionary<string, PortBinding>> portMethods,
        Dictionary<string, TypeDefinitionNode> types,
        Dictionary<string, Dictionary<string, List<MethodDefinitionNode>>> methodsByType,
        Dictionary<string, Dictionary<string, PropertyShape>> properties,
        HashSet<MethodKey> asyncMethods,
        HashSet<MethodKey> mutatingMethods,
        IReadOnlySet<string> asyncSubscriptionInterfaces) {
        _portMethods = portMethods;
        _types = types;
        _methodsByType = methodsByType;
        _properties = properties;
        _asyncMethods = asyncMethods;
        _mutatingMethods = mutatingMethods;
        _asyncSubscriptionInterfaces = asyncSubscriptionInterfaces;
    }

    /// <summary>Builds the plan for one domain and every module type definition lowered for it.</summary>
    public static CrossDomainAccessPlan Create(Domain domain, IReadOnlyList<TypeDefinitionNode> moduleTypes) =>
        Create(domain, moduleTypes, new HashSet<string>(StringComparer.Ordinal));

    /// <summary>
    /// Builds the plan, treating every subscription hook interface as async: its producer's
    /// dispatch awaits <c>HandleAsync</c> with the caller cancellation token, and the interface
    /// exposes only that async method.
    /// </summary>
    public static CrossDomainAccessPlan Create(
        Domain domain,
        IReadOnlyList<TypeDefinitionNode> moduleTypes,
        IReadOnlySet<string> asyncSubscriptionInterfaces) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(moduleTypes);
        ArgumentNullException.ThrowIfNull(asyncSubscriptionInterfaces);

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
                        new PortBinding(CrossDomainPorts.ActionAsyncMethodName(action.Name), !action.IsReadOnly, nullableKeyArguments);
                }
                foreach (var field in surface.Fields) {
                    methods[CrossDomainPorts.FieldMethodName(field.Name)] =
                        new PortBinding(CrossDomainPorts.FieldAsyncMethodName(field.Name), Mutates: false, nullableKeyArguments);
                }
                foreach (var policy in surface.Policies) {
                    methods[CrossDomainPorts.PolicyMethodName(policy)] =
                        new PortBinding(CrossDomainPorts.PolicyAsyncMethodName(policy), Mutates: false, nullableKeyArguments);
                }
                portMethods[interfaceName] = methods;
            }
        }

        var types = new Dictionary<string, TypeDefinitionNode>(StringComparer.Ordinal);
        var methodsByType = new Dictionary<string, Dictionary<string, List<MethodDefinitionNode>>>(StringComparer.Ordinal);
        var properties = new Dictionary<string, Dictionary<string, PropertyShape>>(StringComparer.Ordinal);
        foreach (var type in moduleTypes) {
            if (!types.TryAdd(type.Name, type))
                continue;
            var methodMap = new Dictionary<string, List<MethodDefinitionNode>>(StringComparer.Ordinal);
            foreach (var method in type.Methods ?? []) {
                if (!methodMap.TryGetValue(method.Name, out var list))
                    methodMap[method.Name] = list = [];
                list.Add(method);
            }
            methodsByType[type.Name] = methodMap;
            var propertyMap = new Dictionary<string, PropertyShape>(StringComparer.Ordinal);
            foreach (var property in type.Properties ?? [])
                propertyMap[property.Name] = ShapeOf(property.MemberType);
            properties[type.Name] = propertyMap;
        }

        bool IsHookInterface(string name) =>
            asyncSubscriptionInterfaces.Contains(name)
            || (types.TryGetValue(name, out var hookType)
                && (hookType.Methods ?? []).Any(method =>
                    string.Equals(method.Name, SubscriptionHookFacts.HandlerMethodName, StringComparison.Ordinal)));

        var edges = new Dictionary<MethodKey, HashSet<MethodKey>>();
        var directAsync = new HashSet<MethodKey>();
        var directMutation = new HashSet<MethodKey>();
        foreach (var type in types.Values) {
            foreach (var method in type.Methods ?? []) {
                if (method.Body is null)
                    continue;
                var key = new MethodKey(type.Name, method.Name);
                var methodEdges = new HashSet<MethodKey>();
                var portHit = false;
                var mutationHit = false;
                var scope = InitialScope(type.Name, method);
                Traverse(method.Body, scope, (node, currentScope) => {
                    if (node is not Invoke invoke)
                        return;
                    if (invoke.Delegate is Member { MemberName: SubscriptionHookFacts.HandlerMethodName, Value: Parameter eventPort }
                        && ModuleTypeName(eventPort.TypeReference) is { } eventInterface
                        && IsHookInterface(eventInterface)) {
                        portHit = true;
                    }
                    if (Classify(invoke, currentScope, portMethods, types, methodsByType, properties) is { } classified) {
                        if (classified.Port is { } port) {
                            portHit = true;
                            if (port.Mutates)
                                mutationHit = true;
                        }
                        else if (classified.Module is { } target) {
                            methodEdges.Add(new MethodKey(target.TypeName, target.MethodName));
                        }
                    }
                }, portMethods, types, methodsByType, properties);
                edges[key] = methodEdges;
                if (portHit)
                    directAsync.Add(key);
                if (mutationHit)
                    directMutation.Add(key);
            }
        }

        var asyncMethods = Fixpoint(directAsync, edges);
        var mutatingMethods = Fixpoint(directMutation, edges);
        return new CrossDomainAccessPlan(
            portMethods, types, methodsByType, properties, asyncMethods, mutatingMethods, asyncSubscriptionInterfaces);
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

    /// <summary>
    /// True when the named action method can reach a non-read-only cross-domain invoke, directly or
    /// through local module calls.
    /// </summary>
    public bool ActionMayMutateAcrossDomain(string entityName, string actionName) =>
        _mutatingMethods.Contains(new MethodKey(entityName, actionName));

    /// <summary>The direct-call access interfaces required as parameters by the named module method.</summary>
    public IReadOnlyList<string> RequiredAccessInterfaces(string typeName, string methodName) {
        if (!_methodsByType.TryGetValue(typeName, out var methods)
            || !methods.TryGetValue(methodName, out var candidates))
            return [];
        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidates) {
            foreach (var parameter in candidate.Parameters ?? []) {
                if (ModuleTypeName(parameter.TypeReference) is { } interfaceName
                    && _portMethods.ContainsKey(interfaceName))
                    result.Add(interfaceName);
            }
        }
        return [.. result];
    }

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
                var parameters = new List<Parameter>(method.Parameters ?? []) {
                    new("ct", new NamedTypeReference("CancellationToken"), new Default()),
                };
                rewrittenInterface.Add(method with {
                    Name = binding.AsyncName,
                    ReturnType = WrapTask(method.ReturnType),
                    Parameters = parameters,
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
            string? cancellationTokenName = null;
            if (isAsync) {
                var list = new List<Parameter>(method.Parameters ?? []);
                cancellationTokenName = "ct";
                var usedNames = list.Select(parameter => parameter.Name).ToHashSet(StringComparer.Ordinal);
                for (var suffix = 2; usedNames.Contains(cancellationTokenName); suffix++)
                    cancellationTokenName = "ct" + suffix;
                list.Add(new Parameter(cancellationTokenName, new NamedTypeReference("CancellationToken"), new Default()));
                parameters = list;
            }
            if (method.Body is null) {
                if (isAsync) {
                    rewritten.Add(method with {
                        Parameters = parameters,
                        ReturnType = WrapTask(method.ReturnType),
                        IsAsync = true,
                    });
                    typeChanged = true;
                }
                else {
                    rewritten.Add(method);
                }
                continue;
            }
            var scope = InitialScope(type.Name, method);
            scope.CancellationTokenName = cancellationTokenName;
            var body = Rewrite(method.Body, scope);
            if (!isAsync && ReferenceEquals(body, method.Body)) {
                rewritten.Add(method);
                continue;
            }
            typeChanged = true;
            rewritten.Add(method with {
                Body = body,
                Parameters = parameters,
                IsAsync = isAsync || method.IsAsync,
                ReturnType = isAsync ? WrapTask(method.ReturnType) : method.ReturnType,
            });
        }
        return typeChanged ? type with { Methods = rewritten } : type;
    }

    private static Node WrapTask(Node returnType) {
        if (returnType is NamedTypeReference named
            && (named.FullName is "Task" or "System.Threading.Tasks.Task"
                || named.FullName.EndsWith(".Task", StringComparison.Ordinal)))
            return returnType;
        return new NamedTypeReference("Task", TypeArguments: [returnType]);
    }

    private static PropertyShape ShapeOf(Node type) {
        var unwrapped = Unwrap(type);
        if (unwrapped is NamedTypeReference named && named.TypeArguments is { Count: > 0 } arguments) {
            var element = ModuleTypeName(arguments[0]);
            return element is null
                ? new PropertyShape(null, null)
                : new PropertyShape(null, element);
        }
        return new PropertyShape(ModuleTypeName(unwrapped), null);
    }

    private static Node Unwrap(Node? type) => type switch {
        OptionalTypeReference optional => Unwrap(optional.InnerType),
        _ => type ?? new TypeReference(""),
    };

    private static string? ModuleTypeName(Node? type) => Unwrap(type) switch {
        NamedTypeReference named => named.TypeName,
        TypeReference reference => reference.TypeName,
        _ => null,
    };

    private sealed class Scope {
        public Scope(string currentType) => CurrentType = currentType;
        public string CurrentType { get; }
        public string? CancellationTokenName { get; set; }
        public Dictionary<string, string> Variables { get; } = new(StringComparer.Ordinal);
        public Scope Clone() {
            var copy = new Scope(CurrentType) { CancellationTokenName = CancellationTokenName };
            foreach (var (name, type) in Variables)
                copy.Variables[name] = type;
            return copy;
        }
    }

    private static Scope InitialScope(string typeName, MethodDefinitionNode method) {
        var scope = new Scope(typeName);
        foreach (var parameter in method.Parameters ?? []) {
            var parameterType = ModuleTypeName(parameter.TypeReference);
            if (parameterType is not null)
                scope.Variables[parameter.Name] = parameterType;
        }
        return scope;
    }

    private sealed record ClassifiedInvoke(PortBinding? Port, ModuleTarget? Module);

    private static ClassifiedInvoke? Classify(
        Invoke invoke,
        Scope scope,
        Dictionary<string, Dictionary<string, PortBinding>>? portMethods = null,
        Dictionary<string, TypeDefinitionNode>? types = null,
        Dictionary<string, Dictionary<string, List<MethodDefinitionNode>>>? methodsByType = null,
        Dictionary<string, Dictionary<string, PropertyShape>>? properties = null) {
        if (invoke.Delegate is not Member member)
            return null;
        if (member.Value is Parameter port
            && portMethods is not null
            && ModuleTypeName(port.TypeReference) is { } interfaceName
            && portMethods.TryGetValue(interfaceName, out var interfaceMethods)
            && interfaceMethods.TryGetValue(member.MemberName, out var binding))
            return new ClassifiedInvoke(binding, null);
        if (methodsByType is not null && properties is not null) {
            var receiverType = ResolveType(member.Value, scope, types, properties);
            if (receiverType is not null
                && methodsByType.TryGetValue(receiverType, out var methods)
                && methods.TryGetValue(member.MemberName, out var candidates)
                && candidates.Count > 0)
                return new ClassifiedInvoke(null, new ModuleTarget(receiverType, member.MemberName));
        }
        return null;
    }

    private static string? ResolveType(
        Node node,
        Scope scope,
        Dictionary<string, TypeDefinitionNode>? types,
        Dictionary<string, Dictionary<string, PropertyShape>>? properties) {
        switch (node) {
            case ThisReference:
                return scope.CurrentType;
            case NamedTypeReference named:
                return KnownType(types, named.TypeName) ?? KnownType(types, named.FullName);
            case TypeReference reference:
                return KnownType(types, reference.TypeName);
            case Parameter parameter:
                return scope.Variables.TryGetValue(parameter.Name, out var parameterType)
                    ? parameterType
                    : KnownType(types, ModuleTypeName(parameter.TypeReference));
            case Variable variable:
                if (scope.Variables.TryGetValue(variable.Name, out var variableType))
                    return variableType;
                return KnownType(types, ModuleTypeName(variable.DeclaredType));
            case Member member:
                var owner = ResolveType(member.Value, scope, types, properties);
                if (owner is not null
                    && properties is not null
                    && properties.TryGetValue(owner, out var ownerProperties)
                    && ownerProperties.TryGetValue(member.MemberName, out var shape))
                    return shape.TypeName;
                return null;
            case NullForgiving forgiving:
                return ResolveType(forgiving.Operand, scope, types, properties);
            default:
                return null;
        }
    }

    private static string? KnownType(Dictionary<string, TypeDefinitionNode>? types, string? name) =>
        name is not null && types is not null && types.ContainsKey(name) ? name : null;

    private static string? CollectionElementType(
        Node collection,
        Scope scope,
        Dictionary<string, TypeDefinitionNode>? types,
        Dictionary<string, Dictionary<string, PropertyShape>>? properties) {
        if (collection is Member member) {
            var owner = ResolveType(member.Value, scope, types, properties);
            if (owner is not null
                && properties is not null
                && properties.TryGetValue(owner, out var ownerProperties)
                && ownerProperties.TryGetValue(member.MemberName, out var shape))
                return shape.ElementType;
        }
        return null;
    }

    private static void Traverse(
        Node node,
        Scope scope,
        Action<Node, Scope> visit,
        Dictionary<string, Dictionary<string, PortBinding>> portMethods,
        Dictionary<string, TypeDefinitionNode> types,
        Dictionary<string, Dictionary<string, List<MethodDefinitionNode>>> methodsByType,
        Dictionary<string, Dictionary<string, PropertyShape>> properties) {
        visit(node, scope);
        switch (node) {
            case Block block: {
                var inner = ScopeForBlock(block, scope, types);
                foreach (var child in block.Nodes)
                    Traverse(child, inner, visit, portMethods, types, methodsByType, properties);
                return;
            }
            case ForEachLoop loop: {
                Traverse(loop.Collection, scope, visit, portMethods, types, methodsByType, properties);
                var inner = scope.Clone();
                if (CollectionElementType(loop.Collection, scope, types, properties) is { } element)
                    inner.Variables[loop.LoopVariable.Name] = element;
                Traverse(loop.Body, inner, visit, portMethods, types, methodsByType, properties);
                return;
            }
            case Lambda lambda: {
                var inner = scope.Clone();
                foreach (var parameter in lambda.Parameters) {
                    var parameterType = KnownType(types, ModuleTypeName(parameter.TypeReference));
                    if (parameterType is not null)
                        inner.Variables[parameter.Name] = parameterType;
                }
                Traverse(lambda.Body, inner, visit, portMethods, types, methodsByType, properties);
                return;
            }
            default:
                foreach (var child in node.Children) {
                    if (child is not null)
                        Traverse(child, scope, visit, portMethods, types, methodsByType, properties);
                }
                return;
        }
    }

    private static Scope ScopeForBlock(
        Block block, Scope scope, Dictionary<string, TypeDefinitionNode> types) {
        var inner = scope.Clone();
        foreach (var variable in block.Variables.OfType<Variable>()) {
            if (KnownType(types, ModuleTypeName(variable.DeclaredType)) is { } declared)
                inner.Variables[variable.Name] = declared;
        }
        return inner;
    }

    private Node Rewrite(Node node, Scope scope) {
        switch (node) {
            case Invoke invoke:
                return RewriteInvoke(invoke, scope);
            case Block block: {
                var inner = ScopeForBlock(block, scope, _types);
                var nodes = MapList(block.Nodes, child => Rewrite(child, inner));
                return ReferenceEquals(nodes, block.Nodes) ? block : new Block(nodes, block.Variables);
            }
            case IfStatement ifStatement:
                return RewriteIf(ifStatement, scope);
            case Return ret: {
                if (ret.Value is null)
                    return ret;
                var value = Rewrite(ret.Value, scope);
                return ReferenceEquals(value, ret.Value) ? ret : new Return(value);
            }
            case Assignment assignment: {
                var destination = Rewrite(assignment.Destination, scope);
                var value = Rewrite(assignment.Value, scope);
                if (ReferenceEquals(destination, assignment.Destination) && ReferenceEquals(value, assignment.Value))
                    return assignment;
                return assignment with { Destination = destination, Value = value };
            }
            case Member member: {
                var value = Rewrite(member.Value, scope);
                return ReferenceEquals(value, member.Value) ? member : new Member(value, member.MemberName);
            }
            case Await awaitNode: {
                var operand = Rewrite(awaitNode.Operand, scope);
                return ReferenceEquals(operand, awaitNode.Operand) ? awaitNode : new Await(operand);
            }
            case NullForgiving forgiving: {
                var operand = Rewrite(forgiving.Operand, scope);
                return ReferenceEquals(operand, forgiving.Operand) ? forgiving : new NullForgiving(operand);
            }
            case ForEachLoop loop: {
                var collection = Rewrite(loop.Collection, scope);
                var inner = scope.Clone();
                if (CollectionElementType(loop.Collection, scope, _types, _properties) is { } element)
                    inner.Variables[loop.LoopVariable.Name] = element;
                var body = Rewrite(loop.Body, inner);
                var declaredType = loop.DeclaredType is null ? null : Rewrite(loop.DeclaredType, scope);
                if (ReferenceEquals(collection, loop.Collection) && ReferenceEquals(body, loop.Body)
                    && ReferenceEquals(declaredType, loop.DeclaredType))
                    return loop;
                return new ForEachLoop(loop.LoopVariable, collection, body, loop.Label, declaredType);
            }
            case WhileLoop loop: {
                var condition = Rewrite(loop.Condition, scope);
                var body = Rewrite(loop.Body, scope);
                if (ReferenceEquals(condition, loop.Condition) && ReferenceEquals(body, loop.Body))
                    return loop;
                return new WhileLoop(condition, body, loop.Label);
            }
            case DoWhileLoop loop: {
                var body = Rewrite(loop.Body, scope);
                var condition = Rewrite(loop.Condition, scope);
                if (ReferenceEquals(body, loop.Body) && ReferenceEquals(condition, loop.Condition))
                    return loop;
                return new DoWhileLoop(body, condition, loop.Label);
            }
            case ForLoop loop: {
                var initializer = loop.Initializer is null ? null : Rewrite(loop.Initializer, scope);
                var condition = loop.Condition is null ? null : Rewrite(loop.Condition, scope);
                var increment = loop.Increment is null ? null : Rewrite(loop.Increment, scope);
                var body = Rewrite(loop.Body, scope);
                if (ReferenceEquals(initializer, loop.Initializer)
                    && ReferenceEquals(condition, loop.Condition)
                    && ReferenceEquals(increment, loop.Increment)
                    && ReferenceEquals(body, loop.Body))
                    return loop;
                return new ForLoop(initializer, condition, increment, body, loop.Label, loop.DeclaredVariables);
            }
            case UsingStatement usingStatement: {
                var resource = Rewrite(usingStatement.Resource, scope);
                var body = Rewrite(usingStatement.Body, scope);
                if (ReferenceEquals(resource, usingStatement.Resource) && ReferenceEquals(body, usingStatement.Body))
                    return usingStatement;
                return new UsingStatement(resource, body);
            }
            case TryCatchFinally tryCatch:
                return RewriteTry(tryCatch, scope);
            case SwitchStatement switchStatement:
                return RewriteSwitch(switchStatement, scope);
            case Conditional conditional: {
                var condition = Rewrite(conditional.Condition, scope);
                var ifTrue = Rewrite(conditional.IfTrue, scope);
                var ifFalse = Rewrite(conditional.IfFalse, scope);
                if (ReferenceEquals(condition, conditional.Condition)
                    && ReferenceEquals(ifTrue, conditional.IfTrue)
                    && ReferenceEquals(ifFalse, conditional.IfFalse))
                    return conditional;
                return new Conditional(condition, ifTrue, ifFalse);
            }
            case SwitchExpression switchExpression:
                return RewriteSwitchExpression(switchExpression, scope);
            case Lambda lambda: {
                var inner = scope.Clone();
                foreach (var parameter in lambda.Parameters) {
                    var parameterType = KnownType(_types, ModuleTypeName(parameter.TypeReference));
                    if (parameterType is not null)
                        inner.Variables[parameter.Name] = parameterType;
                }
                var body = Rewrite(lambda.Body, inner);
                return ReferenceEquals(body, lambda.Body) ? lambda : lambda with { Body = body };
            }
            case TypeCast cast: {
                var operand = Rewrite(cast.Operand, scope);
                var target = Rewrite(cast.TargetTypeReference, scope);
                if (ReferenceEquals(operand, cast.Operand) && ReferenceEquals(target, cast.TargetTypeReference))
                    return cast;
                return new TypeCast(operand, target, cast.IsChecked);
            }
            case New n: {
                var type = Rewrite(n.Type, scope);
                var arguments = MapList(n.Arguments, argument => Rewrite(argument, scope));
                if (ReferenceEquals(type, n.Type) && ReferenceEquals(arguments, n.Arguments))
                    return n;
                return new New(type, [.. arguments]);
            }
            case TargetTypedNew n: {
                var arguments = MapList(n.Arguments, argument => Rewrite(argument, scope));
                return ReferenceEquals(arguments, n.Arguments) ? n : new TargetTypedNew([.. arguments]);
            }
            case CollectionExpression expression: {
                var changed = false;
                var elements = new CollectionElement[expression.Elements.Count];
                for (var i = 0; i < elements.Length; i++) {
                    var element = expression.Elements[i];
                    var value = Rewrite(element.Value, scope);
                    if (!ReferenceEquals(value, element.Value))
                        changed = true;
                    elements[i] = ReferenceEquals(value, element.Value) ? element : element with { Value = value };
                }
                return changed ? new CollectionExpression(elements) : expression;
            }
            case WithExpression withExpression: {
                var target = Rewrite(withExpression.Target, scope);
                var changed = !ReferenceEquals(target, withExpression.Target);
                var assignments = new WithMemberAssignment[withExpression.Assignments.Count];
                for (var i = 0; i < assignments.Length; i++) {
                    var assignment = withExpression.Assignments[i];
                    var value = Rewrite(assignment.Value, scope);
                    if (!ReferenceEquals(value, assignment.Value))
                        changed = true;
                    assignments[i] = new WithMemberAssignment(assignment.Name, value);
                }
                return changed ? new WithExpression(target, assignments) : withExpression;
            }
            case InterpolatedString interpolated: {
                var holes = new Expression[interpolated.Holes.Count];
                var changed = false;
                for (var i = 0; i < holes.Length; i++) {
                    holes[i] = (Expression)Rewrite(interpolated.Holes[i], scope);
                    changed |= !ReferenceEquals(holes[i], interpolated.Holes[i]);
                }
                return changed ? new InterpolatedString(interpolated.Literals, holes) : interpolated;
            }
            case IndexAccess index: {
                var value = Rewrite(index.Value, scope);
                var arguments = MapList(index.Arguments, argument => Rewrite(argument, scope));
                if (ReferenceEquals(value, index.Value) && ReferenceEquals(arguments, index.Arguments))
                    return index;
                return new IndexAccess(value, [.. arguments]);
            }
            case IsPattern isPattern: {
                var operand = Rewrite(isPattern.Operand, scope);
                var pattern = (Pattern)RewritePattern(isPattern.Pattern, scope);
                if (ReferenceEquals(operand, isPattern.Operand) && ReferenceEquals(pattern, isPattern.Pattern))
                    return isPattern;
                return new IsPattern(operand, pattern);
            }
            case TypeAs typeAs: {
                var operand = Rewrite(typeAs.Operand, scope);
                var target = Rewrite(typeAs.TargetTypeReference, scope);
                if (ReferenceEquals(operand, typeAs.Operand) && ReferenceEquals(target, typeAs.TargetTypeReference))
                    return typeAs;
                return new TypeAs(operand, target);
            }
            case TypeIs typeIs: {
                var operand = Rewrite(typeIs.Operand, scope);
                var target = Rewrite(typeIs.TargetTypeReference, scope);
                if (ReferenceEquals(operand, typeIs.Operand) && ReferenceEquals(target, typeIs.TargetTypeReference))
                    return typeIs;
                return new TypeIs(operand, target) { VariableName = typeIs.VariableName };
            }
            case Poly.AbstractSyntax.Nodes.Not n: {
                var value = Rewrite(n.Value, scope);
                return ReferenceEquals(value, n.Value) ? n : new Poly.AbstractSyntax.Nodes.Not(value);
            }
            case BitwiseNot n: {
                var operand = Rewrite(n.Operand, scope);
                return ReferenceEquals(operand, n.Operand) ? n : new BitwiseNot(operand);
            }
            case UnaryMinus n: {
                var operand = Rewrite(n.Operand, scope);
                return ReferenceEquals(operand, n.Operand) ? n : new UnaryMinus(operand);
            }
            case PopCount n: {
                var operand = Rewrite(n.Operand, scope);
                return ReferenceEquals(operand, n.Operand) ? n : new PopCount(operand);
            }
            case Equal n: return Binary(n, n.LeftHandValue, n.RightHandValue, scope, (l, r) => new Equal(l, r));
            case NotEqual n: return Binary(n, n.LeftHandValue, n.RightHandValue, scope, (l, r) => new NotEqual(l, r));
            case LessThan n: return Binary(n, n.LeftHandValue, n.RightHandValue, scope, (l, r) => new LessThan(l, r));
            case LessThanOrEqual n: return Binary(n, n.LeftHandValue, n.RightHandValue, scope, (l, r) => new LessThanOrEqual(l, r));
            case GreaterThan n: return Binary(n, n.LeftHandValue, n.RightHandValue, scope, (l, r) => new GreaterThan(l, r));
            case GreaterThanOrEqual n: return Binary(n, n.LeftHandValue, n.RightHandValue, scope, (l, r) => new GreaterThanOrEqual(l, r));
            case Poly.AbstractSyntax.Nodes.Add n: return Binary(n, n.LeftHandValue, n.RightHandValue, scope, (l, r) => new Poly.AbstractSyntax.Nodes.Add(l, r));
            case Poly.AbstractSyntax.Nodes.Subtract n: return Binary(n, n.LeftHandValue, n.RightHandValue, scope, (l, r) => new Poly.AbstractSyntax.Nodes.Subtract(l, r));
            case Poly.AbstractSyntax.Nodes.Multiply n: return Binary(n, n.LeftHandValue, n.RightHandValue, scope, (l, r) => new Poly.AbstractSyntax.Nodes.Multiply(l, r));
            case Poly.AbstractSyntax.Nodes.Divide n: return Binary(n, n.LeftHandValue, n.RightHandValue, scope, (l, r) => new Poly.AbstractSyntax.Nodes.Divide(l, r));
            case Poly.AbstractSyntax.Nodes.Modulo n: return Binary(n, n.LeftHandValue, n.RightHandValue, scope, (l, r) => new Poly.AbstractSyntax.Nodes.Modulo(l, r));
            case Poly.AbstractSyntax.Nodes.And n: return Binary(n, n.LeftHandValue, n.RightHandValue, scope, (l, r) => new Poly.AbstractSyntax.Nodes.And(l, r));
            case Poly.AbstractSyntax.Nodes.Or n: return Binary(n, n.LeftHandValue, n.RightHandValue, scope, (l, r) => new Poly.AbstractSyntax.Nodes.Or(l, r));
            case Coalesce n: return Binary(n, n.LeftHandValue, n.RightHandValue, scope, (l, r) => new Coalesce(l, r));
            case BitwiseAnd n: return Binary(n, n.LeftHandValue, n.RightHandValue, scope, (l, r) => new BitwiseAnd(l, r));
            case BitwiseOr n: return Binary(n, n.LeftHandValue, n.RightHandValue, scope, (l, r) => new BitwiseOr(l, r));
            case BitwiseXor n: return Binary(n, n.LeftHandValue, n.RightHandValue, scope, (l, r) => new BitwiseXor(l, r));
            case ShiftLeft n: return Binary(n, n.LeftHandValue, n.RightHandValue, scope, (l, r) => new ShiftLeft(l, r));
            case ShiftRight n: return Binary(n, n.LeftHandValue, n.RightHandValue, scope, (l, r) => new ShiftRight(l, r));
            case ThrowStatement throwStatement: {
                var exception = Rewrite(throwStatement.Exception, scope);
                return ReferenceEquals(exception, throwStatement.Exception)
                    ? throwStatement
                    : new ThrowStatement(exception) { IsRethrow = throwStatement.IsRethrow };
            }
            case ThrowExpression throwExpression: {
                var value = Rewrite(throwExpression.Value, scope);
                return ReferenceEquals(value, throwExpression.Value)
                    ? throwExpression
                    : new ThrowExpression((Poly.AbstractSyntax.Nodes.Expression)value);
            }
            case StridedSetBits strided: {
                var array = Rewrite(strided.Array, scope);
                var start = Rewrite(strided.StartValue, scope);
                var step = Rewrite(strided.Step, scope);
                var limit = Rewrite(strided.Limit, scope);
                if (ReferenceEquals(array, strided.Array) && ReferenceEquals(start, strided.StartValue)
                    && ReferenceEquals(step, strided.Step) && ReferenceEquals(limit, strided.Limit))
                    return strided;
                return new StridedSetBits(array, start, step, limit);
            }
            case LabelDeclaration label: {
                var statement = Rewrite(label.Statement, scope);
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
        || (_types.TryGetValue(name, out var hookType)
            && (hookType.Methods ?? []).Any(method =>
                string.Equals(method.Name, SubscriptionHookFacts.HandlerMethodName, StringComparison.Ordinal)
                || string.Equals(method.Name, "Handle", StringComparison.Ordinal)));

    private Node RewriteInvoke(Invoke invoke, Scope scope) {
        ClassifiedInvoke? classified = null;
        if (invoke.Delegate is Member member) {
            if (member.Value is Parameter port
                && ModuleTypeName(port.TypeReference) is { } interfaceName
                && _portMethods.TryGetValue(interfaceName, out var interfaceMethods)
                && interfaceMethods.TryGetValue(member.MemberName, out var binding)) {
                classified = new ClassifiedInvoke(binding, null);
            }
            else {
                var receiverType = ResolveType(member.Value, scope, _types, _properties);
                if (receiverType is not null
                    && _methodsByType.TryGetValue(receiverType, out var methods)
                    && methods.TryGetValue(member.MemberName, out var candidates)
                    && candidates.Count > 0)
                    classified = new ClassifiedInvoke(null, new ModuleTarget(receiverType, member.MemberName));
            }
        }

        var delegateNode = Rewrite(invoke.Delegate, scope);
        var eventHook = invoke.Delegate is Member { MemberName: SubscriptionHookFacts.HandlerMethodName } eventMember
            && ResolveType(eventMember.Value, scope, _types, _properties) is { } eventType
            && IsAsyncSubscriptionInterface(eventType);
        if (classified?.Port is { } portBinding && delegateNode is Member portMember) {
            delegateNode = new Member(portMember.Value, portBinding.AsyncName);
        }
        else if (eventHook && delegateNode is Member eventMemberNode) {
            delegateNode = new Member(eventMemberNode.Value, SubscriptionHookFacts.HandlerMethodName);
        }
        var arguments = new List<Node>(invoke.Arguments.Length + 1);
        var argumentsSame = true;
        for (var i = 0; i < invoke.Arguments.Length; i++) {
            var argument = Rewrite(invoke.Arguments[i], scope);
            if (classified?.Port is { } keyedBinding
                && i < keyedBinding.NullableKeyArguments.Count
                && keyedBinding.NullableKeyArguments[i]
                && argument is not NullForgiving) {
                argument = new NullForgiving(argument);
            }
            arguments.Add(argument);
            argumentsSame &= ReferenceEquals(argument, invoke.Arguments[i]);
        }
        var awaitsAsyncCallee = classified?.Port is not null
            || eventHook
            || (classified?.Module is { } asyncTarget
                && _asyncMethods.Contains(new MethodKey(asyncTarget.TypeName, asyncTarget.MethodName)));
        if (awaitsAsyncCallee) {
            arguments.Add(new Variable(scope.CancellationTokenName ?? "ct"));
            argumentsSame = false;
        }
        var typeArguments = invoke.TypeArguments;
        List<Node>? rewrittenTypeArguments = null;
        for (var i = 0; i < typeArguments.Count; i++) {
            var rewritten = Rewrite(typeArguments[i], scope);
            if (ReferenceEquals(rewritten, typeArguments[i]))
                continue;
            rewrittenTypeArguments ??= [.. typeArguments];
            rewrittenTypeArguments[i] = rewritten;
        }
        var updated = invoke;
        if (!ReferenceEquals(delegateNode, invoke.Delegate) || !argumentsSame || rewrittenTypeArguments is not null) {
            updated = new Invoke(delegateNode, [.. arguments]);
            if (rewrittenTypeArguments is not null || typeArguments.Count > 0)
                updated = updated with { TypeArguments = rewrittenTypeArguments ?? typeArguments };
        }

        if (classified?.Port is not null || eventHook)
            return ConfiguredAwait(updated);
        if (classified?.Module is { } target
            && _asyncMethods.Contains(new MethodKey(target.TypeName, target.MethodName)))
            return ConfiguredAwait(updated);
        return updated;
    }

    private static Node ConfiguredAwait(Node awaitable) =>
        new Await(new Invoke(new Member(awaitable, "ConfigureAwait"), new Constant(false)));

    private IfStatement RewriteIf(IfStatement statement, Scope scope) {
        var condition = Rewrite(statement.Condition, scope);
        var then = Rewrite(statement.ThenBranch, scope);
        var otherwise = statement.ElseBranch is null ? null : Rewrite(statement.ElseBranch, scope);
        if (ReferenceEquals(condition, statement.Condition)
            && ReferenceEquals(then, statement.ThenBranch)
            && ReferenceEquals(otherwise, statement.ElseBranch))
            return statement;
        return new IfStatement(condition, then, otherwise);
    }

    private Node Binary(Node node, Node left, Node right, Scope scope, Func<Node, Node, Node> create) {
        var mappedLeft = Rewrite(left, scope);
        var mappedRight = Rewrite(right, scope);
        return ReferenceEquals(mappedLeft, left) && ReferenceEquals(mappedRight, right)
            ? node
            : create(mappedLeft, mappedRight);
    }

    private TryCatchFinally RewriteTry(TryCatchFinally statement, Scope scope) {
        var tryBlock = Rewrite(statement.TryBlock, scope);
        var finallyBlock = statement.FinallyBlock is null ? null : Rewrite(statement.FinallyBlock, scope);
        IReadOnlyList<CatchClause>? catches = statement.CatchClauses;
        if (statement.CatchClauses is not null) {
            List<CatchClause>? rewritten = null;
            for (var i = 0; i < statement.CatchClauses.Count; i++) {
                var clause = statement.CatchClauses[i];
                var exceptionType = clause.ExceptionType is null ? null : Rewrite(clause.ExceptionType, scope);
                var filter = clause.Filter is null ? null : Rewrite(clause.Filter, scope);
                var body = Rewrite(clause.Body, scope);
                IReadOnlyList<Node>? alsoCatches = clause.AlsoCatches;
                if (alsoCatches is not null) {
                    List<Node>? rewrittenAlso = null;
                    for (var j = 0; j < alsoCatches.Count; j++) {
                        var mapped = Rewrite(alsoCatches[j], scope);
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

    private SwitchStatement RewriteSwitch(SwitchStatement statement, Scope scope) {
        var value = Rewrite(statement.Value, scope);
        var defaultCase = statement.DefaultCase is null ? null : Rewrite(statement.DefaultCase, scope);
        List<SwitchCase>? cases = null;
        for (var i = 0; i < statement.Cases.Count; i++) {
            var item = statement.Cases[i];
            var pattern = Rewrite(item.Pattern, scope);
            var guard = item.Guard is null ? null : Rewrite(item.Guard, scope);
            var body = Rewrite(item.Body, scope);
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

    private SwitchExpression RewriteSwitchExpression(SwitchExpression expression, Scope scope) {
        var subject = Rewrite(expression.Subject, scope);
        var changed = !ReferenceEquals(subject, expression.Subject);
        var arms = new SwitchExpressionArm[expression.Arms.Count];
        for (var i = 0; i < arms.Length; i++) {
            var arm = expression.Arms[i];
            var pattern = (Pattern)RewritePattern(arm.Pattern, scope);
            var guard = arm.Guard is null ? null : Rewrite(arm.Guard, scope);
            var value = Rewrite(arm.Value, scope);
            var armSame = ReferenceEquals(pattern, arm.Pattern)
                && ReferenceEquals(guard, arm.Guard)
                && ReferenceEquals(value, arm.Value);
            changed |= !armSame;
            arms[i] = armSame ? arm : new SwitchExpressionArm(pattern, guard, value);
        }
        return changed ? new SwitchExpression(subject, arms) : expression;
    }

    private Node RewritePattern(Node pattern, Scope scope) => pattern switch {
        ConstantPattern constant => RewriteConstantPattern(constant, scope),
        RelationalPattern relational => RewriteRelationalPattern(relational, scope),
        TypePattern typePattern => RewriteTypePattern(typePattern, scope),
        LogicalPattern logical => RewriteLogicalPattern(logical, scope),
        PropertyPattern property => RewritePropertyPattern(property, scope),
        ListPattern list => RewriteListPattern(list, scope),
        _ => pattern,
    };

    private Pattern RewriteConstantPattern(ConstantPattern constant, Scope scope) {
        var value = Rewrite(constant.Value, scope);
        return ReferenceEquals(value, constant.Value) ? constant : new ConstantPattern(value);
    }

    private Pattern RewriteRelationalPattern(RelationalPattern relational, Scope scope) {
        var value = Rewrite(relational.Value, scope);
        return ReferenceEquals(value, relational.Value)
            ? relational
            : new RelationalPattern(relational.Operator, value);
    }

    private Pattern RewriteTypePattern(TypePattern typePattern, Scope scope) {
        var target = Rewrite(typePattern.TargetTypeReference, scope);
        return ReferenceEquals(target, typePattern.TargetTypeReference)
            ? typePattern
            : new TypePattern(target, typePattern.VariableName);
    }

    private Pattern RewriteLogicalPattern(LogicalPattern logical, Scope scope) {
        var left = (Pattern)RewritePattern(logical.Left, scope);
        var right = logical.Right is null ? null : (Pattern)RewritePattern(logical.Right, scope);
        if (ReferenceEquals(left, logical.Left) && ReferenceEquals(right, logical.Right))
            return logical;
        return new LogicalPattern(logical.Kind, left, right);
    }

    private Pattern RewritePropertyPattern(PropertyPattern property, Scope scope) {
        var target = property.TargetTypeReference is null ? null : Rewrite(property.TargetTypeReference, scope);
        List<PatternProperty>? properties = null;
        for (var i = 0; i < property.Properties.Count; i++) {
            var member = property.Properties[i];
            var pattern = (Pattern)RewritePattern(member.Pattern, scope);
            if (ReferenceEquals(pattern, member.Pattern))
                continue;
            properties ??= [.. property.Properties];
            properties[i] = new PatternProperty(member.Name, pattern);
        }
        if (ReferenceEquals(target, property.TargetTypeReference) && properties is null)
            return property;
        return new PropertyPattern(target, property.VariableName, properties ?? property.Properties);
    }

    private Pattern RewriteListPattern(ListPattern list, Scope scope) {
        var elements = new Pattern[list.Elements.Count];
        var same = true;
        for (var i = 0; i < elements.Length; i++) {
            elements[i] = (Pattern)RewritePattern(list.Elements[i], scope);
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
