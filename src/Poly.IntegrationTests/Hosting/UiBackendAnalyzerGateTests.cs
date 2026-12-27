using System.Text.RegularExpressions;

using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// #1591: the ui-backend workspace under the #1582 analyzer gate and the idiom invariants the
/// issue names. The model files are the poly-platform ui-backend snapshot at 54f704c.
/// </summary>
[NotInParallel]
public class UiBackendAnalyzerGateTests {
    private const string AnalyzerConfig = """
        root = true
        [*.cs]
        generated_code = false
        dotnet_diagnostic.IDE0001.severity = warning
        dotnet_diagnostic.IDE0002.severity = warning
        dotnet_diagnostic.IDE0059.severity = warning
        dotnet_diagnostic.IDE0060.severity = warning
        dotnet_diagnostic.IDE0051.severity = warning
        dotnet_diagnostic.IDE0052.severity = warning
        dotnet_diagnostic.IDE0004.severity = warning
        dotnet_diagnostic.IDE0005.severity = warning
        dotnet_diagnostic.CA1508.severity = warning
        dotnet_diagnostic.CA2007.severity = warning
        dotnet_diagnostic.IDE0044.severity = warning
        dotnet_diagnostic.CA1822.severity = none
        dotnet_diagnostic.CS1591.severity = none
        dotnet_diagnostic.CS1573.severity = none
        [**/obj/**/*.cs]
        generated_code = true
        """;

    private static readonly string[] GateCodes =
        ["CA1508", "CA2007", "IDE0044", "IDE0051", "IDE0060", "IDE0004", "IDE0005", "IDE0059"];

    private static bool IsDomainFile(string relativePath) =>
        !relativePath.StartsWith("Contracts/", StringComparison.Ordinal)
        && !relativePath.StartsWith("Host/", StringComparison.Ordinal)
        && !relativePath.StartsWith("Poly.Runtime/", StringComparison.Ordinal)
        && !relativePath.Split('/').Any(segment => segment is "bin" or "obj");

    [Test]
    [Timeout(600_000)]
    public async Task UiBackend_GeneratedWorkspace_ClearsAnalyzerGate_AndKeepsIdioms(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var fixture = Path.Combine(
            HostingTestSupport.RepoRoot(), "src", "Poly.IntegrationTests", "Fixtures", "UiBackend");
        var directory = HostingTestSupport.TempDir();
        foreach (var file in Directory.EnumerateFiles(fixture, "*.poly.txt"))
            File.Copy(file, Path.Combine(directory, Path.GetFileNameWithoutExtension(file)));
        var output = Path.Combine(directory, "out");

        var build = await PolyProcess.BuildAsync(directory, output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);
        await File.WriteAllTextAsync(Path.Combine(output, ".editorconfig"), AnalyzerConfig);

        var analyzer = await PolyProcess.RunAsync(new ChildSpec("build", [
            Path.Combine(output, "PolyWorkspace.slnx"),
            "-warnaserror",
            "-nodeReuse:false",
            "-p:UseSharedCompilation=false",
            "-p:EnforceCodeStyleInBuild=true",
            "-p:AnalysisLevel=latest",
            "-p:GenerateDocumentationFile=true",
            "-p:NuGetAudit=false",
        ]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(6),
        });
        var log = analyzer.Stdout + analyzer.Stderr;
        await Assert.That(analyzer.ExitCode).IsEqualTo(0).Because(log);
        foreach (var code in GateCodes)
            await Assert.That(log).DoesNotContain(code).Because(log);

        var domainFiles = Directory.EnumerateFiles(output, "*.cs", SearchOption.AllDirectories)
            .Select(path => (Relative: Path.GetRelativePath(output, path).Replace('\\', '/'), Text: File.ReadAllText(path).Replace("\r\n", "\n")))
            .Where(file => IsDomainFile(file.Relative))
            .ToList();
        var codeFiles = domainFiles
            .Where(file => !file.Relative.EndsWith("/GlobalUsings.cs", StringComparison.Ordinal))
            .ToList();
        var text = string.Join("\n", codeFiles.Select(file => file.Text));

        // Generated aliases replace Poly.Generated qualification; short BCL names need no System. prefix.
        var aliasChecked = codeFiles
            .Where(file => !file.Relative.EndsWith("/OperationContractResults.cs", StringComparison.Ordinal))
            .Select(file => file.Text);
        await Assert.That(string.Join("\n", aliasChecked)).DoesNotContain("Poly.Generated.");
        await Assert.That(text).DoesNotContain("System.InvalidOperationException");
        await Assert.That(text).Contains("Enum.IsDefined<");
        await Assert.That(text).Contains(" ?? ");
        await Assert.That(text).DoesNotContain("? false :");
        await Assert.That(text).DoesNotContain("? true :");
        await Assert.That(text).DoesNotContain("(ActionScopeToken)ActionScope.Begin()");
        await Assert.That(text).DoesNotContain("new List<CreatedInstance>(frame.Created)");
        await Assert.That(text).DoesNotContain("EnsureUnique");
        await Assert.That(text).DoesNotContain("__attach");
        // #1664: snapshot types are readonly structs for small snapshots and default targets need no null suppression;
        // a wrapper is never an empty try/finally.
        await Assert.That(Regex.IsMatch(text, @"internal sealed class __\w+ActionState\b")).IsFalse();
        await Assert.That(Regex.Matches(text, @"internal readonly struct __\w+ActionState\b").Count).IsGreaterThan(0);
        await Assert.That(Regex.IsMatch(text, @"default\(__\w+ActionState\)!")).IsFalse();
        await Assert.That(Regex.IsMatch(text, @"if \(!__succeeded\)\s*\{\s*\}")).IsFalse();
        // #1665: a declared key with an explicit unique constraint emits exactly one synchronous probe.
        foreach (var (relative, entity) in new[] {
            ("Billing/Tenant.cs", "Tenant"),
            ("Billing/Plan.cs", "Plan"),
            ("Mcp/Tenant.cs", "Tenant"),
        }) {
            var source = codeFiles.Single(file => file.Relative == relative).Text;
            var create = MethodSlice(source, $"public static DomainResult<{entity}> Create(");
            await Assert.That(create).IsNotEmpty().Because(relative);
            await Assert.That(Regex.Matches(create, @"ExistsWithId\(").Count).IsEqualTo(1).Because(relative);
            await Assert.That(Regex.Matches(create, @"db\.Exists\(").Count).IsEqualTo(0).Because(relative);
        }
        // Single append-only create-in actions and post-first infallible assigns carry no capture wrapper.
        foreach (var (relative, signature) in new[] {
            ("Authoring/Document.cs", "public DomainResult<Proposal> Propose("),
            ("Billing/Tenant.cs", "public DomainResult<PlanChange> ChangePlan("),
            ("Mcp/AuditLog.cs", "public DomainResult<AuditEntry> Record("),
        }) {
            var source = codeFiles.Single(file => file.Relative == relative).Text;
            var method = MethodSlice(source, signature);
            await Assert.That(method).IsNotEmpty().Because(relative);
            await Assert.That(method).DoesNotContain("__succeeded").Because(relative);
            await Assert.That(method).DoesNotContain("CaptureActionState").Because(relative);
        }

        // No null-check-then-`!` and no public bool wrapper for an infallible policy.
        await Assert.That(Regex.IsMatch(text, @"\bthis\.[A-Za-z_][A-Za-z0-9_.]*!")).IsFalse();
        // No public bool wrapper for an infallible policy: a wrapped result body can fail.
        foreach (Match wrapper in Regex.Matches(
            text,
            @"public bool \w+\(\)\s*\{\s*var result = this\.(__ResultOf\w+)\(\);\s*return result\.IsSuccess && result\.Value;\s*\}")) {
            var name = Regex.Escape(wrapper.Groups[1].Value);
            var body = Regex.Match(text, $@"internal DomainResult<bool> {name}\(\)\s*(?:=>[^\n]*|\{{.*?\n    \}})", RegexOptions.Singleline);
            await Assert.That(body.Success && (body.Value.Contains("Failure(", StringComparison.Ordinal)
                || body.Value.Contains("ArithmeticOverflow.", StringComparison.Ordinal))).IsTrue()
                .Because($"infallible policy {wrapper.Groups[1].Value} still has a result wrapper");
        }

        // No duplicate extracted quantifier helpers: identical bodies share one helper name.
        foreach (var (relative, source) in codeFiles) {
            var shapes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match method in Regex.Matches(
                source,
                @"private (?:static )?(?:long|int|bool|decimal) (__\w+)\(\)\n    \{.*?\n    \}",
                RegexOptions.Singleline)) {
                var shape = Regex.Replace(method.Value, @"__\w+", "__x");
                var name = method.Groups[1].Value;
                await Assert.That(shapes.TryAdd(shape, name)).IsTrue()
                    .Because($"{relative}: duplicate helper body {name} and {shapes.GetValueOrDefault(shape)}");
            }
        }
    }

    private static string MethodSlice(string source, string signature) {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        if (start < 0)
            return "";
        var next = source.IndexOf("\n    public ", start + signature.Length, StringComparison.Ordinal);
        return next < 0 ? source[start..] : source[start..next];
    }
}
