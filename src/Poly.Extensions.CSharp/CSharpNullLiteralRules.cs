using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Extensions.CSharp;

/// <summary>C#'s null literal conversion: into a reference type or a <c>Nullable&lt;T&gt;</c>, never a non-nullable value.</summary>
internal sealed class CSharpNullLiteralRules : INullLiteralConversionRules {
    public static CSharpNullLiteralRules Instance { get; } = new();

    public ConversionKind? NullLiteralConversion(ITypeDefinition target) {
        ArgumentNullException.ThrowIfNull(target);
        if (target.TryGetRuntimeType(out var runtimeType) && runtimeType.IsByRef)
            return null;
        var system = CSharpTypeSystem.Shared;
        if (system.NullableOf(target) is not null)
            return ConversionKind.BuiltIn;
        var valueType = system.IsEnumType(target)
            || system.ShapeOf(target) is not null
            || system.HasValueSemantics(target);
        return valueType ? null : ConversionKind.ReferenceOrBoxing;
    }
}
