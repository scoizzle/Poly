using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Runtime.Support;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Runtime;

// Create partial: the static Create factory call that supplies a dictionary This and registers the instance.
public sealed partial class ModuleInstanceExecutor {
    /// <summary>
    /// Runs the entity's cached static <c>Create</c> on a dictionary <c>This</c>.
    /// <paramref name="values"/> are property values by name (case-insensitive) from the
    /// tool layer: JSON-ish scalars, instance ids for entity-typed values.
    /// </summary>
    public ModuleOutcome Create(string entityName, IReadOnlyDictionary<string, object?> values) {
        ArgumentException.ThrowIfNullOrEmpty(entityName);
        ArgumentNullException.ThrowIfNull(values);
        lock (_gate) {
            return TracedOperation("create", entityName, "Create", () => {
                SyncSubscriptionBodies();
                _born.Clear();
                var entity = RequireEntity(entityName);
                if (DomainAccess.WorkspaceDomainApi(_domain)
                    && DomainModuleLowering.CreatesIntoParentCollection(entity, _domain, _analysis))
                    throw HostArgument(
                        $"Entity '{entityName}' is owned by a parent collection and can only be created through "
                        + "its owning aggregate's declared action.",
                        $"{entityName}.Create");
                var create = FindMethod(entityName, "Create", isStatic: true)
                    ?? throw HostArgument($"Entity '{entityName}' has no Create factory.", entityName);
                var parameters = create.Parameters ?? [];
                var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var args = new object?[parameters.Count];
                for (var i = 0; i < parameters.Count; i++) {
                    var parameter = parameters[i];
                    if (RuntimeSupport.IsStoragePort(parameter.TypeReference)) {
                        args[i] = _port;
                        continue;
                    }
                    known.Add(parameter.Name);
                    var property = entity.Properties.FirstOrDefault(p =>
                        string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));
                    var supplied = TryValue(values, parameter.Name, out var raw);
                    // An omitted scalar is null, never a value invented here: the lowered Create
                    // fails it Required or applies its default. A navigation keeps its path below.
                    var propertyName = property?.Name ?? parameter.Name;
                    if (IsOmittedAtCreate(supplied, raw) && EntityTypeOf(parameter.TypeReference) is null) {
                        args[i] = null;
                        continue;
                    }
                    var label = $"Property '{propertyName}'";
                    // A supplied value takes the slot's own type: the parameter is `T? x = default`.
                    var slotType = parameter.TypeReference is OptionalTypeReference optional
                        ? parameter with { TypeReference = optional.InnerType, DefaultValue = null }
                        : parameter;
                    args[i] = CoerceValue(
                        slotType, property?.Type.TypeName, raw, label,
                        $"{entityName}.{propertyName}", namedTypeFailure: supplied);
                }
                var collectionValues = new List<(Relationship Nav, object? Raw)>();
                foreach (var key in values.Keys) {
                    if (known.Contains(key))
                        continue;
                    // A property the initial stage's entry assigns has no Create slot (the constructor's
                    // entry effects own it), so naming it "unknown" is false: it is declared (#636).
                    var declared = entity.Properties.FirstOrDefault(p =>
                        string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase));
                    var initialStage = entity.InitialStage;
                    if (declared is not null && initialStage is not null
                        && EntityStructureAnalyzer.ComputeEntryAssignedPropertyNames(entity).Contains(declared.Name))
                        throw HostArgument(
                            $"Property '{declared.Name}' for entity '{entityName}' is set by the entry effect of "
                            + $"initial stage '{initialStage.Name}', so it cannot be supplied at create; omit it.",
                            $"{entityName}.{declared.Name}");
                    if (declared is not null
                        && declared.Constraints.Any(static c => c is PrefixedConstraint))
                        throw HostArgument(
                            $"Property '{declared.Name}' for entity '{entityName}' is minted at create by "
                            + "'prefixed(...)', so it cannot be supplied at create; omit it.",
                            $"{entityName}.{declared.Name}");
                    if (declared is not null
                        && DomainAccess.WorkspaceDomainApi(_domain)
                        && EntityStructureAnalyzer.IsActionDerived(entity, declared, _domain))
                        throw HostArgument(
                            $"Property '{declared.Name}' for entity '{entityName}' is assigned by actions, "
                            + "so it cannot be supplied at create; omit it.",
                            $"{entityName}.{declared.Name}");
                    // Collection navigations are linked after creation (the public factory starts them empty).
                    var nav = entity.Navigations.FirstOrDefault(n =>
                        string.Equals(n.Name, key, StringComparison.OrdinalIgnoreCase)
                        && n.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany);
                    if (nav is not null) {
                        collectionValues.Add((nav, values[key]));
                        continue;
                    }
                    throw HostArgument($"Unknown property '{key}' for entity '{entityName}'.",
                        $"{entityName}.{key}");
                }

                var ran = RequireRan(TryRun(entityName, create, self: null, args),
                    $"Create on '{entityName}' has an invoke chain too deep for the simulator to compile or run. "
                    + "Nothing was created; shorten the chain.");
                if (ran.Value is not IDictionary<string, object?> resultBag)
                    throw new InvalidOperationException($"Create on '{entityName}' did not return a DomainResult.");
                if (ReadResultFailure(resultBag) is { } failure)
                    return ModuleOutcome.Fail(failure);
                if (ReadResultValue(resultBag) is not IDictionary<string, object?> bag)
                    throw new InvalidOperationException($"Create on '{entityName}' did not return a dictionary instance.");

                var instance = Register(entityName, bag);
                foreach (var (nav, raw) in collectionValues) {
                    if (raw is null)
                        continue;
                    var resolved = ResolveEntityValue(
                        nav.Target.TypeName, true, raw,
                        $"Relationship '{nav.Name}'", $"{entityName}.{nav.Name}");
                    foreach (var itemBag in (List<object>)resolved!) {
                        if (itemBag is not IDictionary<string, object?> childBag
                            || !_byBag.TryGetValue(childBag, out var target))
                            throw HostArgument(
                                $"Relationship '{nav.Name}': instance of '{nav.Target.TypeName}' not found.",
                                $"{entityName}.{nav.Name}");
                        var linked = Link(nav.Name, instance, target);
                        if (!linked.Succeeded)
                            return linked;
                    }
                }
                return ModuleOutcome.Ok(instance, AdoptCreatedChildren());
            }, constraintThrows: true);
        }
    }
}