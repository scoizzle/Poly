using System.Text;

using Poly.DomainModeling.Compile;

namespace Poly.Compilation;

/// <summary>
/// The project that compiles printed C# (#490, #1237, #1328): the target framework the generated code
/// targets, the SDK, and the packages. The session's libraries declare the last two
/// (<see cref="HostProjectRequirement"/>, <see cref="PackageRequirement"/>); no file name or library id is
/// interpreted. The support source is part of the emitted files, so no runtime package or project
/// reference is needed.
/// </summary>
public static class CSharpHostDependencies {
    /// <summary>The target framework the generated code targets.</summary>
    public const string TargetFramework = "net11.0";

    /// <summary>True when the session's libraries emit a program, not only a class library.</summary>
    public static bool HasHost(DomainSession session) => Host(session) is not null;

    /// <summary>What a project needs to compile the C# <paramref name="session"/> emits, as a noun phrase.</summary>
    public static string Requirement(DomainSession session) => Requirement(session, HasHost(session));

    /// <summary>
    /// What a project needs to compile the C# <paramref name="session"/> emits, as a noun phrase, for a
    /// caller that knows whether the planned output is a host (<paramref name="asHost"/>) or a library.
    /// </summary>
    public static string Requirement(DomainSession session, bool asHost) {
        ArgumentNullException.ThrowIfNull(session);
        var packages = Packages(session, asHost);
        return $"a {TargetFramework} {(asHost ? "web project" : "project")}"
            + (packages.Count == 0 ? "" : $" (+ {string.Join(" and ", packages.Select(package => package.Id))})");
    }

    /// <summary>
    /// The project file for the C# <paramref name="session"/> emits. It states every setting the generated
    /// code depends on, so it builds the same wherever the output directory sits: package versions are its
    /// own, and a version-less reference a parent <c>Directory.Build.props</c> leaves to central package
    /// management is dropped, because that management is off here.
    /// </summary>
    internal static string ProjectFile(
        DomainSession session,
        IReadOnlyList<string>? projectReferences = null,
        bool asLibrary = false) {
        var host = asLibrary ? null : Host(session);
        var hasHost = host is not null;
        var text = new StringBuilder()
            .Append("<!-- Written by poly build and replaced on every build. Put your own code in a separate project that references this one. -->\n")
            .Append($"<Project Sdk=\"{host?.Sdk ?? "Microsoft.NET.Sdk"}\">\n\n")
            .Append("  <PropertyGroup>\n")
            .Append($"    <TargetFramework>{TargetFramework}</TargetFramework>\n")
            .Append("    <Nullable>enable</Nullable>\n")
            .Append("    <ImplicitUsings>disable</ImplicitUsings>\n")
            .Append("    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>\n")
            .Append("  </PropertyGroup>\n\n")
            .Append("  <ItemGroup>\n")
            .Append("    <PackageReference Remove=\"@(PackageReference->WithMetadataValue('Version', ''))\" />\n");
        foreach (var package in Packages(session, hasHost))
            text.Append($"    <PackageReference Include=\"{package.Id}\" Version=\"{package.Version}\" />\n");
        text.Append("  </ItemGroup>\n");
        if (projectReferences is { Count: > 0 }) {
            text.Append("\n  <ItemGroup>\n");
            foreach (var reference in projectReferences)
                text.Append($"    <ProjectReference Include=\"{reference}\" />\n");
            text.Append("  </ItemGroup>\n");
        }
        return text
            .Append("\n</Project>\n")
            .ToString();
    }

    private static HostProjectRequirement? Host(DomainSession session) {
        ArgumentNullException.ThrowIfNull(session);
        return session.SessionExtensions.Of<HostProjectRequirement>().FirstOrDefault();
    }

    private static List<PackageRequirement> Packages(DomainSession session, bool hasHost) {
        return [.. session.SessionExtensions.Of<PackageRequirement>()
            .Where(package => hasHost || !package.HostOnly)
            .Distinct()
            .OrderBy(package => package.Id, StringComparer.Ordinal)];
    }
}
