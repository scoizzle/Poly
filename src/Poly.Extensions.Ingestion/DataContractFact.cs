using System.Globalization;
using System.Security.Cryptography;
using System.Text;

using Poly.Interpretation.Contracts;

namespace Poly.Extensions.Ingestion;

/// <summary>How urgently a data-contract fact asks for attention.</summary>
public enum DataContractSeverity {
    Hint,
    Information,
}

/// <summary>Where a counterpart or provider contract field lives, for cross-package evidence and filters.</summary>
public sealed record DataContractReference(
    string Language,
    string PackageId,
    string Root,
    ContractFieldRole Role,
    string Identity,
    string? Member = null,
    string? Document = null,
    SourceSpan? Span = null) {
    public string Language { get; } = Required(Language, nameof(Language));
    public string PackageId { get; } = Required(PackageId, nameof(PackageId));
    public string Root { get; } = Required(Root, nameof(Root));
    public ContractFieldRole Role { get; } = Enum.IsDefined(Role)
        ? Role : throw new ArgumentOutOfRangeException(nameof(Role), Role, "Value is not a defined contract field role.");
    public string Identity { get; } = Required(Identity, nameof(Identity));
    public string? Member { get; } = Member is null ? null : Required(Member, nameof(Member));
    public string? Document { get; } = Document is null ? null : PackagePath.Normalize(Required(Document, nameof(Document)));
    public SourceSpan? Span { get; } = Span;

    private static string Required(string? value, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }
}

/// <summary>One persisted disagreement between two contract fields.</summary>
public sealed record DataContractFact(
    string Language,
    SourceSpan Span,
    string? Member,
    ContractFieldDimension Dimension,
    ContractFieldDifferenceKind Kind,
    string Site,
    string Category,
    DataContractSeverity Severity,
    string Code,
    string Message,
    ContractField Local,
    ContractField Remote,
    DataContractReference? Counterpart = null,
    DataContractReference? Provider = null,
    int Occurrence = 0) {
    public string Language { get; } = Required(Language, nameof(Language));
    public SourceSpan Span { get; } = Span ?? throw new ArgumentNullException(nameof(Span));
    public string? Member { get; } = Member is null ? null : Required(Member, nameof(Member));
    public ContractFieldDimension Dimension { get; } = Defined(Dimension, nameof(Dimension));
    public ContractFieldDifferenceKind Kind { get; } = Defined(Kind, nameof(Kind));
    public string Site { get; } = Required(Site, nameof(Site));
    public string Category { get; } = Required(Category, nameof(Category));
    public DataContractSeverity Severity { get; } = Defined(Severity, nameof(Severity));
    public string Code { get; } = Required(Code, nameof(Code));
    public string Message { get; } = Required(Message, nameof(Message));
    public ContractField Local { get; } = Local ?? throw new ArgumentNullException(nameof(Local));
    public ContractField Remote { get; } = Remote ?? throw new ArgumentNullException(nameof(Remote));
    public DataContractReference? Counterpart { get; } = Counterpart;
    public DataContractReference? Provider { get; } = Provider;
    public int Occurrence { get; } = Occurrence >= 0
        ? Occurrence : throw new ArgumentOutOfRangeException(nameof(Occurrence));

    /// <summary>The schema column involved in this fact, when either endpoint names one.</summary>
    public ContractColumnRef? Column => Remote.Origin.Column ?? Local.Origin.Column;

    /// <summary>
    /// A SHA-256 over the fact's identity: language, span, member, dimension, kind, site, local and remote
    /// origin identities, and occurrence. Root, revision, category, severity, code, message, counterpart,
    /// provider and type facts are excluded so better knowledge does not rename a fact.
    /// </summary>
    public string Id { get; } = ComputeId(
        Language, Span, Member, Dimension, Kind, Site, Local.Origin.Identity, Remote.Origin.Identity, Occurrence);

    internal DataContractFact WithOccurrence(int occurrence) => occurrence == Occurrence ? this : new(
        Language, Span, Member, Dimension, Kind, Site, Category, Severity, Code, Message, Local, Remote, Counterpart,
        Provider, occurrence);

    private static string Required(string? value, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }

    private static T Defined<T>(T value, string name) where T : struct, Enum =>
        Enum.IsDefined(value)
            ? value : throw new ArgumentOutOfRangeException(name, value, "Value is not a defined enum member.");

    private static string ComputeId(
        string language, SourceSpan span, string? member, ContractFieldDimension dimension,
        ContractFieldDifferenceKind kind, string site, string localIdentity, string remoteIdentity, int occurrence) {
        List<string> parts = ["language", language, "span"];
        if (span is SourceRange range)
            parts.AddRange(["bytes", range.Document, Number(range.Offset), Number(range.Length)]);
        else
            parts.AddRange(["text", span.Document, Number(span.Line), Number(span.Column),
                Number(span.EndLine), Number(span.EndColumn)]);
        parts.AddRange(["member", member is null ? "none" : "some", member ?? "",
            "dimension", dimension.ToString(), "kind", kind.ToString(), "site", site,
            "local", localIdentity, "remote", remoteIdentity, "occurrence", Number(occurrence)]);
        var text = new StringBuilder();
        foreach (var part in parts)
            text.Append(CultureInfo.InvariantCulture, $"{part.Length}:{part};");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
}
