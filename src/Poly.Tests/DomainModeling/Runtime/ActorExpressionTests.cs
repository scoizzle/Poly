using System.Reflection;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Runtime;
using Poly.Extensions.Dsl;
using Poly.Tests.TestHelpers;
using CompileMode = Poly.Compilation.CompileMode;
using Compiler = Poly.Compilation.HostCompilation;
using DbmsPack = Poly.Compilation.DbmsPack;

namespace Poly.Tests.DomainModeling.Runtime;

/// <summary>
/// #1504 slice 3: the actor expression root in policies, guards and scalar action effects,
/// identity semantics and D7 auth failures (VM + printed C#).
/// </summary>
public sealed class ActorExpressionTests {
    private const string ApprovalDomain = """
        domain ActorApproval

        Employee: actor {
          Email: Text key
          Department: Text claim
        }

        Order: entity {
          Title: Text
          Submitter: Text
          ReviewedById: Text optional
          NotSelfApproval: policy { actor != Submitter }
          ReviewerOnly: policy { actor has role "reviewer" }
          DeptOps: policy { actor.Department == "ops" }
          Approve: action require NotSelfApproval {
            assign ReviewedById to actor.Id
          }
          Review: action require ReviewerOnly {
            assign ReviewedById to actor.Id
          }
          CheckDept: action require DeptOps {
            assign ReviewedById to actor.Id
          }
        }
        """;

    private static ModuleInstanceExecutor Executor(string poly) =>
        new(StorageDomain.Lowered(poly));

    private static Principal Alice => new("alice", ["reviewer"], new Dictionary<string, string> { ["Department"] = "ops" });

    [Test]
    public async Task ActorExpressions_ParseAndPrintCanonicalRoundTrip() {
        var (domain, analysis) = EvolvedDomain.FromDsl(ApprovalDomain);
        await Assert.That(analysis.HasErrors).IsFalse();
        var printed = new DomainDslPrinter().Print(domain);
        await Assert.That(printed).Contains("actor is not Submitter");
        await Assert.That(printed).Contains("actor has role \"reviewer\"");
        await Assert.That(printed).Contains("actor.Department is \"ops\"");
        await Assert.That(printed).Contains("actor.Id");
        var (reparsed, reanalysis) = EvolvedDomain.FromDsl(printed);
        await Assert.That(reanalysis.HasErrors).IsFalse();
        await Assert.That(new DomainDslPrinter().Print(reparsed)).IsEqualTo(printed);
    }

    [Test]
    public async Task ActorGuard_IdentityAndEffect_WithPrincipalAndResolvedActor() {
        var executor = Executor(ApprovalDomain);
        var employee = executor.Create("Employee", new Dictionary<string, object?> {
            ["Email"] = "alice",
            ["Department"] = "ops",
        }).Instance!;
        var order = executor.Create("Order", new Dictionary<string, object?> {
            ["Title"] = "T",
            ["Submitter"] = "bob",
        }).Instance!;

        var approved = executor.Invoke(order, "Approve", null, Alice);
        await Assert.That(approved.Succeeded).IsTrue();
        await Assert.That(approved.Error).IsNull();
        await Assert.That(order.Bag["ReviewedById"]).IsEqualTo("alice");
        await Assert.That(ReferenceEquals(employee, executor.ResolveActor("Employee", Alice).Instance)).IsTrue();
    }

    [Test]
    public async Task ActorGuard_NoPrincipal_AndMissingOrAmbiguousActor_AreUnauthenticated() {
        var executor = Executor(ApprovalDomain);
        executor.Create("Employee", new Dictionary<string, object?> { ["Email"] = "alice", ["Department"] = "ops" });
        var order = executor.Create("Order", new Dictionary<string, object?> {
            ["Title"] = "T",
            ["Submitter"] = "bob",
        }).Instance!;

        var noPrincipal = executor.Invoke(order, "Approve");
        await Assert.That(noPrincipal.Succeeded).IsFalse();
        await Assert.That(noPrincipal.Failure!.Kind).IsEqualTo(FailureKind.Unauthenticated);
        await Assert.That(order.Bag["ReviewedById"]).IsNull();

        var missingActor = executor.Invoke(order, "Approve", null, new Principal("carol"));
        await Assert.That(missingActor.Succeeded).IsFalse();
        await Assert.That(missingActor.Failure!.Kind).IsEqualTo(FailureKind.Unauthenticated);

        var ambiguousExecutor = new ModuleInstanceExecutor(
            StorageDomain.Lowered(ApprovalDomain), new AmbiguousResolver());
        var ambiguousOrder = ambiguousExecutor.Create("Order", new Dictionary<string, object?> {
            ["Title"] = "T",
            ["Submitter"] = "bob",
        }).Instance!;
        var ambiguous = ambiguousExecutor.Invoke(ambiguousOrder, "Approve", null, Alice);
        await Assert.That(ambiguous.Succeeded).IsFalse();
        await Assert.That(ambiguous.Failure!.Kind).IsEqualTo(FailureKind.Unauthenticated);
        await Assert.That(ambiguousOrder.Bag["ReviewedById"]).IsNull();
    }

    [Test]
    public async Task ActorPolicy_DeniedWithPrincipal_IsForbidden_WithPolicyCode() {
        var executor = Executor(ApprovalDomain);
        executor.Create("Employee", new Dictionary<string, object?> { ["Email"] = "alice", ["Department"] = "ops" });
        var order = executor.Create("Order", new Dictionary<string, object?> {
            ["Title"] = "T",
            ["Submitter"] = "alice",
        }).Instance!;

        var denied = executor.Invoke(order, "Approve", null, Alice);
        await Assert.That(denied.Succeeded).IsFalse();
        await Assert.That(denied.Failure!.Kind).IsEqualTo(FailureKind.Forbidden);
        await Assert.That(denied.Failure!.Guard).IsEqualTo("NotSelfApproval");
        await Assert.That(denied.Failure!.Code).IsEqualTo("ActorApproval.Order.Approve.NotSelfApproval");
        await Assert.That(denied.FailedGuards).IsEquivalentTo(new[] { "NotSelfApproval" });
        await Assert.That(order.Bag["ReviewedById"]).IsNull();
    }

    [Test]
    public async Task ActorRoleAndClaim_ReadFromPrincipal() {
        var executor = Executor(ApprovalDomain);
        executor.Create("Employee", new Dictionary<string, object?> { ["Email"] = "alice", ["Department"] = "ops" });
        var order = executor.Create("Order", new Dictionary<string, object?> {
            ["Title"] = "T",
            ["Submitter"] = "bob",
        }).Instance!;

        var reviewed = executor.Invoke(order, "Review", null, Alice);
        await Assert.That(reviewed.Succeeded).IsTrue();
        await Assert.That(order.Bag["ReviewedById"]).IsEqualTo("alice");

        var checkedDept = executor.Invoke(order, "CheckDept", null, Alice);
        await Assert.That(checkedDept.Succeeded).IsTrue();

        var noRole = executor.Invoke(order, "Review", null, new Principal("alice", ["reader"], new Dictionary<string, string> { ["Department"] = "ops" }));
        await Assert.That(noRole.Succeeded).IsFalse();
        await Assert.That(noRole.Failure!.Kind).IsEqualTo(FailureKind.Forbidden);
        await Assert.That(noRole.Failure!.Guard).IsEqualTo("ReviewerOnly");
    }

    private sealed class AmbiguousResolver : IActorResolver {
        public ActorResolution Resolve(ActorResolutionRequest request) => ActorResolution.Ambiguous;
    }

    [Test]
    public async Task ActorGuard_PrintedCSharp_AgreesWithVm() {
        var (domain, analysis, session) = StorageDomain.FromDsl(ApprovalDomain);
        var cs = new Poly.Extensions.CSharp.CSharpGenerator().Generate(session.Lower(domain, analysis.RequireClean()));
        var warningErrors = ExportedCSharp.CompileWithWarningsAsErrors(
            "ActorPrintedWarnings", [("ActorApproval.cs", cs)]);
        await Assert.That(string.Join("\n", warningErrors.Select(d => d.ToString()))).IsEmpty();
        var assembly = ExportedCSharp.CompileAndLoad(cs, "ActorPrinted");
        var employeeType = assembly.GetType("Employee")!;
        var orderType = assembly.GetType("Order")!;
        var employee = ExportedCSharp.CreateEntity(employeeType, ("Email", "alice"), ("Department", "ops"));
        var order = ExportedCSharp.CreateEntity(orderType, ("Title", "T"), ("Submitter", "bob"));
        var principal = PrintedSupport.New(assembly, "Principal", "alice",
            (IReadOnlyList<string>)new[] { "reviewer" },
            (IReadOnlyDictionary<string, string>)new Dictionary<string, string> { ["Department"] = "ops" });

        var invoke = orderType.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
            .First(m => m.Name == "Approve");
        var args = invoke.GetParameters().Select(p => {
            if (p.ParameterType.FullName == "Poly.Runtime.Principal") return (object?)principal;
            if (p.Name!.StartsWith("__actor_", StringComparison.Ordinal)) return employee;
            return null;
        }).ToArray();
        var result = invoke.Invoke(order, args)!;
        await Assert.That((bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!).IsTrue();
        await Assert.That(orderType.GetProperty("ReviewedById")!.GetValue(order)).IsEqualTo("alice");

        var selfOrder = ExportedCSharp.CreateEntity(orderType, ("Title", "T"), ("Submitter", "alice"));
        var denied = invoke.Invoke(selfOrder, args)!;
        await Assert.That((bool)denied.GetType().GetProperty("IsSuccess")!.GetValue(denied)!).IsFalse();
        var error = denied.GetType().GetProperty("Error")!.GetValue(denied)!;
        await Assert.That(error.GetType().GetProperty("Kind")!.GetValue(error)!.ToString()).IsEqualTo("Forbidden");
        await Assert.That(error.GetType().GetProperty("Guard")!.GetValue(error)).IsEqualTo("NotSelfApproval");
        await Assert.That(error.GetType().GetProperty("Code")!.GetValue(error)).IsEqualTo("ActorApproval.Order.Approve.NotSelfApproval");

        var noPrincipalArgs = invoke.GetParameters().Select(p => {
            if (p.ParameterType.FullName == "Poly.Runtime.Principal") return (object?)null;
            if (p.Name!.StartsWith("__actor_", StringComparison.Ordinal)) return null;
            return null;
        }).ToArray();
        var unauth = invoke.Invoke(order, noPrincipalArgs)!;
        await Assert.That((bool)unauth.GetType().GetProperty("IsSuccess")!.GetValue(unauth)!).IsFalse();
        var unauthError = unauth.GetType().GetProperty("Error")!.GetValue(unauth)!;
        await Assert.That(unauthError.GetType().GetProperty("Kind")!.GetValue(unauthError)!.ToString()).IsEqualTo("Unauthenticated");

        object?[] ArgsFor(MethodInfo method, object? printedPrincipal, object? actor) =>
            method.GetParameters().Select(p => {
                if (p.ParameterType.FullName == "Poly.Runtime.Principal") return printedPrincipal;
                if (p.Name!.StartsWith("__actor_", StringComparison.Ordinal)) return actor;
                return null;
            }).ToArray();
        MethodInfo Action(string name) => orderType
            .GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
            .First(m => m.Name == name);

        var review = Action("Review");
        var reviewed = review.Invoke(order, ArgsFor(review, principal, employee))!;
        await Assert.That((bool)reviewed.GetType().GetProperty("IsSuccess")!.GetValue(reviewed)!).IsTrue();
        var reader = PrintedSupport.New(assembly, "Principal", "alice",
            (IReadOnlyList<string>)new[] { "reader" },
            (IReadOnlyDictionary<string, string>)new Dictionary<string, string> { ["Department"] = "ops" });
        var deniedRole = review.Invoke(order, ArgsFor(review, reader, employee))!;
        await Assert.That((bool)deniedRole.GetType().GetProperty("IsSuccess")!.GetValue(deniedRole)!).IsFalse();
        await Assert.That(deniedRole.GetType().GetProperty("Error")!.GetValue(deniedRole)!
            .GetType().GetProperty("Kind")!.GetValue(deniedRole.GetType().GetProperty("Error")!.GetValue(deniedRole))!.ToString())
            .IsEqualTo("Forbidden");

        var checkDept = Action("CheckDept");
        var checkedDept = checkDept.Invoke(order, ArgsFor(checkDept, principal, employee))!;
        await Assert.That((bool)checkedDept.GetType().GetProperty("IsSuccess")!.GetValue(checkedDept)!).IsTrue();
    }

    [Test]
    public async Task PrincipalOnlyActor_ReadsRolesClaimsAndId_WithNoStoredRow() {
        const string poly = """
            domain PrincipalOnlyActor
            Auditor: actor {
              Subject: Text key
              Region: Text claim
            }
            Ticket: entity {
              Title: Text
              Note: Text optional
              IsOps: policy { actor.Region == "ops" }
              IsAuditor: policy { actor has role "auditor" }
              Mine: policy { actor.Id == "alice" }
              Stamp: action require IsAuditor {
                assign Note to actor.Id
              }
            }
            """;
        var (domain, analysis) = EvolvedDomain.FromDsl(poly);
        await Assert.That(analysis.HasErrors).IsFalse();
        var auditor = domain.Types.OfType<Entity>().Single(e => e.Name == "Auditor");
        await Assert.That(analysis.GetMetadata<EntityStructureMetadata>(auditor)!.ActorStorage)
            .IsEqualTo(ActorStorageMode.PrincipalOnly);

        var executor = Executor(poly);
        var ticket = executor.Create("Ticket", new Dictionary<string, object?> { ["Title"] = "T" }).Instance!;
        var principal = new Principal("alice", ["auditor"], new Dictionary<string, string> { ["Region"] = "ops" });
        await Assert.That(executor.Invoke(ticket, "Stamp", null, principal).Succeeded).IsTrue();
        await Assert.That(ticket.Bag["Note"]).IsEqualTo("alice");
        await Assert.That(executor.EvaluatePolicy(ticket, "IsOps", principal)).IsTrue();
        await Assert.That(executor.EvaluatePolicy(ticket, "Mine", principal)).IsTrue();
    }

    [Test]
    public async Task InlineActorGuard_AndDirectScalarEffect_ReturnAuthFailures() {
        const string poly = """
            domain InlineActor
            Employee: actor {
              Email: Text key
            }
            Task: entity {
              Title: Text
              Submitter: Text
              ReviewerId: Text optional
              Approve: action require actor != Submitter {
                assign ReviewerId to actor.Id
              }
              Stamp: action {
                assign ReviewerId to actor.Id
              }
            }
            """;
        var executor = Executor(poly);
        executor.Create("Employee", new Dictionary<string, object?> { ["Email"] = "alice" });
        var task = executor.Create("Task", new Dictionary<string, object?> { ["Title"] = "T", ["Submitter"] = "bob" }).Instance!;

        var ok = executor.Invoke(task, "Approve", null, new Principal("alice"));
        await Assert.That(ok.Succeeded).IsTrue();
        await Assert.That(task.Bag["ReviewerId"]).IsEqualTo("alice");

        var self = executor.Create("Task", new Dictionary<string, object?> { ["Title"] = "T", ["Submitter"] = "alice" }).Instance!;
        var denied = executor.Invoke(self, "Approve", null, new Principal("alice"));
        await Assert.That(denied.Succeeded).IsFalse();
        await Assert.That(denied.Failure!.Kind).IsEqualTo(FailureKind.Forbidden);
        await Assert.That(self.Bag["ReviewerId"]).IsNull();

        var noPrincipal = executor.Invoke(task, "Approve");
        await Assert.That(noPrincipal.Succeeded).IsFalse();
        await Assert.That(noPrincipal.Failure!.Kind).IsEqualTo(FailureKind.Unauthenticated);

        // A scalar stamp with actor.Id needs only the principal, never an actor row lookup.
        await Assert.That(executor.ExtraParameters("Task", "Stamp").Select(p => p.Name).ToArray())
            .IsEquivalentTo(new[] { "__principal" });
        var stamped = executor.Invoke(self, "Stamp", null, new Principal("alice"));
        await Assert.That(stamped.Succeeded).IsTrue();
        await Assert.That(self.Bag["ReviewerId"]).IsEqualTo("alice");
        var unstamped = executor.Create("Task", new Dictionary<string, object?> { ["Title"] = "T", ["Submitter"] = "bob" }).Instance!;
        var noPrincipalStamp = executor.Invoke(unstamped, "Stamp");
        await Assert.That(noPrincipalStamp.Succeeded).IsFalse();
        await Assert.That(noPrincipalStamp.Failure!.Kind).IsEqualTo(FailureKind.Unauthenticated);
        await Assert.That(unstamped.Bag["ReviewerId"]).IsNull();
    }

    [Test]
    public async Task ClaimRead_PrincipalFirst_ThenStoredActorRow_AndNonClaimPropertyReadsRow() {
        const string poly = """
            domain ClaimFallback
            Employee: actor {
              Email: Text key
              Department: Text claim
              DisplayName: Text
            }
            Ticket: entity {
              Title: Text
              DeptFromPrincipal: policy { actor.Department == "ops" }
              DeptFromRow: policy { actor.Department == "rowdept" }
              NameFromRow: policy { actor.DisplayName == "Alice" }
            }
            """;
        var (domain, analysis) = EvolvedDomain.FromDsl(poly);
        await Assert.That(analysis.HasErrors).IsFalse();
        var executor = Executor(poly);
        executor.Create("Employee", new Dictionary<string, object?> {
            ["Email"] = "alice",
            ["Department"] = "rowdept",
            ["DisplayName"] = "Alice",
        });
        var ticket = executor.Create("Ticket", new Dictionary<string, object?> { ["Title"] = "T" }).Instance!;

        var withClaim = new Principal("alice", null, new Dictionary<string, string> { ["Department"] = "ops" });
        await Assert.That(executor.EvaluatePolicy(ticket, "DeptFromPrincipal", withClaim)).IsTrue();
        await Assert.That(executor.EvaluatePolicy(ticket, "DeptFromRow", withClaim)).IsFalse();
        await Assert.That(executor.EvaluatePolicy(ticket, "NameFromRow", withClaim)).IsTrue();

        var noClaims = new Principal("alice");
        await Assert.That(executor.EvaluatePolicy(ticket, "DeptFromRow", noClaims)).IsTrue();
        await Assert.That(executor.EvaluatePolicy(ticket, "DeptFromPrincipal", noClaims)).IsFalse();

        // No row for this principal: a claim still reads from the principal alone (D4).
        var principalOnly = new Principal("nobody", null, new Dictionary<string, string> { ["Department"] = "ops" });
        await Assert.That(executor.EvaluatePolicy(ticket, "DeptFromPrincipal", principalOnly)).IsTrue();
        var refused = executor.TryEvaluatePolicy(ticket, "NameFromRow", principalOnly);
        await Assert.That(refused is PolicyRefused).IsTrue();
        if (refused is PolicyRefused refusedActor) {
            await Assert.That(refusedActor.Kind).IsEqualTo(FailureKind.Unauthenticated);
            await Assert.That(refusedActor.Code).IsNotNull();
        }

        // No principal fails closed for an actor policy.
        var noPrincipal = executor.TryEvaluatePolicy(ticket, "DeptFromPrincipal");
        await Assert.That(noPrincipal is PolicyRefused).IsTrue();
        if (noPrincipal is PolicyRefused refusedNoPrincipal)
            await Assert.That(refusedNoPrincipal.Kind).IsEqualTo(FailureKind.Unauthenticated);
    }

    [Test]
    public async Task ActorIdentity_ComparesEntityReferencesByKey() {
        const string poly = """
            domain ActorEntityRef
            Employee: actor {
              Email: Text key
            }
            Job: entity {
              Title: Text
              Submitter: Employee
              SameSubmitter: policy { actor == Submitter }
              Submit: action require not SameSubmitter {
                assign Title to Title
              }
            }
            """;
        var (domain, analysis) = EvolvedDomain.FromDsl(poly);
        if (analysis.HasErrors)
            throw new InvalidOperationException(string.Join("; ", analysis.Diagnostics.Select(d => d.Message)));
        var executor = Executor(poly);
        var alice = executor.Create("Employee", new Dictionary<string, object?> { ["Email"] = "alice" }).Instance!;
        var bob = executor.Create("Employee", new Dictionary<string, object?> { ["Email"] = "bob" }).Instance!;
        var job = executor.Create("Job", new Dictionary<string, object?> {
            ["Title"] = "T",
            ["Submitter"] = alice.Id,
        }).Instance!;
        var alicePrincipal = new Principal("alice");
        await Assert.That(executor.EvaluatePolicy(job, "SameSubmitter", alicePrincipal)).IsTrue();
        await Assert.That(executor.EvaluatePolicy(job, "SameSubmitter", new Principal("bob"))).IsFalse();
        var submitted = executor.Invoke(job, "Submit", null, alicePrincipal);
        await Assert.That(submitted.Succeeded).IsFalse();
        await Assert.That(submitted.Failure!.Kind).IsEqualTo(FailureKind.Forbidden);
        _ = bob;
    }

    [Test]
    public async Task ActorExpressionErrors_AmbiguityOrderingAndForbiddenContexts() {
        static IReadOnlyList<Poly.AbstractSyntax.Analysis.Diagnostic> Errors(string poly) => EvolvedDomain.ErrorsOf(poly);

        const string ambiguous = """
            domain AmbiguousActors
            Employee: actor {
              Email: Text key
              Department: Text claim
            }
            Customer: actor {
              Email: Text key
              Department: Text claim
            }
            Thing: entity {
              Title: Text
              Bad: policy { actor.Email == "x" }
            }
            """;
        var ambiguousErrors = Errors(ambiguous);
        await Assert.That(ambiguousErrors.Any(d =>
            d.Code == DomainModelDiagnosticCodes.SemanticReferenceResolution
            && d.Node.Location?.Line is > 0)).IsTrue();

        const string ordering = """
            domain ActorOrdering
            Employee: actor { Email: Text key }
            Thing: entity {
              Title: Text
              Bad: policy { actor < Title }
            }
            """;
        var orderingErrors = Errors(ordering);
        await Assert.That(orderingErrors.Any(d => d.Code == DomainModelDiagnosticCodes.SemanticTypeCompatibility)).IsTrue();

        const string reserved = """
            domain ActorReserved
            Employee: actor { Email: Text key }
            Thing: entity {
              actor: Text
            }
            """;
        var reservedErrors = Errors(reserved);
        await Assert.That(reservedErrors.Any(d =>
            d.Code == DomainModelDiagnosticCodes.ReservedMemberName)).IsTrue();

        const string reservedParam = """
            domain ActorReservedParam
            Employee: actor { Email: Text key }
            Thing: entity {
              Title: Text
              Go: action (actor: Text) {
                assign Title to actor
              }
            }
            """;
        var reservedParamErrors = Errors(reservedParam);
        await Assert.That(reservedParamErrors.Any(d =>
            d.Code == DomainModelDiagnosticCodes.ReservedMemberName)).IsTrue();

        const string contexts = """
            domain ActorContexts
            Employee: actor { Email: Text key }
            Child: entity { Name: Text }
            Bad: function (x: Text) -> Text = actor.Id
            Thing: entity {
              Title: Text
              Stage1: stage {
                entry { assign Title to actor.Id }
              }
              Spawn: action { create Child { Name: actor.Id } }
            }
            """;
        var contextErrors = Errors(contexts);
        await Assert.That(contextErrors.Any(d =>
            d.Code == DomainModelDiagnosticCodes.SemanticReferenceResolution
            && d.Node.Location?.Line is > 0)).IsTrue();
    }

    [Test]
    public async Task ActorWithMultipleActorTypes_IdAndRoleNeedNoTypeContext() {
        const string poly = """
            domain MultiActor
            Employee: actor {
              Email: Text key
            }
            Customer: actor {
              Subject: Text key
            }
            Thing: entity {
              Title: Text
              Me: policy { actor.Id == "alice" }
              Boss: policy { actor has role "boss" }
            }
            """;
        var (_, analysis) = EvolvedDomain.FromDsl(poly);
        await Assert.That(analysis.HasErrors).IsFalse();
        var executor = Executor(poly);
        var thing = executor.Create("Thing", new Dictionary<string, object?> { ["Title"] = "T" }).Instance!;
        var principal = new Principal("alice", ["boss"]);
        await Assert.That(executor.EvaluatePolicy(thing, "Me", principal)).IsTrue();
        await Assert.That(executor.EvaluatePolicy(thing, "Boss", principal)).IsTrue();
    }

    [Test]
    public async Task ActionParameterNamedPrincipal_DoesNotShadowHostPrincipal() {
        const string poly = """
            domain PrincipalShadow
            Badge: entity {
              Id: Text
            }
            Employee: actor {
              Email: Text key
            }
            Order: entity {
              Owner: Text
              Go: action (principal: Badge) require actor.Id == Owner {
                assign Owner to actor.Id
              }
            }
            """;
        var executor = Executor(poly);
        executor.Create("Employee", new Dictionary<string, object?> { ["Email"] = "alice" });
        executor.Create("Employee", new Dictionary<string, object?> { ["Email"] = "bob" });
        var badge = executor.Create("Badge", new Dictionary<string, object?> { ["Id"] = "alice" }).Instance!;
        var order = executor.Create("Order", new Dictionary<string, object?> { ["Owner"] = "alice" }).Instance!;

        var forged = executor.Invoke(order, "Go", new Dictionary<string, object?> { ["principal"] = badge.Id }, new Principal("bob"));
        await Assert.That(forged.Succeeded).IsFalse();
        await Assert.That(forged.Failure!.Kind).IsEqualTo(FailureKind.Forbidden);
        await Assert.That(order.Bag["Owner"]).IsEqualTo("alice");

        var denied = executor.Invoke(order, "Go", new Dictionary<string, object?> { ["principal"] = badge.Id });
        await Assert.That(denied.Succeeded).IsFalse();
        await Assert.That(denied.Failure!.Kind).IsEqualTo(FailureKind.Unauthenticated);

        var cs = StorageDomain.Printed(poly);
        var warnings = ExportedCSharp.CompileWithWarningsAsErrors("PrincipalShadow", [("PrincipalShadow.cs", cs)]);
        await Assert.That(string.Join("\n", warnings.Select(d => d.ToString()))).IsEmpty();
        await Assert.That(cs).Contains("Badge principal");
        await Assert.That(cs).Contains("Poly.Runtime.Principal? __principal");

        var reserved = """
            domain ReservedPrincipalParam
            Order: entity {
              Title: Text
              Go: action (__principal: Text) { assign Title to __principal }
            }
            """;
        var errors = EvolvedDomain.ErrorsOf(reserved);
        await Assert.That(errors.Any(d => d.Code == DomainModelDiagnosticCodes.ReservedMemberName)).IsTrue();
    }

    [Test]
    public async Task OptionalActorNavigation_IdentityComparison_IsNullSafe_AndParity() {
        const string poly = """
            domain NavCompare
            Team: entity {
              Label: Text
            }
            Employee: actor {
              Email: Text key
              Squad: Team optional
            }
            Task: entity {
              Title: Text
              Submitter: Employee optional
              Reviewer: Employee optional
              Same: policy { actor == Submitter }
              Self: policy { Submitter == Reviewer }
              AnyActor: policy { Submitter != null }
              SquadLabel: policy { actor.Squad.Label == "x" }
              Check: action require Same { assign Title to "same" }
            }
            """;
        var (domain, analysis) = EvolvedDomain.FromDsl(poly);
        await Assert.That(analysis.HasErrors).IsFalse();
        var executor = Executor(poly);
        executor.Create("Employee", new Dictionary<string, object?> { ["Email"] = "alice" });
        var unset = executor.Create("Task", new Dictionary<string, object?> { ["Title"] = "T" }).Instance!;
        var alice = new Principal("alice");
        await Assert.That(executor.EvaluatePolicy(unset, "Same", alice)).IsFalse();
        await Assert.That(executor.EvaluatePolicy(unset, "Self", alice)).IsTrue();
        await Assert.That(executor.EvaluatePolicy(unset, "AnyActor", alice)).IsFalse();
        var check = executor.Invoke(unset, "Check", null, alice);
        await Assert.That(check.Succeeded).IsFalse();
        await Assert.That(check.Failure!.Kind).IsEqualTo(FailureKind.Forbidden);

        var cs = Poly.Tests.TestHelpers.StorageDomain.Printed(poly);
        var warnings = ExportedCSharp.CompileWithWarningsAsErrors("NavCompare", [("NavCompare.cs", cs)]);
        await Assert.That(string.Join("\n", warnings.Select(d => d.ToString()))).IsEmpty();
        var assembly = ExportedCSharp.CompileAndLoad(cs, "NavComparePrinted");
        var employee = ExportedCSharp.CreateEntity(assembly, "Employee", ("Email", "alice"));
        var printedTask = ExportedCSharp.CreateEntity(assembly, "Task", ("Title", "T"));
        var principal = PrintedSupport.New(assembly, "Principal", "alice",
            (IReadOnlyList<string>)Array.Empty<string>(),
            (IReadOnlyDictionary<string, string>)new Dictionary<string, string>());
        var checkMethod = printedTask.GetType().GetMethod("Check",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        var args = checkMethod.GetParameters().Select(p => {
            if (p.ParameterType.FullName == "Poly.Runtime.Principal") return (object?)principal;
            if (p.Name!.StartsWith("__actor_", StringComparison.Ordinal)) return employee;
            return null;
        }).ToArray();
        var printedResult = checkMethod.Invoke(printedTask, args)!;
        await Assert.That((bool)printedResult.GetType().GetProperty("IsSuccess")!.GetValue(printedResult)!).IsFalse();
        var printedError = printedResult.GetType().GetProperty("Error")!.GetValue(printedResult)!;
        await Assert.That(printedError.GetType().GetProperty("Kind")!.GetValue(printedError)!.ToString()).IsEqualTo("Forbidden");
    }

    [Test]
    public async Task StageRequireActorPolicy_WorksWithPrincipal() {
        const string poly = """
            domain StageActor
            Employee: actor { Email: Text key }
            Order: entity {
              Title: Text
              Locked: policy { actor has role "admin" }
              Open: stage require Locked {
                Approve: action { assign Title to "ok" }
              }
            }
            """;
        var executor = Executor(poly);
        var admin = new Principal("alice", ["admin"]);
        var created = executor.Create("Order", new Dictionary<string, object?> { ["Title"] = "T" }, admin);
        await Assert.That(created.Succeeded).IsTrue();
        var refusedCreate = executor.Create("Order", new Dictionary<string, object?> { ["Title"] = "T" });
        await Assert.That(refusedCreate.Succeeded).IsFalse();
        await Assert.That(refusedCreate.Failure!.Kind).IsEqualTo(FailureKind.Unauthenticated);
        var order = created.Instance!;
        await Assert.That(executor.Invoke(order, "Approve", null, admin).Succeeded).IsTrue();
        var denied = executor.Invoke(order, "Approve", null, new Principal("bob", ["reader"]));
        await Assert.That(denied.Succeeded).IsFalse();
        await Assert.That(denied.Failure!.Kind).IsEqualTo(FailureKind.Forbidden);
        var cs = StorageDomain.Printed(poly);
        var warnings = ExportedCSharp.CompileWithWarningsAsErrors("StageActor", [("StageActor.cs", cs)]);
        await Assert.That(string.Join("\n", warnings.Select(d => d.ToString()))).IsEmpty();
    }

    [Test]
    public async Task FanOutPolicy_WithActor_ThreadsThroughLoopBinder() {
        const string poly = """
            domain FanOutActor
            Employee: actor { Email: Text key }
            Line: entity {
              Name: Text
              Title: Text optional
              Mine: policy { actor.Id == Name }
              Touch: action { assign Title to "touched" }
            }
            Order: entity {
              lines: many Line
              Add: action (name: Text) { create in lines { Name: name } }
              Go: action { for lines as l where l Mine invoke l.Touch() }
            }
            """;
        var executor = Executor(poly);
        var order = executor.Create("Order", new Dictionary<string, object?>()).Instance!;
        await Assert.That(executor.Invoke(order, "Add", new Dictionary<string, object?> { ["name"] = "alice" }).Succeeded).IsTrue();
        await Assert.That(executor.Invoke(order, "Add", new Dictionary<string, object?> { ["name"] = "bob" }).Succeeded).IsTrue();
        await Assert.That(executor.Invoke(order, "Go", null, new Principal("alice")).Succeeded).IsTrue();
        var lines = executor.Instances.Where(i => i.EntityName == "Line").ToList();
        await Assert.That(lines.Single(l => (string)l.Bag["Name"]! == "alice").Bag["Title"]).IsEqualTo("touched");
        await Assert.That(lines.Single(l => (string)l.Bag["Name"]! == "bob").Bag["Title"]).IsNull();
    }

    [Test]
    public async Task ActorAsLoopBinder_IsRejected() {
        const string poly = """
            domain ActorBinder
            Employee: actor {
              Email: Text key
              Name: Text claim
            }
            Line: entity { Name: Text }
            Order: entity {
              Title: Text
              lines: many Line
              Go: action { for actor in lines { assign Title to actor.Name } }
            }
            """;
        var errors = EvolvedDomain.ErrorsOf(poly);
        await Assert.That(errors.Any(d =>
            d.Code == DomainModelDiagnosticCodes.ReservedMemberName && d.Node.Location?.Line > 0)).IsTrue();
    }

    [Test]
    public async Task PrintedCSharp_ClaimFallbackAndPrincipalOnlyActor_AgreeWithVm() {
        const string claimPoly = """
            domain PrintedClaim
            Employee: actor {
              Email: Text key
              Department: Text claim
              DisplayName: Text
            }
            Ticket: entity {
              Title: Text
              Check: action require DeptFromRow { assign Title to actor.Id }
              DeptFromRow: policy { actor.Department == "rowdept" }
            }
            """;
        var claimCs = StorageDomain.Printed(claimPoly);
        var claimWarnings = ExportedCSharp.CompileWithWarningsAsErrors("PrintedClaim", [("PrintedClaim.cs", claimCs)]);
        await Assert.That(string.Join("\n", claimWarnings.Select(d => d.ToString()))).IsEmpty();
        var claimAssembly = ExportedCSharp.CompileAndLoad(claimCs, "PrintedClaimAgent");
        var employee = ExportedCSharp.CreateEntity(claimAssembly, "Employee", ("Email", "alice"), ("Department", "rowdept"), ("DisplayName", "Alice"));
        var ticket = ExportedCSharp.CreateEntity(claimAssembly, "Ticket", ("Title", "T"));
        var principal = PrintedSupport.New(claimAssembly, "Principal", "alice",
            (IReadOnlyList<string>)Array.Empty<string>(), (IReadOnlyDictionary<string, string>)new Dictionary<string, string>());
        var checkMethod = ticket.GetType().GetMethod("Check", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        var checkArgs = checkMethod.GetParameters().Select(p => {
            if (p.ParameterType.FullName == "Poly.Runtime.Principal") return (object?)principal;
            if (p.Name!.StartsWith("__actor_", StringComparison.Ordinal)) return employee;
            return null;
        }).ToArray();
        var claimResult = checkMethod.Invoke(ticket, checkArgs)!;
        await Assert.That((bool)claimResult.GetType().GetProperty("IsSuccess")!.GetValue(claimResult)!).IsTrue();
        await Assert.That(ticket.GetType().GetProperty("Title")!.GetValue(ticket)).IsEqualTo("alice");

        const string principalOnlyPoly = """
            domain PrintedPrincipalOnly
            Auditor: actor {
              Subject: Text key
              Region: Text claim
            }
            Ticket: entity {
              Title: Text
              Note: Text optional
              Stamp: action require IsAuditor { assign Note to actor.Id }
              IsAuditor: policy { actor has role "auditor" }
            }
            """;
        var poCs = StorageDomain.Printed(principalOnlyPoly);
        var poWarnings = ExportedCSharp.CompileWithWarningsAsErrors("PrintedPrincipalOnly", [("PrintedPrincipalOnly.cs", poCs)]);
        await Assert.That(string.Join("\n", poWarnings.Select(d => d.ToString()))).IsEmpty();
        var poAssembly = ExportedCSharp.CompileAndLoad(poCs, "PrintedPrincipalOnlyAgent");
        var poTicket = ExportedCSharp.CreateEntity(poAssembly, "Ticket", ("Title", "T"));
        var auditorPrincipal = PrintedSupport.New(poAssembly, "Principal", "alice",
            (IReadOnlyList<string>)new[] { "auditor" },
            (IReadOnlyDictionary<string, string>)new Dictionary<string, string> { ["Region"] = "ops" });
        var stamp = poTicket.GetType().GetMethod("Stamp", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        var stampArgs = stamp.GetParameters().Select(p =>
            p.ParameterType.FullName == "Poly.Runtime.Principal" ? (object?)auditorPrincipal : null).ToArray();
        var stampResult = stamp.Invoke(poTicket, stampArgs)!;
        await Assert.That((bool)stampResult.GetType().GetProperty("IsSuccess")!.GetValue(stampResult)!).IsTrue();
        await Assert.That(poTicket.GetType().GetProperty("Note")!.GetValue(poTicket)).IsEqualTo("alice");
        await Assert.That(stamp.GetParameters().Any(p => p.Name!.StartsWith("__actor_", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task GeneratedHttpHandler_ThreadsPrincipalAndRequiresAuthorization() {
        var compiled = new Compiler(Poly.Extensions.Product.ProductCatalog.Create, Poly.Extensions.Product.ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(ApprovalDomain, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(compiled.Success).IsTrue().Because(string.Join("; ", compiled.Errors ?? []));
        var program = compiled.Files!.Single(file => file.FileName == "Program.cs").Source;
        await Assert.That(program).Contains("AddActorAuthorization");
        await Assert.That(program).Contains("AddJwtBearer");
        await Assert.That(program).Contains("UseAuthentication");
        var handlers = compiled.Files!.Single(file => file.FileName == "ActorApprovalHandlers.cs").Source;
        await Assert.That(handlers).Contains("Principal? principal");
    }
}
