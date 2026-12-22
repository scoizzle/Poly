using System.Collections.Immutable;

using Poly.Extensions.Ingestion;
using Poly.Grammar;

namespace Poly.Extensions.PlSql.Syntax;

/// <summary>What became of a token. Each has exactly one, so no token is dropped in silence.</summary>
internal enum PlSqlTokenUse {
    /// <summary>In a form the table matched.</summary>
    Form = 1,
    /// <summary>A fixed word or mark of a form the reader nests: BEGIN, THEN, END IF, a unit's slash.</summary>
    Structure,
    /// <summary>In the span of a ledger entry.</summary>
    Ledger,
}

/// <summary>
/// A subprogram the reader found. <paramref name="Name"/> is folded and starts inside the package (null outside any): a
/// nested one is <c>OUTER.INNER</c>, which is for display: only code inside <paramref name="LocalTo"/> can see it.
/// </summary>
/// <param name="LocalTo">The body of the subprogram or block that declares it; null for a package's member and a standalone one.</param>
internal sealed record PlSqlSubprogramSite(PlSqlPackage? Package, string Name, PlSqlBody? LocalTo, PlSqlSubprogram Subprogram) {
    public bool IsNested => LocalTo is not null;
}

/// <summary>One document: its tokens, what the reader understood and what it did not.</summary>
internal sealed class PlSqlDocument {
    internal PlSqlDocument(
        string path, SourceText source, ImmutableArray<PlSqlToken> tokens, ImmutableArray<PlSqlUnit> units,
        ImmutableArray<PlSqlSubprogramSite> subprograms, ImmutableArray<CoverageLedgerEntry> entries, ImmutableArray<PlSqlTokenUse> uses) {
        Path = path;
        Source = source;
        Tokens = tokens;
        Units = units;
        Subprograms = subprograms;
        Entries = entries;
        Uses = uses;
    }

    public string Path { get; }
    public SourceText Source { get; }
    /// <summary>The tokens, the last of which is the end of the input.</summary>
    public ImmutableArray<PlSqlToken> Tokens { get; }
    public ImmutableArray<PlSqlUnit> Units { get; }
    /// <summary>Every subprogram with a readable name, at any depth, in source order.</summary>
    public ImmutableArray<PlSqlSubprogramSite> Subprograms { get; }
    public ImmutableArray<CoverageLedgerEntry> Entries { get; }
    /// <summary>One use for each token but the last.</summary>
    public ImmutableArray<PlSqlTokenUse> Uses { get; }

    public SourceSpan SpanOf(TokenRange range) => SpanOf(Path, Source, Tokens, range);

    /// <summary>From the first token's start to the last one's end; an empty range is the empty span before its token.</summary>
    internal static SourceSpan SpanOf(string path, SourceText source, ImmutableArray<PlSqlToken> tokens, TokenRange range) {
        var start = tokens[range.Start].Start;
        var end = range.Length == 0 ? start : tokens[range.End - 1].Start + tokens[range.End - 1].Length;
        var (line, column) = source.GetLineColumn(start);
        var (endLine, endColumn) = source.GetLineColumn(end);
        return new SourceSpan(path, line, column, endLine, endColumn);
    }
}
