using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Extensions.CSharp;
using Poly.Interpretation.Vm;
using Poly.Interpretation.Vm.Abi;
using Poly.Introspection;

namespace Poly.Tests.Interpretation.Vm.Abi;

/// <summary>
/// C# nullable semantics on the VM. A required value type is never null, so
/// comparing it with null is a constant after the operand runs. An optional
/// value lifts, and binary numeric promotion is C#'s: <c>ulong</c> stays
/// unsigned, <c>decimal</c> takes an integral, and a pair C# rejects fails closed.
/// </summary>
public class NullableCSharpTests {
    private static ExecutionResult Execute(Node body, params object?[] args) =>
        CSharpInterpreter.Execute(CSharpInterpreter.Compile(body), s => s.SetArgs(args));

    private static long Run(Node body, params object?[] args) {
        using var exec = Execute(body, args);
        return exec.RawValue;
    }

    private static ITypeSource Analyze(TypeDefinitionNode typeNode) {
        var analyzer = new TypeDefinitionNodeAnalyzer();
        var context = AnalysisContext.CreateDefault(CSharpTypeSystem.Shared);
        analyzer.Analyze(context, typeNode);
        return context.Declarations();
    }

    private enum Color { Red = 1, Blue = 2 }

    [Test]
    public async Task RequiredLong_ComparedWithNull_IsConstant() {
        var age = new Parameter("age", TypeReference.To<long>());
        await Assert.That(Run(new NotEqual(age, new Constant(null)), 41L)).IsEqualTo(1L);
        await Assert.That(Run(new NotEqual(age, new Constant(null)), 0L)).IsEqualTo(1L);
        await Assert.That(Run(new NotEqual(age, new Constant(null)))).IsEqualTo(1L);
        await Assert.That(Run(new Equal(age, new Constant(null)), 41L)).IsEqualTo(0L);
        await Assert.That(Run(new NotEqual(new Constant(null), age), 41L)).IsEqualTo(1L);
    }

    [Test]
    public async Task RequiredLong_NotEqualNull_EmitsNoHeapDeref() {
        var age = new Parameter("age", TypeReference.To<long>());
        var node = new NotEqual(age, new Constant(null));
        var built = AbiEmitter.Build(node, CSharpInterpreter.Analyze(node), CompilationMode.NoDebug);
        var scan = VmTree.Read(built.Expression);
        await Assert.That(scan.HeapDerefs.Count).IsEqualTo(0);
    }

    [Test]
    public async Task RequiredDecimal_ComparedWithNull_IsConstant() {
        var amount = new Parameter("amount", TypeReference.To<decimal>());
        await Assert.That(Run(new Equal(amount, new Constant(null)), 5m)).IsEqualTo(0L);
        await Assert.That(Run(new NotEqual(amount, new Constant(null)), 0m)).IsEqualTo(1L);
        await Assert.That(Run(new NotEqual(amount, new Constant(null)))).IsEqualTo(1L);
    }

    [Test]
    public async Task RequiredDecimal_NotEqualNull_EmitsNoHeapDeref() {
        var amount = new Parameter("amount", TypeReference.To<decimal>());
        var node = new NotEqual(amount, new Constant(null));
        var built = AbiEmitter.Build(node, CSharpInterpreter.Analyze(node), CompilationMode.NoDebug);
        var scan = VmTree.Read(built.Expression);
        await Assert.That(scan.HeapDerefs.Count).IsEqualTo(0);
    }

    [Test]
    public async Task OptionalBoolLocal_AssignScalar_StaysPresent() {
        var flag = new Parameter("flag", new OptionalTypeReference(TypeReference.To<bool>()));
        var local = new Variable("local");
        Node Body(Node scalar) => new Block([
            new Assignment(local, flag),
            new Assignment(local, scalar),
            local
        ], [local]);
        using var present = Execute(Body(new Equal(new Constant(1L), new Constant(1L))), true);
        await Assert.That(present.Result.Value is true).IsTrue();
        using var absent = Execute(Body(new Equal(new Constant(1L), new Constant(2L))), true);
        await Assert.That(absent.Result.Value is false).IsTrue();
    }

    private sealed record OptionalBag(long? Limit);

    [Test]
    public async Task OptionalMember_Null_EqualsNull_NotTheValue() {
        await Assert.That(Run(new Equal(
            new Member(new Constant(new OptionalBag(null)), "Limit"),
            new Constant(null)))).IsEqualTo(1L);
        await Assert.That(Run(new Equal(
            new Member(new Constant(new OptionalBag(null)), "Limit"),
            new Constant(41L)))).IsEqualTo(0L);
    }

    [Test]
    public async Task Constructor_OptionalScalarMember_ScalarZero_StoresZero() {
        var types = Analyze(new TypeDefinitionNode(
            "ZeroLot", "Branch",
            Constructors: [
                new ConstructorDefinitionNode(
                    [],
                    new Block([
                        new Assignment(new Member(new ThisReference(), "Limit"), new Constant(0L))
                    ]))
            ],
            Properties: [
                new PropertyDefinitionNode("Limit", new OptionalTypeReference(TypeReference.To<long>()))
            ]));
        using var exec = CSharpInterpreter.Execute(
            CSharpInterpreter.Compile(new New(new TypeReference("Branch.ZeroLot")), types));
        var bag = exec.GetValue<Dictionary<string, object?>>();
        await Assert.That(bag!["Limit"]).IsEqualTo(0L);
    }

    [Test]
    public async Task AstProperty_OptionalScalar_Absent_ReadsAsNull() {
        var types = Analyze(new TypeDefinitionNode(
            "BagLot", "Branch",
            Constructors: [new ConstructorDefinitionNode([], new Block([]))],
            Properties: [
                new PropertyDefinitionNode("Limit", new OptionalTypeReference(TypeReference.To<long>()))
            ],
            Methods: [
                new MethodDefinitionNode(
                    "Probe",
                    TypeReference.To(typeof(bool)),
                    Body: new Return(new Equal(
                        new Member(new ThisReference(), "Limit"), new Constant(null))))
            ]));
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new Invoke(new Member(new New(new TypeReference("Branch.BagLot")), "Probe")),
            types));
        await Assert.That(exec.GetValue<bool>()).IsTrue();
    }

    [Test]
    public async Task Int_EqualDecimal_ConvertsEitherOrder() {
        var count = new Parameter("count", TypeReference.To<int>());
        var amount = new Parameter("amount", TypeReference.To<decimal>());
        await Assert.That(Run(new Equal(count, amount), 4, 4.0m)).IsEqualTo(1L);
        await Assert.That(Run(new Equal(amount, count), 4.0m, 4)).IsEqualTo(1L);
        await Assert.That(Run(new Equal(count, amount), 4, 4.5m)).IsEqualTo(0L);
        await Assert.That(Run(new Equal(amount, count), 4.5m, 4)).IsEqualTo(0L);
    }

    // ---- the nullable lift: one case table, each expected value computed by C# ----

    /// <summary>One lifted operator over optional operands: the body, the arguments (none for an absent single operand) and
    /// C#'s own answer for the same expression, value and type.</summary>
    public sealed record LiftCase(string Name, Func<Node> Body, object?[] Args, object? Expected) {
        public override string ToString() => Name;
    }

    private static Parameter Optional<T>(string name) => new(name, new OptionalTypeReference(TypeReference.To<T>()));

    private static Parameter Required<T>(string name) => new(name, TypeReference.To<T>());

    /// <summary>A present or absent optional C# cannot see as a constant, so the expected expression is evaluated, not folded.</summary>
    private static T? Some<T>(T value) where T : struct => value;

    private static T? None<T>() where T : struct => null;

    private static LiftCase Lift(string name, Func<Node> body, object? expected, params object?[] args) => new(name, body, args, expected);

    public static IEnumerable<LiftCase> LiftCases() {
        static Parameter Age() => Optional<long>("age");
        static Parameter Flag() => Optional<bool>("flag");
        long? absent = null;
        int? absentInt = null;
        short? absentShort = null;
        bool? absentFlag = null;
        decimal? absentDecimal = null;
        Color? absentColor = null;
        var maxULong = (ulong?)ulong.MaxValue;
        var day = new DateTime(2026, 1, 1);
        var span = TimeSpan.FromMinutes(5);

        // Against null: present zero is present, and a nullable CLR type spells the same optional scalar (#330).
        yield return Lift("long? != null, present", () => new NotEqual(Age(), new Constant(null)), Some(41L) != null, 41L);
        yield return Lift("long? != null, present zero", () => new NotEqual(Age(), new Constant(null)), Some(0L) != null, 0L);
        yield return Lift("long? != null, absent", () => new NotEqual(Age(), new Constant(null)), absent != null);
        yield return Lift("long? == null, absent", () => new Equal(Age(), new Constant(null)), absent == null);
        yield return Lift("long? == null, present zero", () => new Equal(Age(), new Constant(null)), Some(0L) == null, 0L);
        yield return Lift("Nullable<long> != null, present zero", () => new NotEqual(Required<long?>("age"), new Constant(null)), Some(0L) != null, 0L);
        yield return Lift("Nullable<long> == null, absent", () => new Equal(Required<long?>("age"), new Constant(null)), absent == null);

        // Arithmetic unboxes the present value; an absent operand makes the result absent.
        yield return Lift("long? + 1, present", () => new Add(Age(), new Constant(1L)), (long?)41L + 1L, 41L);
        yield return Lift("long? + 1, present zero", () => new Add(Age(), new Constant(1L)), (long?)0L + 1L, 0L);
        yield return Lift("long? + 1, absent", () => new Add(Age(), new Constant(1L)), absent + 1L);
        yield return Lift("long? + 1, a boxed int argument", () => new Add(Age(), new Constant(1L)), (long?)41 + 1L, 41);
        yield return Lift("1 + long?, present", () => new Add(new Constant(1L), Age()), 1L + (long?)41L, 41L);
        yield return Lift("1 + long?, absent", () => new Add(new Constant(1L), Age()), 1L + absent);
        yield return Lift("43 - long?, present", () => new Subtract(new Constant(43L), Age()), 43L - (long?)41L, 41L);
        yield return Lift("2 * long?, present", () => new Multiply(new Constant(2L), Age()), 2L * (long?)21L, 21L);
        yield return Lift("-long?, present", () => new UnaryMinus(Age()), -(long?)41L, 41L);
        yield return Lift("-long?, absent", () => new UnaryMinus(Age()), -absent);
        yield return Lift("1 | long?, present", () => new BitwiseOr(new Constant(1L), Age()), 1L | (long?)2L, 2L);
        yield return Lift("1 | long?, absent", () => new BitwiseOr(new Constant(1L), Age()), 1L | absent);
        yield return Lift("decimal? + 1m, present", () => new Add(Optional<decimal>("amount"), new Constant(1m)), (decimal?)5m + 1m, 5m);
        yield return Lift("decimal? + 1m, absent", () => new Add(Optional<decimal>("amount"), new Constant(1m)), absentDecimal + 1m);
        yield return Lift("ulong? / 2, unsigned", () => new Divide(Optional<ulong>("n"), new Constant(2UL)), maxULong / 2UL, ulong.MaxValue);
        yield return Lift("ulong? >> 1, logical", () => new ShiftRight(Optional<ulong>("n"), new Constant(1)), maxULong >> 1, ulong.MaxValue);

        // Value equality and ordering: an absent operand equals only an absent one and orders as false.
        yield return Lift("long? == 0, present zero", () => new Equal(Age(), new Constant(0L)), (long?)0L == 0L, 0L);
        yield return Lift("long? == 0, absent", () => new Equal(Age(), new Constant(0L)), absent == 0L);
        yield return Lift("long? != 0, absent", () => new NotEqual(Age(), new Constant(0L)), absent != 0L);
        yield return Lift("long? == 999999, present", () => new Equal(Age(), new Constant(999_999L)), (long?)41L == 999_999L, 41L);
        yield return Lift("long? >= 0, present zero", () => new GreaterThanOrEqual(Age(), new Constant(0L)), (long?)0L >= 0L, 0L);
        yield return Lift("long? < 10, present", () => new LessThan(Age(), new Constant(10L)), (long?)41L < 10L, 41L);
        yield return Lift("long? >= 0, absent", () => new GreaterThanOrEqual(Age(), new Constant(0L)), absent >= 0L);
        yield return Lift("bool? == true, present", () => new Equal(Flag(), new Constant(true)), (bool?)true == true, true);
        yield return Lift("bool? == true, absent", () => new Equal(Flag(), new Constant(true)), absentFlag == true);
        yield return Lift("bool? != true, absent", () => new NotEqual(Flag(), new Constant(true)), absentFlag != true);
        yield return Lift("int? == 4L, present", () => new Equal(Optional<int>("count"), new Constant(4L)), (int?)4 == 4L, 4);
        yield return Lift("ulong? > 1, present", () => new GreaterThan(Optional<ulong>("count"), new Constant(1)), maxULong > 1, ulong.MaxValue);
        yield return Lift("int? == decimal?, equal", () => new Equal(Optional<int>("count"), Optional<decimal>("amount")), (int?)4 == (decimal?)4.0m, 4, 4.0m);
        yield return Lift("decimal? == int?, different", () => new Equal(Optional<decimal>("amount"), Optional<int>("count")), (decimal?)4.5m == (int?)4, 4.5m, 4);
        yield return Lift("int? == decimal?, both absent", () => new Equal(Optional<int>("count"), Optional<decimal>("amount")), absentInt == absentDecimal);
        yield return Lift("int? == decimal?, left absent", () => new Equal(Optional<int>("count"), Optional<decimal>("amount")), absentInt == (decimal?)4.0m, null, 4.0m);
        yield return Lift("decimal? == decimal?, equal", () => new Equal(Optional<decimal>("left"), Optional<decimal>("right")), (decimal?)1.5m == (decimal?)1.5m, 1.5m, 1.5m);
        yield return Lift("decimal? == decimal?, different", () => new Equal(Optional<decimal>("left"), Optional<decimal>("right")), (decimal?)1.5m == (decimal?)1.9m, 1.5m, 1.9m);
        yield return Lift("decimal? == decimal?, both absent", () => new Equal(Optional<decimal>("left"), Optional<decimal>("right")), None<decimal>() == None<decimal>());
        yield return Lift("decimal? < decimal?, present", () => new LessThan(Optional<decimal>("left"), Optional<decimal>("right")), (decimal?)5.5m < (decimal?)6m, 5.5m, 6m);
        yield return Lift("decimal? < decimal?, absent", () => new LessThan(Optional<decimal>("left"), Optional<decimal>("right")), None<decimal>() < None<decimal>());
        yield return Lift("DateTime? == DateTime?, equal", () => new Equal(Optional<DateTime>("left"), Optional<DateTime>("right")), (DateTime?)day == (DateTime?)day, day, day);
        yield return Lift("DateTime? == DateTime?, different", () => new Equal(Optional<DateTime>("left"), Optional<DateTime>("right")), (DateTime?)day == (DateTime?)day.AddDays(1), day, day.AddDays(1));
        yield return Lift("DateTime? == DateTime?, both absent", () => new Equal(Optional<DateTime>("left"), Optional<DateTime>("right")), (DateTime?)null == (DateTime?)null);
        yield return Lift("TimeSpan? == TimeSpan?, equal", () => new Equal(Optional<TimeSpan>("left"), Optional<TimeSpan>("right")), (TimeSpan?)span == (TimeSpan?)span, span, span);
        yield return Lift("TimeSpan? == TimeSpan?, different", () => new Equal(Optional<TimeSpan>("left"), Optional<TimeSpan>("right")), (TimeSpan?)span == (TimeSpan?)TimeSpan.FromMinutes(6), span, TimeSpan.FromMinutes(6));
        yield return Lift("enum? == enum?, equal", () => new Equal(Optional<Color>("left"), Optional<Color>("right")), (Color?)Color.Red == (Color?)Color.Red, Color.Red, Color.Red);
        yield return Lift("enum? == enum?, different", () => new Equal(Optional<Color>("left"), Optional<Color>("right")), (Color?)Color.Red == (Color?)Color.Blue, Color.Red, Color.Blue);
        yield return Lift("enum? == null, absent", () => new Equal(Optional<Color>("left"), new Constant(null)), absentColor == null);
        yield return Lift("enum? == member, absent", () => new Equal(Optional<Color>("left"), new Constant(Color.Red)), absentColor == Color.Red);
        yield return Lift("enum? == member, present", () => new Equal(Optional<Color>("left"), new Constant(Color.Red)), (Color?)Color.Red == Color.Red, Color.Red);
        yield return Lift("enum? != member, absent", () => new NotEqual(Optional<Color>("left"), new Constant(Color.Red)), absentColor != Color.Red);

        // Binary numeric promotion survives the lift: a narrow operand promotes to int, a wider one is kept.
        yield return Lift("int? + 1, present", () => new Add(Optional<int>("n"), new Constant(1)), (int?)5 + 1, 5);
        yield return Lift("int? + 1, present zero", () => new Add(Optional<int>("n"), new Constant(1)), (int?)0 + 1, 0);
        yield return Lift("int? + 1, absent", () => new Add(Optional<int>("n"), new Constant(1)), absentInt + 1);
        yield return Lift("int? == 0, absent", () => new Equal(Optional<int>("n"), new Constant(0)), absentInt == 0);
        yield return Lift("int? == int?, both absent", () => new Equal(Optional<int>("left"), Optional<int>("right")), None<int>() == None<int>());
        yield return Lift("int? + long", () => new Add(Optional<int>("n"), Required<long>("wide")), (int?)int.MaxValue + 1L, int.MaxValue, 1L);
        yield return Lift("int? + long?", () => new Add(Optional<int>("n"), Optional<long>("wide")), (int?)int.MaxValue + (long?)1L, int.MaxValue, 1L);
        yield return Lift("int? + long, absent", () => new Add(Optional<int>("n"), Required<long>("wide")), absentInt + 1L, null, 1L);
        yield return Lift("int? < long", () => new LessThan(Optional<int>("n"), Required<long>("wide")), (int?)int.MaxValue < 2147483648L, int.MaxValue, 2147483648L);
        yield return Lift("double + int?", () => new Add(Required<double>("d"), Optional<int>("n")), 0.5d + (int?)1, 0.5d, 1);
        yield return Lift("float? + double", () => new Add(Optional<float>("f"), Required<double>("d")), (float?)1f + double.MaxValue, 1f, double.MaxValue);
        yield return Lift("short? + short?", () => new Add(Optional<short>("left"), Optional<short>("right")), (short?)30000 + (short?)30000, (short)30000, (short)30000);
        yield return Lift("short? * short?", () => new Multiply(Optional<short>("left"), Optional<short>("right")), (short?)30000 * (short?)2, (short)30000, (short)2);
        yield return Lift("short? << 1", () => new ShiftLeft(Optional<short>("n"), new Constant(1)), (short?)20000 << 1, (short)20000);
        yield return Lift("short? << 1, absent", () => new ShiftLeft(Optional<short>("n"), new Constant(1)), absentShort << 1);
        yield return Lift("byte? + byte?", () => new Add(Optional<byte>("a"), Optional<byte>("b")), (byte?)200 + (byte?)200, (byte)200, (byte)200);
        yield return Lift("1L + byte?", () => new Add(new Constant(1L), Optional<byte>("b")), 1L + (byte?)200, (byte)200);
    }

    /// <summary>The VM's value and runtime type are C#'s for the same lifted expression.</summary>
    [Test]
    [MethodDataSource(nameof(LiftCases))]
    public async Task NullableLift_IsCSharpsLiftedOperator(LiftCase lift) {
        var program = CSharpInterpreter.Compile(lift.Body());
        using var exec = CSharpInterpreter.Execute(program, s => s.SetArgs(lift.Args));
        // A Boolean result is the 0/1 word; its type is the program's root type.
        object? actual = lift.Expected is bool && program.RootClrType == typeof(bool) ? exec.RawValue != 0 : exec.Result.Value;
        await Assert.That(actual).IsEqualTo(lift.Expected).Because(lift.Name);
        await Assert.That(actual?.GetType()).IsEqualTo(lift.Expected?.GetType()).Because(lift.Name);
    }

    [Test]
    public async Task Bool_Ordering_IsRejected() {
        var flag = new Parameter("flag", TypeReference.To<bool>());
        await Assert.That(() => CSharpInterpreter.Compile(new GreaterThan(flag, new Constant(true))))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task RequiredLong_OrderingAgainstNull_IsRejected() {
        var age = new Parameter("age", TypeReference.To<long>());
        await Assert.That(() => CSharpInterpreter.Compile(new GreaterThan(age, new Constant(null))))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task OptionalDecimal_PlusDouble_IsRejected() {
        var amount = new Parameter("amount", new OptionalTypeReference(TypeReference.To<decimal>()));
        await Assert.That(() => CSharpInterpreter.Compile(new Add(amount, new Constant(1.0d))))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task OptionalULong_PlusSigned_IsRejected() {
        var wide = new Parameter("wide", new OptionalTypeReference(TypeReference.To<ulong>()));
        var narrow = new Parameter("narrow", TypeReference.To<int>());
        await Assert.That(() => CSharpInterpreter.Compile(new Add(wide, narrow)))
            .Throws<InvalidOperationException>();
    }
}