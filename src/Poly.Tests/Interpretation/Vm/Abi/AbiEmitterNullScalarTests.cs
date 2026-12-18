using Poly.Interpretation;
using Poly.Extensions.CSharp;

namespace Poly.Tests.Interpretation.Vm.Abi;

/// <summary>
/// Null tests over scalar parameters (#330). A required scalar holds its value in the
/// slot, so it can never be null: the compare folds at compile time and never derefs
/// the word as a handle. An optional scalar is heap-resident (<c>Nullable&lt;T&gt;</c>),
/// so the VM's null sentinel decides present vs absent and a present zero stays
/// present. The lifted operator cells over a parameter are
/// <see cref="NullableCSharpTests.LiftCases"/>; these are the other shapes.
/// </summary>
public class AbiEmitterNullScalarTests {
    private static ExecutionResult Execute(Node body, params object?[] args) {
        var program = CSharpInterpreter.Compile(body);
        return CSharpInterpreter.Execute(program, s => s.SetArgs(args));
    }

    private static long Run(Node body, params object?[] args) {
        using var exec = Execute(body, args);
        return exec.RawValue;
    }

    private static long RunValue(Node body, params object?[] args) {
        using var exec = Execute(body, args);
        return exec.GetValue<long>();
    }

    /// <summary>Folding the null test folds the test only: the scalar operand's own
    /// effects still run. The store inside the comparison must not disappear with the
    /// null check.</summary>
    [Test]
    public async Task RequiredScalar_SideEffectingOperand_EffectStillRuns() {
        var x = new Variable("x");
        var seen = new Variable("seen");
        Node body = new Block([
            new Assignment(x, new Constant(0L)),
            new Assignment(seen, new NotEqual(
                new Assignment(x, new Constant(42L)), new Constant(null))),
            new Variable("x"),
        ], [x, seen]);
        await Assert.That(Run(body)).IsEqualTo(42L);
    }

    private static Parameter OptionalAge() =>
        new("age", new OptionalTypeReference(TypeReference.To<long>()));

    /// <summary>A local that holds a nullable parameter is a heap handle too: it is
    /// boxed on assignment and unboxed on a value operation.</summary>
    [Test]
    public async Task OptionalScalar_LocalAlias_AddValue_UsesValue() {
        var age = OptionalAge();
        var local = new Variable("local");
        var body = new Block([
            new Assignment(local, age),
            new Add(local, new Constant(1L))
        ], [local]);
        await Assert.That(RunValue(body, 41L)).IsEqualTo(42L);
    }

    [Test]
    public async Task OptionalScalar_LocalAlias_EqualNull_UsesSentinel() {
        var age = OptionalAge();
        var local = new Variable("local");
        var body = new Block([
            new Assignment(local, age),
            new Equal(local, new Constant(null))
        ], [local]);
        await Assert.That(Run(body, 41L)).IsEqualTo(0L);
        await Assert.That(Run(body)).IsEqualTo(1L);
    }

    private sealed record OptionalBag(long? Limit);

    private static Node BagLimit(long? limit) =>
        new Member(new Constant(new OptionalBag(limit)), "Limit");

    /// <summary>A nullable member read is a heap handle like a nullable parameter:
    /// present compares and computes by value, absent is the sentinel.</summary>
    [Test]
    public async Task OptionalMember_Value_EqualValue_UsesValue() {
        await Assert.That(Run(new Equal(BagLimit(41), new Constant(41L)))).IsEqualTo(1L);
    }

    [Test]
    public async Task OptionalMember_AddValue_Present_UsesValue() {
        await Assert.That(RunValue(new Add(BagLimit(41), new Constant(1L)))).IsEqualTo(42L);
    }

    /// <summary>A cast to an optional type boxes the underlying value; null stays the
    /// sentinel.</summary>
    [Test]
    public async Task OptionalScalar_CastFromScalar_BoxesValue() {
        var body = new TypeCast(new Constant(41L), new OptionalTypeReference(TypeReference.To<long>()));
        using var exec = Execute(body);
        await Assert.That(exec.GetValue<long>()).IsEqualTo(41L);
    }

    [Test]
    public async Task OptionalScalar_CastFromNull_IsNull() {
        var body = new TypeCast(new Constant(null), new OptionalTypeReference(TypeReference.To<long>()));
        using var exec = Execute(body);
        await Assert.That(exec.Result.Value).IsNull();
    }

    /// <summary>Three-valued logic has no bool result here, so it fails closed.</summary>
    [Test]
    public async Task OptionalScalar_LogicalNot_IsCompileRejected() {
        var flag = new Parameter("flag", new OptionalTypeReference(TypeReference.To<bool>()));
        await Assert.That(() => CSharpInterpreter.Compile(new Not(flag)))
            .Throws<InvalidOperationException>();
    }

    private sealed class NullableCtor {
        public NullableCtor(long? value) => Value = value;
        public long? Value { get; }
    }

    [Test]
    public async Task NullableCtorParam_ScalarArgument_Boxes() {
        using var exec = Execute(new New(TypeReference.To<NullableCtor>(), new Constant(41L)));
        await Assert.That(exec.GetValue<NullableCtor>()!.Value).IsEqualTo(41L);
    }
}