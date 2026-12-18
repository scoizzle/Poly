namespace Poly.DomainModeling.Compile;

/// <summary>
/// Neutral session-scoped contributions a library registers outside the core tables (for
/// example a vendor pack's projection conventions). A built session freezes the registry, so
/// a later write fails closed like the other registries. Reads filter by the extension type
/// the owning seam asks for; core names no pack's type.
/// </summary>
public sealed class SessionExtensionRegistry {
    private readonly List<object> _extensions = [];
    private bool _readOnly;

    internal SessionExtensionRegistry() {
    }

    private SessionExtensionRegistry(SessionExtensionRegistry source) {
        ArgumentNullException.ThrowIfNull(source);
        foreach (var extension in source._extensions)
            _extensions.Add(extension is ICloneable cloneable ? cloneable.Clone() : extension);
    }

    /// <summary>Adds one extension instance. A null value throws; the same type may be added more than once.</summary>
    public void Add<T>(T extension) where T : class {
        ThrowIfReadOnly();
        ArgumentNullException.ThrowIfNull(extension);
        _extensions.Add(extension);
    }

    /// <summary>Every extension assignable to <typeparamref name="T"/>, in registration order.</summary>
    public IReadOnlyList<T> Of<T>() where T : class => _extensions.OfType<T>().ToArray();

    internal SessionExtensionRegistry Clone() => new(this);

    internal void Freeze() => _readOnly = true;

    private void ThrowIfReadOnly() {
        if (_readOnly)
            throw new InvalidOperationException(
                "The session extension registry is read-only after the session is built; register extensions on SessionBuilder before Build().");
    }
}
