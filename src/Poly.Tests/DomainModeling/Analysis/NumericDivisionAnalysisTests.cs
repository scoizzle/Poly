using Poly.Compilation;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;

using Divide = Poly.DomainModeling.Ontology.Divide;
using Modulo = Poly.DomainModeling.Ontology.Modulo;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// #502: numeric division and modulo by zero. A literal zero divisor is a positioned error; a
/// possible-zero divisor is a warning unless a declared range or a guard proves it nonzero.
/// </summary>
public class NumericDivisionAnalysisTests {
    private static EvolutionResult Analyze(string dsl) =>
        new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(new PolyDslParser(dsl).Parse());

    private static List<Diagnostic> Findings(EvolutionResult result, DiagnosticSeverity severity) =>
        result.Analysis.Diagnostics
            .Where(d => d.Code == DomainModelDiagnosticCodes.DivisionByZero && d.Severity == severity)
            .ToList();

    [Test]
    public async Task LiteralZeroDivisor_IsAnError_OnTheExpression() {
        var result = Analyze("""
            domain D
            Acct: entity {
              Q: Number
              R: Number
              Dec: Decimal
              Part: Decimal
              Div: action { assign R to Q / 0 }
              Mod: action { assign R to Q % 0 }
              DecDiv: action { assign Part to Dec / 0.0 }
              DecMod: action { assign Part to Dec % 0.0 }
            }
            """);
        var errors = Findings(result, DiagnosticSeverity.Error);
        await Assert.That(errors.Count).IsEqualTo(4);
        var kinds = errors.Select(e => e.Node.GetType().Name).Order(StringComparer.Ordinal).ToList();
        await Assert.That(kinds).IsEquivalentTo(["Divide", "Divide", "Modulo", "Modulo"]);
        const string canonical = """
            domain D
            Acct: entity {
              Q: Number
              R: Number
              Dec: Decimal
              Part: Decimal
              Div: action { assign R to Q / 0 }
              Mod: action { assign R to Q % 0 }
              DecDiv: action { assign Part to Dec / 0.0 }
              DecMod: action { assign Part to Dec % 0.0 }
            }
            """;
        var compiled = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.AuthoringSeed))
            .Compile(canonical, "div.poly");
        var paths = compiled.Diagnostics
            .Where(d => d.Code == DomainModelDiagnosticCodes.DivisionByZero && d.IsError)
            .Select(d => d.Path)
            .Order(StringComparer.Ordinal)
            .ToList();
        await Assert.That(paths).IsEquivalentTo([
            "D/Acct/DecDiv", "D/Acct/DecMod", "D/Acct/Div", "D/Acct/Mod",
        ]);
    }

    [Test]
    public async Task LiteralZeroDivisor_IsPositionedOnTheOffendingStatement() {
        const string dsl = """
            domain D
            Acct: entity {
              Q: Number
              R: Number
              Div: action {
                assign R to Q / 0
              }
            }
            """;
        var result = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.AuthoringSeed))
            .Compile(dsl, "div.poly");
        var error = result.Diagnostics.Single(d => d.Code == DomainModelDiagnosticCodes.DivisionByZero);
        var lines = dsl.Split('\n');
        await Assert.That(error.IsError).IsTrue();
        await Assert.That(error.Placed).IsTrue();
        await Assert.That(error.Path).IsEqualTo("D/Acct/Div");
        await Assert.That(error.Line).IsEqualTo(Array.IndexOf(lines, "    assign R to Q / 0") + 1);
        await Assert.That(error.Column).IsEqualTo(5);
        await Assert.That(result.Succeeded).IsFalse();
    }

    [Test]
    public async Task PossibleZeroPropertyDivisor_IsAWarning_OnTheDivideNode() {
        var result = Analyze("""
            domain D
            Acct: entity {
              Q: Number
              R: Number
              Div: action { assign R to 100 / Q }
              Mod: action { assign R to 100 % Q }
            }
            """);
        var warnings = Findings(result, DiagnosticSeverity.Warning);
        var errors = result.Analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        await Assert.That(errors).IsEmpty();
        await Assert.That(warnings.Count).IsEqualTo(2);
        var paths = warnings.Select(d => DomainElementPath.Resolve(result.Root!, d.Node)).Order(StringComparer.Ordinal).ToList();
        await Assert.That(paths).IsEquivalentTo(["D/Acct/Div", "D/Acct/Mod"]);
        await Assert.That(warnings.Any(d => d.Node is Divide)).IsTrue();
        await Assert.That(warnings.Any(d => d.Node is Modulo)).IsTrue();
    }

    [Test]
    public async Task PossibleZeroDecimalDivisor_IsAWarning() {
        var result = Analyze("""
            domain D
            Acct: entity {
              Dec: Decimal
              Part: Decimal
              Div: action { assign Part to Dec / Part }
            }
            """);
        var warnings = Findings(result, DiagnosticSeverity.Warning);
        await Assert.That(warnings.Count).IsEqualTo(1);
        await Assert.That(warnings[0].Node).IsTypeOf<Divide>();
    }

    [Test]
    public async Task StageContexts_DoNotDuplicateTheWarning() {
        var result = Analyze("""
            domain D
            Acct: entity {
              Q: Number
              R: Number
              Open: stage {
                entry { assign R to 1 }
                Div: action { assign R to 100 / Q }
              }
              Closed: stage {
                entry { assign R to 2 }
              }
            }
            """);
        var warnings = Findings(result, DiagnosticSeverity.Warning);
        await Assert.That(warnings.Count).IsEqualTo(1);
        await Assert.That(DomainElementPath.Resolve(result.Root!, warnings[0].Node)).IsEqualTo("D/Acct/Open/Div");
    }

    [Test]
    [Arguments("Number range(1, 10)", "assign R to 100 / Q")]
    [Arguments("Number range(1, 10)", "assign R to 100 % Q")]
    [Arguments("Number range(0, 10)", "if (Q != 0) { assign R to 100 / Q }")]
    [Arguments("Number range(0, 10)", "if (Q > 0) { assign R to 100 / Q }")]
    [Arguments("Decimal range(0.5, 10)", "assign R to 100 / Q")]
    [Arguments("Decimal", "if (Q != 0) { assign R to 100 / Q }")]
    [Arguments("Decimal", "if (Q > 0) { assign R to 100 / Q }")]
    [Arguments("Number", "assign R to 100 / 2")]
    [Arguments("Number", "assign R to 100 % 7")]
    public async Task DeclaredRangeGuardOrConstant_SuppressesTheWarning(string qType, string body) {
        var result = Analyze($$"""
            domain D
            Acct: entity {
              Q: {{qType}}
              R: Number
              Run: action { {{body}} }
            }
            """);
        var all = result.Analysis.Diagnostics
            .Where(d => d.Code == DomainModelDiagnosticCodes.DivisionByZero).ToList();
        await Assert.That(all).IsEmpty();
    }

    [Test]
    [Arguments("assign R to 100 / Q")]
    [Arguments("assign R to 100 % Q")]
    public async Task UnguardedRangeIncludingZero_Warns(string body) {
        var result = Analyze($$"""
            domain D
            Acct: entity {
              Q: Number range(0, 10)
              R: Number
              Run: action { {{body}} }
            }
            """);
        var warnings = Findings(result, DiagnosticSeverity.Warning);
        await Assert.That(warnings.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("Number range(0, 10)")]
    [Arguments("Decimal range(0, 10)")]
    [Arguments("Number")]
    public async Task RequirePolicyGuard_SuppressesTheWarning(string qType) {
        var result = Analyze($$"""
            domain D
            Acct: entity {
              Q: {{qType}}
              R: Number
              Positive: policy { Q > 0 }
              Run: action require Positive { assign R to 100 / Q }
            }
            """);
        var warnings = Findings(result, DiagnosticSeverity.Warning);
        await Assert.That(warnings.Count).IsEqualTo(0);
    }

    [Test]
    public async Task MatchElseGuard_SuppressesTheWarningInTheElseArm() {
        var result = Analyze("""
            domain D
            Acct: entity {
              Q: Number
              R: Number
              Run: action { assign R to match { Q == 0 -> 0, else -> 100 / Q } }
            }
            """);
        var warnings = Findings(result, DiagnosticSeverity.Warning);
        await Assert.That(warnings.Count).IsEqualTo(0);
    }
}