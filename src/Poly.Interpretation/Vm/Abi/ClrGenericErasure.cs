using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Interpretation.Vm.Abi;

/// <summary>
/// A Syntax-declared class has no CLR type of its own: its VM runtime type is the bag
/// dictionary (<see cref="IDictionary{TKey, TValue}"/>), and a Syntax collection is
/// <see cref="System.Collections.IList"/>. A CLR generic closed over one of those is
/// therefore closed over <c>object</c> in the VM: the type argument is a compile-time
/// fact, erased in the representation.
/// </summary>
internal static class ClrGenericErasure {
    private static readonly Type BagType = typeof(IDictionary<string, object>);

    /// <summary>The runtime type with every Syntax stand-in generic argument replaced
    /// by <c>object</c>, recursively through nested generic arguments.</summary>
    internal static Type EraseRuntimeType(Type runtimeType) {
        if (runtimeType.IsArray)
            return EraseRuntimeType(runtimeType.GetElementType()!) is var element && element != runtimeType.GetElementType()
                ? element.MakeArrayType()
                : runtimeType;
        if (!runtimeType.IsGenericType)
            return runtimeType;
        var arguments = runtimeType.GetGenericArguments();
        var changed = false;
        for (int i = 0; i < arguments.Length; i++) {
            var erased = IsSyntaxStandIn(arguments[i])
                ? typeof(object)
                : EraseRuntimeType(arguments[i]);
            if (erased != arguments[i])
                changed = true;
            arguments[i] = erased;
        }
        return changed ? runtimeType.GetGenericTypeDefinition().MakeGenericType(arguments) : runtimeType;
    }

    /// <summary>The erased definition for a CLR generic closed over a Syntax type, or
    /// the same definition when nothing erases. A constraint the erased closure cannot
    /// satisfy throws <see cref="ArgumentException"/> so the caller can report it.</summary>
    internal static ITypeDefinition Erase(ITypeDefinition definition) {
        if (definition is not ClrTypeDefinition clr)
            return definition;
        var erased = EraseRuntimeType(clr.RuntimeType);
        if (erased == clr.RuntimeType)
            return definition;
        return ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(erased);
    }

    internal static bool IsSyntaxStandIn(Type type) =>
        type == BagType || type == typeof(System.Collections.IList);
}
