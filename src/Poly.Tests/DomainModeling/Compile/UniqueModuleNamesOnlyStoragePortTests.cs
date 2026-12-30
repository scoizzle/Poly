using Poly.DomainModeling.Analysis;
using Poly.DomainModeling;
using Poly.DomainModeling.Evolution;
using Poly.Extensions.CSharp;

namespace Poly.Tests.DomainModeling.Compile;

/// <summary>
/// S13.2b: the lowered module reaches unique state only through the
/// <see cref="IStoragePort"/> it is handed. It never names the DEI runtime, so
/// a host can run it without <c>DomainInstanceStore</c>.
/// </summary>
public class UniqueModuleNamesOnlyStoragePortTests {
    private const string Dsl = """
        domain Lab
        Widget: entity {
          Code: Text unique
          Relabel: action (code: Text) {
            assign Code to code
          }
        }
        """;

    [Test]
    public async Task EmittedModule_NamesNoDeiRuntime() {
        var source = Lower(Dsl);

        await Assert.That(source).DoesNotContain("DomainInstanceStore");
        await Assert.That(source).DoesNotContain("PrintedPort");
        await Assert.That(source).DoesNotContain("PrintedCollision");
        await Assert.That(source).DoesNotContain("PrintedRecord");
        await Assert.That(source).DoesNotContain("ExistsWithCode");
        await Assert.That(source).Contains("db.Exists(\"Lab.Widget\", \"Code\"");
    }

    [Test]
    public async Task Create_WhenKeyAlreadyExists_AcceptsAndLeavesUniquenessToSave() {
        var assembly = WhenAnySimulatePrintAgreeTests.CompileGenerated(Lower(Dsl), "UniqueOnlyPortCreate");
        var type = assembly.GetType("Widget")!;
        var create = type.GetMethods(PrintedMembers.Any)
            .Single(m => m.Name == "Create" && m.IsStatic);
        // Create takes no IStoragePort, so there is no probe path to touch.
        await Assert.That(create.GetParameters().Any(p =>
            string.Equals(p.ParameterType.FullName, "Poly.Runtime.IStoragePort", StringComparison.Ordinal))).IsFalse();
        var first = ExportedCSharp.InvokeCreate(type, ("code", "A"));
        var second = ExportedCSharp.InvokeCreate(type, ("code", "A"));

        await Assert.That(Success(first)).IsTrue();
        await Assert.That(Success(second)).IsTrue();
    }

    [Test]
    public async Task Create_WhenKeyIsFree_DoesNotProbeOrRecordOnThePort() {
        var assembly = WhenAnySimulatePrintAgreeTests.CompileGenerated(Lower(Dsl), "UniqueOnlyPortFree");
        var type = assembly.GetType("Widget")!;
        var create = type.GetMethods(PrintedMembers.Any)
            .Single(m => m.Name == "Create" && m.IsStatic);
        await Assert.That(create.GetParameters().Any(p =>
            string.Equals(p.ParameterType.FullName, "Poly.Runtime.IStoragePort", StringComparison.Ordinal))).IsFalse();
        var result = ExportedCSharp.InvokeCreate(type, ("code", "A"));

        await Assert.That(Success(result)).IsTrue();
        await Assert.That(create.ReturnType.FullName).Contains("DomainResult");
    }

    [Test]
    public async Task Assign_WhenPortHasTheKey_FailsThroughPortExists() {
        var assembly = WhenAnySimulatePrintAgreeTests.CompileGenerated(Lower(Dsl), "UniqueOnlyPortAssign");
        var port = new RecordingPort();
        var type = assembly.GetType("Widget")!;
        var widget = ExportedCSharp.CreateEntity(type, ("code", "A"));
        port.Seed("Lab.Widget", "Code", "B");

        var relabel = type.GetMethod("Relabel", PrintedMembers.Any)!;
        var result = relabel.Invoke(widget, ["B", PrintedSupport.AdaptPort(assembly, port)])!;

        await Assert.That(Success(result)).IsFalse();
        await Assert.That(Message(result)).Contains("Unique constraint violated");
        await Assert.That(type.GetProperty("Code", PrintedMembers.Any)!.GetValue(widget)).IsEqualTo("A");
    }

    private static string Lower(string poly) => StorageDomain.Printed(poly);

    private static bool Success(object result) =>
        (bool)result.GetType().GetProperty("IsSuccess", PrintedMembers.Any)!.GetValue(result)!;

    private static string? Message(object result) =>
        result.GetType().GetProperty("ErrorMessage", PrintedMembers.Any)!.GetValue(result) as string;

    private sealed class RecordingPort {
        private readonly HashSet<(string, string, string)> _keys = [];
        public List<(string, string, string)> ExistsCalls { get; } = [];

        public void Seed(string entity, string property, string value) => _keys.Add((entity, property, value));

        public bool Exists(string entity, string property, string value) {
            ExistsCalls.Add((entity, property, value));
            return _keys.Contains((entity, property, value));
        }

    }
}