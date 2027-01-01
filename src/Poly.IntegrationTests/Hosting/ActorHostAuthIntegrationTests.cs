using System.Text.Json;
using Poly.Extensions.Storage;
using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// #1504 slice 6a: generated host Identity storage, JwtBearer/auth plan wiring, actor resolution
/// through the contributed principal seam, D7 401/403 ProblemDetails codes, first-use actor row
/// upsert, rollback, and concurrent first use (#1959). D8: the HTTP test injects an in-process
/// test authentication handler through <c>CompositionHost.Build(..., configureServices)</c>; no
/// real tokens or identity provider.
/// </summary>
[ParallelLimiter<ChildProcessTestLimit>]
public sealed class ActorHostAuthIntegrationTests {
    private const string Authoring = """
        domain DocAuth
        uses sqlite
        Employee: actor {
          Email: Text key
          Department: Text optional claim
        }
        Document: public entity key(Id) {
          Id: Text unique
          Title: Text
          Owner: Text
          Reviewer: Employee optional
          ApproveOnly: policy { actor.Id == Owner or actor has role "Admin" }
          ApproverOnly: policy { actor has role "Approver" }
          Claim: public action {
            assign Reviewer to actor
          }
          Approve: public action require ApproveOnly {
            assign Title to "approved"
          }
          DenyStamp: public action require ApproverOnly {
            assign Reviewer to actor
          }
        }
        """;

    private const string Bff = """
        domain Bff
        uses docauth
        uses http
        DocView: public view (docId: Document.Id) {
          route GET "/api/docs/{docId}"
          notFoundNull "bff.not_found"
          document: Document where Id == docId
          id: document.Id
          title: document.Title
        }
        Ops: public entity {
          doc: Document
          Approve: public action -> DocView {
            route POST "/api/docs/{docId}/approve"
            invoke doc.Approve
          }
          Claim: public action -> DocView {
            route POST "/api/docs/{docId}/claim"
            invoke doc.Claim
          }
          DenyStamp: public action -> DocView {
            route POST "/api/docs/{docId}/deny-stamp"
            invoke doc.DenyStamp
          }
        }
        """;

    private const string ApproveCode = "DocAuth.Document.Approve.ApproveOnly";
    private const string ClaimCode = "DocAuth.Document.Claim.Unauthenticated";

    [Test]
    [Timeout(600_000)]
    public async Task GeneratedHost_ActorAuth_401_403_SelfOrAdmin_Upsert_AndConcurrentFirstUse(
        CancellationToken cancellationToken) {
        _ = cancellationToken;
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "docauth.poly"), Authoring);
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

        // The HTTP ProblemDetails codes must match the generated manifest and OpenAPI contract.
        using (var operations = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(output, "ApiContract", "operations.json")))) {
            var approve = operations.RootElement.GetProperty("operations").EnumerateArray()
                .Single(operation => operation.GetProperty("path").GetString() == "/api/docs/{docId}/approve");
            var claim = operations.RootElement.GetProperty("operations").EnumerateArray()
                .Single(operation => operation.GetProperty("path").GetString() == "/api/docs/{docId}/claim");
            await Assert.That(approve.GetProperty("failureCodes").EnumerateArray().Select(item => item.GetString()).ToArray())
                .Contains(ApproveCode);
            await Assert.That(claim.GetProperty("failureCodes").EnumerateArray().Select(item => item.GetString()).ToArray())
                .Contains(ClaimCode);
        }
        using (var openApi = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(output, "ApiContract", "openapi.json")))) {
            var approveOperation = openApi.RootElement.GetProperty("paths")
                .GetProperty("/api/docs/{docId}/approve").GetProperty("post");
            await Assert.That(approveOperation.GetProperty("x-poly-failure-codes").EnumerateArray()
                .Select(item => item.GetString()).ToArray()).Contains(ApproveCode);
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
                <PackageReference Include="Microsoft.EntityFrameworkCore.Sqlite" Version="{{PersistenceEmitLibrary.EntityFrameworkCoreVersion}}" />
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
        using System.IO;
        using System.Linq;
        using System.Net;
        using System.Net.Http;
        using System.Net.Sockets;
        using System.Security.Claims;
        using System.Text.Encodings.Web;
        using System.Text.Json;
        using System.Threading.Tasks;
        using DocAuth;
        using Microsoft.AspNetCore.Authentication;
        using Microsoft.Data.Sqlite;
        using Microsoft.EntityFrameworkCore;
        using Microsoft.Extensions.DependencyInjection;
        using Microsoft.Extensions.Logging;
        using Microsoft.Extensions.Options;
        using Poly.Generated.DocAuth;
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
                var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user) };
                var roles = Request.Headers["X-Test-Roles"].ToString();
                if (!string.IsNullOrEmpty(roles))
                    foreach (var role in roles.Split(',', StringSplitOptions.RemoveEmptyEntries))
                        claims.Add(new Claim(ClaimTypes.Role, role));
                var department = Request.Headers["X-Test-Dept"].ToString();
                if (!string.IsNullOrEmpty(department))
                    claims.Add(new Claim("Department", department));
                return Task.FromResult(AuthenticateResult.Success(
                    new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")), Scheme.Name)));
            }
        }

        internal static class Program
        {
            private const string ApproveCode = "DocAuth.Document.Approve.ApproveOnly";
            private const string ClaimCode = "DocAuth.Document.Claim.Unauthenticated";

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

            private static async Task Main()
            {
                var directory = Path.Combine(Path.GetTempPath(), "polyws_actor_auth_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                try {
                    var dbPath = Path.Combine(directory, "docauth.sqlite");
                    var connectionString = "Data Source=" + dbPath;
                    var options = new DbContextOptionsBuilder<DocAuthDbContext>().UseSqlite(connectionString).Options;
                    using (var db = new DocAuthDbContext(options)) {
                        Check(db.Database.EnsureCreated(), "EnsureCreated did not create the schema.");
                        foreach (var id in new[] { "d1", "d2", "d3" })
                            db.Set<Document>().Add(Document.Create(id, "Draft " + id, "alice").Value!);
                        db.SaveChanges();
                    }
                    Environment.SetEnvironmentVariable("ConnectionStrings__DocAuth", connectionString);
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

                        async Task<(HttpStatusCode Status, string Body, string? Code)> Post(
                            string path, string? user, string? roles = null, string? department = null) {
                            using var request = new HttpRequestMessage(HttpMethod.Post, path);
                            if (user is not null)
                                request.Headers.Add("X-Test-User", user);
                            if (roles is not null)
                                request.Headers.Add("X-Test-Roles", roles);
                            if (department is not null)
                                request.Headers.Add("X-Test-Dept", department);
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

                        var noToken = await Post("/api/docs/d1/approve", user: null);
                        Check(noToken.Status == HttpStatusCode.Unauthorized,
                            $"no token expected 401, got {(int)noToken.Status}: {noToken.Body}");
                        Check(noToken.Code == ApproveCode,
                            $"401 code expected {ApproveCode}, got {noToken.Code}: {noToken.Body}");

                        var wrongRole = await Post("/api/docs/d1/approve", "bob", roles: "reader");
                        Check(wrongRole.Status == HttpStatusCode.Forbidden,
                            $"wrong role expected 403, got {(int)wrongRole.Status}: {wrongRole.Body}");
                        Check(wrongRole.Code == ApproveCode,
                            $"403 code expected {ApproveCode}, got {wrongRole.Code}: {wrongRole.Body}");

                        var self = await Post("/api/docs/d1/approve", "alice");
                        Check(self.Status == HttpStatusCode.OK,
                            $"self approve expected 200, got {(int)self.Status}: {self.Body}");

                        var admin = await Post("/api/docs/d2/approve", "admin", roles: "Admin");
                        Check(admin.Status == HttpStatusCode.OK,
                            $"admin approve expected 200, got {(int)admin.Status}: {admin.Body}");

                        var noTokenClaim = await Post("/api/docs/d1/claim", user: null);
                        Check(noTokenClaim.Status == HttpStatusCode.Unauthorized,
                            $"claim no token expected 401, got {(int)noTokenClaim.Status}: {noTokenClaim.Body}");
                        Check(noTokenClaim.Code == ClaimCode,
                            $"claim 401 code expected {ClaimCode}, got {noTokenClaim.Code}: {noTokenClaim.Body}");

                        var firstClaim = await Post("/api/docs/d1/claim", "alice", department: "ops");
                        Check(firstClaim.Status == HttpStatusCode.OK,
                            $"first claim expected 200, got {(int)firstClaim.Status}: {firstClaim.Body}");

                        using (var db = new DocAuthDbContext(options)) {
                            Check(db.Set<ApplicationUser>().Any(user => user.Id == "alice"),
                                "first-use principal did not create the ApplicationUser row.");
                            Check(db.Set<Microsoft.AspNetCore.Identity.IdentityUserLogin<string>>().Any(login =>
                                    login.UserId == "alice" && login.LoginProvider == "external"),
                                "first-use principal did not link the external login row.");
                            var employee = db.Set<Employee>().SingleOrDefault(row => row.Email == "alice");
                            Check(employee is not null, "first-use claim did not upsert the stored actor row.");
                            Check(employee!.Department == "ops", "stored actor claim snapshot was not written.");
                            var document = db.Set<Document>().Include(row => row.Reviewer).Single(row => row.Id == "d1");
                            Check(document.Reviewer?.Email == "alice",
                                "navigation stamp did not persist the actor foreign key.");
                            var employeeType = db.Model.FindEntityType(typeof(Employee))!;
                            Check(employeeType.GetForeignKeys().Any(fk =>
                                    fk.PrincipalEntityType.ClrType.Name == "ApplicationUser"),
                                "stored actor table has no foreign key to ApplicationUser.");
                            Check(db.Model.FindEntityType(typeof(ApplicationUser))!.GetTableName() == "AspNetUsers",
                                "ApplicationUser is not mapped to the Identity users table.");
                        }

                        // Concurrent first use of the same new principal on two routes: both succeed
                        // and exactly one identity user and one shared-key actor row exist (#1959).
                        var concurrent = await Task.WhenAll(
                            Post("/api/docs/d2/claim", "carol", department: "ops"),
                            Post("/api/docs/d3/claim", "carol", department: "ops"));
                        foreach (var result in concurrent)
                            Check(result.Status == HttpStatusCode.OK,
                                $"concurrent first claim expected 200, got {(int)result.Status}: {result.Body}");
                        using (var db = new DocAuthDbContext(options)) {
                            Check(db.Set<ApplicationUser>().Count(user => user.Id == "carol") == 1,
                                "concurrent first use created duplicate ApplicationUser rows.");
                            Check(db.Set<Employee>().Count(row => row.Email == "carol") == 1,
                                "concurrent first use created duplicate stored actor rows.");
                        }

                        // A denied action must roll back the actor row it attempted to upsert.
                        var deniedStamp = await Post("/api/docs/d1/deny-stamp", "dave", department: "ops");
                        Check(deniedStamp.Status == HttpStatusCode.Forbidden,
                            $"denied stamp expected 403, got {(int)deniedStamp.Status}: {deniedStamp.Body}");
                        using (var db = new DocAuthDbContext(options)) {
                            Check(!db.Set<ApplicationUser>().Any(user => user.Id == "dave"),
                                "denied action left an ApplicationUser row behind.");
                            Check(!db.Set<Employee>().Any(row => row.Email == "dave"),
                                "denied action left a stored actor row behind.");
                        }
                    }
                    finally {
                        await app.StopAsync();
                    }
                    Console.WriteLine("ok");
                }
                finally {
                    try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
                }
            }
        }
        """;
}
