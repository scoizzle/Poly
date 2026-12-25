using System.Globalization;
using System.Reflection;

using Microsoft.CodeAnalysis;

using Poly.Interpretation;
using Poly.Extensions.CSharp;
using Poly.Interpretation.Vm;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Tests.Introspection;

/// <summary>
/// The native-integer grid (T-18b lock amendment 8): every operator over a native-integer form ({nint, nuint, nint?,
/// nuint?}) beside each of the fourteen numeric types and their nullables, both orders, and the unary minus and
/// complement. Each cell is analyzed, compiled and run on the interpreter over API-built parameters, and compared with
/// <see cref="CSharpOperatorOracle"/> in verdict, type and value, on a stress and a plain value per operand and, for a
/// nullable operand, on null.
/// </summary>
internal static class NativeIntegerGrid {
    public static readonly OperatorKind[] Kinds = [
        OperatorKind.Add, OperatorKind.Subtract, OperatorKind.Multiply, OperatorKind.Divide, OperatorKind.Modulo,
        OperatorKind.Equal, OperatorKind.NotEqual, OperatorKind.LessThan, OperatorKind.LessThanOrEqual,
        OperatorKind.GreaterThan, OperatorKind.GreaterThanOrEqual,
        OperatorKind.BitwiseAnd, OperatorKind.BitwiseOr, OperatorKind.BitwiseXor, OperatorKind.ShiftLeft, OperatorKind.ShiftRight
    ];

    public static readonly OperatorKind[] UnaryKinds = [OperatorKind.UnaryMinus, OperatorKind.BitwiseNot];

    /// <summary>Stress then plain per numeric type. Native: a wrap at the top, a negative, and a <c>nuint</c> at or above 2^63.</summary>
    public static readonly Dictionary<Type, (object Stress, object Plain)> Values = new() {
        [typeof(sbyte)] = (sbyte.MaxValue, (sbyte)7),
        [typeof(byte)] = (byte.MaxValue, (byte)7),
        [typeof(short)] = (short.MaxValue, (short)7),
        [typeof(ushort)] = (ushort.MaxValue, (ushort)7),
        [typeof(int)] = (int.MaxValue, 7),
        [typeof(uint)] = (uint.MaxValue, 7u),
        [typeof(long)] = (9007199254740993L, 7L),
        [typeof(ulong)] = (ulong.MaxValue, 7UL),
        [typeof(char)] = ('a', 'b'),
        [typeof(float)] = (16777216f, 1.5f),
        [typeof(double)] = (0.1d, 2.5d),
        [typeof(decimal)] = (0.1m, 0.2m),
        [typeof(nint)] = (nint.MaxValue, (nint)(-7)),
        [typeof(nuint)] = (unchecked((nuint)0x8000_0000_0000_0005UL), (nuint)7),
    };

    public sealed record Cell(OperatorKind Kind, Type Left, Type? Right, string Class, string Detail) {
        public string Key => CSharpOperatorOracle.Key(Kind, Left, Right);
        public string Line => $"{Key} | {Class} | {Detail}";
    }

    public static IEnumerable<(OperatorKind Kind, Type Left, Type? Right)> Shape() {
        var forms = CSharpOperatorOracle.Numeric.Concat(CSharpOperatorOracle.Numeric.Select(static t => typeof(Nullable<>).MakeGenericType(t))).ToArray();
        foreach (var kind in Kinds)
            foreach (var left in forms)
                foreach (var right in forms)
                    if (CSharpOperatorOracle.IsNativeForm(left) || CSharpOperatorOracle.IsNativeForm(right))
                        yield return (kind, left, right);
        foreach (var kind in UnaryKinds)
            foreach (var operand in forms.Where(CSharpOperatorOracle.IsNativeForm))
                yield return (kind, operand, null);
    }

    public static readonly Lazy<IReadOnlyList<Cell>> Cells = new(() => {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try {
            return [.. Shape().Select(static c => Evaluate(c.Kind, c.Left, c.Right))];
        }
        finally {
            CultureInfo.CurrentCulture = culture;
        }
    });

    public static Node Build(OperatorKind kind, Node left, Node? right) => kind switch {
        OperatorKind.Add => new Add(left, right!),
        OperatorKind.Subtract => new Subtract(left, right!),
        OperatorKind.Multiply => new Multiply(left, right!),
        OperatorKind.Divide => new Divide(left, right!),
        OperatorKind.Modulo => new Modulo(left, right!),
        OperatorKind.Equal => new Equal(left, right!),
        OperatorKind.NotEqual => new NotEqual(left, right!),
        OperatorKind.LessThan => new LessThan(left, right!),
        OperatorKind.LessThanOrEqual => new LessThanOrEqual(left, right!),
        OperatorKind.GreaterThan => new GreaterThan(left, right!),
        OperatorKind.GreaterThanOrEqual => new GreaterThanOrEqual(left, right!),
        OperatorKind.BitwiseAnd => new BitwiseAnd(left, right!),
        OperatorKind.BitwiseOr => new BitwiseOr(left, right!),
        OperatorKind.BitwiseXor => new BitwiseXor(left, right!),
        OperatorKind.ShiftLeft => new ShiftLeft(left, right!),
        OperatorKind.ShiftRight => new ShiftRight(left, right!),
        OperatorKind.UnaryMinus => new UnaryMinus(left),
        OperatorKind.BitwiseNot => new BitwiseNot(left),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    /// <summary>Stress beside plain, plain beside stress, then each nullable operand absent.</summary>
    public static IEnumerable<(string Name, object? Left, object? Right)> Arguments(Type left, Type? right) {
        var lv = Values[Nullable.GetUnderlyingType(left) ?? left];
        if (right is null) {
            yield return ("S", lv.Stress, null);
            yield return ("P", lv.Plain, null);
            if (Nullable.GetUnderlyingType(left) is not null)
                yield return ("N", null, null);
            yield break;
        }
        var rv = Values[Nullable.GetUnderlyingType(right) ?? right];
        yield return ("S1", lv.Stress, rv.Plain);
        yield return ("S2", lv.Plain, rv.Stress);
        if (Nullable.GetUnderlyingType(left) is not null)
            yield return ("NL", null, rv.Plain);
        if (Nullable.GetUnderlyingType(right) is not null)
            yield return ("NR", lv.Plain, null);
    }

    public static string Format(object? value) => value switch {
        null => "null",
        char c => $"char {(int)c}",
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "null"
    };

    /// <summary>The VM's result read as the type the program states: a scalar root is a 64-bit word.</summary>
    public static object? Read(ExecutionResult exec, Type? root) {
        var value = exec.Result.Value;
        if (value is not long word || root is null)
            return value;
        // A lifted root answers its present value as the boxed word, read as it is (as the pre-T-18a table was captured).
        if (Nullable.GetUnderlyingType(root) is not null)
            return value;
        // A non-nullable heap root (decimal) answered as a bare word is the interpreter's fallback for a handle that
        // names no heap object: never a value, so it can never pass as one.
        if (!Poly.Interpretation.Vm.Abi.LocalType.IsInline(root))
            return $"raw word {word} for a {root.Name}";
        return root switch {
            _ when root == typeof(bool) => word != 0,
            _ when root == typeof(double) => BitConverter.Int64BitsToDouble(word),
            _ when root == typeof(float) => (float)BitConverter.Int64BitsToDouble(word),
            _ when root == typeof(nint) => (nint)word,
            _ when root == typeof(nuint) => unchecked((nuint)(ulong)word),
            _ when root == typeof(ulong) => unchecked((ulong)word),
            _ when root == typeof(uint) => unchecked((uint)word),
            _ when root == typeof(int) => unchecked((int)word),
            _ when root == typeof(ushort) => unchecked((ushort)word),
            _ when root == typeof(short) => unchecked((short)word),
            _ when root == typeof(byte) => unchecked((byte)word),
            _ when root == typeof(sbyte) => unchecked((sbyte)word),
            _ when root == typeof(char) => unchecked((char)word),
            _ => word
        };
    }

    private static string Short(string text) => text.Length <= 90 ? text : text[..90];

    private static string Name(Type? type) => type is null ? "?" : CSharpOperatorOracle.Keyword(type);

    public static Cell Evaluate(OperatorKind kind, Type left, Type? right) {
        var oracle = CSharpOperatorOracle.Answer(kind, left, right);
        var a = new Parameter("a", TypeReference.To(left));
        var b = right is null ? null : new Parameter("b", TypeReference.To(right));
        var node = Build(kind, a, b);
        AnalysisResult analysis;
        try {
            analysis = CSharpInterpreter.Analyze(node, ClrTypeDefinitionRegistry.Shared);
        }
        catch (Exception ex) {
            return new(kind, left, right, oracle.Defined ? "defined: analysis throws" : "undefined: analysis throws", ex.GetType().Name);
        }
        var error = analysis.Diagnostics.FirstOrDefault(static d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error);
        if (error is not null)
            return new(kind, left, right, oracle.Defined ? "defined: rejected" : "undefined: rejected", Short(error.Message));
        VmProgram program;
        try {
            program = CSharpInterpreter.Compile(node, analysis);
        }
        catch (Exception ex) {
            return new(kind, left, right, oracle.Defined ? "defined: emit throws" : "undefined: emit throws", $"{ex.GetType().Name}: {Short(ex.Message)}");
        }
        var root = program.RootClrType;
        var runs = new List<string>();
        var wrong = false;
        var threw = false;
        var wordOnly = false;
        foreach (var (name, lv, rv) in Arguments(left, right)) {
            string actual;
            string? asCSharpType = null;
            try {
                using var exec = CSharpInterpreter.Execute(program, right is null ? new object?[] { lv } : new object?[] { lv, rv });
                actual = Format(Read(exec, root));
                if (oracle.Defined && oracle.Type != root)
                    asCSharpType = Format(Read(exec, oracle.Type));
            }
            catch (Exception ex) {
                actual = $"throws {ex.GetType().Name}";
                threw = true;
            }
            if (!oracle.Defined) {
                runs.Add($"{name}={actual}");
                continue;
            }
            var expected = CSharpOperatorOracle.Value(kind, left, right, lv, rv);
            var expectedText = expected.Throws is { } exception ? $"throws {exception}" : Format(expected.Value);
            if (actual == expectedText) {
                runs.Add($"{name}={actual}");
                continue;
            }
            // The word is C#'s value, read as the type the program states instead of C#'s (T-17's result typing).
            if (asCSharpType == expectedText) {
                wordOnly = true;
                runs.Add($"{name}: VM {actual} as {Name(root)}, {asCSharpType} as {Name(oracle.Type)}");
                continue;
            }
            wrong = true;
            runs.Add($"{name}: VM {actual}, C# {expectedText}");
        }
        var typeNote = oracle.Defined && root != oracle.Type ? $"type VM {Name(root)}, C# {Name(oracle.Type)}; " : $"type {Name(root)}; ";
        var detail = typeNote + string.Join("; ", runs);
        if (!oracle.Defined)
            return new(kind, left, right, "undefined: runs", detail);
        return new(kind, left, right,
            threw ? "defined: run throws" : wrong ? "defined: wrong value" : wordOnly ? "defined: right word, stated type differs" : "defined: runs right", detail);
    }
}

public class NativeIntegerTests {
    private static ITypeDefinition Clr(Type type) => ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(type);

    private static Parameter Param(string name, Type type) => new(name, TypeReference.To(type));

    // ---- the provider (lock: design; amendments 4 and 5) ----

    /// <summary>The built-in operator answers for native integers; IntPtr's reflected op_* members stand down.</summary>
    [Test]
    public async Task Provider_NintPlusInt_IsTheBuiltInOperator_AndNintIsAPrimitive() {
        var nint = Clr(typeof(nint));
        var resolution = nint.GetOperator(OperatorKind.Add, Clr(typeof(int)), Poly.Extensions.CSharp.CSharpTypeSystem.Shared);
        await Assert.That(resolution is { Method: null }).IsTrue();
        await Assert.That(resolution!.ResultTypeDefinition).IsSameReferenceAs(nint);
        await Assert.That(resolution.Parameters.All(p => ReferenceEquals(p.ParameterTypeDefinition, nint))).IsTrue();
        await Assert.That(Poly.Extensions.CSharp.CSharpTypeNames.SpellingOf(nint)).IsEqualTo("nint");
        await Assert.That(Poly.Extensions.CSharp.CSharpTypeNames.SpellingOf(Clr(typeof(nuint)))).IsEqualTo("nuint");
        await Assert.That(nint.GetRuntimeTypeOrThrow()).IsEqualTo(typeof(nint));
        await Assert.That(Poly.Extensions.CSharp.CSharpTypeSystem.Shared.SimpleTypeOf(nint))
            .IsEqualTo(Poly.Extensions.CSharp.SimpleType.NInt);
        foreach (var kind in Enum.GetValues<OperatorKind>())
            await Assert.That(nint.Operators.Where(o => o.Kind == kind).Any(static o => o.Method is not null)).IsFalse().Because($"IntPtr's reflected {kind} stands down");
    }

    /// <summary>
    /// Built-in conversions answer before IntPtr's declared members in both directions: nint to long is the implicit
    /// built-in conversion C# 11 has, and (int)nint is its built-in explicit conversion, not IntPtr's op_Explicit.
    /// </summary>
    [Test]
    public async Task Provider_NintToLongIsImplicitBuiltIn_IntFromNintIsExplicitBuiltIn() {
        var toLong = Poly.Extensions.CSharp.CSharpTypeSystem.Shared.Conversion(Clr(typeof(nint)), Clr(typeof(long)));
        await Assert.That(toLong?.Kind).IsEqualTo(ConversionOperatorKind.Implicit);
        await Assert.That(toLong!.Method).IsNull();
        var toInt = Poly.Extensions.CSharp.CSharpTypeSystem.Shared.Conversion(Clr(typeof(nint)), Clr(typeof(int)));
        await Assert.That(toInt?.Kind).IsEqualTo(ConversionOperatorKind.Explicit);
        await Assert.That(toInt!.Method).IsNull();
        var toDecimal = Poly.Extensions.CSharp.CSharpTypeSystem.Shared.Conversion(Clr(typeof(nuint)), Clr(typeof(decimal)));
        await Assert.That(toDecimal?.Kind).IsEqualTo(ConversionOperatorKind.Implicit);
    }

    /// <summary>Every conversion between a native integer and a numeric type, against C#.</summary>
    [Test]
    public async Task Provider_EveryNativeConversion_AgreesWithCSharp() {
        await Assert.That(IntPtr.Size).IsEqualTo(8);
        var mismatches = new List<string>();
        var (implicitCount, explicitCount) = (0, 0);
        foreach (var (from, to) in CSharpOperatorOracle.ConversionUniverse()) {
            var expected = CSharpOperatorOracle.Conversion(from, to);
            implicitCount += expected is ConversionOperatorKind.Implicit ? 1 : 0;
            explicitCount += expected is ConversionOperatorKind.Explicit ? 1 : 0;
            var actual = Poly.Extensions.CSharp.CSharpTypeSystem.Shared.Conversion(Clr(from), Clr(to));
            if (actual?.Kind != expected)
                mismatches.Add($"{CSharpOperatorOracle.Keyword(from)} -> {CSharpOperatorOracle.Keyword(to)}: C# {expected?.ToString() ?? "none"}, provider {actual?.Kind.ToString() ?? "none"}");
            else if (actual is { Kind: ConversionOperatorKind.Implicit, Method: not null })
                mismatches.Add($"{CSharpOperatorOracle.Keyword(from)} -> {CSharpOperatorOracle.Keyword(to)}: an implicit native conversion is built in, provider states {actual.Method.Name}");
        }
        await Assert.That(mismatches).IsEmpty();
        // The oracle itself: 50 ordered pairs; C# 11 has 18 implicit native conversions, every other pair is explicit.
        await Assert.That(implicitCount).IsEqualTo(18);
        await Assert.That(explicitCount).IsEqualTo(32);
    }

    /// <summary>Every operator over two non-nullable numeric operands with a native integer, against C#: verdict and result type.</summary>
    [Test]
    public async Task Provider_EveryNonLiftedNativeCell_AgreesWithCSharp_InVerdictAndResultType() {
        await Assert.That(IntPtr.Size).IsEqualTo(8);
        var mismatches = new List<string>();
        var defined = 0;
        var policy = 0;
        foreach (var (kind, left, right) in CSharpOperatorOracle.Universe()) {
            if (!CSharpOperatorOracle.Numeric.Contains(left) || (right is not null && !CSharpOperatorOracle.Numeric.Contains(right)))
                continue;
            var oracle = CSharpOperatorOracle.Answer(kind, left, right);
            // Poly's shift-count policy (C# rejects, Poly defines): Roslyn rejects the cell, and the provider types it as C#
            // types the shift by an int count.
            if (kind is OperatorKind.ShiftLeft or OperatorKind.ShiftRight
                && CSharpBuiltIns.IsPolicyShiftCount(Poly.Extensions.CSharp.CSharpTypeSystem.SimpleTypeOf(right))
                && IntCountShift(kind, left) is { } shifted) {
                policy++;
                var typed = Clr(left).GetOperator(kind, Clr(right!), Poly.Extensions.CSharp.CSharpTypeSystem.Shared)?.ResultTypeDefinition.GetRuntimeType();
                if (oracle.Defined || typed != shifted)
                    mismatches.Add($"{CSharpOperatorOracle.Key(kind, left, right)}: policy, C# {(oracle.Defined ? "defines it" : oracle.Errors)}, provider {(typed is null ? "none" : CSharpOperatorOracle.Keyword(typed))}, int count {CSharpOperatorOracle.Keyword(shifted)}");
                continue;
            }
            defined += oracle.Defined ? 1 : 0;
            var resolution = Clr(left).GetOperator(kind, right is null ? null : Clr(right), Poly.Extensions.CSharp.CSharpTypeSystem.Shared);
            var actual = resolution?.ResultTypeDefinition.GetRuntimeType();
            if (actual != oracle.Type)
                mismatches.Add($"{CSharpOperatorOracle.Key(kind, left, right)}: C# {(oracle.Defined ? CSharpOperatorOracle.Keyword(oracle.Type!) : oracle.Errors)}, provider {(actual is null ? "none" : CSharpOperatorOracle.Keyword(actual))}");
        }
        await Assert.That(mismatches).IsEmpty();
        await Assert.That(defined).IsEqualTo(DefinedNonLiftedCells);
        // The policy cells with a native side: the 9 non-native integral lefts by nint and nuint, and nint and nuint by the 5
        // wider counts, times the 2 shifts.
        await Assert.That(policy).IsEqualTo(56);
    }

    /// <summary>The type C# gives a shift of <paramref name="left"/> by an int count, or null when it has none.</summary>
    private static Type? IntCountShift(OperatorKind kind, Type left) {
        if (CSharpOperatorOracle.IsNativeForm(left))
            return CSharpOperatorOracle.Answer(kind, left, typeof(int)) is { Defined: true } answer ? answer.Type : null;
        return CSharpOperatorBinder.ResultType(kind, Activator.CreateInstance(left)!, 1);
    }

    /// <summary>The oracle's own count, so an empty mismatch list cannot pass by finding no cell.</summary>
    private const int DefinedNonLiftedCells = 553;

    // ---- the grid (amendment 8) ----

    /// <summary>Every defined native-integer cell runs right; no cell states the right word under a type T-17 corrects.</summary>
    [Test]
    public async Task Grid_EveryDefinedCell_RunsRight_OrIsAListedRefusal() {
        await Assert.That(IntPtr.Size).IsEqualTo(8);
        var cells = NativeIntegerGrid.Cells.Value;
        var problems = cells
            .Where(static c => c.Class.StartsWith("defined:", StringComparison.Ordinal))
            .Where(static c => c.Class != "defined: runs right")
            .Select(static c => c.Line)
            .ToArray();
        await Assert.That(problems).IsEmpty();
        await Assert.That(cells.Count).IsEqualTo(3336);
        await Assert.That(cells.Count(static c => c.Class == "defined: runs right")).IsEqualTo(RunsRight);
    }

    /// <summary>T-22a: the 24 bitwise cells whose stated type was the left operand's now run right (2,174 before).</summary>
    private const int RunsRight = 2198;

    /// <summary>An undefined arithmetic or comparison cell is rejected; only bitwise, shift and unary-minus cells may be accepted (T-22).</summary>
    [Test]
    [DependsOn(nameof(Grid_EveryDefinedCell_RunsRight_OrIsAListedRefusal), ProceedOnFailure = true)]
    public async Task Grid_UndefinedArithmeticAndComparison_AreRejected() {
        var accepted = NativeIntegerGrid.Cells.Value
            .Where(static c => c.Class.StartsWith("undefined:", StringComparison.Ordinal) && c.Class != "undefined: rejected")
            .Where(static c => c.Kind is not (OperatorKind.BitwiseAnd or OperatorKind.BitwiseOr or OperatorKind.BitwiseXor
                or OperatorKind.ShiftLeft or OperatorKind.ShiftRight or OperatorKind.UnaryMinus or OperatorKind.BitwiseNot))
            .Select(static c => c.Line)
            .ToArray();
        await Assert.That(accepted).IsEmpty();
    }

    // ---- constants (amendment 2) and the writer ----

    /// <summary>
    /// Constant folding's cell table excludes IntPtr and UIntPtr: native constants are not folded, and the VM computes
    /// them, for every one of the grid's 16 binary kinds (a shift's count is an int constant) and for both native types.
    /// </summary>
    [Test]
    public async Task NativeConstants_DeclineToFold_AndRun() {
        await Assert.That(IntPtr.Size).IsEqualTo(8);
        var swept = 0;
        foreach (var native in CSharpOperatorOracle.Native) {
            foreach (var kind in NativeIntegerGrid.Kinds) {
                var shift = kind is OperatorKind.ShiftLeft or OperatorKind.ShiftRight;
                object left = native == typeof(nint) ? (nint)13 : (nuint)13;
                object right = shift ? 2 : native == typeof(nint) ? (nint)4 : (nuint)4;
                var node = NativeIntegerGrid.Build(kind, new Constant(left), new Constant(right));
                var analysis = CSharpInterpreter.Analyze(node);
                await Assert.That(analysis.Diagnostics.Where(static d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error).Select(static d => d.Message).ToArray()).IsEmpty().Because(kind.ToString());
                await Assert.That(analysis.GetNodeReplacement(node)).IsNull().Because($"{native.Name} {kind} is not folded");
                var program = CSharpInterpreter.Compile(node, analysis);
                using var exec = CSharpInterpreter.Execute(program);
                var expected = CSharpOperatorOracle.Value(kind, native, shift ? typeof(int) : native, left, right).Value;
                await Assert.That(NativeIntegerGrid.Format(NativeIntegerGrid.Read(exec, program.RootClrType))).IsEqualTo(NativeIntegerGrid.Format(expected)).Because($"{native.Name} {kind}");
                swept++;
            }
        }
        await Assert.That(swept).IsEqualTo(32);
    }

    /// <summary>The writer prints the C# keyword for a native-integer type reference, never the enum member name.</summary>
    [Test]
    public async Task Writer_PrintsTheNativeKeyword() {
        var printed = new Poly.Extensions.CSharp.CSharpWriter().Write(new TypeCast(new Variable("x"), TypeReference.To(typeof(nint))));
        await Assert.That(printed).Contains("(nint)");
        await Assert.That(printed).DoesNotContain("NInt");
        await Assert.That(Poly.Extensions.CSharp.CSharpTypeNames.SpellingOf(typeof(nuint))).IsEqualTo("nuint");
    }

    // ---- fix round 1: casts, assignments and constants outside operators (review F1, F4) ----

    /// <summary>Every explicit cast between a native integer and a numeric type (50 pairs), against C#'s <c>(to)a</c>, unchecked.</summary>
    [Test]
    public async Task Casts_EveryNativeCast_AgreesWithCSharp() {
        await Assert.That(IntPtr.Size).IsEqualTo(8);
        var cells = CSharpOperatorOracle.ConversionUniverse().Select(static p => NativeConversionGrid.EvaluateCast(p.From, p.To)).ToArray();
        await Assert.That(cells.Where(static c => c.Class != "runs right").Select(static c => c.Line).ToArray()).IsEmpty();
        await Assert.That(cells.Length).IsEqualTo(50);
    }

    /// <summary>
    /// An assignment converts implicitly or not at all: each of C#'s 18 implicit native conversions assigns into a
    /// variable whose prior type is the target and runs with C#'s value; each of the 32 explicit-only pairs is rejected.
    /// </summary>
    [Test]
    public async Task Assignments_ImplicitNativeConversions_Run_ExplicitOnesAreRejected() {
        await Assert.That(IntPtr.Size).IsEqualTo(8);
        var cells = CSharpOperatorOracle.ConversionUniverse().Select(static p => NativeConversionGrid.EvaluateAssign(p.From, p.To)).ToArray();
        var wrong = cells.Where(c => c.Class != (CSharpOperatorOracle.Conversion(c.From, c.To) is ConversionOperatorKind.Implicit ? "runs right" : "rejected"))
            .Select(static c => c.Line).ToArray();
        await Assert.That(wrong).IsEmpty();
        await Assert.That(cells.Count(static c => c.Class == "runs right")).IsEqualTo(18);
    }

    /// <summary>An <c>int</c> (and a <c>uint</c>) assigned to a native-integer lambda parameter, as C# assigns it.</summary>
    [Test]
    [Arguments(typeof(int), typeof(nint))]
    [Arguments(typeof(uint), typeof(nuint))]
    [Arguments(typeof(nint), typeof(long))]
    public async Task AssignToANativeParameter_RunsAsCSharp(Type from, Type to) {
        var body = new Block([new Assignment(new Variable("p"), Param("i", from)), new Variable("p")], []);
        var seed = Activator.CreateInstance(to)!;
        var node = new Invoke(new Lambda([Param("p", to)], body), new Constant(seed));
        var analysis = CSharpInterpreter.Analyze(node);
        await Assert.That(analysis.Diagnostics.Where(static d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error).Select(static d => d.Message).ToArray()).IsEmpty();
        var program = CSharpInterpreter.Compile(node, analysis);
        foreach (var value in new[] { NativeIntegerGrid.Values[from].Stress, NativeIntegerGrid.Values[from].Plain }) {
            using var exec = CSharpInterpreter.Execute(program, value);
            await Assert.That(NativeIntegerGrid.Format(NativeIntegerGrid.Read(exec, program.RootClrType)))
                .IsEqualTo(NativeIntegerGrid.Format(CSharpOperatorOracle.ConversionValue(from, to, value, implicitOnly: true).Value));
        }
    }

    /// <summary>
    /// A signed integral constant beside a native form (704 cells: 11 kinds, 4 native forms, 1 and -1 of sbyte, short,
    /// int and long, either side): the verdict is C#'s (10.2.11 lets a non-negative constant meet <c>nuint</c>, as it meets
    /// <c>ulong</c>), and a cell C# defines runs with its value.
    /// </summary>
    [Test]
    public async Task Constants_BesideANativeForm_AreJudgedAndRunAsCSharp() {
        await Assert.That(IntPtr.Size).IsEqualTo(8);
        var cells = CSharpOperatorOracle.ConstantUniverse().Select(static c => NativeConversionGrid.EvaluateConstant(c.Kind, c.Operand, c.Constant, c.ConstantLeft)).ToArray();
        await Assert.That(cells.Where(static c => c.Class is not ("runs right" or "right word, stated type differs" or "undefined: rejected")).Select(static c => c.Line).ToArray()).IsEmpty();
        await Assert.That(cells.Length).IsEqualTo(704);
        await Assert.That(cells.Count(static c => c.Class == "runs right")).IsEqualTo(DefinedConstantCells);
        // T-17 typed 78 of the 104 right-word cells as C#'s type. The 20 that remain are a `long` constant beside `nuint`/`nuint?`: nuint beside it is judged by ConstantOperandRule as nuint where C# says ulong (T-26), and `x * 1L`, `x / 1L`, `x % 1L` fold to x with the rule's nuint result type (T-26). Issue #1439 removed the six `nint` cells by keeping the long result type on identity folds.
        var stated = cells.Where(static c => c.Class == "right word, stated type differs").Select(static c => c.Key).ToArray();
        await Assert.That((stated.Length, Poly.Tests.DomainModeling.Analysis.LedgerCheck.Checksum(stated))).IsEqualTo(StatedTypeConstantCells);
        // T-26's, two groups: nuint beside a long constant under Add or Subtract (ConstantOperandRule judges it as nuint, C# says ulong), and the
        // nuint identity folds x * 1L, x / 1L, x % 1L (the rule's nuint result type; C# says long); both are removed with the constant conversion (T-26).
        var rule = stated.Where(static key => key.Contains(" Add ", StringComparison.Ordinal) || key.Contains(" Subtract ", StringComparison.Ordinal)).ToArray();
        var folds = stated.Except(rule).ToArray();
        await Assert.That((rule.Length, Poly.Tests.DomainModeling.Analysis.LedgerCheck.Checksum(rule))).IsEqualTo(StatedTypeConstantRuleCells);
        await Assert.That((folds.Length, Poly.Tests.DomainModeling.Analysis.LedgerCheck.Checksum(folds))).IsEqualTo(StatedTypeConstantFoldCells);
    }

    private const int DefinedConstantCells = 420;

    private static readonly (int, string) StatedTypeConstantCells = (20, "82a78aa24181a217");

    private static readonly (int, string) StatedTypeConstantRuleCells = (8, "d0fdea1e57dc3890");

    private static readonly (int, string) StatedTypeConstantFoldCells = (12, "11e5f774b57d9fda");

    // ---- F2, F3, F5 ----

    /// <summary>A type-definition node's native-integer property resolves to the native type, not object.</summary>
    [Test]
    public async Task TypeDefinitionNode_NativeIntegerProperty_ResolvesToTheNativeType() {
        var holder = new TypeDefinitionNode("NativeHolder",
            Properties: [
                new PropertyDefinitionNode("Signed", TypeReference.To(typeof(nint)), Getter: new PropertyGetterDefinitionNode()),
                new PropertyDefinitionNode("Unsigned", TypeReference.To(typeof(nuint)), Getter: new PropertyGetterDefinitionNode())
            ]);
        var context = Poly.AbstractSyntax.Analysis.AnalysisContext.CreateDefault(CSharpTypeSystem.Shared);
        new Poly.AbstractSyntax.Analysis.TypeDefinitionNodeAnalyzer().Analyze(context, holder);
        var properties = context.TypeSystem.Resolve("NativeHolder")!.Properties.ToDictionary(static p => p.Name, static p => p.MemberTypeDefinition.GetRuntimeType());
        await Assert.That(properties["Signed"]).IsEqualTo(typeof(nint));
        await Assert.That(properties["Unsigned"]).IsEqualTo(typeof(nuint));
    }

    /// <summary>A native-integer result reads through GetValue as the native type.</summary>
    [Test]
    public async Task GetValue_OfANativeResult_IsTheNativeValue() {
        using (var signed = CSharpInterpreter.Execute(CSharpInterpreter.Compile(new Add(Param("a", typeof(nint)), Param("b", typeof(nint)))), (nint)(-7), (nint)2))
            await Assert.That(signed.GetValue<nint>()).IsEqualTo((nint)(-5));
        var high = unchecked((nuint)0x8000_0000_0000_0005UL);
        using (var unsigned = CSharpInterpreter.Execute(CSharpInterpreter.Compile(new Add(Param("a", typeof(nuint)), Param("b", typeof(nuint)))), high, (nuint)2))
            await Assert.That(unsigned.GetValue<nuint>()).IsEqualTo(high + 2);
    }

    /// <summary>
    /// The edge cases C# throws on, with the exception C# throws: <c>MinValue / -1</c> and <c>MinValue % -1</c>, a zero
    /// divisor, and the unchecked <c>-MinValue</c>, for <c>nint</c>, <c>nint?</c> and (a zero divisor) <c>nuint</c>.
    /// </summary>
    [Test]
    [Arguments(OperatorKind.Divide, typeof(nint), typeof(nint), "min", "-1")]
    [Arguments(OperatorKind.Modulo, typeof(nint), typeof(nint), "min", "-1")]
    [Arguments(OperatorKind.Divide, typeof(nint), typeof(nint), "min", "0")]
    [Arguments(OperatorKind.Modulo, typeof(nint), typeof(nint), "min", "0")]
    [Arguments(OperatorKind.Divide, typeof(nint?), typeof(nint), "min", "-1")]
    [Arguments(OperatorKind.Modulo, typeof(nint), typeof(nint?), "min", "-1")]
    [Arguments(OperatorKind.Divide, typeof(nuint), typeof(nuint), "min", "0")]
    [Arguments(OperatorKind.Modulo, typeof(nuint), typeof(nuint), "min", "0")]
    [Arguments(OperatorKind.Divide, typeof(nint), typeof(int), "min", "-1")]
    [Arguments(OperatorKind.UnaryMinus, typeof(nint), null, "min", null)]
    [Arguments(OperatorKind.UnaryMinus, typeof(nint?), null, "min", null)]
    public async Task EdgeValues_ThrowOrWrapAsCSharpDoes(OperatorKind kind, Type left, Type? right, string leftValue, string? rightValue) {
        await Assert.That(IntPtr.Size).IsEqualTo(8);
        static object? Value(Type type, string text) {
            var underlying = Nullable.GetUnderlyingType(type) ?? type;
            return text == "min"
                ? underlying == typeof(nint) ? nint.MinValue : unchecked((nuint)0x8000_0000_0000_0000UL)
                : underlying == typeof(nint) ? (nint)long.Parse(text, CultureInfo.InvariantCulture)
                : underlying == typeof(nuint) ? (nuint)ulong.Parse(text, CultureInfo.InvariantCulture)
                : int.Parse(text, CultureInfo.InvariantCulture);
        }
        var l = Value(left, leftValue);
        var r = right is null ? null : Value(right, rightValue!);
        var expected = CSharpOperatorOracle.Value(kind, left, right, l, r);
        var node = NativeIntegerGrid.Build(kind, Param("a", left), right is null ? null : Param("b", right));
        var program = CSharpInterpreter.Compile(node);
        string actual;
        try {
            using var exec = CSharpInterpreter.Execute(program, right is null ? new object?[] { l } : new object?[] { l, r });
            actual = NativeIntegerGrid.Format(NativeIntegerGrid.Read(exec, program.RootClrType));
        }
        catch (Exception ex) {
            actual = $"throws {ex.GetType().Name}";
        }
        await Assert.That(actual).IsEqualTo(expected.Throws is { } thrown ? $"throws {thrown}" : NativeIntegerGrid.Format(expected.Value));
    }
}

/// <summary>Casts, assignments and constant operands over native integers, each against <see cref="CSharpOperatorOracle"/>.</summary>
internal static class NativeConversionGrid {
    public sealed record Cell(string Key, Type From, Type To, string Class, string Detail) {
        public string Line => $"{Key} | {Class} | {Detail}";
    }

    private static Parameter Param(string name, Type type) => new(name, TypeReference.To(type));

    private static string Errors(AnalysisResult analysis) =>
        string.Join("; ", analysis.Diagnostics.Where(static d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error).Select(static d => d.Message));

    /// <summary>Runs <paramref name="node"/> on each argument set and compares with C#'s answer for it.</summary>
    private static (string Class, string Detail) Run(Node node, IEnumerable<(object?[] Args, string Expected)> runs, Type? statedType) {
        AnalysisResult analysis;
        VmProgram program;
        try {
            analysis = CSharpInterpreter.Analyze(node, ClrTypeDefinitionRegistry.Shared);
            if (Errors(analysis) is { Length: > 0 } errors)
                return ("rejected", errors);
            program = CSharpInterpreter.Compile(node, analysis);
        }
        catch (Exception ex) {
            return ("throws", $"{ex.GetType().Name}: {ex.Message}");
        }
        var detail = new List<string>();
        var typeDiffers = statedType is not null && program.RootClrType != statedType;
        var (right, word) = (true, true);
        foreach (var (args, expected) in runs) {
            string actual;
            string? asStated = null;
            try {
                using var exec = CSharpInterpreter.Execute(program, args);
                actual = NativeIntegerGrid.Format(NativeIntegerGrid.Read(exec, program.RootClrType));
                if (typeDiffers)
                    asStated = NativeIntegerGrid.Format(NativeIntegerGrid.Read(exec, statedType));
            }
            catch (Exception ex) {
                actual = $"throws {ex.GetType().Name}";
            }
            right &= actual == expected;
            word &= actual == expected || asStated == expected;
            detail.Add(actual == expected ? actual : $"VM {actual}, C# {expected}");
        }
        // As in the operator grid: the word is C#'s value under C#'s type, and the stated type is the lowered analysis's (T-17).
        var cls = !word ? "wrong" : typeDiffers ? "right word, stated type differs" : right ? "runs right" : "wrong";
        return (cls, $"type {program.RootClrType?.Name}; {string.Join("; ", detail)}");
    }

    private static string Expected(CSharpOperatorOracle.ValueAnswer answer) =>
        answer.Throws is { } thrown ? $"throws {thrown}" : NativeIntegerGrid.Format(answer.Value);

    private static object[] ValuesOf(Type type) => [NativeIntegerGrid.Values[type].Stress, NativeIntegerGrid.Values[type].Plain];

    public static Cell EvaluateCast(Type from, Type to) {
        var node = new TypeCast(Param("a", from), TypeReference.To(to));
        var (cls, detail) = Run(node, ValuesOf(from).Select(v => (new object?[] { v }, Expected(CSharpOperatorOracle.ConversionValue(from, to, v, implicitOnly: false)))), to);
        return new($"({CSharpOperatorOracle.Keyword(to)}){CSharpOperatorOracle.Keyword(from)}", from, to, cls, detail);
    }

    /// <summary><c>v = seed; v = a; v</c>: the first write gives <c>v</c> the target type, the second converts.</summary>
    public static Cell EvaluateAssign(Type from, Type to) {
        var v = new Variable("v");
        var node = new Block([new Assignment(v, Param("seed", to)), new Assignment(v, Param("a", from)), v], [v]);
        var seed = NativeIntegerGrid.Values[to].Plain;
        var implicitly = CSharpOperatorOracle.Conversion(from, to) is ConversionOperatorKind.Implicit;
        var (cls, detail) = Run(node, ValuesOf(from).Select(a => (new object?[] { seed, a },
            implicitly ? Expected(CSharpOperatorOracle.ConversionValue(from, to, a, implicitOnly: true)) : "C# rejects")), to);
        return new($"{CSharpOperatorOracle.Keyword(to)} v = {CSharpOperatorOracle.Keyword(from)}", from, to, cls, detail);
    }

    public static Cell EvaluateConstant(OperatorKind kind, Type operand, object constant, bool constantLeft) {
        var answer = CSharpOperatorOracle.ConstantAnswer(kind, operand, constant, constantLeft);
        var node = constantLeft
            ? NativeIntegerGrid.Build(kind, new Constant(constant), Param("x", operand))
            : NativeIntegerGrid.Build(kind, Param("x", operand), new Constant(constant));
        var underlying = Nullable.GetUnderlyingType(operand) ?? operand;
        var values = ValuesOf(underlying).Cast<object?>().Concat(Nullable.GetUnderlyingType(operand) is null ? [] : new object?[] { null });
        var key = CSharpOperatorOracle.ConstantKey(kind, operand, constant, constantLeft);
        if (!answer.Defined) {
            var (verdict, why) = Run(node, [], null);
            return new(key, operand, operand, verdict == "rejected" ? "undefined: rejected" : $"undefined: {verdict}", why);
        }
        var (cls, detail) = Run(node, values.Select(x => (new object?[] { x }, Expected(Invoke(answer.Method!, x)))), answer.Type);
        return new(key, operand, operand, cls, detail);
    }

    private static CSharpOperatorOracle.ValueAnswer Invoke(MethodInfo method, object? argument) {
        try {
            return new(method.Invoke(null, [argument]), null);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is { } inner) {
            return new(null, inner.GetType().Name);
        }
    }
}