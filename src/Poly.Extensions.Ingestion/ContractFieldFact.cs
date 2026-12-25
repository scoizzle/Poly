using System.Globalization;
using System.Security.Cryptography;
using System.Text;

using Poly.Interpretation.Contracts;

namespace Poly.Extensions.Ingestion;

/// <summary>One persisted contract field found in one package's source, in any language.</summary>
public sealed record ContractFieldFact(
    string Language,
    SourceSpan? Span,
    ContractField Field,
    bool Supported = true,
    string? GapCode = null,
    int Occurrence = 0) {
    public string Language { get; } = Required(Language, nameof(Language));
    public SourceSpan? Span { get; } = ValidateSpan(Span, Field);
    public ContractField Field { get; } = Field ?? throw new ArgumentNullException(nameof(Field));
    public bool Supported { get; } = Supported;
    public string? GapCode { get; } = GapCode is null ? null : Required(GapCode, nameof(GapCode));
    public int Occurrence { get; } = Occurrence >= 0
        ? Occurrence : throw new ArgumentOutOfRangeException(nameof(Occurrence));

    /// <summary>
    /// A SHA-256 over the fact's content: language, span, every field fact, supported, gap code and occurrence.
    /// Root and revision are excluded so reading the same source elsewhere names the same fact.
    /// </summary>
    public string Id { get; } = ComputeId(
        Language, Span, Field, Supported, GapCode, Occurrence);

    internal ContractFieldFact WithOccurrence(int occurrence) => occurrence == Occurrence ? this : new(
        Language, Span, Field, Supported, GapCode, occurrence);

    internal bool SameContent(ContractFieldFact other) =>
        Language == other.Language && Field == other.Field && Supported == other.Supported && GapCode == other.GapCode;

    private static SourceSpan? ValidateSpan(SourceSpan? span, ContractField? field) {
        ArgumentNullException.ThrowIfNull(field);
        if (span is null && field.Origin.Role != ContractFieldRole.Column)
            throw new ArgumentException("A contract field other than a column requires a source span.", nameof(span));
        return span;
    }

    private static string Required(string? value, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }

    private static string ComputeId(
        string language, SourceSpan? span, ContractField field, bool supported, string? gapCode, int occurrence) {
        List<string> parts = ["language", language, "span"];
        if (span is null) {
            parts.Add("none");
        }
        else if (span is SourceRange range) {
            parts.AddRange(["bytes", range.Document, Number(range.Offset), Number(range.Length)]);
        }
        else {
            parts.AddRange(["text", span.Document, Number(span.Line), Number(span.Column),
                Number(span.EndLine), Number(span.EndColumn)]);
        }
        parts.AddRange(["name", field.Name,
            "typeSystem", field.Type.TypeSystem, "typeName", field.Type.Name, "family", field.Type.Family.ToString(),
            "length", field.Bounds.Length is { } length ? Number(length) : "none",
            "unit", field.Bounds.Unit.ToString(),
            "precision", field.Bounds.Precision is { } precision ? Number(precision) : "none",
            "scale", field.Bounds.Scale is { } scale ? Number(scale) : "none",
            "nullability", field.Nullability.ToString(),
            "role", field.Origin.Role.ToString(),
            "identity", field.Origin.Identity,
            "container", field.Origin.Container ?? "none",
            "member", field.Origin.Member ?? "none",
            "columnOwner", field.Origin.Column?.Owner ?? "none",
            "columnTable", field.Origin.Column?.Table ?? "none",
            "columnColumn", field.Origin.Column?.Column ?? "none",
            "anchor", field.Origin.AnchorReference ?? "none",
            "explicitNotNull", field.Origin.ExplicitNotNull ? "true" : "false",
            "supported", supported ? "true" : "false",
            "gap", gapCode ?? "none",
            "occurrence", Number(occurrence)]);
        var text = new StringBuilder();
        foreach (var part in parts)
            text.Append(CultureInfo.InvariantCulture, $"{part.Length}:{part};");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
}
