using Poly.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1521: a returning entity action whose final statement is <c>if / else</c> returns the created
/// entity from every branch on analysis, the VM and printed C#. A missing branch or a branch that
/// does not produce the declared type is refused at analysis (DMEFF010), never accepted then failed
/// at runtime.
/// </summary>
public class ReturningConditionalActionTests {
    private const string Dsl = """
        domain Test
        Tenant: entity key(Id) {
          Id: Text unique length(1, 10)
        }
        Item: entity key(Id) {
          Id: Text unique prefixed("item_")
          tenant: Tenant
          results: many Result
          Run: action (callerTenant: Tenant) -> Result
          {
            if (tenant Id == callerTenant Id) {
              create in results { matched: true }
            } else {
              create in results { matched: false }
            }
          }
        }
        Result: entity key(Id) {
          Id: Text unique prefixed("res_")
          matched: Boolean default(false)
          item: Item
        }
        """;

    private const string NestedDsl = """
        domain Test
        Item: entity key(Id) {
          Id: Text unique prefixed("item_")
          count: Number default(0)
          results: many Result
          Run: action -> Result {
            if (count > 10) {
              create in results { matched: true }
            } else if (count > 5) {
              create in results { matched: false }
            } else {
              create in results { matched: true }
            }
          }
        }
        Result: entity key(Id) {
          Id: Text unique prefixed("res_")
          matched: Boolean default(false)
          item: Item
        }
        """;

    [Test]
    public async Task ReturningIfElse_SimulateAndPrintedCSharpAgree_AndReturnCreatedEntity() {
        var (simulate, printed) = ParityScenario.FromDsl(Dsl, "ReturningIfElse").Run(side => {
            var other = side.Create("Tenant", ("Id", "tenant-b"));
            var caller = side.Create("Tenant", ("Id", "tenant-a"));
            side.Create("Item", ("tenant", other));
            side.Invoke("Run", ("callerTenant", caller));
            side.UseLinked("results", 0);
            side.Create("Item", ("tenant", caller));
            side.Invoke("Run", ("callerTenant", caller));
            side.UseLinked("results", 0);
        });
        var differences = ParityScenario.Differences(simulate, printed)
            .Where(d => !d.Contains("'Id' differs", StringComparison.Ordinal))
            .ToList();
        await Assert.That(differences).IsEmpty();
        var outcomes = simulate;

        await Assert.That(outcomes[3].Success).IsTrue()
            .Because($"{outcomes[3].ExceptionType} {outcomes[3].Message}");
        await Assert.That(outcomes[4].State["matched"]).IsEqualTo("False");
        await Assert.That(outcomes[6].Success).IsTrue()
            .Because($"{outcomes[6].ExceptionType} {outcomes[6].Message}");
        await Assert.That(outcomes[7].State["matched"]).IsEqualTo("True");

        var (_, _, exec) = EvolvedDomain.Executable(Dsl);
        var callerTenant = exec.Create("Tenant", new Dictionary<string, object?> { ["Id"] = "tenant-a" }).Instance!;
        var item = exec.Create("Item", new Dictionary<string, object?> { ["tenant"] = callerTenant }).Instance!;
        var run = exec.Invoke(item, "Run", new Dictionary<string, object?> { ["callerTenant"] = callerTenant });

        await Assert.That(run.Succeeded).IsTrue().Because(run.Error ?? "");
        await Assert.That(run.Instance?.EntityName).IsEqualTo("Result");
        await Assert.That((bool)run.Instance!.Bag["matched"]!).IsTrue();
    }

    [Test]
    public async Task ReturningNestedIfElseIf_AllBranchesAgreeAndReturnCreatedEntity() {
        var (simulate, printed) = ParityScenario.FromDsl(NestedDsl, "ReturningNestedIfElse").Run(side => {
            side.Create("Item", ("count", 20L));
            side.Invoke("Run");
            side.UseLinked("results", 0);
            side.Create("Item", ("count", 7L));
            side.Invoke("Run");
            side.UseLinked("results", 0);
            side.Create("Item", ("count", 3L));
            side.Invoke("Run");
            side.UseLinked("results", 0);
        });
        var differences = ParityScenario.Differences(simulate, printed)
            .Where(d => !d.Contains("'Id' differs", StringComparison.Ordinal))
            .ToList();
        await Assert.That(differences).IsEmpty();
        var outcomes = simulate;

        await Assert.That(outcomes[1].Success).IsTrue();
        await Assert.That(outcomes[2].State["matched"]).IsEqualTo("True");
        await Assert.That(outcomes[4].Success).IsTrue();
        await Assert.That(outcomes[5].State["matched"]).IsEqualTo("False");
        await Assert.That(outcomes[7].Success).IsTrue();
        await Assert.That(outcomes[8].State["matched"]).IsEqualTo("True");
    }

    [Test]
    [Arguments("missing else", """
        if (count > 10) { create in results { matched: true } }
        """)]
    [Arguments("non-producing branch", """
        if (count > 10) { create in results { matched: true } }
        else { assign count to 0 }
        """)]
    [Arguments("nested else-if missing final else", """
        if (count > 10) { create in results { matched: true } }
        else if (count > 5) { create in results { matched: false } }
        """)]
    public async Task ReturningConditional_MissingOrNonProducingBranch_IsRejectedAtAnalysis(string label, string body) {
        var dsl = $$"""
            domain Test
            Item: entity key(Id) {
              Id: Text unique prefixed("item_")
              count: Number default(0)
              results: many Result
              Run: action -> Result {
                {{body}}
              }
            }
            Result: entity key(Id) {
              Id: Text unique prefixed("res_")
              matched: Boolean default(false)
              item: Item
            }
            """;

        var errors = EvolvedDomain.ErrorsOf(dsl);
        await Assert.That(errors.Any(d =>
            d.Code == "DMEFF010"
            && d.Message.Contains("final statement", StringComparison.Ordinal))).IsTrue()
            .Because(label);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = PolyApp.Run(["check"], new StringReader(dsl), true, stdout, stderr);
        await Assert.That(exit).IsNotEqualTo(0).Because(label);
    }
}
