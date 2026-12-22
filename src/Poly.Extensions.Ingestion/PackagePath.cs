namespace Poly.Extensions.Ingestion;

/// <summary>
/// The one spelling of a document's path inside its package: relative to the package root, with <c>/</c> separators and
/// no <c>.</c> or inner <c>..</c> segment, so a fact reads the same from any checkout and any operating system. A
/// document linked from outside the root keeps its leading <c>..</c>.
/// </summary>
internal static class PackagePath {
    public static string Normalize(string path) {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var unified = path.Replace('\\', '/');
        // Checked by shape, not by Path.IsPathRooted: a Windows path must be refused on Linux too.
        if (unified[0] == '/' || StartsWithDrive(unified))
            throw new ArgumentException($"'{path}' is not relative to the package root.", nameof(path));
        var segments = new List<string>();
        foreach (var segment in unified.Split('/', StringSplitOptions.RemoveEmptyEntries)) {
            if (segment == ".")
                continue;
            if (segment == ".." && segments.Count > 0 && segments[^1] != "..")
                segments.RemoveAt(segments.Count - 1);
            else
                segments.Add(segment);
        }
        if (segments.Count == 0 || segments[^1] == "..")
            throw new ArgumentException($"'{path}' does not name a document.", nameof(path));
        // Folding can bring a drive to the front (./C:/a.cs).
        if (StartsWithDrive(segments[0]))
            throw new ArgumentException($"'{path}' is not relative to the package root.", nameof(path));
        return string.Join('/', segments);
    }

    private static bool StartsWithDrive(string path) =>
        path.Length > 1 && path[1] == ':' && char.IsAsciiLetter(path[0]);
}
