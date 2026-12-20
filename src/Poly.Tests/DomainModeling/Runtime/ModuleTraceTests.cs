using System.Diagnostics;

using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Runtime;
using Poly.Interpretation.Vm;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Runtime;

public class ModuleTraceTests {
    private const string Lab = """
        domain Lab
        Widget: entity {
          Code: Text
          Hits: Number default(0)
          Relabel: action (code: Text) {
            assign Code to code
            assign Hits to Hits + 1
          }
        }
        """;

    [Test]
    public async Task Trace_DomainSimulation_NestsVmUnderInvokeAndCreateWithElementPaths() {
        var (_, _, executor) = EvolvedDomain.Executable(Lab);
        using var capture = VmTraceCapture.Start();

        var created = executor.Create("Widget", new Dictionary<string, object?> { ["Code"] = "A" });
        await Assert.That(created.Succeeded).IsTrue();
        var invoked = executor.Invoke(created.Instance!, "Relabel",
            new Dictionary<string, object?> { ["code"] = "B" });
        await Assert.That(invoked.Succeeded).IsTrue();

        var roots = capture.Activities;
        await Assert.That(roots).Count().IsEqualTo(2);

        var createRoot = roots.Single(root => Equals(root.Tag("kind"), "create"));
        await Assert.That(createRoot.Name).IsEqualTo("module.create");
        await Assert.That(createRoot.Source).IsEqualTo(VmTracer.SourceName);
        await Assert.That(createRoot.Tag("entity")).IsEqualTo("Widget");
        await Assert.That(createRoot.Tag("method")).IsEqualTo("Create");
        await Assert.That(createRoot.Tag("element.path")).IsEqualTo("Widget.Create");
        var createVm = createRoot.Children.Single(child => child.Name == "vm.run");
        await Assert.That(createVm.Tag("element.path")).IsEqualTo("Widget.Create");

        var invokeRoot = roots.Single(root => Equals(root.Tag("kind"), "invoke"));
        await Assert.That(invokeRoot.Name).IsEqualTo("module.invoke");
        await Assert.That(invokeRoot.Status).IsEqualTo(ActivityStatusCode.Unset);
        await Assert.That(invokeRoot.Tag("entity")).IsEqualTo("Widget");
        await Assert.That(invokeRoot.Tag("method")).IsEqualTo("Relabel");
        await Assert.That(invokeRoot.Tag("element.path")).IsEqualTo("Widget.Relabel");

        var invokeVm = invokeRoot.Children.Single(child => child.Name == "vm.run");
        await Assert.That(invokeVm.Source).IsEqualTo(VmTracer.Source.Name);
        await Assert.That(invokeVm.Tag("element.path")).IsEqualTo("Widget.Relabel");
        var statements = invokeVm.Events.Where(evt => evt.Name == "statement").ToList();
        await Assert.That(statements).IsNotEmpty();
        await Assert.That(statements.All(evt => Equals(evt.Tag("element.path"), "Widget.Relabel"))).IsTrue()
            .Because(capture.Dump());
        await Assert.That(invokeVm.Children.Any(child =>
            child.Name == "vm.call" && Equals(child.Tag("element.path"), "Widget.Relabel"))).IsTrue();
    }

    [Test]
    public async Task Trace_RuntimeDepthGuard_WithListener_StillReportsDepthExceeded() {
        var tick = new Poly.DomainModeling.Ontology.Action("Tick", InvocationResult.Void, [], [], []);
        var entity = new Entity("Loop", Properties: [], Actions: [tick], Policies: [], Stages: []);
        var domain = ValidDomain.Create("Loops", [entity]);
        _ = ModuleExec.For(domain);

        var recursive = new EffectLoweringPass(entity, LoweringFixtures.Context(new ThisReference(), entity))
            .TryLowerVmNode(new InvokeActionEffect("Tick", []));
        var module = RuntimeAnalysisCache.GetOrLower(domain);
        RuntimeAnalysisCache.ReplaceModule(domain, [.. module.Select(type => type.Name != "Loop" ? type : type with {
            Methods = [.. type.Methods!.Select(m => m.Name == "Tick" ? m with { Body = recursive } : m)],
        })]);

        var executor = new ModuleInstanceExecutor(domain);
        var instance = executor.Create("Loop", new Dictionary<string, object?>()).Instance!;
        using var capture = VmTraceCapture.Start();
        var result = executor.Invoke(instance, "Tick");

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.DepthStop).IsEqualTo(ModuleDepthStop.ValueStackSpent);
        await Assert.That(capture.All.Any(activity =>
            activity.Name == "vm.call" && activity.Status == ActivityStatusCode.Error)).IsTrue();
    }

    [Test]
    public async Task Trace_PolicyFailure_StillFails() {
        const string policy = """
            domain Lab
            Item: entity {
              V: Number default(0)
              Ready: policy { V is 1 }
              S1: stage {
                Go: action require Ready { transition to S2 }
              }
              S2: stage { Back: action { transition to S1 } }
            }
            """;
        var (_, _, executor) = EvolvedDomain.Executable(policy);
        var item = executor.Create("Item", new Dictionary<string, object?>()).Instance!;
        using var capture = VmTraceCapture.Start();
        var outcome = executor.Invoke(item, "Go", null);
        await Assert.That(outcome.Succeeded).IsFalse().Because(capture.Dump());
        await Assert.That(outcome.Failure!.Kind).IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Policy);
    }

    /// <summary>The 1-based line and column of <paramref name="statement"/> in <paramref name="source"/>.</summary>
    private static string PositionOf(string source, string statement) {
        var lines = source.Split('\n');
        for (var i = 0; i < lines.Length; i++) {
            var column = lines[i].IndexOf(statement, StringComparison.Ordinal);
            if (column >= 0)
                return $"{i + 1}:{column + 1}";
        }
        throw new InvalidOperationException($"'{statement}' is not in the source.");
    }

    [Test]
    public async Task Trace_DomainAction_OperationStatementsCarryTheirDslPosition() {
        var (_, _, executor) = EvolvedDomain.Executable(Lab);
        var created = executor.Create("Widget", new Dictionary<string, object?> { ["Code"] = "A" });
        using var capture = VmTraceCapture.Start();
        var invoked = executor.Invoke(created.Instance!, "Relabel",
            new Dictionary<string, object?> { ["code"] = "B" });

        await Assert.That(invoked.Succeeded).IsTrue();
        var statements = capture.All
            .SelectMany(activity => activity.Events)
            .Where(evt => evt.Name == "statement")
            .ToList();
        var assignCode = statements
            .Where(evt => Equals(evt.Tag("source.position"), PositionOf(Lab, "assign Code to code")))
            .ToList();
        var assignHits = statements
            .Where(evt => Equals(evt.Tag("source.position"), PositionOf(Lab, "assign Hits to Hits + 1")))
            .ToList();
        await Assert.That(assignCode).IsNotEmpty().Because(capture.Dump());
        await Assert.That(assignHits.Select(evt => evt.Tag("node.kind"))).Contains("Assignment").Because(capture.Dump());
        await Assert.That(assignCode.Concat(assignHits).All(evt => Equals(evt.Tag("element.path"), "Widget.Relabel")))
            .IsTrue();
    }

    [Test]
    public async Task Trace_DomainAction_ParameterIsDecodedAsALocal() {
        var (domain, _, _) = EvolvedDomain.Executable(Lab);
        var executor = new ModuleInstanceExecutor(domain, new VmTraceOptions { IncludeValues = true });
        var created = executor.Create("Widget", new Dictionary<string, object?> { ["Code"] = "A" });
        using var capture = VmTraceCapture.Start();
        var invoked = executor.Invoke(created.Instance!, "Relabel",
            new Dictionary<string, object?> { ["code"] = "B" });

        await Assert.That(invoked.Succeeded).IsTrue();
        var invokeVm = capture.Activities.Single().Children.Single(child => child.Name == "vm.run");
        var body = invokeVm.Children.Single(child => Equals(child.Tag("method"), "__BodyOfRelabel"));
        var code = body.Tag("arg.code");
        await Assert.That(code).IsNotNull().Because(capture.Dump());
        var rootStatements = invokeVm.Events.Where(evt => evt.Name == "statement").ToList();
        await Assert.That(rootStatements).IsNotEmpty();
        await Assert.That(rootStatements.All(evt => Equals(evt.Tag("local.code"), code))).IsTrue()
            .Because(capture.Dump());
        var bodyStatements = body.Events.Where(evt => evt.Name == "statement").ToList();
        await Assert.That(bodyStatements).IsNotEmpty();
        await Assert.That(bodyStatements.All(evt => Equals(evt.Tag("local.code"), code))).IsTrue()
            .Because(capture.Dump());
    }

    private static IReadOnlyList<TracedEvent> StatementEvents(VmTraceCapture capture) =>
        [.. capture.All.SelectMany(activity => activity.Events).Where(evt => evt.Name == "statement")];

    [Test]
    public async Task Trace_DomainForBody_StatementsCarryTheirDslPosition() {
        const string source = """
            domain Lab
            Line: entity { Qty: Number default(0) }
            Order: entity {
              Hits: Number default(0)
              lines: many Line
              Bump: action {
                for l in lines {
                  assign Hits to Hits + 1
                }
              }
            }
            """;
        var (_, _, executor) = EvolvedDomain.Executable(source);
        var line = executor.Create("Line", new Dictionary<string, object?>()).Instance!;
        var order = executor.Create("Order", new Dictionary<string, object?>()).Instance!;
        executor.Link("lines", order, line);
        using var capture = VmTraceCapture.Start();
        var invoked = executor.Invoke(order, "Bump");

        await Assert.That(invoked.Succeeded).IsTrue();
        await Assert.That(Convert.ToInt64(order.Bag["Hits"])).IsEqualTo(1L);
        var statements = StatementEvents(capture);
        await Assert.That(statements.Any(evt => Equals(evt.Tag("node.kind"), "ForEachLoop")
            && Equals(evt.Tag("source.position"), PositionOf(source, "for l in lines")))).IsTrue().Because(capture.Dump());
        await Assert.That(statements.Any(evt => Equals(evt.Tag("node.kind"), "Assignment")
            && Equals(evt.Tag("source.position"), PositionOf(source, "assign Hits to Hits + 1")))).IsTrue().Because(capture.Dump());
    }

    [Test]
    public async Task Trace_DomainElseIfRung_CarriesItsOwnIfPosition() {
        const string source = """
            domain Lab
            Item: entity {
              Flag: Boolean default(false)
              Note: Text default("none")
              Go: action {
                if (Flag) { assign Note to "a" } else if (not Flag) { assign Note to "b" }
              }
            }
            """;
        var (_, _, executor) = EvolvedDomain.Executable(source);
        var item = executor.Create("Item", new Dictionary<string, object?>()).Instance!;
        using var capture = VmTraceCapture.Start();
        var invoked = executor.Invoke(item, "Go");

        await Assert.That(invoked.Succeeded).IsTrue();
        await Assert.That(item.Bag["Note"]).IsEqualTo("b");
        var ifPositions = StatementEvents(capture)
            .Where(evt => Equals(evt.Tag("node.kind"), "IfStatement"))
            .Select(evt => evt.Tag("source.position"))
            .ToList();
        var outerIf = PositionOf(source, "if (Flag)");
        var innerIf = PositionOf(source, "if (not Flag)");
        await Assert.That(ifPositions).Contains(outerIf).Because(capture.Dump());
        await Assert.That(ifPositions).Contains(innerIf).Because(capture.Dump());
    }

    private const string RedactionLab = """
        domain Redact
        Record: entity {
          Code: Text
          N: Number default(0)
          Store: action (code: Text, n: Number) {
            assign Code to code
            assign N to n
          }
        }
        """;

    [Test]
    public async Task Trace_Default_DomainSimulationRedactsValuesAndFailureMessagesButKeepsStructure() {
        const string secret = "CUSTOMER-SECRET";
        const string valueSentinel = "987654321";
        var (_, _, executor) = EvolvedDomain.Executable(RedactionLab);
        var created = executor.Create("Record", new Dictionary<string, object?> { ["Code"] = "A" });
        using var capture = VmTraceCapture.Start();
        var invoked = executor.Invoke(created.Instance!, "Store",
            new Dictionary<string, object?> { ["code"] = "B", ["n"] = long.Parse(valueSentinel) });
        var unknownArg = executor.Invoke(created.Instance!, "Store",
            new Dictionary<string, object?> { ["code"] = secret, ["n"] = long.Parse(valueSentinel), [secret] = 1L });

        await Assert.That(invoked.Succeeded).IsTrue();
        await Assert.That(unknownArg.Succeeded).IsFalse();
        await Assert.That(unknownArg.Failure!.Kind).IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Argument);
        await Assert.That(capture.Dump()).DoesNotContain(secret);
        await Assert.That(capture.Dump()).DoesNotContain(valueSentinel);

        var all = capture.All;
        var failures = all.SelectMany(activity => activity.Events)
            .Where(evt => evt.Name == "failure").ToList();
        await Assert.That(failures).IsNotEmpty().Because(capture.Dump());
        await Assert.That(failures.All(evt => evt.Tag("failure.kind") is not null
            && evt.Tag("failure.path") is not null
            && evt.Tag("failure.guard") is not null
            && evt.Tag("failure.message") is null)).IsTrue().Because(capture.Dump());
        await Assert.That(all.All(activity => string.IsNullOrEmpty(activity.StatusDescription))).IsTrue()
            .Because(capture.Dump());
        var statements = StatementEvents(capture);
        await Assert.That(statements.Any(evt => evt.Tag("node.kind") is not null
            && Equals(evt.Tag("element.path"), "Record.Store")
            && evt.Tags.All(tag => !tag.Key.StartsWith("local.", StringComparison.Ordinal)))).IsTrue()
            .Because(capture.Dump());
        await Assert.That(all.SelectMany(activity => activity.Tags)
                .Any(tag => tag.Key.StartsWith("arg.", StringComparison.Ordinal))).IsFalse()
            .Because(capture.Dump());
    }

    private const string PortLab = """
        domain PortLab
        Ticket: entity {
          Code: Text unique
          N: Number default(0)
        }
        """;

    [Test]
    public async Task Trace_IncludeValues_HostOptIn_ThreadsIntoStoragePortExecutions() {
        const string secret = "CUSTOMER-SECRET";
        var (domain, _, _) = EvolvedDomain.Executable(PortLab);
        var executor = new ModuleInstanceExecutor(domain, new VmTraceOptions { IncludeValues = true });
        using var capture = VmTraceCapture.Start();

        var created = executor.Create("Ticket", new Dictionary<string, object?> { ["Code"] = secret });

        await Assert.That(created.Succeeded).IsTrue().Because(created.Error ?? "");
        var portStatements = capture.All
            .Where(activity => activity.Name == "vm.run")
            .SelectMany(activity => activity.Events.Where(evt => evt.Name == "statement"))
            .Where(evt => evt.Tag("local.port") is not null)
            .ToList();
        await Assert.That(portStatements).IsNotEmpty().Because(capture.Dump());
        await Assert.That(portStatements.Any(evt =>
            evt.Tag("local.entity") is not null
            && evt.Tag("local.property") is not null
            && evt.Tag("local.value") is not null)).IsTrue().Because(capture.Dump());
        await Assert.That(portStatements.Any(evt => Equals(evt.Tag("element.path"), "Ticket.Create"))).IsTrue()
            .Because(capture.Dump());
    }

    [Test]
    public async Task Trace_Default_StoragePortExecutionsStayRedacted() {
        const string secret = "CUSTOMER-SECRET";
        var (_, _, executor) = EvolvedDomain.Executable(PortLab);
        using var capture = VmTraceCapture.Start();

        var created = executor.Create("Ticket", new Dictionary<string, object?> { ["Code"] = secret });

        await Assert.That(created.Succeeded).IsTrue().Because(created.Error ?? "");
        await Assert.That(capture.Dump()).DoesNotContain(secret);
        await Assert.That(capture.All.SelectMany(activity => activity.Tags)
                .Any(tag => tag.Key.StartsWith("local.", StringComparison.Ordinal)
                    || tag.Key.StartsWith("arg.", StringComparison.Ordinal))).IsFalse()
            .Because(capture.Dump());
        await Assert.That(StatementEvents(capture).Any(evt =>
            Equals(evt.Tag("element.path"), "Ticket.Create")
            && evt.Tag("node.kind") is not null)).IsTrue().Because(capture.Dump());
        await Assert.That(StatementEvents(capture).Any(evt => evt.Tag("local.port") is not null)).IsFalse()
            .Because(capture.Dump());
    }

    [Test]
    public async Task Trace_IncludeValues_DomainSimulationShowsValuesAndFailureMessage() {
        const string secret = "CUSTOMER-SECRET";
        const string valueSentinel = "987654321";
        var (domain, _, _) = EvolvedDomain.Executable(RedactionLab);
        var executor = new ModuleInstanceExecutor(domain, new VmTraceOptions { IncludeValues = true });
        var created = executor.Create("Record", new Dictionary<string, object?> { ["Code"] = "A" });
        using var capture = VmTraceCapture.Start();
        var invoked = executor.Invoke(created.Instance!, "Store",
            new Dictionary<string, object?> { ["code"] = "B", ["n"] = long.Parse(valueSentinel) });
        var unknownArg = executor.Invoke(created.Instance!, "Store",
            new Dictionary<string, object?> { ["code"] = secret, ["n"] = long.Parse(valueSentinel), [secret] = 1L });

        await Assert.That(invoked.Succeeded).IsTrue();
        await Assert.That(unknownArg.Succeeded).IsFalse();
        var failureEvent = capture.All.SelectMany(activity => activity.Events)
            .Single(evt => evt.Name == "failure");
        await Assert.That(failureEvent.Tag("failure.message")?.ToString()).Contains(secret);
        await Assert.That(capture.All.Any(activity =>
            Equals(activity.Tag("method"), "__BodyOfStore")
            && Equals(activity.Tag("arg.n"), valueSentinel))).IsTrue().Because(capture.Dump());
        await Assert.That(StatementEvents(capture).Any(evt => Equals(evt.Tag("local.n"), valueSentinel))).IsTrue()
            .Because(capture.Dump());
    }
}
