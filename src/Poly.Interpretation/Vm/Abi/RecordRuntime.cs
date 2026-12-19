using System.Text;

using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Interpretation.Vm.Abi;

/// <summary>One member a record's synthesized <c>PrintMembers</c> prints.</summary>
internal sealed record RecordPrintMember(string Name, AstPropertyDefinition? ComputedProperty, Type? MemberClrType, ITypeDefinition? MemberType);

/// <summary>
/// Value semantics for record bags, shared by the emitter's synthesized record members.
/// A record's stored state is the bag's keys for positional parameters, fields and
/// auto-properties; computed getters are not stored and are not compared or hashed.
/// </summary>
internal static class RecordRuntime {
    internal static bool IsTaggedCollection(object? value) =>
        value is not null && SyntaxRuntime.CollectionTypeOf(value) is not null;

    internal static string? CollectionTypeName(object? value) =>
        value is not null && SyntaxRuntime.CollectionTypeOf(value) is { } collection
            ? RuntimeCollectionTypeName(value, collection)
            : null;

    internal static object? DisplayTaggedCollectionOrSelf(object? value) =>
        value is not null && SyntaxRuntime.CollectionTypeOf(value) is { } collection
            ? RuntimeCollectionTypeName(value, collection)
            : value;

    internal static bool IsTaggedSyntax(object? instance) =>
        instance is not null && SyntaxRuntime.TypeOf(instance) is not null;

    internal static string? TaggedSyntaxDisplayName(object? value) {
        if (value is null)
            return null;
        if (SyntaxRuntime.TypeOf(value) is { } type)
            return TryClrTypeDisplayName(type);
        return value.GetType().ToString();
    }

    internal static object? StringConversionArgument(object? value, string boundary) {
        if (value is null)
            return null;
        if (SyntaxRuntime.TypeOf(value) is { Form: TypeDeclarationForm.Record } type)
            throw new RecordClrBoundaryException(type.FullName, boundary);
        if (SyntaxRuntime.CollectionTypeOf(value) is { } collection)
            return RuntimeCollectionTypeName(value, collection);
        return value;
    }

    /// <summary>An erased/open generic collection cannot be named from the Syntax type
    /// alone; its runtime CLR object (for example an <c>object[]</c>) gives the master
    /// fallback name instead of refusing a program that ran before.</summary>
    private static string RuntimeCollectionTypeName(object value, ITypeDefinition collection) =>
        TryClrTypeDisplayName(collection) ?? value.GetType().ToString();

    internal static string? TryClrTypeDisplayName(ITypeDefinition type) {
        try {
            return ClrTypeDisplayName(type);
        }
        catch (VmCompileRejectedException) {
            return null;
        }
    }

    internal static object?[] EnumerableToObjectArray(object? value) {
        if (value is null)
            return [];
        if (value is object?[] array)
            return array;
        if (value is System.Collections.IEnumerable enumerable) {
            var items = new List<object?>();
            foreach (var item in enumerable)
                items.Add(item);
            return items.ToArray();
        }
        throw new InvalidOperationException(
            $"value of type '{value.GetType().Name}' is not enumerable.");
    }

    /// <summary>A VM <c>char[]</c> is stored in <c>long[]</c> slots; convert each slot by the
    /// static element type <c>char</c> for single-argument <c>string.Concat</c>.</summary>
    internal static object?[] CharEnumerableToObjectArray(object? value) {
        if (value is null)
            return [];
        if (value is char[] chars) {
            var items = new object?[chars.Length];
            for (int i = 0; i < chars.Length; i++)
                items[i] = chars[i];
            return items;
        }
        if (value is long[] longs) {
            var items = new object?[longs.Length];
            for (int i = 0; i < longs.Length; i++)
                items[i] = (char)longs[i];
            return items;
        }
        if (value is System.Collections.IEnumerable enumerable) {
            var items = new List<object?>();
            foreach (var item in enumerable)
                items.Add(item is long code ? (char)code : item is char ch ? ch : Convert.ToChar(item));
            return items.ToArray();
        }
        throw new InvalidOperationException(
            $"value of type '{value.GetType().Name}' is not a char enumerable.");
    }

    internal static string CharCollectionToString(object? value) {
        var items = CharEnumerableToObjectArray(value);
        var chars = new char[items.Length];
        for (int i = 0; i < items.Length; i++)
            chars[i] = items[i] is char ch ? ch : '\0';
        return new string(chars);
    }

    internal static string ClrTypeDisplayName(ITypeDefinition type) => type switch {
        AstCollectionTypeDefinition collection => collection.Kind switch {
            CollectionKind.Array => ClrTypeDisplayName(collection.ElementType) + "[]",
            CollectionKind.List => $"System.Collections.Generic.List`1[{ClrTypeDisplayName(collection.ElementType)}]",
            CollectionKind.Set => $"System.Collections.Generic.HashSet`1[{ClrTypeDisplayName(collection.ElementType)}]",
            _ => throw VmUnsupportedTypeName(type)
        },
        AstTypeDefinition ast => FormatSyntaxTypeName(ast),
        ClrTypeDefinition clr => clr.RuntimeType.ToString(),
        _ => throw VmUnsupportedTypeName(type)
    };

    private static string FormatSyntaxTypeName(AstTypeDefinition ast) {
        var name = ast.Namespace is null ? ast.Name : $"{ast.Namespace}.{ast.Name}";
        var parameters = ast.GenericParameters.ToArray();
        if (parameters.Length == 0)
            return name;
        var arguments = ast.ClosedTypeArguments;
        if (arguments is null || arguments.Count != parameters.Length)
            throw VmUnsupportedTypeName(ast);
        return $"{name}`{parameters.Length}[{string.Join(",", arguments.Select(ClrTypeDisplayName))}]";
    }

    private static VmCompileRejectedException VmUnsupportedTypeName(ITypeDefinition type) =>
        new($"array/list type with element '{type.FullName}' has no C# Type.ToString formatting the VM can match.");

    internal static bool IsRecord(AstTypeDefinition? type) =>
        type is { Form: TypeDeclarationForm.Record };

    /// <summary>The record's stored instance fields for equality and hashing, base record fields first.</summary>
    internal static IReadOnlyList<string> EqualityFields(AstTypeDefinition type) {
        var names = new List<string>();
        AddBase(type, names);
        foreach (var name in OwnStoredFieldNames(type))
            if (!names.Contains(name, StringComparer.Ordinal))
                names.Add(name);
        return names;
    }

    private static void AddBase(AstTypeDefinition type, List<string> names) {
        if (type.BaseType is AstTypeDefinition { Form: TypeDeclarationForm.Record } baseRecord) {
            AddBase(baseRecord, names);
            foreach (var field in OwnStoredFieldNames(baseRecord))
                if (!names.Contains(field, StringComparer.Ordinal))
                    names.Add(field);
        }
    }

    private static IEnumerable<string> OwnStoredFieldNames(AstTypeDefinition type) {
        var syntax = type.Syntax;
        if (syntax.PrimaryConstructorParameters is { } primary)
            foreach (var parameter in primary)
                yield return parameter.Name;
        foreach (var field in syntax.Fields ?? [])
            if (!field.IsStatic)
                yield return field.Name;
        foreach (var property in syntax.Properties ?? [])
            if (!property.IsStatic && IsStoredAutoProperty(property))
                yield return property.Name;
    }

    private static bool IsStoredAutoProperty(PropertyDefinitionNode property) =>
        property.IndexParameters is not { Count: > 0 }
        && (property.Getter is null || property.Getter.Body is null);

    /// <summary>The public instance fields and properties C#'s synthesized PrintMembers prints, in C# order.</summary>
    internal static IReadOnlyList<RecordPrintMember> PrintMembers(AstTypeDefinition type) {
        var members = new List<RecordPrintMember>();
        // Base record printed fields first (C# PrintMembers calls base first).
        if (type.BaseType is AstTypeDefinition { Form: TypeDeclarationForm.Record } baseRecord)
            members.AddRange(PrintMembers(baseRecord));
        var syntax = type.Syntax;
        if (syntax.PrimaryConstructorParameters is { } primary) {
            foreach (var parameter in primary) {
                var property = type.Properties.OfType<AstPropertyDefinition>()
                    .FirstOrDefault(p => string.Equals(p.Name, parameter.Name, StringComparison.Ordinal)
                        && ReferenceEquals(p.DeclaringTypeDefinition, type));
                members.Add(new RecordPrintMember(parameter.Name,
                    property is not null && HasComputedGetter(property) ? property : null,
                    property?.MemberTypeDefinition.GetRuntimeType(),
                    property?.MemberTypeDefinition));
            }
        }
        if (syntax.DeclarationOrder is { Count: > 0 } declarationOrder) {
            foreach (var member in declarationOrder) {
                if (member is FieldDefinitionNode field) {
                    if (field.IsStatic || field.AccessModifier != AccessModifier.Public)
                        continue;
                    if (members.Any(m => m.Name == field.Name))
                        continue;
                    var astField = type.Fields.OfType<AstFieldDefinition>()
                        .FirstOrDefault(f => string.Equals(f.Name, field.Name, StringComparison.Ordinal)
                            && ReferenceEquals(f.DeclaringTypeDefinition, type));
                    members.Add(new RecordPrintMember(field.Name, null, null,
                        astField?.MemberTypeDefinition));
                }
                else if (member is PropertyDefinitionNode property) {
                    if (property.IsStatic || property.AccessModifier != AccessModifier.Public
                        || property.IndexParameters is { Count: > 0 })
                        continue;
                    if (members.Any(m => m.Name == property.Name))
                        continue;
                    var ast = type.Properties.OfType<AstPropertyDefinition>()
                        .FirstOrDefault(p => string.Equals(p.Name, property.Name, StringComparison.Ordinal)
                            && ReferenceEquals(p.DeclaringTypeDefinition, type));
                    members.Add(new RecordPrintMember(property.Name,
                        ast is not null && HasComputedGetter(ast) ? ast : null,
                        ast?.MemberTypeDefinition.GetRuntimeType(),
                        ast?.MemberTypeDefinition));
                }
            }
            return members;
        }
        foreach (var field in syntax.Fields ?? []) {
            if (field.IsStatic || field.AccessModifier != AccessModifier.Public)
                continue;
            if (members.Any(m => m.Name == field.Name))
                continue;
            var astField = type.Fields.OfType<AstFieldDefinition>()
                .FirstOrDefault(f => string.Equals(f.Name, field.Name, StringComparison.Ordinal)
                    && ReferenceEquals(f.DeclaringTypeDefinition, type));
            members.Add(new RecordPrintMember(field.Name, null, null,
                astField?.MemberTypeDefinition));
        }
        foreach (var property in syntax.Properties ?? []) {
            if (property.IsStatic || property.AccessModifier != AccessModifier.Public
                || property.IndexParameters is { Count: > 0 })
                continue;
            if (syntax.PrimaryConstructorParameters?.Any(p => p.Name == property.Name) == true)
                continue;
            var ast = type.Properties.OfType<AstPropertyDefinition>()
                .FirstOrDefault(p => string.Equals(p.Name, property.Name, StringComparison.Ordinal)
                    && ReferenceEquals(p.DeclaringTypeDefinition, type));
            members.Add(new RecordPrintMember(property.Name,
                ast is not null && HasComputedGetter(ast) ? ast : null,
                ast?.MemberTypeDefinition.GetRuntimeType(),
                ast?.MemberTypeDefinition));
        }
        return members;
    }

    private static bool HasComputedGetter(AstPropertyDefinition property) =>
        property.Definition.Getter?.Body is not null;

    internal static bool HasUserEqualsTyped(AstTypeDefinition type) =>
        type.Methods.OfType<AstMethodDefinition>().Any(m =>
            !m.IsStatic
            && string.Equals(m.Name, "Equals", StringComparison.Ordinal)
            && m.Parameters.Count() == 1
            && TypeDefinitionExtensions.IsSameType(m.Parameters.First().ParameterTypeDefinition, type));

    internal static AstMethodDefinition? UserPrintMembers(AstTypeDefinition type) =>
        type.Methods.OfType<AstMethodDefinition>().FirstOrDefault(m =>
            !m.IsStatic
            && string.Equals(m.Name, "PrintMembers", StringComparison.Ordinal)
            && m.Parameters.Count() == 1
            && ReferenceEquals(m.DeclaringTypeDefinition, type));

    internal static AstMethodDefinition? UserEqualsTyped(AstTypeDefinition type) =>
        type.Methods.OfType<AstMethodDefinition>().FirstOrDefault(m =>
            !m.IsStatic
            && string.Equals(m.Name, "Equals", StringComparison.Ordinal)
            && m.Parameters.Count() == 1
            && ReferenceEquals(m.DeclaringTypeDefinition, type)
            && TypeDefinitionExtensions.IsSameType(m.Parameters.First().ParameterTypeDefinition, type));

    internal static AstMethodDefinition? UserToString(AstTypeDefinition type) =>
        type.Methods.OfType<AstMethodDefinition>().FirstOrDefault(m =>
            !m.IsStatic
            && string.Equals(m.Name, "ToString", StringComparison.Ordinal)
            && m.Parameters.Count() == 0
            && ReferenceEquals(m.DeclaringTypeDefinition, type))
        ?? type.Methods.OfType<AstMethodDefinition>().FirstOrDefault(m =>
            !m.IsStatic
            && string.Equals(m.Name, "ToString", StringComparison.Ordinal)
            && m.Parameters.Count() == 0);

    internal static object? CloneRecord(object? instance, AstTypeDefinition type) {
        if (instance is not IDictionary<string, object?> bag)
            throw new InvalidOperationException("with expression requires a record instance.");
        var clone = new Dictionary<string, object?>(bag, StringComparer.Ordinal);
        var runtime = SyntaxRuntime.TypeOf(instance) ?? type;
        SyntaxRuntime.Tag(clone, runtime);
        return clone;
    }

    internal static void SetMember(object instance, string name, object? value) {
        if (instance is not IDictionary<string, object?> bag)
            throw new InvalidOperationException("with expression requires a record instance.");
        bag[name] = value;
    }

    internal static bool IsTaggedRecord(object? instance) =>
        instance is not null && SyntaxRuntime.TypeOf(instance) is { Form: TypeDeclarationForm.Record };

    internal static object? GuardRecordToClr(object? value, string boundary, Type? enumerableElementType) {
        if (value is null || value is string)
            return value;
        if (SyntaxRuntime.TypeOf(value) is { Form: TypeDeclarationForm.Record } type)
            throw new RecordClrBoundaryException(type.FullName, boundary);
        if (value is System.Collections.IEnumerable sequence) {
            if (IsMaterializedCollection(value)) {
                foreach (var element in sequence)
                    ThrowIfRecordElement(element, boundary);
                return value;
            }
            if (enumerableElementType is not null) {
                var elementType = enumerableElementType.ContainsGenericParameters
                    ? typeof(object)
                    : enumerableElementType;
                var wrapperType = typeof(RecordGuardingEnumerable<>).MakeGenericType(elementType);
                return Activator.CreateInstance(wrapperType, sequence, boundary);
            }
            return value;
        }
        return value;
    }

    private static bool IsMaterializedCollection(object value) {
        if (value is System.Collections.ICollection or System.Collections.IList)
            return true;
        foreach (var implemented in value.GetType().GetInterfaces()) {
            if (implemented.IsGenericType
                && implemented.GetGenericTypeDefinition() == typeof(ICollection<>))
                return true;
        }
        return false;
    }

    private static void ThrowIfRecordElement(object? element, string boundary) {
        if (element is not null && SyntaxRuntime.TypeOf(element) is { Form: TypeDeclarationForm.Record } type)
            throw new RecordClrBoundaryException(type.FullName, boundary);
    }

    internal static void ThrowIfRecordElementFromEnumerable(object? element, string boundary) =>
        ThrowIfRecordElement(element, boundary);

    internal static void RejectObjectTypedRecordDispatch(object? instance, string member) {
        if (instance is not null && SyntaxRuntime.TypeOf(instance) is { Form: TypeDeclarationForm.Record } type)
            throw new RecordClrBoundaryException(type.FullName, $"object.{member}");
    }

    internal static object? ReadMember(object? instance, string name) =>
        instance is IDictionary<string, object?> bag && bag.TryGetValue(name, out var value) ? value : null;

    internal static bool IsRuntimeSyntaxRecord(object? instance, AstTypeDefinition type) =>
        SyntaxRuntime.TypeOf(instance) is { } runtime && ReferenceEquals(runtime.Syntax, type.Syntax);

    internal static bool IsInstanceOf(object? value, AstTypeDefinition target) {
        if (value is null)
            return false;
        var runtime = SyntaxRuntime.TypeOf(value);
        return runtime is not null && SyntaxRuntime.IsAssignable(runtime, target);
    }

    internal static bool EqualsObject(object? left, object? right, AstTypeDefinition declaredType) {
        if (left is null || right is null)
            return left is null && right is null;
        var leftType = SyntaxRuntime.TypeOf(left);
        var rightType = SyntaxRuntime.TypeOf(right);
        if (leftType is null || rightType is null || !IsRecord(leftType) || !IsRecord(rightType))
            return object.Equals(left, right);
        // EqualityContract: a derived record never equals its base instance (type identity, not name).
        if (!ReferenceEquals(leftType.Syntax, rightType.Syntax))
            return false;
        return FieldsEqual(left, right, leftType);
    }

    private static bool FieldsEqual(object left, object right, AstTypeDefinition type) {
        foreach (var name in EqualityFields(type)) {
            var a = ReadMember(left, name);
            var b = ReadMember(right, name);
            if (!ValueEquals(a, b))
                return false;
        }
        return true;
    }

    private static bool ValueEquals(object? left, object? right) {
        if (ReferenceEquals(left, right))
            return true;
        if (left is null || right is null)
            return false;
        var lt = SyntaxRuntime.TypeOf(left);
        var rt = SyntaxRuntime.TypeOf(right);
        if (lt is not null && rt is not null && IsRecord(lt) && IsRecord(rt))
            return EqualsObject(left, right, lt);
        return object.Equals(left, right);
    }

    internal static int GetHashCode(object? instance, AstTypeDefinition type) {
        if (instance is null)
            return 0;
        var runtime = SyntaxRuntime.TypeOf(instance) ?? type;
        unchecked {
            var hash = 0;
            hash = hash * -1521134295 + EqualityContractHash(runtime);
            foreach (var name in EqualityFields(runtime)) {
                var value = ReadMember(instance, name);
                hash = hash * -1521134295 + ValueHash(value);
            }
            return hash;
        }
    }

    private static int EqualityContractHash(AstTypeDefinition type) =>
        StringComparer.Ordinal.GetHashCode(type.FullName);

    private static int ValueHash(object? value) {
        if (value is null)
            return 0;
        var type = SyntaxRuntime.TypeOf(value);
        if (type is not null && IsRecord(type))
            return GetHashCode(value, type);
        return value.GetHashCode();
    }

    /// <summary>The synthesized ToString over stored public fields/properties, for nested values in a
    /// built string. Computed getters cannot run from this runtime helper; the emitter's own
    /// ToString evaluates them.</summary>
    internal static string FormatSynthesized(object? instance, AstTypeDefinition type) {
        if (instance is null)
            return "";
        var runtime = SyntaxRuntime.TypeOf(instance) ?? type;
        var members = PrintMembers(runtime).Where(m => m.ComputedProperty is null).ToArray();
        var sb = new StringBuilder();
        sb.Append(runtime.Name);
        sb.Append(" { ");
        for (var i = 0; i < members.Length; i++) {
            if (i > 0)
                sb.Append(", ");
            sb.Append(members[i].Name);
            sb.Append(" = ");
            AppendValue(sb, ReadMember(instance, members[i].Name));
        }
        if (members.Length > 0)
            sb.Append(' ');
        sb.Append('}');
        return sb.ToString();
    }

    internal static void AppendValue(StringBuilder sb, object? value) {
        if (value is null)
            return;
        var type = SyntaxRuntime.TypeOf(value);
        if (type is not null && IsRecord(type))
            sb.Append(FormatSynthesized(value, type));
        else if (type is not null) {
            if (TryClrTypeDisplayName(type) is { } name)
                sb.Append(name);
            else
                sb.Append(value);
        }
        else if (SyntaxRuntime.CollectionTypeOf(value) is { } collection)
            sb.Append(RuntimeCollectionTypeName(value, collection));
        else
            sb.Append(value);
    }

    internal static object? DisplayValue(object? value) {
        if (value is null)
            return null;
        var type = SyntaxRuntime.TypeOf(value);
        if (type is not null && IsRecord(type))
            return FormatSynthesized(value, type);
        if (SyntaxRuntime.CollectionTypeOf(value) is { } collection)
            return RuntimeCollectionTypeName(value, collection);
        return value;
    }
}

/// <summary>Guarding iterator: yields elements unchanged and throws <see cref="RecordClrBoundaryException"/> on the first VM record.</summary>
internal sealed class RecordGuardingEnumerable<T>(System.Collections.IEnumerable source, string boundary)
    : System.Collections.Generic.IEnumerable<T> {
    public System.Collections.Generic.IEnumerator<T> GetEnumerator() {
        foreach (var element in source) {
            RecordRuntime.ThrowIfRecordElementFromEnumerable(element, boundary);
            yield return (T)element!;
        }
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
