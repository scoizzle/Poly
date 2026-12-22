namespace Poly.Tests.Interpretation;

/// <summary>
/// Unit tests for NodeId value comparison semantics.
/// </summary>
public class NodeIdTests {
    [Test]
    public async Task NodeId_SameValue_AreEqual() {
        // Arrange
        var id = NodeId.NewId();
        var sameId = new Constant(1) { Id = id }.Id;

        // Act
        var equalsResult = id.Equals(sameId);

        // Assert
        await Assert.That(equalsResult).IsTrue();
        await Assert.That(id).IsEqualTo(sameId);
        await Assert.That(id.GetHashCode()).IsEqualTo(sameId.GetHashCode());
    }

    [Test]
    public async Task NodeId_DifferentValues_AreNotEqual() {
        // Arrange
        var left = NodeId.NewId();
        var right = NodeId.NewId();

        // Act
        var equalsResult = left.Equals(right);

        // Assert
        await Assert.That(equalsResult).IsFalse();
        await Assert.That(left).IsNotEqualTo(right);
    }
}