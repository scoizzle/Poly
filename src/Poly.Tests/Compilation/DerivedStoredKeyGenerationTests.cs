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
/// Slice 3 of derived direct-relationship keys: a relationship-only consumer generates idiomatic
/// C# — a real required stored CLR property, a real mapped column and non-unique index, DTO and
/// handler surfaces that carry and filter the derived key, and no foreign-typed navigation member.
/// </summary>
public sealed class DerivedStoredKeyGenerationTests {
    private const string Producer = """
        domain Producer
        uses sqlite

        public value FiredPayload { note: Text }

        public entity Run key(Id) {
          Id: Text unique prefixed("run_")
          fired: Boolean default(false)
          public action Fire (note: Text) { assign fired to true }
        }

        Fired: event FiredPayload on Run.Fire
        """;

    private const string Consumer = """
        domain Consumer
        uses sqlite
        uses http
        uses producer

        Projection: entity key(Id) {
          Id: Text unique prefixed("proj_")
          run: Run
          label: Text default("")
          fired: Boolean default(false)
          HasRun: policy { runId != "" }
          Update: action (label: Text) require runId != "blocked" {
            assign label to label
          }
          Mirror: action () {
            assign label to runId
          }
          OnFired: action (request: FiredPayload) {
            assign fired to true
          }
        }

        ObserveFired: bind Producer Fired to OnFired request
        """;

    private static WorkspaceCompileResult Compile() {
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("producer.poly", Producer),
                new WorkspaceDocument("consumer.poly", Consumer),
            ]);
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
                !string.Equals(Path.GetFileName(path), "GlobalUsings.cs", StringComparison.Ordinal)))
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
        foreach (var path in workspace.WrittenFiles.Where(path => path.EndsWith(".cs", StringComparison.Ordinal)
            || path.EndsWith(".http", StringComparison.Ordinal)))
            files.Add((Path.GetRelativePath(directory, path), File.ReadAllText(path)));

        var compilation = CSharpCompilation.Create(
            "DerivedStoredKeyWorkspace",
            files.Where(file => file.FileName.EndsWith(".cs", StringComparison.Ordinal))
                .Select(file => CSharpSyntaxTree.ParseText(file.Source, path: file.FileName)),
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

    private static Dictionary<string, string> Files() {
        var (files, errors) = CompileWorkspace(Compile());
        if (errors.Count > 0)
            throw new InvalidOperationException(string.Join("\n", errors.Select(error => error.ToString())));
        return files;
    }

    private static int CountOccurrences(string text, string value) {
        var count = 0;
        for (var index = 0; (index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0; index += value.Length)
            count++;
        return count;
    }

    [Test]
    public async Task GeneratedEntity_HasRealRequiredRunId_AndNoForeignNavigation() {
        var files = Files();
        var entity = files["Consumer/Projection.cs"];

        await Assert.That(entity).Contains("public string RunId { get; private set; } = default!;");
        await Assert.That(entity).Contains("Create(string runId)");
        await Assert.That(entity).Contains("DomainFailure.Required(\"'runId' is required.\", \"Projection.runId\")");
        await Assert.That(entity).DoesNotContain("Producer.Run");
        await Assert.That(entity).DoesNotContain("public Run ");
        await Assert.That(entity).DoesNotContain("Run? Run");
        await Assert.That(entity).DoesNotContain("Run Run");
        await Assert.That(entity).Contains("this.RunId == \"blocked\"");
        await Assert.That(entity).Contains("this.Label = __assignValue0;");
    }

    [Test]
    public async Task GeneratedDbContext_MapsRunIdColumn_AndEmitsOneNonUniqueIndex() {
        var files = Files();
        var dbContext = files["Consumer/ConsumerDbContext.cs"];

        await Assert.That(dbContext).Contains("b.Property(x => x.RunId).HasColumnType(\"TEXT\").IsRequired();");
        await Assert.That(dbContext).Contains("b.HasIndex(x => x.RunId);");
        await Assert.That(dbContext).DoesNotContain("b.HasIndex(x => x.RunId).IsUnique()");
        await Assert.That(dbContext).DoesNotContain("b.Property<string>(\"RunId\")");
        await Assert.That(dbContext).DoesNotContain("b.Property(\"RunId\")");
        await Assert.That(CountOccurrences(dbContext, "b.HasIndex(x => x.RunId)")).IsEqualTo(1);
    }

    [Test]
    public async Task GeneratedDtos_AndHttpSample_CarryRunIdWhereRequired() {
        var files = Files();
        var program = files["Consumer/Program.cs"];
        var http = files["Consumer/demo.http"];

        await Assert.That(program).Contains("public ProjectionReadDto(string v0, string v1, string v2, bool v3)");
        await Assert.That(program).Contains("public string RunId { get; }");
        await Assert.That(program).Contains("[Required]\n    public string? RunId { get; init; }");
        await Assert.That(program).Contains("actions.CreateAsync(dto.RunId!)");
        await Assert.That(program).Contains("new ProjectionReadDto(__row.Id, __row.RunId, __row.Label, __row.Fired)");
        await Assert.That(http).Contains("\"runId\": \"sample\"");
    }

    [Test]
    public async Task SqlServer_BoundedProducerKey_MirrorsLengthOnDerivedColumnAndKeepsIndex() {
        const string producer = """
            domain Producer
            uses sqlserver

            public entity Run key(Id) {
              Id: Text unique length(1, 64) prefixed("run_")
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlserver
            uses http
            uses producer

            Projection: entity key(Id) {
              Id: Text unique length(1, 64) prefixed("proj_")
              run: Run
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("producer.poly", producer),
                new WorkspaceDocument("consumer.poly", consumer),
            ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(string.Join("; ",
            compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        var (files, errors) = CompileWorkspace(compiled);
        await Assert.That(errors).IsEmpty().Because(string.Join("\n", errors.Select(error => error.ToString())));

        var entity = files["Consumer/Projection.cs"];
        var dbContext = files["Consumer/ConsumerDbContext.cs"];

        await Assert.That(entity).Contains("public string RunId { get; private set; } = default!;");
        await Assert.That(dbContext).Contains("b.Property(x => x.RunId).IsRequired().HasMaxLength(64);");
        await Assert.That(dbContext).Contains("b.HasIndex(x => x.RunId);");
        await Assert.That(dbContext).DoesNotContain("x.RunId).HasColumnType(\"nvarchar(max)\")");
        await Assert.That(CountOccurrences(dbContext, "b.HasIndex(x => x.RunId)")).IsEqualTo(1);
    }

    [Test]
    public async Task GeneratedEventHandler_FiltersByDerivedRunId() {
        var files = Files();
        var handlers = files["Consumer/ConsumerHandlers.cs"];

        await Assert.That(handlers).Contains("_db.Projections.Where(x => x.RunId == aggregateId)");
        await Assert.That(handlers).Contains("EF.Functions.Collate(x.RunId, \"BINARY\") != \"\"");
        await Assert.That(handlers).DoesNotContain("_db.Projections.Where(x => x.Run == aggregateId)");
    }

    [Test]
    public async Task SqlServer_OptionalRelationship_DerivesNullableColumnWithoutRequiredAndKeepsIndex() {
        const string producer = """
            domain Producer
            uses sqlserver

            public entity Run key(Id) {
              Id: Text unique length(1, 64) prefixed("run_")
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlserver
            uses http
            uses producer

            Projection: entity key(Id) {
              Id: Text unique length(1, 64) prefixed("proj_")
              run: Run optional
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("producer.poly", producer),
                new WorkspaceDocument("consumer.poly", consumer),
            ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(string.Join("; ",
            compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        var (files, errors) = CompileWorkspace(compiled);
        await Assert.That(errors).IsEmpty().Because(string.Join("\n", errors.Select(error => error.ToString())));

        var entity = files["Consumer/Projection.cs"];
        var dbContext = files["Consumer/ConsumerDbContext.cs"];

        await Assert.That(entity).Contains("public string? RunId { get; private set; }");
        await Assert.That(entity).Contains("Create(string? runId = default)");
        await Assert.That(dbContext).Contains("b.Property(x => x.RunId).HasMaxLength(64);");
        await Assert.That(dbContext).DoesNotContain("b.Property(x => x.RunId).IsRequired()");
        await Assert.That(dbContext).Contains("b.HasIndex(x => x.RunId);");
        await Assert.That(dbContext).DoesNotContain("x.RunId).HasColumnType(\"nvarchar(max)\")");
        await Assert.That(CountOccurrences(dbContext, "b.HasIndex(x => x.RunId)")).IsEqualTo(1);
    }
}
