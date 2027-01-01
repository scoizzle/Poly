using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Diagnostic = Microsoft.CodeAnalysis.Diagnostic;
using DiagnosticSeverity = Microsoft.CodeAnalysis.DiagnosticSeverity;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// Wave 11 route-key unification (#1646/#1647): a workspace domain's single declared <c>key(...)</c>
/// property drives every host surface — routes, DTO/request keys, endpoints, handler signatures and
/// entity-reference action parameters — even when it carries no <c>unique</c>.
/// </summary>
public sealed class WorkspaceCodegenWave11RouteKeyTests {
    private const string DeclaredKeyWithoutUnique = """
        domain WorkspaceKeys
        uses sqlite
        uses http

        Plan: public entity key(Id) {
          Id: Text
          Price: Number
        }

        Acct: public entity key(Id) {
          Id: Text
          Cost: Number default(0)
          Change: public action (plan: Plan) { assign Cost to plan Price }
        }
        """;

    private static WorkspaceCompileResult Compile(string source) {
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([new WorkspaceDocument("workspacekeys.poly", source)]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        return compiled;
    }

    private static (Dictionary<string, string> Files, IReadOnlyList<Diagnostic> Errors) CompileWorkspace(WorkspaceCompileResult compiled) {
        var directory = HostingTestSupport.TempDir();
        var aliasesByDomain = WorkspaceCSharpGenerator.ContractAliasesByDomain(compiled.Documents);
        var mergedAliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = new List<(string FileName, string Source)>();
        foreach (var unit in compiled.Documents) {
            var domainName = unit.DomainName!;
            var aliases = aliasesByDomain[domainName];
            foreach (var (name, target) in aliases)
                mergedAliases.TryAdd(name, target);
            var plan = ProjectOutput.Plan(unit, directory, workspace: new WorkspaceDomainProjection(
                ["../Poly.Runtime/Poly.Runtime.csproj", "../Contracts/Contracts.csproj"],
                aliases.Keys.ToHashSet(StringComparer.Ordinal),
                aliases)) switch {
                ProjectOutput planned => planned,
                ProjectOutputRefusal refusal => throw new InvalidOperationException(refusal.Message),
                _ => throw new InvalidOperationException("Unexpected output plan."),
            };
            plan.Write();
            foreach (var path in plan.WrittenFiles.Where(path =>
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

        var compilation = CSharpCompilation.Create(
            "WorkspaceRouteKeys",
            files.Select(file => CSharpSyntaxTree.ParseText(file.Source, path: file.FileName)),
            RoslynReferences.Host,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication, nullableContextOptions: NullableContextOptions.Enable));
        var errors = compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToList();
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (texts, errors);
    }

    private static string MethodSource(string source, string signature, string nextSignature) {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        if (start < 0)
            throw new InvalidOperationException($"Could not locate {signature}.");
        var end = source.IndexOf(nextSignature, start, StringComparison.Ordinal);
        return source[start..(end < 0 ? source.Length : end)];
    }

    [Test]
    public async Task WorkspaceHttpHost_DeclaredKeyWithoutUnique_EmitsCompilableHostWithDeclaredKeyEverywhere() {
        var compiled = Compile(DeclaredKeyWithoutUnique);
        var (files, errors) = CompileWorkspace(compiled);

        await Assert.That(errors.Select(error => error.ToString()).ToList())
            .IsEmpty().Because(string.Join("\n", errors.Select(error => error.ToString())));

        var program = files["WorkspaceKeys/Program.cs"];
        var dtos = files["WorkspaceKeys/WorkspaceKeysDtos.cs"];
        var handlers = files["WorkspaceKeys/WorkspaceKeysHandlers.cs"];
        await Assert.That(program).Contains("app.MapGet(\"/api/accts/{id}\"");
        await Assert.That(program).Contains("app.MapPost(\"/api/accts/{id}/change\"");
        await Assert.That(dtos).Contains("public string? PlanId { get; init; }");
        await Assert.That(program).Contains("var result = await actions.HttpRouteChangeAsync(id, dto.PlanId).ConfigureAwait(false);");
        await Assert.That(program).DoesNotContain("Convert.ToInt32");
        await Assert.That(program).DoesNotContain("EF.Property<int>(entity, \"PolyId\")");
        await Assert.That(handlers).Contains("ChangeAsync(string id, string? planId, CancellationToken ct = default)");
        await Assert.That(handlers).Contains(".SingleOrDefaultAsync(x => x.Id == planId, ct)");
        await Assert.That(handlers).DoesNotContain("EF.Property<int>(x, \"PolyId\") == planId");
        await Assert.That(handlers).DoesNotContain("planId is int");
    }

    [Test]
    public async Task EntityReferenceParameter_TargetsDeclaredKeyWithoutUnique_AndMissingKeyStillFailsClosed() {
        var compiled = Compile(DeclaredKeyWithoutUnique);
        var (files, errors) = CompileWorkspace(compiled);
        await Assert.That(errors.Select(error => error.ToString()).ToList()).IsEmpty();

        var handlers = files["WorkspaceKeys/WorkspaceKeysHandlers.cs"];
        var change = MethodSource(handlers, "ChangeAsync(", "\n    }\n");
        await Assert.That(change).Contains("ChangeAsync(string id, string? planId, CancellationToken ct = default)");
        await Assert.That(change).Contains("Acct.__ValidateChange(planId)");
        await Assert.That(change).Contains("SingleOrDefaultAsync(x => x.Id == planId, ct)");
        await Assert.That(change).Contains("DomainResult.Failure(DomainFailure.MissingTarget(\"Plan not found.\", \"Plan.id\", null, \"WorkspaceKeys.Plan.id.MissingTarget\"))");
        await Assert.That(change).DoesNotContain("EF.Property<int>");
        var account = files.Single(pair => pair.Key.EndsWith("/Acct.cs", StringComparison.Ordinal)).Value;
        await Assert.That(account).Contains("if (plan == null)");
        await Assert.That(account).Contains("DomainFailure.Required(\"'plan' is required.\", \"Acct.Change\", null, \"WorkspaceKeys.Acct.Change.plan.Required\")");
    }
}
