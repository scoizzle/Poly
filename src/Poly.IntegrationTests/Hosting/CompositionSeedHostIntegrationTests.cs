using Poly.Extensions.Storage;
using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// Slice 7c (#1826 / #1868): a generated composition host creates the schema, seeds modeled
/// records in dependency order, serves the seeded view, and a second boot on the same database
/// is an idempotent no-op (no duplicate rows, existing edits untouched).
/// </summary>
[ParallelLimiter<ChildProcessTestLimit>]
public sealed class CompositionSeedHostIntegrationTests {
    private const string Authoring = """
        domain Authoring
        uses sqlite

        Tenant: internal entity key(Alias) {
          Alias: Text unique length(1, 64)
          Name: Text length(1, 128)
        }

        Project: internal entity key(Alias) {
          Alias: Text unique length(1, 64)
          Name: Text
          tenant: Tenant
        }

        seed Westline {
          Tenant natural Alias {
            Alias: "westline"
            Name: "Westline Fuel"
          }
          Project natural Alias {
            tenant: Tenant("westline")
            Alias: "proj_demo"
            Name: "Westline BFF"
          }
        }
        """;

    private const string Bff = """
        domain Bff
        uses authoring
        uses http

        TenantView: public view (tenantAlias: Tenant.Alias) {
          route GET "/api/tenants/{tenantAlias}"
          tenant: Tenant where Alias == tenantAlias
          alias: tenant.Alias
          name: tenant.Name
        }
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_ModeledSeed_SeedsTwiceIdempotentlyAndServesView(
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
        using System.IO;
        using System.Linq;
        using System.Net;
        using System.Net.Http;
        using System.Net.Sockets;
        using System.Text.Json;
        using System.Threading.Tasks;
        using Authoring;
        using Microsoft.EntityFrameworkCore;
        using Microsoft.Extensions.DependencyInjection;
        using Microsoft.Extensions.Logging;
        using Poly.Generated.Host;

        internal static class Program {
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

            private static DbContextOptions<AuthoringDbContext> Options(string connectionString) =>
                new DbContextOptionsBuilder<AuthoringDbContext>().UseSqlite(connectionString).Options;

            private static async Task<(int Tenants, int Projects)> CountsAsync(string connectionString) {
                var options = Options(connectionString);
                await using var db = new AuthoringDbContext(options);
                return (await db.Tenants.CountAsync(), await db.Projects.CountAsync());
            }

            private static async Task<string> StartAndGetTenantAsync(string connectionString, string expectedName) {
                var baseUrl = "http://127.0.0.1:" + FreePort();
                var app = CompositionHost.Build(
                    ["--urls", baseUrl],
                    services => services.AddLogging(logging => logging.ClearProviders()));
                try {
                    await app.StartAsync();
                    using var client = new HttpClient {
                        BaseAddress = new Uri(baseUrl),
                        Timeout = TimeSpan.FromSeconds(10),
                    };
                    using var response = await client.GetAsync("/api/tenants/westline");
                    var body = await response.Content.ReadAsStringAsync();
                    Check(response.StatusCode == HttpStatusCode.OK,
                        $"GET seeded view returned {(int)response.StatusCode}: {body}");
                    using var json = JsonDocument.Parse(body);
                    Check(JsonString(json.RootElement, "alias") == "westline", body);
                    Check(JsonString(json.RootElement, "name") == expectedName,
                        $"Expected seeded tenant name '{expectedName}', got body {body}");
                    var counts = await CountsAsync(connectionString);
                    Check(counts == (1, 1), $"Expected one tenant and one project, got {counts}.");
                    await app.StopAsync();
                    return baseUrl;
                }
                finally {
                    await app.DisposeAsync();
                }
            }

            private static async Task Main(string[] args) {
                var directory = Path.Combine(Path.GetTempPath(), "polyws_seed_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                try {
                    var dbPath = Path.Combine(directory, "authoring.sqlite");
                    var connectionString = "Data Source=" + dbPath;
                    Environment.SetEnvironmentVariable("ConnectionStrings__Authoring", connectionString);

                    await StartAndGetTenantAsync(connectionString, "Westline Fuel");
                    await using (var db = new AuthoringDbContext(Options(connectionString))) {
                        var schemaId = await db.Database
                            .SqlQueryRaw<int>("SELECT user_version AS Value FROM pragma_user_version")
                            .SingleAsync();
                        Check(schemaId > 0, "Seed schema creation did not stamp a SQLite schema id.");
                    }

                    // Mutate the seeded row so a second boot proves it neither duplicates nor overwrites.
                    await using (var db = new AuthoringDbContext(Options(connectionString))) {
                        var tenant = await db.Tenants.SingleAsync(row => row.Alias == "westline");
                        db.Entry(tenant).Property("Name").CurrentValue = "Edited Tenant";
                        await db.SaveChangesAsync();
                    }

                    var secondUrl = "http://127.0.0.1:" + FreePort();
                    var second = CompositionHost.Build(
                        ["--urls", secondUrl],
                        services => services.AddLogging(logging => logging.ClearProviders()));
                    try {
                        await second.StartAsync();
                        // Invoke the modeled seed operation again on the running host: still a no-op.
                        await CompositionSeeding.SeedAsync(second.Services);
                        var counts = await CountsAsync(connectionString);
                        Check(counts == (1, 1), $"Second seed run duplicated rows: {counts}.");
                        using var client = new HttpClient {
                            BaseAddress = new Uri(secondUrl),
                            Timeout = TimeSpan.FromSeconds(10),
                        };
                        using var response = await client.GetAsync("/api/tenants/westline");
                        var body = await response.Content.ReadAsStringAsync();
                        Check(response.StatusCode == HttpStatusCode.OK,
                            $"GET edited view returned {(int)response.StatusCode}: {body}");
                        using var json = JsonDocument.Parse(body);
                        Check(JsonString(json.RootElement, "name") == "Edited Tenant",
                            $"Seed overwrote an existing row instead of no-op: {body}");
                        await second.StopAsync();
                    }
                    finally {
                        await second.DisposeAsync();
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
