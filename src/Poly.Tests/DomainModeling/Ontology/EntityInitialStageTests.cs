using Poly.DomainModeling.Ontology;

namespace Poly.Tests.DomainModeling.Ontology;

/// <summary>
/// "Which stage does a new instance start in" has one answer, <see cref="Entity.InitialStage"/>: the stage the entity
/// designates with <c>initial(Stage)</c>, else the first declared stage, or none.
/// </summary>
public class EntityInitialStageTests {
    [Test]
    public async Task InitialStage_ReturnsFirstDeclaredStage_AndNullWhenStageless() {
        var draft = new Stage("Draft", [], [], [], []);
        var active = new Stage("Active", [], [], [], []);
        var order = new Entity("Order", [], [], [], [draft, active]);
        var stageless = new Entity("Note", [], [], [], []);

        await Assert.That(order.InitialStage).IsNotNull();
        await Assert.That(order.InitialStage!.Name).IsEqualTo("Draft");
        await Assert.That(stageless.InitialStage).IsNull();
        // Identity, not equality: TestsArtifactContributor's later-stage filter distinguishes the
        // initial stage by reference, so the accessor must hand back the declared object.
        await Assert.That(ReferenceEquals(order.InitialStage, order.Stages[0])).IsTrue();
    }

    /// <summary>
    /// A designation resolves by name to the declared stage object. Later-stage filters compare by
    /// reference, so a copy of the stage would silently re-answer the question.
    /// </summary>
    [Test]
    public async Task Designation_IsReadByIdentity() {
        var draft = new Stage("Draft", [], [], [], []);
        var active = new Stage("Active", [], [], [], []);
        var order = new Entity("Order", [], [], [], [draft, active]) { InitialStageName = "Active" };

        await Assert.That(order.InitialStage!.Name).IsEqualTo("Active");
        await Assert.That(ReferenceEquals(order.InitialStage, order.Stages[1])).IsTrue();
    }
}
