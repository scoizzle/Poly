using System.Collections;
using System.Reflection;

using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Runtime;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Runtime;

/// <summary>
/// #1504 slice 4: navigation stamping <c>assign Reviewer to actor</c>, the stored-row upsert and
/// the scalar-stamp warning / claim read-only rules (VM + printed C#).
/// </summary>
public sealed class ActorNavigationStampTests {
    private const string SnapshotDomain = """
        domain ActorStamp
        Employee: actor {
          Email: Text key
        }
        Ticket: entity {
          Title: Text
          Reviewer: Employee optional
          Review: action { assign Reviewer to actor }
        }
        """;

    private static ModuleInstanceExecutor Executor(string poly) => new(StorageDomain.Lowered(poly));

    private const string EfDomain = """
        domain ActorEfStamp
        uses sqlite

        Employee: actor {
          Email: Text key
          Department: Text optional claim
        }
        Ticket: public entity key(Id) {
          Id: Text unique
          Title: Text
          Reviewer: Employee optional
          Review: public action { assign Reviewer to actor }
        }
        """;

    private const string InverseDomain = """
        domain ActorInverseStamp
        Employee: actor {
          Email: Text key
          tickets: many Ticket via Reviewer
        }
        Ticket: entity {
          Title: Text
          Reviewer: Employee optional
          State: Number default(0) range(0, 2)
          Review: action {
            assign Reviewer to actor
            assign State to State + 1
          }
        }
        """;

    private const string SingularInverseDomain = """
        domain ActorSingularInverseStamp
        Employee: actor {
          Email: Text key
          reviewed: Ticket optional
        }
        Ticket: entity {
          Title: Text
          Reviewer: Employee optional
          State: Number default(0) range(0, 5)
          Review: action {
            assign Reviewer to actor
            assign State to State + 1
          }
        }
        """;

    [Test]
    public async Task NavigationStamp_MaintainsInverse_ReplacesActor_AndRollsBack() {
        var (_, analysis) = EvolvedDomain.FromDsl(InverseDomain);
        await Assert.That(analysis.HasErrors).IsFalse();
        var executor = Executor(InverseDomain);
        var ticket = executor.Create("Ticket", new Dictionary<string, object?> { ["Title"] = "T" }).Instance!;
        var alice = new Principal("alice");
        var bob = new Principal("bob");

        var first = executor.Invoke(ticket, "Review", null, alice);
        await Assert.That(first.Succeeded).IsTrue();
        var aliceRow = executor.ResolveActor("Employee", alice).Instance!;
        await Assert.That(ReferenceEquals(ticket.Bag["Reviewer"], aliceRow.Bag)).IsTrue();
        static IList Tickets(ModuleInstance row) => (IList)row.Bag["_tickets"]!;
        await Assert.That(Tickets(aliceRow).Count).IsEqualTo(1);
        await Assert.That(ReferenceEquals(Tickets(aliceRow)[0], ticket.Bag)).IsTrue();

        // Re-review by bob replaces alice and moves the inverse.
        var second = executor.Invoke(ticket, "Review", null, bob);
        await Assert.That(second.Succeeded).IsTrue();
        var bobRow = executor.ResolveActor("Employee", bob).Instance!;
        await Assert.That(ReferenceEquals(ticket.Bag["Reviewer"], bobRow.Bag)).IsTrue();
        await Assert.That(Tickets(aliceRow).Count).IsEqualTo(0);
        await Assert.That(Tickets(bobRow).Count).IsEqualTo(1);

        // A later failure rolls back the stamp and the inverse on the previous actor.
        var failed = executor.Invoke(ticket, "Review", null, alice);
        await Assert.That(failed.Succeeded).IsFalse();
        await Assert.That(ReferenceEquals(ticket.Bag["Reviewer"], bobRow.Bag)).IsTrue();
        await Assert.That(Tickets(bobRow).Count).IsEqualTo(1);
        await Assert.That(Tickets(aliceRow).Count).IsEqualTo(0);
    }

    [Test]
    public async Task NavigationStamp_SingularInverse_RollsBackPriorSourceAndBothActors() {
        var executor = Executor(SingularInverseDomain);
        var first = executor.Create("Ticket", new Dictionary<string, object?> { ["Title"] = "one" }).Instance!;
        var second = executor.Create("Ticket", new Dictionary<string, object?> { ["Title"] = "two" }).Instance!;
        var alice = new Principal("alice");
        var bob = new Principal("bob");

        await Assert.That(executor.Invoke(first, "Review", null, alice).Succeeded).IsTrue();
        var aliceRow = executor.ResolveActor("Employee", alice).Instance!;
        await Assert.That(ReferenceEquals(aliceRow.Bag["Reviewed"], first.Bag)).IsTrue();
        await Assert.That(ReferenceEquals(first.Bag["Reviewer"], aliceRow.Bag)).IsTrue();

        for (var i = 0; i < 5; i++)
            await Assert.That(executor.Invoke(second, "Review", null, bob).Succeeded).IsTrue();
        var bobRow = executor.ResolveActor("Employee", bob).Instance!;
        await Assert.That(ReferenceEquals(second.Bag["Reviewer"], bobRow.Bag)).IsTrue();
        await Assert.That(ReferenceEquals(bobRow.Bag["Reviewed"], second.Bag)).IsTrue();
        await Assert.That(ReferenceEquals(first.Bag["Reviewer"], aliceRow.Bag)).IsTrue();
        await Assert.That(ReferenceEquals(aliceRow.Bag["Reviewed"], first.Bag)).IsTrue();

        // Stamping the second ticket back to alice changes both actors and clears alice's prior ticket
        // before the state range guard fails; rollback restores every side.
        var failed = executor.Invoke(second, "Review", null, alice);
        await Assert.That(failed.Succeeded).IsFalse();
        await Assert.That(ReferenceEquals(second.Bag["Reviewer"], bobRow.Bag)).IsTrue();
        await Assert.That(ReferenceEquals(bobRow.Bag["Reviewed"], second.Bag)).IsTrue();
        await Assert.That(ReferenceEquals(first.Bag["Reviewer"], aliceRow.Bag)).IsTrue();
        await Assert.That(ReferenceEquals(aliceRow.Bag["Reviewed"], first.Bag)).IsTrue();
        await Assert.That(Convert.ToInt64(second.Bag["State"])).IsEqualTo(5L);
    }

    [Test]
    public async Task PrintedCSharp_NavigationStamp_AgreesWithVm() {
        var cs = StorageDomain.Printed(InverseDomain);
        var warnings = ExportedCSharp.CompileWithWarningsAsErrors(
            "ActorNavPrinted", [("ActorInverseStamp.cs", cs)]);
        await Assert.That(string.Join("\n", warnings.Select(d => d.ToString()))).IsEmpty();
        var assembly = ExportedCSharp.CompileAndLoad(cs, "ActorNavPrinted");
        var actorType = assembly.GetType("Employee")!;
        var ticketType = assembly.GetType("Ticket")!;
        var ticket = ExportedCSharp.CreateEntity(ticketType, ("Title", "T"));
        var principal = PrintedSupport.New(assembly, "Principal", "alice",
            (IReadOnlyList<string>)Array.Empty<string>(),
            (IReadOnlyDictionary<string, string>)new Dictionary<string, string>());
        var actor = ExportedCSharp.CreateEntity(actorType, ("Email", "alice"));
        var review = ticketType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(m => m.Name == "Review");
        object? InvokeReview(object actorRow, object principalValue) {
            var args = review.GetParameters().Select(p => {
                if (p.ParameterType.FullName == "Poly.Runtime.Principal") return principalValue;
                if (p.Name!.StartsWith("__actor_", StringComparison.Ordinal)) return actorRow;
                return null;
            }).ToArray();
            var invoked = review.Invoke(ticket, args)!;
            return invoked.GetType().GetProperty("IsSuccess")!.GetValue(invoked);
        }
        IEnumerable<object> Inverse(object actorRow) =>
            ((System.Collections.IEnumerable)actorType
                .GetProperty("Tickets", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                .GetValue(actorRow)!).Cast<object>();
        object? Reviewer() => ticketType.GetProperty("Reviewer")!.GetValue(ticket);

        await Assert.That((bool)InvokeReview(actor, principal)!).IsTrue();
        await Assert.That(ReferenceEquals(Reviewer(), actor)).IsTrue();
        await Assert.That(Inverse(actor).Single()).IsSameReferenceAs(ticket);

        // A second principal replaces the stamp and moves the inverse; the next call fails on the
        // state range guard after stamping, and rollback restores the reviewer and both inverse sides.
        var bobPrincipal = PrintedSupport.New(assembly, "Principal", "bob",
            (IReadOnlyList<string>)Array.Empty<string>(),
            (IReadOnlyDictionary<string, string>)new Dictionary<string, string>());
        var bob = ExportedCSharp.CreateEntity(actorType, ("Email", "bob"));
        await Assert.That((bool)InvokeReview(bob, bobPrincipal)!).IsTrue();
        await Assert.That(ReferenceEquals(Reviewer(), bob)).IsTrue();
        await Assert.That(Inverse(bob).Single()).IsSameReferenceAs(ticket);
        await Assert.That(Inverse(actor)).IsEmpty();

        var failed = InvokeReview(actor, principal);
        await Assert.That((bool)failed!).IsFalse();
        await Assert.That(ReferenceEquals(Reviewer(), bob)).IsTrue();
        await Assert.That(Inverse(bob).Single()).IsSameReferenceAs(ticket);
        await Assert.That(Inverse(actor)).IsEmpty();
    }

    [Test]
    public async Task Analysis_ScalarStampWarns_AndClaimWriteIsAnError() {
        const string scalar = """
            domain ScalarStamp
            Employee: actor { Email: Text key }
            Ticket: entity {
              Title: Text
              ReviewerId: Text optional
              Reviewer: Employee optional
              Review: action { assign ReviewerId to actor.Id }
            }
            """;
        var (_, scalarAnalysis) = EvolvedDomain.FromDsl(scalar);
        await Assert.That(scalarAnalysis.HasErrors).IsFalse();
        var warning = scalarAnalysis.Diagnostics.Single(d => d.Code == DomainModelDiagnosticCodes.ActorScalarStamp);
        await Assert.That(warning.Severity).IsEqualTo(Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Warning);
        await Assert.That(warning.Message).Contains("assign Reviewer to actor");

        const string claim = """
            domain ClaimReadOnly
            Employee: actor {
              Email: Text key
              Department: Text claim
            }
            Ticket: entity {
              Title: Text
              TrySet: action { assign Title to "x" }
            }
            """;
        var (_, ok) = EvolvedDomain.FromDsl(claim);
        await Assert.That(ok.HasErrors).IsFalse();

        const string bad = """
            domain ClaimWrite
            Employee: actor {
              Email: Text key
              Department: Text optional claim
              Write: action { assign Department to "x" }
            }
            """;
        var errors = EvolvedDomain.ErrorsOf(bad);
        await Assert.That(errors.Any(d =>
            d.Code == DomainModelDiagnosticCodes.ActorClaimReadOnly && d.Node.Location?.Line > 0)).IsTrue();

        const string createInitializer = """
            domain ClaimCreateWrite
            Employee: actor {
              Email: Text key
              Department: Text optional claim
            }
            Ticket: entity {
              Title: Text
              Spawn: action { create Employee { Email: "e"  Department: "x" } }
            }
            """;
        var createErrors = EvolvedDomain.ErrorsOf(createInitializer);
        await Assert.That(createErrors.Any(d =>
            d.Code == DomainModelDiagnosticCodes.ActorClaimReadOnly && d.Node.Location?.Line > 0)).IsTrue();

        const string noNavigation = """
            domain ScalarNoNav
            Employee: actor { Email: Text key }
            Ticket: entity {
              Title: Text
              ReviewerId: Text optional
              Review: action { assign ReviewerId to actor.Id }
            }
            """;
        var (_, noNavAnalysis) = EvolvedDomain.FromDsl(noNavigation);
        var noNavWarning = noNavAnalysis.Diagnostics.Single(d => d.Code == DomainModelDiagnosticCodes.ActorScalarStamp);
        await Assert.That(noNavWarning.Message).Contains("assign <Navigation> to actor");

        const string multipleNavs = """
            domain ScalarMultiNav
            Employee: actor { Email: Text key }
            Ticket: entity {
              Title: Text
              ReviewerId: Text optional
              Reviewer: Employee optional
              Approver: Employee optional
              Review: action { assign ReviewerId to actor.Id }
            }
            """;
        var (_, multiAnalysis) = EvolvedDomain.FromDsl(multipleNavs);
        var multiWarning = multiAnalysis.Diagnostics.Single(d => d.Code == DomainModelDiagnosticCodes.ActorScalarStamp);
        await Assert.That(multiWarning.Message).Contains("assign Reviewer to actor");
    }

    [Test]
    public async Task Analysis_ActorNavigationTargetRules() {
        static IReadOnlyList<Poly.AbstractSyntax.Analysis.Diagnostic> Errors(string poly) => EvolvedDomain.ErrorsOf(poly);

        const string collection = """
            domain NavCollection
            Employee: actor { Email: Text key }
            Ticket: entity {
              reviewers: many Employee
              Go: action { assign reviewers to actor }
            }
            """;
        await Assert.That(Errors(collection).Any(d => d.Code == DomainModelDiagnosticCodes.EffectBinding)).IsTrue();

        const string owned = """
            domain NavOwned
            Employee: actor { Email: Text key }
            Ticket: entity {
              reviewer: owned Employee optional
              Go: action { assign reviewer to actor }
            }
            """;
        await Assert.That(Errors(owned).Any(d => d.Code == DomainModelDiagnosticCodes.EffectBinding)).IsTrue();

        const string nonActor = """
            domain NavNonActor
            Employee: actor { Email: Text key }
            Team: entity { Name: Text }
            Ticket: entity {
              team: Team optional
              Go: action { assign team to actor }
            }
            """;
        await Assert.That(Errors(nonActor).Any(d => d.Code == DomainModelDiagnosticCodes.EffectBinding)).IsTrue();

        const string nonActorRhs = """
            domain NavNonActorRhs
            Employee: actor { Email: Text key }
            Ticket: entity {
              Title: Text
              Reviewer: Employee optional
              Go: action { assign Reviewer to Title }
            }
            """;
        await Assert.That(Errors(nonActorRhs).Any(d => d.Code == DomainModelDiagnosticCodes.EffectBinding)).IsTrue();
    }

    [Test]
    public async Task EfHandler_NavigationStamp_UpsertsActorRowAndPersistsForeignKey() {
        using var model = EfModel.Create(EfDomain, "ActorEfStamp");
        await Assert.That(model.BuildError).IsNull();
        model.EnsureSchema();
        var ticket = GeneratedEntity.Create(model, "Ticket", ("Id", "t1"), ("Title", "T"));
        model.Db.Add(ticket);
        model.Db.SaveChanges();
        model.Db.ChangeTracker.Clear();

        var handlerType = model.Assembly.GetTypes().Single(t => t.Name == "TicketActions");
        var handler = Activator.CreateInstance(handlerType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [model.Db], null)!;
        var principal = PrintedSupport.New(model.Assembly, "Principal", "alice",
            (IReadOnlyList<string>)Array.Empty<string>(),
            (IReadOnlyDictionary<string, string>)new Dictionary<string, string> { ["Department"] = "ops" });
        var method = handlerType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(m => m.Name == "ReviewAsync");
        var args = method.GetParameters().Select(p =>
            p.Name == "id" ? (object?)"t1"
            : p.ParameterType.FullName == "Poly.Runtime.Principal" ? principal
            : p.ParameterType == typeof(CancellationToken) ? CancellationToken.None
            : null).ToArray();
        var task = (Task)method.Invoke(handler, args)!;
        await task;
        var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
        await Assert.That((bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!).IsTrue();
        await Assert.That(model.Db.ChangeTracker.Entries().Count(e => e.Entity.GetType().Name == "Employee")).IsEqualTo(1);

        // The stored row is keyed by the actor principal key (shared-key link) and the
        // Ticket foreign key points at that row.
        await Assert.That(model.Entity("Employee").FindPrimaryKey()!.Properties.Select(p => p.Name).ToArray())
            .IsEquivalentTo(new[] { "Email" });
        model.Db.ChangeTracker.Clear();
        var reviewer = GeneratedEntity.LoadAll(model, model.Db, "Employee").Single();
        await Assert.That(GeneratedEntity.Property(reviewer, "Email")).IsEqualTo("alice");
        await Assert.That(GeneratedEntity.Property(reviewer, "Department")).IsEqualTo("ops");
        await Assert.That(ScalarSql(model, "SELECT COUNT(*) FROM Employees")).IsEqualTo("1");
        await Assert.That(ScalarSql(model, "SELECT \"ReviewerEmail\" FROM Tickets")).IsEqualTo("alice");

        // A second action by the same principal reuses the row; a changed claim refreshes the snapshot.
        var handler2 = Activator.CreateInstance(handlerType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [model.Db], null)!;
        var newPrincipal = PrintedSupport.New(model.Assembly, "Principal", "alice",
            (IReadOnlyList<string>)Array.Empty<string>(),
            (IReadOnlyDictionary<string, string>)new Dictionary<string, string> { ["Department"] = "review" });
        var secondArgs = method.GetParameters().Select(p =>
            p.Name == "id" ? (object?)"t1"
            : p.ParameterType.FullName == "Poly.Runtime.Principal" ? newPrincipal
            : p.ParameterType == typeof(CancellationToken) ? CancellationToken.None
            : null).ToArray();
        var secondTask = (Task)method.Invoke(handler2, secondArgs)!;
        await secondTask;
        var secondResult = secondTask.GetType().GetProperty("Result")!.GetValue(secondTask)!;
        await Assert.That((bool)secondResult.GetType().GetProperty("IsSuccess")!.GetValue(secondResult)!).IsTrue();
        await Assert.That(ScalarSql(model, "SELECT COUNT(*) FROM Employees")).IsEqualTo("1");
        await Assert.That(ScalarSql(model, "SELECT \"Department\" FROM Employees")).IsEqualTo("review");
    }

    private static string ScalarSql(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    private sealed class AmbiguousResolver : IActorResolver {
        public ActorResolution Resolve(ActorResolutionRequest request) => ActorResolution.Ambiguous;
    }

    [Test]
    public async Task NavigationStamp_NoPrincipalAndAmbiguousActor_FailClosedWithoutMutation() {
        var executor = Executor(SnapshotDomain);
        var ticket = executor.Create("Ticket", new Dictionary<string, object?> { ["Title"] = "T" }).Instance!;
        var noPrincipal = executor.Invoke(ticket, "Review");
        await Assert.That(noPrincipal.Succeeded).IsFalse();
        await Assert.That(noPrincipal.Failure!.Kind).IsEqualTo(FailureKind.Unauthenticated);
        await Assert.That(ticket.Bag["Reviewer"]).IsNull();
        await Assert.That(executor.Instances.Any(i => i.EntityName == "Employee")).IsFalse();

        var ambiguous = new ModuleInstanceExecutor(StorageDomain.Lowered(SnapshotDomain), new AmbiguousResolver());
        var other = ambiguous.Create("Ticket", new Dictionary<string, object?> { ["Title"] = "T" }).Instance!;
        var refused = ambiguous.Invoke(other, "Review", null, new Principal("alice"));
        await Assert.That(refused.Succeeded).IsFalse();
        await Assert.That(refused.Failure!.Kind).IsEqualTo(FailureKind.Unauthenticated);
        await Assert.That(other.Bag["Reviewer"]).IsNull();
        await Assert.That(ambiguous.Instances.Any(i => i.EntityName == "Employee")).IsFalse();
    }

    [Test]
    public async Task NavigationStamp_AssignsActorAndUpsertsSnapshotRowOnFirstAction() {
        var executor = Executor(SnapshotDomain);
        var ticket = executor.Create("Ticket", new Dictionary<string, object?> { ["Title"] = "T" }).Instance!;
        await Assert.That(executor.Instances.Any(i => i.EntityName == "Employee")).IsFalse();

        var alice = new Principal("alice");
        var reviewed = executor.Invoke(ticket, "Review", null, alice);
        await Assert.That(reviewed.Succeeded).IsTrue();
        var actor = executor.ResolveActor("Employee", alice).Instance;
        await Assert.That(actor).IsNotNull();
        await Assert.That(ReferenceEquals(ticket.Bag["Reviewer"], actor!.Bag)).IsTrue();
        var rows = executor.Instances.Count(i => i.EntityName == "Employee");
        await Assert.That(rows).IsEqualTo(1);

        // The second action reuses the stored row rather than inserting another.
        var reviewedAgain = executor.Invoke(ticket, "Review", null, alice);
        await Assert.That(reviewedAgain.Succeeded).IsTrue();
        await Assert.That(executor.Instances.Count(i => i.EntityName == "Employee")).IsEqualTo(1);
    }
}
