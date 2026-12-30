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

    /// <summary>A navigation whose public member is readable; child routes use it directly only then.
    /// A write-only internal member stays out of route queries and is reached through the explicit FK.</summary>
    private bool IsReadableNavigation(Entity owner, Relationship navigation) =>
        NavigationPlan?.IsUsed(owner.Name, navigation.Name) ?? IsPublicNavigation(owner, navigation);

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

    /// <summary>Resolves the physical FK property, principal key property, property CLR type and
    /// whether <paramref name="owner"/> is the principal end, for a relationship read from
    /// <paramref name="owner"/> through <paramref name="navigation"/>.</summary>
    private (string ForeignKeyProperty, string PrincipalKeyProperty, string ClrType, bool OwnerIsPrincipal) NavigationKeyInfo(
        Entity owner, Relationship navigation, Entity target) {
        var ownerStore = GetStorageEntity(owner);
        var targetStore = GetStorageEntity(target);
        var ownerNav = ownerStore.CollectionNavigations.Concat(ownerStore.ReferenceNavigations)
            .FirstOrDefault(nav => string.Equals(nav.Source.Name, navigation.Name, StringComparison.Ordinal));
        var inverse = targetStore.CollectionNavigations.Concat(targetStore.ReferenceNavigations)
            .FirstOrDefault(nav =>
                string.Equals(nav.Source.Target.TypeName, owner.Name, StringComparison.Ordinal)
                && ((ownerNav?.InversePropertyName is { } inverseName
                        && string.Equals(nav.PropertyName, inverseName, StringComparison.Ordinal))
                    || (nav.InversePropertyName is { } backName
                        && string.Equals(backName, ownerNav?.PropertyName, StringComparison.Ordinal))));
        var navigationIsCollection = navigation.Cardinality is RelationshipCardinality.OneToMany
            or RelationshipCardinality.ManyToMany;
        if (navigationIsCollection) {
            var principalKey = inverse?.PrincipalKeyPropertyName ?? ShadowKeyPropertyName(owner);
            var foreignKey = inverse?.ForeignKeyPropertyName
                ?? (inverse is not null
                    ? inverse.PropertyName + principalKey
                    : owner.Name + principalKey);
            var clrType = inverse?.ForeignKeyPropertyName is { } scalarFk
                ? ForeignKeyColumnType(target, scalarFk)
                : "int";
            return (foreignKey, principalKey, clrType, true);
        }
        var inverseConfigured = inverse?.ConfiguresForeignKey == true || ownerNav?.ConfiguresForeignKey == false;
        if (inverse is not null && inverseConfigured && ownerNav?.ConfiguresForeignKey != true) {
            // The owner is the principal end: the dependent target holds the foreign key.
            var principalKey = ownerNav?.PrincipalKeyPropertyName ?? ShadowKeyPropertyName(owner);
            var foreignKey = inverse.ForeignKeyPropertyName
                ?? inverse.PropertyName + principalKey;
            var clrType = inverse.ForeignKeyPropertyName is { } scalarFk
                ? ForeignKeyColumnType(target, scalarFk)
                : "int";
            return (foreignKey, principalKey, clrType, true);
        }
        var principalShadowKey = ownerNav?.PrincipalKeyPropertyName ?? ShadowKeyPropertyName(target);
        var fk = ownerNav?.ForeignKeyPropertyName
            ?? (ownerNav?.PropertyName ?? DomainTypeMapping.ToPascalCase(navigation.Name)) + principalShadowKey;
        var fkType = ownerNav?.ForeignKeyPropertyName is { } ownedScalarFk
            ? ForeignKeyColumnType(owner, ownedScalarFk)
            : "int";
        return (fk, principalShadowKey, fkType, false);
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
        IReadOnlyList<Entity> ancestors, ISet<string> taken, string rowName) {
        var (foreignKey, principalKey, clrType, _) = NavigationKeyInfo(owner, navigation, target);
        var childName = UniqueReadDtoName(DomainTypeMapping.ToCamelCase(target.Name), taken);
        var childRow = new Variable(childName);
        var predicate = new Equal(
            EfProperty(clrType, childRow, foreignKey),
            EfProperty(clrType, ownerRow, principalKey));
        Node query = new Member(db, Pluralizer.Pluralize(target.Name));
        query = new Invoke(new Member(query, "Where"),
            new Lambda([new Parameter(childRow.Name)], predicate));
        query = new Invoke(new Member(query, "Select"),
            new Lambda([new Parameter(childRow.Name)],
                ReadDtoProjection(target, childRow, depth + 1, [.. ancestors, owner], db, taken: taken, rowName: childName)));
        return new Invoke(new Member(query, "ToList"));
    }

    private Node CorrelatedReferenceQuery(
        Entity owner, Relationship navigation, Entity target, Node ownerRow, Node db, int depth,
        IReadOnlyList<Entity> ancestors, bool required, ISet<string> taken, string rowName) {
        var (foreignKey, principalKey, clrType, ownerIsPrincipal) = NavigationKeyInfo(owner, navigation, target);
        var principalName = UniqueReadDtoName(DomainTypeMapping.ToCamelCase(target.Name), taken);
        var principalRow = new Variable(principalName);
        var predicate = ownerIsPrincipal
            ? new Equal(
                EfProperty(clrType, principalRow, foreignKey),
                EfProperty(clrType, ownerRow, principalKey))
            : new Equal(
                EfProperty(clrType, principalRow, principalKey),
                EfProperty(clrType, ownerRow, foreignKey));
        Node query = new Member(db, Pluralizer.Pluralize(target.Name));
        query = new Invoke(new Member(query, "Where"),
            new Lambda([new Parameter(principalRow.Name)], predicate));
        query = new Invoke(new Member(query, "Select"),
            new Lambda([new Parameter(principalRow.Name)],
                ReadDtoProjection(target, principalRow, depth + 1, [.. ancestors, owner], db, taken: taken, rowName: principalName)));
        Node first = new Invoke(new Member(query, "FirstOrDefault"));
        return required ? new NullForgiving(first) : first;
    }

    private Node ChildQueryFromParent(
        Entity parentEntity, Relationship parentNavigation, Entity childEntity, Node parentRow, Node db, string rowName) {
        var (foreignKey, principalKey, clrType, ownerIsPrincipal) = NavigationKeyInfo(parentEntity, parentNavigation, childEntity);
        var childRow = new Variable(rowName);
        var predicate = ownerIsPrincipal
            ? new Equal(
                EfProperty(clrType, childRow, foreignKey),
                EfProperty(clrType, parentRow, principalKey))
            : new Equal(
                EfProperty(clrType, childRow, principalKey),
                EfProperty(clrType, parentRow, foreignKey));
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
        Entity parentEntity, Relationship parentNavigation, Entity childEntity, Node parentRow, Node db, string rowName) {
        var (foreignKey, principalKey, clrType, ownerIsPrincipal) = NavigationKeyInfo(parentEntity, parentNavigation, childEntity);
        var childRow = new Variable(rowName);
        var predicate = ownerIsPrincipal
            ? new Equal(
                EfProperty(clrType, childRow, foreignKey),
                EfProperty(clrType, parentRow, principalKey))
            : new Equal(
                EfProperty(clrType, childRow, principalKey),
                EfProperty(clrType, parentRow, foreignKey));
        Node query = new Member(db, Pluralizer.Pluralize(childEntity.Name));
        return new Invoke(new Member(query, "Where"),
            new Lambda([new Parameter(childRow.Name)], predicate));
    }
}

public sealed partial class MinimalApiGenerator {
    /// <summary><c>await db.Children.AnyAsync(child =&gt; childKeyMatch &amp;&amp; db.Parents.Any(parent =&gt;
    /// parentKeyMatch &amp;&amp; child.FK == parent.PK))</c> for a child route whose parent collection
    /// member is dropped: membership is decided through the explicit foreign key, one SQL query.</summary>
    private Node ChildMembershipExists(Entity parentEntity, Entity childEntity, Relationship parentNavigation,
        string parentKeyParam, string childKeyParam) {
        var (foreignKey, principalKey, clrType, _) = NavigationKeyInfo(parentEntity, parentNavigation, childEntity);
        var parentStore = GetStorageEntity(parentEntity);
        var childStore = GetStorageEntity(childEntity);
        var taken = new HashSet<string>(StringComparer.Ordinal) { "db", parentKeyParam, childKeyParam };
        var parentRow = new Variable(UniqueReadDtoName("parent", taken));
        var childRow = new Variable(UniqueReadDtoName("child", taken));
        var parentPredicate = RouteKeyPredicate(parentEntity, parentStore, RouteKeyFor(parentStore),
            parentRow, new Variable(parentKeyParam));
        var childPredicate = RouteKeyPredicate(childEntity, childStore, RouteKeyFor(childStore),
            childRow, new Variable(childKeyParam));
        var link = new Equal(
            EfProperty(clrType, childRow, foreignKey),
            EfProperty(clrType, parentRow, principalKey));
        var parentAny = new Invoke(
            new Member(new Member(new Variable("db"), Pluralizer.Pluralize(parentEntity.Name)), "Any"),
            new Lambda([new Parameter(parentRow.Name)], new Poly.AbstractSyntax.Nodes.And(parentPredicate, link)));
        var childAny = new Invoke(
            new Member(new Member(new Variable("db"), Pluralizer.Pluralize(childEntity.Name)), "AnyAsync"),
            new Lambda([new Parameter(childRow.Name)], new Poly.AbstractSyntax.Nodes.And(childPredicate, parentAny)));
        return ConfiguredAwait(childAny);
    }

    /// <summary>Target entities whose dropped collection create-in this action records on the entity
    /// for the handler to attach to its DbSet.</summary>
    private IReadOnlyList<Entity> CapturedCreatedTargets(Entity entity, BehaviorAction action) {
        var plan = NavigationPlan;
        if (plan is null)
            return [];
        var targets = new List<Entity>();
        foreach (var (rel, target) in ActionCreateInTargets(entity, action)) {
            if (DomainModuleLowering.CapturesCreatedChild(entity, rel, plan) && !targets.Contains(target))
                targets.Add(target);
        }
        return targets;
    }

    /// <summary>Target entities created by an action's create-in whose parent collection member is
    /// dropped: the returned created child must be added to its DbSet so EF discovers the row.</summary>
    private IReadOnlyList<Entity> DroppedCollectionCreatedTargets(Entity entity, BehaviorAction action) {
        var plan = NavigationPlan;
        if (plan is null)
            return [];
        var targets = new List<Entity>();
        foreach (var (rel, target) in ActionCreateInTargets(entity, action)) {
            if (rel.Cardinality is not (RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany))
                continue;
            if (plan.IsEmitted(entity.Name, rel.Name))
                continue;
            if (!targets.Contains(target))
                targets.Add(target);
        }
        return targets;
    }

    /// <summary>Dropped collection relationships an action creates in, across every same-named
    /// definition on the entity and its stages.</summary>
    private IReadOnlyList<(Relationship Relationship, Entity Target)> ActionCreateInTargets(
        Entity entity, BehaviorAction action) {
        var found = new List<(Relationship Relationship, Entity Target)>();
        void Walk(Effect effect) {
            switch (effect) {
                case Poly.DomainModeling.Ontology.Effects.CreateEntityInRelationshipEffect createIn: {
                        var rel = entity.Navigations.FirstOrDefault(nav =>
                            string.Equals(nav.Name, createIn.RelationshipName, StringComparison.Ordinal));
                        if (rel is null
                            || rel.Cardinality is not (RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany))
                            break;
                        var target = _entities.FirstOrDefault(e =>
                            string.Equals(e.Name, rel.Target.TypeName, StringComparison.Ordinal));
                        if (target is not null)
                            found.Add((rel, target));
                        break;
                    }
                case Poly.DomainModeling.Ontology.Effects.CompositeEffect composite:
                    foreach (var nested in composite.Effects)
                        Walk(nested);
                    break;
                case Poly.DomainModeling.Ontology.Effects.ConditionalEffect conditional:
                    foreach (var nested in conditional.ThenEffects)
                        Walk(nested);
                    foreach (var nested in conditional.ElseEffects ?? [])
                        Walk(nested);
                    break;
                case Poly.DomainModeling.Ontology.Effects.ForEachEffect forEach:
                    foreach (var nested in forEach.Body)
                        Walk(nested);
                    break;
            }
        }
        foreach (var definition in entity.Actions
                     .Concat(entity.Stages.SelectMany(stage => stage.Actions))
                     .Where(candidate => string.Equals(candidate.Name, action.Name, StringComparison.Ordinal)))
            foreach (var effect in definition.Effects)
                Walk(effect);
        return found;
    }
}
