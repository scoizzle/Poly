using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Extensions.CSharp;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Tests.Interpretation;

/// <summary>
/// Type-name receivers are types, not values. Static members (DateTime.UtcNow,
/// DateOnly.FromDateTime, Guid.NewGuid, Int32.MaxValue) compile and execute.
/// </summary>
public class StaticMemberVmTests {
    [Test]
    public async Task Analyze_ShortTypeNameWithNoUnit_BindsTheBclTypeThroughCSharpsImplicitSystem() {
        // #998 S2b: the registry looks up no bare name; C#'s implicit `using System` binds it, as a dotnet project does.
        var dateTime = new NamedTypeReference("DateTime");
        var dateOnly = new NamedTypeReference("DateOnly");
        var analysis = CSharpInterpreter.Analyze(new Invoke(new Member(dateOnly, "FromDateTime"), new Member(dateTime, "UtcNow")));

        await Assert.That(analysis.GetResolvedType(dateTime)?.GetRuntimeType()).IsEqualTo(typeof(DateTime));
        await Assert.That(analysis.GetResolvedType(dateOnly)?.GetRuntimeType()).IsEqualTo(typeof(DateOnly));
    }

    [Test]
    public async Task Compile_TypeNameAsValue_FailsClosed() {
        var rejected = await Assert.That(() => CSharpInterpreter.Compile(new NamedTypeReference("DateTime")))
            .Throws<VmCompileRejectedException>();
        await Assert.That(rejected!.Reason).IsEqualTo(NodeFacts.All[typeof(NamedTypeReference)].RejectReason);
    }

    [Test]
    public async Task Member_DateTimeUtcNow_ReturnsUtcClock() {
        var before = DateTime.UtcNow.AddSeconds(-2);
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new Member(new NamedTypeReference("DateTime"), "UtcNow")));
        var now = exec.GetValue<DateTime>();
        var after = DateTime.UtcNow.AddSeconds(2);
        await Assert.That(now.Kind).IsEqualTo(DateTimeKind.Utc);
        await Assert.That(now >= before && now <= after).IsTrue();
    }

    [Test]
    public async Task Member_NeutralTypeReferenceUtcNow_ReturnsUtcClock() {
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new Member(TypeReference.To(typeof(DateTime)), "UtcNow")));
        await Assert.That(exec.GetValue<DateTime>().Kind).IsEqualTo(DateTimeKind.Utc);
    }

    [Test]
    public async Task Invoke_DateOnlyFromDateTime_ReturnsDate() {
        var utcNow = new Member(new NamedTypeReference("DateTime"), "UtcNow");
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new Invoke(new Member(new NamedTypeReference("DateOnly"), "FromDateTime"), utcNow)));
        await Assert.That(exec.GetValue<DateOnly>()).IsEqualTo(DateOnly.FromDateTime(DateTime.UtcNow));
    }

    [Test]
    public async Task Invoke_GuidNewGuid_ReturnsGuid() {
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new Invoke(new Member(new NamedTypeReference("Guid"), "NewGuid"))));
        await Assert.That(exec.GetValue<Guid>()).IsNotEqualTo(Guid.Empty);
    }

    [Test]
    public async Task Invoke_GuidCreateVersion7_ReturnsVersion7Guid() {
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new Invoke(new Member(new NamedTypeReference("Guid"), "CreateVersion7"))));
        var value = exec.GetValue<Guid>();
        await Assert.That(value.ToString("N")[12]).IsEqualTo('7');
    }

    [Test]
    public async Task Member_Int32MaxValue_ReturnsField() {
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new Member(new NamedTypeReference("Int32"), "MaxValue")));
        await Assert.That(exec.GetValue<int>()).IsEqualTo(int.MaxValue);
    }
}