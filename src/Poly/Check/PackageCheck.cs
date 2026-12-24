using System.Text.Json;

using Poly.Compilation;
using Poly.Extensions.Ingestion;
using Poly.Hosting.Conversions;

namespace Poly.Hosting;

/// <summary>Package diagnostics for <c>poly check</c> and <c>poly lsp</c>: findings and coverage projected to diagnostics.</summary>
internal static class PackageCheck {
    internal const string DocumentNotReadCode = "PKG0001";
    internal const string DocumentHasErrorsCode = "PKG0002";
    internal const string CoverageCode = "PKG0003";
    internal const string CheckFailedCode = "PKG0004";

    /// <summary>True when <paramref name="path"/> selects C#/PL/SQL package mode rather than a <c>.poly</c> document.</summary>
    internal static bool IsSourcePath(string path, string? language) {
        if (Directory.Exists(path))
            return !Directory.EnumerateFiles(path, "*.poly", SearchOption.TopDirectoryOnly).Any();
        var extension = Path.GetExtension(path).ToLowerInvariant();
        return extension is ".cs" or ".csproj" or ".pks" or ".pkb" or ".pls" or ".plb" or ".prc" or ".fnc"
            || (extension == ".sql" && string.Equals(language, PackageInput.PlSql, StringComparison.Ordinal));
    }

    internal static int Run(Options options, TextWriter stdout, TextWriter stderr) {
        var diagnostics = new List<CompileDiagnostic>();
        try {
            var frontEnds = PolyCommand.SourceFrontEnds().ToDictionary(static frontEnd => frontEnd.Language, StringComparer.Ordinal);
            foreach (var path in options.Paths) {
                var input = new PackageInput(path) {
                    Language = options.Language,
                    Framework = options.Framework,
                    References = options.References,
                    LangVersion = options.LangVersion,
                    Defines = options.Defines,
                    Schemas = options.Schemas,
                    LengthSemantics = options.LengthSemantics,
                };
                var (language, request) = input.ToRequestAsync(CancellationToken.None).GetAwaiter().GetResult();
                IngestResult result;
                try {
                    result = frontEnds[language].Ingest(request);
                }
                catch (ArgumentException ex) when (ex.ParamName == "request") {
                    throw new PackageInputException(ex.Message);
                }
                diagnostics.AddRange(result.Findings.Select(finding =>
                    WithFile(FromFinding(finding), PackageFile(result.Package.Root, finding.Span.Document))));
                diagnostics.AddRange(result.Coverage.Entries.Select(entry =>
                    WithFile(
                        FromCoverage(entry, result.Package.Id),
                        entry.Document is { } document ? PackageFile(result.Package.Root, document) : result.Package.Id)));
            }
        }
        catch (PackageInputException ex) {
            stderr.WriteLine($"poly: {ex.Message}");
            return 1;
        }
        if (options.Format == "json") {
            stdout.WriteLine(DiagnosticFormat.ToJson(diagnostics).ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        else {
            foreach (var line in DiagnosticFormat.TextLines(diagnostics, options.Verbosity))
                stdout.WriteLine(line);
        }
        var errors = diagnostics.Count(static diagnostic => diagnostic.IsError);
        var warnings = diagnostics.Count(static diagnostic => diagnostic.IsWarning);
        return errors > 0 || (options.WarnAsError && warnings > 0) ? 1 : 0;
    }

    internal static CompileDiagnostic FromFinding(AnalysisFinding finding) {
        var text = finding.Span is not SourceRange;
        return new(
            finding.Span.Document,
            text ? finding.Span.Line : 1,
            text ? finding.Span.Column : 1,
            text ? finding.Span.EndLine : 1,
            text ? finding.Span.EndColumn : 1,
            finding.Severity,
            finding.Code,
            finding.Message,
            finding.Member ?? $"{finding.FactKind}.{finding.Kind}",
            text);
    }

    internal static CompileDiagnostic FromFailure(string file, Exception exception) => new(
        file, 1, 1, 1, 1,
        Severities.Error,
        CheckFailedCode,
        $"could not check the document: {exception.Message}",
        "package",
        false);

    internal static CompileDiagnostic FromCoverage(CoverageLedgerEntry entry, string? fallbackFile = null) {
        var (code, severity) = entry.Kind switch {
            CoverageEntryKind.DocumentNotRead => (DocumentNotReadCode, Severities.Error),
            CoverageEntryKind.DocumentHasErrors => (DocumentHasErrorsCode, Severities.Warning),
            _ => (CoverageCode, Severities.Information),
        };
        var text = entry.Span is not null and not SourceRange;
        var position = entry.Span switch {
            null => "",
            SourceRange range => $" at bytes {range.Offset}+{range.Length}",
            _ => $" at {entry.Span.Line}:{entry.Span.Column}",
        };
        var message = $"{entry.Kind}: {entry.Construct} ({entry.Code})"
            + (entry.Member is null ? "" : $" in {entry.Member}") + position;
        return new(
            entry.Document ?? fallbackFile ?? entry.Construct,
            text ? entry.Span!.Line : 1,
            text ? entry.Span!.Column : 1,
            text ? entry.Span!.EndLine : 1,
            text ? entry.Span!.EndColumn : 1,
            severity,
            code,
            message,
            entry.Member ?? entry.Construct,
            text);
    }

    private static string PackageFile(string root, string document) =>
        Path.IsPathRooted(document) ? Path.GetFullPath(document) : Path.GetFullPath(Path.Combine(root, document));

    private static CompileDiagnostic WithFile(CompileDiagnostic diagnostic, string file) => diagnostic with { File = file };
}
