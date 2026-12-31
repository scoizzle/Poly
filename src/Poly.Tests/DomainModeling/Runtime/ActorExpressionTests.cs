using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Runtime;
using Poly.Extensions.Dsl;
using Poly.Tests.TestHelpers;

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
            .IsEquivalentTo(new[] { "principal" });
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

        // No principal fails closed for an actor policy.
        var noPrincipal = executor.TryEvaluatePolicy(ticket, "DeptFromPrincipal");
        await Assert.That(noPrincipal is PolicyRefused).IsTrue();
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
        await Assert.That(Errors(ambiguous).Count).IsGreaterThan(0);

        const string ordering = """
            domain ActorOrdering
            Employee: actor { Email: Text key }
            Thing: entity {
              Title: Text
              Bad: policy { actor < Title }
            }
            """;
        await Assert.That(Errors(ordering).Count).IsGreaterThan(0);

        const string reserved = """
            domain ActorReserved
            Employee: actor { Email: Text key }
            Thing: entity {
              actor: Text
            }
            """;
        await Assert.That(Errors(reserved).Count).IsGreaterThan(0);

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
        await Assert.That(Errors(reservedParam).Count).IsGreaterThan(0);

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
        await Assert.That(Errors(contexts).Count).IsGreaterThan(0);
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
}
