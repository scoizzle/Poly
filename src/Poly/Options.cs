using Poly.Compilation;
using Poly.DomainModeling.Compile;
using Poly.Extensions.Product;

namespace Poly.Hosting;

/// <summary>Parsed command line for <c>build</c> and <c>check</c>.</summary>
internal sealed class Options {
    public required string Command { get; init; }
    public List<string> Paths { get; } = [];
    public string Out { get; set; } = "./poly-out";
    public string? Seed { get; set; }
    public List<string> Artifacts { get; } = [];
    public string Format { get; set; } = "text";
    public bool WarnAsError { get; set; }
    public string Verbosity { get; set; } = Severities.Warning;

    /// <summary>
    /// The host target, or null when the driver names none. Forwarded to the compile call, which
    /// reports an undeclared one as <c>DSL0005</c>; never defaulted from a document's <c>uses</c> line.
    /// </summary>
    public string? Target { get; set; }

    /// <summary>
    /// The one compiler factory: a named seed, or the product implicit set when the
    /// driver names none. The LSP server and <c>poly</c> both build through it. The CLI word
    /// <c>authoring</c> is an alias for the implicit set (the facet pack is a compile fact now,
    /// not a seed); the catalog's <c>Seed("authoring")</c> is the composition root's seed.
    /// </summary>
#pragma warning disable RS0030 // the one construction in poly (BannedSymbols.txt)
    internal static PolyCompiler CreateCompiler(string? seed) =>
        new PolyCompiler(
            ProductCatalog.Catalog,
            new SessionOptions(
                ProductCatalog.Catalog,
                seed is null || string.Equals(seed.Trim(), "authoring", StringComparison.OrdinalIgnoreCase)
                    ? ProductCatalog.ImplicitIds
                    : ProductCatalog.Catalog.Seed(seed)));
#pragma warning restore RS0030
}
