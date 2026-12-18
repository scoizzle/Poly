using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;

namespace Poly.Tests.DomainModeling.Analysis;

public class DateDifferenceDurationTests {
    private static EvolutionResult Parse(string dsl) {
        var parser = new PolyDslParser(dsl);
        var changes = parser.Parse();
        var empty = DomainTestFactory.Create("_", [], []);
        return new DomainEvolution(TestCatalogs.Core, empty).ApplyAndAnalyze(changes);
    }

    /// <summary>Duration literals (<c>1 Days</c>) need the temporal pack at parse time.</summary>
    private static EvolutionResult ParseTemporal(string dsl) {
        var session = DomainSession.ForExtensions([LibraryCatalog.TemporalId], TestCatalogs.Core);
        var changes = new PolyDslParser(dsl, session).Parse();
        return new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(changes, session: session);
    }

    private static string PrintTemporal(string dsl) {
        var result = ParseTemporal(dsl);
        var analysis = result.Analysis;
        var types = DomainProgramProjection.ToSyntax(result.Root!, analysis.RequireClean());
        return new CSharpGenerator().Generate(types);
    }

    private static List<string> Errors(EvolutionResult result) =>
        result.Analysis.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.Message)
            .ToList();

    private static bool HasError(EvolutionResult result, string messageContains) =>
        Errors(result).Any(m => m.Contains(messageContains, StringComparison.Ordinal));

    [Test]
    public async Task DateTime_Minus_DateTime_Assigns() {
        var result = Parse("""
            domain Span
            uses temporal
            Job: entity {
              Started: DateTime
              Finished: DateTime
              Elapsed: Duration optional
              Close: action { assign Elapsed to Finished - Started }
            }
            """);
        await Assert.That(Errors(result)).IsEmpty();
    }

    [Test]
    public async Task Date_Minus_Date_Assigns() {
        var result = Parse("""
            domain Span
            uses temporal
            Job: entity {
              Started: Date
              Finished: Date
              Elapsed: Duration optional
              Close: action { assign Elapsed to Finished - Started }
            }
            """);
        await Assert.That(Errors(result)).IsEmpty();
    }

    [Test]
    public async Task MixedFamily_StillErrors() {
        var result = Parse("""
            domain Span
            uses temporal
            Job: entity {
              Started: Date
              Finished: DateTime
              Elapsed: Duration optional
              Close: action { assign Elapsed to Finished - Started }
            }
            """);
        await Assert.That(HasError(result, "arithmetic operand is not numeric")).IsTrue();
    }

    [Test]
    public async Task PlusDuration_StillFolds() {
        var result = ParseTemporal("""
            domain Span
            uses temporal
            Job: entity {
              Finished: DateTime
              Extend: action { assign Finished to Finished + 1 Days }
            }
            """);
        await Assert.That(Errors(result)).IsEmpty();
    }

    [Test]
    public async Task Number_Minus_Number_Stays() {
        var result = Parse("""
            domain Budget
            Job: entity {
              Count: Number
              Limit: Number
              Net: action { assign Count to Count - Limit }
            }
            """);
        await Assert.That(Errors(result)).IsEmpty();
    }

    [Test]
    public async Task Close_Elapsed_IsTheDifference() {
        var result = ParseTemporal("""
            domain Span
            uses temporal
            Job: entity {
              Started: DateTime
              Finished: DateTime
              Elapsed: Duration optional
              Close: action { assign Elapsed to Finished - Started }
            }
            """);
        var domain = result.Root!;
        var exec = ModuleExec.For(domain);
        var started = new DateTime(2026, 10, 15, 12, 0, 0, DateTimeKind.Utc);
        var job = exec.Create((domain.Types.OfType<Entity>().Single(e => e.Name == "Job")).Name, new Dictionary<string, object?> {
            ["Started"] = started,
            ["Finished"] = started.AddHours(1)
        }).Instance!;

        var close = exec.Invoke(job, "Close");

        await Assert.That(close.Succeeded).IsTrue();
        await Assert.That(job.Bag["Elapsed"]).IsEqualTo(TimeSpan.FromHours(1));
    }

    [Test]
    public async Task Close_PrintsSubtract() {
        var csharp = PrintTemporal("""
            domain Span
            uses temporal
            Job: entity {
              Started: DateTime
              Finished: DateTime
              Elapsed: Duration optional
              Close: action { assign Elapsed to Finished - Started }
            }
            """);

        await Assert.That(csharp).Contains(".Subtract(");
    }

    [Test]
    public async Task PlusDay_StillAddDays() {
        var csharp = PrintTemporal("""
            domain Span
            uses temporal
            Job: entity {
              Finished: DateTime
              Extend: action { assign Finished to Finished + 1 Days }
            }
            """);

        await Assert.That(csharp).Contains(".AddDays(");
    }

    [Test]
    public async Task DurationProperty_DefaultBareDuration_AnalyzesClean() {
        var result = ParseTemporal("""
            domain Sla
            uses temporal
            Job: entity {
              Budget: Duration default(30 Minutes)
            }
            """);
        await Assert.That(Errors(result)).IsEmpty();
    }

    [Test]
    public async Task NonDurationProperty_DefaultBareDuration_StillErrors() {
        var result = ParseTemporal("""
            domain Sla
            uses temporal
            Job: entity {
              Budget: Number default(30 Minutes)
            }
            """);
        await Assert.That(HasError(result, "bare duration with no temporal left operand")).IsTrue();
    }

    [Test]
    public async Task DurationProperty_DefaultMonths_FailsAtAnalysis() {
        var result = ParseTemporal("""
            domain Sla
            uses temporal
            Job: entity {
              Budget: Duration default(3 Months)
            }
            """);
        await Assert.That(HasError(result, "no fixed length")).IsTrue();
    }

    [Test]
    public async Task DurationProperty_DefaultYears_FailsAtAnalysis() {
        var result = ParseTemporal("""
            domain Sla
            uses temporal
            Job: entity {
              Budget: Duration default(1 Years)
            }
            """);
        await Assert.That(HasError(result, "no fixed length")).IsTrue();
    }
}