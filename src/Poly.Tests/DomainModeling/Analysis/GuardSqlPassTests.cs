using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;
using Poly.Extensions.Storage;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// #1755 slice 4: the storage GuardSqlPass publishes lowerable predicates or typed refusal
/// reasons per action/policy/stage guard and aggregate fact, and records hydration obligations
/// for refusal fallbacks so slice 5 projection pruning never drops needed columns.
/// </summary>
public class GuardSqlPassTests {
    internal const string RefusalFixture = """
        domain SqlGuardRefusals
        uses persistence

        Money: value { Amount: Number }

        Entry: entity {
          due: Date
          label: Text
          score: Number
          ledger: Ledger
        }

        Ledger: entity key(Id) {
          Id: Text unique
          entries: many Entry
          total: Number default(0)

          DateCompare: action (at: Date)
            require none entries where due >= at
          { }

          CompositeCompare: action (m: Money, n: Money)
            require m == n
          { }

          StringCompare: action (tag: Text)
            require none entries where label == tag
          { }

          StringLength: action
            require none entries where Length(label) > 3
          { }

          Overflow: action
            require none entries where score + 1 > 0
          { }
        }
        """;

    private static Domain ParseDomain(string poly) {
        var ctx = TestCatalogs.Core.Authoring;
        var parser = new PolyDslParser(poly, ctx);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        if (!result.Succeeded)
            throw new InvalidOperationException("Domain evolution failed: " +
                string.Join("; ", result.Analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Message)));
        return result.Root!;
    }

    [Test]
    public async Task GuardSqlPass_RecordsTypedRefusalsForDateCompositeStringLengthAndArithmetic() {
        var domain = ParseDomain(RefusalFixture);
        var analysis = TestCatalogs.Analyze(domain);
        await Assert.That(analysis.Diagnostics.Any(d =>
            d.Severity is DiagnosticSeverity.Warning or DiagnosticSeverity.Error)).IsFalse();
        var plan = analysis.GetSqlGuardPlan(domain);
        await Assert.That(plan).IsNotNull();

        SqlGuardGuardPlan Guard(string action, string guardName) =>
            plan!.Guards.Single(g => g.ActionName == action && g.GuardName == guardName);

        await Assert.That(Guard("DateCompare", "none entries where due >= at").Refusal?.Kind)
            .IsEqualTo(SqlGuardRefusalKind.DateTimeParameterComparison);
        await Assert.That(Guard("CompositeCompare", "m == n").Refusal?.Kind)
            .IsEqualTo(SqlGuardRefusalKind.CompositeEquality);
        await Assert.That(Guard("StringCompare", "none entries where label == tag").Refusal?.Kind)
            .IsEqualTo(SqlGuardRefusalKind.StringCollation);
        await Assert.That(Guard("StringLength", "none entries where Length(label) > 3").Refusal?.Kind)
            .IsEqualTo(SqlGuardRefusalKind.StringLength);
        await Assert.That(Guard("Overflow", "none entries where (score + 1) > 0").Refusal?.Kind)
            .IsEqualTo(SqlGuardRefusalKind.ArithmeticOverflow);

        foreach (var guard in plan!.Guards.Where(g => g.ActionName is not null && g.Refusal is not null)) {
            await Assert.That(string.IsNullOrWhiteSpace(guard.Refusal!.Message)).IsFalse();
            await Assert.That(string.IsNullOrWhiteSpace(guard.ElementPath)).IsFalse();
            await Assert.That(guard.Entity.Name).IsEqualTo("Ledger");
        }
        await Assert.That(plan.Facts.Any(f => f.Refusal?.Kind == SqlGuardRefusalKind.DateTimeParameterComparison)).IsTrue();
    }

    [Test]
    public async Task RefusedGuard_FactsRequireRowHydrationForReferencedNavigations() {
        var domain = ParseDomain(RefusalFixture);
        var analysis = TestCatalogs.Analyze(domain);
        var plan = analysis.GetSqlGuardPlan(domain)!;

        var guard = plan.Guards.Single(g =>
            g.ActionName == "DateCompare" && g.Refusal?.Kind == SqlGuardRefusalKind.DateTimeParameterComparison);
        await Assert.That(guard.HydrationNavigationPaths).IsNotNull();
        await Assert.That(guard.HydrationNavigationPaths!).Contains("entries");

        var requirement = plan.HydrationRequirements.Single(h =>
            h.ActionName == "DateCompare" && h.SiteKind == SqlGuardSiteKind.ActionPolicy);
        await Assert.That(requirement.NavigationPaths).Contains("entries");
        await Assert.That(requirement.Refusal.Kind).IsEqualTo(SqlGuardRefusalKind.DateTimeParameterComparison);

        var actionPlan = plan.FindActionPlan("Ledger", "DateCompare");
        await Assert.That(actionPlan).IsNotNull();
        await Assert.That(actionPlan!.HydrationRequirements.Any(h => h.NavigationPaths.Contains("entries"))).IsTrue();
        var factRequirement = plan.HydrationRequirements.Single(h =>
            h.ActionName == "DateCompare" && h.SiteKind == SqlGuardSiteKind.AggregateFact);
        await Assert.That(factRequirement.NavigationPaths).Contains("entries");
    }

    [Test]
    public async Task LowerableGuard_HasPredicateAndNoHydrationRequirement() {
        var domain = ParseDomain("""
            domain LowerableGuard
            uses persistence

            Row: entity {
              at: DateTime
            }

            Ledger: entity key(Id) {
              Id: Text unique
              rows: many Row
              Mark: action (eventAt: DateTime)
                require none rows where at == eventAt
              { }
            }
            """);
        var analysis = TestCatalogs.Analyze(domain);
        var plan = analysis.GetSqlGuardPlan(domain)!;
        var guard = plan.Guards.Single(g => g.ActionName == "Mark" && g.SiteKind == SqlGuardSiteKind.ActionPolicy);
        await Assert.That(guard.Refusal).IsNull();
        await Assert.That(guard.Predicate).IsNotNull();
        await Assert.That(guard.HydrationNavigationPaths).Contains("rows");
        await Assert.That(plan.HydrationRequirements.Any(h => h.ActionName == "Mark")).IsFalse();
        var actionPlan = plan.FindActionPlan("Ledger", "Mark")!;
        var body = ((Poly.DomainModeling.Ontology.NoneExpr)guard.Expression).Body;
        await Assert.That(actionPlan.FindTranslation(
            "Row", SqlGuardTranslationKind.Predicate, body)?.Predicate).IsNotNull();
    }

    [Test]
    public async Task EnumEqualityGuard_WithActionParameter_LowersAndKeepsEntityPropertyGuard() {
        var domain = ParseDomain("""
            domain EnumParameterGuard
            uses persistence

            AuthorKind: enum { Human, Bot }
            Other: enum { Bot, Human }

            Ledger: entity key(Id) {
              Id: Text unique
              status: AuthorKind default(Bot)
              Apply(kind: AuthorKind): action
                require kind is Human
                require not (kind is Bot)
              { }
              CheckEntity: action
                require status is Human
                require not (status is Bot)
              { }
            }
            """);
        var analysis = TestCatalogs.Analyze(domain);
        await Assert.That(analysis.Diagnostics.Any(d =>
            d.Severity is DiagnosticSeverity.Warning or DiagnosticSeverity.Error)).IsFalse();
        var plan = analysis.GetSqlGuardPlan(domain);
        await Assert.That(plan).IsNotNull();

        await Assert.That(plan!.Guards.Any(g =>
            g.Refusal?.Kind == SqlGuardRefusalKind.UnknownPropertyOrPolicy)).IsFalse();

        var parameterGuards = plan.Guards
            .Where(g => g.ActionName == "Apply" && g.SiteKind == SqlGuardSiteKind.ActionPolicy)
            .ToList();
        await Assert.That(parameterGuards.Count).IsEqualTo(2);
        var renderer = new CSharpGenerator(analysis);
        foreach (var guard in parameterGuards) {
            await Assert.That(guard.Refusal).IsNull();
            await Assert.That(guard.Predicate).IsNotNull();
        }
        var parameterPredicates = parameterGuards
            .Select(guard => renderer.GenerateExpression(guard.Predicate!))
            .ToList();
        await Assert.That(parameterPredicates).Contains("kind == AuthorKind.Human");
        await Assert.That(parameterPredicates.Any(text => text.Contains("AuthorKind.Bot"))).IsTrue();
        await Assert.That(parameterPredicates.Any(text => text.Contains("Other."))).IsFalse();

        var entityPropertyGuards = plan.Guards
            .Where(g => g.ActionName == "CheckEntity" && g.SiteKind == SqlGuardSiteKind.ActionPolicy)
            .ToList();
        await Assert.That(entityPropertyGuards.Count).IsEqualTo(2);
        foreach (var guard in entityPropertyGuards) {
            await Assert.That(guard.Refusal).IsNull();
            await Assert.That(guard.Predicate).IsNotNull();
        }
        var entityPredicates = entityPropertyGuards
            .Select(guard => renderer.GenerateExpression(guard.Predicate!))
            .ToList();
        await Assert.That(entityPredicates).Contains("x.Status == AuthorKind.Human");
        await Assert.That(entityPredicates.Any(text => text.Contains("AuthorKind.Bot"))).IsTrue();
    }

    [Test]
    public async Task ArithmeticGuards_WithKnownBoundsOrSafeRewrite_TranslateAndKeepRefusals() {
        var domain = ParseDomain("""
            domain ArithmeticGuardSql
            uses persistence

            Entitlement: entity key(Id) {
              Id: Text unique
              limit: Number range(0, )
              used: Number range(0, ) default(0)

              CheckUsage: action (quantity: Number)
                require quantity >= 1
                require used + quantity <= limit
              { }

              UnboundedQuantity: action (quantity: Number)
                require used + quantity <= limit
              { }

              Greater: action (quantity: Number)
                require quantity >= 1
                require used + quantity >= limit
              { }

              StepTo: action (stepFrom: Number, stepTo: Number)
                require stepFrom >= 1
                require stepFrom <= 1000
                require stepTo >= 1
                require stepTo <= 1001
                require stepTo == stepFrom + 1
              { }

              UnboundedStep: action (stepFrom: Number, stepTo: Number)
                require stepTo == stepFrom + 1
              { }

              UnboundedNotEqualStep: action (stepFrom: Number, stepTo: Number)
                require stepTo != stepFrom + 1
              { }

              Compound: action (quantity: Number)
                require quantity >= 1
                require (used + quantity <= limit) or used == 0
              { }

              Flipped: action (quantity: Number)
                require quantity >= 1
                require limit >= used + quantity
              { }

              LateBounds: action (stepFrom: Number, stepTo: Number)
                require stepTo == stepFrom + 1
                require stepFrom >= 1
                require stepFrom <= 1000
                require stepTo >= 1
                require stepTo <= 1001
              { }
            }

            UsageLedger: entity key(Id) {
              Id: Text unique
              total: Number range(0, ) default(0)
              entitlement: Entitlement

              RecordUsage: action (quantity: Number)
                require quantity >= 1
                require total + quantity <= entitlement limit
              { }
            }

            MigrationStep: entity key(Id) {
              Id: Text unique
              fromVersion: Number range(1, )
              toVersion: Number range(2, )

              Advances: policy { toVersion == fromVersion + 1 }
            }
            """);
        var analysis = TestCatalogs.Analyze(domain);
        await Assert.That(analysis.Diagnostics.Any(d =>
            d.Severity is DiagnosticSeverity.Warning or DiagnosticSeverity.Error)).IsFalse();
        var plan = analysis.GetSqlGuardPlan(domain)!;
        var renderer = new CSharpGenerator(analysis);

        SqlGuardGuardPlan Guard(string action, string guardName) =>
            plan.Guards.Single(g => g.ActionName == action && g.GuardName == guardName);
        string Predicate(SqlGuardGuardPlan guard) => renderer.GenerateExpression(guard.Predicate!);

        var checkUsage = Guard("CheckUsage", "(used + quantity) <= limit");
        await Assert.That(checkUsage.Refusal).IsNull();
        await Assert.That(Predicate(checkUsage)).IsEqualTo("x.Used <= x.Limit - quantity");

        var unboundedQuantity = Guard("UnboundedQuantity", "(used + quantity) <= limit");
        await Assert.That(unboundedQuantity.Refusal).IsNull();
        await Assert.That(Predicate(unboundedQuantity)).IsEqualTo("quantity <= x.Limit - x.Used");

        var recordUsage = Guard("RecordUsage", "(total + quantity) <= entitlement limit");
        await Assert.That(recordUsage.Refusal).IsNull();
        await Assert.That(Predicate(recordUsage)).IsEqualTo("x.Total <= x.Entitlement.Limit - quantity");

        var stepTo = Guard("StepTo", "stepTo == (stepFrom + 1)");
        await Assert.That(stepTo.Refusal).IsNull();
        await Assert.That(Predicate(stepTo)).IsEqualTo("stepTo == stepFrom + 1L");

        var flipped = Guard("Flipped", "limit >= (used + quantity)");
        await Assert.That(flipped.Refusal).IsNull();
        await Assert.That(Predicate(flipped)).IsEqualTo("x.Used <= x.Limit - quantity");

        var advances = plan.Policies.Single(p => p.Entity.Name == "MigrationStep" && p.PolicyName == "Advances");
        await Assert.That(advances.Translation.Refusal).IsNull();
        await Assert.That(renderer.GenerateExpression(advances.Translation.Predicate!))
            .IsEqualTo("x.FromVersion == x.ToVersion - 1L");

        foreach (var refused in new[] {
            Guard("Greater", "(used + quantity) >= limit"),
            Guard("UnboundedStep", "stepTo == (stepFrom + 1)"),
            Guard("UnboundedNotEqualStep", "stepTo != (stepFrom + 1)"),
            Guard("LateBounds", "stepTo == (stepFrom + 1)"),
            plan.Guards.Single(g => g.ActionName == "Compound"
                && g.Expression is Poly.DomainModeling.Ontology.Or),
        }) {
            await Assert.That(refused.Refusal?.Kind).IsEqualTo(SqlGuardRefusalKind.ArithmeticOverflow);
            await Assert.That(refused.Predicate).IsNull();
        }
    }

    [Test]
    public async Task ModelOnlySessionWithoutStorage_DoesNotRunGuardSqlPass() {
        var domain = DomainFactory.Create("NoStorage");
        var analysis = DomainSession.Open(domain, TestCatalogs.Blank).Analyze(domain);
        await Assert.That(analysis.Telemetry.Passes.Any(p => p.PassName == GuardSqlPass.Id)).IsFalse();
        await Assert.That(analysis.GetSqlGuardPlan(domain)).IsNull();
    }
}

