using Poly.AbstractSyntax.Analysis;
using Poly.Interpretation.Vm.Abi;
using Poly.Introspection;

namespace Poly.Interpretation;

/// <summary>
/// The host-facing view of a VM Syntax bag's recorded type: the <c>SyntaxRuntime</c> tag
/// answers whether a host dictionary is an instance of a declared Syntax type without
/// running a VM expression. Untagged host dictionaries return null / are not assignable.
/// </summary>
public static class SyntaxBagTypes {
    /// <summary>The Syntax type recorded for <paramref name="instance"/>, or null when untagged.</summary>
    public static AstTypeDefinition? TypeOf(object? instance) => SyntaxRuntime.TypeOf(instance);

    /// <summary>
    /// Creates a bag carrying <paramref name="type"/>'s runtime tag and the supplied member
    /// values, for a host handing an instance of a declared Syntax type into the VM (#1504).
    /// </summary>
    public static IDictionary<string, object?> CreateBag(
        AstTypeDefinition type, IReadOnlyDictionary<string, object?> members) {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(members);
        var bag = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in members)
            bag[name] = value;
        SyntaxRuntime.Tag(bag, type);
        return bag;
    }

    /// <summary>True when the bag's recorded Syntax type implements <c>Poly.Runtime.IStoragePort</c>.</summary>
    public static bool IsStoragePort(object? instance) =>
        SyntaxRuntime.TypeOf(instance) is { } tag && ImplementsStoragePort(tag);

    private static bool ImplementsStoragePort(ITypeDefinition type) {
        if (string.Equals(type.Namespace, "Poly.Runtime", StringComparison.Ordinal)
            && string.Equals(type.Name, "IStoragePort", StringComparison.Ordinal))
            return true;
        foreach (var contract in type.Interfaces) {
            if (ImplementsStoragePort(contract))
                return true;
        }
        return type.BaseType is { } baseType && ImplementsStoragePort(baseType);
    }
}
