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
        // PolyId when the entity already has a CLR property named Id. A stored actor's primary
        // key is its principal key property (shared-key link, #1504 slice 2), with no synthetic key.
        if (UsesSharedActorKey(entity, store)) {
            bodyNodes.Add(new Invoke(
                new Member(bParam, "HasKey"),
                new Constant(PrimaryKeyPropertyName(entity, store))));
        }
        else {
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
        }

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

        // A workspace entity that publishes subscription hooks keeps its per-transition
        // subscription version in the private field the lowered action increments. Map that field
        // to a real column so the version survives DbContext reloads (and matches the workspace
        // simulator's per-invocation version); otherwise every reload restarts at 0 and reuses
        // idempotency keys.
        if (EntityProducesSubscriptionVersion(entity)) {
            var subscriptionVersionField = SubscriptionVersionNames.FieldName(entity);
            var subscriptionVersionColumn = SubscriptionVersionNames.ColumnName(TakenColumnNames(entity, store));
            var subscriptionVersion = new Invoke(
                new Member(bParam, "Property"),
                new Constant(subscriptionVersionField)) {
                TypeArguments = [TypeReference.To(typeof(long))]
            };
            var mappedSubscriptionVersion = new Invoke(
                new Member(subscriptionVersion, "HasColumnName"),
                new Constant(subscriptionVersionColumn));
            bodyNodes.Add(new Invoke(
                new Member(mappedSubscriptionVersion, "HasField"),
                new Constant(subscriptionVersionField)));
        }

        // Column configurations
        foreach (var col in store.Columns)
            bodyNodes.Add(BuildColumnConfigNode(bParam, col));

        var primaryKeyProperty = PrimaryKeyPropertyName(entity, store);
        foreach (var col in store.Columns.Where(c => c.IsUnique))
            if (!UsesSharedActorKey(entity, store) || !string.Equals(col.Name, primaryKeyProperty, StringComparison.Ordinal))
                bodyNodes.Add(BuildUniqueIndexNode(bParam, col.Name));

        // The declared key(...) is the entity's identity invariant (#1625). A single-column key over
        // an already-unique column has its index above; never emit a duplicate one. EF's params
        // string[] overload takes the same CLR property names as the single-property lambda and
        // produces the same composite unique index in key order.
        if (store.KeyIndex is { IsUnique: true } keyIndex
            && !(UsesSharedActorKey(entity, store) && keyIndex.Columns.Count == 1
                && string.Equals(keyIndex.Columns[0].Name, primaryKeyProperty, StringComparison.Ordinal))) {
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


        // A cross-domain direct relationship stores its producer key in a companion scalar column; subscriber
        // hydration looks rows up by that column, so give it a non-unique index unless an existing usable
        // index already leads with it. Deduplicate per companion column.
        var directIndexProperties = new HashSet<string>(StringComparer.Ordinal);
        foreach (var relationship in entity.Navigations) {
            if (!DirectRelationshipFacts.IsCrossDomain(_domain, relationship)
                || !DirectRelationshipFacts.TryGetDerivedProperty(_domain, relationship, analysis: null, out var property))
                continue;
            var column = store.Columns.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, property.Name, StringComparison.Ordinal));
            if (column is null
                || !directIndexProperties.Add(property.Name)
                || IsLeadingIndexCovered(entity, store, column, property.Name))
                continue;
            bodyNodes.Add(BuildIndexNode(bParam, property.Name));
        }

        // A navigation the exporter prints internal (public owner, internal target) is invisible to EF's
        // public-member discovery, so it is mapped explicitly, before its access mode is set below.
        // A many-to-many skip navigation is always mapped once per relationship, with its join entity and
        // foreign-key columns pinned to the authored navigation names so read shape never changes the schema.
        foreach (var nav in store.CollectionNavigations.Concat(store.ReferenceNavigations)
                     .Where(n => EmitsExplicitMapping(entity, n)))
            bodyNodes.Add(BuildExplicitNavigationMapping(bParam, nav));

        // Collection navigations: set backing field access mode. A printed-internal navigation whose mapping is
        // emitted after the entity blocks is configured there, once its relationship exists.
        foreach (var nav in store.CollectionNavigations.Where(n => n.IsEmitted)) {
            if (NeedsDelayedNavigationConfig(entity, nav))
                continue;
            bodyNodes.Add(BuildNavigationConfigNode(bParam, nav));
        }

        if (_usesIdentity && UsesSharedActorKey(entity, store))
            bodyNodes.Add(BuildActorIdentityLink(bParam, entity, store));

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
        // Scoped uniqueness guards (#1626): StorageAnalyzer derives and publishes the composite
        // unique indexes once (only guard-covered, indexable shapes); emit them after every
        // relationship so the foreign-key shadow property exists.
        foreach (var scoped in _storageModel.ScopedUniqueIndexes) {
            var entity = _entities.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, scoped.EntityName, StringComparison.Ordinal));
            if (entity is null)
                continue;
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

    /// <summary>
    /// Navigation configs for printed-internal navigations mapped by the relationship statements after the entity
    /// blocks: EF cannot run the typed <c>Navigation</c> call until the relationship that creates the navigation
    /// exists, so these run after <see cref="BuildRelationshipConfigs"/>.
    /// </summary>
    private IEnumerable<Node> BuildDelayedNavigationConfigs() {
        foreach (var entity in _entities) {
            var store = GetStorageEntity(entity);
            foreach (var nav in store.CollectionNavigations.Where(nav => NeedsDelayedNavigationConfig(entity, nav))) {
                var bParam = new Parameter("b");
                yield return new Invoke(
                    new Member(new TypeReference("modelBuilder"), "Entity"),
                    new Lambda([bParam], BuildNavigationConfigNode(bParam, nav))) {
                    TypeArguments = [new TypeReference(entity.Name)],
                };
            }
        }
    }

    private bool NeedsDelayedNavigationConfig(Entity entity, StorageNavigation nav) =>
        nav.IsEmitted
        && !MapsAsSkipNavigation(nav)
        && IsPrintedInternal(entity, nav)
        && RelationshipConfigMapsNavigation(nav);

    /// <summary>
    /// Stored actor tables share their primary key one-to-one with the generated identity user
    /// (the shared-key link of #1504): the actor key property is a foreign key to ApplicationUser.Id.
    /// </summary>
    private Node BuildActorIdentityLink(Parameter bParam, Entity entity, StorageEntity store) {
        var keyProperty = entity.Actor!.PrincipalKeyProperty;
        var eParam = new Parameter("e");
        Node chain = new Invoke(new Member(bParam, "HasOne")) {
            TypeArguments = [new NamedTypeReference("ApplicationUser")]
        };
        chain = new Invoke(new Member(chain, "WithOne"));
        chain = new Invoke(new Member(chain, "HasForeignKey"),
            new Lambda([eParam], new Member(new Variable(eParam.Name), keyProperty))) {
            TypeArguments = [new TypeReference(entity.Name)]
        };
        return new Invoke(new Member(chain, "OnDelete"),
            new Member(new NamedTypeReference("DeleteBehavior"), "Cascade"));
    }

    private Node BuildRelationshipConfig(Entity entity, StorageNavigation nav, StorageDeleteBehavior onDelete) {
        var inverse = FindStorageNavigationOfRelationship(nav);
        var inverseEmitted = inverse?.IsEmitted ?? false;
        var keyName = ShadowFkTargetKeyName(nav);
        var foreignKeyName = ShadowForeignKeyName(entity, nav, keyName);
        var scalarFk = nav.ForeignKeyPropertyName;
        var scalarPrincipalKey = nav.PrincipalKeyPropertyName;
        var provenScalar = !nav.IsCollection && scalarFk is not null && scalarPrincipalKey is not null;
        Node chain;
        var withMany = nav.IsCollection ? nav.InverseIsCollection : nav.InversePropertyName is null || nav.InverseIsCollection;

        if (!nav.IsEmitted) {
            // The navigation member is dropped; map the relationship from the dependent entity
            // through the explicit shadow foreign key and principal shadow key only.
            var anchorEntity = nav.IsCollection
                ? _entities.FirstOrDefault(candidate => string.Equals(candidate.Name, nav.TargetEntityName, StringComparison.Ordinal))
                : entity;
            anchorEntity ??= entity;
            var entityBuilder = new Invoke(new Member(new TypeReference("modelBuilder"), "Entity")) {
                TypeArguments = [new TypeReference(anchorEntity.Name)]
            };
            var principalReference = nav.IsCollection
                ? new NamedTypeReference(entity.Name)
                : new NamedTypeReference(nav.TargetEntityName);
            chain = new Invoke(new Member(entityBuilder, "HasOne")) {
                TypeArguments = [principalReference]
            };
            var withArgs = new List<Node>();
            if (nav.InversePropertyName is { } inversePropertyName && inverseEmitted && !nav.IsCollection) {
                var iParam = new Parameter("i");
                withArgs.Add(new Lambda([iParam], new Member(iParam, inversePropertyName)));
            }
            var manyFromDependent = nav.IsCollection || withMany;
            chain = new Invoke(new Member(chain, manyFromDependent ? "WithMany" : "WithOne"), [.. withArgs]);
            if (provenScalar) {
                var fkParam = new Parameter("e");
                var fk = new Invoke(new Member(chain, "HasForeignKey"),
                    new Lambda([fkParam], new Member(fkParam, scalarFk!)));
                if (!withMany)
                    fk = fk with { TypeArguments = [new TypeReference(anchorEntity.Name)] };
                var keyParam = new Parameter("e");
                var key = new Invoke(new Member(fk, "HasPrincipalKey"),
                    new Lambda([keyParam], new Member(keyParam, scalarPrincipalKey!)));
                if (!withMany)
                    key = key with { TypeArguments = [new TypeReference(nav.TargetEntityName)] };
                chain = key;
            }
            else {
                var fk = new Invoke(new Member(chain, "HasForeignKey"), new Constant(foreignKeyName));
                var principalTypeName = nav.IsCollection ? entity.Name : nav.TargetEntityName;
                if (!manyFromDependent)
                    fk = fk with { TypeArguments = [new TypeReference(anchorEntity.Name)] };
                var key = new Invoke(new Member(fk, "HasPrincipalKey"), new Constant(keyName));
                if (!manyFromDependent)
                    key = key with { TypeArguments = [new TypeReference(principalTypeName)] };
                chain = key;
            }
        }
        else {
            var entityBuilder = new Invoke(new Member(new TypeReference("modelBuilder"), "Entity")) {
                TypeArguments = [new TypeReference(entity.Name)]
            };
            var eParam = new Parameter("e");
            chain = new Invoke(
                new Member(entityBuilder, nav.IsCollection ? "HasMany" : "HasOne"),
                new Lambda([eParam], new Member(eParam, nav.PropertyName)));

            var withArgs = new List<Node>();
            if (nav.InversePropertyName is { } inversePropertyName && inverseEmitted) {
                var iParam = new Parameter("i");
                withArgs.Add(new Lambda([iParam], new Member(iParam, inversePropertyName)));
            }
            chain = new Invoke(new Member(chain, withMany ? "WithMany" : "WithOne"), [.. withArgs]);

            if (provenScalar) {
                var fkParam = new Parameter("e");
                var fk = new Invoke(
                    new Member(chain, "HasForeignKey"),
                    new Lambda([fkParam], new Member(fkParam, scalarFk!)));
                if (!withMany)
                    fk = fk with { TypeArguments = [new TypeReference(entity.Name)] };
                var keyParam = new Parameter("e");
                var key = new Invoke(
                    new Member(fk, "HasPrincipalKey"),
                    new Lambda([keyParam], new Member(keyParam, scalarPrincipalKey!)));
                if (!withMany)
                    key = key with { TypeArguments = [new TypeReference(nav.TargetEntityName)] };
                chain = key;
            }
            else if (!nav.IsCollection && nav.InversePropertyName is not null && !nav.InverseIsCollection) {
                chain = new Invoke(new Member(chain, "HasForeignKey"), new Constant(foreignKeyName)) {
                    TypeArguments = [new TypeReference(entity.Name)]
                };
                chain = new Invoke(new Member(chain, "HasPrincipalKey"), new Constant(keyName)) {
                    TypeArguments = [new TypeReference(nav.TargetEntityName)]
                };
            }
            else {
                chain = new Invoke(new Member(chain, "HasForeignKey"), new Constant(foreignKeyName));
                chain = new Invoke(new Member(chain, "HasPrincipalKey"), new Constant(keyName));
            }
        }

        Node[] requiredArgs = nav.IsRequired ? [] : [new Constant(false)];
        chain = new Invoke(new Member(chain, "IsRequired"), requiredArgs);
        chain = new Invoke(
            new Member(chain, "OnDelete"),
            new Member(new TypeReference("DeleteBehavior"), onDelete.ToString()));
        if (IsAggregateParentNavigation(nav))
            chain = new Invoke(new Member(chain, "HasAnnotation"),
                new Constant("Poly:AggregateParent"), new Constant(true));
        return chain;
    }

    private StorageNavigation? FindStorageNavigationOfRelationship(StorageNavigation nav) {
        if (nav.InversePropertyName is null)
            return null;
        if (!_storageLookup.TryGetValue(nav.TargetEntityName, out var targetStore))
            return null;
        return targetStore.CollectionNavigations.Concat(targetStore.ReferenceNavigations)
            .FirstOrDefault(candidate => string.Equals(candidate.PropertyName, nav.InversePropertyName, StringComparison.Ordinal));
    }

    private static bool IsAggregateParentNavigation(StorageNavigation nav) =>
        nav.IsCollection
        || (nav.InversePropertyName is not null && nav.InverseIsCollection);

    private string ShadowFkTargetKeyName(StorageNavigation nav) {
        var principalName = nav.IsCollection ? nav.Source.Source.TypeName : nav.TargetEntityName;
        var principalEntity = _entities.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, principalName, StringComparison.Ordinal));
        if (principalEntity is null || !_storageLookup.TryGetValue(principalName, out var store))
            return "PolyId";
        return PrimaryKeyPropertyName(principalEntity, store);
    }

    private static string ShadowForeignKeyName(Entity entity, StorageNavigation nav, string principalKeyName) =>
        nav.IsCollection
            // No dependent navigation exists: EF names the shadow FK from the principal entity type.
            ? entity.Name + principalKeyName
            : nav.PropertyName + principalKeyName;

    /// <summary>The exporter's own rule (<see cref="DomainAccess.NavigationAccess"/>), not a copy of it.</summary>
    private bool IsPrintedInternal(Entity entity, StorageNavigation nav) =>
        !nav.IsPublic
        || DomainAccess.NavigationAccess(entity, new NamedTypeReference(nav.TargetEntityName), _domain)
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
        var inverseEmitted = FindStorageNavigationOfRelationship(nav)?.IsEmitted ?? false;
        var eParam = new Parameter("e");
        var navigation = new Invoke(
            new Member(bParam, nav.IsCollection ? "HasMany" : "HasOne"),
            new Lambda([eParam], new Member(eParam, nav.PropertyName)));

        // The many side of a one-to-many is entered with WithOne; the one side of a many-to-one with WithMany.
        var withMany = MapsAsSkipNavigation(nav)
            || (!nav.IsCollection && (nav.InversePropertyName is null || nav.InverseIsCollection));

        var withArgs = new List<Node>();
        if (nav.InversePropertyName is { } inversePropertyName && inverseEmitted) {
            var iParam = new Parameter("i");
            withArgs.Add(new Lambda([iParam], new Member(iParam, inversePropertyName)));
        }

        Node chain = new Invoke(new Member(navigation, withMany ? "WithMany" : "WithOne"), [.. withArgs]);
        if (MapsAsSkipNavigation(nav) && ResolveManyToManyJoin(nav) is { } join)
            chain = AppendManyToManyJoin(chain, join);
        return chain;
    }

    /// <summary>
    /// True when <paramref name="nav"/> gets an explicit EF mapping. A printed-internal navigation is invisible to
    /// EF's public-member discovery. Every emitted many-to-many skip navigation is mapped too: once per paired
    /// relationship (so the join table has one owner), and always for an unpaired many-to-many, because EF needs
    /// the explicit <c>WithMany</c> to build a skip navigation over the join table.
    /// </summary>
    private bool EmitsExplicitMapping(Entity entity, StorageNavigation nav) {
        if (!nav.IsEmitted)
            return false;
        if (!MapsAsSkipNavigation(nav))
            return IsPrintedInternal(entity, nav) && !RelationshipConfigMapsNavigation(nav);
        if (nav.InversePropertyName is null)
            return true;
        var inverse = FindStorageNavigationOfRelationship(nav);
        if (inverse is null || !inverse.IsEmitted)
            return true;
        var source = nav.Source.Source.TypeName;
        var target = nav.TargetEntityName;
        var comparison = string.CompareOrdinal(source, target);
        return comparison < 0
            || (comparison == 0 && string.CompareOrdinal(nav.PropertyName, inverse.PropertyName) < 0);
    }

    /// <summary>
    /// True when <see cref="BuildRelationshipConfig"/> already maps <paramref name="nav"/> (from its own
    /// configuring end or its inverse's <c>WithOne</c>/<c>WithMany</c> lambda), so the printed-internal
    /// navigation does not need a second bare relationship mapping.
    /// </summary>
    private bool RelationshipConfigMapsNavigation(StorageNavigation nav) {
        if (nav.ConfiguresForeignKey && nav.OnDelete is not null)
            return true;
        var inverse = FindStorageNavigationOfRelationship(nav);
        return inverse is { ConfiguresForeignKey: true, OnDelete: not null };
    }

    /// <summary>
    /// The join table identity for a many-to-many navigation, derived from both authored navigations so it stays
    /// identical whatever visibility the read plan gives either side. The table and join entity name concatenate
    /// the two entity names in ordinal order; a column referencing an entity is the other entity's authored
    /// navigation name (or the entity name when unpaired) plus the entity's shadow key name. EF's convention uses
    /// these exact names when both navigations are present, so pinning them keeps master's physical schema.
    /// </summary>
    private ManyToManyJoin? ResolveManyToManyJoin(StorageNavigation nav) {
        var sourceName = nav.Source.Source.TypeName;
        var targetName = nav.TargetEntityName;
        if (!_storageLookup.TryGetValue(sourceName, out var sourceStore)
            || !_storageLookup.TryGetValue(targetName, out var targetStore))
            return null;
        var sourceEntity = _entities.FirstOrDefault(candidate => string.Equals(candidate.Name, sourceName, StringComparison.Ordinal));
        var targetEntity = _entities.FirstOrDefault(candidate => string.Equals(candidate.Name, targetName, StringComparison.Ordinal));
        if (sourceEntity is null || targetEntity is null)
            return null;
        StorageNavigation? inverse = null;
        if (nav.InversePropertyName is { } inverseName) {
            inverse = targetStore.CollectionNavigations.Concat(targetStore.ReferenceNavigations)
                .FirstOrDefault(candidate =>
                    string.Equals(candidate.PropertyName, inverseName, StringComparison.Ordinal)
                    && string.Equals(candidate.TargetEntityName, sourceName, StringComparison.Ordinal));
        }
        var sourceKey = PrimaryKeyPropertyName(sourceEntity, sourceStore);
        var targetKey = PrimaryKeyPropertyName(targetEntity, targetStore);
        var sourceColumn = (inverse?.PropertyName ?? sourceEntity.Name) + sourceKey;
        var targetColumn = nav.PropertyName + targetKey;
        var sourceFirst = string.CompareOrdinal(sourceName, targetName) <= 0;
        var sourceClr = PrimaryKeyClrType(sourceEntity, sourceStore);
        var targetClr = PrimaryKeyClrType(targetEntity, targetStore);
        return new ManyToManyJoin(
            JoinName: sourceFirst ? sourceName + targetName : targetName + sourceName,
            SourceEntityName: sourceName,
            SourceColumn: sourceColumn,
            TargetEntityName: targetName,
            TargetColumn: targetColumn,
            FirstColumn: sourceFirst ? sourceColumn : targetColumn,
            SecondColumn: sourceFirst ? targetColumn : sourceColumn,
            FirstKey: sourceFirst ? sourceKey : targetKey,
            SecondKey: sourceFirst ? targetKey : sourceKey,
            FirstClrType: sourceFirst ? sourceClr : targetClr,
            SecondClrType: sourceFirst ? targetClr : sourceClr);
    }

    private static string PrimaryKeyClrType(Entity entity, StorageEntity store) =>
        UsesSharedActorKey(entity, store)
            ? store.Columns.First(column => string.Equals(column.Name, entity.Actor!.PrincipalKeyProperty, StringComparison.Ordinal)).ClrTypeName
            : "int";

    private static Node AppendManyToManyJoin(Node chain, ManyToManyJoin join) {
        static Node Relation(Parameter parameter, string entityName, string column) {
            Node relation = new Invoke(
                new Member(parameter, "HasOne"),
                new TypeOf(new TypeReference(entityName)));
            relation = new Invoke(new Member(relation, "WithMany"));
            return new Invoke(new Member(relation, "HasForeignKey"), new Constant(column));
        }
        static Node ClrTypeNode(string clr) => clr == "string"
            ? TypeReference.To(typeof(string))
            : TypeReference.To(typeof(int));
        var right = new Parameter("r");
        var left = new Parameter("l");
        var joinEntity = new Parameter("j");
        return new Invoke(
            new Member(chain, "UsingEntity"),
            new Constant(join.JoinName),
            new Lambda([right], Relation(right, join.TargetEntityName, join.TargetColumn)),
            new Lambda([left], Relation(left, join.SourceEntityName, join.SourceColumn)),
            new Lambda([joinEntity], new Block([
                new Invoke(new Member(joinEntity, "Property"), new Constant(join.FirstColumn)) {
                    TypeArguments = [ClrTypeNode(join.FirstClrType)]
                },
                new Invoke(new Member(joinEntity, "Property"), new Constant(join.SecondColumn)) {
                    TypeArguments = [ClrTypeNode(join.SecondClrType)]
                },
                new Invoke(
                    new Member(joinEntity, "HasKey"),
                    new Constant(join.FirstColumn),
                    new Constant(join.SecondColumn)),
            ])));
    }

    private sealed record ManyToManyJoin(
        string JoinName,
        string SourceEntityName,
        string SourceColumn,
        string TargetEntityName,
        string TargetColumn,
        string FirstColumn,
        string SecondColumn,
        string FirstKey,
        string SecondKey,
        string FirstClrType,
        string SecondClrType);

    private static Node BuildNavigationConfigNode(Parameter bParam, StorageNavigation nav) {
        if (!MapsAsSkipNavigation(nav)) {
            var eParam = new Parameter("e");
            return new Invoke(
                new Member(
                    new Invoke(
                        new Member(bParam, "Navigation"),
                        new Lambda([eParam], new Member(eParam, nav.PropertyName))),
                    "UsePropertyAccessMode"),
                new Member(new TypeReference("PropertyAccessMode"), "Field"));
        }
        // A skip navigation (many-to-many) is not a navigation, so the typed Navigation lambda rejects it and
        // FindNavigation returns null for it (#807). Name it as a string: a nameof argument binds a bare domain
        // type to an inherited DbContext member first (an entity named `Entry` to DbContext.Entry<TEntity>,
        // CS0119, #1012) and cannot be shadowed.
        var findSkipNavigation = new Invoke(
            new Member(new Member(bParam, "Metadata"), "FindSkipNavigation"),
            new Constant(nav.PropertyName));
        return new Invoke(
            new Member(
                new NullForgiving(findSkipNavigation),
                "SetPropertyAccessMode"),
            new Member(new TypeReference("PropertyAccessMode"), "Field"));
    }

    private static Node BuildUniqueIndexNode(Parameter bParam, string propertyName) {
        var xParam = new Parameter("x");
        var index = new Invoke(
            new Member(bParam, "HasIndex"),
            new Lambda([xParam], new Member(xParam, propertyName)));
        return new Invoke(new Member(index, "IsUnique"));
    }

    private static Node BuildIndexNode(Parameter bParam, string propertyName) {
        var xParam = new Parameter("x");
        return new Invoke(
            new Member(bParam, "HasIndex"),
            new Lambda([xParam], new Member(xParam, propertyName)));
    }

    /// <summary>
    /// True when an existing generated index already leads with <paramref name="column"/>, so a second
    /// non-unique index over the same column would be redundant for equality lookups: the column is unique,
    /// a declared key index starts with it, a scoped unique index for this entity starts with it, or a
    /// configured relationship uses it as an EF-indexed foreign key.
    /// </summary>
    private bool IsLeadingIndexCovered(Entity entity, StorageEntity store, StorageColumn column, string propertyName) {
        if (column.IsUnique)
            return true;
        if (store.KeyIndex is { Columns.Count: > 0 } keyIndex && SameColumn(keyIndex.Columns[0], column))
            return true;
        foreach (var scoped in _storageModel.ScopedUniqueIndexes) {
            if (!string.Equals(scoped.EntityName, entity.Name, StringComparison.Ordinal))
                continue;
            if (scoped.Properties.Count > 0
                && (string.Equals(scoped.Properties[0], propertyName, StringComparison.Ordinal)
                    || string.Equals(scoped.Properties[0], DomainTypeMapping.ToPascalCase(propertyName), StringComparison.Ordinal)))
                return true;
            if (scoped.Columns.Count > 0
                && string.Equals(scoped.Columns[0], column.ColumnName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        foreach (var nav in store.ReferenceNavigations.Concat(store.CollectionNavigations)) {
            if (!nav.ConfiguresForeignKey || nav.OnDelete is null)
                continue;
            if (nav.ForeignKeyPropertyName is { } foreignKey
                && string.Equals(foreignKey, propertyName, StringComparison.Ordinal))
                return true;
            if (!nav.IsCollection
                && nav.InversePropertyName is not null
                && !nav.InverseIsCollection
                && string.Equals(nav.PropertyName + "Id", propertyName, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool SameColumn(StorageColumn left, StorageColumn right) =>
        ReferenceEquals(left, right)
        || string.Equals(left.Name, right.Name, StringComparison.Ordinal)
        || string.Equals(left.ColumnName, right.ColumnName, StringComparison.Ordinal);

    /// <summary>
    /// Every column name EF will map on <paramref name="entity"/>: the entity's own columns,
    /// the shadow key and concurrency token, generated foreign-key shadow columns, and the
    /// relationship navigation keys. Compared case-insensitively by the caller.
    /// </summary>
    private IEnumerable<string> TakenColumnNames(Entity entity, StorageEntity store) {
        foreach (var column in store.Columns)
            yield return column.ColumnName;
        yield return PrimaryKeyPropertyName(entity, store);
        yield return VersionPropertyName();
        foreach (var foreignKey in store.ForeignKeys)
            yield return foreignKey.ChildPropertyName;
        foreach (var navigation in store.ReferenceNavigations) {
            var target = _entities.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, navigation.TargetEntityName, StringComparison.Ordinal));
            var keyName = target?.KeyProperties.FirstOrDefault()
                ?? (target is not null
                    && DirectRelationshipFacts.TryGetProperty(_domain, target, "Id", null, out var id) ? id.Name : null)
                ?? "Id";
            yield return navigation.PropertyName + keyName;
        }
    }

    private bool EntityProducesSubscriptionVersion(Entity entity) =>
        Poly.DomainModeling.Lowering.DomainModuleLowering.EntityHasSubscriptionHooks(_domain, entity);

    /// <summary>
    /// True when a stored actor row is keyed by its principal key property (the shared-key link of
    /// #1504 slice 2): its primary key is the actor's principal key, so a principal-snapshot row's
    /// key is the principal subject id and a profile row shares the same key. Principal-only actors
    /// have no store and never reach this.
    /// </summary>
    internal static bool UsesSharedActorKey(Entity entity, StorageEntity store) =>
        entity.Actor is { } actor
        && store.Columns.Any(column => string.Equals(column.Name, actor.PrincipalKeyProperty, StringComparison.Ordinal));

    /// <summary>The EF primary-key property of <paramref name="entity"/>'s table: the shared actor principal key or the shadow key.</summary>
    internal static string PrimaryKeyPropertyName(Entity entity, StorageEntity store) =>
        UsesSharedActorKey(entity, store)
            ? entity.Actor!.PrincipalKeyProperty
            : ShadowKeyName(entity, store);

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
            foreach (var property in DirectRelationshipFacts.GetProperties(_domain, entity))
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