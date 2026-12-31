using System.Globalization;

using Poly.DomainModeling.Ontology;
using Poly.Grammar;

using Action = Poly.DomainModeling.Ontology.Action;
using ValueType = Poly.DomainModeling.Ontology.ValueType;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology.Constraints;

namespace Poly.Extensions.Dsl;

/// <summary>An expression printed as DSL text, or the printer's no-mapping error.</summary>
public union ExpressionPrintResult(PrintedExpressionText, ExpressionPrintFailure);

/// <summary>A single expression's DSL spelling.</summary>
public sealed record PrintedExpressionText(string Text);

/// <summary>The printer's error when the session has no print mapping for the expression.</summary>
public sealed record ExpressionPrintFailure(Exception Error);

/// <summary>
/// Canonical printer for the product Poly DSL (domain-graph walk).
/// GI-6: expression print resolves binders → Grammar <c>Printer</c> →
/// <see cref="DslTokenWriter"/>; this type remains the product print façade.
/// Converts a committed <see cref="Domain"/> to stable, deterministic .poly text.
///
/// Output is idempotent: printing the same domain twice produces identical text.
/// No event/publish/subscribe output (these were removed from the product surface).
/// Relationships are printed as inline navigation properties on the source entity
/// (N1 form only): "orders: many Order". The legacy top-level
/// "relationship Name from ... to ..." form is not printed and is not accepted by the parser.
/// </summary>
public sealed partial class DomainDslPrinter {
    private static string VisibilityMark(Visibility visibility, string kind) => visibility switch {
        Visibility.Public => $": public {kind}",
        Visibility.Internal => $": internal {kind}",
        _ => $": {kind}",
    };

    private static string VisibilityPrefix(Visibility visibility) => visibility switch {
        Visibility.Public => "public ",
        Visibility.Internal => "internal ",
        _ => "",
    };

    private readonly StringBuilder _sb = new();
    private readonly AnnotationRegistry? _annotations;
    private readonly ExpressionPrintRegistry _expressionBinders = new();
    private readonly Printer<DslToken, DslTokenKind> _printTable;
    private readonly IReadOnlyList<string> _implicitIds = [];

    /// <summary>Creates a printer with the default (empty) session.</summary>
    public DomainDslPrinter() : this(DomainSession.ForExtensions([])) {
    }

    /// <summary>Creates a printer with an annotation registry for facet printing.</summary>
    public DomainDslPrinter(AnnotationRegistry annotations) {
        ArgumentNullException.ThrowIfNull(annotations);
        var language = DslGrammar.LanguageFor(annotations, new ExpressionFormRegistry());
        _annotations = annotations;
        new ExpressionFormRegistry().ContributePrintMappings(_expressionBinders);
        CoreExpressionPrintBinders.Register(_expressionBinders);
        _printTable = language.Printer;
    }

    /// <summary>
    /// Creates a printer that omits the <c>uses</c> block when the domain's extension list equals
    /// <paramref name="implicitIds"/> (the set a document that lists no <c>uses</c> is seeded with).
    /// </summary>
    public DomainDslPrinter(DomainSession session, IReadOnlyList<string> implicitIds) : this(session) {
        ArgumentNullException.ThrowIfNull(implicitIds);
        _implicitIds = implicitIds;
    }

    public DomainDslPrinter(DomainSession session) {
        ArgumentNullException.ThrowIfNull(session);
        _annotations = session.Annotations;
        session.ExpressionForms.ContributePrintMappings(_expressionBinders);
        CoreExpressionPrintBinders.Register(_expressionBinders);
        _printTable = DslGrammar.LanguageFor(session.Annotations, session.ExpressionForms).Printer;
    }

    /// <summary>
    /// Prints the domain to .poly text.
    /// </summary>
    public string Print(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        _sb.Clear();

        _sb.AppendLine(_printTable.Print(
            "document",
            "header",
            fills: new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = domain.Name }));
        foreach (var extensionId in UsesToPrint(domain)) {
            var seeded = domain.ImportedContracts.FirstOrDefault(contract =>
                string.Equals(contract.UsesId, extensionId, StringComparison.Ordinal));
            if (seeded?.Pin is { Length: > 0 } pin) {
                _sb.AppendLine(_printTable.Print(
                    "uses",
                    "pinned",
                    fills: new Dictionary<string, string>(StringComparer.Ordinal) {
                        ["id"] = extensionId,
                        ["version"] = pin,
                    }));
                continue;
            }
            _sb.AppendLine(_printTable.Print(
                "uses",
                "id",
                fills: new Dictionary<string, string>(StringComparer.Ordinal) { ["id"] = extensionId }));
        }
        _sb.AppendLine();

        // Kind-grouped (enums, value types, entities, functions, contracts, bindings), each kind in model order.
        foreach (var enumType in domain.Types.OfType<EnumType>()) {
            PrintEnumType(enumType);
            _sb.AppendLine();
        }

        foreach (var namedType in domain.Types.OfType<NamedConstrainedType>()) {
            PrintNamedConstrainedType(namedType);
            _sb.AppendLine();
        }

        foreach (var valueType in domain.Types.OfType<ValueType>()) {
            PrintValueType(valueType);
            _sb.AppendLine();
        }

        foreach (var entity in domain.Types.OfType<Entity>()) {
            PrintEntity(entity);
            _sb.AppendLine();
        }

        foreach (var view in domain.Views) {
            PrintView(view);
            _sb.AppendLine();
        }

        foreach (var hub in domain.Hubs) {
            PrintHub(hub);
            _sb.AppendLine();
        }

        foreach (var port in domain.Ports) {
            PrintPort(port);
            _sb.AppendLine();
        }

        foreach (var seed in domain.Seeds) {
            PrintSeed(seed);
            _sb.AppendLine();
        }

        foreach (var function in domain.Functions) {
            PrintFunction(function);
            _sb.AppendLine();
        }

        // A contract seeded by `uses <id>` is the export-package reference, already printed
        // on the uses line; only body-authored blocks print here.
        foreach (var contract in domain.ImportedContracts
                     .Where(c => c.UsesId is null || !domain.Extensions.Contains(c.UsesId, StringComparer.Ordinal))) {
            PrintContract(contract);
            _sb.AppendLine();
        }

        return _sb.ToString().TrimEnd() + "\n";
    }

    // Interim (until C stops recording implicit ids in Domain.Extensions): a document that lists no
    // `uses` is seeded with the implicit set, so an extension list equal to it (ordinal, `temporal`
    // aside) reads back identically without the lines and is not printed. A pinned `uses <id> <v>`
    // is authored, never seeded, so it always prints.
    private IEnumerable<string> UsesToPrint(Domain domain) {
        var extensions = domain.Extensions
            .Where(id => !string.Equals(id, LibraryCatalog.TemporalId, StringComparison.Ordinal))
            .ToList();
        var implicitIds = _implicitIds
            .Where(id => !string.Equals(id, LibraryCatalog.TemporalId, StringComparison.Ordinal));
        var anyPinned = domain.ImportedContracts.Any(c =>
            c.Pin is { Length: > 0 } && c.UsesId is not null && extensions.Contains(c.UsesId, StringComparer.Ordinal));
        return !anyPinned && extensions.SequenceEqual(implicitIds, StringComparer.Ordinal) ? [] : extensions;
    }

    // The parser reads a bare identifier or a string literal here; anything the scanner would
    // not read back as one identifier (a keyword, a digit-first or punctuated value) is quoted.
    private static string IdentifierOrStringLiteral(string value) =>
        DslTokenReader.IsIdentifier(value) ? value : $"\"{EscapeStringLiteral(value)}\"";

    /// <summary>The authored spelling of a type reference (named type or property reference), else its canonical type name.</summary>
    private static string PrintTypeName(DomainTypeReference type) =>
        type.NamedType
        ?? (type.ReferenceOwner is not null ? $"{type.ReferenceOwner}.{type.ReferenceMember}" : type.TypeName);

    /// <summary>
    /// Canonical identity for one action fragment as it is lowered into a dispatched
    /// stage body: the action's effects, require gates, and parameter list, plus the
    /// source stage's policies and OnExit effects (all inlined into that one body).
    /// Two fragments with the same text lower to the same body and may share a
    /// stage-set guard. The action name and source-stage name are excluded — they
    /// are the group key and the guard, not part of the lowered body.
    /// </summary>
    internal string PrintActionFragmentKey(Action action, Stage? sourceStage) {
        _sb.Clear();
        _sb.Append("params:");
        foreach (var p in action.Parameters)
            _sb.Append(p.Name).Append(':').Append(p.Type.TypeName).Append(',');
        _sb.AppendLine();
        _sb.Append("require:");
        foreach (var policy in action.Policies)
            _sb.Append(policy.IsInlineGuard
                ? "guard:" + (policy.HasAuthoredName ? policy.Name + "=" : "") + PrintExpression(policy.Expression)
                : policy.Name).Append(',');
        _sb.AppendLine();
        _sb.AppendLine("effects:");
        foreach (var effect in action.Effects)
            PrintEffect(effect, "  ");
        _sb.AppendLine("stagePolicies:");
        if (sourceStage is not null)
            foreach (var policy in sourceStage.Policies)
                _sb.Append(policy.Name).Append(',');
        _sb.AppendLine("onExit:");
        if (sourceStage is not null)
            foreach (var effect in sourceStage.OnExitEffects)
                PrintEffect(effect, "  ");
        return _sb.ToString();
    }

    /// <summary>
    /// Prints a single expression as DSL text (e.g. <c>Height &gt; 100</c>) — the same spelling
    /// the parser accepts. Readers must not surface the AST record shape.
    /// </summary>
    public string PrintExpressionText(DomainExpression expression) {
        ArgumentNullException.ThrowIfNull(expression);
        return PrintExpression(expression);
    }

    /// <summary>
    /// The failure-returning form of <see cref="PrintExpressionText"/>: the printer's error
    /// when the expression has no print mapping in this session, instead of throwing it to the caller.
    /// </summary>
    public ExpressionPrintResult TryPrintExpressionText(DomainExpression expression) {
        ArgumentNullException.ThrowIfNull(expression);
        try {
            return new PrintedExpressionText(PrintExpression(expression));
        }
        // LOCAL: a no-mapping error unwinds to this entry point, which turns it into the failure case;
        // it never crosses the printer's public API.
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) {
            return new ExpressionPrintFailure(ex);
        }
    }

    /// <summary>
    /// Table print for a bound expression: Grammar <see cref="Printer{TToken,TTokenKind}"/>
    /// → <see cref="DslTokenWriter"/>. A binder-supplied fill carries the pack spelling
    /// (e.g. <c>MAGIC</c>, <c>12 days</c>); otherwise the built-in per-type fill supplies
    /// identifier/literal text. Returns null when no binder matches (dispatch fallback).
    /// </summary>
    private string? TryPrintBoundExpression(DomainExpression expr) {
        if (!_expressionBinders.TryMap(expr, out var binding))
            return null;
        return _printTable.Print(
            binding.Rule,
            binding.Pattern,
            binding.Fill ?? (binding.NamedFills is null ? ctx => FillPrimaryText(ctx, expr) : null),
            binding.NamedFills);
    }

    private void FillPrimaryText(PrintContext<DslToken, DslTokenKind> ctx, DomainExpression expr) {
        switch (expr) {
            case PropertyAccess p:
                ctx.Emit(p.Name);
                return;
            case ParameterAccess p:
                ctx.Emit(p.Name);
                return;
            case Literal l:
                ctx.Emit(PrintLiteral(l));
                return;
            default:
                throw new InvalidOperationException(
                    $"Expression type '{expr.GetType().Name}' has no table print fill.");
        }
    }

    private static string PrintLiteral(Literal literal) {
        if (literal.Value is null) return "null";
        if (literal.Value is bool b) return b ? "true" : "false";
        if (literal.Value is string s) return $"\"{EscapeStringLiteral(s)}\"";
        if (literal.Value is double d) return WithFractionMarker(DslNumberText.Format(d));
        if (DslNumberText.IsNumber(literal.Value)) return DslNumberText.Format(literal.Value);
        return Convert.ToString(literal.Value, CultureInfo.InvariantCulture) ?? "null";
    }

    /// <summary>A double prints visibly fractional (<c>3.0</c>); the reader folds an integral one back to a long.</summary>
    private static string WithFractionMarker(string plain) =>
        plain.Contains('.', StringComparison.Ordinal) ? plain : plain + ".0";

    /// <summary>Escapes <c>\</c> and <c>"</c> for double-quoted DSL string literals.</summary>
    public static string EscapeStringLiteral(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
             .Replace("\"", "\\\"", StringComparison.Ordinal);

    /// <summary>
    /// Prints a single expression tree (not wrapped in a full domain).
    /// Public entry point for test use.
    /// </summary>
    public string PrintTestExpression(DomainExpression expr) {
        return PrintExpression(expr);
    }

    private static string PrintComparisonKind(ComparisonKind kind) => kind switch {
        ComparisonKind.Equal => "is",
        ComparisonKind.NotEqual => "is not",
        ComparisonKind.LessThan => "<",
        ComparisonKind.LessThanOrEqual => "<=",
        ComparisonKind.GreaterThan => ">",
        ComparisonKind.GreaterThanOrEqual => ">=",
        _ => "?",
    };

    /// <summary>
    /// <see cref="RequiredConstraint"/> is not a DSL word. A property is required
    /// unless it is marked <c>optional</c>, so the printer omits that node.
    /// </summary>
    private void AppendPrintedConstraints(IEnumerable<Constraint> constraints) {
        foreach (var c in constraints) {
            if (!ConstraintKinds.Of(c).HasPrintForm)
                continue;
            _sb.Append(' ');
            _sb.Append(PrintConstraint(c));
        }
    }

    private static string PrintLiteralValue(object? value) => value switch {
        null => "null",
        true => "true",
        false => "false",
        string s => $"\"{EscapeStringLiteral(s)}\"",
        double d => WithFractionMarker(DslNumberText.Format(d)),
        _ when DslNumberText.IsNumber(value) => DslNumberText.Format(value),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null",
    };
}