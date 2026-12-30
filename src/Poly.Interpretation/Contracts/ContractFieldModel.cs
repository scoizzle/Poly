namespace Poly.Interpretation.Contracts;

internal static class ContractValidation {
    public static string Required(string? value, string name) {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Value must be non-blank.", name);
        return value;
    }

    public static string? Optional(string? value, string name) {
        if (value is null)
            return null;
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Value must be non-blank when provided.", name);
        return value;
    }

    public static T Defined<T>(T value, string name) where T : struct, Enum {
        if (!Enum.IsDefined(value))
            throw new ArgumentOutOfRangeException(name, value, "Value is not a defined enum member.");
        return value;
    }

    public static T RequiredRef<T>(T? value, string name) where T : class =>
        value ?? throw new ArgumentNullException(name);
}

/// <summary>A schema column reference. <paramref name="Owner"/> is optional; table and column are required.</summary>
public sealed record ContractColumnRef(string? Owner, string Table, string Column) {
    public string? Owner { get; } = ContractValidation.Optional(Owner, nameof(Owner));
    public string Table { get; } = ContractValidation.Required(Table, nameof(Table));
    public string Column { get; } = ContractValidation.Required(Column, nameof(Column));
}

/// <summary>A canonical scalar in one type system (<c>poly</c>, <c>csharp</c>, <c>oracle</c>).</summary>
public sealed record ContractScalar(string TypeSystem, string Name, ContractScalarFamily Family) {
    public string TypeSystem { get; } = ContractValidation.Required(TypeSystem, nameof(TypeSystem));
    public string Name { get; } = ContractValidation.Required(Name, nameof(Name));
    public ContractScalarFamily Family { get; } = ContractValidation.Defined(Family, nameof(Family));
}

/// <summary>Declared length/precision/scale facts. Null means unknown or unconstrained, depending on context.</summary>
public sealed record ContractBounds(
    int? Length = null,
    ContractLengthUnit Unit = ContractLengthUnit.None,
    int? Precision = null,
    int? Scale = null) {
    public int? Length { get; } = ValidateLength(Length, nameof(Length));
    public ContractLengthUnit Unit { get; } = ValidateUnit(Length, Unit, nameof(Unit));
    public int? Precision { get; } = ValidatePrecision(Precision, nameof(Precision));
    public int? Scale { get; } = ValidateScale(Scale, nameof(Scale));

    private static int? ValidateLength(int? value, string name) {
        if (value is null)
            return null;
        if (value <= 0)
            throw new ArgumentOutOfRangeException(name, value, "Length must be positive.");
        return value;
    }

    private static ContractLengthUnit ValidateUnit(int? length, ContractLengthUnit unit, string name) {
        ContractValidation.Defined(unit, name);
        if (length is null) {
            if (unit != ContractLengthUnit.None)
                throw new ArgumentException("Unit must be None when Length is null.", name);
        }
        else if (unit is not (ContractLengthUnit.Byte or ContractLengthUnit.Char)) {
            throw new ArgumentException("Unit must be Byte or Char when Length is present.", name);
        }
        return unit;
    }

    private static int? ValidatePrecision(int? value, string name) {
        if (value is null)
            return null;
        if (value <= 0)
            throw new ArgumentOutOfRangeException(name, value, "Precision must be positive.");
        return value;
    }

    private static int? ValidateScale(int? value, string name) {
        if (value is null)
            return null;
        if (value is < -84 or > 127)
            throw new ArgumentOutOfRangeException(name, value, "Scale must be between -84 and 127.");
        return value;
    }
}

/// <summary>Where a field is declared: role, identity, optional container/member/anchor and explicit NOT NULL mark.</summary>
public sealed record ContractFieldOrigin(
    ContractFieldRole Role,
    string Identity,
    string? Container = null,
    string? Member = null,
    ContractColumnRef? Column = null,
    string? AnchorReference = null,
    bool ExplicitNotNull = false) {
    public ContractFieldRole Role { get; } = ContractValidation.Defined(Role, nameof(Role));
    public string Identity { get; } = ContractValidation.Required(Identity, nameof(Identity));
    public string? Container { get; } = ContractValidation.Optional(Container, nameof(Container));
    public string? Member { get; } = ContractValidation.Optional(Member, nameof(Member));
    public ContractColumnRef? Column { get; } = Column;
    public string? AnchorReference { get; } = ContractValidation.Optional(AnchorReference, nameof(AnchorReference));
    public bool ExplicitNotNull { get; } = ExplicitNotNull;
}

/// <summary>One declared field in the shared contract model.</summary>
public sealed record ContractField(
    string Name,
    ContractScalar Type,
    ContractBounds Bounds,
    ContractNullability Nullability,
    ContractFieldOrigin Origin) {
    public string Name { get; } = ContractValidation.Required(Name, nameof(Name));
    public ContractScalar Type { get; } = ContractValidation.RequiredRef(Type, nameof(Type));
    public ContractBounds Bounds { get; } = ContractValidation.RequiredRef(Bounds, nameof(Bounds));
    public ContractNullability Nullability { get; } = ContractValidation.Defined(Nullability, nameof(Nullability));
    public ContractFieldOrigin Origin { get; } = ContractValidation.RequiredRef(Origin, nameof(Origin));

    /// <summary>Declared minimum length when the field carries a bounded <c>length(min, max)</c>.</summary>
    public int? MinLength { get; init; }

    /// <summary>Declared inclusive lower range bound when the field carries <c>range(...)</c>.</summary>
    public object? RangeMinimum { get; init; }

    /// <summary>Declared inclusive upper range bound when the field carries <c>range(...)</c>.</summary>
    public object? RangeMaximum { get; init; }

    /// <summary>Declared pattern facts (<c>pattern(...)</c>), in declaration order.</summary>
    public IReadOnlyList<string> Patterns { get; init; } = Array.Empty<string>();

    /// <summary>Declared equality values (<c>equals(...)</c>).</summary>
    public IReadOnlyList<object> EqualsValues { get; init; } = Array.Empty<object>();

    public bool Equals(ContractField? other) =>
        other is not null
        && string.Equals(Name, other.Name, StringComparison.Ordinal)
        && Type == other.Type
        && Bounds == other.Bounds
        && Nullability == other.Nullability
        && Origin == other.Origin
        && MinLength == other.MinLength
        && Equals(RangeMinimum, other.RangeMinimum)
        && Equals(RangeMaximum, other.RangeMaximum)
        && Patterns.SequenceEqual(other.Patterns, StringComparer.Ordinal)
        && EqualsValues.SequenceEqual(other.EqualsValues);

    public override int GetHashCode() {
        var hash = new HashCode();
        hash.Add(Name, StringComparer.Ordinal);
        hash.Add(Type);
        hash.Add(Bounds);
        hash.Add(Nullability);
        hash.Add(Origin);
        hash.Add(MinLength);
        hash.Add(RangeMinimum);
        hash.Add(RangeMaximum);
        foreach (var pattern in Patterns)
            hash.Add(pattern, StringComparer.Ordinal);
        foreach (var value in EqualsValues)
            hash.Add(value);
        return hash.ToHashCode();
    }
}

/// <summary>One explicit map edge from a remote field identity to a local field identity.</summary>
public sealed record ContractFieldMap {
    private string _remoteFieldName;
    private string _localFieldName;

    public ContractFieldMap(string RemoteFieldName, string LocalFieldName) {
        _remoteFieldName = ContractValidation.Required(RemoteFieldName, nameof(RemoteFieldName));
        _localFieldName = ContractValidation.Required(LocalFieldName, nameof(LocalFieldName));
    }

    public string RemoteFieldName {
        get => _remoteFieldName;
        init => _remoteFieldName = ContractValidation.Required(value, nameof(RemoteFieldName));
    }

    public string LocalFieldName {
        get => _localFieldName;
        init => _localFieldName = ContractValidation.Required(value, nameof(LocalFieldName));
    }

    public void Deconstruct(out string RemoteFieldName, out string LocalFieldName) {
        RemoteFieldName = _remoteFieldName;
        LocalFieldName = _localFieldName;
    }
}
