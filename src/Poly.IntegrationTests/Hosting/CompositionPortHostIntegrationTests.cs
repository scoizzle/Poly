using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// Slice 7b (#1826 / #1868): a modeled in-process port operation is served by the generated
/// composition host, binds its path/body, validates modeled request constraints, calls the
/// embedding host's DI-registered port implementation and maps failures to ProblemDetails.
/// </summary>
[ParallelLimiter<ChildProcessTestLimit>]
public sealed class CompositionPortHostIntegrationTests {
    private const string Bff = """
        domain Bff
        uses http

        CheckRequest: public value {
          text: Text length(1, 20)
          count: Number range(0, 5)
        }

        CheckResult: public value {
          ok: Boolean
          domainName: Text
        }

        PolyEngine: public port {
          Check: POST "/api/engine/check" (request: CheckRequest) -> CheckResult
          GetCheck: POST "/api/projects/{projectId}/check" (projectId: Text, request: CheckRequest) -> CheckResult
        }
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_ModeledEnginePort_BindsValidatesCallsDiPortAndMapsFailure(
        CancellationToken cancellationToken) {
        _ = cancellationToken;
        var directory = HostingTestSupport.TempDir();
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
        using System.Net;
        using System.Net.Http;
        using System.Net.Http.Json;
        using System.Net.Sockets;
        using System.Text.Json;
        using System.Threading;
        using System.Threading.Tasks;
        using Bff;
        using Microsoft.Extensions.DependencyInjection;
        using Microsoft.Extensions.Logging;
        using Poly.Generated.Host;
        using Poly.Runtime;

        internal sealed class StubEngine : IPolyEnginePort {
            public Task<DomainResult<CheckResult>> CheckAsync(
                CheckRequest request, CancellationToken ct = default) =>
                Task.FromResult(request.Text == "fail"
                    ? DomainResult<CheckResult>.Failure(DomainFailure.Policy(
                        "Engine rejected the request.", "Bff.PolyEngine.Check", null, "Bff.Engine.Rejected"))
                    : DomainResult<CheckResult>.Success(new CheckResult {
                        Ok = true,
                        DomainName = "Check:" + request.Text,
                    }));

            public Task<DomainResult<CheckResult>> GetCheckAsync(
                string projectId, CheckRequest request, CancellationToken ct = default) =>
                Task.FromResult(DomainResult<CheckResult>.Success(new CheckResult {
                    Ok = true,
                    DomainName = projectId + ":" + request.Text,
                }));
        }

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

            private static async Task<JsonDocument> ProblemAsync(HttpResponseMessage response, int expectedStatus, string expectedCode) {
                var body = await response.Content.ReadAsStringAsync();
                Check((int)response.StatusCode == expectedStatus,
                    $"Expected {(expectedStatus)} Problem, got {(int)response.StatusCode}: {body}");
                Check(response.Content.Headers.ContentType?.MediaType == "application/problem+json",
                    $"Expected application/problem+json, got '{response.Content.Headers.ContentType?.MediaType}'.");
                var json = JsonDocument.Parse(body);
                Check(JsonString(json.RootElement, "code") == expectedCode,
                    $"Expected Problem code '{expectedCode}', got body {body}");
                return json;
            }

            private static async Task Main(string[] args) {
                var baseUrl = "http://127.0.0.1:" + FreePort();
                var app = CompositionHost.Build(
                    ["--urls", baseUrl],
                    services => {
                        services.AddLogging(logging => logging.ClearProviders());
                        services.AddSingleton<IPolyEnginePort, StubEngine>();
                    });
                try {
                    await app.StartAsync();
                    using var client = new HttpClient {
                        BaseAddress = new Uri(baseUrl),
                        Timeout = TimeSpan.FromSeconds(10),
                    };

                    using (var response = await client.PostAsJsonAsync("/api/engine/check", new { text = "hello", count = 2 })) {
                        var body = await response.Content.ReadAsStringAsync();
                        Check(response.StatusCode == HttpStatusCode.OK,
                            $"POST port returned {(int)response.StatusCode}: {body}");
                        using var json = JsonDocument.Parse(body);
                        Check(JsonString(json.RootElement, "ok") == "True", body);
                        Check(JsonString(json.RootElement, "domainName") == "Check:hello", body);
                    }

                    using (var response = await client.PostAsJsonAsync(
                        "/api/projects/proj_7/check", new { text = "world", count = 0 })) {
                        var body = await response.Content.ReadAsStringAsync();
                        Check(response.StatusCode == HttpStatusCode.OK,
                            $"POST path port returned {(int)response.StatusCode}: {body}");
                        using var json = JsonDocument.Parse(body);
                        Check(JsonString(json.RootElement, "domainName") == "proj_7:world", body);
                    }

                    using (var response = await client.PostAsJsonAsync(
                        "/api/engine/check", new { text = new string('x', 21), count = 2 })) {
                        using var problem = await ProblemAsync(response, 400, "Bff.PolyEngine.Check.text.Length");
                    }

                    using (var response = await client.PostAsync(
                        "/api/engine/check", new System.Net.Http.StringContent("", System.Text.Encoding.UTF8, "application/json"))) {
                        using var problem = await ProblemAsync(response, 400, "Bff.PolyEngine.Check.Required");
                    }

                    using (var response = await client.PostAsJsonAsync(
                        "/api/engine/check", new { text = "hello", count = 9 })) {
                        using var problem = await ProblemAsync(response, 400, "Bff.PolyEngine.Check.count.Range");
                    }

                    using (var response = await client.PostAsJsonAsync(
                        "/api/engine/check", new { text = "fail", count = 1 })) {
                        using var problem = await ProblemAsync(response, 422, "Bff.Engine.Rejected");
                    }

                    await app.StopAsync();
                }
                finally {
                    await app.DisposeAsync();
                }

                var fallbackUrl = "http://127.0.0.1:" + FreePort();
                var fallback = CompositionHost.Build(
                    ["--urls", fallbackUrl],
                    services => services.AddLogging(logging => logging.ClearProviders()));
                try {
                    await fallback.StartAsync();
                    using var client = new HttpClient {
                        BaseAddress = new Uri(fallbackUrl),
                        Timeout = TimeSpan.FromSeconds(10),
                    };
                    using var response = await client.PostAsJsonAsync(
                        "/api/engine/check", new { text = "hello", count = 1 });
                    using var problem = await ProblemAsync(response, 500, "Bff.PolyEngine.Check.MissingHandler");
                    await fallback.StopAsync();
                }
                finally {
                    await fallback.DisposeAsync();
                }

                Console.WriteLine("ok");
            }
        }
        """;
}
