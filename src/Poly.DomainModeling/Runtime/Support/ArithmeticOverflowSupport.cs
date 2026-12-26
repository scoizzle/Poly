using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation;

using static Poly.DomainModeling.Runtime.Support.SupportSyntax;

namespace Poly.DomainModeling.Runtime.Support;

/// <summary>
/// Builds the <c>Poly.Runtime.ArithmeticOverflow</c> static predicate type (#624): domain
/// <c>Number</c> (<c>long</c>) and <c>Decimal</c> arithmetic checks its operands once before the
/// consuming operation, so the lowered module and the printed C# execute one overflow rule.
/// A nullable overload answers <c>false</c> when either operand is absent, preserving lifted
/// arithmetic's absent result. The decimal product check uses the platform's own operation inside
/// a catch: decimal throws <c>OverflowException</c> where integer operators wrap.
/// </summary>
internal static class ArithmeticOverflowSupport {
    internal static TypeDefinitionNode Definition() {
        var longType = LongType;
        var decimalType = TypeReference.To(typeof(decimal));
        return new TypeDefinitionNode(
            "ArithmeticOverflow",
            SupportSyntax.RuntimeNamespace,
            Methods: [
                LongAdd(), LongSubtract(), LongMultiply(), LongNegate(),
                DecimalAdd(), DecimalSubtract(), DecimalMultiply(), DecimalDivide(),
                NullableBinary("AddOverflows", longType),
                NullableBinary("SubtractOverflows", longType),
                NullableBinary("MultiplyOverflows", longType),
                NullableUnary("NegateOverflows", longType),
                NullableBinary("AddOverflows", decimalType),
                NullableBinary("SubtractOverflows", decimalType),
                NullableBinary("MultiplyOverflows", decimalType),
                NullableBinary("DivideOverflows", decimalType),
            ]) { IsStatic = true };
    }

    private static MethodDefinitionNode LongAdd() {
        var left = Param("left", LongType);
        var right = Param("right", LongType);
        var zero = new Constant(0L);
        return Method("AddOverflows", BoolType, [left, right], B(Ret(OrElse(
            AndAlso(new GreaterThan(right, zero),
                new GreaterThan(left, new Subtract(new Member(TypeReference.To(typeof(long)), "MaxValue"), right))),
            AndAlso(new LessThan(right, zero),
                new LessThan(left, new Subtract(new Member(TypeReference.To(typeof(long)), "MinValue"), right)))))), isStatic: true);
    }

    private static MethodDefinitionNode LongSubtract() {
        var left = Param("left", LongType);
        var right = Param("right", LongType);
        var zero = new Constant(0L);
        return Method("SubtractOverflows", BoolType, [left, right], B(Ret(OrElse(
            AndAlso(new GreaterThan(right, zero),
                new LessThan(left, new Add(new Member(TypeReference.To(typeof(long)), "MinValue"), right))),
            AndAlso(new LessThan(right, zero),
                new GreaterThan(left, new Add(new Member(TypeReference.To(typeof(long)), "MaxValue"), right)))))), isStatic: true);
    }

    private static MethodDefinitionNode LongMultiply() {
        var left = Param("left", LongType);
        var right = Param("right", LongType);
        var zero = new Constant(0L);
        var minusOne = new Constant(-1L);
        var min = new Member(TypeReference.To(typeof(long)), "MinValue");
        var max = new Member(TypeReference.To(typeof(long)), "MaxValue");
        return Method("MultiplyOverflows", BoolType, [left, right], B(
            If(OrElse(Eq(left, zero), Eq(right, zero)), Ret(False)),
            If(Eq(right, minusOne), Ret(Eq(left, min))),
            If(Eq(left, minusOne), Ret(Eq(right, min))),
            If(new GreaterThan(right, zero),
                Ret(OrElse(
                    new GreaterThan(left, new Divide(max, right)),
                    new LessThan(left, new Divide(min, right)))),
                Ret(OrElse(
                    new GreaterThan(left, new Divide(min, right)),
                    new LessThan(left, new Divide(max, right)))))), isStatic: true);
    }

    private static MethodDefinitionNode LongNegate() {
        var value = Param("value", LongType);
        return Method("NegateOverflows", BoolType, [value],
            B(Ret(Eq(value, new Member(TypeReference.To(typeof(long)), "MinValue")))), isStatic: true);
    }

    private static MethodDefinitionNode DecimalAdd() {
        var left = Param("left", TypeReference.To(typeof(decimal)));
        var right = Param("right", TypeReference.To(typeof(decimal)));
        var zero = new Constant(0m);
        return Method("AddOverflows", BoolType, [left, right], B(Ret(OrElse(
            AndAlso(new GreaterThan(right, zero),
                new GreaterThan(left, new Subtract(new Member(TypeReference.To(typeof(decimal)), "MaxValue"), right))),
            AndAlso(new LessThan(right, zero),
                new LessThan(left, new Subtract(new Member(TypeReference.To(typeof(decimal)), "MinValue"), right)))))), isStatic: true);
    }

    private static MethodDefinitionNode DecimalSubtract() {
        var left = Param("left", TypeReference.To(typeof(decimal)));
        var right = Param("right", TypeReference.To(typeof(decimal)));
        var zero = new Constant(0m);
        return Method("SubtractOverflows", BoolType, [left, right], B(Ret(OrElse(
            AndAlso(new GreaterThan(right, zero),
                new LessThan(left, new Add(new Member(TypeReference.To(typeof(decimal)), "MinValue"), right))),
            AndAlso(new LessThan(right, zero),
                new GreaterThan(left, new Add(new Member(TypeReference.To(typeof(decimal)), "MaxValue"), right)))))), isStatic: true);
    }

    private static MethodDefinitionNode DecimalMultiply() {
        var left = Param("left", TypeReference.To(typeof(decimal)));
        var right = Param("right", TypeReference.To(typeof(decimal)));
        var decimalType = TypeReference.To(typeof(decimal));
        var product = new Variable("__product") { DeclaredType = decimalType };
        var tryBlock = new Block([
            SetLocal(product, decimalType, new Multiply(left, right)),
            Ret(OrElse(
                new GreaterThan(product, new Member(TypeReference.To(typeof(decimal)), "MaxValue")),
                new LessThan(product, new Member(TypeReference.To(typeof(decimal)), "MinValue"))))
        ], [product]);
        var catchClause = new CatchClause(TypeReference.To(typeof(OverflowException)), null, B(Ret(True)));
        return Method("MultiplyOverflows", BoolType, [left, right],
            B(new TryCatchFinally(tryBlock, [catchClause])), isStatic: true);
    }

    private static MethodDefinitionNode DecimalDivide() {
        var left = Param("left", TypeReference.To(typeof(decimal)));
        var right = Param("right", TypeReference.To(typeof(decimal)));
        var decimalType = TypeReference.To(typeof(decimal));
        var quotient = new Variable("__quotient") { DeclaredType = decimalType };
        var tryBlock = new Block([
            SetLocal(quotient, decimalType, new Divide(left, right)),
            Ret(OrElse(
                new GreaterThan(quotient, new Member(TypeReference.To(typeof(decimal)), "MaxValue")),
                new LessThan(quotient, new Member(TypeReference.To(typeof(decimal)), "MinValue"))))
        ], [quotient]);
        var overflowClause = new CatchClause(TypeReference.To(typeof(OverflowException)), null, B(Ret(True)));
        // A zero divisor is the caller's zero guard; this predicate still answers false rather than
        // letting DivideByZeroException escape if it is ever reached with one.
        var zeroClause = new CatchClause(TypeReference.To(typeof(DivideByZeroException)), null, B(Ret(False)));
        return Method("DivideOverflows", BoolType, [left, right],
            B(new TryCatchFinally(tryBlock, [overflowClause, zeroClause])), isStatic: true);
    }

    private static MethodDefinitionNode NullableBinary(string name, Node type) {
        var left = Param("left", Optional(type));
        var right = Param("right", Optional(type));
        return Method(name, BoolType, [left, right], B(Ret(AndAlso(
            AndAlso(Prop(left, "HasValue"), Prop(right, "HasValue")),
            Call(N("ArithmeticOverflow"), name, Prop(left, "Value"), Prop(right, "Value"))))), isStatic: true);
    }

    private static MethodDefinitionNode NullableUnary(string name, Node type) {
        var value = Param("value", Optional(type));
        return Method(name, BoolType, [value], B(Ret(AndAlso(
            Prop(value, "HasValue"),
            Call(N("ArithmeticOverflow"), name, Prop(value, "Value"))))), isStatic: true);
    }
}
