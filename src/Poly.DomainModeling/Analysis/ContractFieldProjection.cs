using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.Interpretation.Contracts;

using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Projects a domain value type's property onto the shared field-level contract model.
/// Declared facts only: explicit length and required/optional constraints, never guessed.
/// </summary>
internal static class ContractFieldProjection {
    public static ContractField Project(string contractName, ValueType owner, Property property) {
        ArgumentException.ThrowIfNullOrWhiteSpace(contractName);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(property);

        var scalar = new ContractScalar("poly", property.Type.TypeName, FamilyOf(property.Type.TypeName));
        var bounds = BoundsOf(property.Constraints);
        var nullability = NullabilityOf(property.Constraints);
        var origin = new ContractFieldOrigin(
            ContractFieldRole.Property,
            $"{contractName}.{owner.Name}.{property.Name}",
            Container: $"{contractName}.{owner.Name}",
            Member: property.Name,
            Column: null,
            AnchorReference: null,
            ExplicitNotNull: false);
        return new ContractField(property.Name, scalar, bounds, nullability, origin);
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

    private static ContractBounds BoundsOf(IReadOnlyList<Constraint> constraints) {
        foreach (var constraint in constraints) {
            if (constraint is LengthConstraint { MaxLength: > 0 } length)
                return new ContractBounds(Length: length.MaxLength, Unit: ContractLengthUnit.Char);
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
