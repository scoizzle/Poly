using System.Text.Json;

namespace Poly.Mcp;

/// <summary>The nested <c>filter</c> object of one <c>poly_analyze</c> call.</summary>
public sealed record AnalyzeFilterRequest(
    IReadOnlyList<string>? Fact = null,
    IReadOnlyList<string>? Kind = null,
    IReadOnlyList<string>? Trait = null,
    IReadOnlyList<string>? Site = null,
    bool? ImplicitOnly = null,
    string? From = null,
    string? To = null);

/// <summary>The nested <c>contracts</c> object of one <c>poly_analyze</c> call.</summary>
public sealed record AnalyzeContractsRequest(
    string? Contract = null,
    IReadOnlyList<string>? ProviderPaths = null,
    bool? AcrossBoundary = null,
    string? Boundary = null);

/// <summary>One <c>poly_analyze</c> call. The composition root answers it, because only it knows the source languages
/// and which directory may be read; this library checks no path.</summary>
public sealed record AnalyzeRequest(
    string Path, string? Language, IReadOnlyList<string> Schemas, string? LengthSemantics,
    AnalyzeFilterRequest? Filter = null,
    AnalyzeContractsRequest? Contracts = null,
    int? Limit = null, string? Cursor = null,
    string? Framework = null,
    IReadOnlyList<string>? References = null,
    bool Summary = false) {
    /// <summary>The pre-nesting shape, kept for callers and tests that build requests in process.</summary>
    public AnalyzeRequest(
        string Path, string? Language, IReadOnlyList<string> Schemas, string? LengthSemantics,
        IReadOnlyList<string> Kinds, IReadOnlyList<string> Sites, IReadOnlyList<string> Categories,
        IReadOnlyList<string> Traits, IReadOnlyList<string> Severities, IReadOnlyList<string> Members,
        IReadOnlyList<string> FactKinds, bool ImplicitOnly, bool Lossy, string? From, string? To,
        int? Limit, string? Cursor,
        IReadOnlyList<string>? ProviderPaths = null,
        string? Boundary = null,
        bool AcrossBoundary = false,
        IReadOnlyList<string>? Consumers = null,
        IReadOnlyList<string>? Providers = null,
        string? Framework = null,
        string? Contract = null,
        IReadOnlyList<string>? Dimensions = null,
        IReadOnlyList<string>? Tables = null,
        IReadOnlyList<string>? Columns = null,
        IReadOnlyList<string>? References = null,
        bool Summary = false)
        : this(Path, Language, Schemas, LengthSemantics, Limit: Limit, Cursor: Cursor, Framework: Framework,
            References: References, Summary: Summary) {
        this.Kinds = Kinds;
        this.Sites = Sites;
        this.Categories = Categories;
        this.Traits = Traits;
        this.Severities = Severities;
        this.Members = Members;
        this.FactKinds = FactKinds;
        this.ImplicitOnly = ImplicitOnly;
        this.Lossy = Lossy;
        this.From = From;
        this.To = To;
        this.ProviderPaths = ProviderPaths;
        this.Boundary = Boundary;
        this.AcrossBoundary = AcrossBoundary;
        this.Consumers = Consumers;
        this.Providers = Providers;
        this.Contract = Contract;
        this.Dimensions = Dimensions;
        this.Tables = Tables;
        this.Columns = Columns;
    }

    public IReadOnlyList<string> Kinds { get; init; } = [];
    public IReadOnlyList<string> Sites { get; init; } = [];
    public IReadOnlyList<string> Categories { get; init; } = [];
    public IReadOnlyList<string> Traits { get; init; } = [];
    public IReadOnlyList<string> Severities { get; init; } = [];
    public IReadOnlyList<string> Members { get; init; } = [];
    public IReadOnlyList<string> FactKinds { get; init; } = [];
    public bool ImplicitOnly { get; init; }
    public bool Lossy { get; init; }
    public string? From { get; init; }
    public string? To { get; init; }
    public IReadOnlyList<string>? ProviderPaths { get; init; }
    public string? Boundary { get; init; }
    public bool AcrossBoundary { get; init; }
    public IReadOnlyList<string>? Consumers { get; init; }
    public IReadOnlyList<string>? Providers { get; init; }
    public string? Contract { get; init; }
    public IReadOnlyList<string>? Dimensions { get; init; }
    public IReadOnlyList<string>? Tables { get; init; }
    public IReadOnlyList<string>? Columns { get; init; }
}

/// <summary>One page: the <c>structuredContent</c>, and the text block for a client that reads only text.</summary>
public sealed record AnalyzeAnswer(JsonElement Json, string Text);

/// <summary>The caller asked for something that is not answered. <paramref name="errorCode"/> is the envelope's.</summary>
public sealed class AnalyzeRefusedException(string errorCode, string message) : Exception(message) {
    public string ErrorCode { get; } = errorCode;
}
