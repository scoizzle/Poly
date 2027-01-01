using System.Reflection;

using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Runtime;
using Poly.Extensions.Dsl;
using Poly.Tests.TestHelpers;

using CompileMode = Poly.Compilation.CompileMode;
using Compiler = Poly.Compilation.HostCompilation;
using DbmsPack = Poly.Compilation.DbmsPack;

namespace Poly.Tests.DomainModeling.Runtime;

/// <summary>
/// #1504 slice 7: <c>actor</c> in create initializers, stage entry and exit effects and
/// subscription handlers reads the operation's principal, the same on the VM and printed C#;
/// with no principal each context refuses Unauthenticated and rolls the operation back.
/// </summary>
public sealed class ActorEverywhereTests {
    private const string Domain = """
        domain ActorEverywhere

        Employee: actor {
          Email: Text key
        }

        Watcher: entity {
          Name: Text
          boss: Employee optional
          tickets: many Ticket
          when tickets Closed { assign boss to actor }
        }

        Note: entity {
          Body: Text
          Author: Text
        }

        Item: public entity {
          Label: Text
          Started: stage {
            Finish: public action { transition to Done }
          }
          Done: stage { }
        }

        Ticket: public entity {
          Title: Text
          OpenedBy: Text optional
          ClosedBy: Text optional
          LastItemBy: Text optional
          items: many Item
          notes: many Note
          Open: stage {
            entry { assign OpenedBy to actor.Id }
            exit { assign ClosedBy to actor.Id }
            Close: public action { transition to Closed }
            AddItem: action { create in items { Label: "x" } }
            Annotate: action {
              create in notes {
                Body: "n"
                Author: actor.Id
              }
            }
          }
          Closed: stage { }
          when items Done as item { assign LastItemBy to actor.Id }
        }
        """;

    private static Principal Alice => new("alice");

    [Test]
    public async Task ActorInEffectContexts_ParseAndPrintRoundTrip() {
        var (domain, _) = EvolvedDomain.FromDsl(Domain);
        var printed = new DomainDslPrinter().Print(domain);
        var (reparsed, reanalysis) = EvolvedDomain.FromDsl(printed);
        await Assert.That(reanalysis.HasErrors).IsFalse();
        await Assert.That(new DomainDslPrinter().Print(reparsed)).IsEqualTo(printed);
    }

    [Test]
    public async Task ActorInEffectContexts_AnalyzeClean() {
        var (_, analysis) = EvolvedDomain.FromDsl(Domain);
        await Assert.That(analysis.HasErrors).IsFalse();
    }

    [Test]
    public async Task ActorInFunctionBodyOrDefault_IsStillRefused() {
        const string function = """
            domain ActorFunction
            Employee: actor { Email: Text key }
            Bad: function (x: Text) -> Text = actor.Id
            """;
        await Assert.That(EvolvedDomain.ErrorsOf(function).Any(d =>
            d.Code == DomainModelDiagnosticCodes.SemanticReferenceResolution
            && d.Node.Location?.Line is > 0)).IsTrue();
    }

    [Test]
    public async Task ActorInEffectContexts_Vm_ReadsPrincipal_AndRefusesWithoutOne() {
        var executor = new ModuleInstanceExecutor(StorageDomain.Lowered(Domain));

        var unauthenticated = executor.Create("Ticket", new Dictionary<string, object?> { ["Title"] = "T" });
        await Assert.That(unauthenticated.Failure?.Kind).IsEqualTo(FailureKind.Unauthenticated);

        var created = executor.Create("Ticket", new Dictionary<string, object?> { ["Title"] = "T" }, Alice);
        await Assert.That(created.Error).IsNull();
        var ticket = created.Instance!;
        await Assert.That(ticket.Bag["OpenedBy"]).IsEqualTo("alice");

        var annotateDenied = executor.Invoke(ticket, "Annotate", null);
        await Assert.That(annotateDenied.Failure?.Kind).IsEqualTo(FailureKind.Unauthenticated);
        var annotate = executor.Invoke(ticket, "Annotate", null, Alice);
        await Assert.That(annotate.Error).IsNull();
        await Assert.That(annotate.CreatedChildren.Single(child => child.EntityName == "Note").Bag["Author"])
            .IsEqualTo("alice");

        var add = executor.Invoke(ticket, "AddItem", null, Alice);
        await Assert.That(add.Error).IsNull();
        var item = add.CreatedChildren.Single(child => child.EntityName == "Item");

        var finishDenied = executor.Invoke(item, "Finish", null);
        await Assert.That(finishDenied.Failure?.Kind).IsEqualTo(FailureKind.Unauthenticated);
        await Assert.That(item.Bag["CurrentStage"]?.ToString()).IsEqualTo("Started");
        await Assert.That(ticket.Bag["LastItemBy"]).IsNull();

        var finish = executor.Invoke(item, "Finish", null, Alice);
        await Assert.That(finish.Error).IsNull();
        await Assert.That(ticket.Bag["LastItemBy"]).IsEqualTo("alice");

        var closeDenied = executor.Invoke(ticket, "Close", null);
        await Assert.That(closeDenied.Failure?.Kind).IsEqualTo(FailureKind.Unauthenticated);
        await Assert.That(ticket.Bag["CurrentStage"]?.ToString()).IsEqualTo("Open");
        var close = executor.Invoke(ticket, "Close", null, Alice);
        await Assert.That(close.Error).IsNull();
        await Assert.That(ticket.Bag["ClosedBy"]).IsEqualTo("alice");
    }

    [Test]
    public async Task ActorInEffectContexts_PrintedCSharp_AgreesWithVm() {
        var cs = StorageDomain.Printed(Domain);
        var warnings = ExportedCSharp.CompileWithWarningsAsErrors("ActorEverywhereWarnings", [("ActorEverywhere.cs", cs)]);
        await Assert.That(string.Join("\n", warnings.Select(d => d.ToString()))).IsEmpty();
        var assembly = ExportedCSharp.CompileAndLoad(cs, "ActorEverywherePrinted");
        var ticketType = assembly.GetType("Ticket")!;
        var itemType = assembly.GetType("Item")!;
        var noteType = assembly.GetType("Note")!;
        var principal = PrintedSupport.New(assembly, "Principal", "alice", null, null);

        var unauthenticated = Call(ticketType, null, "Create", null, ("title", "T"));
        await Assert.That(KindOf(unauthenticated)).IsEqualTo("Unauthenticated");

        var created = Call(ticketType, null, "Create", principal, ("title", "T"));
        await Assert.That(KindOf(created)).IsNull();
        var ticket = created.GetType().GetProperty("Value")!.GetValue(created)!;
        await Assert.That(Read(ticketType, "OpenedBy", ticket)).IsEqualTo("alice");

        await Assert.That(KindOf(Call(ticketType, ticket, "Annotate", null))).IsEqualTo("Unauthenticated");
        await Assert.That(KindOf(Call(ticketType, ticket, "Annotate", principal))).IsNull();
        var note = ((System.Collections.IEnumerable)Read(ticketType, "Notes", ticket)!).Cast<object>().Single();
        await Assert.That(Read(noteType, "Author", note)).IsEqualTo("alice");

        await Assert.That(KindOf(Call(ticketType, ticket, "AddItem", principal))).IsNull();
        var item = ((System.Collections.IEnumerable)Read(ticketType, "Items", ticket)!).Cast<object>().Single();

        await Assert.That(KindOf(Call(itemType, item, "Finish", null))).IsEqualTo("Unauthenticated");
        await Assert.That(Read(itemType, "CurrentStage", item)!.ToString()).IsEqualTo("Started");
        await Assert.That(Read(ticketType, "LastItemBy", ticket)).IsNull();
        await Assert.That(KindOf(Call(itemType, item, "Finish", principal))).IsNull();
        await Assert.That(Read(ticketType, "LastItemBy", ticket)).IsEqualTo("alice");

        await Assert.That(KindOf(Call(ticketType, ticket, "Close", null))).IsEqualTo("Unauthenticated");
        await Assert.That(Read(ticketType, "CurrentStage", ticket)!.ToString()).IsEqualTo("Open");
        await Assert.That(KindOf(Call(ticketType, ticket, "Close", principal))).IsNull();
        await Assert.That(Read(ticketType, "ClosedBy", ticket)).IsEqualTo("alice");
    }

    [Test]
    public async Task EntryAndSubscriptionNavigationStamps_UpsertActorRow_OnVmAndCompilePrinted() {
        const string stamped = """
            domain ActorEntryStamp

            Employee: actor {
              Email: Text key
            }

            Part: entity {
              Label: Text
              Started: stage {
                Finish: action { transition to Done }
              }
              Done: stage { }
            }

            Doc: entity {
              Title: Text
              owner: Employee optional
              finisher: Employee optional
              parts: many Part
              Draft: stage {
                entry { assign owner to actor }
                AddPart: action { create in parts { Label: "p" } }
              }
              when parts Done { assign finisher to actor }
            }
            """;
        var (_, analysis) = EvolvedDomain.FromDsl(stamped);
        await Assert.That(analysis.Diagnostics.Select(d => d.Code))
            .DoesNotContain(DomainModelDiagnosticCodes.SubscriptionEffectBinding);
        var cs = StorageDomain.Printed(stamped);
        var warnings = ExportedCSharp.CompileWithWarningsAsErrors("ActorEntryStampWarnings", [("ActorEntryStamp.cs", cs)]);
        await Assert.That(string.Join("\n", warnings.Select(d => d.ToString()))).IsEmpty();

        var executor = new ModuleInstanceExecutor(StorageDomain.Lowered(stamped));
        var denied = executor.Create("Doc", new Dictionary<string, object?> { ["Title"] = "D" });
        await Assert.That(denied.Failure?.Kind).IsEqualTo(FailureKind.Unauthenticated);
        await Assert.That(executor.Instances.Any(instance => instance.EntityName == "Employee")).IsFalse();

        var created = executor.Create("Doc", new Dictionary<string, object?> { ["Title"] = "D" }, Alice);
        await Assert.That(created.Error).IsNull();
        var employee = executor.Instances.Single(instance => instance.EntityName == "Employee");
        await Assert.That(employee.Bag["Email"]).IsEqualTo("alice");
        await Assert.That(executor.LinkedTargets("owner", created.Instance!).Single()).IsEqualTo(employee);

        var part = executor.Invoke(created.Instance!, "AddPart", null, Alice).CreatedChildren.Single();
        await Assert.That(executor.Invoke(part, "Finish", null, Alice).Error).IsNull();
        await Assert.That(executor.LinkedTargets("finisher", created.Instance!).Single()).IsEqualTo(employee);
    }

    [Test]
    public async Task ActorPassedToCreateSlot_OfFactoryThatThreadsTheSeam_UpsertsActorRow() {
        const string slot = """
            domain ActorSlotStore

            Employee: actor {
              Email: Text key
              Nickname: Text optional
            }

            Task: entity {
              Label: Text optional
              owner: Employee optional
              Open: stage {
                entry { assign Label to actor.Nickname }
              }
            }

            Board: entity {
              Title: Text
              Add: action { create Task { owner: actor } }
            }
            """;
        var module = StorageDomain.Lowered(slot);
        var executor = new ModuleInstanceExecutor(module);
        var board = executor.Create("Board", new Dictionary<string, object?> { ["Title"] = "B" }).Instance!;
        var added = executor.Invoke(board, "Add", null, Alice);
        await Assert.That(added.Error).IsNull();
        var employee = executor.Instances.Single(instance => instance.EntityName == "Employee");
        var task = added.CreatedChildren.Single(child => child.EntityName == "Task");
        await Assert.That(executor.LinkedTargets("owner", task).Single()).IsEqualTo(employee);
    }

    [Test]
    public async Task FailedCreate_AfterEntryStamp_RollsBackActorUpsert() {
        const string guarded = """
            domain ActorCreateRollback

            Employee: actor {
              Email: Text key
            }

            Doc: entity {
              Title: Text
              owner: Employee optional
              Admins: policy { actor has role "admin" }
              Draft: stage require Admins {
                entry { assign owner to actor }
              }
            }
            """;
        var executor = new ModuleInstanceExecutor(StorageDomain.Lowered(guarded));
        var denied = executor.Create("Doc", new Dictionary<string, object?> { ["Title"] = "D" }, Alice);
        await Assert.That(denied.Failure?.Kind).IsEqualTo(FailureKind.Forbidden);
        await Assert.That(executor.Instances.Any(instance => instance.EntityName is "Employee" or "Doc")).IsFalse();

        var admitted = executor.Create("Doc", new Dictionary<string, object?> { ["Title"] = "D" }, new Principal("alice", ["admin"]));
        await Assert.That(admitted.Error).IsNull();
        await Assert.That(executor.Instances.Count(instance => instance.EntityName == "Employee")).IsEqualTo(1);
    }

    [Test]
    public async Task GeneratedHttpCreateRoute_ThreadsPrincipalAndRequiresAuthorization() {
        var compiled = new Compiler(Poly.Extensions.Product.ProductCatalog.Create, Poly.Extensions.Product.ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(Domain, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(compiled.Success).IsTrue().Because(string.Join("; ", compiled.Errors ?? []));
        var handlers = compiled.Files!.Single(file => file.FileName == "ActorEverywhereHandlers.cs").Source;
        await Assert.That(handlers).Contains("Ticket.Create(title!, principal");
        var program = compiled.Files!.Single(file => file.FileName == "Program.cs").Source;
        var createRoute = program[program.IndexOf("app.MapPost(\"/api/tickets\",", StringComparison.Ordinal)..];
        createRoute = createRoute[..createRoute.IndexOf(';', createRoute.IndexOf(".RequireAuthorization()", StringComparison.Ordinal))];
        await Assert.That(createRoute).Contains("__principalMapper.Map(user)");
        await Assert.That(createRoute).Contains("ActorEverywhere.Ticket.Unauthenticated");
    }

    [Test]
    public async Task SeedOfEntityWhoseCreateReadsActor_IsRefused() {
        const string seeded = """
            domain ActorSeed
            uses sqlite
            Employee: actor { Email: Text key }
            Ticket: entity {
              Title: Text unique
              OpenedBy: Text optional
              Open: stage {
                entry { assign OpenedBy to actor.Id }
              }
            }
            Starter: seed {
              Ticket natural Title {
                Title: "first"
              }
            }
            """;
        var result = Compiler.CreateWorkspaceCompiler(Poly.Extensions.Product.ProductCatalog.Catalog, Poly.Extensions.Product.ProductCatalog.ImplicitIds)
            .Analyze([new Poly.Compilation.WorkspaceDocument("actorseed.poly", seeded)]);
        await Assert.That(result.Diagnostics.Where(d => d.IsError).Select(d => d.Code))
            .Contains(DomainModelDiagnosticCodes.SeedReadsActor);
    }

    private static object Call(Type type, object? target, string name, object? principal, params (string Name, object? Value)[] values) {
        var method = type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(candidate => candidate.Name == name);
        var arguments = method.GetParameters().Select(parameter => {
            if (parameter.ParameterType.FullName == "Poly.Runtime.Principal")
                return principal;
            var supplied = values.FirstOrDefault(value => value.Name == parameter.Name);
            return supplied.Name is not null ? supplied.Value : parameter.HasDefaultValue ? parameter.DefaultValue : null;
        }).ToArray();
        return method.Invoke(target, arguments)!;
    }

    private static object? Read(Type type, string name, object target) =>
        type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(target);

    private static string? KindOf(object result) {
        if ((bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!)
            return null;
        var error = result.GetType().GetProperty("Error")!.GetValue(result)!;
        return error.GetType().GetProperty("Kind")!.GetValue(error)!.ToString();
    }
}
