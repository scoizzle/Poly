using System.Collections;
using System.Reflection;

using Poly.DomainModeling.Runtime;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Runtime;

public sealed class ActorStampReviewReproTests {
    [Test]
    public async Task R1_OneToOneInverse_Restamp_ClearsOldActorInverse() {
        const string poly = """
            domain OneToOneStamp
            Employee: actor {
              Email: Text key
              ticket: Ticket via Reviewer optional
            }
            Ticket: entity {
              Title: Text
              Reviewer: Employee via ticket optional
              Review: action { assign Reviewer to actor }
            }
            """;
        var (_, analysis) = EvolvedDomain.FromDsl(poly);
        await Assert.That(analysis.HasErrors).IsFalse();
        var executor = new ModuleInstanceExecutor(StorageDomain.Lowered(poly));
        var ticket = executor.Create("Ticket", new Dictionary<string, object?> { ["Title"] = "T" }).Instance!;
        var alice = new Principal("alice");
        var bob = new Principal("bob");
        await Assert.That(executor.Invoke(ticket, "Review", null, alice).Succeeded).IsTrue();
        var aliceRow = executor.ResolveActor("Employee", alice).Instance!;
        await Assert.That(ReferenceEquals(aliceRow.Bag["Ticket"], ticket.Bag)).IsTrue();
        await Assert.That(executor.Invoke(ticket, "Review", null, bob).Succeeded).IsTrue();
        // alice no longer reviews the ticket: her inverse must be cleared.
        await Assert.That(aliceRow.Bag["Ticket"]).IsNull();
    }

    private const string ParityDomain = """
        domain ActorParity
        uses sqlite

        Employee: actor {
          Email: Text key
        }
        Ticket: public entity key(Id) {
          Id: Text unique
          Title: Text
          Reviewer: Employee optional
          Review: public action { assign Reviewer to actor }
          Peek: public action require actor != Reviewer {
            assign Title to "peeked"
          }
        }
        """;

    [Test]
    public async Task R2_NonStampActorAction_VmAndEfAgree() {
        var executor = new ModuleInstanceExecutor(StorageDomain.Lowered(ParityDomain.Replace("uses sqlite", "")));
        var vmTicket = executor.Create("Ticket", new Dictionary<string, object?> { ["Id"] = "t1", ["Title"] = "T" }).Instance!;
        var vm = executor.Invoke(vmTicket, "Peek", null, new Principal("alice"));
        var vmRows = executor.Instances.Count(i => i.EntityName == "Employee");

        using var model = EfModel.Create(ParityDomain, "ActorParity");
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
            (IReadOnlyDictionary<string, string>)new Dictionary<string, string>());
        var method = handlerType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(m => m.Name == "PeekAsync");
        var args = method.GetParameters().Select(p =>
            p.Name == "id" ? (object?)"t1"
            : p.ParameterType.FullName == "Poly.Runtime.Principal" ? principal
            : p.ParameterType == typeof(CancellationToken) ? CancellationToken.None
            : null).ToArray();
        var task = (Task)method.Invoke(handler, args)!;
        await task;
        var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var efOk = (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;
        using var command = model.Connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Employees";
        var efRows = Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);

        await Assert.That($"vm={vm.Succeeded}/{vmRows} ef={efOk}/{efRows}")
            .IsEqualTo($"vm={efOk}/{efRows} ef={efOk}/{efRows}");
    }

    [Test]
    public async Task R3_MissingRequiredClaim_DoesNotStoreNullRequiredColumn_Vm() {
        const string poly = """
            domain RequiredClaim
            Employee: actor {
              Email: Text key
              Department: Text claim
            }
            Ticket: entity {
              Title: Text
              Reviewer: Employee optional
              Review: action { assign Reviewer to actor }
            }
            """;
        var executor = new ModuleInstanceExecutor(StorageDomain.Lowered(poly));
        var ticket = executor.Create("Ticket", new Dictionary<string, object?> { ["Title"] = "T" }).Instance!;
        var outcome = executor.Invoke(ticket, "Review", null, new Principal("alice"));
        var row = executor.Instances.FirstOrDefault(i => i.EntityName == "Employee");
        // Either the action fails closed, or the stored row honours the required claim.
        await Assert.That(!outcome.Succeeded || row?.Bag["Department"] is not null).IsTrue();
    }

    [Test]
    public async Task R4_ProfileActorRequiredField_DoesNotStoreNullRequiredColumn_Vm() {
        const string poly = """
            domain RequiredProfile
            Employee: actor {
              Email: Text key
              DisplayName: Text
            }
            Ticket: entity {
              Title: Text
              Reviewer: Employee optional
              Review: action { assign Reviewer to actor }
            }
            """;
        var (_, analysis) = EvolvedDomain.FromDsl(poly);
        var executor = new ModuleInstanceExecutor(StorageDomain.Lowered(poly));
        var ticket = executor.Create("Ticket", new Dictionary<string, object?> { ["Title"] = "T" }).Instance!;
        var outcome = executor.Invoke(ticket, "Review", null, new Principal("alice"));
        var row = executor.Instances.FirstOrDefault(i => i.EntityName == "Employee");
        await Assert.That(analysis.HasErrors || !outcome.Succeeded || row?.Bag["DisplayName"] is not null).IsTrue();
    }

    [Test]
    public async Task R5_ManyToManyWithStoredActor_EfModelBuilds() {
        const string poly = """
            domain ActorM2M
            uses sqlite

            Employee: actor {
              Email: Text key
              projects: many Project via members
            }
            Project: public entity key(Id) {
              Id: Text unique
              members: many Employee via projects
              Lead: Employee optional
              Claim: public action { assign Lead to actor }
            }
            """;
        using var model = EfModel.Create(poly, "ActorM2M");
        await Assert.That(model.BuildError).IsNull();
        model.EnsureSchema();
        _ = model.Model.GetEntityTypes().Count();
    }

    [Test]
    public async Task R5b_ManyToManyWithStoredActor_NoStamp_EfModelBuilds() {
        const string poly = """
            domain ActorM2Mb
            uses sqlite

            Employee: actor {
              Email: Text key
              projects: many Project via members
            }
            Project: public entity key(Id) {
              Id: Text unique
              members: many Employee via projects
              Lead: Employee optional
            }
            """;
        using var model = EfModel.Create(poly, "ActorM2Mb");
        await Assert.That(model.BuildError).IsNull();
        model.EnsureSchema();
    }

    [Test]
    public async Task R5c_StampWithUnrelatedActorCollection_Builds() {
        const string poly = """
            domain ActorM2Mc
            uses sqlite

            Employee: actor {
              Email: Text key
              assignments: many Project via Owner
            }
            Project: public entity key(Id) {
              Id: Text unique
              Owner: Employee via assignments optional
              Lead: Employee optional
              Claim: public action { assign Lead to actor }
            }
            """;
        using var model = EfModel.Create(poly, "ActorM2Mc");
        await Assert.That(model.BuildError).IsNull();
        model.EnsureSchema();
    }

    [Test]
    public async Task R6_MissingRequiredClaim_EfHandlerDoesNotThrow() {
        const string poly = """
            domain ActorEfReqClaim
            uses sqlite

            Employee: actor {
              Email: Text key
              Department: Text claim
            }
            Ticket: public entity key(Id) {
              Id: Text unique
              Title: Text
              Reviewer: Employee optional
              Review: public action { assign Reviewer to actor }
            }
            """;
        using var model = EfModel.Create(poly, "ActorEfReqClaim");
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
            (IReadOnlyDictionary<string, string>)new Dictionary<string, string>());
        var method = handlerType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(m => m.Name == "ReviewAsync");
        var args = method.GetParameters().Select(p =>
            p.Name == "id" ? (object?)"t1"
            : p.ParameterType.FullName == "Poly.Runtime.Principal" ? principal
            : p.ParameterType == typeof(CancellationToken) ? CancellationToken.None
            : null).ToArray();
        Exception? thrown = null;
        try { await (Task)method.Invoke(handler, args)!; }
        catch (Exception ex) { thrown = ex; }
        await Assert.That(thrown?.GetType().FullName ?? "none").IsEqualTo("none");
    }
}
