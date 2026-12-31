using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;

namespace Poly.DomainModeling.Ontology.Contract;

/// <summary>One member of a contract value/reference shape: its CLR name, authored domain name, domain type and enum nullability.</summary>
public sealed record ContractValueMember(
    string Name,
    string DomainName,
    string TypeName,
    bool IsEnum);

/// <summary>
/// The single contract value/reference shape: member naming, domain-type-to-CLR mapping, enum nullability
/// and body-key reference members. The workspace C# contracts emitter and domain lowering both read it,
/// so a contract record cannot take one shape in <c>Contracts/*.cs</c> and another in generated domain code.
/// </summary>
public static class ContractValueShape {
    /// <summary>The PascalCase CLR member name for an authored domain property.</summary>
    public static string PropertyName(string domainName) => DomainTypeMapping.ToPascalCase(domainName);

    /// <summary>The C# spelling of a primitive domain type, or the type name itself for a custom type.</summary>
    public static string ClrTypeName(string domainTypeName) => domainTypeName switch {
        "Text" or "String" => "string",
        "Number" or "Int64" => "long",
        "Int" or "Int32" => "int",
        "Boolean" or "Bool" => "bool",
        "Decimal" => "decimal",
        "Float" or "Double" => "double",
        "Float32" => "float",
        "Uuid" or "Guid" => "Guid",
        "Date" => "DateOnly",
        "Time" => "TimeOnly",
        "DateTime" or "Timestamp" => "DateTime",
        "Duration" or "TimeSpan" => "TimeSpan",
        "Binary" => "byte[]",
        _ => domainTypeName,
    };

    /// <summary>
    /// True when a contract signature type is owned by the contract surface (a payload/reference type it
    /// exports) or is a built-in CLR primitive. A type the contract does not export cannot appear on its
    /// generated access interface.
    /// </summary>
    public static bool IsContractOwnedType(ImportedContract surface, string? typeName) {
        ArgumentNullException.ThrowIfNull(surface);
        if (typeName is null || IsBuiltInClrType(typeName))
            return true;
        return surface.Types.Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))
            || surface.Enums.Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))
            || surface.EntityKeys.Any(key => string.Equals(key.ReferenceTypeName, typeName, StringComparison.Ordinal));
    }

    /// <summary>True when <see cref="ClrTypeName"/> spells a C# keyword/prelude type rather than a domain type name.</summary>
    public static bool IsBuiltInClrType(string domainTypeName) => domainTypeName is
        "Text" or "String" or "Number" or "Int64" or "Int" or "Int32" or "Boolean" or "Bool"
        or "Decimal" or "Float" or "Double" or "Float32" or "Uuid" or "Guid"
        or "Date" or "Time" or "DateTime" or "Timestamp" or "Duration" or "TimeSpan" or "Binary";

    /// <summary>One value/reference type's members under the shared naming and enum-nullability rule.</summary>
    public static IReadOnlyList<ContractValueMember> Members(ValueType valueType, Func<string, bool> isEnum) {
        ArgumentNullException.ThrowIfNull(valueType);
        ArgumentNullException.ThrowIfNull(isEnum);
        return [.. valueType.Properties.Select(property =>
            new ContractValueMember(
                PropertyName(property.Name),
                property.Name,
                property.Type.TypeName,
                isEnum(property.Type.TypeName)))];
    }

    /// <summary>The members of an imported contract value type, with that contract's exported enums as the enum set.</summary>
    public static IReadOnlyList<ContractValueMember> Members(ImportedContract surface, ValueType valueType) {
        ArgumentNullException.ThrowIfNull(surface);
        return Members(valueType, name => surface.Enums.Any(candidate =>
            string.Equals(candidate.Name, name, StringComparison.Ordinal)));
    }

    /// <summary>The members of a producer entity's payload-only reference record (<c>{Entity}Ref</c>).</summary>
    public static IReadOnlyList<ContractValueMember> EntityReferenceMembers(ImportedContract surface, ContractEntityKey entityKey) {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(entityKey);
        return Members(surface, entityKey.ToReferenceValueType());
    }

    /// <summary>
    /// True when <paramref name="typeName"/> is emitted into the workspace <c>Contracts</c> project as a
    /// value/reference record (an internal or public local value type on the family surface, or an imported
    /// contract value/entity-reference type). Those are value structs and non-nullable at action entries;
    /// private local value types remain classes.
    /// </summary>
    public static bool IsWorkspaceContractValueType(Domain domain, string typeName) {
        ArgumentNullException.ThrowIfNull(domain);
        if (!DomainAccess.WorkspaceDomainApi(domain))
            return false;
        if (domain.Types.OfType<ValueType>().Any(type =>
                type.Visibility >= Visibility.Internal && string.Equals(type.Name, typeName, StringComparison.Ordinal)))
            return true;
        return domain.ImportedContracts.Any(contract =>
            contract.Types.Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))
            || contract.EntityKeys.Any(key => string.Equals(key.ReferenceTypeName, typeName, StringComparison.Ordinal)));
    }
}
