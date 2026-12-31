using Poly.AbstractSyntax.Nodes;
using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.Extensions.Product;

namespace Poly.Tests.Compilation;

/// <summary>
/// Direct cross-domain action invokes, field reads, and policy reads lowered into the module and
/// executed by the workspace simulator (VM code), with atomic workspace rollback.
/// </summary>
public sealed class CrossDomainDirectCallRuntimeTests {
    private const string Billing = """
        domain Billing

        UsageCharge: public value {
          Quantity: Number
        }

        Entitlement: public entity key(Id) {
          Id: Text
          Title: Text
          Limit: Number default(0)
          Positive: policy { Limit > 0 }
          View: public action (request: UsageCharge) require Positive { }
          SetLimit: public action (amount: Number) { assign Limit to amount }
          Touch: public action { assign Limit to Limit + 1 }
          Boost: public action (amount: Number) { assign Limit to Limit + amount }
          Guarded: public action require Positive { assign Limit to Limit + 1 }
          Hidden: action { assign Limit to Limit + 1 }
        }
        """;

    private const string Mcp = """
        domain Mcp
        uses billing

        Quota: entity {
          Id: Text
          Link: Entitlement optional
          Last: Text default("")
          Count: Number default(0)
          TitleCopy: Text default("")
          LimitCopy: Number default(0)
          Flag: Boolean default(false)
          Safe: policy { Count < 5 }
          Never: policy { Count < 0 }
          LinkPositive: policy { Link.Positive }
          RequireLink: action require LinkPositive { assign Flag to true }
          Bump: action require Safe {
            assign Count to 10
            invoke Link.Touch
          }
          Check: action (request: UsageCharge) {
            assign Last to "before"
            invoke Link.View(request: request)
            assign Last to "after"
          }
          BoostLink: action (amount: Number) {
            invoke Link.Boost(amount: amount)
          }
          CalleeFails: action {
            assign Count to 7
            invoke Link.Guarded
          }
          Fail: action require Never { assign Count to 1 }
          FailLater: action {
            assign Count to 5
            invoke Link.Touch
            invoke Fail
          }
          TouchLink: action {
            invoke Link.Touch
          }
          ReadDot: action {
            assign TitleCopy to Link.Title
            assign LimitCopy to Link.Limit
            if (Link.Positive) { assign Flag to true }
          }
          ReadPath: action {
            assign TitleCopy to Link Title
            assign LimitCopy to Link Limit
            if (Link Positive) { assign Flag to true }
          }
          ReadPolicyOnly: action {
            if (Link.Positive) { assign Flag to true }
          }
          Run: action (run: EntitlementRef) {
            assign TitleCopy to run.Title
            assign LimitCopy to run.Limit
            invoke run.Touch
          }
          PathRun: action (run: EntitlementRef) {
            assign TitleCopy to run Title
          }
          GuardedRun: action (run: EntitlementRef) {
            assign Count to 9
            invoke run.Guarded
          }
          ForwardRun: action (run: EntitlementRef) {
            invoke LocalForward(forward: run)
          }
          LocalForward: action (forward: EntitlementRef) {
            assign TitleCopy to forward.Title
            invoke forward.Touch
          }
        }
        """;

    private static WorkspaceCompiler Compiler() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

    private static WorkspaceCompileResult Compile(params (string File, string Text)[] documents) =>
        Compiler().Compile([.. documents.Select(document => new WorkspaceDocument(document.File, document.Text))]);

    private static CompileResult File(WorkspaceCompileResult result, string name) =>
        result.Documents.Single(document => Path.GetFileName(document.File) == name);

    private static string Diagnostics(WorkspaceCompileResult result) =>
        string.Join("; ", result.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));

    private static WorkspaceSimulator Simulator() {
        var compiled = Compile(("billing.poly", Billing), ("mcp.poly", Mcp));
        if (!compiled.Succeeded)
            throw new InvalidOperationException(Diagnostics(compiled));
        return new WorkspaceSimulator(compiled);
    }

    private static Dictionary<string, object?> Props(params (string Name, object? Value)[] values) {
        var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in values)
            properties[name] = value;
        return properties;
    }

    private static object? Value(WorkspaceSimulator simulator, string domain, string instance, string property) =>
        simulator.FindInstance(domain, instance)!.Properties[property];

    [Test]
    public async Task DirectInvoke_ReadOnlyCalleeFailure_TranslatesKindPathGuard_AndMissingTargetFails() {
        var simulator = Simulator();
        var entitlement = simulator.Create("billing", "Entitlement",
            Props(("Id", "ent_0"), ("Title", "t")));
        var quota = simulator.Create("mcp", "Quota", Props(("Id", "q0"), ("LinkId", "ent_0")));
        await Assert.That(entitlement.Succeeded).IsTrue().Because(entitlement.Message ?? "");
        await Assert.That(quota.Succeeded).IsTrue().Because(quota.Message ?? "");

        var failed = simulator.Invoke("mcp", quota.InstanceId!, "Check", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["Quantity"] = 1L },
        });
        await Assert.That(failed.Succeeded).IsFalse();
        await Assert.That(failed.Failure).IsNotNull();
        await Assert.That(failed.Failure!.Kind).IsEqualTo(FailureKind.Policy);
        await Assert.That(failed.Failure.ElementPath).Contains("Entitlement.View");
        await Assert.That(failed.Failure.Guard).IsEqualTo("Positive");
        await Assert.That(Value(simulator, "mcp", quota.InstanceId!, "Last")).IsEqualTo("");

        var missing = simulator.Create("mcp", "Quota", Props(("Id", "q_missing"), ("LinkId", "missing")));
        await Assert.That(missing.Succeeded).IsTrue();
        var missingStep = simulator.Invoke("mcp", missing.InstanceId!, "Check", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["Quantity"] = 1L },
        });
        await Assert.That(missingStep.Succeeded).IsFalse();
        await Assert.That(missingStep.Failure).IsNotNull();
        await Assert.That(missingStep.Failure!.Kind).IsEqualTo(FailureKind.MissingTarget);
        await Assert.That(missingStep.Failure.Message).Contains("Entitlement");
        await Assert.That(Value(simulator, "mcp", missing.InstanceId!, "Last")).IsEqualTo("");
    }

    [Test]
    public async Task DirectInvoke_MutatingAction_MutatesProducer_AndCallerGuardAndUnlinkedTargetHold() {
        var simulator = Simulator();
        var entitlement = simulator.Create("billing", "Entitlement",
            Props(("Id", "ent_1"), ("Title", "t")));
        var quota = simulator.Create("mcp", "Quota", Props(("Id", "q1"), ("LinkId", "ent_1")));
        await Assert.That(entitlement.Succeeded && quota.Succeeded).IsTrue();

        var bumped = simulator.Invoke("mcp", quota.InstanceId!, "Bump");
        await Assert.That(bumped.Succeeded).IsTrue().Because(bumped.Message ?? "");
        await Assert.That(Value(simulator, "billing", entitlement.InstanceId!, "Limit")).IsEqualTo(1L);
        await Assert.That(Value(simulator, "mcp", quota.InstanceId!, "Count")).IsEqualTo(10L);

        // The caller's own require policy now refuses before the cross-domain call runs.
        var refused = simulator.Invoke("mcp", quota.InstanceId!, "Bump");
        await Assert.That(refused.Succeeded).IsFalse();
        await Assert.That(Value(simulator, "billing", entitlement.InstanceId!, "Limit")).IsEqualTo(1L);
        await Assert.That(Value(simulator, "mcp", quota.InstanceId!, "Count")).IsEqualTo(10L);

        // An unlinked optional relationship has no match and fails cleanly, rolling the caller back.
        var unlinked = simulator.Create("mcp", "Quota", Props(("Id", "q_unlinked")));
        await Assert.That(unlinked.Succeeded).IsTrue();
        var unlinkedStep = simulator.Invoke("mcp", unlinked.InstanceId!, "Bump");
        await Assert.That(unlinkedStep.Succeeded).IsFalse();
        await Assert.That(unlinkedStep.Failure).IsNotNull();
        await Assert.That(unlinkedStep.Failure!.Kind).IsEqualTo(FailureKind.MissingTarget);
        await Assert.That(Value(simulator, "mcp", unlinked.InstanceId!, "Count")).IsEqualTo(0L);
    }

    [Test]
    public async Task DirectInvoke_AtomicRollback_RestoresCallerAndProducer_AndRetryWorks() {
        var simulator = Simulator();
        var entitlement = simulator.Create("billing", "Entitlement",
            Props(("Id", "ent_2"), ("Title", "t")));
        var quota = simulator.Create("mcp", "Quota", Props(("Id", "q3"), ("LinkId", "ent_2")));
        await Assert.That(entitlement.Succeeded && quota.Succeeded).IsTrue();

        // Callee fails after the caller assigned a local property.
        var calleeFailed = simulator.Invoke("mcp", quota.InstanceId!, "CalleeFails");
        await Assert.That(calleeFailed.Succeeded).IsFalse();
        await Assert.That(Value(simulator, "mcp", quota.InstanceId!, "Count")).IsEqualTo(0L);
        await Assert.That(Value(simulator, "billing", entitlement.InstanceId!, "Limit")).IsEqualTo(0L);

        // Callee succeeds (mutating the producer) and then the caller fails later.
        var callerFailed = simulator.Invoke("mcp", quota.InstanceId!, "FailLater");
        await Assert.That(callerFailed.Succeeded).IsFalse().Because(callerFailed.Message ?? "");
        await Assert.That(Value(simulator, "mcp", quota.InstanceId!, "Count")).IsEqualTo(0L);
        await Assert.That(Value(simulator, "billing", entitlement.InstanceId!, "Limit")).IsEqualTo(0L);

        // The restored workspace is usable: the retry sees the rolled-back producer state.
        var retry = simulator.Invoke("mcp", quota.InstanceId!, "TouchLink");
        await Assert.That(retry.Succeeded).IsTrue().Because(retry.Message ?? "");
        await Assert.That(Value(simulator, "billing", entitlement.InstanceId!, "Limit")).IsEqualTo(1L);
    }

    [Test]
    public async Task PolicyBody_CrossDomainRead_ThreadsPortThroughCallerAction() {
        var simulator = Simulator();
        var entitlement = simulator.Create("billing", "Entitlement", Props(("Id", "ent_p"), ("Title", "p")));
        await Assert.That(entitlement.Succeeded).IsTrue().Because(entitlement.Message ?? "");
        var set = simulator.Invoke("billing", entitlement.InstanceId!, "SetLimit",
            new Dictionary<string, object?> { ["amount"] = 3L });
        await Assert.That(set.Succeeded).IsTrue().Because(set.Message ?? "");
        var quota = simulator.Create("mcp", "Quota", Props(("Id", "q_p"), ("LinkId", "ent_p")));
        await Assert.That(quota.Succeeded).IsTrue();

        var passed = simulator.Invoke("mcp", quota.InstanceId!, "RequireLink");
        await Assert.That(passed.Succeeded).IsTrue().Because(passed.Message ?? "");
        await Assert.That((bool)Value(simulator, "mcp", quota.InstanceId!, "Flag")!).IsTrue();

        var missing = simulator.Create("mcp", "Quota", Props(("Id", "q_p_missing"), ("LinkId", "missing")));
        await Assert.That(missing.Succeeded).IsTrue();
        var failed = simulator.Invoke("mcp", missing.InstanceId!, "RequireLink");
        await Assert.That(failed.Succeeded).IsFalse();
        await Assert.That(failed.Failure!.Kind).IsEqualTo(FailureKind.MissingTarget);
    }

    [Test]
    public async Task NestedCrossDomainCalls_RollBackEveryDomainOnFailure() {
        const string middle = """
            domain Middle
            uses billing

            Gate: internal entity key(Id) {
              Id: Text
              entitlement: Entitlement optional
              Touches: Number default(0)
              Fanout: internal action {
                assign Touches to Touches + 1
                invoke entitlement.Touch
              }
            }
            """;
        const string edge = """
            domain Edge
            uses middle

            Relay: entity {
              Id: Text
              gate: Gate optional
              Steps: Number default(0)
              Never: policy { Steps < 0 }
              Fail: action require Never { assign Steps to 1 }
              ChainFail: action {
                assign Steps to 5
                invoke gate.Fanout
                invoke Fail
              }
              ChainOk: action {
                invoke gate.Fanout
              }
            }
            """;
        var compiled = Compile(
            ("billing.poly", Billing), ("middle.poly", middle), ("edge.poly", edge));
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));
        var simulator = new WorkspaceSimulator(compiled);
        var entitlement = simulator.Create("billing", "Entitlement", Props(("Id", "ent_n"), ("Title", "n")));
        var gate = simulator.Create("middle", "Gate", Props(("Id", "g1"), ("entitlementId", "ent_n")));
        var relay = simulator.Create("edge", "Relay", Props(("Id", "r1"), ("gateId", "g1")));
        await Assert.That(entitlement.Succeeded && gate.Succeeded && relay.Succeeded).IsTrue()
            .Because($"{entitlement.Message} {gate.Message} {relay.Message}");

        var failed = simulator.Invoke("edge", relay.InstanceId!, "ChainFail");
        await Assert.That(failed.Succeeded).IsFalse().Because(failed.Message ?? "");
        await Assert.That(Value(simulator, "edge", relay.InstanceId!, "Steps")).IsEqualTo(0L);
        await Assert.That(Value(simulator, "middle", gate.InstanceId!, "Touches")).IsEqualTo(0L);
        await Assert.That(Value(simulator, "billing", entitlement.InstanceId!, "Limit")).IsEqualTo(0L);

        var retry = simulator.Invoke("edge", relay.InstanceId!, "ChainOk");
        await Assert.That(retry.Succeeded).IsTrue().Because(retry.Message ?? "");
        await Assert.That(Value(simulator, "middle", gate.InstanceId!, "Touches")).IsEqualTo(1L);
        await Assert.That(Value(simulator, "billing", entitlement.InstanceId!, "Limit")).IsEqualTo(1L);
    }

    [Test]
    public async Task DirectInvoke_PassesTypedArguments_ToProducerAction() {
        var simulator = Simulator();
        var entitlement = simulator.Create("billing", "Entitlement",
            Props(("Id", "ent_arg"), ("Title", "t")));
        var quota = simulator.Create("mcp", "Quota", Props(("Id", "q_arg"), ("LinkId", "ent_arg")));
        await Assert.That(entitlement.Succeeded && quota.Succeeded).IsTrue();

        var boosted = simulator.Invoke("mcp", quota.InstanceId!, "BoostLink",
            new Dictionary<string, object?> { ["amount"] = 4L });
        await Assert.That(boosted.Succeeded).IsTrue().Because(boosted.Message ?? "");
        await Assert.That(Value(simulator, "billing", entitlement.InstanceId!, "Limit")).IsEqualTo(4L);
    }

    [Test]
    public async Task MemberReads_FieldAndPolicy_DotAndPathForms_ReturnValues_AndMissingTargetFails() {
        var simulator = Simulator();
        var entitlement = simulator.Create("billing", "Entitlement",
            Props(("Id", "ent_3"), ("Title", "hello")));
        await Assert.That(entitlement.Succeeded).IsTrue().Because(entitlement.Message ?? "");
        var set = simulator.Invoke("billing", entitlement.InstanceId!, "SetLimit",
            new Dictionary<string, object?> { ["amount"] = 7L });
        await Assert.That(set.Succeeded).IsTrue().Because(set.Message ?? "");
        var zero = simulator.Create("billing", "Entitlement",
            Props(("Id", "ent_zero"), ("Title", "zero")));
        var dot = simulator.Create("mcp", "Quota", Props(("Id", "q4"), ("LinkId", "ent_3")));
        var path = simulator.Create("mcp", "Quota", Props(("Id", "q5"), ("LinkId", "ent_3")));
        var zeroQuota = simulator.Create("mcp", "Quota", Props(("Id", "q6"), ("LinkId", "ent_zero")));
        var missing = simulator.Create("mcp", "Quota", Props(("Id", "q7"), ("LinkId", "nope")));
        await Assert.That(entitlement.Succeeded && zero.Succeeded && dot.Succeeded
            && path.Succeeded && zeroQuota.Succeeded && missing.Succeeded).IsTrue();

        var dotRead = simulator.Invoke("mcp", dot.InstanceId!, "ReadDot");
        await Assert.That(dotRead.Succeeded).IsTrue().Because(dotRead.Message ?? "");
        await Assert.That(Value(simulator, "mcp", dot.InstanceId!, "TitleCopy")).IsEqualTo("hello");
        await Assert.That(Value(simulator, "mcp", dot.InstanceId!, "LimitCopy")).IsEqualTo(7L);
        await Assert.That((bool)Value(simulator, "mcp", dot.InstanceId!, "Flag")!).IsTrue();

        var pathRead = simulator.Invoke("mcp", path.InstanceId!, "ReadPath");
        await Assert.That(pathRead.Succeeded).IsTrue().Because(pathRead.Message ?? "");
        await Assert.That(Value(simulator, "mcp", path.InstanceId!, "TitleCopy")).IsEqualTo("hello");
        await Assert.That(Value(simulator, "mcp", path.InstanceId!, "LimitCopy")).IsEqualTo(7L);
        await Assert.That((bool)Value(simulator, "mcp", path.InstanceId!, "Flag")!).IsTrue();

        var falsePolicy = simulator.Invoke("mcp", zeroQuota.InstanceId!, "ReadDot");
        await Assert.That(falsePolicy.Succeeded).IsTrue().Because(falsePolicy.Message ?? "");
        await Assert.That(Value(simulator, "mcp", zeroQuota.InstanceId!, "TitleCopy")).IsEqualTo("zero");
        await Assert.That(Value(simulator, "mcp", zeroQuota.InstanceId!, "LimitCopy")).IsEqualTo(0L);
        await Assert.That((bool)Value(simulator, "mcp", zeroQuota.InstanceId!, "Flag")!).IsFalse();

        var missingField = simulator.Invoke("mcp", missing.InstanceId!, "ReadDot");
        await Assert.That(missingField.Succeeded).IsFalse();
        await Assert.That(missingField.Failure!.Kind).IsEqualTo(FailureKind.MissingTarget);
        await Assert.That(missingField.Failure.Message).Contains("Entitlement");

        var missingPolicy = simulator.Invoke("mcp", missing.InstanceId!, "ReadPolicyOnly");
        await Assert.That(missingPolicy.Succeeded).IsFalse();
        await Assert.That(missingPolicy.Failure!.Kind).IsEqualTo(FailureKind.MissingTarget);
    }

    [Test]
    public async Task RefParameterTarget_InvokeAndReadWork_AndFailureRollsBack() {
        var simulator = Simulator();
        var entitlement = simulator.Create("billing", "Entitlement",
            Props(("Id", "ent_4"), ("Title", "ref")));
        var quota = simulator.Create("mcp", "Quota", Props(("Id", "q8")));
        await Assert.That(entitlement.Succeeded && quota.Succeeded).IsTrue();

        var refArg = new Dictionary<string, object?> { ["Id"] = "ent_4" };
        var guarded = simulator.Invoke("mcp", quota.InstanceId!, "GuardedRun",
            new Dictionary<string, object?> { ["run"] = new Dictionary<string, object?> { ["Id"] = "ent_4" } });
        await Assert.That(guarded.Succeeded).IsFalse();
        await Assert.That(guarded.Failure!.Kind).IsEqualTo(FailureKind.Policy);
        await Assert.That(Value(simulator, "mcp", quota.InstanceId!, "Count")).IsEqualTo(0L);
        await Assert.That(Value(simulator, "billing", entitlement.InstanceId!, "Limit")).IsEqualTo(0L);

        var run = simulator.Invoke("mcp", quota.InstanceId!, "Run",
            new Dictionary<string, object?> { ["run"] = refArg });
        await Assert.That(run.Succeeded).IsTrue().Because(run.Message ?? "");
        await Assert.That(Value(simulator, "mcp", quota.InstanceId!, "TitleCopy")).IsEqualTo("ref");
        await Assert.That(Value(simulator, "mcp", quota.InstanceId!, "LimitCopy")).IsEqualTo(0L);
        await Assert.That(Value(simulator, "billing", entitlement.InstanceId!, "Limit")).IsEqualTo(1L);

        var pathRun = simulator.Invoke("mcp", quota.InstanceId!, "PathRun",
            new Dictionary<string, object?> { ["run"] = refArg });
        await Assert.That(pathRun.Succeeded).IsTrue().Because(pathRun.Message ?? "");
        await Assert.That(Value(simulator, "mcp", quota.InstanceId!, "TitleCopy")).IsEqualTo("ref");

        var forwardRun = simulator.Invoke("mcp", quota.InstanceId!, "ForwardRun",
            new Dictionary<string, object?> { ["run"] = refArg });
        await Assert.That(forwardRun.Succeeded).IsTrue().Because(forwardRun.Message ?? "");
        await Assert.That(Value(simulator, "mcp", quota.InstanceId!, "TitleCopy")).IsEqualTo("ref");
        await Assert.That(Value(simulator, "billing", entitlement.InstanceId!, "Limit")).IsEqualTo(2L);
    }

    [Test]
    public async Task NonPublicAction_AndMissingRelationship_AreRejectedAtAnalysis() {
        const string hidden = """
            domain Mcp
            uses billing
            Quota: entity {
              Id: Text
              Link: Entitlement optional
              Go: action { invoke Link.Hidden }
            }
            """;
        var hiddenResult = Compile(("billing.poly", Billing), ("mcp.poly", hidden));
        var hiddenDoc = File(hiddenResult, "mcp.poly");
        await Assert.That(hiddenDoc.Succeeded).IsFalse();
        await Assert.That(hiddenDoc.Diagnostics.Any(diagnostic =>
            diagnostic.Code == DomainModelDiagnosticCodes.CrossDomainAccess && diagnostic.IsError
            && diagnostic.Message.Contains("Hidden") && diagnostic.Message.Contains("not a public action"))).IsTrue();

        const string noRelationship = """
            domain Mcp
            uses billing
            Quota: entity {
              Id: Text
              Go: action { invoke run.Touch }
            }
            """;
        var noRelationshipResult = Compile(("billing.poly", Billing), ("mcp.poly", noRelationship));
        var noRelationshipDoc = File(noRelationshipResult, "mcp.poly");
        await Assert.That(noRelationshipDoc.Succeeded).IsFalse();
        await Assert.That(noRelationshipDoc.Diagnostics.Any(diagnostic =>
            diagnostic.IsError && diagnostic.Message.Contains("relationship")
            && diagnostic.Message.Contains("<Entity>Ref"))).IsTrue()
            .Because(Diagnostics(noRelationshipResult));
    }

    [Test]
    public async Task Module_DeclaresAccessInterface_AndThreadsNonOptionalPortParameter() {
        var compiled = Compile(("billing.poly", Billing), ("mcp.poly", Mcp));
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));
        var mcp = File(compiled, "mcp.poly");
        var module = RuntimeAnalysisCache.GetOrLower(mcp.Domain!, mcp.Session!, mcp.Analysis!.RequireClean());

        var access = module.SingleOrDefault(type => type.Name == "IBillingEntitlementAccess");
        await Assert.That(access).IsNotNull();
        await Assert.That(access!.Form).IsEqualTo(Poly.AbstractSyntax.Nodes.TypeDeclarationForm.Interface);
        var methods = access.Methods ?? [];
        var view = methods.Single(method => method.Name == "View");
        await Assert.That(view.Parameters!.Select(parameter => parameter.Name).ToList())
            .IsEquivalentTo(new[] { "Id", "request" });
        await Assert.That(view.ReturnType).IsTypeOf<NamedTypeReference>();
        await Assert.That(((NamedTypeReference)view.ReturnType).TypeArguments).IsNull();
        var readTitle = methods.Single(method => method.Name == "ReadTitle");
        await Assert.That(readTitle.Parameters!.Select(parameter => parameter.Name).ToList())
            .IsEquivalentTo(new[] { "Id" });
        var readReturn = (NamedTypeReference)readTitle.ReturnType;
        await Assert.That(readReturn.TypeArguments).IsNotNull();
        await Assert.That(readReturn.TypeArguments!.Count).IsEqualTo(1);
        var checkPositive = methods.Single(method => method.Name == "CheckPositive");
        await Assert.That(checkPositive.Parameters!.Select(parameter => parameter.Name).ToList())
            .IsEquivalentTo(new[] { "Id" });
        await Assert.That(methods.Any(method => method.Name.EndsWith("Async", StringComparison.Ordinal))).IsFalse();

        await Assert.That(module.Any(type => type.Name == "IBillingOperations")).IsFalse();
        await Assert.That(module.SelectMany(type => type.Methods ?? [])
            .Any(method => method.Name.StartsWith("__BindOperation_", StringComparison.Ordinal))).IsFalse();

        var quota = module.Single(type => type.Name == "Quota");
        var readDot = quota.Methods!.Single(method => method.Name == "ReadDot");
        var port = readDot.Parameters!.Single(parameter => parameter.Name == "billingEntitlementAccess");
        await Assert.That(port.TypeReference).IsTypeOf<NamedTypeReference>();
        await Assert.That(((NamedTypeReference)port.TypeReference!).TypeName).IsEqualTo("IBillingEntitlementAccess");
    }
    [Test]
    public async Task KeyFieldReads_RelationshipAndRefParameter_ResolveFromKeyInHand() {
        const string mcp = """
            domain Mcp
            uses billing

            Quota: entity {
              Id: Text
              Link: Entitlement optional
              LinkIdCopy: Text default("")
              RefIdCopy: Text default("")
              ReadLinkId: action {
                assign LinkIdCopy to Link.Id
                assign LinkIdCopy to Link.Id
                assign LinkIdCopy to Link.Id
              }
              ReadRefId: action (run: EntitlementRef) {
                assign RefIdCopy to run.Id
              }
            }
            """;
        var compiled = Compile(("billing.poly", Billing), ("mcp.poly", mcp));
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));
        var simulator = new WorkspaceSimulator(compiled);
        // No producer row exists: the key value in hand still answers key-field reads.
        var quota = simulator.Create("mcp", "Quota", Props(("Id", "q_key"), ("LinkId", "ghost")));
        await Assert.That(quota.Succeeded).IsTrue().Because(quota.Message ?? "");
        var readLink = simulator.Invoke("mcp", quota.InstanceId!, "ReadLinkId");
        await Assert.That(readLink.Succeeded).IsTrue().Because(readLink.Message ?? "");
        await Assert.That(Value(simulator, "mcp", quota.InstanceId!, "LinkIdCopy")).IsEqualTo("ghost");
        var readRef = simulator.Invoke("mcp", quota.InstanceId!, "ReadRefId",
            new Dictionary<string, object?> { ["run"] = new Dictionary<string, object?> { ["Id"] = "ghost" } });
        await Assert.That(readRef.Succeeded).IsTrue().Because(readRef.Message ?? "");
        await Assert.That(Value(simulator, "mcp", quota.InstanceId!, "RefIdCopy")).IsEqualTo("ghost");
    }

    [Test]
    public async Task OptionalRelationship_NullKeyFieldRead_FailsMissingTargetWithoutTarget() {
        const string mcp = """
            domain Mcp
            uses billing

            Quota: entity {
              Id: Text
              Link: Entitlement optional
              Copy: Text default("")
              ReadId: action { assign Copy to Link.Id }
            }
            """;
        var compiled = Compile(("billing.poly", Billing), ("mcp.poly", mcp));
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));
        var simulator = new WorkspaceSimulator(compiled);
        var quota = simulator.Create("mcp", "Quota", Props(("Id", "q_null")));
        await Assert.That(quota.Succeeded).IsTrue().Because(quota.Message ?? "");
        var read = simulator.Invoke("mcp", quota.InstanceId!, "ReadId");
        await Assert.That(read.Succeeded).IsFalse();
        await Assert.That(read.Failure!.Kind).IsEqualTo(FailureKind.MissingTarget);
        await Assert.That(read.Failure.ElementPath).Contains("Entitlement");
    }

}
