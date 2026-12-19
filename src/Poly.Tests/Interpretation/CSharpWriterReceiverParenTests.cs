using System.Reflection;

using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Introspection;

namespace Poly.Tests.Interpretation;

/// <summary>
/// #1208: a member access (and the other primary-position postfix slots) must keep the
/// parentheses its receiver needs. Without them C# re-associates the tail, for example
/// <c>(v + 1).ToString()</c> prints as <c>v + 1.ToString()</c>.
/// </summary>
public class CSharpWriterReceiverParenTests {
    [Test]
    public async Task ReadWrite_MemberAccessOnBinaryReceiver_KeepsParentheses_AndExecutesPrintedText() {
        const string source =
            "public class C\n" +
            "{\n" +
            "    public string M(long v)\n" +
            "    {\n" +
            "        return (v + 1).ToString();\n" +
            "    }\n" +
            "}";

        var read = CSharpLanguage.Read(source);
        var printed = CSharpLanguage.Write(read);

        await Assert.That(printed).Contains("(v + 1).ToString()").Because(printed);
        await Assert.That(CSharpLanguage.Write(CSharpLanguage.Read(printed))).IsEqualTo(printed);

        var vm = CSharpScript.Run("class C { C() { } string M(long v) { return (v + 1).ToString(); } } new C().M(41);");
        await Assert.That(vm.Success).IsTrue().Because(string.Join("; ", vm.Diagnostics));
        await Assert.That(vm.Value).IsEqualTo("\"42\"");

        var assembly = ExportedCSharp.CompileAndLoad(printed, nameof(CSharpWriterReceiverParenTests));
        var type = assembly.GetType("C")!;
        var instance = Activator.CreateInstance(type)!;
        var result = type.GetMethod("M")!.Invoke(instance, [41L]);
        await Assert.That(result).IsEqualTo("42");
    }

    public static IEnumerable<OperatorKind> OperatorKinds() => Enum.GetValues<OperatorKind>();

    private static (Node Receiver, bool NeedsParens) ReceiverFor(OperatorKind kind) => kind switch {
        OperatorKind.UnaryPlus => (new Variable("a"), false),
        OperatorKind.UnaryMinus => (new UnaryMinus(new Variable("a")), true),
        OperatorKind.Not => (new Not(new Variable("a")), true),
        OperatorKind.BitwiseNot => (new BitwiseNot(new Variable("a")), true),
        OperatorKind.Add => (new Add(new Variable("a"), new Variable("b")), true),
        OperatorKind.Subtract => (new Subtract(new Variable("a"), new Variable("b")), true),
        OperatorKind.Multiply => (new Multiply(new Variable("a"), new Variable("b")), true),
        OperatorKind.Divide => (new Divide(new Variable("a"), new Variable("b")), true),
        OperatorKind.Modulo => (new Modulo(new Variable("a"), new Variable("b")), true),
        OperatorKind.Equal => (new Equal(new Variable("a"), new Variable("b")), true),
        OperatorKind.NotEqual => (new NotEqual(new Variable("a"), new Variable("b")), true),
        OperatorKind.LessThan => (new LessThan(new Variable("a"), new Variable("b")), true),
        OperatorKind.LessThanOrEqual => (new LessThanOrEqual(new Variable("a"), new Variable("b")), true),
        OperatorKind.GreaterThan => (new GreaterThan(new Variable("a"), new Variable("b")), true),
        OperatorKind.GreaterThanOrEqual => (new GreaterThanOrEqual(new Variable("a"), new Variable("b")), true),
        OperatorKind.And => (new And(new Variable("a"), new Variable("b")), true),
        OperatorKind.Or => (new Or(new Variable("a"), new Variable("b")), true),
        OperatorKind.BitwiseAnd => (new BitwiseAnd(new Variable("a"), new Variable("b")), true),
        OperatorKind.BitwiseOr => (new BitwiseOr(new Variable("a"), new Variable("b")), true),
        OperatorKind.BitwiseXor => (new BitwiseXor(new Variable("a"), new Variable("b")), true),
        OperatorKind.ShiftLeft => (new ShiftLeft(new Variable("a"), new Variable("b")), true),
        OperatorKind.ShiftRight => (new ShiftRight(new Variable("a"), new Variable("b")), true),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    [Test]
    [MethodDataSource(nameof(OperatorKinds))]
    public async Task MemberAccess_OnEveryOperatorKind_KeepsRequiredParenthesesAndRoundTrips(OperatorKind kind) {
        var (receiver, needsParens) = ReceiverFor(kind);
        var member = new Member(receiver, "ToString");
        var inner = ExpressionText(receiver);
        var expected = needsParens ? $"return ({inner}).ToString;" : $"return {inner}.ToString;";

        var printed = CSharpLanguage.Write(new Return(member));

        await Assert.That(printed).IsEqualTo(expected);
        await AssertMemberRoundTrips(member, printed);
    }

    public static IEnumerable<(string Name, Node Receiver, string Expected)> OtherNonPrimaryReceivers() {
        yield return ("conditional",
            new Conditional(new Variable("c"), new Variable("a"), new Variable("b")),
            "return (c ? a : b).ToString;");
        yield return ("cast",
            new TypeCast(new Variable("v"), TypeReference.To<int>()),
            "return ((int)v).ToString;");
        yield return ("lambda",
            new Lambda([new Parameter("x")], new Variable("x")),
            "return (x => x).ToString;");
        yield return ("assignment",
            new Assignment(new Variable("a"), new Variable("b")),
            "return (a = b).ToString;");
        yield return ("is",
            new TypeIs(new Variable("v"), TypeReference.To<int>()),
            "return (v is int).ToString;");
        yield return ("as",
            new TypeAs(new Variable("v"), TypeReference.To<int>()),
            "return (v as int).ToString;");
        yield return ("coalesce",
            new Coalesce(new Variable("a"), new Variable("b")),
            "return (a ?? b).ToString;");
        yield return ("await",
            new Await(new Variable("t")),
            "return (await t).ToString;");
        yield return ("throw",
            new ThrowExpression(new Variable("e")),
            "return (throw e).ToString;");
    }

    [Test]
    [MethodDataSource(nameof(OtherNonPrimaryReceivers))]
    public async Task MemberAccess_OnOtherNonPrimaryReceivers_KeepsRequiredParenthesesAndRoundTrips(
        (string Name, Node Receiver, string Expected) shape) {
        var member = new Member(shape.Receiver, "ToString");
        var printed = CSharpLanguage.Write(new Return(member));

        await Assert.That(printed).IsEqualTo(shape.Expected).Because(shape.Name);
        await AssertMemberRoundTrips(member, printed);
    }

    [Test]
    public async Task IndexAccess_OnCompoundReceiver_KeepsParenthesesAndRoundTrips() {
        var add = new Add(new Variable("a"), new Variable("b"));
        var index = new IndexAccess(add, new Constant(0));

        var printed = CSharpLanguage.Write(new Return(index));

        await Assert.That(printed).IsEqualTo("return (a + b)[0];");
        await AssertIndexRoundTrips(index, printed);
    }

    [Test]
    public async Task Invoke_OnCompoundReceiver_KeepsParenthesesAndRoundTrips() {
        var add = new Add(new Variable("a"), new Variable("b"));
        var invoke = new Invoke(add, new Constant(1));

        var printed = CSharpLanguage.Write(new Return(invoke));

        await Assert.That(printed).IsEqualTo("return (a + b)(1);");
        await AssertInvokeRoundTrips(invoke, printed);
    }

    [Test]
    public async Task NullForgiving_OnCompoundReceiver_KeepsParenthesesAndRoundTrips() {
        var add = new Add(new Variable("a"), new Variable("b"));
        var forgiving = new NullForgiving(add);

        var printed = CSharpLanguage.Write(new Return(forgiving));

        await Assert.That(printed).IsEqualTo("return (a + b)!;");
        await AssertNullForgivingRoundTrips(forgiving, printed);
    }

    [Test]
    public async Task ReadWrite_ConditionalAccessOnCompoundReceiver_KeepsParenthesesAndRoundTrips() {
        const string source = "class C { string M(long a, long b) { return (a + b)?.ToString(); } }";

        var printed = CSharpLanguage.Write(CSharpLanguage.Read(source));

        await Assert.That(printed).Contains("(a + b).ToString()").Because(printed);
        await Assert.That(CSharpLanguage.Write(CSharpLanguage.Read(printed))).IsEqualTo(printed);
    }

    [Test]
    public async Task ReadWrite_IndexAccessOnParenthesizedArrayCreation_KeepsParentheses_AndCompiles() {
        const string source = "public class C\n{\n    public int M()\n    {\n        return (new int[5])[0];\n    }\n}";

        var printed = CSharpLanguage.Write(CSharpLanguage.Read(source));

        await Assert.That(printed).Contains("(new int[5])[0]").Because(printed);
        await Assert.That(CSharpLanguage.Write(CSharpLanguage.Read(printed))).IsEqualTo(printed);
        var assembly = ExportedCSharp.CompileAndLoad(printed, nameof(ReadWrite_IndexAccessOnParenthesizedArrayCreation_KeepsParentheses_AndCompiles));
        var type = assembly.GetType("C")!;
        await Assert.That(type.GetMethod("M")!.Invoke(Activator.CreateInstance(type)!, [])).IsEqualTo(0);
    }

    [Test]
    public async Task MemberAccess_OnArrayCreation_StaysUnbracketed() {
        var member = new Member(new NewArray(TypeReference.To(typeof(int)), new Constant(5)), "Length");

        var printed = CSharpLanguage.Write(new Return(member));

        await Assert.That(printed).IsEqualTo("return new int[5].Length;");
    }

    [Test]
    public async Task MemberAccess_OnNegativeConstant_KeepsParentheses() {
        var printed = CSharpLanguage.Write(new Return(new Invoke(new Member(new Constant(-1), "ToString"))));

        await Assert.That(printed).IsEqualTo("return (-1).ToString();");
    }

    [Test]
    public async Task MemberAccess_OnBlockReceiver_FailsClosed() {
        var block = new Block([new Constant(1L)]);
        var member = new Member(block, "ToString");

        var error = Assert.Throws<InvalidOperationException>(() => CSharpLanguage.Write(member));

        await Assert.That(error.Message).Contains(nameof(Block));
        await Assert.That(error.Message).Contains(block.Id.ToString());
    }

    private static string ExpressionText(Node node) {
        var printed = CSharpLanguage.Write(new Return(node));
        return printed["return ".Length..^";".Length];
    }

    private static async Task AssertMemberRoundTrips(Member member, string printed) {
        var unit = CSharpLanguage.Read($"class C {{ object M() {{ {printed} }} }}");
        var reread = ReadReturn(unit) as Member;
        await Assert.That(reread).IsNotNull();
        await Assert.That(Shape(reread!)).IsEqualTo(Shape(member));
        await AssertWriteReadIdempotent(unit);
    }

    private static async Task AssertIndexRoundTrips(IndexAccess index, string printed) {
        var unit = CSharpLanguage.Read($"class C {{ object M() {{ {printed} }} }}");
        var reread = ReadReturn(unit) as IndexAccess;
        await Assert.That(reread).IsNotNull();
        await Assert.That(Shape(reread!)).IsEqualTo(Shape(index));
        await AssertWriteReadIdempotent(unit);
    }

    private static async Task AssertInvokeRoundTrips(Invoke invoke, string printed) {
        var unit = CSharpLanguage.Read($"class C {{ object M() {{ {printed} }} }}");
        var reread = ReadReturn(unit) as Invoke;
        await Assert.That(reread).IsNotNull();
        await Assert.That(Shape(reread!)).IsEqualTo(Shape(invoke));
        await AssertWriteReadIdempotent(unit);
    }

    private static async Task AssertNullForgivingRoundTrips(NullForgiving forgiving, string printed) {
        var unit = CSharpLanguage.Read($"class C {{ object M() {{ {printed} }} }}");
        var reread = ReadReturn(unit) as NullForgiving;
        await Assert.That(reread).IsNotNull();
        await Assert.That(Shape(reread!)).IsEqualTo(Shape(forgiving));
        await AssertWriteReadIdempotent(unit);
    }

    private static Node ReadReturn(CompilationUnitNode unit) {
        var method = unit.Types.Single().Methods!.Single();
        var body = (Block)method.Body!;
        return ((Return)body.Nodes.Single()).Value!;
    }

    private static async Task AssertWriteReadIdempotent(CompilationUnitNode unit) {
        var once = CSharpLanguage.Write(unit);
        var twice = CSharpLanguage.Write(CSharpLanguage.Read(once));
        await Assert.That(twice).IsEqualTo(once);
    }

    private static string Shape(Node node) => node switch {
        Variable variable => $"Variable({variable.Name})",
        Constant constant => $"Constant({constant.Value ?? "null"})",
        Member member => $"Member({Shape(member.Value)}.{member.MemberName})",
        TypeReference type => $"TypeReference({type.TypeName})",
        Lambda lambda => $"Lambda({string.Join(",", lambda.Parameters.Select(p => p.Name))};{Shape(lambda.Body)})",
        _ => $"{node.GetType().Name}[{string.Join(",", node.Children.Select(Shape))}]",
    };
}
