using Poly.DomainModeling.Analysis;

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
}
