using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Storage;

namespace Poly.Extensions.Product;

// Navigation plan helpers shared by read DTO projections and child routes: when a navigation
// side is not public (write-only or dropped), the host reads it through the explicit shadow
// foreign key / principal key in the same SQL query.
public sealed partial class MinimalApiGenerator {
    private NavigationPlanMetadata? NavigationPlan =>
        _analysis.GetModuleMetadata<NavigationPlanMetadata>();

    private bool IsPublicNavigation(Entity owner, Relationship navigation) {
        if (!_storageLookup.TryGetValue(owner.Name, out var store))
            return DomainAccess.NavigationAccess(owner, new NamedTypeReference(navigation.Target.TypeName), _domain)
                == Poly.Introspection.AccessModifier.Public;
        var storage = store.CollectionNavigations.Concat(store.ReferenceNavigations)
            .FirstOrDefault(nav => string.Equals(nav.Source.Name, navigation.Name, StringComparison.Ordinal));
        return storage?.IsPublic
            ?? DomainAccess.NavigationAccess(owner, new NamedTypeReference(navigation.Target.TypeName), _domain)
                == Poly.Introspection.AccessModifier.Public;
    }

    private bool IsEmittedNavigation(Entity owner, Relationship navigation) =>
        NavigationPlan?.IsEmitted(owner.Name, navigation.Name) ?? true;

    private string ShadowKeyPropertyName(Entity entity) {
        var store = GetStorageEntity(entity);
        var taken = entity.Properties.Any(property => string.Equals(property.Name, "Id", StringComparison.Ordinal))
            || store.Columns.Any(column => string.Equals(column.Name, "Id", StringComparison.Ordinal));
        return taken ? "PolyId" : "Id";
    }

    private string ForeignKeyColumnType(Entity dependent, string propertyName) {
        if (GetStorageEntity(dependent).Columns.FirstOrDefault(column =>
                string.Equals(column.Name, propertyName, StringComparison.Ordinal)) is { } column)
            return column.ClrTypeName;
        return "int";
    }

    /// <summary>Resolves the physical FK property, principal key property and property CLR type for
    /// a relationship read from <paramref name="owner"/> through <paramref name="navigation"/>.</summary>
    private (string ForeignKeyProperty, string PrincipalKeyProperty, string ClrType) NavigationKeyInfo(
        Entity owner, Relationship navigation, Entity target) {
        var ownerStore = GetStorageEntity(owner);
        var targetStore = GetStorageEntity(target);
        var ownerNav = ownerStore.CollectionNavigations.Concat(ownerStore.ReferenceNavigations)
            .FirstOrDefault(nav => string.Equals(nav.Source.Name, navigation.Name, StringComparison.Ordinal));
        var navigationIsCollection = navigation.Cardinality is RelationshipCardinality.OneToMany
            or RelationshipCardinality.ManyToMany;
        if (navigationIsCollection) {
            var inverse = targetStore.CollectionNavigations.Concat(targetStore.ReferenceNavigations)
                .FirstOrDefault(nav =>
                    string.Equals(nav.Source.Target.TypeName, owner.Name, StringComparison.Ordinal)
                    && ((ownerNav?.InversePropertyName is { } inverseName
                            && string.Equals(nav.PropertyName, inverseName, StringComparison.Ordinal))
                        || (nav.InversePropertyName is { } backName
                            && string.Equals(backName, ownerNav?.PropertyName, StringComparison.Ordinal))));
            var principalKey = inverse?.PrincipalKeyPropertyName ?? ShadowKeyPropertyName(owner);
            var foreignKey = inverse?.ForeignKeyPropertyName
                ?? (inverse is not null
                    ? inverse.PropertyName + principalKey
                    : owner.Name + principalKey);
            var clrType = inverse?.ForeignKeyPropertyName is { } scalarFk
                ? ForeignKeyColumnType(target, scalarFk)
                : "int";
            return (foreignKey, principalKey, clrType);
        }
        var principalShadowKey = ownerNav?.PrincipalKeyPropertyName ?? ShadowKeyPropertyName(target);
        var fk = ownerNav?.ForeignKeyPropertyName
            ?? (ownerNav?.PropertyName ?? DomainTypeMapping.ToPascalCase(navigation.Name)) + principalShadowKey;
        var fkType = ownerNav?.ForeignKeyPropertyName is { } ownedScalarFk
            ? ForeignKeyColumnType(owner, ownedScalarFk)
            : "int";
        return (fk, principalShadowKey, fkType);
    }

    private static Node EfProperty(string clrType, Node row, string propertyName) =>
        new Invoke(
            new Member(new NamedTypeReference("Microsoft.EntityFrameworkCore.EF"), "Property"),
            row,
            new Constant(propertyName)) {
            TypeArguments = [ClrTypeNode(clrType)]
        };

    private Node CorrelatedCollectionQuery(
        Entity owner, Relationship navigation, Entity target, Node ownerRow, Node db, int depth,
        IReadOnlyList<Entity> ancestors) {
        var (foreignKey, principalKey, clrType) = NavigationKeyInfo(owner, navigation, target);
        var childRow = new Variable($"__c{_readDtoProjectionLambda++}");
        var predicate = new Equal(
            EfProperty(clrType, childRow, foreignKey),
            EfProperty(clrType, ownerRow, principalKey));
        Node query = new Member(db, Pluralizer.Pluralize(target.Name));
        query = new Invoke(new Member(query, "Where"),
            new Lambda([new Parameter(childRow.Name)], predicate));
        var childDto = new NamedTypeReference(ReadDtoTypeName(target));
        query = new Invoke(new Member(query, "Select"),
            new Lambda([new Parameter(childRow.Name)],
                ReadDtoProjection(target, childRow, depth + 1, [.. ancestors, owner], db)));
        return new Invoke(new Member(new NamedTypeReference("System.Linq.Enumerable"), "ToList"), query);
    }

    private Node CorrelatedReferenceQuery(
        Entity owner, Relationship navigation, Entity target, Node ownerRow, Node db, int depth,
        IReadOnlyList<Entity> ancestors, bool required) {
        var (foreignKey, principalKey, clrType) = NavigationKeyInfo(owner, navigation, target);
        var principalRow = new Variable($"__p{_readDtoProjectionLambda++}");
        var predicate = new Equal(
            EfProperty(clrType, principalRow, principalKey),
            EfProperty(clrType, ownerRow, foreignKey));
        Node query = new Member(db, Pluralizer.Pluralize(target.Name));
        query = new Invoke(new Member(query, "Where"),
            new Lambda([new Parameter(principalRow.Name)], predicate));
        query = new Invoke(new Member(query, "Select"),
            new Lambda([new Parameter(principalRow.Name)],
                ReadDtoProjection(target, principalRow, depth + 1, [.. ancestors, owner], db)));
        Node first = new Invoke(new Member(new NamedTypeReference("System.Linq.Enumerable"), "FirstOrDefault"), query);
        return required ? new NullForgiving(first) : first;
    }

    private Node ChildQueryFromParent(
        Entity parentEntity, Relationship parentNavigation, Entity childEntity, Node parentRow, Node db) {
        var (foreignKey, principalKey, clrType) = NavigationKeyInfo(parentEntity, parentNavigation, childEntity);
        var childRow = new Variable("__row");
        var predicate = new Equal(
            EfProperty(clrType, childRow, foreignKey),
            EfProperty(clrType, parentRow, principalKey));
        Node query = new Member(db, Pluralizer.Pluralize(childEntity.Name));
        return new Invoke(new Member(query, "Where"),
            new Lambda([new Parameter(childRow.Name)], predicate));
    }
}

public sealed partial class MinimalApiGenerator {
    private static Relationship? FindRelationship(Entity entity, string relationshipName) {
        var pascal = DomainTypeMapping.ToPascalCase(relationshipName);
        return entity.Navigations.FirstOrDefault(nav =>
            string.Equals(nav.Name, relationshipName, StringComparison.Ordinal)
            || string.Equals(nav.Name, pascal, StringComparison.Ordinal)
            || string.Equals(DomainTypeMapping.ToPascalCase(nav.Name), pascal, StringComparison.Ordinal));
    }

    private Node SingularChildQueryFromParent(
        Entity parentEntity, Relationship parentNavigation, Entity childEntity, Node parentRow, Node db) {
        var (foreignKey, principalKey, clrType) = NavigationKeyInfo(parentEntity, parentNavigation, childEntity);
        var childRow = new Variable("__row");
        var predicate = new Equal(
            EfProperty(clrType, childRow, principalKey),
            EfProperty(clrType, parentRow, foreignKey));
        Node query = new Member(db, Pluralizer.Pluralize(childEntity.Name));
        return new Invoke(new Member(query, "Where"),
            new Lambda([new Parameter(childRow.Name)], predicate));
    }
}
