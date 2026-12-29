using System.Text.Json;

namespace Poly.Mcp;

/// <summary>One <c>poly_impact</c> call. The composition root answers it, because only it reads source under the code root.</summary>
public sealed record ImpactRequest(
    string Symbol,
    string Path,
    string? Framework,
    IReadOnlyList<string> References,
    string? LangVersion,
    IReadOnlyList<string> Defines,
    bool Callers = false);

/// <summary>The impact answer's JSON and its text rendering.</summary>
public sealed record ImpactAnswer(JsonElement Json, string Text);

/// <summary>The caller asked for something that is not answered. <paramref name="errorCode"/> is the envelope's.</summary>
public sealed class ImpactRefusedException(string errorCode, string message) : Exception(message) {
    public string ErrorCode { get; } = errorCode;
}
