using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.Interpretation;

using Add = Poly.DomainModeling.Ontology.Add;
using Divide = Poly.DomainModeling.Ontology.Divide;
using Modulo = Poly.DomainModeling.Ontology.Modulo;
using Multiply = Poly.DomainModeling.Ontology.Multiply;
using Negate = Poly.DomainModeling.Ontology.Negate;
using SN = Poly.AbstractSyntax.Nodes;
using Subtract = Poly.DomainModeling.Ontology.Subtract;

namespace Poly.DomainModeling.Lowering;

// Arithmetic expressions: Add, Subtract, Multiply, Divide, Modulo, Negate. Library handlers get first refusal.

public sealed partial class DomainExpressionLoweringPass {
    /// <summary>
    /// True while lowering an arithmetic operand of an expression that reads through a to-one hop: the
    /// hoisted locals sit inside the guarded branch, so they carry an explicit declared type.
    /// </summary>
    private bool _typeArithmeticLocals;

    /// <summary>
    /// The presence guard of each arithmetic expression captured before its operands lower, so an outer
    /// guard never reads a present local an inner operand has not assigned yet.
    /// </summary>
    private readonly Dictionary<DomainExpression, ValuePresence> _pendingArithmeticPresence =
        new(Poly.Interpretation.ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The presence local each lowered arithmetic expression assigned once (#936); consumers test this
    /// local instead of re-evaluating the hop guard, so a hop reached twice is guarded once.
    /// </summary>
    private readonly Dictionary<DomainExpression, Node> _arithmeticPresentLocals =
        new(Poly.Interpretation.ReferenceEqualityComparer.Instance);

    protected override LoweredExpression Add(Add a) {
        if (TryLowerLibrary(a, out var lowered))
            return lowered;
        return LowerWithArithmeticOperands(a, () => {
            var left = Route(a.Left);
            var right = Route(a.Right);
            return LowerCheckedArithmetic(a, a.Left, a.Right, left, right, CheckedArithmetic.Add, "AddOverflows");
        });
    }

    protected override LoweredExpression Subtract(Subtract s) {
        if (TryLowerLibrary(s, out var lowered))
            return lowered;
        return LowerWithArithmeticOperands(s, () => {
            var left = Route(s.Left);
            var right = Route(s.Right);
            return LowerCheckedArithmetic(s, s.Left, s.Right, left, right, CheckedArithmetic.Subtract, "SubtractOverflows");
        });
    }

    protected override LoweredExpression Multiply(Multiply m) => LowerWithArithmeticOperands(m, () => {
        var left = Route(m.Left);
        var right = Route(m.Right);
        return LowerCheckedArithmetic(m, m.Left, m.Right, left, right, CheckedArithmetic.Multiply, "MultiplyOverflows");
    });

    protected override LoweredExpression Divide(Divide d) => LowerWithArithmeticOperands(d, () => {
        var left = Route(d.Left);
        var right = Route(d.Right);
        return LowerGuardedArithmetic(d, d.Left, d.Right, left, right, isModulo: false);
    });

    protected override LoweredExpression Negate(Negate n) => LowerWithArithmeticOperands(n, () => {
        var operand = Route(n.Operand);
        var kind = ArithmeticKindOf(n);
        if (kind is not NumericKind.Integer64
            || NegateCannotOverflow(operand.Value)
            || (TryArithmeticOperandRange(n.Operand, out var operandMin, out _)
                && operandMin > (decimal)long.MinValue))
            return LoweredExpression.Combine([operand], new SN.UnaryMinus(operand.Value));

        var statements = new List<Node>([.. operand.Statements]);
        var variables = new List<Variable>([.. operand.Variables]);
        var operandLocal = ArithmeticLocal("arithOperand", kind.Value);
        variables.Add(operandLocal);
        statements.Add(new Assignment(operandLocal, operand.Value));
        statements.Add(new IfStatement(
            GuardCall("NegateOverflows", operandLocal),
            new Block([Failure("integer overflow in negation", nameof(OverflowException))])));
        return GuardArithmeticByPresence(n, statements, variables, new SN.UnaryMinus(operandLocal));
    });

    /// <summary>
    /// Lowers an arithmetic expression with its operands typed for the guarded local scope when the
    /// expression's value sits behind a to-one hop guard (#936).
    /// </summary>
    private LoweredExpression LowerWithArithmeticOperands(
        DomainExpression node, Func<LoweredExpression> lower) {
        var presence = PresenceOf(node, _currentSubject);
        _pendingArithmeticPresence[node] = presence;
        var typed = presence.ThroughHop && presence.Guard is not null;
        var saved = _typeArithmeticLocals;
        _typeArithmeticLocals = typed;
        try { return lower(); }
        finally { _typeArithmeticLocals = saved; }
    }

    private Variable ArithmeticLocal(string prefix, NumericKind kind) =>
        _typeArithmeticLocals
            ? _names.Next(prefix) with {
                DeclaredType = TypeReference.To(kind is NumericKind.Decimal ? typeof(decimal) : typeof(long)),
            }
            : _names.Next(prefix);

    private enum CheckedArithmetic {
        Add,
        Subtract,
        Multiply,
    }

    /// <summary>
    /// #624/#1549: domain Number (<c>long</c>) and Decimal <c>+ - *</c> fail closed on overflow instead of
    /// wrapping (Number) or throwing a raw <see cref="OverflowException"/> (Decimal). A provably safe
    /// constant expression or an identity such as <c>x + 0</c>, <c>x * 1</c> or <c>x * 0</c> keeps the
    /// plain operation. Otherwise each operand is evaluated once into a fresh local, the shared
    /// <c>Poly.Runtime.ArithmeticOverflow</c> predicate guards the result before the consuming statement,
    /// and the guard returns <see cref="FailureKind.Arithmetic"/> through <see cref="FailureLowering"/>
    /// (a <c>bool</c> policy predicate answers <c>false</c>; every other body fails closed by returning a
    /// <c>DomainResult</c> failure).
    /// </summary>
    private LoweredExpression LowerCheckedArithmetic(
        DomainExpression node, DomainExpression leftExpression, DomainExpression rightExpression,
        LoweredExpression left, LoweredExpression right,
        CheckedArithmetic op, string guardMethod) {
        var kind = ArithmeticKindOf(node);
        if (kind is not (NumericKind.Integer64 or NumericKind.Decimal)
            || CheckedArithmeticCannotOverflow(op, kind.Value, left.Value, right.Value)
            || ArithmeticRangesProveSafe(op, kind.Value, leftExpression, rightExpression)) {
            return LoweredExpression.Combine([left, right], RawCheckedOperation(op, left.Value, right.Value));
        }

        var statements = new List<Node>();
        var variables = new List<Variable>();
        statements.AddRange(left.Statements);
        variables.AddRange(left.Variables);
        var leftLocal = ArithmeticLocal("arithLeft", kind.Value);
        variables.Add(leftLocal);
        statements.Add(new Assignment(leftLocal, left.Value));
        statements.AddRange(right.Statements);
        variables.AddRange(right.Variables);
        var rightLocal = ArithmeticLocal("arithRight", kind.Value);
        variables.Add(rightLocal);
        statements.Add(new Assignment(rightLocal, right.Value));
        statements.Add(new IfStatement(
            GuardCall(guardMethod, leftLocal, rightLocal),
            new Block([Failure(OverflowMessage(op, kind.Value), nameof(OverflowException))])));
        return GuardArithmeticByPresence(node, statements, variables,
            RawCheckedOperation(op, leftLocal, rightLocal));
    }

    /// <summary>
    /// #624/#936: when an arithmetic expression reads through a to-one hop, its hoisted operand/guard
    /// statements run only while that hop is present. The consumer already treats the value as absent when
    /// the guard is false, so no dereference or overflow guard runs on the absent branch.
    /// </summary>
    private LoweredExpression GuardArithmeticByPresence(
        DomainExpression node, List<Node> statements, List<Variable> variables, Node value) {
        var presence = _pendingArithmeticPresence.TryGetValue(node, out var captured)
            ? captured
            : PresenceOf(node, _currentSubject);
        if (!presence.ThroughHop || presence.Guard is null)
            return new LoweredExpression(statements, variables, value);
        var present = _names.Next("present") with { DeclaredType = TypeReference.To(typeof(bool)) };
        _arithmeticPresentLocals[node] = present;
        return new LoweredExpression(
            [new Assignment(present, new Constant(false)),
             new IfStatement(presence.Guard,
                 new Block([new Assignment(present, new Constant(true)), .. statements]))],
            [.. variables, present],
            value);
    }

    private static Node RawCheckedOperation(CheckedArithmetic op, Node left, Node right) => op switch {
        CheckedArithmetic.Add => new SN.Add(left, right),
        CheckedArithmetic.Subtract => new SN.Subtract(left, right),
        CheckedArithmetic.Multiply => new SN.Multiply(left, right),
        _ => throw new InvalidOperationException($"Unknown checked arithmetic '{op}'."),
    };

    private static Node GuardCall(string method, params Node[] arguments) =>
        new SN.Invoke(new Member(new TypeReference("Poly.Runtime.ArithmeticOverflow"), method), arguments);

    private static string OverflowMessage(CheckedArithmetic op, NumericKind kind) =>
        $"{(kind is NumericKind.Decimal ? "decimal" : "integer")} overflow in " + op switch {
            CheckedArithmetic.Add => "addition",
            CheckedArithmetic.Subtract => "subtraction",
            CheckedArithmetic.Multiply => "multiplication",
            _ => throw new InvalidOperationException($"Unknown checked arithmetic '{op}'."),
        };

    private static bool NegateCannotOverflow(Node operand) => operand switch {
        Constant { Value: long value } => value != long.MinValue,
        Constant { Value: int value } => value != int.MinValue,
        _ => false,
    };

    private static bool CheckedArithmeticCannotOverflow(
        CheckedArithmetic op, NumericKind kind, Node left, Node right) {
        if (op is CheckedArithmetic.Add && (IsConstantValue(left, 0m) || IsConstantValue(right, 0m)))
            return true;
        if (op is CheckedArithmetic.Subtract && IsConstantValue(right, 0m))
            return true;
        if (op is CheckedArithmetic.Multiply
            && (IsConstantValue(left, 0m) || IsConstantValue(left, 1m)
                || IsConstantValue(right, 0m) || IsConstantValue(right, 1m)))
            return true;
        if (kind is NumericKind.Integer64
            && TryConstantLong(left, out var leftLong) && TryConstantLong(right, out var rightLong)) {
            try {
                _ = op switch {
                    CheckedArithmetic.Add => checked(leftLong + rightLong),
                    CheckedArithmetic.Subtract => checked(leftLong - rightLong),
                    CheckedArithmetic.Multiply => checked(leftLong * rightLong),
                    _ => throw new InvalidOperationException($"Unknown checked arithmetic '{op}'."),
                };
                return true;
            }
            catch (OverflowException) {
                return false;
            }
        }
        if (kind is NumericKind.Decimal
            && TryConstantDecimal(left, out var leftDecimal) && TryConstantDecimal(right, out var rightDecimal)) {
            try {
                _ = op switch {
                    CheckedArithmetic.Add => leftDecimal + rightDecimal,
                    CheckedArithmetic.Subtract => leftDecimal - rightDecimal,
                    CheckedArithmetic.Multiply => leftDecimal * rightDecimal,
                    _ => throw new InvalidOperationException($"Unknown checked arithmetic '{op}'."),
                };
                return true;
            }
            catch (OverflowException) {
                return false;
            }
        }
        return false;
    }

    /// <summary>
    /// True when the declared ranges of both operands (stored properties, action parameters
    /// discharged by inline guards, or length) bound the result inside the CLR type's range,
    /// so the runtime overflow ladder is unreachable and the plain operation is printed.
    /// Missing or open bounds keep the guard (fail closed).
    /// </summary>
    private bool ArithmeticRangesProveSafe(
        CheckedArithmetic op, NumericKind kind,
        DomainExpression leftExpression, DomainExpression rightExpression) {
        if (!TryArithmeticOperandRange(leftExpression, out var leftMin, out var leftMax)
            || !TryArithmeticOperandRange(rightExpression, out var rightMin, out var rightMax))
            return false;
        decimal low;
        decimal high;
        try {
            switch (op) {
                case CheckedArithmetic.Add:
                    low = leftMin + rightMin;
                    high = leftMax + rightMax;
                    break;
                case CheckedArithmetic.Subtract:
                    low = leftMin - rightMax;
                    high = leftMax - rightMin;
                    break;
                case CheckedArithmetic.Multiply: {
                    var products = new[] {
                        leftMin * rightMin, leftMin * rightMax,
                        leftMax * rightMin, leftMax * rightMax,
                    };
                    low = products.Min();
                    high = products.Max();
                    break;
                }
                default:
                    return false;
            }
        }
        catch (OverflowException) {
            return false;
        }
        return kind == NumericKind.Integer64
            ? low >= (decimal)long.MinValue && high <= (decimal)long.MaxValue
            : low >= decimal.MinValue && high <= decimal.MaxValue;
    }

    /// <summary>The inclusive numeric range of one operand, or false when not provable from declared bounds.</summary>
    private bool TryArithmeticOperandRange(DomainExpression expression, out decimal min, out decimal max) {
        min = max = 0m;
        if (expression is Literal { Value: { } literal }
            && Poly.DomainModeling.Analysis.ExactNumber.TryFrom(literal)?.ToDecimal() is { } exact) {
            min = max = exact;
            return true;
        }
        if (expression is PropertyAccess access) {
            if (_parameters.ContainsKey(access.Name)
                || _actionParameterNames?.Contains(access.Name) == true) {
                if (_context.ParameterGuards is { } guards
                    && guards.TryGetValue(access.Name, out var facts)
                    && facts.RangeMin is { } guardMin
                    && facts.RangeMax is { } guardMax) {
                    min = guardMin;
                    max = guardMax;
                    return true;
                }
                return false;
            }
            if (_analysis.GetMetadata<PolicyReferenceMetadata>(access) is not null)
                return false;
        }
        if (TryResolvePathLeaf(expression, out _, out var property) && property is not null)
            return TryPropertyRange(property, out min, out max);
        if (expression is FunctionCall { Name: "Length" }) {
            min = 0m;
            max = int.MaxValue;
            return true;
        }
        return false;
    }

    private static bool TryPropertyRange(Property property, out decimal min, out decimal max) {
        min = max = 0m;
        if (property.Constraints.OfType<Poly.DomainModeling.Ontology.Constraints.RangeConstraint>().FirstOrDefault()
                is not { } range
            || range.Intervals is not null)
            return false;
        if (Poly.DomainModeling.Analysis.ExactNumber.TryFrom(range.Minimum) is not { } low
            || Poly.DomainModeling.Analysis.ExactNumber.TryFrom(range.Maximum) is not { } high)
            return false;
        min = low.ToDecimal();
        max = high.ToDecimal();
        return true;
    }

    private static bool IsConstantValue(Node node, decimal value) =>
        node is Constant { Value: long l } && l == value
        || node is Constant { Value: int i } && i == value
        || node is Constant { Value: decimal d } && d == value;

    private static bool TryConstantLong(Node node, out long value) {
        switch (node) {
            case Constant { Value: long l }: value = l; return true;
            case Constant { Value: int i }: value = i; return true;
            default: value = 0; return false;
        }
    }

    private static bool TryConstantDecimal(Node node, out decimal value) {
        switch (node) {
            case Constant { Value: decimal d }: value = d; return true;
            case Constant { Value: long l }: value = l; return true;
            case Constant { Value: int i }: value = i; return true;
            default: value = 0m; return false;
        }
    }

    protected override LoweredExpression Modulo(Modulo m) => LowerWithArithmeticOperands(m, () => {
        var left = Route(m.Left);
        var right = Route(m.Right);
        return LowerGuardedArithmetic(m, m.Left, m.Right, left, right, isModulo: true);
    });

    /// <summary>
    /// #502: numeric division and modulo fail closed on a zero divisor (and, for the integral
    /// operator, on <c>long.MinValue / -1</c> and <c>% -1</c>). A provably nonzero constant divisor
    /// other than <c>-1</c> needs no guard, so ordinary generated code is unchanged. Otherwise the
    /// divisor (and the dividend when the overflow check needs it) is evaluated once into a fresh
    /// local and guarded before the consuming statement: an action/effect body returns
    /// <see cref="FailureKind.Arithmetic"/> through the shared failure seam, with the action's
    /// element path; a body with no result channel (a policy method) throws instead of producing a
    /// wrong value.
    /// </summary>
    private LoweredExpression LowerGuardedArithmetic(DomainExpression node,
        DomainExpression leftExpression, DomainExpression rightExpression,
        LoweredExpression left, LoweredExpression right, bool isModulo) {
        var kind = ArithmeticKindOf(node);
        if (kind is null)
            return LoweredExpression.Combine([left, right], Operation(left.Value, right.Value, isModulo));
        var integral = kind is NumericKind.Integer64;
        var decimalDivision = kind is NumericKind.Decimal && !isModulo;
        var constant = ConstantNumber(right.Value);
        var divisorRangeKnown = TryArithmeticOperandRange(rightExpression, out var divisorMin, out var divisorMax);
        var zeroGuard = constant is { } divisor
            ? divisor == 0m
            : !(divisorRangeKnown && (divisorMin > 0m || divisorMax < 0m));
        var overflowGuard = false;
        if (integral) {
            if (constant is { } value) {
                overflowGuard = value == -1m
                    && !(TryArithmeticOperandRange(leftExpression, out var leftBound, out _)
                        && leftBound > (decimal)long.MinValue);
            }
            else if (divisorRangeKnown) {
                var mayBeMinusOne = divisorMin <= -1m && divisorMax >= -1m;
                var dividendMayBeMin = !TryArithmeticOperandRange(leftExpression, out var leftMin, out _)
                    || leftMin <= (decimal)long.MinValue;
                overflowGuard = mayBeMinusOne && dividendMayBeMin;
            }
            else {
                overflowGuard = true;
            }
            if (overflowGuard && constant is null && left.Value is Constant { Value: long or int } leftConstant) {
                var leftValue = leftConstant.Value is long l ? l : (int)leftConstant.Value;
                if (leftValue != long.MinValue) overflowGuard = false;
            }
        }
        else if (decimalDivision) {
            overflowGuard = DecimalDivisionMayOverflow(left.Value, right.Value)
                && !(divisorRangeKnown && (divisorMin >= 1m || divisorMax <= -1m));
        }
        if (!zeroGuard && !overflowGuard)
            return LoweredExpression.Combine([left, right], Operation(left.Value, right.Value, isModulo));

        var statements = new List<Node>([.. left.Statements]);
        var variables = new List<Variable>([.. left.Variables.Cast<Variable>()]);
        var zero = integral ? new Constant(0L) : new Constant(0m);

        // Evaluate the left operand before the right one (left into the dividend local first when the
        // overflow guard needs both operands once).
        Node dividend = left.Value;
        if (overflowGuard) {
            var dividendLocal = ArithmeticLocal("dividend", kind.Value);
            variables.Add(dividendLocal);
            statements.Add(new Assignment(dividendLocal, left.Value));
            dividend = dividendLocal;
        }
        statements.AddRange(right.Statements);
        variables.AddRange(right.Variables.Cast<Variable>());
        var divisorLocal = ArithmeticLocal("divisor", kind.Value);
        variables.Add(divisorLocal);
        statements.Add(new Assignment(divisorLocal, right.Value));

        var operation = isModulo ? "modulo" : "division";
        if (zeroGuard) {
            statements.Add(new IfStatement(
                new SN.Equal(divisorLocal, zero),
                new Block([Failure(operation + " by zero", nameof(DivideByZeroException))])));
        }
        if (overflowGuard) {
            if (decimalDivision) {
                statements.Add(new IfStatement(
                    GuardCall("DivideOverflows", dividend, divisorLocal),
                    new Block([Failure("decimal overflow in " + operation, nameof(OverflowException))])));
            }
            else {
                statements.Add(new IfStatement(
                    new SN.And(
                        new SN.Equal(dividend, new Constant(long.MinValue)),
                        new SN.Equal(divisorLocal, new Constant(-1L))),
                    new Block([Failure("integer overflow in " + operation, nameof(OverflowException))])));
            }
        }
        return GuardArithmeticByPresence(
            node, statements, variables, Operation(dividend, divisorLocal, isModulo));
    }

    /// <summary>
    /// True when a Decimal quotient may overflow and therefore needs the runtime <c>DivideOverflows</c>
    /// guard. A zero divisor is the zero guard's job; a constant divisor of magnitude at least one cannot
    /// grow a finite dividend past the Decimal range, and a constant dividend and divisor are checked now.
    /// </summary>
    private static bool DecimalDivisionMayOverflow(Node left, Node right) {
        if (TryConstantDecimal(left, out var leftDecimal) && leftDecimal == 0m)
            return false;
        if (!TryConstantDecimal(right, out var rightDecimal))
            return true;
        if (rightDecimal == 0m)
            return false;
        if (Math.Abs(rightDecimal) >= 1m)
            return false;
        if (!TryConstantDecimal(left, out leftDecimal))
            return true;
        try {
            _ = leftDecimal / rightDecimal;
            return false;
        }
        catch (OverflowException) {
            return true;
        }
    }

    private static Node Operation(Node left, Node right, bool isModulo) =>
        isModulo ? new SN.Modulo(left, right) : new SN.Divide(left, right);

    private NumericKind? ArithmeticKindOf(DomainExpression node) {
        var typed = _analysis.GetMetadata<TypedExpressionMetadata>(node);
        if (typed?.Binary?.Kind is NumericKind.Integer64 or NumericKind.Decimal)
            return typed.Binary.Kind;
        return typed?.Type.Definition is { } definition
            ? DomainTypeSystem.WordOf(definition) switch {
                "Number" or "Int32" => NumericKind.Integer64,
                "Decimal" => NumericKind.Decimal,
                _ => null,
            }
            : null;
    }

    private static decimal? ConstantNumber(Node node) => node switch {
        Constant { Value: long l } => l,
        Constant { Value: int i } => i,
        Constant { Value: decimal m } => m,
        _ => null,
    };

    private Node Failure(string message, string exceptionTypeName) {
        if (_context.ActionResultType is { } resultType) {
            var codePath = _context.ActiveFailureCodePath ?? ElementPath;
            return FailureLowering.Return(resultType, new FailureLowering.Spec(
                FailureKind.Arithmetic, new Constant(message), ElementPath, _context.ActiveGuard,
                Code: _context.ActiveGuardCodeId is { } guardId
                    ? FailureCodes.Element(_domain.Name, codePath, $"{guardId}.{FailureKind.Arithmetic}")
                    : FailureCodes.At(_domain.Name, codePath, FailureKind.Arithmetic)));
        }
        if (_context.BoolPredicateFailsClosed)
            return new Return(new Constant(false));
        var exceptionType = exceptionTypeName == nameof(OverflowException)
            ? TypeReference.To(typeof(OverflowException))
            : TypeReference.To(typeof(DivideByZeroException));
        return new ThrowStatement(new New(exceptionType, new Constant(message)));
    }

    private string? ElementPath =>
        _context.ActionPath
        ?? (_context.SourceEntityName is { } entity && _context.ActionName is { } action
            ? $"{entity}.{action}"
            : _context.SourceEntityName ?? _context.ActionName);
}