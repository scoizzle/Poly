namespace Poly.Extensions.PlSql;

/// <summary>What Oracle's documentation says of an operation on operands of given types.</summary>
internal closed record OracleRuling<T>;

/// <summary>The documentation decides it.</summary>
internal sealed record OracleStated<T>(T Value) : OracleRuling<T>;

/// <summary>The documentation states no such operation.</summary>
internal sealed record OracleUnstated<T> : OracleRuling<T>;

/// <summary>The documentation contradicts itself, or leaves open which operand converts (<see cref="OracleContested"/>).</summary>
internal sealed record OracleDisputed<T> : OracleRuling<T>;

/// <summary>An operand whose type is not known decides it, so this says nothing about Oracle: what left that operand
/// without a type is already the finding.</summary>
internal sealed record OracleUndecided<T> : OracleRuling<T>;
