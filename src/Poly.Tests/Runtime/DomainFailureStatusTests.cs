using Poly.Extensions.Product;

namespace Poly.Tests.Runtime;

/// <summary>
/// R-06: the one kind→HTTP-status table, now emitted as the Product support unit
/// <c>Poly.Runtime.Http.cs</c> beside the shared support scaffold. These types are landed
/// before their consumers bind them, so this suite pins the contract shape alone.
/// <para>
/// The expected split is written out as an independent literal, never derived from
/// <c>DomainFailureStatus.Http</c>: a table that defaults every kind, drops one arm,
/// or flips one row has to fail here.
/// </para>
/// </summary>
public class DomainFailureStatusTests {
    /// <summary>
    /// The one table, #677 R-06 (orchestrator ruling O-4 for <c>Cascade</c>): Unique, Link,
    /// Conflict and Stage are 409; Policy is 422; Cascade is 500; the other eight are 400 (owner rulings, #677).
    /// </summary>
    static readonly (string Kind, int Status)[] Expected = [
        ("Required", 400),
        ("Range", 400),
        ("Length", 400),
        ("Pattern", 400),
        ("Enum", 400),
        ("Unique", 409),
        ("Stage", 409),
        ("Policy", 422),
        ("Link", 409),
        ("Arithmetic", 400),
        ("Argument", 400),
        ("Cascade", 500),
        ("Conflict", 409),
        ("Constraint", 400),
        ("MissingHandler", 500),
        ("MissingTarget", 500),
        ("Unauthenticated", 401),
        ("Forbidden", 403),
    ];

    private static object? InvokeHttp(Type statusType, Type kindType, object kind) {
        try {
            return statusType.GetMethod(
                    "Http",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
                    [kind.GetType()])!
                .Invoke(null, [kind]);
        }
        catch (System.Reflection.TargetInvocationException exception) when (exception.InnerException is { } inner) {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(inner).Throw();
            throw;
        }
    }

    [Test]
    public async Task EveryKind_HasStatus_AndTheSplitIsExactlyFourEightOneOne() {
        var assembly = ExportedCSharp.CompileAndLoad([
            ("Poly.Runtime.cs", SupportSides.SupportUnitText()),
            ("Poly.Runtime.Http.cs", DomainFailureStatusSupport.Source()),
        ], "DomainFailureStatus");
        var kindType = PrintedSupport.Type(assembly, "DomainFailureKind");
        var statusType = PrintedSupport.Type(assembly, "DomainFailureStatus");
        var kinds = Enum.GetValues(kindType).Cast<object>().ToArray();

        // 14 is pinned: an appended kind has to force a decision at the table, not inherit one.
        await Assert.That(kinds.Length).IsEqualTo(18);
        await Assert.That(string.Join(",", Enum.GetNames(kindType)))
            .IsEqualTo(string.Join(",", Expected.Select(static row => row.Kind)));

        var expected = Expected.ToDictionary(static row => row.Kind, static row => row.Status, StringComparer.Ordinal);
        foreach (var kind in kinds) {
            var name = kind.ToString()!;
            await Assert.That(expected.ContainsKey(name)).IsTrue()
                .Because($"{name} needs an explicit expected row in this test");
            await Assert.That((int)InvokeHttp(statusType, kindType, kind)!).IsEqualTo(expected[name])
                .Because($"{name} maps to {expected[name]}");
        }

        var byStatus = kinds
            .GroupBy(kind => (int)InvokeHttp(statusType, kindType, kind)!)
            .ToDictionary(group => group.Key, group => group.Select(static kind => kind.ToString()!).OrderBy(static s => s, StringComparer.Ordinal).ToArray());

        await Assert.That(string.Join(",", byStatus[409])).IsEqualTo("Conflict,Link,Stage,Unique");
        await Assert.That(byStatus[400].Length).IsEqualTo(8);
        await Assert.That(string.Join(",", byStatus[422])).IsEqualTo("Policy");
        await Assert.That(string.Join(",", byStatus[500])).IsEqualTo("Cascade,MissingHandler,MissingTarget");
        await Assert.That(string.Join(",", byStatus[401])).IsEqualTo("Unauthenticated");
        await Assert.That(string.Join(",", byStatus[403])).IsEqualTo("Forbidden");
        await Assert.That(byStatus.Count).IsEqualTo(6);
    }

    [Test]
    public async Task UnknownKind_Throws_InRangeException() {
        var assembly = ExportedCSharp.CompileAndLoad([
            ("Poly.Runtime.cs", SupportSides.SupportUnitText()),
            ("Poly.Runtime.Http.cs", DomainFailureStatusSupport.Source()),
        ], "DomainFailureStatusUnknown");
        var kindType = PrintedSupport.Type(assembly, "DomainFailureKind");
        var statusType = PrintedSupport.Type(assembly, "DomainFailureStatus");

        // 999 is past the closed set. It must fail closed, never fall back to 400.
        var negative = Enum.ToObject(kindType, -1);
        var past = Enum.ToObject(kindType, 999);
        foreach (var unknown in new[] { past, negative }) {
            var thrown = await Assert.That(() => InvokeHttp(statusType, kindType, unknown))
                .ThrowsExactly<ArgumentOutOfRangeException>();
            await Assert.That(thrown!.ParamName).IsEqualTo("kind");
        }
    }
}
