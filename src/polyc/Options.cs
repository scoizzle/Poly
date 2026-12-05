using Poly.Compile;
using Poly.DomainModeling.Compile;
using Poly.Packs.Product;

namespace Polyc;

/// <summary>Parsed command line for <c>build</c> and <c>check</c>.</summary>
internal sealed class Options {
    public required string Command { get; init; }
    public List<string> Paths { get; } = [];
    public string Out { get; set; } = "./polyc-out";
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

    public const string Usage = """
        Usage:
          polyc build [<file.poly|dir>...] [--out <dir>] [--seed <name>] [--target <id>]
                      [--artifact <type>]... [--format text|json] [--warn-as-error]
                      [--verbosity info|hint]
          polyc check [<file.poly|dir>...] [--seed <name>] [--target <id>] [--format text|json]
                      [--warn-as-error] [--verbosity info|hint]
          polyc lsp
          polyc mcp

        A directory means every *.poly directly inside it (not recursive); each file is its own
        compilation unit. With no path and piped stdin, stdin is one document.
        Seeds: omitting --seed loads the implicit set [storage, persistence]; --seed authoring
        is an alias for it, and --seed language loads no ids. A document's non-empty `uses`
        list replaces the seed, so a `unique` property needs persistence or a vendor library
        in that list.
        --target is the host target. An unknown id is DSL0005 and lists the known ones. It is a
        host fact the driver forwards; `uses` never chooses it, and a platform package without
        it is an error.
        Exit codes: 0 no errors, 1 errors or usage, 2 unexpected failure.
        --format json prints a JSON array of diagnostic records. A build also prints each
        written path on stderr as `wrote <path>`.
        """;

    /// <summary>
    /// The one compiler factory: a named seed, or the product implicit set when the
    /// driver names none. The LSP server and <c>polyc</c> both build through it. The CLI word
    /// <c>authoring</c> is an alias for the implicit set (the facet pack is a compile fact now,
    /// not a seed); <c>ExtensionCatalog.Seed("authoring")</c> in the library API stays
    /// <c>[storage]</c>.
    /// </summary>
    internal static PolyCompiler CreateCompiler(string? seed) =>
        new PolyCompiler(
            ProductCatalog.Catalog,
            new SessionOptions(
                ProductCatalog.Catalog,
                seed is null || string.Equals(seed.Trim(), "authoring", StringComparison.OrdinalIgnoreCase)
                    ? ProductCatalog.ImplicitIds
                    : ExtensionCatalog.Seed(seed)));

    /// <summary>Returns null with <paramref name="error"/> set on a usage problem.</summary>
    public static Options? Parse(string[] args, out string? error) {
        error = null;
        var options = new Options { Command = args[0] };
        for (var i = 1; i < args.Length; i++) {
            var arg = args[i];
            switch (arg) {
                case "--out" or "--seed" or "--artifact" or "--format" or "--verbosity" or "--target":
                    if (i + 1 >= args.Length) {
                        error = $"{arg} needs a value.";
                        return null;
                    }
                    var value = args[++i];
                    switch (arg) {
                        case "--out": options.Out = value; break;
                        case "--seed": options.Seed = value; break;
                        case "--artifact": options.Artifacts.Add(value); break;
                        case "--target":
                            if (string.IsNullOrWhiteSpace(value)) {
                                error = "--target needs a value.";
                                return null;
                            }
                            options.Target = value;
                            break;
                        case "--format":
                            if (value is not ("text" or "json")) {
                                error = $"Unknown format '{value}'. Use text or json.";
                                return null;
                            }
                            options.Format = value;
                            break;
                        default:
                            options.Verbosity = value switch {
                                "info" or "information" => Severities.Information,
                                "hint" => Severities.Hint,
                                _ => "",
                            };
                            if (options.Verbosity.Length == 0) {
                                error = $"Unknown verbosity '{value}'. Use info or hint.";
                                return null;
                            }
                            break;
                    }
                    break;
                case "--warn-as-error":
                    options.WarnAsError = true;
                    break;
                default:
                    if (arg.StartsWith("--", StringComparison.Ordinal)) {
                        error = $"Unknown option '{arg}'.";
                        return null;
                    }
                    options.Paths.Add(arg);
                    break;
            }
        }
        if (options.Command == "check" && options.Artifacts.Count > 0) {
            error = "--artifact applies to build only.";
            return null;
        }
        // CONVERT pending #1141: ExtensionCatalog.Seed throws ArgumentException for an unknown name and
        // owns its message; the failure-returning form belongs in Poly/DomainModeling (another slice).
        try {
            if (options.Seed is { } seedName)
                ExtensionCatalog.Seed(seedName);
        }
        catch (ArgumentException ex) {
            error = ex.Message;
            return null;
        }
        return options;
    }
}