using Poly.Diagnostics;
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
    public ModuleOutcome Create(
        string entityName, IReadOnlyDictionary<string, object?> values, Principal? principal = null) {
        ArgumentException.ThrowIfNullOrEmpty(entityName);
        ArgumentNullException.ThrowIfNull(values);
        using var span = PolyTracing.Start("simulate.create");
        span?.SetTag("domain", _domain.Name);
        span?.SetTag("entity", entityName);
        lock (_gate) {
            return WithPrincipal(principal, () => {
            var outcome = TracedOperation("create", entityName, "Create", () => {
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
                var effectiveProperties = DirectRelationshipFacts.GetProperties(_domain, entity, _analysis);
                var args = new object?[parameters.Count];
                var omittedRequired = new List<(string Property, string Parameter)>();
                for (var i = 0; i < parameters.Count; i++) {
                    var parameter = parameters[i];
                    if (RuntimeSupport.IsStoragePort(parameter.TypeReference)) {
                        args[i] = _port;
                        continue;
                    }
                    if (RuntimeSupport.IsPrincipal(parameter.TypeReference)) {
                        known.Add(parameter.Name);
                        args[i] = PrincipalArgument();
                        continue;
                    }
                    if (ActorRuntimeNames.TryActorEntity(parameter.Name, out var createActorEntity)) {
                        known.Add(parameter.Name);
                        args[i] = ResolveActorSeam(entityName, create.Name, createActorEntity).Instance?.Bag;
                        continue;
                    }
                    known.Add(parameter.Name);
                    var property = effectiveProperties.FirstOrDefault(p =>
                        string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));
                    var supplied = TryValue(values, parameter.Name, out var raw);
                    // An omitted scalar is null, never a value invented here: the lowered Create
                    // fails it Required or applies its default. A navigation keeps its path below.
                    var propertyName = property?.Name ?? parameter.Name;
                    if (IsOmittedAtCreate(supplied, raw) && EntityTypeOf(parameter.TypeReference) is null) {
                        if (parameter.TypeReference is not OptionalTypeReference)
                            omittedRequired.Add((propertyName, parameter.Name));
                        args[i] = DefaultCreateArgument(parameter);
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
                var droppedSingularValues = new List<(Relationship Nav, object? Raw)>();
                foreach (var key in values.Keys) {
                    if (known.Contains(key))
                        continue;
                    // A property the initial stage's entry assigns has no Create slot (the constructor's
                    // entry effects own it), so naming it "unknown" is false: it is declared (#636).
                    var declared = effectiveProperties.FirstOrDefault(p =>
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
                    var droppedSingular = entity.Navigations.FirstOrDefault(n =>
                        string.Equals(n.Name, key, StringComparison.OrdinalIgnoreCase)
                        && n.Cardinality is not (RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany));
                    if (droppedSingular is not null
                        && _analysis.GetModuleMetadata<NavigationPlanMetadata>() is { } navPlan
                        && !navPlan.IsEmitted(entityName, droppedSingular.Name)) {
                        droppedSingularValues.Add((droppedSingular, values[key]));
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
                if (omittedRequired.Count > 0) {
                    var (missingProperty, _) = omittedRequired[0];
                    return ModuleOutcome.Fail(new ModuleFailure(
                        FailureKind.Required,
                        $"'{missingProperty}' is required.",
                        $"{entityName}.{missingProperty}",
                        Guard: null));
                }

                var instance = Register(entityName, bag);
                foreach (var (droppedNav, droppedRaw) in droppedSingularValues) {
                    if (droppedRaw is null)
                        continue;
                    var resolvedDropped = ResolveEntityValue(droppedNav.Target.TypeName, false, droppedRaw,
                        $"Relationship '{droppedNav.Name}'", $"{entityName}.{droppedNav.Name}");
                    if (resolvedDropped is not IDictionary<string, object?> droppedTargetBag
                        || !_byBag.TryGetValue(droppedTargetBag, out var droppedTarget))
                        throw HostArgument(
                            $"Relationship '{droppedNav.Name}': instance of '{droppedNav.Target.TypeName}' not found.",
                            $"{entityName}.{droppedNav.Name}");
                    var droppedTargetEntity = RequireEntity(droppedNav.Target.TypeName);
                    var droppedInverse = CreateInWiringInverse(entity, droppedNav, droppedTargetEntity);
                    if (droppedInverse is null)
                        continue;
                    var plan = _analysis.GetModuleMetadata<NavigationPlanMetadata>();
                    if (plan is not null && !plan.IsEmitted(droppedTargetEntity.Name, droppedInverse.Name))
                        continue;
                    var linked = Link(droppedInverse.Name, droppedTarget, instance);
                    if (!linked.Succeeded)
                        return linked;
                }
                // When the inverse navigation is absent from the module (a dropped parent
                // collection), the create factory cannot attach it; the host links the paired
                // inverse on its own bag so simulator create/link/unlink share one graph.
                foreach (var nav in entity.Navigations) {
                    if (nav.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany)
                        continue;
                    var supplied = values.FirstOrDefault(pair =>
                        string.Equals(pair.Key, nav.Name, StringComparison.OrdinalIgnoreCase));
                    if (supplied.Key is null || supplied.Value is null)
                        continue;
                    var pairedContract = ContractFor(nav.Name, entityName);
                    if (pairedContract is null)
                        continue;
                    var resolvedTarget = ResolveEntityValue(nav.Target.TypeName, false, supplied.Value,
                        $"Relationship '{nav.Name}'", $"{entityName}.{nav.Name}");
                    if (resolvedTarget is IDictionary<string, object?> targetBag
                        && _byBag.TryGetValue(targetBag, out var targetInstance))
                        WirePairedInverse(pairedContract, instance, targetInstance);
                }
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
            span?.SetTag("succeeded", outcome.Succeeded);
            return outcome;
            });
        }
    }
    /// <summary>
    /// The argument for an omitted scalar slot. A nullable parameter keeps null so the lowered
    /// Create's Required guard or default applies. A required value-type parameter is non-nullable
    /// in the generated factory (compile-time required), so the dynamic create door supplies its
    /// CLR default to reach the rest of the body instead of failing argument conversion.
    /// </summary>
    private object? DefaultCreateArgument(Parameter parameter) {
        if (parameter.TypeReference is OptionalTypeReference)
            return null;
        if (PrimitiveForParameter(parameter) is { IsValueType: true } primitive)
            return Activator.CreateInstance(primitive);
        var typeName = parameter.TypeReference switch {
            NamedTypeReference named => named.TypeName,
            TypeReference type => type.TypeName,
            _ => null
        };
        var enumType = typeName is null
            ? null
            : _module.FirstOrDefault(type =>
                string.Equals(type.Name, typeName, StringComparison.Ordinal)
                && type.Form == Poly.AbstractSyntax.Nodes.TypeDeclarationForm.Enum);
        if (enumType?.Fields is { Count: > 0 } fields
            && fields[0].DefaultValue is Constant { Value: { } value } and not null)
            return value;
        return null;
    }

    private static Relationship? CreateInWiringInverse(Entity source, Relationship relationship, Entity target) =>
        Poly.DomainModeling.Analysis.CreateInWiring.Inverse(source, relationship, target);
}