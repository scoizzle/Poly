using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation;

using static Poly.DomainModeling.Runtime.Support.SupportSyntax;

namespace Poly.DomainModeling.Runtime.Support;

/// <summary>
/// Builds the <c>Poly.Runtime.DateTimeInstant</c> normalizer (#1550): every DateTime comparison and
/// equality normalizes both operands to the UTC instant they name, using the same rule as the EF
/// column converter (#937). <c>Local</c> is converted with <c>ToUniversalTime</c>; <c>Unspecified</c>
/// is the UTC clock and gets its Kind fixed without shifting ticks; <c>Utc</c> is already normalized.
/// The nullable overload keeps an absent optional value absent so lifted equality stays symmetric.
/// </summary>
internal static class DateTimeInstantSupport {
    internal static TypeDefinitionNode Definition() {
        var dateTime = TypeReference.To(typeof(DateTime));
        var dateTimeKind = new TypeReference("DateTimeKind");
        var local = TypeMember(dateTimeKind, "Local");
        var unspecified = TypeMember(dateTimeKind, "Unspecified");
        var utc = TypeMember(dateTimeKind, "Utc");
        var value = Param("value", dateTime);
        var method = Method(
            "ToUtc",
            dateTime,
            [value],
            B(Ret(new SwitchExpression(
                Prop(value, "Kind"),
                [
                    new SwitchExpressionArm(new ConstantPattern(local), null,
                        Call(value, "ToUniversalTime")),
                    new SwitchExpressionArm(new ConstantPattern(unspecified), null,
                        Call(dateTime, "SpecifyKind", value, utc)),
                    new SwitchExpressionArm(new DiscardPattern(), null, value),
                ]))),
            isStatic: true);

        var nullable = Optional(dateTime);
        var optionalValue = Param("value", nullable);
        var nullableMethod = Method(
            "ToUtc",
            nullable,
            [optionalValue],
            B(Ret(Cond(
                Prop(optionalValue, "HasValue"),
                Call(new NamedTypeReference("DateTimeInstant"), "ToUtc", Prop(optionalValue, "Value")),
                Null))),
            isStatic: true);

        return new TypeDefinitionNode(
            "DateTimeInstant",
            SupportSyntax.RuntimeNamespace,
            Methods: [method, nullableMethod]) { IsStatic = true };
    }
}
