using System.Text;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Contract;
using Poly.Extensions.Storage;

namespace Poly.Extensions.Product;

/// <summary>The route shapes the Minimal API host maps and the sample HTTP file requests.</summary>
internal enum ApiRouteKind {
    List,
    Detail,
    Create,
    ChildList,
    ChildDetail,
    Action,
}

/// <summary>One mapped route: method, template, route parameters (with the entity whose key fills each),
/// request DTO, and the entity/action it serves. Program.cs and demo.http both print from this table.</summary>
internal sealed record ApiRoute(
    string Method,
    string Template,
    IReadOnlyList<string> RouteParameters,
    IReadOnlyDictionary<string, Entity> ParameterEntities,
    string? RequestDto,
    Entity Entity,
    ApiRouteKind Kind,
    Entity? ParentEntity = null,
    string? RelationshipName = null,
    string? ActionName = null,
    IReadOnlyList<string>? FailureCodes = null);

/// <summary>The one route table for a generated HTTP host.</summary>
internal static class ApiRouteTable {
    public static IReadOnlyList<ApiRoute> Build(
        Domain domain,
        AnalysisResult analysis,
        DerivedDomainModels models,
        Func<Entity, string, string> actionDtoName,
        CatalogIndex? catalog = null) {
        var http = domain.Extensions.Contains("http", StringComparer.Ordinal);
        var entities = domain.Types.OfType<Entity>()
            .Where(entity => !http || entity.Visibility == Visibility.Public)
            .Where(entity => entity.Actor is null && models.StorageLookup.ContainsKey(entity.Name))
            .ToList();
        bool ActionExposed(Entity entity, string actionName) =>
            !http || entity.Actions.Concat(entity.Stages.SelectMany(stage => stage.Actions))
                .Any(action => string.Equals(action.Name, actionName, StringComparison.Ordinal)
                    && action.Visibility == Visibility.Public);
        var storageLookup = models.StorageLookup;
        var behaviorLookup = models.BehaviorLookup;
        var aggregateLookup = models.AggregateLookup;
        var routes = new List<ApiRoute>();
        IReadOnlyList<CreateSlot> Slots(Entity entity) =>
            analysis.GetStructure(entity)?.CreateSlots ?? [];
        List<string> CreateHandlerCodes(Entity entity, IReadOnlyList<CreateSlot> slots) {
            var extra = new List<string> { FailureKind.Conflict.ToString() };
            foreach (var slot in slots.Where(slot => slot.Shape == CreateSlotShape.Reference)) {
                if (storageLookup.TryGetValue(slot.Type.TypeName, out var targetStore)) {
                    var targetKey = MinimalApiGenerator.RouteKeyFor(domain, targetStore);
                    extra.Add(FailureCodes.At(domain.Name,
                        $"{slot.Type.TypeName}.{targetKey.Name}", FailureKind.MissingTarget));
                }
                if (slot.Kind == CreateSlotKind.Required)
                    extra.Add(FailureCodes.At(domain.Name, $"{entity.Name}.{slot.Name}", FailureKind.Required));
            }
            return extra;
        }
        List<string> ActionHandlerCodes(Entity entity, Entity? parent, string actionName) {
            var extra = new List<string> {
                FailureKind.Conflict.ToString(),
                NotFoundCode(domain.Name, entity.Name),
            };
            if (parent is not null)
                extra.Add(NotFoundCode(domain.Name, parent.Name));
            var behavior = behaviorLookup.TryGetValue(entity.Name, out var entry)
                ? entry.Actions.FirstOrDefault(candidate => string.Equals(candidate.Name, actionName, StringComparison.Ordinal))
                : null;
            if (behavior is null)
                return extra;
            foreach (var parameter in behavior.Parameters.Where(parameter => parameter.IsEntityRef)) {
                if (storageLookup.TryGetValue(parameter.TypeName, out var targetStore)) {
                    var targetKey = MinimalApiGenerator.RouteKeyFor(domain, targetStore);
                    extra.Add(FailureCodes.At(domain.Name,
                        $"{parameter.TypeName}.{targetKey.Name}", FailureKind.MissingTarget));
                }
                extra.Add(NotFoundCode(domain.Name, parameter.TypeName));
                if (parameter.IsRequired)
                    extra.Add(FailureCodes.Element(domain.Name, $"{entity.Name}.{actionName}",
                        $"{parameter.Name}.{FailureKind.Required}"));
            }
            return extra;
        }

        foreach (var entity in entities.Where(e => storageLookup[e.Name].IsRoot)) {
            var store = storageLookup[entity.Name];
            var key = MinimalApiGenerator.RouteKeyFor(domain, store);
            var route = $"/api/{Pluralizer.Pluralize(entity.Name).ToLowerInvariant()}";
            routes.Add(new ApiRoute(
                "GET", route, [], new Dictionary<string, Entity>(StringComparer.Ordinal), null,
                entity, ApiRouteKind.List, FailureCodes: DeclaredFailureCodes(domain, entity, ApiRouteKind.List, null)));
            routes.Add(new ApiRoute(
                "GET", $"{route}/{{{key.Name}}}", [key.Name],
                new Dictionary<string, Entity>(StringComparer.Ordinal) { [key.Name] = entity },
                null, entity, ApiRouteKind.Detail, FailureCodes: DeclaredFailureCodes(domain, entity, ApiRouteKind.Detail, null)));
            var slots = Slots(entity);
            if (MinimalApiGenerator.CreatesDirectly(entities, entity, slots, storageLookup, domain, analysis)) {
                var hasDto = slots.Any(static s => s is { Shape: CreateSlotShape.Scalar, Kind: not (CreateSlotKind.Generated or CreateSlotKind.ActionInitialized) })
                    || slots.Any(MinimalApiGenerator.IsRequiredLink);
                routes.Add(new ApiRoute(
                    "POST", route, [], new Dictionary<string, Entity>(StringComparer.Ordinal),
                    hasDto ? $"{entity.Name}Dto" : null, entity, ApiRouteKind.Create,
                    FailureCodes: DeclaredFailureCodes(domain, entity, ApiRouteKind.Create, null, catalog: catalog,
                        extraCodes: CreateHandlerCodes(entity, slots))));
            }
        }

        foreach (var entity in entities.Where(e => !storageLookup[e.Name].IsRoot)) {
            if (AggregateParent(entity, entities, storageLookup, aggregateLookup) is not { } ctx)
                continue;
            var (parent, relNameRaw) = ctx;
            if (http && parent.Visibility != Visibility.Public)
                continue;
            var parentStore = storageLookup[parent.Name];
            var parentKey = MinimalApiGenerator.RouteKeyFor(domain, parentStore);
            var childStore = storageLookup[entity.Name];
            var childKey = MinimalApiGenerator.RouteKeyFor(domain, childStore);
            var pascalRel = DomainTypeMapping.ToPascalCase(relNameRaw);
            var isCollection = parentStore.CollectionNavigations.Any(n =>
                string.Equals(n.PropertyName, pascalRel, StringComparison.Ordinal));
            var childKeyParam = MinimalApiGenerator.DistinctChildKeyParam(parentKey.Name, childKey.Name, entity.Name);
            var relLower = DomainTypeMapping.ToCamelCase(relNameRaw).ToLowerInvariant();
            var listRoute = $"/api/{Pluralizer.Pluralize(parent.Name).ToLowerInvariant()}/{{{parentKey.Name}}}/{relLower}";
            var listParams = new Dictionary<string, Entity>(StringComparer.Ordinal) { [parentKey.Name] = parent };
            routes.Add(new ApiRoute(
                "GET", listRoute, [parentKey.Name], listParams, null, entity, ApiRouteKind.ChildList,
                parent, relNameRaw,
                FailureCodes: DeclaredFailureCodes(domain, entity, ApiRouteKind.ChildList, null, parent)));
            if (isCollection) {
                var detailParams = new Dictionary<string, Entity>(listParams, StringComparer.Ordinal) {
                    [childKeyParam] = entity,
                };
                routes.Add(new ApiRoute(
                    "GET", $"{listRoute}/{{{childKeyParam}}}", [parentKey.Name, childKeyParam], detailParams,
                    null, entity, ApiRouteKind.ChildDetail, parent, relNameRaw,
                    FailureCodes: DeclaredFailureCodes(domain, entity, ApiRouteKind.ChildDetail, null, parent)));
            }
        }

        foreach (var entity in entities) {
            var store = storageLookup[entity.Name];
            var key = MinimalApiGenerator.RouteKeyFor(domain, store);
            var parentCtx = store.IsRoot
                ? null
                : AggregateParent(entity, entities, storageLookup, aggregateLookup);
            string? parentRelationship = null;
            Entity? parentEntity = null;
            var emittedActions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var action in behaviorLookup.TryGetValue(entity.Name, out var beh) ? beh.Actions : []) {
                if (!emittedActions.Add(action.Name))
                    continue;
                if (!ActionExposed(entity, action.Name))
                    continue;
                string template;
                var parameters = new List<string>();
                var parameterEntities = new Dictionary<string, Entity>(StringComparer.Ordinal);
                if (parentCtx is { } ctx) {
                    var (parent, relNameRaw) = ctx;
                    parentEntity = parent;
                    parentRelationship = relNameRaw;
                    var parentStore = storageLookup[parent.Name];
                    var parentKey = MinimalApiGenerator.RouteKeyFor(domain, parentStore);
                    var pascalRel = DomainTypeMapping.ToPascalCase(relNameRaw);
                    var isCollection = parentStore.CollectionNavigations.Any(n =>
                        string.Equals(n.PropertyName, pascalRel, StringComparison.Ordinal));
                    var childKeyParam = MinimalApiGenerator.DistinctChildKeyParam(parentKey.Name, key.Name, entity.Name);
                    var parentRoute = $"/api/{Pluralizer.Pluralize(parent.Name).ToLowerInvariant()}/{{{parentKey.Name}}}/{DomainTypeMapping.ToCamelCase(relNameRaw).ToLowerInvariant()}";
                    parameters.Add(parentKey.Name);
                    parameterEntities[parentKey.Name] = parent;
                    if (isCollection) {
                        template = $"{parentRoute}/{{{childKeyParam}}}/{DomainTypeMapping.ToCamelCase(action.Name).ToLowerInvariant()}";
                        parameters.Add(childKeyParam);
                        parameterEntities[childKeyParam] = entity;
                    }
                    else {
                        template = $"{parentRoute}/{DomainTypeMapping.ToCamelCase(action.Name).ToLowerInvariant()}";
                    }
                }
                else {
                    var route = $"/api/{Pluralizer.Pluralize(entity.Name).ToLowerInvariant()}";
                    template = $"{route}/{{{key.Name}}}/{DomainTypeMapping.ToCamelCase(action.Name).ToLowerInvariant()}";
                    parameters.Add(key.Name);
                    parameterEntities[key.Name] = entity;
                }
                routes.Add(new ApiRoute(
                    "POST", template, parameters, parameterEntities,
                    action.Parameters.Count > 0 ? actionDtoName(entity, action.Name) : null,
                    entity, ApiRouteKind.Action, parentEntity, parentRelationship, action.Name,
                    FailureCodes: DeclaredFailureCodes(domain, entity, ApiRouteKind.Action, action.Name, parentEntity,
                        catalog, ActionHandlerCodes(entity, parentEntity, action.Name))));
            }
        }
        return routes;
    }

    /// <summary>
    /// Plain action DTO names that must be entity-qualified: an action name with parameters
    /// emitted more than once, or colliding with an emitted <c>{Entity}Dto</c>.
    /// </summary>
    internal static HashSet<string> ActionDtoCollisions(
        Domain domain,
        AnalysisResult analysis,
        IReadOnlyList<Entity> entities,
        IReadOnlyDictionary<string, StorageEntity> storageLookup,
        IReadOnlyDictionary<string, BehaviorEntity> behaviorLookup) {
        IReadOnlyList<CreateSlot> Slots(Entity entity) =>
            analysis.GetStructure(entity)?.CreateSlots
            ?? throw new InvalidOperationException(
                $"EntityStructureMetadata is required for the create slots of entity '{entity.Name}'.");
        static bool HasCreateDto(IReadOnlyList<CreateSlot> slots) =>
            slots.Any(static s => s is { Shape: CreateSlotShape.Scalar, Kind: not (CreateSlotKind.Generated or CreateSlotKind.ActionInitialized) })
            || slots.Any(MinimalApiGenerator.IsRequiredLink);

        var reserved = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in entities) {
            if (!storageLookup[entity.Name].IsRoot
                || !MinimalApiGenerator.CreatesDirectly(entities, entity, Slots(entity), storageLookup, domain, analysis))
                continue;
            if (!HasCreateDto(Slots(entity)))
                continue;
            reserved.Add($"{entity.Name}Dto");
        }

        var actionDtoCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entity in entities) {
            foreach (var ia in behaviorLookup.TryGetValue(entity.Name, out var beh) ? beh.Actions : []) {
                if (ia.Parameters.Count == 0)
                    continue;
                var name = $"{DomainTypeMapping.ToPascalCase(ia.Name)}Dto";
                actionDtoCounts[name] = actionDtoCounts.GetValueOrDefault(name) + 1;
            }
        }

        var collisions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, count) in actionDtoCounts) {
            if (count > 1 || reserved.Contains(name))
                collisions.Add(name);
        }
        return collisions;
    }

    internal static string ActionDtoName(
        IReadOnlySet<string> collisions, Entity entity, string actionName) {
        var plain = $"{DomainTypeMapping.ToPascalCase(actionName)}Dto";
        return collisions.Contains(plain)
            ? $"{entity.Name}{DomainTypeMapping.ToPascalCase(actionName)}Dto"
            : plain;
    }

    /// <summary>
    /// The failure codes an operation declares, derived from the lowered entity methods (every
    /// <c>DomainFailure</c> code literal the entity can emit), the model's property/guard rules, and
    /// the host route/handler codes. The list is scoped to the operation's entity and action prefixes
    /// plus the route's not-found/conflict/entity-reference handler codes; it is not a claim that a
    /// code from an unrelated invoked domain cannot propagate through a callee.
    /// </summary>
    public static IReadOnlyList<string> DeclaredFailureCodes(
        Domain domain, Entity entity, ApiRouteKind kind, string? actionName,
        Entity? parent = null, CatalogIndex? catalog = null, IReadOnlyList<string>? extraCodes = null) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(entity);
        var codes = new SortedSet<string>(StringComparer.Ordinal);
        if (kind is ApiRouteKind.List)
            return [];
        if (kind is ApiRouteKind.ChildList) {
            if (parent is not null)
                codes.Add(NotFoundCode(domain.Name, parent.Name));
            return [.. codes];
        }
        if (kind is ApiRouteKind.Detail or ApiRouteKind.ChildDetail) {
            codes.Add(NotFoundCode(domain.Name, entity.Name));
            if (parent is not null)
                codes.Add(NotFoundCode(domain.Name, parent.Name));
            return [.. codes];
        }

        var domainName = domain.Name;
        var actionId = kind is ApiRouteKind.Action ? actionName : "Create";
        var actionPath = $"{entity.Name}.{actionId}";
        var prefix = $"{domainName}.{entity.Name}.{actionId}.";
        var entityCodes = LoweredFailureCodes(catalog, domainName, entity.Name);
        var matchedPolicyIds = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var code in entityCodes) {
            if (!code.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            codes.Add(code);
            var rest = code[prefix.Length..];
            var dot = rest.IndexOf('.');
            if (dot > 0)
                matchedPolicyIds.Add(rest[..dot]);
        }
        foreach (var policyId in matchedPolicyIds) {
            var policyPath = $"{entity.Name}.{policyId}";
            var arithmetic = FailureCodes.At(domainName, policyPath, FailureKind.Arithmetic);
            if (entityCodes.Contains(arithmetic))
                codes.Add(arithmetic);
        }
        foreach (var property in entity.Properties)
            AddConstraintCodes(domain, entity.Name, property, codes);
        foreach (var navigation in entity.Navigations) {
            var navPath = $"{entity.Name}.{navigation.Name}";
            codes.Add(FailureCodes.At(domainName, navPath, FailureKind.Required));
            codes.Add(FailureCodes.At(domainName, navPath, FailureKind.Link));
        }

        if (kind is ApiRouteKind.Action && actionName is not null) {
            var actions = entity.Actions
                .Concat(entity.Stages.SelectMany(stage => stage.Actions))
                .Where(action => string.Equals(action.Name, actionName, StringComparison.Ordinal))
                .ToList();
            foreach (var action in actions) {
                foreach (var policy in action.Policies)
                    AddPolicyCode(domainName, actionPath, policy, codes);
                foreach (var parameter in action.Parameters) {
                    if (parameter.Constraints.OfType<OptionalConstraint>().Any())
                        continue;
                    var isStructPayload = domain.Types.OfType<Poly.DomainModeling.Ontology.ValueType>().Any(type =>
                            string.Equals(type.Name, parameter.Type.TypeName, StringComparison.Ordinal))
                        && ContractValueShape.IsWorkspaceContractValueType(domain, parameter.Type.TypeName);
                    if (isStructPayload)
                        continue;
                    codes.Add(FailureCodes.Element(domainName, actionPath, $"{parameter.Name}.{FailureKind.Required}"));
                }
            }
        }
        if (extraCodes is not null)
            foreach (var code in extraCodes)
                codes.Add(code);
        return [.. codes];
    }

    private static IReadOnlyList<string> LoweredFailureCodes(
        CatalogIndex? catalog, string domainName, string entityName) {
        if (catalog?.Tree(entityName)?.Payload is not IReadOnlyList<TypeDefinitionNode> types)
            return [];
        var codes = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var type in types.Where(type => string.Equals(type.Name, entityName, StringComparison.Ordinal))) {
            foreach (var method in type.Methods ?? [])
                Walk(method.Body);
            foreach (var constructor in type.Constructors ?? [])
                Walk(constructor.Body);
        }
        return [.. codes];

        void Walk(Node? node) {
            if (node is null)
                return;
            if (node is Invoke {
                    Delegate: Member { Value: var target, MemberName: var kindName },
                    Arguments: { Length: 4 } arguments
                }
                && arguments[3] is Constant { Value: string code }
                && IsFailureFactory(target, kindName)
                && code.StartsWith($"{domainName}.", StringComparison.Ordinal))
                codes.Add(code);
            foreach (var child in node.Children)
                Walk(child);
        }
    }

    private static bool IsFailureFactory(Node target, string kindName) {
        var typeName = target switch {
            TypeReference reference => reference.TypeName,
            NamedTypeReference named => named.FullName,
            _ => null,
        };
        return typeName is "Poly.Runtime.DomainFailure" or "DomainFailure"
            && Enum.TryParse<FailureKind>(kindName, ignoreCase: false, out _);
    }

    private static void AddPolicyCode(string domainName, string actionPath, Policy policy, ISet<string> codes) {
        if (policy.IsInlineGuard) {
            if (policy.HasAuthoredName) {
                codes.Add(FailureCodes.Element(domainName, actionPath, policy.Name));
                codes.Add(FailureCodes.Element(domainName, actionPath, $"{policy.Name}.{FailureKind.Arithmetic}"));
            }
            return;
        }
        var name = PolicyNegation.TryGetNegated(policy.Name, out var realName) ? realName : policy.Name;
        codes.Add(FailureCodes.Element(domainName, actionPath, name));
        codes.Add(FailureCodes.At(domainName, $"{actionPath.Split('.')[0]}.{name}", FailureKind.Arithmetic));
    }

    private static void AddConstraintCodes(Domain domain, string entityName, Property property, ISet<string> codes) {
        var domainName = domain.Name;
        var path = $"{entityName}.{property.Name}";
        if (!property.Constraints.OfType<OptionalConstraint>().Any())
            codes.Add(FailureCodes.At(domainName, path, FailureKind.Required));
        var isEnum = domain.Types.OfType<EnumType>().Any(type =>
            string.Equals(type.Name, property.Type.TypeName, StringComparison.Ordinal));
        if (isEnum)
            codes.Add(FailureCodes.At(domainName, path, FailureKind.Enum));
        foreach (var constraint in property.Constraints) {
            switch (constraint) {
                case LengthConstraint:
                    codes.Add(FailureCodes.At(domainName, path, FailureKind.Length));
                    break;
                case RangeConstraint:
                    codes.Add(FailureCodes.At(domainName, path, FailureKind.Range));
                    break;
                case PatternConstraint or PrefixedConstraint:
                    codes.Add(FailureCodes.At(domainName, path, FailureKind.Pattern));
                    break;
                case EqualityConstraint:
                    codes.Add(FailureCodes.At(domainName, path, FailureKind.Constraint));
                    break;
                case UniqueConstraint:
                    codes.Add(FailureCodes.At(domainName, path, FailureKind.Unique));
                    break;
            }
        }
    }

    /// <summary>The stable code a detail read returns when no row matches the route key.</summary>
    internal static string NotFoundCode(string domainName, string entityName) =>
        $"{domainName.ToLowerInvariant()}.{ToSnakeCase(entityName)}_not_found";

    private static string ToSnakeCase(string name) {
        if (string.IsNullOrEmpty(name))
            return name;
        var builder = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++) {
            var current = name[i];
            if (char.IsUpper(current)) {
                if (i > 0 && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1])
                    || (i + 1 < name.Length && char.IsLower(name[i + 1]))))
                    builder.Append('_');
                builder.Append(char.ToLowerInvariant(current));
            }
            else {
                builder.Append(current);
            }
        }
        return builder.ToString();
    }

    private static (Entity Parent, string RelName)? AggregateParent(
        Entity child,
        IReadOnlyList<Entity> entities,
        IReadOnlyDictionary<string, StorageEntity> storageLookup,
        IReadOnlyDictionary<string, AggregateEntity> aggregateLookup) {
        if (!aggregateLookup.TryGetValue(child.Name, out var agg)
            || agg.IsRoot || agg.AggregateParentName is null || agg.ParentRelationshipName is null)
            return null;
        var parent = entities.FirstOrDefault(e =>
            string.Equals(e.Name, agg.AggregateParentName, StringComparison.Ordinal));
        if (parent is null || !storageLookup.ContainsKey(parent.Name))
            return null;
        return (parent, agg.ParentRelationshipName);
    }
}