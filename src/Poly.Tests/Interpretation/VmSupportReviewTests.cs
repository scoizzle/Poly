using System.Linq.Expressions;

using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Interpretation.Vm;
using Poly.Introspection;

namespace Poly.Tests.Interpretation;

/// <summary>Cross-family review probes for Slice 16b, adopted as real tests.</summary>
public static class ProbeHost {
    public static bool AnyObj(object item, Expression<Func<object, bool>> predicate) => predicate.Compile()(item);
    public static List<IDictionary<string, object>> Rows() =>
        [new Dictionary<string, object> { ["a"] = 1L }, new Dictionary<string, object>()];
    public static long CountRows(List<IDictionary<string, object>> rows) => rows.Count;
    public static Dictionary<string, IDictionary<string, object>> Map() =>
        new() { ["k"] = new Dictionary<string, object> { ["a"] = 5L } };
    public static long EvalL(Expression<Func<object, object>> f) => Convert.ToInt64(f.Compile()("z"));
}

public class VmSupportReviewTests {
    private static AstTypeRegistry Declare(params TypeDefinitionNode[] types) {
        var analyzer = new TypeDefinitionNodeAnalyzer();
        var ctx = AnalysisContext.CreateDefault(CSharpTypeSystem.Shared);
        foreach (var type in types)
            analyzer.Analyze(ctx, type);
        return ctx.Declarations();
    }

    private static NamedTypeReference N(string name) => new(name, "Sample");

    private static TypeDefinitionNode DoubledInterface() => new(
        "IDoubled",
        "Sample",
        Form: TypeDeclarationForm.Interface,
        Properties: [new PropertyDefinitionNode("Doubled", TypeReference.To(typeof(long)))]);

    private static TypeDefinitionNode ComputedBox() => new(
        "Box",
        "Sample",
        Constructors: [
            new ConstructorDefinitionNode(
                [new Parameter("value", TypeReference.To(typeof(long)))],
                new Block([new Assignment(new Member(new ThisReference(), "_value"), new Parameter("value"))]))
        ],
        Interfaces: [N("IDoubled")],
        Fields: [new FieldDefinitionNode("_value", TypeReference.To(typeof(long)))],
        Properties: [
            new PropertyDefinitionNode(
                "Doubled",
                TypeReference.To(typeof(long)),
                Getter: new PropertyGetterDefinitionNode(
                    new Add(new Member(new ThisReference(), "_value"), new Member(new ThisReference(), "_value"))))
        ]);

    private static Member Host(string name) => new(TypeReference.To(typeof(ProbeHost)), name);

    [Test]
    public async Task InterfaceCall_OverloadSameArity_DispatchesByParameterTypes() {
        var iface = new TypeDefinitionNode(
            "IArea",
            "Sample",
            Form: TypeDeclarationForm.Interface,
            Methods: [
                new MethodDefinitionNode(
                    "Area",
                    TypeReference.To(typeof(long)),
                    Parameters: [new Parameter("s", TypeReference.To(typeof(long)))])
            ]);
        var sq = new TypeDefinitionNode(
            "Sq",
            "Sample",
            Constructors: [new ConstructorDefinitionNode()],
            Interfaces: [N("IArea")],
            Methods: [
                new MethodDefinitionNode(
                    "Area",
                    TypeReference.To(typeof(long)),
                    Parameters: [new Parameter("s", TypeReference.To(typeof(string)))],
                    Body: new Constant(100L)),
                new MethodDefinitionNode(
                    "Area",
                    TypeReference.To(typeof(long)),
                    Parameters: [new Parameter("s", TypeReference.To(typeof(long)))],
                    Body: new Multiply(
                        new Parameter("s", TypeReference.To(typeof(long))),
                        new Parameter("s", TypeReference.To(typeof(long)))))
            ]);
        var caller = new TypeDefinitionNode(
            "Caller",
            "Sample",
            Methods: [
                new MethodDefinitionNode(
                    "Go",
                    TypeReference.To(typeof(long)),
                    Parameters: [new Parameter("a", N("IArea"))],
                    Body: new Invoke(new Member(new Parameter("a", N("IArea")), "Area"), new Constant(3L)),
                    IsStatic: true)
            ]);
        var source = Declare(iface, sq, caller);

        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new Invoke(new Member(N("Caller"), "Go"), new New(N("Sq"))), source));

        await Assert.That(exec.GetValue<long>()).IsEqualTo(9L);
    }

    [Test]
    public async Task InterfaceProperty_ComputedGetterInImplementer_RunsBody() {
        var reader = new TypeDefinitionNode(
            "Reader",
            "Sample",
            Methods: [
                new MethodDefinitionNode(
                    "Read",
                    TypeReference.To(typeof(long)),
                    Parameters: [new Parameter("d", N("IDoubled"))],
                    Body: new Member(new Parameter("d", N("IDoubled")), "Doubled"),
                    IsStatic: true)
            ]);
        var source = Declare(DoubledInterface(), ComputedBox(), reader);

        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new Invoke(new Member(N("Reader"), "Read"), new New(N("Box"), new Constant(21L))), source));

        await Assert.That(exec.GetValue<long>()).IsEqualTo(42L);
    }

    [Test]
    public async Task ComputedGetter_InQuotedLambda_FailsClosed() {
        var source = Declare(DoubledInterface(), ComputedBox());
        var box = new Variable("box");
        var x = new Parameter("x", TypeReference.To(typeof(object)));
        var lambda = new Lambda([x], new Member(box, "Doubled"));
        var program = new Block([
            new Assignment(box, new New(N("Box"), new Constant(21L))),
            new Invoke(Host(nameof(ProbeHost.EvalL)), lambda)
        ], [box]);

        await Assert.That(() => CSharpInterpreter.Compile(program, source))
            .Throws<VmCompileRejectedException>();
    }

    [Test]
    public async Task ClrGenericOverBagInterface_ListCount_ReturnsTwo() {
        var rows = new Variable("rows");
        var program = new Block([
            new Assignment(rows, new Invoke(Host(nameof(ProbeHost.Rows)))),
            new Member(rows, "Count")
        ], [rows]);

        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program));

        await Assert.That(exec.GetValue<int>()).IsEqualTo(2);
    }

    [Test]
    public async Task ClrGenericOverBagInterface_PassBack_ReturnsTwo() {
        var rows = new Variable("rows");
        var program = new Block([
            new Assignment(rows, new Invoke(Host(nameof(ProbeHost.Rows)))),
            new Invoke(Host(nameof(ProbeHost.CountRows)), rows)
        ], [rows]);

        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program));

        await Assert.That(exec.GetValue<long>()).IsEqualTo(2L);
    }

    [Test]
    public async Task ClrDictionaryOverBagInterface_ContainsKey_IsTrue() {
        var map = new Variable("map");
        var program = new Block([
            new Assignment(map, new Invoke(Host(nameof(ProbeHost.Map)))),
            new Invoke(new Member(map, "ContainsKey"), new Constant("k"))
        ], [map]);

        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program));

        await Assert.That(exec.GetValue<bool>()).IsTrue();
    }

    [Test]
    public async Task InterfaceProperty_UntaggedHostBag_ComputedImplementer_FailsClosed() {
        var source = Declare(DoubledInterface(), ComputedBox());
        var d = new Parameter("d", N("IDoubled"));
        Node body = new Member(d, "Doubled");
        var analysis = CSharpInterpreter.Analyze(body, source);
        var program = Interpreter.Compile(body, analysis, [d], CompilationMode.Normal);
        var bag = new Dictionary<string, object?>(StringComparer.Ordinal) { ["_value"] = 21L };

        await Assert.That(() => CSharpInterpreter.Execute(program, s => s.SetArgs(null, bag)))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task InterfaceProperty_UntaggedHostBag_AllAutoImplementers_ReadsBagKey() {
        var iface = new TypeDefinitionNode(
            "IVal",
            "Sample",
            Form: TypeDeclarationForm.Interface,
            Properties: [new PropertyDefinitionNode("Value", TypeReference.To(typeof(long)))]);
        var auto = new TypeDefinitionNode(
            "AutoBox",
            "Sample",
            Constructors: [new ConstructorDefinitionNode()],
            Interfaces: [N("IVal")],
            Properties: [
                new PropertyDefinitionNode(
                    "Value",
                    TypeReference.To(typeof(long)),
                    Getter: new PropertyGetterDefinitionNode(),
                    Setter: new PropertySetterDefinitionNode())
            ]);
        var source = Declare(iface, auto);
        var d = new Parameter("d", N("IVal"));
        Node body = new Member(d, "Value");
        var analysis = CSharpInterpreter.Analyze(body, source);
        var program = Interpreter.Compile(body, analysis, [d], CompilationMode.Normal);
        var bag = new Dictionary<string, object?>(StringComparer.Ordinal) { ["Value"] = 42L };

        using var exec = CSharpInterpreter.Execute(program, s => s.SetArgs(null, bag));
        await Assert.That(exec.GetValue<long>()).IsEqualTo(42L);
    }

    [Test]
    public async Task CyclicStaticInit_ReentrantReadSeesDefault() {
        var a = new TypeDefinitionNode(
            "A",
            "Sample",
            Fields: [
                new FieldDefinitionNode(
                    "X",
                    TypeReference.To(typeof(long)),
                    DefaultValue: new Add(new Member(new TypeReference("Sample.B"), "Y"), new Constant(1L)),
                    IsStatic: true)
            ]);
        var b = new TypeDefinitionNode(
            "B",
            "Sample",
            Fields: [
                new FieldDefinitionNode(
                    "Y",
                    TypeReference.To(typeof(long)),
                    DefaultValue: new Add(new Member(new TypeReference("Sample.A"), "X"), new Constant(1L)),
                    IsStatic: true)
            ]);
        var source = Declare(a, b);
        var x = new Variable("x");
        var program = new Block([
            new Assignment(x, new Member(new TypeReference("Sample.A"), "X")),
            new Add(new Multiply(x, new Constant(10L)), new Member(new TypeReference("Sample.B"), "Y"))
        ], [x]);

        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program, source));
        await Assert.That(exec.GetValue<long>()).IsEqualTo(21L);
    }

    [Test]
    public async Task FailedStaticInitializer_RerunInSameScope_ThrowsTypeInitializationException() {
        var broken = new TypeDefinitionNode(
            "Z",
            "Sample",
            Fields: [
                new FieldDefinitionNode(
                    "Zero",
                    TypeReference.To(typeof(long)),
                    DefaultValue: new Constant(0L),
                    IsStatic: true,
                    IsReadOnly: true),
                new FieldDefinitionNode(
                    "Bad",
                    TypeReference.To(typeof(long)),
                    DefaultValue: new Divide(
                        new Constant(10L),
                        new Member(new TypeReference("Sample.Z"), "Zero")),
                    IsStatic: true)
            ]);
        var source = Declare(broken);
        var read = new Member(new TypeReference("Sample.Z"), "Bad");
        var program = CSharpInterpreter.Compile(read, source);

        await Assert.That(() => CSharpInterpreter.Execute(program))
            .Throws<DivideByZeroException>();
        var second = Assert.Throws<TypeInitializationException>(() =>
            CSharpInterpreter.Execute(program));
        await Assert.That(second!.InnerException).IsTypeOf<DivideByZeroException>();
    }

    [Test]
    public async Task StaticInitializer_ConcurrentAccess_RunsOnce() {
        var k = new TypeDefinitionNode(
            "K",
            "Sample",
            Fields: [
                new FieldDefinitionNode(
                    "Hits",
                    TypeReference.To(typeof(long)),
                    DefaultValue: new Constant(0L),
                    IsStatic: true),
                new FieldDefinitionNode(
                    "Seed",
                    TypeReference.To(typeof(long)),
                    DefaultValue: new Invoke(new Member(new TypeReference("Sample.K"), "Bump")),
                    IsStatic: true)
            ],
            Methods: [
                new MethodDefinitionNode(
                    "Bump",
                    TypeReference.To(typeof(long)),
                    Body: new Block([
                        new Assignment(
                            new Member(new TypeReference("Sample.K"), "Hits"),
                            new Add(new Member(new TypeReference("Sample.K"), "Hits"), new Constant(1L))),
                        new Return(new Constant(10L))
                    ]),
                    IsStatic: true)
            ]);
        var source = Declare(k);
        var scope = new VmStaticScope();
        Node readSeed = new Member(new TypeReference("Sample.K"), "Seed");
        Node readHits = new Member(new TypeReference("Sample.K"), "Hits");

        var compiled = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => (
            Seed: Interpreter.Compile(
                readSeed, CSharpInterpreter.Analyze(readSeed, source), CompilationMode.Normal, scope),
            Hits: Interpreter.Compile(
                readHits, CSharpInterpreter.Analyze(readHits, source), CompilationMode.Normal, scope)))));

        var reads = await Task.WhenAll(compiled.SelectMany(pair => new[] {
            Task.Run(() => { using var e = CSharpInterpreter.Execute(pair.Seed); return e.GetValue<long>(); }),
            Task.Run(() => { using var e = CSharpInterpreter.Execute(pair.Hits); return e.GetValue<long>(); })
        }));

        using var final = CSharpInterpreter.Execute(compiled[0].Hits);
        await Assert.That(final.GetValue<long>()).IsEqualTo(1L);
        await Assert.That(reads.Contains(99L)).IsFalse();
    }

    [Test]
    public async Task StaticInitializer_RepeatedReadsInOneScope_RunsOnce() {
        var k = new TypeDefinitionNode(
            "K",
            "Sample",
            Fields: [
                new FieldDefinitionNode(
                    "Hits",
                    TypeReference.To(typeof(long)),
                    DefaultValue: new Constant(0L),
                    IsStatic: true),
                new FieldDefinitionNode(
                    "Seed",
                    TypeReference.To(typeof(long)),
                    DefaultValue: new Invoke(new Member(new TypeReference("Sample.K"), "Bump")),
                    IsStatic: true)
            ],
            Methods: [
                new MethodDefinitionNode(
                    "Bump",
                    TypeReference.To(typeof(long)),
                    Body: new Block([
                        new Assignment(
                            new Member(new TypeReference("Sample.K"), "Hits"),
                            new Add(new Member(new TypeReference("Sample.K"), "Hits"), new Constant(1L))),
                        new Return(new Constant(10L))
                    ]),
                    IsStatic: true)
            ]);
        var source = Declare(k);
        var scope = new VmStaticScope();
        Node readSeed = new Member(new TypeReference("Sample.K"), "Seed");
        Node readHits = new Member(new TypeReference("Sample.K"), "Hits");
        var seedProgram = Interpreter.Compile(
            readSeed, CSharpInterpreter.Analyze(readSeed, source), CompilationMode.Normal, scope);
        var hitsProgram = Interpreter.Compile(
            readHits, CSharpInterpreter.Analyze(readHits, source), CompilationMode.Normal, scope);

        long a, b, c, d;
        using (var e = CSharpInterpreter.Execute(seedProgram)) a = e.GetValue<long>();
        using (var e = CSharpInterpreter.Execute(seedProgram)) b = e.GetValue<long>();
        using (var e = CSharpInterpreter.Execute(hitsProgram)) c = e.GetValue<long>();
        using (var e = CSharpInterpreter.Execute(seedProgram)) d = e.GetValue<long>();

        await Assert.That((a, b, c, d)).IsEqualTo((10L, 10L, 1L, 10L));
    }
}
