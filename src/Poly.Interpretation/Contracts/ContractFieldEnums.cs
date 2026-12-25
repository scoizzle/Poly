namespace Poly.Interpretation.Contracts;

/// <summary>The closed length unit a contract field bound is stated in.</summary>
public enum ContractLengthUnit {
    None,
    Byte,
    Char,
}

/// <summary>What a contract field states about null.</summary>
public enum ContractNullability {
    Unknown,
    Nullable,
    NotNull,
}

/// <summary>The closed scalar type family shared across language front ends.</summary>
public enum ContractScalarFamily {
    Unknown,
    Text,
    Integer,
    Decimal,
    Float,
    Boolean,
    Date,
    Timestamp,
    TimestampWithTimeZone,
    Interval,
    Binary,
    Guid,
    Other,
}

/// <summary>The declaration role a contract field came from.</summary>
public enum ContractFieldRole {
    Property,
    Column,
    Variable,
    Parameter,
    RecordField,
    Return,
}

/// <summary>The disagreement dimension a contract field difference belongs to.</summary>
public enum ContractFieldDimension {
    Type,
    LengthPrecisionScale,
    Nullability,
    PercentType,
}

/// <summary>The closed classification of a contract field disagreement.</summary>
public enum ContractFieldDifferenceKind {
    TypeWidening,
    TypeNarrowing,
    TypeLossy,
    TypeCrossFamily,
    LengthWidening,
    LengthNarrowing,
    LengthUnitMismatch,
    NullabilityContradiction,
    NullabilityAnnotationOnly,
    PercentTypeMismatch,
}
