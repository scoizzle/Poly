using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.Interpretation.Contracts;

using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Projects a domain property or named type onto the shared field-level contract model.
/// Declared facts only: explicit length, range, pattern, equals and required/optional
/// constraints, never guessed.
/// </summary>
internal static class ContractFieldProjection {
    public static ContractField Project(string contractName, ValueType owner, Property property) {
        ArgumentException.ThrowIfNullOrWhiteSpace(contractName);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(property);
        return Project(contractName, owner.Name, property.Name, property);
    }

    public static ContractField Project(
        string contractName,
        string ownerName,
        string memberName,
        Property property) =>
        Project(
            contractName,
            ownerName,
            ContractFieldRole.Property,
            $"{contractName}.{ownerName}.{memberName}",
            Container: $"{contractName}.{ownerName}",
            memberName,
            property);

    public static ContractField ProjectNamedType(
        string contractName, string namedTypeName, Property representative) {
        ArgumentException.ThrowIfNullOrWhiteSpace(contractName);
        ArgumentException.ThrowIfNullOrWhiteSpace(namedTypeName);
        ArgumentNullException.ThrowIfNull(representative);
        return Project(
            contractName,
            namedTypeName,
            ContractFieldRole.Property,
            $"{contractName}.{namedTypeName}",
            Container: null,
            namedTypeName,
            representative);
    }

    private static ContractField Project(
        string contractName,
        string ownerName,
        ContractFieldRole role,
        string identity,
        string? Container,
        string memberName,
        Property property) {
        var scalar = new ContractScalar("poly", property.Type.TypeName, FamilyOf(property.Type.TypeName));
        var constraints = property.Constraints;
        var bounds = BoundsOf(constraints, out var minLength);
        var nullability = NullabilityOf(constraints);
        var origin = new ContractFieldOrigin(
            role,
            identity,
            Container: Container,
            Member: memberName,
            Column: null,
            AnchorReference: null,
            ExplicitNotNull: false);
        var field = new ContractField(property.Name, scalar, bounds, nullability, origin);
        var length = constraints.OfType<LengthConstraint>().FirstOrDefault();
        if (length is not null)
            field = field with { MinLength = length.MinLength };
        var range = constraints.OfType<RangeConstraint>().FirstOrDefault();
        if (range is not null)
            field = field with { RangeMinimum = range.Minimum, RangeMaximum = range.Maximum };
        var patterns = constraints.OfType<PatternConstraint>().Select(static p => p.Pattern).ToList();
        if (patterns.Count > 0)
            field = field with { Patterns = patterns };
        var equals = constraints.OfType<EqualityConstraint>()
            .Select(static e => e.ExpectedValue)
            .Where(static v => v is not null)
            .Cast<object>()
            .ToList();
        if (equals.Count > 0)
            field = field with { EqualsValues = equals };
        return field;
    }

    private static ContractScalarFamily FamilyOf(string typeName) => typeName switch {
        "Text" or "String" => ContractScalarFamily.Text,
        "Number" or "Decimal" => ContractScalarFamily.Decimal,
        "Int" or "Int32" or "Int64" or "Integer" => ContractScalarFamily.Integer,
        "Float" or "Double" => ContractScalarFamily.Float,
        "Boolean" or "Bool" => ContractScalarFamily.Boolean,
        "Date" or "DateOnly" => ContractScalarFamily.Date,
        "DateTime" or "Timestamp" => ContractScalarFamily.Timestamp,
        "TimestampTz" or "DateTimeOffset" => ContractScalarFamily.TimestampWithTimeZone,
        "Duration" or "TimeSpan" => ContractScalarFamily.Interval,
        "Guid" or "Uuid" => ContractScalarFamily.Guid,
        "Binary" => ContractScalarFamily.Binary,
        _ => ContractScalarFamily.Other,
    };

    private static ContractBounds BoundsOf(IReadOnlyList<Constraint> constraints, out int? minLength) {
        minLength = null;
        foreach (var constraint in constraints) {
            if (constraint is LengthConstraint length) {
                minLength = length.MinLength;
                return length.MaxLength < int.MaxValue && length.MaxLength > 0
                    ? new ContractBounds(Length: length.MaxLength, Unit: ContractLengthUnit.Char)
                    : new ContractBounds();
            }
        }
        return new ContractBounds();
    }

    private static ContractNullability NullabilityOf(IReadOnlyList<Constraint> constraints) {
        if (constraints.Any(static constraint => constraint is RequiredConstraint))
            return ContractNullability.NotNull;
        if (constraints.Any(static constraint => constraint is OptionalConstraint))
            return ContractNullability.Nullable;
        return ContractNullability.Unknown;
    }
}
