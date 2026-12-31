using System.Security.Cryptography;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.Semantics;

using TUnit.Assertions.Enums;

namespace Poly.Tests.Ingestion;

public class RoslynCSharpFrontEndTests {
    private const string Prelude = """
        global using System;
        global using System.Collections.Generic;
        global using System.Runtime.CompilerServices;
        global using System.Threading.Tasks;
        struct W {
            public static implicit operator long(W w) => 1L;
            public static explicit operator W(int i) => new W();
        }
        class Counter { public static Counter operator ++(Counter c) => c; }
        class Pair { public void Deconstruct(out int a, out short b) => throw null!; }
        enum E : byte { A, B }
        [InlineArray(4)] struct Buffer { int _element; }
        union Choice(int, string);
        class A : Attribute { public A(long x) { } public object? P { get; set; } }
        class Base { public Base(long x) { } }
        class Extended : IEnumerable<int> {
            public IEnumerator<int> GetEnumerator() => throw null!;
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => throw null!;
        }
        static class Extensions { public static void Add(this Extended e, long x) { } }
        """;

    private static IngestResult ReadWithPrelude(string source, bool includeExplicit = true) {
        using var package = new RoslynPackage(("A.cs", source), ("Prelude.cs", Prelude));
        return package.Ingest(options: (RoslynCSharpFrontEnd.IncludeExplicitOption, includeExplicit ? "true" : "false"));
    }

    private static string Describe(ConversionFact fact) =>
        $"{fact.SourceType} -> {fact.TargetType}: {fact.Kind}"
        + (fact.InnerKind is ConversionKind.None ? "" : $"/{fact.InnerKind}")
        + $" {fact.Category}"
        + (fact.Traits is ConversionTraits.None ? "" : $" [{fact.Traits}]")
        + $" {fact.Site} {(fact.IsImplicit ? "implicit" : "explicit")}";

    private static IEnumerable<ConversionFact> Facts(IngestResult result) =>
        result.Conversions.Where(static fact => fact.Span.Document == "A.cs");

    private static async Task AssertFacts(string source, params string[] expected) {
        var result = ReadWithPrelude(source);
        await Assert.That(result.Coverage.Entries.Where(static entry => entry.Kind is CoverageEntryKind.DocumentHasErrors)).IsEmpty();
        await Assert.That(string.Join("\n", Facts(result).Select(Describe).Order(StringComparer.Ordinal)))
            .IsEqualTo(string.Join("\n", expected.Order(StringComparer.Ordinal)));
    }

    // One row per category. The whole list is compared, so a second fact for the same conversion fails.
    [Test]
    [Arguments("long M(int x) => x;", "int -> long: Numeric csharp.numeric.widening return implicit")]
    [Arguments("float M(int x) => x;", "int -> float: Numeric csharp.numeric.lossy [Lossy] return implicit")]
    [Arguments("byte M() => 5;", "int -> byte: Numeric csharp.numeric.constant return implicit")]
    [Arguments("byte M(int x) => (byte)x;", "int -> byte: Numeric csharp.numeric.explicit [Lossy] cast explicit")]
    [Arguments("byte M() => (byte)5;", "int -> byte: Numeric csharp.numeric.explicit [Lossy] cast explicit")]
    [Arguments("long M(int x) => (long)x;", "int -> long: Numeric csharp.numeric.widening cast explicit")]
    [Arguments("nint M(int x) => x;", "int -> nint: NativeInteger csharp.numeric.widening return implicit")]
    [Arguments("decimal M(int x) => x;", "int -> decimal: Declared csharp.numeric.widening return implicit")]
    [Arguments("E M() => 0;", "int -> E: Numeric csharp.numeric.constant return implicit")]
    [Arguments("E M(int x) => (E)x;", "int -> E: EnumNumeric csharp.enum [Lossy] cast explicit")]
    [Arguments("object M(string x) => x;", "string -> object: ReferenceOrBoxing csharp.reference return implicit")]
    [Arguments("string M(object x) => (string)x;", "object -> string: ExplicitReference csharp.reference.explicit [MayFail] cast explicit")]
    [Arguments("string? M(object x) => x as string;", "object -> string: ExplicitReference csharp.reference.explicit [MayFail] cast explicit")]
    [Arguments("T? M<T>() where T : class => this as T;", "C -> T: ExplicitReference csharp.reference.explicit [MayFail] cast explicit")]
    [Arguments("object M(int x) => x;", "int -> object: ReferenceOrBoxing csharp.boxing return implicit")]
    [Arguments("int M(object x) => (int)x;", "object -> int: ExplicitReference csharp.unboxing [MayFail] cast explicit")]
    [Arguments("int? M(int x) => x;", "int -> int?: NullableLift csharp.nullable.lift return implicit")]
    [Arguments("int M(int? x) => (int)x!;", "int? -> int: NullableUnwrap/Identity csharp.nullable.unwrap [MayFail] cast explicit")]
    [Arguments("float? M(long? x) => x;", "long? -> float?: NullableLifted/Numeric csharp.nullable.lifted [Lossy] return implicit")]
    [Arguments("byte? M() => 5;", "int -> byte?: NullableLifted/Numeric csharp.nullable.lifted return implicit")]
    [Arguments("byte? M() => (byte?)5;", "int -> byte: Numeric csharp.numeric.constant cast implicit", "byte -> byte?: NullableLift csharp.nullable.lift cast explicit")]
    [Arguments("int? M() => (int?)5;", "int -> int?: NullableLift csharp.nullable.lift cast explicit")]
    [Arguments("long? M() => (long?)5;", "int -> long: Numeric csharp.numeric.widening cast implicit", "long -> long?: NullableLift csharp.nullable.lift cast explicit")]
    [Arguments("char? M() => (char?)5;", "int -> char: Numeric csharp.numeric.explicit [Lossy] cast implicit", "char -> char?: NullableLift csharp.nullable.lift cast explicit")]
    [Arguments("decimal? M() => (decimal?)5;", "int -> decimal: Declared csharp.numeric.widening cast implicit", "decimal -> decimal?: NullableLift csharp.nullable.lift cast explicit")]
    [Arguments("nuint M() => 5;", "int -> nuint: Numeric csharp.numeric.constant return implicit")]
    [Arguments("nuint M() { const int c = 7; return c; }", "int -> nuint: Numeric csharp.numeric.constant return implicit")]
    [Arguments("nuint? M() => 5;", "int -> nuint?: NullableLifted/Numeric csharp.nullable.lifted return implicit")]
    [Arguments("nuint? M() => (nuint?)5;", "int -> nuint: Numeric csharp.numeric.constant cast implicit", "nuint -> nuint?: NullableLift csharp.nullable.lift cast explicit")]
    [Arguments("long M(W x) => x;", "W -> long: Declared csharp.user-defined return implicit")]
    [Arguments("long? M(W? x) => x;", "W? -> long?: NullableLifted/Declared csharp.nullable.lifted return implicit")]
    [Arguments("string? M() => null;", "null -> string: ReferenceOrBoxing csharp.null return implicit")]
    [Arguments("int? M() => null;", "null -> int?: BuiltIn csharp.null return implicit")]
    [Arguments("int M() => default;", "default -> int: BuiltIn csharp.default return implicit")]
    [Arguments("Action M() => N; void N() { }", "method group -> System.Action: BuiltIn csharp.method-group return implicit")]
    [Arguments("unsafe delegate*<void> M() => &N; static void N() { }", "method group -> delegate*<void>: BuiltIn csharp.method-group return implicit")]
    [Arguments("Func<int> M() => () => 1;", "lambda -> System.Func<int>: BuiltIn csharp.lambda return implicit")]
    [Arguments("System.Linq.Expressions.Expression<Func<int>> M() => () => 1;",
        "lambda -> System.Linq.Expressions.Expression<System.Func<int>>: BuiltIn csharp.lambda return implicit")]
    [Arguments("(float, object) M((int, int) x) => x;", "(int, int) -> (float, object): BuiltIn csharp.tuple [Lossy] return implicit")]
    [Arguments("FormattableString M(int x) => $\"{x}\";", "interpolated string -> System.FormattableString: BuiltIn csharp.interpolated-string return implicit")]
    [Arguments("DefaultInterpolatedStringHandler M(int x) => $\"{x}\";",
        "interpolated string -> System.Runtime.CompilerServices.DefaultInterpolatedStringHandler: BuiltIn csharp.interpolated-string-handler return implicit")]
    [Arguments("int[] M() => [1];", "collection expression -> int[]: BuiltIn csharp.collection-expression return implicit")]
    [Arguments("List<int> M() => new();", "new() -> System.Collections.Generic.List<int>: BuiltIn csharp.target-typed-new return implicit")]
    [Arguments("int M() => throw null!;", "throw -> int: BuiltIn csharp.throw return implicit", "null -> System.Exception: ReferenceOrBoxing csharp.null operand implicit")]
    [Arguments("ReadOnlySpan<char> M(string x) => x;", "string -> System.ReadOnlySpan<char>: BuiltIn csharp.span return implicit")]
    [Arguments("void M(ref Buffer x) { Span<int> y = x; }", "Buffer -> System.Span<int>: BuiltIn csharp.inline-array initializer implicit")]
    [Arguments("unsafe void* M(int* x) => x;", "int* -> void*: BuiltIn csharp.pointer return implicit")]
    [Arguments("unsafe int M(int* x) => (int)x;", "int* -> int: BuiltIn csharp.pointer [Lossy] cast explicit")]
    [Arguments("int M(dynamic x) => x;", "dynamic -> int: BuiltIn csharp.dynamic [MayFail] return implicit")]
    [Arguments("Choice M(int x) => x;", "int -> Choice: BuiltIn csharp.union return implicit")]
    [Arguments("void M() { Span<int> x = stackalloc int[2]; }", "stackalloc -> System.Span<int>: BuiltIn csharp.stackalloc initializer implicit")]
    [Arguments("long? M(bool b) => b ? 1L : null;", "conditional expression -> long?: BuiltIn csharp.conditional return implicit",
        "long -> long?: NullableLift csharp.nullable.lift return implicit", "null -> long?: BuiltIn csharp.null return implicit")]
    [Arguments("object M(bool b) => b switch { true => 1, _ => \"\" };", "switch expression -> object: BuiltIn csharp.switch return implicit",
        "int -> object: ReferenceOrBoxing csharp.boxing return implicit", "string -> object: ReferenceOrBoxing csharp.reference return implicit")]
    public async Task Conversion_OfEachCategory_IsOneFact(string member, params string[] expected) =>
        await AssertFacts($"class C {{ {member} }}", expected);

    [Test]
    // Compound assignment: the operands convert to the operator's type and the result converts back, unwritten.
    [Arguments("void M(byte b) { b += 1; }",
        "byte -> int: Numeric csharp.numeric.widening operand implicit", "int -> byte: Numeric csharp.numeric.explicit [Lossy] assignment implicit")]
    [Arguments("void M(byte? b) { b += 1; }",
        "byte? -> int?: NullableLifted/Numeric csharp.nullable.lifted operand implicit", "int -> int?: NullableLift csharp.nullable.lift operand implicit",
        "int? -> byte?: NullableLifted/Numeric csharp.nullable.lifted [Lossy] assignment implicit")]
    [Arguments("void M(byte b) { b &= 1; }",
        "byte -> int: Numeric csharp.numeric.widening operand implicit", "int -> byte: Numeric csharp.numeric.explicit assignment implicit")]
    [Arguments("void M(byte b) { b |= 1; }",
        "byte -> int: Numeric csharp.numeric.widening operand implicit", "int -> byte: Numeric csharp.numeric.explicit assignment implicit")]
    [Arguments("void M(short s, byte b) { s += b; }",
        "short -> int: Numeric csharp.numeric.widening operand implicit", "byte -> int: Numeric csharp.numeric.widening operand implicit",
        "int -> short: Numeric csharp.numeric.explicit [Lossy] assignment implicit")]
    [Arguments("void M(int i, byte b, Counter c) { i += b; b++; c++; }", "byte -> int: Numeric csharp.numeric.widening operand implicit")]
    // foreach: the element converts to the variable's type, unwritten even where only a cast could state it.
    [Arguments("void M(List<object> x) { foreach (string s in x) { } }", "object -> string: ExplicitReference csharp.reference.explicit [MayFail] foreach implicit")]
    [Arguments("void M(List<int> x) { foreach (long s in x) { } }", "int -> long: Numeric csharp.numeric.widening foreach implicit")]
    [Arguments("void M(List<W> x) { foreach (double s in x) { } }",
        "W -> long: Declared csharp.user-defined foreach implicit", "long -> double: Numeric csharp.numeric.lossy [Lossy] foreach implicit")]
    [Arguments("async Task M(IAsyncEnumerable<int> x) { await foreach (long s in x) { } }", "int -> long: Numeric csharp.numeric.widening foreach implicit")]
    // An array is read by index: its element is converted, and never unboxed from IEnumerator.Current.
    [Arguments("void M(int[] x) { foreach (long s in x) { } }",
        "int[] -> System.Collections.IEnumerable: ReferenceOrBoxing csharp.reference foreach implicit", "int -> long: Numeric csharp.numeric.widening foreach implicit")]
    [Arguments("void M(List<(int, int)> x) { foreach ((long a, var b) in x) { } }", "int -> long: Numeric csharp.numeric.widening foreach implicit")]
    // Deconstruction: a literal's elements are conversions of their own, any other source's are stated by the model.
    [Arguments("void M(long a, object b) { (a, b) = (1, 2); }",
        "int -> long: Numeric csharp.numeric.widening assignment implicit", "int -> object: ReferenceOrBoxing csharp.boxing assignment implicit")]
    [Arguments("void M((int, (int, int)) t) { (long a, (var b, object c)) = t; }",
        "int -> long: Numeric csharp.numeric.widening assignment implicit", "int -> object: ReferenceOrBoxing csharp.boxing assignment implicit")]
    [Arguments("void M(Pair p) { (long a, int b) = p; }",
        "int -> long: Numeric csharp.numeric.widening assignment implicit", "short -> int: Numeric csharp.numeric.widening assignment implicit")]
    // Values another operation converts itself.
    [Arguments("void M(int? x) { x ??= 1; }", "int -> int?: NullableLift csharp.nullable.lift assignment implicit")]
    [Arguments("void M(long? x, int y) { x ??= y; }", "int -> long: Numeric csharp.numeric.widening assignment implicit",
        "long -> long?: NullableLift csharp.nullable.lift assignment implicit")]
    [Arguments("void M(string x, int? y, int? z) { x ??= \"\"; y ??= z; }")]
    [Arguments("List<double> M(List<W> x) => [.. x];", "collection expression -> System.Collections.Generic.List<double>: BuiltIn csharp.collection-expression return implicit",
        "W -> long: Declared csharp.user-defined initializer implicit", "long -> double: Numeric csharp.numeric.lossy [Lossy] initializer implicit")]
    [Arguments("void M(int[] x) { Extended e = [.. x]; }", "collection expression -> Extended: BuiltIn csharp.collection-expression initializer implicit",
        "int -> long: Numeric csharp.numeric.widening initializer implicit")]
    // A delegate made from another delegate, and an operator left to run time.
    [Arguments("Action<int> M(Action<int> x) => new Action<int>(x);")]
    [Arguments("void M(byte x, dynamic y) { x += y; }", "dynamic -> byte: BuiltIn csharp.dynamic [MayFail] assignment implicit")]
    [Arguments("void M(int[] x) { Bag b = [.. x]; } class Bag : List<int> { public void Add(long x) { } }",
        "collection expression -> C.Bag: BuiltIn csharp.collection-expression initializer implicit",
        "int -> long: Numeric csharp.numeric.widening initializer implicit")]
    [Arguments("void M(int[] x) { Sum s = [.. x]; } class Sum : IEnumerable<int> { public IEnumerator<int> GetEnumerator() => null!; System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!; public void Add(long x) { } }",
        "collection expression -> C.Sum: BuiltIn csharp.collection-expression initializer implicit",
        "int -> long: Numeric csharp.numeric.widening initializer implicit",
        "null -> System.Collections.Generic.IEnumerator<int>: ReferenceOrBoxing csharp.null return implicit",
        "null -> System.Collections.IEnumerator: ReferenceOrBoxing csharp.null return implicit")]
    [Arguments("long M(int? x, long y) => x ?? y;", "int -> long: Numeric csharp.numeric.widening return implicit")]
    [Arguments("long[] M(int[] x) => [.. x];",
        "collection expression -> long[]: BuiltIn csharp.collection-expression return implicit", "int -> long: Numeric csharp.numeric.widening initializer implicit")]
    // A user-defined operator with a standard conversion on either side is two facts, each once.
    [Arguments("double M(W x) => x;",
        "W -> long: Declared csharp.user-defined return implicit", "long -> double: Numeric csharp.numeric.lossy [Lossy] return implicit")]
    [Arguments("W M(byte x) => (W)x;",
        "byte -> int: Numeric csharp.numeric.widening cast implicit", "int -> W: Declared csharp.user-defined cast explicit")]
    [Arguments("int M(W x) => (int)x;",
        "W -> long: Declared csharp.user-defined cast implicit", "long -> int: Numeric csharp.numeric.explicit [Lossy] cast explicit")]
    [Arguments("void M(int x) { void Local() { Action a = () => Take(x); } } void Take(long x) { }",
        "lambda -> System.Action: BuiltIn csharp.lambda initializer implicit", "int -> long: Numeric csharp.numeric.widening argument implicit")]
    // A value receiver is boxed only when a class declares the member; int overrides ToString.
    [Arguments("Type M(int x) => x.GetType();", "int -> object: ReferenceOrBoxing csharp.boxing operand implicit")]
    [Arguments("bool M(DayOfWeek x) => x.Equals(null);", "System.DayOfWeek -> System.Enum: ReferenceOrBoxing csharp.boxing operand implicit",
        "null -> object: ReferenceOrBoxing csharp.null argument implicit")]
    [Arguments("Func<Type> M(int x) => x.GetType;", "int -> object: ReferenceOrBoxing csharp.boxing operand implicit",
        "method group -> System.Func<System.Type>: BuiltIn csharp.method-group return implicit")]
    [Arguments("string M(int x, string y) => x.ToString() + y.ToString();")]
    // The compiler types a tuple literal by its target; it states the literal's own conversion only when the names differ.
    [Arguments("(long, object) M() => (1, 2);",
        "int -> long: Numeric csharp.numeric.widening return implicit", "int -> object: ReferenceOrBoxing csharp.boxing return implicit")]
    [Arguments("(long a, object b) M() => (1, 2);", "(int, int) -> (long a, object b): BuiltIn csharp.tuple return implicit",
        "int -> long: Numeric csharp.numeric.widening return implicit", "int -> object: ReferenceOrBoxing csharp.boxing return implicit")]
    public async Task HiddenOrNestedConversion_IsEachCountedOnce(string member, params string[] expected) =>
        await AssertFacts($"class C {{ {member} }}", expected);

    [Test]
    public async Task SwitchExpression_ConstantArms_TargetTypedToShort_AreNotLossy() =>
        await AssertFacts("class C { static short M(bool b) => b switch { true => 0, false => 1 }; }",
            "int -> short: Numeric csharp.numeric.constant return implicit",
            "int -> short: Numeric csharp.numeric.constant return implicit");

    [Test]
    public async Task SwitchExpression_NaturalType_StillConvertsAtTheConsumer() =>
        await AssertFacts("class C { static long M(bool b) => b switch { true => 1, false => 2 }; }",
            "int -> long: Numeric csharp.numeric.widening return implicit");

    [Test]
    public async Task CompoundAssignment_SmallIntegralBitwise_ResultConversion_IsNotLossy() =>
        await AssertFacts("class C { static byte N(byte a, byte b) { a ^= b; return a; } }",
            "byte -> int: Numeric csharp.numeric.widening operand implicit",
            "byte -> int: Numeric csharp.numeric.widening operand implicit",
            "int -> byte: Numeric csharp.numeric.explicit assignment implicit");

    [Test]
    [Arguments("void M(byte b) { b += 1; }",
        "byte -> int: Numeric csharp.numeric.widening operand implicit", "int -> byte: Numeric csharp.numeric.explicit [Lossy] assignment implicit")]
    [Arguments("void M(short s, byte b) { s += b; }",
        "short -> int: Numeric csharp.numeric.widening operand implicit", "byte -> int: Numeric csharp.numeric.widening operand implicit",
        "int -> short: Numeric csharp.numeric.explicit [Lossy] assignment implicit")]
    [Arguments("void M(sbyte a, sbyte b) { a += b; }",
        "sbyte -> int: Numeric csharp.numeric.widening operand implicit", "sbyte -> int: Numeric csharp.numeric.widening operand implicit",
        "int -> sbyte: Numeric csharp.numeric.explicit [Lossy] assignment implicit")]
    [Arguments("void M(byte b) { b <<= 1; }",
        "byte -> int: Numeric csharp.numeric.widening operand implicit", "int -> byte: Numeric csharp.numeric.explicit [Lossy] assignment implicit")]
    public async Task CompoundAssignment_OutOfRangeOrOverflowing_StaysLossy(string member, params string[] expected) =>
        await AssertFacts($"class C {{ {member} }}", expected);

    [Test]
    [Arguments("void M(int x) => N(x); void N(long x) { }", "argument")]
    [Arguments("void M(byte x) => N(1, x); void N(params long[] x) { }", "argument,argument")]
    [Arguments("long M(int x) { return x; }", "return")]
    [Arguments("IEnumerable<long> M(int x) { yield return x; }", "return")]
    [Arguments("void M(int x) { long y = x; }", "initializer")]
    [Arguments("void M(int x) { var y = new long[] { x }; }", "initializer")]
    [Arguments("void M(int x) { var y = new List<long> { x }; }", "initializer")]
    [Arguments("void M(int x) { var y = new A(1L) { P = x }; }", "initializer")]
    [Arguments("void M(int x, long y) { y = x; }", "assignment")]
    [Arguments("bool M(int x, long y) => x < y;", "operand")]
    [Arguments("bool M(short x) => x is 5;", "operand")]
    [Arguments("void M(short x) { switch (x) { case 5: break; } }", "operand")]
    [Arguments("long M(bool b, int x) => (b ? x : 2L);", "return")]
    [Arguments("void M(bool b, int x) => N(b switch { true => x, _ => 2L }); void N(long x) { }", "argument")]
    [Arguments("object M(bool b, int x) => (object)(b ? x : 2L);", "cast,cast")]
    [Arguments("long M(long? y, int x) => y ?? x;", "return")]
    public async Task Site_IsWhereTheValueGoes(string member, string sites) =>
        await Assert.That(string.Join(",", Facts(ReadWithPrelude($"class C {{ {member} }}")).Select(static fact => fact.Site))).IsEqualTo(sites);

    [Test]
    public async Task Member_ForEachKindOfRoot_IsItsDeclaration() {
        const string source = """
            [assembly: A(1)]
            namespace N;
            [A(2)] class C<[A(3)] T>(int q) : Base(q) {
                [A(4)] long f = 5, g = 6;
                long P => 7;
                long Q { get; set; } = 8;
                long R { get { return 9; } set { value = 10; } }
                long this[int i] => 11;
                C() : this(1) { long x = 12; }
                static C() { long x = 13; }
                ~C() { long x = 14; }
                public static long operator +(C<T> a, int b) => 15;
                public static implicit operator long(C<T> a) => 16;
                event Action V { add { long x = 17; } remove { long x = 18; } }
                enum K : byte { X = 19 }
                [return: A(20)] long M([A(21)] int a, long b = 22) {
                    long Local(long c = 23) => 24;
                    Func<int, long> f = [A(25)] ([A(26)] int d = 27) => 28;
                    return 29;
                }
                delegate void D(long a = 30);
                class Nested : Base { Nested() : base(31) { } }
            }
            record Rec(long X = 32);
            """;
        var result = ReadWithPrelude(source);
        await Assert.That(result.Coverage.IsComplete).IsTrue();
        var members = Facts(result).Where(static fact => fact.Constant is not null).Select(static fact => $"{fact.Constant} {fact.Member}");
        await Assert.That(string.Join("\n", members)).IsEqualTo("""
            1 [assembly]
            2 N.C<T>
            3 N.C<T>
            4 N.C<T>.f
            5 N.C<T>.f
            6 N.C<T>.g
            7 N.C<T>.P
            8 N.C<T>.Q
            9 N.C<T>.R
            10 N.C<T>.R
            11 N.C<T>.this[int]
            12 N.C<T>.C()
            13 static N.C<T>.C()
            14 N.C<T>.~C()
            15 N.C<T>.operator +(N.C<T>, int)
            16 N.C<T>.implicit operator long(N.C<T>)
            17 N.C<T>.V
            18 N.C<T>.V
            19 N.C<T>.K.X
            20 N.C<T>.M(int, long)
            21 N.C<T>.M(int, long)
            22 N.C<T>.M(int, long)
            23 N.C<T>.M(int, long)
            24 N.C<T>.M(int, long)
            25 N.C<T>.M(int, long)
            26 N.C<T>.M(int, long)
            28 N.C<T>.M(int, long)
            29 N.C<T>.M(int, long)
            30 N.C<T>.D
            31 N.C<T>.Nested.Nested()
            32 N.Rec
            """);
        await Assert.That(Facts(result).Single(static fact => fact is { Constant: null, SourceType: "int" }).Member).IsEqualTo("N.C<T>")
            .Because("a primary constructor's base argument belongs to its type");
    }

    [Test]
    public async Task Ingest_TopLevelStatements_AreAnExecutablesEntryPoint() {
        var result = RoslynPackage.Read("long x = 1; Take(2); void Take(long y) { }");
        await Assert.That(result.Coverage.IsComplete).IsTrue();
        await Assert.That(result.Conversions.Select(static fact => (fact.Constant!, fact.Member!)))
            .IsEquivalentTo([("1", "Program.<Main>$"), ("2", "Program.<Main>$")], CollectionOrdering.Matching);
        await Assert.That(result.Totals.Members).IsEqualTo(1);
    }

    [Test]
    public async Task Span_IsOneBasedEndExclusiveAndIgnoresLineDirectives() {
        const string source = "class C {\n#line 100 \"Other.cs\"\n    object M(bool b) => b\n        ? 1\n        : 2;\n    object N() =>\n        \"a\" +\n        \"bc\";\n}\n";
        var facts = RoslynPackage.Read(source).Conversions;
        await Assert.That(facts.Select(static fact => fact.Span)).IsEquivalentTo([
            new SourceSpan("A.cs", 3, 25, 5, 12), new SourceSpan("A.cs", 7, 9, 8, 13),
        ], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Constant_IsInvariantText() {
        var facts = RoslynPackage.Read("class C { object M() => 1.5; object N() => true; object O() => 'x'; object P() => 2.50m; }").Conversions;
        await Assert.That(facts.Select(static fact => fact.Constant!)).IsEquivalentTo(["1.5", "True", "x", "2.50"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Method_IsTheOperatorThatRuns() {
        var facts = Facts(ReadWithPrelude("class C { long M(W x) => x; decimal N(int x) => x; int O(decimal x) => (int)x; decimal P(int? x) => (decimal)x!; }"));
        await Assert.That(facts.Select(static fact => fact.Method!)).IsEquivalentTo(
            ["W.op_Implicit", "System.Decimal.op_Implicit", "System.Decimal.op_Explicit", "System.Decimal.op_Implicit"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task NamedArguments_OutOfOrder_PublishFactsForTheirParameters() {
        const string source = """
            class C {
                static void M(long a, double b) { }
                void N(int i, float f) { M(b: f, a: i); }
            }
            """;
        var result = RoslynPackage.Read(source);
        await Assert.That(string.Join("\n", result.Conversions
                .Select(static fact => $"{fact.SourceType} -> {fact.TargetType} {fact.Site}")
                .Order(StringComparer.Ordinal)))
            .IsEqualTo("float -> double argument\nint -> long argument");
        await Assert.That(result.Coverage.IsComplete).IsTrue();
    }

    [Test]
    public async Task NamedIndexerArguments_OutOfOrder_PublishFactsForTheirParameters() {
        const string source = """
            class D {
                public long this[long a, double b] => a;
            }
            class C {
                long N(D d, int i, float f) => d[b: f, a: i];
            }
            """;
        var result = RoslynPackage.Read(source);
        await Assert.That(string.Join("\n", result.Conversions
                .Select(static fact => $"{fact.SourceType} -> {fact.TargetType} {fact.Site}")
                .Order(StringComparer.Ordinal)))
            .IsEqualTo("float -> double argument\nint -> long argument");
        await Assert.That(result.Coverage.IsComplete).IsTrue();
    }

    [Test]
    public async Task NamedConditionalIndexerArguments_PublishFactsOrRecordAGap() {
        const string source = """
            class D {
                public long this[long a, double b] => a;
            }
            class C {
                long? N(D? d, int i, float f) => d?[b: f, a: i];
            }
            """;
        var result = RoslynPackage.Read(source);
        if (result.Coverage.IsComplete) {
            await Assert.That(string.Join("\n", result.Conversions
                    .Select(static fact => $"{fact.SourceType} -> {fact.TargetType} {fact.Site}")
                    .Order(StringComparer.Ordinal)))
                .IsEqualTo("float -> double argument\nint -> long argument");
        }
        else {
            await Assert.That(result.Coverage.Entries.Any(static entry =>
                entry.Kind is CoverageEntryKind.ConstructNotWalked
                && (entry.Construct == "argument-name" || entry.Construct.Contains("ElementBindingExpression", StringComparison.Ordinal))))
                .IsTrue();
            await Assert.That(result.Conversions.Any(static fact =>
                fact.SourceType == "float" && fact.TargetType == "long"
                || fact.SourceType == "int" && fact.TargetType == "double")).IsFalse();
        }
    }

    [Test]
    public async Task NamedInitializerIndexArguments_PublishFactsForTheirParameters() {
        const string source = """
            class D {
                public long this[long a, double b] { get => a; set { } }
            }
            class C {
                D M(int i, float f) => new D { [b: f, a: i] = 1 };
            }
            """;
        var result = RoslynPackage.Read(source);
        await Assert.That(string.Join("\n", result.Conversions
                .Select(static fact => $"{fact.SourceType} -> {fact.TargetType} {fact.Site}")
                .Order(StringComparer.Ordinal)))
            .IsEqualTo("float -> double argument\nint -> long argument\nint -> long initializer");
        await Assert.That(result.Coverage.IsComplete).IsTrue();
    }

    [Test]
    public async Task PositionalInitializerIndexArguments_PublishArgumentFacts() {
        const string source = """
            class D {
                public long this[long a] { get => a; set { } }
            }
            class C {
                D M(int i) => new D { [i] = 1 };
            }
            """;
        var result = RoslynPackage.Read(source);
        await Assert.That(string.Join("\n", result.Conversions
                .Select(static fact => $"{fact.SourceType} -> {fact.TargetType} {fact.Site}")
                .Order(StringComparer.Ordinal)))
            .IsEqualTo("int -> long argument\nint -> long initializer");
        await Assert.That(result.Coverage.IsComplete).IsTrue();
    }

    [Test]
    public async Task LoweringGap_ReachesPublicCoverageLedger() {
        const string source = """
            class C {
                static void M(long a) { }
                void N(int i) {
                    M(a: i);
                    var o = new { V = i };
                }
            }
            """;
        var result = RoslynPackage.Read(source);
        await Assert.That(result.Coverage.Entries).IsNotEmpty();
        await Assert.That(result.Coverage.IsComplete).IsFalse();
        var gap = result.Coverage.Entries.First(static entry =>
            entry.Construct.Contains("AnonymousObjectCreationExpression", StringComparison.Ordinal));
        await Assert.That(gap.Kind).IsEqualTo(CoverageEntryKind.ConstructNotWalked);
        await Assert.That(gap.Code).IsEqualTo("not-lowered");
        await Assert.That(gap.Document).IsEqualTo("A.cs");
        await Assert.That(gap.Member).IsEqualTo("C.N(int)");
        await Assert.That(gap.Span).IsNotNull();
        await Assert.That(gap.Span!.Document).IsEqualTo("A.cs");
    }

    [Test]
    public async Task NamedRefArgument_MatchesItsParameter_WithoutAGap() {
        const string source = """
            class C {
                static void M(long a, ref double b) { }
                void N(int i, double f) { M(b: ref f, a: i); }
            }
            """;
        var result = RoslynPackage.Read(source);
        await Assert.That(result.Conversions.Select(static fact => (fact.SourceType, fact.TargetType)))
            .IsEquivalentTo([("int", "long")], CollectionOrdering.Matching);
        await Assert.That(result.Coverage.IsComplete).IsTrue();
    }

    [Test]
    public async Task IncludeExplicit_Off_KeepsOnlyWhatTheSourceDoesNotWrite() {
        const string source = "class C { int M(W x) => (int)x; Action N() => (Action)O; void O() { } }";
        await Assert.That(Facts(ReadWithPrelude(source)).Count()).IsEqualTo(3);
        await Assert.That(Facts(ReadWithPrelude(source, includeExplicit: false)).Select(static fact => (fact.SourceType, fact.IsImplicit)))
            .IsEquivalentTo([("W", true)]);
    }

    [Test]
    public async Task Ids_AcrossRootsAndDocumentOrder_AreTheSame() {
        (string, string)[] documents = [("src/B.cs", "class B { long M(int x) => x + x; }"), ("A.cs", "class A { long M(byte x) { x += 1; return x; } }")];
        using var first = new RoslynPackage(documents);
        using var second = new RoslynPackage([.. documents.Reverse()]);
        var (one, two) = (first.Ingest(), second.Ingest());
        await Assert.That(one.Conversions.Count).IsEqualTo(4);
        await Assert.That(two.Conversions.SequenceEqual(one.Conversions)).IsTrue();
        await Assert.That(two.Package.Documents.SequenceEqual(one.Package.Documents)).IsTrue();
        await Assert.That(one.Package.Documents[0].Sha256)
            .IsEqualTo(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(first.Root, "A.cs")))));
    }

    [Test]
    public async Task Producer_NamesTheCompilerVersionWithoutItsCommit() {
        var producer = RoslynPackage.Read("").Producer;
        await Assert.That(producer).StartsWith("csharp-roslyn@" + typeof(SyntaxTree).Assembly.GetName().Version!.ToString(2));
        await Assert.That(producer).DoesNotContain("+");
    }

    private static string Describe(CoverageLedgerEntry entry) => $"{entry.Kind} {entry.Construct} {entry.Code} {entry.Document} {entry.Member}".TrimEnd();

    [Test]
    public async Task Ledger_ErrorsAndMissingInputs_AreEachStated() {
        using var package = new RoslynPackage(
            ("Good.cs", "class Good { long M(int x) => x; }"),
            ("Semantic.cs", "class Bad {\n long M(int x) { string s = x; string t = x; return x; }\n long N(int x) => x;\n}"),
            ("Syntax.cs", "class Broken { long M(int x) => x }"),
            ("Text.dll", "not an assembly"));
        var result = package.Ingest(
            documents: ["Good.cs", "Semantic.cs", "Syntax.cs", "Missing.cs"],
            references: [.. RoslynPackage.Core, Path.Combine(package.Root, "Absent.dll"), Path.Combine(package.Root, "Text.dll")]);
        await Assert.That(result.Coverage.Entries.Select(Describe)).IsEquivalentTo([
            "ReferenceUnresolved Absent.dll not-found",
            "ReferenceUnresolved Text.dll not-an-assembly",
            "DocumentNotRead document not-found Missing.cs",
            "DocumentHasErrors compilation CS0029 Semantic.cs",
            "ConstructNotWalked IdentifierName no-conversion Semantic.cs Bad.M(int)",
            "DocumentHasErrors compilation CS1002 Syntax.cs",
        ], CollectionOrdering.Matching);
        await Assert.That(result.Coverage.Entries.Single(static entry => entry.Code == "CS0029").Span)
            .IsEqualTo(new SourceSpan("Semantic.cs", 2, 29, 2, 30)).Because("one entry stands for every CS0029, at the first");
        await Assert.That((result.Totals.Documents, result.Totals.DocumentsRead, result.Totals.DocumentsWithErrors)).IsEqualTo((4, 3, 2));
        await Assert.That((result.Totals.Members, result.Totals.MembersCovered)).IsEqualTo((4, 3));
        await Assert.That(result.Conversions.Select(static fact => (fact.Member!, fact.Traits))).IsEquivalentTo([
            ("Good.M(int)", ConversionTraits.None), ("Bad.M(int)", ConversionTraits.UnsoundRegion),
            ("Bad.N(int)", ConversionTraits.None), ("Broken.M(int)", ConversionTraits.UnsoundRegion),
        ], CollectionOrdering.Matching);
    }

    [Test]
    public async Task AnalysisTooComplex_IsALedgerEntry_AndOtherDocumentsStillReport() {
        var deep = new System.Text.StringBuilder("class Deep { long M(int x) { ");
        // Well past the syntax depth guard, so the front end refuses it before Roslyn binds it on any OS stack.
        const int depth = 4000;
        for (var i = 0; i < depth; i++)
            deep.Append("if (x > ").Append(i).Append(") { ");
        deep.Append("long q = x; return q; ");
        for (var i = 0; i < depth; i++)
            deep.Append("} ");
        deep.Append("return 0; } }");
        using var package = new RoslynPackage(
            ("Ok.cs", "class Ok { long M(int x) { long y = x; return y; } }"),
            ("Deep.cs", deep.ToString()));
        var result = package.Ingest();
        await Assert.That(result.Conversions.Any(static fact => fact.Span.Document == "Ok.cs"
            && fact.SourceType == "int" && fact.TargetType == "long")).IsTrue();
        var entry = result.Coverage.Entries.Single(static entry => entry.Document == "Deep.cs" && entry.Construct == "document");
        await Assert.That(entry.Code).IsEqualTo("too-complex");
        await Assert.That(result.Conversions.Any(static fact => fact.Span.Document == "Deep.cs")).IsFalse();
    }

    [Test]
    public async Task SyntaxDepthJustAboveLimit_IsALedgerEntry_WithoutBindingTheDocument() {
        var depth = RoslynSyntaxDepth.MaxDepth + 1;
        var source = "class Deep { long M(int x) => " + new string('(', depth) + "x" + new string(')', depth) + "; }";
        using var package = new RoslynPackage(("Deep.cs", source));
        var result = package.Ingest();
        var entry = result.Coverage.Entries.Single(static entry => entry.Document == "Deep.cs" && entry.Construct == "document");
        await Assert.That(entry.Code).IsEqualTo("too-complex");
        await Assert.That(result.Conversions.Any(static fact => fact.Span.Document == "Deep.cs")).IsFalse();
    }

    [Test]
    public async Task FluentChain_WithinTheNestingBound_IsAnalysed() {
        var chain = new System.Text.StringBuilder("new Builder()");
        for (var i = 0; i < 300; i++)
            chain.Append(".Next()");
        var source = $"class Builder {{ public Builder Next() => this; public long Value(int x) => x; }} class C {{ Builder Make() => {chain}; }}";
        using var package = new RoslynPackage(("Fluent.cs", source));
        var result = package.Ingest();
        await Assert.That(result.Coverage.Entries.Any(static entry =>
            entry.Code == "too-complex" && entry.Document == "Fluent.cs")).IsFalse();
        await Assert.That(result.Totals.DocumentsWithErrors).IsEqualTo(0);
        await Assert.That(result.Conversions.Any(static fact =>
            fact.Span.Document == "Fluent.cs" && fact.SourceType == "int" && fact.TargetType == "long")).IsTrue();
    }

    [Test]
    public async Task PathologicalFluentChain_PastTheNestingBound_IsStillRefused() {
        var chain = new System.Text.StringBuilder("new Builder()");
        for (var i = 0; i < 600; i++)
            chain.Append(".Next()");
        var source = $"class Builder {{ public Builder Next() => this; public long Value(int x) => x; }} class C {{ Builder Make() => {chain}; }}";
        using var package = new RoslynPackage(("Deep.cs", source));
        var result = package.Ingest();
        var entry = result.Coverage.Entries.Single(static entry => entry.Document == "Deep.cs" && entry.Construct == "document");
        await Assert.That(entry.Code).IsEqualTo("too-complex");
        await Assert.That(result.Conversions.Any(static fact => fact.Span.Document == "Deep.cs")).IsFalse();
    }

    [Test]
    public async Task FailurePath_InErrorMember_CarriesUnsoundRegion() {
        using var package = new RoslynPackage(("A.cs", "class C { void M(int x) { x = \"s\"; try { } catch { } } }"));
        var result = package.Ingest();
        var failure = result.Failures.Single(static fact => fact.Site == "csharp.catch.empty");
        await Assert.That(failure.Member).IsEqualTo("C.M(int)");
        await Assert.That(failure.Traits.HasFlag(FailurePathTraits.UnsoundRegion)).IsTrue();
    }

    [Test]
    public async Task Ledger_ErrorOutsideEveryDocument_NamesNone() {
        using var package = new RoslynPackage(("A.cs", "class A { }"));
        await Assert.That(package.Ingest(options: (RoslynCSharpFrontEnd.OutputKindOption, "exe")).Coverage.Entries.Select(Describe))
            .IsEquivalentTo(["ConstructNotWalked compilation CS5001"]);
        await Assert.That(package.Ingest(options: (RoslynCSharpFrontEnd.GlobalUsingsOption, "No.Such.Namespace")).Coverage.Entries.Select(Describe))
            .IsEquivalentTo(["ConstructNotWalked compilation CS0246"]);
    }

    [Test]
    public async Task Ledger_UnresolvedReferences_PoolConstructGaps_WithoutDroppingConversions() {
        var result = RoslynPackage.Read("""
            unsafe class C {
                void M(byte b, int* p) { long x = *p; long y = *p; fixed (int* q = new int[b]) { } }
                void N(int x) { Missing(1L + x); Unknown u = x; }
            }
            """);
        await Assert.That(result.Coverage.Entries.Where(static entry => entry.Kind is CoverageEntryKind.ConstructNotWalked)
            .Select(static entry => $"{entry.Construct} {entry.Code} {entry.Member}")).IsEquivalentTo([
                "PointerIndirectionExpression no-operation C.M(byte, int*)", "FixedStatement no-operation C.M(byte, int*)",
                "FixedStatement:statement not-lowered C.M(byte, int*)",
                "ArrayCreationExpression no-operation C.M(byte, int*)",
            ]);
        var unresolved = result.Coverage.Entries.Single(static entry => entry.Kind == CoverageEntryKind.UnresolvedReferences);
        await Assert.That((unresolved.Code, unresolved.Count, unresolved.Example)).IsEqualTo(("CS0246", 4, "Unknown"));
        await Assert.That(result.Totals.MembersCovered!.Value).IsLessThan(result.Totals.Members!.Value);
        await Assert.That(result.Conversions.Select(static fact => $"{fact.SourceType} {fact.TargetType} {fact.Member}")).IsEquivalentTo([
            "int long C.M(byte, int*)", "int long C.M(byte, int*)", "byte int C.M(byte, int*)", "int long C.N(int)",
        ]);
    }

    [Test]
    public async Task Ledger_StackAlloc_IsCoveredWithItsSizeAndElements() {
        var result = RoslynPackage.Read(
            "using System; unsafe class C { void M(byte b, short i) { Span<int> x = stackalloc int[b]; long* y = stackalloc long[] { i }; Span<long> z = stackalloc[] { i, 1L }; } }");
        await Assert.That(result.Coverage.Entries).IsEmpty();
        await Assert.That(result.Conversions.Select(static fact => $"{fact.SourceType} {fact.TargetType}")).IsEquivalentTo([
            "stackalloc System.Span<int>", "byte int",
            "stackalloc System.Span<long>", "short long",
            "stackalloc System.Span<long>", "short long",
        ]);
    }

    [Test]
    public async Task Ledger_TypeNamedInNameOf_IsCovered() {
        var result = RoslynPackage.Read(
            "using System; class C { string M() => nameof(C) + nameof(String.Length) + nameof(System.Collections.Generic.List<int>.Count); }");
        await Assert.That(result.Coverage.Entries).IsEmpty();
        await Assert.That(result.Conversions).IsEmpty();
    }

    [Test]
    public async Task Ingest_SourceThatIsNotAProgram_NeverThrows() {
        const string junk = "class { long = ; ??? if ( ] [Attr(1] void F( { return 5 + ; x => } [assembly: Foo(1)] int = (long";
        var result = RoslynPackage.Read(junk + '\0' + new string('(', 3000));
        await Assert.That(result.Coverage.IsComplete).IsFalse();
        await Assert.That(RoslynPackage.Read("class C { int M(byte b) => " + string.Join('+', Enumerable.Repeat("b", 3000)) + "; }").Conversions.Count)
            .IsEqualTo(3000);
    }

    [Test]
    public async Task Options_ReachTheCompiler() {
        using var package = new RoslynPackage(("A.cs", "#if ONE && TWO\nclass C { long M(int[] x) => x.Sum() + (Whole)1 + Abs(1); }\n#endif\n"));
        var result = package.Ingest(options: [
            (RoslynCSharpFrontEnd.DefineConstantsOption, "ONE;TWO"), (RoslynCSharpFrontEnd.NullableOption, "disable"),
            (RoslynCSharpFrontEnd.LangVersionOption, "14"), (RoslynCSharpFrontEnd.OutputKindOption, "library"),
            (RoslynCSharpFrontEnd.GlobalUsingsOption, "System.Linq; static System.Math;Whole=System.Int32"),
        ]);
        await Assert.That(result.Coverage.IsComplete).IsTrue();
        await Assert.That(result.Totals.DocumentsRead).IsEqualTo(1).Because("the global usings are not a document of the package");
        await Assert.That(result.Totals.Members).IsEqualTo(1);
        await Assert.That(package.Ingest(options: (RoslynCSharpFrontEnd.DefineConstantsOption, "ONE,TWO")).Coverage.IsComplete).IsFalse();
    }

    [Test]
    [Arguments("Unknown", "x")]
    [Arguments("LangVersion", "forty")]
    [Arguments("Nullable", "maybe")]
    [Arguments("IncludeExplicit", "yes")]
    [Arguments("OutputKind", "module")]
    public async Task Options_UnknownNameOrValue_IsRefused(string name, string value) {
        using var package = new RoslynPackage(("A.cs", ""));
        await Assert.That(() => package.Ingest(options: (name, value))).Throws<ArgumentException>();
    }

    [Test]
    public async Task Ingest_Cancelled_Stops() {
        using var package = new RoslynPackage(("A.cs", "class C { }"));
        await Assert.That(() => new RoslynCSharpFrontEnd().Ingest(
            new SourcePackageRequest("Demo", package.Root, package.Documents), new CancellationToken(canceled: true))).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task ConstantCastToNullable_OutOfRange_StaysOneFact() {
        var uncheckedResult = RoslynPackage.Read("class C { nuint? M() => unchecked((nuint?)(-1)); }");
        await Assert.That(uncheckedResult.Conversions.Count).IsEqualTo(1);
        await Assert.That(uncheckedResult.Conversions[0].IsImplicit).IsFalse();
        await Assert.That(uncheckedResult.Conversions[0].TargetType).IsEqualTo("nuint?");

        var wideResult = RoslynPackage.Read("class C { nint? M() => (nint?)3000000000; }");
        await Assert.That(wideResult.Conversions.Count).IsEqualTo(1);
        await Assert.That(wideResult.Conversions[0].IsImplicit).IsFalse();
        await Assert.That(wideResult.Conversions[0].TargetType).IsEqualTo("nint?");
    }

    // Internal, because no program can contain an operation kind the next compiler adds.
    [Test]
    public async Task OperationCoverage_WalkedAndExcluded_PartitionEveryKind() {
        var kinds = Enum.GetValues<OperationKind>().Distinct().ToArray();
        await Assert.That(OperationCoverage.Walked.Intersect(OperationCoverage.Excluded.Keys)).IsEmpty();
        await Assert.That(OperationCoverage.Walked.Concat(OperationCoverage.Excluded.Keys).Order().SequenceEqual(kinds.Order())).IsTrue()
            .Because("missing: " + string.Join(", ", kinds.Except(OperationCoverage.Walked).Except(OperationCoverage.Excluded.Keys)));
    }

    [Test]
    public async Task ArrayIndexAndLength_LongAndUint_AreNotLossy_WhileWrittenNarrowingStillIs() {
        const string source = """
            class C {
                static int[] a = new int[2];
                static uint U() => 1;
                static long L() => 2;
                static int Get() => a[U()] + a[L()];
                static byte[] Make(long n) => new byte[n];
                static byte[] MakeUint(uint n) => new byte[n];
                static byte[] Narrow(long n) => new byte[(int)n];
                static float Lossy(int x) => x;
            }
            """;
        var result = RoslynPackage.Read(source);
        await Assert.That(result.Coverage.IsComplete).IsTrue();
        await Assert.That(result.Conversions.Any(static conversion => conversion.IsImplicit
            && conversion.Traits.HasFlag(ConversionTraits.Lossy)
            && ((conversion.SourceType == "uint" && conversion.TargetType == "int")
                || (conversion.SourceType == "long" && conversion.TargetType == "int")))).IsFalse();
        await Assert.That(result.Conversions.Any(static conversion => !conversion.IsImplicit
            && conversion.SourceType == "long" && conversion.TargetType == "int"
            && conversion.Traits.HasFlag(ConversionTraits.Lossy))).IsTrue();
        await Assert.That(result.Conversions.Any(static conversion => conversion.IsImplicit
            && conversion.SourceType == "int" && conversion.TargetType == "float"
            && conversion.Traits.HasFlag(ConversionTraits.Lossy))).IsTrue();
    }

    [Test]
    public async Task EnumFlagsPatternsAndMemberInitializers_AreConstant_WhileExplicitEnumCastStillFires() {
        const string source = """
            using System;
            using System.Reflection;
            [Flags] enum F : byte { None = 0, A = 1, B = 2, AB = A | B, All = A | B | None }
            enum R { One = 1, Two = 2 }
            enum K : byte { One = R.One, Two = R.Two }
            static class P {
                static bool IsZero(F f) => f is 0;
                static bool IsField(F f) => f is F.A;
                static F OrBit(F a, F b) => a | b;
                static void Assign(F f) { f = 0; }
                static bool MemberIsZero(MemberTypes m) => m is 0 or MemberTypes.Field;
            }
            """;
        var result = RoslynPackage.Read(source);
        await Assert.That(result.Coverage.IsComplete).IsTrue();
        await Assert.That(result.Conversions.Any(static conversion => conversion.IsImplicit
            && (conversion.Kind is ConversionKind.EnumNumeric
                || conversion.Traits.HasFlag(ConversionTraits.Lossy)))).IsFalse();
        await Assert.That(result.Conversions.Any(static conversion => conversion.IsImplicit
            && conversion.Category == "csharp.numeric.constant")).IsTrue();

        const string truePositive = "enum F : byte { A = 1 } class C { static F Explicit(int x) => (F)x; }";
        var positive = RoslynPackage.Read(truePositive);
        await Assert.That(positive.Conversions.Any(static conversion => !conversion.IsImplicit
            && conversion.Kind is ConversionKind.EnumNumeric
            && conversion.Traits.HasFlag(ConversionTraits.Lossy))).IsTrue();
    }

    [Test]
    public async Task InRangeConstantExpressions_AreConstant_WhileRuntimeLossyNarrowingStillFires() {
        const string source = """
            static class C {
                const short S = -100;
                const uint H = (5381 << 16) + 5381;
                const short Ok = 100;
                const int Hi = 0xD800;
                static bool InRange(uint v) => v >= Hi;
                static bool Pattern(uint v) => v is >= Hi and < 100000;
                static void Take(uint v) { }
                static void Call() => Take(Hi);
            }
            """;
        var result = RoslynPackage.Read(source);
        await Assert.That(result.Coverage.IsComplete).IsTrue();
        var implicitFacts = result.Conversions.Where(static conversion => conversion.IsImplicit).ToArray();
        await Assert.That(implicitFacts.Any(static conversion => conversion.Traits.HasFlag(ConversionTraits.Lossy))).IsFalse();
        await Assert.That(implicitFacts.Any(static conversion => conversion.SourceType == "int"
            && conversion.TargetType == "short" && conversion.Category == "csharp.numeric.constant")).IsTrue();
        await Assert.That(implicitFacts.Any(static conversion => conversion.SourceType == "int"
            && conversion.TargetType == "uint" && conversion.Category == "csharp.numeric.constant")).IsTrue();

        const string truePositive = "class D { static float Lossy(int x) => x; static double LossLong(long x) => x; }";
        var positive = RoslynPackage.Read(truePositive);
        await Assert.That(positive.Conversions.Any(static conversion => conversion.IsImplicit
            && conversion.SourceType == "int" && conversion.TargetType == "float"
            && conversion.Traits.HasFlag(ConversionTraits.Lossy))).IsTrue();
        await Assert.That(positive.Conversions.Any(static conversion => conversion.IsImplicit
            && conversion.SourceType == "long" && conversion.TargetType == "double"
            && conversion.Traits.HasFlag(ConversionTraits.Lossy))).IsTrue();
    }

    [Test]
    public async Task NamedArgument_SkipsOptionalParameter_AndFillsItsSlotWithTypedDefault() {
        const string source = """
            class C {
                static void M(long a, string? b = null, double c = 0) { }
                void N(int i, float f) { M(c: f, a: i); }
            }
            """;
        var result = RoslynPackage.Read(source);
        var arguments = result.Conversions.Where(static fact => fact.Site == "argument")
            .Select(static fact => $"{fact.SourceType}->{fact.TargetType}")
            .Order(StringComparer.Ordinal);
        await Assert.That(string.Join(", ", arguments)).IsEqualTo("float->double, int->long");
        await Assert.That(result.Coverage.IsComplete).IsTrue();
    }

    [Test]
    public async Task UnsupportedRazorDocuments_AreLedgeredAndTheirMissingSymbolsAreNotDocumentErrors() {
        const string source = """
            using Demo.Components;
            namespace Demo { class Marker { } }
            class C { object M() => typeof(Components.App); }
            """;
        var razor = string.Join(Path.PathSeparator, "Components/App.razor", "Components/_Imports.razor");
        using var package = new RoslynPackage(("A.cs", source));
        var result = package.Ingest(options: ("UnsupportedDocuments", razor));
        await Assert.That(result.Coverage.IsComplete).IsFalse();
        await Assert.That(result.Coverage.Entries.Any(static entry => entry is {
            Kind: CoverageEntryKind.DocumentNotRead, Construct: "razor", Code: "unsupported", Document: "Components/App.razor",
        })).IsTrue();
        await Assert.That(result.Coverage.Entries.Any(static entry => entry.Kind == CoverageEntryKind.DocumentHasErrors)).IsFalse();
        await Assert.That(result.Coverage.Entries.Any(static entry => entry is {
            Kind: CoverageEntryKind.Excluded, Construct: "razor-generated-symbol",
        })).IsTrue();
        await Assert.That(result.Totals.DocumentsRead).IsEqualTo(1);
        await Assert.That(result.Totals.Documents).IsEqualTo(3);
    }

    [Test]
    public async Task ValuePreservingNullableTupleLift_IsNotLossy() {
        const string source = """
            enum E { A, B }
            class C {
                (E Left, E? Right) M(E value) { (E L, E? R) t = (value, value); return t; }
            }
            """;
        var result = RoslynPackage.Read(source);
        var tupleFacts = result.Conversions.Where(static fact => fact.Category == "csharp.tuple").ToList();
        await Assert.That(tupleFacts.Count).IsGreaterThan(0);
        await Assert.That(tupleFacts.Any(static fact => fact.Traits.HasFlag(Poly.Interpretation.Analysis.Semantics.ConversionTraits.Lossy))).IsFalse();
    }

#pragma warning disable RS1036, RS1041, RS1042
    public sealed class TestPartialGenerator : ISourceGenerator {
        public void Initialize(GeneratorInitializationContext context) { }

        public void Execute(GeneratorExecutionContext context) {
            if (context.Compilation.GetTypeByMetadataName("Demo.C") is null)
                return;
            context.AddSource("GeneratedPart.g.cs", """
                namespace Demo;
                partial class C {
                    public partial int Value() => 1;
                }
                """);
        }
    }
#pragma warning restore RS1036, RS1041, RS1042

    [Test]
    public async Task SourceGeneratorsOption_RunsGeneratorsFromTheProvidedAssemblies() {
        const string source = """
            namespace Demo;
            partial class C {
                public partial int Value();
                public int Get() => Value();
            }
            """;
        using var package = new RoslynPackage(("A.cs", source));
        var without = package.Ingest();
        await Assert.That(without.Coverage.Entries.Any(static entry => entry is {
            Kind: CoverageEntryKind.DocumentHasErrors, Code: "CS8795",
        })).IsTrue();
        var with = package.Ingest(references: RoslynPackage.Platform,
            options: ("SourceGenerators", typeof(RoslynCSharpFrontEndTests).Assembly.Location));
        await Assert.That(with.Coverage.Entries.Any(static entry => entry.Kind == CoverageEntryKind.DocumentHasErrors)).IsFalse();
        await Assert.That(with.Conversions.Any(static fact => fact.SourceType == "int" && fact.TargetType == "object")).IsFalse();
    }

    [Test]
    public async Task SourceGenerator_MissingAdditionalInput_IsLedgered() {
        using var package = new RoslynPackage(("A.cs", "class C { }"));
        var missing = Path.Combine(package.Root, "missing.txt");
        var result = package.Ingest(options: [
            ("SourceGenerators", typeof(RoslynCSharpFrontEndTests).Assembly.Location),
            (CompilationSettings.AdditionalFilesOption, missing),
        ]);

        var entry = result.Coverage.Entries.Single(static entry =>
            entry.Construct == "additional-file" && entry.Code == "not-found");
        await Assert.That(entry.Example).IsEqualTo(missing);
    }

    [Test]
    public async Task SourceGenerator_TypeLoadFailure_IsLedgeredRegardlessOfAssemblyName() {
        var temp = Directory.CreateTempSubdirectory("poly-generator-load-");
        try {
            var dependencyPath = Path.Combine(temp.FullName, "Dependency.dll");
            var generatorPath = Path.Combine(temp.FullName, "Plugin.dll");
            var dependency = CSharpCompilation.Create(
                "Dependency",
                [CSharpSyntaxTree.ParseText("namespace Dependency; public class Base { }")],
                RoslynReferences.Platform,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var dependencyEmit = dependency.Emit(dependencyPath);
            await Assert.That(dependencyEmit.Success).IsTrue().Because(string.Join("\n",
                dependencyEmit.Diagnostics.Where(static d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)));
            MetadataReference dependencyReference;
#pragma warning disable RS0030 // The generated test fixture is a private temp file, not a reusable package reference.
            dependencyReference = MetadataReference.CreateFromFile(dependencyPath);
#pragma warning restore RS0030
            var plugin = CSharpCompilation.Create(
                "Plugin",
                [CSharpSyntaxTree.ParseText("public class Part : Dependency.Base { }")],
                [.. RoslynReferences.Platform, dependencyReference],
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var pluginEmit = plugin.Emit(generatorPath);
            await Assert.That(pluginEmit.Success).IsTrue().Because(string.Join("\n",
                pluginEmit.Diagnostics.Where(static d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)));
            File.Delete(dependencyPath);

            using var package = new RoslynPackage(("A.cs", "class C { }"));
            var result = package.Ingest(options: ("SourceGenerators", generatorPath));

            await Assert.That(result.Coverage.Entries.Any(static entry =>
                entry.Construct == "source-generator" && entry.Code == "type-load-failed")).IsTrue()
                .Because(string.Join("; ", result.Coverage.Entries.Select(static entry => $"{entry.Construct}:{entry.Code}")));
        }
        finally {
            temp.Delete(recursive: true);
        }
    }

    [Test]
    public async Task WarningOptions_SuppressAndPromoteLikeTheCompiler() {
        const string source = "class C { void M() { int x; } }";
        using var package = new RoslynPackage(("A.cs", source));

        var plain = package.Ingest();
        await Assert.That(plain.Coverage.Entries.Any(static entry => entry.Kind == CoverageEntryKind.DocumentHasErrors)).IsFalse();

        var promoted = package.Ingest(options: (RoslynCSharpFrontEnd.TreatWarningsAsErrorsOption, "true"));
        await Assert.That(promoted.Coverage.Entries.Any(static entry => entry is {
            Kind: CoverageEntryKind.DocumentHasErrors, Code: "CS0168",
        })).IsTrue();

        var warningsAsErrors = package.Ingest(options: (RoslynCSharpFrontEnd.WarningsAsErrorsOption, "0168"));
        await Assert.That(warningsAsErrors.Coverage.Entries.Any(static entry => entry is {
            Kind: CoverageEntryKind.DocumentHasErrors, Code: "CS0168",
        })).IsTrue();

        var suppressed = package.Ingest(options: [
            (RoslynCSharpFrontEnd.TreatWarningsAsErrorsOption, "true"),
            (RoslynCSharpFrontEnd.NoWarnOption, "X1;0168;"),
        ]);
        await Assert.That(suppressed.Coverage.Entries.Any(static entry => entry.Kind == CoverageEntryKind.DocumentHasErrors)).IsFalse();

        var excepted = package.Ingest(options: [
            (RoslynCSharpFrontEnd.TreatWarningsAsErrorsOption, "true"),
            (RoslynCSharpFrontEnd.WarningsNotAsErrorsOption, "CS0168"),
        ]);
        await Assert.That(excepted.Coverage.Entries.Any(static entry => entry.Kind == CoverageEntryKind.DocumentHasErrors)).IsFalse();

        const string nullableSource = "class C { int M() { string s = null; return s.Length; } }";
        using var nullablePackage = new RoslynPackage(("A.cs", nullableSource));
        var nullableSuppressed = nullablePackage.Ingest(options: [
            (RoslynCSharpFrontEnd.TreatWarningsAsErrorsOption, "true"),
            (RoslynCSharpFrontEnd.NoWarnOption, "nullable"),
        ]);
        await Assert.That(nullableSuppressed.Coverage.Entries.Any(static entry => entry.Kind == CoverageEntryKind.DocumentHasErrors)).IsFalse();

        var nullablePromoted = nullablePackage.Ingest(options: [
            (RoslynCSharpFrontEnd.WarningsAsErrorsOption, "nullable"),
        ]);
        await Assert.That(nullablePromoted.Coverage.Entries.Any(static entry => entry is {
            Kind: CoverageEntryKind.DocumentHasErrors, Code: "CS8600",
        })).IsTrue();
    }
}