using System.Globalization;

using Poly.DomainModeling.Libraries.Temporal;
using Poly.DomainModeling.Ontology;
using Poly.Grammar;
using Poly.DomainModeling.Meaning;

namespace Poly.Extensions.Dsl;

/// <summary>
/// pack-3a: temporal print binders + grammar patterns. The temporal pack registers
/// <c>Now</c>/<c>Today</c>/<c>DateOperation</c> print binders so export_dsl re-emits
/// the library spellings (<c>Now - 12 Days</c>, <c>DueDate + 14 Days</c>, <c>Today - 3 Months</c>)
/// and apply_dsl re-folds them into the same IR. Patterns register on the one expression
/// rule, <c>expr-primary</c>, so the Grammar matcher recognizes the pack
/// surface; the <c>date-operation</c> rule is the DateOperation print table.
/// </summary>
public static class TemporalExpressionPrintBinders {
    /// <summary>Claims ident spellings and the duration primary. Does not name parser rules.</summary>
    public static void RegisterFolds(ExpressionFormRegistry forms) {
        ArgumentNullException.ThrowIfNull(forms);
        forms.RegisterIdent("Now", static () => new Now());
        forms.RegisterIdent("Today", static () => new Today());
        forms.RegisterFold("duration", FoldDuration);
        forms.RegisterDurationClaim(ClaimDuration);
    }

    private static DomainExpression ClaimDuration(long amount, string unit) {
        if (!DurationUnits.TryGetUnit(unit, out var parsed))
            throw new FormatException($"Unknown duration unit '{unit}'.");
        return new Duration(amount, parsed);
    }

    /// <summary>
    /// Registers the DSL-only temporal contributions (folds, binary operator claims, print mappings)
    /// when the neutral temporal vocabulary is loaded on <paramref name="forms"/>.
    /// </summary>
    internal static void RegisterDslContributions(ExpressionFormRegistry forms) {
        ArgumentNullException.ThrowIfNull(forms);
        forms.RegisterFold("duration", FoldDuration);
        forms.RegisterBinaryClaim(DslTokenKind.Plus, DateOperationFold.Plus);
        forms.RegisterBinaryClaim(DslTokenKind.Minus, DateOperationFold.Minus);
        Register(forms);
    }

    private static DomainExpression FoldDuration(MatchResult<DslToken, DslTokenKind> match) {
        if (!match.Captures.TryGetValue("amount", out var amounts) || amounts.Count == 0
            || !match.Captures.TryGetValue("unit", out var units) || units.Count == 0)
            throw new InvalidOperationException("Duration match is missing amount/unit captures.");
        // The duration row captures 'amount' with a Number value and 'unit' with an identifier predicate.
        var amount = DslNumberText.ParseDurationAmount(amounts[0]);
        if (!DurationUnits.TryGetUnit(units[0].Span, out var unit))
            throw new FormatException($"Unknown duration unit '{DslTokenText.Shown(units[0])}'.");
        return new Duration(amount, unit);
    }

    /// <summary>Registers the temporal print binders on a pack's expression forms.</summary>
    public static void Register(ExpressionFormRegistry forms) {
        ArgumentNullException.ThrowIfNull(forms);
        forms.RegisterPrintMapping(new NowBinder());
        forms.RegisterPrintMapping(new TodayBinder());
        forms.RegisterPrintMapping(new DateOperationBinder());
        forms.RegisterPrintMapping(new DurationBinder());
    }

    /// <summary>Optional: bind duration fold onto the core duration pattern.</summary>
    public static void ContributeGrammarPatterns(GrammarBuilder<DslToken, DslTokenKind> g) {
        ArgumentNullException.ThrowIfNull(g);
        foreach (var rule in new[] { "expr-primary" })
            g.AttachFold(rule, "duration", FoldDuration);
    }

    /// <summary>Prints <see cref="Now"/> as the <c>Now</c> primary.</summary>
    private sealed class NowBinder : IExpressionPrintMapping {
        public Type ExpressionType => typeof(Now);

        public bool TryMap(DomainExpression expression, out PrintMapping binding) {
            if (expression is not Now) {
                binding = default;
                return false;
            }
            binding = new PrintMapping("expr-primary", "ident", Fill: ctx => ctx.Emit("Now"));
            return true;
        }
    }

    /// <summary>Prints <see cref="Today"/> as the <c>Today</c> primary.</summary>
    private sealed class TodayBinder : IExpressionPrintMapping {
        public Type ExpressionType => typeof(Today);

        public bool TryMap(DomainExpression expression, out PrintMapping binding) {
            if (expression is not Today) {
                binding = default;
                return false;
            }
            binding = new PrintMapping("expr-primary", "ident", Fill: ctx => ctx.Emit("Today"));
            return true;
        }
    }

    /// <summary>Prints a bare <see cref="Duration"/> as its <c>&lt;n&gt; &lt;unit&gt;</c> primary, so an assign or a comparison round-trips.</summary>
    private sealed class DurationBinder : IExpressionPrintMapping {
        public Type ExpressionType => typeof(Duration);

        public bool TryMap(DomainExpression expression, out PrintMapping binding) {
            if (expression is not Duration duration) {
                binding = default;
                return false;
            }
            binding = new PrintMapping(
                "expr-primary",
                "duration",
                NamedFills: new Dictionary<string, string>(StringComparer.Ordinal) {
                    ["amount"] = DslNumberText.Format(duration.Amount),
                    ["unit"] = DurationForm.Spell(DurationForm.ToKind(duration.Unit)),
                });
            return true;
        }
    }

    /// <summary>
    /// Prints <see cref="DateOperation"/> as <c>&lt;date&gt; + &lt;n&gt; days/months</c>
    /// (negative offset selects the <c>-</c> pattern so reparse folds identically).
    /// </summary>
    private sealed class DateOperationBinder : IExpressionPrintMapping {
        public Type ExpressionType => typeof(DateOperation);

        public bool TryMap(DomainExpression expression, out PrintMapping binding) {
            if (expression is not DateOperation dOp) {
                binding = default;
                return false;
            }

            var offset = dOp.Offset is Literal lit
                ? Convert.ToInt64(lit.Value, CultureInfo.InvariantCulture)
                : throw new InvalidOperationException(
                    $"Cannot print DateOperation: offset is '{dOp.Offset.GetType().Name}', not a literal.");
            var isSubtract = offset < 0;
            var amount = isSubtract ? -offset : offset;
            var unit = DurationForm.Spell(dOp.Kind);

            var pattern = isSubtract ? "sub" : "add";
            binding = new PrintMapping(
                "date-operation",
                pattern,
                Fill: ctx => EmitDate(ctx, dOp.Date),
                NamedFills: new Dictionary<string, string>(StringComparer.Ordinal) {
                    ["amount"] = DslNumberText.Format(amount),
                    ["unit"] = unit,
                });
            return true;
        }

        private static void EmitDate(PrintContext<DslToken, DslTokenKind> ctx, DomainExpression date) {
            switch (date) {
                case Now:
                    ctx.Emit("Now");
                    return;
                case Today:
                    ctx.Emit("Today");
                    return;
                case PropertyAccess p:
                    ctx.Emit(p.Name);
                    return;
                default:
                    throw new InvalidOperationException(
                        $"Cannot print DateOperation date '{date.GetType().Name}': no DSL spelling.");
            }
        }
    }
}