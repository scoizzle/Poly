namespace Poly.Compilation;

/// <summary>
/// What printed C# needs from the project that compiles it (#490): the target framework the
/// generated support and entity code target, and EF Core when a generated DbContext is included.
/// The support code (<c>Poly.Runtime</c>) is part of the emitted files, so no runtime package or
/// project reference is needed.
/// </summary>
public static class CSharpHostDependencies {
    /// <summary>The target framework the generated code targets.</summary>
    public const string TargetFramework = "net11.0";

    /// <summary>True when one of <paramref name="fileNames"/> is a generated DbContext file.</summary>
    public static bool RequiresEntityFrameworkCore(IEnumerable<string> fileNames) =>
        DbContextFileName(fileNames) is not null;

    /// <summary>The generated DbContext file among <paramref name="fileNames"/>, or null.</summary>
    public static string? DbContextFileName(IEnumerable<string> fileNames) =>
        fileNames
            .Select(Path.GetFileName)
            .FirstOrDefault(name => name is not null && name.EndsWith("DbContext.cs", StringComparison.Ordinal));

    /// <summary>
    /// The references a successful C# export needs, naming the DbContext file when one is among
    /// <paramref name="fileNames"/>. Names may be bare file names or paths.
    /// </summary>
    public static string Requirement(IEnumerable<string> fileNames) {
        var dbContext = DbContextFileName(fileNames);
        return dbContext is null
            ? $"a {TargetFramework} project"
            : $"a {TargetFramework} project (+ Microsoft.EntityFrameworkCore for {dbContext})";
    }
}
