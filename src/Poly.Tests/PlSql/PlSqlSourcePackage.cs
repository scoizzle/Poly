using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;

namespace Poly.Tests.PlSql;

/// <summary>PL/SQL documents in a temporary directory, read through the public front end.</summary>
internal sealed class PlSqlSourcePackage : IDisposable {
    public PlSqlSourcePackage(params (string Path, string Text)[] documents) {
        Root = Directory.CreateTempSubdirectory("poly-plsql-").FullName;
        Documents = [.. documents.Select(static document => document.Path)];
        foreach (var (path, text) in documents) {
            var full = Path.Combine(Root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
    }

    public string Root { get; }
    public IReadOnlyList<string> Documents { get; }

    public IngestResult Ingest(IEnumerable<string>? documents = null, IEnumerable<string>? references = null, params (string Name, string Value)[] options) =>
        new PlSqlPackageFrontEnd().Ingest(new SourcePackageRequest("Demo", Root, documents ?? Documents, references: references,
            options: options.ToDictionary(static option => option.Name, static option => option.Value)));

    public static IngestResult Read(string source, params (string Name, string Value)[] options) {
        using var package = new PlSqlSourcePackage(("a.sql", source));
        return package.Ingest(options: options);
    }

    /// <summary>The body of a procedure <c>p</c>, which declares <paramref name="declarations"/>, on line 2 and runs
    /// <paramref name="statements"/> from line 4, when each is one line.</summary>
    public static IngestResult Block(string declarations, string statements, params (string Name, string Value)[] options) =>
        Read($"CREATE PROCEDURE p IS\n{declarations}\nBEGIN\n{statements}\nEND;\n/\n", options);

    public void Dispose() => Directory.Delete(Root, recursive: true);

    /// <summary><c>line:column-line:column source -> target site category traits member</c>.</summary>
    public static string Line(ConversionFact fact) =>
        $"{fact.Span.Line}:{fact.Span.Column}-{fact.Span.EndLine}:{fact.Span.EndColumn} {Brief(fact)} {fact.Category} {fact.Traits} {fact.Member}";

    /// <summary>Every fact and then every entry, a line each.</summary>
    public static string Describe(IngestResult result) =>
        string.Join("\n", [.. result.Conversions.Select(Line), .. result.Coverage.Entries.Select(Line)]);

    /// <summary><c>source -> target site</c>.</summary>
    public static string Brief(ConversionFact fact) => $"{fact.SourceType} -> {fact.TargetType} {fact.Site}";

    /// <summary><c>line:column-line:column code member</c>.</summary>
    public static string Line(CoverageLedgerEntry entry) =>
        $"{entry.Span?.Line}:{entry.Span?.Column}-{entry.Span?.EndLine}:{entry.Span?.EndColumn} {entry.Code} {entry.Member}";
}
