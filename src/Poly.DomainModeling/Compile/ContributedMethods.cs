using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Compile;

/// <summary>
/// Injects parameters and statements produced by compiling a constraint, then
/// threads those parameters through callers. An empty contribution list returns
/// the same module instance.
/// </summary>
internal static class ContributedMethods {
    internal sealed class AppliedModule {
        public AppliedModule(
            IReadOnlyList<TypeDefinitionNode> module,
            IReadOnlyList<(Node From, Node To)> replacedBodies) {
            Module = module;
            ReplacedBodies = replacedBodies;
        }

        public IReadOnlyList<TypeDefinitionNode> Module { get; }

        /// <summary>Method bodies replaced while threading. Shared caches still hold <c>From</c>.</summary>
        public IReadOnlyList<(Node From, Node To)> ReplacedBodies { get; }
    }

    private readonly record struct MethodRef(int TypeIndex, int MethodIndex);

    private sealed class Slot {
        public required string LibraryId { get; init; }
        public required string Name { get; init; }
        public required Node Type { get; init; }
    }

    public static AppliedModule Apply(
        IReadOnlyList<TypeDefinitionNode> module,
        IReadOnlyList<MethodContribution> contributions) {
        if (contributions.Count == 0)
            return new AppliedModule(module, []);

        // Parallel to module. Two types may share a name (open and closed DomainResult).
        var methods = new List<List<MethodDefinitionNode>>(module.Count);
        foreach (var type in module)
            methods.Add(type.Methods is null ? [] : [.. type.Methods]);

        var threaded = new Dictionary<(int TypeIndex, string Method), List<Slot>>();
        var threadedMethods = new HashSet<string>(StringComparer.Ordinal);
        var replaced = new List<(Node From, Node To)>();
        Install(module, contributions, methods, threaded, threadedMethods, replaced);

        var methodCount = 0;
        foreach (var list in methods)
            methodCount += list.Count;
        var guard = 0;
        var max = methodCount + 2;
        bool changed;
        do {
            changed = false;
            if (++guard > max)
                throw new InvalidOperationException(
                    "Contributed parameter threading did not settle.");
            for (var typeIndex = 0; typeIndex < methods.Count; typeIndex++) {
                var list = methods[typeIndex];
                for (var i = 0; i < list.Count; i++) {
                    var method = list[i];
                    var next = ThreadInto(
                        module, typeIndex, method, methods, threaded, threadedMethods, out var originBody);
                    if (ReferenceEquals(next, method))
                        continue;
                    if (originBody is not null && next.Body is not null)
                        Remember(replaced, originBody, next.Body);
                    list[i] = next;
                    changed = true;
                }
            }
        } while (changed);

        for (var typeIndex = 0; typeIndex < module.Count; typeIndex++)
            RejectConstructorCalls(module, typeIndex, methods, threaded, threadedMethods);

        var result = new List<TypeDefinitionNode>(module.Count);
        for (var i = 0; i < module.Count; i++) {
            var type = module[i];
            var list = methods[i];
            result.Add(Unchanged(type.Methods, list) ? type : type with { Methods = list });
        }
        return new AppliedModule(result, replaced);
    }

    private static void Install(
        IReadOnlyList<TypeDefinitionNode> module,
        IReadOnlyList<MethodContribution> contributions,
        List<List<MethodDefinitionNode>> methods,
        Dictionary<(int TypeIndex, string Method), List<Slot>> threaded,
        HashSet<string> threadedMethods,
        List<(Node From, Node To)> replaced) {
        // Library id is the one retained sort: libraries are not declared members. Each
        // contribution writes only its own type's list, so the stable sort keeps
        // declaration order within a library.
        foreach (var contribution in contributions.OrderBy(c => c.LibraryId, StringComparer.Ordinal)) {
            var typeIndex = RequireType(module, contribution);
            var list = methods[typeIndex];
            var index = IndexOf(list, contribution.MethodName);
            MethodDefinitionNode method;
            if (contribution.NewMethod is not null) {
                if (index >= 0)
                    throw new InvalidOperationException(
                        $"Library '{contribution.LibraryId}' contributed new method {contribution.TargetTypeName}.{contribution.MethodName}, which already exists.");
                method = contribution.NewMethod;
                method = AppendDeclared(method, contribution);
                method = Place(method, contribution);
                list.Add(method);
            }
            else {
                if (index < 0)
                    throw new InvalidOperationException(
                        $"Library '{contribution.LibraryId}' contributed to {contribution.TargetTypeName}.{contribution.MethodName}, which is not in the module.");
                var previous = list[index];
                method = AppendDeclared(previous, contribution);
                method = Place(method, contribution);
                list[index] = method;
                if (previous.Body is not null && method.Body is not null)
                    Remember(replaced, previous.Body, method.Body);
            }

            foreach (var parameter in contribution.Parameters) {
                if (!parameter.ThreadToCallers)
                    continue;
                AddSlot(threaded, threadedMethods, typeIndex, contribution.MethodName,
                    new Slot {
                        LibraryId = contribution.LibraryId,
                        Name = parameter.Name,
                        Type = parameter.Type
                    });
            }
        }
    }

    private static MethodDefinitionNode AppendDeclared(MethodDefinitionNode method, MethodContribution contribution) {
        var current = method.Parameters ?? [];
        List<Parameter>? added = null;
        foreach (var parameter in contribution.Parameters) {
            var existing = current.FirstOrDefault(p => string.Equals(p.Name, parameter.Name, StringComparison.Ordinal))
                ?? added?.FirstOrDefault(p => string.Equals(p.Name, parameter.Name, StringComparison.Ordinal));
            if (existing is not null) {
                if (!string.Equals(existing.TypeReference?.ToString(), parameter.Type.ToString(), StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"Implied parameter '{parameter.Name}' on {contribution.TargetTypeName}.{method.Name} is required as two types ({contribution.Provenance}).");
                continue;
            }
            added ??= [];
            added.Add(new Parameter(parameter.Name, parameter.Type));
        }
        if (added is null)
            return method;
        var parameters = current.ToList();
        parameters.InsertRange(FirstOptional(current), added);
        return method with { Parameters = parameters };
    }

    /// <summary>
    /// Contributed parameters go before the first optional parameter: a required
    /// parameter may not follow a defaulted one.
    /// </summary>
    private static int FirstOptional(IReadOnlyList<Parameter> parameters) {
        for (var i = 0; i < parameters.Count; i++) {
            if (parameters[i].DefaultValue is not null)
                return i;
        }
        return parameters.Count;
    }

    private static MethodDefinitionNode Place(MethodDefinitionNode method, MethodContribution contribution) =>
        contribution.Placement switch {
            ContributionPlacement.Start => Prepend(method, contribution.Statements),
            ContributionPlacement.BeforeConstruction => InsertBeforeConstruction(method, contribution.Statements),
            ContributionPlacement.BeforeReturn => InsertBeforeReturn(method, contribution.Statements),
            _ => throw new InvalidOperationException(
                $"Unknown contribution placement {contribution.Placement}.")
        };

    /// <summary>
    /// Constraint guards run with the checks already in the method, before the
    /// value is constructed. A method that does not construct receives them at
    /// the start, so the constraint fails before the method continues.
    /// </summary>
    private static MethodDefinitionNode InsertBeforeConstruction(
        MethodDefinitionNode method, IReadOnlyList<Node>? statements) {
        if (statements is null || statements.Count == 0)
            return method;
        if (method.Body is not Block block)
            return Prepend(method, statements);
        var nodes = block.Nodes.ToList();
        var index = -1;
        for (var i = 0; i < nodes.Count; i++) {
            if (ContainsNew(nodes[i])) {
                index = i;
                break;
            }
        }
        if (index < 0)
            nodes.InsertRange(0, statements);
        else
            nodes.InsertRange(index, statements);
        return method with { Body = new Block(nodes, block.Variables) };
    }

    private static bool ContainsNew(Node node) {
        if (node is New)
            return true;
        foreach (var child in node.Children) {
            if (ContainsNew(child))
                return true;
        }
        return false;
    }

    /// <summary>
    /// After-construction statements run before the method's final return, so a
    /// created value is recorded only once it exists. A method with no return
    /// fails closed rather than dropping the contribution.
    /// </summary>
    private static MethodDefinitionNode InsertBeforeReturn(
        MethodDefinitionNode method, IReadOnlyList<Node>? statements) {
        if (statements is null || statements.Count == 0)
            return method;
        if (method.Body is not Block block)
            throw new InvalidOperationException(
                $"Cannot place a post-construction contribution on {method.Name}: the body is not a block.");
        var nodes = block.Nodes.ToList();
        var returns = 0;
        var index = -1;
        for (var i = nodes.Count - 1; i >= 0; i--) {
            if (nodes[i] is Return) {
                returns++;
                if (index < 0)
                    index = i;
            }
        }
        if (index < 0)
            throw new InvalidOperationException(
                $"Cannot place a post-construction contribution on {method.Name}: the body has no return.");
        if (returns > 1)
            throw new InvalidOperationException(
                $"Cannot place a post-construction contribution on {method.Name}: the body has {returns} top-level returns.");
        nodes.InsertRange(index, statements);
        return method with { Body = new Block(nodes, block.Variables) };
    }

    private static MethodDefinitionNode Prepend(MethodDefinitionNode method, IReadOnlyList<Node>? statements) {
        if (statements is null || statements.Count == 0)
            return method;
        if (method.Body is Block block)
            return method with { Body = new Block([.. statements, .. block.Nodes], block.Variables) };
        if (method.Body is null)
            return method with { Body = new Block(statements) };
        return method with { Body = new Block([.. statements, method.Body]) };
    }

    private static MethodDefinitionNode ThreadInto(
        IReadOnlyList<TypeDefinitionNode> module,
        int typeIndex,
        MethodDefinitionNode method,
        List<List<MethodDefinitionNode>> methods,
        Dictionary<(int TypeIndex, string Method), List<Slot>> threaded,
        HashSet<string> threadedMethods,
        out Node? originBody) {
        originBody = method.Body;
        var signature = method.Parameters is null ? new List<Parameter>() : [.. method.Parameters];
        var needed = new Dictionary<string, Slot>(StringComparer.Ordinal);
        if (method.Body is not null)
            Collect(method.Body, typeIndex, method.Name, signature, module, methods, threaded, threadedMethods, needed);
        if (needed.Count == 0 && (method.Body is null || !ContainsShort(
                method.Body, typeIndex, method.Name, module, methods, threaded, threadedMethods)))
            return method;

        var ordered = needed.Values
            .OrderBy(s => s.LibraryId, StringComparer.Ordinal)
            .ThenBy(s => s.Name, StringComparer.Ordinal)
            .ToList();
        var insertAt = FirstOptional(signature);
        foreach (var slot in ordered) {
            signature.Insert(insertAt++, new Parameter(slot.Name, slot.Type));
            AddSlot(threaded, threadedMethods, typeIndex, method.Name, slot);
        }

        var body = method.Body is null
            ? null
            : Rewrite(method.Body, typeIndex, method.Name, signature, module, methods, threaded, threadedMethods);
        return method with { Parameters = signature, Body = body };
    }

    private static void Collect(
        Node node,
        int enclosing,
        string enclosingMethod,
        List<Parameter> signature,
        IReadOnlyList<TypeDefinitionNode> module,
        List<List<MethodDefinitionNode>> methods,
        Dictionary<(int TypeIndex, string Method), List<Slot>> threaded,
        HashSet<string> threadedMethods,
        Dictionary<string, Slot> needed) {
        if (node is Invoke invoke) {
            foreach (var (_, slot) in Missing(invoke, enclosing, enclosingMethod, module, methods, threaded, threadedMethods)) {
                if (signature.Any(p => string.Equals(p.Name, slot.Name, StringComparison.Ordinal)))
                    continue;
                if (needed.TryGetValue(slot.Name, out var prior)
                    && !string.Equals(prior.Type.ToString(), slot.Type.ToString(), StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"Contributed parameter '{slot.Name}' on {module[enclosing].Name}.{enclosingMethod} is required as two types.");
                needed.TryAdd(slot.Name, slot);
            }
        }
        foreach (var child in node.Children) {
            Collect(child, enclosing, enclosingMethod, signature, module, methods, threaded, threadedMethods, needed);
        }
    }

    private static bool ContainsShort(
        Node node,
        int enclosing,
        string enclosingMethod,
        IReadOnlyList<TypeDefinitionNode> module,
        List<List<MethodDefinitionNode>> methods,
        Dictionary<(int TypeIndex, string Method), List<Slot>> threaded,
        HashSet<string> threadedMethods) {
        if (node is Invoke invoke
            && Missing(invoke, enclosing, enclosingMethod, module, methods, threaded, threadedMethods).Count > 0)
            return true;
        foreach (var child in node.Children) {
            if (ContainsShort(
                    child, enclosing, enclosingMethod, module, methods, threaded, threadedMethods))
                return true;
        }
        return false;
    }

    private static List<(int Index, Slot Slot)> Missing(
        Invoke invoke,
        int enclosing,
        string enclosingMethod,
        IReadOnlyList<TypeDefinitionNode> module,
        List<List<MethodDefinitionNode>> methods,
        Dictionary<(int TypeIndex, string Method), List<Slot>> threaded,
        HashSet<string> threadedMethods) {
        if (invoke.Delegate is not Member member)
            return [];

        List<MethodRef> hits;
        string typeName;
        if (member.Value is ThisReference) {
            typeName = module[enclosing].Name;
            hits = MethodsNamed(methods, enclosing, member.MemberName);
        }
        else {
            string? resolved = member.Value switch {
                // The CLR host's primitive types (`string`, `int`, `object`) are never module types: nothing threads
                // through them (#998 T8: the host's own table, not what a definition answers about itself).
                TypeDefinitionReference primitive when Poly.Introspection.CommonLanguageRuntime.ClrBuiltInRules.IsPrimitive(primitive.TypeDefinition) => null,
                NamedTypeReference named => named.TypeName,
                TypeReference type => type.TypeName,
                // A field or property of `this` (`this._items.Add(item)` in __Restore, #934) has the type the
                // enclosing type declares for it; a call through it threads only when that type is a module type.
                Member { Value: ThisReference } own => ReceiverTypeName(DeclaredType(module[enclosing], own.MemberName)),
                // A cast names its receiver's type (`((IList)this._items).Clear()` in __Restore).
                TypeCast cast => ReceiverTypeName(cast.TargetTypeReference),
                // A method parameter has its signature type (`db.Record(...)` in __BodyOfCreate, #1519): a call on a
                // parameter of a non-module type (such as the storage port) cannot thread a module action of that name.
                Parameter parameter => ParameterTypeName(methods, enclosing, enclosingMethod, parameter),
                _ => BoundVariableType(member.Value, enclosing, enclosingMethod, module, methods)
            };
            if (resolved is "")
                return [];
            if (resolved is null) {
                if (member.Value is Variable createdLocal
                    && threadedMethods.Contains(member.MemberName)
                    && NewLocalType(methods, enclosing, enclosingMethod, createdLocal.Name) is { } createdType
                    && ThreadsOnlyActor(threaded, member.MemberName)) {
                    resolved = createdType;
                    hits = FindMethods(module, methods, resolved, member.MemberName);
                    if (hits.Count == 0)
                        return [];
                    typeName = resolved;
                    goto resolvedReceiver;
                }
                if (threadedMethods.Contains(member.MemberName))
                    throw new InvalidOperationException(
                        $"Cannot thread '{member.MemberName}' through {member.Value.GetType().Name} in {module[enclosing].Name}.{enclosingMethod}.");
                return [];
            }
            typeName = resolved;
            hits = FindMethods(module, methods, typeName, member.MemberName);
        resolvedReceiver:;
        }

        if (hits.Count == 0)
            return [];
        if (hits.Count > 1) {
            foreach (var hit in hits) {
                if (threaded.ContainsKey((hit.TypeIndex, member.MemberName)))
                    throw new InvalidOperationException(
                        $"Call to {typeName}.{member.MemberName} from {module[enclosing].Name}.{enclosingMethod} matches more than one type.");
            }
            return [];
        }

        var typeIndex = hits[0].TypeIndex;
        var callee = methods[typeIndex][hits[0].MethodIndex];
        var parameters = callee.Parameters ?? [];
        if (!threaded.TryGetValue((typeIndex, member.MemberName), out var slots))
            return [];

        var missing = new List<(int Index, Slot Slot)>();
        foreach (var slot in slots) {
            var index = -1;
            for (var i = 0; i < parameters.Count; i++) {
                if (string.Equals(parameters[i].Name, slot.Name, StringComparison.Ordinal)) {
                    index = i;
                    break;
                }
            }
            if (index < 0)
                throw new InvalidOperationException(
                    $"Contributed parameter '{slot.Name}' is not on {typeName}.{member.MemberName}.");
            if (index < invoke.Arguments.Length && IsSameBinding(invoke.Arguments[index], slot.Name))
                continue;
            missing.Add((index, slot));
        }
        return missing.OrderBy(m => m.Index).ToList();
    }

    /// <summary>The declared receiver type name of a method parameter; falls back to the enclosing method's signature when
    /// the body's parameter node carries no type reference.</summary>
    private static string? ParameterTypeName(
        List<List<MethodDefinitionNode>> methods,
        int enclosing,
        string enclosingMethod,
        Parameter parameter) {
        if (parameter.TypeReference is { } declared)
            return ReceiverTypeName(declared);
        var signature = methods[enclosing]
            .FirstOrDefault(m => string.Equals(m.Name, enclosingMethod, StringComparison.Ordinal))?.Parameters;
        var match = signature?.FirstOrDefault(p => string.Equals(p.Name, parameter.Name, StringComparison.Ordinal));
        return ReceiverTypeName(match?.TypeReference);
    }

    /// <summary>The type <paramref name="type"/> declares for its field or property <paramref name="memberName"/>; null when it declares none.</summary>
    private static Node? DeclaredType(TypeDefinitionNode type, string memberName) =>
        type.Fields?.FirstOrDefault(f => string.Equals(f.Name, memberName, StringComparison.Ordinal))?.MemberType
        ?? type.Properties?.FirstOrDefault(p => string.Equals(p.Name, memberName, StringComparison.Ordinal))?.MemberType;

    /// <summary>
    /// The name to look a receiver of type <paramref name="typeNode"/> up by among the module types; <c>""</c> for a
    /// constructed generic (<c>List&lt;Item&gt;</c>), which no module type is; null, which refuses a threaded name, when
    /// there is no type to name or it is a CLR primitive (as for a primitive receiver above).
    /// </summary>
    private static string? ReceiverTypeName(Node? typeNode) {
        if (typeNode is OptionalTypeReference optional)
            typeNode = optional.InnerType;
        return typeNode switch {
            TypeDefinitionReference primitive when Poly.Introspection.CommonLanguageRuntime.ClrBuiltInRules.IsPrimitive(primitive.TypeDefinition) => null,
            NamedTypeReference { TypeArguments.Count: > 0 } => "",
            NamedTypeReference named => named.TypeName,
            TypeReference typeReference => typeReference.TypeName,
            _ => null
        };
    }

    private static bool IsSameBinding(Node argument, string name) => argument switch {
        Parameter parameter => string.Equals(parameter.Name, name, StringComparison.Ordinal),
        Variable variable => string.Equals(variable.Name, name, StringComparison.Ordinal),
        _ => false
    };

    /// <summary>
    /// The declared type of a variable the enclosing method binds from a collection loop or a pattern. A subscription
    /// dispatcher calls every handler on its subscriber variable (<c>sub.Handler(…)</c>), bound either by a
    /// <c>ForEachLoop</c> over a navigation property/field or by an <c>IsPattern</c> declaration (#830, #1556, #1572),
    /// so a handler that needs a contributed parameter must resolve that binding's type. A create-in's unwrapped
    /// factory local resolves to the factory's type (<see cref="CreatedLocalType"/>). Every other receiver — a local,
    /// a parameter, a call result — stays unresolved, and the call is refused rather than guessed.
    /// </summary>
    private static string? BoundVariableType(
        Node receiver,
        int enclosing,
        string enclosingMethod,
        IReadOnlyList<TypeDefinitionNode> module,
        List<List<MethodDefinitionNode>> methods) {
        if (receiver is not Variable variable)
            return null;
        var body = methods[enclosing]
            .FirstOrDefault(m => string.Equals(m.Name, enclosingMethod, StringComparison.Ordinal))?.Body;
        if (body is null)
            return null;
        // A create-in body unwraps its factory's result into a local (`var __child = __childResult.Value;` after
        // `var __childResult = Child.Create(…)`) and calls the child's notify and replay methods on it (#630). That
        // local's type is the factory's type, stated in the tree; it is the one local besides a binding that resolves.
        if (CreatedLocalType(body, variable.Name) is { } created)
            return created;
        if (FindLoop(body, variable.Name) is { } loop) {
            if (loop.Collection is New { Type: NamedTypeReference { TypeArguments: [NamedTypeReference element] } })
                return element.TypeName;
            if (loop.Collection is not Member { Value: ThisReference } collection)
                return null;
            return CollectionElementType(DeclaredType(module[enclosing], collection.MemberName));
        }
        return PatternBindingType(body, variable.Name, enclosing, enclosingMethod, module, methods);
    }

    /// <summary>The type of a variable bound by an <c>IsPattern</c>, switch case, or switch expression arm in the method body.</summary>
    private static string? PatternBindingType(
        Node node,
        string variableName,
        int enclosing,
        string enclosingMethod,
        IReadOnlyList<TypeDefinitionNode> module,
        List<List<MethodDefinitionNode>> methods) {
        switch (node) {
            case IsPattern isPattern when PatternBinds(isPattern.Pattern, variableName):
                return ResolvePatternVariable(
                    isPattern.Pattern, variableName,
                    ExpressionTypeName(isPattern.Operand, enclosing, enclosingMethod, module, methods), module);
            case SwitchStatement statement:
                var statementSubject = ExpressionTypeName(statement.Value, enclosing, enclosingMethod, module, methods);
                foreach (var switchCase in statement.Cases) {
                    if (switchCase.Pattern is Pattern pattern && PatternBinds(pattern, variableName))
                        return ResolvePatternVariable(pattern, variableName, statementSubject, module);
                }
                break;
            case SwitchExpression expression:
                var expressionSubject = ExpressionTypeName(expression.Subject, enclosing, enclosingMethod, module, methods);
                foreach (var arm in expression.Arms) {
                    if (PatternBinds(arm.Pattern, variableName))
                        return ResolvePatternVariable(arm.Pattern, variableName, expressionSubject, module);
                }
                break;
        }
        foreach (var child in node.Children) {
            if (PatternBindingType(child, variableName, enclosing, enclosingMethod, module, methods) is { } found)
                return found;
        }
        return null;
    }

    /// <summary>The type of an expression whose declared module type is stated in the tree.</summary>
    private static string? ExpressionTypeName(
        Node expression,
        int enclosing,
        string enclosingMethod,
        IReadOnlyList<TypeDefinitionNode> module,
        List<List<MethodDefinitionNode>> methods) => expression switch {
            Member { Value: ThisReference } own => ReceiverTypeName(DeclaredType(module[enclosing], own.MemberName)),
            Parameter parameter => ParameterTypeName(methods, enclosing, enclosingMethod, parameter),
            TypeDefinitionReference primitive when Poly.Introspection.CommonLanguageRuntime.ClrBuiltInRules.IsPrimitive(primitive.TypeDefinition) => null,
            NamedTypeReference named => ReceiverTypeName(named),
            TypeReference type => ReceiverTypeName(type),
            TypeCast cast => ReceiverTypeName(cast.TargetTypeReference),
            Variable variable => BoundVariableType(variable, enclosing, enclosingMethod, module, methods),
            _ => null,
        };

    private static bool PatternBinds(Pattern pattern, string variableName) => pattern switch {
        TypePattern typePattern => string.Equals(typePattern.VariableName, variableName, StringComparison.Ordinal),
        VarPattern varPattern => string.Equals(varPattern.VariableName, variableName, StringComparison.Ordinal),
        PropertyPattern propertyPattern => string.Equals(propertyPattern.VariableName, variableName, StringComparison.Ordinal)
            || propertyPattern.Properties.Any(property => PatternBinds(property.Pattern, variableName)),
        LogicalPattern logical => PatternBinds(logical.Left, variableName)
            || (logical.Right is not null && PatternBinds(logical.Right, variableName)),
        ListPattern list => list.Elements.Any(element => PatternBinds(element, variableName)),
        SlicePattern slice => string.Equals(slice.VariableName, variableName, StringComparison.Ordinal),
        _ => false,
    };

    private static string? ResolvePatternVariable(
        Pattern pattern,
        string variableName,
        string? subjectType,
        IReadOnlyList<TypeDefinitionNode> module) => pattern switch {
        TypePattern typePattern when string.Equals(typePattern.VariableName, variableName, StringComparison.Ordinal) =>
            ReceiverTypeName(typePattern.TargetTypeReference),
        VarPattern varPattern when string.Equals(varPattern.VariableName, variableName, StringComparison.Ordinal) =>
            subjectType,
        PropertyPattern propertyPattern => ResolvePropertyPatternVariable(propertyPattern, variableName, subjectType, module),
        LogicalPattern logical =>
            ResolvePatternVariable(logical.Left, variableName, subjectType, module)
            ?? (logical.Right is null ? null : ResolvePatternVariable(logical.Right, variableName, subjectType, module)),
        ListPattern list =>
            list.Elements.Select(element => ResolvePatternVariable(element, variableName, subjectType, module))
                .FirstOrDefault(type => type is not null),
        _ => null,
    };

    private static string? ResolvePropertyPatternVariable(
        PropertyPattern pattern,
        string variableName,
        string? subjectType,
        IReadOnlyList<TypeDefinitionNode> module) {
        var effectiveSubject = pattern.TargetTypeReference is { } declared
            ? ReceiverTypeName(declared)
            : subjectType;
        if (string.Equals(pattern.VariableName, variableName, StringComparison.Ordinal))
            return effectiveSubject;
        foreach (var property in pattern.Properties) {
            if (!PatternBinds(property.Pattern, variableName))
                continue;
            var propertyType = effectiveSubject is null
                ? null
                : module.FirstOrDefault(type => string.Equals(type.Name, effectiveSubject, StringComparison.Ordinal)) is { } owner
                    ? ReceiverTypeName(DeclaredType(owner, property.Name))
                    : null;
            return ResolvePatternVariable(property.Pattern, variableName, propertyType, module);
        }
        return null;
    }

    /// <summary>The type <c>T</c> of a local assigned <c>r.Value</c> where <c>r</c> is assigned <c>T.Create(…)</c>, else null.</summary>
    /// <summary>The module type a local was assigned with (for example <c>__created = new Order(...)</c>); only actor seam parameters may thread through it.</summary>
    private static string? NewLocalType(
        List<List<MethodDefinitionNode>> methods, int enclosing, string enclosingMethod, string variableName) {
        var body = methods[enclosing]
            .FirstOrDefault(m => string.Equals(m.Name, enclosingMethod, StringComparison.Ordinal))?.Body;
        if (body is null)
            return null;
        return FindAssignment(body, variableName)?.Value is New { Type: Node createdType }
            ? ReceiverTypeName(createdType)
            : null;
    }

    /// <summary>True when every threaded slot on the named method belongs to the actor contribution library.</summary>
    private static bool ThreadsOnlyActor(
        Dictionary<(int TypeIndex, string Method), List<Slot>> threaded, string methodName) {
        var any = false;
        foreach (var pair in threaded) {
            if (!string.Equals(pair.Key.Method, methodName, StringComparison.Ordinal))
                continue;
            any = true;
            if (pair.Value.Any(static slot => !string.Equals(slot.LibraryId, "core.actor", StringComparison.Ordinal)))
                return false;
        }
        return any;
    }

    private static string? CreatedLocalType(Node body, string variableName) {
        if (FindAssignment(body, variableName)?.Value is not Member { MemberName: "Value", Value: Variable result })
            return null;
        if (FindAssignment(body, result.Name)?.Value is not Invoke { Delegate: Member { MemberName: "Create" } factory })
            return null;
        return factory.Value switch {
            NamedTypeReference named => named.TypeName,
            TypeReference type => type.TypeName,
            _ => null
        };
    }

    private static Assignment? FindAssignment(Node node, string variableName) {
        if (node is Assignment { Destination: Variable destination } assignment
            && string.Equals(destination.Name, variableName, StringComparison.Ordinal))
            return assignment;
        foreach (var child in node.Children) {
            if (FindAssignment(child, variableName) is { } found)
                return found;
        }
        return null;
    }

    private static ForEachLoop? FindLoop(Node node, string variableName) {
        if (node is ForEachLoop loop
            && string.Equals(loop.LoopVariable.Name, variableName, StringComparison.Ordinal))
            return loop;
        foreach (var child in node.Children) {
            if (FindLoop(child, variableName) is { } found)
                return found;
        }
        return null;
    }

    /// <summary>The element type name of a field/property declared as a collection of <c>T</c>, else null.</summary>
    private static string? CollectionElementType(Node? type) => type switch {
        OptionalTypeReference optional => CollectionElementType(optional.InnerType),
        NamedTypeReference {
            TypeName: "List" or "IReadOnlyList" or "IReadOnlyCollection" or "ICollection" or "IEnumerable",
            TypeArguments: [NamedTypeReference element]
        } => element.TypeName,
        _ => null
    };

    private static void RejectConstructorCalls(
        IReadOnlyList<TypeDefinitionNode> module,
        int typeIndex,
        List<List<MethodDefinitionNode>> methods,
        Dictionary<(int TypeIndex, string Method), List<Slot>> threaded,
        HashSet<string> threadedMethods) {
        var type = module[typeIndex];
        if (type.Constructors is null)
            return;
        foreach (var ctor in type.Constructors) {
            if (ctor.Body is null)
                continue;
            if (ContainsShort(ctor.Body, typeIndex, ".ctor", module, methods, threaded, threadedMethods))
                throw new InvalidOperationException(
                    $"Constructor of '{type.Name}' calls a method that requires a contributed parameter. Constructors do not take that suffix.");
        }
    }

    private static Node Rewrite(
        Node node,
        int enclosing,
        string enclosingMethod,
        List<Parameter> signature,
        IReadOnlyList<TypeDefinitionNode> module,
        List<List<MethodDefinitionNode>> methods,
        Dictionary<(int TypeIndex, string Method), List<Slot>> threaded,
        HashSet<string> threadedMethods) {
        if (!ContainsShort(node, enclosing, enclosingMethod, module, methods, threaded, threadedMethods))
            return node;
        Node Map(Node child) => Rewrite(
            child, enclosing, enclosingMethod, signature, module, methods, threaded, threadedMethods);
        var rewritten = node switch {
            Block block => RewriteBlock(block, Map),
            IfStatement ifStatement => RewriteIf(ifStatement, Map),
            IsPattern isPattern => RewriteIsPattern(isPattern, Map),
            ConstantPattern constant => RewriteConstantPattern(constant, Map),
            RelationalPattern relational => RewriteRelationalPattern(relational, Map),
            TypePattern typePattern => ReferenceEquals(Map(typePattern.TargetTypeReference), typePattern.TargetTypeReference)
                ? typePattern
                : new TypePattern(Map(typePattern.TargetTypeReference), typePattern.VariableName),
            LogicalPattern logical => RewriteLogicalPattern(logical, Map),
            PropertyPattern property => RewritePropertyPattern(property, Map),
            ListPattern list => RewriteListPattern(list, Map),
            Return ret => ret.Value is null ? ret : ReferenceEquals(Map(ret.Value), ret.Value) ? ret : new Return(Map(ret.Value)),
            Assignment assignment => RewriteAssignment(assignment, Map),
            Invoke invoke => RewriteInvoke(invoke, enclosing, enclosingMethod, signature, module, methods, threaded, threadedMethods, Map),
            Member member => ReferenceEquals(Map(member.Value), member.Value) ? member : new Member(Map(member.Value), member.MemberName),
            Poly.AbstractSyntax.Nodes.Not n => ReferenceEquals(Map(n.Value), n.Value) ? n : new Poly.AbstractSyntax.Nodes.Not(Map(n.Value)),
            Equal e => Binary(e, e.LeftHandValue, e.RightHandValue, Map, (l, r) => new Equal(l, r)),
            NotEqual e => Binary(e, e.LeftHandValue, e.RightHandValue, Map, (l, r) => new NotEqual(l, r)),
            LessThan e => Binary(e, e.LeftHandValue, e.RightHandValue, Map, (l, r) => new LessThan(l, r)),
            LessThanOrEqual e => Binary(e, e.LeftHandValue, e.RightHandValue, Map, (l, r) => new LessThanOrEqual(l, r)),
            GreaterThan e => Binary(e, e.LeftHandValue, e.RightHandValue, Map, (l, r) => new GreaterThan(l, r)),
            GreaterThanOrEqual e => Binary(e, e.LeftHandValue, e.RightHandValue, Map, (l, r) => new GreaterThanOrEqual(l, r)),
            Poly.AbstractSyntax.Nodes.Add e => Binary(e, e.LeftHandValue, e.RightHandValue, Map, (l, r) => new Poly.AbstractSyntax.Nodes.Add(l, r)),
            Subtract e => Binary(e, e.LeftHandValue, e.RightHandValue, Map, (l, r) => new Subtract(l, r)),
            Multiply e => Binary(e, e.LeftHandValue, e.RightHandValue, Map, (l, r) => new Multiply(l, r)),
            Divide e => Binary(e, e.LeftHandValue, e.RightHandValue, Map, (l, r) => new Divide(l, r)),
            Modulo e => Binary(e, e.LeftHandValue, e.RightHandValue, Map, (l, r) => new Modulo(l, r)),
            Poly.AbstractSyntax.Nodes.And e => Binary(e, e.LeftHandValue, e.RightHandValue, Map, (l, r) => new Poly.AbstractSyntax.Nodes.And(l, r)),
            Poly.AbstractSyntax.Nodes.Or e => Binary(e, e.LeftHandValue, e.RightHandValue, Map, (l, r) => new Poly.AbstractSyntax.Nodes.Or(l, r)),
            Coalesce e => Binary(e, e.LeftHandValue, e.RightHandValue, Map, (l, r) => new Coalesce(l, r)),
            TypeCast cast => RewriteCast(cast, Map),
            New n => RewriteNew(n, Map),
            TargetTypedNew n => RewriteTargetTypedNew(n, Map),
            CollectionExpression c => RewriteCollection(c, Map),
            SwitchExpression s => RewriteSwitchExpression(s, Map),
            ThrowStatement ts => MapThrow(ts, Map),
            ThrowExpression te => ReferenceEquals(Map(te.Value), te.Value) ? te : new ThrowExpression((Poly.AbstractSyntax.Nodes.Expression)Map(te.Value)),
            TryCatchFinally t => RewriteTry(t, Map),
            ForEachLoop loop => RewriteForEach(loop, Map),
            WhileLoop loop => ReferenceEquals(Map(loop.Condition), loop.Condition) && ReferenceEquals(Map(loop.Body), loop.Body)
                ? loop
                : new WhileLoop(Map(loop.Condition), Map(loop.Body), loop.Label),
            UsingStatement u => ReferenceEquals(Map(u.Resource), u.Resource) && ReferenceEquals(Map(u.Body), u.Body)
                ? u
                : new UsingStatement(Map(u.Resource), Map(u.Body)),
            SwitchStatement s => RewriteSwitch(s, Map),
            Conditional c => RewriteConditional(c, Map),
            Await a => ReferenceEquals(Map(a.Operand), a.Operand) ? a : new Await(Map(a.Operand)),
            IndexAccess index => RewriteIndex(index, Map),
            Lambda lambda => RewriteLambda(lambda, Map),
            UnaryMinus u => ReferenceEquals(Map(u.Operand), u.Operand) ? u : new UnaryMinus(Map(u.Operand)),
            NullForgiving n => ReferenceEquals(Map(n.Operand), n.Operand) ? n : new NullForgiving(Map(n.Operand)),
            LabelDeclaration label => ReferenceEquals(Map(label.Statement), label.Statement)
                ? label
                : new LabelDeclaration(label.Name, Map(label.Statement)),
            ContinueStatement or BreakStatement => node,
            _ => throw new InvalidOperationException(
                $"Cannot thread a contributed parameter through {node.GetType().Name} in {module[enclosing].Name}.{enclosingMethod}.")
        };
        return ReferenceEquals(rewritten, node) || node.Location is null || rewritten is Parameter
            ? rewritten
            : rewritten with { Location = node.Location };
    }

    private static Invoke RewriteInvoke(
        Invoke invoke,
        int enclosing,
        string enclosingMethod,
        List<Parameter> signature,
        IReadOnlyList<TypeDefinitionNode> module,
        List<List<MethodDefinitionNode>> methods,
        Dictionary<(int TypeIndex, string Method), List<Slot>> threaded,
        HashSet<string> threadedMethods,
        Func<Node, Node> map) {
        var delegateNode = map(invoke.Delegate);
        var args = new Node[invoke.Arguments.Length];
        var argsSame = true;
        for (var i = 0; i < invoke.Arguments.Length; i++) {
            args[i] = map(invoke.Arguments[i]);
            argsSame &= ReferenceEquals(args[i], invoke.Arguments[i]);
        }
        var typeArgs = invoke.TypeArguments;
        List<Node>? rewrittenTypes = null;
        for (var i = 0; i < typeArgs.Count; i++) {
            var rewritten = map(typeArgs[i]);
            if (ReferenceEquals(rewritten, typeArgs[i]))
                continue;
            rewrittenTypes ??= [.. typeArgs];
            rewrittenTypes[i] = rewritten;
        }
        var updated = invoke;
        if (!ReferenceEquals(delegateNode, invoke.Delegate) || !argsSame || rewrittenTypes is not null) {
            updated = new Invoke(delegateNode, args);
            if (rewrittenTypes is not null || typeArgs.Count > 0)
                updated = updated with { TypeArguments = rewrittenTypes ?? typeArgs };
        }

        var missing = Missing(updated, enclosing, enclosingMethod, module, methods, threaded, threadedMethods);
        if (missing.Count == 0)
            return updated;
        var argList = updated.Arguments.ToList();
        foreach (var (index, slot) in missing) {
            var parameter = signature.FirstOrDefault(p => string.Equals(p.Name, slot.Name, StringComparison.Ordinal))
                ?? throw new InvalidOperationException(
                    $"{module[enclosing].Name}.{enclosingMethod} calls a method that needs '{slot.Name}' but does not declare it.");
            argList.Insert(Math.Min(index, argList.Count), parameter);
        }
        return updated with { Arguments = [.. argList] };
    }

    private static Block RewriteBlock(Block block, Func<Node, Node> map) {
        var nodes = MapList(block.Nodes, map);
        var variables = MapList(block.Variables, map);
        if (ReferenceEquals(nodes, block.Nodes) && ReferenceEquals(variables, block.Variables))
            return block;
        return new Block(nodes, variables);
    }

    private static ConstantPattern RewriteConstantPattern(ConstantPattern constant, Func<Node, Node> map) {
        var value = map(constant.Value);
        return ReferenceEquals(value, constant.Value) ? constant : new ConstantPattern(value);
    }

    private static RelationalPattern RewriteRelationalPattern(RelationalPattern relational, Func<Node, Node> map) {
        var value = map(relational.Value);
        return ReferenceEquals(value, relational.Value)
            ? relational
            : new RelationalPattern(relational.Operator, value);
    }

    private static IsPattern RewriteIsPattern(IsPattern isPattern, Func<Node, Node> map) {
        var operand = map(isPattern.Operand);
        var pattern = (Pattern)map(isPattern.Pattern);
        if (ReferenceEquals(operand, isPattern.Operand) && ReferenceEquals(pattern, isPattern.Pattern))
            return isPattern;
        return new IsPattern(operand, pattern);
    }

    private static LogicalPattern RewriteLogicalPattern(LogicalPattern logical, Func<Node, Node> map) {
        var left = (Pattern)map(logical.Left);
        var right = logical.Right is null ? null : (Pattern)map(logical.Right);
        if (ReferenceEquals(left, logical.Left) && ReferenceEquals(right, logical.Right))
            return logical;
        return new LogicalPattern(logical.Kind, left, right);
    }

    private static PropertyPattern RewritePropertyPattern(PropertyPattern property, Func<Node, Node> map) {
        var targetType = property.TargetTypeReference is null ? null : map(property.TargetTypeReference);
        List<PatternProperty>? properties = null;
        for (var i = 0; i < property.Properties.Count; i++) {
            var member = property.Properties[i];
            var pattern = (Pattern)map(member.Pattern);
            if (ReferenceEquals(pattern, member.Pattern))
                continue;
            properties ??= [.. property.Properties];
            properties[i] = new PatternProperty(member.Name, pattern);
        }
        if (ReferenceEquals(targetType, property.TargetTypeReference) && properties is null)
            return property;
        return new PropertyPattern(targetType, property.VariableName, properties ?? property.Properties);
    }

    private static ListPattern RewriteListPattern(ListPattern list, Func<Node, Node> map) {
        Pattern[] elements = new Pattern[list.Elements.Count];
        var same = true;
        for (var i = 0; i < elements.Length; i++) {
            elements[i] = (Pattern)map(list.Elements[i]);
            same &= ReferenceEquals(elements[i], list.Elements[i]);
        }
        return same ? list : new ListPattern(elements);
    }

    private static IfStatement RewriteIf(IfStatement statement, Func<Node, Node> map) {
        var condition = map(statement.Condition);
        var then = map(statement.ThenBranch);
        var otherwise = statement.ElseBranch is null ? null : map(statement.ElseBranch);
        if (ReferenceEquals(condition, statement.Condition)
            && ReferenceEquals(then, statement.ThenBranch)
            && ReferenceEquals(otherwise, statement.ElseBranch))
            return statement;
        return new IfStatement(condition, then, otherwise);
    }

    private static Assignment RewriteAssignment(Assignment assignment, Func<Node, Node> map) {
        var destination = map(assignment.Destination);
        var value = map(assignment.Value);
        if (ReferenceEquals(destination, assignment.Destination) && ReferenceEquals(value, assignment.Value))
            return assignment;
        return assignment with { Destination = destination, Value = value };
    }

    private static Node Binary(Node node, Node left, Node right, Func<Node, Node> map, Func<Node, Node, Node> create) {
        var l = map(left);
        var r = map(right);
        return ReferenceEquals(l, left) && ReferenceEquals(r, right) ? node : create(l, r);
    }

    private static TypeCast RewriteCast(TypeCast cast, Func<Node, Node> map) {
        var operand = map(cast.Operand);
        var target = map(cast.TargetTypeReference);
        if (ReferenceEquals(operand, cast.Operand) && ReferenceEquals(target, cast.TargetTypeReference))
            return cast;
        return new TypeCast(operand, target, cast.IsChecked);
    }

    private static TargetTypedNew RewriteTargetTypedNew(TargetTypedNew n, Func<Node, Node> map) {
        var args = new Node[n.Arguments.Length];
        var same = true;
        for (var i = 0; i < n.Arguments.Length; i++) {
            args[i] = map(n.Arguments[i]);
            same &= ReferenceEquals(args[i], n.Arguments[i]);
        }
        return same ? n : new TargetTypedNew(args);
    }

    private static CollectionExpression RewriteCollection(CollectionExpression c, Func<Node, Node> map) {
        var elements = new CollectionElement[c.Elements.Count];
        var same = true;
        for (var i = 0; i < elements.Length; i++) {
            var value = map(c.Elements[i].Value);
            same &= ReferenceEquals(value, c.Elements[i].Value);
            elements[i] = same && ReferenceEquals(value, c.Elements[i].Value)
                ? c.Elements[i] : c.Elements[i] with { Value = value };
        }
        return same ? c : new CollectionExpression(elements);
    }

    private static SwitchExpression RewriteSwitchExpression(SwitchExpression s, Func<Node, Node> map) {
        var subject = map(s.Subject);
        var same = ReferenceEquals(subject, s.Subject);
        var arms = new SwitchExpressionArm[s.Arms.Count];
        for (var i = 0; i < arms.Length; i++) {
            var arm = s.Arms[i];
            var pattern = (Pattern)map(arm.Pattern);
            var guard = arm.Guard is null ? null : map(arm.Guard);
            var armValue = map(arm.Value);
            var armSame = ReferenceEquals(pattern, arm.Pattern) && ReferenceEquals(guard, arm.Guard)
                && ReferenceEquals(armValue, arm.Value);
            same &= armSame;
            arms[i] = armSame ? arm : new SwitchExpressionArm(pattern, guard, armValue);
        }
        return same ? s : new SwitchExpression(subject, arms);
    }

    private static New RewriteNew(New n, Func<Node, Node> map) {
        var type = map(n.Type);
        var args = new Node[n.Arguments.Length];
        var same = ReferenceEquals(type, n.Type);
        for (var i = 0; i < n.Arguments.Length; i++) {
            args[i] = map(n.Arguments[i]);
            same &= ReferenceEquals(args[i], n.Arguments[i]);
        }
        return same ? n : new New(type, args);
    }

    private static ThrowStatement MapThrow(ThrowStatement statement, Func<Node, Node> map) {
        var exception = map(statement.Exception);
        return ReferenceEquals(exception, statement.Exception)
            ? statement
            : new ThrowStatement(exception) { IsRethrow = statement.IsRethrow };
    }

    private static TryCatchFinally RewriteTry(TryCatchFinally statement, Func<Node, Node> map) {
        var tryBlock = map(statement.TryBlock);
        var final = statement.FinallyBlock is null ? null : map(statement.FinallyBlock);
        IReadOnlyList<CatchClause>? catches = statement.CatchClauses;
        if (statement.CatchClauses is not null) {
            List<CatchClause>? rewritten = null;
            for (var i = 0; i < statement.CatchClauses.Count; i++) {
                var clause = statement.CatchClauses[i];
                var type = clause.ExceptionType is null ? null : map(clause.ExceptionType);
                var filter = clause.Filter is null ? null : map(clause.Filter);
                var body = map(clause.Body);
                var also = clause.AlsoCatches;
                if (also is not null) {
                    List<Node>? rewrittenAlso = null;
                    for (var j = 0; j < also.Count; j++) {
                        var mapped = map(also[j]);
                        if (ReferenceEquals(mapped, also[j]))
                            continue;
                        rewrittenAlso ??= [.. also];
                        rewrittenAlso[j] = mapped;
                    }
                    if (rewrittenAlso is not null)
                        also = rewrittenAlso;
                }
                if (ReferenceEquals(type, clause.ExceptionType) && ReferenceEquals(filter, clause.Filter)
                    && ReferenceEquals(body, clause.Body) && ReferenceEquals(also, clause.AlsoCatches))
                    continue;
                rewritten ??= [.. statement.CatchClauses];
                rewritten[i] = clause with {
                    ExceptionType = type,
                    Filter = filter,
                    AlsoCatches = also,
                    Body = body
                };
            }
            catches = rewritten ?? statement.CatchClauses;
        }
        if (ReferenceEquals(tryBlock, statement.TryBlock)
            && ReferenceEquals(final, statement.FinallyBlock)
            && ReferenceEquals(catches, statement.CatchClauses))
            return statement;
        return new TryCatchFinally(tryBlock, catches, final);
    }

    private static ForEachLoop RewriteForEach(ForEachLoop loop, Func<Node, Node> map) {
        var collection = map(loop.Collection);
        var body = map(loop.Body);
        if (ReferenceEquals(collection, loop.Collection) && ReferenceEquals(body, loop.Body))
            return loop;
        return new ForEachLoop(loop.LoopVariable, collection, body, loop.Label);
    }

    private static SwitchStatement RewriteSwitch(SwitchStatement statement, Func<Node, Node> map) {
        var value = map(statement.Value);
        var defaultCase = statement.DefaultCase is null ? null : map(statement.DefaultCase);
        List<SwitchCase>? cases = null;
        for (var i = 0; i < statement.Cases.Count; i++) {
            var c = statement.Cases[i];
            var pattern = map(c.Pattern);
            var body = map(c.Body);
            if (ReferenceEquals(pattern, c.Pattern) && ReferenceEquals(body, c.Body))
                continue;
            cases ??= [.. statement.Cases];
            cases[i] = new SwitchCase(pattern, body);
        }
        if (ReferenceEquals(value, statement.Value)
            && ReferenceEquals(defaultCase, statement.DefaultCase)
            && cases is null)
            return statement;
        return new SwitchStatement(value, cases ?? statement.Cases, defaultCase);
    }

    private static Conditional RewriteConditional(Conditional conditional, Func<Node, Node> map) {
        var condition = map(conditional.Condition);
        var ifTrue = map(conditional.IfTrue);
        var ifFalse = map(conditional.IfFalse);
        if (ReferenceEquals(condition, conditional.Condition)
            && ReferenceEquals(ifTrue, conditional.IfTrue)
            && ReferenceEquals(ifFalse, conditional.IfFalse))
            return conditional;
        return new Conditional(condition, ifTrue, ifFalse);
    }

    private static IndexAccess RewriteIndex(IndexAccess index, Func<Node, Node> map) {
        var value = map(index.Value);
        var args = new Node[index.Arguments.Length];
        var same = ReferenceEquals(value, index.Value);
        for (var i = 0; i < index.Arguments.Length; i++) {
            args[i] = map(index.Arguments[i]);
            same &= ReferenceEquals(args[i], index.Arguments[i]);
        }
        return same ? index : new IndexAccess(value, args);
    }

    private static Lambda RewriteLambda(Lambda lambda, Func<Node, Node> map) {
        var body = map(lambda.Body);
        if (ReferenceEquals(body, lambda.Body))
            return lambda;
        return lambda with { Body = body };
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

    private static void AddSlot(
        Dictionary<(int TypeIndex, string Method), List<Slot>> threaded,
        HashSet<string> threadedMethods,
        int typeIndex,
        string methodName,
        Slot slot) {
        if (!threaded.TryGetValue((typeIndex, methodName), out var list)) {
            list = [];
            threaded[(typeIndex, methodName)] = list;
        }
        if (list.Any(s => string.Equals(s.Name, slot.Name, StringComparison.Ordinal)))
            return;
        list.Add(slot);
        threadedMethods.Add(methodName);
    }

    private static int RequireType(IReadOnlyList<TypeDefinitionNode> module, MethodContribution contribution) {
        var found = -1;
        for (var i = 0; i < module.Count; i++) {
            if (!string.Equals(module[i].Name, contribution.TargetTypeName, StringComparison.Ordinal))
                continue;
            if (found >= 0)
                throw new InvalidOperationException(
                    $"Library '{contribution.LibraryId}' contributed {contribution.MethodName} to '{contribution.TargetTypeName}', which names more than one type.");
            found = i;
        }
        if (found < 0)
            throw new InvalidOperationException(
                $"Library '{contribution.LibraryId}' contributed {contribution.MethodName} to '{contribution.TargetTypeName}', which is not in the module.");
        return found;
    }

    private static List<MethodRef> FindMethods(
        IReadOnlyList<TypeDefinitionNode> module,
        List<List<MethodDefinitionNode>> methods,
        string typeName,
        string methodName) {
        var hits = new List<MethodRef>();
        for (var typeIndex = 0; typeIndex < module.Count; typeIndex++) {
            if (!string.Equals(module[typeIndex].Name, typeName, StringComparison.Ordinal))
                continue;
            hits.AddRange(MethodsNamed(methods, typeIndex, methodName));
        }
        return hits;
    }

    private static List<MethodRef> MethodsNamed(
        List<List<MethodDefinitionNode>> methods, int typeIndex, string methodName) {
        var hits = new List<MethodRef>();
        var list = methods[typeIndex];
        for (var methodIndex = 0; methodIndex < list.Count; methodIndex++) {
            if (string.Equals(list[methodIndex].Name, methodName, StringComparison.Ordinal))
                hits.Add(new MethodRef(typeIndex, methodIndex));
        }
        return hits;
    }

    private static int IndexOf(List<MethodDefinitionNode> methods, string name) {
        for (var i = 0; i < methods.Count; i++) {
            if (string.Equals(methods[i].Name, name, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private static bool Unchanged(IReadOnlyList<MethodDefinitionNode>? original, List<MethodDefinitionNode> list) {
        if (original is null)
            return list.Count == 0;
        if (original.Count != list.Count)
            return false;
        for (var i = 0; i < list.Count; i++) {
            if (!ReferenceEquals(original[i], list[i]))
                return false;
        }
        return true;
    }

    private static void Remember(List<(Node From, Node To)> replaced, Node origin, Node final) {
        if (ReferenceEquals(origin, final))
            return;
        for (var i = 0; i < replaced.Count; i++) {
            if (ReferenceEquals(replaced[i].To, origin)) {
                replaced[i] = (replaced[i].From, final);
                return;
            }
        }
        replaced.Add((origin, final));
    }
}