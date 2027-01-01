using System.Reflection;
using System.Text.RegularExpressions;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// Wave 3B regressions (#1576 bound operation wiring, #1578 synchronous handler atomicity,
/// #1582 idiomatic C# cleanup): real provider invocation through injected operations ports,
/// rollback on a failing contract-event handler, and generated C# source invariants.
/// </summary>
public sealed class WorkspaceCodegenWave3Tests {
    private const string Billing = """
        domain Billing

        Entitlement: public entity key(Id) {
          Id: Text
          Limit: Number
          Used: Number
          WithinLimit: policy { Used <= Limit }
          CheckUsage: public action (quantity: Number) require WithinLimit { }
        }
        """;

    private const string Mcp = """
        domain Mcp
        uses billing

        QuotaMeter: entity {
          Id: Text
          DelegateUsage: action (quantity: Number) { }
        }

        RecordMeterUsage: bind Billing CheckUsage to DelegateUsage quantity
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

    private static (Assembly Assembly, Dictionary<string, string> Files) CompileWorkspaceAssembly(
        WorkspaceCompileResult compiled, string? probeSource = null) {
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
        if (probeSource is not null)
            files.Add(("Wave3Probe.cs", probeSource));
        var assembly = ExportedCSharp.CompileAndLoad(files);
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (assembly, texts);
    }

    private static string RunProbe(Assembly assembly, string typeName = "Wave3Probe.Probe") {
        var result = assembly.GetType(typeName)!.GetMethod("Run")!.Invoke(null, null);
        return result as string ?? "";
    }

    [Test]
    public async Task OperationBind_IsRemoved_WithClearPositionedDiagnostic() {
        var result = Workspace().Compile([
            new WorkspaceDocument("billing.poly", Billing),
            new WorkspaceDocument("mcp.poly", Mcp),
        ]);
        await Assert.That(result.Succeeded).IsFalse();
        var mcp = result.Documents.Single(document => Path.GetFileName(document.File) == "mcp.poly");
        var diagnostic = mcp.Diagnostics.Single(candidate => candidate.IsError);
        await Assert.That(diagnostic.Message).Contains("bind");
        await Assert.That(diagnostic.Message).Contains("removed");
        await Assert.That(diagnostic.Message).Contains("invoke");
        await Assert.That(diagnostic.Message).Contains("relationship");
        await Assert.That(diagnostic.Line).IsGreaterThan(0);
    }

    [Test]
    public async Task GeneratedCSharp_Wave3Idioms_FailureKindsLocationsAndCleanOutput() {
        const string billing = """
            domain Billing

            Entitlement: public entity key(Id) {
              Id: Text
              Limit: Number
              lastQuantity: Number default(0)
              WithinLimit: policy { Limit > 0 }
              CheckUsage: public action (quantity: Number) require WithinLimit {
                assign lastQuantity to quantity
              }
            }
            """;
        const string durability = """
            domain Durability
            uses billing
            uses persistence

            Shard: internal entity key(Id) {
              Id: Text
              blocked: Boolean default(false)
              divisor: Number default(1)
              NotBlocked: policy { not blocked and divisor * 2 > 0 }
            }

            ShardDocument: internal entity key(Id) {
              Id: Text
              documentId: Text
              formatVersion: Number default(1)
              note: Text default("")
              shard: Shard
              NotBlocked: policy { formatVersion > 0 }
              ApplyFormatMigration: action (
                stepFrom: Number,
                stepName: Text
              )
                require NotBlocked
                require shard NotBlocked
                require Length(stepName) > 0
                require Length(stepName) <= 1024
              {
                assign note to stepName
                assign formatVersion to stepFrom
              }
            }
            """;
        const string authoring = """
            domain Authoring

            ContradictionStatus: enum { Open, Resolved, Withdrawn }

            Contradiction: public entity key(Id) {
              Id: Text
              status: ContradictionStatus default(Open)
              lastReason: Text default("")
              Open: stage {
                Resolve: action (reason: Text) require Length(reason) > 0 {
                  assign lastReason to reason
                  assign status to Resolved
                  transition to Resolved
                }
              }
              Resolved: stage { }
              Withdrawn: stage { }
            }
            """;
        const string policies = """
            domain Policies

            Ledger: public entity key(Id) {
              Id: Text
              name: Text default("name")
              enabled: Boolean default(true)
              owner: Owner optional
              items: many Entry
              NotBlank: policy { Length(name) > 0 }
              HasItems: policy { count items > 0 }
              AllGood: policy { count items where bad == false == 0 }
              AttestedWhenPresent: policy { owner is null or owner attested }
              Ready: policy { enabled and NotBlank and HasItems and AllGood }
              AddItem: action {
                create in items { bad: false }
              }
            }

            Owner: entity {
              attested: Boolean default(false)
            }

            Entry: entity {
              bad: Boolean default(false)
            }
            """;
        const string guard = """
            domain Guard
            uses persistence

            Decision: entity {
              outcomes: many Outcome
              Choose: action (kind: Text) -> Outcome {
                if (kind is "a") {
                  create in outcomes { reason: "a" }
                } else if (kind is "b") {
                  create in outcomes { reason: "b" }
                } else if (kind is "c") {
                  create in outcomes { reason: "c" }
                } else {
                  create in outcomes { reason: "ok" }
                }
              }
            }

            Outcome: entity {
              reason: Text
            }
            """;
        var compiled = Compile(
            ("billing.poly", billing),
            ("durability.poly", durability),
            ("authoring.poly", authoring),
            ("policies.poly", policies),
            ("guard.poly", guard));
        var (_, files) = CompileWorkspaceAssembly(compiled);
        var allText = string.Join("\n", files.Values);

        // #1576 + #1582: domain output relies on global usings and has no Poly.Runtime. / global:: noise.
        var domainFiles = files.Where(pair => pair.Key.Contains('/', StringComparison.Ordinal)
            && !pair.Key.StartsWith("Host/", StringComparison.Ordinal)
            && !pair.Key.StartsWith("Contracts/", StringComparison.Ordinal)
            && !pair.Key.StartsWith("Poly.Runtime/", StringComparison.Ordinal));
        foreach (var (path, text) in domainFiles) {
            await Assert.That(text).DoesNotContain("Poly.Runtime.").Because(path);
            await Assert.That(text).DoesNotContain("global::").Because(path);
        }

        // Policy failure keeps its kind and caller location; nested target policy uses the action's path.
        var shardDocument = files["Durability/ShardDocument.cs"];
        await Assert.That(shardDocument).Contains(".Error!.WithPath(\"ShardDocument.ApplyFormatMigration\")");
        await Assert.That(shardDocument).DoesNotContain("Shard.ApplyFormatMigration");
        await Assert.That(shardDocument).DoesNotContain("DomainFailure.Arithmetic(policyResult.Error");
        await Assert.That(shardDocument).DoesNotContain("this.Shard != null && __policyResult");
        await Assert.That(shardDocument).DoesNotContain("if (this.Shard != null)\n        {\n            var __t");
        await Assert.That(shardDocument).Contains("stepName.Length > 0");
        await Assert.That(shardDocument).DoesNotContain("(long)stepName.Length");

        // Lifecycle property assignment is emitted once when the action already assigns the same stage.
        var contradiction = files["Authoring/Contradiction.cs"];
        await Assert.That(contradiction.Split("this.Status = ContradictionStatus.Resolved;", StringSplitOptions.None).Length - 1).IsEqualTo(1);

        // #1553 leftovers: no empty Poly.Types.cs; no parameterless-ish unused BumpVersions parameter.
        await Assert.That(files.ContainsKey("Billing/Poly.Types.cs")).IsFalse();
        var dbContext = files["Durability/DurabilityDbContext.cs"];
        await Assert.That(dbContext).Contains(": PolyDbContext");
        await Assert.That(dbContext).DoesNotContain("BumpVersions");
        await Assert.That(files["Poly.Runtime/Poly.Runtime.cs"]).Contains("private static void BumpVersions(Microsoft.EntityFrameworkCore.DbContext context, string versionPropertyName)");
        await Assert.That(files["Poly.Runtime/Poly.Runtime.cs"]).DoesNotContain("BumpVersions(object? entity = null)");

        // Read-only wrappers have no dead return branch.
        await Assert.That(allText).DoesNotContain("return __result;\n        return __result;");

        // Composite policies are single expressions; quantifiers are extracted, not __t chains.
        var ledger = files["Policies/Ledger.cs"];
        await Assert.That(ledger).Contains(
            "public bool Ready() => this.Enabled && this.NotBlank() && this.HasItems() && this.AllGood();");
        await Assert.That(ledger).Contains("public bool HasItems() => this.Items.Count > 0;");
        await Assert.That(ledger).DoesNotContain("var __t");
        await Assert.That(ledger).DoesNotContain("this.Owner != null &&");
        await Assert.That(ledger).Contains(
            "public bool AllGood() => this.__CountItems0() == 0L;");
        await Assert.That(Regex.IsMatch(ledger, @"AllGood\(\) =>[^\n]*foreach")).IsFalse();
        // The extracted filtered-count helper prints the collection query directly.
        var countItems = ExportedCSharp.ExtractMethod(ledger, "private long __CountItems0()");
        await Assert.That(countItems).Contains("this.Items.Count(");
        await Assert.That(allText).DoesNotContain("ActionScope");
        await Assert.That(allText).DoesNotContain("ConditionalWeakTable");

        // Guard-clause flattening removes the else pyramid.
        var decision = files["Guard/Decision.cs"];
        await Assert.That(decision).DoesNotContain("else if");
        await Assert.That(Regex.Matches(decision, "if \\(kind == \"[abc]\"\\)").Count).IsEqualTo(3);

        // The generated host carries no legacy event dispatcher.
        var host = files["Host/WorkspaceHost.cs"];
        await Assert.That(host).DoesNotContain("EventDispatcher");
        await Assert.That(host).DoesNotContain("EventEnvelope");

        // Runtime uses MaxValue/MinValue and clean string concatenation, not magic literals or + "".
        var runtime = files["Poly.Runtime/Poly.Runtime.cs"];
        await Assert.That(runtime).Contains("long.MaxValue");
        await Assert.That(runtime).Contains("decimal.MaxValue");
        await Assert.That(runtime).DoesNotContain("9223372036854775807L");
        await Assert.That(runtime).DoesNotContain("79228162514264337593543950335m");
        await Assert.That(runtime).DoesNotContain("+ \"\"");
    }
    [Test]
    public async Task FallibleQuantifierInsidePolicy_StaysInlineAndExecutesOnBothHosts() {
        const string domain = """
            domain Ordering

            Order: entity {
              Id: Text
              lines: many Line
              HasBig: policy { any lines where Amount * 2 > 10 }
              Ship: action () require not HasBig { }
            }

            Line: entity {
              Amount: Number
            }
            """;
        var compiled = Compile(("ordering.poly", domain));
        var simulator = new WorkspaceSimulator(compiled);
        var order = simulator.Create("ordering", "Order", new Dictionary<string, object?> { ["Id"] = "o1" });
        await Assert.That(order.Succeeded).IsTrue().Because(order.Message ?? "");
        var ship = simulator.Invoke("ordering", order.InstanceId!, "Ship");
        await Assert.That(ship.Succeeded).IsTrue().Because(ship.Message ?? "");
        var (_, files) = CompileWorkspaceAssembly(compiled);
        var orderSource = files["Ordering/Order.cs"];
        await Assert.That(orderSource).Contains("foreach");
        await Assert.That(orderSource).DoesNotContain("private bool __AnyLines");
    }

}
