using System.Reflection;
using System.Runtime.ExceptionServices;

namespace Poly.Tests.TestHelpers;

/// <summary>
/// Builds a printed assembly's own <c>Poly.Runtime</c> support objects by reflection. The support
/// types a printed compilation carries are the source types the emitter prints; no runtime library
/// assembly ships with them.
/// </summary>
public static class PrintedSupport {
    /// <summary>A new instance of the printed assembly's <c>Poly.Runtime.&lt;typeName&gt;</c>.</summary>
    public static object New(Assembly assembly, string typeName, params object?[] arguments) {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentException.ThrowIfNullOrEmpty(typeName);
        var type = Type(assembly, typeName);
        try {
            return Activator.CreateInstance(type, arguments)
                ?? throw new InvalidOperationException($"Could not create printed support type '{type.FullName}'.");
        }
        catch (TargetInvocationException exception) when (exception.InnerException is { } inner) {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(inner).Throw();
            throw;
        }
    }

    /// <summary>The printed assembly's <c>Poly.Runtime.&lt;typeName&gt;</c> type.</summary>
    public static Type Type(Assembly assembly, string typeName) =>
        assembly.GetType("Poly.Runtime." + typeName)
            ?? throw new InvalidOperationException($"Printed assembly '{assembly.GetName().Name}' has no Poly.Runtime.{typeName}.");

    /// <summary>
    /// The test-only adapter compiled into every test printed module beside its emitted files:
    /// it implements the printed assembly's source <c>Poly.Runtime.IStoragePort</c> and forwards to a
    /// test double by reflection. The test compilation carries no prebuilt runtime assembly, and a
    /// dynamic proxy cannot implement an interface of a collectible assembly, so the adapter is source
    /// inside the same assembly.
    /// </summary>
    public const string PortAdapterSource = """
        #nullable enable
        internal sealed class __TestStoragePortAdapter : Poly.Runtime.IStoragePort
        {
            private readonly object _inner;
            public __TestStoragePortAdapter(object inner) => _inner = inner;

            public bool Exists(string entity, string property, string value)
            {
                try
                {
                    var method = _inner.GetType().GetMethod("Exists", new[] { typeof(string), typeof(string), typeof(string) })
                        ?? throw new System.InvalidOperationException("No method 'Exists' on the storage port double.");
                    return (bool)method.Invoke(_inner, new object?[] { entity, property, value })!;
                }
                catch (System.Reflection.TargetInvocationException exception) when (exception.InnerException is { } inner)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(inner).Throw();
                    throw;
                }
            }

            public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values)
            {
                try
                {
                    var method = _inner.GetType().GetMethod("ExistsKey", new[] { typeof(string), typeof(System.Collections.Generic.IReadOnlyList<string>), typeof(System.Collections.Generic.IReadOnlyList<string>) })
                        ?? throw new System.InvalidOperationException("No method 'ExistsKey' on the storage port double.");
                    return (bool)method.Invoke(_inner, new object?[] { entity, properties, values })!;
                }
                catch (System.Reflection.TargetInvocationException exception) when (exception.InnerException is { } inner)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(inner).Throw();
                    throw;
                }
            }
        }
        """;

    /// <summary>A minimal test storage port double used behind the printed IStoragePort adapter.</summary>
    public sealed class TestStoragePort(
        Func<string, string, string, bool>? exists = null,
        Func<string, IReadOnlyList<string>, IReadOnlyList<string>, bool>? existsKey = null) {
        private readonly Func<string, string, string, bool> _exists = exists ?? ((_, _, _) => false);
        private readonly Func<string, IReadOnlyList<string>, IReadOnlyList<string>, bool> _existsKey =
            existsKey ?? ((_, _, _) => false);

        public bool Exists(string entity, string property, string value) => _exists(entity, property, value);

        public bool ExistsKey(string entity, IReadOnlyList<string> properties, IReadOnlyList<string> values) =>
            _existsKey(entity, properties, values);
    }

    /// <summary>A printed-assembly <c>IStoragePort</c> backed by a minimal test double.</summary>
    public static object NewPort(
        Assembly assembly,
        Func<string, string, string, bool>? exists = null,
        Func<string, IReadOnlyList<string>, IReadOnlyList<string>, bool>? existsKey = null) =>
        AdaptPort(assembly, new TestStoragePort(exists, existsKey));

    /// <summary>
    /// Adapts a reflection call argument to the printed parameter type: a CLR test <c>IStoragePort</c>
    /// double is wrapped in the printed assembly's own <c>IStoragePort</c> adapter. Any other value is returned as is.
    /// </summary>
    public static object? AdaptArgument(Type target, object? value) {
        ArgumentNullException.ThrowIfNull(target);
        if (value is null || target.IsInstanceOfType(value))
            return value;
        if (target.FullName == "Poly.Runtime.IStoragePort")
            return AdaptPort(target.Assembly, value);
        return value;
    }


    private static System.Reflection.MethodInfo ScopedMethod(Type entityType, string name) {
        var scoped = entityType.GetInterfaces().SingleOrDefault(static i => i.FullName == "Poly.Runtime.IActionScoped")
            ?? throw new InvalidOperationException($"'{entityType.FullName}' does not implement Poly.Runtime.IActionScoped.");
        var map = entityType.GetInterfaceMap(scoped);
        for (var i = 0; i < map.InterfaceMethods.Length; i++)
            if (string.Equals(map.InterfaceMethods[i].Name, name, StringComparison.Ordinal))
                return map.TargetMethods[i];
        throw new InvalidOperationException($"Poly.Runtime.IActionScoped has no '{name}'.");
    }

    /// <summary>Invokes a printed entity's explicit <c>IActionScoped.__Snapshot</c> method.</summary>
    public static object? SnapshotEntity(object entity) =>
        ScopedMethod(entity.GetType(), "__Snapshot").Invoke(entity, null);

    /// <summary>Invokes a printed entity's explicit <c>IActionScoped.__Restore</c> method.</summary>
    public static void RestoreEntity(object entity, object? state) =>
        ScopedMethod(entity.GetType(), "__Restore").Invoke(entity, [state]);

    /// <summary>Calls the printed assembly's static <c>Poly.Runtime.ActionScope.&lt;method&gt;</c>.</summary>
    public static object? ActionScopeCall(Assembly assembly, string method, params object?[] arguments) {
        var type = Type(assembly, "ActionScope");
        var target = type.GetMethod(method, BindingFlags.Public | BindingFlags.Static,
            arguments.Select(static a => a?.GetType() ?? typeof(object)).ToArray())
            ?? type.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(m => m.Name == method && m.GetParameters().Length == arguments.Length)
            ?? throw new InvalidOperationException($"Printed ActionScope has no '{method}'({arguments.Length}).");
        try {
            return target.Invoke(null, arguments);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is { } inner) {
            ExceptionDispatchInfo.Capture(inner).Throw();
            throw;
        }
    }

    /// <summary>The printed assembly's <c>ActionScope.CreatedInstances</c>, as (Instance, Entity) pairs.</summary>
    public static IReadOnlyList<(object Instance, string Entity)> CreatedInstances(Assembly assembly) {
        var value = (System.Collections.IEnumerable)Type(assembly, "ActionScope")
            .GetProperty("CreatedInstances", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        var items = new List<(object, string)>();
        foreach (var item in value) {
            var type = item!.GetType();
            items.Add((type.GetProperty("Instance")!.GetValue(item)!,
                (string)type.GetProperty("Entity")!.GetValue(item)!));
        }
        return items;
    }

    /// <summary>True when the printed assembly's <c>ActionScope.HasOpenScope</c> is true.</summary>
    public static bool HasOpenScope(Assembly assembly) =>
        (bool)Type(assembly, "ActionScope")
            .GetProperty("HasOpenScope", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

    /// <summary>
    /// Wraps a test's CLR <c>IStoragePort</c> double in the printed assembly's source adapter, so it can
    /// cross the reflection call boundary into the printed source-defined <c>Poly.Runtime.IStoragePort</c>.
    /// </summary>
    public static object AdaptPort(Assembly assembly, object inner) {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(inner);
        var adapter = assembly.GetType("__TestStoragePortAdapter")
            ?? throw new InvalidOperationException(
                $"Printed assembly '{assembly.GetName().Name}' has no test storage port adapter.");
        return Activator.CreateInstance(adapter, inner)!;
    }
}
