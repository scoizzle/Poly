namespace Poly.Tests.TestHelpers;

/// <summary>How a ledger entry and the live difference set disagree.</summary>
public enum ParityDriftKind { Widened, Stale, ValueChanged, Renamed, Deleted }

/// <summary>One way the live set and the ledger entry disagree.</summary>
public sealed record ParityDrift(ParityDriftKind Kind, string Detail);