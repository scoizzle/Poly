using System.Globalization;
using System.Text;

using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Dispatch;
using Poly.DomainModeling.Libraries.Temporal;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;
using Add = Poly.DomainModeling.Ontology.Add;
using And = Poly.DomainModeling.Ontology.And;
using Divide = Poly.DomainModeling.Ontology.Divide;
using Modulo = Poly.DomainModeling.Ontology.Modulo;
using Multiply = Poly.DomainModeling.Ontology.Multiply;
using Negate = Poly.DomainModeling.Ontology.Negate;
using Not = Poly.DomainModeling.Ontology.Not;
using Or = Poly.DomainModeling.Ontology.Or;
using Subtract = Poly.DomainModeling.Ontology.Subtract;

namespace Poly.DomainModeling.Ontology;

/// <summary>
/// Neutral structural expression and constraint printer owned by DomainModeling: the canonical text
/// diagnostics, contract fingerprints and lowering keys use without reference to any front end's
/// token or grammar types. Its output matches the product DSL spelling for the core and temporal
/// vocabulary; library expressions with no neutral spelling fail closed.
/// </summary>
public static class StructuralExpressionPrinter {
    /// <summary>Prints one expression including the temporal vocabulary's spellings.</summary>
    public static string PrintExpression(DomainExpression expression) =>
        PrintExpression(expression, allowTemporal: true);

    /// <summary>
    /// Prints one expression; with <paramref name="allowTemporal"/> false a temporal or unknown library
    /// expression fails closed (the session that lacks the library's forms cannot print it).
    /// </summary>
    internal static string PrintExpression(DomainExpression expression, bool allowTemporal) =>
        PrintExpression(expression, allowTemporal, comparisonUsesIs: null);

    /// <summary>
    /// Prints one expression as human-facing guard text. An equality comparison whose
    /// analysis stamp marks it an enum check prints <c>is</c>; every other equality prints
    /// <c>==</c>. The DSL printer stays the canonical round-trip spelling.
    /// </summary>
    internal static string PrintGuardExpression(
        DomainExpression expression, INodeMetadataProvider analysis) {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(analysis);
        return PrintExpression(expression, allowTemporal: true, comparisonUsesIs: comparison => {
            var stamp = analysis.GetMetadata<GuardComparisonMetadata>(comparison)
                ?? throw new InvalidOperationException(
                    $"Equality comparison '{comparison.GetType().Name}' has no GuardComparisonMetadata stamp; guard text cannot be rendered safely.");
            return stamp.IsEnumComparison || stamp.IsNullComparison;
        });
    }

    private static string PrintExpression(
        DomainExpression expression, bool allowTemporal, Func<Comparison, bool>? comparisonUsesIs) {
        ArgumentNullException.ThrowIfNull(expression);
        return new ExpressionPrinter(allowTemporal, comparisonUsesIs).Run(expression);
    }

    /// <summary>Prints one constraint in the canonical product DSL spelling.</summary>
    internal static string PrintConstraint(Constraint constraint) {
        ArgumentNullException.ThrowIfNull(constraint);
        return ConstraintKinds.Of(constraint).Print?.Invoke(constraint, PrintHost.Instance)
            ?? $"?{constraint.GetType().Name}";
    }

    /// <summary>
    /// The canonical identity of one action fragment lowered into a dispatched stage body: the action's
    /// effects, require gates and parameter list, plus the source stage's policies and OnExit effects.
    /// </summary>
    internal static string PrintActionFragmentKey(Action action, Stage? sourceStage) {
        ArgumentNullException.ThrowIfNull(action);
        var sb = new StringBuilder();
        sb.Append("params:");
        foreach (var p in action.Parameters)
            sb.Append(p.Name).Append(':').Append(p.Type.TypeName).Append(',');
        sb.AppendLine();
        sb.Append("require:");
        foreach (var policy in action.Policies)
            sb.Append(policy.IsInlineGuard
                ? "guard:" + (policy.HasAuthoredName ? policy.Name + "=" : "") + PrintExpression(policy.Expression, true)
                : policy.Name).Append(',');
        sb.AppendLine();
        sb.AppendLine("effects:");
        foreach (var effect in action.Effects)
            PrintEffect(sb, effect, "  ");
        sb.AppendLine("stagePolicies:");
        if (sourceStage is not null)
            foreach (var policy in sourceStage.Policies)
                sb.Append(policy.Name).Append(',');
        sb.AppendLine("onExit:");
        if (sourceStage is not null)
            foreach (var effect in sourceStage.OnExitEffects)
                PrintEffect(sb, effect, "  ");
        return sb.ToString();
    }

    /// <summary>Escapes <c>\</c> and <c>"</c> for double-quoted text literals.</summary>
    public static string EscapeStringLiteral(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
             .Replace("\"", "\\\"", StringComparison.Ordinal);

    private static void PrintEffect(StringBuilder sb, Effect effect, string indent) {
        EffectPrinter.Run(sb, effect, indent);
    }

    private static void PrintConditionalEffect(StringBuilder sb, ConditionalEffect ce, string indent) {
        sb.AppendLine("if (" + PrintExpression(ce.Condition) + ") {");
        foreach (var sub in ce.ThenEffects) {
            sb.Append(indent);
            sb.Append("    ");
            PrintEffect(sb, sub, indent + "  ");
        }
        sb.Append(indent);
        sb.Append('}');

        if (ce.ElseEffects is { Count: > 0 }) {
            if (ce.ElseEffects is [ConditionalEffect nestedOnly]) {
                sb.AppendLine();
                sb.Append(indent);
                sb.Append("else ");
                PrintConditionalEffect(sb, nestedOnly, indent);
                return;
            }

            sb.AppendLine();
            sb.Append(indent);
            sb.AppendLine("else {");
            foreach (var sub in ce.ElseEffects) {
                sb.Append(indent);
                sb.Append("    ");
                PrintEffect(sb, sub, indent + "  ");
            }
            sb.Append(indent);
            sb.Append('}');
        }

        sb.AppendLine();
    }

    private sealed class ExpressionPrinter : DomainExpressionDispatch<string> {
        private readonly bool _allowTemporal;
        private readonly Func<Comparison, bool>? _comparisonUsesIs;
        private DomainExpression? _current;

        public ExpressionPrinter(bool allowTemporal, Func<Comparison, bool>? comparisonUsesIs) {
            _allowTemporal = allowTemporal;
            _comparisonUsesIs = comparisonUsesIs;
        }

        public string Run(DomainExpression expr) {
            _current = expr;
            return Route(expr);
        }

        protected override string Default() =>
            throw new InvalidOperationException(
                $"Cannot print expression type '{_current?.GetType().Name}': no registered print binder or pattern.");

        protected override string Library(DomainExpression expr) {
            if (_allowTemporal) {
                switch (expr) {
                    case Now:
                        return "Now";
                    case Today:
                        return "Today";
                    case Duration duration:
                        return $"{NumberText.Format(duration.Amount)} {DurationForm.Spell(DurationForm.ToKind(duration.Unit))}";
                    case DateOperation dateOperation:
                        return PrintDateOperation(dateOperation);
                }
            }
            return Default();
        }

        private string PrintDateOperation(DateOperation dOp) {
            var offset = dOp.Offset is Literal lit
                ? Convert.ToInt64(lit.Value, CultureInfo.InvariantCulture)
                : throw new InvalidOperationException(
                    $"Cannot print DateOperation: offset is '{dOp.Offset.GetType().Name}', not a literal.");
            var isSubtract = offset < 0;
            var amount = isSubtract ? -offset : offset;
            var unit = DurationForm.Spell(dOp.Kind);
            var date = dOp.Date switch {
                Now => "Now",
                Today => "Today",
                PropertyAccess p => p.Name,
                _ => throw new InvalidOperationException(
                    $"Cannot print DateOperation date '{dOp.Date.GetType().Name}': no DSL spelling."),
            };
            return $"{date} {(isSubtract ? "-" : "+")} {NumberText.Format(amount)} {unit}";
        }

        private string Operand(DomainExpression operand, OperandPosition position) =>
            ExpressionGrouping.NeedsGroup(operand, position) ? $"({Route(operand)})" : Route(operand);

        protected override string PropertyAccess(PropertyAccess p) => p.Name;
        protected override string ParameterAccess(ParameterAccess p) => p.Name;
        protected override string ActorReference(ActorReference a) => "actor";
        protected override string ActorHasRole(ActorHasRole a) =>
            $"actor has role \"{EscapeStringLiteral(a.Role)}\"";
        protected override string QualifiedPolicyReference(QualifiedPolicyReference q) =>
            $"{q.EntityName}.{q.PolicyName}";
        protected override string MemberAccess(MemberAccess m) => $"{Route(m.Target)}.{m.MemberName}";
        protected override string Literal(Literal l) => PrintLiteral(l);

        protected override string OwnedAccess(OwnedAccess o) =>
            $"{o.OwnedName} {Route(o.Inner)}";

        protected override string RelationshipNavigation(RelationshipNavigation r) {
            var rel = r.RelationshipName;
            var body = r.TargetProperty;
            if (body is PropertyAccess pa)
                return $"{rel} {pa.Name}";
            if (body is Comparison comp && comp.Left is PropertyAccess path)
                return $"{rel} {path.Name} {PrintComparisonKind(comp)} {Operand(comp.Right, OperandPosition.PathComparisonRight)}";
            return $"{rel} where {Operand(body, OperandPosition.WhereBody)}";
        }

        protected override string Comparison(Comparison c) =>
            $"{Operand(c.Left, OperandPosition.ComparisonLeft)} {PrintComparisonKind(c)} {Operand(c.Right, OperandPosition.ComparisonRight)}";

        private string PrintComparisonKind(Comparison comparison) {
            var kind = comparison.Kind;
            return kind switch {
                ComparisonKind.Equal => _comparisonUsesIs?.Invoke(comparison) == false ? "==" : "is",
                ComparisonKind.NotEqual => _comparisonUsesIs?.Invoke(comparison) == false ? "!=" : "is not",
                ComparisonKind.LessThan => "<",
                ComparisonKind.LessThanOrEqual => "<=",
                ComparisonKind.GreaterThan => ">",
                ComparisonKind.GreaterThanOrEqual => ">=",
                _ => "?",
            };
        }

        protected override string And(And a) =>
            $"({Operand(a.Left, OperandPosition.AndLeft)} and {Route(a.Right)})";

        protected override string Or(Or o) =>
            $"({Route(o.Left)} or {Route(o.Right)})";

        protected override string Not(Not n) =>
            $"not {Operand(n.Operand, OperandPosition.NotOperand)}";

        protected override string Add(Add a) =>
            $"({Operand(a.Left, OperandPosition.AdditiveLeft)} + {Operand(a.Right, OperandPosition.ArithmeticOperand)})";

        protected override string Subtract(Subtract s) =>
            $"({Operand(s.Left, OperandPosition.AdditiveLeft)} - {Operand(s.Right, OperandPosition.ArithmeticOperand)})";

        protected override string Multiply(Multiply m) =>
            $"({Operand(m.Left, OperandPosition.ArithmeticOperand)} * {Operand(m.Right, OperandPosition.ArithmeticOperand)})";

        protected override string Divide(Divide d) =>
            $"({Operand(d.Left, OperandPosition.ArithmeticOperand)} / {Operand(d.Right, OperandPosition.ArithmeticOperand)})";

        protected override string Negate(Negate n) =>
            $"-{Operand(n.Operand, OperandPosition.NegateOperand)}";

        protected override string Modulo(Modulo m) =>
            $"({Operand(m.Left, OperandPosition.ArithmeticOperand)} % {Operand(m.Right, OperandPosition.ArithmeticOperand)})";

        protected override string Exists(Exists e) =>
            $"{Route(e.Target)} exists";

        protected override string NotExists(NotExists n) =>
            $"not {Route(n.Target)} exists";

        protected override string AnyExpr(AnyExpr a) =>
            $"any {a.RelationshipName} where {Operand(a.Body, OperandPosition.WhereBody)}";

        protected override string AllExpr(AllExpr a) =>
            $"all {a.RelationshipName} where {Operand(a.Body, OperandPosition.WhereBody)}";

        protected override string NoneExpr(NoneExpr n) =>
            $"none {n.RelationshipName} where {Operand(n.Body, OperandPosition.WhereBody)}";

        protected override string CountExpr(CountExpr c) =>
            c.Body is not null
                ? $"count {c.RelationshipName} where {Operand(c.Body, OperandPosition.WhereBody)}"
                : $"count {c.RelationshipName}";

        protected override string MatchExpr(MatchExpr m) =>
            "match { "
            + string.Join(", ", m.Arms.Select(a => $"{Route(a.Condition)} -> {Route(a.Value)}")
                .Append($"else -> {Route(m.Else)}"))
            + " }";

        protected override string FunctionCall(FunctionCall f) =>
            $"{f.Name}({string.Join(", ", f.Arguments.Select(Route))})";

        protected override string SumExpr(SumExpr s) =>
            $"sum {s.RelationshipName} {s.PropertyName}";
    }

    private static string PrintLiteral(Literal literal) {
        if (literal.Value is null) return "null";
        if (literal.Value is bool b) return b ? "true" : "false";
        if (literal.Value is string s) return $"\"{EscapeStringLiteral(s)}\"";
        if (literal.Value is double d) return WithFractionMarker(NumberText.Format(d));
        if (NumberText.IsNumber(literal.Value)) return NumberText.Format(literal.Value);
        return Convert.ToString(literal.Value, CultureInfo.InvariantCulture) ?? "null";
    }

    private static string WithFractionMarker(string plain) =>
        plain.Contains('.', StringComparison.Ordinal) ? plain : plain + ".0";

    private static string PrintLiteralValue(object? value) => value switch {
        null => "null",
        true => "true",
        false => "false",
        string s => $"\"{EscapeStringLiteral(s)}\"",
        double d => WithFractionMarker(NumberText.Format(d)),
        _ when NumberText.IsNumber(value) => NumberText.Format(value),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null",
    };

    private sealed class PrintHost : IConstraintPrintHost {
        public static PrintHost Instance { get; } = new();

        public string Expression(DomainExpression expression) => PrintExpression(expression);

        public string Literal(object? value) => PrintLiteralValue(value);

        public string Number(object value) => NumberText.Format(value);

        public string Bound(object? bound) => bound switch {
            null => "",
            _ when NumberText.IsNumber(bound) => NumberText.Format(bound),
            _ => Convert.ToString(bound, CultureInfo.InvariantCulture) ?? "",
        };

        public string EscapeString(string value) => EscapeStringLiteral(value);
    }

    private sealed class EffectPrinter : EffectDispatch<object?> {
        private readonly StringBuilder _sb;
        private string _indent = "";

        private EffectPrinter(StringBuilder sb) => _sb = sb;

        public static void Run(StringBuilder sb, Effect effect, string indent) {
            new EffectPrinter(sb) { _indent = indent }.Route(effect);
        }

        protected override object? StageTransition(StageTransitionEffect ste) {
            _sb.Append("transition to ");
            _sb.Append(ste.TargetStage.StageName);
            _sb.AppendLine();
            return null;
        }

        protected override object? Assign(AssignEffect ae) {
            _sb.Append("assign ");
            _sb.Append(PrintExpression(ae.Target));
            _sb.Append(" to ");
            _sb.Append(PrintExpression(ae.Value));
            _sb.AppendLine();
            return null;
        }

        protected override object? Composite(CompositeEffect ce) {
            foreach (var sub in ce.Effects)
                Run(_sb, sub, _indent);
            return null;
        }

        protected override object? Conditional(ConditionalEffect ce) {
            PrintConditionalEffect(_sb, ce, _indent);
            return null;
        }

        protected override object? CreateEntityInstance(CreateEntityInstance create) {
            if (create.RelationshipName is not null) {
                _sb.Append("create in ");
                _sb.Append(create.RelationshipName);
                _sb.Append(" {");
            }
            else {
                _sb.Append("create ");
                _sb.Append(create.Type.TypeName);
                _sb.Append(" {");
            }
            var first = true;
            foreach (var init in create.Initializers) {
                _sb.Append(' ');
                _sb.Append(init.PropertyName);
                _sb.Append(": ");
                _sb.Append(PrintExpression(init.Expression));
                first = false;
            }
            if (!first) _sb.Append(' ');
            _sb.AppendLine("}");
            return null;
        }

        protected override object? CreateEntityInRelationship(CreateEntityInRelationshipEffect createIn) {
            _sb.Append("create in ");
            _sb.Append(createIn.RelationshipName);
            _sb.Append(" {");
            var firstInit = true;
            foreach (var init in createIn.Initializers) {
                _sb.Append(' ');
                _sb.Append(init.PropertyName);
                _sb.Append(": ");
                _sb.Append(PrintExpression(init.Expression));
                firstInit = false;
            }
            if (!firstInit) _sb.Append(' ');
            _sb.AppendLine("}");
            return null;
        }

        protected override object? InvokeAction(InvokeActionEffect invoke) {
            _sb.Append("invoke ");
            if (invoke.TargetRelationship is not null) {
                _sb.Append(invoke.TargetRelationship);
                _sb.Append('.');
            }
            _sb.Append(invoke.ActionName);
            if (invoke.ParameterBindings.Count > 0) {
                _sb.Append('(');
                var firstBinding = true;
                foreach (var binding in invoke.ParameterBindings) {
                    if (!firstBinding) _sb.Append(", ");
                    _sb.Append(binding.PropertyName);
                    _sb.Append(": ");
                    _sb.Append(PrintExpression(binding.Expression));
                    firstBinding = false;
                }
                _sb.Append(')');
            }
            _sb.AppendLine();
            return null;
        }

        protected override object? Link(LinkEffect le) {
            _sb.Append("link ").Append(le.RelationshipName).Append(" to ")
                .Append(PrintExpression(le.Target)).AppendLine();
            return null;
        }

        protected override object? Unlink(UnlinkEffect ue) {
            _sb.Append("unlink ").Append(ue.RelationshipName).Append(" from ")
                .Append(PrintExpression(ue.Target)).AppendLine();
            return null;
        }

        protected override object? ForEach(ForEachEffect fe) {
            _sb.Append($"for {fe.BinderName} in {fe.RelationshipName}");
            if (fe.Where is not null)
                _sb.Append(" where ").Append(PrintExpression(fe.Where));
            _sb.AppendLine(" {");
            foreach (var sub in fe.Body) {
                _sb.Append(_indent);
                _sb.Append("    ");
                PrintEffect(_sb, sub, _indent + "  ");
            }
            _sb.Append(_indent);
            _sb.AppendLine("}");
            return null;
        }

        protected override object? ForEachInvoke(ForEachInvokeEffect efe) {
            _sb.Append($"for {efe.RelationshipName} as {efe.BinderName}");
            switch (efe.Predicate) {
                case ForEachNamedPolicy { PolicyName: var policyName }:
                    _sb.Append($" where {efe.BinderName} {policyName}");
                    break;
                case ForEachStageMembership { StageName: var stageName }:
                    _sb.Append($" where {efe.BinderName} in {stageName}");
                    break;
            }
            _sb.Append($" invoke {efe.BinderName}.{efe.ActionName}");
            if (efe.ParameterBindings.Count > 0) {
                _sb.Append('(');
                var firstBinding = true;
                foreach (var binding in efe.ParameterBindings) {
                    if (!firstBinding) _sb.Append(", ");
                    _sb.Append(binding.PropertyName);
                    _sb.Append(": ");
                    _sb.Append(PrintExpression(binding.Expression));
                    firstBinding = false;
                }
                _sb.Append(')');
            }
            _sb.AppendLine();
            return null;
        }
    }
}
