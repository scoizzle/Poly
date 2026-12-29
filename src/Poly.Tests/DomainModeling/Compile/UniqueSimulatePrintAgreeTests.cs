using Poly.DomainModeling.Analysis;
using Poly.DomainModeling;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;

namespace Poly.Tests.DomainModeling.Compile;

/// <summary>
/// Slice 5: a duplicate create through the printed module and through the
/// simulator fails with the same message. Both sides run the same lowered
/// module; the port is the only boundary value.
/// </summary>
public class UniqueSimulatePrintAgreeTests {
    private const string Dsl = """
        domain Lab
        Widget: entity {
          Code: Text unique
        }
        Lot: entity {
          widgets: many Widget
          Issue: action (code: Text) {
            create in widgets { Code: code }
          }
          Double: action (code: Text) {
            create in widgets { Code: code }
            create in widgets { Code: code }
          }
        }
        """;

    [Test]
    public async Task DuplicateCreate_SimulatorFailsAtCommit_AndPrintedModuleEmitsNoCreateProbe() {
        var (domain, analysis, session) = Evolve(Dsl);
        var exec = ModuleExec.For(domain);

        // Simulator: the host checks uniqueness at the end of the unit of work, so a duplicate
        // across actions fails with the typed Unique failure and the transaction restores.
        var lotEntity = domain.Types.OfType<Entity>().First(e => e.Name == "Lot");
        var lot = exec.Create((lotEntity).Name, new Dictionary<string, object?>()).Instance!;
        var first = exec.Invoke(lot, "Issue", new Dictionary<string, object?> { ["code"] = "A" });
        var second = exec.Invoke(lot, "Issue", new Dictionary<string, object?> { ["code"] = "A" });
        var third = exec.Invoke(lot, "Issue", new Dictionary<string, object?> { ["code"] = "B" });

        // Print: the lowered module emits no create-time probe; the database unique index is the
        // host's create-time authority, so the module itself accepts the duplicate.
        var module = session.Lower(domain, analysis.RequireClean());
        var source = new CSharpGenerator().Generate(module);
        await Assert.That(source).DoesNotContain("ExistsWithCode");
        await Assert.That(source).DoesNotContain("db.Exists(");
        var assembly = WhenAnySimulatePrintAgreeTests.CompileGenerated(source, "UniqueParity");
        var printedLot = WhenAnySimulatePrintAgreeTests.CreateEntity(assembly, "Lot");
        var printedSecond = Invoke(printedLot, "Issue", ("code", "A"));
        var printedThird = Invoke(printedLot, "Issue", ("code", "B"));

        await Assert.That(first.Succeeded).IsTrue();
        await Assert.That(second.Succeeded).IsFalse();
        await Assert.That(third.Succeeded).IsTrue();
        await Assert.That(Success(printedSecond)).IsTrue();
        await Assert.That(Success(printedThird)).IsTrue();
        await Assert.That(second.Error).Contains("Unique constraint violated");
        await Assert.That(exec.LinkedTargets("widgets", lot).Count).IsEqualTo(2);
    }

    [Test]
    public async Task NestedSecondCreate_SimulatorFailsAtCommitAndRollsBack_PrintedModuleEmitsNoProbe() {
        var (domain, analysis, session) = Evolve(Dsl);
        var exec = ModuleExec.For(domain);

        var lotEntity = domain.Types.OfType<Entity>().First(e => e.Name == "Lot");
        var lot = exec.Create((lotEntity).Name, new Dictionary<string, object?>()).Instance!;
        var simulate = exec.Invoke(lot, "Double", new Dictionary<string, object?> { ["code"] = "A" });

        var module = session.Lower(domain, analysis.RequireClean());
        var source = new CSharpGenerator().Generate(module);
        await Assert.That(source).DoesNotContain("ExistsWithCode");
        await Assert.That(source).DoesNotContain("db.Exists(");
        var assembly = WhenAnySimulatePrintAgreeTests.CompileGenerated(source, "UniqueParityNested");
        var printedLot = WhenAnySimulatePrintAgreeTests.CreateEntity(assembly, "Lot");
        var printed = Invoke(printedLot, "Double", ("code", "A"));

        // Both creates enter one unit of work; the simulator's commit-time check refuses the
        // duplicate and restores the transaction, while the module carries no create probe.
        await Assert.That(simulate.Succeeded).IsFalse();
        await Assert.That(simulate.Error).Contains("Unique constraint violated");
        await Assert.That(exec.LinkedTargets("widgets", lot)).IsEmpty();
        await Assert.That(Success(printed)).IsTrue();
    }

    [Test]
    public async Task DuplicateAssign_IsEnforcedBySimulatorAndGuardedInPrint() {
        const string dsl = """
            domain Lab
            Widget: entity {
              Code: Text unique
              Relabel: action (code: Text) {
                assign Code to code
              }
            }
            Lot: entity {
              widgets: many Widget
              Issue: action (code: Text) {
                create in widgets { Code: code }
              }
            }
            """;
        var (domain, analysis, session) = Evolve(dsl);
        var exec = ModuleExec.For(domain);
        var lotEntity = domain.Types.OfType<Entity>().First(e => e.Name == "Lot");
        var lot = exec.Create((lotEntity).Name, new Dictionary<string, object?>()).Instance!;
        var issuedA = exec.Invoke(lot, "Issue", new Dictionary<string, object?> { ["code"] = "A" });
        var issuedB = exec.Invoke(lot, "Issue", new Dictionary<string, object?> { ["code"] = "B" });
        var widgets = exec.LinkedTargets("widgets", lot);
        var first = widgets[0];
        var second = widgets[1];

        // C is introduced by assign. The later assign of C is the duplicate; A is freed.
        var moved = exec.Invoke(first, "Relabel", new Dictionary<string, object?> { ["code"] = "C" });
        var self = exec.Invoke(first, "Relabel", new Dictionary<string, object?> { ["code"] = "C" });
        var collide = exec.Invoke(second, "Relabel", new Dictionary<string, object?> { ["code"] = "C" });
        var freed = exec.Invoke(second, "Relabel", new Dictionary<string, object?> { ["code"] = "A" });

        // Print: the pure entity assign skips the Exists probe for the same value and asks the
        // host about a different value; the host's unique index owns state transitions.
        var module = session.Lower(domain, analysis.RequireClean());
        var source = new CSharpGenerator().Generate(module);
        var assembly = WhenAnySimulatePrintAgreeTests.CompileGenerated(source, "UniqueAssignParity");
        var taken = new HashSet<(string Entity, string Property, string Value)>();
        var port = PrintedSupport.NewPort(assembly, (entity, property, value) => taken.Contains((entity, property, value)));
        var printedFirst = WhenAnySimulatePrintAgreeTests.CreateEntity(assembly, "Widget", ("code", "A"));
        var printedSelf = Invoke(printedFirst, "Relabel", ("code", "A"), ("db", port));
        taken.Add(("Lab.Widget", "Code", "C"));
        var printedCollide = Invoke(printedFirst, "Relabel", ("code", "C"), ("db", port));

        await Assert.That(issuedA.Succeeded).IsTrue();
        await Assert.That(issuedB.Succeeded).IsTrue();
        await Assert.That(moved.Succeeded).IsTrue();
        await Assert.That(self.Succeeded).IsTrue();
        await Assert.That(collide.Succeeded).IsFalse();
        await Assert.That(freed.Succeeded).IsTrue();
        await Assert.That((string)first.Bag["Code"]!).IsEqualTo("C");
        await Assert.That((string)second.Bag["Code"]!).IsEqualTo("A");
        await Assert.That(Success(printedSelf)).IsTrue();
        await Assert.That(Success(printedCollide)).IsFalse();
        await Assert.That(Message(printedCollide)).IsEqualTo(collide.Error);
        await Assert.That(collide.Error).Contains("Unique constraint violated");
    }

    private static (Domain Domain, Poly.AbstractSyntax.Analysis.AnalysisResult Analysis, DomainSession Session) Evolve(string poly) =>
        StorageDomain.FromDsl(poly);

    private static object Invoke(object instance, string name, params (string Name, object? Value)[] arguments) {
        var method = instance.GetType().GetMethod(name, PrintedMembers.Any)
            ?? throw new InvalidOperationException($"missing action {name}");
        var parameters = method.GetParameters();
        var args = new object?[parameters.Length];
        var byName = arguments.ToDictionary(a => a.Name, a => a.Value, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < parameters.Length; i++) {
            if (byName.TryGetValue(parameters[i].Name!, out var value))
                args[i] = PrintedSupport.AdaptArgument(parameters[i].ParameterType, value);
            else if (parameters[i].HasDefaultValue)
                args[i] = parameters[i].DefaultValue;
            else
                args[i] = null;
        }
        return method.Invoke(instance, args)!;
    }

    private static bool Success(object result) =>
        (bool)result.GetType().GetProperty("IsSuccess", PrintedMembers.Any)!.GetValue(result)!;

    private static string? Message(object result) =>
        result.GetType().GetProperty("ErrorMessage", PrintedMembers.Any)!.GetValue(result) as string;

    private static string? CodeOf(object instance) =>
        instance.GetType().GetProperty("Code", PrintedMembers.Any)!.GetValue(instance) as string;
}