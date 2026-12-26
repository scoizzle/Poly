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

    private ProjectOutput(
        string directory, string? projectFile, DomainSession session,
        IReadOnlyList<(string, string)> writes, IReadOnlyList<string> removed) {
        Directory = directory;
        ProjectFile = projectFile;
        Session = session;
        _writes = writes;
        RemovedFiles = removed;
    }

    /// <summary>The document's own directory under the output directory.</summary>
    public string Directory { get; }

    /// <summary>The path of the project file, or null when the build writes no C#.</summary>
    public string? ProjectFile { get; }

    /// <summary>The session whose libraries say what <see cref="ProjectFile"/> needs.</summary>
    public DomainSession Session { get; }

    /// <summary>True when <see cref="ProjectFile"/> is a program to run, not only a library to build.</summary>
    public bool HasHost => ProjectFile is not null && CSharpHostDependencies.HasHost(Session);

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
            outputs.RemoveAll(output => string.Equals(output.Name, "Poly.Runtime.cs", StringComparison.Ordinal));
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
                    && unit.Analysis is { } analysis && unit.Session is { } domainSession
                    && unit.Catalog is { } catalog) {
                    var scaffoldingText = domainSession.PrintScaffoldingWithout(
                        domain, analysis, catalog, workspace.ContractOwnedTypeNames);
                    if (string.Equals(scaffoldingText.Trim(), "#nullable enable", StringComparison.Ordinal))
                        outputs.RemoveAt(typesIndex);
                    else
                        outputs[typesIndex] = outputs[typesIndex] with { Text = scaffoldingText };
                }
                if (workspace.ContractAliases.Count > 0) {
                    outputs.Add(new OutputFile(
                        ContributedFile.Type, "GlobalUsings.cs",
                        WorkspaceCSharpGenerator.ContractAliasSource(workspace.ContractAliases)));
                }
            }
            projectReferences = workspace.ProjectReferences;
        }
        if (outputs.Find(output => !IsPlainFileName(output.Name)) is { } misplaced)
            throw new ArgumentException($"'{misplaced.Name}' is not a plain file name.", nameof(files));
        string? projectFile = null;
        if (outputs.Any(output => output.Name.EndsWith(".cs", StringComparison.Ordinal))) {
            var project = new OutputFile(ContributedFile.Type, $"{name}.csproj",
                CSharpHostDependencies.ProjectFile(session, projectReferences));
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
        return new ProjectOutput(directory, projectFile, session, writes, removed);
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
                // The alias target is valid without global:: in a domain file: generated members
                // never name the reserved Poly root (#1582).
                Value: pair.Value.StartsWith("global::", StringComparison.Ordinal)
                    ? pair.Value["global::".Length..]
                    : pair.Value))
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
        System.IO.Directory.CreateDirectory(Directory);
        foreach (var path in RemovedFiles)
            File.Delete(path);
        foreach (var (path, text) in _writes)
            File.WriteAllText(path, text);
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
