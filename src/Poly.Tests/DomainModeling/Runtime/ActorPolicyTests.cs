using System.Reflection;
using System.Runtime.Loader;
using System.Security.Claims;

using Microsoft.AspNetCore.Authorization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;

using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Runtime;
using Poly.Extensions.Dsl;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Runtime;

/// <summary>
/// #1504 slice 5: qualified actor policies, the platform-neutral principal-only/resource-based
/// classification, and the generated ASP.NET Core authorization policy/requirement/handler lowering.
/// </summary>
public sealed class ActorPolicyTests {
    private const string PrincipalOnlyQualified = """
        domain ActorQualified
        Employee: actor {
          Email: Text key
          Department: Text claim
          Warehouse: policy { actor.Department is "Logistics" and actor has role "warehouse" }
        }
        Order: entity {
          Title: Text
          Ship: action require Employee.Warehouse {
            assign Title to "shipped"
          }
          Reject: action require not Employee.Warehouse {
            assign Title to "rejected"
          }
        }
        """;

    private const string ResourceQualified = """
        domain ActorQualifiedResource
        Employee: actor {
          Email: Text key
          Department: Text claim
          Active: Boolean
          Warehouse: policy { actor.Active and actor has role "warehouse" }
        }
        Order: entity {
          Title: Text
          Ship: action require Employee.Warehouse {
            assign Title to "shipped"
          }
        }
        """;

    private const string ActorAuthorizationDomain = """
        domain ActorAuth
        uses sqlite
        Auditor: actor {
          Subject: Text key
          Region: Text claim
          IsAuditor: policy { actor.Region is "north" and actor has role "auditor" }
        }
        Store: entity {
          Label: Text
          Active: Boolean
        }
        """;

    private const string ResourceAuthorizationDomain = """
        domain ActorQualifiedResource
        uses sqlite
        Employee: actor {
          Email: Text key
          Department: Text claim
          Active: Boolean
          Warehouse: policy { Active and actor has role "warehouse" }
        }
        Store: entity {
          Label: Text
        }
        """;

    [Test]
    public async Task QualifiedRequire_ParsePrintRoundTrip_AndNot() {
        var (domain, analysis) = EvolvedDomain.FromDsl(PrincipalOnlyQualified);
        await Assert.That(analysis.HasErrors).IsFalse();
        var printed = new DomainDslPrinter().Print(domain);
        await Assert.That(printed).Contains("require Employee.Warehouse");
        await Assert.That(printed).Contains("require not Employee.Warehouse");
        var (reparsed, reanalysis) = EvolvedDomain.FromDsl(printed);
        await Assert.That(reanalysis.HasErrors).IsFalse();
        await Assert.That(new DomainDslPrinter().Print(reparsed)).IsEqualTo(printed);
    }

    [Test]
    public async Task QualifiedPolicy_Diagnostics_UnknownEntityNonActorUnknownPolicyAndScoped() {
        static IReadOnlyList<Poly.AbstractSyntax.Analysis.Diagnostic> Errors(string poly) => EvolvedDomain.ErrorsOf(poly);

        const string unknownEntity = """
            domain UnknownEntity
            Actor: actor { Email: Text key }
            Order: entity {
              Title: Text
              Go: action require Ghost.Policy { assign Title to "x" }
            }
            """;
        await Assert.That(Errors(unknownEntity).Any(d =>
            d.Code == DomainModelDiagnosticCodes.SemanticReferenceResolution
            && d.Node is QualifiedPolicyReference
            && d.Node.Location?.Line is > 0)).IsTrue();

        const string nonActor = """
            domain NonActor
            Other: entity { Name: Text  Policy: policy { Name is "x" } }
            Order: entity {
              Title: Text
              Go: action require Other.Policy { assign Title to "x" }
            }
            """;
        await Assert.That(Errors(nonActor).Any(d =>
            d.Code == DomainModelDiagnosticCodes.SemanticReferenceResolution
            && d.Node is QualifiedPolicyReference
            && d.Node.Location?.Line is > 0)).IsTrue();

        const string unknownPolicy = """
            domain UnknownPolicy
            Actor: actor { Email: Text key }
            Order: entity {
              Title: Text
              Go: action require Actor.Missing { assign Title to "x" }
            }
            """;
        await Assert.That(Errors(unknownPolicy).Any(d =>
            d.Code == DomainModelDiagnosticCodes.SemanticReferenceResolution
            && d.Node is QualifiedPolicyReference
            && d.Node.Location?.Line is > 0)).IsTrue();

        const string scoped = """
            domain ScopedPolicy
            Actor: actor {
              Email: Text key
              Go: action require Guard: true { }
            }
            Order: entity {
              Title: Text
              Ship: action require Actor.Guard { assign Title to "x" }
            }
            """;
        await Assert.That(Errors(scoped).Any(d =>
            d.Code == DomainModelDiagnosticCodes.SemanticReferenceResolution
            && d.Node is QualifiedPolicyReference
            && d.Node.Location?.Line is > 0)).IsTrue();
    }

    [Test]
    public async Task CoordinationClassification_IsPrincipalOnlyOrResourceBased() {
        var (principalDomain, principalAnalysis) = EvolvedDomain.FromDsl(PrincipalOnlyQualified);
        var principalMeta = principalAnalysis.GetMetadata<ActorAuthorizationMetadata>(principalDomain)!;
        var principalPolicy = principalMeta.Policies.Single(p => p.PolicyName == "Warehouse");
        await Assert.That(principalPolicy.Kind).IsEqualTo(ActorPolicyKind.PrincipalOnly);
        await Assert.That(principalPolicy.ResourceTypeName).IsNull();
        await Assert.That(principalPolicy.AuthorizationPolicyName).IsEqualTo("ActorQualified.Employee.Warehouse");
        await Assert.That(principalPolicy.PrincipalEvaluatorMethodName).IsEqualTo("__AuthorizeWarehouse");
        await Assert.That(principalPolicy.ReadsThis).IsFalse();

        var (resourceDomain, resourceAnalysis) = EvolvedDomain.FromDsl(ResourceQualified);
        var resourceMeta = resourceAnalysis.GetMetadata<ActorAuthorizationMetadata>(resourceDomain)!;
        var resourcePolicy = resourceMeta.Policies.Single(p => p.PolicyName == "Warehouse");
        await Assert.That(resourcePolicy.Kind).IsEqualTo(ActorPolicyKind.ResourceBased);
        await Assert.That(resourcePolicy.ResourceTypeName).IsEqualTo("Employee");
        await Assert.That(resourcePolicy.PrincipalEvaluatorMethodName).IsNull();
        await Assert.That(resourcePolicy.ReadsThis).IsFalse();
    }

    [Test]
    public async Task PrincipalOnlyQualifiedPolicy_AllowsDeniesAndFailsClosed_WithNoActorRow() {
        var executor = new ModuleInstanceExecutor(StorageDomain.Lowered(PrincipalOnlyQualified));
        var order = executor.Create("Order", new Dictionary<string, object?> { ["Title"] = "T" }).Instance!;
        var allowed = new Principal("alice", ["warehouse"], new Dictionary<string, string> { ["Department"] = "Logistics" });
        var wrongRole = new Principal("alice", ["reader"], new Dictionary<string, string> { ["Department"] = "Logistics" });
        var wrongClaim = new Principal("alice", ["warehouse"], new Dictionary<string, string> { ["Department"] = "Sales" });

        var shipped = executor.Invoke(order, "Ship", null, allowed);
        await Assert.That(shipped.Succeeded).IsTrue();
        await Assert.That(order.Bag["Title"]).IsEqualTo("shipped");

        var denied = executor.Invoke(order, "Ship", null, wrongRole);
        await Assert.That(denied.Succeeded).IsFalse();
        await Assert.That(denied.Failure!.Kind).IsEqualTo(FailureKind.Forbidden);
        await Assert.That(denied.Failure.Guard).IsEqualTo("Employee.Warehouse");
        await Assert.That(denied.Failure.Code).IsEqualTo("ActorQualified.Order.Ship.Employee.Warehouse");

        var missingClaim = executor.Invoke(order, "Ship", null, wrongClaim);
        await Assert.That(missingClaim.Succeeded).IsFalse();
        await Assert.That(missingClaim.Failure!.Kind).IsEqualTo(FailureKind.Forbidden);

        var noPrincipal = executor.Invoke(order, "Ship");
        await Assert.That(noPrincipal.Succeeded).IsFalse();
        await Assert.That(noPrincipal.Failure!.Kind).IsEqualTo(FailureKind.Unauthenticated);
        await Assert.That(noPrincipal.Failure.Guard).IsEqualTo("Employee.Warehouse");

        var rejected = executor.Invoke(order, "Reject", null, wrongRole);
        await Assert.That(rejected.Succeeded).IsTrue();
        await Assert.That(order.Bag["Title"]).IsEqualTo("rejected");
        var rejectedAllowed = executor.Invoke(order, "Reject", null, allowed);
        await Assert.That(rejectedAllowed.Succeeded).IsFalse();
        await Assert.That(rejectedAllowed.Failure!.Kind).IsEqualTo(FailureKind.Forbidden);

        await Assert.That(executor.ExtraParameters("Order", "Ship").Select(p => p.Name).ToArray())
            .IsEquivalentTo(new[] { "__principal" });
    }

    [Test]
    public async Task ResourceBasedQualifiedPolicy_RequiresResolvedActor_AndFailsClosedOnMissingOrAmbiguous() {
        var executor = new ModuleInstanceExecutor(StorageDomain.Lowered(ResourceQualified));
        var employee = executor.Create("Employee", new Dictionary<string, object?> {
            ["Email"] = "alice",
            ["Department"] = "Logistics",
            ["Active"] = true,
        }).Instance!;
        var order = executor.Create("Order", new Dictionary<string, object?> { ["Title"] = "T" }).Instance!;
        var alice = new Principal("alice", ["warehouse"], new Dictionary<string, string> { ["Department"] = "Logistics" });

        var allowed = executor.Invoke(order, "Ship", null, alice);
        await Assert.That(allowed.Succeeded).IsTrue();
        await Assert.That(order.Bag["Title"]).IsEqualTo("shipped");

        var missingActor = executor.Invoke(order, "Ship", null, new Principal("nobody", ["warehouse"]));
        await Assert.That(missingActor.Succeeded).IsFalse();
        await Assert.That(missingActor.Failure!.Kind).IsEqualTo(FailureKind.Unauthenticated);
        await Assert.That(missingActor.Failure.Guard).IsEqualTo("Employee.Warehouse");

        var ambiguousExecutor = new ModuleInstanceExecutor(StorageDomain.Lowered(ResourceQualified), new AmbiguousResolver());
        var ambiguousOrder = ambiguousExecutor.Create("Order", new Dictionary<string, object?> { ["Title"] = "T" }).Instance!;
        var ambiguous = ambiguousExecutor.Invoke(ambiguousOrder, "Ship", null, alice);
        await Assert.That(ambiguous.Succeeded).IsFalse();
        await Assert.That(ambiguous.Failure!.Kind).IsEqualTo(FailureKind.Unauthenticated);

        employee.Bag["Active"] = false;
        var inactive = executor.Invoke(order, "Ship", null, alice);
        await Assert.That(inactive.Succeeded).IsFalse();
        await Assert.That(inactive.Failure!.Kind).IsEqualTo(FailureKind.Forbidden);
    }

    [Test]
    public async Task QualifiedPolicy_PrintedCSharp_AgreesWithVm() {
        var principalCs = StorageDomain.Printed(PrincipalOnlyQualified);
        var principalWarnings = ExportedCSharp.CompileWithWarningsAsErrors(
            "ActorQualifiedPrinted", [("ActorQualified.cs", principalCs)]);
        await Assert.That(string.Join("\n", principalWarnings.Select(d => d.ToString()))).IsEmpty();
        var principalAssembly = ExportedCSharp.CompileAndLoad(principalCs, "ActorQualifiedPrinted");
        var orderType = principalAssembly.GetType("Order")!;
        var order = ExportedCSharp.CreateEntity(orderType, ("Title", "T"));
        var principal = PrintedSupport.New(principalAssembly, "Principal", "alice",
            (IReadOnlyList<string>)new[] { "warehouse" },
            (IReadOnlyDictionary<string, string>)new Dictionary<string, string> { ["Department"] = "Logistics" });
        var ship = orderType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(m => m.Name == "Ship");
        await Assert.That(ship.GetParameters().Any(p => p.Name!.StartsWith("__actor_", StringComparison.Ordinal))).IsFalse();
        var shipArgs = ship.GetParameters().Select(p =>
            p.ParameterType.FullName == "Poly.Runtime.Principal" ? (object?)principal : null).ToArray();
        var shipped = ship.Invoke(order, shipArgs)!;
        await Assert.That((bool)shipped.GetType().GetProperty("IsSuccess")!.GetValue(shipped)!).IsTrue();
        await Assert.That(orderType.GetProperty("Title")!.GetValue(order)).IsEqualTo("shipped");

        var reader = PrintedSupport.New(principalAssembly, "Principal", "alice",
            (IReadOnlyList<string>)new[] { "reader" },
            (IReadOnlyDictionary<string, string>)new Dictionary<string, string> { ["Department"] = "Logistics" });
        var readerArgs = ship.GetParameters().Select(p =>
            p.ParameterType.FullName == "Poly.Runtime.Principal" ? (object?)reader : null).ToArray();
        var denied = ship.Invoke(order, readerArgs)!;
        await Assert.That((bool)denied.GetType().GetProperty("IsSuccess")!.GetValue(denied)!).IsFalse();
        var deniedError = denied.GetType().GetProperty("Error")!.GetValue(denied)!;
        await Assert.That(deniedError.GetType().GetProperty("Kind")!.GetValue(deniedError)!.ToString()).IsEqualTo("Forbidden");

        var resourceCs = StorageDomain.Printed(ResourceQualified);
        var resourceWarnings = ExportedCSharp.CompileWithWarningsAsErrors(
            "ActorQualifiedResourcePrinted", [("ActorQualifiedResource.cs", resourceCs)]);
        await Assert.That(string.Join("\n", resourceWarnings.Select(d => d.ToString()))).IsEmpty();
        var resourceAssembly = ExportedCSharp.CompileAndLoad(resourceCs, "ActorQualifiedResourcePrinted");
        var actorType = resourceAssembly.GetType("Employee")!;
        var actor = ExportedCSharp.CreateEntity(actorType, ("Email", "alice"), ("Department", "Logistics"), ("Active", true));
        var resourceOrderType = resourceAssembly.GetType("Order")!;
        var resourceOrder = ExportedCSharp.CreateEntity(resourceOrderType, ("Title", "T"));
        var resourcePrincipal = PrintedSupport.New(resourceAssembly, "Principal", "alice",
            (IReadOnlyList<string>)new[] { "warehouse" },
            (IReadOnlyDictionary<string, string>)new Dictionary<string, string> { ["Department"] = "Logistics" });
        var resourceShip = resourceOrderType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(m => m.Name == "Ship");
        var resourceArgs = resourceShip.GetParameters().Select(p => {
            if (p.ParameterType.FullName == "Poly.Runtime.Principal") return (object?)resourcePrincipal;
            if (p.Name!.StartsWith("__actor_", StringComparison.Ordinal)) return actor;
            return null;
        }).ToArray();
        var resourceShipped = resourceShip.Invoke(resourceOrder, resourceArgs)!;
        await Assert.That((bool)resourceShipped.GetType().GetProperty("IsSuccess")!.GetValue(resourceShipped)!).IsTrue();
    }

    [Test]
    public async Task QualifiedPolicy_StageRequire_UsesThePrincipalAndFailsClosed() {
        const string poly = """
            domain StageQualified
            Employee: actor {
              Email: Text key
              Department: Text claim
              Warehouse: policy { actor.Department is "Logistics" }
            }
            Order: entity {
              Title: Text
              Locked: stage require Employee.Warehouse {
                Approve: action { assign Title to "ok" }
              }
            }
            """;
        var executor = new ModuleInstanceExecutor(StorageDomain.Lowered(poly));
        var allowed = new Principal("alice", null, new Dictionary<string, string> { ["Department"] = "Logistics" });
        var created = executor.Create("Order", new Dictionary<string, object?> { ["Title"] = "T" }, allowed);
        await Assert.That(created.Succeeded).IsTrue();
        var refusedCreate = executor.Create("Order", new Dictionary<string, object?> { ["Title"] = "T" },
            new Principal("alice", null, new Dictionary<string, string> { ["Department"] = "Sales" }));
        await Assert.That(refusedCreate.Succeeded).IsFalse();
        await Assert.That(refusedCreate.Failure!.Kind).IsEqualTo(FailureKind.Forbidden);
        await Assert.That(executor.Invoke(created.Instance!, "Approve", null, allowed).Succeeded).IsTrue();
        var denied = executor.Invoke(created.Instance!, "Approve", null);
        await Assert.That(denied.Succeeded).IsFalse();
        await Assert.That(denied.Failure!.Kind).IsEqualTo(FailureKind.Unauthenticated);
    }

    [Test]
    public async Task QualifiedRequire_ToThisReadingPolicy_IsRefusedInAnalysis() {
        const string poly = """
            domain ActorQualifiedRefused
            Employee: actor {
              Id: Text key
              Nick: Text optional
              CanEdit: policy { actor.Id == Id or actor has role "Admin" }
            }
            Order: entity {
              Title: Text
              Approve: action require Employee.CanEdit { assign Title to "x" }
            }
            """;
        var errors = EvolvedDomain.ErrorsOf(poly);
        await Assert.That(errors.Any(d =>
            d.Code == DomainModelDiagnosticCodes.SemanticReferenceResolution
            && d.Node is QualifiedPolicyReference
            && d.Node.Location?.Line is > 0)).IsTrue();
    }

    [Test]
    public async Task ActorEntityPolicy_WithoutActorReference_IsNotAnActorPolicy_AndRunsAnonymous() {
        const string poly = """
            domain ActorPlainPolicy
            Employee: actor {
              Email: Text key
              Active: Boolean
              IsActive: policy { Active }
              Touch: action require IsActive { assign Active to false }
            }
            """;
        var (domain, analysis) = EvolvedDomain.FromDsl(poly);
        var metadata = analysis.GetMetadata<ActorAuthorizationMetadata>(domain)!;
        await Assert.That(metadata.Policies.Any(policy => policy.PolicyName == "IsActive")).IsFalse();
        var executor = new ModuleInstanceExecutor(StorageDomain.Lowered(poly));
        var created = executor.Create("Employee", new Dictionary<string, object?> {
            ["Email"] = "alice", ["Active"] = true,
        });
        await Assert.That(created.Succeeded).IsTrue();
        var touched = executor.Invoke(created.Instance!, "Touch");
        await Assert.That(touched.Succeeded).IsTrue();
        await Assert.That((bool)created.Instance!.Bag["Active"]!).IsFalse();
    }

    [Test]
    public async Task QualifiedPolicy_McpSimulate_UsesTheCallerPrincipal() {
        var harness = PolySurfaceHarness.New();
        var workspace = harness.Open("ActorQualified");
        var defined = harness.Define(workspace, PrincipalOnlyQualified);
        await Assert.That(defined.Success).IsTrue().Because(defined.Summary);
        var allowed = new Principal("alice", ["warehouse"], new Dictionary<string, string> { ["Department"] = "Logistics" });
        var wrong = new Principal("alice", ["reader"], new Dictionary<string, string> { ["Department"] = "Logistics" });

        var allowedRun = harness.SimulateWithPrincipal(workspace, """
            [{"op":"create","entity":"Order","properties":{"Title":"T"},"as":"o"},
             {"op":"invoke","instanceId":"o","action":"Ship"}]
            """, allowed);
        await Assert.That(allowedRun.Step(0).Ok).IsTrue().Because(allowedRun.Step(0).Summary);
        await Assert.That(allowedRun.Step(1).Ok).IsTrue().Because(allowedRun.Step(1).Summary);

        var wrongRun = harness.SimulateWithPrincipal(workspace, """
            [{"op":"create","entity":"Order","properties":{"Title":"T"},"as":"o"},
             {"op":"invoke","instanceId":"o","action":"Ship"}]
            """, wrong);
        await Assert.That(wrongRun.Step(0).Ok).IsTrue().Because(wrongRun.Step(0).Summary);
        await Assert.That(wrongRun.Step(1).Ok).IsFalse();
    }

    [Test]
    public async Task PublicActionUsingQualifiedActorPolicy_WorksWithActorUnexported() {
        const string poly = """
            domain PublicActorPolicy
            Employee: actor {
              Email: Text key
              Approver: policy { actor has role "approver" }
            }
            Order: public entity {
              Title: Text
              Approve: public action require Employee.Approver {
                assign Title to "approved"
              }
            }
            """;
        var (domain, analysis) = EvolvedDomain.FromDsl(poly);
        await Assert.That(analysis.HasErrors).IsFalse();
        await Assert.That(new DomainDslPrinter().Print(domain)).Contains("require Employee.Approver");
        var cs = StorageDomain.Printed(poly);
        var warnings = ExportedCSharp.CompileWithWarningsAsErrors("PublicActorPolicyPrinted", [("PublicActorPolicy.cs", cs)]);
        await Assert.That(string.Join("\n", warnings.Select(d => d.ToString()))).IsEmpty();
    }

    private const string SelfOrAdminDomain = """
        domain ActorSelfOrAdmin
        Employee: actor {
          Id: Text key
          Nick: Text optional
          CanEdit: policy { actor.Id == Id or actor has role "Admin" }
          Edit: action require CanEdit {
            assign Nick to "edited"
          }
        }
        """;

    [Test]
    public async Task SelfOrAdminPolicy_ThisIsTargetRecordAndActorIsCaller_OnVmAndPrintedCSharp() {
        var (domain, analysis) = EvolvedDomain.FromDsl(SelfOrAdminDomain);
        await Assert.That(analysis.HasErrors).IsFalse();
        var selfOrAdmin = analysis.GetMetadata<ActorAuthorizationMetadata>(domain)!.Policies
            .Single(policy => policy.PolicyName == "CanEdit");
        await Assert.That(selfOrAdmin.Kind).IsEqualTo(ActorPolicyKind.ResourceBased);
        await Assert.That(selfOrAdmin.ResourceTypeName).IsEqualTo("Employee");
        await Assert.That(selfOrAdmin.ReadsThis).IsTrue();

        var executor = new ModuleInstanceExecutor(StorageDomain.Lowered(SelfOrAdminDomain));
        var aliceCreate = executor.Create("Employee", new Dictionary<string, object?> { ["Id"] = "alice" });
        await Assert.That(aliceCreate.Succeeded).IsTrue();
        var bobCreate = executor.Create("Employee", new Dictionary<string, object?> { ["Id"] = "bob" });
        await Assert.That(bobCreate.Succeeded).IsTrue();
        var alice = aliceCreate.Instance!;
        var bob = bobCreate.Instance!;
        var alicePrincipal = new Principal("alice");
        var adminPrincipal = new Principal("admin", ["Admin"]);

        var selfEdit = executor.Invoke(alice, "Edit", null, alicePrincipal);
        await Assert.That(selfEdit.Succeeded).IsTrue();
        await Assert.That(alice.Bag["Nick"]).IsEqualTo("edited");

        var otherEdit = executor.Invoke(bob, "Edit", null, alicePrincipal);
        await Assert.That(otherEdit.Succeeded).IsFalse();
        await Assert.That(otherEdit.Failure!.Kind).IsEqualTo(FailureKind.Forbidden);
        var adminEdit = executor.Invoke(bob, "Edit", null, adminPrincipal);
        await Assert.That(adminEdit.Succeeded).IsTrue();
        await Assert.That(bob.Bag["Nick"]).IsEqualTo("edited");

        var carolCreate = executor.Create("Employee", new Dictionary<string, object?> { ["Id"] = "carol" });
        await Assert.That(carolCreate.Succeeded).IsTrue();
        var noPrincipal = executor.Invoke(carolCreate.Instance!, "Edit");
        await Assert.That(noPrincipal.Succeeded).IsFalse();
        await Assert.That(noPrincipal.Failure!.Kind).IsEqualTo(FailureKind.Unauthenticated);

        var cs = StorageDomain.Printed(SelfOrAdminDomain);
        var warnings = ExportedCSharp.CompileWithWarningsAsErrors("ActorSelfOrAdminPrinted", [("ActorSelfOrAdmin.cs", cs)]);
        await Assert.That(string.Join("\n", warnings.Select(d => d.ToString()))).IsEmpty();
        var assembly = ExportedCSharp.CompileAndLoad(cs, "ActorSelfOrAdminPrinted");
        var employeeType = assembly.GetType("Employee")!;
        var printedAlice = ExportedCSharp.CreateEntity(employeeType, ("Id", "alice"));
        var printedBob = ExportedCSharp.CreateEntity(employeeType, ("Id", "bob"));
        var edit = employeeType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(method => method.Name == "Edit");
        object?[] Arguments(Assembly a, string? principalId, string? role) {
            var principal = principalId is null
                ? null
                : PrintedSupport.New(a, "Principal", principalId,
                    (IReadOnlyList<string>)(role is null ? Array.Empty<string>() : new[] { role }),
                    (IReadOnlyDictionary<string, string>)new Dictionary<string, string>());
            return edit.GetParameters().Select(parameter =>
                parameter.ParameterType.FullName == "Poly.Runtime.Principal" ? principal : null).ToArray();
        }
        static string KindOf(object result) {
            var error = result.GetType().GetProperty("Error")!.GetValue(result)!;
            return error.GetType().GetProperty("Kind")!.GetValue(error)!.ToString()!;
        }
        var printedSelf = edit.Invoke(printedAlice, Arguments(assembly, "alice", null))!;
        await Assert.That((bool)printedSelf.GetType().GetProperty("IsSuccess")!.GetValue(printedSelf)!).IsTrue();
        await Assert.That(employeeType.GetProperty("Nick")!.GetValue(printedAlice)).IsEqualTo("edited");

        var printedOther = edit.Invoke(printedBob, Arguments(assembly, "alice", null))!;
        await Assert.That((bool)printedOther.GetType().GetProperty("IsSuccess")!.GetValue(printedOther)!).IsFalse();
        await Assert.That(KindOf(printedOther)).IsEqualTo("Forbidden");

        var printedAdmin = edit.Invoke(printedBob, Arguments(assembly, "admin", "Admin"))!;
        await Assert.That((bool)printedAdmin.GetType().GetProperty("IsSuccess")!.GetValue(printedAdmin)!).IsTrue();

        var printedBobAgain = ExportedCSharp.CreateEntity(employeeType, ("Id", "carol"));
        var printedNoPrincipal = edit.Invoke(printedBobAgain, Arguments(assembly, null, null))!;
        await Assert.That((bool)printedNoPrincipal.GetType().GetProperty("IsSuccess")!.GetValue(printedNoPrincipal)!).IsFalse();
        await Assert.That(KindOf(printedNoPrincipal)).IsEqualTo("Unauthenticated");
    }

    [Test]
    public async Task GeneratedAuthorization_ForeignStoredActorPolicy_CompilesAndResolvesCallerRow() {
        const string poly = """
            domain ActorForeignPolicy
            uses sqlite
            Employee: actor {
              Email: Text key
              Nick: Text optional
            }
            Order: entity {
              Title: Text
              Boss: policy { actor.Nick is "boss" }
            }
            """;
        var result = new Poly.Compilation.PolyCompiler(
                Poly.Extensions.Product.ProductCatalog.Catalog,
                new Poly.DomainModeling.Compile.SessionOptions(
                    Poly.Extensions.Product.ProductCatalog.Catalog,
                    Poly.Extensions.Product.ProductCatalog.AuthoringSeed))
            .Compile(poly, "actor.poly", CancellationToken.None);
        await Assert.That(result.Domain).IsNotNull();
        var domain = result.Domain!;
        var models = Poly.Extensions.Product.DerivedDomainModels.Require(domain, result.Analysis!);
        var generator = new Poly.Extensions.Product.MinimalApiGenerator(
            domain, result.Analysis!, models, vendor: "sqlite", catalog: result.Catalog?.Index);
        var units = generator.GenerateHostUnits($"{domain.Name}DbContext");
        var source = units.AuthorizationSource!;
        await Assert.That(source).Contains("_db.Set<global::ActorForeignPolicy.Employee>()");
        await Assert.That(source).Contains("SingleOrDefaultAsync");
        await Assert.That(source).Contains("resource.Boss(__actorRow0, principal)");
        await Assert.That(source).Contains("AddScoped<global::Microsoft.AspNetCore.Authorization.IAuthorizationHandler");
        await Assert.That(result.Files.Any(file => file.FileName == "ActorForeignPolicyAuthorization.cs")).IsTrue();
    }

    [Test]
    public async Task HttpHost_ActorPolicyQuery_IsGeneratedWithHostAuth() {
        const string poly = """
            domain ActorHttpPolicy
            uses sqlite
            uses http
            Employee: actor {
              Email: Text key
              Nick: Text optional
            }
            Order: public entity {
              Title: Text
              Boss: policy { actor.Nick is "boss" }
            }
            """;
        var compiled = new Poly.Compilation.HostCompilation(
                Poly.Extensions.Product.ProductCatalog.Create,
                Poly.Extensions.Product.ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(poly, Poly.Compilation.CompileMode.All, Poly.Compilation.DbmsPack.Sqlite);
        await Assert.That(compiled.Success).IsTrue().Because(string.Join("; ", compiled.Errors ?? []));
        var program = compiled.Files!.Single(file => file.FileName == "Program.cs").Source;
        await Assert.That(program).Contains("AddActorAuthorization");
        await Assert.That(program).Contains("AddJwtBearer");
        await Assert.That(program).Contains("UseAuthentication");
        await Assert.That(program).Contains("UseAuthorization");
    }

    [Test]
    public async Task GeneratedAuthorization_PrincipalOnly_CompilesAndEvaluates() {
        var generated = CompileGeneratedAuthorization(ActorAuthorizationDomain, out var assembly);
        await Assert.That(generated.Source).Contains("options.AddPolicy(\"ActorAuth.Auditor.IsAuditor\", policy =>");
        await Assert.That(generated.Source).Contains("policy.AddRequirements(AuditorIsAuditorRequirement.Instance)");
        await Assert.That(generated.Source).Contains("static readonly AuditorIsAuditorRequirement Instance = new()");
        await Assert.That(generated.Source).Contains("__AuthorizeIsAuditor(principal)");
        await Assert.That(generated.Source).DoesNotContain("ResourceBased");
        await Assert.That(generated.Source).DoesNotContain("DbContext");
        await Assert.That(generated.Source).DoesNotContain("SingleOrDefault");
        await Assert.That(generated.Source).Contains("ActorAuth.Auditor.IsAuditor.Unauthenticated");
        await Assert.That(generated.Source).Contains("ActorAuth.Auditor.IsAuditor.Forbidden");

        var services = new ServiceCollection();
        using var provider = BuildServices(assembly, services);
        var authorization = provider.GetRequiredService<IAuthorizationService>();
        var allowed = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, "alice"),
            new Claim(ClaimTypes.Role, "auditor"),
            new Claim("Region", "north"),
        ], "test"));
        var denied = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, "alice"),
            new Claim(ClaimTypes.Role, "reader"),
            new Claim("Region", "north"),
        ], "test"));
        var anonymous = new ClaimsPrincipal(new ClaimsIdentity());

        var allowedResult = await authorization.AuthorizeAsync(allowed, "ActorAuth.Auditor.IsAuditor");
        await Assert.That(allowedResult.Succeeded).IsTrue();
        var deniedResult = await authorization.AuthorizeAsync(denied, "ActorAuth.Auditor.IsAuditor");
        await Assert.That(deniedResult.Succeeded).IsFalse();
        await Assert.That(deniedResult.Failure!.FailureReasons.Count).IsGreaterThan(0);
        var anonymousResult = await authorization.AuthorizeAsync(anonymous, "ActorAuth.Auditor.IsAuditor");
        await Assert.That(anonymousResult.Succeeded).IsFalse();
        await Assert.That(anonymousResult.Failure!.FailureReasons.Count).IsGreaterThan(0);
        var noSubject = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.Name, "alice"),
            new Claim(ClaimTypes.Role, "auditor"),
            new Claim("Region", "north"),
        ], "test"));
        var noSubjectResult = await authorization.AuthorizeAsync(noSubject, "ActorAuth.Auditor.IsAuditor");
        await Assert.That(noSubjectResult.Succeeded).IsFalse();
    }

    [Test]
    public async Task GeneratedAuthorization_ResourceBased_CompilesAndEvaluatesAgainstLoadedResource() {
        var generated = CompileGeneratedAuthorization(ResourceAuthorizationDomain, out var assembly);
        await Assert.That(generated.Source).Contains("options.AddPolicy(\"ActorQualifiedResource.Employee.Warehouse\", policy =>");
        await Assert.That(generated.Source).Contains("AuthorizationHandler<EmployeeWarehouseRequirement, global::ActorQualifiedResource.Employee>");
        await Assert.That(generated.Source).Contains("resource.Warehouse(principal)");
        await Assert.That(generated.Source).DoesNotContain("DbContext");
        await Assert.That(generated.Source).DoesNotContain("SingleOrDefault");
        await Assert.That(generated.Source).Contains("ActorQualifiedResource.Employee.Warehouse.Unauthenticated");
        await Assert.That(generated.Source).Contains("ActorQualifiedResource.Employee.Warehouse.Forbidden");

        var services = new ServiceCollection();
        using var provider = BuildServices(assembly, services);
        var authorization = provider.GetRequiredService<IAuthorizationService>();
        var user = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, "alice"),
            new Claim(ClaimTypes.Role, "warehouse"),
        ], "test"));
        var employeeType = assembly.GetType("ActorQualifiedResource.Employee")!;
        var active = ExportedCSharp.CreateEntity(employeeType, ("Email", "alice"), ("Department", "Logistics"), ("Active", true));
        var inactive = ExportedCSharp.CreateEntity(employeeType, ("Email", "alice"), ("Department", "Logistics"), ("Active", false));

        var allowed = await authorization.AuthorizeAsync(user, active, "ActorQualifiedResource.Employee.Warehouse");
        await Assert.That(allowed.Succeeded).IsTrue();
        var denied = await authorization.AuthorizeAsync(user, inactive, "ActorQualifiedResource.Employee.Warehouse");
        await Assert.That(denied.Succeeded).IsFalse();
        await Assert.That(denied.Failure!.FailureReasons.Count).IsGreaterThan(0);
        var anonymous = await authorization.AuthorizeAsync(new ClaimsPrincipal(new ClaimsIdentity()), active,
            "ActorQualifiedResource.Employee.Warehouse");
        await Assert.That(anonymous.Succeeded).IsFalse();
        await Assert.That(anonymous.Failure!.FailureReasons.Count).IsGreaterThan(0);
    }

    [Test]
    public async Task GeneratedAuthorization_SelfOrAdmin_ResourceHandler_CompilesAndEvaluates() {
        const string poly = """
            domain ActorSelfOrAdminAuth
            uses sqlite
            Employee: actor {
              Id: Text key
              Nick: Text optional
              CanEdit: policy { actor.Id == Id or actor has role "Admin" }
              Edit: action require CanEdit {
                assign Nick to "edited"
              }
            }
            """;
        var generated = CompileGeneratedAuthorization(poly, out var assembly);
        await Assert.That(generated.Source).Contains("options.AddPolicy(\"ActorSelfOrAdminAuth.Employee.CanEdit\", policy =>");
        await Assert.That(generated.Source).Contains("AuthorizationHandler<EmployeeCanEditRequirement, global::ActorSelfOrAdminAuth.Employee>");
        await Assert.That(generated.Source).Contains("resource.CanEdit(principal)");
        await Assert.That(generated.Source).DoesNotContain("DbContext");
        await Assert.That(generated.Source).DoesNotContain("SingleOrDefault");

        var services = new ServiceCollection();
        using var provider = BuildServices(assembly, services);
        var authorization = provider.GetRequiredService<IAuthorizationService>();
        var employeeType = assembly.GetType("ActorSelfOrAdminAuth.Employee")!;
        var aliceRecord = ExportedCSharp.CreateEntity(employeeType, ("Id", "alice"));
        var bobRecord = ExportedCSharp.CreateEntity(employeeType, ("Id", "bob"));
        ClaimsPrincipal User(string id, params string[] roles) {
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, id) };
            claims.AddRange(roles.Select(role => new Claim(ClaimTypes.Role, role)));
            return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
        }
        var alice = User("alice");
        var admin = User("admin", "Admin");

        var selfResult = await authorization.AuthorizeAsync(alice, aliceRecord, "ActorSelfOrAdminAuth.Employee.CanEdit");
        await Assert.That(selfResult.Succeeded).IsTrue();
        var otherResult = await authorization.AuthorizeAsync(alice, bobRecord, "ActorSelfOrAdminAuth.Employee.CanEdit");
        await Assert.That(otherResult.Succeeded).IsFalse();
        await Assert.That(otherResult.Failure!.FailureReasons.Any(reason =>
            reason.Message.EndsWith(".Forbidden", StringComparison.Ordinal))).IsTrue();
        var adminResult = await authorization.AuthorizeAsync(admin, bobRecord, "ActorSelfOrAdminAuth.Employee.CanEdit");
        await Assert.That(adminResult.Succeeded).IsTrue();
        var anonymous = await authorization.AuthorizeAsync(new ClaimsPrincipal(new ClaimsIdentity()), aliceRecord,
            "ActorSelfOrAdminAuth.Employee.CanEdit");
        await Assert.That(anonymous.Succeeded).IsFalse();
        await Assert.That(anonymous.Failure!.FailureReasons.Any(reason =>
            reason.Message.EndsWith(".Unauthenticated", StringComparison.Ordinal))).IsTrue();
    }

    private static ServiceProvider BuildServices(Assembly assembly, IServiceCollection services) {
        var authType = assembly.GetTypes().Single(type => type.Name == "ActorAuthorization");
        var add = authType.GetMethod("AddActorAuthorization", BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException("Generated AddActorAuthorization not found.");
        add.Invoke(null, [services]);
        services.AddLogging();
        return services.BuildServiceProvider();
    }

    private sealed record GeneratedAuthorization(string Source, Assembly Assembly);

    private static GeneratedAuthorization CompileGeneratedAuthorization(string poly, out Assembly assembly) {
        var result = new Poly.Compilation.PolyCompiler(
                Poly.Extensions.Product.ProductCatalog.Catalog,
                new Poly.DomainModeling.Compile.SessionOptions(
                    Poly.Extensions.Product.ProductCatalog.Catalog,
                    Poly.Extensions.Product.ProductCatalog.AuthoringSeed))
            .Compile(poly, "actor.poly", CancellationToken.None);
        if (result.Domain is null || result.Analysis is null)
            throw new InvalidOperationException("Domain compile failed: "
                + string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        var domain = result.Domain;
        var models = Poly.Extensions.Product.DerivedDomainModels.Require(domain, result.Analysis);
        var generator = new Poly.Extensions.Product.MinimalApiGenerator(
            domain, result.Analysis, models, vendor: "sqlite", catalog: result.Catalog?.Index);
        var units = generator.GenerateHostUnits($"{domain.Name}DbContext");
        var source = units.AuthorizationSource
            ?? throw new InvalidOperationException("No generated authorization source.");
        var files = result.Files
            .Where(file => file.FileName.EndsWith(".cs", StringComparison.Ordinal)
                && !string.Equals(file.FileName, "Program.cs", StringComparison.Ordinal)
                && !string.Equals(file.FileName, $"{domain.Name}Authorization.cs", StringComparison.Ordinal))
            .Select(file => (file.FileName, file.Source))
            .ToList();
        if (!files.Any(file => string.Equals(file.FileName, "Poly.Runtime.cs", StringComparison.Ordinal)))
            files.Add(("Poly.Runtime.cs", SupportSides.SupportUnitText()));
        files.Add(($"{domain.Name}Authorization.cs", source));
        var trees = files.Select(file => CSharpSyntaxTree.ParseText(file.Source, path: file.FileName)).ToArray();
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            .WithGeneralDiagnosticOption(ReportDiagnostic.Error);
        var compilation = CSharpCompilation.Create("ActorAuthorizationGenerated", trees, RoslynReferences.Host, options);
        using var pe = new MemoryStream();
        var emit = compilation.Emit(pe);
        var errors = emit.Diagnostics
            .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .Select(d => $"{d.Location.SourceTree?.FilePath}: {d}")
            .ToList();
        if (!emit.Success)
            throw new InvalidOperationException(string.Join("\n", errors));
        pe.Position = 0;
        assembly = new AssemblyLoadContext("ActorAuthorizationGenerated", isCollectible: true).LoadFromStream(pe);
        return new GeneratedAuthorization(source, assembly);
    }

    private sealed class AmbiguousResolver : IActorResolver {
        public ActorResolution Resolve(ActorResolutionRequest request) => ActorResolution.Ambiguous;
    }
}
