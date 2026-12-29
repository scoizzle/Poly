using System.Reflection;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// #1657: a DateTime inside a value or contract record is NOT a top-level DateTime slot. Comparisons,
/// event payloads and Host bridges must normalize every nested DateTime through the shared
/// shape-driven walker, so the simulator, printed module, Host payload and EF/SQLite row agree.
/// </summary>
public sealed class NestedValueDateTimeNormalizationIntegrationTests {
    private const string ComparisonFixture = """
        domain ClockCompare
        uses temporal
        uses persistence

        Inner: value { At: DateTime }
        Stamp: value { Inner: Inner Label: Text }

        ClockRecord: entity key(Id) {
          Id: Text unique prefixed("clk_")
          StoredAt: DateTime
          Store: action (request: Stamp) { assign StoredAt to request.Inner.At }
          SameRecord: action (first: Stamp, second: Stamp) require first == second { }
          SameInstant: action (request: Stamp) require request.Inner.At == StoredAt { }
        }
        """;

    private static readonly DateTime WholeSecondUtc = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);

    private static DateTime Normalize(DateTime value) => value.Kind switch {
        DateTimeKind.Local => value.ToUniversalTime(),
        DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        _ => value,
    };

    private static Dictionary<string, object?> StampValue(DateTime at) => new() {
        ["Inner"] = new Dictionary<string, object?> { ["At"] = at },
        ["Label"] = "stamp",
    };

    [Test]
    public async Task NestedDateTime_ComparisonsNormalizeRecordAndMemberReads_InLoweredModuleAndHosts() {
        var printedSource = PrintedModule.Source(ComparisonFixture);
        await Assert.That(printedSource).Contains("DateTimeInstant.ToUtc(first.Inner.At)");
        await Assert.That(printedSource).Contains("DateTimeInstant.ToUtc(second.Inner.At)");
        await Assert.That(printedSource).Contains("DateTimeInstant.ToUtc(request.Inner.At)");
        await Assert.That(printedSource).Contains(" with {");

        var local = DateTime.SpecifyKind(WholeSecondUtc.ToLocalTime(), DateTimeKind.Local);
        var unspecified = DateTime.SpecifyKind(WholeSecondUtc, DateTimeKind.Unspecified);
        var scenario = ParityScenario.FromDsl(ComparisonFixture, "NestedValueDateTimeCompare");
        var (simulate, printedOutcomes) = scenario.Run(side => {
            var record = side.Create("ClockRecord", ("StoredAt", WholeSecondUtc))!;
            side.Use(record);
            side.Invoke("Store", ("request", StampValue(local)));
            side.Invoke("SameInstant", ("request", StampValue(local)));
            side.Invoke("SameInstant", ("request", StampValue(unspecified)));
            side.Invoke("SameRecord",
                ("first", StampValue(local)),
                ("second", StampValue(unspecified)));
        });
        var differences = ParityScenario.Differences(simulate, printedOutcomes)
            .Where(difference => !difference.Contains("'Id' differs", StringComparison.Ordinal))
            .ToList();
        await Assert.That(differences).IsEmpty();
        await Assert.That(printedOutcomes[2].Success).IsTrue().Because($"Local nested member must compare as its UTC instant: {printedOutcomes[2].Message}");
        await Assert.That(printedOutcomes[3].Success).IsTrue().Because($"Unspecified nested member must compare as its UTC instant: {printedOutcomes[3].Message}");
        await Assert.That(printedOutcomes[4].Success).IsTrue().Because($"Record equality must normalize nested DateTime leaves: {printedOutcomes[4].Message}");
    }

    private static WorkspaceCompiler Workspace() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

    private static (Assembly Assembly, Dictionary<string, string> Files) CompileWorkspaceAssembly(
        WorkspaceCompileResult compiled, string probeSource) {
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
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (assembly, texts);
    }
}
