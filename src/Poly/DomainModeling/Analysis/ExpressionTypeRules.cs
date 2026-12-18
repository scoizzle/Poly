using Poly.DomainModeling.Ontology;

using Add = Poly.DomainModeling.Ontology.Add;
using Divide = Poly.DomainModeling.Ontology.Divide;
using Modulo = Poly.DomainModeling.Ontology.Modulo;
using Multiply = Poly.DomainModeling.Ontology.Multiply;
using Subtract = Poly.DomainModeling.Ontology.Subtract;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.DomainModeling.Meaning;

namespace Poly.DomainModeling.Analysis;

// Type rules: how two types relate and how a type is described, over ExprType.

internal sealed partial class ExpressionTypeAnalyzer : INodeAnalyzer {
    /// <summary>
    /// The one family key: a pure function of an <see cref="ExprType"/>'s definition (never stored), serving
    /// <see cref="Compatible"/>, <c>Unifies</c> and the arithmetic arms. Numeric family = Int32, Int64, Float32,
    /// Float64 and Decimal; date family = DateOnly and DateTime; an entity, a value type and Binary are families of
    /// their own, compared by name. A type with no definition has no family (<see cref="Family"/> is null): it is
    /// never compatible with anything, and the consuming site records it for DMSEM006 (T-05b).
    /// </summary>
    private enum TypeFamily { Null, Text, Number, Boolean, Date, Time, Duration, Enum, Guid, Entity, Value, Binary }

    private static TypeFamily? Family(ExprType type) {
        if (type.IsNullLiteral) return TypeFamily.Null;
        if (type.Definition is not { } definition) return null;
        // The domain's own declarations are families of their own; any other definition is in the family its domain
        // word binds, or in none (#998 T8: never what the definition answers about itself).
        switch (type.Declared) {
            case DomainDeclaration.Enum: return TypeFamily.Enum;
            case DomainDeclaration.Value: return TypeFamily.Value;
            case DomainDeclaration.Entity: return TypeFamily.Entity;
        }
        return DomainTypeSystem.WordOf(definition) switch {
            "Text" => TypeFamily.Text,
            "Int32" or "Number" or "Float32" or "Float" or "Decimal" => TypeFamily.Number,
            "Boolean" => TypeFamily.Boolean,
            "Date" or "DateTime" => TypeFamily.Date,
            "Time" => TypeFamily.Time,
            "Duration" => TypeFamily.Duration,
            "Uuid" => TypeFamily.Guid,
            "Binary" => TypeFamily.Binary,
            _ => null,
        };
    }

    /// <summary>True when the type has a family; false for an expression the analyzer could not type.</summary>
    private static bool IsTyped(ExprType type) => Family(type) is not null;

    private static bool IsNumeric(ExprType type) => Family(type) is TypeFamily.Number;

    private static bool IsDate(ExprType type) => Family(type) is TypeFamily.Date;

    private static bool IsDateOnly(ExprType type) => DomainTypeSystem.WordOf(type.Definition) is "Date";

    private static bool IsDateTime(ExprType type) => DomainTypeSystem.WordOf(type.Definition) is "DateTime";

    /// <summary>A type as a message names it. Only typed values reach a message: an untyped one is DMSEM006's.</summary>
    private static string Describe(ExprType t) => Family(t) switch {
        TypeFamily.Text => "Text",
        // Only Decimal is distinct (#581); Float and Int32 keep the family name (removing row T-08).
        TypeFamily.Number => DomainTypeSystem.WordOf(t.Definition) is "Decimal" ? "Decimal" : "Number",
        TypeFamily.Boolean => "Boolean",
        TypeFamily.Date => $"Date ({t.DomainName ?? "date"})",
        TypeFamily.Time => $"Time ({t.DomainName ?? "time"})",
        TypeFamily.Duration => "duration",
        TypeFamily.Enum => $"enum {t.DomainName ?? "?"}",
        TypeFamily.Guid => "Guid",
        TypeFamily.Null => "null",
        TypeFamily.Entity => $"entity {t.DomainName ?? "?"}",
        TypeFamily.Value => $"value {t.DomainName ?? "?"}",
        TypeFamily.Binary => "Binary",
        null => t.DomainName ?? "?",
        _ => throw new System.Diagnostics.UnreachableException($"No description for type family '{Family(t)}'."),
    };

    /// <param name="assigning">
    /// When true, <paramref name="left"/> is the source and <paramref name="right"/> is the
    /// target. Catalog semantics: Date onto DateTime is a widen; DateTime onto Date is not.
    /// </param>
    private static bool Compatible(ExprType left, ExprType right, bool assigning = false) {
        if (Family(left) is not { } leftFamily || Family(right) is not { } rightFamily)
            return false;
        // The null rule (T-06): `null` assigns only into an optional target (#606). It compares with an optional
        // operand, or with a Text, Guid, entity, value-type or Binary operand, as C# compares them; a required
        // Number, Boolean, Date, Time, Duration or enum operand is never null, so the comparison is refused.
        if (leftFamily is TypeFamily.Null || rightFamily is TypeFamily.Null) {
            if (leftFamily == rightFamily)
                return false;
            if (assigning)
                return leftFamily is TypeFamily.Null && right.Optional;
            var (other, otherFamily) = leftFamily is TypeFamily.Null ? (right, rightFamily) : (left, leftFamily);
            return other.Optional
                || otherFamily is TypeFamily.Text or TypeFamily.Guid or TypeFamily.Entity or TypeFamily.Value or TypeFamily.Binary;
        }
        if (leftFamily is TypeFamily.Entity or TypeFamily.Value && leftFamily == rightFamily)
            return string.Equals(left.DomainName, right.DomainName, StringComparison.Ordinal);
        if (leftFamily is TypeFamily.Enum && rightFamily is TypeFamily.Enum)
            return string.Equals(left.DomainName, right.DomainName, StringComparison.Ordinal);
        if (leftFamily is TypeFamily.Enum && rightFamily is TypeFamily.Text)
            return true;
        if (rightFamily is TypeFamily.Enum && leftFamily is TypeFamily.Text)
            return true;

        if (assigning) {
            if (IsDateOnly(left) && IsDateTime(right))
                return true;
            if (IsDateTime(left) && IsDateOnly(right))
                return false;
            if (leftFamily != rightFamily)
                return false;
            // Number, Int, and Int64 widen onto Decimal at the assign site only.
            if (right.DomainName is "Decimal" && IsIntegralTypeName(left.DomainName))
                return true;
            // R5, #491: a Decimal stored into an integral type rounds the fraction away. The owner's ruling
            // allows it only when analysis proves the rounded value safe; that proof is T-12's open question
            // (2026-11-11-domain-type-model-and-numeric-rules.md, R5), so the T-08 baseline refuses it. An
            // arithmetic result or a sum carries the definition and no domain name (D1), so the name compare
            // below cannot see it; the definitions' own words can.
            if (IsDecimalWord(left) && IsIntegralWord(right))
                return false;
            if (left.DomainName is { } ln && right.DomainName is { } rn)
                return string.Equals(CanonicalName(ln), CanonicalName(rn), StringComparison.Ordinal);
            return true;
        }

        // A4: two typed operands compare within one family; equal (or absent) names across families are not enough.
        return leftFamily == rightFamily;
    }

    /// <summary>
    /// A <c>decimal</c> literal combined with <c>Number</c>, <c>Int</c>, or <c>Int64</c>.
    /// A <c>Decimal</c> property combined with a <c>Number</c> property stays legal.
    /// </summary>
    private bool ReportFractionalLiteral(
        AnalysisContext context,
        DomainExpression left, ExprType leftType,
        DomainExpression right, ExprType rightType) {
        if (left is Literal { Value: decimal } leftLit && IsIntegralTypeName(rightType.DomainName)) {
            Report(context, leftLit, FractionalLiteralMessage(leftLit, rightType.DomainName!));
            return true;
        }
        if (right is Literal { Value: decimal } rightLit && IsIntegralTypeName(leftType.DomainName)) {
            Report(context, rightLit, FractionalLiteralMessage(rightLit, leftType.DomainName!));
            return true;
        }
        return false;
    }

    private static string FractionalLiteralMessage(Literal literal, string typeName) {
        // An integer-valued literal beyond the 64-bit range (9223372036854775808, 5.0e19) is out of range,
        // not fractional (#515). 5.0 and 1.5 stay fractional: the parser keeps no spelling.
        var message = literal.Value is decimal value && decimal.Truncate(value) == value
            && (value > long.MaxValue || value < long.MinValue)
            ? $"Integer literal {value.ToString(System.Globalization.CultureInfo.InvariantCulture)} is out of range for Number (64-bit)"
            : $"Fractional literal is not legal on {typeName}. Use Decimal.";
        if (literal.Line > 0)
            message += $" (line {literal.Line}, col {literal.Col})";
        return message;
    }

    private static bool IsIntegralTypeName(string? typeName) =>
        typeName is "Number" or "Int" or "Int64";

    /// <summary>
    /// A type whose domain word is <c>Decimal</c> — the definition's word, not its declared name, so a
    /// Decimal arithmetic result or sum (no domain name) is seen too.
    /// </summary>
    private static bool IsDecimalWord(ExprType type) => DomainTypeSystem.WordOf(type.Definition) is "Decimal";

    /// <summary>A type whose domain word is integral (<c>Number</c> ≡ <c>Int64</c>, or <c>Int32</c>) — see <see cref="IsDecimalWord"/>.</summary>
    private static bool IsIntegralWord(ExprType type) =>
        DomainTypeSystem.WordOf(type.Definition) is "Number" or "Int64" or "Int32";

    private static string? CanonicalName(string? typeName) => typeName switch {
        "String" => "Text",
        "Bool" => "Boolean",
        "Int" or "Int64" => "Number",
        "Guid" => "Uuid",
        _ => typeName
    };

    private static bool MixedDateGranularity(ExprType left, ExprType right) =>
        IsDateOnly(left) && IsDateTime(right) || IsDateTime(left) && IsDateOnly(right);

    // ── untyped sites (T-05b, A1): stamped here, reported by UntypedExpressionPass ──

    /// <summary>
    /// Records that <paramref name="consumer"/> needed the type of <paramref name="expr"/> and the analyzer has none.
    /// Nothing is reported here: <see cref="UntypedExpressionPass"/> reports DMSEM006 after the passes that explain an
    /// expression with a more specific error have run, and only when none did (A1, A2).
    /// </summary>
    private void RequireTyped(
        AnalysisContext context, DomainExpression expr, ExprType type, Node consumer,
        Dictionary<string, string>? props, Dictionary<string, string>? parameters, Dictionary<string, EnumType> enumTypes) {
        var typeName = type is { Definition: null, DomainName: { } name } ? name : null;
        if (context.GetTypeLookup()?.Domain is not { } domain) {
            // No domain, so no type model and no closing pass: fail closed here.
            context.ReportError(expr, $"cannot determine the type of '{PrintedText(context, expr)}': the analysis has no domain type model",
                DomainModelDiagnosticCodes.SemanticUntypedExpression);
            return;
        }
        var reason = typeName is not null
            ? $"its type '{typeName}' {Unmodeled(domain, typeName)}"
            : UntypedReason(context, expr, props, parameters, enumTypes);
        var unknownName = typeName is null && expr switch {
            PropertyAccess { Name: var bare } => ResolvePropertyType(bare, props, parameters) is null
                && EnumsDeclaring(enumTypes, bare).Count == 0,
            ParameterAccess { Name: var parameter } => parameters?.ContainsKey(parameter) != true,
            _ => false,
        };
        context.GetOrAddMetadata(domain, () => new UntypedSitesMetadata()).Add(new UntypedSite(
            expr, consumer, typeName, $"cannot determine the type of '{PrintedText(context, expr)}': {reason}", unknownName));
    }

    /// <summary>Records that <paramref name="consumer"/>'s declared type <paramref name="typeName"/> has no definition.</summary>
    private static void RequireTypedTarget(AnalysisContext context, Node consumer, string typeName) {
        if (context.GetTypeLookup()?.Domain is not { } domain) {
            // No domain, so no type model and no closing pass: fail closed here.
            context.ReportError(consumer, $"cannot determine the type '{typeName}': the analysis has no domain type model",
                DomainModelDiagnosticCodes.SemanticUntypedExpression);
            return;
        }
        context.GetOrAddMetadata(domain, () => new UntypedSitesMetadata()).Add(new UntypedSite(
            null, consumer, typeName, $"cannot determine the type '{typeName}': it {Unmodeled(domain, typeName)}"));
    }

    private static string Unmodeled(Domain domain, string typeName) {
        var clr = RuntimeAnalysisCache.Session(domain).TypeMaps.ToClrTypeName(typeName);
        return string.Equals(clr, typeName, StringComparison.Ordinal)
            ? "cannot be modeled: no declared type or primitive mapping defines it"
            : $"cannot be modeled: it maps to the CLR type '{clr}', which the type model has no primitive for";
    }

    /// <summary>Why the analyzer has no type for <paramref name="expr"/>, in the words of the form the user wrote.</summary>
    private string UntypedReason(
        AnalysisContext context, DomainExpression expr,
        Dictionary<string, string>? props, Dictionary<string, string>? parameters, Dictionary<string, EnumType> enumTypes) {
        var noEntity = props is not EntityScope;
        switch (expr) {
            case PropertyAccess { Name: var name }:
                var enums = EnumsDeclaring(enumTypes, name);
                return enums.Count switch {
                    0 => $"'{name}' is not a property, parameter or enum member here",
                    1 => $"'{name}' is a member of enum '{enums[0]}', which this position does not take",
                    _ => $"'{name}' is a member of more than one enum ({string.Join(", ", enums)}); compare it with a property of one of them",
                };
            case ParameterAccess { Name: var name }:
                return $"'{name}' is not a declared parameter";
            case RelationshipNavigation or OwnedAccess when noEntity:
            case AnyExpr or AllExpr or NoneExpr or CountExpr or SumExpr when noEntity:
                return "there is no entity here to read a relationship from (a function body has only its parameters)";
            // #649: `n Days` reads as a path (`n`, then a hop `Days`); the author meant an amount and a unit.
            case RelationshipNavigation { RelationshipName: var head, TargetProperty: PropertyAccess { Name: var unit } }
                when Poly.DomainModeling.Libraries.Temporal.DurationUnits.IsUnit(unit)
                     && (props?.ContainsKey(head) == true || parameters?.ContainsKey(head) == true):
                return $"a duration amount is a number literal ('3 {unit}'), and '{head}' is a name; "
                       + $"a Date or DateTime property or parameter takes a whole day count directly, as '<date> + {head}'";
            case RelationshipNavigation:
                return "the path does not reach a property through to-one relationships";
            case OwnedAccess:
                return "the owned member does not resolve";
            case SumExpr:
            case AnyExpr or AllExpr or NoneExpr or CountExpr:
                return "its relationship does not resolve to an entity";
            case Add or Subtract or Multiply or Divide or Modulo:
                var operands = expr.Children.OfType<DomainExpression>()
                    .Select(o => InferType(context, o, props, parameters, enumTypes)).ToList();
                return operands.All(IsTyped)
                    ? $"no arithmetic operator is defined for '{Describe(operands[0])}' and '{Describe(operands[1])}'"
                    : "an operand has no type";
            case MatchExpr:
                return "an arm value has no type";
            case FunctionCall call:
                return FunctionAnalysis.Find(context, call.Name) is null
                    && BuiltinFunctions.Find(context.GetTypeLookup()?.Domain, call.Name) is null
                    ? $"'{call.Name}' is not a declared function with a return type"
                    : "its return type cannot be modeled";
            default:
                return "the analyzer has no type rule for this form";
        }
    }

    private static void Report(AnalysisContext context, Node where, string message) =>
        context.ReportError(where, message, DomainModelDiagnosticCodes.SemanticTypeCompatibility);
}