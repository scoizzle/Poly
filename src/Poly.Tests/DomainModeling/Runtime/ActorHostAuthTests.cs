using System.Reflection;
using System.Security.Claims;

using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;

using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Runtime;

/// <summary>
/// #1504 slice 6a: generated host Identity storage shape, the single Identity store rule, and
/// stored caller-actor resolution in the generated resource authorization handler.
/// </summary>
public sealed class ActorHostAuthTests {
    private const string StoredActor = """
        domain ActorHostStored
        uses sqlite
        uses http
        Employee: actor {
          Email: Text key
          Nick: Text optional
        }
        Document: public entity key(Id) {
          Id: Text unique
          Title: Text
          Claim: public action {
            assign Title to actor.Id
          }
        }
        """;

    private const string PrincipalOnlyActor = """
        domain ActorHostPrincipalOnly
        uses sqlite
        Auditor: actor {
          Subject: Text key
          Region: Text claim
        }
        Document: public entity key(Id) {
          Id: Text unique
          Title: Text
        }
        """;

    private static IReadOnlyList<(string FileName, string Source)> Compile(string poly) {
        var result = new Poly.Compilation.HostCompilation(
                ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(poly, Poly.Compilation.CompileMode.All, Poly.Compilation.DbmsPack.Sqlite);
        if (!result.Success)
            throw new InvalidOperationException(string.Join("; ", result.Errors ?? []));
        return result.Files!;
    }

    [Test]
    public async Task StoredActor_GeneratesIdentityStoreSharedKeyForeignKeyAndHostAuth() {
        var files = Compile(StoredActor);
        var context = files.Single(file => file.FileName == "ActorHostStoredDbContext.cs").Source;
        await Assert.That(context).Contains("IdentityDbContext<ApplicationUser>");
        await Assert.That(context).Contains("class ApplicationUser : Microsoft.AspNetCore.Identity.IdentityUser");
        await Assert.That(context).Contains("HasOne<ApplicationUser>()");
        await Assert.That(context).Contains("HasForeignKey<Employee>(e => e.Email)");
        await Assert.That(context).Contains("IPolyDbContext");
        await Assert.That(context).DoesNotContain("MapIdentityApi");
        var program = files.Single(file => file.FileName == "Program.cs").Source;
        await Assert.That(program).Contains("AddActorAuthorization");
        await Assert.That(program).Contains("AddJwtBearer");
        await Assert.That(program).Contains("Authentication:JwtBearer:Authority");
        await Assert.That(program).Contains("Authentication:JwtBearer:Audience");
        await Assert.That(program).Contains("Authentication:JwtBearer:Issuer");
        await Assert.That(program).Contains("UseAuthentication");
        await Assert.That(program).Contains("UseAuthorization");
        await Assert.That(program).Contains("RequireAuthorization");
        await Assert.That(program).Contains("principalMapper.Map(user)");
        await Assert.That(program).Contains("HttpRouteClaimAsync(id, __principal)");
        await Assert.That(program).DoesNotContain("MapIdentityApi");
        var handlers = files.Single(file => file.FileName == "ActorHostStoredHandlers.cs").Source;
        await Assert.That(handlers).Contains("HttpRouteClaimAsync(string id, Principal? principal = null, CancellationToken ct = default)");
        var settings = files.Single(file => file.FileName == "appsettings.json").Source;
        await Assert.That(settings).Contains("\"Authentication\"");
        await Assert.That(settings).Contains("\"JwtBearer\"");
    }

    [Test]
    public async Task PrincipalOnlyActor_DoesNotGenerateTheIdentityStore() {
        var files = Compile(PrincipalOnlyActor);
        var context = files.Single(file => file.FileName == "ActorHostPrincipalOnlyDbContext.cs").Source;
        await Assert.That(context).DoesNotContain("IdentityDbContext");
        await Assert.That(context).DoesNotContain("ApplicationUser");
        await Assert.That(context).Contains("PolyDbContext");
    }

    [Test]
    public async Task StoredActor_EntityNamedUser_IsRefusedInsteadOfCollidingWithIdentityDbSet() {
        const string poly = """
            domain ActorUserCollision
            uses sqlite
            User: actor {
              Email: Text key
              Nick: Text optional
            }
            Document: public entity key(Id) {
              Id: Text unique
              Owner: User optional
              Claim: public action {
                assign Owner to actor
              }
            }
            """;
        var compiled = new Poly.Compilation.HostCompilation(
                ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .Compile(poly, Poly.Compilation.CompileMode.All, Poly.Compilation.DbmsPack.Sqlite);
        await Assert.That(compiled.Success).IsFalse();
        await Assert.That(compiled.Errors!.Any(error => error.Contains("collides", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task StoredActor_PropertyNamedVersion_KeepsAValidIdentityBaseConstructorCall() {
        const string poly = """
            domain ActorVersion
            uses sqlite
            Employee: actor {
              Email: Text key
              Nick: Text optional
            }
            Document: public entity key(Id) {
              Id: Text unique
              Title: Text
              Version: Number optional
              Claim: public action {
                assign Title to actor.Id
              }
            }
            """;
        var files = Compile(poly.Replace("uses http\n", "", StringComparison.Ordinal));
        var context = files.Single(file => file.FileName == "ActorVersionDbContext.cs").Source;
        await Assert.That(context).Contains(": base(options)");
        await Assert.That(context).DoesNotContain("base(options, \"PolyVersion\")");
        using var model = EfModel.Create(poly.Replace("uses http\n", "", StringComparison.Ordinal), "ActorVersion");
        await Assert.That(model.Db.Model.FindEntityType("ActorVersion.Document")).IsNotNull();
    }

    [Test]
    public async Task ResourceAuthorizationHandler_ResolvesStoredCallerActorRow() {
        const string poly = """
            domain ActorForeignPolicyEval
            uses sqlite
            Employee: actor {
              Email: Text key
              Nick: Text optional
            }
            Order: entity {
              Title: Text
              Boss: policy { actor.Nick is "boss" }
              Check: action require Boss { assign Title to "ok" }
            }
            """;
        using var model = EfModel.Create(poly, "ActorForeignPolicyEval");
        await Assert.That(model.BuildError).IsNull();
        model.EnsureSchema();
        var employeeType = model.Assembly.GetType("ActorForeignPolicyEval.Employee")!;
        var orderType = model.Assembly.GetType("ActorForeignPolicyEval.Order")!;
        var userType = model.Assembly.GetType("ActorForeignPolicyEval.ApplicationUser")!;
        var principal = PrintedSupport.New(model.Assembly, "Principal", "alice",
            (IReadOnlyList<string>)Array.Empty<string>(),
            (IReadOnlyDictionary<string, string>)new Dictionary<string, string>());
        var user = Activator.CreateInstance(userType, principal)!;
        model.Db.Add(user);
        model.Db.Add(ExportedCSharp.CreateEntity(employeeType, ("Email", "alice"), ("Nick", "boss")));
        model.Db.SaveChanges();

        var services = new ServiceCollection();
        services.AddSingleton(model.Db.GetType(), model.Db);
        var authType = model.Assembly.GetTypes().Single(type => type.Name == "ActorAuthorization");
        var add = authType.GetMethod("AddActorAuthorization", BindingFlags.Public | BindingFlags.Static)!;
        add.Invoke(null, [services]);
        services.AddLogging();
        using var provider = services.BuildServiceProvider();
        var authorization = provider.GetRequiredService<IAuthorizationService>();
        var order = ExportedCSharp.CreateEntity(orderType, ("Title", "T"));

        var allowed = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, "alice"),
        ], "test"));
        var result = await authorization.AuthorizeAsync(allowed, order, "ActorForeignPolicyEval.Order.Boss");
        await Assert.That(result.Succeeded).IsTrue();

        var missing = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, "nobody"),
        ], "test"));
        var denied = await authorization.AuthorizeAsync(missing, order, "ActorForeignPolicyEval.Order.Boss");
        await Assert.That(denied.Succeeded).IsFalse();
        await Assert.That(denied.Failure!.FailureReasons.Any(reason =>
            reason.Message.EndsWith(".Unauthenticated", StringComparison.Ordinal))).IsTrue();
    }
}
