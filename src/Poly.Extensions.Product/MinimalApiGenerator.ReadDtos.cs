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
            var constructorParams = new List<Parameter>();
            var assignments = new List<Node>();
            var dtoProperties = new List<PropertyDefinitionNode>();
            for (var i = 0; i < properties.Count; i++) {
                var (name, type) = properties[i];
                var paramName = $"v{i}";
                constructorParams.Add(new Parameter(paramName, type));
                assignments.Add(new Assignment(new Member(new ThisReference(), name), new Variable(paramName)));
                dtoProperties.Add(new PropertyDefinitionNode(
                    name,
                    type,
                    Getter: new PropertyGetterDefinitionNode(),
                    AccessModifier: AccessModifier.Public));
            }
            var typeNames = new List<string> { entity.Name };
            foreach (var property in GetEffectiveProperties(entity))
                typeNames.Add(property.Type.TypeName);
            foreach (var navigation in entity.Navigations)
                typeNames.Add(navigation.Target.TypeName);
            if (StageProperty(entity) is { } stage)
                typeNames.Add(stage.TypeName);
            dtoTypes.Add(new TypeDefinitionNode(
                ReadDtoTypeName(entity),
                Constructors: [
                    new ConstructorDefinitionNode(
                        constructorParams,
                        new Block(assignments, variables: []))
                ],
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
    private Node ReadDtoProjection(Entity entity, Node row, int depth, IReadOnlyList<Entity> ancestors, Node db) {
        var dto = new NamedTypeReference(ReadDtoTypeName(entity));
        var args = ReadDtoProjectionArguments(entity, row, depth, ancestors, db);
        return new New(dto, [.. args]);
    }

    private List<Node> ReadDtoProjectionArguments(Entity entity, Node row, int depth, IReadOnlyList<Entity> ancestors, Node db) {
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
            var targetDto = new NamedTypeReference(ReadDtoTypeName(target));
            var publicNavigation = IsPublicNavigation(entity, navigation);
            if (depth == 0) {
                if (!publicNavigation) {
                    args.Add(isCollection
                        ? CorrelatedCollectionQuery(entity, navigation, target, row, db, depth, ancestors)
                        : CorrelatedReferenceQuery(entity, navigation, target, row, db, depth, ancestors, navigation.IsRequiredToOne()));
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
                if (publicNavigation && ancestors.Any(a => string.Equals(a.Name, target.Name, StringComparison.Ordinal))) {
                    var param = new Parameter($"__e{_readDtoProjectionLambda++}");
                    var nullElement = new TypeCast(
                        new NullForgiving(new Constant(null!)),
                        targetDto);
                    var selected = new Invoke(
                        new Member(new Invoke(new Member(navigationExpression, "Take"), new Constant(1)), "Select"),
                        new Lambda([param], nullElement));
                    args.Add(new Invoke(new Member(selected, "ToList")));
                }
                else {
                    args.Add(new Invoke(new Member(new NamedTypeReference("System.Array"), "Empty")) {
                        TypeArguments = [targetDto],
                    });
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
        var row = new Variable("__row");
        var database = db ?? new Variable("db");
        Node query = new Invoke(new Member(source, "AsNoTracking"));
        query = new Invoke(new Member(query, "Where"),
            new Lambda([new Parameter("__row")], rowPredicate));
        query = new Invoke(new Member(query, "Select"),
            new Lambda([new Parameter("__row")], ReadDtoProjection(entity, row, 0, ancestors ?? [], database)));
        return ConfiguredAwait(new Invoke(new Member(query, "FirstOrDefaultAsync")));
    }

    private Node ReadDtoList(
        Entity entity,
        Node source,
        Node? rowPredicate = null,
        IReadOnlyList<Entity>? ancestors = null,
        Node? db = null) {
        var row = new Variable("__row");
        var database = db ?? new Variable("db");
        Node query = new Invoke(new Member(source, "AsNoTracking"));
        if (rowPredicate is not null)
            query = new Invoke(new Member(query, "Where"),
                new Lambda([new Parameter("__row")], rowPredicate));
        query = new Invoke(new Member(query, "Select"),
            new Lambda([new Parameter("__row")], ReadDtoProjection(entity, row, 0, ancestors ?? [], database)));
        return ConfiguredAwait(new Invoke(new Member(query, "ToListAsync")));
    }
}
