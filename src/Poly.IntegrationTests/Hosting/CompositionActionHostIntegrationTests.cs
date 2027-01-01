using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// A built composition domain exposes a PUT action with a value request and view response. The
/// generated Host writes across two producer domains in one shared transaction, returns the view
/// projection on success, and rolls both producer writes back when a later owning-domain policy
/// fails.
/// </summary>
[ParallelLimiter<ChildProcessTestLimit>]
public sealed class CompositionActionHostIntegrationTests {
    private const string Authoring = """
        domain Authoring
        uses sqlite
        uses http

        Document: public entity key(Id) {
          Id: Text
          Title: Text
          Tick: Number default(0)
          Rename: public action (title: Text) { assign Title to title }
        }
        """;

    private const string Zeta = """
        domain Zeta
        uses sqlite

        Counter: internal entity key(Id) {
          Id: Text
          Total: Number default(0)
          Empty: policy { Total < 1 }
          Bump: internal action { assign Total to Total + 1 }
          Blocked: internal action require Empty { assign Total to Total + 1 }
        }
        """;

    private const string Bff = """
        domain Bff
        uses authoring
        uses zeta
        uses http

        DraftView: public view (docId: Document.Id) {
          route GET "/api/documents/{docId}/draft"
          notFoundNull "bff.draft_not_found"
          document: Document where Id == docId
          id: document.Id
          title: document.Title
        }

        SaveRequest: public value {
          text: Document.Title
        }

        Ops: public entity {
          doc: Document
          counter: Counter
          Save: public action (request: SaveRequest) -> DraftView {
            route PUT "/api/documents/{docId}/counters/{counterId}/save"
            invoke doc.Rename(title: request.text)
            invoke counter.Bump
          }
          SaveBlocked: public action (request: SaveRequest) -> DraftView {
            route PUT "/api/documents/{docId}/counters/{counterId}/blocked"
            failure Zeta.Counter.Blocked.Empty status 409 alias "bff.empty"
            invoke doc.Rename(title: request.text)
            invoke counter.Blocked
          }
          GhostSave: public action -> DraftView {
            route PUT "/api/documents/{docId}/counters/{counterId}/ghost"
            invoke counter.Bump
          }
        }
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_GeneratedActionRoute_WritesAcrossDomainsInOneTransactionAndRollsBackOnFailure(
        CancellationToken cancellationToken) {
        _ = cancellationToken;
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "authoring.poly"), Authoring);
        await File.WriteAllTextAsync(Path.Combine(directory, "zeta.poly"), Zeta);
        await File.WriteAllTextAsync(Path.Combine(directory, "bff.poly"), Bff);
        var output = Path.Combine(directory, "out");

        var build = await PolyProcess.BuildAsync(directory, output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);

        var solutionBuild = await PolyProcess.RunAsync(new ChildSpec("build",
            [Path.Combine(output, "PolyWorkspace.slnx"), "-warnaserror", .. PolyProcess.IsolatedBuildSwitches]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
        var solutionLog = solutionBuild.Stdout + solutionBuild.Stderr;
        await Assert.That(solutionBuild.ExitCode).IsEqualTo(0).Because(solutionLog);
        await Assert.That(solutionLog.Contains(": warning ", StringComparison.OrdinalIgnoreCase)).IsFalse().Because(solutionLog);

        var hostDll = Directory.EnumerateFiles(Path.Combine(output, "Host", "bin"), "Host.dll", SearchOption.AllDirectories)
            .SingleOrDefault();
        await Assert.That(hostDll).IsNotNull().Because("the built Host project must produce Host.dll");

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
            ["--project", Path.Combine(harness, "Harness.csproj"), .. PolyProcess.IsolatedRunSwitches, "--", hostDll!]) {
            Env = PolyProcess.Children.Env(new Dictionary<string, string?> {
                ["HARNESS_DOTNET"] = PackOracle.LauncherPath(),
            }),
            Timeout = TimeSpan.FromMinutes(4),
        });
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stdout + run.Stderr);
        await Assert.That(run.Stdout.Trim()).IsEqualTo("ok");
    }

    private const string ProgramSource = """
        using System;
        using System.Diagnostics;
        using System.IO;
        using System.Linq;
        using System.Net;
        using System.Net.Http;
        using System.Net.Http.Json;
        using System.Net.Sockets;
        using System.Text.Json;
        using System.Threading.Tasks;
        using Authoring;
        using Microsoft.Data.Sqlite;
        using Microsoft.EntityFrameworkCore;
        using Poly.Generated.Authoring;
        using Poly.Generated.Zeta;
        using Poly.Runtime;
        using Zeta;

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

            private static int FreePort() {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                listener.Stop();
                return port;
            }

            private static string? JsonString(JsonElement root, string propertyName) {
                foreach (var property in root.EnumerateObject()) {
                    if (!string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    return property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString()
                        : property.Value.ToString();
                }
                return null;
            }

            private static async Task StopAsync(Process process) {
                if (process.HasExited)
                    return;
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }

            private static async Task Main(string[] args) {
                var hostDll = args[0];
                var dotnet = Environment.GetEnvironmentVariable("HARNESS_DOTNET") ?? "dotnet";
                var directory = Path.Combine(Path.GetTempPath(), "polyws_action_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                Process? host = null;
                Task<string>? stdout = null;
                Task<string>? stderr = null;
                try {
                    var dbPath = Path.Combine(directory, "shared.sqlite");
                    var connectionString = "Data Source=" + dbPath;
                    var authoringOptions = new DbContextOptionsBuilder<AuthoringDbContext>().UseSqlite(connectionString).Options;
                    var zetaOptions = new DbContextOptionsBuilder<ZetaDbContext>().UseSqlite(connectionString).Options;
                    using (var connection = new SqliteConnection(connectionString)) {
                        connection.Open();
                        using (var authoring = new AuthoringDbContext(authoringOptions))
                            ExecuteScript(connection, authoring.Database.GenerateCreateScript());
                        using (var zeta = new ZetaDbContext(zetaOptions))
                            ExecuteScript(connection, zeta.Database.GenerateCreateScript());
                    }
                    using (var db = new AuthoringDbContext(authoringOptions)) {
                        db.Set<Document>().Add(Must(Document.Create(id: "doc_1", title: "Draft One")));
                        db.SaveChanges();
                    }
                    using (var db = new ZetaDbContext(zetaOptions)) {
                        db.Set<Counter>().Add(Must(Counter.Create(id: "c_ok")));
                        db.Set<Counter>().Add(Must(Counter.Create(id: "c_blocked")));
                        db.SaveChanges();
                    }
                    using (var db = new ZetaDbContext(zetaOptions)) {
                        var blocked = db.Set<Counter>().Single(row => row.Id == "c_blocked");
                        blocked.Bump();
                        db.SaveChanges();
                    }

                    var port = FreePort();
                    var baseUrl = "http://127.0.0.1:" + port;
                    var info = new ProcessStartInfo(dotnet) {
                        WorkingDirectory = Path.GetDirectoryName(hostDll)!,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        RedirectStandardInput = false,
                    };
                    info.ArgumentList.Add(hostDll);
                    info.Environment["ASPNETCORE_URLS"] = baseUrl;
                    info.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
                    info.Environment["ConnectionStrings__Authoring"] = connectionString;
                    info.Environment["ConnectionStrings__Zeta"] = connectionString;
                    info.Environment["DOTNET_gcServer"] = "0";
                    host = Process.Start(info) ?? throw new Exception("Could not start generated Host.");
                    stdout = host.StandardOutput.ReadToEndAsync();
                    stderr = host.StandardError.ReadToEndAsync();

                    using var client = new HttpClient {
                        BaseAddress = new Uri(baseUrl),
                        Timeout = TimeSpan.FromSeconds(10),
                    };
                    var deadline = DateTime.UtcNow.AddSeconds(30);
                    var ready = false;
                    while (DateTime.UtcNow < deadline && !ready) {
                        if (host.HasExited) {
                            var logs = await stdout + await stderr;
                            throw new Exception($"Generated Host exited with {host.ExitCode} before listening.\n{logs}");
                        }
                        try {
                            using var probe = await client.GetAsync("/api/documents/doc_1/draft");
                            ready = true;
                        }
                        catch (HttpRequestException) {
                            await Task.Delay(150);
                        }
                        catch (TaskCanceledException) {
                            await Task.Delay(150);
                        }
                    }
                    if (!ready) {
                        await StopAsync(host);
                        var logs = await stdout + await stderr;
                        throw new TimeoutException("Generated Host did not listen within 30 seconds.\n" + logs);
                    }

                    // Success: one shared transaction writes both producer domains, then returns the view.
                    using (var success = await client.PutAsJsonAsync(
                        "/api/documents/doc_1/counters/c_ok/save", new { text = "Updated" })) {
                        Check(success.StatusCode == HttpStatusCode.OK,
                            $"PUT save returned {(int)success.StatusCode}, expected 200");
                        var body = await success.Content.ReadAsStringAsync();
                        using var json = JsonDocument.Parse(body);
                        Check(JsonString(json.RootElement, "id") == "doc_1",
                            $"Expected view id doc_1, got body {body}");
                        Check(JsonString(json.RootElement, "title") == "Updated",
                            $"Expected updated view title, got body {body}");
                    }
                    using (var db = new AuthoringDbContext(authoringOptions)) {
                        var title = db.Set<Document>().Single(row => row.Id == "doc_1").Title;
                        Check(title == "Updated", $"Expected committed title Updated, got '{title}'");
                    }
                    using (var db = new ZetaDbContext(zetaOptions)) {
                        var total = db.Set<Counter>().Single(row => row.Id == "c_ok").Total;
                        Check(total == 1, $"Expected committed counter total 1, got {total}");
                    }

                    // Failure: the second owning-domain action rejects the write; both domains roll back.
                    using (var failure = await client.PutAsJsonAsync(
                        "/api/documents/doc_1/counters/c_blocked/blocked", new { text = "Should Roll Back" })) {
                        Check(failure.StatusCode == HttpStatusCode.Conflict,
                            $"PUT blocked returned {(int)failure.StatusCode}, expected modeled override 409");
                        var body = await failure.Content.ReadAsStringAsync();
                        using var problem = JsonDocument.Parse(body);
                        Check(JsonString(problem.RootElement, "code") == "Zeta.Counter.Blocked.Empty",
                            $"Expected canonical failure code Zeta.Counter.Blocked.Empty, got body {body}");
                        Check(JsonString(problem.RootElement, "alias") == "bff.empty",
                            $"Expected alias bff.empty, got body {body}");
                    }

                    // Not-found view: canonical model-derived code plus the declared bff.* alias.
                    using (var missingView = await client.GetAsync("/api/documents/doc_missing/draft")) {
                        Check(missingView.StatusCode == HttpStatusCode.NotFound,
                            $"GET missing view returned {(int)missingView.StatusCode}, expected 404");
                        var body = await missingView.Content.ReadAsStringAsync();
                        using var problem = JsonDocument.Parse(body);
                        Check(JsonString(problem.RootElement, "code") == "Bff.DraftView.NotFound",
                            $"Expected canonical view code Bff.DraftView.NotFound, got body {body}");
                        Check(JsonString(problem.RootElement, "alias") == "bff.draft_not_found",
                            $"Expected alias bff.draft_not_found, got body {body}");
                    }

                    // #1900: the write succeeds but the response view source is missing; the view
                    // check runs inside the shared transaction so the write rolls back and the
                    // response is the view's modeled 404 Problem.
                    using (var ghost = await client.PutAsync(
                        "/api/documents/doc_missing/counters/c_ok/ghost", content: null)) {
                        Check(ghost.StatusCode == HttpStatusCode.NotFound,
                            $"PUT ghost returned {(int)ghost.StatusCode}, expected 404");
                        var body = await ghost.Content.ReadAsStringAsync();
                        using var problem = JsonDocument.Parse(body);
                        Check(JsonString(problem.RootElement, "code") == "Bff.DraftView.NotFound",
                            $"Expected canonical view code Bff.DraftView.NotFound, got body {body}");
                        Check(JsonString(problem.RootElement, "alias") == "bff.draft_not_found",
                            $"Expected alias bff.draft_not_found, got body {body}");
                    }
                    using (var db = new ZetaDbContext(zetaOptions)) {
                        var total = db.Set<Counter>().Single(row => row.Id == "c_ok").Total;
                        Check(total == 1, $"Missing response view did not roll back the write: total={total}");
                    }
                    using (var db = new AuthoringDbContext(authoringOptions)) {
                        var title = db.Set<Document>().Single(row => row.Id == "doc_1").Title;
                        Check(title == "Updated", $"Failed composition write was not rolled back: title='{title}'");
                    }
                    using (var db = new ZetaDbContext(zetaOptions)) {
                        var total = db.Set<Counter>().Single(row => row.Id == "c_blocked").Total;
                        Check(total == 1, $"Failed composition write changed the second producer: total={total}");
                    }

                    Console.WriteLine("ok");
                }
                finally {
                    if (host is not null) {
                        try {
                            await StopAsync(host);
                        }
                        catch {
                        }
                        try {
                            if (stdout is not null && stderr is not null)
                                await Task.WhenAll(stdout, stderr);
                        }
                        catch {
                        }
                        host.Dispose();
                    }
                    try {
                        Directory.Delete(directory, recursive: true);
                    }
                    catch (IOException) {
                    }
                }
            }
        }
        """;
}
