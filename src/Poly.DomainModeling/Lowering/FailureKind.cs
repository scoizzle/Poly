namespace Poly.DomainModeling.Lowering;

/// <summary>
/// Single source for the closed, append-only set of domain failure kinds. The support
/// scaffold's <c>Poly.Runtime.DomainFailureKind</c> enum definition is generated from
/// this table (slice 16c); lowering keeps naming the CLR shape until slice 16d switches
/// the module over. The values are the wire contract values and must match
/// <c>Poly.Runtime.DomainFailureKind</c>.
/// </summary>
internal enum FailureKind {
    Required = 0,
    Range = 1,
    Length = 2,
    Pattern = 3,
    Enum = 4,
    Unique = 5,
    Stage = 6,
    Policy = 7,
    Link = 8,
    Arithmetic = 9,
    Argument = 10,
    Cascade = 11,
    Conflict = 12,
    Constraint = 13,
}
