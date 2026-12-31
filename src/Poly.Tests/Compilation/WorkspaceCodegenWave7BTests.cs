using Poly.Compilation;
using Poly.DomainModeling.Lowering;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// Wave 7B workspace-level idioms: a peer-binder subscription can read peer properties in its
/// guard and effects, the dead action-state factory is not emitted when no action creates the
/// entity (L11), and contract/codegen enums print explicit ordinals (L17).
/// </summary>
public sealed class WorkspaceCodegenWave7BTests {
    private static WorkspaceCompiler Compiler() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

    private static WorkspaceCompileResult Compile(params (string File, string Text)[] documents) {
        var compiled = Compiler().Compile(
            [.. documents.Select(document => new WorkspaceDocument(document.File, document.Text))]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        return compiled;
    }

    private static string FileOf(WorkspaceCompileResult compiled, string domain, string fileName) =>
        compiled.Documents.Single(unit => unit.DomainName == domain)
            .Files.Single(file => file.FileName == fileName).Source;

    private static System.Reflection.Assembly CompileWorkspaceAssembly(
        WorkspaceCompileResult compiled, string probeSource) {
        var directory = HostingTestSupport.TempDir();
        var aliasesByDomain = WorkspaceCSharpGenerator.ContractAliasesByDomain(compiled.Documents);
        var files = new List<(string FileName, string Source)>();
        var mergedAliases = new Dictionary<string, string>(StringComparer.Ordinal);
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
        files.Add(("Wave7BProbe.cs", probeSource));
        return ExportedCSharp.CompileAndLoad(files);
    }

    [Test]
    public async Task WorkspaceEntity_ActionInitializedDefault_EmitsNoDeadCreateWithState() {
        const string unused = """
            domain NoCreate

            State: entity key(Id) {
              Id: Text
              Done: Boolean default(false)
              Advance: action { assign Done to true }
            }
            """;
        var compiled = Compile(("nocreate.poly", unused));
        var state = FileOf(compiled, "NoCreate", "State.cs");
        await Assert.That(state).DoesNotContain("__CreateWithState");
        await Assert.That(state).DoesNotContain("__BodyOf__CreateWithState");
        await Assert.That(state).Contains("public DomainResult Advance()");

        var simulator = new WorkspaceSimulator(compiled);
        var created = simulator.Create("nocreate", "State", new Dictionary<string, object?> { ["Id"] = "s1" });
        await Assert.That(created.Succeeded).IsTrue().Because(created.Message ?? "");
        var advanced = simulator.Invoke("nocreate", created.InstanceId!, "Advance", new Dictionary<string, object?>());
        await Assert.That(advanced.Succeeded).IsTrue().Because(advanced.Message ?? "");
        await Assert.That(Convert.ToString(simulator.FindInstance("nocreate", created.InstanceId!)!.Properties["Done"]))
            .IsEqualTo("True");

        // The factory is still emitted when an action creates the entity through a collection.
        const string used = """
            domain WithCreate

            Parent: entity key(Id) {
              Id: Text
              children: many Child
              Add: action { create in children { Name: "x" } }
            }

            Child: entity key(Id) {
              Id: Text unique prefixed("chi_")
              Name: Text
              Done: Boolean default(false)
              Advance: action { assign Done to true }
            }
            """;
        var usedCompiled = Compile(("withcreate.poly", used));
        var child = FileOf(usedCompiled, "WithCreate", "Child.cs");
        await Assert.That(child).Contains("DomainResult<Child> CreateWithState(");
    }

    [Test]
    public async Task WorkspaceEnums_PrintExplicitOrdinals_AndContractKindsStayExplicit() {
        const string source = """
            domain EnumOrder

            Meter: public enum { Documents, Writes }

            UsageCharge: public value {
              meter: Meter
              quantity: Number
            }

            Entitlement: public entity key(Id) {
              Id: Text
              View: public action (request: UsageCharge) { }
            }
            """;
        var compiled = Compile(("enumorder.poly", source));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var all = string.Join("\n", plan.Files.Select(file => file.Text));
        var contracts = plan.Files.Single(file => file.RelativePath == "Contracts/Contracts.cs").Text;
        var runtime = plan.Files.Single(file => file.RelativePath == "Poly.Runtime/Poly.Runtime.cs").Text;

        await Assert.That(all).Contains("public enum Meter");
        await Assert.That(all).Contains("Documents = 0,");
        await Assert.That(all).Contains("Writes = 1");
        await Assert.That(contracts).DoesNotContain("public enum ContractErrorKind");
        await Assert.That(runtime).Contains("Required = 0,");
        await Assert.That(runtime).Contains("MissingHandler = 14,");
        await Assert.That(runtime).Contains("MissingTarget = 15");
        await Assert.That(contracts).Contains("ThirdPartyApi = 1,");
        await Assert.That(contracts).Contains("CrossServiceRelay = 2,");
        await Assert.That(contracts).DoesNotContain("ReferenceEquals(");
        await Assert.That(all).DoesNotContain("static public");
    }
}
