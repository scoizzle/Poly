using Poly.DomainModeling.Libraries.Temporal;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.Grammar;

namespace Poly.Extensions.Dsl;

/// <summary>The DSL front end's annotation grammar contributors attached to a session's annotation registry.</summary>
internal sealed class DslAnnotationRegistryState : IRegistryExtension {
    internal List<Action<GrammarBuilder<DslToken, DslTokenKind>>> GrammarContributors { get; } = [];

    public IRegistryExtension Clone() {
        var copy = new DslAnnotationRegistryState();
        copy.GrammarContributors.AddRange(GrammarContributors);
        return copy;
    }
}

/// <summary>
/// The DSL front end's token/grammar state registered on a session's expression form registry before
/// the session is built: grammar contributors, expression folds, binary operator claims and print mappings.
/// A built session's state is read-only (the registry refuses later writes).
/// </summary>
internal sealed class DslExpressionRegistryState : IRegistryExtension {
    internal List<Action<GrammarBuilder<DslToken, DslTokenKind>>> GrammarContributors { get; } = [];
    internal List<IExpressionPrintMapping> PrintMappings { get; } = [];
    internal List<(DslTokenKind Op, Func<DomainExpression, DomainExpression, DomainExpression?> Claim)> BinaryClaims { get; } = [];
    internal List<(string? Rule, string Pattern, Func<MatchResult<DslToken, DslTokenKind>, DomainExpression> Fold)> Folds { get; } = [];

    public IRegistryExtension Clone() {
        var copy = new DslExpressionRegistryState();
        copy.GrammarContributors.AddRange(GrammarContributors);
        copy.PrintMappings.AddRange(PrintMappings);
        copy.BinaryClaims.AddRange(BinaryClaims);
        copy.Folds.AddRange(Folds);
        return copy;
    }
}

/// <summary>
/// Read-only composition of the DSL front end's registered state with the temporal library's DSL
/// contributions. The temporal contributions are derived from the neutral session signal
/// <see cref="ExpressionFormRegistry.TemporalVocabularyLoaded"/>, so a built session is never mutated
/// by a printer or parser and load order (a custom library before explicit <c>temporal</c>) loses
/// nothing.
/// </summary>
internal static class DslExpressionForms {
    private static readonly DslExpressionRegistryState EmptyExpressionState = new();
    private static readonly DslAnnotationRegistryState EmptyAnnotationState = new();

    internal static DslExpressionRegistryState ReadState(ExpressionFormRegistry forms) =>
        forms.FindExtension<DslExpressionRegistryState>() ?? EmptyExpressionState;

    internal static DslExpressionRegistryState MutableState(ExpressionFormRegistry forms) =>
        forms.GetOrAddExtension(static () => new DslExpressionRegistryState());

    internal static DslAnnotationRegistryState ReadAnnotationState(AnnotationRegistry annotations) =>
        annotations.FindExtension<DslAnnotationRegistryState>() ?? EmptyAnnotationState;

    internal static DslAnnotationRegistryState MutableAnnotationState(AnnotationRegistry annotations) =>
        annotations.GetOrAddExtension(static () => new DslAnnotationRegistryState());

    /// <summary>The core folds plus the temporal duration fold (when temporal is loaded) and custom folds.</summary>
    public static ExpressionFoldTable FoldsFor(ExpressionFormRegistry forms) {
        ArgumentNullException.ThrowIfNull(forms);
        var folds = ExpressionFoldTable.Core();
        AddFolds(forms, folds);
        return folds;
    }

    internal static void AddFolds(ExpressionFormRegistry forms, ExpressionFoldTable table) {
        if (forms.TemporalVocabularyLoaded)
            table.Register("duration", TemporalExpressionPrintBinders.FoldDuration);
        foreach (var (rule, pattern, fold) in ReadState(forms).Folds) {
            if (rule is null)
                table.Register(pattern, fold);
            else
                table.Register(rule, pattern, fold);
        }
    }

    internal static void AddPrintMappings(ExpressionFormRegistry forms, ExpressionPrintRegistry registry) {
        if (forms.TemporalVocabularyLoaded)
            TemporalExpressionPrintBinders.RegisterPrintMappings(registry);
        foreach (var mapping in ReadState(forms).PrintMappings)
            registry.Register(mapping);
    }

    internal static bool HasGrammarContributors(AnnotationRegistry annotations) =>
        ReadAnnotationState(annotations).GrammarContributors.Count > 0;

    internal static bool HasGrammarContributors(ExpressionFormRegistry forms) =>
        ReadState(forms).GrammarContributors.Count > 0;

    internal static IReadOnlyDictionary<DslTokenKind, Func<DomainExpression, DomainExpression, DomainExpression?>> BinaryClaims(
        ExpressionFormRegistry forms) {
        var claims = new List<(DslTokenKind Op, Func<DomainExpression, DomainExpression, DomainExpression?> Claim)>();
        if (forms.TemporalVocabularyLoaded) {
            claims.Add((DslTokenKind.Plus, DateOperationFold.Plus));
            claims.Add((DslTokenKind.Minus, DateOperationFold.Minus));
        }
        claims.AddRange(ReadState(forms).BinaryClaims);
        return claims
            .GroupBy(c => c.Op)
            .ToDictionary(
                g => g.Key,
                g => {
                    var groupClaims = g.Select(c => c.Claim).ToArray();
                    return new Func<DomainExpression, DomainExpression, DomainExpression?>((l, r) => {
                        foreach (var claim in groupClaims) {
                            if (claim(l, r) is { } result)
                                return result;
                        }
                        return null;
                    });
                });
    }
}

/// <summary>Grammar contributor registration on the neutral annotation registry for the DSL front end.</summary>
public static class AnnotationRegistryDslExtensions {
    /// <summary>Registers extra DSL grammar patterns (for example non-literal annotation args).</summary>
    public static void RegisterGrammarContributor(
        this AnnotationRegistry annotations,
        Action<GrammarBuilder<DslToken, DslTokenKind>> contribute) {
        ArgumentNullException.ThrowIfNull(annotations);
        ArgumentNullException.ThrowIfNull(contribute);
        DslExpressionForms.MutableAnnotationState(annotations).GrammarContributors.Add(contribute);
    }

    /// <summary>Applies all registered DSL grammar contributors to <paramref name="builder"/>.</summary>
    public static void ContributePatterns(
        this AnnotationRegistry annotations,
        GrammarBuilder<DslToken, DslTokenKind> builder) {
        ArgumentNullException.ThrowIfNull(annotations);
        ArgumentNullException.ThrowIfNull(builder);
        foreach (var contribute in DslExpressionForms.ReadAnnotationState(annotations).GrammarContributors)
            contribute(builder);
    }
}

/// <summary>The DSL front end's expression form registration methods on the neutral registry.</summary>
public static class ExpressionFormRegistryDslExtensions {
    /// <summary>Fold for a pattern name in every rule that uses it.</summary>
    public static void RegisterFold(
        this ExpressionFormRegistry forms,
        string pattern,
        Func<MatchResult<DslToken, DslTokenKind>, DomainExpression> fold) {
        ArgumentNullException.ThrowIfNull(forms);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        ArgumentNullException.ThrowIfNull(fold);
        DslExpressionForms.MutableState(forms).Folds.Add((null, pattern, fold));
    }

    /// <summary>Fold for one (rule, pattern).</summary>
    public static void RegisterFold(
        this ExpressionFormRegistry forms,
        string rule,
        string pattern,
        Func<MatchResult<DslToken, DslTokenKind>, DomainExpression> fold) {
        ArgumentNullException.ThrowIfNull(forms);
        ArgumentException.ThrowIfNullOrWhiteSpace(rule);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        ArgumentNullException.ThrowIfNull(fold);
        DslExpressionForms.MutableState(forms).Folds.Add((rule, pattern, fold));
    }

    /// <summary>Applies every fold of this front end (and temporal's, when loaded) to <paramref name="table"/>.</summary>
    public static void ContributeFolds(this ExpressionFormRegistry forms, ExpressionFoldTable table) {
        ArgumentNullException.ThrowIfNull(forms);
        ArgumentNullException.ThrowIfNull(table);
        DslExpressionForms.AddFolds(forms, table);
    }

    /// <summary>Registers a DSL IR → Grammar print mapping.</summary>
    public static void RegisterPrintMapping(this ExpressionFormRegistry forms, IExpressionPrintMapping mapping) {
        ArgumentNullException.ThrowIfNull(forms);
        ArgumentNullException.ThrowIfNull(mapping);
        DslExpressionForms.MutableState(forms).PrintMappings.Add(mapping);
    }

    /// <summary>Registers DSL grammar patterns on existing expression rules.</summary>
    public static void RegisterGrammarContributor(
        this ExpressionFormRegistry forms,
        Action<GrammarBuilder<DslToken, DslTokenKind>> contribute) {
        ArgumentNullException.ThrowIfNull(forms);
        ArgumentNullException.ThrowIfNull(contribute);
        DslExpressionForms.MutableState(forms).GrammarContributors.Add(contribute);
    }

    /// <summary>
    /// Registers a library claim on a binary operator's row of the operator table. Throws when
    /// <paramref name="op"/> has no binary row.
    /// </summary>
    public static void RegisterBinaryClaim(
        this ExpressionFormRegistry forms,
        DslTokenKind op,
        Func<DomainExpression, DomainExpression, DomainExpression?> claim) {
        ArgumentNullException.ThrowIfNull(forms);
        ArgumentNullException.ThrowIfNull(claim);
        DslOperatorTable.RequireCoreBinaryRow(op);
        DslExpressionForms.MutableState(forms).BinaryClaims.Add((op, claim));
    }

    /// <summary>Applies every DSL grammar contributor registered on <paramref name="forms"/>.</summary>
    public static void ContributeGrammarPatterns(
        this ExpressionFormRegistry forms,
        GrammarBuilder<DslToken, DslTokenKind> builder) {
        ArgumentNullException.ThrowIfNull(forms);
        ArgumentNullException.ThrowIfNull(builder);
        foreach (var contribute in DslExpressionForms.ReadState(forms).GrammarContributors)
            contribute(builder);
    }

    /// <summary>Applies this front end's print mappings (and temporal's, when loaded) to <paramref name="registry"/>.</summary>
    public static void ContributePrintMappings(this ExpressionFormRegistry forms, ExpressionPrintRegistry registry) {
        ArgumentNullException.ThrowIfNull(forms);
        ArgumentNullException.ThrowIfNull(registry);
        DslExpressionForms.AddPrintMappings(forms, registry);
    }
}
