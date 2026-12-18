using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Meaning;

/// <summary>
/// Neutral concept bindings on domain expression shapes: identifier spellings and a parsed
/// duration claim. A front end attaches its token/grammar state through <see cref="IRegistryExtension"/>
/// (the DSL front end registers its folds and print mappings there); core meaning does not name a
/// source language.
/// </summary>
public sealed class ExpressionFormRegistry {
    private readonly Dictionary<string, Func<DomainExpression>> _idents = new(StringComparer.Ordinal);
    private Func<long, string, DomainExpression>? _durationClaim;
    private readonly List<IRegistryExtension> _extensions = [];

    public ExpressionFormRegistry() {
    }

    public ExpressionFormRegistry(ExpressionFormRegistry source) {
        ArgumentNullException.ThrowIfNull(source);
        foreach (var (name, fold) in source._idents)
            _idents[name] = fold;
        _durationClaim = source._durationClaim;
        foreach (var extension in source._extensions)
            _extensions.Add(extension.Clone());
    }

    /// <summary>Claims an identifier spelling (e.g. <c>Now</c>) as library IR.</summary>
    public void RegisterIdent(string text, Func<DomainExpression> fold) {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ArgumentNullException.ThrowIfNull(fold);
        if (!_idents.TryAdd(text, fold))
            throw new InvalidOperationException($"An ident fold for '{text}' is already registered.");
    }

    /// <summary>Claims a parsed duration spelling. One claim per registry.</summary>
    public void RegisterDurationClaim(Func<long, string, DomainExpression> claim) {
        ArgumentNullException.ThrowIfNull(claim);
        if (_durationClaim is not null)
            throw new InvalidOperationException("A duration claim is already registered.");
        _durationClaim = claim;
    }

    /// <summary>Applies the duration claim, or returns false when none is registered.</summary>
    public bool TryClaimDuration(long amount, string unit, out DomainExpression expression) {
        if (_durationClaim is null) {
            expression = null!;
            return false;
        }
        expression = _durationClaim(amount, unit);
        return true;
    }

    public bool TryRewriteIdent(string text, out DomainExpression expression) {
        if (_idents.TryGetValue(text, out var fold)) {
            expression = fold();
            return true;
        }
        expression = null!;
        return false;
    }

    /// <summary>Finds the front-end extension state of type <typeparamref name="T"/>, or null.</summary>
    public T? FindExtension<T>() where T : class, IRegistryExtension =>
        _extensions.OfType<T>().FirstOrDefault();

    /// <summary>Finds the front-end extension state of type <typeparamref name="T"/>, creating it once.</summary>
    public T GetOrAddExtension<T>(Func<T> create) where T : class, IRegistryExtension {
        ArgumentNullException.ThrowIfNull(create);
        if (FindExtension<T>() is { } existing)
            return existing;
        var created = create();
        _extensions.Add(created);
        return created;
    }
}
