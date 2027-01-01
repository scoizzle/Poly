using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// A modeled realtime hub is generated into the composition Host. A raw SignalR client connects,
/// a committed composition write pushes the modeled notice, and a rolled-back write pushes nothing.
/// </summary>
[ParallelLimiter<ChildProcessTestLimit>]
public sealed class CompositionHubHostIntegrationTests {
    private const string Authoring = """
        domain Authoring
        uses sqlite
        uses http

        Document: public entity key(Id) {
          Id: Text
          Title: Text
          Revision: Number default(1)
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

        SaveRequest: public value {
          text: Document.Title
        }

        DraftView: public view (documentId: Document.Id) {
          route GET "/api/documents/{documentId}/draft"
          document: Document where Id == documentId
          id: document.Id
          revision: document.Revision
          title: document.Title
        }

        DocumentHub: public hub "/hubs/documents" {
          group document(documentId: Text)
          subscribe Subscribe(documentId: Text) on document(documentId)
          unsubscribe Unsubscribe(documentId: Text) on document(documentId)
          notice Changed(documentId: Text, revision: Number) on document(documentId) after Ops.Save
          presence PresenceEntry(documentId: Text, actorName: Text, proposing: Boolean) on document(documentId)
        }

        Ops: public entity {
          document: Document
          counter: Counter
          Save: public action (request: SaveRequest) -> DraftView {
            route PUT "/api/documents/{documentId}/counters/{counterId}/save"
            invoke document.Rename(title: request.text)
            invoke counter.Bump
          }
          SaveBlocked: public action (request: SaveRequest) -> DraftView {
            route PUT "/api/documents/{documentId}/counters/{counterId}/blocked"
            invoke document.Rename(title: request.text)
            invoke counter.Blocked
          }
        }
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_GeneratedHub_ClientReceivesCommittedPushAndNotRolledBackPush(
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
        using System.Net.WebSockets;
        using System.Text;
        using System.Text.Json;
        using System.Threading;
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

            private static async Task StopAsync(Process process) {
                if (process.HasExited)
                    return;
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }

            private static Task SendFrameAsync(ClientWebSocket socket, string text, CancellationToken ct) =>
                socket.SendAsync(Encoding.UTF8.GetBytes(text + "\u001e"), WebSocketMessageType.Text, true, ct);

            private sealed class Frames(ClientWebSocket socket) {
                private readonly byte[] _buffer = new byte[16 * 1024];
                private readonly StringBuilder _pending = new();

                public async Task<string> NextAsync(CancellationToken ct) {
                    while (true) {
                        var separator = _pending.ToString().IndexOf('\u001e', StringComparison.Ordinal);
                        if (separator >= 0) {
                            var message = _pending.ToString(0, separator);
                            _pending.Remove(0, separator + 1);
                            return message;
                        }
                        var result = await socket.ReceiveAsync(_buffer, ct);
                        if (result.MessageType == WebSocketMessageType.Close)
                            throw new Exception("Hub socket closed before the expected message.");
                        _pending.Append(Encoding.UTF8.GetString(_buffer, 0, result.Count));
                    }
                }
            }

            private static async Task<string> WaitForAsync(Frames frames, Func<JsonElement, bool> match, CancellationToken ct) {
                while (true) {
                    var text = await frames.NextAsync(ct);
                    using var document = JsonDocument.Parse(text);
                    if (match(document.RootElement))
                        return text;
                }
            }

            private static async Task<JsonElement> WaitForInvocationAsync(
                Frames frames, string target, int argCount, CancellationToken ct) {
                JsonElement? found = null;
                await WaitForAsync(frames, root =>
                    root.TryGetProperty("type", out var type) && type.GetInt32() == 1
                    && root.TryGetProperty("target", out var name) && name.GetString() == target
                    && (found = root.GetProperty("arguments").Clone()).Value.GetArrayLength() == argCount, ct);
                return found!.Value;
            }

            private static async Task Main(string[] args) {
                var hostDll = args[0];
                var dotnet = Environment.GetEnvironmentVariable("HARNESS_DOTNET") ?? "dotnet";
                var directory = Path.Combine(Path.GetTempPath(), "polyws_hub_" + Guid.NewGuid().ToString("N"));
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
                        db.Set<Document>().Add(Must(Document.Create(id: "doc_2", title: "Draft Two")));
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

                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    using var socket = new ClientWebSocket();
                    await socket.ConnectAsync(new Uri("ws://127.0.0.1:" + port + "/hubs/documents"), cts.Token);
                    var frames = new Frames(socket);
                    await SendFrameAsync(socket, "{\"protocol\":\"json\",\"version\":1}", cts.Token);
                    var handshake = await frames.NextAsync(cts.Token);
                    Check(handshake.Contains("\"error\"", StringComparison.Ordinal) == false,
                        $"SignalR handshake failed: {handshake}");
                    await SendFrameAsync(socket,
                        "{\"type\":1,\"invocationId\":\"sub-1\",\"target\":\"Subscribe\",\"arguments\":[\"doc_1\"]}",
                        cts.Token);
                    await WaitForAsync(frames, root =>
                        root.TryGetProperty("type", out var type) && type.GetInt32() == 3
                        && root.TryGetProperty("invocationId", out var id) && id.GetString() == "sub-1"
                        && (!root.TryGetProperty("error", out var error) || error.ValueKind == JsonValueKind.Null), cts.Token);
                    await SendFrameAsync(socket,
                        "{\"type\":1,\"invocationId\":\"join-1\",\"target\":\"Join\",\"arguments\":[\"doc_1\",\"Ada\",false]}",
                        cts.Token);
                    JsonElement? pushedPresence = null;
                    var joinCompletion = await WaitForAsync(frames, root => {
                        if (!root.TryGetProperty("type", out var type))
                            return false;
                        if (type.GetInt32() == 1 && root.TryGetProperty("target", out var target)
                            && target.GetString() == "Presence")
                            pushedPresence = root.GetProperty("arguments").Clone();
                        return type.GetInt32() == 3 && root.TryGetProperty("invocationId", out var id)
                            && id.GetString() == "join-1";
                    }, cts.Token);
                    using (var joinJson = JsonDocument.Parse(joinCompletion)) {
                        Check(!joinJson.RootElement.TryGetProperty("error", out var joinError)
                            || joinError.ValueKind == JsonValueKind.Null, $"Join failed: {joinCompletion}");
                    }
                    var presence = pushedPresence ?? await WaitForInvocationAsync(frames, "Presence", 2, cts.Token);
                    Check(presence[0].GetString() == "doc_1" && presence[1].GetArrayLength() == 1
                        && presence[1][0].EnumerateObject().Any(property =>
                            property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() == "Ada"),
                        $"unexpected Presence push: {presence}");

                    using (var save = await client.PutAsJsonAsync(
                        "/api/documents/doc_1/counters/c_ok/save", new { text = "Updated One" })) {
                        Check(save.IsSuccessStatusCode, $"save returned {(int)save.StatusCode}");
                    }
                    var changed = await WaitForInvocationAsync(frames, "Changed", 2, cts.Token);
                    Check(changed[0].GetString() == "doc_1" && changed[1].GetInt64() == 1,
                        $"unexpected Changed push: {changed}");

                    using (var blocked = await client.PutAsJsonAsync(
                        "/api/documents/doc_2/counters/c_blocked/blocked", new { text = "Should Roll Back" })) {
                        Check(!blocked.IsSuccessStatusCode,
                            $"blocked save unexpectedly returned {(int)blocked.StatusCode}");
                    }
                    using (var db = new AuthoringDbContext(authoringOptions)) {
                        var title = db.Set<Document>().Single(row => row.Id == "doc_2").Title;
                        Check(title == "Draft Two", $"blocked write was not rolled back: '{title}'");
                    }
                    var nextPush = WaitForInvocationAsync(frames, "Changed", 2, cts.Token);
                    var quiet = await Task.WhenAny(nextPush, Task.Delay(500, cts.Token));
                    Check(quiet != nextPush, "rolled-back write produced a realtime push");

                    using (var saveAgain = await client.PutAsJsonAsync(
                        "/api/documents/doc_1/counters/c_ok/save", new { text = "Updated Again" })) {
                        Check(saveAgain.IsSuccessStatusCode, $"second save returned {(int)saveAgain.StatusCode}");
                    }
                    var afterRollback = await nextPush;
                    Check(afterRollback[0].GetString() == "doc_1",
                        $"expected the next push to be doc_1, got {afterRollback}");

                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", cts.Token);
                    Console.WriteLine("ok");
                }
                finally {
                    if (host is not null)
                        await StopAsync(host);
                }
            }
        }
        """;
}
