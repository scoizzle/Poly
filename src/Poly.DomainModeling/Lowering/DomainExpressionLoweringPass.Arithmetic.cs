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
    protected override LoweredExpression Add(Add a) {
        if (TryLowerLibrary(a, out var lowered))
            return lowered;
        var left = Route(a.Left);
        var right = Route(a.Right);
        return LowerCheckedArithmetic(a, left, right, CheckedArithmetic.Add, "AddOverflows");
    }

    protected override LoweredExpression Subtract(Subtract s) {
        if (TryLowerLibrary(s, out var lowered))
            return lowered;
        var left = Route(s.Left);
        var right = Route(s.Right);
        return LowerCheckedArithmetic(s, left, right, CheckedArithmetic.Subtract, "SubtractOverflows");
    }

    protected override LoweredExpression Multiply(Multiply m) {
        var left = Route(m.Left);
        var right = Route(m.Right);
        return LowerCheckedArithmetic(m, left, right, CheckedArithmetic.Multiply, "MultiplyOverflows");
    }

    protected override LoweredExpression Divide(Divide d) {
        var left = Route(d.Left);
        var right = Route(d.Right);
        return LowerGuardedArithmetic(d, left, right, isModulo: false);
    }

    protected override LoweredExpression Negate(Negate n) {
        var operand = Route(n.Operand);
        var kind = ArithmeticKindOf(n);
        if (kind is not NumericKind.Integer64 || NegateCannotOverflow(operand.Value))
            return LoweredExpression.Combine([operand], new SN.UnaryMinus(operand.Value));

        var statements = new List<Node>([.. operand.Statements]);
        var variables = new List<Variable>([.. operand.Variables]);
        var operandLocal = _names.Next("arithOperand");
        variables.Add(operandLocal);
        statements.Add(new Assignment(operandLocal, operand.Value));
        statements.Add(new IfStatement(
            GuardCall("NegateOverflows", operandLocal),
            new Block([Failure("integer overflow in negation", nameof(OverflowException))])));
        return new LoweredExpression(statements, variables, new SN.UnaryMinus(operandLocal));
    }

    private enum CheckedArithmetic {
        Add,
        Subtract,
        Multiply,
    }

    /// <summary>
    /// #624: domain Number (<c>long</c>) and Decimal <c>+ - *</c> fail closed on overflow instead of
    /// wrapping (Number) or throwing a raw <see cref="OverflowException"/> (Decimal). A provably safe
    /// constant expression or an identity such as <c>x + 0</c>, <c>x * 1</c> or <c>x * 0</c> keeps the
    /// plain operation. Otherwise each operand is evaluated once into a fresh local, the shared
    /// <c>Poly.Runtime.ArithmeticOverflow</c> predicate guards the result before the consuming statement,
    /// and the guard returns <see cref="FailureKind.Arithmetic"/> through <see cref="FailureLowering"/>
    /// (or throws <see cref="OverflowException"/> in a body with no result channel, as policy does).
    /// </summary>
    private LoweredExpression LowerCheckedArithmetic(
        DomainExpression node, LoweredExpression left, LoweredExpression right,
        CheckedArithmetic op, string guardMethod) {
        var kind = ArithmeticKindOf(node);
        if (kind is not (NumericKind.Integer64 or NumericKind.Decimal)
            || CheckedArithmeticCannotOverflow(op, kind.Value, left.Value, right.Value)) {
            return LoweredExpression.Combine([left, right], RawCheckedOperation(op, left.Value, right.Value));
        }

        var statements = new List<Node>();
        var variables = new List<Variable>();
        statements.AddRange(left.Statements);
        variables.AddRange(left.Variables);
        var leftLocal = _names.Next("arithLeft");
        variables.Add(leftLocal);
        statements.Add(new Assignment(leftLocal, left.Value));
        statements.AddRange(right.Statements);
        variables.AddRange(right.Variables);
        var rightLocal = _names.Next("arithRight");
        variables.Add(rightLocal);
        statements.Add(new Assignment(rightLocal, right.Value));
        statements.Add(new IfStatement(
            GuardCall(guardMethod, leftLocal, rightLocal),
            new Block([Failure(OverflowMessage(op, kind.Value), nameof(OverflowException))])));
        return new LoweredExpression(statements, variables,
            RawCheckedOperation(op, leftLocal, rightLocal));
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

    protected override LoweredExpression Modulo(Modulo m) {
        var left = Route(m.Left);
        var right = Route(m.Right);
        return LowerGuardedArithmetic(m, left, right, isModulo: true);
    }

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
    private LoweredExpression LowerGuardedArithmetic(DomainExpression node, LoweredExpression left,
        LoweredExpression right, bool isModulo) {
        var kind = ArithmeticKindOf(node);
        if (kind is null)
            return LoweredExpression.Combine([left, right], Operation(left.Value, right.Value, isModulo));
        var integral = kind is NumericKind.Integer64;
        var constant = ConstantNumber(right.Value);
        var zeroGuard = constant is not { } divisor || divisor == 0m;
        var overflowGuard = integral && (constant is not { } value || value == -1m);
        if (overflowGuard && constant is null && left.Value is Constant { Value: long or int } leftConstant) {
            var leftValue = leftConstant.Value is long l ? l : (int)leftConstant.Value;
            if (leftValue != long.MinValue) overflowGuard = false;
        }
        if (!zeroGuard && !overflowGuard)
            return LoweredExpression.Combine([left, right], Operation(left.Value, right.Value, isModulo));

        var statements = new List<Node>([.. left.Statements, .. right.Statements]);
        var variables = new List<Variable>([.. left.Variables.Cast<Variable>(), .. right.Variables.Cast<Variable>()]);
        var zero = integral ? new Constant(0L) : new Constant(0m);
        var divisorLocal = _names.Next("divisor");
        variables.Add(divisorLocal);
        statements.Add(new Assignment(divisorLocal, right.Value));

        Node dividend = left.Value;
        if (overflowGuard) {
            var dividendLocal = _names.Next("dividend");
            variables.Add(dividendLocal);
            statements.Add(new Assignment(dividendLocal, left.Value));
            dividend = dividendLocal;
        }

        var operation = isModulo ? "modulo" : "division";
        if (zeroGuard) {
            statements.Add(new IfStatement(
                new SN.Equal(divisorLocal, zero),
                new Block([Failure(operation + " by zero", nameof(DivideByZeroException))])));
        }
        if (overflowGuard) {
            statements.Add(new IfStatement(
                new SN.And(
                    new SN.Equal(dividend, new Constant(long.MinValue)),
                    new SN.Equal(divisorLocal, new Constant(-1L))),
                new Block([Failure("integer overflow in " + operation, nameof(OverflowException))])));
        }
        return new LoweredExpression(statements, variables, Operation(dividend, divisorLocal, isModulo));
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
        if (_context.ActionResultType is { } resultType)
            return FailureLowering.Return(resultType, new FailureLowering.Spec(
                FailureKind.Arithmetic, new Constant(message), ElementPath));
        var exceptionType = exceptionTypeName == nameof(OverflowException)
            ? TypeReference.To(typeof(OverflowException))
            : TypeReference.To(typeof(DivideByZeroException));
        return new ThrowStatement(new New(exceptionType, new Constant(message)));
    }

    private string? ElementPath =>
        _context.SourceEntityName is { } entity && _context.ActionName is { } action
            ? $"{entity}.{action}"
            : _context.SourceEntityName ?? _context.ActionName;
}