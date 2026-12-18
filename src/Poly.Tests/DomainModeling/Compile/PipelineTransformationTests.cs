using Poly.Extensions.Storage;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;
using Poly.Extensions.Storage.Sqlite;

namespace Poly.Tests.DomainModeling.Compile;

public class PipelineTransformationTests {
    [Test]
    public async Task SessionLower_IsTheModuleEmitPrints() {
        var (domain, analysis, session) = Evolve("""
            domain Parking
            Permit: entity { Plate: Text }
            Lot: entity {
              permits: many Permit
              Issue: action (plate: Text) {
                create in permits { Plate: plate }
              }
            }
            """);
        var module = session.Lower(domain, analysis.RequireClean());
        var again = session.Lower(domain, analysis.RequireClean());
        await Assert.That(ReferenceEquals(module, again)).IsTrue();
        var lot = module.First(t => t.Name == "Lot");
        await Assert.That(lot.Methods?.Any(m => m.Name == "Issue")).IsTrue();
        await Assert.That(lot.Methods?.Any(m => m.Name == "CreatePermits")).IsTrue();
    }

    [Test]
    public async Task SessionLower_PopulatesNamedActionMethodBody() {
        var (domain, analysis, session) = Evolve("""
            domain Parking
            Permit: entity { Plate: Text }
            Lot: entity {
              permits: many Permit
              Issue: action (plate: Text) {
                create in permits { Plate: plate }
              }
            }
            """);
        var module = session.Lower(domain, analysis.RequireClean());
        var lot = module.First(t => t.Name == "Lot");
        var issue = lot.Methods?.FirstOrDefault(m => m.Name == "Issue");
        await Assert.That(issue).IsNotNull();
        await Assert.That(issue!.Body).IsNotNull();
        await Assert.That(RuntimeAnalysisCache.TryGetModuleMethod(domain, "Lot", "Issue", out var cached)).IsTrue();
        await Assert.That(ReferenceEquals(issue, cached)).IsTrue();
    }

    [Test]
    public async Task InvokeAction_UsesTheModuleMethodBody_NotAReloweredCopy() {
        var (domain, analysis, session) = Evolve("""
            domain Parking
            Permit: entity { Plate: Text }
            Lot: entity {
              permits: many Permit
              Issue: action (plate: Text) {
                create in permits { Plate: plate }
              }
            }
            """);
        var exec = ModuleExec.For(domain);
        var module = session.Lower(domain, analysis.RequireClean());
        var lotType = module.First(t => t.Name == "Lot");
        var before = lotType.Methods?.First(m => m.Name == "Issue").Body;
        await Assert.That(before).IsNotNull();

        var lotE = domain.Types.OfType<Entity>().First(e => e.Name == "Lot");
        var lot = exec.Create((lotE).Name, new Dictionary<string, object?>()).Instance!;
        var cs = new CSharpGenerator().Generate(before!);
        var result = exec.Invoke(lot, "Issue", new Dictionary<string, object?> { ["plate"] = "AAA" });
        if (!result.Succeeded)
            throw new InvalidOperationException((result.Error ?? "Issue failed") + " BODY:\n" + cs);
        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(result.CreatedChildren.Count).IsEqualTo(1);

        await Assert.That(RuntimeAnalysisCache.TryGetModuleMethod(domain, "Lot", "Issue", out var afterMethod)).IsTrue();
        await Assert.That(ReferenceEquals(before, afterMethod!.Body)).IsTrue();
    }

    [Test]
    public async Task InvokeAction_RunsTheModuleMethodBody_NotAReloweredEffectWalk() {
        var (domain, analysis, session) = Evolve("""
            domain Parking
            Permit: entity { Plate: Text }
            Lot: entity {
              permits: many Permit
              Issue: action (plate: Text) {
                create in permits { Plate: plate }
              }
            }
            """);
        var exec = ModuleExec.For(domain);
        var module = session.Lower(domain, analysis.RequireClean());
        var lotType = module.First(t => t.Name == "Lot");
        if (lotType.Methods is not IList<MethodDefinitionNode> methods)
            throw new InvalidOperationException("Module methods must be a mutable list.");
        var index = -1;
        for (var i = 0; i < methods.Count; i++) {
            if (string.Equals(methods[i].Name, "Issue", StringComparison.Ordinal)) {
                index = i;
                break;
            }
        }
        await Assert.That(index).IsGreaterThanOrEqualTo(0);
        methods[index] = methods[index] with {
            Body = new Block([
                new Return(new Invoke(new Member(new NamedTypeReference("DomainResult"), "Success")))
            ])
        };

        var lotE = domain.Types.OfType<Entity>().First(e => e.Name == "Lot");
        var lot = exec.Create((lotE).Name, new Dictionary<string, object?>()).Instance!;
        var result = exec.Invoke(lot, "Issue", new Dictionary<string, object?> { ["plate"] = "AAA" });
        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(result.CreatedChildren.Count).IsEqualTo(0);
    }

    [Test]
    public async Task InvokeAction_MissingModuleMethod_Throws_DoesNotRelower() {
        // Ontology residual stop: named invoke never falls back to LowerActionBody.
        var (domain, analysis, session) = Evolve("""
            domain Parking
            Permit: entity { Plate: Text }
            Lot: entity {
              permits: many Permit
              Issue: action (plate: Text) {
                create in permits { Plate: plate }
              }
            }
            """);
        var exec = ModuleExec.For(domain);
        var module = session.Lower(domain, analysis.RequireClean());
        var lotType = module.First(t => t.Name == "Lot");
        if (lotType.Methods is not IList<MethodDefinitionNode> methods)
            throw new InvalidOperationException("Module methods must be a mutable list.");
        for (var i = methods.Count - 1; i >= 0; i--) {
            if (string.Equals(methods[i].Name, "Issue", StringComparison.Ordinal))
                methods.RemoveAt(i);
        }
        await Assert.That(RuntimeAnalysisCache.TryGetModuleMethod(domain, "Lot", "Issue", out _))
            .IsFalse();

        var lotE = domain.Types.OfType<Entity>().First(e => e.Name == "Lot");
        var lot = exec.Create((lotE).Name, new Dictionary<string, object?>()).Instance!;
        await Assert.That(() =>
                exec.Invoke(lot, "Issue", new Dictionary<string, object?> { ["plate"] = "AAA" }))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("Module method 'Issue' is missing");
        await Assert.That(exec.Instances.Count(i => i.EntityName == "Permit")).IsEqualTo(0);
    }

    [Test]
    public async Task InvokeAction_SecondCall_UsesCachedOperationBody() {
        var (domain, _, _) = Evolve("""
            domain Parking
            Permit: entity { Plate: Text }
            Lot: entity {
              permits: many Permit
              Issue: action (plate: Text) {
                create in permits { Plate: plate }
              }
            }
            """);
        var exec = ModuleExec.For(domain);
        var lotE = domain.Types.OfType<Entity>().First(e => e.Name == "Lot");
        var lot = exec.Create((lotE).Name, new Dictionary<string, object?>()).Instance!;
        var first = exec.Invoke(lot, "Issue", new Dictionary<string, object?> { ["plate"] = "AAA" });
        var second = exec.Invoke(lot, "Issue", new Dictionary<string, object?> { ["plate"] = "BBB" });
        await Assert.That(first.Succeeded).IsTrue();
        await Assert.That(second.Succeeded).IsTrue();
        await Assert.That(exec.LinkedTargets("permits", lot).Count).IsEqualTo(2);
    }

    [Test]
    public async Task Analyze_WithSqlite_GetOrAnalyzeSeesSqliteMaps() {
        var catalog = TestCatalogs.Core.With(new SqliteLibrary());
        var poly = """
            domain Parking
            uses sqlite
            Lot: entity { Name: Text }
            """;
        var session = DomainSession.ForSource(DslFrontEnd.Instance, poly, LibraryCatalog.ProductAuthoring, catalog);
        var changes = new PolyDslParser(poly, session).Parse();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(changes, session: session);
        await Assert.That(result.Succeeded).IsTrue();
        var domain = result.Root!;
        var analysis = session.Analyze(domain);
        var cached = RuntimeAnalysisCache.GetOrAnalyze(domain);
        await Assert.That(ReferenceEquals(analysis, cached)).IsTrue();
        await Assert.That(RuntimeAnalysisCache.Session(domain).StorageTypeMaps.ToSqlColumnType("Text"))
            .IsEqualTo("TEXT");
        await Assert.That(analysis.GetMetadata<StorageMappingMetadata>(domain)).IsNotNull();
    }

    [Test]
    public async Task InvokeAction_ContractBound_ErasesAndSucceeds() {
        var (domain, analysis, session) = Evolve("""
            domain Shop
            Order: entity {
              Total: Number default(0)
              Pay: action (request: ChargeRequest) {
                assign Total to Total
              }
            }

            Stripe: contract internal stripe v1 {
              ChargeRequest: value {
                Amount: Number
                Currency: Text
              }
              Charge: outbound operation ChargeRequest
            }

            ChargeOrder: bind Stripe Charge to Pay request
            """);
        var exec = ModuleExec.For(domain);
        session.Lower(domain, analysis.RequireClean());
        var orderE = domain.Types.OfType<Entity>().First(e => e.Name == "Order");
        var order = exec.Create((orderE).Name, new Dictionary<string, object?>()).Instance!;
        var request = new Dictionary<string, object?> { ["Amount"] = 10L, ["Currency"] = "USD" };
        var result = exec.Invoke(order, "Pay", new Dictionary<string, object?> { ["request"] = request });
        await Assert.That(result.Succeeded).IsTrue();
    }

    [Test]
    public async Task ConditionalInvoke_RunsOnTrueBranch_AndPrintsInModule() {
        var (domain, analysis, session) = Evolve("""
            domain Counter
            Item: entity {
              Qty: Number default(0)
              Inc: action { assign Qty to Qty + 1 }
              Maybe: action {
                if (Qty is 0) { invoke Inc }
              }
            }
            """);
        var exec = ModuleExec.For(domain);
        await Assert.That(analysis.Diagnostics.Any(d =>
            d.Code == DomainModelDiagnosticCodes.NestedDirectEffectDropped)).IsFalse();

        var module = session.Lower(domain, analysis.RequireClean());
        var itemType = module.First(t => t.Name == "Item");
        var maybe = itemType.Methods.BodyMethod("Maybe");
        await Assert.That(maybe?.Body).IsNotNull();
        var bodyCs = new CSharpGenerator().Generate(maybe!.Body!);
        await Assert.That(bodyCs).Contains("Inc()");

        var types = DomainProgramProjection.ToSyntax(domain, analysis.RequireClean());
        var cs = new CSharpGenerator().Generate(new CompilationUnitNode([], null, types, null));
        await Assert.That(cs).Contains("this.Inc()");

        var itemE = domain.Types.OfType<Entity>().First(e => e.Name == "Item");
        var zero = exec.Create((itemE).Name, new Dictionary<string, object?>()).Instance!;
        await Assert.That(exec.Invoke(zero, "Maybe").Succeeded).IsTrue();
        await Assert.That(zero.Bag["Qty"]).IsEqualTo(1L);

        var already = exec.Create((itemE).Name, new Dictionary<string, object?> { ["Qty"] = 1L }).Instance!;
        await Assert.That(exec.Invoke(already, "Maybe").Succeeded).IsTrue();
        await Assert.That(already.Bag["Qty"]).IsEqualTo(1L);
    }

    [Test]
    public async Task ConditionalCreateIn_DoesNotWarnDropped_AndRuns() {
        var (domain, analysis, session) = Evolve("""
            domain Box
            Token: entity { Kind: Text }
            Parser: entity {
              tokens: many Token
              Rush: Boolean default(false)
              Lex: action {
                if (Rush is true) {
                  create in tokens { Kind: "rush" }
                }
              }
            }
            """);
        var exec = ModuleExec.For(domain);
        await Assert.That(analysis.Diagnostics.Any(d =>
            d.Code == DomainModelDiagnosticCodes.NestedDirectEffectDropped)).IsFalse();
        session.Lower(domain, analysis.RequireClean());

        var parserE = domain.Types.OfType<Entity>().First(e => e.Name == "Parser");
        var quiet = exec.Create(parserE.Name, new Dictionary<string, object?>()).Instance!;
        var quietLex = exec.Invoke(quiet, "Lex");
        await Assert.That(quietLex.Succeeded).IsTrue();
        await Assert.That(quietLex.CreatedChildren).IsEmpty();

        var rush = exec.Create(parserE.Name, new Dictionary<string, object?> { ["Rush"] = true }).Instance!;
        var rushLex = exec.Invoke(rush, "Lex");
        await Assert.That(rushLex.Succeeded).IsTrue();
        await Assert.That(rushLex.CreatedChildren.Count).IsEqualTo(1);
    }

    private static (Domain Domain, AnalysisResult Analysis, DomainSession Session) Evolve(string poly) {
        var session = DomainSession.ForSource(DslFrontEnd.Instance, poly, [.. LibraryCatalog.ProductAuthoring, "persistence"], TestCatalogs.Core);
        var changes = new PolyDslParser(poly, session).Parse();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(changes, session: session);
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                result.Analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
                    .Select(d => d.Message)));
        return (result.Root!, result.Analysis, session);
    }
}