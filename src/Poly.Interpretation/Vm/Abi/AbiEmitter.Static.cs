using System.Linq.Expressions;
using System.Reflection;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Introspection.CommonLanguageRuntime;

using static System.Linq.Expressions.Expression;

namespace Poly.Interpretation.Vm.Abi;

public static partial class AbiEmitter {
    private static readonly MethodInfo StaticGetInfo =
        typeof(VmStaticStorage).GetMethod(nameof(VmStaticStorage.Get), BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo StaticSetInfo =
        typeof(VmStaticStorage).GetMethod(nameof(VmStaticStorage.Set), BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo StaticIsTypeInitializedInfo =
        typeof(VmStaticStorage).GetMethod(nameof(VmStaticStorage.IsTypeInitialized), BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo StaticMarkTypeInitializedInfo =
        typeof(VmStaticStorage).GetMethod(nameof(VmStaticStorage.MarkTypeInitialized), BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>True when <paramref name="syntaxType"/> is, or contains, one of the
    /// declaring generic type's type parameters — such a member's frame word is the
    /// erased <c>object</c> shape in the open body, while the closed call site sees the
    /// substituted argument type.</summary>
    private static bool IsErasedGeneric(Node? syntaxType, AstTypeDefinition? owner) {
        if (owner?.Syntax.GenericParameters is not { Count: > 0 } genericParameters)
            return false;
        var names = new HashSet<string>(
            genericParameters.Select(static parameter => parameter.Name), StringComparer.Ordinal);
        return ReferencesGenericParameter(syntaxType, names);
    }

    private static bool ReferencesGenericParameter(Node? node, HashSet<string> names) => node switch {
        null => false,
        NamedTypeReference named =>
            (named.Namespace is null
                && named.TypeArguments is null or { Count: 0 }
                && names.Contains(named.TypeName))
            || (named.TypeArguments?.Any(argument => ReferencesGenericParameter(argument, names)) ?? false),
        TypeReference reference => names.Contains(reference.TypeName),
        OptionalTypeReference optional => ReferencesGenericParameter(optional.InnerType, names),
        CollectionTypeReference collection => ReferencesGenericParameter(collection.ElementType, names),
        MapTypeReference map => ReferencesGenericParameter(map.KeyType, names)
            || ReferencesGenericParameter(map.ValueType, names),
        UnionTypeReference union => union.Options.Any(option => ReferencesGenericParameter(option, names)),
        _ => false
    };

    private static StaticState RequireStaticState(Context ctx) =>
        ctx.StaticState ?? throw new VmCompileRejectedException(
            "VM compile rejected: the emitter has no per-program static state.");

    /// <summary>A Syntax-declared static field stored in the program's static storage
    /// (not a compile-time const).</summary>
    private static Type ErasedClrType(ITypeDefinition definition) =>
        ClrGenericErasure.Erase(definition).GetRuntimeType() ?? typeof(object);

    private static bool IsStoredStaticField(ITypeMember? member) =>
        member is AstFieldDefinition field
        && field.IsStatic
        && StorageOf(field.DeclaringTypeDefinition) == MemberStorage.Bag
        && !(field.Definition.IsConst
            && field.Definition.DefaultValue is Poly.AbstractSyntax.Nodes.Constant);

    private static Expression EmitStaticFieldRead(AstFieldDefinition field, Context ctx) {
        var state = RequireStaticState(ctx);
        var declaring = (AstTypeDefinition)field.DeclaringTypeDefinition;
        var storage = Constant(state.Storage, typeof(VmStaticStorage));
        int slot = state.FieldSlot(field);
        int resultSlot = ctx.AllocSlot();
        var fieldClr = ErasedClrType(field.MemberTypeDefinition);
        if (fieldClr == typeof(void))
            throw new VmCompileRejectedException($"static field '{field.Name}' has type void.");
        var raw = Call(storage, StaticGetInfo, Constant(slot));
        Expression value = fieldClr == typeof(object) ? raw : Convert(raw, fieldClr);
        var word = RingCodec.ToFrame(value, fieldClr, ctx.HeapLocal);
        return Block(
            EmitStaticTypeInitialization(declaring, ctx),
            StoreOnRing(ctx, resultSlot, word));
    }

    private static Expression EmitStaticFieldAssignment(
        Assignment assignment, Member member, AstFieldDefinition field, Context ctx) {
        if (field.Definition.IsReadOnly || field.Definition.IsConst)
            throw new VmCompileRejectedException(
                $"static field '{field.Name}' is readonly and cannot be assigned.");
        var state = RequireStaticState(ctx);
        var declaring = (AstTypeDefinition)field.DeclaringTypeDefinition;
        var storage = Constant(state.Storage, typeof(VmStaticStorage));
        int slot = state.FieldSlot(field);
        var fieldClr = ErasedClrType(field.MemberTypeDefinition);
        if (fieldClr == typeof(void))
            throw new VmCompileRejectedException($"static field '{field.Name}' has type void.");

        var ring = ctx.OpenRing();
        int valueSlot = ring.Add(CompileNode(assignment.Value, ctx));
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

    /// <summary>The one type-initializer wrapper: when this program has not yet
    /// initialized <paramref name="type"/>'s static fields, run each declaration's
    /// initializer in order and mark it initialized. The mark is set before the
    /// initializers run so a re-entrant read cannot start initialization twice.</summary>
    private static Expression EmitStaticTypeInitialization(AstTypeDefinition type, Context ctx) {
        var state = RequireStaticState(ctx);
        int id = state.TypeId(type);
        var storage = Constant(state.Storage, typeof(VmStaticStorage));
        var already = Call(storage, StaticIsTypeInitializedInfo, Constant(id));
        if (state.CompilingInitializers.Contains(type))
            return Empty();
        state.CompilingInitializers.Add(type);
        try {
            var steps = new List<Expression> {
                Call(storage, StaticMarkTypeInitializedInfo, Constant(id))
            };
            var fields = type.Fields.OfType<AstFieldDefinition>().ToArray();
            foreach (var field in fields) {
                if (!field.IsStatic)
                    continue;
                int slot = state.FieldSlot(field);
                var fieldClr = ErasedClrType(field.MemberTypeDefinition);
                Expression stored;
                if (field.Definition.DefaultValue is { } initializer) {
                    using var scope = ctx.OpenRingScope();
                    var compiled = Compile(initializer, ctx);
                    var read = compiled.RequireResult(initializer).Read(ctx);
                    var word = RingCodec.ToWord(read);
                    stored = Block(
                        compiled.Code,
                        Convert(
                            RingCodec.ToClr(word, fieldClr, initializer, ctx.Analysis, ctx.HeapLocal),
                            typeof(object)));
                }
                else {
                    stored = Convert(Default(fieldClr), typeof(object));
                }
                steps.Add(Call(storage, StaticSetInfo, Constant(slot), stored));
            }
            return IfThen(Not(already), Block(steps));
        }
        finally {
            state.CompilingInitializers.Remove(type);
        }
    }
}
