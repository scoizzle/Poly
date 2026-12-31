using System.Globalization;
using System.Security.Cryptography;
using System.Text;

using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Extensions.Ingestion;

/// <summary>One failure path in one package's source, in any language: text and closed enums only.</summary>
public sealed record FailurePathFact(
    string Language,
    SourceSpan Span,
    string? Member,
    FailurePathKind Kind,
    string Site,
    string Category,
    FailureHandler? Handler,
    FailurePropagation Propagation,
    FailureCrossing? Crossing,
    FailurePathTraits Traits,
    string Code,
    FailurePathSeverity Severity,
    string? Message = null,
    FailureTransaction? Transaction = null,
    int Occurrence = 0,
    BoundaryEvidence? Evidence = null,
    FailureProviderReference? Provider = null) {
    public string Language { get; } = Required(Language, nameof(Language));
    public SourceSpan Span { get; } = Span ?? throw new ArgumentNullException(nameof(Span));
    public string? Member { get; } = Member is null ? null : Required(Member, nameof(Member));
    public FailurePathKind Kind { get; } = Kind;
    public string Site { get; } = Required(Site, nameof(Site));
    public string Category { get; } = Required(Category, nameof(Category));
    public FailureHandler? Handler { get; } = Handler is null ? null : new FailureHandler(
        Handler.ExceptionNames, Handler.CatchesAll, Handler.HasFilter, Handler.BodyEmpty, Handler.Outcome);
    public FailurePropagation Propagation { get; } = Propagation;
    public FailureCrossing? Crossing { get; } = Crossing;
    public FailurePathTraits Traits { get; } = Traits;
    public string Code { get; } = Required(Code, nameof(Code));
    public FailurePathSeverity Severity { get; } = ValidSeverity(Severity);
    public string? Message { get; } = Message;
    public FailureTransaction? Transaction { get; } = Transaction;
    public int Occurrence { get; } = Occurrence >= 0
        ? Occurrence : throw new ArgumentOutOfRangeException(nameof(Occurrence));
    public BoundaryEvidence? Evidence { get; } = Evidence is null or BoundaryEvidence.None
        ? null : Evidence;
    public FailureProviderReference? Provider { get; } = Provider;

    /// <summary>A SHA-256 over the fact's identity within its package: language, span, member, kind, site,
    /// handler behavior, propagation, crossing and transaction. Root, revision, code, severity, category,
    /// traits and message are excluded so better knowledge does not rename a fact.</summary>
    public string Id { get; } = ComputeId(IdentityParts(
        Language, Span, Member, Kind, Site, Handler, Propagation, Crossing, Transaction, Occurrence));

    internal FailurePathFact WithOccurrence(int occurrence) => occurrence == Occurrence ? this : new(
        Language, Span, Member, Kind, Site, Category, Handler, Propagation, Crossing, Traits, Code, Severity,
        Message, Transaction, occurrence, Evidence, Provider);

    private static string Required(string value, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }

    private static FailurePathSeverity ValidSeverity(FailurePathSeverity severity) =>
        severity is FailurePathSeverity.Information or FailurePathSeverity.Warning or FailurePathSeverity.Hint
            ? severity : throw new ArgumentException($"'{severity}' is not a failure-path severity.", nameof(severity));

    private static string[] IdentityParts(
        string language, SourceSpan span, string? member, FailurePathKind kind, string site,
        FailureHandler? handler, FailurePropagation propagation, FailureCrossing? crossing,
        FailureTransaction? transaction, int occurrence) {
        List<string> parts = ["language", language, "document", span.Document];
        if (span is SourceRange range)
            parts.AddRange(["bytes", Number(range.Offset), Number(range.Length)]);
        else
            parts.AddRange(["text", Number(span.Line), Number(span.Column), Number(span.EndLine), Number(span.EndColumn)]);
        parts.AddRange(["member", member is null ? "none" : "some", member ?? ""]);
        parts.AddRange(["kind", kind.ToString(), "site", site, "propagation", propagation.ToString()]);
        if (handler is null) {
            parts.AddRange(["handler", "none"]);
        }
        else {
            parts.AddRange(["handler", "some",
                handler.CatchesAll ? "catches-all" : "specific",
                handler.HasFilter ? "filtered" : "unfiltered",
                handler.BodyEmpty ? "empty" : "body",
                handler.Outcome.ToString(),
                Number(handler.ExceptionNames.Count)]);
            parts.AddRange(handler.ExceptionNames);
        }
        if (crossing is null) {
            parts.AddRange(["crossing", "none"]);
        }
        else {
            parts.AddRange(["crossing", "some",
                crossing.CrossesCall ? "crosses-call" : "local",
                crossing.Callee is null ? "callee:none" : "callee:some", crossing.Callee ?? "",
                crossing.Boundary is null ? "boundary:none" : "boundary:some", crossing.Boundary ?? "",
                crossing.Condition is null ? "condition:none" : "condition:some", crossing.Condition ?? ""]);
        }
        if (transaction is null) {
            parts.AddRange(["transaction", "none"]);
        }
        else {
            parts.AddRange(["transaction", "some", transaction.Action.ToString(),
                transaction.Savepoint is null ? "savepoint:none" : "savepoint:some", transaction.Savepoint ?? ""]);
        }
        parts.AddRange(["occurrence", Number(occurrence)]);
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
