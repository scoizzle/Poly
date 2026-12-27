using Poly.Extensions.Storage;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;
using Poly.DomainModeling.Ontology.Effects;
using Poly.DomainModeling.Meaning;
using Poly.Extensions.CSharp;
using Poly.Introspection;

using Poly.Interpretation;
namespace Poly.Extensions.Product;

// DbContextGenerator (Tables) — entity config block: ToTable, shadow key, columns, indexes, navigations, table names.
public sealed partial class DbContextGenerator {
    /// <summary>A composite unique index derived from a scoped uniqueness guard
    /// (<c>require none children where key == value</c> with a matching <c>create in children</c>):
    /// the child key properties plus the owning foreign-key property (#1626).</summary>
    internal sealed record ScopedUniqueIndexSpec(
        string EntityName,
        string TableName,
        IReadOnlyList<string> Properties,
        IReadOnlyList<string> Columns,
        IReadOnlyList<string> KeyProperties);

    /// <summary>Derives the scoped uniqueness indexes the model's action guards require. Only a
    /// guard that is a conjunction of equality comparisons between child properties and values
    /// outside the child, paired with an action that creates into that collection, can be a
    /// composite unique index; inequality/count/sum/OR guards stay on loaded data and parent
    /// concurrency. Duplicate indexes and indexes already implied by a unique child column or
    /// declared child key are never emitted.</summary>
    internal static IReadOnlyList<ScopedUniqueIndexSpec> ScopedUniqueIndexesOf(Domain domain, StorageModel storageModel) {
        var entities = domain.Types.OfType<Entity>().ToDictionary(entity => entity.Name, StringComparer.Ordinal);
        var stores = storageModel.Entities.ToDictionary(store => store.Name, StringComparer.Ordinal);
        var result = new List<ScopedUniqueIndexSpec>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parent in entities.Values) {
            if (!stores.TryGetValue(parent.Name, out var parentStore))
                continue;
            foreach (var (action, stageName) in ActionsOf(parent)) {
                var created = new HashSet<string>(StringComparer.Ordinal);
                CollectCreatedCollections(action.Effects, created);
                if (created.Count == 0)
                    continue;
                var policies = action.Policies
                    .Concat(stageName is not null
                        ? parent.Stages.Where(stage => string.Equals(stage.Name, stageName, StringComparison.Ordinal))
                            .SelectMany(stage => stage.Policies)
                        : []);
                foreach (var policy in policies) {
                    foreach (var none in NoneExpressionsOf(parent, policy.Expression, new HashSet<string>(StringComparer.Ordinal))) {
                        if (!created.Contains(none.RelationshipName))
                            continue;
                        var navigation = parent.Navigations.FirstOrDefault(candidate =>
                            string.Equals(candidate.Name, none.RelationshipName, StringComparison.Ordinal)
                            && candidate.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany);
                        if (navigation is null || navigation.Cardinality != RelationshipCardinality.OneToMany)
                            continue;
                        var storageNavigation = parentStore.CollectionNavigations.FirstOrDefault(candidate =>
                            string.Equals(candidate.Source.Name, none.RelationshipName, StringComparison.Ordinal));
                        if (storageNavigation is null
                            || !entities.TryGetValue(navigation.Target.TypeName, out var child)
                            || !stores.TryGetValue(child.Name, out var childStore))
                            continue;
                        var keyBindings = ChildKeyBindings(child, none.Body);
                        if (keyBindings is null || keyBindings.Count == 0)
                            continue;
                        var keyProperties = keyBindings.Select(binding => binding.Property).ToList();
                        if (!AllCreatorsGuardUniqueness(parent, child, none.RelationshipName, keyBindings))
                            continue;
                        var keyColumns = new List<StorageColumn>(keyProperties.Count);
                        var valid = true;
                        foreach (var propertyName in keyProperties) {
                            var column = childStore.Columns.FirstOrDefault(candidate =>
                                string.Equals(candidate.Name, propertyName, StringComparison.OrdinalIgnoreCase));
                            if (column is null || !column.IsRequired) {
                                valid = false;
                                break;
                            }
                            keyColumns.Add(column);
                        }
                        if (!valid)
                            continue;
                        // A single unique child column or a declared child key over a subset of the
                        // key properties already enforces this uniqueness globally.
                        if (keyColumns.Any(column => column.IsUnique))
                            continue;
                        var keyColumnNames = keyColumns
                            .Select(column => column.Name)
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                        if (childStore.KeyIndex is { IsUnique: true } keyIndex
                            && keyIndex.Columns.All(column => keyColumnNames.Contains(column.Name)))
                            continue;
                        if (!TryOwningForeignKeyProperties(
                                parent, parentStore, childStore, storageNavigation,
                                out var foreignKeyProperties, out var foreignKeyColumns))
                            continue;
                        var keyClrProperties = keyColumns
                            .Select(column => DomainTypeMapping.ToPascalCase(column.Name))
                            .ToList();
                        var properties = keyClrProperties.Concat(foreignKeyProperties.Select(DomainTypeMapping.ToPascalCase))
                            .Distinct(StringComparer.Ordinal)
                            .ToList();
                        var columns = keyColumns.Select(column => column.ColumnName)
                            .Concat(foreignKeyColumns)
                            .ToList();
                        var dedupeKey = child.Name + ":" + string.Join("|",
                            properties.OrderBy(name => name, StringComparer.Ordinal));
                        if (!seen.Add(dedupeKey))
                            continue;
                        result.Add(new ScopedUniqueIndexSpec(
                            child.Name, childStore.TableName, properties, columns, keyClrProperties));
                    }
                }
            }
        }
        return result;
    }

    private static IEnumerable<(Poly.DomainModeling.Ontology.Action Action, string? StageName)> ActionsOf(Entity entity) {
        foreach (var action in entity.Actions)
            yield return (action, null);
        foreach (var stage in entity.Stages)
            foreach (var action in stage.Actions)
                yield return (action, stage.Name);
    }

    private static void CollectCreatedCollections(IEnumerable<Effect> effects, HashSet<string> into) {
        foreach (var effect in effects) {
            switch (effect) {
                case CreateEntityInRelationshipEffect createIn:
                    into.Add(createIn.RelationshipName);
                    break;
                case CompositeEffect composite:
                    CollectCreatedCollections(composite.Effects, into);
                    break;
                case ConditionalEffect conditional:
                    CollectCreatedCollections(conditional.ThenEffects, into);
                    if (conditional.ElseEffects is { Count: > 0 } otherwise)
                        CollectCreatedCollections(otherwise, into);
                    break;
                case ForEachEffect loop:
                    CollectCreatedCollections(loop.Body, into);
                    break;
            }
        }
    }

    private static IEnumerable<NoneExpr> NoneExpressionsOf(
        Entity scope, DomainExpression expression, HashSet<string> activePolicies) {
        switch (expression) {
            case NoneExpr none:
                yield return none;
                yield break;
            case Poly.DomainModeling.Ontology.And and:
                foreach (var found in NoneExpressionsOf(scope, and.Left, activePolicies))
                    yield return found;
                foreach (var found in NoneExpressionsOf(scope, and.Right, activePolicies))
                    yield return found;
                yield break;
            case PropertyAccess property: {
                    if (scope.Properties.Any(candidate => string.Equals(candidate.Name, property.Name, StringComparison.Ordinal)))
                        yield break;
                    var policy = scope.Policies
                        .Concat(scope.Stages.SelectMany(stage => stage.Policies))
                        .FirstOrDefault(candidate => !candidate.IsInlineGuard
                            && string.Equals(candidate.Name, property.Name, StringComparison.Ordinal));
                    if (policy is null)
                        yield break;
                    var key = scope.Name + "." + policy.Name;
                    if (!activePolicies.Add(key))
                        yield break;
                    try {
                        foreach (var found in NoneExpressionsOf(scope, policy.Expression, activePolicies))
                            yield return found;
                    }
                    finally {
                        activePolicies.Remove(key);
                    }
                    yield break;
                }
        }
    }

    private static IReadOnlyList<(string Property, DomainExpression Value)>? ChildKeyBindings(
        Entity child, DomainExpression body) {
        var comparisons = new List<Comparison>();
        if (!FlattenEqualityConjunction(body, comparisons))
            return null;
        var bindings = new List<(string Property, DomainExpression Value)>();
        foreach (var comparison in comparisons) {
            if (comparison.Kind != ComparisonKind.Equal)
                return null;
            var leftIsChild = IsChildProperty(child, comparison.Left, out var leftName);
            var rightIsChild = IsChildProperty(child, comparison.Right, out var rightName);
            if (leftIsChild == rightIsChild)
                return null;
            var name = leftIsChild ? leftName : rightName;
            var other = leftIsChild ? comparison.Right : comparison.Left;
            if (ReferencesChildProperty(child, other))
                return null;
            if (!bindings.Any(binding => string.Equals(binding.Property, name, StringComparison.Ordinal)))
                bindings.Add((name, other));
        }
        return bindings;
    }

    /// <summary>
    /// A database unique index constrains every insert into the child table, not only the action
    /// whose guard derived it. Emit it only when every action that creates into that collection
    /// guards the same key properties and writes the same guarded values; an unguarded or
    /// differently guarded creation path keeps the race protection on parent concurrency instead.
    /// </summary>
    private static bool AllCreatorsGuardUniqueness(
        Entity parent,
        Entity child,
        string relationshipName,
        IReadOnlyList<(string Property, DomainExpression Value)> expected) {
        var expectedText = expected.ToDictionary(
            binding => binding.Property,
            binding => StructuralExpressionPrinter.PrintExpression(binding.Value),
            StringComparer.Ordinal);
        foreach (var (action, stageName) in ActionsOf(parent)) {
            var creates = new List<CreateEntityInRelationshipEffect>();
            CollectCreatesIn(action.Effects, relationshipName, creates);
            if (creates.Count == 0)
                continue;
            var policies = action.Policies
                .Concat(stageName is not null
                    ? parent.Stages.Where(stage => string.Equals(stage.Name, stageName, StringComparison.Ordinal))
                        .SelectMany(stage => stage.Policies)
                    : []);
            var guarded = false;
            foreach (var policy in policies) {
                foreach (var none in NoneExpressionsOf(parent, policy.Expression, new HashSet<string>(StringComparer.Ordinal))) {
                    if (!string.Equals(none.RelationshipName, relationshipName, StringComparison.Ordinal))
                        continue;
                    var candidate = ChildKeyBindings(child, none.Body);
                    if (candidate is null || candidate.Count != expected.Count)
                        continue;
                    if (!candidate.All(binding =>
                            expectedText.TryGetValue(binding.Property, out var text)
                            && string.Equals(text, StructuralExpressionPrinter.PrintExpression(binding.Value), StringComparison.Ordinal)))
                        continue;
                    guarded = creates.Any(create => create.Initializers.All(initializer =>
                        !expectedText.TryGetValue(initializer.PropertyName, out var text)
                        || string.Equals(text, StructuralExpressionPrinter.PrintExpression(initializer.Expression), StringComparison.Ordinal))
                        && expected.All(binding => create.Initializers.Any(initializer =>
                            string.Equals(initializer.PropertyName, binding.Property, StringComparison.Ordinal))));
                    if (guarded)
                        break;
                }
                if (guarded)
                    break;
            }
            if (!guarded)
                return false;
        }
        return true;
    }

    private static void CollectCreatesIn(
        IEnumerable<Effect> effects, string relationshipName, List<CreateEntityInRelationshipEffect> into) {
        foreach (var effect in effects) {
            switch (effect) {
                case CreateEntityInRelationshipEffect createIn
                    when string.Equals(createIn.RelationshipName, relationshipName, StringComparison.Ordinal):
                    into.Add(createIn);
                    break;
                case CompositeEffect composite:
                    CollectCreatesIn(composite.Effects, relationshipName, into);
                    break;
                case ConditionalEffect conditional:
                    CollectCreatesIn(conditional.ThenEffects, relationshipName, into);
                    if (conditional.ElseEffects is { Count: > 0 } otherwise)
                        CollectCreatesIn(otherwise, relationshipName, into);
                    break;
                case ForEachEffect loop:
                    CollectCreatesIn(loop.Body, relationshipName, into);
                    break;
            }
        }
    }

    private static bool FlattenEqualityConjunction(DomainExpression expression, List<Comparison> into) {
        switch (expression) {
            case Poly.DomainModeling.Ontology.And and:
                return FlattenEqualityConjunction(and.Left, into)
                    && FlattenEqualityConjunction(and.Right, into);
            case Comparison comparison:
                into.Add(comparison);
                return true;
            default:
                return false;
        }
    }

    private static bool IsChildProperty(Entity child, DomainExpression expression, out string propertyName) {
        if (expression is PropertyAccess property
            && child.Properties.Any(candidate => string.Equals(candidate.Name, property.Name, StringComparison.Ordinal))) {
            propertyName = property.Name;
            return true;
        }
        propertyName = string.Empty;
        return false;
    }

    private static bool ReferencesChildProperty(Entity child, DomainExpression expression) {
        if (expression is PropertyAccess property
            && child.Properties.Any(candidate => string.Equals(candidate.Name, property.Name, StringComparison.Ordinal)))
            return true;
        return expression.Children.OfType<DomainExpression>()
            .Any(nested => ReferencesChildProperty(child, nested));
    }

    private static bool TryOwningForeignKeyProperties(
        Entity parent,
        StorageEntity parentStore,
        StorageEntity childStore,
        StorageNavigation navigation,
        out IReadOnlyList<string> properties,
        out IReadOnlyList<string> columns) {
        properties = [];
        columns = [];
        StorageNavigation? reference = null;
        if (navigation.InversePropertyName is { } inversePropertyName) {
            reference = childStore.ReferenceNavigations.FirstOrDefault(candidate =>
                string.Equals(candidate.PropertyName, inversePropertyName, StringComparison.Ordinal));
        }
        if (reference is not null) {
            if (!reference.ConfiguresForeignKey || reference.OnDelete is null)
                return false;
            if (reference.ForeignKeyPropertyName is { } foreignKeyProperty) {
                var column = childStore.Columns.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, foreignKeyProperty, StringComparison.OrdinalIgnoreCase));
                if (column is null)
                    return false;
                properties = [DomainTypeMapping.ToPascalCase(column.Name)];
                columns = [column.ColumnName];
                return true;
            }
            var shadow = reference.PropertyName + ShadowKeyName(parent, parentStore);
            properties = [shadow];
            columns = [shadow];
            return true;
        }
        if (!navigation.ConfiguresForeignKey || navigation.OnDelete is null)
            return false;
        var unidirectionalShadow = parent.Name + ShadowKeyName(parent, parentStore);
        properties = [unidirectionalShadow];
        columns = [unidirectionalShadow];
        return true;
    }
    private StorageEntity GetStorageEntity(Entity entity) =>
        _storageLookup[entity.Name];

    /// <summary>Builds Syntax IR for a single entity's OnModelCreating config block.</summary>
    private Node BuildEntityConfig(Entity entity) {
        var store = GetStorageEntity(entity);
        var tableName = store.TableName;
        if (store.KeyIndex is null && entity.KeyProperties.Count > 0)
            throw new InvalidOperationException(
                $"Entity '{entity.Name}' declares key({string.Join(", ", entity.KeyProperties)}) "
                + "but storage mapped no columns for it; the DbContext cannot enforce the declared key.");

        // Lambda parameter: b
        var bParam = new Parameter("b");

        // Build statements inside the lambda body
        var bodyNodes = new List<Node>();

        // b.ToTable("TableName") — or with verified-range CHECK constraints via the modern
        // ToTable(tableBuilder => …) API (HasCheckConstraint on EntityTypeBuilder is obsolete).
        // Checks are emitted only when the invariant analysis PROVED no effect can produce an
        // out-of-range value, so the DB constraints are sound. A declared length is its own CHECK
        // (#563): Create and assign guard every write, so the DB can state it too.
        // CHECK SQL is dialect-specific (quoting, length functions, casts): provider-neutral persistence
        // emits none and leaves enforcement to the domain plus the host provider's schema (#1551).
        var checks = _dialect.IsProviderNeutral
            ? []
            : store.Columns
                .Where(c => c.IsRangeVerified && c.VerifiedRange is { } vr && (vr.Min is not null || vr.Max is not null))
                .Select(c => (Name: _dialect.ConstraintName(store.TableName, c.ColumnName), Sql: CheckSql(c)))
                .Concat(store.Columns
                    .Select(c => (Name: _dialect.ConstraintName(store.TableName, c.ColumnName, "_length"), Sql: LengthCheckSql(c)))
                    .Where(c => c.Sql is not null)
                    .Select(c => (c.Name, Sql: c.Sql!)))
                .ToList();
        if (checks.Count == 0) {
            bodyNodes.Add(new Invoke(
                new Member(bParam, "ToTable"),
                new Constant(tableName)
            ));
        }
        else {
            var tParam = new Parameter("t");
            var tBody = checks.Select(check => (Node)new Invoke(
                new Member(tParam, "HasCheckConstraint"),
                new Constant(check.Name), new Constant(check.Sql))).ToList();
            bodyNodes.Add(new Invoke(
                new Member(bParam, "ToTable"),
                new Constant(tableName),
                new Lambda([tParam], new Block(tBody))
            ));
        }

        // Synthetic int identity. A `unique` property is a unique index, not the primary key,
        // so a second unique on the same entity is stored instead of dropped.
        // PolyId when the entity already has a CLR property named Id.
        var shadowKey = ShadowKeyName(entity, store);
        bodyNodes.Add(new Invoke(
            new Member(bParam, "Property"),
            new Constant(shadowKey)
        ) {
            TypeArguments = [TypeReference.To(typeof(int))]
        });
        bodyNodes.Add(new Invoke(
            new Member(bParam, "HasKey"),
            new Constant(shadowKey)
        ));

        // Optimistic concurrency (#626, #653): every stored entity carries an integer token the host bumps before a
        // modifying save, so a read-modify-write that lost the race updates no row and answers 409 instead of
        // overwriting one. A shadow column, never a CLR member: the entity and its DTO keep their shape. The default
        // lets a row written outside this context (raw SQL, another writer) start at the same token as one inserted here.
        var versionColumn = new Invoke(
            new Member(bParam, "Property"),
            new Constant(VersionPropertyName())) {
            TypeArguments = [TypeReference.To(typeof(long))]
        };
        var concurrencyToken = new Invoke(new Member(versionColumn, "IsConcurrencyToken"));
        bodyNodes.Add(new Invoke(new Member(concurrencyToken, "HasDefaultValue"), new Constant(0L)));

        // A workspace entity that produces contract events keeps its per-transition event version
        // in the private field the lowered action increments. Map that field to a real column so
        // the version survives DbContext reloads (and matches WorkspaceSimulator's per-invocation
        // version); otherwise every reload restarts at 0 and reuses idempotency keys.
        if (EntityProducesContractEvents(entity)) {
            var eventVersionField = ContractEventVersionNames.FieldName(entity);
            var eventVersionColumn = ContractEventVersionNames.ColumnName(TakenColumnNames(entity, store));
            var eventVersion = new Invoke(
                new Member(bParam, "Property"),
                new Constant(eventVersionField)) {
                TypeArguments = [TypeReference.To(typeof(long))]
            };
            var mappedEventVersion = new Invoke(
                new Member(eventVersion, "HasColumnName"),
                new Constant(eventVersionColumn));
            bodyNodes.Add(new Invoke(
                new Member(mappedEventVersion, "HasField"),
                new Constant(eventVersionField)));
        }

        // Column configurations
        foreach (var col in store.Columns)
            bodyNodes.Add(BuildColumnConfigNode(bParam, col));

        foreach (var col in store.Columns.Where(c => c.IsUnique))
            bodyNodes.Add(BuildUniqueIndexNode(bParam, col.Name));

        // The declared key(...) is the entity's identity invariant (#1625). A single-column key over
        // an already-unique column has its index above; never emit a duplicate one. EF's params
        // string[] overload takes the same CLR property names as the single-property lambda and
        // produces the same composite unique index in key order.
        if (store.KeyIndex is { IsUnique: true } keyIndex) {
            var keyColumns = keyIndex.Columns;
            if (keyColumns.Count == 1 && !keyColumns[0].IsUnique)
                bodyNodes.Add(BuildUniqueIndexNode(bParam, keyColumns[0].Name));
            else if (keyColumns.Count > 1)
                bodyNodes.Add(new Invoke(
                    new Member(
                        new Invoke(
                            new Member(bParam, "HasIndex"),
                            [.. keyColumns.Select(column => (Node)new Constant(DomainTypeMapping.ToPascalCase(column.Name)))]),
                        "IsUnique")));
        }


        // A navigation the exporter prints internal (public owner, internal target) is invisible to EF's
        // public-member discovery, so it is mapped explicitly, before its access mode is set below.
        foreach (var nav in store.CollectionNavigations.Concat(store.ReferenceNavigations).Where(n => IsPrintedInternal(entity, n)))
            bodyNodes.Add(BuildExplicitNavigationMapping(bParam, nav));

        // Collection navigations: set backing field access mode
        foreach (var nav in store.CollectionNavigations) {
            // b.Metadata.FindNavigation("NavProp")!.SetPropertyAccessMode(PropertyAccessMode.Field)
            bodyNodes.Add(BuildNavigationConfigNode(bParam, nav));
        }

        // modelBuilder.Entity<EntityName>(b => { ... })
        var lambdaBody = new Block(expressions: bodyNodes, variables: []);

        return new Invoke(
            new Member(new TypeReference("modelBuilder"), "Entity"),
            new Lambda([bParam], lambdaBody)
        ) {
            TypeArguments = [new TypeReference(entity.Name)]
        };
    }

    /// <summary>
    /// One statement per decided relationship, declaring what the language says (L-15b): the foreign key is required when
    /// the dependent end's navigation is (<see cref="StorageNavigation.IsRequired"/>), and the delete behaviour is
    /// <see cref="StorageNavigation.OnDelete"/>. Both are explicit either way: EF otherwise infers requiredness from the
    /// CLR nullability of the navigation (today <c>T?</c>, so optional) and would move the schema the day that changes.
    /// A shape the analysis does not decide (<see cref="StorageNavigation.OnDelete"/> null) gets no statement.
    /// </summary>
    private IEnumerable<Node> BuildRelationshipConfigs() {
        foreach (var entity in _entities) {
            var store = GetStorageEntity(entity);
            foreach (var nav in store.ReferenceNavigations.Concat(store.CollectionNavigations)) {
                if (nav.ConfiguresForeignKey && nav.OnDelete is { } onDelete)
                    yield return BuildRelationshipConfig(entity, nav, onDelete);
            }
        }
        // Scoped uniqueness guards (#1626): a composite unique index over the child key columns and
        // the owning foreign-key column(s), so a race between the guard read and the insert is refused
        // by the database instead of leaving a duplicate row. Emitted after every relationship so the
        // foreign-key shadow property exists; unindexable shapes fail closed here and StorageAnalyzer
        // reports the positioned diagnostic for the same fact.
        foreach (var scoped in ScopedUniqueIndexesOf(_domain, _storageModel)) {
            var entity = _entities.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, scoped.EntityName, StringComparison.Ordinal));
            if (entity is null)
                continue;
            var store = GetStorageEntity(entity);
            foreach (var propertyName in scoped.KeyProperties) {
                var column = store.Columns.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, propertyName, StringComparison.OrdinalIgnoreCase));
                if (column is null || !_dialect.IsUniqueKeyIndexable(ProbeUniqueColumn(column)))
                    throw new InvalidOperationException(
                        $"Entity '{entity.Name}': scoped uniqueness property '{propertyName}' cannot be a unique index key on this provider.");
            }
            var bParam = new Parameter("b");
            var index = new Invoke(
                new Member(bParam, "HasIndex"),
                [.. scoped.Properties.Select(property => (Node)new Constant(property))]);
            yield return new Invoke(
                new Member(new TypeReference("modelBuilder"), "Entity"),
                new Lambda([bParam], new Block([new Invoke(new Member(index, "IsUnique"))]))) {
                TypeArguments = [new TypeReference(entity.Name)],
            };
        }
    }

    private static Node BuildRelationshipConfig(Entity entity, StorageNavigation nav, StorageDeleteBehavior onDelete) {
        var entityBuilder = new Invoke(new Member(new TypeReference("modelBuilder"), "Entity")) {
            TypeArguments = [new TypeReference(entity.Name)]
        };
        var eParam = new Parameter("e");
        Node chain = new Invoke(
            new Member(entityBuilder, nav.IsCollection ? "HasMany" : "HasOne"),
            new Lambda([eParam], new Member(eParam, nav.PropertyName)));

        var withMany = nav.IsCollection ? nav.InverseIsCollection : nav.InversePropertyName is null || nav.InverseIsCollection;
        var withArgs = new List<Node>();
        if (nav.InversePropertyName is { } inversePropertyName) {
            var iParam = new Parameter("i");
            withArgs.Add(new Lambda([iParam], new Member(iParam, inversePropertyName)));
        }
        chain = new Invoke(new Member(chain, withMany ? "WithMany" : "WithOne"), [.. withArgs]);

        // A proven scalar FK reuses its existing column as the relationship foreign key, and names the
        // principal key it holds, instead of letting EF add a duplicate shadow FK column. The proof lives
        // in StorageAnalyzer (every create site writes the scalar from the same navigation and no effect
        // changes either independently); an unproven navigation keeps EF's shadow FK.
        if (!nav.IsCollection && nav.ForeignKeyPropertyName is { } foreignKey && nav.PrincipalKeyPropertyName is { } principalKey) {
            // A one-to-one pair is a ReferenceReferenceBuilder, whose HasForeignKey/HasPrincipalKey
            // expression overloads take the dependent/principal type argument; the one-to-many and
            // unidirectional ReferenceCollectionBuilder overloads infer it.
            var fkParam = new Parameter("e");
            var fk = new Invoke(
                new Member(chain, "HasForeignKey"),
                new Lambda([fkParam], new Member(fkParam, foreignKey)));
            if (!withMany)
                fk = fk with { TypeArguments = [new TypeReference(entity.Name)] };
            var keyParam = new Parameter("e");
            var key = new Invoke(
                new Member(fk, "HasPrincipalKey"),
                new Lambda([keyParam], new Member(keyParam, principalKey)));
            if (!withMany)
                key = key with { TypeArguments = [new TypeReference(nav.TargetEntityName)] };
            chain = key;
        }
        // A one-to-one pair names its dependent end; EF cannot pick one (the model does not build without it).
        else if (!nav.IsCollection && nav.InversePropertyName is not null && !nav.InverseIsCollection) {
            chain = new Invoke(new Member(chain, "HasForeignKey"), new Constant(nav.PropertyName + "Id")) {
                TypeArguments = [new TypeReference(entity.Name)]
            };
        }

        Node[] requiredArgs = nav.IsRequired ? [] : [new Constant(false)];
        chain = new Invoke(new Member(chain, "IsRequired"), requiredArgs);
        return new Invoke(
            new Member(chain, "OnDelete"),
            new Member(new TypeReference("DeleteBehavior"), onDelete.ToString()));
    }

    /// <summary>The exporter's own rule (<see cref="DomainAccess.NavigationAccess"/>), not a copy of it.</summary>
    private bool IsPrintedInternal(Entity entity, StorageNavigation nav) =>
        DomainAccess.NavigationAccess(entity, new NamedTypeReference(nav.TargetEntityName), _domain)
            == AccessModifier.Internal;

    /// <summary>
    /// True when the explicit mapping below writes <c>WithMany</c> for a collection end, so EF reads the
    /// navigation as a skip navigation over a join table: a many-to-many (paired or not), or two collection ends.
    /// <see cref="BuildNavigationConfigNode"/> asks the same question, because <c>FindNavigation</c> never sees a
    /// skip navigation (#807).
    /// </summary>
    private static bool MapsAsSkipNavigation(StorageNavigation nav) =>
        nav.IsCollection
        && (nav.InverseIsCollection
            || (nav.InversePropertyName is null && nav.Source.Cardinality == RelationshipCardinality.ManyToMany));

    /// <summary>
    /// <c>b.HasMany(e =&gt; e.Nav).WithOne(i =&gt; i.Inverse)</c> or <c>b.HasOne(e =&gt; e.Nav).WithMany()</c>: the
    /// inverse is the one analysis resolved (<see cref="StorageNavigation.InversePropertyName"/>); none means
    /// a one-directional navigation (a bare <c>WithOne()</c> / <c>WithMany()</c>). An unpaired many-to-many is
    /// <c>WithMany()</c>: <c>WithOne()</c> would store a one-to-many (#807).
    /// </summary>
    private Node BuildExplicitNavigationMapping(Parameter bParam, StorageNavigation nav) {
        var eParam = new Parameter("e");
        var navigation = new Invoke(
            new Member(bParam, nav.IsCollection ? "HasMany" : "HasOne"),
            new Lambda([eParam], new Member(eParam, nav.PropertyName)));

        // The many side of a one-to-many is entered with WithOne; the one side of a many-to-one with WithMany.
        var withMany = MapsAsSkipNavigation(nav)
            || (!nav.IsCollection && (nav.InversePropertyName is null || nav.InverseIsCollection));

        var withArgs = new List<Node>();
        if (nav.InversePropertyName is { } inversePropertyName) {
            var iParam = new Parameter("i");
            withArgs.Add(new Lambda([iParam], new Member(iParam, inversePropertyName)));
        }

        return new Invoke(new Member(navigation, withMany ? "WithMany" : "WithOne"), [.. withArgs]);
    }

    private static Node BuildNavigationConfigNode(Parameter bParam, StorageNavigation nav) {
        // b.Metadata.FindNavigation("NavProp")!.SetPropertyAccessMode(PropertyAccessMode.Field)
        // The name is a string, not `nameof(Entity.NavProp)`: a nameof argument is an expression, where a bare
        // domain type binds to an inherited DbContext member first (an entity named `Entry` to
        // DbContext.Entry<TEntity>, CS0119, #1012) and a namespace-qualified one binds to the entity when it is
        // named like its domain (`Library.Library`). A string names the CLR property and cannot be shadowed.
        // A skip navigation (many-to-many) is not a navigation: FindNavigation returns null for it (#807).
        var findNavigation = new Invoke(
            new Member(new Member(bParam, "Metadata"),
                MapsAsSkipNavigation(nav) ? "FindSkipNavigation" : "FindNavigation"),
            new Constant(nav.PropertyName));

        return new Invoke(
            new Member(
                new NullForgiving(findNavigation),
                "SetPropertyAccessMode"
            ),
            new Member(new TypeReference("PropertyAccessMode"), "Field")
        );
    }

    private static StorageColumn ProbeUniqueColumn(StorageColumn col) =>
        col.IsUnique
            ? col
            : new StorageColumn(col.Source, col.ColumnType, col.ClrTypeName, col.IsEnum,
                col.IsRequired, col.HasDefault, isUnique: true, col.MaxLength, col.ColumnName,
                col.VerifiedRange, col.IsRangeVerified, col.IsColumnTypeDeclared);

    private static Node BuildUniqueIndexNode(Parameter bParam, string propertyName) {
        var xParam = new Parameter("x");
        var index = new Invoke(
            new Member(bParam, "HasIndex"),
            new Lambda([xParam], new Member(xParam, propertyName)));
        return new Invoke(new Member(index, "IsUnique"));
    }

    /// <summary>
    /// Every column name EF will map on <paramref name="entity"/>: the entity's own columns,
    /// the shadow key and concurrency token, generated foreign-key shadow columns, and the
    /// relationship navigation keys. Compared case-insensitively by the caller.
    /// </summary>
    private IEnumerable<string> TakenColumnNames(Entity entity, StorageEntity store) {
        foreach (var column in store.Columns)
            yield return column.ColumnName;
        yield return ShadowKeyName(entity, store);
        yield return VersionPropertyName();
        foreach (var foreignKey in store.ForeignKeys)
            yield return foreignKey.ChildPropertyName;
        foreach (var navigation in store.ReferenceNavigations) {
            var target = _entities.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, navigation.TargetEntityName, StringComparison.Ordinal));
            var keyName = target?.KeyProperties.FirstOrDefault()
                ?? target?.Properties.FirstOrDefault(property => string.Equals(property.Name, "Id", StringComparison.Ordinal))?.Name
                ?? "Id";
            yield return navigation.PropertyName + keyName;
        }
    }

    private bool EntityProducesContractEvents(Entity entity) =>
        DomainAccess.WorkspaceDomainApi(_domain)
        && _domain.ContractEvents.Any(declaration =>
            string.Equals(declaration.EntityName, entity.Name, StringComparison.Ordinal)
            && ContractEventDeclaration.Resolve(_domain, declaration) is not null);

    /// <summary>The shadow key's EF property name, shared with the create route's <c>Location</c> (#589).</summary>
    internal static string ShadowKeyName(Entity entity, StorageEntity store) {
        var taken = entity.Properties.Any(p => p.Name == "Id")
            || store.Columns.Any(c => c.Name == "Id");
        return taken ? "PolyId" : "Id";
    }

    /// <summary>
    /// The shadow column the optimistic-concurrency token lives in: <c>Version</c>, or the first <c>PolyVersion</c>,
    /// <c>PolyVersion2</c>, … that neither a property of any entity nor any mapped column already uses. One name for
    /// the whole context, so the save-time bump can name one property; a domain property that happened to be called
    /// <c>Version</c> keeps its own value instead of silently becoming the token (#626, #653).
    /// </summary>
    private string VersionPropertyName() {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in _entities) {
            foreach (var property in entity.Properties)
                taken.Add(property.Name);
            foreach (var column in GetStorageEntity(entity).Columns)
                taken.Add(column.Name);
        }
        if (!taken.Contains(VersionProperty))
            return VersionProperty;
        var name = "Poly" + VersionProperty;
        for (var n = 2; taken.Contains(name); n++)
            name = "Poly" + VersionProperty + n;
        return name;
    }
}