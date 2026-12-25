namespace Poly.Hosting.Conversions;

/// <summary>A path that may not be read: it leads out of the code root, or reading it would run code.</summary>
internal sealed class PathRefusedException(string message) : PackageInputException(message);

/// <summary>
/// The one directory a remote caller may read, and the only place that decides whether a path is in it. Every symbolic link
/// on the way is followed first, so a path is judged by the file it opens and never by how it is written.
/// </summary>
internal sealed class CodeRoot {
    private const int MaxLinks = 40;

    internal CodeRoot(
        string directory,
        bool allowProjectEvaluation = false,
        Func<string, string?, string?, CancellationToken, Task<ProjectEvaluation>>? evaluateProject = null) {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        FullPath = Follow(Path.GetFullPath(directory));
        if (!Directory.Exists(FullPath))
            throw new PackageInputException($"no such directory: {directory}");
        AllowProjectEvaluation = allowProjectEvaluation;
        EvaluateProject = evaluateProject ?? ProjectEvaluation.RunAsync;
    }

    internal string FullPath { get; }

    /// <summary>Whether a <c>.csproj</c> inside the root may be evaluated with MSBuild. Off by default.</summary>
    internal bool AllowProjectEvaluation { get; }

    /// <summary>How a permitted project inside the root is evaluated.</summary>
    internal Func<string, string?, string?, CancellationToken, Task<ProjectEvaluation>> EvaluateProject { get; }

    /// <summary>What <paramref name="path"/>, relative to the root unless it is absolute, really names.</summary>
    /// <exception cref="PathRefusedException">It is not in the root.</exception>
    internal string Resolve(string path) {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0'))
            throw new PackageInputException("a path is empty or holds a NUL character.");
        // One answer for every path that is not shown to be inside: which it was would tell what is outside.
        return TryFollow(Path.Combine(FullPath, path)) is { } real && Contains(real) ? real
            : throw new PathRefusedException($"outside the code root, or a link that cannot be followed: {path}");
    }

    /// <summary>Whether <paramref name="real"/>, a path without links, is the root or below it.</summary>
    internal bool Contains(string real) {
        var relative = Path.GetRelativePath(FullPath, real);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string? TryFollow(string path) {
        try {
            return Follow(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return null;
        }
    }

    /// <summary>Walks <paramref name="path"/> as the operating system does: a <c>..</c> after a link leaves the link's target.</summary>
    private static string Follow(string path) {
        var current = Path.GetPathRoot(path)!;
        var segments = new Stack<string>();
        Push(path[current.Length..]);
        var links = 0;
        while (segments.TryPop(out var segment)) {
            if (segment == ".")
                continue;
            if (segment == "..") {
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }
            var next = Path.Combine(current, segment);
            if (new FileInfo(next).LinkTarget is not { } target) {
                current = next;
                continue;
            }
            if (++links > MaxLinks)
                throw new IOException("too many levels of symbolic links.");
            if (Path.GetPathRoot(target) is { Length: > 0 } root) {
                current = Path.GetFullPath(root);
                target = target[root.Length..];
            }
            Push(target);
        }
        return current;

        void Push(string relative) {
            foreach (var segment in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).Reverse())
                segments.Push(segment);
        }
    }
}
