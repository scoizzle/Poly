using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.Ingestion;

namespace Poly.Tests.Ingestion;

/// <summary>A C# package in a temporary directory, read through the public front end.</summary>
internal sealed class RoslynPackage : IDisposable {
    private static readonly string RuntimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location)!;

    /// <summary>The managed assemblies of the running .NET runtime.</summary>
    public static IReadOnlyList<string> Platform { get; } = [
        .. ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator)
            .Where(static path => Path.GetDirectoryName(path) == RuntimeDirectory),
    ];

    // A snippet binds against these alone: every read loads its references again.
    public static IReadOnlyList<string> Core { get; } = [
        .. new[] {
            "System.Private.CoreLib", "System.Runtime", "System.Collections", "System.Linq", "System.Linq.Expressions",
            "Microsoft.CSharp", "System.Console",
        }.Select(static name => Path.Combine(RuntimeDirectory, name + ".dll")),
    ];

    public RoslynPackage(params (string Path, string Text)[] documents) {
        Root = Directory.CreateTempSubdirectory("poly-roslyn-").FullName;
        Documents = [.. documents.Select(static document => document.Path)];
        foreach (var (path, text) in documents) {
            var full = Path.Combine(Root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
    }

    public string Root { get; }
    public IReadOnlyList<string> Documents { get; }

    public IngestResult Ingest(
        IEnumerable<string>? documents = null, IEnumerable<string>? references = null, params (string Name, string Value)[] options) =>
        new RoslynCSharpFrontEnd().Ingest(new SourcePackageRequest("Demo", Root, documents ?? Documents, references: references ?? Core,
            options: options.ToDictionary(static option => option.Name, static option => option.Value)));

    /// <summary>One document, read with the conversions the source writes included.</summary>
    public static IngestResult Read(string source) {
        using var package = new RoslynPackage(("A.cs", source));
        return package.Ingest(options: (RoslynCSharpFrontEnd.IncludeExplicitOption, "true"));
    }

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
