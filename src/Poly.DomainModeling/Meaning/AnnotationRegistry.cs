using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Meaning;

/// <summary>
/// Registry of pack-provided annotation syntax handlers (the generic facet registration seam).
/// Populated by libraries at registration time and read by any front end's annotation grammar and
/// printer through the neutral <see cref="IAnnotationSyntax"/> handler and attached front-end state.
/// </summary>
public sealed class AnnotationRegistry {
    private readonly Dictionary<string, Registration> _byKeyword = new(StringComparer.Ordinal);
    private readonly List<IRegistryExtension> _extensions = [];
    private bool _readOnly;

    private readonly record struct Registration(IAnnotationSyntax Syntax, FacetTargets Targets);

    /// <summary>True once the session builder froze this registry; later writes fail loudly.</summary>
    internal bool IsReadOnly => _readOnly;

    public AnnotationRegistry() {
    }

    public AnnotationRegistry(AnnotationRegistry source) {
        ArgumentNullException.ThrowIfNull(source);
        foreach (var pair in source._byKeyword) {
            _byKeyword[pair.Key] = pair.Value;
        }
        foreach (var extension in source._extensions)
            _extensions.Add(extension.Clone());
    }

    /// <summary>Registers a syntax handler. Throws on duplicate keyword.</summary>
    public void Register(IAnnotationSyntax syntax) {
        ThrowIfReadOnly();
        ArgumentNullException.ThrowIfNull(syntax);
        if (string.IsNullOrWhiteSpace(syntax.Keyword))
            throw new ArgumentException("Annotation keyword must be non-empty.", nameof(syntax));
        if (syntax.Targets == FacetTargets.None || (syntax.Targets & ~FacetTargets.All) != 0)
            throw new ArgumentException(
                "Annotation syntax targets must name at least one domain type or member facet target.", nameof(syntax));

        if (!_byKeyword.TryAdd(syntax.Keyword, new Registration(syntax, syntax.Targets)))
            throw new InvalidOperationException(
                $"Annotation keyword '{syntax.Keyword}' is already registered.");
    }

    /// <summary>True when the given keyword has a registered handler.</summary>
    public bool CanAccept(string keyword) =>
        _byKeyword.ContainsKey(keyword);

    /// <summary>True when the keyword is registered and accepts a facet on <paramref name="target"/>.</summary>
    public bool CanAccept(string keyword, FacetTargets target) =>
        _byKeyword.TryGetValue(keyword, out var registration)
        && (registration.Targets & target) == target;

    /// <summary>
    /// Prints a facet if a handler is registered for it. Returns null otherwise.
    /// Generic <see cref="Annotation"/> values only use the handler registered for
    /// <see cref="Annotation.Name"/> — never another pack's printer.
    /// </summary>
    public string? TryPrint(Facet facet) {
        ArgumentNullException.ThrowIfNull(facet);

        if (facet is Annotation ann) {
            if (_byKeyword.TryGetValue(ann.Name, out var registration)
                && registration.Syntax.TryPrint(ann, out var text)) {
                return text;
            }
            return null;
        }

        foreach (var registration in _byKeyword.Values) {
            if (registration.Syntax.TryPrint(facet, out var text))
                return text;
        }
        return null;
    }

    /// <summary>Finds the front-end extension state of type <typeparamref name="T"/>, or null.</summary>
    public T? FindExtension<T>() where T : class, IRegistryExtension =>
        _extensions.OfType<T>().FirstOrDefault();

    /// <summary>Finds the front-end extension state of type <typeparamref name="T"/>, creating it once.</summary>
    public T GetOrAddExtension<T>(Func<T> create) where T : class, IRegistryExtension {
        ThrowIfReadOnly();
        ArgumentNullException.ThrowIfNull(create);
        if (FindExtension<T>() is { } existing)
            return existing;
        var created = create();
        _extensions.Add(created);
        return created;
    }

    /// <summary>Freezes this registry when its session is built; later writes fail loudly.</summary>
    internal void Freeze() => _readOnly = true;

    private void ThrowIfReadOnly() {
        if (_readOnly)
            throw new InvalidOperationException(
                "The annotation registry is read-only after the session is built; register syntax on SessionBuilder before Build().");
    }
}
