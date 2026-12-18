namespace Poly.Compilation;

/// <summary>
/// What printed C# needs from the project that compiles it (#490): a Poly.Runtime reference for
/// the result family and the storage port, EF Core when a generated DbContext is included, and the
/// target framework Poly.Runtime ships for.
/// </summary>
public static class CSharpHostDependencies {
    /// <summary>
    /// The references a successful C# export needs, naming the DbContext file when one is among
    /// <paramref name="fileNames"/>. Names may be bare file names or paths.
    /// </summary>
    public static string Requirement(IEnumerable<string> fileNames) {
        var dbContext = fileNames
            .Select(Path.GetFileName)
            .FirstOrDefault(name => name is not null && name.EndsWith("DbContext.cs", StringComparison.Ordinal));
        var references = dbContext is null
            ? "Poly.Runtime"
            : $"Poly.Runtime (and Microsoft.EntityFrameworkCore for {dbContext})";
        return $"{references}, on a {RuntimeTargetFramework} project";
    }

    /// <summary>The target framework Poly.Runtime ships for; a project on an older one cannot reference it (NU1201).
    /// <c>PolyRuntimePackageTests</c> keeps it equal to <c>Poly.Runtime.csproj</c>.</summary>
    public const string RuntimeTargetFramework = "net11.0";
}