using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;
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
    private readonly Dictionary<string, AccessModifier> _readDtoAccess = new(StringComparer.Ordinal);

    internal static string ReadDtoTypeName(Entity entity) => $"{entity.Name}ReadDto";

    /// <summary>Appends one read DTO per entity to the host unit's DTO types.</summary>
    private void BuildReadDtoTypes(List<TypeDefinitionNode> dtoTypes) {
        var readDtoNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in _entities.Where(Exposed)) {
            if (!readDtoNames.Add(ReadDtoTypeName(entity)))
                continue;
            var properties = ReadDtoProperties(entity);
            var collectionTargets = new Dictionary<string, Entity>(StringComparer.Ordinal);
            foreach (var navigation in entity.Navigations) {
                if (navigation.Cardinality is not (RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany)
                    || DomainAccess.NavigationAccess(entity, new NamedTypeReference(navigation.Target.TypeName), _domain) != AccessModifier.Public)
                    continue;
                if (_entities.FirstOrDefault(e => string.Equals(e.Name, navigation.Target.TypeName, StringComparison.Ordinal)) is { } target
                    && Exposed(target))
                    collectionTargets[DomainTypeMapping.ToPascalCase(navigation.Name)] = target;
            }
            var constructorParams = new List<Parameter>();
            var assignments = new List<Node>();
            var presenceParams = new List<Parameter>();
            var presenceAssignments = new List<Node>();
            var dtoProperties = new List<PropertyDefinitionNode>();
            var constructorNames = new HashSet<string>(StringComparer.Ordinal);
            var presenceNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (name, type) in properties) {
                var paramName = UniqueReadDtoName(DomainTypeMapping.ToCamelCase(name), constructorNames);
                constructorParams.Add(new Parameter(paramName, type));
                assignments.Add(new Assignment(new Member(new ThisReference(), name), new Variable(paramName)));
                if (collectionTargets.TryGetValue(name, out var target)) {
                    var flagName = UniqueReadDtoName("has" + name, presenceNames);
                    presenceParams.Add(new Parameter(flagName, ClrTypeNode("bool")));
                    var nullElement = new TypeCast(
                        new NullForgiving(new Constant(null!)),
                        new NamedTypeReference(ReadDtoTypeName(target)));
                    var present = new CollectionExpression([new CollectionElement(nullElement)]);
                    var absent = new CollectionExpression([]);
                    presenceAssignments.Add(new Assignment(
                        new Member(new ThisReference(), name),
                        new Conditional(new Variable(flagName), present, absent)));
                }
                else {
                    var presenceName = UniqueReadDtoName(DomainTypeMapping.ToCamelCase(name), presenceNames);
                    presenceParams.Add(new Parameter(presenceName, type));
                    presenceAssignments.Add(new Assignment(new Member(new ThisReference(), name), new Variable(presenceName)));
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
            var dtoAccess = DomainAccess.ForInfrastructure(_domain, typeNames);
            _readDtoAccess[entity.Name] = dtoAccess;
            dtoTypes.Add(new TypeDefinitionNode(
                ReadDtoTypeName(entity),
                Constructors: constructors,
                Properties: dtoProperties,
                AccessModifier: dtoAccess));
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
            if (target is null || !Exposed(target))
                continue;
            var navName = DomainTypeMapping.ToPascalCase(navigation.Name);
            if (navigation.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany) {
                properties.Add((navName, new NamedTypeReference(
                    "IReadOnlyList",
                    TypeArguments: [new NamedTypeReference(ReadDtoTypeName(target))])));
            }
            else {
                // One DTO shape serves both the root projection and nested projections; nested to-one
                // navigations are emitted as null placeholders, so the property is nullable everywhere.
                var targetType = new NamedTypeReference(ReadDtoTypeName(target));
                properties.Add((navName, new OptionalTypeReference(targetType)));
            }
        }
        if (StageProperty(entity) is { } stage)
            properties.Add((stage.Name, ClrTypeNode(GetDtoClrTypeName(stage.TypeName))));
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
        ClrTypeNode(GetDtoClrTypeName(property.Type.TypeName));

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

    /// <summary>True when the read DTO of <paramref name="entity"/> projects from the entity alone:
    /// every exposed public navigation is readable on the entity, so the projection needs neither a
    /// join nor a <c>db</c>-captured correlated subquery and can live in a static expression.</summary>
    private bool HasStaticReadDtoProjection(Entity entity) =>
        !entity.Navigations.Any(navigation =>
            DomainAccess.NavigationAccess(entity, new NamedTypeReference(navigation.Target.TypeName), _domain) == AccessModifier.Public
            && _entities.Any(target => Exposed(target) && string.Equals(target.Name, navigation.Target.TypeName, StringComparison.Ordinal))
            && !IsReadableNavigation(entity, navigation));

    /// <summary>The EF projection expression <c>new {Entity}ReadDto(...)</c> for one row.</summary>
    private Node ReadDtoProjection(Entity entity, Node row, int depth, IReadOnlyList<Entity> ancestors, Node db,
        IReadOnlyDictionary<string, Node>? navigationOverrides = null,
        ISet<string>? taken = null, string rowName = "row") {
        var dto = new NamedTypeReference(ReadDtoTypeName(entity));
        var names = taken ?? new HashSet<string>(StringComparer.Ordinal) { rowName, "db" };
        var args = ReadDtoProjectionArguments(entity, row, depth, ancestors, db, navigationOverrides, names, rowName);
        return new New(dto, [.. args]);
    }

    private List<Node> ReadDtoProjectionArguments(Entity entity, Node row, int depth, IReadOnlyList<Entity> ancestors, Node db,
        IReadOnlyDictionary<string, Node>? navigationOverrides, ISet<string> taken, string rowName) {
        var args = new List<Node>();
        foreach (var property in GetEffectiveProperties(entity)) {
            if (!IsPublicReadDtoProperty(entity, property))
                continue;
            args.Add(PropertyValueRead(property, row));
        }
        foreach (var navigation in entity.Navigations) {
            if (DomainAccess.NavigationAccess(entity, new NamedTypeReference(navigation.Target.TypeName), _domain) != AccessModifier.Public)
                continue;
            var target = _entities.FirstOrDefault(e => string.Equals(e.Name, navigation.Target.TypeName, StringComparison.Ordinal));
            if (target is null || !Exposed(target))
                continue;
            var isCollection = navigation.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;
            var navigationExpression = new Member(row, DomainTypeMapping.ToPascalCase(navigation.Name));
            var publicNavigation = IsReadableNavigation(entity, navigation);
            if (depth == 0) {
                if (!publicNavigation) {
                    if (isCollection) {
                        args.Add(CorrelatedCollectionQuery(entity, navigation, target, row, db, depth, ancestors, taken, rowName));
                    }
                    else if (navigationOverrides?.TryGetValue(navigation.Name, out var joined) == true) {
                        var projected = ReadDtoProjection(target, joined, 1, [.. ancestors, entity], db, taken: taken, rowName: rowName);
                        args.Add(navigation.IsRequiredToOne()
                            ? projected
                            : new Conditional(new Equal(joined, new Constant(null!)), new Constant(null!), projected));
                    }
                    else {
                        args.Add(CorrelatedReferenceQuery(entity, navigation, target, row, db, depth, ancestors,
                            navigation.IsRequiredToOne(), taken, rowName));
                    }
                    continue;
                }
                if (isCollection) {
                    var childName = UniqueReadDtoName(DomainTypeMapping.ToCamelCase(target.Name), taken);
                    var param = new Parameter(childName);
                    var itemRow = new Variable(childName);
                    var child = ReadDtoProjection(target, itemRow, 1, [.. ancestors, entity], db, taken: taken, rowName: childName);
                    var selected = new Invoke(
                        new Member(navigationExpression, "Select"),
                        new Lambda([param], child));
                    args.Add(new Invoke(new Member(selected, "ToList")));
                }
                else if (navigation.IsRequiredToOne()) {
                    args.Add(ReadDtoProjection(target, navigationExpression, 1, [.. ancestors, entity], db, taken: taken, rowName: rowName));
                }
                else {
                    var present = new Conditional(
                        new Equal(navigationExpression, new Constant(null!)),
                        new Constant(null!),
                        ReadDtoProjection(target, navigationExpression, 1, [.. ancestors, entity], db, taken: taken, rowName: rowName));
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
                args.Add(new Constant(null!));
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
        Node? db = null,
        string rowName = "row",
        IEnumerable<string>? reservedNames = null) {
        var database = db ?? new Variable("db");
        var taken = ReadDtoTakenNames(rowName, reservedNames);
        Node query = new Invoke(new Member(source, "AsNoTracking"));
        query = new Invoke(new Member(query, "Where"),
            new Lambda([new Parameter(rowName)], rowPredicate));
        var (joined, rowPath, navigationPaths) = ApplyReadDtoReferenceJoins(entity, query, database, taken, rowName);
        var row = ReadDtoPath(rowName, rowPath);
        var overrides = navigationPaths.ToDictionary(
            pair => pair.Key,
            pair => ReadDtoPath(rowName, pair.Value));
        joined = HasStaticReadDtoProjection(entity)
            ? new Invoke(new Member(joined, $"Select{ReadDtoTypeName(entity)}"))
            : new Invoke(new Member(joined, "Select"),
                new Lambda([new Parameter(rowName)],
                    ReadDtoProjection(entity, row, 0, ancestors ?? [], database, overrides, taken, rowName)));
        return ConfiguredAwait(new Invoke(new Member(joined, "FirstOrDefaultAsync")));
    }

    private Node ReadDtoList(
        Entity entity,
        Node source,
        Node? rowPredicate = null,
        IReadOnlyList<Entity>? ancestors = null,
        Node? db = null,
        string rowName = "row",
        IEnumerable<string>? reservedNames = null) {
        var database = db ?? new Variable("db");
        var taken = ReadDtoTakenNames(rowName, reservedNames);
        Node query = new Invoke(new Member(source, "AsNoTracking"));
        if (rowPredicate is not null)
            query = new Invoke(new Member(query, "Where"),
                new Lambda([new Parameter(rowName)], rowPredicate));
        var (joined, rowPath, navigationPaths) = ApplyReadDtoReferenceJoins(entity, query, database, taken, rowName);
        var row = ReadDtoPath(rowName, rowPath);
        var overrides = navigationPaths.ToDictionary(
            pair => pair.Key,
            pair => ReadDtoPath(rowName, pair.Value));
        joined = HasStaticReadDtoProjection(entity)
            ? new Invoke(new Member(joined, $"Select{ReadDtoTypeName(entity)}"))
            : new Invoke(new Member(joined, "Select"),
                new Lambda([new Parameter(rowName)],
                    ReadDtoProjection(entity, row, 0, ancestors ?? [], database, overrides, taken, rowName)));
        return ConfiguredAwait(new Invoke(new Member(joined, "ToListAsync")));
    }

    /// <summary>The lambda parameter name for a row, kept clear of the route's own parameters.</summary>
    private static string ReadDtoRowName(params string[] reservedNames) {
        var reserved = new HashSet<string>(reservedNames, StringComparer.Ordinal) { "db" };
        if (reserved.Add("row"))
            return "row";
        var candidate = "entityRow";
        var suffix = 2;
        while (!reserved.Add(candidate))
            candidate = "entityRow" + suffix++;
        return candidate;
    }

    private static HashSet<string> ReadDtoTakenNames(string rowName, IEnumerable<string>? reservedNames) {
        var taken = new HashSet<string>(reservedNames ?? [], StringComparer.Ordinal) { "db", rowName };
        return taken;
    }

    private static string UniqueReadDtoName(string preferred, ISet<string> taken) {
        var name = preferred;
        if (!taken.Add(name)) {
            var suffix = 2;
            do {
                name = preferred + suffix++;
            } while (!taken.Add(name));
        }
        return name;
    }

    /// <summary>True when a read DTO exposes a to-one navigation the model drops; its query
    /// joins the target by the explicit foreign/principal key instead of a correlated projection.</summary>
    private bool HasDroppedReadDtoReference(Entity entity) =>
        entity.Navigations.Any(navigation =>
            navigation.Cardinality is not (RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany)
            && DomainAccess.NavigationAccess(entity, new NamedTypeReference(navigation.Target.TypeName), _domain) == AccessModifier.Public
            && !IsReadableNavigation(entity, navigation)
            && _entities.Any(target => Exposed(target) && string.Equals(target.Name, navigation.Target.TypeName, StringComparison.Ordinal)));

    /// <summary>
    /// Adds an explicit join per dropped to-one navigation the read DTO exposes. A required reference
    /// is an inner <c>Join</c>; an optional reference is a <c>GroupJoin</c> + <c>SelectMany(DefaultIfEmpty)</c>.
    /// The join pair is an anonymous object so EF translates it as a transparent scope instead of a
    /// correlated object projection, which SQLite translates as a window over the whole target table.
    /// </summary>
    private (Node Query, IReadOnlyList<string> RowPath, IReadOnlyDictionary<string, IReadOnlyList<string>> NavigationPaths)
        ApplyReadDtoReferenceJoins(Entity entity, Node query, Node db, ISet<string> taken, string rowName) {
        var dropped = entity.Navigations
            .Where(navigation =>
                navigation.Cardinality is not (RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany)
                && DomainAccess.NavigationAccess(entity, new NamedTypeReference(navigation.Target.TypeName), _domain) == AccessModifier.Public
                && !IsReadableNavigation(entity, navigation))
            .Select(navigation => (Navigation: navigation,
                Target: _entities.FirstOrDefault(target => string.Equals(target.Name, navigation.Target.TypeName, StringComparison.Ordinal))))
            .Where(item => item.Target is not null && Exposed(item.Target))
            .ToList();
        if (dropped.Count == 0)
            return (query, [], new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal));

        const string currentMember = "Current";
        var rowPath = new List<string>();
        var navigationPaths = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var item in dropped) {
            var (navigation, target) = (item.Navigation, item.Target!);
            var (foreignKey, principalKey, clrType, ownerIsPrincipal) = NavigationKeyInfo(entity, navigation, target);
            var innerSet = new Member(db, Pluralizer.Pluralize(target.Name));
            var navigationMember = DomainTypeMapping.ToPascalCase(navigation.Name);
            if (string.Equals(navigationMember, currentMember, StringComparison.Ordinal))
                navigationMember = "Target";
            var rightName = UniqueReadDtoName(DomainTypeMapping.ToCamelCase(navigationMember), taken);
            var leftParameter = new Parameter(rowName);
            var leftRow = ReadDtoPath(leftParameter.Name, rowPath);
            var outerKey = ownerIsPrincipal
                ? EfProperty(clrType, leftRow, principalKey)
                : EfProperty(clrType, leftRow, foreignKey);
            var innerParameter = new Parameter(rightName);
            var innerKey = ownerIsPrincipal
                ? EfProperty(clrType, new Variable(innerParameter.Name), foreignKey)
                : EfProperty(clrType, new Variable(innerParameter.Name), principalKey);
            var outerLambda = new Lambda([leftParameter], outerKey);
            var innerLambda = new Lambda([innerParameter], innerKey);

            if (navigation.IsRequiredToOne()) {
                var leftResult = new Parameter(rowName);
                var rightResult = new Parameter(rightName);
                var pair = new AnonymousObjectCreation([
                    new AnonymousObjectMember(currentMember, new Variable(leftResult.Name)),
                    new AnonymousObjectMember(navigationMember, new Variable(rightResult.Name)),
                ]);
                query = new Invoke(new Member(query, "Join"), innerSet, outerLambda, innerLambda,
                    new Lambda([leftResult, rightResult], pair));
            }
            else {
                var pairParameter = new Parameter(rowName);
                var rightsName = UniqueReadDtoName(Pluralizer.Pluralize(rightName), taken);
                var rightsParameter = new Parameter(rightsName);
                var groupPair = new AnonymousObjectCreation([
                    new AnonymousObjectMember(currentMember, new Variable(pairParameter.Name)),
                    new AnonymousObjectMember(navigationMember, new Variable(rightsParameter.Name)),
                ]);
                query = new Invoke(new Member(query, "GroupJoin"), innerSet, outerLambda, innerLambda,
                    new Lambda([pairParameter, rightsParameter], groupPair));
                var collectionParameter = new Parameter(UniqueReadDtoName("pair", taken));
                var defaultIfEmpty = new Invoke(
                    new Member(new Member(new Variable(collectionParameter.Name), navigationMember), "DefaultIfEmpty"));
                var leftResult = new Parameter(rowName);
                var rightResult = new Parameter(rightName);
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

    /// <summary>
    /// The <c>{Domain}Projections.cs</c> unit next to the DTO file: one static class holding a private
    /// backing field per pure entity projection, a static extension property <c>To{TReadDto}</c> over the
    /// entity, and an instance extension method <c>Select{TReadDto}</c> over <c>IQueryable&lt;TEntity&gt;</c>.
    /// Empty when no entity qualifies.
    /// </summary>
    internal CompilationUnitNode BuildReadDtoProjectionsUnit() {
        var eligible = _entities.Where(entity => Exposed(entity) && HasStaticReadDtoProjection(entity)).ToList();
        if (eligible.Count == 0)
            return new CompilationUnitNode([], CSharpEmit.CSharpNamespace(_domain), [], null);
        var projections = UniqueGeneratedTypeName($"{DomainStem(_domain)}Projections");
        var fields = new List<FieldDefinitionNode>();
        var extensions = new List<ExtensionBlockNode>();
        var anyPublic = false;
        foreach (var entity in eligible) {
            var dto = ReadDtoTypeName(entity);
            var entityType = new NamedTypeReference(entity.Name);
            var dtoType = new NamedTypeReference(dto);
            var expressionType = new NamedTypeReference("System.Linq.Expressions.Expression",
                TypeArguments: [
                    new NamedTypeReference("System.Func", TypeArguments: [entityType, dtoType]),
                ]);
            var fieldName = $"To{dto}Expression";
            var projection = ReadDtoProjection(entity, new Variable("row"), 0, [], new Variable("db"),
                taken: ReadDtoTakenNames("row", null), rowName: "row");
            var memberAccess = EntityIsPublic(entity)
                && _readDtoAccess.TryGetValue(entity.Name, out var dtoAccess)
                && dtoAccess == AccessModifier.Public
                    ? AccessModifier.Public
                    : AccessModifier.Internal;
            anyPublic |= memberAccess == AccessModifier.Public;
            fields.Add(new FieldDefinitionNode(
                fieldName,
                expressionType,
                new Lambda([new Parameter("row")], projection),
                IsStatic: true,
                IsReadOnly: true,
                AccessModifier: AccessModifier.Private));
            var projectionProperty = new PropertyDefinitionNode(
                $"To{dto}",
                expressionType,
                Getter: new PropertyGetterDefinitionNode(new Variable(fieldName)),
                IsStatic: true,
                AccessModifier: memberAccess) {
                IsExpressionBodied = true,
            };
            extensions.Add(new ExtensionBlockNode(
                entityType,
                ReceiverName: null,
                Properties: [projectionProperty]));
            var queryableEntity = new NamedTypeReference("System.Linq.IQueryable", TypeArguments: [entityType]);
            var queryableDto = new NamedTypeReference("System.Linq.IQueryable", TypeArguments: [dtoType]);
            var selectMethod = new MethodDefinitionNode(
                $"Select{dto}",
                queryableDto,
                [],
                new Block([new Return(new Invoke(
                    new Member(new Variable("source"), "Select"),
                    new Member(new NamedTypeReference(entity.Name), $"To{dto}")))]),
                IsStatic: false,
                AccessModifier: memberAccess);
            extensions.Add(new ExtensionBlockNode(
                queryableEntity,
                ReceiverName: "source",
                Methods: [selectMethod]));
        }
        var classAccess = anyPublic ? AccessModifier.Public : AccessModifier.Internal;
        return new CompilationUnitNode(
            Usings: ["System.Linq"],
            Namespace: CSharpEmit.CSharpNamespace(_domain),
            Types: [
                new TypeDefinitionNode(projections, Fields: fields, AccessModifier: classAccess) {
                    IsStatic = true,
                    Extensions = extensions,
                    BlankLineBetweenMembers = true,
                },
            ],
            TopLevelStatements: null);
    }

    private bool EntityIsPublic(Entity entity) =>
        DomainAccess.WorkspaceDomainApi(_domain) || entity.Visibility == Visibility.Public;

    private string DomainStem(Domain domain) {
        var ns = CSharpEmit.CSharpNamespace(domain);
        var dot = ns.LastIndexOf('.');
        return dot < 0 ? ns : ns[(dot + 1)..];
    }

    private string UniqueGeneratedTypeName(string preferred) {
        var taken = new HashSet<string>(_domain.Types.Select(type => type.Name), StringComparer.Ordinal);
        foreach (var entity in _entities)
            taken.Add(ReadDtoTypeName(entity));
        if (!taken.Contains(preferred))
            return preferred;
        for (var suffix = 2; ; suffix++) {
            var candidate = preferred + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!taken.Contains(candidate))
                return candidate;
        }
    }
}