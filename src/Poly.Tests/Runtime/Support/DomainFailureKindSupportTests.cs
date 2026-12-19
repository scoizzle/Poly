using Poly.DomainModeling.Lowering;

namespace Poly.Tests.Runtime.Support;

/// <summary>
/// The support <c>DomainFailureKind</c> enum is generated from the single DomainModeling
/// <see cref="FailureKind"/> source; both sides name the same closed members in contract order.
/// </summary>
public class DomainFailureKindSupportTests {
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
    public async Task Enum_FullNameValueSets_MatchTheClrContract() {
        static string Set<T>() where T : struct, Enum =>
            string.Join(",", Enum.GetValues<T>().Select(static v => $"{v}={(int)(object)v}").OrderBy(static s => s, StringComparer.Ordinal));
        await Assert.That(Set<FailureKind>()).IsEqualTo(Set<Poly.Runtime.DomainFailureKind>());
    }

    [Test]
    public async Task Enum_NumericValues_MatchTheSingleSourceAndClrContract() {
        var printed = SupportSides.SupportAssembly.GetType("Poly.Runtime.DomainFailureKind")!;
        foreach (var kind in Enum.GetValues<FailureKind>()) {
            var name = kind.ToString();
            var printedValue = Convert.ToInt32(Enum.Parse(printed, name));
            await Assert.That(printedValue).IsEqualTo((int)kind).Because(name);
            await Assert.That((int)Enum.Parse<Poly.Runtime.DomainFailureKind>(name)).IsEqualTo((int)kind).Because(name);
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
