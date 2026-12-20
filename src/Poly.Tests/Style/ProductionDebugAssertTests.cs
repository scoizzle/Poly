using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Poly.Tests.Style;

/// <summary>
/// Production code must throw on broken internal state in every build, never rely on
/// <c>Debug.Assert</c>, which vanishes in Release. The test excludes test and benchmark
/// projects and parses the remaining sources with Roslyn so comments and strings do not count.
/// </summary>
public class ProductionDebugAssertTests {
    private static readonly string[] ExcludedRoots = [
        "src/Poly.Tests",
        "src/Poly.IntegrationTests",
        "src/Poly.Benchmarks"
    ];

    [Test]
    public async Task ProductionSources_UseNoDebugAssert() {
        var repo = GetRepoRoot();
        var offenders = new List<string>();

        foreach (var file in Directory.EnumerateFiles(Path.Combine(repo, "src"), "*.cs", SearchOption.AllDirectories)) {
            var relative = Path.GetRelativePath(repo, file).Replace('\\', '/');
            if (ExcludedRoots.Any(root => relative.StartsWith(root + "/", StringComparison.Ordinal)))
                continue;
            if (relative.Contains("/obj/", StringComparison.Ordinal)
                || relative.Contains("/bin/", StringComparison.Ordinal)
                || relative.EndsWith(".g.cs", StringComparison.Ordinal))
                continue;

            var text = await File.ReadAllTextAsync(file);
            if (!text.Contains("Assert", StringComparison.Ordinal))
                continue;

            var root = CSharpSyntaxTree.ParseText(text, path: relative).GetRoot();
            var staticDebugUsing = root is CompilationUnitSyntax unit
                && unit.Usings.Any(static usingDirective =>
                    !usingDirective.StaticKeyword.IsKind(SyntaxKind.None)
                    && (usingDirective.Name?.ToString() is "System.Diagnostics.Debug" or "global::System.Diagnostics.Debug"));

            foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>()) {
                if (!IsDebugAssert(invocation, staticDebugUsing))
                    continue;

                var line = invocation.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                offenders.Add($"{relative}:{line}: {invocation}");
            }
        }

        await Assert.That(offenders).IsEmpty()
            .Because("production code throws on broken internal state in every build; Debug.Assert vanishes in Release");
    }

    private static bool IsDebugAssert(InvocationExpressionSyntax invocation, bool staticDebugUsing) =>
        invocation.Expression switch {
            MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Assert" } member => IsDebugQualifier(member.Expression),
            IdentifierNameSyntax { Identifier.ValueText: "Assert" } => staticDebugUsing,
            _ => false
        };

    private static bool IsDebugQualifier(ExpressionSyntax expression) =>
        expression switch {
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText == "Debug",
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText == "Debug",
            AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText == "Debug",
            _ => false
        };

    private static string GetRepoRoot() {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Poly.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Poly.slnx not found above the test assembly.");
    }
}
