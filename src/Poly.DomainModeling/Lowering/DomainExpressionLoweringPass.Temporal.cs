using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Libraries.Temporal;
using Poly.DomainModeling.Ontology;
using Poly.Interpretation;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Ontology.Constraints;

namespace Poly.DomainModeling.Lowering;

// Temporal operands of a comparison: a DateTime value is compared as its UTC instant (#569, #1550).

public sealed partial class DomainExpressionLoweringPass {
    /// <summary>The comparisons that order values: <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c>, <c>&gt;=</c>.</summary>
    private static bool IsInstantOrdering(ComparisonKind kind) =>
        kind is ComparisonKind.LessThan or ComparisonKind.LessThanOrEqual
            or ComparisonKind.GreaterThan or ComparisonKind.GreaterThanOrEqual;

    /// <summary>Every ordering and equality comparison between DateTime values compares their instants.</summary>
    private static bool IsInstantComparison(ComparisonKind kind) =>
        IsInstantOrdering(kind) || kind is ComparisonKind.Equal or ComparisonKind.NotEqual;

    /// <summary>
    /// #569/#1550: every DateTime comparison reads each operand as the instant it names through the one
    /// <c>Poly.Runtime.DateTimeInstant.ToUtc</c> helper (the same rule the EF column converter writes and
    /// reads, #937). <c>DateTime</c>'s operators compare Ticks and ignore Kind, so a <c>Local</c> value,
    /// an action parameter, or an <c>Unspecified</c> stored value was compared on the wrong clock against a
    /// UTC-normalized one. The normalization is part of the module body, which the interpreter and the
    /// printed C# both run, so the two sides cannot disagree.
    /// </summary>
    private Node AsUtcInstant(
        DomainExpression operand, Node value, List<Node> presenceGuards, bool preserveNull) {
        if (!TryDateTimeRead(operand, out var optional))
            return value;
        // An equal/not-equal against an absent optional is a lifted comparison: keep the null through the
        // nullable helper. An ordering against an absent value is false on every door (C#'s lifted comparison),
        // so an ordering normalizes through Value behind the same absence guard the hop reads use.
        if (optional && !preserveNull) {
            presenceGuards.Add(new NotEqual(value, new Constant(null!)));
            return ToUtc(new Member(value, "Value"));
        }
        return ToUtc(value);
    }

    private static Node ToUtc(Node value) =>
        new Invoke(
            new Member(new TypeReference("Poly.Runtime.DateTimeInstant"), "ToUtc"),
            value);

    /// <summary>True when <paramref name="expr"/> reads a DateTime value a caller can hand in with a Kind.</summary>
    private bool TryDateTimeRead(DomainExpression expr, out bool optional) {
        optional = false;
        switch (expr) {
            case PropertyAccess property when IsDateTimeProperty(property.Name):
                if (_actionParameterNames?.Contains(property.Name) != true) {
                    optional = SourceProperty(property.Name)?.Constraints.OfType<OptionalConstraint>().Any() == true;
                    return true;
                }
                return TryDateTimeParameter(property.Name, out optional);
            case ParameterAccess parameter when IsDateTimeProperty(parameter.Name):
                return TryDateTimeParameter(parameter.Name, out optional);
            // An add preserves the Kind of the value it offsets; analysis rejects an offset on an optional date (#648).
            case DateOperation { Kind: not DateOperationKind.DiffDays } operation:
                return TryDateTimeRead(operation.Date, out _);
            case RelationshipNavigation navigation when TryResolvePathLeaf(navigation, out _, out var pathProperty)
                && pathProperty is not null:
                optional = !EntityStructureAnalyzer.IsRequired(pathProperty);
                return IsDateTimeType(pathProperty.Type.TypeName);
            default:
                return false;
        }
    }

    /// <summary>The declared parameter of the action being lowered, when it is a DateTime; a name it does not declare
    /// is not a parameter read this pass can type, so it is left as it is.</summary>
    private bool TryDateTimeParameter(string name, out bool optional) {
        optional = false;
        var parameter = CurrentAction()?.Parameters
            .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal));
        if (parameter is null)
            return false;
        optional = parameter.Constraints.OfType<OptionalConstraint>().Any();
        return true;
    }

    private Poly.DomainModeling.Ontology.Action? CurrentAction() {
        if (_context.ActionName is not { } actionName)
            return null;
        var entity = _context.ActionEntityName is { } owner
            ? EntityOf(owner)
            : SourceEntity();
        return entity?.Actions.Concat(entity.Stages.SelectMany(s => s.Actions))
            .FirstOrDefault(a => string.Equals(a.Name, actionName, StringComparison.Ordinal));
    }

    private static bool IsDateTimeType(string? typeName) => typeName is "DateTime" or "Timestamp";

    /// <summary>
    /// The property the subject exposes wins: a path-prefix leaf is typed by the entity the hop landed on
    /// (<see cref="SourceEntity"/>), not by this entity's property that happens to share its name.
    /// </summary>
    private bool IsDateTimeProperty(string name) =>
        IsDateTimeType(SourceProperty(name)?.Type.TypeName ?? _propertyTypeResolver?.Invoke(name));
}