using System.Text.Json;

using Poly.DomainModeling.Compile;

namespace Poly.Extensions.Product;

/// <summary>The kind of a machine-readable HTTP contract type.</summary>
public enum HttpContractTypeKind {
    Record,
    Enum,
}

/// <summary>Language-neutral value constraints carried from the domain IR for one contract property.</summary>
public sealed record HttpContractConstraints(
    int? MinLength = null,
    int? MaxLength = null,
    JsonElement? Minimum = null,
    JsonElement? Maximum = null,
    string? Pattern = null) {
    /// <summary>True when no constraint facet is present.</summary>
    public bool IsEmpty => MinLength is null && MaxLength is null && Minimum is null && Maximum is null && Pattern is null;
}

/// <summary>One serialized property of an HTTP contract type.</summary>
public sealed record HttpContractProperty(
    string Name,
    string Type,
    JsonElement? Default = null,
    HttpContractConstraints? Constraints = null);

/// <summary>One named type emitted by an HTTP contract.</summary>
public sealed record HttpContractType(
    string Domain,
    string Name,
    HttpContractTypeKind Kind,
    IReadOnlyList<HttpContractProperty> Properties,
    IReadOnlyList<string> Members);

/// <summary>One path parameter of an HTTP contract operation.</summary>
public sealed record HttpContractParameter(string Name, string Type, HttpContractConstraints? Constraints = null);

/// <summary>One modeled failure entry carried by the shared HTTP contract: canonical code, status and optional alias.</summary>
public sealed record HttpContractFailure(
    string Code,
    int? Status = null,
    string? Alias = null,
    string? Message = null);

/// <summary>One authored failure message (inline or catalog-keyed) carried by the shared HTTP contract.</summary>
public sealed record HttpContractMessage(
    string Code,
    string? Key,
    string Template,
    IReadOnlyList<string> Placeholders);

/// <summary>
/// The authored failure messages and message catalogs of one or more domains, target-neutral:
/// authored messages by failure code, catalog templates by culture and key, titles by culture and
/// failure kind, and the catalogs' default locales.
/// </summary>
public sealed record HttpContractMessages(
    IReadOnlyList<HttpContractMessage> Authored,
    IReadOnlyList<string> DefaultLocales,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Templates,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Titles) {
    /// <summary>The empty message set, carried by a domain that authors no failure message.</summary>
    public static HttpContractMessages Empty { get; } = new(
        [],
        [],
        new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal),
        new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal));

    /// <summary>True when any authored message, catalog template or catalog title is present.</summary>
    public bool HasContent =>
        Authored.Count > 0
        || Templates.Any(static pair => pair.Value.Count > 0)
        || Titles.Any(static pair => pair.Value.Count > 0);
}

/// <summary>One HTTP operation with its request/response contract, stable not-found code and failure contract.</summary>
public sealed record HttpContractOperation(
    string OperationId,
    string Method,
    string Path,
    IReadOnlyList<HttpContractParameter> PathParameters,
    string? Request,
    string? Response,
    int SuccessStatus,
    string? NotFoundNullCode,
    IReadOnlyList<string> FailureCodes) {
    /// <summary>Modeled status/alias entries for canonical failure codes carried beside <see cref="FailureCodes"/>.</summary>
    public IReadOnlyList<HttpContractFailure> Failures { get; init; } = [];
}

/// <summary>One client-invokable realtime hub method carried by the shared contract.</summary>
public sealed record HttpContractHubMethod(
    string Name,
    string Kind,
    IReadOnlyList<HttpContractParameter> Parameters,
    string? Response = null) {
    /// <summary>Model-derived authorization policy names enforced before the method runs.</summary>
    public IReadOnlyList<string> Policies { get; init; } = [];
    /// <summary>D7 model failure codes the method can return when a policy denies it.</summary>
    public IReadOnlyList<string> FailureCodes { get; init; } = [];
    /// <summary>The 401 failure code emitted when the caller has no authenticated principal.</summary>
    public string? UnauthenticatedCode { get; init; }
    /// <summary>The 403 failure code emitted when the authenticated principal is denied.</summary>
    public string? ForbiddenCode { get; init; }
}

/// <summary>One server-to-client realtime hub push message carried by the shared contract.</summary>
public sealed record HttpContractHubMessage(
    string Name,
    IReadOnlyList<HttpContractParameter> Payload);

/// <summary>One realtime hub described in the shared contract.</summary>
public sealed record HttpContractHub(
    string Name,
    string Path,
    IReadOnlyList<HttpContractHubMethod> Methods,
    IReadOnlyList<HttpContractHubMessage> Messages) {
    /// <summary>True when the hub uses actor policies and negotiate/connect requires authentication.</summary>
    public bool RequiresAuthentication { get; init; }
    /// <summary>Model-derived authorization policy names required to connect to the hub.</summary>
    public IReadOnlyList<string> Policies { get; init; } = [];
    /// <summary>D7 model failure codes for hub connect/negotiate denials.</summary>
    public IReadOnlyList<string> FailureCodes { get; init; } = [];
    /// <summary>The 401 failure code emitted for an unauthenticated negotiate/connect.</summary>
    public string? UnauthenticatedCode { get; init; }
    /// <summary>The 403 failure code emitted when a hub-level policy denies the principal.</summary>
    public string? ForbiddenCode { get; init; }
}

/// <summary>The machine-readable HTTP contract of one domain.</summary>
public sealed record HttpContractModel(
    string Domain,
    string Namespace,
    IReadOnlyList<HttpContractType> Types,
    IReadOnlyList<HttpContractOperation> Operations) {
    /// <summary>Realtime hubs carried beside the HTTP operations in the same contract.</summary>
    public IReadOnlyList<HttpContractHub> Hubs { get; init; } = [];
    /// <summary>Authored failure messages and message catalogs carried beside the operations.</summary>
    public HttpContractMessages Messages { get; init; } = HttpContractMessages.Empty;
    /// <summary>The artifact type declared for HTTP contracts.</summary>
    public const string ArtifactType = "http-contract";

    /// <summary>The producer name recorded on the HTTP contract artifact.</summary>
    public const string Producer = nameof(MinimalApiHostArtifactContributor);

    /// <summary>Reads the HTTP contract for <paramref name="domainName"/> from <paramref name="catalog"/>, or null when absent.</summary>
    public static HttpContractModel? FromCatalog(ArtifactCatalog catalog, string domainName) {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrWhiteSpace(domainName);
        var artifact = catalog.Find(ArtifactId.Create([domainName, "http-contract"], ArtifactType));
        return artifact?.Payload as HttpContractModel;
    }
}