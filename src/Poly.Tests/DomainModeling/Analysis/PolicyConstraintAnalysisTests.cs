using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// Tests for policy property-reference validation in PolicyConstraintAnalyzer.
/// Ensures that policies referencing non-existent entity properties are
/// rejected at analysis time (evolution gate).
/// </summary>
public class PolicyConstraintAnalysisTests {
    [Test]
    public async Task EntityPolicy_UnknownProperty_FailsEvolution() {
        // Policy references "MissingProp" which doesn't exist on Person
        var start = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Person")
                   .AddPropertyToEntity("Person", new Property("Name",
                       new DomainTypeReference("Text"), [])));

        var result = new DomainEvolution(TestCatalogs.Core, start).ApplyAndAnalyze([
            new AddPolicyToEntityChange("Person",
                new Policy("HasName",
                    DomainExpression.GreaterThanOrEqual(
                        DomainExpression.Property("MissingProp"),
                        DomainExpression.Literal(18))))]);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.FailureSummary!.Contains("MissingProp")).IsTrue();
    }

    [Test]
    public async Task EntityPolicy_KnownProperty_Succeeds() {
        // Policy references "Name" which exists on Person
        var start = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Person")
                   .AddPropertyToEntity("Person", new Property("Name",
                       new DomainTypeReference("Text"), [])));

        var result = new DomainEvolution(TestCatalogs.Core, start).ApplyAndAnalyze([
            new AddPolicyToEntityChange("Person",
                new Policy("HasName",
                    DomainExpression.Equal(
                        DomainExpression.Property("Name"),
                        DomainExpression.Literal("Alice"))))]);

        await Assert.That(result.Succeeded).IsTrue();
    }

    [Test]
    public async Task EntityPolicy_EnumMemberComparison_IsNotMissingProperty() {
        var result = Parse("""
            domain Test
            Outcome: enum { Pending, Won }
            Dispute: entity {
              Outcome: Outcome
              Open: policy { Outcome == Pending }
              Same: policy { Outcome is Pending }
            }
            """);
        await Assert.That(result.Succeeded).IsTrue();
        var messages = string.Join("\n", result.Analysis.Diagnostics.Select(d => d.Message));
        await Assert.That(messages).DoesNotContain("does not exist");
    }

    [Test]
    public async Task EntityPolicy_ValueSubField_NamesTheValueType() {
        var result = Parse("""
            domain Test
            Money: value { Amount: Number }
            Dispute: entity {
              Disputed: Money
              Big: policy { Disputed Amount >= 1000 }
            }
            """);
        await Assert.That(result.Succeeded).IsFalse();
        var messages = string.Join("\n", result.Analysis.Diagnostics.Select(d => d.Message));
        await Assert.That(messages).Contains(
            "'Disputed' is a Money value and has no readable sub-field here.");
        await Assert.That(messages).DoesNotContain("Relationship name 'Disputed'");
    }

    private static EvolutionResult Parse(string dsl) =>
        new DomainEvolution(TestCatalogs.Core, Poly.DomainModeling.DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(new PolyDslParser(dsl).Parse());

    [Test]
    public async Task EntityPolicy_OwnedAccess_NestedProperty_NotValidatedAgainstEntity() {
        // OwnedAccess("BirthCertificate", Property("Time")) — "Time" is on BirthCertificate,
        // not on Person. This should NOT cause a validation error.
        var start = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Person")
                   .AddPropertyToEntity("Person", new Property("BirthCertificate",
                       new DomainTypeReference("Boolean"), [])));

        var result = new DomainEvolution(TestCatalogs.Core, start).ApplyAndAnalyze([
            new AddPolicyToEntityChange("Person",
                new Policy("HasBirthCert",
                    DomainExpression.Exists(
                        DomainExpression.Owned("BirthCertificate",
                            DomainExpression.Property("Time")))))]);

        // Should succeed because OwnedAccess children are not validated against source entity
        await Assert.That(result.Succeeded).IsTrue();
    }

    [Test]
    public async Task EntityPolicy_RelationshipNavigation_TargetProperty_NowValidatedAgainstEntity() {
        // Q1'''''.4: RelationshipNavigation("rel", Property("TargetField")) — "TargetField" is on
        // the related entity, not on the source entity. This should now trigger a validation error.
        var start = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Source")
                   .AddEntity("Target"));

        // Add a relationship and a policy using RelationshipNavigation
        var domain = new DomainEvolution(TestCatalogs.Core, start).Evolve()
            .AddRelationship("rel", "Source", "Target", RelationshipCardinality.OneToOne, false)
            .Apply().Root;

        // TargetField doesn't exist on Target entity (Target has no properties)
        var result = new DomainEvolution(TestCatalogs.Core, domain).ApplyAndAnalyze([
            new AddPolicyToEntityChange("Source",
                new Policy("CheckTarget",
                    DomainExpression.Exists(
                        DomainExpression.RelationshipNav("rel",
                            DomainExpression.Property("TargetField")))))]);

        // Should now fail because body property validation checks target entity
        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.FailureSummary!.Contains("TargetField")).IsTrue();
    }

    [Test]
    public async Task StagePolicy_UnknownProperty_FailsEvolution() {
        // Stage policy references "MissingProp" which doesn't exist on Person
        var start = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Person")
                   .AddPropertyToEntity("Person", new Property("Name",
                       new DomainTypeReference("Text"), []))
                   .AddStage("Person", "Active"));

        var result = new DomainEvolution(TestCatalogs.Core, start).ApplyAndAnalyze([
            new AddPolicyToStageChange("Person", "Active",
                new Policy("CheckName",
                    DomainExpression.GreaterThanOrEqual(
                        DomainExpression.Property("MissingProp"),
                        DomainExpression.Literal(18))))]);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.FailureSummary!.Contains("MissingProp")).IsTrue();
    }

    [Test]
    public async Task StagePolicy_KnownProperty_Succeeds() {
        var start = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Person")
                   .AddPropertyToEntity("Person", new Property("Age",
                       new DomainTypeReference("Number"), []))
                   .AddStage("Person", "Active"));

        var result = new DomainEvolution(TestCatalogs.Core, start).ApplyAndAnalyze([
            new AddPolicyToStageChange("Person", "Active",
                new Policy("IsAdult",
                    DomainExpression.GreaterThanOrEqual(
                        DomainExpression.Property("Age"),
                        DomainExpression.Literal(18))))]);

        await Assert.That(result.Succeeded).IsTrue();
    }

    [Test]
    public async Task ActionPolicy_UnknownProperty_FailsEvolution() {
        var start = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Person")
                   .AddPropertyToEntity("Person", new Property("Name",
                       new DomainTypeReference("Text"), []))
                   .AddAction("Person", "DoSomething"));

        var result = new DomainEvolution(TestCatalogs.Core, start).ApplyAndAnalyze([
            new AddPolicyToActionChange("Person", "DoSomething",
                new Policy("CheckName",
                    DomainExpression.GreaterThanOrEqual(
                        DomainExpression.Property("MissingProp"),
                        DomainExpression.Literal(18))))]);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.FailureSummary!.Contains("MissingProp")).IsTrue();
    }

    [Test]
    public async Task ActionPolicy_KnownProperty_Succeeds() {
        var start = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Person")
                   .AddPropertyToEntity("Person", new Property("Age",
                       new DomainTypeReference("Number"), []))
                   .AddAction("Person", "DoSomething"));

        var result = new DomainEvolution(TestCatalogs.Core, start).ApplyAndAnalyze([
            new AddPolicyToActionChange("Person", "DoSomething",
                new Policy("IsAdult",
                    DomainExpression.GreaterThanOrEqual(
                        DomainExpression.Property("Age"),
                        DomainExpression.Literal(18))))]);

        await Assert.That(result.Succeeded).IsTrue();
    }

    [Test]
    public async Task StageActionPolicy_UnknownProperty_FailsEvolution() {
        // Policy on a stage-scoped action referencing a non-existent entity property
        var start = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Person")
                   .AddPropertyToEntity("Person", new Property("Name",
                       new DomainTypeReference("Text"), []))
                   .AddStage("Person", "Active"));

        // Add action to stage then add policy to it
        var withAction = new DomainEvolution(TestCatalogs.Core, start).Evolve()
            .AddActionToStage("Person", "Active", "DoIt")
            .Apply().Root;

        var result = new DomainEvolution(TestCatalogs.Core, withAction).ApplyAndAnalyze([
            new AddPolicyToActionChange("Person", "DoIt",
                new Policy("CheckName",
                    DomainExpression.GreaterThanOrEqual(
                        DomainExpression.Property("MissingProp"),
                        DomainExpression.Literal(18))))]);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.FailureSummary!.Contains("MissingProp")).IsTrue();
    }

    [Test]
    public async Task ParameterAccess_Property_NotValidated() {
        // ParameterAccess references are not entity properties and should be ignored
        var start = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Person")
                   .AddPropertyToEntity("Person", new Property("Name",
                       new DomainTypeReference("Text"), [])));

        var result = new DomainEvolution(TestCatalogs.Core, start).ApplyAndAnalyze([
            new AddPolicyToEntityChange("Person",
                new Policy("CheckParam",
                    DomainExpression.Equal(
                        DomainExpression.Property("Name"),
                        DomainExpression.Parameter("inputValue"))))]);

        // ParameterAccess("inputValue") is not a property reference: the policy pass does not report it as one. T-05b:
        // an entity policy has no parameter of that name (the generated C# refused it on master, CS0103), so the one
        // error is the reference error for an undeclared parameter (DMSEM005, closing round C3), not a missing property.
        var errors = result.Analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        await Assert.That(errors.Any(d => d.Message.Contains("Policy references property", StringComparison.Ordinal))).IsFalse();
        await Assert.That(errors.Single().Code).IsEqualTo(DomainModelDiagnosticCodes.SemanticReferenceResolution);
        await Assert.That(errors.Single().Message).Contains("'inputValue' is not a declared parameter");
    }

    [Test]
    public async Task OwnedAccess_UnknownValueType_FailsEvolution() {
        // PCA.8: OwnedAccess names a ValueType that doesn't exist in the domain
        var start = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Person")
                   .AddPropertyToEntity("Person", new Property("Name",
                       new DomainTypeReference("Text"), [])));

        var result = new DomainEvolution(TestCatalogs.Core, start).ApplyAndAnalyze([
            new AddPolicyToEntityChange("Person",
                new Policy("BadRef",
                    DomainExpression.Exists(
                        DomainExpression.Owned("NonExistentValueType",
                            DomainExpression.Property("Time")))))]);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.FailureSummary!.Contains("NonExistentValueType")).IsTrue();
    }

    // ── Q3′ quantifier analysis ───────────────────────────────

    [Test]
    public async Task Quantifier_Any_OnOneToMany_Succeeds() {
        var start = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Target")
                   .AddPropertyToEntity("Target", new Property("Flag",
                       new DomainTypeReference("Boolean"), []))
                   .AddEntity("Source"));

        var domain = new DomainEvolution(TestCatalogs.Core, start).Evolve()
            .AddRelationship("items", "Source", "Target", RelationshipCardinality.OneToMany, false)
            .Apply().Root;

        var result = new DomainEvolution(TestCatalogs.Core, domain).ApplyAndAnalyze([
            new AddPolicyToEntityChange("Source",
                new Policy("HasFlagged",
                    DomainExpression.Any("items",
                        DomainExpression.Equal(
                            DomainExpression.Property("Flag"),
                            DomainExpression.Literal(true)))))]);

        await Assert.That(result.Succeeded).IsTrue();
    }

    [Test]
    public async Task Quantifier_Any_UnknownBodyProperty_FailsEvolution() {
        var start = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Target")
                   .AddEntity("Source"));

        var domain = new DomainEvolution(TestCatalogs.Core, start).Evolve()
            .AddRelationship("items", "Source", "Target", RelationshipCardinality.OneToMany, false)
            .Apply().Root;

        var result = new DomainEvolution(TestCatalogs.Core, domain).ApplyAndAnalyze([
            new AddPolicyToEntityChange("Source",
                new Policy("BadRef",
                    DomainExpression.Any("items",
                        DomainExpression.Property("NonExistent"))))]);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.FailureSummary!.Contains("NonExistent")).IsTrue();
    }

    [Test]
    public async Task Quantifier_Any_EnumMemberComparison_IsNotMissingProperty() {
        var result = Parse("""
            domain Test
            State: enum { Open, Closed }
            Ticket: entity {
              Status: State
            }
            Queue: entity {
              tickets: many Ticket
              HasOpen: policy { any tickets where Status is Open }
            }
            """);
        await Assert.That(result.Succeeded).IsTrue();
        var messages = string.Join("\n", result.Analysis.Diagnostics.Select(d => d.Message));
        await Assert.That(messages).DoesNotContain("does not exist");
    }

    [Test]
    public async Task Quantifier_Any_NonMemberComparison_StillFailsEvolution() {
        var result = Parse("""
            domain Test
            State: enum { Open, Closed }
            Ticket: entity {
              Status: State
            }
            Queue: entity {
              tickets: many Ticket
              HasOpen: policy { any tickets where Status is Nope }
            }
            """);
        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.FailureSummary!).Contains("Nope");
    }

    [Test]
    public async Task Quantifier_Any_OnOneToOne_FailsEvolution() {
        var start = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Target")
                   .AddPropertyToEntity("Target", new Property("Flag",
                       new DomainTypeReference("Boolean"), []))
                   .AddEntity("Source"));

        var domain = new DomainEvolution(TestCatalogs.Core, start).Evolve()
            .AddRelationship("link", "Source", "Target", RelationshipCardinality.OneToOne, false)
            .Apply().Root;

        var result = new DomainEvolution(TestCatalogs.Core, domain).ApplyAndAnalyze([
            new AddPolicyToEntityChange("Source",
                new Policy("BadQuant",
                    DomainExpression.Any("link",
                        DomainExpression.Property("Flag"))))]);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.FailureSummary!.Contains("OneToOne")).IsTrue();
    }

    [Test]
    public async Task Quantifier_Any_UnknownRelationship_FailsEvolution() {
        var start = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Source"));

        var result = new DomainEvolution(TestCatalogs.Core, start).ApplyAndAnalyze([
            new AddPolicyToEntityChange("Source",
                new Policy("BadQuant",
                    DomainExpression.Any("nonExistentRel",
                        DomainExpression.Property("Flag"))))]);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.FailureSummary!.Contains("nonExistentRel")).IsTrue();
    }

    [Test]
    public async Task Quantifier_BareCount_NoBody_Succeeds() {
        var start = DomainFactory.Create("Test", builder =>
            builder.AddEntity("Target")
                   .AddEntity("Source"));

        var domain = new DomainEvolution(TestCatalogs.Core, start).Evolve()
            .AddRelationship("items", "Source", "Target", RelationshipCardinality.OneToMany, false)
            .Apply().Root;

        var result = new DomainEvolution(TestCatalogs.Core, domain).ApplyAndAnalyze([
            new AddPolicyToEntityChange("Source",
                new Policy("CountCheck",
                    DomainExpression.GreaterThan(
                        DomainExpression.Count("items", null),
                        DomainExpression.Literal(5L))))]);

        await Assert.That(result.Succeeded).IsTrue();
    }
}