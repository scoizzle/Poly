using System.Reflection;

using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;

using StepResult = (bool Success, string? Message, object? Value);
using Poly.Interpretation;

namespace Poly.Tests.TestHelpers;

sealed class SimulateSide(Domain domain, IReadOnlySet<string>? recordedExceptions = null, bool recordPostThrowState = false,
    bool recordGraph = false)
    : ParitySide(domain, recordedExceptions, recordPostThrowState, recordGraph) {
    readonly ModuleInstanceExecutor _exec = ModuleExec.For(domain);

    public override string Name => "simulate";

    protected override GraphState.Reader GraphReader => GraphState.BagReader.Instance;

    protected override object GraphRoot(object entity) => ((ModuleInstance)entity).Bag;

    protected override StepResult CreateCore(Entity model, (string Name, object? Value)[] values) {
        // Every navigation value is a Create argument, as on the printed side (Tr.Create(tracks: paper),
        // Tr.Create(loans: kids)): a singular is the child's to-one, a collection the parent's field.
        // The factory wires both sides of each pair (#572). Only a navigation the factory does not
        // declare falls back to a link after the create.
        bool IsNavigation(string name) => model.Navigations.Any(n =>
            string.Equals(n.Name, name, StringComparison.Ordinal)
            && n.Cardinality is RelationshipCardinality.OneToOne or RelationshipCardinality.ManyToOne);
        var passedAsParameter = values
            .Where(v => LinksOf(v.Value) is not null && IsNavigation(v.Name))
            .Select(v => v.Name).ToHashSet(StringComparer.Ordinal);
        var properties = values.Where(v => LinksOf(v.Value) is null || passedAsParameter.Contains(v.Name))
            .ToDictionary(v => v.Name, v => v.Value is ModuleInstance linked ? linked.Id : v.Value, StringComparer.Ordinal);
        ModuleOutcome outcome;
        try {
            outcome = _exec.Create(model.Name, properties);
        }
        catch (ConstraintFailureException ex) {
            // Printed CreateCore records the same throw as a failed step, not an
            // exception type. Lowered code throws no domain failure since L-04a; the VM's own
            // 'X is not set' throw (R-07) is what is left to catch here.
            return (false, ex.Message, null);
        }
        // The factory only takes parameters it declares. A scenario may still pass a
        // property the entry effects own; the printed constructor accepts it, the
        // module factory does not. Drop those keys and create again: the message names the
        // property either way (`Unknown property 'X'`, or the entry-assigned 'X').
        var deferred = new List<(string Name, object? Value)>();
        while (!outcome.Succeeded && outcome.Error is { } err) {
            var unknown = System.Text.RegularExpressions.Regex.Match(err, "Unknown property '([^']+)'");
            var entryAssigned = System.Text.RegularExpressions.Regex.Match(
                err, "Property '([^']+)' for entity '[^']+' is set by the entry effect");
            var match = unknown.Success ? unknown : entryAssigned;
            if (!match.Success || !properties.Remove(match.Groups[1].Value, out var dropped))
                break;
            // A property the public Create factory no longer accepts (#526 derived state) is set through the
            // host property door after creation, matching the printed-side helper's setter.
            if (unknown.Success)
                deferred.Add((match.Groups[1].Value, dropped));
            outcome = _exec.Create(model.Name, properties);
        }
        if (!outcome.Succeeded || outcome.Instance is null) {
            LastFailure = outcome.Failure is { } failure ? FailureFact.Of(failure) : null;
            return (false, outcome.Error, null);
        }
        var instance = outcome.Instance;
        foreach (var (name, value) in deferred) {
            if (value is not null)
                _exec.SetProperty(instance, name, value is ModuleInstance linked ? linked : value);
        }
        foreach (var (name, value) in values) {
            var links = LinksOf(value);
            if (links is null || passedAsParameter.Contains(name))
                continue;
            foreach (var target in links) {
                var linked = _exec.Link(name, instance, target);
                // The printed factory returns a failure for a create argument it refuses, so a link
                // the host refuses makes this create fail rather than half-wire the aggregate (#572).
                if (!linked.Succeeded) {
                    LastFailure = linked.Failure is { } linkFailure ? FailureFact.Of(linkFailure) : null;
                    return (false, linked.Error, null);
                }
            }
        }
        return (true, null, instance);
    }

    protected override StepResult InvokeCore(string action, (string Name, object? Value)[] args) {
        IReadOnlyDictionary<string, object?>? dict = args.Length == 0
            ? null
            : args.ToDictionary(a => a.Name, a => a.Value, StringComparer.Ordinal);
        var result = _exec.Invoke((ModuleInstance)Current, action, dict);
        LastFailure = result.Failure is { } invokeFailure ? FailureFact.Of(invokeFailure) : null;
        return (result.Succeeded, result.Error, null);
    }

    protected override StepResult InvokeScopeOnlyCore(string action, (string Name, object? Value)[] args) =>
        InvokeCore(action, args);

    protected override StepResult LinkCore(string relationship, object?[] targets) {
        foreach (var target in targets) {
            var outcome = _exec.Link(relationship, (ModuleInstance)Current, (ModuleInstance)target!);
            if (!outcome.Succeeded) {
                LastFailure = outcome.Failure is { } failure ? FailureFact.Of(failure) : null;
                return (false, outcome.Error, null);
            }
        }
        return (true, null, null);
    }

    protected override object? EvaluateCore(string policy) =>
        _exec.EvaluatePolicy((ModuleInstance)Current, policy);

    protected override string TypeName(object entity) => ((ModuleInstance)entity).EntityName;

    protected override object LinkedTarget(string relationship, int index) {
        var targets = _exec.LinkedTargets(relationship, (ModuleInstance)Current);
        if (index < 0 || index >= targets.Count)
            throw new ArgumentException(
                $"'{relationship}' has {targets.Count} linked target(s); cannot use index {index}.");
        return targets[index];
    }

    protected override Dictionary<string, string?> StateOf(object entity, Entity model) {
        var instance = (ModuleInstance)entity;
        var state = model.Properties.ToDictionary(
            p => p.Name, p => instance.Bag.TryGetValue(p.Name, out var value) ? value?.ToString() : null);
        foreach (var nav in model.Navigations)
            state[nav.Name] = _exec.LinkedTargets(nav.Name, instance).Count.ToString();
        state["Stage"] = ModuleReads.Stage(instance)
            ?? (model.Stages.Count == 1 ? model.Stages[0].Name : null);
        return state;
    }

    static IReadOnlyList<ModuleInstance>? LinksOf(object? value) {
        if (value is ModuleInstance one)
            return [one];
        if (value is IEnumerable<object> many && many.All(item => item is ModuleInstance))
            return [.. many.Cast<ModuleInstance>()];
        return null;
    }
}

sealed class PrintedSide(Domain domain, Assembly assembly, IReadOnlySet<string>? recordedExceptions = null, bool recordPostThrowState = false,
    bool recordGraph = false)
    : ParitySide(domain, recordedExceptions, recordPostThrowState, recordGraph) {
    // L-22: an unmarked entity prints internal, so the printed members are looked up non-public too.
    const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    // The printed assembly carries its own Poly.Runtime.IStoragePort implementation.
    internal object Port { get; } = PrintedSupport.New(assembly, "InMemoryStoragePort");

    // A standard scoped DbContext boundary: a failed operation discards the change tracker,
    // which is equivalent to restoring the in-memory entity graph to its pre-step state.
    private readonly List<object> _tracked = [];

    private sealed record FieldState(FieldInfo Field, object? Value, object?[]? Collection);
    private sealed record GraphSnapshot(List<(object Entity, FieldState[] Fields)> Entities);

    private GraphSnapshot Capture() {
        var seen = new HashSet<object>(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        var list = new List<object>();
        void Visit(object? value) {
            if (value is null || value is string || value.GetType().IsPrimitive || value.GetType().IsEnum)
                return;
            if (value is System.Collections.IEnumerable enumerable and not string) {
                if (value.GetType().Assembly == typeof(PrintedSide).Assembly)
                    return;
                foreach (var item in enumerable)
                    Visit(item);
                return;
            }
            if (value.GetType().Assembly == typeof(PrintedSide).Assembly)
                return;
            if (!seen.Add(value))
                return;
            list.Add(value);
            foreach (var field in InstanceFields(value.GetType()))
                Visit(field.GetValue(value));
        }
        foreach (var entity in _tracked)
            Visit(entity);
        var entities = new List<(object, FieldState[])>();
        foreach (var entity in list) {
            var fields = InstanceFields(entity.GetType()).Select(field => {
                var value = field.GetValue(entity);
                object?[]? items = null;
                if (value is not null && field.FieldType != typeof(string) && value is System.Collections.IEnumerable enumerable
                    && value.GetType().Assembly != typeof(PrintedSide).Assembly)
                    items = enumerable.Cast<object?>().ToArray();
                return new FieldState(field, value, items);
            }).ToArray();
            entities.Add((entity, fields));
        }
        return new GraphSnapshot(entities);
    }

    private static IEnumerable<FieldInfo> InstanceFields(Type type) {
        for (var current = type; current is not null && current != typeof(object); current = current.BaseType)
            foreach (var field in current.GetFields(BindingFlags.Instance | BindingFlags.Public
                         | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                yield return field;
    }

    private static void Restore(GraphSnapshot snapshot) {
        foreach (var (entity, fields) in snapshot.Entities) {
            foreach (var state in fields) {
                if (state.Collection is null) {
                    state.Field.SetValue(entity, state.Value);
                    continue;
                }
                var current = state.Field.GetValue(entity);
                if (current is null) {
                    state.Field.SetValue(entity, state.Value);
                    current = state.Value;
                }
                if (current is System.Collections.IList list) {
                    list.Clear();
                    foreach (var item in state.Collection)
                        list.Add(item);
                    continue;
                }
                var collectionType = current!.GetType();
                var clear = collectionType.GetMethod("Clear", Type.EmptyTypes);
                var add = collectionType.GetMethods().FirstOrDefault(method => method.Name == "Add"
                    && method.GetParameters().Length == 1);
                if (clear is null || add is null)
                    continue;
                clear.Invoke(current, null);
                foreach (var item in state.Collection)
                    add.Invoke(current, [item]);
            }
        }
    }

    private StepResult WithSnapshot(Func<StepResult> action, bool trackCreated = false) {
        var snapshot = Capture();
        try {
            var result = action();
            if (!result.Success) {
                Restore(snapshot);
                return result;
            }
            if (trackCreated && result.Value is { } created && !_tracked.Contains(created, Poly.Interpretation.ReferenceEqualityComparer.Instance))
                _tracked.Add(created);
            return result;
        }
        catch {
            Restore(snapshot);
            throw;
        }
    }

    // E-03: Emit prints a domain's types in the namespace named after it; the legacy printer leaves them global.
    Type? PrintedType(string name) => assembly.GetType(name) ?? assembly.GetType($"{Domain.Name}.{name}");

    public override string Name => "printed";

    protected override GraphState.Reader GraphReader => GraphState.PrintedReader.Instance;

    protected override StepResult CreateCore(Entity model, (string Name, object? Value)[] values) =>
        WithSnapshot(() => CreateCoreCore(model, values), trackCreated: true);

    private StepResult CreateCoreCore(Entity model, (string Name, object? Value)[] values) {
        // M7: a required value-type Create parameter is non-nullable T. Omitting it (or passing
        // null, which reflection would coerce to default(T)) is not a representable call on the
        // printed host; report the same Required failure the dynamic create door returns.
        var create = PrintedType(model.Name)!.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(m => m.Name == "Create")
            .OrderByDescending(m => m.GetParameters().Length)
            .First();
        foreach (var parameter in create.GetParameters()) {
            if (!parameter.ParameterType.IsValueType
                || Nullable.GetUnderlyingType(parameter.ParameterType) is not null
                || parameter.HasDefaultValue
                || string.Equals(parameter.ParameterType.FullName, "Poly.Runtime.IStoragePort", StringComparison.Ordinal))
                continue;
            var supplied = values.FirstOrDefault(v =>
                string.Equals(v.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));
            if (supplied.Name is not null && supplied.Value is not null)
                continue;
            var propertyName = model.Properties.FirstOrDefault(p =>
                string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase))?.Name ?? parameter.Name;
            var message = $"'{propertyName}' is required.";
            LastFailure = new FailureFact(nameof(FailureKind.Required), message, $"{model.Name}.{propertyName}", null);
            return (false, message, null);
        }
        var arguments = values.Select(v => {
            var value = v.Value is IEnumerable<object> list ? ToArray(list) : v.Value;
            var prop = model.Properties.FirstOrDefault(p =>
                string.Equals(p.Name, v.Name, StringComparison.OrdinalIgnoreCase));
            var printed = prop is not null ? PrintedType(prop.Type.TypeName) : null;
            if (printed is not null)
                value = Materialize(value, printed);
            return (v.Name, value);
        }).Append(("db", (object?)Port));
        try {
            return Unpack(ExportedCSharp.InvokeCreate(PrintedType(model.Name)!, [.. arguments]));
        }
        catch (TargetInvocationException ex) when (
            ex.InnerException is { } inner
            && string.Equals(inner.GetType().Name, nameof(ConstraintFailureException), StringComparison.Ordinal)) {
            return (false, inner.Message, null);
        }
    }

    protected override StepResult InvokeCore(string action, (string Name, object? Value)[] args) =>
        WithSnapshot(() => InvokeCoreInner(action, args));

    private StepResult InvokeCoreInner(string action, (string Name, object? Value)[] args) {
        // The storage port is threaded into an action that touches a unique key; it is
        // the harness's, not a scenario argument.
        static bool IsPort(ParameterInfo p) => string.Equals(p.ParameterType.FullName, "Poly.Runtime.IStoragePort", StringComparison.Ordinal);
        var method = Current.GetType().GetMethods(AnyInstance)
            .FirstOrDefault(m => m.Name == action && m.GetParameters().Count(p => !IsPort(p)) == args.Length)
            ?? throw new ArgumentException(
                $"Printed type '{Current.GetType().Name}' has no '{action}' with {args.Length} parameter(s).");
        var parameters = method.GetParameters();
        var callArgs = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++) {
            if (IsPort(parameters[i])) {
                callArgs[i] = Port;
                continue;
            }
            var match = args.FirstOrDefault(a =>
                string.Equals(a.Name, parameters[i].Name, StringComparison.OrdinalIgnoreCase));
            if (match.Name is null)
                throw new ArgumentException($"Missing argument '{parameters[i].Name}' for '{action}'.");
            callArgs[i] = Materialize(match.Value, parameters[i].ParameterType);
        }
        return Unpack(method.Invoke(Current, callArgs)!);
    }

    protected override object? EvaluateCore(string policy) => Method(policy).Invoke(Current, null);

    /// <summary>The printed inverse of a create-in: <c>Attach&lt;Nav&gt;(child)</c>, internal, returning the result.</summary>
    protected override StepResult LinkCore(string relationship, object?[] targets) =>
        WithSnapshot(() => LinkCoreInner(relationship, targets));

    private StepResult LinkCoreInner(string relationship, object?[] targets) {
        var name = "Attach" + char.ToUpperInvariant(relationship[0]) + relationship[1..];
        var method = Current.GetType()
            .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(m => m.Name == name && m.GetParameters().Length == 1)
            ?? throw new ArgumentException($"Printed type '{Current.GetType().Name}' has no '{name}'.");
        foreach (var target in targets) {
            var outcome = Unpack(method.Invoke(Current, [target])!);
            if (!outcome.Success)
                return outcome;
        }
        return (true, null, null);
    }

    protected override string TypeName(object entity) => entity.GetType().Name;

    protected override object LinkedTarget(string relationship, int index) {
        var value = Read(Current, relationship);
        if (value is System.Collections.IList list) {
            if (index < 0 || index >= list.Count)
                throw new ArgumentException(
                    $"'{relationship}' has {list.Count} linked target(s); cannot use index {index}.");
            return list[index]!;
        }
        if (value is null || index != 0)
            throw new ArgumentException(
                $"'{relationship}' has no linked target at index {index}.");
        return value;
    }

    protected override Dictionary<string, string?> StateOf(object entity, Entity model) {
        var state = model.Properties.ToDictionary(p => p.Name, p => Read(entity, p.Name)?.ToString());
        foreach (var nav in model.Navigations)
            state[nav.Name] = Read(entity, nav.Name) switch {
                System.Collections.ICollection c => c.Count.ToString(),
                null => "0",
                _ => "1", // a to-one navigation holding its target
            };
        // An implicit single stage has no printed CurrentStage; the value is
        // constant, so report the model's stage on both sides.
        var currentStage = Read(entity, "CurrentStage")?.ToString();
        state["Stage"] = currentStage
            ?? (model.Stages.Count == 1 ? model.Stages[0].Name : null);
        return state;
    }

    MethodInfo Method(string name) => Current.GetType().GetMethod(name, AnyInstance, Type.EmptyTypes)
        ?? throw new ArgumentException($"Printed type '{Current.GetType().Name}' has no '{name}()'.");

    /// <summary>A value outside every declared member, for a caller passing an out-of-range cast.</summary>
    const int UndefinedEnumMember = 42;

    static object? Materialize(object? value, Type target) {
        if (value is null || target.IsInstanceOfType(value))
            return value;
        var enumType = Nullable.GetUnderlyingType(target) ?? target;
        if (enumType == typeof(decimal) && value is long or int or double or float)
            return Convert.ToDecimal(value, System.Globalization.CultureInfo.InvariantCulture);
        if (enumType == typeof(long) && value is int)
            return (long)(int)value;
        if (enumType == typeof(int) && value is long l && l is >= int.MinValue and <= int.MaxValue)
            return (int)l;
        if (enumType.IsEnum) {
            // A defined member name parses. A non-member lands as an undefined member so the
            // module's own member guard runs, the way a hand-written caller passing an
            // out-of-range cast reaches it instead of failing in the harness. The CLR enum
            // cannot carry the original text, so the guard names the numeric value.
            if (value is string s) {
                if (Enum.TryParse(enumType, s, out var parsed) && parsed is not null)
                    return parsed;
                return Enum.ToObject(enumType, UndefinedEnumMember);
            }
            return Enum.ToObject(enumType, value);
        }
        if (value is not Dictionary<string, object?> fields)
            return value;
        var instance = Activator.CreateInstance(target)
            ?? throw new ArgumentException($"Could not create '{target.Name}' for invoke argument.");
        foreach (var (name, field) in fields) {
            var prop = target.GetProperty(name, AnyInstance)
                ?? throw new ArgumentException($"'{target.Name}' has no property '{name}'.");
            prop.SetValue(instance, Materialize(field, prop.PropertyType));
        }
        return instance;
    }

    // Printed members may be public or internal; names match ignoring case because navigations print in PascalCase. An entity without stages has no CurrentStage.
    static object? Read(object entity, string name) => entity.GetType().GetProperties(AnyInstance)
        .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))?.GetValue(entity);

    static Array ToArray(IEnumerable<object> items) {
        var list = items.ToList();
        var array = Array.CreateInstance(list[0].GetType(), list.Count);
        for (var i = 0; i < list.Count; i++) array.SetValue(list[i], i);
        return array;
    }

    // Printed methods return the printed assembly's own source DomainResult, whose Error carries the
    // source DomainFailure record; read its members reflectively.
    static FailureFact? UnpackFailure(object? failure) {
        if (failure is null)
            return null;
        var type = failure.GetType();
        return new FailureFact(
            type.GetProperty("Kind")!.GetValue(failure)!.ToString()!,
            (string)type.GetProperty("Message")!.GetValue(failure)!,
            type.GetProperty("ElementPath")!.GetValue(failure) as string,
            type.GetProperty("Guard")!.GetValue(failure) as string);
    }

    // Printed methods return DomainResult or DomainResult<T>. A failed DomainResult<T>
    // throws on Value, so a failing row reads null instead.
    StepResult Unpack(object result) {
        var type = result.GetType();
        var success = (bool)type.GetProperty("IsSuccess")!.GetValue(result)!;
        LastFailure = success ? null : UnpackFailure(type.GetProperty("Error")!.GetValue(result));
        return (success,
            type.GetProperty("ErrorMessage")!.GetValue(result) as string,
            success ? type.GetProperty("Value")?.GetValue(result) : null);
    }
}