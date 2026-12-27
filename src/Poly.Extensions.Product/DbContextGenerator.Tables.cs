using Poly.Extensions.Storage;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;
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

        // Column configurations
        foreach (var col in store.Columns)
            bodyNodes.Add(BuildColumnConfigNode(bParam, col));

        foreach (var col in store.Columns.Where(c => c.IsUnique)) {
            var xParam = new Parameter("x");
            var index = new Invoke(
                new Member(bParam, "HasIndex"),
                new Lambda([xParam], new Member(xParam, col.Name)));
            bodyNodes.Add(new Invoke(new Member(index, "IsUnique")));
        }

        // A navigation the exporter prints internal (public owner, internal target) is invisible to EF's
        // public-member discovery, so it is mapped explicitly, before its access mode is set below.
        foreach (var nav in store.CollectionNavigations.Concat(store.ReferenceNavigations).Where(n => IsPrintedInternal(entity, n)))
            bodyNodes.Add(BuildExplicitNavigationMapping(bParam, nav));

        // Collection navigations: set backing field access mode
        foreach (var nav in store.CollectionNavigations) {
            // b.Metadata.FindNavigation("NavProp")!.SetPropertyAccessMode(PropertyAccessMode.Field)
            bodyNodes.Add(BuildNavigationConfigNode(bParam, nav));
            // A collection guard/invariant reads this navigation; EF leaves an unloaded collection empty, so a
            // plain query would pass `none` / `count` guards vacuously (#1580). AutoInclude loads it with every query.
            if (_autoIncludeCollections.Contains((entity.Name, nav.PropertyName)))
                bodyNodes.Add(BuildAutoIncludeNode(bParam, nav));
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

        // A one-to-one pair names its dependent end; EF cannot pick one (the model does not build without it).
        if (!nav.IsCollection && nav.InversePropertyName is not null && !nav.InverseIsCollection) {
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

    private static Node BuildAutoIncludeNode(Parameter bParam, StorageNavigation nav) {
        var xParam = new Parameter("x");
        var navigation = new Invoke(
            new Member(bParam, "Navigation"),
            new Lambda([xParam], new Member(xParam, nav.PropertyName)));
        return new Invoke(new Member(navigation, "AutoInclude"));
    }

    /// <summary>Every collection navigation a policy, guard or reading effect in the domain names, Pascal-cased to
    /// the emitted CLR property name. Mutation-only names (create-in, link, unlink) and subscription wiring do not
    /// read the stored collection and stay out, so a write-only child collection does not force an eager load. A
    /// domain-wide scan is conservative: a same-named collection on another entity is also loaded, never a guard read
    /// left unloaded.</summary>
    private HashSet<string> CollectReferencedNavigationNames() {
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? name) {
            if (!string.IsNullOrEmpty(name))
                names.Add(DomainTypeMapping.ToPascalCase(name));
        }
        void Walk(Node node) {
            switch (node) {
                case RelationshipNavigation navigation:
                    Add(navigation.RelationshipName);
                    break;
                case OwnedAccess owned:
                    Add(owned.OwnedName);
                    break;
                case AnyExpr any:
                    Add(any.RelationshipName);
                    break;
                case AllExpr all:
                    Add(all.RelationshipName);
                    break;
                case NoneExpr none:
                    Add(none.RelationshipName);
                    break;
                case CountExpr count:
                    Add(count.RelationshipName);
                    break;
                case SumExpr sum:
                    Add(sum.RelationshipName);
                    break;
                case ForEachEffect forEach:
                    Add(forEach.RelationshipName);
                    break;
                case ForEachInvokeEffect forEachInvoke:
                    Add(forEachInvoke.RelationshipName);
                    break;
                case InvokeActionEffect invoke:
                    Add(invoke.TargetRelationship);
                    break;
            }
            foreach (var child in node.Children)
                Walk(child);
        }
        foreach (var entity in _entities) {
            var definitions = entity.Policies
                .Where(static policy => !policy.IsInlineGuard)
                .GroupBy(static policy => policy.Name, StringComparer.Ordinal)
                .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);
            var activeNames = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Queue<string>();
            void Activate(string policyName) {
                if (PolicyNegation.TryGetNegated(policyName, out var realName))
                    policyName = realName;
                if (definitions.ContainsKey(policyName) && activeNames.Add(policyName))
                    pending.Enqueue(policyName);
            }
            void ScanPolicyExpression(DomainExpression expression) {
                Walk(expression);
                foreach (var descendant in Descendants(expression)) {
                    if (descendant is PropertyAccess access
                        && !entity.Properties.Any(property => string.Equals(property.Name, access.Name, StringComparison.Ordinal))
                        && !entity.Navigations.Any(navigation => string.Equals(navigation.Name, access.Name, StringComparison.Ordinal)))
                        Activate(access.Name);
                }
            }
            void ScanAction(Poly.DomainModeling.Ontology.Action action) {
                foreach (var policy in action.Policies) {
                    ScanPolicyExpression(policy.Expression);
                    if (!policy.IsInlineGuard)
                        Activate(policy.Name);
                }
                foreach (var effect in action.Effects)
                    Walk(effect);
            }
            foreach (var action in entity.Actions)
                ScanAction(action);
            foreach (var stage in entity.Stages) {
                foreach (var action in stage.Actions)
                    ScanAction(action);
                foreach (var effect in stage.OnEntryEffects.Concat(stage.OnExitEffects))
                    Walk(effect);
                foreach (var policy in stage.Policies)
                    ScanPolicyExpression(policy.Expression);
                foreach (var subscription in stage.Subscriptions)
                    Walk(subscription);
            }
            foreach (var subscription in entity.Subscriptions)
                Walk(subscription);
            foreach (var navigation in entity.Navigations) {
                foreach (var policy in navigation.Policies)
                    ScanPolicyExpression(policy.Expression);
                foreach (var stage in navigation.Stages) {
                    foreach (var effect in stage.OnEntryEffects.Concat(stage.OnExitEffects))
                        Walk(effect);
                    foreach (var policy in stage.Policies)
                        ScanPolicyExpression(policy.Expression);
                    foreach (var subscription in stage.Subscriptions)
                        Walk(subscription);
                }
            }
            while (pending.Count > 0) {
                var definition = definitions[pending.Dequeue()];
                ScanPolicyExpression(definition.Expression);
            }
        }
        return names;
    }

    private static IEnumerable<Node> Descendants(Node node) {
        yield return node;
        foreach (var child in node.Children) {
            if (child is null)
                continue;
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }

    /// <summary>
    /// The referenced collection navigations that can be auto-included without an EF auto-include cycle. EF rejects
    /// a model whose auto-included navigations form a cycle, so a self- or mutually-referencing collection stays off
    /// the chain instead of failing the whole model build and is recorded for the save-time fail-closed check.
    /// </summary>
    private HashSet<(string Entity, string Navigation)> SelectAutoIncludeCollections() {
        var selected = new HashSet<(string, string)>();
        var edges = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        bool Reaches(string from, string target) {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var stack = new Stack<string>();
            stack.Push(from);
            while (stack.Count > 0) {
                var current = stack.Pop();
                if (string.Equals(current, target, StringComparison.Ordinal))
                    return true;
                if (!seen.Add(current))
                    continue;
                if (!edges.TryGetValue(current, out var next))
                    continue;
                foreach (var candidate in next)
                    stack.Push(candidate);
            }
            return false;
        }
        foreach (var store in _storageModel.Entities) {
            foreach (var nav in store.CollectionNavigations) {
                if (!_referencedNavigationNames.Contains(nav.PropertyName))
                    continue;
                if (string.Equals(store.Name, nav.TargetEntityName, StringComparison.Ordinal)
                    || Reaches(nav.TargetEntityName, store.Name))
                    continue;
                selected.Add((store.Name, nav.PropertyName));
                if (!edges.TryGetValue(store.Name, out var next))
                    edges[store.Name] = next = new HashSet<string>(StringComparer.Ordinal);
                next.Add(nav.TargetEntityName);
            }
        }
        return selected;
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