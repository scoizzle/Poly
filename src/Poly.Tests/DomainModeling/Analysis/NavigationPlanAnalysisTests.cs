using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.Extensions.Dsl;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// Navigation plan classification reads authored domain logic only: parent-only, child-only,
/// both and neither, from policies, action guards, effect conditions, stage hooks, subscriptions
/// and entity-reference parameter reads. Handler includes/DTO/create/attach plumbing is not counted.
/// </summary>
public sealed class NavigationPlanAnalysisTests {
    private static NavigationPlanMetadata Plan(string dsl) {
        var (_, analysis) = EvolvedDomain.FromDsl(dsl);
        return analysis.GetModuleMetadata<NavigationPlanMetadata>()
            ?? throw new InvalidOperationException("NavigationPlanMetadata was not published.");
    }

    private static NavigationPlanMetadata PlanEvenWithErrors(string dsl) {
        var changes = new PolyDslParser(dsl).Parse();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(changes);
        return result.Analysis.GetModuleMetadata<NavigationPlanMetadata>()
            ?? throw new InvalidOperationException("NavigationPlanMetadata was not published.");
    }

    [Test]
    public async Task Classification_FourReadShapes() {
        var plan = Plan("""
            domain Shapes

            ParentOnlyOwner: entity {
              Name: Text default("")
              children: many ParentOnlyChild
              HasChildren: policy { count children >= 0 }
            }
            ParentOnlyChild: entity {
              Name: Text default("")
              owner: ParentOnlyOwner
            }

            ChildOnlyOwner: entity {
              Name: Text default("")
              children: many ChildOnlyChild
            }
            ChildOnlyChild: entity {
              Name: Text default("")
              owner: ChildOnlyOwner
              OwnerNamed: policy { owner Name == "" }
            }

            BothOwner: entity {
              Name: Text default("")
              children: many BothChild
              HasChildren: policy { count children >= 0 }
            }
            BothChild: entity {
              Name: Text default("")
              owner: BothOwner
              OwnerNamed: policy { owner Name == "" }
            }

            NeitherOwner: entity {
              Name: Text default("")
              children: many NeitherChild
            }
            NeitherChild: entity {
              Name: Text default("")
              owner: NeitherOwner
            }
            """);

        await Assert.That(plan.IsUsed("ParentOnlyOwner", "children")).IsTrue();
        await Assert.That(plan.IsUsed("ParentOnlyChild", "owner")).IsFalse();
        await Assert.That(plan.IsUsed("ChildOnlyOwner", "children")).IsFalse();
        await Assert.That(plan.IsUsed("ChildOnlyChild", "owner")).IsTrue();
        await Assert.That(plan.IsUsed("BothOwner", "children")).IsTrue();
        await Assert.That(plan.IsUsed("BothChild", "owner")).IsTrue();
        await Assert.That(plan.IsUsed("NeitherOwner", "children")).IsFalse();
        await Assert.That(plan.IsUsed("NeitherChild", "owner")).IsFalse();
    }

    [Test]
    public async Task Classification_ActionGuardAndEffectConditionAndPostconditionRead() {
        var plan = Plan("""
            domain Effects

            Guarded: entity {
              Name: Text default("")
              child: GuardChild
              Check: action require child Name != "" { }
            }
            GuardChild: entity {
              Name: Text default("")
              owner: Guarded optional
            }

            Conditional: entity {
              Name: Text default("")
              child: ConditionChild
              Run: action {
                if (child Name == "x") { assign Name to "y" }
              }
            }
            ConditionChild: entity {
              Name: Text default("")
              owner: Conditional optional
            }

            StageHooked: entity {
              Name: Text default("")
              child: HookChild
              Draft: stage {
                entry { assign Name to child Name }
              }
            }
            HookChild: entity {
              Name: Text default("")
              owner: StageHooked optional
            }

            StagePolicied: entity {
              Name: Text default("")
              child: PolicyChild
              ChildNamed: policy { child Name != "" }
              Active: stage require ChildNamed { }
            }
            PolicyChild: entity {
              Name: Text default("")
              owner: StagePolicied optional
            }
            """);

        await Assert.That(plan.IsUsed("Guarded", "child")).IsTrue();
        await Assert.That(plan.IsUsed("GuardChild", "owner")).IsFalse();
        await Assert.That(plan.IsUsed("Conditional", "child")).IsTrue();
        await Assert.That(plan.IsUsed("ConditionChild", "owner")).IsFalse();
        await Assert.That(plan.IsUsed("StageHooked", "child")).IsTrue();
        await Assert.That(plan.IsUsed("HookChild", "owner")).IsFalse();
        await Assert.That(plan.IsUsed("StagePolicied", "child")).IsTrue();
        await Assert.That(plan.IsUsed("PolicyChild", "owner")).IsFalse();
    }

    [Test]
    public async Task Classification_EntityReferenceParameterReadCountsChildToParent() {
        var plan = Plan("""
            domain Params

            Tenant: entity {
              Name: Text default("")
              entitlements: many Entitlement
              Open: action (entitlementRef: Entitlement)
                require entitlementRef tenant Name == Name
              { }
            }
            Entitlement: entity {
              tenant: Tenant
            }
            """);

        await Assert.That(plan.IsUsed("Entitlement", "tenant")).IsTrue();
        await Assert.That(plan.IsUsed("Tenant", "entitlements")).IsFalse();
    }

    [Test]
    public async Task Classification_SubscriptionReadCountsWatcherNavigationAndPeer() {
        var plan = Plan("""
            domain Subs

            Ticket: entity {
              Open: stage { }
              Done: stage { }
            }
            Watcher: entity {
              Note: Text default("")
              watched: many Ticket
              when watched Done as ticket {
                assign Note to "done"
              }
            }
            """);

        await Assert.That(plan.IsUsed("Watcher", "watched")).IsTrue();
        await Assert.That(plan.Find("Ticket", "Open")).IsNull();
    }

    [Test]
    public async Task Classification_GeneratedPlumbingOnly_IsUnused() {
        var plan = Plan("""
            domain Plumbing

            Parent: entity {
              Name: Text default("")
              children: many Child
              Add: action { }
            }
            Child: entity {
              Name: Text default("")
              parent: Parent
            }
            """);

        await Assert.That(plan.IsUsed("Parent", "children")).IsFalse();
        await Assert.That(plan.IsUsed("Child", "parent")).IsFalse();
        await Assert.That(plan.IsEmitted("Parent", "children")).IsFalse();
        await Assert.That(plan.IsWriteOnly("Child", "parent")).IsTrue();
        await Assert.That(plan.IsEmitted("Child", "parent")).IsTrue();
        await Assert.That(plan.IsWriteOnly("Parent", "children")).IsFalse();
    }

    [Test]
    public async Task Classification_CreateInWriteKeepsOnlyInternalWriteOnlyMembers() {
        var plan = Plan("""
            domain Writes

            Owner: entity {
              Name: Text default("")
              children: many Child
              Add: action (name: Text) {
                create in children { Name: name }
              }
            }
            Child: entity {
              Name: Text default("")
              owner: Owner
            }
            """);

        await Assert.That(plan.IsUsed("Owner", "children")).IsFalse();
        await Assert.That(plan.IsWriteOnly("Owner", "children")).IsTrue();
        await Assert.That(plan.IsEmitted("Owner", "children")).IsTrue();
        await Assert.That(plan.IsWriteOnly("Child", "owner")).IsFalse();
        await Assert.That(plan.IsEmitted("Child", "owner")).IsFalse();
    }

    [Test]
    public async Task Classification_NestedRelationshipReads_PolicyGuardAndEffect() {
        var plan = Plan("""
            domain NestedReads

            PRoot: entity {
              Name: Text default("")
              mids: many PMid
            }
            PMid: entity {
              Name: Text default("")
              root: PRoot
              leaves: many PLeaf
            }
            PLeaf: entity {
              Name: Text default("")
              mid: PMid
              DeepNamed: policy { mid root Name == "r" }
            }

            GRoot: entity {
              Name: Text default("")
              mids: many GMid
            }
            GMid: entity {
              Name: Text default("")
              root: GRoot
              leaves: many GLeaf
            }
            GLeaf: entity {
              Name: Text default("")
              mid: GMid
              Check: action require mid root Name != "" { }
            }

            ERoot: entity {
              Name: Text default("")
              mids: many EMid
            }
            EMid: entity {
              Name: Text default("")
              root: ERoot
              leaves: many ELeaf
            }
            ELeaf: entity {
              Name: Text default("")
              mid: EMid
              Run: action { if (mid root Name == "x") { assign Name to "y" } }
            }
            """);

        await Assert.That(plan.IsUsed("PLeaf", "mid")).IsTrue();
        await Assert.That(plan.IsUsed("PMid", "root")).IsTrue();
        await Assert.That(plan.IsUsed("PMid", "leaves")).IsFalse();
        await Assert.That(plan.IsUsed("PRoot", "mids")).IsFalse();
        await Assert.That(plan.IsUsed("GLeaf", "mid")).IsTrue();
        await Assert.That(plan.IsUsed("GMid", "root")).IsTrue();
        await Assert.That(plan.IsUsed("GMid", "leaves")).IsFalse();
        await Assert.That(plan.IsUsed("GRoot", "mids")).IsFalse();
        await Assert.That(plan.IsUsed("ELeaf", "mid")).IsTrue();
        await Assert.That(plan.IsUsed("EMid", "root")).IsTrue();
        await Assert.That(plan.IsUsed("EMid", "leaves")).IsFalse();
        await Assert.That(plan.IsUsed("ERoot", "mids")).IsFalse();
    }

    [Test]
    public async Task Classification_CompoundOrNotPolicyThroughPolicyAndMatchRead() {
        var plan = Plan("""
            domain Compound

            Owner: entity {
              Name: Text default("")
              child: CompChild
              NamedChild: policy { child Name == "x" }
              Complete: policy { (NamedChild and not (Name == "y")) or child Name == "z" }
              InlineGuard: action require not (child Name == "") and (Name != "q" or child Name == "w") { }
              Pick: action (n: Number) {
                assign Name to match { n > 0 -> child Name, else -> Name }
              }
            }
            CompChild: entity {
              Name: Text default("")
              owner: Owner optional
            }
            """);

        await Assert.That(plan.IsUsed("Owner", "child")).IsTrue();
        await Assert.That(plan.IsUsed("CompChild", "owner")).IsFalse();
    }

    [Test]
    public async Task Classification_WhereFilteredAggregatesAndSumReadTargetAndPredicateNavigations() {
        var plan = Plan("""
            domain Aggregates

            AGBucket: entity {
              Name: Text default("")
              items: many AGItem
              AnyTagged: policy { any items where tag Name == "ok" }
              AllTagged: policy { all items where tag Name != "" }
              NoneBad: policy { none items where CountBad }
              CountTagged: policy { (count items where tag Name == "ok") > 0 }
            }
            AGItem: entity {
              Name: Text default("")
              Amount: Number default(0)
              bucket: AGBucket
              tag: AGTag
              CountBad: policy { tag Name == "bad" }
            }
            AGTag: entity {
              Name: Text default("")
              items: many AGItem via tag
            }

            SumBucket: entity {
              Name: Text default("")
              items: many SumItem
              Total: policy { sum items Amount >= 0 }
            }
            SumItem: entity {
              Amount: Number default(0)
              bucket: SumBucket
            }

            OwnedBucket: entity {
              Name: Text default("")
              parts: many owned OwnedPart
              AnyNamed: policy { any parts where Name == "x" }
              AnyDetailed: policy { any parts where detail Name == "d" }
            }
            OwnedPart: entity {
              Name: Text default("")
              bucket: OwnedBucket
              detail: OwnedDetail
            }
            OwnedDetail: entity {
              Name: Text default("")
              parts: many OwnedPart via detail
            }
            """);

        await Assert.That(plan.IsUsed("AGBucket", "items")).IsTrue();
        await Assert.That(plan.IsUsed("AGItem", "tag")).IsTrue();
        await Assert.That(plan.IsUsed("SumBucket", "items")).IsTrue();
        await Assert.That(plan.IsUsed("SumItem", "bucket")).IsFalse();
        await Assert.That(plan.IsUsed("OwnedBucket", "parts")).IsTrue();
        await Assert.That(plan.IsUsed("OwnedPart", "bucket")).IsFalse();
        await Assert.That(plan.IsUsed("OwnedPart", "detail")).IsTrue();
        await Assert.That(plan.IsUsed("OwnedDetail", "parts")).IsFalse();
    }

    [Test]
    public async Task Classification_StagePoliciesAndHooksAndActionGuardsAndEntityReferenceParameters() {
        var plan = Plan("""
            domain StageReads

            Doc: entity {
              Name: Text default("")
              child: StageChild
              ChildNamed: policy { child Name != "" }
              Open: stage require ChildNamed {
                entry { assign Name to child Name }
                exit { assign Name to "bye" }
                Touch: action require child Name != "" {
                  if (child Name == "x") { assign Name to "y" }
                }
              }
              Closed: stage { }
            }
            StageChild: entity {
              Name: Text default("")
              owner: Doc optional
            }

            Tenant: entity {
              Name: Text default("")
              entitlements: many Entitlement
            }
            Entitlement: entity {
              tenant: Tenant
              Open: stage {
                Use: action (ref: Entitlement) require ref tenant Name != "" { }
              }
            }
            """);

        await Assert.That(plan.IsUsed("Doc", "child")).IsTrue();
        await Assert.That(plan.IsUsed("StageChild", "owner")).IsFalse();
        await Assert.That(plan.IsUsed("Entitlement", "tenant")).IsTrue();
        await Assert.That(plan.IsUsed("Tenant", "entitlements")).IsFalse();
    }

    [Test]
    public async Task Classification_SubscriptionPeerBindingAndInverseNoTrackingRead() {
        var plan = Plan("""
            domain SubscriptionReads

            Source: entity {
              Label: Text default("")
              watchers: many Watcher via source
            }
            Ticket: entity {
              Name: Text default("")
              watchers: many Watcher via watched
              Open: stage { }
              Done: stage { Finish: action { transition to Done } }
            }
            Watcher: entity {
              Note: Text default("")
              source: Source
              watched: many Ticket via watchers
              Watching: stage {
                when watched Done as ticket {
                  if (ticket Name == "x") { assign Note to source Label }
                }
              }
            }
            """);

        await Assert.That(plan.IsUsed("Watcher", "watched")).IsTrue();
        await Assert.That(plan.IsUsed("Ticket", "watchers")).IsTrue();
        await Assert.That(plan.IsUsed("Watcher", "source")).IsTrue();
        await Assert.That(plan.IsUsed("Source", "watchers")).IsFalse();
    }

    [Test]
    public async Task Classification_ForEachWhereAndBodyBinderReadsTargetNavigations() {
        var plan = Plan("""
            domain LoopReads

            WhereLoop: entity {
              Name: Text default("")
              items: many WhereItem
              Sweep: action {
                for i in items where i owner Name == "x" { assign Name to "done" }
              }
            }
            WhereItem: entity {
              Name: Text default("")
              bucket: WhereLoop
              owner: WhereOwner
            }
            WhereOwner: entity {
              Name: Text default("")
              items: many WhereItem via owner
            }

            BodyLoop: entity {
              Name: Text default("")
              items: many BodyItem
              Sweep: action {
                for i in items {
                  if (i owner Name == "y") { assign Name to i tag Name }
                }
              }
            }
            BodyItem: entity {
              Name: Text default("")
              bucket: BodyLoop
              owner: BodyOwner
              tag: BodyTag
            }
            BodyOwner: entity {
              Name: Text default("")
              items: many BodyItem via owner
            }
            BodyTag: entity {
              Name: Text default("")
              items: many BodyItem via tag
            }
            """);

        await Assert.That(plan.IsUsed("WhereLoop", "items")).IsTrue();
        await Assert.That(plan.IsUsed("WhereItem", "owner")).IsTrue();
        await Assert.That(plan.IsUsed("WhereOwner", "items")).IsFalse();
        await Assert.That(plan.IsUsed("BodyLoop", "items")).IsTrue();
        await Assert.That(plan.IsUsed("BodyItem", "owner")).IsTrue();
        await Assert.That(plan.IsUsed("BodyItem", "tag")).IsTrue();
    }

    [Test]
    public async Task Classification_ForEachInvokeAndBinderInvokeReadBindingNavigations() {
        var plan = Plan("""
            domain InvokeReads

            FanTag: entity {
              Name: Text default("")
              items: many FanItem via tags
            }
            Fan: entity {
              Name: Text default("")
              items: many FanItem
              Sweep: action {
                for items as i where i Active invoke i.Mark(amount: i Weight)
              }
            }
            FanItem: entity {
              Name: Text default("")
              Weight: Number default(0)
              bucket: Fan
              tags: many FanTag
              Active: policy { any tags where Name != "" }
              Mark: action (amount: Number) { assign Name to "x" }
            }

            BinderCaller: entity {
              Name: Text default("")
              items: many BinderItem
              other: BinderOther
              Run: action {
                for i in items { invoke i.Touch(amount: other Weight) }
              }
            }
            BinderItem: entity {
              Name: Text default("")
              bucket: BinderCaller
              Touch: action (amount: Number) { assign Name to "x" }
            }
            BinderOther: entity {
              Weight: Number default(0)
              callers: many BinderCaller via other
            }
            """);

        await Assert.That(plan.IsUsed("Fan", "items")).IsTrue();
        await Assert.That(plan.IsUsed("FanItem", "tags")).IsTrue();
        await Assert.That(plan.IsUsed("BinderCaller", "items")).IsTrue();
        await Assert.That(plan.IsUsed("BinderCaller", "other")).IsTrue();
        await Assert.That(plan.IsUsed("BinderOther", "callers")).IsFalse();
    }

    [Test]
    public async Task Classification_InvokeTargetRelationshipAndParameterBindingAndCreateInitializerReads() {
        var plan = Plan("""
            domain EffectReads

            AmountSource: entity {
              Weight: Number default(0)
              invokers: many Invoker via other
            }
            Invoked: entity {
              Name: Text default("")
              owner: Invoker optional
              Touch: action (amount: Number) { assign Name to "x" }
            }
            Invoker: entity {
              Name: Text default("")
              child: Invoked
              other: AmountSource
              Run: action { invoke child.Touch(amount: other Weight) }
            }

            Creator: entity {
              Name: Text default("")
              source: CreatorSource
              Make: action { create InitChild { Name: source Label } }
            }
            CreatorSource: entity {
              Label: Text default("")
              creators: many Creator via source
            }
            InitChild: entity {
              Name: Text
            }
            """);

        await Assert.That(plan.IsUsed("Invoker", "child")).IsTrue();
        await Assert.That(plan.IsUsed("Invoker", "other")).IsTrue();
        await Assert.That(plan.IsUsed("Invoked", "owner")).IsFalse();
        await Assert.That(plan.IsUsed("Creator", "source")).IsTrue();
        await Assert.That(plan.IsUsed("CreatorSource", "creators")).IsFalse();
    }

    [Test]
    public async Task Classification_LinkAndUnlinkRelationshipWritesAndTargetReads() {
        var plan = PlanEvenWithErrors("""
            domain LinkReads

            LinkOwner: entity {
              Name: Text default("")
              active: many LinkTask
              backlog: many LinkTask
              queue: many LinkTask
              source: LinkSource
              Move: action {
                for t in queue {
                  link active to source
                  unlink backlog from source
                }
              }
            }
            LinkTask: entity {
              Name: Text default("")
            }
            LinkSource: entity {
              Name: Text default("")
              owners: many LinkOwner via source
            }
            """);

        await Assert.That(plan.IsUsed("LinkOwner", "active")).IsFalse();
        await Assert.That(plan.IsUsed("LinkOwner", "backlog")).IsFalse();
        await Assert.That(plan.IsUsed("LinkOwner", "queue")).IsTrue();
        await Assert.That(plan.IsUsed("LinkOwner", "source")).IsTrue();
        await Assert.That(plan.IsWriteOnly("LinkOwner", "active")).IsTrue();
        await Assert.That(plan.IsWriteOnly("LinkOwner", "backlog")).IsTrue();
    }

    [Test]
    public async Task Classification_GeneratedCreateAndAttachPlumbing_DoesNotCountAsRead() {
        var plan = Plan("""
            domain PlumbingMore
            uses persistence

            Parent: entity key(Id) {
              Id: Text unique prefixed("par_")
              Name: Text default("")
              children: many Child
              Add: action (name: Text) -> Child {
                create in children { Name: name }
              }
              AddDetached: action (name: Text) -> Child {
                create Child { Name: name }
              }
            }
            Child: entity key(Id) {
              Id: Text unique prefixed("ch_")
              Name: Text
              parent: Parent optional
            }
            """);

        await Assert.That(plan.IsUsed("Parent", "children")).IsFalse();
        await Assert.That(plan.IsUsed("Child", "parent")).IsFalse();
        await Assert.That(plan.IsWriteOnly("Parent", "children")).IsTrue();
        await Assert.That(plan.IsWriteOnly("Child", "parent")).IsFalse();
    }

    [Test]
    public async Task Classification_CoverageReportCompleteHasNoProblemsReadsProblemsWithoutDummyPolicy() {
        var plan = Plan("""
            domain Coverage
            uses persistence

            CoverageReport: entity key(Id) {
              Id: Text unique prefixed("crep_")
              revision: Number range(1, )
              isComplete: Boolean default(false)
              problems: many CoverageProblem
              entries: many CoverageEntry
              CompleteHasNoProblems: policy { not isComplete or count problems == 0 }
              CompleteHasNoUnaccounted: policy { not isComplete or count entries where state == "Unmapped" == 0 }
              MarkComplete: action require CompleteHasNoUnaccounted { assign isComplete to true }
              AddProblem: action (kind: Text) -> CoverageProblem {
                create in problems { kind: kind }
              }
            }

            CoverageProblem: entity key(Id) {
              Id: Text unique prefixed("cprob_")
              kind: Text
              report: CoverageReport
              ReportRef: policy { report revision > 0 }
            }

            CoverageEntry: entity key(Id) {
              Id: Text unique prefixed("cent_")
              state: Text default("Mapped")
              report: CoverageReport
            }
            """);

        await Assert.That(plan.IsUsed("CoverageReport", "problems")).IsTrue();
        await Assert.That(plan.IsUsed("CoverageReport", "entries")).IsTrue();
        await Assert.That(plan.IsUsed("CoverageProblem", "report")).IsTrue();
        await Assert.That(plan.IsUsed("CoverageEntry", "report")).IsFalse();
    }
}
