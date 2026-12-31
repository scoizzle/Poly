using Poly.Interpretation.Analysis.Semantics;
using Poly.Interpretation.Contracts;

namespace Poly.Extensions.Ingestion;

/// <summary>The kinds of finding one package analysis reports.</summary>
public static class AnalysisFactKinds {
    public const string Conversion = "conversion";
    public const string FailurePath = "failure-path";
    public const string DataContract = "data-contract";
}

/// <summary>
/// One analysis finding in one package's source, in any language: a conversion with a diagnostic or a failure path.
/// It carries the attributes a query filters by, the standard diagnostic identity, and the fact's own detail.
/// Instances are built from the persisted fact and its diagnostic, so <see cref="Id"/> is the underlying fact's id.
/// </summary>
public sealed record AnalysisFinding(
    string Id,
    string Language,
    SourceSpan Span,
    string? Member,
    string FactKind,
    string Kind,
    string Site,
    string? Category,
    IReadOnlyList<string> Traits,
    string Severity,
    string Code,
    string Message,
    int Occurrence,
    string? SourceType = null,
    string? TargetType = null,
    string? InnerKind = null,
    bool? IsImplicit = null,
    string? Method = null,
    string? Constant = null,
    FailureHandler? Handler = null,
    FailurePropagation? Propagation = null,
    FailureCrossing? Crossing = null,
    FailureTransaction? Transaction = null,
    BoundaryEvidence? Evidence = null,
    FailureProviderReference? Provider = null,
    ContractFieldDimension? ContractDimension = null,
    ContractField? ContractLocal = null,
    ContractField? ContractRemote = null,
    DataContractReference? ContractCounterpart = null,
    DataContractReference? ContractProvider = null) {
    public string Id { get; } = Required(Id, nameof(Id));
    public string Language { get; } = Required(Language, nameof(Language));
    public SourceSpan Span { get; } = Span ?? throw new ArgumentNullException(nameof(Span));
    public string? Member { get; } = Optional(Member, nameof(Member));
    public string FactKind { get; } = FactKind is AnalysisFactKinds.Conversion or AnalysisFactKinds.FailurePath
        or AnalysisFactKinds.DataContract
        ? FactKind : throw new ArgumentException($"'{FactKind}' is not a finding fact kind.", nameof(FactKind));
    public string Kind { get; } = Required(Kind, nameof(Kind));
    public string Site { get; } = Required(Site, nameof(Site));
    public string? Category { get; } = Optional(Category, nameof(Category));
    public IReadOnlyList<string> Traits { get; } = CopyTraits(Traits);
    public string Severity { get; } = Severity is "warning" or "hint" or "information"
        ? Severity : throw new ArgumentException($"'{Severity}' is not a finding severity.", nameof(Severity));
    public string Code { get; } = Required(Code, nameof(Code));
    public string Message { get; } = Required(Message, nameof(Message));
    public int Occurrence { get; } = Occurrence >= 0
        ? Occurrence : throw new ArgumentOutOfRangeException(nameof(Occurrence));
    public string? SourceType { get; } = Optional(SourceType, nameof(SourceType));
    public string? TargetType { get; } = Optional(TargetType, nameof(TargetType));
    public string? InnerKind { get; } = Optional(InnerKind, nameof(InnerKind));
    public bool? IsImplicit { get; } = IsImplicit;
    public string? Method { get; } = Optional(Method, nameof(Method));
    public string? Constant { get; } = Constant;
    public FailureHandler? Handler { get; } = Handler;
    public FailurePropagation? Propagation { get; } = Propagation;
    public FailureCrossing? Crossing { get; } = Crossing;
    public FailureTransaction? Transaction { get; } = Transaction;
    public BoundaryEvidence? Evidence { get; } = Evidence is null or BoundaryEvidence.None ? null : Evidence;
    public FailureProviderReference? Provider { get; } = Provider;
    public ContractFieldDimension? ContractDimension { get; } =
        ContractDimensionValue(FactKind, ContractDimension);
    public ContractField? ContractLocal { get; } = ContractFieldValue(FactKind, ContractLocal, nameof(ContractLocal));
    public ContractField? ContractRemote { get; } = ContractFieldValue(FactKind, ContractRemote, nameof(ContractRemote));
    public DataContractReference? ContractCounterpart { get; } =
        ContractReferenceValue(FactKind, ContractCounterpart, nameof(ContractCounterpart));
    public DataContractReference? ContractProvider { get; } =
        ContractReferenceValue(FactKind, ContractProvider, nameof(ContractProvider));

    /// <summary>Projects a conversion fact and its diagnostic into one finding.</summary>
    public static AnalysisFinding ForConversion(ConversionFact fact, string code, string severity, string message) {
        ArgumentNullException.ThrowIfNull(fact);
        return new(
            fact.Id, fact.Language, fact.Span, fact.Member, AnalysisFactKinds.Conversion, fact.Kind.ToString(), fact.Site,
            fact.Category, TraitNames(fact.Traits), severity, code, message, fact.Occurrence,
            fact.SourceType, fact.TargetType, fact.InnerKind.ToString(), fact.IsImplicit, fact.Method, fact.Constant);
    }

    /// <summary>Projects a failure-path fact into one finding; the fact already carries its diagnostic fields.</summary>
    public static AnalysisFinding ForFailure(FailurePathFact fact) {
        ArgumentNullException.ThrowIfNull(fact);
        return new(
            fact.Id, fact.Language, fact.Span, fact.Member, AnalysisFactKinds.FailurePath, fact.Kind.ToString(), fact.Site,
            fact.Category, TraitNames(fact.Traits),
            fact.Severity switch {
                FailurePathSeverity.Information => "information",
                FailurePathSeverity.Warning => "warning",
                FailurePathSeverity.Hint => "hint",
                _ => throw new ArgumentOutOfRangeException(nameof(fact), fact.Severity, "Unknown failure-path severity."),
            },
            fact.Code, fact.Message ?? "", fact.Occurrence,
            Handler: fact.Handler, Propagation: fact.Propagation, Crossing: fact.Crossing, Transaction: fact.Transaction,
            Evidence: fact.Evidence, Provider: fact.Provider);
    }

    /// <summary>Projects a data-contract fact into one finding.</summary>
    public static AnalysisFinding ForDataContract(DataContractFact fact) {
        ArgumentNullException.ThrowIfNull(fact);
        return new(
            fact.Id, fact.Language, fact.Span, fact.Member, AnalysisFactKinds.DataContract, fact.Kind.ToString(),
            fact.Site, fact.Category, [], DataContractSeverityText(fact.Severity), fact.Code, fact.Message,
            fact.Occurrence, ContractDimension: fact.Dimension, ContractLocal: fact.Local, ContractRemote: fact.Remote,
            ContractCounterpart: fact.Counterpart, ContractProvider: fact.Provider);
    }

    private static string DataContractSeverityText(DataContractSeverity severity) => severity switch {
        DataContractSeverity.Hint => "hint",
        DataContractSeverity.Information => "information",
        var other => throw new ArgumentOutOfRangeException(nameof(severity), other, "Unknown data-contract severity."),
    };

    private static ContractFieldDimension? ContractDimensionValue(
        string factKind, ContractFieldDimension? dimension) {
        if (factKind != AnalysisFactKinds.DataContract) {
            if (dimension is not null)
                throw new ArgumentException("Only a data-contract finding carries a contract dimension.", nameof(dimension));
            return null;
        }
        if (dimension is null)
            throw new ArgumentException("A data-contract finding must carry a contract dimension.", nameof(dimension));
        if (!Enum.IsDefined(dimension.Value))
            throw new ArgumentOutOfRangeException(nameof(dimension), dimension, "Value is not a defined contract dimension.");
        return dimension;
    }

    private static ContractField? ContractFieldValue(string factKind, ContractField? field, string name) {
        if (factKind != AnalysisFactKinds.DataContract) {
            if (field is not null)
                throw new ArgumentException("Only a data-contract finding carries a contract field.", name);
            return null;
        }
        return field ?? throw new ArgumentException("A data-contract finding must carry both contract fields.", name);
    }

    private static DataContractReference? ContractReferenceValue(
        string factKind, DataContractReference? reference, string name) {
        if (factKind != AnalysisFactKinds.DataContract && reference is not null)
            throw new ArgumentException("Only a data-contract finding carries a contract reference.", name);
        return reference;
    }

    /// <summary>The trait names of a conversion, in declaration order.</summary>
    public static IReadOnlyList<string> TraitNames(ConversionTraits traits) =>
        [.. Enum.GetValues<ConversionTraits>()
            .Where(trait => trait != ConversionTraits.None && traits.HasFlag(trait))
            .Select(static trait => trait.ToString())];

    /// <summary>The trait names of a failure path, in declaration order.</summary>
    public static IReadOnlyList<string> TraitNames(FailurePathTraits traits) =>
        [.. Enum.GetValues<FailurePathTraits>()
            .Where(trait => trait != FailurePathTraits.None && traits.HasFlag(trait))
            .Select(static trait => trait.ToString())];

    private static string Required(string value, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }

    private static string? Optional(string? value, string name) {
        if (value is null)
            return null;
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }

    private static IReadOnlyList<string> CopyTraits(IReadOnlyList<string> traits) {
        ArgumentNullException.ThrowIfNull(traits);
        var copy = new string[traits.Count];
        for (var i = 0; i < traits.Count; i++)
            copy[i] = Required(traits[i], nameof(traits));
        return copy;
    }
}
