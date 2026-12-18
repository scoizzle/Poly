using Poly.DomainModeling;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;

namespace Poly.Tests.DomainModeling.Evolution;

/// <summary>
/// Tests that prove the analysis gate + immutability rollback semantics.
/// These are the behavioral tests that gate M2 correctness.
/// </summary>
public class EvolutionRollbackTests {
    [Test]
    public async Task SuccessfulApply_ReturnsNewRoot_OriginalUnchanged() {
        var original = DomainFactory.Create("Test");
        var result = new DomainEvolution(TestCatalogs.Core, original).Evolve()
            .AddEntity("Order")
            .Apply();

        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(result.WasRolledBack).IsFalse();
        await Assert.That(result.Root).IsNotSameReferenceAs(original);

        // Original domain has no changes
        var entities = original.Types.OfType<Entity>().ToList();
        await Assert.That(entities).IsEmpty();
    }

    [Test]
    public async Task FailedApply_DuplicateEntity_WasRolledBack_AndDiagnosticsPopulated() {
        var original = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Order"));

        // Try to add a duplicate entity name
        var result = new DomainEvolution(TestCatalogs.Core, original).Evolve()
            .AddEntity("Order")
            .Apply();

        await Assert.That(result.WasRolledBack).IsTrue();
        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Analysis.HasErrors).IsTrue();
        await Assert.That(result.FailureSummary).IsNotNull();
        await Assert.That(result.FailureSummary!.Contains("Order")).IsTrue();
    }

    [Test]
    public async Task FailedApply_OriginalDomainIdentityPreserved() {
        var original = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Order"));

        var originalId = original.Id;
        var originalTypeCount = original.Types.Count;

        var result = new DomainEvolution(TestCatalogs.Core, original).Evolve()
            .AddEntity("Order") // duplicate
            .Apply();

        await Assert.That(result.WasRolledBack).IsTrue();
        // The returned root should be the same immutable instance
        await Assert.That(result.Root).IsSameReferenceAs(original);
        await Assert.That(result.Root.Id).IsEqualTo(originalId);
        await Assert.That(result.Root.Types.Count).IsEqualTo(originalTypeCount);
    }

    [Test]
    public async Task BatchApply_Atomicity_PartialFailure_RollsBackEntireBatch() {
        // Batch: valid entity + invalid duplicate + valid property
        var original = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Order"));

        var result = new DomainEvolution(TestCatalogs.Core, original).ApplyAndAnalyze([
            new AddEntityChange("Customer", []),               // valid
            new AddEntityChange("Order", []),                  // duplicate → error
            new AddPropertyToEntityChange("Customer",
                new Property("Name", new DomainTypeReference("Text"), [])), // would be valid
        ]);

        // The entire batch must be rolled back
        await Assert.That(result.WasRolledBack).IsTrue();
        await Assert.That(result.Root).IsSameReferenceAs(original);

        // Customer should NOT exist in original
        var customers = original.Types.OfType<Entity>().Where(e => e.Name == "Customer").ToList();
        await Assert.That(customers).IsEmpty();
    }

    [Test]
    public async Task SuccessTrace_ContainsStepDescriptions() {
        var original = DomainFactory.Create("Test");

        var result = new DomainEvolution(TestCatalogs.Core, original).Evolve()
            .AddEntity("Order")
            .AddEntity("Customer")
            .Apply();

        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(result.Trace.Steps.Count).IsEqualTo(2);
        await Assert.That(result.Trace.Steps[0].ChangeDescription).Contains("Order");
        await Assert.That(result.Trace.Steps[1].ChangeDescription).Contains("Customer");
        await Assert.That(result.Trace.RolledBack).IsFalse();
        await Assert.That(result.Trace.ErrorCount).IsEqualTo(0);
    }

    [Test]
    public async Task FailureTrace_HasRolledBackFlagAndErrors() {
        var original = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Order"));

        var result = new DomainEvolution(TestCatalogs.Core, original).Evolve()
            .AddEntity("Order") // duplicate
            .AddStage("Order", "Draft")
            .Apply();

        await Assert.That(result.WasRolledBack).IsTrue();
        await Assert.That(result.Trace.RolledBack).IsTrue();
        await Assert.That(result.Trace.ErrorCount).IsGreaterThan(0);
        // Steps still describe all attempted changes
        await Assert.That(result.Trace.Steps.Count).IsEqualTo(2);
    }

    [Test]
    public async Task MultiStepEvolution_SequentialSuccesses() {
        var domain = DomainFactory.Create("Test");

        // Step 1
        var r1 = new DomainEvolution(TestCatalogs.Core, domain).Evolve()
            .AddEntity("Order")
            .Apply();
        await Assert.That(r1.Succeeded).IsTrue();

        // Step 2 — evolve from step 1's root
        var r2 = new DomainEvolution(TestCatalogs.Core, r1.Root).Evolve()
            .AddPropertyToEntity("Order", new Property("Status", new DomainTypeReference("Text"), []))
            .AddStage("Order", "Draft")
            .Apply();
        await Assert.That(r2.Succeeded).IsTrue();

        // Step 3 — add action
        var r3 = new DomainEvolution(TestCatalogs.Core, r2.Root).Evolve()
            .AddAction("Order", "Submit")
            .Apply();
        await Assert.That(r3.Succeeded).IsTrue();

        // Final entity should have everything
        var order = r3.Root.Types.OfType<Entity>().Single();
        await Assert.That(order.Properties.Count).IsEqualTo(1);
        await Assert.That(order.Stages.Count).IsEqualTo(1);
        await Assert.That(order.Actions.Count).IsEqualTo(1);
    }

    [Test]
    public async Task RollbackThenSuccess_DoesNotCorrupt() {
        var domain = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Order"));

        // First attempt: fails
        var r1 = new DomainEvolution(TestCatalogs.Core, domain).Evolve()
            .AddEntity("Order") // duplicate
            .Apply();
        await Assert.That(r1.WasRolledBack).IsTrue();

        // Second attempt: succeeds
        var r2 = new DomainEvolution(TestCatalogs.Core, r1.Root).Evolve()
            .AddStage("Order", "Draft")
            .Apply();
        await Assert.That(r2.Succeeded).IsTrue();

        var order = r2.Root.Types.OfType<Entity>().Single();
        await Assert.That(order.Stages.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Apply_EmptyChangeList_ReturnsIdentityResult() {
        var domain = DomainFactory.Create("Test");
        var result = new DomainEvolution(TestCatalogs.Core, domain).ApplyAndAnalyze([]);

        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(result.Root).IsSameReferenceAs(domain);
        await Assert.That(result.Trace.Steps).IsEmpty();
    }

    [Test]
    public async Task Apply_StageWithOnEntryEffect_Succeeds() {
        var domain = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Order"));

        var result = new DomainEvolution(TestCatalogs.Core, domain).Evolve()
            .AddPropertyToEntity("Order", new Property("Status", new DomainTypeReference("Text"), []))
            .AddStage("Order", "Draft")
            .AddOnEntryEffect("Order", "Draft",
                new AssignEffect(DomainExpression.Property("Status"), DomainExpression.Literal("Created")))
            .Apply();

        await Assert.That(result.Succeeded).IsTrue();

        var order = result.Root.Types.OfType<Entity>().Single();
        var draft = order.Stages.Single(s => s.Name == "Draft");
        await Assert.That(draft.OnEntryEffects.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Apply_RecordsATraceStep_ForEachChange() {
        var domain = DomainFactory.Create("Test");
        var result = new DomainEvolution(TestCatalogs.Core, domain).Evolve()
            .AddEntity("Order")
            .AddEntity("Customer")
            .Apply();

        await Assert.That(result.Trace.Steps.Count).IsGreaterThanOrEqualTo(2);
    }

    [Test]
    public async Task SuccessfulStageUpdate_StillWorks() {
        var original = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Order").AddStage("Order", "Active"));

        // Adding action to an existing stage should still succeed
        var result = new DomainEvolution(TestCatalogs.Core, original).Evolve()
            .AddActionToStage("Order", "Active", "Submit")
            .Apply();

        await Assert.That(result.Succeeded).IsTrue();
        var entity = result.Root.Types.OfType<Entity>().Single();
        var stage = entity.Stages.Single();
        await Assert.That(stage.Actions.Count).IsEqualTo(1);
    }

    [Test]
    public async Task AddActionToStage_CreatesNewStageLocalAction_NotEntityLevel() {
        // Proves that AddActionToStageChange creates a new stage-local Action,
        // not referencing an entity-level action with the same name.
        var original = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Order")
                .AddStage("Order", "Active")
                .AddAction("Order", "Submit"));

        // Entity has an action "Submit" at entity level; also place one on stage
        var result = new DomainEvolution(TestCatalogs.Core, original).Evolve()
            .AddActionToStage("Order", "Active", "Submit")
            .Apply();

        await Assert.That(result.Succeeded).IsTrue();
        var entity = result.Root.Types.OfType<Entity>().Single();

        // Entity-level action is untouched
        await Assert.That(entity.Actions.Count).IsEqualTo(1);
        await Assert.That(entity.Actions[0].Name).IsEqualTo("Submit");
        await Assert.That(entity.Actions[0].Effects).IsEmpty();

        // Stage gets its own new action (empty, same name)
        var stage = entity.Stages.Single();
        await Assert.That(stage.Actions.Count).IsEqualTo(1);
        await Assert.That(stage.Actions[0].Name).IsEqualTo("Submit");
        await Assert.That(stage.Actions[0].Effects).IsEmpty();
    }

    [Test]
    public async Task SuccessfulPropertyUpdate_StillWorks() {
        var original = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Order")
                .AddPropertyToEntity("Order", new Property("Name", new DomainTypeReference("Text"), [])));

        var result = new DomainEvolution(TestCatalogs.Core, original)
            .ApplyAndAnalyze([new ChangePropertyTypeChange("Order", "Name",
                new DomainTypeReference("Text"))]);

        await Assert.That(result.Succeeded).IsTrue();
    }

    [Test]
    public async Task RemovePolicyFromAction_WhenAmbiguousBetweenEntityAndStage_FailsLoud() {
        var guard = new Policy("Guard", DomainExpression.Literal(true));
        var original = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Order")
                .AddStage("Order", "Active")
                .AddAction("Order", "Submit")
                .AddActionToStage("Order", "Active", "Submit")
                .AddPolicyToAction("Order", "Submit", guard));

        var result = new DomainEvolution(TestCatalogs.Core, original)
            .ApplyAndAnalyze([new RemovePolicyFromActionChange("Order", "Submit", "Guard")]);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.WasRolledBack).IsTrue();
    }

    [Test]
    public async Task AddPolicyToAction_WhenAmbiguousBetweenEntityAndStage_FailsLoud() {
        var guard = new Policy("Guard", DomainExpression.Literal(true));
        var original = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Order")
                .AddStage("Order", "Active")
                .AddAction("Order", "Submit")
                .AddActionToStage("Order", "Active", "Submit"));

        var result = new DomainEvolution(TestCatalogs.Core, original)
            .ApplyAndAnalyze([new AddPolicyToActionChange("Order", "Submit", guard)]);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.WasRolledBack).IsTrue();
    }
}