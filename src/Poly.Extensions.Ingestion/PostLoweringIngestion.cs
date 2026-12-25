using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.Ingestion;

/// <summary>Where a conversion that the shared analysis records happens in the source.</summary>
/// <param name="Name">What the conversion happens at: one of <see cref="ConversionSites"/> or the language's own.</param>
/// <param name="Span">Where the converted expression is.</param>
/// <param name="Member">The enclosing member, qualified, when there is one.</param>
public sealed class ConversionSite {
    /// <summary>A site named <paramref name="Name"/>, at <paramref name="Span"/>, in <paramref name="Member"/>.</summary>
    public ConversionSite(string Name, SourceSpan Span, string? Member = null) {
        this.Name = !string.IsNullOrWhiteSpace(Name)
            ? Name : throw new ArgumentException("A conversion site states a name.", nameof(Name));
        this.Span = Span ?? throw new ArgumentNullException(nameof(Span));
        this.Member = Member;
    }

    public string Name { get; }
    public SourceSpan Span { get; }
    public string? Member { get; }
}

/// <summary>
/// The one path from a lowered Poly tree to an <see cref="IngestResult"/>. A front end that lowers to the Poly AST
/// contributes its node analyzers and conversion sites; this runs them with the shared conversion metadata pass and turns
/// each recorded conversion into a <see cref="ConversionFact"/>.
/// </summary>
public static class PostLoweringIngestion {
    /// <param name="root">The lowered tree to analyze.</param>
    /// <param name="typeSystem">The language's type system, which spells the types and decides their conversions.</param>
    /// <param name="analyzers">The contributed passes, in the order they run, before the shared conversion metadata pass.</param>
    /// <param name="sites">Where each recorded conversion happens, by the node and implicitness the metadata names.</param>
    /// <param name="package">The package that was read.</param>
    /// <param name="producer">The front end and its version.</param>
    /// <param name="ledger">Everything not covered; enumerated after analysis, so a contributed analyzer may add entries.</param>
    /// <param name="members">How many members were searched, from the final ledger, or null when the front end does not count them.</param>
    /// <param name="includeExplicit">True to state the conversions the source writes too.</param>
    /// <param name="includeConversion">The front end's own rule for which recorded conversions become facts, when it has one.</param>
    public static IngestResult Ingest(
        Node root, ITypeSystem typeSystem, IEnumerable<INodeAnalyzer> analyzers,
        IReadOnlyDictionary<(NodeId Node, bool IsImplicit), ConversionSite> sites,
        SourcePackage package, string producer, IEnumerable<CoverageLedgerEntry> ledger,
        Func<CoverageLedger, int?>? members = null, bool includeExplicit = false,
        Func<ConversionMetadata, bool>? includeConversion = null) {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(typeSystem);
        ArgumentNullException.ThrowIfNull(analyzers);
        ArgumentNullException.ThrowIfNull(sites);
        ArgumentNullException.ThrowIfNull(package);
        ArgumentException.ThrowIfNullOrWhiteSpace(producer);
        ArgumentNullException.ThrowIfNull(ledger);

        var builder = new AnalyzerBuilder();
        foreach (var analyzer in analyzers)
            builder.AddAnalyzer(analyzer);
        builder.UseConversionMetadata();
        var analysis = builder.Build().Analyze(root, settings: AnalysisSettings.Default.With<ITypeSystem>(typeSystem));

        var facts = new List<ConversionFact>();
        foreach (var conversion in analysis.GetConversions()) {
            if ((conversion.IsExplicit && !includeExplicit)
                || (includeConversion is not null && !includeConversion(conversion)))
                continue;
            if (!sites.TryGetValue((conversion.Node.Id, conversion.IsImplicit), out var site))
                throw new InvalidOperationException(
                    $"The conversion from {conversion.SourceType.Name} to {conversion.TargetType.Name} has no site.");
            facts.Add(ConversionFactAdapter.From(conversion, typeSystem, package.Language, site.Span, site.Name, site.Member));
        }

        var coverage = new CoverageLedger(ledger);
        return new IngestResult(package, producer, facts, coverage, members?.Invoke(coverage));
    }
}
