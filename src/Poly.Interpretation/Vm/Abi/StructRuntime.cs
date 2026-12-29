using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Interpretation.Vm.Abi;

/// <summary>
/// Value semantics for declared readonly structs on the VM. A struct value is still
/// the same tagged bag the VM uses for every declared type, but missing and default
/// state is zeroed, and equality, hashing and static object.Equals compare its stored
/// fields instead of the bag reference.
/// </summary>
internal static class StructRuntime {
    internal static bool IsStructType(AstTypeDefinition? type) =>
        type is { Form: TypeDeclarationForm.Struct }
            or { Form: TypeDeclarationForm.Record, Syntax.IsRecordStruct: true };

    internal static bool IsStructValue(object? value) =>
        SyntaxRuntime.TypeOf(value) is { } type && IsStructType(type);

    internal static object? CreateDefault(AstTypeDefinition type) =>
        CreateDefault(type, new HashSet<AstTypeDefinition>(ReferenceEqualityComparer.Instance));

    private static object? CreateDefault(AstTypeDefinition type, HashSet<AstTypeDefinition> active) {
        if (!active.Add(type))
            throw new InvalidOperationException(
                $"cannot create a default value for struct '{type.Name}': its fields form a cycle.");
        try {
            var bag = new Dictionary<string, object?>(StringComparer.Ordinal);
            SyntaxRuntime.Tag(bag, type);
            foreach (var name in RecordRuntime.EqualityFields(type))
                bag[name] = DefaultMemberValue(MemberType(type, name), active);
            return bag;
        }
        finally {
            active.Remove(type);
        }
    }

    private static ITypeDefinition? MemberType(AstTypeDefinition type, string name) {
        foreach (var field in type.Fields) {
            if (field is AstFieldDefinition astField
                && !astField.IsStatic
                && string.Equals(astField.Name, name, StringComparison.Ordinal)
                && ReferenceEquals(astField.DeclaringTypeDefinition, type))
                return astField.MemberTypeDefinition;
        }
        foreach (var property in type.Properties) {
            if (property is AstPropertyDefinition astProperty
                && !astProperty.IsStatic
                && string.Equals(astProperty.Name, name, StringComparison.Ordinal)
                && ReferenceEquals(astProperty.DeclaringTypeDefinition, type))
                return astProperty.MemberTypeDefinition;
        }
        return null;
    }

    private static object? DefaultMemberValue(ITypeDefinition? memberType, HashSet<AstTypeDefinition> active) {
        if (memberType is AstTypeDefinition nested && IsStructType(nested))
            return CreateDefault(nested, active);
        if (memberType is ClrTypeDefinition clr
            && clr.RuntimeType.IsValueType
            && Nullable.GetUnderlyingType(clr.RuntimeType) is null)
            return Activator.CreateInstance(clr.RuntimeType);
        return null;
    }

    internal static bool EqualsObject(object? left, object? right) {
        if (left is null || right is null)
            return ReferenceEquals(left, right);
        if (SyntaxRuntime.TypeOf(left) is not { } leftType || !IsStructType(leftType))
            return object.Equals(left, right);
        if (SyntaxRuntime.TypeOf(right) is not { } rightType || !IsStructType(rightType)
            || !ReferenceEquals(leftType.Syntax, rightType.Syntax))
            return false;
        return RecordRuntime.FieldsEqual(left, right, leftType);
    }

    internal static int GetHashCode(object? value) {
        if (value is null)
            return 0;
        var type = SyntaxRuntime.TypeOf(value);
        return type is not null && IsStructType(type)
            ? RecordRuntime.GetHashCode(value, type)
            : value.GetHashCode();
    }
}
