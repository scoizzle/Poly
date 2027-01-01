using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// A non-persistent composition domain's generated composition entry runs one shared transaction
/// across cross-domain writes and rolls back atomically when a later producer action fails.
/// </summary>
[NotInParallel("ChildProcessSlots")]
public sealed class CompositionDomainIntegrationTests {
    private const string Authoring = """
        domain Authoring
        uses sqlite

        Document: internal entity key(Id) {
          Id: Text
          Count: Number default(0)
          Empty: policy { Count < 1 }
          First: internal action { assign Count to Count + 1 }
          Second: internal action require Empty { assign Count to Count + 1 }
        }
        """;

    private const string Bff = """
        domain Bff
        uses authoring

        Ops: public entity {
          Run: public action (d: DocumentRef) {
            invoke d.First
            invoke d.Second
          }
          FirstOnly: public action (d: DocumentRef) {
            invoke d.First
          }
        }
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_GeneratedComposition_RollsBackAtomicFailureAndCommitsSuccess(
        CancellationToken cancellationToken) {
        _ = cancellationToken;
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "authoring.poly"), Authoring);
        await File.WriteAllTextAsync(Path.Combine(directory, "bff.poly"), Bff);
        var output = Path.Combine(directory, "out");

        var build = await PolyProcess.BuildAsync(directory, output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);

        var solutionBuild = await PolyProcess.RunAsync(new ChildSpec("build",
            [Path.Combine(output, "PolyWorkspace.slnx"), "-warnaserror", "-nodeReuse:false", "-p:UseSharedCompilation=false"]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
        var solutionLog = solutionBuild.Stdout + solutionBuild.Stderr;
        await Assert.That(solutionBuild.ExitCode).IsEqualTo(0).Because(solutionLog);
        await Assert.That(solutionLog.Contains(": warning ", StringComparison.OrdinalIgnoreCase)).IsFalse().Because(solutionLog);

        var harness = Path.Combine(directory, "Harness");
        Directory.CreateDirectory(harness);
        await File.WriteAllTextAsync(Path.Combine(harness, "Harness.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>disable</ImplicitUsings>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../out/Host/Host.csproj" />
                <PackageReference Include="Microsoft.EntityFrameworkCore.Sqlite" Version="11.0.1" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(harness, "Program.cs"), ProgramSource);

        var run = await PolyProcess.RunAsync(new ChildSpec("run",
            ["--project", Path.Combine(harness, "Harness.csproj"), "-nodeReuse:false", "--property:UseSharedCompilation=false"]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stdout + run.Stderr);
        await Assert.That(run.Stdout.Trim()).IsEqualTo("ok");
    }

    private const string ProgramSource = """
        using System;
        using System.IO;
        using System.Linq;
        using System.Threading.Tasks;
        using Authoring;
        using Microsoft.Data.Sqlite;
        using Microsoft.EntityFrameworkCore;
        using Poly.Generated.Authoring;
        using Poly.Generated.Host;
        using Poly.Runtime;

        internal static class Program {
            private static T Must<T>(DomainResult<T> result) =>
                result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

            private static void ExecuteScript(SqliteConnection connection, string script) {
                using var command = connection.CreateCommand();
                command.CommandText = script;
                command.ExecuteNonQuery();
            }

            private static void Check(bool condition, string message) {
                if (!condition)
                    throw new Exception(message);
            }

            private static async Task Main() {
                var directory = Path.Combine(Path.GetTempPath(), "polyws_composition_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                try {
                    var connectionString = "Data Source=" + Path.Combine(directory, "authoring.sqlite");
                    var authoringOptions = new DbContextOptionsBuilder<AuthoringDbContext>().UseSqlite(connectionString).Options;
                    using (var connection = new SqliteConnection(connectionString)) {
                        connection.Open();
                        using (var authoring = new AuthoringDbContext(authoringOptions))
                            ExecuteScript(connection, authoring.Database.GenerateCreateScript());
                    }
                    using (var db = new AuthoringDbContext(authoringOptions)) {
                        db.Set<Document>().Add(Must(Document.Create(id: "doc_1")));
                        db.SaveChanges();
                    }

                    var composition = new BffComposition(() => new AuthoringDbContext(authoringOptions));
                    var reference = new DocumentRef { Id = "doc_1" };

                    var failed = await composition.RunAsync(reference);
                    Check(!failed.IsSuccess && failed.Error?.Kind == DomainFailureKind.Policy,
                        $"RunAsync did not fail with Policy: ok={failed.IsSuccess} kind={failed.Error?.Kind}");
                    using (var db = new AuthoringDbContext(authoringOptions)) {
                        var count = db.Set<Document>().Single(row => row.Id == "doc_1").Count;
                        Check(count == 0, $"RunAsync did not roll back atomically: Count={count}");
                    }

                    var firstOnly = await composition.FirstOnlyAsync(reference);
                    Check(firstOnly.IsSuccess, "FirstOnlyAsync failed: " + firstOnly.ErrorMessage);
                    using (var db = new AuthoringDbContext(authoringOptions)) {
                        var count = db.Set<Document>().Single(row => row.Id == "doc_1").Count;
                        Check(count == 1, $"FirstOnlyAsync did not commit: Count={count}");
                    }

                    Console.WriteLine("ok");
                }
                finally {
                    try { Directory.Delete(directory, recursive: true); }
                    catch (IOException) { }
                }
            }
        }
        """;
}
