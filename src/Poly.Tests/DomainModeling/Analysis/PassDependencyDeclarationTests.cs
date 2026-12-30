using Poly.Extensions.Http;
using Poly.Extensions.Storage;
using Poly.Extensions.Storage.Sqlite;
using Poly.Extensions.Storage.SqlServer;
using Poly.Extensions.Storage.MySql;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// Declared pass metadata contracts are the schedule: every production pass declares the
/// metadata bags it reads and publishes, and the session validates them at build.
/// </summary>
public class PassDependencyDeclarationTests {
    private sealed record RequiredTestMetadata : IAnalysisMetadata;
    private sealed record ProducerMetadata : IAnalysisMetadata;
    private sealed record ConsumerMetadata : IAnalysisMetadata;

    private sealed class RequiresMissingPass : INodeAnalyzer {
        public string PassName => "RequiresMissing";
        public IReadOnlyList<Type> Requires => [typeof(RequiredTestMetadata)];
        public void Analyze(AnalysisContext context, Node node) { }
    }

    private sealed class DuplicateProducerPass : INodeAnalyzer {
        public string PassName => "DuplicateProducer";
        public IReadOnlyList<Type> Produces => [typeof(DomainCatalogMetadata)];
        public void Analyze(AnalysisContext context, Node node) { }
    }

    private sealed class SelfRequiringPass : INodeAnalyzer {
        public string PassName => "SelfRequiring";
        public IReadOnlyList<Type> Requires => [typeof(ProducerMetadata)];
        public IReadOnlyList<Type> Produces => [typeof(ProducerMetadata)];
        public void Analyze(AnalysisContext context, Node node) { }
    }

    private sealed class CycleA : INodeAnalyzer {
        public string PassName => "CycleA";
        public IReadOnlyList<Type> Requires => [typeof(ConsumerMetadata)];
        public IReadOnlyList<Type> Produces => [typeof(ProducerMetadata)];
        public void Analyze(AnalysisContext context, Node node) { }
    }

    private sealed class CycleB : INodeAnalyzer {
        public string PassName => "CycleB";
        public IReadOnlyList<Type> Requires => [typeof(ProducerMetadata)];
        public IReadOnlyList<Type> Produces => [typeof(ConsumerMetadata)];
        public void Analyze(AnalysisContext context, Node node) { }
    }

    private sealed class FirstTailPass : INodeAnalyzer {
        public string PassName => "FirstTail";
        public IReadOnlyList<Type> Produces => [typeof(ProducerMetadata)];
        public void Analyze(AnalysisContext context, Node node) { }
    }

    private sealed class SecondTailPass : INodeAnalyzer {
        public string PassName => "SecondTail";
        public IReadOnlyList<Type> Requires => [typeof(ProducerMetadata)];
        public IReadOnlyList<Type> Produces => [typeof(ConsumerMetadata)];
        public void Analyze(AnalysisContext context, Node node) { }
    }

    private sealed class DuplicateProducerTailPass : INodeAnalyzer {
        public string PassName => "DuplicateProducerTail";
        public IReadOnlyList<Type> Produces => [typeof(ProducerMetadata)];
        public void Analyze(AnalysisContext context, Node node) { }
    }

    private sealed class IndependentTailPass(string name) : INodeAnalyzer {
        public string PassName => name;
        public void Analyze(AnalysisContext context, Node node) { }
    }

    private static SessionBuilder CoreBuilder() =>
        SessionBuilder.CreateEmpty().WithHostTargetTypeSystem(CSharpTypeSystem.Shared).LoadCore();

    private static Domain ParseDomain(string poly) {
        var ctx = TestCatalogs.Core.Authoring;
        var parser = new PolyDslParser(poly, ctx);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        if (!result.Succeeded)
            throw new InvalidOperationException("Domain evolution failed: " +
                string.Join("; ", result.Analysis.Diagnostics.Where(d =>
                    d.Severity == DiagnosticSeverity.Error).Select(d => d.Message)));
        return result.Root!;
    }

    [Test]
    public async Task ProductionPipeline_BuildsWithEveryDeclaredRequiresSatisfiedEarlier() {
        var session = SessionBuilder.CreateEmpty()
            .WithHostTargetTypeSystem(CSharpTypeSystem.Shared)
            .LoadCore()
            .Load(new PersistenceEmitLibrary())
            .Load(new HttpLibrary())
            .Build();

        var analyzers = session.Analyzers;
        await Assert.That(analyzers.Any(a => a.PassName == StoragePass.Id)).IsTrue();
        await Assert.That(analyzers.Any(a => a.PassName == PersistenceSurfacePass.Id)).IsTrue();
        await Assert.That(analyzers.Any(a => a.PassName == GuardSqlPass.Id)).IsTrue();
        await Assert.That(analyzers.ToList().FindIndex(a => a.PassName == GuardSqlPass.Id))
            .IsGreaterThan(analyzers.ToList().FindIndex(a => a.PassName == StoragePass.Id));
        await Assert.That(analyzers.Any(a => a.PassName == HttpSurfacePass.Id)).IsTrue();

        var coreNames = DomainModelAnalyzer.CorePasses().Select(p => p.PassName).ToList();
        await Assert.That(analyzers.Take(coreNames.Count).Select(a => a.PassName).ToList())
            .IsEquivalentTo(coreNames, TUnit.Assertions.Enums.CollectionOrdering.Matching);

        var produced = new HashSet<Type>();
        foreach (var pass in analyzers) {
            foreach (var required in pass.Requires) {
                await Assert.That(typeof(IAnalysisMetadata).IsAssignableFrom(required)).IsTrue();
                await Assert.That(produced.Contains(required)).IsTrue()
                    .Because($"{pass.PassName} requires {required.Name} before its producer");
            }
            foreach (var product in pass.Produces) {
                await Assert.That(typeof(IAnalysisMetadata).IsAssignableFrom(product)).IsTrue();
                await Assert.That(produced.Add(product)).IsTrue()
                    .Because($"{product.Name} is produced more than once");
            }
        }
    }

    [Test]
    public async Task DomainPipeline_RegistrationOrder_PlacesReadersAfterWriters() {
        var domain = ParseDomain("""
            domain Test
            uses persistence
            Customer: entity {
              Name: Text
              Active: stage {
                Submit: action { transition to Done }
              }
              Done: stage { }
            }
            """);

        var analysis = TestCatalogs.Analyze(domain);
        var order = analysis.Telemetry.Passes.Select(p => p.PassName).ToList();
        await Assert.That(order.IndexOf(StoragePass.Id)).IsGreaterThanOrEqualTo(0);

        int Index(string id) {
            var i = order.IndexOf(id);
            if (i < 0)
                throw new Exception($"Pass '{id}' missing from pipeline telemetry. Passes: [{string.Join(", ", order)}]");
            return i;
        }

        await Assert.That(Index(DomainCatalogPass.Id)).IsLessThan(Index(ExpressionTypeAnalyzer.Id));
        await Assert.That(Index(DomainCatalogPass.Id)).IsLessThan(Index(CapabilityAnalyzer.Id));
        await Assert.That(Index(DomainCatalogPass.Id)).IsLessThan(Index(EntityStructureAnalyzer.Id));
        await Assert.That(Index(EffectTopologyPass.Id)).IsLessThan(Index(OwnershipAggregatePass.Id));
        await Assert.That(Index(EntityStructureAnalyzer.Id)).IsLessThan(Index(OwnershipAggregatePass.Id));
        await Assert.That(Index(OwnershipAggregatePass.Id)).IsLessThan(Index(StoragePass.Id));
        await Assert.That(Index(EffectTopologyPass.Id)).IsLessThan(Index(CrossReferencePass.Id));
        await Assert.That(Index(ConstraintPropagationAnalyzer.Id)).IsLessThan(Index(EffectAnalyzer.Id));
        await Assert.That(Index(EntityStructureAnalyzer.Id)).IsLessThan(Index(EffectAnalyzer.Id));
        await Assert.That(Index(RequiredPropertiesPass.Id)).IsLessThan(Index(EffectAnalyzer.Id));
        await Assert.That(Index(RequiredPropertiesPass.Id)).IsLessThan(Index(RuleCoverageAnalyzer.Id));
        await Assert.That(Index(EffectFactsPass.Id)).IsLessThan(Index(EffectAnalyzer.Id));
        await Assert.That(Index(EffectInvariantAnalyzer.Id)).IsLessThan(Index(EffectAnalyzer.Id));
        await Assert.That(Index(EffectInvariantAnalyzer.Id)).IsLessThan(Index(StoragePass.Id));
        await Assert.That(Index(CapabilityAnalyzer.Id)).IsLessThan(Index(BehaviorPass.Id));
        await Assert.That(Index(EntityStructureAnalyzer.Id)).IsLessThan(Index(BehaviorPass.Id));
        await Assert.That(Index(BehaviorPass.Id)).IsLessThan(Index(StoragePass.Id));
        await Assert.That(Index(CapabilityAnalyzer.Id)).IsLessThan(Index(SubscriptionAnalyzer.Id));
        // T-05b (A1): DMSEM006 is reported after every pass that explains an expression with a more specific error.
        await Assert.That(Index(SubscriptionAnalyzer.Id)).IsLessThan(Index("UntypedExpression"));
        await Assert.That(Index(PolicyConstraintAnalyzer.Id)).IsLessThan(Index("UntypedExpression"));
        await Assert.That(Index(EffectAnalyzer.Id)).IsLessThan(Index("UntypedExpression"));
        await Assert.That(Index(ContractIntegrationAnalyzer.Id)).IsLessThan(Index("UntypedExpression"));

        var session = DomainSession.Open(domain, TestCatalogs.Core);
        var producedBefore = new HashSet<Type>();
        foreach (var pass in session.Analyzers) {
            var index = order.IndexOf(pass.PassName);
            await Assert.That(index).IsGreaterThanOrEqualTo(0);
            foreach (var required in pass.Requires) {
                await Assert.That(producedBefore.Contains(required)).IsTrue()
                    .Because($"{pass.PassName} requires {required.Name} before its producer");
            }
            foreach (var product in pass.Produces)
                producedBefore.Add(product);
        }
    }

    [Test]
    public async Task Build_MissingProducer_FailsClosedNamingPassAndBag() {
        var builder = CoreBuilder().AddAnalyzer(new RequiresMissingPass());
        var thrown = await Assert.That(() => builder.Build()).Throws<InvalidOperationException>();
        await Assert.That(thrown!.Message).Contains("RequiresMissing");
        await Assert.That(thrown.Message).Contains(nameof(RequiredTestMetadata));
    }

    [Test]
    public async Task Build_DuplicateProduces_FailsClosedNamingBothPassesAndBag() {
        var builder = CoreBuilder().AddAnalyzer(new DuplicateProducerPass());
        var thrown = await Assert.That(() => builder.Build()).Throws<InvalidOperationException>();
        await Assert.That(thrown!.Message).Contains("DuplicateProducer");
        await Assert.That(thrown.Message).Contains(DomainCatalogPass.Id);
        await Assert.That(thrown.Message).Contains(nameof(DomainCatalogMetadata));
    }

    [Test]
    public async Task AnalyzerBuilder_DuplicateProduces_FailsClosed() {
        var builder = new AnalyzerBuilder()
            .AddAnalyzer(new FirstTailPass())
            .AddAnalyzer(new DuplicateProducerTailPass());
        var thrown = await Assert.That(() => builder.Build()).Throws<InvalidOperationException>();
        await Assert.That(thrown!.Message).Contains(nameof(ProducerMetadata));
    }

    [Test]
    public async Task Build_Cycle_FailsClosedNamingCyclePasses() {
        var builder = CoreBuilder().AddAnalyzer(new CycleA()).AddAnalyzer(new CycleB());
        var thrown = await Assert.That(() => builder.Build()).Throws<InvalidOperationException>();
        await Assert.That(thrown!.Message).Contains("CycleA");
        await Assert.That(thrown.Message).Contains("CycleB");
        await Assert.That(thrown.Message).Contains("cycle");
    }

    [Test]
    public async Task Build_SelfRequiringPass_FailsClosedNamingPassAndBag() {
        var builder = CoreBuilder().AddAnalyzer(new SelfRequiringPass());
        var thrown = await Assert.That(() => builder.Build()).Throws<InvalidOperationException>();
        await Assert.That(thrown!.Message).Contains("SelfRequiring");
        await Assert.That(thrown.Message).Contains(nameof(ProducerMetadata));
    }

    [Test]
    public async Task Build_DeterministicallySortsLibraryTailWithRegistrationTieBreak() {
        var builder = CoreBuilder()
            .AddAnalyzer(new SecondTailPass())
            .AddAnalyzer(new FirstTailPass())
            .AddAnalyzer(new IndependentTailPass("IndependentOne"))
            .AddAnalyzer(new IndependentTailPass("IndependentTwo"));

        var session = builder.Build();
        var tail = session.Analyzers
            .Where(a => a is SecondTailPass or FirstTailPass or IndependentTailPass)
            .Select(a => a.PassName)
            .ToList();

        await Assert.That(string.Join(",", tail))
            .IsEqualTo("FirstTail,SecondTail,IndependentOne,IndependentTwo");
    }

    [Test]
    public async Task RequireMetadata_WhenBagAbsent_ThrowsNamingMissingBag() {
        var context = AnalysisContext.CreateDefault(CSharpTypeSystem.Shared);
        var node = new Constant(0);

        var nodeThrown = await Assert.That(() => context.RequireMetadata<RequiredTestMetadata>(node))
            .Throws<InvalidOperationException>();
        await Assert.That(nodeThrown!.Message).Contains(nameof(RequiredTestMetadata));

        var moduleThrown = await Assert.That(() => context.RequireModuleMetadata<RequiredTestMetadata>())
            .Throws<InvalidOperationException>();
        await Assert.That(moduleThrown!.Message).Contains(nameof(RequiredTestMetadata));

        var result = new AnalyzerBuilder().Build().Analyze(node, settings: CSharpAnalysisSettings.Settings);
        var resultThrown = await Assert.That(() => result.RequireMetadata<RequiredTestMetadata>(node))
            .Throws<InvalidOperationException>();
        await Assert.That(resultThrown!.Message).Contains(nameof(RequiredTestMetadata));

        var resultModuleThrown = await Assert.That(() => result.RequireModuleMetadata<RequiredTestMetadata>())
            .Throws<InvalidOperationException>();
        await Assert.That(resultModuleThrown!.Message).Contains(nameof(RequiredTestMetadata));
    }

    [Test]
    public async Task DomainPipeline_HasNoTemporalPass() {
        var domain = DomainFactory.Create("T");
        var analysis = DomainSession.Open(domain, TestCatalogs.Core).Analyze(domain);
        var order = analysis.Telemetry.Passes.Select(p => p.PassName).ToList();
        await Assert.That(order.Contains("Temporal")).IsFalse();
        await Assert.That(Index(analysis, DomainCatalogPass.Id))
            .IsLessThan(Index(analysis, ExpressionTypeAnalyzer.Id));
    }

    [Test]
    public async Task DomainPipeline_HasNoStoragePass_WithoutPersistenceLibrary() {
        var domain = DomainFactory.Create("T");
        var analysis = DomainSession.Open(domain, TestCatalogs.Core).Analyze(domain);
        var order = analysis.Telemetry.Passes.Select(p => p.PassName).ToList();
        await Assert.That(order.Contains(StoragePass.Id)).IsFalse();
        await Assert.That(order.Contains(GuardSqlPass.Id)).IsFalse();
    }

    [Test]
    public async Task EveryStorageLibrary_RegistersGuardSqlPassAfterStorage() {
        IDomainLibrary[] libraries = [
            new PersistenceEmitLibrary(),
            new SqliteLibrary(),
            new SqlServerLibrary(),
            new MySqlLibrary(),
        ];
        foreach (var library in libraries) {
            var session = SessionBuilder.CreateEmpty()
                .WithHostTargetTypeSystem(CSharpTypeSystem.Shared)
                .LoadCore()
                .Load(library)
                .Build();
            var names = session.Analyzers.Select(a => a.PassName).ToList();
            await Assert.That(names.Contains(GuardSqlPass.Id)).IsTrue()
                .Because($"{library.Id} must register GuardSqlPass");
            await Assert.That(names.IndexOf(GuardSqlPass.Id)).IsGreaterThan(names.IndexOf(StoragePass.Id))
                .Because($"{library.Id} GuardSqlPass runs after StoragePass");
        }
    }

    private static int Index(AnalysisResult analysis, string id) {
        var order = analysis.Telemetry.Passes.Select(p => p.PassName).ToList();
        var i = order.IndexOf(id);
        if (i < 0)
            throw new Exception($"Pass '{id}' missing. Passes: [{string.Join(", ", order)}]");
        return i;
    }
}
