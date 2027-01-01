using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// Slice 5: the core ActionReadPlanPass publishes storage-neutral read trees for actions, policies,
/// create routes, subscriptions and cross-domain reads, and filtering by decided/ignored nodes
/// preserves root/iteration structure without re-walking the domain.
/// </summary>
public sealed class ActionReadPlanPassTests {
    private static (Domain Domain, AnalysisResult Analysis) Analyze(string dsl) => EvolvedDomain.FromDsl(dsl);

    [Test]
    public async Task ActionPlan_CarriesRootsParametersAndIteratedNavigationTree() {
        var (domain, analysis) = Analyze("""
            domain ReadTrees
            uses persistence
            Tag: entity { Label: Text }
            Note: entity {
              Body: Text
              Touch: action { assign Body to "y" }
            }
            Order: entity {
              Code: Text unique
              tag: Tag optional
              notes: many Note
              Hot: policy { tag Label is "hot" }
              Go(extra: Tag): action require Hot {
                for n in notes { invoke n.Touch }
              }
            }
            """);
        var order = domain.Types.OfType<Entity>().Single(e => e.Name == "Order");
        var metadata = analysis.RequireActionReadPlan(domain);
        var action = metadata.FindActionPlan(order, "Go");
        await Assert.That(action).IsNotNull();
        await Assert.That(action!.Kind).IsEqualTo(ActionReadPlanKind.Action);
        await Assert.That(string.Join(",", action.Roots.Select(root => root.Name))).IsEqualTo("this,extra");
        await Assert.That(action.Roots[0].Children.Any(node => node.Navigation == "Tag")).IsTrue();
        await Assert.That(action.Roots[0].Children.Any(node => node.Navigation == "Notes" && node.IsCollection)).IsTrue();
        await Assert.That(action.Render()).Contains("Tag");
        await Assert.That(action.Render()).Contains("Notes[loaded]");
        await Assert.That(action.Bindings.Any(binding => binding.Name == "n" && binding.Entity == "Note")).IsTrue();

        var policy = metadata.FindPolicyPlan(order, "Hot");
        await Assert.That(policy).IsNotNull();
        await Assert.That(policy!.Kind).IsEqualTo(ActionReadPlanKind.Policy);
        await Assert.That(policy.Render()).Contains("Tag");

        var filtered = action.Filter(decidedNodes: new HashSet<DomainExpression>(ReferenceEqualityComparer.Instance));
        await Assert.That(filtered.Roots.Count).IsEqualTo(action.Roots.Count);
    }

    [Test]
    public async Task CreatePlan_HasOneRootPerRequiredLink_WithoutUnreferencedChildren() {
        var (domain, analysis) = Analyze("""
            domain CreatePlan
            uses persistence
            Region: entity { Code: Text unique Name: Text }
            Course: entity { Code: Text unique region: Region notes: many Note }
            Note: entity { Text: Text }
            Section: entity { Code: Text unique course: Course }
            """);
        var section = domain.Types.OfType<Entity>().Single(e => e.Name == "Section");
        var metadata = analysis.RequireActionReadPlan(domain);
        var create = metadata.FindCreatePlan(section);
        await Assert.That(create).IsNotNull();
        await Assert.That(create!.Kind).IsEqualTo(ActionReadPlanKind.Create);
        await Assert.That(string.Join(",", create.Roots.Select(root => root.Name))).IsEqualTo("this,course");
        await Assert.That(create.Render()).IsEqualTo("this{}; course{}");
    }

    [Test]
    public async Task CreatePlan_LoadsOnlyNavigationsReferencedByCreateEntryAndStageGuard() {
        var (domain, analysis) = Analyze("""
            domain CreateReadNarrow
            uses persistence
            Region: entity { Code: Text unique Name: Text }
            Zone: entity { Code: Text unique Name: Text }
            Course: entity {
              Code: Text unique
              Count: Number default(0)
              region: owned Region optional
              zone: owned Zone optional
              notes: many Note
              CountNotes: action { assign Count to count notes }
            }
            Note: entity { Text: Text }
            Section: entity {
              Code: Text unique
              Label: Text optional
              course: Course
              NeedsNorth: policy { course zone Name is "North" }
              Open: stage require NeedsNorth {
                entry { assign Label to course region Name }
              }
            }
            """);
        var section = domain.Types.OfType<Entity>().Single(e => e.Name == "Section");
        var create = analysis.RequireActionReadPlan(domain).FindCreatePlan(section);
        await Assert.That(create).IsNotNull();
        await Assert.That(create!.Render()).IsEqualTo("this{}; course{Region, Zone}");
        await Assert.That(create.Render()).DoesNotContain("Notes");
    }

    [Test]
    public async Task CreatePlan_LinkBinder_DoesNotCaptureSameNamedNavigationOnAnotherEntity() {
        var (domain, analysis) = Analyze("""
            domain CreateLinkBinder
            uses persistence
            Region: entity { Code: Text unique Name: Text }
            Course: entity {
              Code: Text unique
              label: Text default("")
              region: Region
              Bump: action { assign label to region Name }
            }
            Section: entity {
              Code: Text unique
              course: Course
              region: Region
              Open: stage { entry { invoke course.Bump } }
            }
            """);
        var section = domain.Types.OfType<Entity>().Single(e => e.Name == "Section");
        var create = analysis.RequireActionReadPlan(domain).FindCreatePlan(section);
        await Assert.That(create).IsNotNull();
        await Assert.That(create!.Render()).IsEqualTo("this{}; course{Region}; region{}");
    }

    [Test]
    public async Task CreatePlan_WorkspaceConstructionInvariant_LoadsNavigationReadByLinkedPolicy() {
        const string dsl = """
            domain WorkspaceCreateRead
            Region: entity key(Id) { Id: Text unique Name: Text }
            Course: entity key(Id) {
              Id: Text unique
              region: Region
              Approved: policy { region Name is "North" }
            }
            Section: entity key(Id) {
              Id: Text unique
              flag: Boolean default(false)
              course: Course
              Guarded: policy { not flag or course Approved }
            }
            """;
        var compiler = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);
        var result = compiler.Analyze([new WorkspaceDocument("workspace.poly", dsl)]);
        await Assert.That(result.Succeeded).IsTrue().Because(
            string.Join("; ", result.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var document = result.Documents.Single(d => Path.GetFileName(d.File) == "workspace.poly");
        var domain = document.Domain!;
        var section = domain.Types.OfType<Entity>().Single(e => e.Name == "Section");
        var create = document.Analysis!.RequireActionReadPlan(domain).FindCreatePlan(section);
        await Assert.That(create).IsNotNull();
        await Assert.That(create!.Render()).IsEqualTo("this{}; course{Region}");
    }

    [Test]
    public async Task SubscriptionPlans_PublishWatcherAndEntryReadTrees() {
        var (domain, analysis) = Analyze("""
            domain SubReads
            uses persistence
            Note: entity { Text: Text }
            Ticket: entity {
              Code: Text unique
              Done: stage { }
            }
            Owner: entity {
              Code: Text unique
              Closed: Number default(0)
              tickets: many Ticket
              notes: many Note
              when tickets Done { assign Closed to Closed + count notes }
            }
            """);
        var metadata = analysis.RequireActionReadPlan(domain);
        var owner = domain.Types.OfType<Entity>().Single(e => e.Name == "Owner");
        var subscription = metadata.FindSubscriptionPlan(owner, "tickets", includeRelationship: true);
        await Assert.That(subscription).IsNotNull();
        await Assert.That(subscription!.Kind).IsEqualTo(ActionReadPlanKind.Subscription);
        await Assert.That(subscription.Render()).Contains("Tickets");
        await Assert.That(subscription.Render()).Contains("Notes");
        var noRelationship = metadata.FindSubscriptionPlan(owner, "tickets", includeRelationship: false);
        await Assert.That(noRelationship).IsNotNull();
        await Assert.That(noRelationship!.Render()).DoesNotContain("Tickets");
        await Assert.That(metadata.SubscriptionEntryPlans.Count).IsGreaterThan(0);
        var entry = metadata.SubscriptionEntryPlans[0];
        await Assert.That(entry.Kind).IsEqualTo(ActionReadPlanKind.SubscriptionEntry);
        await Assert.That(entry.Roots.Any(root => root.Name == "this")).IsTrue();
    }

    [Test]
    public async Task CrossDomainReads_RecordInvokeAndMemberReadFacts() {
        const string producer = """
            domain Authoring
            Proposal: public entity key(Id) {
              Id: Text
              Title: Text
              Noop: public action { }
            }
            """;
        const string consumer = """
            domain Consumer
            uses authoring
            Feed: entity {
              Id: Text
              Link: Proposal optional
              Copy: Text default("")
              Go: action {
                invoke Link.Noop
                assign Copy to Link.Title
              }
            }
            """;
        var compiler = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);
        var result = compiler.Analyze([
            new WorkspaceDocument("producer.poly", producer),
            new WorkspaceDocument("consumer.poly", consumer),
        ]);
        var document = result.Documents.Single(d => Path.GetFileName(d.File) == "consumer.poly");
        await Assert.That(document.Domain).IsNotNull().Because(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        await Assert.That(document.Analysis).IsNotNull();
        var domain = document.Domain!;
        var analysis = document.Analysis!;
        var feed = domain.Types.OfType<Entity>().Single(e => e.Name == "Feed");
        var action = analysis.RequireActionReadPlan(domain).FindActionPlan(feed, "Go");
        await Assert.That(action).IsNotNull();
        await Assert.That(action!.CrossDomainReads.Any(read => read.Kind == ActionReadCrossDomainKind.Invoke
            && read.TargetEntity == "Proposal" && read.ActionName == "Noop")).IsTrue();
        await Assert.That(action.CrossDomainReads.Any(read => read.Kind == ActionReadCrossDomainKind.MemberRead
            && read.TargetEntity == "Proposal")).IsTrue();
    }

    [Test]
    public async Task Merge_KeepsDistinctCrossDomainMemberReadsAndInvokes() {
        const string producer = """
            domain Authoring
            Proposal: public entity key(Id) {
              Id: Text
              Title: Text
              Label: Text
              Noop: public action { }
              Ping: public action { }
            }
            """;
        const string consumer = """
            domain Consumer
            uses authoring
            Feed: entity {
              Id: Text
              Link: Proposal optional
              Copy: Text default("")
              Other: Text default("")
              Go: action {
                invoke Link.Noop
                invoke Link.Ping
                assign Copy to Link.Title
                assign Other to Link.Label
              }
            }
            """;
        var compiler = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);
        var result = compiler.Analyze([
            new WorkspaceDocument("producer.poly", producer),
            new WorkspaceDocument("consumer.poly", consumer),
        ]);
        var document = result.Documents.Single(d => Path.GetFileName(d.File) == "consumer.poly");
        await Assert.That(document.Domain).IsNotNull().Because(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        var domain = document.Domain!;
        var feed = domain.Types.OfType<Entity>().Single(e => e.Name == "Feed");
        var plan = document.Analysis!.RequireActionReadPlan(domain).FindActionPlan(feed, "Go");
        await Assert.That(plan).IsNotNull();
        await Assert.That(plan!.CrossDomainReads.Count).IsEqualTo(4);

        var merged = ActionReadPlan.Merge(ActionReadPlanKind.Action, plan.Entity, plan.Name, [plan]);

        await Assert.That(merged.CrossDomainReads.Count).IsEqualTo(4);
        await Assert.That(merged.CrossDomainReads.Count(read => read.Kind == ActionReadCrossDomainKind.MemberRead)).IsEqualTo(2);
        await Assert.That(merged.CrossDomainReads.Count(read => read.Kind == ActionReadCrossDomainKind.Invoke)).IsEqualTo(2);
    }

    [Test]
    public async Task CoreAnalysis_DomainWithoutPersistence_StillPublishesReadPlans() {
        var domain = DomainFactory.Create("NoStorageRead");
        var analysis = DomainSession.Open(domain, TestCatalogs.Blank).Analyze(domain);
        await Assert.That(analysis.GetActionReadPlan(domain)).IsNotNull();
    }
}