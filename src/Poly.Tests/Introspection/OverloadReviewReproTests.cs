using Poly.Extensions.CSharp;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Tests.Introspection;

public class OverloadReviewReproTests {
    private static ITypeDefinition Clr(Type type) => ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(type);

    private static async Task Runs(string source, string expected) {
        var run = CSharpScript.Run(source);
        await Assert.That(run.Success).IsTrue().Because(string.Join(" | ", run.Diagnostics));
        await Assert.That(run.Value).IsEqualTo(expected);
    }

    // R1
    [Test]
    [Arguments("System.ArgumentNullException.ThrowIfNull(0); 42")]
    [Arguments("int a = 0; System.ArgumentNullException.ThrowIfNull(a); 42")]
    [Arguments("byte a = 0; System.ArgumentNullException.ThrowIfNull(a); 42")]
    [Arguments("sbyte a = 0; System.ArgumentNullException.ThrowIfNull(a); 42")]
    [Arguments("short a = 0; System.ArgumentNullException.ThrowIfNull(a); 42")]
    [Arguments("ushort a = 0; System.ArgumentNullException.ThrowIfNull(a); 42")]
    [Arguments("char a = 'c'; System.ArgumentNullException.ThrowIfNull(a); 42")]
    public async Task ThrowIfNull_ZeroInt_BindsThePublicObjectOverload_AsCSharp(string source) => await Runs(source, "42");

    [Test]
    public async Task TimeSpanFromMicroseconds_UInt64_BindsPublicOverload() {
        var run = CSharpScript.Run("System.TimeSpan.FromMicroseconds(5000000UL).TotalSeconds");
        await Assert.That(run.Success).IsTrue().Because(string.Join(" | ", run.Diagnostics));
        await Assert.That(run.Value).IsEqualTo("5");
    }

    // R2
    [Test]
    [Arguments("byte a = 7;", "a")]
    [Arguments("", "5")]
    public async Task Method_LongVersusNullableUInt_BindsLong_AsCSharp(string local, string argument) {
        await Assert.That(argument == "5"
            ? CSharpCallOracle.ChosenExpression([typeof(uint?), typeof(long)], "5")
            : CSharpCallOracle.Chosen([typeof(uint?), typeof(long)], typeof(byte))).IsEqualTo("long");
        await Runs($$"""
            public class T {
                public T() { }
                public string M(uint? x) => "uint?";
                public string M(long x) => "long";
                public string Run() { {{local}} return this.M({{argument}}); }
            }
            new T().Run();
            """, "\"long\"");
    }

    [Test]
    public async Task Constructor_LongVersusNullableUInt_BindsLong_AsCSharp() => await Runs("""
        public class T {
            public int V;
            public T(uint? x) { this.V = 1; }
            public T(long x) { this.V = 2; }
        }
        public class H {
            public H() { }
            public int Run() { byte a = 7; var t = new T(a); return t.V; }
        }
        new H().Run();
        """, "2");

    [Test]
    public async Task BaseConstructor_LongVersusNullableUInt_BindsLong_AsCSharp() => await Runs("""
        public class A {
            public int V;
            public A(uint? x) { this.V = 1; }
            public A(long x) { this.V = 2; }
        }
        public class B : A {
            public B() : base((byte)7) { }
            public int Run() => this.V;
        }
        new B().Run();
        """, "2");

    // R3
    [Test]
    public async Task Method_NullableIntVersusIComparable_BindsNullable_AsCSharp() {
        await Assert.That(CSharpCallOracle.Chosen([typeof(int?), typeof(IComparable)], typeof(int))).IsEqualTo("int?");
        await Runs("""
            public class T {
                public T() { }
                public string M(int? x) => "int?";
                public string M(System.IComparable x) => "IComparable";
                public string Run() { int a = 7; return this.M(a); }
            }
            new T().Run();
            """, "\"int?\"");
    }

    [Test]
    public async Task Constructor_NullableIntVersusIComparable_BindsNullable_AsCSharp() => await Runs("""
        public class T {
            public int V;
            public T(int? x) { this.V = 1; }
            public T(System.IComparable x) { this.V = 2; }
        }
        public class H {
            public H() { }
            public int Run() { int a = 7; return new T(a).V; }
        }
        new H().Run();
        """, "1");

    // (a) constructor constants compete as C# does.
    [Test]
    public async Task ConstantArgument_Constructor_UInt64VersusDecimal_BindsUInt64_AsCSharp() => await Runs("""
        public class C {
            public string V;
            public C(ulong x) { this.V = "ulong"; }
            public C(decimal x) { this.V = "decimal"; }
        }
        new C(5).V;
        """, "\"ulong\"");

    [Test]
    public async Task NullableValueToImplementedInterface_IsImplicitBoxingConversion() {
        foreach (var nullable in new[] { typeof(int?), typeof(uint?), typeof(long?), typeof(ulong?), typeof(decimal?) }) {
            var conversion = CSharpTypeSystem.Shared.Conversion(Clr(nullable), Clr(typeof(IComparable)));
            await Assert.That(conversion).IsNotNull().Because($"{nullable.Name} -> IComparable");
            await Assert.That(conversion!.Kind).IsEqualTo(Poly.Introspection.ConversionOperatorKind.Implicit);
            await Assert.That(conversion.Method).IsNull();
        }
    }

    // S2: a genuine indexer tie reports CS0121 instead of taking the first.
    [Test]
    public async Task AmbiguousIndexers_ReportCS0121() {
        var typeDef = new Poly.AbstractSyntax.Nodes.TypeDefinitionNode("Idx",
            Constructors: [new Poly.AbstractSyntax.Nodes.ConstructorDefinitionNode([], new Poly.AbstractSyntax.Nodes.Block([]))],
            Properties: [
                new Poly.AbstractSyntax.Nodes.PropertyDefinitionNode("Item", new Poly.AbstractSyntax.Nodes.TypeReference(typeof(string).FullName!),
                    Getter: new Poly.AbstractSyntax.Nodes.PropertyGetterDefinitionNode(),
                    IndexParameters: [new Poly.AbstractSyntax.Nodes.Parameter("x", new Poly.AbstractSyntax.Nodes.TypeReference(typeof(decimal).FullName!))]),
                new Poly.AbstractSyntax.Nodes.PropertyDefinitionNode("Item", new Poly.AbstractSyntax.Nodes.TypeReference(typeof(string).FullName!),
                    Getter: new Poly.AbstractSyntax.Nodes.PropertyGetterDefinitionNode(),
                    IndexParameters: [new Poly.AbstractSyntax.Nodes.Parameter("x", new Poly.AbstractSyntax.Nodes.TypeReference(typeof(double).FullName!))]),
            ]);
        var access = new Poly.AbstractSyntax.Nodes.IndexAccess(
            new Poly.AbstractSyntax.Nodes.New(new Poly.AbstractSyntax.Nodes.TypeReference("Idx")),
            new Poly.AbstractSyntax.Nodes.Constant(7L));
        var errors = CSharpInterpreter.Analyze(new Poly.AbstractSyntax.Nodes.Block([typeDef, access])).Diagnostics
            .Where(static d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error)
            .Select(static d => d.Code!).ToArray();
        await Assert.That(errors).IsEquivalentTo(new[] { "CS0121" });
    }

    // R4
    [Test]
    public async Task StringBuilderAppendLine_NullLiteral_Runs_AsCSharp() =>
        await Runs("var b = new System.Text.StringBuilder(); b.AppendLine(null); b.Length", "1");

    [Test]
    public async Task SignedUnsignedNullableGrid_MatchesRoslyn() {
        (Type First, Type Second, Type Argument, string? Expression, string Expected)[] rows = [
            (typeof(uint?), typeof(long), typeof(byte), null, "long"),
            (typeof(long), typeof(uint?), typeof(byte), null, "long"),
            (typeof(uint?), typeof(long), typeof(int), "5", "long"),
            (typeof(uint?), typeof(int), typeof(byte), null, "int"),
            (typeof(int), typeof(uint?), typeof(byte), null, "int"),
            (typeof(uint?), typeof(short), typeof(byte), null, "short"),
            (typeof(short), typeof(uint?), typeof(byte), null, "short"),
            (typeof(long?), typeof(ulong?), typeof(uint), null, "long?"),
            (typeof(long?), typeof(uint?), typeof(byte), null, "uint?"),
            (typeof(long?), typeof(ulong), typeof(uint), null, "long?"),
            (typeof(long), typeof(ulong?), typeof(uint), null, "long"),
            (typeof(int?), typeof(IComparable), typeof(int), null, "int?"),
            (typeof(uint?), typeof(IComparable), typeof(uint), null, "uint?"),
            (typeof(long?), typeof(IComparable), typeof(long), null, "long?"),
            (typeof(ulong?), typeof(IComparable), typeof(ulong), null, "ulong?"),
            (typeof(decimal?), typeof(IComparable), typeof(decimal), null, "decimal?"),
        ];
        foreach (var (first, second, argument, expression, expected) in rows) {
            var chosen = expression is null
                ? CSharpCallOracle.Chosen([first, second], argument)
                : CSharpCallOracle.ChosenExpression([first, second], expression);
            await Assert.That(chosen).IsEqualTo(expected);
            var expectedSign = expected == DisplayName(first) ? 1 : -1;
            var comparison = ((ITypeSystem)CSharpTypeSystem.Shared)
                .CompareConversionTargets(Clr(first), Clr(second));
            await Assert.That(Math.Sign(comparison)).IsEqualTo(expectedSign)
                .Because($"{DisplayName(first)} vs {DisplayName(second)} for {DisplayName(argument)}");
        }
    }

    // (b) open generic CLR overloads do not win over the non-generic overload for null.
    [Test]
    [Arguments("Sort")]
    [Arguments("Reverse")]
    public async Task ArrayNull_DoesNotBindOpenGenericOverload(string name) {
        var invoke = new Invoke(new Member(new Poly.AbstractSyntax.Nodes.TypeReference(typeof(Array).FullName!), name),
            new Poly.AbstractSyntax.Nodes.Constant(null));
        var analysis = CSharpInterpreter.Analyze(invoke);
        var method = analysis.GetResolvedMember(invoke) as ClrMethod;
        await Assert.That(method).IsNotNull();
        await Assert.That(method!.MethodInfo.IsGenericMethod).IsFalse();
        await Assert.That(method.MethodInfo.ContainsGenericParameters).IsFalse();
        await Assert.That(() => CSharpInterpreter.Compile(invoke, analysis)).ThrowsNothing();
    }

    private static string DisplayName(Type type) =>
        Nullable.GetUnderlyingType(type) is { } underlying
            ? DisplayName(underlying) + "?"
            : type == typeof(int) ? "int"
            : type == typeof(uint) ? "uint"
            : type == typeof(long) ? "long"
            : type == typeof(ulong) ? "ulong"
            : type == typeof(short) ? "short"
            : type == typeof(byte) ? "byte"
            : type == typeof(decimal) ? "decimal"
            : type.Name;
}
