using System.IO.Enumeration;
using System.Reflection.PortableExecutable;
using System.Xml;
using System.Xml.Linq;

using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;

namespace Poly.Hosting.Conversions;

/// <summary>A query's package, and how it becomes the request a front end reads. The host alone tells the languages apart.</summary>
internal sealed record PackageInput(string Path) {
    internal const string CSharp = "csharp";
    internal const string PlSql = "plsql";
    internal const string X86_64 = "x86_64";

    // What ImplicitUsings adds for Microsoft.NET.Sdk.
    private static readonly string[] _sdkUsings = [
        "System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Net.Http", "System.Threading",
        "System.Threading.Tasks",
    ];

    /// <summary>The stated language, or null to tell it from the files.</summary>
    internal string? Language { get; init; }
    internal string? Framework { get; init; }
    internal string? Configuration { get; init; }
    internal IReadOnlyList<string> References { get; init; } = [];
    internal string? LangVersion { get; init; }
    internal IReadOnlyList<string> Defines { get; init; } = [];
    internal IReadOnlyList<string> Schemas { get; init; } = [];
    internal string? LengthSemantics { get; init; }
    /// <summary>When true, a C# package may carry schema files through the shared request path (data-contract analysis).</summary>
    internal bool AllowSchemas { get; init; }

    /// <summary>When set, package source files are read only from inside it, and a project is evaluated only with <see cref="CodeRoot.AllowProjectEvaluation"/>; evaluation itself can read imports and referenced projects outside it.</summary>
    internal CodeRoot? Within { get; init; }

    /// <summary>The language and what its front end is asked to read.</summary>
    internal async Task<(string Language, SourcePackageRequest Request)> ToRequestAsync(CancellationToken cancellationToken) {
        try {
            var path = Within is null ? Path : Within.Resolve(Path);
            var isDirectory = Directory.Exists(path);
            if (!isDirectory && !File.Exists(path))
                throw new PackageInputException($"no such file or directory: {Path}");
            var full = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
            if (Schemas.Any(string.IsNullOrWhiteSpace))
                throw new PackageInputException("a schema file has no name.");
            var schemas = Schemas.Select(schema => Within is null ? System.IO.Path.GetFullPath(schema) : Within.Resolve(schema)).ToList();
            var language = Language ?? LanguageOf(full, isDirectory, schemas);
            if (language == PlSql)
                return (language, PlSqlRequest(full, isDirectory, schemas));
            if (language == X86_64)
                return (language, X86_64Request(full, isDirectory));
            if ((Schemas.Count > 0 || LengthSemantics is not null) && !AllowSchemas)
                throw new PackageInputException("--schema and --length-semantics are for PL/SQL.");
            return (language, await CSharpRequestAsync(full, isDirectory, schemas, cancellationToken));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            throw new PackageInputException(ex.Message);
        }
    }

    private string LanguageOf(string full, bool isDirectory, List<string> schemas) {
        if (!isDirectory) {
            return IsLooseSql(full) ? throw Undecided("a .sql file can be PL/SQL or any other SQL")
                : IsPlSql(full) ? PlSql : CSharp;
        }
        var files = Find(full, recursive: true, static name => IsCSharp(name) || IsPlSql(name) || IsLooseSql(name));
        var isPlSql = files.Exists(IsPlSql);
        if (files.Exists(IsCSharp))
            return isPlSql ? throw Undecided("it holds both C# and PL/SQL files") : CSharp;
        // Left out without a word, they would make the answer look complete.
        if (files.Exists(file => IsLooseSql(file) && !IsOneOf(schemas, file)))
            throw Undecided("it holds .sql files, which can be PL/SQL or any other SQL");
        return isPlSql ? PlSql : CSharp;

        PackageInputException Undecided(string reason) =>
            new($"{Path}: {reason}; state the language with --lang {CSharp} or --lang {PlSql}.");
    }

    private static bool IsCSharp(string file) => file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    private static bool IsLooseSql(string file) => file.EndsWith(".sql", StringComparison.OrdinalIgnoreCase);

    private static bool IsPlSql(string file) =>
        System.IO.Path.GetExtension(file).ToLowerInvariant() is ".pks" or ".pkb" or ".pls" or ".plb" or ".prc" or ".fnc";

    // The relative path knows whether the platform's names differ by case.
    private bool IsOneOf(List<string> schemas, string file) {
        // Within a root, the schemas are named by what their links lead to.
        var real = Within?.Resolve(file) ?? file;
        return schemas.Exists(schema => System.IO.Path.GetRelativePath(schema, real) == ".");
    }


    private SourcePackageRequest X86_64Request(string full, bool isDirectory) {
        if (Schemas.Count > 0 || LengthSemantics is not null || Framework is not null || References.Count > 0
            || LangVersion is not null || Defines.Count > 0)
            throw new PackageInputException("--schema, --length-semantics, --framework, --reference, --lang-version and --define are not for x86_64.");
        var documents = isDirectory
            ? Find(full, recursive: true, static _ => true).Where(IsElfFile)
            : [full];
        if (isDirectory && !documents.Any())
            throw new PackageInputException($"no x86_64 ELF files found: {Path}");
        return Request(full, isDirectory, documents, [], new Dictionary<string, string>(), "x86_64 ELF");
    }

    private static bool IsElfFile(string file) {
        try {
            using var stream = File.OpenRead(file);
            Span<byte> magic = stackalloc byte[4];
            return stream.Read(magic) == 4 && magic[0] == 0x7f && magic[1] == (byte)'E' && magic[2] == (byte)'L' && magic[3] == (byte)'F';
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
            // The front end reports an unreadable document as one the ledger holds.
            return true;
        }
    }

    private SourcePackageRequest PlSqlRequest(string full, bool isDirectory, List<string> schemas) {
        if (Framework is not null || Configuration is not null || References.Count > 0 || LangVersion is not null || Defines.Count > 0)
            throw new PackageInputException("--framework, --configuration, --reference, --lang-version and --define are for C#.");
        if (!isDirectory && !IsPlSql(full) && !IsLooseSql(full))
            throw new PackageInputException($"not a PL/SQL file (.pks, .pkb, .pls, .plb, .prc, .fnc, .sql) or a directory: {Path}");
        var options = new Dictionary<string, string>();
        Add(options, PlSqlPackageFrontEnd.LengthSemanticsOption, LengthSemantics);
        var documents = (isDirectory ? Find(full, recursive: true, static name => IsPlSql(name) || IsLooseSql(name)) : [full])
            .Where(file => !IsOneOf(schemas, file));
        return Request(full, isDirectory, documents, schemas, options, "PL/SQL");
    }

    private async Task<SourcePackageRequest> CSharpRequestAsync(
        string full, bool isDirectory, List<string> schemas, CancellationToken cancellationToken) {
        var schemaReferences = AllowSchemas ? schemas : [];
        var extension = isDirectory ? "" : System.IO.Path.GetExtension(full).ToLowerInvariant();
        if (extension == ".csproj") {
            if (Within is { AllowProjectEvaluation: false })
                throw new PathRefusedException($"a .csproj is not read here, because evaluating it runs its build logic; start the server with --allow-project-eval or name its directory instead: {Path}");
            if (References.Count > 0 || LangVersion is not null || Defines.Count > 0)
                throw new PackageInputException("--reference, --lang-version and --define are for a file or directory; a project states its own.");
            var project = Within is { } root
                ? await root.EvaluateProject(full, Framework, Configuration, cancellationToken)
                : await ProjectEvaluation.RunAsync(full, Framework, Configuration, cancellationToken);
            if (Within is not null)
                RestrictEvaluatedInputs(project.Options);
            return Request(System.IO.Path.GetFileNameWithoutExtension(full), System.IO.Path.GetDirectoryName(full)!,
                project.Documents, project.References, project.Options, ".cs",
                schemaReferences: schemaReferences);
        }
        if (Framework is not null)
            throw new PackageInputException("--framework is for a .csproj.");
        if (Configuration is not null)
            throw new PackageInputException("--configuration is for a .csproj.");
        if (!isDirectory && extension != ".cs")
            throw new PackageInputException($"not a .cs file, a .csproj or a directory: {Path}");

        var documents = isDirectory ? Find(full, recursive: true, IsCSharp) : [full];
        var options = new Dictionary<string, string>();
        Add(options, "LangVersion", LangVersion);
        Add(options, "DefineConstants", string.Join(';', Defines));
        Add(options, "GlobalUsings", GlobalUsings(isDirectory ? full : System.IO.Path.GetDirectoryName(full)!, isDirectory));
        return Request(full, isDirectory, documents, Assemblies(), options, ".cs",
            schemaReferences: schemaReferences);
    }

    private SourcePackageRequest Request(
        string full, bool isDirectory, IEnumerable<string> documents, IEnumerable<string> references,
        Dictionary<string, string> options, string kind, IEnumerable<string>? schemaReferences = null) {
        var root = isDirectory ? full : System.IO.Path.GetDirectoryName(full)!;
        var name = System.IO.Path.GetFileName(full);
        var paths = documents.Select(file => System.IO.Path.GetRelativePath(root, file)).ToList();
        // A package path takes a backslash for a separator everywhere, so such a name would open another file.
        if (System.IO.Path.DirectorySeparatorChar != '\\' && paths.Find(static path => path.Contains('\\')) is { } misread)
            throw new PackageInputException($"a file name that holds a backslash cannot be read: {misread}");
        return Request(name.Length > 0 ? name : full, root, paths, references, options, kind, schemaReferences);
    }

    /// <summary>A file that was found, not asked for: its link may lead out of <see cref="Within"/>.</summary>
    private string Allowed(string file) {
        Within?.Resolve(file);
        return file;
    }

    /// <summary>Drops evaluated analyzer and AdditionalFiles inputs that lead out of the code root, and ledgers what was dropped.</summary>
    private void RestrictEvaluatedInputs(Dictionary<string, string> options) {
        var excluded = new List<string>();
        foreach (var (option, construct) in new (string Option, string Construct)[] {
            ("SourceGenerators", "source-generator"),
            ("AdditionalFiles", "additional-file"),
        }) {
            if (!options.TryGetValue(option, out var value))
                continue;
            var kept = new List<string>();
            var skipped = false;
            foreach (var path in value.Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                try {
                    kept.Add(Within!.Resolve(path));
                }
                catch (PackageInputException) {
                    skipped = true;
                }
            }
            if (kept.Count > 0)
                options[option] = string.Join(System.IO.Path.PathSeparator, kept);
            else
                options.Remove(option);
            if (skipped && !excluded.Contains(construct))
                excluded.Add(construct);
        }
        if (excluded.Count > 0)
            options["ExcludedInputs"] = string.Join(';', excluded);
    }

    internal static void Add(Dictionary<string, string> options, string name, string? value) {
        if (!string.IsNullOrWhiteSpace(value))
            options[name] = value;
    }

    private SourcePackageRequest Request(
        string id, string root, IEnumerable<string> documents, IEnumerable<string> references, Dictionary<string, string> options,
        string kind, IEnumerable<string>? schemaReferences = null) {
        options["IncludeExplicit"] = "true";
        SourcePackageRequest request;
        try {
            request = new(id, root, documents, references: references, options: options,
                schemaReferences: schemaReferences ?? []);
        }
        catch (ArgumentException ex) {
            // A name that this file system allows and a package path does not, such as C:a.cs.
            throw new PackageInputException(ex.Message);
        }
        // As the front end opens them.
        foreach (var document in request.Documents)
            Allowed(System.IO.Path.Combine(root, document));
        return request.Documents.Count > 0 ? request : throw new PackageInputException($"no {kind} files found: {Path}");
    }

    private static List<string> Find(string directory, bool recursive, Func<string, bool> accept) {
        var files = new FileSystemEnumerable<string>(
            directory,
            static (ref entry) => entry.ToFullPath(),
            new EnumerationOptions { RecurseSubdirectories = recursive, AttributesToSkip = 0, IgnoreInaccessible = false }) {
            ShouldIncludePredicate = (ref entry) => !entry.IsDirectory && accept(entry.FileName.ToString()),
            ShouldRecursePredicate = static (ref entry) => (entry.Attributes & FileAttributes.ReparsePoint) == 0
                && !IsExcludedDirectory(entry.FileName),
        };
        return [.. files.Order(StringComparer.Ordinal)];
    }

    private static bool IsExcludedDirectory(ReadOnlySpan<char> name) =>
        !name.IsEmpty
        && (name.Equals("bin", StringComparison.OrdinalIgnoreCase)
            || name.Equals("obj", StringComparison.OrdinalIgnoreCase)
            || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
            || name[0] == '.');

    internal static List<string> DefaultAssemblies() =>
        [.. ManagedUnrestricted(System.IO.Path.GetDirectoryName(typeof(object).Assembly.Location)!)];

    private List<string> Assemblies() {
        var assemblies = DefaultAssemblies();
        var names = assemblies.Select(SimpleName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var reference in References) {
            if (Directory.Exists(reference)) {
                assemblies.AddRange(Managed(System.IO.Path.GetFullPath(reference)).Where(file => names.Add(SimpleName(file))));
            }
            else if (File.Exists(reference)) {
                var file = Allowed(System.IO.Path.GetFullPath(reference));
                names.Add(SimpleName(file));
                assemblies.Add(file);
            }
            else {
                throw new PackageInputException($"no such file or directory: {reference}");
            }
        }
        return assemblies;

        static string SimpleName(string file) => System.IO.Path.GetFileNameWithoutExtension(file);
    }

    private IEnumerable<string> Managed(string directory) =>
        Find(directory, recursive: false, static name => name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(Allowed).Where(IsManaged);

    private static IEnumerable<string> ManagedUnrestricted(string directory) =>
        Find(directory, recursive: false, static name => name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).Where(IsManaged);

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
    private string GlobalUsings(string root, bool recursive) {
        var usings = new List<string>();
        var isImplicit = false;
        foreach (var file in Projects(root, recursive).Concat(NearestAbove(root))) {
            XDocument project;
            try {
                // As MSBuild reads it: a document type is no error, and nothing it names is loaded.
                using var reader = XmlReader.Create(File.OpenRead(Allowed(file)),
                    new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, CloseInput = true });
                project = XDocument.Load(reader);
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

        List<string> NearestAbove(string directory) {
            for (var parent = Directory.GetParent(directory); parent is not null && Within?.Contains(parent.FullName) != false; parent = parent.Parent) {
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
