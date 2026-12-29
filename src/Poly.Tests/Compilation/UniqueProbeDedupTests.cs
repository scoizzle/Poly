using System.Reflection;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// #1665: a declared key property that already carries an explicit unique constraint emits no
/// create-time uniqueness probe; the database unique index is the save-time authority.
/// </summary>
public sealed class UniqueProbeDedupTests {
    private const string Billing = """
        domain Billing
        uses sqlite

        Tenant: entity key(Id) {
          Id: Text unique length(1, 128)
        }

        Plan: entity key(Id) {
          Id: Text unique length(1, 128)
        }

        Plain: entity key(Code) {
          Code: Text
        }

        Pair: entity key(Left, Right) {
          Left: Text
          Right: Text
        }
        """;

    private const string Mcp = """
        domain Mcp
        uses sqlite

        Tenant: entity key(Id) {
          Id: Text unique length(1, 128)
        }
        """;

    private static WorkspaceCompiler Workspace() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

    private static WorkspaceCompileResult Compile(params (string File, string Source)[] documents) {
        var compiled = Workspace().Compile(
            [.. documents.Select(document => new WorkspaceDocument(document.File, document.Source))]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        return compiled;
    }

    private static Dictionary<string, string> Generate(WorkspaceCompileResult compiled, string probeSource) {
        var directory = HostingTestSupport.TempDir();
        var aliasesByDomain = WorkspaceCSharpGenerator.ContractAliasesByDomain(compiled.Documents);
        var mergedAliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = new List<(string FileName, string Source)>();
        foreach (var unit in compiled.Documents) {
            var domainName = unit.DomainName!;
            var aliases = aliasesByDomain[domainName];
            foreach (var (name, target) in aliases)
                mergedAliases.TryAdd(name, target);
            var plan = ProjectOutput.Plan(
                unit,
                directory,
                projectReferences: null,
                workspace: new WorkspaceDomainProjection(
                    ["../Poly.Runtime/Poly.Runtime.csproj", "../Contracts/Contracts.csproj"],
                    aliases.Keys.ToHashSet(StringComparer.Ordinal),
                    aliases));
            var output = plan switch {
                ProjectOutput planned => planned,
                ProjectOutputRefusal refusal => throw new InvalidOperationException(refusal.Message),
                _ => throw new InvalidOperationException("Unexpected output plan."),
            };
            output.Write();
            foreach (var path in output.WrittenFiles.Where(path =>
                path.EndsWith(".cs", StringComparison.Ordinal)
                && !string.Equals(Path.GetFileName(path), "GlobalUsings.cs", StringComparison.Ordinal)))
                files.Add(($"{domainName}/{Path.GetFileName(path)}", File.ReadAllText(path)));
        }
        if (mergedAliases.Count > 0)
            files.Add(("GlobalUsings.cs", WorkspaceCSharpGenerator.ContractAliasSource(mergedAliases)));
        var workspace = WorkspaceOutput.Plan(compiled.Documents, directory) switch {
            WorkspaceOutput planned => planned,
            WorkspaceOutputRefusal refusal => throw new InvalidOperationException(refusal.Message),
            _ => throw new InvalidOperationException("Unexpected workspace plan."),
        };
        workspace.Write();
        foreach (var path in workspace.WrittenFiles.Where(path => path.EndsWith(".cs", StringComparison.Ordinal)))
            files.Add((Path.GetRelativePath(directory, path), File.ReadAllText(path)));
        files.Add(("Probe.cs", probeSource));
        var assembly = ExportedCSharp.CompileAndLoad(files);
        _ = assembly.GetType("DedupProbe.Probe")!.GetMethod("Run")!.Invoke(null, null);
        return files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
    }

    private static string Factory(string source, string entity) {
        const string prefix = "public static DomainResult<";
        var signature = $"{prefix}{entity}> Create(";
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        if (start < 0)
            return "";
        var next = source.IndexOf("\n    public ", start + signature.Length, StringComparison.Ordinal);
        return next < 0 ? source[start..] : source[start..next];
    }

    private static int Count(string source, string value) {
        var count = 0;
        var index = 0;
        while ((index = source.IndexOf(value, index, StringComparison.Ordinal)) >= 0) {
            count++;
            index += value.Length;
        }
        return count;
    }

    [Test]
    public async Task DeclaredKeyWithExplicitUnique_EmitsNoRootCreateProbe() {
        var compiled = Compile(("billing.poly", Billing), ("mcp.poly", Mcp));
        const string probe = """
            namespace DedupProbe;
            public static class Probe { public static string Run() => "ok"; }
            """;
        var files = Generate(compiled, probe);

        foreach (var (file, entity) in new[] {
            ("Billing/Tenant.cs", "Tenant"),
            ("Billing/Plan.cs", "Plan"),
            ("Mcp/Tenant.cs", "Tenant"),
        }) {
            var create = Factory(files[file], entity);
            await Assert.That(create).IsNotEmpty().Because(file);
            await Assert.That(Count(create, "ExistsWithId(")).IsEqualTo(0).Because(file);
            await Assert.That(Count(create, "db.Exists(")).IsEqualTo(0).Because(file);
        }

        var plain = Factory(files["Billing/Plain.cs"], "Plain");
        await Assert.That(Count(plain, "db.Exists(")).IsEqualTo(0).Because("declared keys emit no create-time probe");
        var pair = Factory(files["Billing/Pair.cs"], "Pair");
        await Assert.That(Count(pair, "db.ExistsKey(")).IsEqualTo(0).Because("composite keys emit no create-time probe");
        await Assert.That(Count(pair, "db.Exists(")).IsEqualTo(0).Because("composite keys do not add a scalar probe");
    }
}
