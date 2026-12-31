using System.Reflection;
using System.Security.Cryptography;
using System.Text;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql.Binding;
using Poly.Extensions.PlSql.Schema;
using Poly.Extensions.PlSql.Syntax;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.PlSql;

/// <summary>
/// Reads Oracle PL/SQL packages, subprograms and blocks and states every implicit conversion their code and its SQL apply:
/// queries and subqueries, INSERT, UPDATE, DELETE, cursors and FORALL. Other SQL is a ledger entry.
/// Source it does not understand, a name it does not find and a pair of types Oracle documents no conversion for are ledger
/// entries. A request's references are schema files, which say the types of the tables that SQL, <c>%TYPE</c>
/// and <c>%ROWTYPE</c> name and are no documents of the package: DDL (<c>.sql</c>), read in the order given as one script, or an export of
/// ALL_TAB_COLUMNS (<c>.csv</c>, <c>.json</c>). A malformed one is an <see cref="ArgumentException"/>, because a partial schema
/// would give wrong types; a table that no file defines in full is an entry where it is used.
/// </summary>
public sealed class PlSqlPackageFrontEnd : ISourcePackageFrontEnd {
    /// <summary>What a character length without a unit counts: <c>BYTE</c> (the default, as Oracle's) or <c>CHAR</c>.</summary>
    public const string LengthSemanticsOption = "NLS_LENGTH_SEMANTICS";
    /// <summary><c>true</c> to report the conversions the source writes (<c>CAST</c>) too. Default: <c>false</c>.</summary>
    public const string IncludeExplicitOption = "IncludeExplicit";
    /// <summary>The coverage code for a contract field whose node has no usable source location.</summary>
    public const string ContractFieldUnsitedCode = "plsql-unsited";

    internal const string LanguageName = "plsql";

    private static readonly string Producer = "plsql-poly@" + typeof(PlSqlPackageFrontEnd).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public string Language => LanguageName;

    public IngestResult Ingest(SourcePackageRequest request, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(request);
        var (session, includeExplicit) = ReadOptions(request);
        var schema = ReadSchema(request, session, cancellationToken);

        var ledger = new List<CoverageLedgerEntry>();
        var documents = new List<SourceDocument>();
        var texts = new List<(string Path, string Text)>();
        foreach (var path in request.Documents) {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] bytes;
            try {
                bytes = request.Contents.TryGetValue(path, out var content)
                    ? Encoding.UTF8.GetBytes(content)
                    : File.ReadAllBytes(Path.Combine(request.Root, path));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
                ledger.Add(new(CoverageEntryKind.DocumentNotRead, "document",
                    exception is FileNotFoundException or DirectoryNotFoundException ? "not-found" : "unreadable", path));
                continue;
            }
            try {
                texts.Add((path, StrictUtf8.GetString(bytes)));
            }
            catch (DecoderFallbackException) {
                // A guessed encoding would move the columns.
                ledger.Add(new(PlSqlReason.InvalidEncoding.Kind, PlSqlReason.InvalidEncoding.Construct, PlSqlReason.InvalidEncoding.Code, path));
                continue;
            }
            documents.Add(new(path, Convert.ToHexStringLower(SHA256.HashData(bytes))));
        }

        // The passes recurse over the nodes as the lowering does over the syntax.
        return ExecutionStack.RunOnParseStack(() => {
            var set = PlSqlSourceSet.Read(texts);
            cancellationToken.ThrowIfCancellationRequested();
            var lowered = PlSqlLowering.Lower(set, schema, session, cancellationToken);
            ledger.AddRange(set.Coverage.Entries);
            ledger.AddRange(lowered.Entries);
            var package = new SourcePackage(request.Id, Language, request.Root, request.Revision, documents);
            return PostLoweringIngestion.Ingest(lowered.Root, OracleTypeSystem.Shared, [
                    new PlSqlBinder(lowered.Types, lowered.Members, lowered.Facts),
                    new PlSqlConversionAnalyzer(lowered.Sites, lowered.Reported, lowered.Deferred),
                ], lowered.Sites, package, Producer, ledger, coverage => CountMembers(set, coverage.Entries), includeExplicit,
                includeConversion: static conversion => conversion.Kind is not (ConversionKind.Identity or ConversionKind.ReferenceOrBoxing),
                failureSites: lowered.FailureSites,
                extraContractFields: PlSqlSchemaContractEndpoints.SchemaFacts(schema, session),
                contractFieldUnsitedCode: ContractFieldUnsitedCode);
        });
    }

    private static SchemaCatalog ReadSchema(SourcePackageRequest request, OracleLengthSemantics session, CancellationToken cancellationToken) =>
        ReadSchemaFiles(request.SchemaReferences.Concat(request.References), session, cancellationToken);

    internal static SchemaCatalog ReadSchemaFiles(
        IEnumerable<string> paths, OracleLengthSemantics session, CancellationToken cancellationToken) {
        var files = new List<(string Path, string Text)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths) {
            cancellationToken.ThrowIfCancellationRequested();
            if (!seen.Add(path))
                continue;
            if (!SchemaCatalog.IsSchemaFile(path))
                throw new ArgumentException($"'{path}' is not a schema file: PL/SQL reads .sql, .csv and .json.", "request");
            byte[] bytes;
            try {
                bytes = File.ReadAllBytes(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) {
                throw new ArgumentException($"The schema file '{path}' cannot be read: {exception.Message}", "request", exception);
            }
            try {
                files.Add((path, StrictUtf8.GetString(bytes)));
            }
            catch (DecoderFallbackException exception) {
                var line = bytes.AsSpan(0, Math.Clamp(exception.Index, 0, bytes.Length)).Count((byte)'\n') + 1;
                throw new ArgumentException(new SchemaFileException(path, line, "the file is not UTF-8").Message, "request", exception);
            }
        }
        try {
            return SchemaCatalog.Read(files, session, cancellationToken);
        }
        catch (SchemaFileException exception) {
            throw new ArgumentException(exception.Message, "request", exception);
        }
    }

    private static (OracleLengthSemantics Session, bool IncludeExplicit) ReadOptions(SourcePackageRequest request) {
        var (session, includeExplicit) = (OracleLengthSemantics.Byte, false);
        foreach (var (name, value) in request.Options) {
            switch (name) {
                case LengthSemanticsOption:
                    session = value.ToUpperInvariant() switch {
                        "BYTE" => OracleLengthSemantics.Byte,
                        "CHAR" => OracleLengthSemantics.Char,
                        _ => throw Invalid(),
                    };
                    break;
                case IncludeExplicitOption:
                    if (!bool.TryParse(value, out includeExplicit))
                        throw Invalid();
                    break;
                default:
                    throw new ArgumentException($"PL/SQL has no option '{name}'.", nameof(request));
            }

            ArgumentException Invalid() => new($"'{value}' is not a value of the option '{name}'.", nameof(request));
        }
        return (session, includeExplicit);
    }

    /// <summary>The subprograms with a body, and whatever else an entry names: package initialization, or a subprogram that is
    /// only declared.</summary>
    private static int CountMembers(PlSqlSourceSet set, IReadOnlyList<CoverageLedgerEntry> entries) {
        var members = set.Documents.SelectMany(static document => document.Subprograms.Where(static site => site.Subprogram.Body is not null)
            .Select(site => (Document: (string?)document.Path, Member: (string?)(site.Package?.Name is { } package ? $"{package.Folded}.{site.Name}" : site.Name)))).ToList();
        var known = members.ToHashSet();
        return members.Count + entries.Where(entry => entry.Member is not null && !known.Contains((entry.Document, entry.Member)))
            .Select(static entry => (entry.Document, entry.Member)).Distinct().Count();
    }
}
