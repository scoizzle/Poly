using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.Interpretation.CSharp;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// F28: <c>create in jobs</c> lands the child in its first stage. When a
/// subscription watches that first stage, the generated <c>CreateJobs</c> body
/// must notify once so the subscriber runs on creation.
/// </summary>
public class CreateInWatchedStageTests {
    private const string Positive = """
        domain Work
        User: entity {
          OpenCount: Number default(0)
          jobs: many Job
          when jobs Open { assign OpenCount to OpenCount + 1 }
          Start: action { create in jobs { Title: "a" } }
        }
        Job: entity {
          Title: Text
          user: User via jobs
          Open: stage { }
        }
        """;

    private const string Negative = """
        domain Work
        User: entity {
          OpenCount: Number default(0)
          jobs: many Job
          when jobs Open { assign OpenCount to OpenCount + 1 }
          Start: action { create in jobs { Title: "a" } }
        }
        Job: entity {
          Title: Text
          user: User via jobs
          New: stage { }
          Open: stage { }
        }
        """;

    [Test]
    public async Task Create_IntoWatchedFirstStage_NotifiesOnce() {
        var (domain, analysis) = Evolve(Positive);
        var exec = ModuleExec.For(domain);
        var user = CreateUser(exec, domain);
        await Assert.That(exec.Invoke(user, "Start").Succeeded).IsTrue();
        await Assert.That(user.Bag["OpenCount"]).IsEqualTo(1L);

        var cs = new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean()));
        var createJobs = ExportedCSharp.ExtractMethod(cs, "DomainResult<Job> CreateJobs(");
        await Assert.That(CountOccurrences(createJobs, "job.NotifyOpenSubscribers()")).IsEqualTo(1);
    }

    [Test]
    public async Task Create_IntoUnwatchedFirstStage_StaysZero() {
        var (domain, analysis) = Evolve(Negative);
        var exec = ModuleExec.For(domain);
        var user = CreateUser(exec, domain);
        await Assert.That(exec.Invoke(user, "Start").Succeeded).IsTrue();
        await Assert.That(user.Bag["OpenCount"]).IsEqualTo(0L);

        var cs = new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean()));
        var createJobs = ExportedCSharp.ExtractMethod(cs, "DomainResult<Job> CreateJobs(");
        await Assert.That(CountOccurrences(createJobs, "job.NotifyOpenSubscribers()")).IsEqualTo(0);
    }

    [Test]
    public async Task Create_InWatchedStage_NotifyHasNoPreviousStageParameter() {
        // A when-each notifier has no previous-stage parameter; create-in passes no
        // argument (D12). The when-all path keeps the nullable parameter.
        var (domain, analysis) = Evolve(Positive);
        var cs = new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean()));
        await Assert.That(cs).Contains("NotifyOpenSubscribers()");
        await Assert.That(cs).DoesNotContain("NotifyOpenSubscribers(JobStage?");
    }

    private static ModuleInstance CreateUser(ModuleInstanceExecutor exec, Domain domain) {
        var userEntity = domain.Types.OfType<Entity>().First(e => e.Name == "User");
        return exec.Create((userEntity).Name, new Dictionary<string, object?>()).Instance!;
    }

    private static int CountOccurrences(string text, string value) =>
        text.Split(value, StringSplitOptions.None).Length - 1;

    private static (Domain Domain, AnalysisResult Analysis) Evolve(string poly) {
        var changes = new PolyDslParser(poly).Parse();
        var result = new DomainEvolution(DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(changes);
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                result.Analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
                    .Select(d => d.Message)));
        var analysis = DomainModelAnalyzer.Analyze(result.Root!);
        if (analysis.HasErrors)
            throw new InvalidOperationException(string.Join("; ",
                analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
                    .Select(d => d.Message)));
        return (result.Root!, analysis);
    }
}