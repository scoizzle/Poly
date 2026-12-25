using Microsoft.CodeAnalysis;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation.Analysis.Nullability;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Interpretation.Contracts;

namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>
/// Declared contract facts on C# properties, answered only from the binder's resolved property symbol. The canonical
/// scalar comes from the property type (nullable value types unwrapped for the scalar; byte[] is the one binary
/// array). Length/precision/scale come only from recognized attributes on the property, never from CLR capacities:
/// <list type="bullet">
///   <item><c>MaxLength</c> ctor argument 0 or named <c>Length</c>; length unit is Byte for <c>byte[]</c> and Char otherwise.</item>
///   <item><c>StringLength</c> ctor argument 0 or named <c>MaximumLength</c>; <c>MinimumLength</c> is ignored; length unit is
///     Byte for <c>byte[]</c> and Char otherwise.</item>
///   <item><c>Precision</c> ctor argument 0 or named <c>Precision</c>; a two-argument constructor's argument 1 or a named
///     <c>Scale</c> on the same attribute supplies scale.</item>
///   <item><c>Scale</c> ctor argument 0 or named <c>Scale</c>.</item>
/// </list>
/// Attribute class names are matched with or without the <c>Attribute</c> suffix in any namespace. A recognized
/// attribute with no int value, a non-positive length/precision, or a scale outside -84..127 makes the field
/// unsupported with <c>invalid-annotation</c>; distinct values for the same bound make it unsupported with
/// <c>conflicting-annotations</c> and state no bound. A property declared inside a generic type or a nested type inside
/// one is unsupported with <c>generic-containing-type</c>; its declared identity keeps the type arguments. Nullability
/// comes only through <see cref="INullabilityRules"/>:
/// a nullable value type or annotated reference is Nullable, an unannotated reference under enabled annotations is
/// NotNull, an oblivious reference (<c>#nullable disable</c>) is Unknown, and a value type is NotNull.
/// </summary>
internal sealed partial class RoslynTypeSystem : IContractFieldRules {
    private const string UnsupportedTypeGap = "unsupported-csharp-type";
    private const string InvalidAnnotationGap = "invalid-annotation";
    private const string ConflictingAnnotationsGap = "conflicting-annotations";
    private const string GenericContainingTypeGap = "generic-containing-type";

    public ContractFieldMetadata? Field(AnalysisContext context, Node node) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(node);
        if (node is not PropertyDefinitionNode property)
            return null;
        if (property.IndexParameters is { Count: > 0 })
            return null;
        if (context.GetResolvedMember(node) is not RoslynProperty resolved)
            return null;
        var symbol = resolved.Symbol;
        if (symbol.Parameters.Length > 0)
            return null;

        var (type, supported, gapCode) = ScalarOf(symbol.Type);
        var nullability = NullabilityOf(symbol.Type);
        var (bounds, boundsSupported, boundsGap) = BoundsOf(symbol);
        if (supported && !boundsSupported) {
            supported = false;
            gapCode = boundsGap;
        }
        if (InGenericContainingType(symbol)) {
            supported = false;
            gapCode = GenericContainingTypeGap;
        }
        var container = symbol.ContainingType.ToDisplayString(CSharpSpelling.Type);
        var identity = $"{container}.{symbol.Name}";
        var field = new ContractField(
            symbol.Name, type, bounds, nullability,
            new ContractFieldOrigin(
                ContractFieldRole.Property, identity, Container: container, Member: identity));
        return new ContractFieldMetadata(node, null, field, supported, gapCode);
    }

    private static bool InGenericContainingType(IPropertySymbol symbol) {
        for (var type = symbol.ContainingType; type is not null; type = type.ContainingType) {
            if (type.TypeParameters.Length > 0)
                return true;
        }
        return false;
    }

    private (ContractScalar Scalar, bool Supported, string? GapCode) ScalarOf(ITypeSymbol type) {
        var underlying = Unwrap(type);
        if (CanonicalScalar(underlying) is { } canonical)
            return (new ContractScalar("csharp", canonical.Name, canonical.Family), true, null);
        return (new ContractScalar("csharp", "Other", ContractScalarFamily.Other), false, UnsupportedTypeGap);
    }

    private static (string Name, ContractScalarFamily Family)? CanonicalScalar(ITypeSymbol symbol) {
        if (symbol.TypeKind is TypeKind.Dynamic or TypeKind.Error or TypeKind.Enum
            or TypeKind.TypeParameter or TypeKind.Pointer or TypeKind.FunctionPointer)
            return null;
        if (symbol is IArrayTypeSymbol array) {
            return array.Rank == 1
                && array.ElementType is { TypeKind: not TypeKind.Error, SpecialType: SpecialType.System_Byte }
                    ? ("Byte[]", ContractScalarFamily.Binary)
                    : null;
        }
        if (symbol is not INamedTypeSymbol named)
            return null;
        var fullName = named.ToDisplayString(CSharpSpelling.ClrType);
        if (fullName is "System.DateTimeOffset" or "System.TimeSpan" or "System.Guid") {
            return fullName switch {
                "System.DateTimeOffset" => ("DateTimeOffset", ContractScalarFamily.TimestampWithTimeZone),
                "System.TimeSpan" => ("TimeSpan", ContractScalarFamily.Interval),
                _ => ("Guid", ContractScalarFamily.Guid),
            };
        }
        if (named.SpecialType != SpecialType.None) {
            return named.SpecialType switch {
                SpecialType.System_Boolean => ("Boolean", ContractScalarFamily.Boolean),
                SpecialType.System_Char => ("Char", ContractScalarFamily.Text),
                SpecialType.System_SByte => ("SByte", ContractScalarFamily.Integer),
                SpecialType.System_Byte => ("Byte", ContractScalarFamily.Integer),
                SpecialType.System_Int16 => ("Int16", ContractScalarFamily.Integer),
                SpecialType.System_UInt16 => ("UInt16", ContractScalarFamily.Integer),
                SpecialType.System_Int32 => ("Int32", ContractScalarFamily.Integer),
                SpecialType.System_UInt32 => ("UInt32", ContractScalarFamily.Integer),
                SpecialType.System_Int64 => ("Int64", ContractScalarFamily.Integer),
                SpecialType.System_UInt64 => ("UInt64", ContractScalarFamily.Integer),
                SpecialType.System_Single => ("Single", ContractScalarFamily.Float),
                SpecialType.System_Double => ("Double", ContractScalarFamily.Float),
                SpecialType.System_Decimal => ("Decimal", ContractScalarFamily.Decimal),
                SpecialType.System_String => ("String", ContractScalarFamily.Text),
                SpecialType.System_DateTime => ("DateTime", ContractScalarFamily.Timestamp),
                SpecialType.System_Object => ("Object", ContractScalarFamily.Other),
                _ => null,
            };
        }
        return null;
    }

    private ContractNullability NullabilityOf(ITypeSymbol type) {
        var definition = Define(type);
        if (definition is null)
            return ContractNullability.Unknown;
        var annotated = type.NullableAnnotation == NullableAnnotation.Annotated;
        var state = ((INullabilityRules)this).DeclaredNullState(definition, annotated);
        if (state == NullState.NotNull)
            return ContractNullability.NotNull;
        if (state == NullState.MaybeNull)
            return ContractNullability.Nullable;
        return ContractNullability.Unknown;
    }

    private (ContractBounds Bounds, bool Supported, string? GapCode) BoundsOf(IPropertySymbol symbol) {
        var lengths = new List<int>();
        var precisions = new List<int>();
        var scales = new List<int>();
        var invalid = false;
        foreach (var attribute in symbol.GetAttributes()) {
            switch (attribute.AttributeClass?.Name) {
                case "MaxLength" or "MaxLengthAttribute":
                    Collect(attribute, "Length", lengths, static value => value > 0, ref invalid);
                    break;
                case "StringLength" or "StringLengthAttribute":
                    Collect(attribute, "MaximumLength", lengths, static value => value > 0, ref invalid);
                    break;
                case "Precision" or "PrecisionAttribute":
                    CollectPrecision(attribute, precisions, scales, ref invalid);
                    break;
                case "Scale" or "ScaleAttribute":
                    Collect(attribute, "Scale", scales, static value => value is >= -84 and <= 127, ref invalid);
                    break;
            }
        }
        if (invalid)
            return (new ContractBounds(), false, InvalidAnnotationGap);
        if (Conflicts(lengths) || Conflicts(precisions) || Conflicts(scales))
            return (new ContractBounds(), false, ConflictingAnnotationsGap);
        int? length = lengths.Count > 0 ? lengths[0] : null;
        int? precision = precisions.Count > 0 ? precisions[0] : null;
        int? scale = scales.Count > 0 ? scales[0] : null;
        var unit = length is null ? ContractLengthUnit.None
            : IsByteArray(symbol.Type) ? ContractLengthUnit.Byte : ContractLengthUnit.Char;
        return (new ContractBounds(length, unit, precision, scale), true, null);
    }

    private static void Collect(
        AttributeData attribute, string namedName, List<int> values, Func<int, bool> valid, ref bool invalid) {
        var found = false;
        if (attribute.ConstructorArguments.Length > 0) {
            found = true;
            if (TryInt(attribute.ConstructorArguments[0], out var value) && valid(value))
                values.Add(value);
            else
                invalid = true;
        }
        foreach (var named in attribute.NamedArguments) {
            if (!string.Equals(named.Key, namedName, StringComparison.Ordinal))
                continue;
            found = true;
            if (TryInt(named.Value, out var value) && valid(value))
                values.Add(value);
            else
                invalid = true;
        }
        if (!found)
            invalid = true;
    }

    private static void CollectPrecision(
        AttributeData attribute, List<int> precisions, List<int> scales, ref bool invalid) {
        var foundPrecision = false;
        var arguments = attribute.ConstructorArguments;
        if (arguments.Length > 2)
            invalid = true;
        if (arguments.Length > 0) {
            foundPrecision = true;
            if (TryInt(arguments[0], out var precision) && precision > 0)
                precisions.Add(precision);
            else
                invalid = true;
        }
        if (arguments.Length > 1) {
            if (TryInt(arguments[1], out var scale) && scale is >= -84 and <= 127)
                scales.Add(scale);
            else
                invalid = true;
        }
        foreach (var named in attribute.NamedArguments) {
            if (string.Equals(named.Key, "Precision", StringComparison.Ordinal)) {
                foundPrecision = true;
                if (TryInt(named.Value, out var precision) && precision > 0)
                    precisions.Add(precision);
                else
                    invalid = true;
            }
            else if (string.Equals(named.Key, "Scale", StringComparison.Ordinal)) {
                if (TryInt(named.Value, out var scale) && scale is >= -84 and <= 127)
                    scales.Add(scale);
                else
                    invalid = true;
            }
        }
        if (!foundPrecision)
            invalid = true;
    }

    private static bool TryInt(TypedConstant constant, out int value) {
        if (constant is { Kind: TypedConstantKind.Primitive, Value: int number }) {
            value = number;
            return true;
        }
        value = 0;
        return false;
    }

    private static bool Conflicts(List<int> values) =>
        values.Count > 1 && values.Any(value => value != values[0]);

    private bool IsByteArray(ITypeSymbol type) =>
        Unwrap(type) is IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_Byte };
}
