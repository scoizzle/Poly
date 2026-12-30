using System.Text.Json;

using Poly.Compilation;
using Poly.Extensions.Storage;
using Poly.Mcp.Sessions;

namespace Poly.Mcp.Tools;

/// <summary>What a model-only C# export leaves out of the software its document describes.</summary>
/// <param name="Parts"><c>httpHost</c> and <c>dbContext</c>, those that apply.</param>
/// <param name="Files">The files a project export writes for them.</param>
internal sealed record CSharpOmission(IReadOnlyList<string> Parts, IReadOnlyList<string> Files) {
    public string Notice =>
        $" It leaves out {string.Join(" and ", Parts.Select(part => part == McpProjectExport.HttpHost ? "the HTTP host" : "the DbContext"))}"
        + $" ({string.Join(", ", Files)}); format \"project\" writes them with a project that builds.";
}

/// <summary>What a C# export of the workspace leaves out of the project its accepted document builds.</summary>
internal static class McpProjectExport {
    public const string HttpHost = "httpHost";
    public const string DbContext = "dbContext";

    /// <summary>
    /// The wired files that <paramref name="export"/>, a successful <c>csharp</c> export, does not carry. Null when
    /// it carries them all.
    /// </summary>
    public static CSharpOmission? OmittedFrom(McpSessionState state, DomainToolResponse export) {
        if (state.SourceBuild is not { Succeeded: true, Session: { } session } unit)
            return null;
        var exported = JsonSerializer.SerializeToNode(export.Data)!["files"]!.AsArray()
            .Select(file => file!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var files = unit.Files.Select(file => file.FileName).Where(name => !exported.Contains(name)).ToList();
        if (files.Count == 0)
            return null;
        List<string> parts = [];
        if (CSharpHostDependencies.HasHost(session))
            parts.Add(HttpHost);
        var hasPersistence = unit.Analysis is not null && unit.Domain is not null
            ? unit.Analysis.GetMetadata<PersistenceSurfaceMetadata>(unit.Domain) is not null
            : state.GateBuildHasPersistence;
        if (hasPersistence)
            parts.Add(DbContext);
        return new CSharpOmission(parts, files);
    }
}
