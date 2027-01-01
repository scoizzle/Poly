using Poly.Extensions.Storage;
using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// Slice 7a (#1826 / #1868): the generated composition host exposes one boot/DI seam
/// (<c>CompositionHost.Build</c>), lets the embedding host register services, and serves a view,
/// an action and shared ProblemDetails responses from that host.
/// </summary>
[ParallelLimiter<ChildProcessTestLimit>]
public sealed class CompositionHostBootIntegrationTests {
    private const string Authoring = """
        domain Authoring
        uses sqlite
        uses http

        Document: public entity key(Id) {
          Id: Text
          Title: Text
          Writable: policy { Title != "blocked" }
          Rename: public action (title: Text) { assign Title to title }
          Blocked: public action require Writable { assign Title to Title }
        }
        """;

    private const string Bff = """
        domain Bff
        uses authoring
        uses http

        DocumentView: public view (docId: Document.Id) {
          route GET "/api/documents/{docId}"
          notFoundNull "bff.not_found"
          document: Document where Id == docId
          id: document.Id
          title: document.Title
        }

        RenameRequest: public value {
          title: Document.Title
        }

        Ops: public entity {
          doc: Document
          Rename: public action (request: RenameRequest) -> DocumentView {
            route PUT "/api/documents/{docId}/title"
            invoke doc.Rename(title: request.title)
          }
          Blocked: public action -> DocumentView {
            route PUT "/api/documents/{docId}/blocked"
            failure Authoring.Document.Blocked.Writable status 409 alias "bff.blocked"
            invoke doc.Blocked
          }
        }
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_CompositionHostBootSeam_ServesViewActionAndProblemDetails(
        CancellationToken cancellationToken) {
        _ = cancellationToken;
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "authoring.poly"), Authoring);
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

        var harness = Path.Combine(directory, "Harness");
        Directory.CreateDirectory(harness);
        await File.WriteAllTextAsync(Path.Combine(harness, "Harness.csproj"), $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>disable</ImplicitUsings>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../out/Host/Host.csproj" />
                <PackageReference Include="Microsoft.EntityFrameworkCore.Sqlite" Version="{{PersistenceEmitLibrary.EntityFrameworkCoreVersion}}" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(harness, "Program.cs"), ProgramSource);

        var run = await PolyProcess.RunAsync(new ChildSpec("run",
            ["--project", Path.Combine(harness, "Harness.csproj"), .. PolyProcess.IsolatedRunSwitches]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stdout + run.Stderr);
        await Assert.That(run.Stdout.Trim()).IsEqualTo("ok");
    }

    private const string ProgramSource = """
        using System;
        using System.IO;
        using System.Net;
        using System.Net.Http;
        using System.Net.Http.Json;
        using System.Net.Sockets;
        using System.Text.Json;
        using System.Threading.Tasks;
        using Authoring;
        using Microsoft.Data.Sqlite;
        using Microsoft.EntityFrameworkCore;
        using Microsoft.Extensions.DependencyInjection;
        using Microsoft.Extensions.Logging;
        using Poly.Generated.Authoring;
        using Poly.Generated.Host;
        using Poly.Runtime;

        internal sealed record BootMarker(string Value);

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

            private static async Task Main(string[] args) {
                var directory = Path.Combine(Path.GetTempPath(), "polyws_boot_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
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
                        db.Set<Document>().Add(Must(Document.Create(id: "doc_1", title: "Draft One")));
                        db.Set<Document>().Add(Must(Document.Create(id: "doc_blocked", title: "blocked")));
                        db.SaveChanges();
                    }

                    Environment.SetEnvironmentVariable("ConnectionStrings__Authoring", connectionString);
                    var port = FreePort();
                    var baseUrl = "http://127.0.0.1:" + port;
                    var app = CompositionHost.Build(
                        ["--urls", baseUrl],
                        services => {
                            services.AddLogging(logging => logging.ClearProviders());
                            services.AddSingleton(new BootMarker("registered"));
                        });
                    try {
                        Check(app.Services.GetRequiredService<BootMarker>().Value == "registered",
                            "CompositionHost.Build did not run the embedding host's service registration hook.");
                        await app.StartAsync();

                        using var client = new HttpClient {
                            BaseAddress = new Uri(baseUrl),
                            Timeout = TimeSpan.FromSeconds(10),
                        };

                        using (var response = await client.GetAsync("/api/documents/doc_1")) {
                            var body = await response.Content.ReadAsStringAsync();
                            Check(response.StatusCode == HttpStatusCode.OK,
                                $"GET view returned {(int)response.StatusCode}: {body}");
                            using var json = JsonDocument.Parse(body);
                            Check(JsonString(json.RootElement, "id") == "doc_1", body);
                            Check(JsonString(json.RootElement, "title") == "Draft One", body);
                        }

                        using (var response = await client.GetAsync("/api/documents/missing")) {
                            var body = await response.Content.ReadAsStringAsync();
                            Check(response.StatusCode == HttpStatusCode.NotFound,
                                $"GET missing view returned {(int)response.StatusCode}: {body}");
                            Check(response.Content.Headers.ContentType?.MediaType == "application/problem+json",
                                $"Expected ProblemDetails content type, got '{response.Content.Headers.ContentType?.MediaType}'.");
                            using var json = JsonDocument.Parse(body);
                            Check(JsonString(json.RootElement, "code") == "Bff.DocumentView.NotFound", body);
                            Check(JsonString(json.RootElement, "alias") == "bff.not_found", body);
                        }

                        using (var response = await client.PutAsJsonAsync(
                            "/api/documents/doc_1/title", new { title = "Renamed" })) {
                            var body = await response.Content.ReadAsStringAsync();
                            Check(response.StatusCode == HttpStatusCode.OK,
                                $"PUT action returned {(int)response.StatusCode}: {body}");
                            using var json = JsonDocument.Parse(body);
                            Check(JsonString(json.RootElement, "title") == "Renamed", body);
                        }

                        using (var response = await client.PutAsync(
                            "/api/documents/doc_blocked/blocked", content: null)) {
                            var body = await response.Content.ReadAsStringAsync();
                            Check(response.StatusCode == HttpStatusCode.Conflict,
                                $"PUT blocked action returned {(int)response.StatusCode}: {body}");
                            Check(response.Content.Headers.ContentType?.MediaType == "application/problem+json",
                                $"Expected ProblemDetails content type, got '{response.Content.Headers.ContentType?.MediaType}'.");
                            using var json = JsonDocument.Parse(body);
                            Check(JsonString(json.RootElement, "code") == "Authoring.Document.Blocked.Writable", body);
                            Check(JsonString(json.RootElement, "alias") == "bff.blocked", body);
                        }

                        await app.StopAsync();
                    }
                    finally {
                        await app.DisposeAsync();
                    }

                    Console.WriteLine("ok");
                }
                finally {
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
