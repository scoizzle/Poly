using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Storage;
using Poly.Introspection;

using Action = Poly.DomainModeling.Ontology.Action;
using SN = Poly.AbstractSyntax.Nodes;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (ReadDtos) — transport-boundary read DTOs and their EF projections.
// GET list/detail/child routes project directly from SQL with AsNoTracking instead of loading
// tracked entities and their navigations; one read DTO per entity preserves the serialized
// property names, types, nullability and one-level navigation shape of the entity it replaces.
public sealed partial class MinimalApiGenerator {
    private int _readDtoProjectionLambda;

    internal static string ReadDtoTypeName(Entity entity) => $"{entity.Name}ReadDto";

    /// <summary>Appends one read DTO per entity to the host unit's DTO types.</summary>
    private void BuildReadDtoTypes(List<TypeDefinitionNode> dtoTypes) {
        var readDtoNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in _entities) {
            if (!readDtoNames.Add(ReadDtoTypeName(entity)))
                continue;
            var properties = ReadDtoProperties(entity);
            var collectionTargets = new Dictionary<string, Entity>(StringComparer.Ordinal);
            foreach (var navigation in entity.Navigations) {
                if (navigation.Cardinality is not (RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany)
                    || DomainAccess.NavigationAccess(entity, new NamedTypeReference(navigation.Target.TypeName), _domain) != AccessModifier.Public)
                    continue;
                if (_entities.FirstOrDefault(e => string.Equals(e.Name, navigation.Target.TypeName, StringComparison.Ordinal)) is { } target)
                    collectionTargets[DomainTypeMapping.ToPascalCase(navigation.Name)] = target;
            }
            var constructorParams = new List<Parameter>();
            var assignments = new List<Node>();
            var presenceParams = new List<Parameter>();
            var presenceAssignments = new List<Node>();
            var dtoProperties = new List<PropertyDefinitionNode>();
            for (var i = 0; i < properties.Count; i++) {
                var (name, type) = properties[i];
                var paramName = $"v{i}";
                constructorParams.Add(new Parameter(paramName, type));
                assignments.Add(new Assignment(new Member(new ThisReference(), name), new Variable(paramName)));
                if (collectionTargets.TryGetValue(name, out var target)) {
                    presenceParams.Add(new Parameter(paramName, ClrTypeNode("bool")));
                    var nullElement = new TypeCast(
                        new NullForgiving(new Constant(null!)),
                        new NamedTypeReference(ReadDtoTypeName(target)));
                    var present = new CollectionExpression([new CollectionElement(nullElement)]);
                    var absent = new CollectionExpression([]);
                    presenceAssignments.Add(new IfStatement(
                        new Variable(paramName),
                        new Block([new Assignment(new Member(new ThisReference(), name), present)]),
                        new Block([new Assignment(new Member(new ThisReference(), name), absent)])));
                }
                else {
                    presenceParams.Add(new Parameter(paramName, type));
                    presenceAssignments.Add(new Assignment(new Member(new ThisReference(), name), new Variable(paramName)));
                }
                dtoProperties.Add(new PropertyDefinitionNode(
                    name,
                    type,
                    Getter: new PropertyGetterDefinitionNode(),
                    AccessModifier: AccessModifier.Public));
            }
            var constructors = new List<ConstructorDefinitionNode> {
                new(constructorParams, new Block(assignments, variables: [])),
            };
            // A nested projection only needs to know whether a cyclic collection is non-empty: it cannot
            // serialize the child back into its ancestor. A bool parameter keeps the serialized shape (one
            // null placeholder when non-empty) without a ROW_NUMBER() window over the child table.
            if (collectionTargets.Count > 0)
                constructors.Add(new ConstructorDefinitionNode(presenceParams, new Block(presenceAssignments, variables: [])));
            var typeNames = new List<string> { entity.Name };
            foreach (var property in GetEffectiveProperties(entity))
                typeNames.Add(property.Type.TypeName);
            foreach (var navigation in entity.Navigations)
                typeNames.Add(navigation.Target.TypeName);
            if (StageProperty(entity) is { } stage)
                typeNames.Add(stage.TypeName);
            dtoTypes.Add(new TypeDefinitionNode(
                ReadDtoTypeName(entity),
                Constructors: constructors,
                Properties: dtoProperties,
                AccessModifier: DomainAccess.ForInfrastructure(_domain, typeNames)));
        }
    }

    private IReadOnlyList<(string Name, Node Type)> ReadDtoProperties(Entity entity) {
        var properties = new List<(string Name, Node Type)>();
        foreach (var property in GetEffectiveProperties(entity)) {
            if (!IsPublicReadDtoProperty(entity, property))
                continue;
            var baseType = ReadDtoScalarType(property);
            properties.Add((property.Name, IsRequiredProperty(entity, property.Name) ? baseType : new OptionalTypeReference(baseType)));
        }
        foreach (var navigation in entity.Navigations) {
            if (DomainAccess.NavigationAccess(entity, new NamedTypeReference(navigation.Target.TypeName), _domain) != AccessModifier.Public)
                continue;
            var target = _entities.FirstOrDefault(e => string.Equals(e.Name, navigation.Target.TypeName, StringComparison.Ordinal));
            if (target is null)
                continue;
            var navName = DomainTypeMapping.ToPascalCase(navigation.Name);
            if (navigation.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany) {
                properties.Add((navName, new NamedTypeReference(
                    "IReadOnlyList",
                    TypeArguments: [new NamedTypeReference(ReadDtoTypeName(target))])));
            }
            else {
                var targetType = new NamedTypeReference(ReadDtoTypeName(target));
                properties.Add((navName, navigation.IsRequiredToOne() ? targetType : new OptionalTypeReference(targetType)));
            }
        }
        if (StageProperty(entity) is { } stage)
            properties.Add((stage.Name, ClrTypeNode(GetClrTypeName(stage.TypeName))));
        return properties;
    }

    private (string Name, string TypeName)? StageProperty(Entity entity) {
        if (!_storageLookup.TryGetValue(entity.Name, out var store)
            || !store.HasStages
            || store.StagePropertyName is not { } name
            || store.StageEnumTypeName is not { } typeName)
            return null;
        return (name, typeName);
    }

    private Node ReadDtoScalarType(Property property) =>
        ClrTypeNode(GetClrTypeName(property.Type.TypeName));

    /// <summary>A scalar property is serialized only when the entity exposes it publicly; a public entity's
    /// property that names an internal domain type prints internal on the entity and is omitted here too.</summary>
    private bool IsPublicReadDtoProperty(Entity entity, Property property) =>
        DomainAccess.NavigationAccess(entity, new NamedTypeReference(property.Type.TypeName), _domain) == AccessModifier.Public;

    private bool IsRequiredProperty(Entity entity, string propertyName) {
        if (_entityStructureLookup.TryGetValue(entity.Name, out var structure))
            return structure.RequiredPropertyNames.Contains(propertyName);
        return !TryGetEffectiveProperty(entity, propertyName, out var property)
            || !property.Constraints.Any(static c => c is OptionalConstraint);
    }

    /// <summary>The EF projection expression <c>new {Entity}ReadDto(...)</c> for one row.</summary>
    private Node ReadDtoProjection(Entity entity, Node row, int depth, IReadOnlyList<Entity> ancestors, Node db,
        IReadOnlyDictionary<string, Node>? navigationOverrides = null) {
        var dto = new NamedTypeReference(ReadDtoTypeName(entity));
        var args = ReadDtoProjectionArguments(entity, row, depth, ancestors, db, navigationOverrides);
        return new New(dto, [.. args]);
    }

    private List<Node> ReadDtoProjectionArguments(Entity entity, Node row, int depth, IReadOnlyList<Entity> ancestors, Node db,
        IReadOnlyDictionary<string, Node>? navigationOverrides = null) {
        var args = new List<Node>();
        foreach (var property in GetEffectiveProperties(entity)) {
            if (!IsPublicReadDtoProperty(entity, property))
                continue;
            args.Add(new Member(row, property.Name));
        }
        foreach (var navigation in entity.Navigations) {
            if (DomainAccess.NavigationAccess(entity, new NamedTypeReference(navigation.Target.TypeName), _domain) != AccessModifier.Public)
                continue;
            var target = _entities.FirstOrDefault(e => string.Equals(e.Name, navigation.Target.TypeName, StringComparison.Ordinal));
            if (target is null)
                continue;
            var isCollection = navigation.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;
            var navigationExpression = new Member(row, DomainTypeMapping.ToPascalCase(navigation.Name));
            var publicNavigation = IsReadableNavigation(entity, navigation);
            if (depth == 0) {
                if (!publicNavigation) {
                    if (isCollection) {
                        args.Add(CorrelatedCollectionQuery(entity, navigation, target, row, db, depth, ancestors));
                    }
                    else if (navigationOverrides?.TryGetValue(navigation.Name, out var joined) == true) {
                        var projected = ReadDtoProjection(target, joined, 1, [.. ancestors, entity], db);
                        args.Add(navigation.IsRequiredToOne()
                            ? projected
                            : new Conditional(new Equal(joined, new Constant(null!)), new Constant(null!), projected));
                    }
                    else {
                        args.Add(CorrelatedReferenceQuery(entity, navigation, target, row, db, depth, ancestors, navigation.IsRequiredToOne()));
                    }
                    continue;
                }
                if (isCollection) {
                    var param = new Parameter($"__e{_readDtoProjectionLambda++}");
                    var itemRow = new Variable(param.Name);
                    var child = ReadDtoProjection(target, itemRow, 1, [.. ancestors, entity], db);
                    var selected = new Invoke(
                        new Member(navigationExpression, "Select"),
                        new Lambda([param], child));
                    args.Add(new Invoke(new Member(selected, "ToList")));
                }
                else if (navigation.IsRequiredToOne()) {
                    args.Add(ReadDtoProjection(target, navigationExpression, 1, [.. ancestors, entity], db));
                }
                else {
                    var present = new Conditional(
                        new Equal(navigationExpression, new Constant(null!)),
                        new Constant(null!),
                        ReadDtoProjection(target, navigationExpression, 1, [.. ancestors, entity], db));
                    args.Add(present);
                }
            }
            else if (isCollection) {
                // The DTO still serializes this collection; an emitted collection with a cycle
                // back to an ancestor is one null placeholder element, matching IgnoreCycles.
                // The presence constructor turns the bool into that placeholder or an empty list.
                if (IsEmittedNavigation(entity, navigation)
                    && ancestors.Any(a => string.Equals(a.Name, target.Name, StringComparison.Ordinal))) {
                    args.Add(new Invoke(new Member(navigationExpression, "Any")));
                }
                else {
                    args.Add(new Constant(false));
                }
            }
            else {
                args.Add(navigation.IsRequiredToOne()
                    ? new NullForgiving(new Constant(null!))
                    : new Constant(null!));
            }
        }
        if (StageProperty(entity) is { } stage)
            args.Add(new Member(row, stage.Name));
        return args;
    }

    /// <summary>
    /// <c>await db.Set.AsNoTracking().Where(row =&gt; predicate).Select(row =&gt; new Dto(...)).FirstOrDefaultAsync()</c>
    /// for a detail/child route; null when no row matches.
    /// </summary>
    private Node ReadDtoFirstOrDefault(
        Entity entity,
        Node source,
        Node rowPredicate,
        IReadOnlyList<Entity>? ancestors = null,
        Node? db = null) {
        var database = db ?? new Variable("db");
        Node query = new Invoke(new Member(source, "AsNoTracking"));
        query = new Invoke(new Member(query, "Where"),
            new Lambda([new Parameter("__row")], rowPredicate));
        var (joined, rowPath, navigationPaths) = ApplyReadDtoReferenceJoins(entity, query, database);
        var row = ReadDtoPath("__row", rowPath);
        var overrides = navigationPaths.ToDictionary(
            pair => pair.Key,
            pair => ReadDtoPath("__row", pair.Value));
        joined = new Invoke(new Member(joined, "Select"),
            new Lambda([new Parameter("__row")],
                ReadDtoProjection(entity, row, 0, ancestors ?? [], database, overrides)));
        return ConfiguredAwait(new Invoke(new Member(joined, "FirstOrDefaultAsync")));
    }

    private Node ReadDtoList(
        Entity entity,
        Node source,
        Node? rowPredicate = null,
        IReadOnlyList<Entity>? ancestors = null,
        Node? db = null) {
        var database = db ?? new Variable("db");
        Node query = new Invoke(new Member(source, "AsNoTracking"));
        if (rowPredicate is not null)
            query = new Invoke(new Member(query, "Where"),
                new Lambda([new Parameter("__row")], rowPredicate));
        var (joined, rowPath, navigationPaths) = ApplyReadDtoReferenceJoins(entity, query, database);
        var row = ReadDtoPath("__row", rowPath);
        var overrides = navigationPaths.ToDictionary(
            pair => pair.Key,
            pair => ReadDtoPath("__row", pair.Value));
        joined = new Invoke(new Member(joined, "Select"),
            new Lambda([new Parameter("__row")],
                ReadDtoProjection(entity, row, 0, ancestors ?? [], database, overrides)));
        return ConfiguredAwait(new Invoke(new Member(joined, "ToListAsync")));
    }

    /// <summary>True when a read DTO exposes a to-one navigation the model drops; its query
    /// joins the target by the explicit foreign/principal key instead of a correlated projection.</summary>
    private bool HasDroppedReadDtoReference(Entity entity) =>
        entity.Navigations.Any(navigation =>
            navigation.Cardinality is not (RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany)
            && DomainAccess.NavigationAccess(entity, new NamedTypeReference(navigation.Target.TypeName), _domain) == AccessModifier.Public
            && !IsReadableNavigation(entity, navigation)
            && _entities.Any(target => string.Equals(target.Name, navigation.Target.TypeName, StringComparison.Ordinal)));

    /// <summary>
    /// Adds an explicit join per dropped to-one navigation the read DTO exposes. A required reference
    /// is an inner <c>Join</c>; an optional reference is a <c>GroupJoin</c> + <c>SelectMany(DefaultIfEmpty)</c>.
    /// The join pair is an anonymous object so EF translates it as a transparent scope instead of a
    /// correlated object projection, which SQLite translates as a window over the whole target table.
    /// </summary>
    private (Node Query, IReadOnlyList<string> RowPath, IReadOnlyDictionary<string, IReadOnlyList<string>> NavigationPaths)
        ApplyReadDtoReferenceJoins(Entity entity, Node query, Node db) {
        var dropped = entity.Navigations
            .Where(navigation =>
                navigation.Cardinality is not (RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany)
                && DomainAccess.NavigationAccess(entity, new NamedTypeReference(navigation.Target.TypeName), _domain) == AccessModifier.Public
                && !IsReadableNavigation(entity, navigation))
            .Select(navigation => (Navigation: navigation,
                Target: _entities.FirstOrDefault(target => string.Equals(target.Name, navigation.Target.TypeName, StringComparison.Ordinal))))
            .Where(item => item.Target is not null)
            .ToList();
        if (dropped.Count == 0)
            return (query, [], new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal));

        const string currentMember = "Current";
        var rowPath = new List<string>();
        var navigationPaths = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        for (var i = 0; i < dropped.Count; i++) {
            var (navigation, target) = (dropped[i].Navigation, dropped[i].Target!);
            var (foreignKey, principalKey, clrType, ownerIsPrincipal) = NavigationKeyInfo(entity, navigation, target);
            var innerSet = new Member(db, Pluralizer.Pluralize(target.Name));
            var leftParameter = new Parameter($"__l{i}");
            var leftRow = ReadDtoPath(leftParameter.Name, rowPath);
            var outerKey = ownerIsPrincipal
                ? EfProperty(clrType, leftRow, principalKey)
                : EfProperty(clrType, leftRow, foreignKey);
            var innerParameter = new Parameter($"__p{i}");
            var innerKey = ownerIsPrincipal
                ? EfProperty(clrType, new Variable(innerParameter.Name), foreignKey)
                : EfProperty(clrType, new Variable(innerParameter.Name), principalKey);
            var outerLambda = new Lambda([leftParameter], outerKey);
            var innerLambda = new Lambda([innerParameter], innerKey);
            var navigationMember = DomainTypeMapping.ToPascalCase(navigation.Name);
            if (string.Equals(navigationMember, currentMember, StringComparison.Ordinal))
                navigationMember = "Target";

            if (navigation.IsRequiredToOne()) {
                var leftResult = new Parameter($"__l{i}");
                var rightResult = new Parameter($"__p{i}");
                var pair = new AnonymousObjectCreation([
                    new AnonymousObjectMember(currentMember, new Variable(leftResult.Name)),
                    new AnonymousObjectMember(navigationMember, new Variable(rightResult.Name)),
                ]);
                query = new Invoke(new Member(query, "Join"), innerSet, outerLambda, innerLambda,
                    new Lambda([leftResult, rightResult], pair));
            }
            else {
                var pairParameter = new Parameter($"__l{i}");
                var rightsParameter = new Parameter($"__r{i}");
                var groupPair = new AnonymousObjectCreation([
                    new AnonymousObjectMember(currentMember, new Variable(pairParameter.Name)),
                    new AnonymousObjectMember(navigationMember, new Variable(rightsParameter.Name)),
                ]);
                query = new Invoke(new Member(query, "GroupJoin"), innerSet, outerLambda, innerLambda,
                    new Lambda([pairParameter, rightsParameter], groupPair));
                var collectionParameter = new Parameter($"__g{i}");
                var defaultIfEmpty = new Invoke(
                    new Member(new Member(new Variable(collectionParameter.Name), navigationMember), "DefaultIfEmpty"));
                var leftResult = new Parameter($"__h{i}");
                var rightResult = new Parameter($"__p{i}");
                var pair = new AnonymousObjectCreation([
                    new AnonymousObjectMember(currentMember, new Member(new Variable(leftResult.Name), currentMember)),
                    new AnonymousObjectMember(navigationMember, new Variable(rightResult.Name)),
                ]);
                query = new Invoke(new Member(query, "SelectMany"),
                    new Lambda([collectionParameter], defaultIfEmpty),
                    new Lambda([leftResult, rightResult], pair));
            }

            rowPath.Insert(0, currentMember);
            foreach (var path in navigationPaths.Values)
                path.Insert(0, currentMember);
            navigationPaths[navigation.Name] = [navigationMember];
        }
        return (query, rowPath,
            navigationPaths.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value, StringComparer.Ordinal));
    }

    private static Node ReadDtoPath(string parameterName, IReadOnlyList<string> path) {
        Node node = new Variable(parameterName);
        foreach (var member in path)
            node = new Member(node, member);
        return node;
    }
}
