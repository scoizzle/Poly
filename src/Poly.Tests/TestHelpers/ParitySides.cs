using System.Reflection;

using Poly.DomainModeling.Analysis;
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
        foreach (var nav in model.Navigations) {
            var emitted = NavigationPlan(model.Name, nav.Name).Emitted;
            state[nav.Name] = !emitted
                && nav.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany
                ? "0"
                : _exec.LinkedTargets(nav.Name, instance).Count.ToString();
        }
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

    private readonly Dictionary<string, object> _uniqueKeyOwners = new(StringComparer.Ordinal);
    private readonly Dictionary<object, List<string>> _instanceUniqueKeys = new(System.Collections.Generic.ReferenceEqualityComparer.Instance);
    private object? _port;

    // The printed assembly carries its own Poly.Runtime.IStoragePort implementation. The port
    // stands in for the persistence host: rows committed by a successful step are visible to the
    // generated Exists/ExistsKey probes, matching the simulator's live-instance uniqueness.
    internal object Port => _port ??= PrintedSupport.NewPort(assembly,
        (entity, property, value) => _uniqueKeyOwners.ContainsKey(UniqueKey(entity, property, value)),
        (entity, properties, values) => _uniqueKeyOwners.ContainsKey(KeyTuple(entity, properties, values)));

    private static string UniqueKey(string entity, string property, string value) =>
        "P\u001f" + entity + "\u001f" + property + "\u001f" + value;

    private static string KeyTuple(string entity, IReadOnlyList<string> properties, IReadOnlyList<string> values) =>
        "K\u001f" + entity + "\u001f" + string.Join("\u001e",
            properties.Select((property, index) => property + "\u001f" + values[index]));

    private static string CanonicalKeyText(object value) => value switch {
        string text => text,
        DateTime time => time.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        DateOnly date => date.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        TimeOnly time => time.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        TimeSpan span => span.ToString("c", System.Globalization.CultureInfo.InvariantCulture),
        byte[] bytes => Convert.ToBase64String(bytes),
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "",
    };

    private string UniqueEntityName(Entity model) =>
        string.IsNullOrEmpty(Domain.Name) ? model.Name : Domain.Name + "." + model.Name;

    private void ForgetUnique(object instance) {
        if (!_instanceUniqueKeys.Remove(instance, out var keys))
            return;
        foreach (var key in keys) {
            if (_uniqueKeyOwners.TryGetValue(key, out var owner) && ReferenceEquals(owner, instance))
                _uniqueKeyOwners.Remove(key);
        }
    }

    /// <summary>Records the instance's current unique columns and declared key, or reports the first duplicate
    /// the host save would refuse (the printed harness stands in for the host's commit-time unique index).</summary>
    private FailureFact? RecordUnique(Entity model, object instance) {
        var entityName = UniqueEntityName(model);
        var keys = new List<(string Key, string Property, string Path, string Names)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in model.Properties.Where(p => p.Constraints.Any(c => c is Poly.DomainModeling.Ontology.Constraints.UniqueConstraint))) {
            var value = Read(instance, property.Name);
            if (value is null)
                continue;
            var text = CanonicalKeyText(value);
            var key = UniqueKey(entityName, property.Name, text);
            if (seen.Add(key))
                keys.Add((key, property.Name, $"{model.Name}.{property.Name}", property.Name));
        }
        var keyNames = model.KeyProperties;
        if (keyNames.Count > 0
            && keyNames.All(name => model.Properties.Any(p => string.Equals(p.Name, name, StringComparison.Ordinal)))) {
            var singleUnique = keyNames.Count == 1
                && model.Properties.Any(p => string.Equals(p.Name, keyNames[0], StringComparison.Ordinal)
                    && p.Constraints.Any(c => c is Poly.DomainModeling.Ontology.Constraints.UniqueConstraint));
            var values = new List<string>(keyNames.Count);
            var complete = true;
            foreach (var name in keyNames) {
                var value = Read(instance, name);
                if (value is null) {
                    complete = false;
                    break;
                }
                values.Add(CanonicalKeyText(value));
            }
            if (complete && !singleUnique) {
                var key = keyNames.Count == 1
                    ? UniqueKey(entityName, keyNames[0], values[0])
                    : KeyTuple(entityName, keyNames, values);
                if (seen.Add(key))
                    keys.Add((key, string.Join(", ", keyNames),
                        keyNames.Count == 1 ? $"{model.Name}.{keyNames[0]}" : model.Name, string.Join(", ", keyNames)));
            }
        }
        foreach (var candidate in keys) {
            if (_uniqueKeyOwners.TryGetValue(candidate.Key, out var owner) && !ReferenceEquals(owner, instance))
                return new FailureFact(nameof(FailureKind.Unique),
                    $"Unique constraint violated: '{candidate.Property}' value is already used on another '{model.Name}'.",
                    candidate.Path, null);
        }
        ForgetUnique(instance);
        foreach (var candidate in keys)
            _uniqueKeyOwners[candidate.Key] = instance;
        _instanceUniqueKeys[instance] = [.. keys.Select(candidate => candidate.Key)];
        return null;
    }

    private FailureFact? RefreshUnique(object instance) {
        var typeName = instance.GetType().Name;
        if (Domain.Types.OfType<Entity>().FirstOrDefault(e => string.Equals(e.Name, typeName, StringComparison.Ordinal)) is { } model)
            return RecordUnique(model, instance);
        return null;
    }

    private FailureFact? RefreshReachableUnique(object root) {
        FailureFact? failure = null;
        var visited = new HashSet<object>(System.Collections.Generic.ReferenceEqualityComparer.Instance);
        void Visit(object? value) {
            if (value is null || value is string || value.GetType().IsPrimitive || value is decimal || value is DateTime)
                return;
            if (!visited.Add(value))
                return;
            if (value is System.Collections.IEnumerable sequence and not string) {
                foreach (var item in sequence)
                    Visit(item);
                return;
            }
            var typeName = value.GetType().Name;
            if (Domain.Types.OfType<Entity>().Any(e => string.Equals(e.Name, typeName, StringComparison.Ordinal)))
                failure ??= RefreshUnique(value);
            foreach (var property in value.GetType().GetProperties(AnyInstance)) {
                if (property.GetIndexParameters().Length != 0)
                    continue;
                try {
                    Visit(property.GetValue(value));
                }
                catch (TargetInvocationException) {
                }
            }
        }
        Visit(root);
        return failure;
    }

    private sealed record FieldSnapshot(FieldInfo Field, object? Value, List<object?>? Items);
    private sealed record GraphSnapshot(List<(object Target, FieldSnapshot State)> Fields);

    private GraphSnapshot CaptureGraph() {
        var fields = new List<(object, FieldSnapshot)>();
        var visited = new HashSet<object>(System.Collections.Generic.ReferenceEqualityComparer.Instance);
        void Visit(object? value) {
            if (value is null || value is string || value.GetType().IsPrimitive || value.GetType().IsEnum
                || value is decimal || value is DateTime || value is DateTimeOffset || value is Guid || value is TimeSpan)
                return;
            if (!visited.Add(value))
                return;
            if (value is System.Collections.IList list) {
                foreach (var item in list)
                    Visit(item);
                return;
            }
            if (value is System.Collections.IEnumerable sequence) {
                foreach (var item in sequence)
                    Visit(item);
                return;
            }
            for (var type = value.GetType(); type is not null && type != typeof(object); type = type.BaseType) {
                foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public
                    | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)) {
                    var fieldValue = field.GetValue(value);
                    if (fieldValue is System.Collections.IList listValue) {
                        var items = new List<object?>();
                        foreach (var item in listValue)
                            items.Add(item);
                        fields.Add((value, new FieldSnapshot(field, fieldValue, items)));
                        Visit(listValue);
                    }
                    else if (fieldValue is System.Collections.IEnumerable enumerableValue) {
                        Visit(fieldValue);
                    }
                    else {
                        fields.Add((value, new FieldSnapshot(field, fieldValue, null)));
                        Visit(fieldValue);
                    }
                }
            }
        }
        foreach (var root in _roots)
            Visit(root);
        return new GraphSnapshot(fields);
    }

    private void RestoreGraph(GraphSnapshot snapshot) {
        foreach (var (target, state) in snapshot.Fields) {
            if (state.Items is { } items && state.Value is System.Collections.IList list) {
                list.Clear();
                foreach (var item in items)
                    list.Add(item);
                continue;
            }
            if (state.Field.IsInitOnly || state.Field.IsLiteral)
                continue;
            state.Field.SetValue(target, state.Value);
        }
        RebuildUnique();
    }

    private void RebuildUnique() {
        _uniqueKeyOwners.Clear();
        _instanceUniqueKeys.Clear();
        var visited = new HashSet<object>(System.Collections.Generic.ReferenceEqualityComparer.Instance);
        void Visit(object? value) {
            if (value is null || value is string || value.GetType().IsPrimitive || value.GetType().IsEnum
                || value is decimal || value is DateTime || value is DateTimeOffset || value is Guid || value is TimeSpan)
                return;
            if (!visited.Add(value))
                return;
            if (value is System.Collections.IEnumerable sequence) {
                foreach (var item in sequence)
                    Visit(item);
                return;
            }
            var typeName = value.GetType().Name;
            if (Domain.Types.OfType<Entity>().FirstOrDefault(e => string.Equals(e.Name, typeName, StringComparison.Ordinal)) is { } model)
                _ = RecordUnique(model, value);
            foreach (var property in value.GetType().GetProperties(AnyInstance)) {
                if (property.GetIndexParameters().Length != 0)
                    continue;
                try {
                    Visit(property.GetValue(value));
                }
                catch (TargetInvocationException) {
                }
            }
        }
        foreach (var root in _roots)
            Visit(root);
    }

    // E-03: Emit prints a domain's types in the namespace named after it; the legacy printer leaves them global.
    Type? PrintedType(string name) => assembly.GetType(name) ?? assembly.GetType($"{Domain.Name}.{name}");

    public override string Name => "printed";

    protected override GraphState.Reader GraphReader => GraphState.PrintedReader.Instance;

    protected override StepResult CreateCore(Entity model, (string Name, object? Value)[] values) {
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
        StepResult outcome;
        try {
            outcome = Unpack(ExportedCSharp.InvokeCreate(PrintedType(model.Name)!, [.. arguments]));
        }
        catch (TargetInvocationException ex) when (
            ex.InnerException is { } inner
            && string.Equals(inner.GetType().Name, nameof(ConstraintFailureException), StringComparison.Ordinal)) {
            return (false, inner.Message, null);
        }
        if (outcome.Success && outcome.Value is { } created && RecordUnique(model, created) is { } uniqueFailure) {
            LastFailure = uniqueFailure;
            return (false, uniqueFailure.Message, null);
        }
        return outcome;
    }

    protected override StepResult InvokeCore(string action, (string Name, object? Value)[] args) {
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
        var snapshot = CaptureGraph();
        var outcome = Unpack(method.Invoke(Current, callArgs)!);
        if (outcome.Success && RefreshReachableUnique(Current) is { } uniqueFailure) {
            RestoreGraph(snapshot);
            LastFailure = uniqueFailure;
            return (false, uniqueFailure.Message, null);
        }
        return outcome;
    }

    protected override object? EvaluateCore(string policy) => Method(policy).Invoke(Current, null);

    /// <summary>The printed inverse of a create-in: <c>Attach&lt;Nav&gt;(child)</c>, internal, returning the result.</summary>
    protected override StepResult LinkCore(string relationship, object?[] targets) {
        var name = "Attach" + char.ToUpperInvariant(relationship[0]) + relationship[1..];
        var method = Current.GetType()
            .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(m => m.Name == name && m.GetParameters().Length == 1);
        if (method is null) {
            var setterName = "__Set" + char.ToUpperInvariant(relationship[0]) + relationship[1..];
            var setter = Current.GetType()
                .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(m => m.Name == setterName && m.GetParameters().Length == 1);
            var property = Current.GetType().GetProperty(relationship, AnyInstance | BindingFlags.IgnoreCase);
            foreach (var target in targets) {
                if (setter is not null) {
                    setter.Invoke(Current, [target]);
                    continue;
                }
                var set = property?.GetSetMethod(nonPublic: true);
                if (set is not null) {
                    set.Invoke(Current, [target]);
                    continue;
                }
                var isCollection = property?.PropertyType.IsGenericType == true
                    && typeof(System.Collections.IEnumerable).IsAssignableFrom(property.PropertyType)
                    && property.PropertyType != typeof(string);
                if (isCollection) {
                    var field = Current.GetType().GetField("_" + char.ToLowerInvariant(relationship[0]) + relationship[1..], AnyInstance);
                    if (field?.GetValue(Current) is System.Collections.IList live) {
                        live.Add(target);
                        continue;
                    }
                    var value = property!.GetValue(Current);
                    value?.GetType().GetMethod("Add")?.Invoke(value, [target]);
                    continue;
                }
                // The source side is dropped from the entity; write the kept inverse edge on the target.
                var sourceModel = Domain.Types.OfType<Entity>().FirstOrDefault(e =>
                    string.Equals(e.Name, Current.GetType().Name, StringComparison.Ordinal));
                var sourceNav = sourceModel?.Navigations.FirstOrDefault(n =>
                    string.Equals(n.Name, relationship, StringComparison.Ordinal));
                var targetModel = sourceNav is null ? null : Domain.Types.OfType<Entity>().FirstOrDefault(e =>
                    string.Equals(e.Name, sourceNav.Target.TypeName, StringComparison.Ordinal));
                var inverse = sourceModel is not null && sourceNav is not null && targetModel is not null
                    ? Poly.DomainModeling.Analysis.CreateInWiring.Inverse(sourceModel, sourceNav, targetModel)
                    : null;
                if (inverse is not null) {
                    var inverseName = char.ToUpperInvariant(inverse.Name[0]) + inverse.Name[1..];
                    var targetType = target!.GetType();
                    var inverseProperty = targetType.GetProperty(inverseName, AnyInstance);
                    if (sourceNav!.SourceOwnsTarget) {
                        var inverseCurrent = inverseProperty?.GetValue(target);
                        if (inverseCurrent is not null && !ReferenceEquals(inverseCurrent, Current)) {
                            var message = Relationship.OwnerViolationMessage(
                                relationship, targetModel!.Name, sourceModel!.Name);
                            LastFailure = new FailureFact(nameof(FailureKind.Link), message,
                                $"{sourceModel!.Name}.{relationship}", null);
                            return (false, message, null);
                        }
                    }
                    var inverseSetter = targetType.GetMethods(AnyInstance)
                        .FirstOrDefault(m => m.Name == "__Set" + inverseName && m.GetParameters().Length == 1);
                    if (inverseSetter is not null) {
                        inverseSetter.Invoke(target, [Current]);
                        continue;
                    }
                    var inverseSet = inverseProperty?.GetSetMethod(nonPublic: true);
                    if (inverseSet is not null) {
                        inverseSet.Invoke(target, [Current]);
                        continue;
                    }
                    var inverseField = targetType.GetField("_" + char.ToLowerInvariant(inverseName[0]) + inverseName[1..], AnyInstance);
                    if (inverseField?.GetValue(target) is System.Collections.IList inverseList) {
                        inverseList.Add(Current);
                        continue;
                    }
                }
                throw new ArgumentException($"Printed type '{Current.GetType().Name}' has no '{name}'.");
            }
            return (true, null, null);
        }
        foreach (var target in targets) {
            var result = method.Invoke(Current, [target]);
            if (method.ReturnType == typeof(void))
                continue;
            var outcome = Unpack(result!);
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
        foreach (var nav in model.Navigations) {
            if (!NavigationPlan(model.Name, nav.Name).Emitted
                && nav.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany) {
                state[nav.Name] = "0";
                continue;
            }
            state[nav.Name] = Read(entity, nav.Name) switch {
                System.Collections.ICollection c => c.Count.ToString(),
                null => "0",
                _ => "1", // a to-one navigation holding its target
            };
        }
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