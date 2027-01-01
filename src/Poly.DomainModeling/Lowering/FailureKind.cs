namespace Poly.DomainModeling.Lowering;

/// <summary>
/// Single source for the closed, append-only failure-kind vocabulary. The support
/// scaffold's <c>Poly.Runtime.DomainFailureKind</c> enum definition is generated from
/// this table (slice 16c); lowering names this enum (slice 16d), and the simulation
/// host exposes it as plain data (<see cref="Runtime.ModuleFailure"/>). Values are
/// contiguous from zero; the generated enum orders by value and refuses gaps, so
/// each generated ordinal equals the value here and the member names are the wire
/// contract.
/// </summary>
public enum FailureKind {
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
    MissingHandler = 14,
    MissingTarget = 15,

    /// <summary>No host principal was supplied, or the actor could not be resolved, where an actor policy or guard requires one (401-class, #1504 D7).</summary>
    Unauthenticated = 16,

    /// <summary>A resolved principal was denied by an actor policy or actor guard (403-class, #1504 D7).</summary>
    Forbidden = 17,
}
