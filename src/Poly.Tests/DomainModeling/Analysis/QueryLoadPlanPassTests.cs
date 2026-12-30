using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Storage;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// Slice 5: QueryLoadPlanPass publishes filtered vs full collection includes, aggregate projection
/// vs loaded rows, column widths/estimates, single-vs-split reasons, normalized DateTime locals and
/// forced row hydration for refused SQL guards/facts.
/// </summary>
public sealed class QueryLoadPlanPassTests {
    private const string SplitFixture = """
        domain QueryLoadShape
        uses persistence
        Entry: entity key(Id) {
          Id: Text unique prefixed("ent_")
          score: Number default(0)
          parent: Parent
          Touch: action { assign score to score + 1 }
        }
        Note: entity key(Id) {
          Id: Text unique prefixed("not_")
          score: Number default(0)
          parent: Parent
          Touch: action { assign score to score + 1 }
        }
        Parent: entity key(Id) {
          Id: Text unique prefixed("par_")
          entries: many Entry
          notes: many Note
          One: action { for e in entries { invoke e.Touch } }
          Two: action {
            for e in entries { invoke e.Touch }
            for n in notes { invoke n.Touch }
          }
        }
        """;

    private static (Domain Domain, AnalysisResult Analysis) Analyze(string dsl) => EvolvedDomain.FromDsl(dsl);

    private static Entity EntityNamed(Domain domain, string name) =>
        domain.Types.OfType<Entity>().Single(entity => entity.Name == name);

    [Test]
    public async Task ActionPlan_PublishesFilteredIncludesAndAggregateProjectionVariants() {
        var (domain, analysis) = Analyze("""
            domain QueryLoadGuards
            uses persistence
            Entry: entity { Score: Number default(0) }
            Ledger: entity key(Id) {
              Id: Text unique
              entries: many Entry
              Add(scoreText: Number): action
                require none entries where Score == scoreText
              { create in entries { Score: scoreText } }
            }
            """);
        var ledger = EntityNamed(domain, "Ledger");
        var plan = analysis.RequireQueryLoadPlan(domain).FindActionPlan(ledger, "Add");
        await Assert.That(plan).IsNotNull();
        await Assert.That(plan!.ProjectsAggregateFacts).IsTrue();
        await Assert.That(plan.DecidedNodes.Count).IsGreaterThan(0);
        await Assert.That(plan.Facts.Any(fact => fact.Projectable)).IsTrue();
        await Assert.That(plan.Reads.Roots.First(root => root.Name == "this").Children.Any(n => n.Navigation == "Entries")).IsFalse();
        await Assert.That(plan.CollectionIncludes.Count).IsEqualTo(0);

        await Assert.That(plan.LoadedRowsFallback).IsNotNull();
        var fallback = plan.LoadedRowsFallback!;
        await Assert.That(fallback.ProjectsAggregateFacts).IsFalse();
        await Assert.That(fallback.DecidedNodes.Count).IsEqualTo(0);
        var include = fallback.CollectionIncludes.Single(candidate => candidate.Navigation == "Entries");
        await Assert.That(include.Predicate).IsNotNull();
        await Assert.That(include.TakeBound).IsNotNull();
        await Assert.That(include.IsFiltered).IsTrue();
        await Assert.That(fallback.Reads.Roots.First(root => root.Name == "this").Children
            .Any(n => n.Navigation == "Entries")).IsFalse();
    }

    [Test]
    public async Task ShapeDecision_PublishesSingleAndSplitReasonsWithEstimates() {
        var (domain, analysis) = Analyze(SplitFixture);
        var parent = EntityNamed(domain, "Parent");
        var plan = analysis.RequireQueryLoadPlan(domain);
        var one = plan.FindActionPlan(parent, "One")!;
        var two = plan.FindActionPlan(parent, "Two")!;
        await Assert.That(one.Shape).IsEqualTo(QueryLoadShape.Single);
        await Assert.That(one.SplitReason).IsEqualTo(QueryLoadSplitReason.None);
        await Assert.That(one.SplitExplanation).IsNull();
        await Assert.That(one.Estimates.CollectionBranchCount).IsEqualTo(1);
        await Assert.That(one.Estimates.ColumnWidth).IsGreaterThan(EntityNamed(domain, "Parent") is { } p
            ? analysis.GetMetadata<StorageMappingMetadata>(domain)!.Storage.Entities.Single(e => e.Name == "Parent").Columns.Count
            : 0);

        await Assert.That(two.Shape).IsEqualTo(QueryLoadShape.Split);
        await Assert.That(two.SplitReason).IsEqualTo(QueryLoadSplitReason.TwoUnboundedCollectionBranches);
        await Assert.That(two.SplitExplanation).IsNotNull();
        await Assert.That(two.Estimates.CollectionBranchCount).IsEqualTo(2);
        await Assert.That(two.Estimates.BranchBounds.Count).IsEqualTo(2);
        await Assert.That(two.Estimates.BranchBounds.All(bound => bound is null)).IsTrue();
        await Assert.That(two.Estimates.FanOut).IsEqualTo(8 * 8);
        await Assert.That(two.IncludePaths.Count).IsEqualTo(2);
        await Assert.That(two.FindRoot("this")).IsNotNull();
    }

    [Test]
    public async Task RefusedGuard_ForcesRowHydrationAndDisablesProjectionOnItsPaths() {
        var (domain, analysis) = Analyze("""
            domain QueryLoadRefusal
            uses persistence
            Entry: entity {
              due: Date
              score: Number
            }
            Ledger: entity key(Id) {
              Id: Text unique
              entries: many Entry
              DateCompare(at: Date): action
                require none entries where due >= at
                require none entries where score > 0
              { }
            }
            """);
        var ledger = EntityNamed(domain, "Ledger");
        var guardPlan = analysis.RequireSqlGuardPlan(domain);
        await Assert.That(guardPlan.HydrationRequirements.Any(requirement =>
            requirement.ActionName == "DateCompare"
            && requirement.SiteKind == SqlGuardSiteKind.ActionPolicy
            && requirement.NavigationPaths.Contains("entries"))).IsTrue();

        var plan = analysis.RequireQueryLoadPlan(domain).FindActionPlan(ledger, "DateCompare");
        await Assert.That(plan).IsNotNull();
        await Assert.That(plan!.HydrationNavigationPaths).Contains("entries");
        await Assert.That(plan.ProjectsAggregateFacts).IsFalse();
        await Assert.That(plan.CollectionIncludes.Any(include => include.Navigation == "Entries")).IsFalse();
        await Assert.That(plan.Reads.Roots.First(root => root.Name == "this").Children
            .Any(node => node.Navigation == "Entries")).IsTrue();
        await Assert.That(plan.Facts.Any(fact => fact.NavigationPaths.Contains("entries")
            && fact.RowHydrationForced)).IsTrue();
        await Assert.That(plan.Facts.Any(fact => fact.Projectable && fact.NavigationPaths.Contains("entries"))).IsFalse();
        await Assert.That(plan.LoadedRowsFallback).IsNull();
    }

    [Test]
    public async Task NormalizedDateTimeMetadata_AndPolicyPlan_ArePublished() {
        var (domain, analysis) = Analyze("""
            domain QueryLoadDateTime
            uses persistence
            Row: entity {
              at: DateTime
            }
            Ledger: entity key(Id) {
              Id: Text unique
              Limit: Number default(0)
              rows: many Row
              Open: policy { Limit > 0 }
              Mark(eventAt: DateTime): action
                require none rows where at == eventAt
              { }
            }
            """);
        var ledger = EntityNamed(domain, "Ledger");
        var plan = analysis.RequireQueryLoadPlan(domain);
        var action = plan.FindActionPlan(ledger, "Mark")!;
        var normalized = action.NormalizedDateTimes.Single(entry => entry.ParameterName == "eventAt");
        await Assert.That(normalized.PreferredLocalName).IsEqualTo("eventAtUtc");
        await Assert.That(normalized.CanonicalSqlName).StartsWith("__utc_");

        var policy = plan.FindPolicyPlan(ledger, "Open");
        await Assert.That(policy).IsNotNull();
        await Assert.That(policy!.PolicyName).IsEqualTo("Open");
        await Assert.That(policy.IsSqlLowerable).IsTrue();
        await Assert.That(policy.Predicate).IsNotNull();
        await Assert.That(policy.Reads.Kind).IsEqualTo(ActionReadPlanKind.Policy);
    }

    [Test]
    public async Task StorageLibraries_RegisterQueryLoadPlanPassAfterGuardSqlPass() {
        IDomainLibrary[] libraries = [
            new PersistenceEmitLibrary(),
            new Poly.Extensions.Storage.Sqlite.SqliteLibrary(),
            new Poly.Extensions.Storage.SqlServer.SqlServerLibrary(),
            new Poly.Extensions.Storage.MySql.MySqlLibrary(),
        ];
        foreach (var library in libraries) {
            var session = Poly.DomainModeling.Compile.SessionBuilder.CreateEmpty()
                .WithHostTargetTypeSystem(Poly.Extensions.CSharp.CSharpTypeSystem.Shared)
                .LoadCore()
                .Load(library)
                .Build();
            var names = session.Analyzers.Select(a => a.PassName).ToList();
            await Assert.That(names.Contains(QueryLoadPlanPass.Id)).IsTrue()
                .Because($"{library.Id} must register QueryLoadPlanPass");
            await Assert.That(names.IndexOf(QueryLoadPlanPass.Id)).IsGreaterThan(names.IndexOf(GuardSqlPass.Id));
            await Assert.That(names.IndexOf(QueryLoadPlanPass.Id)).IsGreaterThan(names.IndexOf(StoragePass.Id));
        }
    }

    [Test]
    public async Task RefusedGuard_WithPartialConjunctionKeepsSafeFilteredInclude_WithoutFullHydration() {
        var (domain, analysis) = Analyze("""
            domain QueryLoadPartial
            uses persistence
            Entry: entity {
              Code: Text default("")
              score: Number default(0)
            }
            Ledger: entity key(Id) {
              Id: Text unique
              entries: many Entry
              Partial(codeText: Text, minScore: Number): action
                require none entries where Code == codeText and score >= minScore
              { }
              NoPartial(codeText: Text): action
                require none entries where Code == codeText
              { }
            }
            """);
        var ledger = EntityNamed(domain, "Ledger");
        var plan = analysis.RequireQueryLoadPlan(domain);
        var partial = plan.FindActionPlan(ledger, "Partial")!;
        await Assert.That(partial.ProjectsAggregateFacts).IsFalse();
        await Assert.That(partial.HydrationNavigationPaths).Contains("entries");
        await Assert.That(partial.FactHydrationNavigationPaths).Contains("entries");
        var safeInclude = partial.CollectionIncludes.Single(include => include.Navigation == "Entries");
        await Assert.That(safeInclude.Predicate).IsNotNull();
        await Assert.That(partial.FullHydrationNavigationPaths).IsEmpty();
        await Assert.That(partial.Reads.Roots.First(root => root.Name == "this").Children
            .Any(node => node.Navigation == "Entries")).IsFalse();

        var noPartial = plan.FindActionPlan(ledger, "NoPartial")!;
        await Assert.That(noPartial.CollectionIncludes).IsEmpty();
        await Assert.That(noPartial.FullHydrationNavigationPaths).Contains("entries");
        await Assert.That(noPartial.Reads.Roots.First(root => root.Name == "this").Children
            .Any(node => node.Navigation == "Entries")).IsTrue();
    }

    [Test]
    public async Task ModelOnlySessionWithoutStorage_DoesNotRunQueryLoadPlanPass() {
        var domain = DomainFactory.Create("NoQueryStorage");
        var analysis = DomainSession.Open(domain, TestCatalogs.Blank).Analyze(domain);
        await Assert.That(analysis.Telemetry.Passes.Any(pass => pass.PassName == QueryLoadPlanPass.Id)).IsFalse();
        await Assert.That(analysis.GetQueryLoadPlan(domain)).IsNull();
    }
}
