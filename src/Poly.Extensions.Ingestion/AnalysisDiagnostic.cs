namespace Poly.Extensions.Ingestion;

/// <summary>The standard diagnostic identity and position projected from one <see cref="AnalysisFinding"/>.</summary>
public sealed record AnalysisDiagnostic(
    string Code,
    string Severity,
    string File,
    int? Line,
    int? Column,
    int? EndLine,
    int? EndColumn,
    string? Member,
    string Message,
    long? Offset = null,
    long? Length = null) {
    public string Code { get; } = Required(Code, nameof(Code));
    public string Severity { get; } = Severity is "warning" or "hint" or "information"
        ? Severity : throw new ArgumentException($"'{Severity}' is not a diagnostic severity.", nameof(Severity));
    public string File { get; } = Required(File, nameof(File));
    public int? Line { get; } = Line;
    public int? Column { get; } = Column;
    public int? EndLine { get; } = EndLine;
    public int? EndColumn { get; } = EndColumn;
    public string? Member { get; } = Member is null ? null : Required(Member, nameof(Member));
    public string Message { get; } = Required(Message, nameof(Message));
    public long? Offset { get; } = Offset;
    public long? Length { get; } = Length;

    /// <summary>Projects one finding; the finding order is the diagnostic order.</summary>
    public static AnalysisDiagnostic From(AnalysisFinding finding) {
        ArgumentNullException.ThrowIfNull(finding);
        return finding.Span is SourceRange range
            ? new(finding.Code, finding.Severity, range.Document, null, null, null, null, finding.Member, finding.Message,
                range.Offset, range.Length)
            : new(finding.Code, finding.Severity, finding.Span.Document, finding.Span.Line, finding.Span.Column,
                finding.Span.EndLine, finding.Span.EndColumn, finding.Member, finding.Message);
    }

    private static string Required(string value, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }
}
