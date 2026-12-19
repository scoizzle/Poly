using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Runtime;

public class TracedCreateInParityTests {
    private const string Dsl = """
        domain Spawner
        Parent: entity {
          Items: many Item
          Spawn: action { create in Items { } }
        }
        Item: entity { }
        """;

    [Test]
    public async Task CreateIn_UnderTraceListener_SimulationAgreesWithPrintedModule() {
        using var capture = VmTraceCapture.Start();
        await ParityScenario.FromDsl(Dsl, "SpawnerTraced")
            .AssertAgree(side => {
                side.Create("Parent");
                side.Invoke("Spawn");
            });
    }

    [Test]
    public async Task CreateIn_NoTraceListener_SimulationAgreesWithPrintedModule() {
        await ParityScenario.FromDsl(Dsl, "SpawnerUntraced")
            .AssertAgree(side => {
                side.Create("Parent");
                side.Invoke("Spawn");
            });
    }
}
