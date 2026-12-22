using System.IO.Enumeration;
using System.Reflection.PortableExecutable;
using System.Xml;
using System.Xml.Linq;

using Poly.Extensions.Ingestion;

namespace Poly.Hosting.Conversions;

/// <summary>The command line's package, and how it becomes the request a front end reads.</summary>
internal sealed record PackageInput(
    string Path, string? Framework, IReadOnlyList<string> References, string? LangVersion, IReadOnlyList<string> Defines,
    bool IncludeExplicit) {
    // What ImplicitUsings adds for Microsoft.NET.Sdk.
    private static readonly string[] _sdkUsings = [
        "System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Net.Http", "System.Threading",
        "System.Threading.Tasks",
    ];

    internal async Task<SourcePackageRequest> ToRequestAsync(CancellationToken cancellationToken) {
        var isDirectory = Directory.Exists(Path);
        if (!isDirectory && !File.Exists(Path))
            throw new PackageInputException($"no such file or directory: {Path}");
        var full = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(Path));
        var extension = isDirectory ? "" : System.IO.Path.GetExtension(full).ToLowerInvariant();
        if (extension == ".csproj") {
            if (References.Count > 0 || LangVersion is not null || Defines.Count > 0)
                throw new PackageInputException("--reference, --lang-version and --define are for a file or directory; a project states its own.");
            var project = await ProjectEvaluation.RunAsync(full, Framework, cancellationToken);
            return Request(System.IO.Path.GetFileNameWithoutExtension(full), System.IO.Path.GetDirectoryName(full)!,
                project.Documents, project.References, project.Options);
        }
        if (Framework is not null)
            throw new PackageInputException("--framework is for a .csproj.");
        if (!isDirectory && extension != ".cs")
            throw new PackageInputException($"not a .cs file, a .csproj or a directory: {Path}");

        var root = isDirectory ? full : System.IO.Path.GetDirectoryName(full)!;
        try {
            var documents = isDirectory
                ? Find(root, recursive: true, static name => name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                : [full];
            var options = new Dictionary<string, string>();
            Add(options, "LangVersion", LangVersion);
            Add(options, "DefineConstants", string.Join(';', Defines));
            Add(options, "GlobalUsings", GlobalUsings(root, isDirectory));
            var name = System.IO.Path.GetFileName(full);
            return Request(name.Length > 0 ? name : full, root,
                documents.Select(file => System.IO.Path.GetRelativePath(root, file)), Assemblies(), options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            throw new PackageInputException(ex.Message);
        }
    }

    internal static void Add(Dictionary<string, string> options, string name, string? value) {
        if (!string.IsNullOrWhiteSpace(value))
            options[name] = value;
    }

    private SourcePackageRequest Request(
        string id, string root, IEnumerable<string> documents, IEnumerable<string> references, Dictionary<string, string> options) {
        options["IncludeExplicit"] = IncludeExplicit ? "true" : "false";
        var request = new SourcePackageRequest(id, root, documents, references: references, options: options);
        return request.Documents.Count > 0 ? request : throw new PackageInputException($"no .cs files found: {Path}");
    }

    private static List<string> Find(string directory, bool recursive, Func<string, bool> accept) {
        var files = new FileSystemEnumerable<string>(
            directory,
            static (ref entry) => entry.ToFullPath(),
            new EnumerationOptions { RecurseSubdirectories = recursive, AttributesToSkip = 0, IgnoreInaccessible = false }) {
            ShouldIncludePredicate = (ref entry) => !entry.IsDirectory && accept(entry.FileName.ToString()),
            ShouldRecursePredicate = static (ref entry) => (entry.Attributes & FileAttributes.ReparsePoint) == 0
                && entry.FileName is not ("bin" or "obj" or "node_modules") && !entry.FileName.StartsWith('.'),
        };
        return [.. files.Order(StringComparer.Ordinal)];
    }

    private List<string> Assemblies() {
        var assemblies = Managed(System.IO.Path.GetDirectoryName(typeof(object).Assembly.Location)!).ToList();
        var names = assemblies.Select(SimpleName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var reference in References) {
            if (Directory.Exists(reference)) {
                assemblies.AddRange(Managed(System.IO.Path.GetFullPath(reference)).Where(file => names.Add(SimpleName(file))));
            }
            else if (File.Exists(reference)) {
                var file = System.IO.Path.GetFullPath(reference);
                names.Add(SimpleName(file));
                assemblies.Add(file);
            }
            else {
                throw new PackageInputException($"no such file or directory: {reference}");
            }
        }
        return assemblies;

        static string SimpleName(string file) => System.IO.Path.GetFileNameWithoutExtension(file);

        static IEnumerable<string> Managed(string directory) =>
            Find(directory, recursive: false, static name => name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).Where(IsManaged);
    }

    private static bool IsManaged(string file) {
        try {
            using var reader = new PEReader(File.OpenRead(file));
            return reader.HasMetadata;
        }
        catch (BadImageFormatException) {
            return false;
        }
    }

    /// <summary>The global usings the projects around <paramref name="root"/> state literally. Nothing is evaluated.</summary>
    private static string GlobalUsings(string root, bool recursive) {
        var usings = new List<string>();
        var isImplicit = false;
        foreach (var file in Projects(root, recursive).Concat(NearestAbove(root))) {
            XDocument project;
            try {
                project = XDocument.Load(file);
            }
            catch (XmlException) {
                continue;
            }
            isImplicit |= project.Descendants().Any(static element => element.Name.LocalName == "ImplicitUsings"
                && element.Value.Trim().ToLowerInvariant() is "enable" or "true");
            foreach (var item in project.Descendants().Where(static element => element.Name.LocalName == "Using")) {
                foreach (var name in (item.Attribute("Include")?.Value ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                    var text = GlobalUsing(name, Metadata(item, "Static"), Metadata(item, "Alias"));
                    if (text.AsSpan().IndexOfAny("$@%") < 0)
                        usings.Add(text);
                }
            }
        }
        // One package can hold several projects; an alias declared twice would not compile, so the first one wins.
        return string.Join(';', (isImplicit ? _sdkUsings : []).Concat(usings).DistinctBy(static text => text.Split('=')[0]));

        static string? Metadata(XElement item, string name) => item.Attribute(name)?.Value
            ?? item.Elements().FirstOrDefault(element => element.Name.LocalName == name)?.Value;

        static List<string> Projects(string directory, bool recursive) => Find(directory, recursive, static name =>
            name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || name == "Directory.Build.props");

        static List<string> NearestAbove(string directory) {
            for (var parent = Directory.GetParent(directory); parent is not null; parent = parent.Parent) {
                try {
                    if (Projects(parent.FullName, recursive: false) is { Count: > 0 } found)
                        return found;
                }
                catch (UnauthorizedAccessException) {
                    // A directory above the package that cannot be listed says nothing about the package.
                }
            }
            return [];
        }
    }

    internal static string GlobalUsing(string name, string? isStatic, string? alias) =>
        string.Equals(isStatic?.Trim(), "true", StringComparison.OrdinalIgnoreCase) ? $"static {name}"
        : string.IsNullOrWhiteSpace(alias) ? name
        : $"{alias.Trim()}={name}";
}
