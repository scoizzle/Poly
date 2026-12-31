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

        Inner: public value { At: DateTime }
        Stamp: public value { Inner: Inner Label: Text }

        ClockRecord: public entity key(Id) {
          Id: Text unique prefixed("clk_")
          StoredAt: DateTime
          Store: public action (request: Stamp) { assign StoredAt to request.Inner.At }
          SameRecord: public action (first: Stamp, second: Stamp) require first == second { }
          SameInstant: public action (request: Stamp) require request.Inner.At == StoredAt { }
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

    [Test]
    [Arguments(DateTimeKind.Local)]
    [Arguments(DateTimeKind.Unspecified)]
    public async Task NestedDateTime_SubscriptionCarriedField_NormalizesThroughHostSimulatorAndEfReload(DateTimeKind kind) {
        const string producer = """
            domain Producer
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text
              At: DateTime
              Draft: stage {
                Touch: internal action { transition to Touched }
              }
              Touched: stage { }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer

            Tracker: public entity key(Id) {
              Id: Text
              run: Run optional
              SeenAt: DateTime
              when run Touched as r { assign SeenAt to r At }
            }
            """;
        var compiled = Workspace().Compile([
            new WorkspaceDocument("producer.poly", producer),
            new WorkspaceDocument("consumer.poly", consumer),
        ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));

        var input = kind == DateTimeKind.Local
            ? DateTime.SpecifyKind(WholeSecondUtc.ToLocalTime(), DateTimeKind.Local)
            : DateTime.SpecifyKind(WholeSecondUtc, DateTimeKind.Unspecified);
        var expected = Normalize(input);

        var simulator = new WorkspaceSimulator(compiled);
        var simRun = simulator.Create("producer", "Run", new Dictionary<string, object?> {
            ["Id"] = "r1",
            ["At"] = input,
        });
        var simTracker = simulator.Create("consumer", "Tracker", new Dictionary<string, object?> {
            ["Id"] = "t1",
            ["runId"] = "r1",
            ["SeenAt"] = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        });
        await Assert.That(simRun.Succeeded && simTracker.Succeeded).IsTrue()
            .Because($"{simRun.Message} | {simTracker.Message}");
        var simTouch = simulator.Invoke("producer", simRun.InstanceId!, "Touch");
        await Assert.That(simTouch.Succeeded).IsTrue().Because(simTouch.Message ?? "");
        var simSeen = simulator.FindInstance("consumer", simTracker.InstanceId!)!.Properties["SeenAt"];
        var simDate = simSeen as DateTime? ?? throw new InvalidOperationException(
            $"seenAt was {simSeen?.GetType().Name ?? "null"}");
        await Assert.That(simDate.Ticks).IsEqualTo(expected.Ticks);
        await Assert.That(simDate.Kind).IsEqualTo(DateTimeKind.Utc);

        const string probe = """
            using System;
            using System.Linq;
            using System.Reflection;
            using System.Threading;
            using System.Threading.Tasks;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Storage;
            using Consumer;

            namespace SubscriptionTemporalProbe;
            public static class Probe
            {
                private static object Construct(Type type, object primary, params object[] deps)
                {
                    foreach (var ctor in type.GetConstructors().OrderByDescending(c => c.GetParameters().Length))
                    {
                        var parameters = ctor.GetParameters();
                        var args = new object?[parameters.Length];
                        var ok = true;
                        for (var index = 0; index < parameters.Length; index++)
                        {
                            var parameter = parameters[index];
                            if (parameter.ParameterType.IsInstanceOfType(primary))
                            {
                                args[index] = primary;
                                continue;
                            }
                            var dependency = deps.FirstOrDefault(candidate => parameter.ParameterType.IsInstanceOfType(candidate));
                            if (dependency is not null)
                            {
                                args[index] = dependency;
                                continue;
                            }
                            if (parameter.HasDefaultValue)
                            {
                                args[index] = parameter.DefaultValue;
                                continue;
                            }
                            ok = false;
                            break;
                        }
                        if (ok)
                            return ctor.Invoke(args);
                    }
                    throw new InvalidOperationException("No usable constructor for " + type.FullName);
                }

                public static async Task<string> Run(DateTime input)
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(connection).Options;
                    using (var setup = new ConsumerDbContext(consumerOptions))
                        setup.Database.EnsureCreated();
                    using (var seed = new ConsumerDbContext(consumerOptions))
                    {
                        var create = typeof(TrackerActions).GetMethods().Single(method => method.Name == "CreateAsync");
                        var createArgs = create.GetParameters().Select(parameter => parameter.Name switch
                        {
                            "id" => (object)"t1",
                            "seenAt" => new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                            "runId" => "r1",
                            _ => parameter.HasDefaultValue ? parameter.DefaultValue : throw new InvalidOperationException("No value for " + parameter.Name),
                        }).ToArray();
                        var task = (Task)create.Invoke(new TrackerActions(seed), createArgs)!;
                        await task.ConfigureAwait(false);
                        var tracker = task.GetType().GetProperty("Result")!.GetValue(task)!;
                        var success = (bool)tracker.GetType().GetProperty("IsSuccess")!.GetValue(tracker)!;
                        if (!success) return "seed failed: " + tracker.GetType().GetProperty("ErrorMessage")?.GetValue(tracker);
                    }

                    var assembly = typeof(Tracker).Assembly;
                    var adapterType = assembly.GetTypes().Single(type =>
                        type.Namespace == "Poly.Generated.Host"
                        && type.Name.EndsWith("SubscriberAdapter", StringComparison.Ordinal));
                    var adapter = Construct(adapterType, consumerOptions);
                    var handle = adapterType.GetMethods().Single(method =>
                        method.Name == "HandleAsync" && method.GetParameters().Length >= 4);
                    using (var db = new ConsumerDbContext(consumerOptions))
                    {
                        using var transaction = db.Database.BeginTransaction();
                        using var scope = Poly.Runtime.WorkspaceTransactionScope.Enter(transaction.GetDbTransaction());
                        using var dbScope = Poly.Runtime.WorkspaceDbContextScope.Enter(db);
                        var result = await (Task<Poly.Runtime.DomainResult>)handle.Invoke(
                            adapter, new object?[] { "r1", 1L, input, CancellationToken.None })!;
                        if (!result.IsSuccess)
                            return "handle failed: " + result.Error?.Kind + " " + result.ErrorMessage;
                        transaction.Commit();
                    }
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        var row = verify.Trackers.Single();
                        if (row.SeenAt.Kind != DateTimeKind.Utc)
                            return "kind=" + row.SeenAt.Kind;
                        return row.SeenAt.Ticks.ToString() + "|" + row.SeenAt.Kind;
                    }
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        var run = assembly.GetType("SubscriptionTemporalProbe.Probe")!
            .GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
        var task = (Task<string>)run.Invoke(null, [input])!;
        var actual = await task;
        await Assert.That(actual).IsEqualTo($"{expected.Ticks}|{DateTimeKind.Utc}");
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
