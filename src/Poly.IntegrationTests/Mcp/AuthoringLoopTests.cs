using System.Text.Json.Nodes;

using Poly.IntegrationTests.TestHelpers;

namespace Poly.IntegrationTests.Mcp;

/// <summary>
/// The authoring loop an agent runs, over stdio against one <c>poly mcp</c> process: write the domain, have a
/// contradiction refused, fix it, run it on the VM, change a rule and run it again. Nothing here exports,
/// builds or restarts: the <c>.poly</c> text is the only thing that changes between two runs.
/// </summary>
public class AuthoringLoopTests {
    private const string Lending = """
        domain Lending

        Fee: function (amount: Number) -> Number = amount * 2

        Borrower: entity {
          Name: Text
          Email: Text unique
          loans: many Loan
          // One open application at a time.
          CanApply: policy { count loans < 1 }

          Apply: action (amount: Number) require CanApply {
            create in loans { Amount: amount }
          }
        }

        Loan: entity {
          Amount: Number range(1, 1000)
          Charge: Number default(0)
          Balance: Number default(0)
          borrower: Borrower

          Small: policy { Amount <= 500 }

          Requested: stage {
            Approve: action require Small {
              assign Charge to Fee(Amount)
              transition to Active
            }
          }

          Active: stage {
            entry { assign Balance to Amount }
          }
        }
        """;

    private static readonly JsonObject CreateAnn = Create("ann", "Borrower", new JsonObject { ["Name"] = "Ann", ["Email"] = "ann@example.com" });

    private static async Task LoopContradictionIsRefusedThenFixedAsync(McpClient host) {
        // 1. Author: the first poly_define names and creates the implicit default workspace.
        var workspace = await OpenAndApplyAsync(host, "LendingContradiction", Lending, revision: 1);
        await Assert.That(await RunLoanAsync(host, workspace, amount: 400)).IsEqualTo("Active Charge=800 Balance=400");

        // 2. A guard no loan can pass: the whole edit is refused, at the action it makes impossible.
        var refused = await host.ToolAsync("poly_define", Edit(workspace, "Loan.Small", "Small: policy { Amount > 5000 }"));
        await Assert.That(refused["ok"]!.GetValue<bool>()).IsFalse();
        var error = refused["findings"]!.AsArray().Single(f => f!["severity"]!.GetValue<string>() == "Error")!;
        await Assert.That(error["code"]!.GetValue<string>()).IsEqualTo("DMCS001");
        await Assert.That(error["path"]!.GetValue<string>()).IsEqualTo("Lending/Loan/Requested/Approve");
        await Assert.That(error["line"]!.GetValue<int>()).IsEqualTo(LineOf(Lending, "Approve: action"));

        // The refusal changed nothing: the accepted model, its revision and its live instances are still there.
        await Assert.That(refused["state"]!["revision"]!.GetValue<int>()).IsEqualTo(1);
        await Assert.That(refused["state"]!["instances"]!.GetValue<int>()).IsEqualTo(2);

        // 3. Fix it, and prove the action that was impossible.
        await AppliedAsync(host, Edit(workspace, "Loan.Small", "Small: policy { Amount <= 600 }"), revision: 2);
        var check = await host.ToolAsync("poly_check", new JsonObject { ["workspace"] = workspace, ["select"] = "Loan.Approve" });
        await Assert.That(check["data"]!["verdict"]!.GetValue<string>()).IsEqualTo("proven").Because(check.ToJsonString());

        // 4. Run the verified model: the rule holds on both sides of its bound.
        await Assert.That(await RunLoanAsync(host, workspace, amount: 600)).IsEqualTo("Active Charge=1200 Balance=600");
        await Assert.That(await RunLoanAsync(host, workspace, amount: 800)).IsEqualTo("Policy Loan.Approve Small");

        // 5. Change only the rule: the same scenario, in the same process, now passes.
        await AppliedAsync(host, Edit(workspace, "Loan.Small", "Small: policy { Amount <= 900 }"), revision: 3);
        await Assert.That(await RunLoanAsync(host, workspace, amount: 800)).IsEqualTo("Active Charge=1600 Balance=800");
    }

    /// <summary>Every kind of rule the module lowers is live after an edit, not only a policy.</summary>
    private static async Task RuleEditsConstraintEffectGuardAndFunctionAsync(McpClient host) {
        var workspace = await OpenAndApplyAsync(host, "LendingRuleEdits", Lending, revision: 1);

        // A property constraint.
        await AppliedAsync(host, Edit(workspace, "Loan.Amount", "Amount: Number range(1, 300)"), revision: 2);
        await Assert.That(await RunLoanAsync(host, workspace, amount: 400)).IsEqualTo("Range Borrower.Apply.Loan.Amount");
        await AppliedAsync(host, Edit(workspace, "Loan.Amount", "Amount: Number range(1, 1000)"), revision: 3);

        // An action body.
        await AppliedAsync(host, Edit(workspace, "Loan.Requested.Approve",
            "Approve: action require Small { assign Charge to 7 transition to Active }"), revision: 4);
        await Assert.That(await RunLoanAsync(host, workspace, amount: 400)).IsEqualTo("Active Charge=7 Balance=400");

        // A guard that reads related instances.
        await Assert.That(await ApplyTwiceAsync(host, workspace)).IsEqualTo("Policy Borrower.Apply CanApply");
        await AppliedAsync(host, Edit(workspace, "Borrower.CanApply", "CanApply: policy { count loans < 2 }"), revision: 5);
        await Assert.That(await ApplyTwiceAsync(host, workspace)).IsEqualTo("ok");

        // A function is not an edit target, so its change is a whole document.
        await AppliedAsync(host, Document(workspace, Lending.Replace("amount * 2", "amount * 3", StringComparison.Ordinal)), revision: 6);
        await Assert.That(await RunLoanAsync(host, workspace, amount: 400)).IsEqualTo("Active Charge=1200 Balance=400");
    }

    /// <summary>
    /// The loop compiles no C#: after it has authored, refused, edited and run a domain, the live host has loaded no
    /// Roslyn assembly, so a rule that changed between two runs changed on the VM. The tool ships Roslyn for
    /// <c>poly conversions</c>, so what is on disk says nothing about the loop.
    /// </summary>
    private static async Task LoopLoadsNoCSharpCompilerAsync(McpClient host) {
        var workspace = await OpenAndApplyAsync(host, "LendingNoCompiler", Lending, revision: 1);
        await Assert.That(await RunLoanAsync(host, workspace, amount: 800)).IsEqualTo("Policy Loan.Approve Small");
        var refused = await host.ToolAsync("poly_define", Edit(workspace, "Loan.Small", "Small: policy { Amount > 5000 }"));
        await Assert.That(refused["ok"]!.GetValue<bool>()).IsFalse();
        await AppliedAsync(host, Edit(workspace, "Loan.Small", "Small: policy { Amount <= 900 }"), revision: 2);
        var check = await host.ToolAsync("poly_check", new JsonObject { ["workspace"] = workspace, ["select"] = "Loan.Approve" });
        await Assert.That(check["data"]!["verdict"]!.GetValue<string>()).IsEqualTo("proven").Because(check.ToJsonString());
        await Assert.That(await RunLoanAsync(host, workspace, amount: 800)).IsEqualTo("Active Charge=1600 Balance=800");

        var loaded = host.LoadedAssemblies();
        await Assert.That(loaded).Contains("Poly.Interpretation");
        await Assert.That(loaded.Where(IsRoslyn)).IsEmpty();

        // The same probe sees Roslyn in a process that does use it: this one.
        _ = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("class C;");
        await Assert.That(PolyProcess.LoadedAssemblies(Environment.ProcessId).Where(IsRoslyn)).IsNotEmpty();

        static bool IsRoslyn(string assembly) => assembly.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal);
    }

    [Test]
    public async Task AuthoringLoop_Cases() {
        using var host = new SharedStdioHost();
        var cases = new List<TestCase> {
            new("authoring/contradiction-refused-then-fixed-and-rule-edit-live",
                "author Lending, refuse impossible guard, fix and run at 600/800, edit rule to <=900",
                "refusal changes nothing; fixed and edited rules run live on the VM",
                async _ => {
                    host.Reset();
                    await host.RunClientAsync(LoopContradictionIsRefusedThenFixedAsync);
                    return CaseObservation.Pass("ok");
                }),
            new("authoring/rule-edits-constraint-effect-guard-function-live",
                "edit property constraint, action body, related guard, function then run",
                "every rule kind is live on the next run",
                async _ => {
                    host.Reset();
                    await host.RunClientAsync(RuleEditsConstraintEffectGuardAndFunctionAsync);
                    return CaseObservation.Pass("ok");
                }),
            new("authoring/loop-loads-no-csharp-compiler",
                "author, refuse, edit, run, check then inspect loaded assemblies",
                "the live host loads Poly.Interpretation and no Roslyn assembly",
                async _ => {
                    // The loaded-assembly probe needs a pristine host, not one warmed by earlier cases.
                    using var isolated = await PolyProcess.McpAsync();
                    await isolated.InitializeAsync();
                    await LoopLoadsNoCSharpCompilerAsync(isolated);
                    return CaseObservation.Pass("ok");
                }),
        };
        await CaseRunner.RunAsync("integration/authoring-loop", cases, expectedCount: 3);
    }

    /// <summary>
    /// Applies for a loan through <c>Borrower.Apply</c>, approves it, and answers the loan's end state, or the
    /// failure kind, element path and guard of the step that stopped the scenario.
    /// </summary>
    private static async Task<string> RunLoanAsync(McpClient host, string workspace, int amount) {
        var applied = await SimulateAsync(host, workspace, reset: true, CreateAnn.DeepClone(), Apply("ann", amount),
            new JsonObject { ["op"] = "list", ["entity"] = "Loan" });
        if (Failure(applied) is { } refused)
            return refused;

        var loan = applied[2]!["data"]!["instances"]!.AsArray().Single()!["instanceId"]!.GetValue<string>();
        var approved = await SimulateAsync(host, workspace, reset: false,
            new JsonObject { ["op"] = "invoke", ["instanceId"] = loan, ["action"] = "Approve" },
            new JsonObject { ["op"] = "get", ["instanceId"] = loan });
        if (Failure(approved) is { } blocked)
            return blocked;

        var instance = approved[1]!["data"]!["instance"]!;
        string Value(string name) => instance["properties"]!.AsArray().Single(p => p!["name"]!.GetValue<string>() == name)!["value"]!.GetValue<string>();
        return $"{instance["currentStage"]!.GetValue<string>()} Charge={Value("Charge")} Balance={Value("Balance")}";
    }

    private static async Task<string> ApplyTwiceAsync(McpClient host, string workspace) =>
        Failure(await SimulateAsync(host, workspace, reset: true, CreateAnn.DeepClone(), Apply("ann", 100), Apply("ann", 100))) ?? "ok";

    private static async Task<JsonArray> SimulateAsync(McpClient host, string workspace, bool reset, params JsonNode[] steps) {
        var response = await host.ToolAsync("poly_simulate", new JsonObject {
            ["workspace"] = workspace,
            ["steps"] = new JsonArray(steps),
            ["reset"] = reset,
        });
        await Assert.That(response["ok"]!.GetValue<bool>()).IsTrue().Because(response.ToJsonString());
        return response["data"]!["trace"]!.AsArray();
    }

    /// <summary>The typed failure of the step that stopped the run, or null when every step passed.</summary>
    private static string? Failure(JsonArray trace) {
        if (trace.FirstOrDefault(step => !step!["ok"]!.GetValue<bool>()) is not { } failed)
            return null;
        if (failed["data"]?["invokeActionResult"]?["failure"] is not { } failure)
            throw new InvalidOperationException($"The step failed with no typed failure: {failed.ToJsonString()}");
        var guard = failure["guard"]?.GetValue<string>();
        return $"{failure["kind"]!.GetValue<string>()} {failure["elementPath"]!.GetValue<string>()}" + (guard is null ? "" : $" {guard}");
    }

    private static async Task<string> OpenAndApplyAsync(McpClient host, string name, string poly, int revision) {
        var response = await host.ToolAsync("poly_define", new JsonObject { ["name"] = name, ["poly"] = poly });
        await Assert.That(response["ok"]!.GetValue<bool>()).IsTrue().Because(response.ToJsonString());
        await Assert.That(response["state"]!["revision"]!.GetValue<int>()).IsEqualTo(revision);
        return response["state"]!["workspace"]!.GetValue<string>();
    }

    private static async Task AppliedAsync(McpClient host, JsonObject define, int revision) {
        var response = await host.ToolAsync("poly_define", define);
        await Assert.That(response["ok"]!.GetValue<bool>()).IsTrue().Because(response.ToJsonString());
        await Assert.That(response["state"]!["revision"]!.GetValue<int>()).IsEqualTo(revision);
    }

    private static JsonObject Document(string workspace, string poly) => new() { ["workspace"] = workspace, ["poly"] = poly };

    private static JsonObject Edit(string workspace, string path, string dsl) => new() {
        ["workspace"] = workspace,
        ["edit"] = new JsonArray(new JsonObject { ["op"] = "replace", ["path"] = path, ["dsl"] = dsl }).ToJsonString(),
    };

    private static JsonObject Create(string alias, string entity, JsonObject properties) =>
        new() { ["op"] = "create", ["entity"] = entity, ["properties"] = properties, ["as"] = alias };

    private static JsonObject Apply(string borrower, int amount) =>
        new() { ["op"] = "invoke", ["instanceId"] = borrower, ["action"] = "Apply", ["args"] = new JsonObject { ["amount"] = amount } };

    private static int LineOf(string text, string fragment) =>
        text[..text.IndexOf(fragment, StringComparison.Ordinal)].Count(c => c == '\n') + 1;
}