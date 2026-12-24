using System.Globalization;
using System.Reflection;

using Microsoft.CSharp.RuntimeBinder;

using Poly.Interpretation;
using Poly.Extensions.CSharp;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;
using Poly.Tests.DomainModeling.Analysis;

namespace Poly.Tests.Interpretation;

/// <summary>
/// The closed-generic probe the bridge grid calls (T-19 lock, amendment 1): a module lambda passed to
/// <c>Expression&lt;Func&lt;TA, TB, TR&gt;&gt;</c> is quoted by the lambda bridge; the probe compiles the quoted tree, runs it
/// on the operands and records the tree and the result through an <see cref="AsyncLocal{T}"/>, read host-side.
/// </summary>
public static class BridgeProbe<TA, TB, TR> {
    public static void Apply(System.Linq.Expressions.Expression<Func<TA, TB, TR>> f, TA a, TB b) =>
        BridgeProbeLog.Record(f, () => f.Compile()(a, b));
}

/// <summary>The arity-1 probe, for unary kinds and one-operand bodies.</summary>
public static class BridgeProbe<TA, TR> {
    public static void Apply(System.Linq.Expressions.Expression<Func<TA, TR>> f, TA a) =>
        BridgeProbeLog.Record(f, () => f.Compile()(a));
}

/// <summary>CLR methods with unsigned parameters, called from inside a bridged body.</summary>
public static class BridgeProbeTargets {
    public static int SideEffectCalls;

    public static int Bump() {
        SideEffectCalls++;
        return 5;
    }

    public static ulong TakeUInt64(ulong value) => value;

    public static uint TakeUInt32(uint value) => value;

    public static int? Echo(int? value) => value;
}

internal sealed record BridgeProbeRecord(System.Linq.Expressions.LambdaExpression Tree, object? Value, Exception? Error);

internal static class BridgeProbeLog {
    /// <summary>Per execution context: the VM calls the probe on the calling thread, so a cell reads its own record.</summary>
    private static readonly AsyncLocal<BridgeProbeRecord?> Last = new();

    public static void Record(System.Linq.Expressions.LambdaExpression tree, Func<object?> run) {
        object? value = null;
        Exception? error = null;
        try {
            value = run();
        }
        catch (Exception ex) {
            error = ex;
        }
        Last.Value = new(tree, value, error);
    }

    public static BridgeProbeRecord? Take() {
        var record = Last.Value;
        Last.Value = null;
        return record;
    }
}

/// <summary>An operand of the bridge grid: one of the operator ledger's CLR operands, optionally as <c>Nullable&lt;T&gt;</c>.</summary>
internal sealed record BridgeOperand(OracleOperand Operand, bool Nullable) {
    public Type Underlying => Operand.Clr!;

    public Type Clr => Nullable ? typeof(Nullable<>).MakeGenericType(Underlying) : Underlying;

    public string Name => Nullable ? Operand.Name + "?" : Operand.Name;
}

/// <summary>One value set of a cell: the root arguments fed to the probe.</summary>
internal sealed record BridgeSet(string Name, object? Left, object? Right);

/// <summary>
/// One cell of a bridge grid: a lambda body over the probe's parameters (<c>x</c>, and <c>y</c> for arity 2), the probe's
/// return type, and the value sets. <see cref="Key"/> is unique within <see cref="Grid"/>.
/// </summary>
internal sealed record BridgeCase(
    string Grid, string Key, OperatorKind? Op, BridgeOperand Left, BridgeOperand? Right, Type Return,
    Func<Parameter, Parameter?, Node> Body, IReadOnlyList<BridgeSet> Sets) {
    public string Line => $"{Grid} {Key}";
}

/// <summary>
/// What a cell did. <see cref="Stage"/> is <c>ran</c>, <c>analysis-rejected</c> (an analysis error inside the lambda body),
/// <c>main-rejected</c> (the main emitter refused the body while compiling the program's function table, before the bridge
/// quotes it), <c>bridge-rejected</c> (the bridge's own <c>LambdaBridgeRefusalException</c>), <c>emit-throws</c>
/// (any other exception while the bridge quotes the body, for example from <c>System.Linq.Expressions</c>) or
/// <c>harness-error</c> (an analysis error outside the body, or no probe record: the grid itself is wrong). <see cref="Replaced"/>: the analysis replaced the body node,
/// with a node of kind <see cref="ReplacedBy"/> (not rendered: the master answers predate it). <see cref="RewrappedRaw"/>: the
/// bridge refusal restates a raw exception from the body compile (<c>AbiEmitter.QuoteBodyRefusal</c>; not rendered).
/// </summary>
internal sealed record BridgeOutcome(string Stage, bool Replaced, string? Type, IReadOnlyList<string> Runs, string? Message, string? ReplacedBy = null, bool RewrappedRaw = false) {
    public bool Refused => Stage is "analysis-rejected" or "main-rejected" or "bridge-rejected" or "emit-throws";

    /// <summary>The outcome without the replacement flag: what a caller observes.</summary>
    public string Observed => Stage == "ran" ? $"ran; {Type}; {string.Join("; ", Runs)}" : $"{Stage}: {Message}";

    public string Render => Stage == "ran" && Replaced ? $"ran replaced; {Type}; {string.Join("; ", Runs)}" : Observed;
}

/// <summary>What C# says the cell is: defined with a type and the value per set, or undefined (C# rejects it).</summary>
internal sealed record BridgeExpectation(bool Defined, string? Type, IReadOnlyList<string> Runs) {
    public static readonly BridgeExpectation Undefined = new(false, null, []);

    public string Render => Defined ? $"ran; {Type}; {string.Join("; ", Runs)}" : "refused";
}

/// <summary>
/// The lambda bridge grid (T-19). The operands are the operator ledger's CLR numeric, char and Boolean operands
/// (<see cref="OperatorOracle.Operands"/>, with its Stress and Plain values), and the kinds are every
/// <see cref="OperatorKind"/> with a node. Each cell passes a module lambda to a closed <see cref="BridgeProbe{TA, TB, TR}"/>
/// so the VM's lambda bridge quotes it, and records the stage it reaches, the bridged body's static type (read from the
/// quoted tree, so <c>int?</c> and <c>int</c> differ) and the value per set. The expectation is C#'s, from the runtime
/// binder on the operand values (and C#'s lifting rules for <c>Nullable&lt;T&gt;</c>), cross-checked against the type
/// provider's <c>GetOperator</c>.
/// </summary>
internal static class BridgeGrid {
    private static readonly string[] GovernedNames =
        ["Number", "Int32", "Decimal", "Float", "Float32", "Int8", "Int16", "UInt8", "UInt16", "UInt32", "UInt64", "Char", "Boolean"];

    /// <summary>The one read of the ledger's operand set: its CLR numeric, char and Boolean operands.</summary>
    public static IReadOnlyList<OracleOperand> Operands { get; } =
        [.. OperatorOracle.Operands.Where(static o => GovernedNames.Contains(o.Name, StringComparer.Ordinal))];

    private static OracleOperand OperandOf(Type clr) => Operands.Single(o => o.Clr == clr);

    private static BridgeOperand P(OracleOperand o) => new(o, false);

    private static BridgeOperand N(OracleOperand o) => new(o, true);

    public static bool IsComparison(OperatorKind kind) =>
        kind is OperatorKind.Equal or OperatorKind.NotEqual or OperatorKind.LessThan or OperatorKind.LessThanOrEqual
            or OperatorKind.GreaterThan or OperatorKind.GreaterThanOrEqual;

    public static bool IsArithmetic(OperatorKind kind) =>
        kind is OperatorKind.Add or OperatorKind.Subtract or OperatorKind.Multiply or OperatorKind.Divide or OperatorKind.Modulo;

    public static string TypeName(Type type) =>
        Nullable.GetUnderlyingType(type) is { } underlying ? underlying.Name + "?" : type.Name;

    private static IReadOnlyList<BridgeSet> BinarySets(BridgeOperand left, BridgeOperand right) {
        var sets = new List<BridgeSet> {
            new("S1", left.Operand.Stress, right.Operand.Plain),
            new("S2", left.Operand.Plain, right.Operand.Stress)
        };
        if (left.Nullable)
            sets.Add(new("N1", null, right.Operand.Plain));
        if (right.Nullable)
            sets.Add(new("N2", left.Operand.Plain, null));
        if (left.Nullable && right.Nullable)
            sets.Add(new("N3", null, null));
        return sets;
    }

    private static IReadOnlyList<BridgeSet> UnarySets(BridgeOperand operand) {
        var sets = new List<BridgeSet> { new("S1", operand.Operand.Stress, null), new("S2", operand.Operand.Plain, null) };
        if (operand.Nullable)
            sets.Add(new("N1", null, null));
        return sets;
    }

    private static BridgeCase OperatorCase(string grid, OperatorKind kind, BridgeOperand left, BridgeOperand? right) =>
        new(grid, $"{left.Name} {kind} {right?.Name ?? "-"}", kind, left, right, typeof(object),
            (x, y) => ConstantFoldGrid.Build(kind, x, y), right is null ? UnarySets(left) : BinarySets(left, right));

    private static IEnumerable<OperatorKind> Kinds() =>
        Enum.GetValues<OperatorKind>().Where(static k => k is not OperatorKind.UnaryPlus);

    /// <summary>Every kind over every ordered pair of non-nullable operands (unary kinds over each operand).</summary>
    public static IEnumerable<BridgeCase> OperatorCases() {
        foreach (var kind in Kinds()) {
            foreach (var left in Operands) {
                if (OperatorShape.ArityOf(kind) == 1) {
                    yield return OperatorCase("operator", kind, P(left), null);
                    continue;
                }
                foreach (var right in Operands)
                    yield return OperatorCase("operator", kind, P(left), P(right));
            }
        }
    }

    /// <summary>
    /// The nullable shapes, one by one: for each operand T and kind, <c>(T?, T)</c>, <c>(T, T?)</c>, <c>(T?, T?)</c> and
    /// <c>(T?, U)</c> for every other operand U; unary kinds over <c>T?</c>.
    /// </summary>
    public static IEnumerable<BridgeCase> NullableCases() {
        foreach (var kind in Kinds()) {
            foreach (var t in Operands) {
                if (OperatorShape.ArityOf(kind) == 1) {
                    yield return OperatorCase("nullable", kind, N(t), null);
                    continue;
                }
                yield return OperatorCase("nullable", kind, N(t), P(t));
                yield return OperatorCase("nullable", kind, P(t), N(t));
                yield return OperatorCase("nullable", kind, N(t), N(t));
                foreach (var u in Operands) {
                    if (u != t)
                        yield return OperatorCase("nullable", kind, N(t), P(u));
                }
            }
        }
    }

    /// <summary>
    /// A conditional over two arms, <c>x == x ? x : y</c> (the condition is not a constant, so nothing prunes it), for every
    /// ordered pair of operands as <c>(T, U)</c>, <c>(T?, U)</c>, <c>(T, U?)</c> and <c>(T?, U?)</c>.
    /// </summary>
    public static IEnumerable<BridgeCase> ConditionalCases() {
        foreach (var (ln, rn) in new[] { (false, false), (true, false), (false, true), (true, true) }) {
            foreach (var left in Operands) {
                foreach (var right in Operands) {
                    var (l, r) = (new BridgeOperand(left, ln), new BridgeOperand(right, rn));
                    yield return new("conditional", $"{l.Name} ? {r.Name}", null, l, r, typeof(object),
                        static (x, y) => new Conditional(new Equal(x, x), x, y!), BinarySets(l, r));
                }
            }
        }
    }

    /// <summary>
    /// The return coercion: the body <c>x</c> of type S returned into <c>Func&lt;S, T&gt;</c>, for every ordered pair as
    /// <c>S → T</c>, <c>S → T?</c>, <c>S? → T?</c> and <c>S? → T</c>.
    /// </summary>
    public static IEnumerable<BridgeCase> ReturnCases() {
        foreach (var (sn, tn) in new[] { (false, false), (false, true), (true, true), (true, false) }) {
            foreach (var source in Operands) {
                foreach (var target in Operands) {
                    var (s, t) = (new BridgeOperand(source, sn), new BridgeOperand(target, tn));
                    yield return new("return", $"{s.Name} -> {t.Name}", null, s, null, t.Clr,
                        static (x, _) => x, UnarySets(s));
                }
            }
        }
    }

    private static readonly OperatorKind[] ConstantRuleKinds = [
        OperatorKind.Add, OperatorKind.Subtract, OperatorKind.Multiply, OperatorKind.Divide, OperatorKind.Modulo,
        OperatorKind.Equal, OperatorKind.NotEqual, OperatorKind.LessThan, OperatorKind.LessThanOrEqual,
        OperatorKind.GreaterThan, OperatorKind.GreaterThanOrEqual
    ];

    private static readonly object[] SignedConstants = [(sbyte)1, (short)1, 1, 1L, (sbyte)-1, (short)-1, -1, -1L];

    private static string ConstantName(object value) => $"{value.GetType().Name}({ConstantFoldGrid.Format(value)})";

    /// <summary>
    /// The owner's narrow exception (#679 6842272727): a signed integral constant beside a <c>ulong</c> parameter, a
    /// <c>ulong?</c> parameter or a <c>Constant(ulong)</c>, on either side, for the five arithmetic and six comparison kinds.
    /// </summary>
    public static IEnumerable<BridgeCase> UInt64ConstantCases() {
        var uint64 = OperandOf(typeof(ulong));
        foreach (var kind in ConstantRuleKinds) {
            foreach (var constant in SignedConstants) {
                foreach (var other in new[] { "x", "x?", "5UL" }) {
                    foreach (var constantOnLeft in new[] { false, true }) {
                        var operand = new BridgeOperand(uint64, other == "x?");
                        Node Side(Parameter x) => other == "5UL" ? new Constant(5UL) : x;
                        var key = constantOnLeft
                            ? $"{ConstantName(constant)} {kind} {other}"
                            : $"{other} {kind} {ConstantName(constant)}";
                        yield return new("uint64-constant", key, kind, operand, null, typeof(object),
                            (x, _) => constantOnLeft
                                ? ConstantFoldGrid.Build(kind, new Constant(constant), Side(x))
                                : ConstantFoldGrid.Build(kind, Side(x), new Constant(constant)),
                            UnarySets(operand));
                    }
                }
            }
        }
    }

    /// <summary>
    /// An <c>int</c> constant beside a <c>uint</c> parameter, every binary kind, both sides. C# converts a non-negative
    /// constant to <c>uint</c> (spec 10.2.11); the owner's exception does not cover <c>uint</c> (#679 6842272727).
    /// </summary>
    public static IEnumerable<BridgeCase> UInt32ConstantCases() {
        var uint32 = P(OperandOf(typeof(uint)));
        foreach (var kind in Kinds().Where(static k => OperatorShape.ArityOf(k) == 2 && k is not (OperatorKind.And or OperatorKind.Or))) {
            foreach (var constant in new object[] { 1, -1 }) {
                foreach (var constantOnLeft in new[] { false, true }) {
                    var key = constantOnLeft ? $"{ConstantName(constant)} {kind} x" : $"x {kind} {ConstantName(constant)}";
                    yield return new("uint32-constant", key, kind, uint32, null, typeof(object),
                        (x, _) => constantOnLeft
                            ? ConstantFoldGrid.Build(kind, new Constant(constant), x)
                            : ConstantFoldGrid.Build(kind, x, new Constant(constant)),
                        UnarySets(uint32));
                }
            }
        }
    }

    private static readonly Type[] UnsignedTargets = [typeof(byte), typeof(ushort), typeof(uint), typeof(ulong), typeof(sbyte), typeof(short), typeof(char)];

    /// <summary>
    /// A non-negative signed constant where a CLR parameter of a narrower or unsigned type wants it: as the lambda's
    /// return (<c>Func&lt;int, T&gt;</c>, body the constant) and as the argument of a CLR method taking <c>uint</c> or
    /// <c>ulong</c>. C# converts each in-range constant implicitly (spec 10.2.11).
    /// </summary>
    public static IEnumerable<BridgeCase> ConstantParameterCases() {
        var int32 = P(OperandOf(typeof(int)));
        foreach (var constant in new object[] { (sbyte)1, (short)1, 1, 1L }) {
            foreach (var target in UnsignedTargets) {
                yield return new("constant-parameter", $"return {ConstantName(constant)} -> {target.Name}", null, int32, null, target,
                    (_, _) => new Constant(constant), [new("S1", 7, null)]);
            }
            foreach (var method in new[] { nameof(BridgeProbeTargets.TakeUInt32), nameof(BridgeProbeTargets.TakeUInt64) }) {
                yield return new("constant-parameter", $"{method}({ConstantName(constant)})", null, int32, null, typeof(object),
                    (_, _) => new Invoke(new Member(TypeReference.To(typeof(BridgeProbeTargets)), method), new Constant(constant)),
                    [new("S1", 7, null)]);
            }
        }
    }

    /// <summary>
    /// The coalesce <c>x ?? y</c> (closing round, F1): the left a nullable of each operand, the right each operand, and the
    /// <c>int</c> constant <c>0</c>.
    /// </summary>
    public static IEnumerable<BridgeCase> CoalesceCases() {
        foreach (var left in Operands) {
            var l = N(left);
            foreach (var right in Operands) {
                var r = P(right);
                yield return new("coalesce", $"{l.Name} ?? {r.Name}", null, l, r, typeof(object),
                    static (x, y) => new Coalesce(x, y!), [new("N1", null, r.Operand.Plain), new("S1", l.Operand.Stress, r.Operand.Plain), new("S2", l.Operand.Plain, r.Operand.Stress)]);
            }
            yield return new("coalesce", $"{l.Name} ?? Int32(0)", null, l, null, typeof(object),
                static (x, _) => new Coalesce(x, new Constant(0)), [new("N1", null, null), new("S1", l.Operand.Stress, null), new("S2", l.Operand.Plain, null)]);
        }
    }

    public static IReadOnlyList<BridgeCase> Cases { get; } = [
        .. OperatorCases(), .. NullableCases(), .. ConditionalCases(), .. ReturnCases(),
        .. UInt64ConstantCases(), .. UInt32ConstantCases(), .. ConstantParameterCases(), .. CoalesceCases()
    ];

    /// <summary>
    /// <c>nint</c> and <c>nuint</c> (closing round, F3): not ledger operands until T-18b, so they are declared here, with the
    /// ledger's kind of values. <c>IsGoverned</c> covers them (<c>Type.IsPrimitive</c>), so the bridge asks the provider.
    /// </summary>
    public static readonly OracleOperand[] NativeOperands = [
        new("NInt", null, typeof(nint), (nint)int.MaxValue, (nint)7, ClrOnly: true),
        new("NUInt", null, typeof(nuint), (nuint)uint.MaxValue, (nuint)7, ClrOnly: true)
    ];

    private static readonly OperatorKind[] NativeKinds = [
        OperatorKind.Add, OperatorKind.Subtract, OperatorKind.Multiply, OperatorKind.Divide, OperatorKind.Modulo,
        OperatorKind.Equal, OperatorKind.LessThan, OperatorKind.BitwiseAnd, OperatorKind.BitwiseOr,
        OperatorKind.ShiftLeft, OperatorKind.ShiftRight
    ];

    /// <summary>
    /// The native-integer grid: unary minus and bitwise not over each native operand, and for every ordered pair of the
    /// 13 operands and the two native ones with a native side, eleven binary kinds, the conditional and the return.
    /// </summary>
    public static IReadOnlyList<BridgeCase> NativeCases { get; } = BuildNativeCases();

    private static BridgeCase[] BuildNativeCases() {
        var cases = new List<BridgeCase>();
        foreach (var native in NativeOperands) {
            foreach (var kind in new[] { OperatorKind.UnaryMinus, OperatorKind.BitwiseNot })
                cases.Add(OperatorCase("native", kind, P(native), null));
        }
        var all = Operands.Concat(NativeOperands).ToArray();
        foreach (var left in all) {
            foreach (var right in all) {
                if (!NativeOperands.Contains(left) && !NativeOperands.Contains(right))
                    continue;
                var (l, r) = (P(left), P(right));
                foreach (var kind in NativeKinds)
                    cases.Add(OperatorCase("native", kind, l, r));
                cases.Add(new("native", $"{l.Name} ? {r.Name}", null, l, r, typeof(object),
                    static (x, y) => new Conditional(new Equal(x, x), x, y!), BinarySets(l, r)));
                cases.Add(new("native", $"{l.Name} -> {r.Name}", null, l, null, r.Clr, static (x, _) => x, UnarySets(l)));
            }
        }
        return [.. cases];
    }

    /// <summary>
    /// The provider's answer for a native cell: the operator's result, the conditional's common type, or the return's target
    /// when the conversion is the identity or implicit; null when it states none. Read from the provider whatever it knows,
    /// so the answer holds before T-18b (no native definitions: none) and after.
    /// </summary>
    public static Type? NativeProviderAnswer(BridgeCase c) {
        var registry = ClrTypeDefinitionRegistry.Shared;
        ITypeDefinition? left = registry.GetTypeDefinition(c.Left.Underlying);
        if (left is null)
            return null;
        if (c.Op is { } kind) {
            var right = c.Right is null ? null : registry.GetTypeDefinition(c.Right.Underlying);
            if (c.Right is not null && right is null)
                return null;
            return left.GetOperator(kind, right, Poly.Extensions.CSharp.CSharpTypeSystem.Shared) is { } resolution && resolution.ResultTypeDefinition.TryGetRuntimeType(out var result) ? result : null;
        }
        if (c.Right is { } armType) {
            if (armType.Clr == c.Left.Clr)
                return c.Left.Clr;
            return registry.GetTypeDefinition(armType.Underlying) is { } arm
                && new[] { left, arm }.GetCommonType(Poly.Extensions.CSharp.CSharpTypeSystem.Shared) is { } common && common.TryGetRuntimeType(out var commonType) ? commonType : null;
        }
        if (c.Return == c.Left.Clr)
            return c.Return;
        ITypeDefinition? target = registry.GetTypeDefinition(c.Return);
        return target is not null
            && Poly.Extensions.CSharp.CSharpTypeSystem.Shared.Conversion(left, target) is { Kind: ConversionOperatorKind.Implicit } ? c.Return : null;
    }

    /// <summary>Every cell's outcome, run once under the invariant culture (values are formatted as the ledger formats them).</summary>
    public static readonly Lazy<IReadOnlyDictionary<BridgeCase, BridgeOutcome>> Outcomes = new(() => {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try {
            var outcomes = new Dictionary<BridgeCase, BridgeOutcome>(System.Collections.Generic.ReferenceEqualityComparer.Instance);
            foreach (var c in Cases)
                outcomes[c] = Evaluate(c);
            return outcomes;
        }
        finally {
            CultureInfo.CurrentCulture = culture;
        }
    });

    public static BridgeOutcome Outcome(BridgeCase c) => Outcomes.Value[c];

    private static bool Contains(Node root, Node target) {
        if (ReferenceEquals(root, target))
            return true;
        foreach (var child in root.Children) {
            if (child is not null && Contains(child, target))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Runs one cell through analysis, the emitter (which quotes the lambda) and the probe, once per value set.
    /// <paramref name="asDelegate"/>: pass the lambda where the parameter is a <c>Func</c> instead (a binary cell), so its
    /// body is a function-table entry the main emitter compiles; the positive control of the stage harness.
    /// </summary>
    public static BridgeOutcome Evaluate(BridgeCase c, bool asDelegate = false) {
        var a = new Parameter("a", TypeReference.To(c.Left.Clr));
        var b = c.Right is null ? null : new Parameter("b", TypeReference.To(c.Right.Clr));
        var x = new Parameter("x", TypeReference.To(c.Left.Clr));
        var y = c.Right is null ? null : new Parameter("y", TypeReference.To(c.Right.Clr));
        var body = c.Body(x, y);
        var lambda = new Lambda(y is null ? [x] : [x, y], body);
        if (asDelegate && y is null)
            throw new ArgumentException("a delegate-position cell needs two operands", nameof(c));
        var probe = asDelegate
            ? typeof(DelegateProbe<,,>).MakeGenericType(c.Left.Clr, c.Right!.Clr, c.Return)
            : y is null
                ? typeof(BridgeProbe<,>).MakeGenericType(c.Left.Clr, c.Return)
                : typeof(BridgeProbe<,,>).MakeGenericType(c.Left.Clr, c.Right!.Clr, c.Return);
        var apply = new Member(TypeReference.To(probe), "Apply");
        Node call = b is null ? new Invoke(apply, lambda, a) : new Invoke(apply, lambda, a, b);

        AnalysisResult analysis;
        try {
            analysis = CSharpInterpreter.Analyze(call, ClrTypeDefinitionRegistry.Shared);
        }
        catch (Exception ex) {
            return new("harness-error", false, null, [], $"analysis throws {ex.GetType().Name}: {ex.Message}");
        }
        var replacement = analysis.GetNodeReplacement(body);
        var replaced = replacement is not null;
        if (analysis.Diagnostics.FirstOrDefault(static d => d.Severity == DiagnosticSeverity.Error) is { } error) {
            return error.Node is { } at && Contains(body, at)
                ? new("analysis-rejected", replaced, null, [], error.Message)
                : new("harness-error", replaced, null, [], $"analysis error outside the body: {error.Message}");
        }

        Poly.Interpretation.Vm.VmProgram program;
        try {
            program = CSharpInterpreter.Compile(call, analysis);
        }
        catch (Poly.Interpretation.Vm.Abi.LambdaBridgeRefusalException ex) {
            return new("bridge-rejected", replaced, null, [], ex.Message, replacement?.GetType().Name, RewrappedRaw: ex.InnerException is not null);
        }
        catch (Exception ex) when (!InTheBridge(ex)) {
            return new("main-rejected", replaced, null, [], $"{ex.GetType().Name}: {ex.Message}");
        }
        catch (Exception ex) {
            return new("emit-throws", replaced, null, [], $"{ex.GetType().Name}: {ex.Message}");
        }

        string? type = null;
        var runs = new List<string>();
        foreach (var set in c.Sets) {
            BridgeProbeLog.Take();
            try {
                var args = b is null ? new[] { set.Left } : [set.Left, set.Right];
                using var exec = CSharpInterpreter.Execute(program, args);
            }
            catch (Exception ex) {
                runs.Add($"{set.Name}=throws {Unwrap(ex).GetType().Name}");
                continue;
            }
            if (BridgeProbeLog.Take() is not { } record)
                return new("harness-error", replaced, null, [], $"{set.Name}: the probe recorded nothing");
            type ??= TypeName(BodyType(record.Tree));
            runs.Add(record.Error is { } runError
                ? $"{set.Name}=throws {Unwrap(runError).GetType().Name}"
                : $"{set.Name}={ConstantFoldGrid.Format(record.Value)}");
        }
        return new("ran", replaced, type, runs, null, replacement?.GetType().Name);
    }

    /// <summary>
    /// Whether an emit exception came from the bridge quoting the body: the bridge marks every exception raised while it
    /// quotes (<see cref="Poly.Interpretation.Vm.Abi.AbiEmitter.LambdaBridgeExceptionKey"/>). A lambda that is only quoted
    /// has no function-table entry (T-19b); an unmarked exception means the main emitter refused the body first.
    /// </summary>
    private static bool InTheBridge(Exception ex) =>
        ex.Data.Contains(Poly.Interpretation.Vm.Abi.AbiEmitter.LambdaBridgeExceptionKey);

    private static Exception Unwrap(Exception ex) => ex is TargetInvocationException { InnerException: { } inner } ? Unwrap(inner) : ex;

    /// <summary>
    /// The bridged body's static type: with an <c>object</c> return the bridge boxes the body, so it is the boxed operand's
    /// type; with a typed return it is the coerced body.
    /// </summary>
    private static Type BodyType(System.Linq.Expressions.LambdaExpression tree) =>
        tree.ReturnType == typeof(object)
            && tree.Body is System.Linq.Expressions.UnaryExpression { NodeType: System.Linq.Expressions.ExpressionType.Convert } box
            ? box.Operand.Type
            : tree.Body.Type;

    // ---- the expectation: C#'s answer ----

    public static readonly Lazy<IReadOnlyDictionary<BridgeCase, BridgeExpectation>> Expectations = new(() => {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try {
            var expectations = new Dictionary<BridgeCase, BridgeExpectation>(System.Collections.Generic.ReferenceEqualityComparer.Instance);
            foreach (var c in Cases)
                expectations[c] = Expect(c);
            return expectations;
        }
        finally {
            CultureInfo.CurrentCulture = culture;
        }
    });

    public static BridgeExpectation Expectation(BridgeCase c) => Expectations.Value[c];

    private static BridgeExpectation Expect(BridgeCase c) => c.Grid switch {
        "operator" or "nullable" => ExpectOperator(c),
        "conditional" => ExpectConditional(c),
        "return" => ExpectReturn(c),
        "uint64-constant" => ExpectUInt64Constant(c),
        "uint32-constant" => ExpectUInt32Constant(c, constantConversion: true),
        "constant-parameter" => ExpectConstantParameter(c, constantConversion: true),
        "coalesce" => ExpectCoalesce(c, constantConversion: true),
        _ => throw new ArgumentOutOfRangeException(nameof(c), c.Grid, "unknown grid")
    };

    /// <summary>C#'s lifted operator when an operand is null: equality compares nullness, ordering is false, Boolean <c>&amp;</c> and <c>|</c> are three-valued, the rest are null.</summary>
    private static object? LiftedNull(OperatorKind kind, object? left, object? right) => kind switch {
        OperatorKind.Equal => left is null && right is null,
        OperatorKind.NotEqual => !(left is null && right is null),
        OperatorKind.LessThan or OperatorKind.LessThanOrEqual or OperatorKind.GreaterThan or OperatorKind.GreaterThanOrEqual => false,
        OperatorKind.BitwiseAnd when left is null or bool && right is null or bool => (bool?)left & (bool?)right,
        OperatorKind.BitwiseOr when left is null or bool && right is null or bool => (bool?)left | (bool?)right,
        _ => null
    };

    private static string Run(string set, Func<object?> value) {
        try {
            return $"{set}={ConstantFoldGrid.Format(value())}";
        }
        catch (Exception ex) when (ex is not RuntimeBinderException) {
            return $"{set}=throws {Unwrap(ex).GetType().Name}";
        }
    }

    /// <summary>
    /// C#'s operator: the binder decides the operator and its type from the operand types (it never sees a constant);
    /// a nullable operand lifts it (C# 12.4.8): comparisons stay <c>bool</c>, the rest become <c>R?</c>. <c>&amp;&amp;</c>
    /// and <c>||</c> have no lifted form.
    /// </summary>
    private static BridgeExpectation ExpectOperator(BridgeCase c) {
        var kind = c.Op!.Value;
        var lifted = c.Left.Nullable || c.Right is { Nullable: true };
        // The binder short-circuits `false && y` without looking at y, so it cannot judge the pair: C#'s && and || take
        // two bool operands (C# 12.14), with no lifted form.
        if (kind is OperatorKind.And or OperatorKind.Or
            && (lifted || c.Left.Underlying != typeof(bool) || c.Right!.Underlying != typeof(bool)))
            return BridgeExpectation.Undefined;
        object? probe;
        try {
            probe = CSharpOperatorBinder.Apply(kind, c.Left.Operand.Plain!, c.Right?.Operand.Plain);
        }
        catch (RuntimeBinderException) {
            return BridgeExpectation.Undefined;
        }
        var result = probe!.GetType();
        var type = lifted && !IsComparison(kind) ? typeof(Nullable<>).MakeGenericType(result) : result;
        var runs = c.Sets.Select(set => set.Left is null || (c.Right is not null && set.Right is null)
            ? Run(set.Name, () => LiftedNull(kind, set.Left, set.Right))
            : Run(set.Name, () => CSharpOperatorBinder.Apply(kind, set.Left!, set.Right))).ToArray();
        return new(true, TypeName(type), runs);
    }

    private static T ImplicitTo<T>(dynamic value) => value;

    private static readonly MethodInfo ImplicitToInfo =
        typeof(BridgeGrid).GetMethod(nameof(ImplicitTo), BindingFlags.Static | BindingFlags.NonPublic)!;

    /// <summary>The binder's implicit conversion of a value to <paramref name="target"/>; throws when C# has none for the value's type.</summary>
    private static object? Implicit(object? value, Type target) {
        try {
            return ImplicitToInfo.MakeGenericMethod(target).Invoke(null, [value]);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null) {
            throw ex.InnerException;
        }
    }

    /// <summary>
    /// C#'s implicit conversion between two grid types (C# 10.2): identity; between the underlying types as the binder
    /// converts a value (it never sees a constant); lifted to <c>T?</c> from <c>S</c> or <c>S?</c> (C# 10.6.1); never
    /// from <c>S?</c> to a non-nullable type.
    /// </summary>
    public static bool ImplicitlyConverts(BridgeOperand from, BridgeOperand to) {
        if (from.Clr == to.Clr)
            return true;
        if (from.Nullable && !to.Nullable)
            return false;
        if (from.Underlying == to.Underlying)
            return true;
        try {
            Implicit(from.Operand.Plain, to.Underlying);
            return true;
        }
        catch (RuntimeBinderException) {
            return false;
        }
    }

    /// <summary>C#'s conditional typing (C# 12.18): the arm type the other arm implicitly converts to, when exactly one does.</summary>
    private static BridgeExpectation ExpectConditional(BridgeCase c) {
        var (x, y) = (c.Left, c.Right!);
        Type natural;
        if (x.Clr == y.Clr)
            natural = x.Clr;
        else if (ImplicitlyConverts(y, x) && !ImplicitlyConverts(x, y))
            natural = x.Clr;
        else if (ImplicitlyConverts(x, y) && !ImplicitlyConverts(y, x))
            natural = y.Clr;
        else
            return BridgeExpectation.Undefined;
        var runs = c.Sets.Select(set => Run(set.Name, () => set.Left is null ? null : Implicit(set.Left, natural))).ToArray();
        return new(true, TypeName(natural), runs);
    }

    private static BridgeExpectation ExpectReturn(BridgeCase c) {
        var target = new BridgeOperand(OperandOf(Nullable.GetUnderlyingType(c.Return) ?? c.Return), Nullable.GetUnderlyingType(c.Return) is not null);
        if (!ImplicitlyConverts(c.Left, target))
            return BridgeExpectation.Undefined;
        var runs = c.Sets.Select(set => Run(set.Name, () => set.Left is null ? null : Implicit(set.Left, c.Return))).ToArray();
        return new(true, TypeName(c.Return), runs);
    }

    /// <summary>The constant the cell's body states, read back from the body (left or right of the operator).</summary>
    private static object SignedConstantOf(BridgeCase c) {
        var body = c.Body(new Parameter("x"), null);
        return body.Children.OfType<Constant>().Select(static k => k.Value!).First(static v => v is not ulong);
    }

    private static object? Operand(BridgeCase c, BridgeSet set) => c.Key.Contains("5UL", StringComparison.Ordinal) ? 5UL : set.Left;

    /// <summary>
    /// C# 10.2.11: a non-negative signed constant converts to <c>ulong</c>, so the operator is <c>ulong</c>'s (lifted beside
    /// <c>ulong?</c>); a negative constant converts to nothing and C# has no operator for the pair.
    /// </summary>
    private static BridgeExpectation ExpectUInt64Constant(BridgeCase c) {
        var kind = c.Op!.Value;
        var constant = SignedConstantOf(c);
        if (Convert.ToInt64(constant, CultureInfo.InvariantCulture) < 0)
            return BridgeExpectation.Undefined;
        var asUInt64 = Convert.ToUInt64(constant, CultureInfo.InvariantCulture);
        var constantOnLeft = !c.Key.StartsWith("x", StringComparison.Ordinal) && !c.Key.StartsWith("5UL", StringComparison.Ordinal);
        var result = IsComparison(kind) ? typeof(bool) : typeof(ulong);
        var type = c.Left.Nullable && !c.Key.Contains("5UL", StringComparison.Ordinal) && !IsComparison(kind) ? typeof(ulong?) : result;
        var runs = c.Sets.Select(set => {
            var other = Operand(c, set);
            var (l, r) = constantOnLeft ? ((object?)asUInt64, other) : (other, asUInt64);
            return other is null ? Run(set.Name, () => LiftedNull(kind, l, r)) : Run(set.Name, () => CSharpOperatorBinder.Apply(kind, l!, r));
        }).ToArray();
        return new(true, TypeName(type), runs);
    }

    /// <summary>
    /// C# 10.2.11 beside <c>uint</c>: a non-negative <c>int</c> constant converts to <c>uint</c>, so the operator is
    /// <c>uint</c>'s; a negative one does not, and binary promotion applies. A shift count is an <c>int</c> anyway.
    /// <paramref name="constantConversion"/> false is the provider's answer, which models no constant (T-26).
    /// </summary>
    private static BridgeExpectation ExpectUInt32Constant(BridgeCase c, bool constantConversion) {
        var kind = c.Op!.Value;
        var constant = (int)SignedConstantOf(c);
        var constantOnLeft = !c.Key.StartsWith("x", StringComparison.Ordinal);
        object operand = constantConversion && constant >= 0 && kind is not (OperatorKind.ShiftLeft or OperatorKind.ShiftRight)
            ? (uint)constant
            : constant;
        // The provider's answer for `k << x` with x a uint is Poly's shift-count policy: the count converted to int unchecked.
        var policyCount = !constantConversion && constantOnLeft && kind is OperatorKind.ShiftLeft or OperatorKind.ShiftRight;
        object? Count(object? x) => policyCount ? unchecked((int)(uint)x!) : x;
        object? probe;
        try {
            probe = constantOnLeft ? CSharpOperatorBinder.Apply(kind, operand!, Count(7u)) : CSharpOperatorBinder.Apply(kind, 7u!, operand);
        }
        catch (RuntimeBinderException) {
            return BridgeExpectation.Undefined;
        }
        var runs = c.Sets.Select(set => Run(set.Name, () => constantOnLeft ? CSharpOperatorBinder.Apply(kind, operand!, Count(set.Left)) : CSharpOperatorBinder.Apply(kind, set.Left!, operand))).ToArray();
        return new(true, TypeName(probe!.GetType()), runs);
    }

    private static readonly Type[] IntConstantTargets = [typeof(sbyte), typeof(byte), typeof(short), typeof(ushort), typeof(uint), typeof(ulong)];

    /// <summary>
    /// Whether C# converts the constant 1 of the constant's type to <paramref name="target"/>: an implicit numeric conversion
    /// (as the binder converts a value), or, with <paramref name="constantConversion"/>, C# 10.2.11: an <c>int</c> constant
    /// in range to <c>sbyte</c>, <c>byte</c>, <c>short</c>, <c>ushort</c>, <c>uint</c> or <c>ulong</c>, a non-negative
    /// <c>long</c> constant to <c>ulong</c>.
    /// </summary>
    private static bool ConvertsConstant(object constant, Type target, bool constantConversion) {
        if (constantConversion && ((constant is int && IntConstantTargets.Contains(target)) || (constant is long && target == typeof(ulong))))
            return true;
        try {
            Implicit(constant, target);
            return true;
        }
        catch (RuntimeBinderException) {
            return false;
        }
    }

    private static BridgeExpectation ExpectConstantParameter(BridgeCase c, bool constantConversion) {
        var constant = ((Constant)(c.Body(new Parameter("x"), null) switch {
            Constant k => k,
            Invoke invoke => invoke.Arguments[0],
            var other => throw new InvalidOperationException($"unexpected body {other}")
        })).Value!;
        if (c.Key.StartsWith("return", StringComparison.Ordinal)) {
            return ConvertsConstant(constant, c.Return, constantConversion)
                ? new(true, TypeName(c.Return), [$"S1={ConstantFoldGrid.Format(Convert.ChangeType(1, c.Return, CultureInfo.InvariantCulture))}"])
                : BridgeExpectation.Undefined;
        }
        var parameter = c.Key.StartsWith(nameof(BridgeProbeTargets.TakeUInt32), StringComparison.Ordinal) ? typeof(uint) : typeof(ulong);
        return ConvertsConstant(constant, parameter, constantConversion) ? new(true, parameter.Name, ["S1=1"]) : BridgeExpectation.Undefined;
    }

    /// <summary>
    /// C# 12.15 for <c>a ?? b</c> with <c>a</c> of the nullable type A over A0 and <c>b</c> of type B (or the <c>int</c>
    /// constant 0): A0 when b converts implicitly to A0, else A when b converts to A, else B when A0 converts to B; no
    /// type otherwise. The value is a's when it has one, converted to the result, else b's. With
    /// <paramref name="constantConversion"/> false the constant 0 converts as an <c>int</c> does (the provider's answer, T-26).
    /// </summary>
    private static BridgeExpectation ExpectCoalesce(BridgeCase c, bool constantConversion) {
        var a = c.Left;
        var a0 = new BridgeOperand(a.Operand, false);
        var int32 = P(OperandOf(typeof(int)));
        var b = c.Right ?? int32;
        bool BConverts(BridgeOperand to) =>
            ImplicitlyConverts(b, to) || (c.Right is null && constantConversion && IntConstantTargets.Contains(to.Underlying));
        Type result;
        if (BConverts(a0))
            result = a0.Clr;
        else if (BConverts(a))
            result = a.Clr;
        else if (ImplicitlyConverts(a0, b))
            result = b.Clr;
        else
            return BridgeExpectation.Undefined;
        object? Converted(object? value, bool isConstant) =>
            value is null ? null
            : isConstant ? Convert.ChangeType(value, Nullable.GetUnderlyingType(result) ?? result, CultureInfo.InvariantCulture)
            : Implicit(value, result);
        var runs = c.Sets.Select(set => Run(set.Name, () => set.Left is not null
            ? Converted(set.Left, false)
            : Converted(c.Right is null ? 0 : set.Right, c.Right is null))).ToArray();
        return new(true, TypeName(result), runs);
    }

    /// <summary>
    /// The provider's answer, which T-19's bridge gives: C#'s, except where only C#'s constant-expression conversion
    /// (spec 10.2.11) makes the answer, which the provider does not model (beside <c>uint</c>, into an unsigned or narrower
    /// parameter). Those cells are T-26's (lock amendment 4). The owner's <c>ulong</c> exception is modeled (T-18's helper).
    /// </summary>
    public static readonly Lazy<IReadOnlyDictionary<BridgeCase, BridgeExpectation>> ProviderExpectations = new(() => {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try {
            var expectations = new Dictionary<BridgeCase, BridgeExpectation>(System.Collections.Generic.ReferenceEqualityComparer.Instance);
            foreach (var c in Cases) {
                expectations[c] = c.Grid switch {
                    "operator" or "nullable" when IsPolicyShift(c) => ExpectPolicyShift(c),
                    "uint32-constant" => ExpectUInt32Constant(c, constantConversion: false),
                    "constant-parameter" => ExpectConstantParameter(c, constantConversion: false),
                    "coalesce" => ExpectCoalesce(c, constantConversion: false),
                    _ => Expectation(c)
                };
            }
            return expectations;
        }
        finally {
            CultureInfo.CurrentCulture = culture;
        }
    });

    public static BridgeExpectation ProviderExpectation(BridgeCase c) => ProviderExpectations.Value[c];

    /// <summary>A shift whose count is a wider integer type: Poly's shift-count policy (C# rejects it, Poly defines it).</summary>
    public static bool IsPolicyShift(BridgeCase c) =>
        c.Op is OperatorKind.ShiftLeft or OperatorKind.ShiftRight
        && Poly.Extensions.CSharp.CSharpBuiltIns.IsPolicyShiftCount(
            Poly.Extensions.CSharp.CSharpTypeSystem.SimpleTypeOf(c.Right?.Underlying));

    /// <summary>Every cell of the shift-count policy: a policy shift, or an int constant shifted by a uint <c>x</c>.</summary>
    public static bool IsPolicyCell(BridgeCase c) =>
        IsPolicyShift(c) || (c.Grid == "uint32-constant" && c.Op is OperatorKind.ShiftLeft or OperatorKind.ShiftRight
            && !c.Key.StartsWith("x", StringComparison.Ordinal));

    /// <summary>
    /// The policy's answer: C#'s shift by the count converted to <c>int</c> unchecked (the binder over an <c>int</c> count),
    /// lifted as C# lifts the shift when an operand is nullable.
    /// </summary>
    private static BridgeExpectation ExpectPolicyShift(BridgeCase c) {
        var kind = c.Op!.Value;
        object? probe;
        try {
            probe = CSharpOperatorBinder.Apply(kind, c.Left.Operand.Plain!, 1);
        }
        catch (RuntimeBinderException) {
            return BridgeExpectation.Undefined;
        }
        var result = probe!.GetType();
        var type = c.Left.Nullable || c.Right!.Nullable ? typeof(Nullable<>).MakeGenericType(result) : result;
        static int Count(object value) => value switch {
            long v => unchecked((int)v),
            uint v => unchecked((int)v),
            ulong v => unchecked((int)v),
            _ => throw new ArgumentOutOfRangeException(nameof(value), value, "not a policy shift count")
        };
        var runs = c.Sets.Select(set => set.Left is null || set.Right is null
            ? Run(set.Name, () => null)
            : Run(set.Name, () => CSharpOperatorBinder.Apply(kind, set.Left!, Count(set.Right)))).ToArray();
        return new(true, TypeName(type), runs);
    }

    /// <summary>The provider's operator for a plain operator cell: its result type, or null when it states none.</summary>
    public static Type? ProviderResult(BridgeCase c) {
        var registry = ClrTypeDefinitionRegistry.Shared;
        var left = registry.GetTypeDefinition(c.Left.Underlying)!;
        var right = c.Right is null ? null : registry.GetTypeDefinition(c.Right.Underlying)!;
        return left.GetOperator(c.Op!.Value, right, Poly.Extensions.CSharp.CSharpTypeSystem.Shared) is { } resolution && resolution.ResultTypeDefinition.TryGetRuntimeType(out var type) ? type : null;
    }

    /// <summary>
    /// Whether an answer is the expectation: the same type and values, or a positioned refusal (an analysis error or the
    /// bridge's own message, or the main emitter's, which refuses the body before the bridge sees it) where the expectation has no operator.
    /// </summary>
    public static bool Matches(string observed, BridgeExpectation expected) =>
        expected.Defined
            ? observed == expected.Render
            : observed.StartsWith("analysis-rejected", StringComparison.Ordinal) || observed.StartsWith("main-rejected", StringComparison.Ordinal)
                || observed.StartsWith("bridge-rejected", StringComparison.Ordinal);

    /// <summary>Whether the cell's answer is the provider's (<see cref="ProviderExpectation"/>).</summary>
    public static bool Agrees(BridgeCase c) => Matches(Outcome(c).Observed, ProviderExpectation(c));

    /// <summary>A rendered run's values, without its stage and type: <c>S1=…; S2=…</c>.</summary>
    public static string ValuesOf(string render) => string.Join("; ", render.Split("; ").Skip(2));

    // ---- the main emitter: the operator ledger's ABI column ----

    private static readonly Lazy<IReadOnlyDictionary<string, OracleCell>> LedgerCells = new(static () =>
        OperatorOracle.Run.Value.Cells.ToDictionary(static cell => $"{cell.Left} {cell.Op} {cell.Right ?? "-"}", StringComparer.Ordinal));

    public static OracleCell LedgerCell(BridgeCase c) => LedgerCells.Value[c.Key];

    /// <summary>What the main emitter answers for the same operator over two typed parameters: its type and values, or refused.</summary>
    public static string MainAnswer(BridgeCase c) {
        var abi = LedgerCell(c).Abi;
        return abi.StartsWith("not run", StringComparison.Ordinal) || abi.StartsWith("emit throws", StringComparison.Ordinal) ? "refused" : abi;
    }

    /// <summary>A bridge answer in the ledger's form: <c>Type; S1=…; S2=…</c>, or refused.</summary>
    public static string BridgeAnswer(string observed) => observed.StartsWith("ran; ", StringComparison.Ordinal) ? observed["ran; ".Length..] : "refused";

    /// <summary>Whether the ledger records a VM divergence from the tree for the cell (any <c>AbiDivergesFromTree</c> reason).</summary>
    public static bool LedgerDiverges(BridgeCase c) => LedgerCell(c).Divergences.Any(static d => d.Kind == OracleKind.AbiDivergesFromTree);

    /// <summary>Set 1 (lock amendment 2): the plain operator cells where the bridge's answer is not the main emitter's.</summary>
    public static IReadOnlyList<BridgeCase> Set1() =>
        [.. Cases.Where(static c => c.Grid == "operator" && BridgeAnswer(Outcome(c).Observed) != MainAnswer(c))];

    /// <summary>
    /// Whether the bridge decides the cell's operator now: the analysis did not refuse it first, and did not replace the
    /// operator with a fold or a simplification (constant folding's <c>x * 1</c> to <c>x</c>); its Decimal rewrite to
    /// <c>Decimal.Add</c> is an invoke whose conversions the bridge still decides, and so is a shift whose count the
    /// shift-count policy states as a cast to <c>int</c> (T-22a). A quoted lambda has no function-table
    /// entry (T-19b), so a <c>main-rejected</c> cell is not excused here: it is a cell the bridge failed to decide.
    /// </summary>
    public static bool BridgeDecides(BridgeCase c) =>
        Outcome(c) is { Stage: not "analysis-rejected" } outcome
        && (!outcome.Replaced || outcome.ReplacedBy is nameof(Invoke) or nameof(ShiftLeft) or nameof(ShiftRight));

    /// <summary>
    /// The row that owns a cell the provider defines but the bridge never decides: the lowered analysis rejects the lifted
    /// <c>!</c> on <c>bool?</c> (T-28); constant folding replaces the operator with its operand, typed as the operand where
    /// the provider says Int64: the identity folds (T-26). Null: no owner.
    /// </summary>
    public static string? OwnerOfUndecided(BridgeCase c) => Outcome(c) switch {
        { Stage: "analysis-rejected" } when c.Op is OperatorKind.Not && c.Left.Nullable => "T-28 (the lowered analysis rejects the lifted ! on bool?)",
        { Replaced: true } outcome when outcome.ReplacedBy != nameof(Invoke) && Matches(outcome.Observed, Expectation(c)) =>
            "T-26 (constant folding simplifies uint x * 1, 1 * x, x / 1 and x % 1 to UInt32 (x for * and /, a zero mask for %), as C#'s constant conversion types them; the provider and, since T-17, the lowered analysis say Int64)",
        { Replaced: true } outcome when outcome.ReplacedBy != nameof(Invoke) =>
            "T-26 (constant folding's identity fold simplifies uint x & -1 to x, typed uint; the provider, C# and since T-22a the lowered analysis say Int64, and the value is equal)",
        _ => null
    };

    private static string ObservedOf(string render) => render.StartsWith("ran replaced; ", StringComparison.Ordinal) ? "ran; " + render["ran replaced; ".Length..] : render;

    /// <summary>
    /// The family of a change between two answers, keyed by kind group and how it changes, for the delta table:
    /// <c>refused becomes works</c>, <c>runs becomes refused</c>, <c>message only</c> (a raw exception becomes the
    /// bridge's positioned refusal), <c>type</c>, <c>type and value</c>, <c>value</c>.
    /// </summary>
    public static string Family(BridgeCase c, string before, string after) {
        string change;
        var (ranBefore, ranAfter) = (before.StartsWith("ran", StringComparison.Ordinal), after.StartsWith("ran", StringComparison.Ordinal));
        if (!ranBefore && ranAfter)
            change = "refused becomes works";
        else if (ranBefore && !ranAfter)
            change = "runs becomes refused";
        else if (!ranBefore && !ranAfter)
            change = "message only";
        else {
            var (b, a) = (ObservedOf(before).Split("; "), ObservedOf(after).Split("; "));
            var typeChanges = b[1] != a[1];
            var valueChanges = !b.Skip(2).SequenceEqual(a.Skip(2));
            change = typeChanges ? valueChanges ? "type and value" : "type" : "value";
        }
        return $"{Group(c)}: {change}";
    }

    public static string Group(BridgeCase c) => c.Grid switch {
        "operator" or "nullable" => $"{c.Grid} {KindGroup(c.Op!.Value)}",
        _ => c.Grid
    };

    private static string KindGroup(OperatorKind kind) => kind switch {
        _ when IsArithmetic(kind) => "arithmetic",
        _ when IsComparison(kind) => "comparison",
        OperatorKind.BitwiseAnd or OperatorKind.BitwiseOr or OperatorKind.BitwiseXor => "bitwise",
        OperatorKind.ShiftLeft or OperatorKind.ShiftRight => "shift",
        OperatorKind.UnaryMinus => "unary minus",
        OperatorKind.BitwiseNot => "bitwise not",
        _ => "logical"
    };
}

/// <summary>
/// T-19: the lambda bridge's numeric promotion reads the type provider. The bridge is reached only for a module lambda
/// passed where a CLR parameter is <c>Expression&lt;D&gt;</c>; the DSL builds no lambda, so no shipped document reaches it.
/// The grid is evaluated once (<see cref="BridgeGrid.Outcomes"/>) and its readers share one key, so they wait for it in
/// turn instead of each holding a parallel slot while it is built.
/// </summary>
[NotInParallel(nameof(BridgeGrid))]
public class LambdaBridgeProviderTests {
    private static IEnumerable<BridgeCase> InGrid(string grid) => BridgeGrid.Cases.Where(c => c.Grid == grid);

    [Test]
    public async Task Grid_CellCountsPerGrid_ArePinned() {
        var counts = BridgeGrid.Cases.GroupBy(static c => c.Grid).ToDictionary(static g => g.Key, static g => g.Count());
        await Assert.That(BridgeGrid.Operands.Count).IsEqualTo(13);
        await Assert.That(counts["operator"]).IsEqualTo(3081);
        // Amendment 7: the nullable shapes, one by one: 18 binary kinds × 13 × (3 same-underlying + 12 others), plus 3 unary kinds × 13.
        await Assert.That(counts["nullable"]).IsEqualTo(3549);
        await Assert.That(counts["conditional"]).IsEqualTo(676);
        await Assert.That(counts["return"]).IsEqualTo(676);
        await Assert.That(counts["uint64-constant"]).IsEqualTo(528);
        await Assert.That(counts["uint32-constant"]).IsEqualTo(64);
        await Assert.That(counts["constant-parameter"]).IsEqualTo(36);
        // Closing round, F1: 13 nullable lefts × (13 rights + the constant 0).
        await Assert.That(counts["coalesce"]).IsEqualTo(182);
        await Assert.That(BridgeGrid.Cases.Select(static c => c.Line).Distinct().Count()).IsEqualTo(BridgeGrid.Cases.Count);
    }

    [Test]
    public async Task Grid_NoCellIsAHarnessError() {
        var errors = BridgeGrid.Cases.Where(static c => BridgeGrid.Outcome(c).Stage == "harness-error")
            .Select(static c => $"{c.Line}: {BridgeGrid.Outcome(c).Message}").ToArray();
        await Assert.That(errors).IsEmpty();
    }

    /// <summary>
    /// The cells the provider defines but the bridge never decides, because the analysis or the main emitter refuses them
    /// first, or the analysis replaces the operator with a fold or a simplification, and whose answer is not the
    /// provider's; each has its owning row. T-19 does not change them.
    /// </summary>
    [DependsOn(nameof(Grid_NoCellIsAHarnessError), ProceedOnFailure = true)]
    [Test]
    public async Task CellsTheBridgeDoesNotDecide_WhereTheProviderDefinesThem_AreOwned() {
        var cells = BridgeGrid.Cases.Where(static c => !BridgeGrid.BridgeDecides(c) && BridgeGrid.ProviderExpectation(c).Defined && !BridgeGrid.Agrees(c)).ToArray();
        var unowned = cells.Where(static c => BridgeGrid.OwnerOfUndecided(c) is null)
            .Select(static c => $"{c.Line}: {BridgeGrid.Outcome(c).Render}").ToArray();
        await Assert.That(unowned).IsEmpty();
        var owners = cells.GroupBy(static c => BridgeGrid.OwnerOfUndecided(c)!)
            .OrderBy(static g => g.Key, StringComparer.Ordinal)
            .Select(static g => $"{g.Key} = {ConstantFoldGrid.Pin([.. g.Select(static c => c.Line)])}")
            .ToArray();
        await Assert.That(string.Join("\n", owners)).IsEqualTo(string.Join("\n", UndecidedOwners));
    }

    private static readonly string[] UndecidedOwners = [
        "T-26 (constant folding simplifies uint x * 1, 1 * x, x / 1 and x % 1 to UInt32 (x for * and /, a zero mask for %), as C#'s constant conversion types them; the provider and, since T-17, the lowered analysis say Int64) = 4 1d2a3808d3eec1bf",
        // T-22a states uint & int and uint | int as Int64: x | -1 is no longer folded to a cast the bridge cannot resolve
        // (it runs, -1 as C# says, lock amendment 12); x & -1 keeps its operator too rather than dropping the result type.
        "T-28 (the lowered analysis rejects the lifted ! on bool?) = 1 add0d5c7271ecdf8"
    ];

    /// <summary>
    /// A null literal beside a governed operand is not the provider's question (it has no null type): the Expression API
    /// types it. <c>int? x == null</c> is lifted equality; <c>int x == null</c> compares the boxed value with null, false as
    /// in C#. Master promoted the null literal to <c>int</c> and unboxed it.
    /// </summary>
    [Test]
    public async Task Bridge_NullLiteralBesideAGovernedOperand_IsNotPromoted() {
        var int32 = OperatorOracle.Operands.Single(static o => o.Name == "Int32");
        foreach (var (operand, expected) in new[] {
            (new BridgeOperand(int32, false), "ran; Boolean; S1=False"),
            (new BridgeOperand(int32, true), "ran; Boolean; S1=False; N1=True")
        }) {
            BridgeSet[] sets = operand.Nullable ? [new("S1", 7, null), new("N1", null, null)] : [new("S1", 7, null)];
            var cell = new BridgeCase("named", $"{operand.Name} Equal null", OperatorKind.Equal, operand, null, typeof(object),
                static (x, _) => new Equal(x, new Constant(null)), sets);
            await Assert.That(BridgeGrid.Evaluate(cell).Observed).IsEqualTo(expected);
        }
    }

    private static BridgeOperand Operand(string name, bool nullable) =>
        new(OperatorOracle.Operands.Single(o => o.Name == name), nullable);

    /// <summary>
    /// N1 (#1431): a mixed-type identity expression keeps the provider's operator result type in
    /// the bridge too: "1.0 * int x" stays Double, "0L + int x" stays Int64.
    /// </summary>
    [Test]
    public async Task Bridge_IdentityConstantFolds_KeepTheOperatorsResultType() {
        BridgeCase Cell(string name, Func<Parameter, Node> body) => new(
            "named", name, null, Operand("Int32", false), null, typeof(object),
            (x, _) => body(x), [new("S1", 42, null)]);

        foreach (var (name, body, expected) in new (string, Func<Parameter, Node>, string)[] {
            ("1.0 * x", x => new Multiply(new Constant(1.0), x), "ran; Double; S1=42"),
            ("x * 1.0", x => new Multiply(x, new Constant(1.0)), "ran; Double; S1=42"),
            ("x - 0.0", x => new Subtract(x, new Constant(0.0)), "ran; Double; S1=42"),
            ("0L + x", x => new Add(new Constant(0L), x), "ran; Int64; S1=42"),
        }) {
            var cell = Cell(name, body);
            await Assert.That(BridgeGrid.Evaluate(cell).Observed).IsEqualTo(expected);
        }
    }

    /// <summary>N2 (#1431): the bridge evaluates a side-effecting operand of a zero/-1 absorbing expression.</summary>
    [Test]
    [NotInParallel]
    public async Task Bridge_AbsorbingFolds_DoNotDeleteSideEffectingOperands() {
        BridgeCase Cell(string name, Node body) => new(
            "named", name, null, Operand("Int32", false), null, typeof(object),
            (_, _) => body, [new("S1", 42, null)]);
        Node Call() => new Invoke(new Member(TypeReference.To(typeof(BridgeProbeTargets)), nameof(BridgeProbeTargets.Bump)));

        foreach (var (name, body, expected) in new (string, Node, string)[] {
            ("f() * 0", new Multiply(Call(), new Constant(0)), "ran; Int32; S1=0"),
            ("0 * f()", new Multiply(new Constant(0), Call()), "ran; Int32; S1=0"),
            ("f() & 0", new BitwiseAnd(Call(), new Constant(0)), "ran; Int32; S1=0"),
            ("f() | -1", new BitwiseOr(Call(), new Constant(-1)), "ran; Int32; S1=-1"),
        }) {
            BridgeProbeTargets.SideEffectCalls = 0;
            await Assert.That(BridgeGrid.Evaluate(Cell(name, body)).Observed).IsEqualTo(expected);
            await Assert.That(BridgeProbeTargets.SideEffectCalls).IsEqualTo(1).Because(name);
        }
    }

    /// <summary>
    /// F1 (closing round): <c>x ?? 0</c> with <c>x: int?</c> is <c>int</c> (C# 12.15: the right converts to the left's
    /// underlying type), so it returns from <c>Func&lt;int?, int&gt;</c>; <c>int? ?? long</c> is <c>long</c>. The bridge
    /// converted the right operand to the left's type: the first was <c>int?</c> and refused there, the second refused.
    /// </summary>
    [Test]
    public async Task Bridge_Coalesce_IsTypedAsCSharpTypesIt() {
        var intToInt = new BridgeCase("named", "Int32? ?? 0 -> Int32", null, Operand("Int32", true), null, typeof(int),
            static (x, _) => new Coalesce(x, new Constant(0)), [new("N1", null, null), new("S1", 5, null)]);
        await Assert.That(BridgeGrid.Evaluate(intToInt).Observed).IsEqualTo("ran; Int32; N1=0; S1=5");
        var widening = new BridgeCase("named", "Int32? ?? Number", null, Operand("Int32", true), Operand("Number", false), typeof(object),
            static (x, y) => new Coalesce(x, y!), [new("N1", null, 7L), new("S1", 5, 7L)]);
        await Assert.That(BridgeGrid.Evaluate(widening).Observed).IsEqualTo("ran; Int64; N1=7; S1=5");
    }

    /// <summary>
    /// F2 (closing round): a null literal converts to a nullable value type (C# 10.2.7), as a return from
    /// <c>Func&lt;int, int?&gt;</c>, a CLR argument of type <c>int?</c> and the right of <c>int? ?? null</c>; and a null arm
    /// beside an <c>int?</c> arm makes the conditional <c>int?</c>, not <c>object</c>.
    /// </summary>
    [Test]
    public async Task Bridge_NullLiteralIntoANullableValueType_IsTheTypedNull() {
        var int32 = Operand("Int32", false);
        var nullable = Operand("Int32", true);
        var ret = new BridgeCase("named", "return null -> Int32?", null, int32, null, typeof(int?),
            static (_, _) => new Constant(null), [new("S1", 5, null)]);
        await Assert.That(BridgeGrid.Evaluate(ret).Observed).IsEqualTo("ran; Int32?; S1=null");
        var argument = new BridgeCase("named", "Echo(null)", null, int32, null, typeof(object),
            static (_, _) => new Invoke(new Member(TypeReference.To(typeof(BridgeProbeTargets)), nameof(BridgeProbeTargets.Echo)), new Constant(null)),
            [new("S1", 5, null)]);
        await Assert.That(BridgeGrid.Evaluate(argument).Observed).IsEqualTo("ran; Int32?; S1=null");
        var coalesce = new BridgeCase("named", "Int32? ?? null", null, nullable, null, typeof(object),
            static (x, _) => new Coalesce(x, new Constant(null)), [new("N1", null, null), new("S1", 5, null)]);
        await Assert.That(BridgeGrid.Evaluate(coalesce).Observed).IsEqualTo("ran; Int32?; N1=null; S1=5");
        var conditional = new BridgeCase("named", "x == x ? x : null", null, nullable, null, typeof(object),
            static (x, _) => new Conditional(new Equal(x, x), x, new Constant(null)), [new("N1", null, null), new("S1", 5, null)]);
        await Assert.That(BridgeGrid.Evaluate(conditional).Observed).IsEqualTo("ran; Int32?; N1=null; S1=5");
    }

    /// <summary>
    /// F3 (closing round): over <c>nint</c> and <c>nuint</c> the bridge runs a cell as the provider states it (its type) or
    /// refuses it with a position; it never throws a raw exception, never runs a cell the provider leaves undefined, and
    /// never runs one with another type. The expected outcome is keyed on what the provider defines, so the test holds
    /// before T-18b (the provider defines no native operator: positioned refusals) and after (defined cells run or refuse).
    /// A quoted lambda has no function-table entry (T-19b), so no cell is refused by the main emitter.
    /// </summary>
    [Test]
    public async Task Bridge_NativeIntegers_RunAsTheProviderStatesOrRefuseWithAPosition() {
        var cells = BridgeGrid.NativeCases;
        await Assert.That(cells.Count).IsEqualTo(732);
        var outcomes = cells.Select(static c => (Cell: c, Outcome: BridgeGrid.Evaluate(c), Answer: BridgeGrid.NativeProviderAnswer(c))).ToArray();
        var violations = outcomes.Where(static o =>
                o.Outcome.Stage is "emit-throws" or "harness-error" or "main-rejected"
                || (o.Outcome.Stage == "ran" && (o.Answer is null || o.Outcome.Type != BridgeGrid.TypeName(o.Answer))))
            .Select(static o => $"{o.Cell.Key}: {o.Outcome.Render}; provider {(o.Answer is null ? "none" : BridgeGrid.TypeName(o.Answer))}")
            .ToArray();
        await Assert.That(violations).IsEmpty();
        // The identity cells run whatever the provider knows: nint -> nint, nuint -> nuint, and the same-type conditionals.
        await Assert.That(outcomes.Count(static o => o.Outcome.Stage == "ran")).IsGreaterThanOrEqualTo(4);
        await Assert.That(outcomes.Count(static o => o.Outcome.Stage == "main-rejected")).IsEqualTo(0);
        await Assert.That(outcomes.Where(static o => o.Outcome.RewrappedRaw).Select(static o => o.Cell.Key).ToArray()).IsEmpty();
        // T-18b defines the native operators: each (stage, provider answer) bucket is pinned by count. A positioned bridge
        // refusal of a provider-defined cell is T-21's (the ABI executes what the provider states or refuses it).
        var buckets = outcomes.GroupBy(static o => $"{o.Outcome.Stage}|{(o.Answer is null ? "undefined" : "defined")}")
            .OrderBy(static g => g.Key, StringComparer.Ordinal).Select(static g => $"{g.Key}={g.Count()}");
        await Assert.That(string.Join(", ", buckets)).IsEqualTo(NativeBuckets);
    }

    /// <summary>
    /// T-18b's provider over the 732 native cells: 76 run with the provider's type; 345 provider-defined cells are a
    /// positioned bridge refusal (owner T-21: the bridge cannot state IntPtr/UIntPtr arithmetic, comparison, shift and
    /// the conversion to Decimal in an expression tree; 4 of them, the conditionals beside Decimal, were refused by the
    /// function-table compile before T-19b); 112 and 199 undefined cells are refused by the analysis and by the bridge
    /// (36 of the 199 were refused by the function-table compile before T-19b). T-22a: the lowered analysis refuses the
    /// undefined bitwise, shift and unary-minus cells first (112 to 201 analysis refusals, 199 to 54 bridge refusals), and the
    /// shift-count policy defines the native shifts by a wider count: 18 more run, 38 more are the bridge's refusal (T-21).
    /// </summary>
    private const string NativeBuckets =
        "analysis-rejected|undefined=201, bridge-rejected|defined=383, bridge-rejected|undefined=54, ran|defined=94";

    private static BridgeCase Cell(string grid, string key) => BridgeGrid.Cases.Single(c => c.Grid == grid && c.Key == key);

    /// <summary>
    /// Issue 832's wrong VM value, fixed: the main emitter used to read the UInt64 word of <c>UInt8 | UInt64</c> as a
    /// signed one, while the same expression inside a bridged lambda was already right. Both columns now answer C#'s
    /// UInt64, and the ledger's pin for the main emitter is inverted with them.
    /// </summary>
    [DependsOn(nameof(Grid_NoCellIsAHarnessError), ProceedOnFailure = true)]
    [Test]
    public async Task Bridge_AndMain_AgreeThatUInt8BitwiseOrUInt64_IsTheUInt64MaxValue() {
        var or = Cell("operator", "UInt8 BitwiseOr UInt64");
        await Assert.That(BridgeGrid.Outcome(or).Observed).IsEqualTo("ran; UInt64; S1=255; S2=18446744073709551615");
        await Assert.That(BridgeGrid.LedgerCell(or).Abi).IsEqualTo("UInt64; S1=255; S2=18446744073709551615");
    }

    private static string FamiliesOf(IEnumerable<BridgeCase> cells, Func<BridgeCase, string> family) =>
        string.Join("\n", cells.GroupBy(family)
            .OrderBy(static g => g.Key, StringComparer.Ordinal)
            .Select(static g => $"{g.Key} = {ConstantFoldGrid.Pin([.. g.Select(static c => c.Line)])}"));

    /// <summary>
    /// The rule (owner statement 2026-11-12; T-19's done-when): every cell the bridge decides is the provider's answer:
    /// the operator <c>GetOperator</c> states over the operands with their nullable unwrapped (lifted back), the conditional's
    /// <c>GetCommonType</c>, an implicit <c>ResolveConversionFrom</c> for a return or an argument, or a positioned refusal
    /// where the provider has none. The failing families are listed.
    /// </summary>
    [DependsOn(nameof(Grid_NoCellIsAHarnessError), ProceedOnFailure = true)]
    [Test]
    public async Task Bridge_AgreesWithTheProvider_OnEveryCellItDecides() {
        var disagreeing = BridgeGrid.Cases.Where(static c => BridgeGrid.BridgeDecides(c) && !BridgeGrid.Agrees(c));
        await Assert.That(FamiliesOf(disagreeing, static c => BridgeGrid.Family(c, BridgeGrid.Outcome(c).Render, BridgeGrid.ProviderExpectation(c).Render)))
            .IsEqualTo("");
    }

    /// <summary>
    /// The nullable shapes, one by one (lock amendment 7, 3,549 cells): a nullable operand lifts the provider's operator, so
    /// <c>int? + int</c> is <c>int?</c> and null gives null (master unwrapped and threw), and a comparison stays <c>bool</c>.
    /// </summary>
    [DependsOn(nameof(Grid_NoCellIsAHarnessError), ProceedOnFailure = true)]
    [Test]
    public async Task Bridge_NullableLift_EveryNullableShapeIsTheProvidersLiftedOperator() {
        var nullable = InGrid("nullable").ToArray();
        await Assert.That(nullable.Length).IsEqualTo(3549);
        var disagreeing = nullable.Where(static c => BridgeGrid.BridgeDecides(c) && !BridgeGrid.Agrees(c));
        await Assert.That(FamiliesOf(disagreeing, static c => BridgeGrid.Family(c, BridgeGrid.Outcome(c).Render, BridgeGrid.ProviderExpectation(c).Render)))
            .IsEqualTo("");
    }

    /// <summary>
    /// The owner's exception (#679 6842272727) through T-18's shared rule (<c>ConstantOperandRule</c>): a non-negative signed
    /// constant beside <c>ulong</c>, <c>ulong?</c> or a <c>ulong</c> constant is judged as UInt64; a negative one stays an
    /// analysis error, as in C#.
    /// </summary>
    [DependsOn(nameof(Grid_NoCellIsAHarnessError), ProceedOnFailure = true)]
    [Test]
    public async Task Bridge_UInt64WithNonNegativeConstant_StaysAccepted() {
        var cells = InGrid("uint64-constant").ToArray();
        var negative = cells.Where(static c => c.Key.Contains("(-1)", StringComparison.Ordinal)).ToArray();
        await Assert.That(negative.Length).IsEqualTo(264);
        await Assert.That(negative.All(static c => BridgeGrid.Outcome(c).Stage == "analysis-rejected")).IsTrue();
        var decided = cells.Except(negative).ToArray();
        await Assert.That(decided.Length).IsEqualTo(264);
        var wrong = decided.Where(static c => BridgeGrid.Outcome(c).Observed != BridgeGrid.Expectation(c).Render)
            .Select(static c => $"{c.Key}: {BridgeGrid.Outcome(c).Observed}, C# {BridgeGrid.Expectation(c).Render}").ToArray();
        await Assert.That(wrong).IsEmpty();
    }

    /// <summary>
    /// Amendment 3: the stage each cell reaches, per grid, so a harness that sent every cell to one stage could not pass.
    /// A replaced body (non-nullable Decimal arithmetic, rewritten to <c>Decimal.Add</c> by the analysis) counts as ran.
    /// </summary>
    [DependsOn(nameof(Grid_NoCellIsAHarnessError), ProceedOnFailure = true)]
    [Test]
    public async Task Grid_StagesPerGrid_AreThePredicted() {
        var stages = BridgeGrid.Cases.GroupBy(static c => $"{c.Grid} {BridgeGrid.Outcome(c).Stage}")
            .OrderBy(static g => g.Key, StringComparer.Ordinal).Select(static g => $"{g.Key} = {g.Count()}");
        await Assert.That(string.Join("\n", stages)).IsEqualTo(string.Join("\n", PredictedStages));
        await Assert.That(BridgeGrid.Cases.Count(static c => BridgeGrid.Outcome(c) is { Stage: "ran", Replaced: true })).IsGreaterThanOrEqualTo(95);
    }

    /// <summary>
    /// T-19b: a lambda passed directly where the parameter is <c>Expression&lt;D&gt;</c> has no function-table entry, so no
    /// cell is refused by the main emitter before the bridge decides it. The positive control, the same bodies in delegate
    /// position, still refused by the main emitter, is
    /// <c>QuoteOnlyLambdaTests.DelegatePosition_RefusingBody_StaysMainRejected</c>, so this absence cannot pass because the
    /// harness stopped telling the stages apart.
    /// </summary>
    [DependsOn(nameof(Grid_NoCellIsAHarnessError), ProceedOnFailure = true)]
    [Test]
    public async Task Grid_NoCellIsMainRejected_InExpressionPosition() {
        var now = BridgeGrid.Cases.Where(static c => BridgeGrid.Outcome(c).Stage == "main-rejected").Select(static c => c.Line).ToArray();
        await Assert.That(now).IsEmpty();
        // The positive control in the harness itself: the same body in delegate position is still the main emitter's.
        var control = BridgeGrid.Evaluate(Cell("conditional", "Decimal ? Int32"), asDelegate: true);
        await Assert.That(control.Stage).IsEqualTo("main-rejected");
        await Assert.That(control.Message).Contains("conditional arms differ in representation");
    }

    /// <summary>
    /// T-19b, the named cells: each was refused by the function-table compile on master; the bridge now decides it, and
    /// its answer is C#'s (the provider's here).
    /// </summary>
    [DependsOn(nameof(Grid_NoCellIsAHarnessError), ProceedOnFailure = true)]
    [Test]
    public async Task Bridge_QuoteOnlyCells_RunAsCSharp() {
        foreach (var (grid, key) in new[] {
            ("uint64-constant", "x? Add Int32(1)"), ("nullable", "Boolean? BitwiseAnd Boolean"), ("nullable", "Int8? UnaryMinus -"),
            ("conditional", "Decimal ? Int32"), ("coalesce", "Decimal? ?? Int32")
        }) {
            var cell = Cell(grid, key);
            await Assert.That(BridgeGrid.Expectation(cell).Defined).IsTrue();
            await Assert.That(BridgeGrid.ProviderExpectation(cell).Render).IsEqualTo(BridgeGrid.Expectation(cell).Render);
            await Assert.That(BridgeGrid.Outcome(cell).Observed).IsEqualTo(BridgeGrid.Expectation(cell).Render);
        }
    }

    private static readonly string[] PredictedStages = [
        // T-19b: every cell the function-table compile refused reaches the bridge: the provider-defined ones run, the
        // undefined ones are the bridge's refusal.
        // T-22a: an undefined bitwise, shift or unary-minus cell is refused by the lowered analysis, not the bridge; the
        // shift-count policy cells run; uint x | -1 runs (-1, as C# says: lock amendment 12).
        "coalesce bridge-rejected = 57",
        "coalesce ran = 125",
        "conditional bridge-rejected = 318",
        "conditional ran = 358",
        "constant-parameter analysis-rejected = 5",
        "constant-parameter bridge-rejected = 28",
        "constant-parameter ran = 3",
        "nullable analysis-rejected = 1309",
        "nullable bridge-rejected = 18",
        "nullable ran = 2222",
        "operator analysis-rejected = 1216",
        "operator bridge-rejected = 4",
        "operator ran = 1861",
        "return bridge-rejected = 484",
        "return ran = 192",
        "uint32-constant ran = 64",
        "uint64-constant analysis-rejected = 264",
        "uint64-constant ran = 264"
    ];

    /// <summary>
    /// Fail closed with a positioned message: no cell throws a raw exception from <c>System.Linq.Expressions</c>, and every
    /// cell the bridge decides and the provider leaves undefined is the bridge's own refusal (not an analysis error, which
    /// would pass vacuously). The refusal families with a bridge-rejected cell are pinned; a family whose undefined cells all
    /// stop before the bridge is an untested backstop.
    /// </summary>
    [DependsOn(nameof(Grid_NoCellIsAHarnessError), ProceedOnFailure = true)]
    [Test]
    public async Task Bridge_RefusesUndefinedCells_WithItsOwnPositionedMessage() {
        var raw = BridgeGrid.Cases.Where(static c => BridgeGrid.Outcome(c).Stage == "emit-throws").Select(static c => c.Line).ToArray();
        await Assert.That(raw).IsEmpty();
        // T-19b's catch around the body compile turns a raw Expression API exception into a bridge refusal; it fires on
        // no cell (so "emit-throws is empty" is not its doing).
        await Assert.That(BridgeGrid.Cases.Where(static c => BridgeGrid.Outcome(c).RewrappedRaw).Select(static c => c.Line).ToArray()).IsEmpty();
        var undefined = BridgeGrid.Cases.Where(static c => !BridgeGrid.ProviderExpectation(c).Defined).ToArray();
        var notOwn = undefined.Where(static c => BridgeGrid.BridgeDecides(c)
                && BridgeGrid.Outcome(c).Stage != "bridge-rejected")
            .Select(static c => $"{c.Line}: {BridgeGrid.Outcome(c).Render}").ToArray();
        await Assert.That(notOwn).IsEmpty();
        var families = undefined.Where(static c => BridgeGrid.Outcome(c).Stage == "bridge-rejected")
            .GroupBy(BridgeGrid.Group).OrderBy(static g => g.Key, StringComparer.Ordinal).Select(static g => $"{g.Key} = {g.Count()}");
        await Assert.That(string.Join("\n", families)).IsEqualTo(string.Join("\n", BridgeRefusalFamilies));
        var backstops = undefined.GroupBy(BridgeGrid.Group).Where(static g => g.All(static c => !BridgeGrid.BridgeDecides(c)))
            .Select(static g => g.Key).Order(StringComparer.Ordinal);
        await Assert.That(string.Join("\n", backstops)).IsEqualTo(string.Join("\n", UntestedBackstops));
    }

    private static readonly string[] BridgeRefusalFamilies = [
        "coalesce = 57",
        "conditional = 318",
        "constant-parameter = 28",
        "nullable comparison = 12",
        "nullable logical = 6",
        "operator comparison = 4",
        "return = 484"
    ];

    /// <summary>
    /// The refusal families whose undefined cells never reach the bridge: the lowered analysis refuses each first (T-18 for
    /// arithmetic and logical, T-22a for bitwise, shift and unary minus), so the bridge's refusal there is not exercised by
    /// this grid.
    /// </summary>
    private static readonly string[] UntestedBackstops = [
        "nullable arithmetic",
        "nullable bitwise",
        "nullable bitwise not",
        "nullable shift",
        "nullable unary minus",
        "operator arithmetic",
        "operator bitwise",
        "operator bitwise not",
        "operator logical",
        "operator shift",
        "operator unary minus",
        "uint64-constant"
    ];

    /// <summary>
    /// Lock amendment 4: the provider models no constant-expression conversion (C# 10.2.11) outside the owner's
    /// <c>ulong</c> exception, so a non-negative <c>int</c> constant beside a <c>uint</c> takes the provider's operator
    /// (<c>uint + 1</c> is Int64, as the owner ruled for the analysis), and a constant into an unsigned or narrower return is
    /// refused. These are the only cells the bridge decides differently from C#; T-26 models the conversion and removes them.
    /// </summary>
    [DependsOn(nameof(Grid_NoCellIsAHarnessError), ProceedOnFailure = true)]
    [Test]
    public async Task Bridge_DisagreesWithCSharp_OnlyOnTheConstantConversionCells_OwnedByT26() {
        // The shift-count policy's cells disagree with C# by design (C# rejects them); the provider's answer for them is
        // checked by Bridge_AgreesWithTheProvider_OnEveryCellItDecides.
        var policy = BridgeGrid.Cases.Where(static c => BridgeGrid.IsPolicyCell(c) && BridgeGrid.BridgeDecides(c)).ToArray();
        await Assert.That(policy.All(static c => !BridgeGrid.Expectation(c).Defined && BridgeGrid.Agrees(c))).IsTrue();
        var disagreeing = BridgeGrid.Cases.Where(static c => !BridgeGrid.IsPolicyCell(c) && BridgeGrid.BridgeDecides(c)
            && !BridgeGrid.Matches(BridgeGrid.Outcome(c).Observed, BridgeGrid.Expectation(c))).ToArray();
        var uint32Constant = disagreeing.Where(static c => c.Grid == "uint32-constant").ToArray();
        var constantParameter = disagreeing.Where(static c => c.Grid == "constant-parameter").ToArray();
        var coalesce = disagreeing.Where(static c => c.Grid == "coalesce"
            && c.Key.EndsWith("?? Int32(0)", StringComparison.Ordinal)).ToArray();
        await Assert.That(uint32Constant.Length).IsEqualTo(12);
        await Assert.That(constantParameter.Length).IsEqualTo(10);
        await Assert.That(coalesce.Length).IsEqualTo(6);
        await Assert.That(disagreeing.Length).IsEqualTo(uint32Constant.Length + constantParameter.Length + coalesce.Length);
        // 28 cells, each where only C#'s constant conversion makes the answer:
        // - 12 uint32-constant cells run typed Int64 where C# says UInt32 (constant folding replaces uint x * 1, 1 * x, x / 1
        //   and x % 1 first, typed UInt32 as C# types them: T-26, above);
        // - 6 coalesce cells, Int8?, Int16?, UInt8?, UInt16?, UInt32? and UInt64? ?? 0, run typed Int32 where C# says the
        //   narrow type (T-19b: the function-table compile refused them before the bridge decided them); 4 run and 2 refuse;
        // - 10 are the bridge's refusal where C# converts the constant: the 10 constant-parameter cells now accepted by
        //   analysis (uint? ?? 0 and ulong? ?? 0 are among the coalesce cells above).
        await Assert.That(ConstantFoldGrid.Pin([.. disagreeing.Select(static c => c.Line)])).IsEqualTo("28 0edcef2284fd3b30");
        var runs = disagreeing.Where(static c => BridgeGrid.Outcome(c).Stage == "ran").ToArray();
        await Assert.That(runs.Length).IsEqualTo(16);
        await Assert.That(runs.All(static c => BridgeGrid.Expectation(c).Defined)).IsTrue();
        var refusedHere = disagreeing.Except(runs).ToArray();
        await Assert.That(refusedHere.Length).IsEqualTo(12);
        await Assert.That(refusedHere.All(static c => BridgeGrid.Outcome(c).Stage == "bridge-rejected"
            && c.Grid is "constant-parameter" or "coalesce")).IsTrue();
        // Type only, except where the provider's wider type changes the value at uint's wrap: C# computes uint.MaxValue + 1
        // as 0 and 1 - x in uint, the provider's Int64 does not wrap. Those three are the owner's ruling (uint + 1 is Int64,
        // #679 6842272727) and ran the same way before T-19b; T-26 removes them with the rest.
        var valueDiffers = runs.Where(static c => BridgeGrid.ValuesOf(BridgeGrid.Outcome(c).Observed) != BridgeGrid.ValuesOf(BridgeGrid.Expectation(c).Render))
            .Select(static c => c.Line).Order(StringComparer.Ordinal).ToArray();
        await Assert.That(valueDiffers).IsEquivalentTo([
            "uint32-constant Int32(1) Add x", "uint32-constant Int32(1) Subtract x", "uint32-constant x Add Int32(1)"
        ]);
    }

    /// <summary>
    /// Lock amendment 2. Set 1, the plain operator cells where the bridge's answer is not the main emitter's (the operator
    /// ledger's ABI column for the same cell), is a subset of the ledger's VM-divergence cells: where the two disagree, the
    /// main emitter is the one the ledger records as wrong (T-21). Set 2, the set-1 cells the bridge already answered like
    /// the provider on master, is a subset of set 1. Both are pinned. Issue 832's fix made the main emitter answer C#'s
    /// value in those cells, so both sets are empty; a cell where the two disagree again shows here.
    /// </summary>
    [DependsOn(nameof(Grid_NoCellIsAHarnessError), ProceedOnFailure = true)]
    [Test]
    public async Task Bridge_DiffersFromMain_OnlyOnLedgerDivergenceCells() {
        var set1 = BridgeGrid.Set1();
        var outside = set1.Where(static c => !BridgeGrid.LedgerDiverges(c))
            .Select(static c => $"{c.Key}: bridge {BridgeGrid.BridgeAnswer(BridgeGrid.Outcome(c).Observed)}, main {BridgeGrid.MainAnswer(c)}").ToArray();
        await Assert.That(outside).IsEmpty();
        await Assert.That(set1).IsEmpty();
    }
}
