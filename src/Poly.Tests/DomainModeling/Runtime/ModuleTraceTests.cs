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
}