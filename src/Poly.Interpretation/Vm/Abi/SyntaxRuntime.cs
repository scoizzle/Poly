using System.Runtime.CompilerServices;

using Poly.AbstractSyntax.Analysis;
using Poly.Interpretation.Vm;
using Poly.Introspection;

namespace Poly.Interpretation.Vm.Abi;

/// <summary>
/// Runtime identity for bag-backed instances of Syntax-declared types. A bag is a
/// dictionary; the Syntax type that constructed it is recorded here (weakly, keyed
/// by the bag object) so <c>is</c>, casts and interface dispatch can answer by the
/// declared type and its Syntax base/interface lineage instead of the storage
/// dictionary's CLR type.
/// </summary>
internal static class SyntaxRuntime {
    private static readonly ConditionalWeakTable<object, AstTypeDefinition> InstanceTypes = new();
    private static readonly ConditionalWeakTable<object, AstCollectionTypeDefinition> CollectionTypes = new();

    internal static void TagCollection(object? instance, AstCollectionTypeDefinition type) {
        if (instance is not null)
            CollectionTypes.GetValue(instance, _ => type);
    }

    internal static AstCollectionTypeDefinition? CollectionTypeOf(object? instance) =>
        instance is not null && CollectionTypes.TryGetValue(instance, out var type) ? type : null;

    internal static void Tag(object? instance, AstTypeDefinition type) {
        if (instance is IDictionary<string, object?>)
            InstanceTypes.GetValue(instance, _ => type);
    }

    internal static void TagHandle(VmManagedObjectHeap heap, long handle, AstTypeDefinition? type) {
        if (type is null || handle == 0L)
            return;
        Tag(heap.UnsafeGet((int)handle), type);
    }

    internal static AstTypeDefinition? TypeOf(object? instance) =>
        instance is not null && InstanceTypes.TryGetValue(instance, out var type) ? type : null;

    internal static bool IsBag(object? instance) => instance is IDictionary<string, object?>;

    internal static bool HasRecordedType(object? instance) => TypeOf(instance) is not null;

    internal static bool IsRuntimeType(object? instance, AstTypeDefinition type) =>
        TypeOf(instance) is { } runtime
        && (TypeDefinitionExtensions.IsSameType(runtime, type)
            || ReferenceEquals(runtime.Syntax, type.Syntax));

    internal static bool IsInstance(object? instance, AstTypeDefinition target) {
        if (instance is null)
            return false;
        if (!IsBag(instance))
            return false;
        var runtime = TypeOf(instance)
            ?? throw new InvalidOperationException(
                $"VM rejected: a bag instance has no recorded Syntax type (cannot test 'is {target.FullName}').");
        return IsAssignable(runtime, target);
    }

    internal static long TypeAsHandle(VmManagedObjectHeap heap, long handle, AstTypeDefinition target) {
        if (handle == 0L)
            return 0L;
        var instance = heap.UnsafeGet((int)handle);
        return IsInstance(instance, target) ? handle : 0L;
    }

    internal static long CastHandle(VmManagedObjectHeap heap, long handle, AstTypeDefinition target) {
        if (handle == 0L)
            return 0L;
        var instance = heap.UnsafeGet((int)handle);
        if (instance is null)
            return 0L;
        if (!IsInstance(instance, target)) {
            var runtime = TypeOf(instance)?.FullName ?? instance.GetType().Name;
            throw new InvalidCastException(
                $"Cannot convert instance of '{runtime}' to '{target.FullName}'.");
        }
        return handle;
    }

    internal static bool IsAssignable(ITypeDefinition runtime, ITypeDefinition target) {
        if (TypeDefinitionExtensions.IsSameType(runtime, target))
            return true;
        if (runtime is AstTypeDefinition runtimeAst && target is AstTypeDefinition targetAst
            && ReferenceEquals(runtimeAst.Syntax, targetAst.Syntax)
            && !targetAst.IsClosedGeneric)
            return true;
        foreach (var implemented in runtime.Interfaces) {
            if (IsAssignable(implemented, target))
                return true;
        }
        return runtime.BaseType is { } baseType && IsAssignable(baseType, target);
    }
}
