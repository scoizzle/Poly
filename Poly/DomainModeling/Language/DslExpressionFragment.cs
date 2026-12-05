using System.Diagnostics.CodeAnalysis;

using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.Grammar;

using Add = Poly.DomainModeling.Ontology.Add;
using Subtract = Poly.DomainModeling.Ontology.Subtract;

namespace Poly.DomainModeling.Language;

/// <summary>
/// Standalone DSL expression fragment entry: parses one product-DSL expression
/// (e.g. <c>Age &gt;= 18</c>) without a domain document. Fail-closed: empty input
/// throws; tokens after the expression throw. Parse applies no library meaning.
/// <see cref="Resolve"/> applies session folds.
/// </summary>
public static class DslExpressionFragment {
    /// <summary>
    /// Parses <paramref name="expression"/> as a DSL expression fragment. Throws
    /// <see cref="FormatException"/> (via GrammarError) on empty input, invalid syntax,
    /// or trailing tokens. Library folds are not applied.
    /// </summary>
    public static DomainExpression ParseExpressionFragment(string expression) {
        ArgumentNullException.ThrowIfNull(expression);
        return ParseOnThisThread(expression);
    }

    /// <summary>
    /// The failure-returning form of <see cref="ParseExpressionFragment"/>: false with the positioned
    /// grammar error instead of throwing it past this entry.
    /// </summary>
    public static bool TryParseExpressionFragment(
        string expression, [NotNullWhen(true)] out DomainExpression? parsed, out FormatException? error) {
        ArgumentNullException.ThrowIfNull(expression);
        try {
            parsed = ParseOnThisThread(expression);
            error = null;
            return true;
        }
        // LOCAL: the fragment's grammar errors unwind to this entry point, which turns them into the
        // failure state; they never cross this public API.
        catch (FormatException ex) {
            parsed = null;
            error = ex;
            return false;
        }
    }

    /// <summary>The parse itself; the stack tests run it on a 64 KB thread to prove nothing recurses over expression depth.</summary>
    internal static DomainExpression ParseOnThisThread(string expression) {
        if (string.IsNullOrWhiteSpace(expression))
            throw GrammarError.Error("Expression must not be empty");

        var reader = new DslTokenReader(expression);
        var matcher = new Matcher<DslToken, DslTokenKind>(DslGrammar.Core, reader);
        var cursor = new DslCursor(reader, matcher);
        var parser = new DslExpressionParser(cursor);
        var result = parser.ParseExpression();

        if (cursor.Current.Kind != DslTokenKind.EndOfFile)
            throw GrammarError.Error(
                $"Trailing tokens after expression: '{DslTokenText.Shown(cursor.Current)}'",
                cursor.Current.Line,
                cursor.Current.Col);

        return result;
    }

    /// <summary>
    /// Applies <paramref name="session"/> ident, duration, and binary folds to a
    /// fragment tree. A duration with no claim throws <see cref="FormatException"/>.
    /// </summary>
    public static DomainExpression Resolve(DomainExpression parsed, DomainSession session) =>
        TryResolve(parsed, session, out var resolved, out var error) ? resolved : throw error!;

    /// <summary>
    /// The failure-returning form of <see cref="Resolve"/>: false with the positioned grammar error when a
    /// duration has no claim, instead of throwing it past this entry.
    /// </summary>
    public static bool TryResolve(
        DomainExpression parsed,
        DomainSession session,
        [NotNullWhen(true)] out DomainExpression? resolved,
        out FormatException? error) {
        ArgumentNullException.ThrowIfNull(parsed);
        ArgumentNullException.ThrowIfNull(session);
        try {
            resolved = new Resolver(
                session.ExpressionForms, DslOperatorTable.Core(session.ExpressionForms)).Route(parsed);
            error = null;
            return true;
        }
        // LOCAL: the unclaimed-duration refusal unwinds to this entry point, which turns it into the
        // failure state; it never crosses this public API.
        catch (FormatException ex) {
            resolved = null;
            error = ex;
            return false;
        }
    }

    /// <summary>
    /// Throws when a document expression still carries an unclaimed duration.
    /// </summary>
    internal static DomainExpression RejectUnresolvedDuration(DomainExpression parsed) =>
        new Rejector().Route(parsed);

    private sealed class Resolver : DomainExpressionRewriteBase {
        private readonly ExpressionFormRegistry _forms;
        private readonly DslOperatorTable _operators;

        public Resolver(ExpressionFormRegistry forms, DslOperatorTable operators) {
            _forms = forms;
            _operators = operators;
        }

        protected override DomainExpression PropertyAccess(PropertyAccess e) =>
            _forms.TryRewriteIdent(e.Name, out var claimed) ? claimed : e;

        protected override DomainExpression Add(Add e) =>
            _operators.Fold(DslTokenKind.Plus, Route(e.Left), Route(e.Right));

        protected override DomainExpression Subtract(Subtract e) =>
            _operators.Fold(DslTokenKind.Minus, Route(e.Left), Route(e.Right));

        protected override DomainExpression Library(DomainExpression expr) =>
            expr is UnresolvedDuration duration ? Claim(duration) : base.Library(expr);

        private DomainExpression Claim(UnresolvedDuration duration) {
            if (_forms.TryClaimDuration(duration.Amount, duration.Unit, out var claimed))
                return claimed;
            throw GrammarError.Error(
                $"Duration '{duration.Amount} {duration.Unit}' requires uses temporal.");
        }
    }

    private sealed class Rejector : DomainExpressionRewriteBase {
        protected override DomainExpression Library(DomainExpression expr) =>
            expr is UnresolvedDuration duration
                ? throw GrammarError.Error(
                    $"Duration '{duration.Amount} {duration.Unit}' requires uses temporal.")
                : base.Library(expr);
    }
}