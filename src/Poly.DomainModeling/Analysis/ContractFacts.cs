using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

namespace Poly.DomainModeling.Analysis;

/// <summary>How a <c>uses</c> pin is compared to the loaded surface.</summary>
public enum ContractPinKind {
    /// <summary>The source wrote no pin: the in-workspace case.</summary>
    None,
    /// <summary>An exact surface version string (<c>2024-11-20</c>).</summary>
    Version,
    /// <summary>An exact surface digest (64 lowercase hex).</summary>
    Fingerprint,
}

/// <summary>Outcome of one bind, as recorded on the <see cref="ContractBinding"/> node.</summary>
public enum ContractBindingStatus {
    /// <summary>The contract and endpoint resolved; the surface is usable.</summary>
    Bound,
    /// <summary>The contract, action, or parameter did not resolve.</summary>
    Unresolved,
    /// <summary>The loaded contract has no endpoint with the authored name.</summary>
    NotOnSurface,
    /// <summary>No candidate endpoint accepts the bound parameter's type.</summary>
    Incompatible,
    /// <summary>Several accepting endpoints, none more constrained than the others.</summary>
    Ambiguous,
    /// <summary>The endpoint resolved, but the surface pin does not match.</summary>
    PinMismatch,
}

/// <summary>
/// #420 (epic #427, spike #413 decision 1): the surface an imported contract resolved to,
/// recorded by analysis. <see cref="Fingerprint"/> is the host's write-back point in the
/// in-workspace case, where the source omitted the pin. This is a fact, not a source rewrite
/// and not part of the digest.
/// </summary>
public sealed record ContractSurfaceMetadata(
    string? LibraryId,
    string Contract,
    string SourceIdentifier,
    string Version,
    string Fingerprint,
    string? Pin,
    ContractPinKind PinKind,
    bool PinMatched) : IAnalysisMetadata;

/// <summary>
/// #420: one bind's recorded fact. <see cref="Endpoint"/> is the resolved exported identity
/// (<c>Charge__Money</c>), which may differ from <see cref="AuthoredEndpoint"/> when the bind
/// named the original action. Lower splices or erases that identity; it does not re-resolve.
/// </summary>
public sealed record ContractBindingMetadata(
    string? LibraryId,
    string Contract,
    string? SourceIdentifier,
    string? Version,
    string? Fingerprint,
    string AuthoredEndpoint,
    string? Endpoint,
    string Action,
    string Parameter,
    ContractBindingStatus Status) : IAnalysisMetadata {
    /// <summary>#1518 v1.3: the resolved endpoint's kind (Operation or Event), recorded by the same bind pass.</summary>
    public ContractEndpointKind EndpointKind { get; init; } = ContractEndpointKind.Operation;

    /// <summary>#1518 v1.3: the resolved endpoint's direction, recorded by the same bind pass.</summary>
    public ContractEndpointDirection EndpointDirection { get; init; } = ContractEndpointDirection.Outbound;
}

/// <summary>
/// #426: one expression call's recorded fact, on the <see cref="FunctionCall"/> node. The same
/// resolution and status a bind gets (<see cref="ContractBindingMetadata"/>), keyed to the
/// surface only: the fact carries no caller kind, so the call's meaning does not depend on
/// where it is written. <see cref="Endpoint"/> is the resolved exported identity; null when the
/// call did not resolve. Lower reads this fact; it does not resolve again.
/// </summary>
public sealed record ContractCallMetadata(
    string? LibraryId,
    string Contract,
    string? SourceIdentifier,
    string? Version,
    string? Fingerprint,
    string AuthoredEndpoint,
    string? Endpoint,
    ContractBindingStatus Status) : IAnalysisMetadata;

/// <summary>
/// #425 (decision 21): the three-way outcome of one boundary obligation. <see cref="Proven"/>
/// and <see cref="Violated"/> are decided by the constraint merge; <see cref="Unknown"/> is
/// cannot-decide, never a silent pass and never a violation (#442).
/// </summary>
public enum ContractBoundaryVerdict {
    /// <summary>The caller sits inside the obligation.</summary>
    Proven,
    /// <summary>The caller's values are disjoint from the obligation.</summary>
    Violated,
    /// <summary>The merge cannot decide, or the obligation is not readable from the argument.</summary>
    Unknown,
}

/// <summary>
/// #425: the direction a boundary note records. <see cref="Satisfies"/> means the caller is at
/// least as constrained as the endpoint; <see cref="Reverse"/> means it is looser (a tightened
/// precondition or a loosened postcondition, the breaking direction); <see cref="Incomparable"/>
/// means an obligation could not be read from the argument.
/// </summary>
public enum ContractCompatibility {
    Satisfies,
    Reverse,
    Incomparable,
}

/// <summary>
/// #425: the boundary note beside a bind's <see cref="ContractBindingMetadata"/>. Not part of
/// the surface fingerprint, not a pin input, and not a source rewrite. <see cref="Postcondition"/>
/// is decided by walking the contributed body; it stays <see cref="ContractBoundaryVerdict.Unknown"/>
/// for a surface-only contribution (no body) and for any body the walk cannot read.
/// </summary>
public sealed record ContractBoundaryMetadata(
    ContractBoundaryVerdict Precondition,
    ContractBoundaryVerdict Postcondition,
    ContractCompatibility Compatibility) : IAnalysisMetadata;

/// <summary>
/// #422 (epic #427, spike #413 decision 8): one acknowledged contract failure. Written only when
/// a <see cref="DiagnosticAllowance"/> matched the finding at <see cref="ElementPath"/>; the
/// finding itself stays a warning on the shared diagnostic record. <see cref="Message"/> is the
/// finding's message, so a refusal names the same failure a reviewer acknowledged.
/// </summary>
public sealed record ContractToleranceFact(string Code, string ElementPath, string Message);

/// <summary>
/// #422: the domain's acknowledged contract findings, queryable from the analysis. One fact per
/// (code, element path): one allowance can match several findings on the same node (a public
/// action with two internal-typed parameters), and that is one acknowledged failure, not many.
/// </summary>
public sealed class ContractToleranceMetadata : IAnalysisMetadata {
    public IReadOnlyList<ContractToleranceFact> Facts { get; private init; } = [];

    /// <summary>These facts and <paramref name="fact"/>, unless its (code, element path) is already here.</summary>
    internal ContractToleranceMetadata With(ContractToleranceFact fact) =>
        Facts.Any(existing =>
            string.Equals(existing.Code, fact.Code, StringComparison.Ordinal)
            && string.Equals(existing.ElementPath, fact.ElementPath, StringComparison.Ordinal))
            ? this
            : new() { Facts = [.. Facts, fact] };
}

/// <summary>
/// #422: Lower, Emit, and the internal Compile refuse while a contract finding is acknowledged.
/// This is not the deleted #430 flow-contradiction gate: it reads a fact written only by an
/// acknowledged contract finding, covers contract findings only, and does not re-derive severity.
/// <see cref="AnalysisOutcome"/> stays the only severity gate.
/// </summary>
internal static class ContractToleranceGate {
    public static void ThrowIfAny(Domain domain, INodeMetadataProvider? metadata) {
        var fact = metadata?.GetMetadata<ContractToleranceMetadata>(domain)?.Facts.FirstOrDefault();
        if (fact is null)
            return;
        throw new InvalidOperationException(
            $"Contract finding '{fact.Code}' at '{fact.ElementPath}' is acknowledged for review, but lowering refuses until the finding is resolved: {fact.Message}");
    }
}

/// <summary>
/// Exact pin matching (decision 5): a 64-lowercase-hex pin is the machine fingerprint; any
/// other pin is the human surface version. No semver solver, and the pin is never the
/// implementation's identity.
/// </summary>
internal static class ContractPin {
    public static ContractPinKind KindOf(string? pin) {
        if (string.IsNullOrEmpty(pin))
            return ContractPinKind.None;
        var isFingerprint = pin.Length == 64
            && pin.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
        return isFingerprint ? ContractPinKind.Fingerprint : ContractPinKind.Version;
    }

    public static bool Matches(ImportedContract contract, string pin) =>
        KindOf(pin) switch {
            ContractPinKind.Fingerprint => string.Equals(pin, contract.Fingerprint, StringComparison.Ordinal),
            ContractPinKind.Version => string.Equals(pin, contract.Version, StringComparison.Ordinal),
            _ => true,
        };
}