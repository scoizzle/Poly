using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;

namespace Poly.Tests.DomainModeling.Packs;

public sealed class DomainSessionTests {
    private static DomainExpression Resolved(string text, DomainSession session) =>
        DslExpressionFragment.Resolve(DslExpressionFragment.ParseExpressionFragment(text), session);

    [Test]
    public async Task ForSource_ParserAndPrinter_ShareGrammar() {
        var session = DomainSession.ForSource(DslFrontEnd.Instance,
            "domain D\nuses temporal\n",
            LibraryCatalog.ProductLanguage, TestCatalogs.Core);
        var parser = new PolyDslParser("domain D\nE: entity { }\n", session);
        var printer = new DomainDslPrinter(session);
        await Assert.That(DslGrammar.LanguageFor(session.Annotations, session.ExpressionForms).Grammar.TryGetPattern("expr-primary", "ident", out _)).IsTrue();
        _ = parser.Parse();
        _ = printer;
    }

    [Test]
    public async Task Create_LoadsDocumentUses() {
        var tree = DslSyntaxTree.Parse("domain D\nuses temporal\n");

        var session = DomainSession.Create(tree.Uses, SessionOptions.Bare(TestCatalogs.Core));

        await Assert.That(session.Extensions).Contains("temporal");
    }

    [Test]
    public async Task UsesStorage_TemporalStillLoaded() {
        var session = DomainSession.ForExtensions(["storage"], TestCatalogs.Core);
        await Assert.That(session.Extensions).IsEquivalentTo(new[] { "storage" });
        await Assert.That(session.PrimitiveSeeds.Any(seed => seed.Name == "Date")).IsTrue();
        await Assert.That(session.Contributions.Any(c =>
            c.Stage == PipelineStage.Load && c.LibraryId == LibraryCatalog.TemporalId)).IsTrue();
        var expr = Resolved("Now", session);
        await Assert.That(expr).IsTypeOf<Now>();
    }

    [Test]
    public async Task ForExtensions_WithoutUses_LoadsTemporalImplicitly() {
        var session = DomainSession.ForExtensions([], TestCatalogs.Core);
        await Assert.That(session.Extensions).IsEmpty();
        await Assert.That(session.PrimitiveSeeds.Any(seed => seed.Name == "Date")).IsTrue();
        var expr = Resolved("Now", session);
        await Assert.That(expr).IsTypeOf<Now>();
    }

    [Test]
    public async Task ForExtensions_WithAndWithoutTemporal_SameGrammar() {
        var withTemporal = DomainSession.ForExtensions(["temporal"], TestCatalogs.Core);
        var without = DomainSession.ForExtensions([], TestCatalogs.Core);
        await Assert.That(ReferenceEquals(DslGrammar.LanguageFor(withTemporal.Annotations, withTemporal.ExpressionForms).Grammar, DslGrammar.Core)).IsTrue();
        await Assert.That(ReferenceEquals(DslGrammar.LanguageFor(without.Annotations, without.ExpressionForms).Grammar, DslGrammar.Core)).IsTrue();
    }

    [Test]
    public async Task Lowering_Now_WithoutMeaning_FailsClosed() {
        // A domain bound to a core-only session: the pass finds no temporal meaning for Now.
        var coreOnly = SessionBuilder.CreateEmpty().WithHostTargetTypeSystem(CSharpTypeSystem.Shared).LoadCore().Build();
        var pass = new DomainExpressionLoweringPass(
            LoweringFixtures.MinimalContext(new Parameter("entity"), coreOnly));
        await Assert.That(() => pass.Lower(new Now(), new Parameter("entity")))
            .Throws<NotSupportedException>()
            .WithMessageContaining("Now");
    }

    [Test]
    public async Task Lowering_Now_WithMeaning_LowersToUtcNow() {
        var pass = new DomainExpressionLoweringPass(
            LoweringFixtures.MinimalContext(new Parameter("entity")) with { Meaning = TemporalMeaningHarness.Create() });
        var lowered = pass.Lower(new Now(), new Parameter("entity"));
        await Assert.That(lowered).IsTypeOf<Member>();
        await Assert.That(((Member)lowered).MemberName).IsEqualTo("UtcNow");
    }

    [Test]
    public async Task ForSource_UnknownExtension_FailClosed_Throws() {
        await Assert.That(() => DomainSession.ForSource(DslFrontEnd.Instance,
                "domain D\nuses nope\n",
                LibraryCatalog.ProductLanguage, TestCatalogs.Core))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("nope");
    }

    [Test]
    public async Task Open_UnknownExtension_Throws() {
        var domain = DomainFactory.Create("D") with { Extensions = ["nope"] };
        await Assert.That(() => DomainSession.Open(domain, TestCatalogs.Core))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("nope");
    }

    [Test]
    public async Task Bind_NewSessionWithoutAnalysis_DropsTheOldAnalysis() {
        var domain = new Domain("D", [new Entity("Item", [], [], [], [])]);
        var first = DomainSession.ForExtensions([], TestCatalogs.Core);
        var old = first.Analyze(domain);
        await Assert.That(RuntimeAnalysisCache.GetOrAnalyze(domain)).IsSameReferenceAs(old);

        var second = DomainSession.ForExtensions([], TestCatalogs.Core);
        RuntimeAnalysisCache.Bind(domain, second);

        await Assert.That(RuntimeAnalysisCache.GetOrAnalyze(domain)).IsNotSameReferenceAs(old);
    }

    [Test]
    public async Task Lower_WhenAnalysisHasErrors_Throws() {
        var session = DomainSession.ForExtensions(LibraryCatalog.ProductLanguage, TestCatalogs.Core);
        var domain = new Domain("D", [
            new Entity("Item", [], [], [], []),
            new Entity("Item", [], [], [], []),
        ]);
        var analysis = session.Analyze(domain);
        await Assert.That(analysis.HasErrors).IsTrue();
        await Assert.That(() => session.Lower(domain, analysis.RequireClean()))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("Item");
    }

    [Test]
    public async Task Lower_StagePolicy_IsMethodAndActionGuard() {
        var session = DomainSession.ForExtensions(ProductCatalog.AuthoringSeed, TestCatalogs.Core);
        var result = new DomainEvolution(TestCatalogs.Core, DomainFactory.Create("D")).Evolve()
            .AddEntity("Item")
            .AddStage("Item", "Open")
            .AddPolicyToStage("Item", "Open", "Ready", DomainExpression.Literal(true))
            .AddActionToStage("Item", "Open", "Go")
            .Apply(session: session);
        await Assert.That(result.Succeeded).IsTrue();
        var files = session.Emit(result.Root!, result.Analysis.RequireClean());
        var source = string.Join('\n', files.Select(f => f.Source));
        await Assert.That(source).Contains("bool Ready(");
        await Assert.That(source).Contains("blocked by policy 'Ready'");
    }

    [Test]
    public async Task Open_ProductLanguage_ParsesNow() {
        var domain = DomainFactory.Create("D") with { Extensions = [.. LibraryCatalog.ProductLanguage] };
        var session = DomainSession.Open(domain, TestCatalogs.Core);
        var expr = Resolved("Now", session);
        await Assert.That(expr).IsTypeOf<Poly.DomainModeling.Libraries.Temporal.Now>();
    }

    [Test]
    public async Task Analyze_TemporalLibrary_RegistersMeaningNotAPass() {
        var withTemporal = DomainSession.Open(DomainFactory.Create("D"), TestCatalogs.Core);
        await Assert.That(withTemporal.Meaning.Inference.Handlers.Count).IsGreaterThan(0);
        var analysis = withTemporal.Analyze(withTemporal.Domain!);
        await Assert.That(analysis.Telemetry.Passes.Any(p => p.PassName == "Temporal")).IsFalse();
        await Assert.That(analysis.GetMetadata<TemporalVocabularyMetadata>(withTemporal.Domain!)).IsNull();

        await Assert.That(withTemporal.Domain!.Extensions.Contains(LibraryCatalog.TemporalId)).IsFalse();

        var authored = DomainFactory.Create("Authored") with { Extensions = [LibraryCatalog.TemporalId] };
        var withId = DomainSession.Open(authored, TestCatalogs.Core);
        await Assert.That(withId.Extensions).Contains(LibraryCatalog.TemporalId);
        await Assert.That(withId.Meaning.Inference.Handlers.Count).IsGreaterThan(0);
        var authoredAnalysis = withId.Analyze(authored);
        await Assert.That(authoredAnalysis.Telemetry.Passes.Any(p => p.PassName == "Temporal")).IsFalse();
        await Assert.That(authoredAnalysis.GetMetadata<TemporalVocabularyMetadata>(authored)).IsNull();
    }

    [Test]
    public async Task Emit_EntitiesOnly_DoesNotIncludeDbContext() {
        var evolved = new DomainEvolution(TestCatalogs.Core, DomainFactory.Create("Library")).Evolve()
            .AddEntity("Book")
            .AddPropertyToEntity("Book", new Property("Title", new DomainTypeReference("Text"), []))
            .Apply();
        await Assert.That(evolved.Succeeded).IsTrue();
        var domain = evolved.Root;
        var session = DomainSession.Open(domain, TestCatalogs.Core);
        var analysis = session.Analyze(domain);
        var files = session.Emit(domain, analysis.RequireClean());
        await Assert.That(files.Any(f => f.FileName == "Book.cs")).IsTrue();
        await Assert.That(files.Any(f => f.FileName.EndsWith("DbContext.cs", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task Analyze_LibraryPass_PublishesBag() {
        var catalog = TestCatalogs.Core.With(new MarkerLibrary());
        var domain = DomainFactory.Create("D") with { Extensions = ["marker"] };
        var session = DomainSession.Open(domain, catalog);
        var analysis = session.Analyze(domain);
        await Assert.That(analysis.GetMetadata<MarkerMetadata>(domain)).IsNotNull();
    }


    [Test]
    public async Task WithSubscriptionHooks_RequiresTheAnalyzedSessionBoundToTheDomain() {
        var domain = DomainFactory.Create("D");
        var analyzed = DomainSession.ForExtensions([], TestCatalogs.Core);
        _ = analyzed.Analyze(domain);
        var other = DomainSession.ForExtensions([], TestCatalogs.Core);
        await Assert.That(() => other.WithSubscriptionHooks(domain, [], new HashSet<string>()))
            .Throws<InvalidOperationException>();
        var unbound = DomainFactory.Create("E");
        await Assert.That(() => analyzed.WithSubscriptionHooks(unbound, [], new HashSet<string>()))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task AddAnalyzer_DuplicatePassName_Throws() {
        var builder = SessionBuilder.CreateEmpty().WithHostTargetTypeSystem(CSharpTypeSystem.Shared).AddAnalyzer(new MarkerPass());
        await Assert.That(() => builder.AddAnalyzer(new MarkerPass()))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("marker-pass");
    }

    [Test]
    public async Task Load_LibraryPassClashesWithCorePassName_Throws() {
        var catalog = TestCatalogs.Core.With(new CoreClashLibrary());
        var domain = DomainFactory.Create("D") with { Extensions = ["core-clash"] };
        await Assert.That(() => DomainSession.Open(domain, catalog))
            .Throws<InvalidOperationException>()
            .WithMessageContaining(DomainCatalogPass.Id);
    }

    private sealed record MarkerMetadata : IAnalysisMetadata;

    private sealed class MarkerPass : INodeAnalyzer {
        public string PassName => "marker-pass";

        public void Analyze(AnalysisContext context, Node node) {
            if (node is Domain domain)
                context.SetMetadata(domain, new MarkerMetadata());
        }
    }

    private sealed class MarkerLibrary : IDomainLibrary {
        public string Id => "marker";

        public void Register(SessionBuilder builder) =>
            builder.AddAnalyzer(new MarkerPass());
    }

    private sealed class CoreClashLibrary : IDomainLibrary {
        public string Id => "core-clash";

        public void Register(SessionBuilder builder) =>
            builder.AddAnalyzer(new DomainCatalogPass());
    }
}