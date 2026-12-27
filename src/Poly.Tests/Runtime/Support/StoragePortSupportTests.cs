namespace Poly.Tests.Runtime.Support;

/// <summary>
/// The generated runtime's storage port surface is the single synchronous <c>Exists</c> probe;
/// the removed key-tracking hooks and in-memory implementation stay out of emitted C# and goldens.
/// </summary>
public class StoragePortSupportTests {
    [Test]
    public async Task SupportUnit_OmitsTrackKeyUntrackKeyAndInMemoryStoragePort() {
        var text = SupportSides.SupportUnitText();

        await Assert.That(text).Contains("bool Exists(string entity, string property, string value);");
        await Assert.That(text).DoesNotContain("TrackKey");
        await Assert.That(text).DoesNotContain("UntrackKey");
        await Assert.That(text).DoesNotContain("InMemoryStoragePort");
        await Assert.That(SupportSides.SupportAssembly.GetType("Poly.Runtime.InMemoryStoragePort")).IsNull();
    }
}
