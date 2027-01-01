using Poly.DomainModeling.Lowering;

namespace Poly.Tests.Runtime.Support;

/// <summary>
/// The support <c>DomainFailureKind</c> enum is generated from the single DomainModeling
/// <see cref="FailureKind"/> source; both sides name the same closed members in contract order.
/// The contract values are pinned independently of the enum so a reorder is a visible diff.
/// </summary>
public class DomainFailureKindSupportTests {
    static readonly (string Name, int Value)[] ContractKinds = [
        ("Required", 0),
        ("Range", 1),
        ("Length", 2),
        ("Pattern", 3),
        ("Enum", 4),
        ("Unique", 5),
        ("Stage", 6),
        ("Policy", 7),
        ("Link", 8),
        ("Arithmetic", 9),
        ("Argument", 10),
        ("Cascade", 11),
        ("Conflict", 12),
        ("Constraint", 13),
        ("MissingHandler", 14),
        ("MissingTarget", 15),
        ("Unauthenticated", 16),
        ("Forbidden", 17),
    ];

    [Test]
    public async Task Enum_MembersMatchTheSingleSource_OnBothSides() {
        var expected = string.Join(",", Enum.GetNames<FailureKind>());
        var run = SupportSides.Start();
        var printed = run.A.EnumMembers("DomainFailureKind");
        var vm = run.B.EnumMembers("DomainFailureKind");

        await Assert.That(printed.Value).IsEqualTo(expected);
        await Assert.That(vm.Value).IsEqualTo(expected);
    }

    [Test]
    public async Task Enum_NumericValues_MatchTheContractValues_OnPrintedSideAndSingleSource() {
        var printed = SupportSides.SupportAssembly.GetType("Poly.Runtime.DomainFailureKind")!;
        await Assert.That(string.Join(",", Enum.GetNames(printed)))
            .IsEqualTo(string.Join(",", ContractKinds.Select(static row => row.Name)));
        foreach (var (name, value) in ContractKinds) {
            await Assert.That((int)Enum.Parse(printed, name)).IsEqualTo(value).Because(name);
            await Assert.That((int)Enum.Parse<FailureKind>(name)).IsEqualTo(value).Because(name);
        }
    }

    [Test]
    public async Task Enum_MemberNames_AgreeOnBothSides() {
        var run = SupportSides.Start();
        foreach (var name in Enum.GetNames<FailureKind>()) {
            var printed = run.A.EnumMemberName("DomainFailureKind", name);
            var vm = run.B.EnumMemberName("DomainFailureKind", name);
            await Assert.That(printed.Value).IsEqualTo(name).Because(printed.Message ?? "");
            await Assert.That(vm.Value).IsEqualTo(name).Because(vm.Message ?? "");
        }
    }
}
