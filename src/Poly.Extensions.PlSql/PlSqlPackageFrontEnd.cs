using System.Reflection;
using System.Security.Cryptography;
using System.Text;

using Poly.AbstractSyntax.Analysis;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql.Binding;
using Poly.Extensions.PlSql.Syntax;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.PlSql;

/// <summary>
/// Reads Oracle PL/SQL packages, subprograms and blocks and states every implicit conversion their code outside SQL applies.
/// Source it does not understand, a name it does not find and a pair of types Oracle documents no conversion for are ledger
/// entries. It has no schema yet, so a request with references is refused and a type anchored to a table is an entry.
/// </summary>
public sealed class PlSqlPackageFrontEnd : ISourcePackageFrontEnd {
    /// <summary>What a character length without a unit counts: <c>BYTE</c> (the default, as Oracle's) or <c>CHAR</c>.</summary>
    public const string LengthSemanticsOption = "NLS_LENGTH_SEMANTICS";
    /// <summary><c>true</c> to report the conversions the source writes (<c>CAST</c>) too. Default: <c>false</c>.</summary>
    public const string IncludeExplicitOption = "IncludeExplicit";

    internal const string LanguageName = "plsql";

    private static readonly string Producer = "plsql-poly@" + typeof(PlSqlPackageFrontEnd).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public string Language => LanguageName;

    public IngestResult Ingest(SourcePackageRequest request, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(request);
        var (session, includeExplicit) = ReadOptions(request);
        if (request.References.Count > 0)
            throw new ArgumentException("PL/SQL has no references to read yet.", nameof(request));

        var ledger = new List<CoverageLedgerEntry>();
        var documents = new List<SourceDocument>();
        var texts = new List<(string Path, string Text)>();
        foreach (var path in request.Documents) {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] bytes;
            try {
                bytes = File.ReadAllBytes(Path.Combine(request.Root, path));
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
            var lowered = PlSqlLowering.Lower(set, session, cancellationToken);
            var analysis = new AnalyzerBuilder().AddAnalyzer(new PlSqlBinder(lowered.Types, lowered.Members)).UseConversionMetadata().Build()
                .Analyze(lowered.Root, settings: AnalysisSettings.Default.With<ITypeSystem>(OracleTypeSystem.Shared));
            ledger.AddRange(set.Coverage.Entries);
            ledger.AddRange(lowered.Entries);
            return new IngestResult(new SourcePackage(request.Id, Language, request.Root, request.Revision, documents), Producer,
                Facts(analysis.GetConversions(), lowered, includeExplicit), new CoverageLedger(ledger), CountMembers(set, ledger));
        });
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

    private static IEnumerable<ConversionFact> Facts(IReadOnlyList<ConversionMetadata> conversions, PlSqlLowered lowered, bool includeExplicit) {
        foreach (var conversion in conversions) {
            // Neither changes a value: the same type, or a constraint that admits every source value.
            if (conversion.Kind is ConversionKind.Identity or ConversionKind.ReferenceOrBoxing || (conversion.IsExplicit && !includeExplicit))
                continue;
            if (!lowered.Sites.TryGetValue((conversion.Node.Id, conversion.IsImplicit), out var site))
                throw new InvalidOperationException($"The conversion from {conversion.SourceType.Name} to {conversion.TargetType.Name} has no site.");
            yield return ConversionFactAdapter.From(conversion, OracleTypeSystem.Shared, LanguageName, site.Document.SpanOf(site.Range), site.Name, site.Member);
        }
    }

    /// <summary>The subprograms with a body, and whatever else an entry names: package initialization, or a subprogram that is
    /// only declared.</summary>
    private static int CountMembers(PlSqlSourceSet set, List<CoverageLedgerEntry> ledger) {
        var members = set.Documents.SelectMany(static document => document.Subprograms.Where(static site => site.Subprogram.Body is not null)
            .Select(site => (Document: (string?)document.Path, Member: (string?)(site.Package?.Name is { } package ? $"{package.Folded}.{site.Name}" : site.Name)))).ToList();
        var known = members.ToHashSet();
        return members.Count + ledger.Where(entry => entry.Member is not null && !known.Contains((entry.Document, entry.Member)))
            .Select(static entry => (entry.Document, entry.Member)).Distinct().Count();
    }
}
