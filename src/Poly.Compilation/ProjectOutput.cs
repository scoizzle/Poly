using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

using Poly.DomainModeling.Compile;
using Poly.Extensions.CSharp;

namespace Poly.Compilation;

/// <summary>One text file to write: the artifact type that owns it, its plain file name, and its text.</summary>
public sealed record OutputFile(string ArtifactType, string Name, string Text);

/// <summary>Why a compiled document cannot be written to its directory. Nothing was touched.</summary>
public sealed record ProjectOutputRefusal(string Message);

/// <summary>
/// Workspace-only projection applied to one domain project: shared runtime and Contracts
/// references, the contract-owned type names replaced by <c>GlobalUsings.cs</c> aliases,
/// and the runtime source emitted once at the workspace level instead of per domain.
/// </summary>
public sealed record WorkspaceDomainProjection(
    IReadOnlyList<string> ProjectReferences,
    IReadOnlySet<string> ContractOwnedTypeNames,
    IReadOnlyDictionary<string, string> ContractAliases);

/// <summary>A write planned in full, or the reason there is none.</summary>
public union ProjectOutputPlan(ProjectOutput, ProjectOutputRefusal);

/// <summary>
/// One compiled document's directory on disk, <c>&lt;out&gt;/&lt;Domain&gt;/</c>: its files, the project that
/// compiles them when any is C#, and the manifest that says which files the build owns. Planning reads the
/// disk and changes nothing; <see cref="Write"/> removes what an earlier build wrote and this one does not,
/// then writes.
/// <para>
/// Ownership is per artifact type. A build replaces the files of the types it writes and leaves the others,
/// so a documents-only build after a full one keeps the C#. A file the manifest does not list is never
/// removed. Another domain name is another directory, so a renamed domain leaves the old one as it was.
/// </para>
/// </summary>
public sealed class ProjectOutput {
    /// <summary>The manifest's file name. Not <c>.json</c>: the web SDK would publish that with the app.</summary>
    public const string ManifestFileName = "poly-build.manifest";

    private const int ManifestVersion = 1;

    private static readonly JsonSerializerOptions _manifestJson = new() {
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly IReadOnlyList<(string Path, string Text)> _writes;
    private readonly bool _removeEmptyDirectory;
    private readonly bool _asLibrary;

    private ProjectOutput(
        string directory, string? projectFile, DomainSession session,
        IReadOnlyList<(string, string)> writes, IReadOnlyList<string> removed,
        bool removeEmptyDirectory = false, bool asLibrary = false, Poly.DomainModeling.Ontology.Domain? domain = null) {
        Directory = directory;
        ProjectFile = projectFile;
        Session = session;
        Domain = domain;
        _writes = writes;
        RemovedFiles = removed;
        _removeEmptyDirectory = removeEmptyDirectory;
        _asLibrary = asLibrary;
    }

    /// <summary>The document's own directory under the output directory.</summary>
    public string Directory { get; }

    /// <summary>The path of the project file, or null when the build writes no C#.</summary>
    public string? ProjectFile { get; }

    /// <summary>The session whose libraries say what <see cref="ProjectFile"/> needs.</summary>
    public DomainSession Session { get; }

    /// <summary>The compiled domain, when one was compiled, for auth/identity package requirements.</summary>
    public Poly.DomainModeling.Ontology.Domain? Domain { get; }

    /// <summary>True when <see cref="ProjectFile"/> is a program to run, not only a library to build.</summary>
    public bool HasHost => ProjectFile is not null && !_asLibrary && CSharpHostDependencies.HasHost(Session);

    /// <summary>The shell command that runs the project, or builds it when it has no host. Null when there is no project.</summary>
    public string? Command {
        get {
            if (ProjectFile is not { } project)
                return null;
            var quoted = project.Contains(' ') ? $"\"{project}\"" : project;
            return HasHost ? $"dotnet run --project {quoted}" : $"dotnet build {quoted}";
        }
    }

    /// <summary>Every path <see cref="Write"/> writes, the project file and the manifest included.</summary>
    public IEnumerable<string> WrittenFiles => _writes.Select(write => write.Path);

    /// <summary>The paths an earlier build wrote that <see cref="Write"/> removes.</summary>
    public IReadOnlyList<string> RemovedFiles { get; }

    /// <summary>
    /// Plans the write of <paramref name="unit"/> under <paramref name="outDirectory"/>: every file the
    /// compile emitted, or only <paramref name="files"/> when a caller picked artifacts.
    /// </summary>
    public static ProjectOutputPlan Plan(
        CompileResult unit, string outDirectory, IReadOnlyList<OutputFile>? files = null,
        IReadOnlyList<string>? projectReferences = null,
        WorkspaceDomainProjection? workspace = null) {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentException.ThrowIfNullOrWhiteSpace(outDirectory);
        if (!unit.Succeeded || unit.Session is not { } session)
            throw new ArgumentException("Only a successful compile can be written.", nameof(unit));

        var name = unit.DomainName ?? "PolyDomain";
        var directory = Path.Combine(outDirectory, name);
        var manifestPath = Path.Combine(directory, ManifestFileName);
        SortedDictionary<string, List<string>> owned;
        try {
            owned = ReadManifest(manifestPath);
        }
        catch (JsonException ex) {
            return new ProjectOutputRefusal(
                $"'{manifestPath}' is not a manifest poly build wrote ({ex.Message}), so the files it owns are unknown. "
                + "Delete it and build again; files left by earlier builds are then yours to remove.");
        }

        var outputs = (files ?? [.. unit.Files.Select(file => new OutputFile(ContributedFile.Type, file.FileName, file.Source))]).ToList();
        if (workspace is not null) {
            // The workspace's runtime library carries the status table; a web project keeps its own FailureProblem.
            var httpIndex = outputs.FindIndex(output => string.Equals(output.Name, "Poly.Runtime.Http.cs", StringComparison.Ordinal));
            if (httpIndex >= 0)
                outputs[httpIndex] = outputs[httpIndex] with {
                    Name = Poly.Extensions.Product.DomainFailureStatusSupport.ProblemFileName,
                    Text = Poly.Extensions.Product.DomainFailureStatusSupport.ProblemSource("Poly.Runtime"),
                };
            if (workspace.ContractAliases.Count > 0 && unit.Domain is { } aliasDomain) {
                var domainNamespace = CSharpEmit.CSharpNamespace(aliasDomain);
                for (var index = 0; index < outputs.Count; index++) {
                    if (!outputs[index].Name.EndsWith(".cs", StringComparison.Ordinal))
                        continue;
                    var rewritten = RewriteContractAliases(outputs[index].Text, domainNamespace, workspace.ContractAliases);
                    if (!string.Equals(rewritten, outputs[index].Text, StringComparison.Ordinal))
                        outputs[index] = outputs[index] with { Text = rewritten };
                }
            }
            if (workspace.ContractOwnedTypeNames.Count > 0) {
                var typesIndex = outputs.FindIndex(output =>
                    string.Equals(output.Name, "Poly.Types.cs", StringComparison.Ordinal));
                if (typesIndex >= 0 && unit.Domain is { } domain
                    && unit.Analysis is { } analysis
                    && unit.Catalog is { } catalog) {
                    var scaffoldingText = session.PrintScaffoldingWithout(
                        domain, analysis, catalog, workspace.ContractOwnedTypeNames, unit.AsyncSubscriptionHookInterfaces);
                    if (string.Equals(scaffoldingText.Trim(), "#nullable enable", StringComparison.Ordinal))
                        outputs.RemoveAt(typesIndex);
                    else
                        outputs[typesIndex] = outputs[typesIndex] with { Text = scaffoldingText };
                }
                if (workspace.ContractAliases.Count > 0) {
                    var usedAliases = UsedContractAliases(workspace.ContractAliases, outputs);
                    if (usedAliases.Count > 0) {
                        outputs.Add(new OutputFile(
                            ContributedFile.Type, "GlobalUsings.cs",
                            WorkspaceCSharpGenerator.ContractAliasSource(usedAliases)));
                    }
                }
            }
            projectReferences = workspace.ProjectReferences;
        }
        if (outputs.Find(output => !IsPlainFileName(output.Name)) is { } misplaced)
            throw new ArgumentException($"'{misplaced.Name}' is not a plain file name.", nameof(files));
        if (outputs.Count == 0 && workspace is not null) {
            // A public-enum-only domain (Kernel) emits no project of its own; remove any files an
            // earlier build owned there instead of leaving a stale empty project behind (#1600).
            var stale = owned.Values.SelectMany(names => names).Distinct(StringComparer.Ordinal)
                .Select(name => Path.Combine(directory, name))
                .Where(path => new FileInfo(path) is { Exists: true, LinkTarget: null })
                .ToList();
            if (new FileInfo(manifestPath) is { Exists: true, LinkTarget: null })
                stale.Add(manifestPath);
            return new ProjectOutput(directory, null, session, [], stale, removeEmptyDirectory: true);
        }
        // A non-persistent composition domain (no generated DbContext) stays a library even
        // when it opts into `uses http`; the workspace Host is the runnable composition host.
        var compositionLibrary = unit.Domain is { } compositionDomain
            && !unit.Files.Any(file => string.Equals(
                file.FileName, $"{compositionDomain.Name}DbContext.cs", StringComparison.Ordinal));
        string? projectFile = null;
        if (outputs.Any(output => output.Name.EndsWith(".cs", StringComparison.Ordinal))) {
            var project = new OutputFile(ContributedFile.Type, $"{name}.csproj",
                CSharpHostDependencies.ProjectFile(session, projectReferences, asLibrary: compositionLibrary, domain: unit.Domain));
            outputs.Add(project);
            projectFile = Path.Combine(directory, project.Name);
        }

        var before = owned.Values.SelectMany(names => names).ToHashSet(StringComparer.Ordinal);
        var written = outputs.Select(output => output.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var names in owned.Values)
            names.RemoveAll(written.Contains);
        foreach (var group in outputs.GroupBy(output => output.ArtifactType, StringComparer.Ordinal))
            owned[group.Key] = [.. group.Select(output => output.Name).Order(StringComparer.Ordinal)];
        var kept = owned.Values.SelectMany(names => names).ToHashSet(StringComparer.Ordinal);

        // A build writes regular files, so a link under an owned name is somebody else's.
        var removed = before.Except(kept, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(stale => Path.Combine(directory, stale))
            .Where(path => new FileInfo(path) is { Exists: true, LinkTarget: null })
            .ToList();
        var writes = outputs.Select(output => (Path.Combine(directory, output.Name), output.Text)).ToList();
        writes.Add((manifestPath, JsonSerializer.Serialize(new { version = ManifestVersion, files = owned }, _manifestJson) + "\n"));
        if (writes.FirstOrDefault(write => new FileInfo(write.Item1).LinkTarget is not null).Item1 is { } link)
            return new ProjectOutputRefusal($"'{link}' is a link, and writing through it would change a file outside the build. Remove it and build again.");
        return new ProjectOutput(directory, projectFile, session, writes, removed, asLibrary: compositionLibrary, domain: unit.Domain);
    }

    /// <summary>The contract aliases whose simple name is actually referenced by a generated source file.
    /// An unused alias would be an IDE0005 warning in the workspace build (#1600).</summary>
    private static IReadOnlyDictionary<string, string> UsedContractAliases(
        IReadOnlyDictionary<string, string> aliases, IReadOnlyList<OutputFile> outputs) {
        var used = new Dictionary<string, string>(StringComparer.Ordinal);
        var sources = outputs
            .Where(output => output.Name.EndsWith(".cs", StringComparison.Ordinal)
                && !string.Equals(output.Name, "GlobalUsings.cs", StringComparison.Ordinal))
            .Select(output => output.Text)
            .ToList();
        foreach (var (name, target) in aliases) {
            if (sources.Any(source => ReferencesIdentifier(source, name)))
                used[name] = target;
        }
        return used;
    }

    private static bool ReferencesIdentifier(string source, string identifier) {
        var index = 0;
        while (index < source.Length) {
            var c = source[index];
            if (c == '/' && index + 1 < source.Length && source[index + 1] == '/') {
                var end = source.IndexOf('\n', index);
                index = end < 0 ? source.Length : end;
                continue;
            }
            if (c == '/' && index + 1 < source.Length && source[index + 1] == '*') {
                var end = source.IndexOf("*/", index + 2, StringComparison.Ordinal);
                index = end < 0 ? source.Length : end + 2;
                continue;
            }
            if (c == '"' || c == '\'') {
                var verbatim = c == '"' && index > 0 && source[index - 1] == '@';
                index++;
                while (index < source.Length) {
                    var current = source[index++];
                    if (verbatim && current == '"') {
                        if (index < source.Length && source[index] == '"') {
                            index++;
                            continue;
                        }
                        break;
                    }
                    if (!verbatim && current == '\\' && index < source.Length) {
                        index++;
                        continue;
                    }
                    if (!verbatim && current == c)
                        break;
                }
                continue;
            }
            if (char.IsLetter(c) || c == '_') {
                var start = index;
                index++;
                while (index < source.Length && (char.IsLetterOrDigit(source[index]) || source[index] == '_'))
                    index++;
                if (index - start == identifier.Length
                    && string.CompareOrdinal(source, start, identifier, 0, identifier.Length) == 0
                    && IsTypeReferenceOccurrence(source, start, index))
                    return true;
                continue;
            }
            index++;
        }
        return false;
    }

    /// <summary>True when the token at [start, end) is used as a type, not as a member/property name or
    /// after a dot. Generated property names (for example an <c>ActorKind</c> property) can collide with a
    /// contract alias; ignoring those keeps an unused alias out of <c>GlobalUsings.cs</c> (IDE0005).</summary>
    private static bool IsTypeReferenceOccurrence(string source, int start, int end) {
        var before = start - 1;
        while (before >= 0 && char.IsWhiteSpace(source[before]))
            before--;
        if (before >= 0 && source[before] == '.')
            return false;
        string? previousWord = null;
        if (before >= 0 && (char.IsLetterOrDigit(source[before]) || source[before] == '_')) {
            var wordStart = before;
            while (wordStart >= 0 && (char.IsLetterOrDigit(source[wordStart]) || source[wordStart] == '_'))
                wordStart--;
            previousWord = source[(wordStart + 1)..(before + 1)];
            if (previousWord is not ("public" or "private" or "internal" or "protected" or "static"
                or "readonly" or "const" or "required" or "new" or "return" or "await" or "in"
                or "out" or "ref" or "params" or "this" or "base" or "if" or "else" or "while"
                or "foreach" or "for" or "do" or "using" or "namespace" or "class" or "record"
                or "struct" or "interface" or "enum" or "is" or "as" or "not" or "and" or "or"
                or "switch" or "case" or "when" or "throw" or "var" or "default" or "typeof"
                or "sizeof" or "nameof" or "checked" or "unchecked" or "lock" or "fixed"
                or "stackalloc" or "goto" or "yield" or "select" or "from" or "where" or "let"
                or "join" or "on" or "equals" or "by" or "ascending" or "descending" or "group"
                or "into" or "with" or "init" or "get" or "set" or "add" or "remove" or "alias"
                or "global" or "managed" or "unmanaged" or "file" or "scoped"
                or "operator" or "implicit" or "explicit" or "sealed" or "abstract" or "virtual"
                or "override" or "async" or "partial" or "extern" or "unsafe" or "volatile"
                or "bool" or "byte" or "sbyte" or "char" or "decimal" or "double" or "float"
                or "int" or "uint" or "long" or "ulong" or "short" or "ushort" or "object"
                or "string" or "void"))
                return false;
        }
        var after = end;
        while (after < source.Length && char.IsWhiteSpace(source[after]))
            after++;
        if (after < source.Length && source[after] is '{' or '=' or ';' or '(') {
            if (previousWord == "new" && source[after] is '(' or '{')
                return true;
            return false;
        }
        return true;
    }

    /// <summary>
    /// Rewrites a shadow-qualified contract-owned type (<c>Domain.Namespace.Type</c>, or its
    /// <c>global::</c> form) to the workspace alias target that declares it (<c>global::Poly.Generated.…</c>),
    /// leaving string literals, character literals and comments untouched.
    /// </summary>
    private static string RewriteContractAliases(
        string source, string domainNamespace, IReadOnlyDictionary<string, string> aliases) {
        var qualified = aliases
            .Select(pair => (
                Key: domainNamespace + "." + pair.Key,
                // The project's GlobalUsings.cs declares each alias; a reference prints the alias,
                // never the qualified Poly.Generated target (#1582/#1591).
                Value: pair.Key))
            .OrderByDescending(pair => pair.Key.Length)
            .ToArray();
        var sb = new StringBuilder(source.Length);
        var index = 0;
        while (index < source.Length) {
            var c = source[index];
            if (c == '/' && index + 1 < source.Length && source[index + 1] == '/') {
                var end = source.IndexOf('\n', index);
                end = end < 0 ? source.Length : end;
                sb.Append(source, index, end - index);
                index = end;
                continue;
            }
            if (c == '/' && index + 1 < source.Length && source[index + 1] == '*') {
                var end = source.IndexOf("*/", index + 2, StringComparison.Ordinal);
                end = end < 0 ? source.Length : end + 2;
                sb.Append(source, index, end - index);
                index = end;
                continue;
            }
            if (c == '"' || c == '\'') {
                var verbatim = c == '"' && index > 0 && source[index - 1] == '@';
                sb.Append(c);
                index++;
                while (index < source.Length) {
                    var current = source[index++];
                    sb.Append(current);
                    if (verbatim && current == '"') {
                        if (index < source.Length && source[index] == '"') {
                            sb.Append(source[index++]);
                            continue;
                        }
                        break;
                    }
                    if (!verbatim && current == '\\' && index < source.Length) {
                        sb.Append(source[index++]);
                        continue;
                    }
                    if (!verbatim && current == c)
                        break;
                }
                continue;
            }
            var isIdentifierStart = char.IsLetter(c) || c == '_';
            var previous = index > 0 ? source[index - 1] : '\0';
            if (isIdentifierStart && !(char.IsLetterOrDigit(previous) || previous == '_' || previous == '.')) {
                var matched = false;
                foreach (var (key, target) in qualified) {
                    var globalKey = "global::" + key;
                    if (StartsWithAt(source, index, globalKey) && IsBoundary(source, index + globalKey.Length)) {
                        sb.Append(target);
                        index += globalKey.Length;
                        matched = true;
                        break;
                    }
                    if (StartsWithAt(source, index, key) && IsBoundary(source, index + key.Length)) {
                        sb.Append(target);
                        index += key.Length;
                        matched = true;
                        break;
                    }
                }
                if (matched)
                    continue;
            }
            sb.Append(c);
            index++;
        }
        return sb.ToString();
    }

    private static bool StartsWithAt(string text, int index, string value) =>
        index + value.Length <= text.Length
        && string.CompareOrdinal(text, index, value, 0, value.Length) == 0;

    private static bool IsBoundary(string text, int index) =>
        index >= text.Length || !(char.IsLetterOrDigit(text[index]) || text[index] == '_');

    /// <summary>
    /// Removes <see cref="RemovedFiles"/>, then writes every file. In that order, because on a
    /// case-insensitive file system <c>line.cs</c> and the <c>Line.cs</c> that replaces it are one file.
    /// </summary>
    public void Write() {
        if (_writes.Count > 0 || !_removeEmptyDirectory)
            System.IO.Directory.CreateDirectory(Directory);
        foreach (var path in RemovedFiles)
            File.Delete(path);
        foreach (var (path, text) in _writes)
            File.WriteAllText(path, text);
        if (_removeEmptyDirectory && System.IO.Directory.Exists(Directory)
            && !System.IO.Directory.EnumerateFileSystemEntries(Directory).Any()) {
            try { System.IO.Directory.Delete(Directory); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The files each artifact type owns, empty when there is no manifest. Anything a build could not have
    /// written, a name that is not a plain file name included, throws <see cref="JsonException"/>: a
    /// manifest decides what is deleted, so it is trusted whole or not at all.
    /// </summary>
    private static SortedDictionary<string, List<string>> ReadManifest(string path) {
        var owned = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        if (!File.Exists(path))
            return owned;
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("version", out var version)
            || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != ManifestVersion)
            throw new JsonException($"it has no version {ManifestVersion}");
        if (!root.TryGetProperty("files", out var types) || types.ValueKind != JsonValueKind.Object)
            throw new JsonException("it has no 'files' object");
        foreach (var type in types.EnumerateObject()) {
            if (type.Value.ValueKind != JsonValueKind.Array)
                throw new JsonException($"'{type.Name}' is not a list");
            var names = new List<string>();
            foreach (var entry in type.Value.EnumerateArray()) {
                if (entry.ValueKind != JsonValueKind.String || !IsPlainFileName(entry.GetString()!))
                    throw new JsonException($"'{entry}' is not a file name");
                names.Add(entry.GetString()!);
            }
            owned[type.Name] = names;
        }
        return owned;
    }

    /// <summary>No separator or drive on any platform, so the name cannot leave the directory.</summary>
    private static bool IsPlainFileName(string name) =>
        name is not ("" or "." or "..") && name.IndexOfAny(['/', '\\', ':', '\0']) < 0;
}
