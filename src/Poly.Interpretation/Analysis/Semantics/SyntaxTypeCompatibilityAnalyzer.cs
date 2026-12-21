using System.Collections.Frozen;
using System.Globalization;

using Poly.Introspection.CommonLanguageRuntime;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation.Analysis.ConstantFolding;

namespace Poly.Interpretation.Analysis.Semantics;

public static class SyntaxTypeCompatibilityAnalyzerExtensions {
    extension(AnalyzerBuilder builder) {
        /// <summary>Adds the <see cref="SyntaxTypeCompatibilityAnalyzer"/> to the pipeline.</summary>
        public AnalyzerBuilder UseSyntaxTypeCompatibility() {
            builder.AddAnalyzer(new SyntaxTypeCompatibilityAnalyzer());
            return builder;
        }
    }
}

/// <summary>
/// Validate pack on the lowered Syntax AST: operation type compatibility. The
/// interpretation pipeline resolved types (TypeAndMemberResolver) but never
/// rejected incompatible operations — a Text member compared to a Number constant, a bool in arithmetic,
/// a non-Boolean operand to <c>not</c>. The VM then silently coerced garbage, and the
/// C# export failed at compile. This pass reports the class at VM-compile time, so the
/// runtime fails loud even for programmatically-constructed or MCP-driven expressions
/// that bypass the DSL authoring analyzer.
///
/// An arithmetic, comparison, bitwise, shift or unary-minus verdict is the type provider's operator for the
/// operands' type definitions (<c>GetOperator</c>, nullable unwrapped), after a short list of named rules the
/// provider cannot answer yet, each naming the row that removes it. Assignment, casts and Boolean
/// operands are still checked at the CLR-type-category level. Only a bare null literal and an operand
/// with no resolved type are skipped.
/// </summary>
internal sealed class SyntaxTypeCompatibilityAnalyzer : INodeAnalyzer {
    public const string Id = "SyntaxTypeCompatibility";
    public string PassName => Id;

    /// <summary>Diagnostic code used by <see cref="Interpreter.Compile"/> to fail loud.</summary>
    public const string DiagnosticCode = "VmTypeCompatibility";


    /// <summary>
    /// One check per node kind, keyed by the sealed node type. The keys are the kinds this analyzer judges; the operand
    /// coverage test reads them (lock amendment 11), so a kind cannot gain or lose a check without its rows.
    /// </summary>
    private static readonly FrozenDictionary<Type, Action<SyntaxTypeCompatibilityAnalyzer, AnalysisContext, Node>> Checks =
        new Dictionary<Type, Action<SyntaxTypeCompatibilityAnalyzer, AnalysisContext, Node>> {
            [typeof(Equal)] = static (a, c, n) => { var x = (Equal)n; a.CheckOperator(c, x, x.LeftHandValue, x.RightHandValue, OperatorKind.Equal); },
            [typeof(NotEqual)] = static (a, c, n) => { var x = (NotEqual)n; a.CheckOperator(c, x, x.LeftHandValue, x.RightHandValue, OperatorKind.NotEqual); },
            [typeof(LessThan)] = static (a, c, n) => { var x = (LessThan)n; a.CheckOperator(c, x, x.LeftHandValue, x.RightHandValue, OperatorKind.LessThan); },
            [typeof(LessThanOrEqual)] = static (a, c, n) => { var x = (LessThanOrEqual)n; a.CheckOperator(c, x, x.LeftHandValue, x.RightHandValue, OperatorKind.LessThanOrEqual); },
            [typeof(GreaterThan)] = static (a, c, n) => { var x = (GreaterThan)n; a.CheckOperator(c, x, x.LeftHandValue, x.RightHandValue, OperatorKind.GreaterThan); },
            [typeof(GreaterThanOrEqual)] = static (a, c, n) => { var x = (GreaterThanOrEqual)n; a.CheckOperator(c, x, x.LeftHandValue, x.RightHandValue, OperatorKind.GreaterThanOrEqual); },
            [typeof(Add)] = static (a, c, n) => { var x = (Add)n; a.CheckOperator(c, x, x.LeftHandValue, x.RightHandValue, OperatorKind.Add); },
            [typeof(Subtract)] = static (a, c, n) => { var x = (Subtract)n; a.CheckOperator(c, x, x.LeftHandValue, x.RightHandValue, OperatorKind.Subtract); },
            [typeof(Multiply)] = static (a, c, n) => { var x = (Multiply)n; a.CheckOperator(c, x, x.LeftHandValue, x.RightHandValue, OperatorKind.Multiply); },
            [typeof(Divide)] = static (a, c, n) => { var x = (Divide)n; a.CheckOperator(c, x, x.LeftHandValue, x.RightHandValue, OperatorKind.Divide); },
            [typeof(Modulo)] = static (a, c, n) => { var x = (Modulo)n; a.CheckOperator(c, x, x.LeftHandValue, x.RightHandValue, OperatorKind.Modulo); },
            [typeof(BitwiseAnd)] = static (a, c, n) => { var x = (BitwiseAnd)n; a.CheckOperator(c, x, x.LeftHandValue, x.RightHandValue, OperatorKind.BitwiseAnd); },
            [typeof(BitwiseOr)] = static (a, c, n) => { var x = (BitwiseOr)n; a.CheckOperator(c, x, x.LeftHandValue, x.RightHandValue, OperatorKind.BitwiseOr); },
            [typeof(BitwiseXor)] = static (a, c, n) => { var x = (BitwiseXor)n; a.CheckOperator(c, x, x.LeftHandValue, x.RightHandValue, OperatorKind.BitwiseXor); },
            [typeof(ShiftLeft)] = static (a, c, n) => { var x = (ShiftLeft)n; a.CheckOperator(c, x, x.LeftHandValue, x.RightHandValue, OperatorKind.ShiftLeft); },
            [typeof(ShiftRight)] = static (a, c, n) => { var x = (ShiftRight)n; a.CheckOperator(c, x, x.LeftHandValue, x.RightHandValue, OperatorKind.ShiftRight); },
            [typeof(UnaryMinus)] = static (a, c, n) => a.CheckUnaryOperator(c, ((UnaryMinus)n).Operand, OperatorKind.UnaryMinus),
            [typeof(BitwiseNot)] = static (a, c, n) => a.CheckUnaryOperator(c, ((BitwiseNot)n).Operand, OperatorKind.BitwiseNot),
            [typeof(TypeAs)] = static (a, c, n) => a.CheckTypeAs(c, (TypeAs)n),
            [typeof(New)] = static (a, c, n) => a.CheckNew(c, (New)n),
            [typeof(Not)] = static (a, c, n) => {
                var operand = DefinitionOf(c, ((Not)n).Value);
                if (operand is not null && !IsBool(c.TypeSystem, operand)
                    && CategoryOf(c.TypeSystem, operand) is not (Cat.Unknown or Cat.Null))
                    a.Report(c, n, $"'not' requires a Boolean operand (got '{operand.Name}')");
            },
            [typeof(And)] = static (a, c, n) => { var x = (And)n; a.CheckBooleanOperands(c, x.LeftHandValue, x.RightHandValue); },
            [typeof(Or)] = static (a, c, n) => { var x = (Or)n; a.CheckBooleanOperands(c, x.LeftHandValue, x.RightHandValue); },
            [typeof(Assignment)] = static (a, c, n) => {
                var assignment = (Assignment)n;
                if (assignment.Destination is Member destination)
                    a.CheckAssign(c, assignment, destination);
                if (assignment.Destination is Variable variable)
                    a.CheckVariableAssign(c, variable, assignment);
            },
            [typeof(Invoke)] = static (a, c, n) => {
                a.CheckInvokeTarget(c, (Invoke)n);
                a.RewriteInvokeArgumentConversions(c, (Invoke)n);
            },
            [typeof(Return)] = static (a, c, n) => a.CheckReturn(c, (Return)n),
            [typeof(TypeCast)] = static (a, c, n) => a.CheckTypeCast(c, (TypeCast)n),
            [typeof(SwitchStatement)] = static (a, c, n) => a.CheckSwitch(c, (SwitchStatement)n),
            [typeof(ForEachLoop)] = static (a, c, n) => a.CheckForEachLoop(c, (ForEachLoop)n),
        }.ToFrozenDictionary();

    /// <summary>The node kinds this analyzer has a check for.</summary>
    internal static IReadOnlyCollection<Type> CheckedKinds => Checks.Keys;

    public void Analyze(AnalysisContext context, Node node) {
        context.SetMetadata(default, new AnalysisRootMetadata(node));
        AnalyzeNode(context, node, positioned: null);
    }

    private sealed record AnalysisRootMetadata(Node Root) : IAnalysisMetadata;
    private sealed record StoredDelegateInvokeRefusedMetadata : IAnalysisMetadata {
        public static readonly StoredDelegateInvokeRefusedMetadata Instance = new();
    }
    private sealed record StoredDelegateInvokeAcceptedMetadata : IAnalysisMetadata {
        public static readonly StoredDelegateInvokeAcceptedMetadata Instance = new();
    }

    private void AnalyzeNode(AnalysisContext context, Node node, Node? positioned) {
        if (node.Location is not null)
            positioned = node;
        if (node is Invoke invoke)
            CheckStoredDelegateInvoke(context, invoke, positioned ?? invoke);
        if (Checks.TryGetValue(node.GetType(), out var check))
            check(this, context, node);
        ExecutionStack.Ensure();
        foreach (var child in node.Children)
            AnalyzeNode(context, child, positioned);
    }

    /// <summary>#805: a switch's value merges its case bodies and default into one type. The tree
    /// states the conversion instead of leaving the emitter to store each body's raw word: an arm
    /// whose type differs from the switch's resolved common type is wrapped in a cast to it. Where
    /// the arms share no common type nothing is inserted, so a legal statement switch that merely
    /// discards mixed bodies keeps running.</summary>
    private void CheckSwitch(AnalysisContext context, SwitchStatement swt) {
        if (context.GetResolvedType(swt) is not { } target)
            return;

        // The conversion is stated the way an invoke argument's is (ConvertOperand): a conversion with a method
        // (long → decimal is decimal.op_Implicit) becomes that call; one with no method is left to the emitter.
        Node Convert(Node arm) {
            if (DefinitionOf(context, arm) is not { } armType || TypeDefinitionExtensions.IsSameType(armType, target))
                return arm;
            return ConvertOperand(context, arm, target) ?? arm;
        }

        var changed = false;
        var cases = new List<SwitchCase>(swt.Cases.Count);
        foreach (var c in swt.Cases) {
            var body = Convert(c.Body);
            changed |= !ReferenceEquals(body, c.Body);
            cases.Add(ReferenceEquals(body, c.Body) ? c : c with { Body = body });
        }
        var fallback = swt.DefaultCase is null ? null : Convert(swt.DefaultCase);
        changed |= !ReferenceEquals(fallback, swt.DefaultCase);
        if (!changed)
            return;
        var rewritten = CopyReplacement(context, swt, id => swt with { Id = id, Cases = cases, DefaultCase = fallback });
        context.SetResolvedType(rewritten, target);
        Replace(context, swt, rewritten);
    }

    /// <summary>A declared <c>foreach (V x in …)</c> loop variable requires a conversion from
    /// the collection's element type to <c>V</c> (C# allows an explicit one). When the
    /// element type is known and no conversion exists, the loop cannot execute soundly.</summary>
    private void CheckForEachLoop(AnalysisContext context, ForEachLoop loop) {
        if (loop.DeclaredType is null)
            return;
        var declaredDef = context.GetResolvedType(loop.DeclaredType);
        var declared = declaredDef?.GetRuntimeType();
        if (declared is null) {
            Report(context, loop, "cannot resolve the foreach loop variable's declared type");
            return;
        }
        var elementDef = context.GetMetadata<ForEachElementTypeMetadata>(loop)?.ElementType;
        var element = elementDef?.GetRuntimeType();
        if (element is null || declaredDef is null || CanConvert(context.TypeSystem, elementDef!, declaredDef))
            return;
        Report(context, loop,
            $"cannot convert each element of type '{element.Name}' to the loop variable type '{declared.Name}'");
    }

    /// <summary>A declared <c>foreach (V x in …)</c> loop variable needs an implicit
    /// conversion from the element type to <c>V</c>, as in C#.</summary>
    private static bool CanConvert(ITypeSystem system, ITypeDefinition from, ITypeDefinition to) => IsImplicitlyConvertible(system, from, to);

    /// <summary>True when <paramref name="system"/> converts <paramref name="from"/> to <paramref name="to"/> implicitly,
    /// as the conversion rule table (<see cref="ConversionRules"/>) states it from the platform's answers. This is a
    /// language rule, not a storage rule.</summary>
    internal static bool IsImplicitlyConvertible(ITypeSystem system, ITypeDefinition from, ITypeDefinition to) =>
        ConversionRules.Classify(system, from, to, explicitAllowed: false).Exists;


    /// <summary>
    /// An arithmetic, comparison, bitwise or shift node. The verdict is the type provider's operator for the operands'
    /// type definitions with their nullable unwrapped; a nullable operand is lifted by the VM. Only a bare null literal
    /// and an operand with no resolved type are not checked. The steps before the provider keep verdicts it cannot give
    /// yet, each named with the row that removes it; the order is part of the verdict.
    /// </summary>
    private void CheckOperator(AnalysisContext context, Node parent, Node leftNode, Node rightNode, OperatorKind kind) {
        if (kind is OperatorKind.Add
            && IsAllowedStringChainOperand(context, leftNode)
            && IsAllowedStringChainOperand(context, rightNode)
            && (IsStringConcatenationOperand(context, leftNode) || IsStringConcatenationOperand(context, rightNode))) {
            if (!RewriteStringConcat(context, parent, leftNode, rightNode))
                Report(context, leftNode, "string concatenation could not be resolved to String.Concat");
            return;
        }
        if (OperandDefinition(context, leftNode) is not { } leftDefinition || OperandDefinition(context, rightNode) is not { } rightDefinition)
            return;
        var left = leftDefinition.GetRuntimeType();
        var right = rightDefinition.GetRuntimeType();
        var arithmetic = kind is OperatorKind.Add or OperatorKind.Subtract or OperatorKind.Multiply
            or OperatorKind.Divide or OperatorKind.Modulo;
        var comparison = kind is OperatorKind.Equal or OperatorKind.NotEqual or OperatorKind.LessThan
            or OperatorKind.LessThanOrEqual or OperatorKind.GreaterThan or OperatorKind.GreaterThanOrEqual;

        if (ConstantOperandRule.Applies(kind, context.GetEffectiveNode(leftNode), left, context.GetEffectiveNode(rightNode), right))
            return;

        // Date-offset fence (T-10): the interim DateOffsetRule, which the resolver reads for the offset's stamp too.
        if (DateOffsetRule.Applies(context.TypeSystem, kind, leftDefinition, rightDefinition)) {
            if (!RewriteDateOffset(context, parent, leftNode, rightNode, negate: kind is OperatorKind.Subtract))
                Report(context, leftNode,
                    $"temporal offset requires a date type with AddDays (got '{leftDefinition.Name}')");
            return;
        }

        var (leftName, rightName) = (NameOf(leftDefinition), NameOf(rightDefinition));
        var incompatible = arithmetic ? $"arithmetic operand is not numeric (got '{leftName}' and '{rightName}')"
            : comparison ? $"comparison between incompatible types '{leftName}' and '{rightName}'"
            : $"operator {kind} is not defined for '{leftName}' and '{rightName}'";
        var noOperator = $"{incompatible}: no {kind} operator for these types";
        var leftUnderlying = Underlying(context, leftDefinition);
        var rightUnderlying = Underlying(context, rightDefinition);
        if (ConstantNumericPromotion.Applies(kind)
            && ConstantNumericPromotion.TryUnsignedResult(
                context.TypeSystem,
                leftUnderlying, ConstantPromotionValue(context, leftNode),
                rightUnderlying, ConstantPromotionValue(context, rightNode),
                out _))
            return;

        if (comparison) {
            if (EnumOperandRule(context.TypeSystem, leftUnderlying, rightUnderlying) is { } sameEnum) {
                if (!sameEnum)
                    Report(context, leftNode, noOperator);
                return;
            }
            if (NullableDateRule(context.TypeSystem, leftDefinition, rightDefinition)) {
                Report(context, leftNode, incompatible);
                return;
            }
            if (TextAndBooleanOrderingRule(context.TypeSystem, kind, leftDefinition, rightDefinition))
                return;
        }

        if (context.TypeSystem.Operator(kind, leftUnderlying, rightUnderlying) is not { } resolution) {
            if ((comparison && UndeclaredComparisonRule(context.TypeSystem, kind, leftUnderlying, rightUnderlying))
                || EnumBitwiseRule.Of(kind, leftUnderlying, rightUnderlying) is not null)
                return;
            Report(context, leftNode, noOperator);
            return;
        }
        if (kind is OperatorKind.ShiftLeft or OperatorKind.ShiftRight) {
            StatePolicyShiftCount(context, parent, rightNode, rightDefinition, resolution);
            return;
        }
        if (!arithmetic)
            return;
        if (!VmExecutesDeclaredOperator(resolution)) {
            Report(context, leftNode, incompatible);
            return;
        }
        // Decimal's operators are declared members, invoked by name. Decimal.Add does not lift: rewriting
        // `decimal? + 1m` would turn null into 0, so a nullable operand keeps the operator for the VM to lift.
        if (resolution.Method is not null
            && Nullable.GetUnderlyingType(left!) is null && Nullable.GetUnderlyingType(right!) is null
            && !RewriteDecimalOperator(context, parent, leftNode, rightNode, kind, resolution))
            Report(context, leftNode, $"decimal arithmetic could not be resolved ({kind})");
    }

    /// <summary>
    /// A unary minus or complement: the provider's operator for the operand's definition, nullable unwrapped (lock
    /// amendment 6: <c>GetOperator</c> only; whether the VM computes a declared one is T-21's). Only a bare null literal and
    /// an operand with no resolved type are not checked.
    /// </summary>
    private void CheckUnaryOperator(AnalysisContext context, Node operandNode, OperatorKind kind) {
        if (OperandDefinition(context, operandNode) is not { } definition)
            return;
        var underlying = Underlying(context, definition);
        if (context.TypeSystem.Operator(kind, underlying, null) is not null || EnumBitwiseRule.Of(kind, underlying, null) is not null)
            return;
        Report(context, operandNode, $"operator {kind} is not defined for '{NameOf(definition)}': no {kind} operator for this type");
    }

    /// <summary>
    /// Poly's shift-count policy, asked of the target's <see cref="IShiftCountRules"/>: a count of a wider integer type
    /// is converted to <c>int</c> unchecked, and the tree states it. The shift node is replaced by one whose count is that
    /// cast (lifted to <c>int?</c> for a nullable count), so the emitter shifts by an <c>int</c> and decides nothing.
    /// </summary>
    private static void StatePolicyShiftCount(
        AnalysisContext context, Node shift, Node count, ITypeDefinition countDefinition, ITypeOperator resolution) {
        var parameters = resolution.Parameters.ToArray();
        if (parameters.Length != 2
            || context.TypeSystem.Rule<IShiftCountRules>()?.IsWiderIntegerCount(parameters[1].ParameterTypeDefinition) != true)
            return;
        var target = countDefinition.GetRuntimeType() is { } runtime && Nullable.GetUnderlyingType(runtime) is not null ? typeof(int?) : typeof(int);
        var targetDefinition = context.TypeSystem.ClrDefinitionOf(target)
            ?? throw new InvalidOperationException($"the type provider has no definition for '{target}'");
        // The target node is minted here, so it carries its resolved type with it: the reference has no type of its
        // own, and the emitter reads a type node's CLR type from the analysis.
        var targetNode = TypeReference.To(target);
        context.SetResolvedType(targetNode, targetDefinition);
        var cast = new TypeCast(count, targetNode);
        context.SetResolvedType(cast, targetDefinition);
        Node stated = shift switch {
            ShiftLeft left => CopyReplacement(context, shift, id => left with { Id = id, RightHandValue = cast }),
            ShiftRight right => CopyReplacement(context, shift, id => right with { Id = id, RightHandValue = cast }),
            _ => throw new InvalidOperationException($"'{shift.GetType().Name}' is not a shift")
        };
        if (context.GetResolvedType(shift) is { } shiftType)
            context.SetResolvedType(stated, shiftType);
        Replace(context, shift, stated);
    }

    /// <summary>
    /// The type definition an operand is judged by: its resolved type, or a constant's own. Null for a bare null literal or
    /// an unresolved operand. Interim (T-22b removes it, with the owner's ruling T-22a's PR asks for): a <c>void</c> operand
    /// (a void call) is not judged either; C# rejects it, and master computed it with the ring's zero.
    /// </summary>
    private static ITypeDefinition? OperandDefinition(AnalysisContext context, Node node) {
        var effective = context.GetEffectiveNode(node);
        if (effective is Constant { Value: null })
            return null;
        var definition = context.GetResolvedType(effective)
            ?? (effective is Constant { Value: { } value } ? context.TypeSystem.ClrDefinitionOf(value.GetType()) : null);
        return definition?.GetRuntimeType() == typeof(void) ? null : definition;
    }

    /// <summary>The definition with a <c>Nullable&lt;T&gt;</c> peeled to <c>T</c>.</summary>
    private static ITypeDefinition Underlying(AnalysisContext context, ITypeDefinition definition) =>
        definition.GetRuntimeType() is { } runtime && Nullable.GetUnderlyingType(runtime) is { } underlying
            ? context.TypeSystem.ClrDefinitionOf(underlying) ?? definition
            : definition;

    private static string NameOf(ITypeDefinition definition) => definition.GetRuntimeType()?.Name ?? definition.Name;


    // The target's language shape rule as the analysis states it (#998 T6b; owner rulings 2026-11-19): a primitive shape,
    // an enum or a value type is the target's <see cref="ITypeShapeRules"/>; string is the definition the target's own
    // word "string" binds; a target that states no shape rule states none of them. Date and Guid are the CLR host's own
    // definitions (ClrBuiltInRules), the category table's interim removed by I8b (#972).
    private static ITypeShapeRules? ShapeRules(ITypeSystem system) => system.Rule<ITypeShapeRules>();

    private static PrimitiveShape? ShapeOf(ITypeSystem system, ITypeDefinition? definition) =>
        definition is null ? null : ShapeRules(system)?.ShapeOf(definition);

    private static bool IsEnumType(ITypeSystem system, ITypeDefinition definition) => ShapeRules(system)?.IsEnumType(definition) ?? false;

    private static bool IsBool(ITypeSystem system, ITypeDefinition definition) => ShapeOf(system, definition) is PrimitiveShape.Boolean;

    private static bool IsString(ITypeSystem system, ITypeDefinition definition) =>
        ShapeRules(system) is not null && system.Bind("string") is { } text && system.IsSame(text, definition);

    private static bool IsText(ITypeSystem system, ITypeDefinition definition) =>
        ShapeOf(system, definition) is PrimitiveShape.Character || IsString(system, definition);

    /// <summary>
    /// Enum comparisons, which the provider leaves undefined (T-24's deliberate none): two enums compare when they are
    /// the same type, and an enum compares with Text (its member name). A modeled enum counts as an enum. Null when
    /// neither applies. Removed by T-25; the Text allowance by T-07.
    /// </summary>
    private static bool? EnumOperandRule(ITypeSystem system, ITypeDefinition left, ITypeDefinition right) {
        if (IsEnumType(system, left) && IsEnumType(system, right))
            return TypeDefinitionExtensions.IsSameType(left, right);
        if ((IsEnumType(system, left) && IsText(system, right)) || (IsEnumType(system, right) && IsText(system, left)))
            return true;
        return null;
    }

    /// <summary>
    /// Interim rule (T-07 removes it: the provider declares equality for every value type and the lowered module's modeled
    /// definitions declare their operators; owner ruling of 2026-11-13, value types have value equality). A comparison the
    /// provider answers none for, which master accepted because its scalar gate skipped the operands:
    /// <c>==</c> and <c>!=</c> between two operands of one CLR struct type that declares no equality operator; between two
    /// modeled definitions (a lowered entity or value type, whose generated C# type defines the equality but whose definition
    /// declares no <c>op_Equality</c>) of one type or of types related by inheritance; and ordering of two operands of one
    /// modeled type, which the domain analyzer accepts under T-07's ordering-legality rule.
    /// </summary>
    /// <summary>A value type that is neither a primitive nor an enumeration: the struct a declared equality is asked of.</summary>
    private static bool IsPlainValueType(ITypeSystem system, ITypeDefinition definition) =>
        ShapeRules(system)?.HasValueSemantics(definition) == true && ShapeOf(system, definition) is null
        && !ClrBuiltInRules.IsCalendarType(definition) && !ClrBuiltInRules.IsGuid(definition) && !IsEnumType(system, definition);

    private static bool UndeclaredComparisonRule(ITypeSystem system, OperatorKind kind, ITypeDefinition left, ITypeDefinition right) {
        var equality = kind is OperatorKind.Equal or OperatorKind.NotEqual;
        var same = TypeDefinitionExtensions.IsSameType(left, right);
        if (left is ClrTypeDefinition || right is ClrTypeDefinition)
            return equality && IsPlainValueType(system, left) && same;
        return equality ? same || left.IsAssignableFrom(right, system) || right.IsAssignableFrom(left, system) : same;
    }

    /// <summary>
    /// A veto, narrowed by T-21d: a nullable Date-category operand beside an operand of a DIFFERENT unwrapped type
    /// (<c>DateTime?</c> beside <c>DateTimeOffset</c>: the provider accepts it through an implicit conversion, C# compiles it,
    /// and the VM's nullable compare does not convert, so the build throws a raw expression error). The same unwrapped type
    /// (<c>DateOnly?</c> beside <c>DateOnly</c>) is C#'s lifted comparison and runs. Interim: removed with its cells in
    /// <c>KnownInterimRules</c> by row T-21b, when the VM converts in a nullable compare.
    /// </summary>
    private static bool NullableDateRule(ITypeSystem system, ITypeDefinition left, ITypeDefinition right) =>
        (IsNullableDate(system, left) || IsNullableDate(system, right))
        && !TypeDefinitionExtensions.IsSameType(system.NullableOf(left) ?? left, system.NullableOf(right) ?? right);

    private static bool IsNullableDate(ITypeSystem system, ITypeDefinition definition) =>
        system.NullableOf(definition) is { } underlying && CategoryOf(system, underlying) is Cat.Date;

    /// <summary>
    /// Ordering of two exact <c>string</c> or two exact <c>bool</c> operands: the DSL accepts it and the interpreter
    /// orders Text (the emitter refuses Boolean ordering itself); the provider defines neither. Removed by T-07 (#631).
    /// </summary>
    private static bool TextAndBooleanOrderingRule(ITypeSystem system, OperatorKind kind, ITypeDefinition left, ITypeDefinition right) {
        if (kind is not (OperatorKind.LessThan or OperatorKind.LessThanOrEqual or OperatorKind.GreaterThan or OperatorKind.GreaterThanOrEqual))
            return false;
        var (l, r) = (system.NullableOf(left) ?? left, system.NullableOf(right) ?? right);
        return TypeDefinitionExtensions.IsSameType(l, r)
            && (IsString(system, l) || IsBool(system, l));
    }

    /// <summary>
    /// Arithmetic the VM executes: an operator the platform applies, or one of decimal's declared members. Other
    /// declared arithmetic (temporal and Duration operators, IntPtr's) is refused. Removed by T-21 (the emitter executes
    /// or refuses declared arithmetic itself).
    /// </summary>
    private static bool VmExecutesDeclaredOperator(ITypeOperator resolution) =>
        resolution.Method is null
        || (resolution.DeclaringTypeDefinition.TryGetRuntimeType(out var declaring) && declaring == typeof(decimal));

    private void CheckTypeAs(AnalysisContext context, TypeAs typeAs) {
        var target = ClrTypeOf(context, typeAs);
        if (target is null)
            return;
        if (target.IsValueType)
            Report(context, typeAs,
                $"'as' cannot target value type '{target.Name}'");
    }

    private void CheckNew(AnalysisContext context, New created) {
        var typeDef = context.GetResolvedType(created)
            ?? context.GetResolvedType(created.Type);
        if (typeDef is AstTypeDefinition { Syntax.IsStatic: true } staticType) {
            Report(context, created, $"cannot create an instance of static class '{staticType.Name}'.");
            return;
        }
        if (context.GetResolvedMember(created) is ITypeConstructor)
            return;
        if (created.Arguments.Length == 0
            && typeDef is IClrTypeDefinition { RuntimeType.IsValueType: true }) {
            var replacement = new Default(created.Type);
            context.SetResolvedType(replacement, typeDef);
            Replace(context, created, replacement);
            return;
        }
        var name = typeDef?.Name ?? created.Type.ToString();
        Report(context, created,
            $"no matching constructor for '{name}' with {created.Arguments.Length} argument(s)");
    }

    private void CheckBooleanOperands(AnalysisContext context, Node leftNode, Node rightNode) {
        var left = DefinitionOf(context, leftNode);
        var right = DefinitionOf(context, rightNode);
        if (left is null || right is null) return;
        var lc = CategoryOf(context.TypeSystem, left);
        var rc = CategoryOf(context.TypeSystem, right);
        if (lc is Cat.Unknown or Cat.Null || rc is Cat.Unknown or Cat.Null) return;
        if (lc is not Cat.Boolean || rc is not Cat.Boolean)
            Report(context, leftNode,
                $"'and'/'or' requires Boolean operands (got '{left.Name}' and '{right.Name}')");
    }

    private void CheckInvokeTarget(AnalysisContext context, Invoke invoke) {
        if (invoke.Delegate is Member member) {
            // Unmatched Member invoke must Error so Interpreter.Compile rejects (F12).
            // Preserve late-bind for numeric widening the overload scorer misses
            // (DateTime.AddDays(double) with a long arg) — only reject when no
            // same-name/arity candidate can accept the args via assign or widen.
            if (context.GetResolvedMember(invoke) is null
                && !HasPlausibleMemberOverload(context, invoke, member)) {
                var receiver = context.GetResolvedType(member.Value)?.Name ?? member.Value.GetType().Name;
                Report(context, invoke,
                    $"no matching member '{member.MemberName}' on '{receiver}' for invoke with {invoke.Arguments.Length} argument(s)");
            }
            return;
        }
        if (invoke.Delegate is Lambda lambda) {
            CheckInvokeArity(context, invoke, lambda, allowZeroArgsAsSetArgs: true);
            return;
        }
        if (invoke.Delegate is Variable or Parameter) {
            if (context.GetMetadata<StoredDelegateInvokeRefusedMetadata>(invoke) is not null)
                return;
            if (StoredLambdaBinding.TryGet(context, invoke.Delegate, out var stored)
                && stored is not null) {
                CheckInvokeArity(context, invoke, stored.Lambda, allowZeroArgsAsSetArgs: false);
                return;
            }
            if (context.GetMetadata<StoredDelegateInvokeAcceptedMetadata>(invoke) is not null)
                return;
            Report(context, invoke,
                $"Invoke target must be a member, lambda, or stored closure, got {invoke.Delegate.GetType().Name}");
            return;
        }
        if (invoke.Delegate is TypeReference { TypeName: "nameof" }) {
            // Folded to a constant by the constant-folding pass; the callee is accepted here
            // because the analyzer walks the original node, not the replacement.
            return;
        }
        Report(context, invoke,
            $"Invoke target must be a member, lambda, or stored closure, got {invoke.Delegate.GetType().Name}");
    }

    private static bool HasPlausibleMemberOverload(
        AnalysisContext context, Invoke invoke, Member member) {
        var targetType = context.GetResolvedType(member.Value);
        if (targetType is null)
            return true; // unknown receiver — allow emit late-bind
        var argTypes = new ITypeDefinition[invoke.Arguments.Length];
        for (var i = 0; i < invoke.Arguments.Length; i++) {
            var argType = context.GetResolvedType(context.GetEffectiveNode(invoke.Arguments[i]));
            if (argType is null)
                return true; // incomplete — allow late-bind
            argTypes[i] = argType;
        }
        foreach (var candidate in targetType.Methods.WithName(member.MemberName)) {
            var parameters = candidate.Parameters?.ToArray() ?? [];
            if (!CallFits(parameters, invoke.Arguments.Length))
                continue;
            var ok = true;
            for (var i = 0; i < invoke.Arguments.Length; i++) {
                if (ArgumentMatchesCore(context, parameters[i], argTypes[i], invoke.Arguments[i],
                        allowConstantConversion: candidate is not AstMethodDefinition))
                    continue;
                ok = false;
                break;
            }
            if (ok)
                return true;
        }
        return false;
    }

    internal static bool CallFits(IParameter[] parameters, int argCount) {
        if (argCount > parameters.Length)
            return false;
        for (var i = argCount; i < parameters.Length; i++) {
            if (!parameters[i].IsOptional)
                return false;
        }
        return true;
    }

    private static bool ArgumentMatches(
        AnalysisContext context, IParameter parameter, ITypeDefinition argType, Node arg) =>
        ArgumentMatchesCore(context, parameter, argType, arg, allowConstantConversion: true);

    private static bool ArgumentMatchesCore(
        AnalysisContext context, IParameter parameter, ITypeDefinition argType, Node arg,
        bool allowConstantConversion) {
        var paramType = parameter.ParameterTypeDefinition;
        if (ReferenceEquals(paramType, argType) || paramType.IsAssignableFrom(argType, context.TypeSystem))
            return true;
        var shape = arg as Lambda
            ?? (StoredLambdaBinding.TryGet(context, arg, out var storedShape)
                ? storedShape!.Lambda
                : null);
        if (shape is not null && MethodInvocationSemanticResolver.AcceptsLambdaArgument(context, shape, paramType))
            return true;
        if (ConversionRules.Classify(context.TypeSystem, argType, paramType, explicitAllowed: false,
                allowConstantConversion ? ConversionRules.ConstantValueOf(context, arg) : null).Exists)
            return true;
        if (IsEnumType(context.TypeSystem, paramType) && argType.TryGetRuntimeType(out var enumArg) && enumArg == typeof(string))
            return true; // projected enums are string-valued consts (BuildEnumTypeDef)
        if (arg is Constant { Value: null })
            return AcceptsNull(paramType);
        if (NullableValueAccepts(paramType, argType))
            return true;
        if (CollectionsMatch(context.TypeSystem, paramType, argType))
            return true;
        return OptionalNullBoxMatches(context, parameter, paramType, argType, arg);
    }

    internal static bool AcceptsNull(ITypeDefinition type) {
        if (!type.TryGetRuntimeType(out var runtimeType))
            return true;
        if (!runtimeType.IsValueType)
            return true;
        return Nullable.GetUnderlyingType(runtimeType) is not null;
    }

    private static bool NullableValueAccepts(ITypeDefinition paramType, ITypeDefinition argType) {
        if (!paramType.TryGetRuntimeType(out var paramRuntime) || !argType.TryGetRuntimeType(out var argRuntime))
            return false;
        var underlying = Nullable.GetUnderlyingType(paramRuntime);
        return underlying is not null && (argRuntime == underlying || underlying.IsAssignableFrom(argRuntime));
    }

    private static bool CollectionsMatch(ITypeSystem system, ITypeDefinition paramType, ITypeDefinition argType) {
        var paramElement = ElementOf(system, paramType);
        var argElement = ElementOf(system, argType);
        if (paramElement is null || argElement is null)
            return false;
        if (ReferenceEquals(paramElement, argElement))
            return true;
        if (string.Equals(paramElement.FullName, argElement.FullName, StringComparison.Ordinal)
            && paramElement.GenericParameters.Count() == argElement.GenericParameters.Count())
            return true;
        // C# generic collections are invariant. Element assignability would
        // accept IList<Derived> for IList<Base>.
        return false;
    }

    private static ITypeDefinition? ElementOf(ITypeSystem system, ITypeDefinition type) {
        if (type is AstCollectionTypeDefinition collection)
            return collection.ElementType;
        if (type.TryGetRuntimeType(out var runtimeType) && runtimeType == typeof(string))
            return null;
        // byte[] is binary, not a collection (owner ruling 9); string was excluded above.
        if (ClrBuiltInRules.IsByteArray(type))
            return null;
        var element = system.ElementType(type);
        return element is not null && !IsUniversalObject(element) ? element : null;
    }

    private static bool IsUniversalObject(ITypeDefinition type) =>
        type.TryGetRuntimeType(out var runtimeType) && runtimeType == typeof(object);

    /// <summary>
    /// Optional AST reference params take a null-coalesce that resolves as object
    /// (dictionary fetch ?? null). The non-null branch must still be that parameter's type.
    /// </summary>
    private static bool OptionalNullBoxMatches(
        AnalysisContext context,
        IParameter parameter,
        ITypeDefinition paramType,
        ITypeDefinition argType,
        Node arg) {
        if (!parameter.IsOptional)
            return false;
        if (paramType is not (AstTypeDefinition or AstCollectionTypeDefinition))
            return false;
        if (!AcceptsNull(paramType))
            return false;
        if (!argType.TryGetRuntimeType(out var runtimeType) || runtimeType != typeof(object))
            return false;
        return arg is Conditional or Coalesce && NullBoxCarries(context, paramType, arg);
    }

    private static bool NullBoxCarries(AnalysisContext context, ITypeDefinition paramType, Node node) {
        switch (node) {
            case Constant { Value: null }:
                return true;
            case Constant:
                return false;
            case Coalesce coal:
                return NullBoxCarries(context, paramType, coal.LeftHandValue)
                    && NullBoxCarries(context, paramType, coal.RightHandValue);
            case Conditional cond:
                return NullBoxCarries(context, paramType, cond.IfTrue)
                    && NullBoxCarries(context, paramType, cond.IfFalse);
            case TypeCast cast:
                return CastMatches(context, paramType, cast);
            default:
                var resolved = context.GetResolvedType(node);
                if (resolved is null || IsUniversalObject(resolved))
                    return false;
                return ReferenceEquals(paramType, resolved) || paramType.IsAssignableFrom(resolved, context.TypeSystem);
        }
    }

    private static bool CastMatches(AnalysisContext context, ITypeDefinition paramType, TypeCast cast) {
        var target = cast.TargetTypeReference;
        while (target is OptionalTypeReference optional)
            target = optional.InnerType;
        if (context.GetResolvedType(target) is { } resolved
            && !IsUniversalObject(resolved)
            && (ReferenceEquals(paramType, resolved) || paramType.IsAssignableFrom(resolved, context.TypeSystem)))
            return true;
        if (target is NamedTypeReference named)
            return string.Equals(named.TypeName, paramType.Name, StringComparison.Ordinal)
                && (named.Namespace is null || string.Equals(named.Namespace, paramType.Namespace, StringComparison.Ordinal));
        return false;
    }

    private void CheckInvokeArity(AnalysisContext context, Invoke invoke, Lambda lambda, bool allowZeroArgsAsSetArgs) {
        int nParams = lambda.Parameters.Count;
        int nArgs = invoke.Arguments.Length;
        if (allowZeroArgsAsSetArgs && nArgs == 0)
            return;
        if (nArgs == nParams)
            return;
        Report(context, invoke,
            $"lambda has {nParams} parameter(s) but invoke has {nArgs} argument(s)");
    }

    private void CheckVariableAssign(AnalysisContext context, Variable variable, Assignment assignment) {
        var assignedValue = assignment.Value;
        while (assignedValue is NullForgiving { Operand: { } operand })
            assignedValue = operand;
        if (assignedValue is TypeCast typeCast
            && IsStoredLambda(context, typeCast.Operand, context.GetResolvedType(typeCast) ?? context.GetResolvedType(typeCast.TargetTypeReference))
            && TypedDelegateHasUnsupportedShape(context, typeCast)) {
            Report(context, assignment,
                $"cannot bind a stored lambda to typed delegate variable '{variable.Name}' whose parameter shape the VM cannot execute");
            return;
        }
        if (assignedValue is TypeCast untypedCast
            && IsTypedDelegateCast(context, untypedCast)
            && StoredLambdaOf(context, untypedCast.Operand, context.GetResolvedType(untypedCast) ?? context.GetResolvedType(untypedCast.TargetTypeReference)) is { } untypedLambda
            && UntypedLambdaBodyReadsParameterMember(context, untypedLambda)) {
            Report(context, assignment,
                $"cannot bind an untyped-parameter stored lambda to typed delegate variable '{variable.Name}' whose body reads a parameter member");
            return;
        }
        var binding = StoredLambdaBinding.BindingOf(context, variable);
        var isNullLiteral = assignment.Value is Constant { Value: null };
        var rhsType = isNullLiteral ? null : ClrTypeOf(context, assignment.Value);
        if (rhsType is { FullName: "System.Void" }) {
            Report(context, assignment,
                $"cannot assign void to variable '{variable.Name}'");
            return;
        }

        var prior = context.GetMetadata<VariableAssignedTypeMetadata>(binding);
        // A parameter's declared type is its prior, even on the first write. It is
        // not stored on the parameter so every write is checked against the signature.
        if (prior is null
            && binding is Parameter parameter
            && context.GetResolvedType(parameter)?.GetRuntimeType() is { } parameterType) {
            prior = new VariableAssignedTypeMetadata(parameterType);
        }

        // A null literal has no type; it is assignable to a reference or nullable prior.
        if (isNullLiteral) {
            if (prior?.ClrType is { } nullTarget
                && nullTarget.IsValueType
                && Nullable.GetUnderlyingType(nullTarget) is null) {
                Report(context, assignment,
                    $"cannot assign 'null' to variable '{variable.Name}' (incompatible with prior '{nullTarget.Name}')");
            }
            return;
        }

        if (rhsType is null) {
            if (prior is null)
                context.SetMetadata(binding, new VariableAssignedTypeMetadata(null));
            else
                Report(context, assignment,
                    $"cannot assign an unresolved value to variable '{variable.Name}' (incompatible with prior '{TypeLabel(prior.ClrType)}')");
            return;
        }

        if (prior is null) {
            context.SetMetadata(binding, new VariableAssignedTypeMetadata(rhsType));
            return;
        }

        var priorType = prior.ClrType;
        if (priorType is null) {
            Report(context, assignment,
                $"cannot assign '{rhsType.Name}' to variable '{variable.Name}' (incompatible with a prior write that has no resolved type)");
            return;
        }
        if (priorType == rhsType)
            return;

        var destDef = context.TypeSystem.ClrDefinitionOf(priorType);
        var srcDef = context.TypeSystem.ClrDefinitionOf(rhsType);
        var classification = destDef is not null && srcDef is not null
            ? ConversionRules.Classify(context.TypeSystem, srcDef, destDef, explicitAllowed: false,
                ConversionRules.ConstantValueOf(context, assignment.Value))
            : ConversionClassification.None;
        // An implicit native-integer conversion has no method: the tree states it as a cast, which the emitter executes
        // through the word type (a nuint widening to double or decimal is unsigned; a decimal store is a handle).
        if (classification.Kind is ConversionKind.NativeInteger) {
            var cast = new TypeCast(assignment.Value, new TypeDefinitionReference(destDef!));
            context.SetResolvedType(cast, destDef!);
            var stated = CopyReplacement(context, assignment, id => assignment with { Id = id, Value = cast });
            context.SetResolvedType(stated, destDef!);
            Replace(context, assignment, stated);
            return;
        }
        if (rhsType == priorType || classification.Exists) {
            if (destDef is not null && srcDef is not null)
                RewriteAssignmentConversion(context, assignment, destDef, srcDef);
            return;
        }

        Report(context, assignment,
            $"cannot assign '{rhsType.Name}' to variable '{variable.Name}' (incompatible with prior '{priorType.Name}')");
    }

    private static bool IsStoredLambda(AnalysisContext context, Node value, ITypeDefinition? targetType) =>
        StoredLambdaOf(context, value, targetType) is not null;

    private static Lambda? StoredLambdaOf(AnalysisContext context, Node value, ITypeDefinition? targetType) {
        value = StoredLambdaBinding.Unwrap(context, value, targetType);
        if (value is Lambda lambda)
            return lambda;
        return StoredLambdaBinding.TryGet(context, value, out var stored) ? stored?.Lambda : null;
    }

    private static bool IsTypedDelegateCast(AnalysisContext context, TypeCast typeCast) {
        var target = context.GetResolvedType(typeCast) ?? context.GetResolvedType(typeCast.TargetTypeReference);
        return target is not null
            && target.Methods.Any(static method => string.Equals(method.Name, "Invoke", StringComparison.Ordinal));
    }

    /// <summary>True when the typed delegate cast places a modeled class in a delegate parameter position, or a
    /// returned delegate's parameter position: the CLR delegate erases over object and the runtime cast fails closed.</summary>
    private static bool TypedDelegateHasUnsupportedShape(AnalysisContext context, TypeCast typeCast) {
        if (typeCast.TargetTypeReference is not NamedTypeReference { TypeArguments: { Count: > 0 } arguments })
            return false;
        var target = context.GetResolvedType(typeCast) ?? context.GetResolvedType(typeCast.TargetTypeReference);
        var invoke = target?.Methods.FirstOrDefault(static method => string.Equals(method.Name, "Invoke", StringComparison.Ordinal));
        if (invoke is null)
            return false;
        var inputCount = Math.Min(invoke.Parameters.Count(), arguments.Count);
        for (var i = 0; i < inputCount; i++) {
            if (ContainsModeledParameterShape(context, arguments[i]))
                return true;
        }
        for (var i = inputCount; i < arguments.Count; i++) {
            if (ReturnedDelegateHasModeledParameter(context, arguments[i]))
                return true;
        }
        return false;
    }

    private static bool ReturnedDelegateHasModeledParameter(AnalysisContext context, Node typeNode) {
        var resolved = ResolveTypeNode(context, typeNode);
        if (!IsDelegateDefinition(resolved) || typeNode is not NamedTypeReference { TypeArguments: { Count: > 0 } arguments })
            return false;
        var invoke = resolved!.Methods.FirstOrDefault(static method => string.Equals(method.Name, "Invoke", StringComparison.Ordinal));
        if (invoke is null)
            return false;
        var inputCount = Math.Min(invoke.Parameters.Count(), arguments.Count);
        for (var i = 0; i < inputCount; i++) {
            if (ContainsModeledParameterShape(context, arguments[i]))
                return true;
        }
        for (var i = inputCount; i < arguments.Count; i++) {
            if (ReturnedDelegateHasModeledParameter(context, arguments[i]))
                return true;
        }
        return false;
    }

    private static bool ContainsModeledParameterShape(AnalysisContext context, Node typeNode) =>
        IsModeledParameterType(ResolveTypeNode(context, typeNode));

    private static bool IsModeledParameterType(ITypeDefinition? definition) =>
        definition is AstTypeDefinition
        || (definition is AstCollectionTypeDefinition collection && IsModeledParameterType(collection.ElementType));

    private static ITypeDefinition? ResolveTypeNode(AnalysisContext context, Node typeNode) {
        try {
            return context.GetResolvedType(typeNode)
                ?? AstTypeReferenceResolver.TryResolve(typeNode, context.Layer, context.TypeSystem);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) {
            return null;
        }
    }

    private void CheckStoredDelegateInvoke(AnalysisContext context, Invoke invoke, Node located) {
        var delegateNode = StoredLambdaBinding.Unwrap(context, invoke.Delegate, null);
        if (delegateNode is not (Variable or Parameter))
            return;
        var accepted = false;
        if (delegateNode is Variable variableUse) {
            var binding = StoredLambdaBinding.BindingOf(context, variableUse);
            var targetType = context.GetResolvedType(variableUse)
                ?? (binding is Variable ? context.GetResolvedType(binding) : null);
            if (binding is Variable targetBinding && targetType is not null && IsDelegateDefinition(targetType)) {
                var writes = EvaluateStoredDelegateWrites(
                    context, targetBinding, targetType,
                    new HashSet<Node>(ReferenceEqualityComparer.Instance) { targetBinding });
                if (writes.Exists) {
                    if (!writes.Allowed) {
                        if (HasRefusedStoredDelegateSource(context, targetBinding)) {
                            accepted = true;
                            context.SetMetadata(invoke, StoredDelegateInvokeAcceptedMetadata.Instance);
                        }
                        else {
                            context.SetMetadata(invoke, StoredDelegateInvokeRefusedMetadata.Instance);
                            if (!context.Diagnostics.Any(d => d.Code == DiagnosticCode && ReferenceEquals(d.Node, located)))
                                Report(context, located,
                                    "cannot invoke a stored delegate variable whose writes are not all stored-lambda values");
                            return;
                        }
                    }
                    else if (writes.HasLambda) {
                        accepted = true;
                        context.SetMetadata(invoke, StoredDelegateInvokeAcceptedMetadata.Instance);
                    }
                }
            }
        }
        if (!accepted && !StoredLambdaBinding.TryGet(context, delegateNode, out _))
            return;
        var delegateType = context.GetResolvedType(delegateNode)
            ?? context.GetResolvedType(StoredLambdaBinding.BindingOf(context, delegateNode));
        var parameters = delegateType?.Methods
            .FirstOrDefault(static method => string.Equals(method.Name, "Invoke", StringComparison.Ordinal))
            ?.Parameters.ToArray();
        if (parameters is null)
            return;
        for (var i = 0; i < invoke.Arguments.Length && i < parameters.Length; i++) {
            if (StoredLambdaBinding.Unwrap(context, invoke.Arguments[i], parameters[i].ParameterTypeDefinition) is Lambda lambda
                && IsDelegateDefinition(parameters[i].ParameterTypeDefinition)
                && UntypedLambdaBodyReadsParameterMember(context, lambda)) {
                Report(context, located,
                    "cannot invoke a typed stored delegate with an untyped lambda for its delegate parameter");
                return;
            }
        }
    }

    private readonly record struct StoredDelegateWriteEvaluation(bool Exists, bool Allowed, bool HasLambda);

    private static bool HasRefusedStoredDelegateSource(AnalysisContext context, Variable targetBinding) {
        var refused = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        foreach (var diagnostic in context.Diagnostics) {
            if (diagnostic.Severity == DiagnosticSeverity.Error
                && diagnostic.Code == DiagnosticCode
                && diagnostic.Node is Assignment { Destination: Variable destination })
                refused.Add(StoredLambdaBinding.BindingOf(context, destination));
        }
        if (refused.Count == 0)
            return false;
        if (refused.Contains(targetBinding))
            return true;
        var root = context.GetMetadata<AnalysisRootMetadata>(default)?.Root;
        if (root is null)
            return false;
        var writes = new List<Node>();
        CollectVariableWrites(context, root, targetBinding, writes);
        return writes.Any(write => ReferencesRefusedBinding(context, write, refused));
    }

    private static bool ReferencesRefusedBinding(AnalysisContext context, Node node, HashSet<Node> refused) {
        if (node is Variable variable
            && refused.Contains(StoredLambdaBinding.BindingOf(context, variable)))
            return true;
        foreach (var child in node.Children) {
            if (child is not null && ReferencesRefusedBinding(context, child, refused))
                return true;
        }
        return false;
    }

    private static StoredDelegateWriteEvaluation EvaluateStoredDelegateWrites(
        AnalysisContext context, Variable binding, ITypeDefinition targetType, HashSet<Node> visiting) {
        var root = context.GetMetadata<AnalysisRootMetadata>(default)?.Root;
        if (root is null)
            return default;
        var writes = new List<Node>();
        CollectVariableWrites(context, root, binding, writes);
        if (writes.Count == 0)
            return default;
        var allowed = true;
        var hasLambda = false;
        foreach (var value in writes) {
            if (!IsAllowedDelegateWrite(context, value, targetType, visiting, out var writeHasLambda))
                allowed = false;
            hasLambda |= writeHasLambda;
        }
        return new StoredDelegateWriteEvaluation(true, allowed, hasLambda);
    }

    private static void CollectVariableWrites(
        AnalysisContext context, Node node, Variable binding, List<Node> writes) {
        if (node is Assignment assignment
            && assignment.Destination is Variable destination
            && ReferenceEquals(StoredLambdaBinding.BindingOf(context, destination), binding)) {
            writes.Add(assignment.Value);
        }
        foreach (var child in node.Children) {
            if (child is not null)
                CollectVariableWrites(context, child, binding, writes);
        }
    }

    private static bool IsAllowedDelegateWrite(
        AnalysisContext context, Node value, ITypeDefinition targetType, HashSet<Node> visiting, out bool hasLambda) {
        hasLambda = false;
        value = StoredLambdaBinding.Unwrap(context, value, targetType);
        switch (value) {
            case Lambda:
                hasLambda = true;
                return true;
            case Constant { Value: null }:
            case Default:
                return true;
            case Invoke produced when StoredLambdaBinding.TryGet(context, produced, out var producedLambda)
                && producedLambda is not null:
                var producedType = context.GetResolvedType(produced);
                if (producedType is null || !TypeDefinitionExtensions.IsSameType(targetType, producedType))
                    return false;
                hasLambda = true;
                return true;
            case Variable sourceUse:
                var sourceBinding = StoredLambdaBinding.BindingOf(context, sourceUse);
                if (sourceBinding is not Variable source)
                    return false;
                var sourceType = context.GetResolvedType(source) ?? context.GetResolvedType(sourceUse);
                if (sourceType is null || !TypeDefinitionExtensions.IsSameType(targetType, sourceType))
                    return false;
                if (!visiting.Add(source))
                    return true;
                try {
                    var result = EvaluateStoredDelegateWrites(context, source, targetType, visiting);
                    if (!result.Exists || !result.Allowed || !result.HasLambda)
                        return false;
                    hasLambda = true;
                    return true;
                }
                finally {
                    visiting.Remove(source);
                }
            default:
                return false;
        }
    }


    private static bool UntypedLambdaBodyReadsParameterMember(AnalysisContext context, Lambda lambda) {
        var untyped = lambda.Parameters.Where(static parameter => parameter.TypeReference is null).ToArray();
        return untyped.Length > 0 && ContainsMemberOfParameter(context, lambda.Body, untyped);
    }

    private static bool ContainsMemberOfParameter(AnalysisContext context, Node node, Parameter[] parameters) {
        if (node is Member member && ParameterOfUse(context, member.Value) is { } parameter
            && parameters.Any(candidate => ReferenceEquals(candidate, parameter)))
            return true;
        foreach (var child in node.Children) {
            if (child is not null && ContainsMemberOfParameter(context, child, parameters))
                return true;
        }
        return false;
    }

    private static Parameter? ParameterOfUse(AnalysisContext context, Node value) {
        value = StoredLambdaBinding.Unwrap(context, value, null);
        Node? bound = value switch {
            Variable => StoredLambdaBinding.BindingOf(context, value),
            Parameter parameter => parameter,
            _ => null
        };
        if (bound is not Parameter declared)
            return null;
        return context.GetMetadata<ParameterBindingMetadata>(declared)?.Declaration ?? declared;
    }

    private static bool IsDelegateDefinition(ITypeDefinition? definition) =>
        StoredLambdaBinding.IsDelegateType(definition);

    private static string TypeLabel(Type? type) => type?.Name ?? "unknown";

    private void CheckAssign(AnalysisContext context, Assignment assignment, Member destination) {
        var target = ClrTypeOf(context, destination);
        var rhs = ClrTypeOf(context, assignment.Value);
        var destDef = context.GetResolvedMember(destination)?.MemberTypeDefinition
            ?? (target is null ? null : context.TypeSystem.ClrDefinitionOf(target));
        var srcDef = context.GetResolvedType(context.GetEffectiveNode(assignment.Value))
            ?? (rhs is null ? null : context.TypeSystem.ClrDefinitionOf(rhs));
        if (assignment.IsCompound) {
            var conversion = CompoundAssignmentConversion.Classify(assignment, context, context.TypeSystem);
            // An unresolved operand or operator result already named by an earlier pass
            // keeps that error alone; the compound refusal repeats only when nothing else covers it.
            if (destDef is not null
                && (conversion is CompoundConversionKind.None
                    || (conversion is CompoundConversionKind.Unresolved
                        && !HasExistingError(context, assignment.Value))))
                Report(context, assignment,
                    $"compound assignment cannot convert the operator result to '{destination.MemberName}'");
            return;
        }
        if (destDef is null || srcDef is null) return;
        if (assignment.Value is Constant { Value: null } && AcceptsNull(destDef))
            return;
        if (destDef.IsAssignableFrom(srcDef, context.TypeSystem)) {
            RewriteAssignmentConversion(context, assignment, destDef, srcDef);
            return;
        }
        var constant = ConversionRules.ConstantValueOf(context, assignment.Value);
        var classification = ConversionRules.Classify(context.TypeSystem, srcDef, destDef, explicitAllowed: false, constant);
        if (classification.Exists) {
            RewriteAssignmentConversion(context, assignment, destDef, srcDef);
            return;
        }
        if (constant is int or long) {
            Report(context, assignment,
                $"cannot assign '{rhs?.Name ?? srcDef.Name}' to '{destination.MemberName}' (type '{target?.Name ?? destDef.Name}')");
            return;
        }
        if (IsIntegralShape(ShapeOf(context.TypeSystem, srcDef))
            && IsIntegralShape(ShapeOf(context.TypeSystem, destDef))) {
            Report(context, assignment,
                $"cannot assign '{rhs?.Name ?? srcDef.Name}' to '{destination.MemberName}' (type '{target?.Name ?? destDef.Name}')");
            return;
        }
        if (target is null || rhs is null) return;
        var clrDest = context.TypeSystem.ClrDefinitionOf(target);
        var clrSrc = context.TypeSystem.ClrDefinitionOf(rhs);
        if (clrDest is null || clrSrc is null) return;
        var tc = CategoryOf(context.TypeSystem, clrDest);
        var rc = CategoryOf(context.TypeSystem, clrSrc);
        if (tc is Cat.Unknown or Cat.Null || rc is Cat.Unknown or Cat.Null) return;
        if (tc is Cat.Enum && rc is Cat.Text) return;
        if (!AssignCategoryRule(context.TypeSystem, tc, clrDest, rc, clrSrc))
            Report(context, assignment,
                $"cannot assign '{rhs.Name}' to '{destination.MemberName}' (type '{target.Name}')");
    }

    private static bool IsIntegralShape(PrimitiveShape? shape) => shape is
        PrimitiveShape.Character or PrimitiveShape.SByte or PrimitiveShape.Byte
        or PrimitiveShape.Int16 or PrimitiveShape.UInt16 or PrimitiveShape.Int32 or PrimitiveShape.UInt32
        or PrimitiveShape.Int64 or PrimitiveShape.UInt64;

    private static object? ConstantPromotionValue(AnalysisContext context, Node node) =>
        ConstantFoldingPass.EvaluateConstant(context, node);

    private static bool HasExistingError(AnalysisContext context, Node node) {
        foreach (var diagnostic in context.Diagnostics) {
            if (diagnostic.Severity == DiagnosticSeverity.Error && IsWithin(node, diagnostic.Node))
                return true;
        }
        return false;
    }

    private static bool IsWithin(Node root, Node candidate) {
        if (ReferenceEquals(root, candidate))
            return true;
        foreach (var child in root.Children) {
            if (child is not null && IsWithin(child, candidate))
                return true;
        }
        return false;
    }

    private void CheckTypeCast(AnalysisContext context, TypeCast typeCast) {
        var source = ClrTypeOf(context, typeCast.Operand);
        var dest = ClrTypeOf(context, typeCast);
        var destDef = context.GetResolvedType(typeCast.TargetTypeReference)
                    ?? context.GetResolvedType(typeCast)
                    ?? (dest is not null ? context.TypeSystem.ClrDefinitionOf(dest) : null);
        var srcDef = context.GetResolvedType(typeCast.Operand)
            ?? (source is not null ? context.TypeSystem.ClrDefinitionOf(source) : null);
        if (srcDef is null || destDef is null)
            return;
        var classification = ConversionRules.Classify(context.TypeSystem, srcDef, destDef, explicitAllowed: true,
            ConversionRules.ConstantValueOf(context, typeCast.Operand));
        switch (classification.Kind) {
            case ConversionKind.None:
                // Preserve the category table's acceptance of a definition it cannot categorize (a synthetic
                // collection, an array, a foreign or host type); the value emitter still fails closed on a pair it
                // cannot execute.
                var sourceCategory = CategoryOf(context.TypeSystem, srcDef);
                var targetCategory = CategoryOf(context.TypeSystem, destDef);
                if (sourceCategory is Cat.Unknown or Cat.Null || targetCategory is Cat.Unknown or Cat.Null)
                    return;
                Report(context, typeCast,
                    $"cannot convert '{srcDef.Name}' to '{destDef.Name}'");
                return;
            case ConversionKind.Declared:
                // Only a direct declared conversion is stated as its member call; a lifted or unwrapped one keeps its
                // cast so the value emitter preserves absence and C# rounding/checked semantics.
                if (classification.Method is not null
                    && RewriteOperatorConversion(context, typeCast, typeCast.Operand, destDef, srcDef, implicitOnly: false))
                    return;
                Report(context, typeCast,
                    $"cannot convert '{srcDef.Name}' to '{destDef.Name}'");
                return;
            case ConversionKind.Identity:
            case ConversionKind.ReferenceOrBoxing:
            case ConversionKind.ExplicitReference:
            case ConversionKind.NullableLift:
            case ConversionKind.NullableUnwrap:
            case ConversionKind.NullableLifted:
            case ConversionKind.Numeric:
            case ConversionKind.NativeInteger:
            case ConversionKind.EnumNumeric:
                // Left as a TypeCast: the value emitter executes the conversion the table classified.
                return;
        }
    }

    private void RewriteInvokeArgumentConversions(AnalysisContext context, Invoke invoke) {
        var method = context.GetResolvedMember(invoke) as ITypeMethod;
        ITypeDefinition?[]? parameterTypes;
        if (method is not null) {
            parameterTypes = method.Parameters.Select(parameter => (ITypeDefinition?)parameter.ParameterTypeDefinition).ToArray();
        }
        else {
            var lambda = invoke.Delegate as Lambda;
            if (lambda is null && StoredLambdaBinding.TryGet(context, invoke.Delegate, out var stored))
                lambda = stored?.Lambda;
            if (lambda is null)
                return;
            parameterTypes = lambda.Parameters.Select(parameter => context.GetResolvedType(parameter)
                ?? (parameter.TypeReference is { } typeReference ? context.GetResolvedType(typeReference) : null)).ToArray();
        }
        if (parameterTypes.Length == 0 || invoke.Arguments.Length == 0)
            return;
        var newArgs = new Node[invoke.Arguments.Length];
        var changed = false;
        for (var i = 0; i < invoke.Arguments.Length; i++) {
            var arg = invoke.Arguments[i];
            newArgs[i] = arg;
            if (i >= parameterTypes.Length)
                continue;
            var destDef = parameterTypes[i];
            var srcDef = context.GetResolvedType(arg)
                ?? (ClrTypeOf(context, arg) is { } clr
                    ? context.TypeSystem.ClrDefinitionOf(clr)
                    : null);
            if (destDef is null || srcDef is null)
                continue;
            if (arg is Constant { Value: null }) {
                if (!AcceptsNull(destDef) && method is null)
                    Report(context, arg, $"cannot convert argument of type '{srcDef.Name}' to parameter type '{destDef.Name}'");
                continue;
            }
            if (!ConversionRules.Classify(context.TypeSystem, srcDef, destDef, explicitAllowed: false,
                    ConversionRules.ConstantValueOf(context, arg)).Exists) {
                if (method is null && arg is not Lambda && !StoredLambdaBinding.TryGet(context, arg, out _))
                    Report(context, arg, $"cannot convert argument of type '{srcDef.Name}' to parameter type '{destDef.Name}'");
                continue;
            }
            if (!destDef.IsAssignableFrom(srcDef, context.TypeSystem)
                || TryConversionInvoke(context, arg, destDef, srcDef, implicitOnly: true) is not { } converted)
                continue;
            newArgs[i] = converted;
            changed = true;
        }
        if (!changed)
            return;
        var rewritten = CopyReplacement(context, invoke, id => invoke with { Id = id, Arguments = newArgs });
        if (method is not null)
            context.SetResolvedMember(rewritten, method);
        else if (context.GetResolvedType(invoke) is { } resolvedType)
            context.SetResolvedType(rewritten, resolvedType);
        Replace(context, invoke, rewritten);
    }

    private static void RewriteAssignmentConversion(
        AnalysisContext context,
        Assignment assignment,
        ITypeDefinition destDef,
        ITypeDefinition srcDef) {
        if (TryConversionInvoke(context, assignment.Value, destDef, srcDef, implicitOnly: true) is not { } converted)
            return;
        var rewritten = CopyReplacement(context, assignment, id => assignment with { Id = id, Value = converted });
        context.SetResolvedType(rewritten, destDef);
        Replace(context, assignment, rewritten);
    }

    private void CheckReturn(AnalysisContext context, Return ret) {
        if (ret.Value is null or Constant { Value: null }
            || context.GetMetadata<TypeAndMemberResolver.ReturnSlotMetadata>(ret) is not { } slot
            || context.GetResolvedType(ret.Value) is not { } source)
            return;
        var classification = ConversionRules.Classify(context.TypeSystem, source, slot.Type, explicitAllowed: false,
            ConversionRules.ConstantValueOf(context, ret.Value));
        if (classification.Method is null
            || TryConversionInvoke(context, ret.Value, slot.Type, source, implicitOnly: true) is not { } converted)
            return;
        var rewritten = CopyReplacement(context, ret, id => ret with { Id = id, Value = converted });
        context.SetResolvedType(rewritten, slot.Type);
        Replace(context, ret, rewritten);
    }

    private static bool RewriteOperatorConversion(
        AnalysisContext context,
        Node original,
        Node value,
        ITypeDefinition destDef,
        ITypeDefinition srcDef,
        bool implicitOnly) {
        if (TryConversionInvoke(context, value, destDef, srcDef, implicitOnly) is not { } converted)
            return false;
        Replace(context, original, converted);
        return true;
    }

    private static Invoke? TryConversionInvoke(
        AnalysisContext context,
        Node value,
        ITypeDefinition destDef,
        ITypeDefinition srcDef,
        bool implicitOnly) {
        if (context.TypeSystem.IsAssignableWithoutConversion(destDef, srcDef))
            return null;
        // A conversion with no method is applied by the platform: no node states it, so none is added here.
        if (context.TypeSystem.Conversion(srcDef, destDef) is not { Method: { } method } conversion)
            return null;
        if (implicitOnly && conversion.Kind is not ConversionOperatorKind.Implicit)
            return null;
        var extras = method.Parameters.ToArray();
        Invoke invoke;
        if (method.IsStatic) {
            if (extras.Length != 1)
                return null;
            var typeRef = TypeRef(method.DeclaringTypeDefinition);
            var member = new Member(typeRef, method.Name);
            invoke = new Invoke(member, value);
            StampConversion(context, typeRef, member, invoke, method);
        }
        else {
            if (extras.Length != 0)
                return null;
            var member = new Member(value, method.Name);
            invoke = new Invoke(member);
            StampConversion(context, value, member, invoke, method);
        }
        return invoke;
    }

    private static bool RewriteStringConcat(
        AnalysisContext context, Node parent, Node left, Node right) {
        var stringDef = context.TypeSystem.ClrDefinitionOf(typeof(string));
        if (stringDef is null)
            return false;
        var parts = new List<Node>();
        CollectStringConcatParts(context, left, parts);
        CollectStringConcatParts(context, right, parts);
        if (parts.Count < 2)
            return false;
        ITypeMethod? method;
        var allStrings = parts.All(p => ClrTypeOf(context, p) == typeof(string));
        if (!allStrings && parts.All(p => p is Constant)) {
            // Literal parts fold to one string constant (cheaper than a runtime call).
            var text = "";
            foreach (var p in parts)
                text += Convert.ToString(((Constant)p).Value, CultureInfo.InvariantCulture);
            Replace(context, parent, new Constant(text));
            return true;
        }

        if (parts.Count <= 4) {
            // All-string chains use the string overloads; any other part selects the object
            // overloads (string boxes to object too, so `"a" + r + "b"` finds Concat(object, object, object)).
            var objectDef = context.TypeSystem.ClrDefinitionOf(typeof(object)) ?? stringDef;
            var argTypes = parts
                .Select(_ => allStrings ? stringDef : objectDef)
                .ToArray();
            method = stringDef.FindMatchingMethodOverloads("Concat", argTypes, context.TypeSystem).FirstOrDefault();
        }
        else {
            method = FindConcatEnumerable(stringDef, allStrings ? typeof(string) : typeof(object));
        }
        method ??= FindConcatEnumerable(stringDef, allStrings ? typeof(string) : typeof(object));
        if (method is null)
            return false;
        var invoke = StampStaticInvoke(context, method, [.. parts]);
        Replace(context, parent, invoke);
        return true;
    }

    private static bool IsAllowedStringChainOperand(AnalysisContext context, Node node) {
        var effective = context.GetEffectiveNode(node);
        if (effective is Add add)
            return IsAllowedStringChainOperand(context, add.LeftHandValue)
                && IsAllowedStringChainOperand(context, add.RightHandValue);
        if (effective is Constant { Value: null })
            return true;
        return OperandDefinition(context, node) is not null;
    }

    private static bool IsStringConcatenationOperand(AnalysisContext context, Node node) {
        var effective = context.GetEffectiveNode(node);
        if (IsStringConcatInvoke(context.TypeSystem, effective))
            return true;
        if (effective is Add add)
            return IsStringConcatenationOperand(context, add.LeftHandValue)
                || IsStringConcatenationOperand(context, add.RightHandValue);
        if (effective is Constant { Value: null })
            return false;
        return OperandDefinition(context, node) is { } definition && IsString(context.TypeSystem, definition);
    }

    private static void CollectStringConcatParts(AnalysisContext context, Node node, List<Node> parts) {
        var effective = context.GetNodeReplacement(node) ?? node;
        if (IsStringConcatInvoke(context.TypeSystem, effective) && effective is Invoke concat) {
            foreach (var arg in concat.Arguments)
                CollectStringConcatParts(context, arg, parts);
            return;
        }
        if (effective is Add add
            && ClrTypeOf(context, add.LeftHandValue) is { } lt
            && ClrTypeOf(context, add.RightHandValue) is { } rt
            && (lt == typeof(string) || rt == typeof(string))) {
            CollectStringConcatParts(context, add.LeftHandValue, parts);
            CollectStringConcatParts(context, add.RightHandValue, parts);
            return;
        }
        // Prefer the folded replacement (e.g. `1 + 2` -> Constant(3)) so a literal chain
        // whose part is a folded add still counts as a constant.
        parts.Add(effective);
    }

    private static bool IsStringConcatInvoke(ITypeSystem system, Node node) =>
        node is Invoke { Delegate: Member { MemberName: "Concat", Value: var receiver } }
        && IsStringType(system, receiver);

    /// <summary>True when a type node states the string primitive: by the shared vocabulary or by a definition.</summary>
    private static bool IsStringType(ITypeSystem system, Node? node) => node switch {
        TypeDefinitionReference stated => IsString(system, stated.TypeDefinition),
        _ => false
    };

    private static ITypeMethod? FindConcatEnumerable(ITypeDefinition stringDef, Type elementType) {
        var arrayType = elementType.MakeArrayType();
        var enumerableType = typeof(IEnumerable<>).MakeGenericType(elementType);
        ITypeMethod? enumerable = null;
        foreach (var method in stringDef.Methods) {
            if (!method.IsStatic || !string.Equals(method.Name, "Concat", StringComparison.Ordinal))
                continue;
            var parameters = method.Parameters.ToArray();
            if (parameters.Length != 1)
                continue;
            var paramType = parameters[0].ParameterTypeDefinition.GetRuntimeType();
            if (paramType == arrayType)
                return method;
            if (paramType == enumerableType)
                enumerable = method;
        }
        return enumerable;
    }

    /// <summary>
    /// Rewrites decimal arithmetic to the named member decimal declares (<c>Decimal.Add</c> for <c>op_Addition</c>), each
    /// operand converted to the operator's parameter as the provider states: identity or an intrinsic conversion inserts
    /// nothing, a declared conversion inserts its <c>op_Implicit</c> call.
    /// </summary>
    private static bool RewriteDecimalOperator(
        AnalysisContext context, Node parent, Node left, Node right, OperatorKind kind, ITypeOperator resolution) {
        var decimalDef = resolution.DeclaringTypeDefinition;
        var name = kind switch {
            OperatorKind.Add => "Add",
            OperatorKind.Subtract => "Subtract",
            OperatorKind.Multiply => "Multiply",
            OperatorKind.Divide => "Divide",
            OperatorKind.Modulo => "Remainder",
            _ => null
        };
        var parameters = resolution.Parameters.ToArray();
        if (name is null || parameters.Length != 2)
            return false;
        var leftArg = ConvertOperand(context, left, parameters[0].ParameterTypeDefinition) ?? left;
        var rightArg = ConvertOperand(context, right, parameters[1].ParameterTypeDefinition) ?? right;
        var method = decimalDef.FindMatchingMethodOverloads(name, [decimalDef, decimalDef], context.TypeSystem).FirstOrDefault();
        if (method is null)
            return false;
        var invoke = StampStaticInvoke(context, method, leftArg, rightArg);
        Replace(context, parent, invoke);
        return true;
    }

    /// <summary>The operand converted to <paramref name="parameter"/> as the provider states, or null when it states no implicit conversion.</summary>
    private static Node? ConvertOperand(AnalysisContext context, Node operand, ITypeDefinition parameter) {
        var source = context.GetResolvedType(operand)
            ?? (ClrTypeOf(context, operand) is { } clr
                ? context.TypeSystem.ClrDefinitionOf(clr)
                : null);
        if (source is null)
            return null;
        if (TypeDefinitionExtensions.IsSameType(parameter, source))
            return operand;
        if (context.TypeSystem.Conversion(source, parameter) is not { Kind: ConversionOperatorKind.Implicit } conversion)
            return null;
        return conversion.Method is null
            ? operand
            : TryConversionInvoke(context, operand, parameter, source, implicitOnly: true);
    }

    private static bool RewriteDateOffset(
        AnalysisContext context, Node parent, Node date, Node offset, bool negate) {
        var dateDef = context.GetResolvedType(date)
            ?? (ClrTypeOf(context, date) is { } clr
                ? context.TypeSystem.ClrDefinitionOf(clr)
                : null);
        if (dateDef is null)
            return false;
        var method = dateDef.Methods.FirstOrDefault(m =>
            string.Equals(m.Name, "AddDays", StringComparison.Ordinal)
            && m.Parameters.Count() == 1);
        if (method is null)
            return false;
        var paramType = method.Parameters.First().ParameterTypeDefinition;
        Node amount = offset;
        if (negate) {
            amount = new UnaryMinus(offset);
            var offsetType = context.GetResolvedType(offset)
                ?? (ClrTypeOf(context, offset) is { } ot
                    ? context.TypeSystem.ClrDefinitionOf(ot)
                    : null);
            if (offsetType is not null)
                context.SetResolvedType(amount, offsetType);
        }
        var coerced = CoerceTo(context, amount, paramType) ?? amount;
        var member = new Member(date, method.Name);
        var invoke = new Invoke(member, coerced);
        StampConversion(context, date, member, invoke, method);
        Replace(context, parent, invoke);
        return true;
    }

    /// <summary>Builds a replacement node under a fresh NodeId and copies the original node's identity and
    /// binding metadata through an explicit allow-list; pass-computed subtree summaries (such as
    /// <see cref="SideEffectMetadata"/>) and <c>NodeReplacementMetadata</c> are never copied.</summary>
    private static T CopyReplacement<T>(AnalysisContext context, Node original, Func<NodeId, T> build)
        where T : Node {
        var replacement = build(NodeId.NewId());
        foreach (var metadata in context.Metadata.GetAll(original)) {
            switch (metadata) {
                case TypeAndMemberResolver.ReturnSlotMetadata returnSlot:
                    context.SetMetadata(replacement, returnSlot);
                    break;
                case ParamsExpansionMetadata paramsExpansion:
                    context.SetMetadata(replacement, paramsExpansion);
                    break;
                case AssignmentValueUsedMetadata assignmentValueUsed:
                    context.SetMetadata(replacement, assignmentValueUsed);
                    break;
                case ElisionMetadata elision:
                    context.SetMetadata(replacement, elision);
                    break;
                case StoredLambdaMetadata storedLambda:
                    context.SetMetadata(replacement, storedLambda);
                    break;
            }
        }
        return replacement;
    }

    private static void Replace(AnalysisContext context, Node original, Node replacement) {
        context.SetNodeReplacement(original, replacement);
        if (context.GetResolvedType(replacement) is { } resolved)
            context.SetResolvedType(original, resolved);
    }

    /// <summary>The Date-offset fence's amount conversion; its <c>Convert.To*</c> fallback is a private conversion rule. Removed by T-10.</summary>
    private static Node? CoerceTo(AnalysisContext context, Node value, ITypeDefinition destDef) {
        var srcDef = context.GetResolvedType(value)
            ?? (ClrTypeOf(context, value) is { } clr
                ? context.TypeSystem.ClrDefinitionOf(clr)
                : null);
        if (srcDef is null)
            return null;
        if (context.TypeSystem.IsAssignableWithoutConversion(destDef, srcDef))
            return value;
        if (TryConversionInvoke(context, value, destDef, srcDef, implicitOnly: true) is { } conv)
            return conv;
        if (ClrConvertMethods.NameOf(destDef) is { } name) {
            var convertDef = context.TypeSystem.Resolve("System.Convert");
            var method = convertDef?.FindMatchingMethodOverloads(name, [srcDef], context.TypeSystem).FirstOrDefault();
            if (method is not null)
                return StampStaticInvoke(context, method, value);
        }
        return destDef.IsAssignableFrom(srcDef, context.TypeSystem) ? value : null;
    }

    private static Invoke StampStaticInvoke(AnalysisContext context, ITypeMethod method, params Node[] args) {
        var typeRef = TypeRef(method.DeclaringTypeDefinition);
        var member = new Member(typeRef, method.Name);
        var invoke = new Invoke(member, args);
        StampConversion(context, typeRef, member, invoke, method);
        return invoke;
    }

    private static Node TypeRef(ITypeDefinition def) => new TypeDefinitionReference(def);

    private static void StampConversion(
        AnalysisContext context,
        Node typeOrInstance,
        Member member,
        Invoke invoke,
        ITypeMethod method) {
        context.SetResolvedType(typeOrInstance, method.DeclaringTypeDefinition);
        context.SetResolvedMember(member, method);
        context.SetResolvedMember(invoke, method);
    }

    private void Report(AnalysisContext context, Node node, string message) =>
        context.ReportError(node, message, DiagnosticCode);

    internal enum Cat { Text, Number, Boolean, Date, Enum, Guid, Null, Unknown }

    /// <summary>The definition a node's type resolves to, or null. Constants resolve through their value's type.</summary>
    private static ITypeDefinition? DefinitionOf(AnalysisContext context, Node node) {
        var effective = context.GetNodeReplacement(node) ?? node;
        return context.GetResolvedType(effective)
            ?? (effective is Constant { Value: not null } constant
                ? context.TypeSystem.ClrDefinitionOf(constant.Value.GetType())
                : null);
    }

    private static Type? ClrTypeOf(AnalysisContext context, Node node) {
        var effective = context.GetNodeReplacement(node) ?? node;
        return context.GetResolvedType(effective)?.GetRuntimeType()
            ?? (effective is Constant { Value: not null } constant
                ? constant.Value.GetType()
                : null);
    }

    /// <summary>
    /// The category a definition belongs to, asked of the target's C# rule (simple types, enums), the target's word
    /// <c>string</c>, and the CLR host's own calendar and Guid definitions (#998 T6b), through
    /// <see cref="ITypeSystem.NullableOf"/>; never what the definition answers about itself. A type that is none of
    /// them, or any type under a target with no C# rule, is <see cref="Cat.Unknown"/>.
    /// </summary>
    internal static Cat CategoryOf(ITypeSystem system, ITypeDefinition definition) {
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(definition);
        var underlying = system.NullableOf(definition) ?? definition;
        if (ShapeRules(system) is null) return Cat.Unknown;
        var simple = ShapeOf(system, underlying);
        if (simple is PrimitiveShape.Boolean) return Cat.Boolean;
        if (simple is PrimitiveShape.Character || IsString(system, underlying)) return Cat.Text;
        if (ClrBuiltInRules.IsCalendarType(underlying)) return Cat.Date;
        if (ClrBuiltInRules.IsGuid(underlying)) return Cat.Guid;
        if (simple is not null) return Cat.Number;
        return IsEnumType(system, underlying) ? Cat.Enum : Cat.Unknown;
    }

    /// <summary>True for the date, time and timestamp primitives (the Date category), nullable included.</summary>
    internal static bool IsDateCategory(ITypeSystem system, ITypeDefinition definition) => CategoryOf(system, definition) is Cat.Date;

    internal static bool IsNumberCategory(ITypeSystem system, ITypeDefinition definition) => CategoryOf(system, definition) is Cat.Number;

    /// <summary>A timestamp is exactly <c>DateTime</c> or <c>DateTimeOffset</c>; a nullable form is not one, as before.</summary>
    internal static bool IsTimestamp(ITypeSystem system, ITypeDefinition definition) =>
        ShapeRules(system) is not null && ClrBuiltInRules.IsTimestamp(definition);

    /// <summary>A number for a cast: <c>char</c> is <see cref="Cat.Text"/> but converts as a number, and so does a number;
    /// a nullable <c>char</c> is not numeric, as before.</summary>
    internal static bool IsNumericLike(ITypeSystem system, ITypeDefinition definition) =>
        ShapeOf(system, definition) is PrimitiveShape.Character || CategoryOf(system, definition) is Cat.Number;

    /// <summary>Member assignment by CLR-type category, as before T-18 (no provider verdict yet). Removed by T-27.</summary>
    private static bool AssignCategoryRule(ITypeSystem system, Cat lc, ITypeDefinition left, Cat rc, ITypeDefinition right) {
        if (lc == rc && lc is not Cat.Date) return true;
        if (lc == rc && lc is Cat.Date)
            return TypeDefinitionExtensions.IsSameType(left, right) || (IsTimestamp(system, left) && IsTimestamp(system, right));
        if (lc is Cat.Enum && rc is Cat.Text) return true;
        if (rc is Cat.Enum && lc is Cat.Text) return true;
        return false;
    }

    internal static bool IsClrTimestamp(Type type) =>
        type == typeof(DateTime) || type == typeof(DateTimeOffset);
}

/// <summary>
/// Interim rule (T-29 removes it when the provider defines the enum operators): C# defines <c>E &amp; E</c>,
/// <c>E | E</c>, <c>E ^ E</c> and <c>~E</c> for a CLR enum type <c>E</c>, with result <c>E</c> (§12.13.3, §12.9.5), and
/// master executed them, but the provider has none yet (T-24's deliberate none). The compatibility analysis accepts those
/// cells and the resolver types them <c>E</c>. Any other enum operand (an enum beside an integer or another enum, a shift,
/// a negation) is undefined, as in C#.
/// </summary>
internal static class EnumBitwiseRule {
    /// <summary>The enum definition a cell of this rule is typed by, or null. <paramref name="right"/> is null for <c>~E</c>.</summary>
    public static ITypeDefinition? Of(OperatorKind kind, ITypeDefinition left, ITypeDefinition? right) {
        if (left.GetRuntimeType() is not { IsEnum: true })
            return null;
        var applies = kind switch {
            OperatorKind.BitwiseAnd or OperatorKind.BitwiseOr or OperatorKind.BitwiseXor => right is not null && TypeDefinitionExtensions.IsSameType(left, right),
            OperatorKind.BitwiseNot => right is null,
            _ => false
        };
        return applies ? left : null;
    }
}

/// <summary>First assignment's representation for a <see cref="Variable"/> in this analysis.
/// Later writes must be type-compatible or <see cref="SyntaxTypeCompatibilityAnalyzer"/> errors.</summary>
internal sealed record VariableAssignedTypeMetadata(Type? ClrType) : IAnalysisMetadata;