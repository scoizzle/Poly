using System.Linq.Expressions;
using System.Reflection;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

using static System.Linq.Expressions.Expression;

namespace Poly.Interpretation.Vm.Abi;

public static partial class AbiEmitter {
    private static readonly MethodInfo StaticGetInfo =
        typeof(VmStaticStorage).GetMethod(nameof(VmStaticStorage.Get), BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo StaticSetInfo =
        typeof(VmStaticStorage).GetMethod(nameof(VmStaticStorage.Set), BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo StaticTryEnterTypeInitializationInfo =
        typeof(VmStaticStorage).GetMethod(nameof(VmStaticStorage.TryEnterTypeInitialization), BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo StaticFinishTypeInitializationInfo =
        typeof(VmStaticStorage).GetMethod(nameof(VmStaticStorage.FinishTypeInitialization), BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo StaticFailTypeInitializationInfo =
        typeof(VmStaticStorage).GetMethod(nameof(VmStaticStorage.FailTypeInitialization), BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>An owner generic parameter named by a declared type: <see cref="IsErased"/> says the
    /// type is, or contains, one of the declaring generic type's parameters, so its frame word is the
    /// erased <c>object</c> shape in the open body and the closed type at a closed call. For a direct
    /// parameter of a closed owner view, <see cref="ClosedClr"/> is its substituted runtime type.</summary>
    internal readonly record struct OwnerGenericParameter(bool IsErased, Type? ClosedClr);

    internal static OwnerGenericParameter OwnerGenericParameterOf(
        Node? syntaxType, AstTypeDefinition? owner, ITypeSystem? system = null,
        AstMethodDefinition? method = null) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var ownerParameters = owner?.Syntax.GenericParameters;
        if (ownerParameters is { Count: > 0 })
            foreach (var parameter in ownerParameters)
                names.Add(parameter.Name);
        var methodParameters = method?.DefinitionNode.GenericParameters;
        if (methodParameters is { Count: > 0 })
            foreach (var parameter in methodParameters)
                names.Add(parameter.Name);
        if (names.Count == 0 || !ReferencesOwnerGeneric(syntaxType, names))
            return default;
        if (method is { IsClosedGeneric: true } && syntaxType is not null
            && methodParameters is { Count: > 0 }
            && ReferencesOwnerGeneric(syntaxType,
                new HashSet<string>(methodParameters.Select(static parameter => parameter.Name), StringComparer.Ordinal))) {
            try {
                if (method.TryResolveType(syntaxType)?.GetRuntimeType() is { } methodResolved)
                    return new OwnerGenericParameter(true, methodResolved);
            }
            catch (InvalidOperationException) { }
            catch (ArgumentException) { }
        }
        var closed = owner is not null ? ClosedOwnerGenericType(syntaxType, owner, system) : null;
        return new OwnerGenericParameter(true, closed);
    }

    private static bool ReferencesOwnerGeneric(Node? node, HashSet<string> names) {
        if (node is null)
            return false;
        if (node is NamedTypeReference named) {
            if (named.Namespace is null
                && named.TypeArguments is null or { Count: 0 }
                && names.Contains(named.TypeName))
                return true;
            return named.TypeArguments?.Any(argument => ReferencesOwnerGeneric(argument, names)) ?? false;
        }
        if (node is TypeReference reference)
            return names.Contains(reference.TypeName);
        // Type containers (Optional/Collection/Map/Union) carry their type parts as
        // children; any other node in a type position holds no generic parameter.
        foreach (var child in node.Children)
            if (ReferencesOwnerGeneric(child, names))
                return true;
        return false;
    }

    private static Type? ClosedOwnerGenericType(
        Node? syntaxType, AstTypeDefinition owner, ITypeSystem? system) {
        if (syntaxType is null || owner is not { IsClosedGeneric: true })
            return null;
        var ownerParameters = owner.Syntax.GenericParameters;
        var names = new HashSet<string>(
            (ownerParameters ?? []).Select(static parameter => parameter.Name), StringComparer.Ordinal);
        // An unconstrained T? is the annotated type T, not Nullable<T>: closed over int it is int.
        if (syntaxType is OptionalTypeReference optional && ReferencesOwnerGeneric(optional.InnerType, names))
            return ClosedOwnerGenericType(optional.InnerType, owner, system);
        if (system is ITypeNameLookup lookup) {
            try {
                if (AstTypeReferenceResolver.TryResolve(syntaxType, lookup, system, owner)?.GetRuntimeType() is { } resolved)
                    return resolved;
            }
            catch (InvalidOperationException) { }
            catch (ArgumentException) { }
        }
        var parameters = owner.Syntax.GenericParameters;
        var arguments = owner.ClosedTypeArguments;
        var directName = syntaxType switch {
            NamedTypeReference named when named.Namespace is null && named.TypeArguments is null or { Count: 0 } => named.TypeName,
            TypeReference reference => reference.TypeName,
            _ => null,
        };
        if (directName is null || parameters is not { Count: > 0 } || arguments is null || arguments.Count != parameters.Count)
            return null;
        for (var i = 0; i < parameters.Count; i++)
            if (string.Equals(parameters[i].Name, directName, StringComparison.Ordinal))
                return arguments[i].GetRuntimeType();
        return null;
    }

    private static StaticState RequireStaticState(Context ctx) =>
        ctx.StaticState ?? throw new VmCompileRejectedException(
            "VM compile rejected: the emitter has no per-program static state.");

    /// <summary>The static field's CLR storage type, from the analyzed field type node
    /// (which carries the Syntax-argument erasure of a CLR generic) or its definition.</summary>
    private static Type FieldClrType(AstFieldDefinition field, Context ctx) {
        if (ctx.Analysis?.GetResolvedType(field.Definition.FieldType) is { } resolved
            && resolved.GetRuntimeType() is { } runtimeType)
            return runtimeType;
        return field.MemberTypeDefinition.GetRuntimeType() ?? typeof(object);
    }

    private static bool IsStoredStaticField(ITypeMember? member) =>
        member is AstFieldDefinition field
        && field.IsStatic
        && StorageOf(field.DeclaringTypeDefinition) == MemberStorage.Bag
        && !(field.Definition.IsConst
            && field.Definition.DefaultValue is Poly.AbstractSyntax.Nodes.Constant);

    private static bool IsOpenGenericReference(AstTypeDefinition type) =>
        type.HasOpenTypeArguments
        || (type.GenericParameters.Any() && !type.IsClosedGeneric);

    private static AstTypeDefinition CloseOwnerReference(AstTypeDefinition reference, Context ctx, Node at) {
        if (!IsOpenGenericReference(reference))
            return reference;
        if (ctx.ClosedOwnerType is { IsClosedGeneric: true } currentOwner
            && reference.CloseWithOwner(currentOwner) is AstTypeDefinition closed
            && !IsOpenGenericReference(closed))
            return closed;
        throw new VmCompileRejectedException(
            $"generic type reference '{reference.FullName}' remains open without a closed owner.", at: at);
    }

    /// <summary>The closed owner view whose syntax declares a member: when <paramref name="owner"/> is a
    /// runtime or candidate type and the member is declared on a base class, walk <paramref name="owner"/>'s
    /// closed base chain to the view whose syntax matches <paramref name="memberDeclaringType"/> and whose
    /// <see cref="AstTypeDefinition.TypeIdentity"/> equals that declaring reference substituted through
    /// <paramref name="owner"/> (or the declaring reference is the open declaration with its own generic
    /// parameters). A different closure of the same generic (<c>Box&lt;List&lt;T&gt;&gt;</c> in
    /// <c>Box&lt;long&gt;</c>) substitutes to <c>Box&lt;List&lt;long&gt;&gt;</c> instead of the owner's view.</summary>
    private static AstTypeDefinition? ClosedMemberOwner(AstTypeDefinition? owner, AstTypeDefinition? memberDeclaringType) {
        if (owner is null)
            return null;
        if (memberDeclaringType is null)
            return owner;
        var substituted = memberDeclaringType.CloseWithOwner(owner) as AstTypeDefinition;
        var ownOpen = IsOwnOpenGenericReference(memberDeclaringType);
        for (var current = owner; current is not null; current = current.BaseType as AstTypeDefinition) {
            if (!ReferenceEquals(current.Syntax, memberDeclaringType.Syntax))
                continue;
            if (ownOpen)
                return current;
            if (substituted is not null
                && string.Equals(current.TypeIdentity, substituted.TypeIdentity, StringComparison.Ordinal))
                return current;
            return substituted ?? owner;
        }
        return substituted ?? owner;
    }

    private static bool IsOwnOpenGenericReference(AstTypeDefinition type) {
        if (!type.IsClosedGeneric)
            return true;
        if (!type.HasOpenTypeArguments || type.HasForeignOpenTypeArguments)
            return false;
        var arguments = type.ClosedTypeArguments;
        var parameters = type.GenericParameters.ToArray();
        if (arguments is null || arguments.Count != parameters.Length)
            return false;
        for (var i = 0; i < arguments.Count; i++) {
            if (arguments[i] is AstCollectionTypeDefinition
                || !string.Equals(arguments[i].Name, parameters[i].Name, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static AstTypeDefinition? ClosedOwnerForType(AstTypeDefinition? declaring, Context ctx) {
        if (declaring is null)
            return ctx.ClosedOwnerType;
        if (!IsOpenGenericReference(declaring))
            return declaring;
        if (ctx.ClosedOwnerType is { } owner) {
            var baseView = ClosedMemberOwner(owner, declaring);
            if (baseView is not null
                && ReferenceEquals(baseView.Syntax, declaring.Syntax)
                && !IsOpenGenericReference(baseView))
                return baseView;
            if (owner is { IsClosedGeneric: true }
                && declaring.CloseWithOwner(owner) is AstTypeDefinition closed
                && !IsOpenGenericReference(closed))
                return closed;
        }
        return ctx.ClosedOwnerType;
    }

    private static AstTypeDefinition StaticOwner(AstFieldDefinition field, Context ctx, Node at) {
        var declaring = (AstTypeDefinition)field.DeclaringTypeDefinition;
        return CloseOwnerReference(declaring, ctx, at);
    }

    private static Expression EmitStaticFieldRead(AstFieldDefinition field, Context ctx, Node at) {
        var state = RequireStaticState(ctx);
        var declaring = StaticOwner(field, ctx, at);
        var storage = Constant(state.Storage, typeof(VmStaticStorage));
        int slot = state.FieldSlot(field, declaring);
        int resultSlot = ctx.AllocSlot();
        var fieldClr = FieldClrType(field, ctx);
        if (fieldClr == typeof(void))
            throw new VmCompileRejectedException($"static field '{field.Name}' has type void.");
        var raw = Call(storage, StaticGetInfo, Constant(slot));
        Expression value = fieldClr == typeof(object) ? raw : Convert(raw, fieldClr);
        var init = EmitStaticTypeInitialization(declaring, ctx);
        if (Nullable.GetUnderlyingType(fieldClr) is not null)
            return Block(init, Assign(ctx.RingVar(resultSlot, fieldClr), value));
        var word = RingCodec.ToFrame(value, fieldClr, ctx.HeapLocal);
        return Block(init, StoreOnRing(ctx, resultSlot, word));
    }

    private static Expression EmitStaticFieldAssignment(
        Assignment assignment, Member member, AstFieldDefinition field, Context ctx) {
        if (field.Definition.IsReadOnly || field.Definition.IsConst)
            throw new VmCompileRejectedException(
                $"static field '{field.Name}' is readonly and cannot be assigned.");
        var state = RequireStaticState(ctx);
        var declaring = StaticOwner(field, ctx, member);
        var storage = Constant(state.Storage, typeof(VmStaticStorage));
        int slot = state.FieldSlot(field, declaring);
        var fieldClr = FieldClrType(field, ctx);
        if (fieldClr == typeof(void))
            throw new VmCompileRejectedException($"static field '{field.Name}' has type void.");

        var ring = ctx.OpenRing();
        int valueSlot = ring.Add(CompileValue(assignment.Value, ctx));
        var stored = Convert(
            RingCodec.ToClr(
                ctx.RingVar(valueSlot), fieldClr, assignment.Value, ctx.Analysis, ctx.HeapLocal),
            typeof(object));
        var outSlot = ctx.Reserve();
        ctx.RingDepth = outSlot.RingSlot + 1;
        var write = Block(
            EmitStaticTypeInitialization(declaring, ctx),
            Call(storage, StaticSetInfo, Constant(slot), stored));
        return ring.Then(Block(
            write,
            Assign(outSlot.Read, ctx.RingVar(valueSlot))));
    }

    /// <summary>The one type-initializer wrapper: the first access to a type's static
    /// fields under a scope acquires the storage's initialization gate, runs every static
    /// field initializer in declaration order, then marks the type initialized. A throwing
    /// initializer records the original failure and faults the type, so every later access
    /// in that scope throws <see cref="TypeInitializationException"/> with that inner.
    /// Re-entry on the compiling thread is skipped (the runtime gate also skips re-entry).</summary>
    private static Expression EmitStaticTypeInitialization(AstTypeDefinition type, Context ctx) {
        var state = RequireStaticState(ctx);
        int id = state.TypeId(type);
        var storage = Constant(state.Storage, typeof(VmStaticStorage));
        var identity = type.TypeIdentity;
        if (state.CompilingInitializers.Contains(identity))
            return Empty();
        state.CompilingInitializers.Add(identity);
        try {
            var steps = new List<Expression>();
            var staticFields = type.Fields.OfType<AstFieldDefinition>()
                .Where(static field => field.IsStatic)
                .ToArray();
            // Every static field starts at default(T) before any initializer runs, so a
            // cyclic initializer re-entering this type reads the default (C#'s rule).
            foreach (var field in staticFields) {
                int slot = state.FieldSlot(field, type);
                var fieldClr = FieldClrType(field, ctx);
                steps.Add(Call(
                    storage, StaticSetInfo, Constant(slot),
                    Convert(Default(fieldClr), typeof(object))));
            }
            foreach (var field in staticFields) {
                if (field.Definition.DefaultValue is not { } initializer)
                    continue;
                int slot = state.FieldSlot(field, type);
                var fieldClr = FieldClrType(field, ctx);
                using var scope = ctx.OpenRingScope();
                var savedOwner = ctx.ClosedOwnerType;
                ctx.ClosedOwnerType = type;
                CompiledNode compiled;
                try {
                    compiled = Compile(initializer, ctx);
                }
                finally {
                    ctx.ClosedOwnerType = savedOwner;
                }
                var read = compiled.RequireResult(initializer).Read(ctx);
                var word = RingCodec.ToWord(read);
                var stored = Block(
                    compiled.Code,
                    Convert(
                        RingCodec.ToClr(word, fieldClr, initializer, ctx.Analysis, ctx.HeapLocal),
                        typeof(object)));
                steps.Add(Call(storage, StaticSetInfo, Constant(slot), stored));
            }
            steps.Add(Call(storage, StaticFinishTypeInitializationInfo, Constant(id)));
            var failure = Variable(typeof(Exception), "_typeInitFailure");
            var guarded = IfThen(
                Call(storage, StaticTryEnterTypeInitializationInfo, Constant(id)),
                TryCatch(
                    Block(steps),
                    Catch(failure, Block(
                        Call(storage, StaticFailTypeInitializationInfo, Constant(id), failure),
                        Rethrow()))));
            return guarded;
        }
        finally {
            state.CompilingInitializers.Remove(identity);
        }
    }
}
