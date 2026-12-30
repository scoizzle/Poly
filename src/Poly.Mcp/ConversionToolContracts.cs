using System.Text.Json;

namespace Poly.Mcp;

/// <summary>The <c>ConversionsTool</c> request retained for the <c>poly conversions</c> command; the removed
/// <c>poly_conversions</c> MCP tool now maps conversions through <c>poly_analyze</c>. The composition root answers
/// it, because only it knows the source languages and which directory may be read; this library checks no path.</summary>
public sealed record ConversionsRequest(
    string Path, string? Language, IReadOnlyList<string> Schemas, string? LengthSemantics, bool ImplicitOnly, IReadOnlyList<string> Categories,
    IReadOnlyList<string> Traits, IReadOnlyList<string> Sites, string? From, string? To, int? Limit, string? Cursor,
    string? Framework = null,
    IReadOnlyList<string>? References = null,
    bool Summary = false);

/// <summary>One page: the <c>structuredContent</c>, and the text block for a client that reads only text.</summary>
public sealed record ConversionsAnswer(JsonElement Json, string Text);

/// <summary>The caller asked for something that is not answered. <paramref name="errorCode"/> is the envelope's.</summary>
public sealed class ConversionsRefusedException(string errorCode, string message) : Exception(message) {
    public string ErrorCode { get; } = errorCode;
}
