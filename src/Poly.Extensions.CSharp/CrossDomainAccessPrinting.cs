using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Lowering;
using Poly.Interpretation.Analysis.Semantics;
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
    /// <summary>One direct-call access interface member referenced by a lowered module.</summary>
    public sealed record AccessMemberReference(string InterfaceName, string InterfaceMethodName);

    private sealed record PortBinding(string AsyncName, bool Mutates, IReadOnlyList<bool> NullableKeyArguments);
    private sealed record MethodKey(string TypeName, string MethodName);
    private sealed record ModuleTarget(string TypeName, string MethodName);

    private readonly Dictionary<string, Dictionary<string, PortBinding>> _portMethods;
    private readonly Dictionary<string, HashSet<string>> _methodNamesByType;
    private readonly AnalysisResult _moduleAnalysis;
    private readonly HashSet<MethodKey> _asyncMethods;
    private readonly HashSet<MethodKey> _mutatingMethods;
    private readonly IReadOnlySet<string> _asyncEventHandlerInterfaces;
    private readonly HashSet<AccessMemberReference> _referencedMembers;

    private CrossDomainAccessPlan(
        Dictionary<string, Dictionary<string, PortBinding>> portMethods,
        Dictionary<string, HashSet<string>> methodNamesByType,
        IReadOnlyList<TypeDefinitionNode> moduleTypes,
        AnalysisResult moduleAnalysis,
        HashSet<MethodKey> asyncMethods,
        HashSet<MethodKey> mutatingMethods,
        IReadOnlySet<string> asyncEventHandlerInterfaces,
        HashSet<AccessMemberReference> referencedMembers) {
        _portMethods = portMethods;
        _methodNamesByType = methodNamesByType;
        _moduleTypes = moduleTypes;
        _moduleAnalysis = moduleAnalysis;
        _asyncMethods = asyncMethods;
        _mutatingMethods = mutatingMethods;
        _asyncEventHandlerInterfaces = asyncEventHandlerInterfaces;
        _referencedMembers = referencedMembers;
    }

    /// <summary>Builds the plan for one domain and every module type definition lowered for it.</summary>
    public static CrossDomainAccessPlan Create(Domain domain, IReadOnlyList<TypeDefinitionNode> moduleTypes) =>
        Create(domain, moduleTypes, new HashSet<string>(StringComparer.Ordinal));

    /// <summary>
    /// Builds the plan, treating each named contract-event handler interface as async: its producer's
    /// dispatch awaits <c>HandleAsync</c>, and the interface gains that method. Interfaces not named
    /// keep the existing synchronous <c>Handle</c> dispatch.
    /// </summary>
    public static CrossDomainAccessPlan Create(
        Domain domain,
        IReadOnlyList<TypeDefinitionNode> moduleTypes,
        IReadOnlySet<string> asyncEventHandlerInterfaces) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(moduleTypes);
        ArgumentNullException.ThrowIfNull(asyncEventHandlerInterfaces);
        var moduleAnalysis = DomainSession.AnalyzeModule(moduleTypes, CSharpTypeSystem.Shared);
        return Create(domain, moduleTypes, asyncEventHandlerInterfaces, moduleAnalysis);
    }

    /// <summary>
    /// Builds the plan from the lowered module and its already-computed VM analysis. Every call and
    /// receiver type comes from that analysis metadata; the plan never re-infers module types.
    /// </summary>
    public static CrossDomainAccessPlan Create(
        Domain domain,
        IReadOnlyList<TypeDefinitionNode> moduleTypes,
        IReadOnlySet<string> asyncEventHandlerInterfaces,
        AnalysisResult moduleAnalysis) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(moduleTypes);
        ArgumentNullException.ThrowIfNull(asyncEventHandlerInterfaces);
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

        var edges = new Dictionary<MethodKey, HashSet<MethodKey>>();
        var directAsync = new HashSet<MethodKey>();
        var directMutation = new HashSet<MethodKey>();
        var referencedMembers = new HashSet<AccessMemberReference>();
        foreach (var type in moduleTypes) {
            foreach (var method in type.Methods ?? []) {
                if (method.Body is null)
                    continue;
                var key = new MethodKey(type.Name, method.Name);
                var methodEdges = new HashSet<MethodKey>();
                var portHit = false;
                var mutationHit = false;
                var pending = new Stack<Node>();
                pending.Push(method.Body);
                while (pending.Count > 0) {
                    var node = pending.Pop();
                    if (node is Invoke invoke && invoke.Delegate is Member member) {
                        if (member.MemberName == "Handle"
                            && resolveMemberType(member.Value) is { } eventInterface
                            && asyncEventHandlerInterfaces.Contains(eventInterface)) {
                            portHit = true;
                        }
                        if (ClassifyPort(member, out var portInterface) is { } port) {
                            portHit = true;
                            if (port.Mutates)
                                mutationHit = true;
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
                if (mutationHit)
                    directMutation.Add(key);
            }
        }

        var asyncMethods = Fixpoint(directAsync, edges);
        var mutatingMethods = Fixpoint(directMutation, edges);
        return new CrossDomainAccessPlan(
            portMethods, methodNamesByType, moduleTypes, moduleAnalysis, asyncMethods, mutatingMethods,
            asyncEventHandlerInterfaces, referencedMembers);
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

    /// <summary>
    /// True when the named action method can reach a non-read-only cross-domain invoke, directly or
    /// through local module calls.
    /// </summary>
    public bool ActionMayMutateAcrossDomain(string entityName, string actionName) =>
        _mutatingMethods.Contains(new MethodKey(entityName, actionName));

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
            && _asyncEventHandlerInterfaces.Contains(type.Name)
            && type.Methods is { Count: > 0 } handlerMethods) {
            var rewrittenHandlers = new List<MethodDefinitionNode>(handlerMethods);
            var added = false;
            foreach (var method in handlerMethods) {
                if (!string.Equals(method.Name, "Handle", StringComparison.Ordinal)
                    || rewrittenHandlers.Any(candidate => string.Equals(candidate.Name, "HandleAsync", StringComparison.Ordinal)))
                    continue;
                rewrittenHandlers.Add(new MethodDefinitionNode(
                    "HandleAsync",
                    WrapTask(method.ReturnType),
                    Parameters: AddCtParameter(method.Parameters)));
                added = true;
            }
            if (added)
                return type with { Methods = rewrittenHandlers };
        }
        if (type.Methods is not { Count: > 0 } methods)
            return type;
        var rewritten = new List<MethodDefinitionNode>(methods.Count);
        var typeChanged = false;
        foreach (var method in methods) {
            var key = new MethodKey(type.Name, method.Name);
            var isAsync = _asyncMethods.Contains(key);
            if (method.Body is null) {
                if (isAsync) {
                    rewritten.Add(method with {
                        Name = AsyncName(method.Name),
                        ReturnType = WrapTask(method.ReturnType),
                        Parameters = AddCtParameter(method.Parameters),
                        IsAsync = true,
                    });
                    typeChanged = true;
                }
                else {
                    rewritten.Add(method);
                }
                continue;
            }
            var body = Rewrite(method.Body);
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
                Parameters = isAsync ? AddCtParameter(method.Parameters) : method.Parameters,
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

    private Node Rewrite(Node node) {
        switch (node) {
            case Invoke invoke:
                return RewriteInvoke(invoke);
            case Block block: {
                var nodes = MapList(block.Nodes, child => Rewrite(child));
                return ReferenceEquals(nodes, block.Nodes) ? block : new Block(nodes, block.Variables);
            }
            case IfStatement ifStatement:
                return RewriteIf(ifStatement);
            case Return ret: {
                if (ret.Value is null)
                    return ret;
                var value = Rewrite(ret.Value);
                return ReferenceEquals(value, ret.Value) ? ret : new Return(value);
            }
            case Assignment assignment: {
                var destination = Rewrite(assignment.Destination);
                var value = Rewrite(assignment.Value);
                if (ReferenceEquals(destination, assignment.Destination) && ReferenceEquals(value, assignment.Value))
                    return assignment;
                return assignment with { Destination = destination, Value = value };
            }
            case Member member: {
                var value = Rewrite(member.Value);
                return ReferenceEquals(value, member.Value) ? member : new Member(value, member.MemberName);
            }
            case Await awaitNode: {
                var operand = Rewrite(awaitNode.Operand);
                return ReferenceEquals(operand, awaitNode.Operand) ? awaitNode : new Await(operand);
            }
            case NullForgiving forgiving: {
                var operand = Rewrite(forgiving.Operand);
                return ReferenceEquals(operand, forgiving.Operand) ? forgiving : new NullForgiving(operand);
            }
            case ForEachLoop loop: {
                var collection = Rewrite(loop.Collection);
                var body = Rewrite(loop.Body);
                var declaredType = loop.DeclaredType is null ? null : Rewrite(loop.DeclaredType);
                if (ReferenceEquals(collection, loop.Collection) && ReferenceEquals(body, loop.Body)
                    && ReferenceEquals(declaredType, loop.DeclaredType))
                    return loop;
                return new ForEachLoop(loop.LoopVariable, collection, body, loop.Label, declaredType);
            }
            case WhileLoop loop: {
                var condition = Rewrite(loop.Condition);
                var body = Rewrite(loop.Body);
                if (ReferenceEquals(condition, loop.Condition) && ReferenceEquals(body, loop.Body))
                    return loop;
                return new WhileLoop(condition, body, loop.Label);
            }
            case DoWhileLoop loop: {
                var body = Rewrite(loop.Body);
                var condition = Rewrite(loop.Condition);
                if (ReferenceEquals(body, loop.Body) && ReferenceEquals(condition, loop.Condition))
                    return loop;
                return new DoWhileLoop(body, condition, loop.Label);
            }
            case ForLoop loop: {
                var initializer = loop.Initializer is null ? null : Rewrite(loop.Initializer);
                var condition = loop.Condition is null ? null : Rewrite(loop.Condition);
                var increment = loop.Increment is null ? null : Rewrite(loop.Increment);
                var body = Rewrite(loop.Body);
                if (ReferenceEquals(initializer, loop.Initializer)
                    && ReferenceEquals(condition, loop.Condition)
                    && ReferenceEquals(increment, loop.Increment)
                    && ReferenceEquals(body, loop.Body))
                    return loop;
                return new ForLoop(initializer, condition, increment, body, loop.Label, loop.DeclaredVariables);
            }
            case UsingStatement usingStatement: {
                var resource = Rewrite(usingStatement.Resource);
                var body = Rewrite(usingStatement.Body);
                if (ReferenceEquals(resource, usingStatement.Resource) && ReferenceEquals(body, usingStatement.Body))
                    return usingStatement;
                return new UsingStatement(resource, body);
            }
            case TryCatchFinally tryCatch:
                return RewriteTry(tryCatch);
            case SwitchStatement switchStatement:
                return RewriteSwitch(switchStatement);
            case Conditional conditional: {
                var condition = Rewrite(conditional.Condition);
                var ifTrue = Rewrite(conditional.IfTrue);
                var ifFalse = Rewrite(conditional.IfFalse);
                if (ReferenceEquals(condition, conditional.Condition)
                    && ReferenceEquals(ifTrue, conditional.IfTrue)
                    && ReferenceEquals(ifFalse, conditional.IfFalse))
                    return conditional;
                return new Conditional(condition, ifTrue, ifFalse);
            }
            case SwitchExpression switchExpression:
                return RewriteSwitchExpression(switchExpression);
            case Lambda lambda: {
                var body = Rewrite(lambda.Body);
                return ReferenceEquals(body, lambda.Body) ? lambda : lambda with { Body = body };
            }
            case TypeCast cast: {
                var operand = Rewrite(cast.Operand);
                var target = Rewrite(cast.TargetTypeReference);
                if (ReferenceEquals(operand, cast.Operand) && ReferenceEquals(target, cast.TargetTypeReference))
                    return cast;
                return new TypeCast(operand, target, cast.IsChecked);
            }
            case New n: {
                var type = Rewrite(n.Type);
                var arguments = MapList(n.Arguments, argument => Rewrite(argument));
                if (ReferenceEquals(type, n.Type) && ReferenceEquals(arguments, n.Arguments))
                    return n;
                return new New(type, [.. arguments]);
            }
            case TargetTypedNew n: {
                var arguments = MapList(n.Arguments, argument => Rewrite(argument));
                return ReferenceEquals(arguments, n.Arguments) ? n : new TargetTypedNew([.. arguments]);
            }
            case CollectionExpression expression: {
                var changed = false;
                var elements = new CollectionElement[expression.Elements.Count];
                for (var i = 0; i < elements.Length; i++) {
                    var element = expression.Elements[i];
                    var value = Rewrite(element.Value);
                    if (!ReferenceEquals(value, element.Value))
                        changed = true;
                    elements[i] = ReferenceEquals(value, element.Value) ? element : element with { Value = value };
                }
                return changed ? new CollectionExpression(elements) : expression;
            }
            case WithExpression withExpression: {
                var target = Rewrite(withExpression.Target);
                var changed = !ReferenceEquals(target, withExpression.Target);
                var assignments = new WithMemberAssignment[withExpression.Assignments.Count];
                for (var i = 0; i < assignments.Length; i++) {
                    var assignment = withExpression.Assignments[i];
                    var value = Rewrite(assignment.Value);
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
                    holes[i] = (Expression)Rewrite(interpolated.Holes[i]);
                    changed |= !ReferenceEquals(holes[i], interpolated.Holes[i]);
                }
                return changed ? new InterpolatedString(interpolated.Literals, holes) : interpolated;
            }
            case IndexAccess index: {
                var value = Rewrite(index.Value);
                var arguments = MapList(index.Arguments, argument => Rewrite(argument));
                if (ReferenceEquals(value, index.Value) && ReferenceEquals(arguments, index.Arguments))
                    return index;
                return new IndexAccess(value, [.. arguments]);
            }
            case IsPattern isPattern: {
                var operand = Rewrite(isPattern.Operand);
                var pattern = (Pattern)RewritePattern(isPattern.Pattern);
                if (ReferenceEquals(operand, isPattern.Operand) && ReferenceEquals(pattern, isPattern.Pattern))
                    return isPattern;
                return new IsPattern(operand, pattern);
            }
            case TypeAs typeAs: {
                var operand = Rewrite(typeAs.Operand);
                var target = Rewrite(typeAs.TargetTypeReference);
                if (ReferenceEquals(operand, typeAs.Operand) && ReferenceEquals(target, typeAs.TargetTypeReference))
                    return typeAs;
                return new TypeAs(operand, target);
            }
            case TypeIs typeIs: {
                var operand = Rewrite(typeIs.Operand);
                var target = Rewrite(typeIs.TargetTypeReference);
                if (ReferenceEquals(operand, typeIs.Operand) && ReferenceEquals(target, typeIs.TargetTypeReference))
                    return typeIs;
                return new TypeIs(operand, target) { VariableName = typeIs.VariableName };
            }
            case Poly.AbstractSyntax.Nodes.Not n: {
                var value = Rewrite(n.Value);
                return ReferenceEquals(value, n.Value) ? n : new Poly.AbstractSyntax.Nodes.Not(value);
            }
            case BitwiseNot n: {
                var operand = Rewrite(n.Operand);
                return ReferenceEquals(operand, n.Operand) ? n : new BitwiseNot(operand);
            }
            case UnaryMinus n: {
                var operand = Rewrite(n.Operand);
                return ReferenceEquals(operand, n.Operand) ? n : new UnaryMinus(operand);
            }
            case PopCount n: {
                var operand = Rewrite(n.Operand);
                return ReferenceEquals(operand, n.Operand) ? n : new PopCount(operand);
            }
            case Equal n: return Binary(n, n.LeftHandValue, n.RightHandValue, (l, r) => new Equal(l, r));
            case NotEqual n: return Binary(n, n.LeftHandValue, n.RightHandValue, (l, r) => new NotEqual(l, r));
            case LessThan n: return Binary(n, n.LeftHandValue, n.RightHandValue, (l, r) => new LessThan(l, r));
            case LessThanOrEqual n: return Binary(n, n.LeftHandValue, n.RightHandValue, (l, r) => new LessThanOrEqual(l, r));
            case GreaterThan n: return Binary(n, n.LeftHandValue, n.RightHandValue, (l, r) => new GreaterThan(l, r));
            case GreaterThanOrEqual n: return Binary(n, n.LeftHandValue, n.RightHandValue, (l, r) => new GreaterThanOrEqual(l, r));
            case Poly.AbstractSyntax.Nodes.Add n: return Binary(n, n.LeftHandValue, n.RightHandValue, (l, r) => new Poly.AbstractSyntax.Nodes.Add(l, r));
            case Poly.AbstractSyntax.Nodes.Subtract n: return Binary(n, n.LeftHandValue, n.RightHandValue, (l, r) => new Poly.AbstractSyntax.Nodes.Subtract(l, r));
            case Poly.AbstractSyntax.Nodes.Multiply n: return Binary(n, n.LeftHandValue, n.RightHandValue, (l, r) => new Poly.AbstractSyntax.Nodes.Multiply(l, r));
            case Poly.AbstractSyntax.Nodes.Divide n: return Binary(n, n.LeftHandValue, n.RightHandValue, (l, r) => new Poly.AbstractSyntax.Nodes.Divide(l, r));
            case Poly.AbstractSyntax.Nodes.Modulo n: return Binary(n, n.LeftHandValue, n.RightHandValue, (l, r) => new Poly.AbstractSyntax.Nodes.Modulo(l, r));
            case Poly.AbstractSyntax.Nodes.And n: return Binary(n, n.LeftHandValue, n.RightHandValue, (l, r) => new Poly.AbstractSyntax.Nodes.And(l, r));
            case Poly.AbstractSyntax.Nodes.Or n: return Binary(n, n.LeftHandValue, n.RightHandValue, (l, r) => new Poly.AbstractSyntax.Nodes.Or(l, r));
            case Coalesce n: return Binary(n, n.LeftHandValue, n.RightHandValue, (l, r) => new Coalesce(l, r));
            case BitwiseAnd n: return Binary(n, n.LeftHandValue, n.RightHandValue, (l, r) => new BitwiseAnd(l, r));
            case BitwiseOr n: return Binary(n, n.LeftHandValue, n.RightHandValue, (l, r) => new BitwiseOr(l, r));
            case BitwiseXor n: return Binary(n, n.LeftHandValue, n.RightHandValue, (l, r) => new BitwiseXor(l, r));
            case ShiftLeft n: return Binary(n, n.LeftHandValue, n.RightHandValue, (l, r) => new ShiftLeft(l, r));
            case ShiftRight n: return Binary(n, n.LeftHandValue, n.RightHandValue, (l, r) => new ShiftRight(l, r));
            case ThrowStatement throwStatement: {
                var exception = Rewrite(throwStatement.Exception);
                return ReferenceEquals(exception, throwStatement.Exception)
                    ? throwStatement
                    : new ThrowStatement(exception) { IsRethrow = throwStatement.IsRethrow };
            }
            case ThrowExpression throwExpression: {
                var value = Rewrite(throwExpression.Value);
                return ReferenceEquals(value, throwExpression.Value)
                    ? throwExpression
                    : new ThrowExpression((Poly.AbstractSyntax.Nodes.Expression)value);
            }
            case StridedSetBits strided: {
                var array = Rewrite(strided.Array);
                var start = Rewrite(strided.StartValue);
                var step = Rewrite(strided.Step);
                var limit = Rewrite(strided.Limit);
                if (ReferenceEquals(array, strided.Array) && ReferenceEquals(start, strided.StartValue)
                    && ReferenceEquals(step, strided.Step) && ReferenceEquals(limit, strided.Limit))
                    return strided;
                return new StridedSetBits(array, start, step, limit);
            }
            case LabelDeclaration label: {
                var statement = Rewrite(label.Statement);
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

    private Node RewriteInvoke(Invoke invoke) {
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

        var delegateNode = Rewrite(invoke.Delegate);
        var eventHook = invoke.Delegate is Member { MemberName: "Handle" } eventMember
            && (_moduleAnalysis.GetResolvedType(eventMember.Value)?.Name
                ?? ModuleTypeName(eventMember.Value is Parameter ep ? ep.TypeReference : null)) is { } eventType
            && _asyncEventHandlerInterfaces.Contains(eventType);
        if (portBinding is not null && delegateNode is Member portMember) {
            delegateNode = new Member(portMember.Value, portBinding.AsyncName);
        }
        else if (eventHook && delegateNode is Member eventMemberNode) {
            delegateNode = new Member(eventMemberNode.Value, "HandleAsync");
        }
        var moduleIsAsync = moduleTarget is { } target
            && _asyncMethods.Contains(new MethodKey(target.TypeName, target.MethodName));
        if (moduleIsAsync && delegateNode is Member moduleMember)
            delegateNode = new Member(moduleMember.Value, CrossDomainPorts.AsyncName(moduleMember.MemberName));
        var rewriteArgsCount = invoke.Arguments.Length + ((portBinding is not null || moduleIsAsync) ? 1 : 0);
        var arguments = new Node[rewriteArgsCount];
        var argumentsSame = invoke.Arguments.Length == rewriteArgsCount;
        for (var i = 0; i < invoke.Arguments.Length; i++) {
            arguments[i] = Rewrite(invoke.Arguments[i]);
            if (portBinding is { } keyedBinding
                && i < keyedBinding.NullableKeyArguments.Count
                && keyedBinding.NullableKeyArguments[i]
                && arguments[i] is not NullForgiving) {
                arguments[i] = new NullForgiving(arguments[i]);
            }
            argumentsSame &= ReferenceEquals(arguments[i], invoke.Arguments[i]);
        }
        if (portBinding is not null || moduleIsAsync)
            arguments[^1] = new Variable("ct");
        var typeArguments = invoke.TypeArguments;
        List<Node>? rewrittenTypeArguments = null;
        for (var i = 0; i < typeArguments.Count; i++) {
            var rewritten = Rewrite(typeArguments[i]);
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

        if (portBinding is not null || eventHook || moduleIsAsync)
            return ConfiguredAwait(updated);
        return updated;
    }

    private static Node ConfiguredAwait(Node awaitable) =>
        new Await(new Invoke(new Member(awaitable, "ConfigureAwait"), new Constant(false)));

    private IfStatement RewriteIf(IfStatement statement) {
        var condition = Rewrite(statement.Condition);
        var then = Rewrite(statement.ThenBranch);
        var otherwise = statement.ElseBranch is null ? null : Rewrite(statement.ElseBranch);
        if (ReferenceEquals(condition, statement.Condition)
            && ReferenceEquals(then, statement.ThenBranch)
            && ReferenceEquals(otherwise, statement.ElseBranch))
            return statement;
        return new IfStatement(condition, then, otherwise);
    }

    private Node Binary(Node node, Node left, Node right, Func<Node, Node, Node> create) {
        var mappedLeft = Rewrite(left);
        var mappedRight = Rewrite(right);
        return ReferenceEquals(mappedLeft, left) && ReferenceEquals(mappedRight, right)
            ? node
            : create(mappedLeft, mappedRight);
    }

    private TryCatchFinally RewriteTry(TryCatchFinally statement) {
        var tryBlock = Rewrite(statement.TryBlock);
        var finallyBlock = statement.FinallyBlock is null ? null : Rewrite(statement.FinallyBlock);
        IReadOnlyList<CatchClause>? catches = statement.CatchClauses;
        if (statement.CatchClauses is not null) {
            List<CatchClause>? rewritten = null;
            for (var i = 0; i < statement.CatchClauses.Count; i++) {
                var clause = statement.CatchClauses[i];
                var exceptionType = clause.ExceptionType is null ? null : Rewrite(clause.ExceptionType);
                var filter = clause.Filter is null ? null : Rewrite(clause.Filter);
                var body = Rewrite(clause.Body);
                IReadOnlyList<Node>? alsoCatches = clause.AlsoCatches;
                if (alsoCatches is not null) {
                    List<Node>? rewrittenAlso = null;
                    for (var j = 0; j < alsoCatches.Count; j++) {
                        var mapped = Rewrite(alsoCatches[j]);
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

    private SwitchStatement RewriteSwitch(SwitchStatement statement) {
        var value = Rewrite(statement.Value);
        var defaultCase = statement.DefaultCase is null ? null : Rewrite(statement.DefaultCase);
        List<SwitchCase>? cases = null;
        for (var i = 0; i < statement.Cases.Count; i++) {
            var item = statement.Cases[i];
            var pattern = Rewrite(item.Pattern);
            var guard = item.Guard is null ? null : Rewrite(item.Guard);
            var body = Rewrite(item.Body);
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

    private SwitchExpression RewriteSwitchExpression(SwitchExpression expression) {
        var subject = Rewrite(expression.Subject);
        var changed = !ReferenceEquals(subject, expression.Subject);
        var arms = new SwitchExpressionArm[expression.Arms.Count];
        for (var i = 0; i < arms.Length; i++) {
            var arm = expression.Arms[i];
            var pattern = (Pattern)RewritePattern(arm.Pattern);
            var guard = arm.Guard is null ? null : Rewrite(arm.Guard);
            var value = Rewrite(arm.Value);
            var armSame = ReferenceEquals(pattern, arm.Pattern)
                && ReferenceEquals(guard, arm.Guard)
                && ReferenceEquals(value, arm.Value);
            changed |= !armSame;
            arms[i] = armSame ? arm : new SwitchExpressionArm(pattern, guard, value);
        }
        return changed ? new SwitchExpression(subject, arms) : expression;
    }

    private Node RewritePattern(Node pattern) => pattern switch {
        ConstantPattern constant => RewriteConstantPattern(constant),
        RelationalPattern relational => RewriteRelationalPattern(relational),
        TypePattern typePattern => RewriteTypePattern(typePattern),
        LogicalPattern logical => RewriteLogicalPattern(logical),
        PropertyPattern property => RewritePropertyPattern(property),
        ListPattern list => RewriteListPattern(list),
        _ => pattern,
    };

    private Pattern RewriteConstantPattern(ConstantPattern constant) {
        var value = Rewrite(constant.Value);
        return ReferenceEquals(value, constant.Value) ? constant : new ConstantPattern(value);
    }

    private Pattern RewriteRelationalPattern(RelationalPattern relational) {
        var value = Rewrite(relational.Value);
        return ReferenceEquals(value, relational.Value)
            ? relational
            : new RelationalPattern(relational.Operator, value);
    }

    private Pattern RewriteTypePattern(TypePattern typePattern) {
        var target = Rewrite(typePattern.TargetTypeReference);
        return ReferenceEquals(target, typePattern.TargetTypeReference)
            ? typePattern
            : new TypePattern(target, typePattern.VariableName);
    }

    private Pattern RewriteLogicalPattern(LogicalPattern logical) {
        var left = (Pattern)RewritePattern(logical.Left);
        var right = logical.Right is null ? null : (Pattern)RewritePattern(logical.Right);
        if (ReferenceEquals(left, logical.Left) && ReferenceEquals(right, logical.Right))
            return logical;
        return new LogicalPattern(logical.Kind, left, right);
    }

    private Pattern RewritePropertyPattern(PropertyPattern property) {
        var target = property.TargetTypeReference is null ? null : Rewrite(property.TargetTypeReference);
        List<PatternProperty>? properties = null;
        for (var i = 0; i < property.Properties.Count; i++) {
            var member = property.Properties[i];
            var pattern = (Pattern)RewritePattern(member.Pattern);
            if (ReferenceEquals(pattern, member.Pattern))
                continue;
            properties ??= [.. property.Properties];
            properties[i] = new PatternProperty(member.Name, pattern);
        }
        if (ReferenceEquals(target, property.TargetTypeReference) && properties is null)
            return property;
        return new PropertyPattern(target, property.VariableName, properties ?? property.Properties);
    }

    private Pattern RewriteListPattern(ListPattern list) {
        var elements = new Pattern[list.Elements.Count];
        var same = true;
        for (var i = 0; i < elements.Length; i++) {
            elements[i] = (Pattern)RewritePattern(list.Elements[i]);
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
