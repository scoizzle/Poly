using Poly.DomainModeling;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// Replacement for the removed event-version collision coverage: producer entities that dispatch
/// subscriptions persist a per-transition version in a private field/column. The defaults are
/// <c>_subscriptionVersion</c>/<c>SubscriptionVersion</c>; declared or generated names that
/// collide keep their own column/field while the internal one takes a deterministic suffix.
/// </summary>
public sealed class SubscriptionVersionNamesTests {
    private static Entity ParseEntity(string source) {
        var session = TestCatalogs.Core.Authoring;
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(new PolyDslParser(source, session).Parse(), session: session);
        if (!result.Succeeded)
            throw new InvalidOperationException(result.FailureSummary ?? "parse failed");
        return result.Root!.Types.OfType<Entity>().Single(entity => entity.Name == "Run");
    }

    [Test]
    public async Task Defaults_AreUnderscoreSubscriptionVersionAndSubscriptionVersion() {
        var run = ParseEntity("""
            domain D
            Run: entity key(Id) {
              Id: Text
              Publish: action { }
            }
            """);

        await Assert.That(SubscriptionVersionNames.FieldName(run)).IsEqualTo("_subscriptionVersion");
        await Assert.That(SubscriptionVersionNames.ColumnName(["Id", "Publish"])).IsEqualTo("SubscriptionVersion");
    }

    [Test]
    public async Task UserSubscriptionVersionProperty_KeepsItsColumn_InternalColumnUsesSuffix() {
        var run = ParseEntity("""
            domain D
            Run: entity key(Id) {
              Id: Text
              SubscriptionVersion: Number default(7)
              Publish: action { }
            }
            """);

        await Assert.That(SubscriptionVersionNames.ColumnName(["Id", "SubscriptionVersion"]))
            .IsEqualTo("SubscriptionVersion2");
        await Assert.That(SubscriptionVersionNames.FieldName(run)).IsEqualTo("_subscriptionVersion");
    }

    [Test]
    public async Task UserLowercaseSubscriptionVersionProperty_IsCaseInsensitiveColumnCollision() {
        var run = ParseEntity("""
            domain D
            Run: entity key(Id) {
              Id: Text
              subscriptionVersion: Number default(7)
              Publish: action { }
            }
            """);

        await Assert.That(SubscriptionVersionNames.ColumnName(["Id", "subscriptionVersion"]))
            .IsEqualTo("SubscriptionVersion2");
    }

    [Test]
    public async Task UserUnderscoreSubscriptionVersionProperty_SuffixesField_ButColumnStaysDefault() {
        var run = ParseEntity("""
            domain D
            Run: entity key(Id) {
              Id: Text
              _subscriptionVersion: Number default(7)
              Publish: action { }
            }
            """);

        await Assert.That(SubscriptionVersionNames.FieldName(run)).IsEqualTo("_subscriptionVersion2");
        await Assert.That(SubscriptionVersionNames.ColumnName(["Id", "_subscriptionVersion"]))
            .IsEqualTo("SubscriptionVersion");
    }

    [Test]
    public async Task NavigationWhoseBackingFieldCollides_SuffixesInternalField() {
        var run = ParseEntity("""
            domain D
            Run: entity key(Id) {
              Id: Text
              SubscriptionVersion: many Note
              Publish: action { }
            }
            Note: entity { text: Text default("") }
            """);

        await Assert.That(SubscriptionVersionNames.FieldName(run)).IsEqualTo("_subscriptionVersion2");
    }

    [Test]
    public async Task MultipleCollisions_ChooseTheNextFreeSuffix() {
        await Assert.That(SubscriptionVersionNames.ColumnName([
            "SubscriptionVersion", "SubscriptionVersion2",
        ])).IsEqualTo("SubscriptionVersion3");
    }
}
