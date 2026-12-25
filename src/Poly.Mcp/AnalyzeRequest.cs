using System.Text.Json;

namespace Poly.Mcp;

/// <summary>One <c>poly_analyze</c> call. The composition root answers it, because only it knows the source languages
/// and which directory may be read; this library checks no path.</summary>
public sealed record AnalyzeRequest(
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
    bool Summary = false);

/// <summary>One page: the <c>structuredContent</c>, and the text block for a client that reads only text.</summary>
public sealed record AnalyzeAnswer(JsonElement Json, string Text);

/// <summary>The caller asked for something that is not answered. <paramref name="errorCode"/> is the envelope's.</summary>
public sealed class AnalyzeRefusedException(string errorCode, string message) : Exception(message) {
    public string ErrorCode { get; } = errorCode;
}
