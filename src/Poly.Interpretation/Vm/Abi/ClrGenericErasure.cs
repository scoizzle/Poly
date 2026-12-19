using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Interpretation.Vm.Abi;

/// <summary>
/// A Syntax-declared class has no CLR type of its own: its VM runtime type is the bag
/// dictionary. A CLR generic closed over a Syntax-declared type is therefore closed over
/// <c>object</c> in the VM: the type argument is a compile-time fact, erased in the
/// representation. Erasure is decided from the syntax type arguments that actually
/// resolved to a Syntax-declared type, never by matching CLR runtime types after the fact,
/// so a genuine CLR generic such as <c>List&lt;IDictionary&lt;string, object&gt;&gt;</c>
/// stays itself.
/// </summary>
internal static class ClrGenericErasure {
    /// <summary>The erased definition for a CLR generic closed over Syntax-declared type
    /// arguments, or the same definition when nothing erases. A constraint the erased
    /// closure cannot satisfy throws <see cref="ArgumentException"/> so the caller can
    /// report it.</summary>
    internal static ITypeDefinition Erase(
        ITypeDefinition definition,
        IReadOnlyList<Node>? typeArguments,
        Func<Node, ITypeDefinition?> resolveArgument) {
        if (definition is not ClrTypeDefinition clr
            || clr.RuntimeType is not { IsConstructedGenericType: true } runtime
            || typeArguments is not { Count: > 0 }
            || runtime.GetGenericArguments().Length != typeArguments.Count)
            return definition;
        var existing = runtime.GetGenericArguments();
        var arguments = new Type[existing.Length];
        var changed = false;
        for (int i = 0; i < arguments.Length; i++) {
            var resolved = resolveArgument(typeArguments[i]);
            var target = resolved switch {
                AstTypeDefinition or AstCollectionTypeDefinition => typeof(object),
                null => existing[i],
                _ => resolved.GetRuntimeType() ?? existing[i]
            };
            arguments[i] = target;
            changed |= target != existing[i];
        }
        if (!changed)
            return definition;
        return ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(
            runtime.GetGenericTypeDefinition().MakeGenericType(arguments));
    }
}
