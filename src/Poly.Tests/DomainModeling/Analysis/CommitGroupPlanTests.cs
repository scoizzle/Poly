using Poly.Compilation;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// Aggregate-aware commit grouping: producer aggregate root + observable keys, unchanged
/// root-key format, member observables, and cross-aggregate write facts (facts only, no diagnostics).
/// </summary>
public sealed class CommitGroupPlanTests {
    private static (Domain Domain, AnalysisResult Analysis) Analyze(string poly) {
        var parser = new PolyDslParser(poly, TestCatalogs.Core.Authoring);
        var changes = parser.Parse();
        var empty = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, empty).ApplyAndAnalyze(changes);
        if (!result.Succeeded)
            throw new InvalidOperationException("Domain evolution failed: " + string.Join("; ",
                result.Analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
                    .Select(d => $"{d.Code}: {d.Message}")));
        var domain = result.Root!;
        return (domain, TestCatalogs.Analyze(domain));
    }

    private static string Errors(AnalysisResult analysis) =>
        string.Join("; ", analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => $"{d.Code}: {d.Message}"));

    [Test]
    public async Task RootProducer_KeepsInlineKeyAndPublishesCommitGroupPlan() {
        var (domain, analysis) = Analyze("""
            domain Test
            uses persistence

            Run: entity key(Id) {
              Id: Text
              Draft: stage {
                Publish: action { transition to Published }
              }
              Published: stage { }
            }

            Tracker: entity {
              seen: Boolean default(false)
              run: Run optional
              when run Published { assign seen to true }
            }
            """);
        await Assert.That(Errors(analysis)).IsEmpty();

        var entry = analysis.GetMetadata<DomainSubscriptionPlanMetadata>(domain)!.Entries.Single();
        await Assert.That(entry.CommitGroup).IsEqualTo("inline:Test.Run.Published");
        await Assert.That(entry.IsBoundary).IsFalse();

        var plan = analysis.GetMetadata<CommitGroupPlanMetadata>(domain);
        await Assert.That(plan).IsNotNull();
        var group = plan!.CommitGroups.Single(g => g.CommitGroup == "inline:Test.Run.Published");
        await Assert.That(group.ProducerAggregateRoot).IsEqualTo("Run");
        await Assert.That(group.ProducerEntityName).IsEqualTo("Run");
        await Assert.That(group.IsBoundary).IsFalse();
        await Assert.That(group.BoundaryReason).IsNull();
        await Assert.That(group.MemberObservables.Single().ProducerEntityName).IsEqualTo("Run");
        await Assert.That(group.SubscriptionIds).IsEquivalentTo([entry.SubscriptionId]);
        await Assert.That(group.CrossesAggregateBoundary).IsTrue();
        await Assert.That(group.CrossAggregateWrites.Single().TargetEntityName).IsEqualTo("Tracker");
        await Assert.That(group.CrossAggregateWrites.Single().TargetAggregateRoot).IsEqualTo("Tracker");
    }

    [Test]
    public async Task ChildProducersSharingAggregateRoot_ShareRootAndObservableGroupKey() {
        var (domain, analysis) = Analyze("""
            domain Test

            Root: entity key(Id) {
              Id: Text
              firsts: many FirstChild
              seconds: many SecondChild
            }

            FirstChild: entity key(Id) {
              Id: Text
              root: Root
              flag: Boolean default(false)
              Draft: stage {
                Publish: action { transition to Published }
              }
              Published: stage { }
            }

            SecondChild: entity key(Id) {
              Id: Text
              root: Root
              flag: Boolean default(false)
              Draft: stage {
                Publish: action { transition to Published }
              }
              Published: stage { }
              Archived: stage { }
            }

            Watcher: entity {
              first: FirstChild optional
              second: SecondChild optional
              seen: Boolean default(false)
              when first Published { assign seen to true }
              when second Published { assign seen to true }
              when second Archived { assign seen to false }
            }
            """);
        await Assert.That(Errors(analysis)).IsEmpty();

        var aggregate = analysis.GetMetadata<OwnershipAggregateMetadata>(domain)!.Aggregate;
        await Assert.That(aggregate.Entities.Single(e => e.Name == "FirstChild").AggregateParentName).IsEqualTo("Root");
        await Assert.That(aggregate.Entities.Single(e => e.Name == "SecondChild").AggregateParentName).IsEqualTo("Root");

        var entries = analysis.GetMetadata<DomainSubscriptionPlanMetadata>(domain)!.Entries;
        await Assert.That(entries.Count).IsEqualTo(3);
        await Assert.That(entries.Where(e => e.ObservableName == "Published")
            .All(e => e.CommitGroup == "inline:Test.Root.Published")).IsTrue();
        await Assert.That(entries.Single(e => e.ObservableName == "Archived").CommitGroup)
            .IsEqualTo("inline:Test.Root.Archived");

        var plan = analysis.GetMetadata<CommitGroupPlanMetadata>(domain)!;
        var published = plan.CommitGroups.Single(g => g.CommitGroup == "inline:Test.Root.Published");
        await Assert.That(published.ProducerAggregateRoot).IsEqualTo("Root");
        await Assert.That(published.SubscriptionIds.Count).IsEqualTo(2);
        await Assert.That(published.MemberObservables.Select(o => o.ProducerEntityName).ToList())
            .IsEquivalentTo(["FirstChild", "SecondChild"]);
        await Assert.That(published.MemberObservables.All(o => o.ProducerAggregateRoot == "Root")).IsTrue();
        var archived = plan.CommitGroups.Single(g => g.CommitGroup == "inline:Test.Root.Archived");
        await Assert.That(archived.MemberObservables.Single().ProducerEntityName).IsEqualTo("SecondChild");
    }

    [Test]
    public async Task CommitGroup_CrossAggregateBoundary_TrueForSeparateConsumer_FalseForSameAggregateConsumer() {
        var (separateDomain, separateAnalysis) = Analyze("""
            domain Test
            uses persistence

            Run: entity key(Id) {
              Id: Text
              Draft: stage {
                Publish: action { transition to Published }
              }
              Published: stage { }
            }

            Tracker: entity {
              seen: Boolean default(false)
              run: Run optional
              when run Published { assign seen to true }
            }
            """);
        await Assert.That(Errors(separateAnalysis)).IsEmpty();
        var separate = separateAnalysis.GetMetadata<CommitGroupPlanMetadata>(separateDomain)!
            .CommitGroups.Single(g => g.CommitGroup == "inline:Test.Run.Published");
        await Assert.That(separate.CrossesAggregateBoundary).IsTrue();
        await Assert.That(separate.CrossAggregateWrites).IsNotEmpty();

        var (sameDomain, sameAnalysis) = Analyze("""
            domain Test
            uses persistence

            Root: entity key(Id) {
              Id: Text
              children: many Child
              Draft: stage {
                Publish: action { transition to Published }
              }
              Published: stage { }
            }

            Child: entity key(Id) {
              Id: Text
              root: Root
              seen: Boolean default(false)
              when root Published { assign seen to true }
            }
            """);
        await Assert.That(Errors(sameAnalysis)).IsEmpty();
        var aggregate = sameAnalysis.GetMetadata<OwnershipAggregateMetadata>(sameDomain)!.Aggregate;
        await Assert.That(aggregate.Entities.Single(e => e.Name == "Root").IsRoot).IsTrue();
        await Assert.That(aggregate.Entities.Single(e => e.Name == "Child").AggregateParentName).IsEqualTo("Root");

        var same = sameAnalysis.GetMetadata<CommitGroupPlanMetadata>(sameDomain)!
            .CommitGroups.Single(g => g.CommitGroup == "inline:Test.Root.Published");
        await Assert.That(same.CrossesAggregateBoundary).IsFalse();
        await Assert.That(same.CrossAggregateWrites).IsEmpty();
    }

    [Test]
    public async Task ActionWriteFacts_CoverSameAggregateAndCrossAggregateWrites() {
        var (domain, analysis) = Analyze("""
            domain Test

            Root: entity key(Id) {
              Id: Text
              Name: Text default("")
              children: many Child
              child: Child optional
              other: Other optional
              Rename: action { assign Name to "renamed" }
              TouchChild: action { invoke child.Change }
              TouchOther: action { invoke other.Change }
            }

            Child: entity key(Id) {
              Id: Text
              root: Root
              Label: Text default("")
              Change: action { assign Label to "changed" }
            }

            Other: entity key(Id) {
              Id: Text
              Name: Text default("")
              Change: action { assign Name to "changed" }
            }
            """);
        await Assert.That(Errors(analysis)).IsEmpty();

        var aggregate = analysis.GetMetadata<OwnershipAggregateMetadata>(domain)!.Aggregate;
        await Assert.That(aggregate.Entities.Single(e => e.Name == "Root").IsRoot).IsTrue();
        await Assert.That(aggregate.Entities.Single(e => e.Name == "Child").AggregateParentName).IsEqualTo("Root");
        await Assert.That(aggregate.Entities.Single(e => e.Name == "Other").IsRoot).IsTrue();

        var plan = analysis.GetMetadata<CommitGroupPlanMetadata>(domain)!;
        var rename = plan.FindActionWrite("Root", "Rename", null);
        await Assert.That(rename).IsNotNull();
        await Assert.That(rename!.AggregateRoot).IsEqualTo("Root");
        await Assert.That(rename.CrossesAggregateBoundary).IsFalse();
        await Assert.That(rename.Writes.Single().EntityName).IsEqualTo("Root");

        var touchChild = plan.FindActionWrite("Root", "TouchChild", null);
        await Assert.That(touchChild).IsNotNull();
        await Assert.That(touchChild!.CrossesAggregateBoundary).IsFalse();
        await Assert.That(touchChild.Writes.Single().EntityName).IsEqualTo("Child");
        await Assert.That(touchChild.Writes.Single().AggregateRoot).IsEqualTo("Root");

        var touchOther = plan.FindActionWrite("Root", "TouchOther", null);
        await Assert.That(touchOther).IsNotNull();
        await Assert.That(touchOther!.CrossesAggregateBoundary).IsTrue();
        await Assert.That(touchOther.Writes.Single().EntityName).IsEqualTo("Other");
        await Assert.That(touchOther.Writes.Single().AggregateRoot).IsEqualTo("Other");
        await Assert.That(touchOther.Writes.Single().CrossesAggregateBoundary).IsTrue();

        var childChange = plan.FindActionWrite("Child", "Change", null);
        await Assert.That(childChange).IsNotNull();
        await Assert.That(childChange!.AggregateRoot).IsEqualTo("Root");
        await Assert.That(childChange.CrossesAggregateBoundary).IsFalse();
    }
    [Test]
    public async Task CrossVendorBoundary_KeepsBoundaryKeyAndPlanReason() {
        const string producer = """
            domain Producer
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text
              Draft: stage {
                Publish: internal action { transition to Published }
              }
              Published: stage { }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlserver
            uses producer

            Tracker: entity key(Id) {
              Id: Text length(1, 64)
              run: Run optional
              flag: Boolean default(false)
              when run Published { assign flag to true }
            }
            """;
        var result = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Analyze([new WorkspaceDocument("producer.poly", producer), new WorkspaceDocument("consumer.poly", consumer)]);
        await Assert.That(result.Succeeded).IsTrue().Because(
            string.Join("; ", result.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var document = result.Documents.Single(d => Path.GetFileName(d.File) == "consumer.poly");
        var domain = document.Domain!;
        var entry = document.Analysis!.GetMetadata<DomainSubscriptionPlanMetadata>(domain)!.Entries.Single();
        await Assert.That(entry.IsBoundary).IsTrue();
        await Assert.That(entry.CommitGroup).IsEqualTo("boundary:Producer.Run.Published");

        var group = document.Analysis!.GetMetadata<CommitGroupPlanMetadata>(domain)!
            .CommitGroups.Single(g => g.CommitGroup == "boundary:Producer.Run.Published");
        await Assert.That(group.ProducerAggregateRoot).IsEqualTo("Run");
        await Assert.That(group.IsBoundary).IsTrue();
        await Assert.That(group.BoundaryReason).IsNotNull();
        await Assert.That(group.BoundaryReason!).Contains("sqlite").And.Contains("sqlserver");
        await Assert.That(group.CrossesAggregateBoundary).IsFalse();
    }

    [Test]
    public async Task RefParameterCrossDomainInvokes_ReadOnlySkipped_MutatingRecordsProducerTarget() {
        const string producer = """
            domain Producer

            Container: public entity key(Id) {
              Id: Text
              Ready: Boolean
              CheckReady: public action (sliceNameText: Text) { }
              Touch: public action { assign Ready to true }
            }
            """;
        const string consumer = """
            domain Consumer
            uses producer

            Holder: internal entity key(Id) {
              Id: Text
              Flag: Boolean default(false)
              CheckOnly: action (container: ContainerRef) {
                invoke container.CheckReady(sliceNameText: "x")
              }
              Mutate: action (container: ContainerRef) {
                invoke container.Touch
              }
              AssignAndCheck: action (container: ContainerRef) {
                assign Flag to true
                invoke container.CheckReady(sliceNameText: "x")
              }
            }
            """;
        var result = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Analyze([
                new WorkspaceDocument("producer.poly", producer),
                new WorkspaceDocument("consumer.poly", consumer),
            ]);
        await Assert.That(result.Succeeded).IsTrue().Because(
            string.Join("; ", result.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var document = result.Documents.Single(d => Path.GetFileName(d.File) == "consumer.poly");
        var domain = document.Domain!;
        var plan = document.Analysis!.GetMetadata<CommitGroupPlanMetadata>(domain)!;

        var checkOnly = plan.FindActionWrite("Holder", "CheckOnly", null);
        await Assert.That(checkOnly).IsNull();

        var mutate = plan.FindActionWrite("Holder", "Mutate", null);
        await Assert.That(mutate).IsNotNull();
        await Assert.That(mutate!.CrossesAggregateBoundary).IsTrue();
        var mutateWrite = mutate.Writes.Single();
        await Assert.That(mutateWrite.DomainName).IsEqualTo("Producer");
        await Assert.That(mutateWrite.EntityName).IsEqualTo("Container");
        await Assert.That(mutateWrite.AggregateRoot).IsEqualTo("Container");
        await Assert.That(mutateWrite.EffectKind).IsEqualTo("invoke");
        await Assert.That(mutateWrite.CrossesAggregateBoundary).IsTrue();

        var assignAndCheck = plan.FindActionWrite("Holder", "AssignAndCheck", null);
        await Assert.That(assignAndCheck).IsNotNull();
        await Assert.That(assignAndCheck!.CrossesAggregateBoundary).IsFalse();
        var ownWrite = assignAndCheck.Writes.Single();
        await Assert.That(ownWrite.DomainName).IsEqualTo("Consumer");
        await Assert.That(ownWrite.EntityName).IsEqualTo("Holder");
        await Assert.That(ownWrite.AggregateRoot).IsEqualTo("Holder");
        await Assert.That(ownWrite.EffectKind).IsEqualTo("assign");
        await Assert.That(ownWrite.CrossesAggregateBoundary).IsFalse();
    }

}
