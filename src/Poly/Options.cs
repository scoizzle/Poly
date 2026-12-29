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
    public bool VerifyCompile { get; init; }
    public string Verbosity { get; set; } = Severities.Warning;
    public string? Language { get; set; }
    public string? LengthSemantics { get; set; }
    public string? Framework { get; set; }
    public string? LangVersion { get; set; }
    public List<string> Schemas { get; } = [];
    public List<string> References { get; } = [];
    public List<string> Defines { get; } = [];

    /// <summary>
    /// The host target, or null when the driver names none. Forwarded to the compile call, which
    /// reports an undeclared one as <c>DSL0005</c>; never defaulted from a document's <c>uses</c> line.
    /// </summary>
    public string? Target { get; set; }

    /// <summary>
    /// The one compiler factory: the host compilation factory applies the seed alias and implicit set.
    /// The LSP server and <c>poly</c> both build through it.
    /// </summary>
    internal static PolyCompiler CreateCompiler(string? seed) =>
        HostCompilation.CreateCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds, seed);

    /// <summary>The one workspace compiler factory for directory workspaces.</summary>
    internal static WorkspaceCompiler CreateWorkspaceCompiler(string? seed) =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds, seed);
}
