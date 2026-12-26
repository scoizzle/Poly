using System.Collections;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Runtime;
using Poly.Extensions.CSharp;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #607: <c>create in X</c> inside <c>for v in X</c> iterates the collection snapshot rather than the
/// live collection, so the loop terminates cleanly and adds exactly one entity per visited element.
/// The snapshot-iteration semantics are accepted on both hosts; <c>Count</c> records the resulting
/// collection size so the test observes it rather than only agreeing on a hang-free outcome.
/// </summary>
public class IteratedCollectionSnapshotParityTests {
    private const string Dsl = """
        domain Edge

        Inv: entity {
          Qty: Number default(0)
          lines: many Ln
          Open: stage {
            Grow: action { for l in lines { create in lines { Qty: 1 } } }
            Count: action { assign Qty to count lines }
          }
        }

        Ln: entity { Qty: Number default(0) }
        """;

    [Test]
    public async Task Grow_WhenCreateInIteratedCollection_AgreesOnSnapshotCount() {
        var outcomes = await ParityScenario.FromDsl(Dsl, "ParityIteratedCollectionSnapshot")
            .AssertAgree(side => {
                var inv = side.Create("Inv");
                var line = side.Create("Ln");
                side.Use(inv);
                side.Link("lines", line);
                side.Invoke("Grow");
                side.Invoke("Count");
            });

        var grow = outcomes[4];
        await Assert.That(grow.Success).IsTrue().Because(grow.Message ?? "");
        await Assert.That(grow.ExceptionType).IsNull();
        await Assert.That(grow.State["lines"]).IsEqualTo("2");

        var count = outcomes[5];
        await Assert.That(count.Success).IsTrue().Because(count.Message ?? "");
        await Assert.That(count.ExceptionType).IsNull();
        await Assert.That(count.State["Qty"]).IsEqualTo("2");
        await Assert.That(count.State["Stage"]).IsEqualTo("Open");
        await Assert.That(outcomes.All(outcome => outcome.ExceptionType is null)).IsTrue();
    }

    private const string FanOutMutationDsl = """
        domain FanoutMutation

        Owner: entity {
          Count: Number default(0)
          fines: many Fine
          AddFine: action { create in fines { Amount: 1 } }
          EscalateAll: action { for fines as f invoke f.Escalate }
          when fines Escalated {
            create in fines { Amount: 2 }
            assign Count to Count + 1
          }
        }

        Fine: entity {
          Amount: Number default(0)
          owner: Owner via fines
          Open: stage {
            Escalate: action { transition to Escalated }
          }
          Escalated: stage { }
        }
        """;

    [Test]
    public async Task FanOut_WhenInvokeMutatesIteratedNavigation_PrintedCSharpMatchesSimulator() {
        var (domain, analysis, session) = StorageDomain.FromDsl(FanOutMutationDsl);
        var source = session.EmitSingleUnit(domain, analysis.RequireClean());
        await Assert.That(source).Contains("new List<Fine>(this.Fines)");
        var assembly = ExportedCSharp.CompileAndLoad(source, "PrintedFanOutMutation");

        // Simulator host.
        var executor = new ModuleInstanceExecutor(StorageDomain.Lowered(FanOutMutationDsl));
        var simulatedOwner = executor.Create("Owner", new Dictionary<string, object?>()).Instance!;
        for (var i = 0; i < 2; i++)
            await Assert.That(executor.Invoke(simulatedOwner, "AddFine", new Dictionary<string, object?>()).Succeeded).IsTrue();
        var simulatedEscalate = executor.Invoke(simulatedOwner, "EscalateAll", new Dictionary<string, object?>());
        await Assert.That(simulatedEscalate.Succeeded).IsTrue().Because(simulatedEscalate.Error ?? "");
        await Assert.That(simulatedOwner.Bag["Count"]).IsEqualTo(2L);
        await Assert.That(executor.Instances.Count(instance => instance.EntityName == "Fine")).IsEqualTo(4);

        // Printed host projected by CSharpEmit (cached view getter + narrowed loop snapshots).
        var ownerType = assembly.GetType("FanoutMutation.Owner")!;
        var printedOwner = ExportedCSharp.CreateEntity(ownerType);
        var addFine = ownerType.GetMethod("AddFine", PrintedMembers.Any)!;
        for (var i = 0; i < 2; i++) {
            var add = addFine.Invoke(printedOwner, null)!;
            await Assert.That((bool)add.GetType().GetProperty("IsSuccess")!.GetValue(add)!).IsTrue();
        }
        var escalateAll = ownerType.GetMethod("EscalateAll", PrintedMembers.Any)!;
        var escalated = escalateAll.Invoke(printedOwner, null)!;
        await Assert.That((bool)escalated.GetType().GetProperty("IsSuccess")!.GetValue(escalated)!).IsTrue();
        await Assert.That(ownerType.GetProperty("Count", PrintedMembers.Any)!.GetValue(printedOwner)).IsEqualTo(2L);
        var fines = (IEnumerable)ownerType.GetProperty("Fines", PrintedMembers.Any)!.GetValue(printedOwner)!;
        await Assert.That(fines.Cast<object>().Count()).IsEqualTo(4);
    }
}
