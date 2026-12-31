using System.Globalization;
using System.Security.Cryptography;
using System.Text;

using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Extensions.Ingestion;

/// <summary>
/// One conversion in one package's source, in any language: the only shape a query, a tool or a store sees. It holds text
/// and closed enums, never a live node or type definition.
/// </summary>
/// <param name="Language">The language of the source.</param>
/// <param name="Span">Where the converted expression is: a text <see cref="SourceSpan"/> or a byte <see cref="SourceRange"/>.</param>
/// <param name="SourceType">The type converted from, in the language's own spelling.</param>
/// <param name="TargetType">The type converted to, in the language's own spelling.</param>
/// <param name="Kind">The neutral classification.</param>
/// <param name="IsImplicit">True when the source does not write the conversion.</param>
/// <param name="Site">What the conversion happens at: one of <see cref="ConversionSites"/> or the language's own.</param>
/// <param name="InnerKind">The conversion under a nullable form, else <see cref="ConversionKind.None"/>.</param>
/// <param name="Category">The language's name for the conversion, or null when nothing categorized it.</param>
/// <param name="Traits">What the conversion can do to a value.</param>
/// <param name="Method">The conversion function that runs, qualified, when there is one.</param>
/// <param name="Member">The enclosing member, qualified.</param>
/// <param name="Constant">The converted constant, when it is one.</param>
/// <param name="Occurrence">Which of several otherwise identical conversions at one span this is, from zero
/// (both operands of <c>a + b</c> when the front end positions only the statement). <see cref="IngestResult"/> assigns it.</param>
public sealed record ConversionFact(
    string Language,
    SourceSpan Span,
    string SourceType,
    string TargetType,
    ConversionKind Kind,
    bool IsImplicit,
    string Site,
    ConversionKind InnerKind = ConversionKind.None,
    string? Category = null,
    ConversionTraits Traits = ConversionTraits.None,
    string? Method = null,
    string? Member = null,
    string? Constant = null,
    int Occurrence = 0) {
    public string Language { get; } = Required(Language, nameof(Language));
    public SourceSpan Span { get; } = Span ?? throw new ArgumentNullException(nameof(Span));
    public string SourceType { get; } = Required(SourceType, nameof(SourceType));
    public string TargetType { get; } = Required(TargetType, nameof(TargetType));
    public ConversionKind Kind { get; } = Kind is not ConversionKind.None
        ? Kind : throw new ArgumentException("A fact states a conversion that exists.", nameof(Kind));
    public bool IsImplicit { get; } = IsImplicit;
    public string Site { get; } = Required(Site, nameof(Site));
    public ConversionKind InnerKind { get; } = InnerKind;
    public string? Category { get; } = Category;
    public ConversionTraits Traits { get; } = Traits;
    public string? Method { get; } = Method;
    public string? Member { get; } = Member;
    public string? Constant { get; } = Constant;
    public int Occurrence { get; } = Occurrence >= 0
        ? Occurrence : throw new ArgumentOutOfRangeException(nameof(Occurrence));
    /// <summary>True when the explicit cast was proven value-preserving at this site, so the lossy finding was
    /// suppressed even though the type pair keeps its <see cref="ConversionTraits.Lossy"/> fact.</summary>
    public bool LossSuppressed { get; init; }

    /// <summary>
    /// The conversion's identity within its package: a SHA-256 over the language, span, types, kind, site, whether it is
    /// implicit and its occurrence. The package root and revision are not in it, so an unchanged document keeps its ids
    /// across checkouts and commits; neither are the category and traits, so better knowledge does not rename a fact.
    /// </summary>
    public string Id { get; } = ComputeId(IdentityParts(
        Language, Span, SourceType, TargetType, Kind, IsImplicit, Site, Occurrence));

    internal ConversionFact WithOccurrence(int occurrence) => occurrence == Occurrence ? this : new(
        Language, Span, SourceType, TargetType, Kind, IsImplicit, Site, InnerKind, Category, Traits, Method, Member,
        Constant, occurrence);

    private static string Required(string value, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }

    private static string[] IdentityParts(
        string language, SourceSpan span, string sourceType, string targetType, ConversionKind kind, bool isImplicit,
        string site, int occurrence) {
        List<string> parts = [language, span.Document];
        if (span is SourceRange range) {
            parts.AddRange(["bytes", Number(range.Offset), Number(range.Length)]);
        }
        else {
            parts.AddRange([Number(span.Line), Number(span.Column), Number(span.EndLine), Number(span.EndColumn)]);
        }
        parts.AddRange([sourceType, targetType, kind.ToString(), site, isImplicit ? "implicit" : "explicit", Number(occurrence)]);
        return [.. parts];
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    // Each part is length-prefixed, so no value can be read as two.
    private static string ComputeId(params ReadOnlySpan<string> parts) {
        var text = new StringBuilder();
        foreach (var part in parts)
            text.Append(CultureInfo.InvariantCulture, $"{part.Length}:{part};");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}

/// <summary>The sites every language shares. The set is open: a language adds its own (<c>sql-predicate</c>).</summary>
public static class ConversionSites {
    public const string Assignment = "assignment";
    public const string Argument = "argument";
    public const string Return = "return";
    public const string Operand = "operand";
    public const string Initializer = "initializer";
    public const string ForEach = "foreach";
    public const string Cast = "cast";
}
