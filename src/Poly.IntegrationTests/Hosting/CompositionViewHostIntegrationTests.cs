using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// A built workspace with a named view over an SQLite producer compiles its generated Host and
/// serves the view route end to end: a present source projects the view DTO directly and a
/// missing source answers 404 Problem with the view's notFoundNull code.
/// </summary>
[NotInParallel("ChildProcessSlots")]
public sealed class CompositionViewHostIntegrationTests {
    private const string Authoring = """
        domain Authoring
        uses sqlite

        public entity Document key(Id) {
          Id: Text
          Title: Text
          Revision: Number
        }
        """;

    private const string Bff = """
        domain Bff
        uses authoring
        uses http

        public DocumentView: view (documentId: Document.Id) {
          route GET "/api/documents/{documentId}"
          notFoundNull "bff.draft_not_found"
          document: Document where Id == documentId
          id: document.Id
          title: document.Title
        }
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_GeneratedView_ProjectsDocumentAndReturnsNotFoundNull(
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
                <PackageReference Include="Microsoft.EntityFrameworkCore.Sqlite" Version="11.0.0" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(harness, "Program.cs"), ProgramSource);

        // Hold the second child slot while the harness runs so no concurrent PackOracle test can
        // recycle a child PID behind this host process; PolyProcess.RunAsync takes the other slot.
        await ChildProcessGate.AcquireAsync(CancellationToken.None);
        ProcessResult run;
        try {
            run = await PolyProcess.RunAsync(new ChildSpec("run",
                ["--project", Path.Combine(harness, "Harness.csproj"), "--", hostDll!]) {
                Env = PolyProcess.Children.Env(new Dictionary<string, string?> {
                    ["HARNESS_DOTNET"] = PackOracle.LauncherPath(),
                }),
                Timeout = TimeSpan.FromMinutes(4),
            });
        }
        finally {
            ChildProcessGate.Release();
        }
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stdout + run.Stderr);
        await Assert.That(run.Stdout.Trim()).IsEqualTo("ok");
    }

    private const string ProgramSource = """
        using System;
        using System.Diagnostics;
        using System.IO;
        using System.Net;
        using System.Net.Http;
        using System.Net.Sockets;
        using System.Text.Json;
        using System.Threading.Tasks;
        using Authoring;
        using Microsoft.Data.Sqlite;
        using Microsoft.EntityFrameworkCore;
        using Poly.Generated.Authoring;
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
                var directory = Path.Combine(Path.GetTempPath(), "polyws_view_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                Process? host = null;
                Task<string>? stdout = null;
                Task<string>? stderr = null;
                try {
                    var dbPath = Path.Combine(directory, "authoring.sqlite");
                    var connectionString = "Data Source=" + dbPath;
                    var options = new DbContextOptionsBuilder<AuthoringDbContext>().UseSqlite(connectionString).Options;
                    using (var connection = new SqliteConnection(connectionString)) {
                        connection.Open();
                        using var authoring = new AuthoringDbContext(options);
                        ExecuteScript(connection, authoring.Database.GenerateCreateScript());
                    }
                    using (var db = new AuthoringDbContext(options)) {
                        db.Set<Document>().Add(Must(Document.Create(id: "doc_1", title: "Draft One", revision: 1)));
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
                    info.Environment["DOTNET_gcServer"] = "0";
                    host = Process.Start(info) ?? throw new Exception("Could not start generated Host.");
                    stdout = host.StandardOutput.ReadToEndAsync();
                    stderr = host.StandardError.ReadToEndAsync();

                    using var client = new HttpClient {
                        BaseAddress = new Uri(baseUrl),
                        Timeout = TimeSpan.FromSeconds(10),
                    };
                    HttpResponseMessage? response = null;
                    var deadline = DateTime.UtcNow.AddSeconds(30);
                    while (DateTime.UtcNow < deadline && response is null) {
                        if (host.HasExited) {
                            var logs = await stdout + await stderr;
                            throw new Exception($"Generated Host exited with {host.ExitCode} before listening.\n{logs}");
                        }
                        try {
                            response = await client.GetAsync("/api/documents/doc_1");
                        }
                        catch (HttpRequestException) {
                            await Task.Delay(150);
                        }
                        catch (TaskCanceledException) {
                            await Task.Delay(150);
                        }
                    }
                    if (response is null) {
                        await StopAsync(host);
                        var logs = await stdout + await stderr;
                        throw new TimeoutException("Generated Host did not listen within 30 seconds.\n" + logs);
                    }

                    using (response) {
                        Check(response.StatusCode == HttpStatusCode.OK,
                            $"GET /api/documents/doc_1 returned {(int)response.StatusCode}, expected 200");
                        var body = await response.Content.ReadAsStringAsync();
                        using var json = JsonDocument.Parse(body);
                        Check(JsonString(json.RootElement, "id") == "doc_1",
                            $"Expected id doc_1, got body {body}");
                        Check(JsonString(json.RootElement, "title") == "Draft One",
                            $"Expected title 'Draft One', got body {body}");
                    }

                    using (var missing = await client.GetAsync("/api/documents/doc_missing")) {
                        Check(missing.StatusCode == HttpStatusCode.NotFound,
                            $"GET missing view returned {(int)missing.StatusCode}, expected 404");
                        var mediaType = missing.Content.Headers.ContentType?.MediaType;
                        Check(mediaType == "application/problem+json",
                            $"Expected application/problem+json, got '{mediaType}'");
                        var body = await missing.Content.ReadAsStringAsync();
                        using var problem = JsonDocument.Parse(body);
                        Check(JsonString(problem.RootElement, "status") == "404",
                            $"Expected problem status 404, got body {body}");
                        Check(JsonString(problem.RootElement, "code") == "bff.draft_not_found",
                            $"Expected problem code bff.draft_not_found, got body {body}");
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
