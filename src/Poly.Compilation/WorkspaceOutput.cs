using System.Text.Encodings.Web;
using System.Text.Json;

using Poly.DomainModeling.Compile;

namespace Poly.Compilation;

/// <summary>Refusal to plan workspace-level generated files (a directory collision).</summary>
public sealed record WorkspaceOutputRefusal(string Message);

/// <summary>Planned workspace-level C# output: contracts, host composition and the solution file.</summary>
public union WorkspaceOutputPlan(WorkspaceOutput, WorkspaceOutputRefusal);

/// <summary>
/// Owns the workspace-level generated files (<c>out/Contracts</c>, <c>out/Host</c>,
/// <c>out/PolyWorkspace.slnx</c>) with its own manifest, so stale files from an earlier build are
/// removed without touching per-domain outputs or hand-written files.
/// </summary>
public sealed class WorkspaceOutput {
    public const string ManifestFileName = "poly-workspace.manifest";

    private static readonly JsonSerializerOptions _json = new() {
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly IReadOnlyList<(string Path, string Text)> _writes;

    private WorkspaceOutput(string directory, IReadOnlyList<(string, string)> writes, IReadOnlyList<string> removed) {
        Directory = directory;
        _writes = writes;
        RemovedFiles = removed;
    }

    public string Directory { get; }
    public IReadOnlyList<string> RemovedFiles { get; }
    public IEnumerable<string> WrittenFiles => _writes.Select(write => write.Path);

    public static WorkspaceOutputPlan Plan(IReadOnlyList<CompileResult> workspaceUnits, string outDirectory) {
        ArgumentNullException.ThrowIfNull(workspaceUnits);
        ArgumentException.ThrowIfNullOrWhiteSpace(outDirectory);
        var directory = Path.GetFullPath(outDirectory);
        var generated = WorkspaceCSharpGenerator.Plan(workspaceUnits);
        var names = generated.Files.Select(file => file.RelativePath).ToList();
        var manifestPath = Path.Combine(directory, ManifestFileName);
        var prior = ReadManifest(manifestPath);
        var current = names.ToHashSet(StringComparer.Ordinal);
        var removed = prior.Where(name => !current.Contains(name))
            .Select(name => Path.Combine(directory, name))
            .Where(path => new FileInfo(path) is { Exists: true, LinkTarget: null })
            .ToList();
        var writes = generated.Files
            .Select(file => (Path.Combine(directory, file.RelativePath), file.Text))
            .ToList();
        writes.Add((manifestPath, JsonSerializer.Serialize(new { version = 1, files = names }, _json) + "\n"));
        if (writes.FirstOrDefault(write => new FileInfo(write.Item1).Directory is { } parent
            && parent.Exists
            && new FileInfo(write.Item1).LinkTarget is not null).Item1 is { } link) {
            return new WorkspaceOutputRefusal(
                $"'{link}' is a link, and writing through it would change a file outside the build. Remove it and build again.");
        }
        return new WorkspaceOutput(directory, writes, removed);
    }

    public void Write() {
        foreach (var path in RemovedFiles)
            File.Delete(path);
        foreach (var (path, text) in _writes) {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
    }

    private static List<string> ReadManifest(string path) {
        if (!File.Exists(path))
            return [];
        try {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("version", out var version)
                || version.GetInt32() != 1
                || !root.TryGetProperty("files", out var files)
                || files.ValueKind != JsonValueKind.Array)
                return [];
            return [.. files.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!)
                .Where(name => name.Length > 0 && !name.Contains("..", StringComparison.Ordinal)
                    && !Path.IsPathRooted(name))];
        }
        catch (JsonException) {
            return [];
        }
    }
}
