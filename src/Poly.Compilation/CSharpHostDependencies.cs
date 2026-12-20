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
    /// The references a successful C# export needs, naming the DbContext file or the HTTP host
    /// package. <paramref name="extensionIds"/> are the domain's loaded extension ids: the first
    /// <c>sqlite</c> or <c>sqlserver</c> vendor selects that provider package, which already
    /// brings EF Core and Relational; with no vendor the generic in-memory fallback names both
    /// InMemory and Relational because InMemory does not bring Relational. A DbContext without a
    /// host needs Relational for its generated model APIs. Names may be bare file names or paths.
    /// </summary>
    public static string Requirement(IEnumerable<string> fileNames, IEnumerable<string> extensionIds) {
        var names = fileNames.ToList();
        if (HostFileName(names) is not null)
            return $"a {TargetFramework} web project (+ {ProviderPackages(extensionIds)} for Program.cs)";
        var dbContext = DbContextFileName(names);
        return dbContext is null
            ? $"a {TargetFramework} project"
            : $"a {TargetFramework} project (+ Microsoft.EntityFrameworkCore.Relational for {dbContext})";
    }

    private static string? HostFileName(IEnumerable<string> fileNames) =>
        fileNames
            .Select(Path.GetFileName)
            .FirstOrDefault(name => name is not null && string.Equals(name, "Program.cs", StringComparison.Ordinal));

    private static string ProviderPackages(IEnumerable<string> extensionIds) {
        foreach (var id in extensionIds) {
            if (string.Equals(id, "sqlite", StringComparison.Ordinal))
                return "Microsoft.EntityFrameworkCore.Sqlite";
            if (string.Equals(id, "sqlserver", StringComparison.Ordinal))
                return "Microsoft.EntityFrameworkCore.SqlServer";
        }
        return "Microsoft.EntityFrameworkCore.InMemory and Microsoft.EntityFrameworkCore.Relational";
    }
}
