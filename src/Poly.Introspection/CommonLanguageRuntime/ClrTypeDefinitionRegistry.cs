using System.Collections.Concurrent;
using System.Reflection;

namespace Poly.Introspection.CommonLanguageRuntime;

/// <summary>
/// Thread-safe registry and provider for CLR-backed <see cref="ClrTypeDefinition"/> instances.
/// Identifies definitions by runtime <see cref="Type"/> and indexes named types by their non-null fully-qualified
/// name for lookup; supports deferred resolution.
/// </summary>
public sealed class ClrTypeDefinitionRegistry : IQualifiedNameSource, ITypeNameLookup {
    public static ClrTypeDefinitionRegistry Shared => ClrTypeSystem.Shared.Registry;

    internal ITypeSystem Owner { get; }
    private readonly ConcurrentDictionary<Type, ClrTypeDefinition> _types = new();
    private readonly ConcurrentDictionary<string, ClrTypeDefinition> _names = new(StringComparer.Ordinal);

    internal ClrTypeDefinitionRegistry(ITypeSystem owner) {
        ArgumentNullException.ThrowIfNull(owner);
        Owner = owner;
    }

    /// <summary>
    /// Names that resolved to no type, each with the assembly-load generation it was looked up under. A miss scans
    /// every loaded assembly (and loads this assembly's references), and bare names are tried against every imported
    /// namespace, so most lookups are misses; one is remembered only while no assembly has loaded since, so a name
    /// still resolves once an assembly that declares it loads.
    /// </summary>
    private readonly ConcurrentDictionary<string, int> _misses = new();

    private static int _loadGeneration;

    static ClrTypeDefinitionRegistry() =>
        AppDomain.CurrentDomain.AssemblyLoad += static (_, _) => Interlocked.Increment(ref _loadGeneration);

    /// <summary>
    /// Gets a thread-safe lazy resolver for a runtime <see cref="Type"/>.
    /// If the type is already cached, returns a pre-initialized lazy wrapper.
    /// </summary>
    internal Lazy<ClrTypeDefinition> GetDeferredTypeDefinitionResolver(Type type) {
        ArgumentNullException.ThrowIfNull(type);

        if (_types.TryGetValue(type, out var clrType)) {
            return new Lazy<ClrTypeDefinition>(clrType);
        }

        return new Lazy<ClrTypeDefinition>(() => GetTypeDefinition(type));
    }

    /// <summary>
    /// Gets or creates a definition for <typeparamref name="T"/>.
    /// </summary>
    public ClrTypeDefinition GetTypeDefinition<T>() => GetTypeDefinition(typeof(T));

    /// <summary>The definitions this registry has resolved so far. The CLR's universe is open, so this is a cache
    /// snapshot, never a claim that no other CLR type exists.</summary>
    public IEnumerable<ITypeDefinition> Types => _types.Values;

    /// <summary>
    /// Gets or creates a definition for a runtime <see cref="Type"/>.
    /// </summary>
    public ClrTypeDefinition GetTypeDefinition(Type type) {
        ArgumentNullException.ThrowIfNull(type);

        return _types.GetOrAdd(type, static (clrType, registry) =>
            new ClrTypeDefinition(clrType, registry, registry.Owner), this);
    }

    /// <summary>
    /// Adds an existing definition instance to the cache. The runtime <see cref="Type"/> is always the identity;
    /// a type with a full name is also reachable by name.
    /// </summary>
    internal void AddType(ClrTypeDefinition type) {
        ArgumentNullException.ThrowIfNull(type);
        if (!_types.TryAdd(type.RuntimeType, type))
            throw new ArgumentException($"Type with name '{type.FullName}' already exists.", nameof(type));
        if (type.RuntimeType.FullName is { } fullName && !_names.TryAdd(fullName, type)) {
            _types.TryRemove(type.RuntimeType, out _);
            throw new ArgumentException($"Type with name '{fullName}' already exists.", nameof(type));
        }
    }

    /// <summary>
    /// Removes an existing definition instance from the cache.
    /// </summary>
    internal void RemoveType(ClrTypeDefinition type) {
        ArgumentNullException.ThrowIfNull(type);
        if (!_types.TryRemove(type.RuntimeType, out _))
            throw new ArgumentException($"Type with name '{type.FullName}' does not exist.", nameof(type));
        if (type.RuntimeType.FullName is { } fullName)
            _names.TryRemove(fullName, out _);
    }

    /// <summary>
    /// Resolves by fully-qualified name using cache, falling back to <see cref="Type.GetType(string)"/>.
    /// Returns null if the type cannot be resolved.
    /// </summary>
    public ITypeDefinition? GetTypeDefinition(string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        // A bare name is a scope's to bind (#998 S2): only a qualified name is looked up, in the cache or across the
        // loaded assemblies, so what a name means never depends on which type another caller happened to resolve or
        // load.
        if (!name.Contains('.', StringComparison.Ordinal))
            return null;
        if (_names.TryGetValue(name, out var existing)) {
            return existing;
        }
        // Read before the scan: an assembly that loads during it bumps the generation, so the miss is not kept.
        var generation = Volatile.Read(ref _loadGeneration);
        if (_misses.TryGetValue(name, out var missedAt) && missedAt == generation)
            return null;

        var clrType = Type.GetType(name) ?? ResolveLoadedAssemblyType(name);
        if (clrType is null) {
            LoadReferencedAssemblies(typeof(ClrTypeDefinitionRegistry).Assembly);
            clrType = ResolveLoadedAssemblyType(name);
        }
        if (clrType is null) {
            _misses[name] = generation;
            return null;
        }

        var created = GetTypeDefinition(clrType);
        _names.TryAdd(name, created);
        return created;
    }

    /// <summary>The loaded assemblies as one source: what each declares in <paramref name="namespace"/>.</summary>
    public IEnumerable<ITypeDefinition> TypesIn(string? @namespace) =>
        AppDomain.CurrentDomain.GetAssemblies()
            .Where(static assembly => !assembly.IsDynamic)
            .SelectMany(assembly => Sources.GetValue(assembly, static a => new ClrAssemblySource(a)).TypesIn(@namespace))
            .Distinct();

    /// <summary>The type a namespace of the loaded assemblies declares under <paramref name="name"/>. The global
    /// namespace answers nothing: a bare name is never looked up across the process.</summary>
    public ITypeDefinition? TypeIn(string? @namespace, string name) =>
        @namespace is null ? null : GetTypeDefinition($"{@namespace}.{name}");

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Assembly, ClrAssemblySource> Sources = [];

    /// <summary>
    /// Loads <paramref name="assembly"/>'s references that are not loaded yet, so a bare-name
    /// lookup still resolves a type this assembly does not declare. R-01 moved the runtime
    /// contract types to Poly.Runtime, and the scan above only sees assemblies something else
    /// has already loaded. A reference that cannot load cannot hold the type, so load failures
    /// leave the name unresolved rather than throwing.
    /// </summary>
    private static void LoadReferencedAssemblies(Assembly assembly) {
        foreach (var reference in assembly.GetReferencedAssemblies()) {
            try {
                Assembly.Load(reference);
            }
            catch (Exception) {
                // Unloadable reference: the caller returns null for an unresolvable name.
            }
        }
    }

    private static Type? ResolveLoadedAssemblyType(string name) {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()) {
            var resolved = assembly.GetType(name, throwOnError: false, ignoreCase: false);
            if (resolved != null) {
                return resolved;
            }
        }

        return null;
    }

    ITypeDefinition? IQualifiedNameSource.ByQualifiedName(string name) => GetTypeDefinition(name);

    ITypeDefinition? ITypeNameLookup.Lookup(string name) => GetTypeDefinition(name);
}