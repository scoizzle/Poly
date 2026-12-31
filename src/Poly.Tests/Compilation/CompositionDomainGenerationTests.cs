using Poly.Compilation;
using Poly.DomainModeling.Lowering;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// Slice 1 (#1826 / #1863): a non-persistent composition domain gets a generated workspace
/// composition entry that runs one shared transaction for cross-domain mutations, no transaction
/// for read-only composition, and atomic simulator rollback when a later sibling action fails.
/// </summary>
public sealed class CompositionDomainGenerationTests {
    private const string AuthoringMutations = """
        domain Authoring
        uses sqlite

        public entity Document key(Id) {
          Id: Text
          Count: Number default(0)
          public action First { assign Count to Count + 1 }
          public action Second { assign Count to Count + 1 }
        }
        """;

    private const string BffMutations = """
        domain Bff
        uses authoring

        DraftOps: entity {
          RenameDoc: action (doc: DocumentRef) {
            invoke doc.First
            invoke doc.Second
          }
        }
        """;

    private const string AuthoringReadOnly = """
        domain Authoring
        uses sqlite

        public entity Document key(Id) {
          Id: Text
          public action ReadOnly { }
        }
        """;

    private const string BffReadOnly = """
        domain Bff
        uses authoring

        DraftOps: entity {
          InspectDoc: action (doc: DocumentRef) {
            invoke doc.ReadOnly
          }
        }
        """;

    private const string AuthoringAtomic = """
        domain Authoring
        uses sqlite

        public entity Document key(Id) {
          Id: Text
          Count: Number default(0)
          Empty: policy { Count < 1 }
          public action First { assign Count to Count + 1 }
          public action Second require Empty { assign Count to Count + 1 }
        }
        """;

    private const string BffAtomic = """
        domain Bff
        uses authoring

        DraftOps: entity {
          RenameDoc: action (doc: DocumentRef) {
            invoke doc.First
            invoke doc.Second
          }
        }
        """;

    private static WorkspaceCompileResult Compile(params (string File, string Text)[] documents) =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([.. documents.Select(document => new WorkspaceDocument(document.File, document.Text))]);

    private static CompileResult Document(WorkspaceCompileResult result, string name) =>
        result.Documents.Single(document => Path.GetFileName(document.File) == name);

    private static string Diagnostics(WorkspaceCompileResult result) =>
        string.Join("; ", result.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));

    private static int Occurrences(string source, string value) {
        var count = 0;
        var index = 0;
        while ((index = source.IndexOf(value, index, StringComparison.Ordinal)) >= 0) {
            count++;
            index += value.Length;
        }
        return count;
    }

    private static string MethodBlock(string source, string actionName) {
        var needle = $"{actionName}Async(";
        var search = 0;
        var found = false;
        var index = -1;
        while (true) {
            index = source.IndexOf(needle, search, StringComparison.Ordinal);
            if (index < 0)
                break;
            var lineStart = source.LastIndexOf('\n', index) + 1;
            var lineEnd = source.IndexOf('\n', index);
            if (lineEnd < 0)
                lineEnd = source.Length;
            var line = source[lineStart..lineEnd];
            if (line.Contains("public ", StringComparison.Ordinal)
                && (line.Contains("async ", StringComparison.Ordinal) || line.Contains("Task<", StringComparison.Ordinal))) {
                found = true;
                break;
            }
            if (index > 0 && source[index - 1] != '.' && line.Contains("async ", StringComparison.Ordinal)) {
                found = true;
                break;
            }
            search = index + needle.Length;
        }
        if (!found)
            throw new InvalidOperationException($"Method '{actionName}Async' not found.");
        var startLine = source.LastIndexOf('\n', index) + 1;
        var brace = source.IndexOf('{', index);
        if (brace < 0)
            throw new InvalidOperationException($"Method '{actionName}Async' has no body.");
        var depth = 0;
        for (var i = brace; i < source.Length; i++) {
            if (source[i] == '{')
                depth++;
            else if (source[i] == '}') {
                depth--;
                if (depth == 0)
                    return source[startLine..(i + 1)];
            }
        }
        throw new InvalidOperationException($"Method '{actionName}Async' has unbalanced braces.");
    }

    private static IReadOnlyList<Microsoft.CodeAnalysis.Diagnostic> CompileWorkspace(
        WorkspaceCompileResult compiled, string assemblyName) {
        var directory = HostingTestSupport.TempDir();
        var aliasesByDomain = WorkspaceCSharpGenerator.ContractAliasesByDomain(compiled.Documents);
        var mergedAliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = new List<(string FileName, string Source)>();
        foreach (var unit in compiled.Documents) {
            var domainName = unit.DomainName!;
            var aliases = aliasesByDomain[domainName];
            foreach (var (name, target) in aliases)
                mergedAliases.TryAdd(name, target);
            var output = ProjectOutput.Plan(unit, directory, workspace: new WorkspaceDomainProjection(
                ["../Poly.Runtime/Poly.Runtime.csproj", "../Contracts/Contracts.csproj"],
                aliases.Keys.ToHashSet(StringComparer.Ordinal), aliases)) switch {
                    ProjectOutput planned => planned,
                    ProjectOutputRefusal refusal => throw new InvalidOperationException(refusal.Message),
                    _ => throw new InvalidOperationException("Unexpected output plan."),
                };
            output.Write();
            foreach (var path in output.WrittenFiles.Where(file =>
                file.EndsWith(".cs", StringComparison.Ordinal)
                && !string.Equals(Path.GetFileName(file), "GlobalUsings.cs", StringComparison.Ordinal)))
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
        foreach (var path in workspace.WrittenFiles.Where(file => file.EndsWith(".cs", StringComparison.Ordinal)))
            files.Add((Path.GetRelativePath(directory, path), File.ReadAllText(path)));
        return ExportedCSharp.CompileWithWarningsAsErrors(assemblyName, files);
    }

    [Test]
    public async Task CompositionDomain_GeneratedEntry_UsesOneSharedTransaction_AndCompilesWarningFree() {
        var compiled = Compile(
            ("authoring.poly", AuthoringMutations),
            ("bff.poly", BffMutations));
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));

        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var compositionFile = plan.Files.SingleOrDefault(file => file.RelativePath == "Host/WorkspaceComposition.cs");
        await Assert.That(compositionFile).IsNotNull();
        var composition = compositionFile!.Text;

        await Assert.That(composition).Contains("namespace Poly.Generated.Host;");
        await Assert.That(composition).Contains("public sealed class BffComposition");
        await Assert.That(composition).Contains("public BffComposition(");
        await Assert.That(composition).Contains(
            "Func<global::Authoring.AuthoringDbContext> authoringDbContextFactory");

        var method = MethodBlock(composition, "RenameDoc");
        await Assert.That(method).Contains("async ");
        await Assert.That(method).Contains("WorkspaceTransactionScope.Enter");
        await Assert.That(method).Contains("BeginTransactionAsync");
        await Assert.That(method).Contains("CommitAsync");
        await Assert.That(Occurrences(method, "WorkspaceTransactionScope.Enter")).IsEqualTo(1);
        await Assert.That(Occurrences(method, "BeginTransactionAsync")).IsEqualTo(1);

        var bff = Document(compiled, "bff.poly");
        await Assert.That(bff.Files.Any(file =>
            file.FileName.Contains("DbContext", StringComparison.Ordinal))).IsFalse();
        await Assert.That(plan.Files.Any(file =>
            file.Text.Contains("BffDbContext", StringComparison.Ordinal))).IsFalse();
        await Assert.That(bff.Files.Any(file =>
            file.Source.Contains("BffDbContext", StringComparison.Ordinal))).IsFalse();

        var errors = CompileWorkspace(compiled, "CompositionDomainGeneratedWorkspace");
        await Assert.That(errors).IsEmpty().Because(string.Join("\n", errors.Select(error => error.ToString())));
    }

    [Test]
    public async Task CompositionDomain_ReadOnlyAction_DoesNotOpenTransaction() {
        var compiled = Compile(
            ("authoring.poly", AuthoringReadOnly),
            ("bff.poly", BffReadOnly));
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));

        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var composition = plan.Files
            .Single(file => file.RelativePath == "Host/WorkspaceComposition.cs").Text;
        await Assert.That(composition).Contains("public sealed class BffComposition");

        var method = MethodBlock(composition, "InspectDoc");
        await Assert.That(method).Contains("InspectDocAsync(");
        await Assert.That(method).DoesNotContain("BeginTransactionAsync");
        await Assert.That(method).DoesNotContain("WorkspaceTransactionScope.Enter");
        await Assert.That(method).DoesNotContain("CommitAsync");

        var errors = CompileWorkspace(compiled, "CompositionDomainReadOnlyWorkspace");
        await Assert.That(errors).IsEmpty().Because(string.Join("\n", errors.Select(error => error.ToString())));
    }

    [Test]
    public async Task CompositionDomain_Simulator_CrossDomainWritesAreAtomic() {
        var compiled = Compile(
            ("authoring.poly", AuthoringAtomic),
            ("bff.poly", BffAtomic));
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));

        var simulator = new WorkspaceSimulator(compiled);
        var document = simulator.Create("authoring", "Document",
            new Dictionary<string, object?> { ["Id"] = "doc_atomic" });
        var ops = simulator.Create("bff", "DraftOps");
        await Assert.That(document.Succeeded).IsTrue().Because(document.Message ?? "");
        await Assert.That(ops.Succeeded).IsTrue().Because(ops.Message ?? "");

        var failed = simulator.Invoke("bff", ops.InstanceId!, "RenameDoc",
            new Dictionary<string, object?> {
                ["doc"] = new Dictionary<string, object?> { ["Id"] = "doc_atomic" },
            });
        await Assert.That(failed.Succeeded).IsFalse().Because(failed.Message ?? "");
        await Assert.That(failed.Failure).IsNotNull();
        await Assert.That(failed.Failure!.Kind).IsEqualTo(FailureKind.Policy);
        await Assert.That(simulator.FindInstance("authoring", document.InstanceId!)!.Properties["Count"])
            .IsEqualTo(0L);
    }
}
