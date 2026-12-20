namespace Poly.Compilation;

/// <summary>
/// What printed C# needs from the project that compiles it (#490, #1237): the target framework
/// the generated support and entity code target, and the EF Core package a generated DbContext
/// or HTTP host needs. The support source is part of the emitted files, so no runtime package or
/// project reference is needed.
/// </summary>
public static class CSharpHostDependencies {
    /// <summary>The target framework the generated code targets.</summary>
    public const string TargetFramework = "net11.0";

    /// <summary>
    /// True when one of <paramref name="fileNames"/> is a generated DbContext or an HTTP host
    /// (<c>Program.cs</c>), both of which bring an EF Core dependency.
    /// </summary>
    public static bool RequiresEntityFrameworkCore(IEnumerable<string> fileNames) =>
        DbContextFileName(fileNames) is not null || HostFileName(fileNames) is not null;

    /// <summary>The generated DbContext file among <paramref name="fileNames"/>, or null.</summary>
    public static string? DbContextFileName(IEnumerable<string> fileNames) =>
        fileNames
            .Select(Path.GetFileName)
            .FirstOrDefault(name => name is not null && name.EndsWith("DbContext.cs", StringComparison.Ordinal));

    /// <summary>
    /// The references a successful C# export needs, naming the DbContext file when one is among
    /// <paramref name="fileNames"/>. Names may be bare file names or paths.
    /// </summary>
    public static string Requirement(IEnumerable<string> fileNames) =>
        Requirement(fileNames, hostProvider: null);

    /// <summary>
    /// The references a successful C# export needs, naming the DbContext file or the HTTP host
    /// package. <paramref name="hostProvider"/> is the domain's storage vendor: <c>sqlite</c>,
    /// <c>sqlserver</c>, or null/generic for the in-memory fallback. SQLite and SQL Server bring
    /// EF Core and Relational; the generic in-memory provider does not bring Relational, so a
    /// generic host names both packages. A DbContext without a host needs Relational for its
    /// generated model APIs.
    /// </summary>
    public static string Requirement(IEnumerable<string> fileNames, string? hostProvider) {
        var names = fileNames.ToList();
        if (HostFileName(names) is not null)
            return $"a {TargetFramework} web project (+ {ProviderPackages(hostProvider)} for Program.cs)";
        var dbContext = DbContextFileName(names);
        return dbContext is null
            ? $"a {TargetFramework} project"
            : $"a {TargetFramework} project (+ Microsoft.EntityFrameworkCore.Relational for {dbContext})";
    }

    private static string? HostFileName(IEnumerable<string> fileNames) =>
        fileNames
            .Select(Path.GetFileName)
            .FirstOrDefault(name => name is not null && string.Equals(name, "Program.cs", StringComparison.Ordinal));

    private static string ProviderPackages(string? hostProvider) =>
        hostProvider?.Trim().ToLowerInvariant() switch {
            "sqlite" => "Microsoft.EntityFrameworkCore.Sqlite",
            "sqlserver" => "Microsoft.EntityFrameworkCore.SqlServer",
            _ => "Microsoft.EntityFrameworkCore.InMemory and Microsoft.EntityFrameworkCore.Relational",
        };
}
