using System.Text.Json;
using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// #1504 slice 6b: a generated composition Host enforces modeled principal-only actor policies
/// on SignalR hubs — negotiate/connect authentication (401), hub-level and method policy denial
/// with D7 model codes (403 / HubException), presence identity derived from the authenticated
/// principal (never a client actorName), and a denied method leaving presence state untouched.
/// D8: the test injects an in-process authentication handler through
/// <c>CompositionHost.Build(..., configureServices)</c>; no real tokens or identity provider.
/// </summary>
[ParallelLimiter<ChildProcessTestLimit>]
public sealed class HubAuthHostIntegrationTests {
    private const string Bff = """
        domain Bff
        uses http

        Staff: actor {
          Subject: Text key
          Team: Text claim
          Member: policy { actor has role "Member" }
          Admin: policy { actor has role "Admin" }
        }

        DocumentHub: public hub "/hubs/documents" require Staff.Member {
          group document(documentId: Text)
          subscribe Subscribe(documentId: Text) on document(documentId) require Staff.Member
          subscribe SubscribeAdmin(documentId: Text) on document(documentId) require Staff.Admin
          unsubscribe Unsubscribe(documentId: Text) on document(documentId)
          presence PresenceEntry(documentId: Text, actorName: Text, proposing: Boolean) on document(documentId) require Staff.Member
        }

        AdminHub: public hub "/hubs/admin" {
          group document(documentId: Text)
          presence AdminPresence(documentId: Text, actorName: Text, proposing: Boolean) on document(documentId) require Staff.Admin
        }
        """;

    private const string ConnectCode = "Bff.DocumentHub.Staff.Member";
    private const string AdminSubscribeCode = "Bff.DocumentHub.SubscribeAdmin.Staff.Admin";
    private const string AdminPresenceCode = "Bff.AdminHub.AdminPresence.Staff.Admin";
    private const string AdminConnectCode = "Bff.AdminHub.Unauthenticated";

    [Test]
    [Timeout(600_000)]
    public async Task GeneratedHost_HubAuth_401_403_Codes_PrincipalIdentity_AndNoMutationOnDeny(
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

        // Hub auth metadata is carried by the same model-derived contract files.
        using (var operations = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(output, "ApiContract", "operations.json")))) {
            var hub = operations.RootElement.GetProperty("hubs").EnumerateArray()
                .Single(candidate => candidate.GetProperty("name").GetString() == "DocumentHub");
            await Assert.That(hub.GetProperty("requiresAuthentication").GetBoolean()).IsTrue();
            await Assert.That(hub.GetProperty("policies").EnumerateArray().Select(item => item.GetString()!).ToArray())
                .IsEquivalentTo(new[] { "Bff.Staff.Member" });
            await Assert.That(hub.GetProperty("unauthenticatedCode").GetString()).IsEqualTo(ConnectCode);
            await Assert.That(hub.GetProperty("forbiddenCode").GetString()).IsEqualTo(ConnectCode);
            var subscribeAdmin = hub.GetProperty("methods").EnumerateArray()
                .Single(method => method.GetProperty("name").GetString() == "SubscribeAdmin");
            await Assert.That(subscribeAdmin.GetProperty("policies").EnumerateArray().Select(item => item.GetString()!).ToArray())
                .IsEquivalentTo(new[] { "Bff.Staff.Admin" });
            await Assert.That(subscribeAdmin.GetProperty("failureCodes").EnumerateArray().Select(item => item.GetString()!).ToArray())
                .Contains(AdminSubscribeCode);
            var join = hub.GetProperty("methods").EnumerateArray()
                .Single(method => method.GetProperty("name").GetString() == "Join");
            await Assert.That(join.GetProperty("parameters").EnumerateArray().Select(item => item.GetProperty("name").GetString()!).ToArray())
                .IsEquivalentTo(new[] { "documentId", "proposing" });
        }
        using (var openApi = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(output, "ApiContract", "openapi.json")))) {
            var hub = openApi.RootElement.GetProperty("x-poly-hubs").EnumerateArray()
                .Single(candidate => candidate.GetProperty("name").GetString() == "DocumentHub");
            await Assert.That(hub.GetProperty("requiresAuthentication").GetBoolean()).IsTrue();
            await Assert.That(hub.GetProperty("failureCodes").EnumerateArray().Select(item => item.GetString()!).ToArray())
                .Contains(AdminSubscribeCode);
        }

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
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(harness, "Program.cs"), ProgramSource);

        var run = await PolyProcess.RunAsync(new ChildSpec("run",
            ["--project", Path.Combine(harness, "Harness.csproj"), .. PolyProcess.IsolatedRunSwitches]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(5),
        });
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stdout + run.Stderr);
        await Assert.That(run.Stdout.Trim()).IsEqualTo("ok");
    }

    private const string ProgramSource = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Net;
        using System.Net.Http;
        using System.Net.Sockets;
        using System.Net.WebSockets;
        using System.Security.Claims;
        using System.Text;
        using System.Text.Encodings.Web;
        using System.Text.Json;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.AspNetCore.Authentication;
        using Microsoft.Extensions.DependencyInjection;
        using Microsoft.Extensions.Logging;
        using Microsoft.Extensions.Options;
        using Poly.Generated.Host;

        public sealed class TestAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
        {
            public TestAuthHandler(
                IOptionsMonitor<AuthenticationSchemeOptions> options,
                ILoggerFactory logger,
                UrlEncoder encoder) : base(options, logger, encoder) { }

            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                var user = Request.Headers["X-Test-User"].ToString();
                if (string.IsNullOrEmpty(user))
                    return Task.FromResult(AuthenticateResult.NoResult());
                var claims = new List<Claim>();
                if (string.IsNullOrEmpty(Request.Headers["X-Test-NoSub"].ToString()))
                    claims.Add(new Claim(ClaimTypes.NameIdentifier, user));
                var roles = Request.Headers["X-Test-Roles"].ToString();
                if (!string.IsNullOrEmpty(roles))
                    foreach (var role in roles.Split(',', StringSplitOptions.RemoveEmptyEntries))
                        claims.Add(new Claim(ClaimTypes.Role, role));
                return Task.FromResult(AuthenticateResult.Success(
                    new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")), Scheme.Name)));
            }
        }

        internal static class Program
        {
            private const string ConnectCode = "Bff.DocumentHub.Staff.Member";
            private const string AdminSubscribeCode = "Bff.DocumentHub.SubscribeAdmin.Staff.Admin";
            private const string AdminPresenceCode = "Bff.AdminHub.AdminPresence.Staff.Admin";
            private const string AdminConnectCode = "Bff.AdminHub.Unauthenticated";

            private static void Check(bool condition, string message)
            {
                if (!condition)
                    throw new Exception(message);
            }

            private static int FreePort()
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                listener.Stop();
                return port;
            }

            // A hub failure is the structured error {"status","kind","code"} (#1971), never wording to parse;
            // SignalR prefixes a HubException's message with its own sentence, so read from the object.
            private static bool IsHubFailure(string error, int status, string kind, string code)
            {
                var start = error.IndexOf("{\"status\":", StringComparison.Ordinal);
                if (start < 0)
                    return false;
                using var document = JsonDocument.Parse(error.Substring(start));
                var root = document.RootElement;
                return root.GetProperty("status").GetInt32() == status
                    && root.GetProperty("kind").GetString() == kind
                    && root.GetProperty("code").GetString() == code;
            }

            private static string? JsonString(JsonElement root, string propertyName)
            {
                foreach (var property in root.EnumerateObject()) {
                    if (!string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    return property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString()
                        : property.Value.ToString();
                }
                return null;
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

            private static async Task<JsonElement> WaitForAsync(
                Frames frames, Func<JsonElement, bool> match, CancellationToken ct) {
                while (true) {
                    var text = await frames.NextAsync(ct);
                    using var document = JsonDocument.Parse(text);
                    if (match(document.RootElement))
                        return document.RootElement.Clone();
                }
            }

            private static async Task<(ClientWebSocket Socket, Frames Frames)> ConnectAsync(
                string url, string user, string roles, CancellationToken ct) {
                var socket = new ClientWebSocket();
                socket.Options.SetRequestHeader("X-Test-User", user);
                socket.Options.SetRequestHeader("X-Test-Roles", roles);
                await socket.ConnectAsync(new Uri(url), ct);
                var frames = new Frames(socket);
                await SendFrameAsync(socket, "{\"protocol\":\"json\",\"version\":1}", ct);
                var handshake = await frames.NextAsync(ct);
                Check(!handshake.Contains("\"error\"", StringComparison.Ordinal),
                    $"SignalR handshake failed for {user}: {handshake}");
                return (socket, frames);
            }

            private static async Task Main()
            {
                var port = FreePort();
                var baseUrl = "http://127.0.0.1:" + port;
                var app = CompositionHost.Build(
                    ["--urls", baseUrl],
                    services => {
                        services.AddLogging(logging => logging.ClearProviders());
                        services.AddAuthentication("Test")
                            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", _ => { });
                        services.PostConfigure<AuthenticationOptions>(options => {
                            options.DefaultScheme = "Test";
                            options.DefaultAuthenticateScheme = "Test";
                            options.DefaultChallengeScheme = "Test";
                            options.DefaultForbidScheme = "Test";
                        });
                    });
                try {
                    await app.StartAsync();
                    using var client = new HttpClient {
                        BaseAddress = new Uri(baseUrl),
                        Timeout = TimeSpan.FromSeconds(20),
                    };

                    async Task<(HttpStatusCode Status, string Body, string? Code)> Negotiate(
                        string path, string? user, string? roles = null, bool noSub = false) {
                        using var request = new HttpRequestMessage(
                            HttpMethod.Post, path + "/negotiate?negotiateVersion=1");
                        if (user is not null)
                            request.Headers.Add("X-Test-User", user);
                        if (roles is not null)
                            request.Headers.Add("X-Test-Roles", roles);
                        if (noSub)
                            request.Headers.Add("X-Test-NoSub", "1");
                        using var response = await client.SendAsync(request);
                        var body = await response.Content.ReadAsStringAsync();
                        string? code = null;
                        try {
                            using var json = JsonDocument.Parse(body);
                            code = JsonString(json.RootElement, "code");
                        }
                        catch (JsonException) { }
                        return (response.StatusCode, body, code);
                    }

                    var anonymousDocument = await Negotiate("/hubs/documents", null);
                    Check(anonymousDocument.Status == HttpStatusCode.Unauthorized,
                        $"anonymous negotiate expected 401, got {(int)anonymousDocument.Status}: {anonymousDocument.Body}");
                    Check(anonymousDocument.Code == ConnectCode,
                        $"anonymous negotiate code expected {ConnectCode}, got {anonymousDocument.Code}: {anonymousDocument.Body}");

                    var wrongRoleDocument = await Negotiate("/hubs/documents", "bob", "Reader");
                    Check(wrongRoleDocument.Status == HttpStatusCode.Forbidden,
                        $"wrong-role negotiate expected 403, got {(int)wrongRoleDocument.Status}: {wrongRoleDocument.Body}");
                    Check(wrongRoleDocument.Code == ConnectCode,
                        $"wrong-role negotiate code expected {ConnectCode}, got {wrongRoleDocument.Code}: {wrongRoleDocument.Body}");

                    var subjectless = await Negotiate("/hubs/documents", "dave", "Member", noSub: true);
                    Check(subjectless.Status == HttpStatusCode.Unauthorized,
                        $"subjectless negotiate expected 401, got {(int)subjectless.Status}: {subjectless.Body}");
                    Check(subjectless.Code == ConnectCode,
                        $"subjectless negotiate code expected {ConnectCode}, got {subjectless.Code}: {subjectless.Body}");

                    var memberDocument = await Negotiate("/hubs/documents", "alice", "Member");
                    Check(memberDocument.Status == HttpStatusCode.OK,
                        $"member negotiate expected 200, got {(int)memberDocument.Status}: {memberDocument.Body}");

                    var anonymousAdmin = await Negotiate("/hubs/admin", null);
                    Check(anonymousAdmin.Status == HttpStatusCode.Unauthorized,
                        $"anonymous admin negotiate expected 401, got {(int)anonymousAdmin.Status}: {anonymousAdmin.Body}");
                    Check(anonymousAdmin.Code == AdminConnectCode,
                        $"anonymous admin negotiate code expected {AdminConnectCode}, got {anonymousAdmin.Code}: {anonymousAdmin.Body}");

                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

                    // Member on DocumentHub: Subscribe allowed, SubscribeAdmin denied with D7 code.
                    {
                        var memberConnection = await ConnectAsync(
                            "ws://127.0.0.1:" + port + "/hubs/documents", "alice", "Member", cts.Token);
                        using var memberSocket = memberConnection.Socket;
                        var frames = memberConnection.Frames;
                        await SendFrameAsync(memberSocket,
                            "{\"type\":1,\"invocationId\":\"sub-1\",\"target\":\"Subscribe\",\"arguments\":[\"doc_1\"]}",
                            cts.Token);
                        var sub = await WaitForAsync(frames, root =>
                            root.TryGetProperty("type", out var type) && type.GetInt32() == 3
                            && root.TryGetProperty("invocationId", out var id) && id.GetString() == "sub-1", cts.Token);
                        Check(!sub.TryGetProperty("error", out var subError) || subError.ValueKind == JsonValueKind.Null,
                            $"member Subscribe was denied: {sub}");

                        await SendFrameAsync(memberSocket,
                            "{\"type\":1,\"invocationId\":\"admin-1\",\"target\":\"SubscribeAdmin\",\"arguments\":[\"doc_1\"]}",
                            cts.Token);
                        var adminSub = await WaitForAsync(frames, root =>
                            root.TryGetProperty("type", out var type) && type.GetInt32() == 3
                            && root.TryGetProperty("invocationId", out var id) && id.GetString() == "admin-1", cts.Token);
                        Check(adminSub.TryGetProperty("error", out var adminSubError)
                            && adminSubError.ValueKind == JsonValueKind.String
                            && IsHubFailure(adminSubError.GetString()!, 403, "Forbidden", AdminSubscribeCode),
                            $"member SubscribeAdmin expected Forbidden {AdminSubscribeCode}, got {adminSub}");

                        // Join derives actorName from the authenticated principal (alice), never the client.
                        await SendFrameAsync(memberSocket,
                            "{\"type\":1,\"invocationId\":\"join-1\",\"target\":\"Join\",\"arguments\":[\"doc_1\",false]}",
                            cts.Token);
                        JsonElement? presence = null;
                        var joinDone = await WaitForAsync(frames, root => {
                            if (root.TryGetProperty("type", out var type) && type.GetInt32() == 1
                                && root.TryGetProperty("target", out var target)
                                && target.GetString() == "Presence") {
                                presence = root.GetProperty("arguments").Clone();
                            }
                            return root.TryGetProperty("type", out var responseType) && responseType.GetInt32() == 3
                                && root.TryGetProperty("invocationId", out var id) && id.GetString() == "join-1";
                        }, cts.Token);
                        Check(!joinDone.TryGetProperty("error", out var joinError) || joinError.ValueKind == JsonValueKind.Null,
                            $"member Join was denied: {joinDone}");
                        if (presence is not { } pushedPresence)
                            throw new Exception("Join did not push Presence.");
                        var entries = pushedPresence[1];
                        Check(entries.GetArrayLength() == 1
                            && entries[0].EnumerateObject().Any(property =>
                                string.Equals(property.Name, "actorName", StringComparison.OrdinalIgnoreCase)
                                && property.Value.GetString() == "alice"),
                            $"Presence actor identity must come from the principal: {pushedPresence}");

                        await SendFrameAsync(memberSocket,
                            "{\"type\":1,\"invocationId\":\"propose-1\",\"target\":\"SetProposing\",\"arguments\":[\"doc_1\",true]}",
                            cts.Token);
                        var propose = await WaitForAsync(frames, root =>
                            root.TryGetProperty("type", out var type) && type.GetInt32() == 3
                            && root.TryGetProperty("invocationId", out var id) && id.GetString() == "propose-1", cts.Token);
                        Check(!propose.TryGetProperty("error", out var proposeError)
                            || proposeError.ValueKind == JsonValueKind.Null, $"SetProposing failed: {propose}");
                    }

                    // Member on AdminHub: authenticated connect succeeds but presence Join is denied
                    // before mutating state; Admin's GetPresence observes no entry.
                    {
                        var memberAdminConnection = await ConnectAsync(
                            "ws://127.0.0.1:" + port + "/hubs/admin", "bob", "Member", cts.Token);
                        using var memberAdmin = memberAdminConnection.Socket;
                        var frames = memberAdminConnection.Frames;
                        await SendFrameAsync(memberAdmin,
                            "{\"type\":1,\"invocationId\":\"badjoin-1\",\"target\":\"Join\",\"arguments\":[\"doc_1\",false]}",
                            cts.Token);
                        var deniedJoin = await WaitForAsync(frames, root =>
                            root.TryGetProperty("type", out var type) && type.GetInt32() == 3
                            && root.TryGetProperty("invocationId", out var id) && id.GetString() == "badjoin-1", cts.Token);
                        Check(deniedJoin.TryGetProperty("error", out var deniedError)
                            && deniedError.ValueKind == JsonValueKind.String
                            && IsHubFailure(deniedError.GetString()!, 403, "Forbidden", AdminPresenceCode),
                            $"member admin Join expected Forbidden {AdminPresenceCode}, got {deniedJoin}");
                    }
                    {
                        var adminConnection = await ConnectAsync(
                            "ws://127.0.0.1:" + port + "/hubs/admin", "carol", "Admin", cts.Token);
                        using var adminSocket = adminConnection.Socket;
                        var frames = adminConnection.Frames;
                        await SendFrameAsync(adminSocket,
                            "{\"type\":1,\"invocationId\":\"get-1\",\"target\":\"GetPresence\",\"arguments\":[\"doc_1\"]}",
                            cts.Token);
                        var get = await WaitForAsync(frames, root =>
                            root.TryGetProperty("type", out var type) && type.GetInt32() == 3
                            && root.TryGetProperty("invocationId", out var id) && id.GetString() == "get-1", cts.Token);
                        Check(!get.TryGetProperty("error", out var getError) || getError.ValueKind == JsonValueKind.Null,
                            $"admin GetPresence was denied: {get}");
                        var result = get.GetProperty("result");
                        Check(result.GetArrayLength() == 0,
                            $"denied member Join mutated admin presence: {result}");
                    }

                    Console.WriteLine("ok");
                }
                finally {
                    await app.StopAsync();
                    await app.DisposeAsync();
                }
            }
        }
        """;
}
