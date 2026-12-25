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
        return LoweredExpression.Combine([left, right], new SN.Add(left.Value, right.Value));
    }

    protected override LoweredExpression Subtract(Subtract s) {
        if (TryLowerLibrary(s, out var lowered))
            return lowered;
        var left = Route(s.Left);
        var right = Route(s.Right);
        return LoweredExpression.Combine([left, right], new SN.Subtract(left.Value, right.Value));
    }

    protected override LoweredExpression Multiply(Multiply m) {
        var left = Route(m.Left);
        var right = Route(m.Right);
        return LoweredExpression.Combine([left, right], new SN.Multiply(left.Value, right.Value));
    }

    protected override LoweredExpression Divide(Divide d) {
        var left = Route(d.Left);
        var right = Route(d.Right);
        return LowerGuardedArithmetic(d, left, right, isModulo: false);
    }

    protected override LoweredExpression Negate(Negate n) {
        var operand = Route(n.Operand);
        return LoweredExpression.Combine([operand], new SN.UnaryMinus(operand.Value));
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
        var binary = _analysis.GetMetadata<TypedExpressionMetadata>(node)?.Binary;
        return binary?.Kind is NumericKind.Integer64 or NumericKind.Decimal ? binary.Kind : null;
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