using Poly.Extensions.Storage;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.Extensions.CSharp;
using Poly.Introspection;

using Poly.Interpretation;
namespace Poly.Extensions.Product;

/// <summary>
/// Generates an EF Core DbContext from a <see cref="Domain"/>.
///
/// Produces a single <c>{Domain}DbContext.cs</c> with <c>OnModelCreating</c>
/// configured for the generated entity shapes: private constructors,
/// <c>IReadOnlyList&lt;T&gt;</c> collection navs, private setters, and
/// <c>unique</c>/<c>required</c>/<c>length</c> constraints.
///
/// Output is produced via <c>GenerateCompilationUnit</c> + <c>CSharpWriter</c>
/// (Syntax IR path), not direct string building.
///
/// Consumes <see cref="StorageModel"/> from the infrastructure analysis
/// for key structure, column metadata, and navigation classification.
/// </summary>
public sealed partial class DbContextGenerator {
    /// <summary>The shadow column every stored entity's optimistic-concurrency token lives in. A storage concern, so
    /// it is never a CLR member: the entity and its DTO's shape do not change (#626, #653).</summary>
    internal const string VersionProperty = "Version";

    private readonly Domain _domain;
    private readonly List<Entity> _entities;
    private readonly string _contextName;
    private readonly StorageModel _storageModel;
    private readonly StorageDialect _dialect;
    private readonly Dictionary<string, StorageEntity> _storageLookup;
    private readonly bool _implementsStoragePort;
    private readonly string _versionProperty;
    private readonly HashSet<string> _subscriberNames;
    private readonly Dictionary<string, List<SubscriptionWatcher>> _watchersByTarget;
    private readonly Dictionary<string, List<SubscriptionWatcher>> _oneWayWatchersBySubscriber;
    private readonly IReadOnlyList<SubscriptionWatcher> _watchers;
    private readonly HashSet<string> _referencedNavigationNames;
    private readonly HashSet<(string Entity, string Navigation)> _autoIncludeCollections;
    private readonly bool _hasCollectionNavigations;

    private sealed record SubscriptionWatcher(
        Entity Subscriber,
        Entity Target,
        Relationship Relationship,
        string? InversePropertyName,
        bool InverseIsCollection,
        bool SubscriberIsCollection,
        IReadOnlyList<string> RegisterMethods,
        string? TrackedFieldName);

    public DbContextGenerator(Domain domain, StorageModel storageModel,
        bool implementsStoragePort = false) {
        _implementsStoragePort = implementsStoragePort;
        _domain = domain;
        _entities = domain.Types.OfType<Entity>().ToList();
        _contextName = $"{domain.Name}DbContext";
        _storageModel = storageModel ?? throw new ArgumentNullException(nameof(storageModel));
        _dialect = _storageModel.Dialect;
        _storageLookup = _storageModel.Entities.ToDictionary(e => e.Name, StringComparer.Ordinal);
        _versionProperty = VersionPropertyName();
        var entitiesByName = _entities.ToDictionary(entity => entity.Name, StringComparer.Ordinal);
        var groups = new Dictionary<(string Subscriber, string Relationship, string Target),
            (Entity Subscriber, Entity Target, Relationship Relationship, List<string> Stages)>();
        foreach (var subscriber in _entities) {
            foreach (var subscription in SubscriptionsOf(subscriber)) {
                var navigation = subscriber.Navigations.FirstOrDefault(n =>
                    string.Equals(n.Name, subscription.RelationshipName, StringComparison.Ordinal))
                    ?? throw new InvalidOperationException(
                        $"Subscription '{subscriber.Name}.{subscription.RelationshipName}' names a navigation the subscriber does not declare.");
                if (!entitiesByName.TryGetValue(navigation.Target.TypeName, out var target))
                    throw new InvalidOperationException(
                        $"Subscription '{subscriber.Name}.{navigation.Name}' targets '{navigation.Target.TypeName}', "
                        + $"which is not an entity in domain '{domain.Name}'; a cross-library subscription cannot be restored by this DbContext.");
                var key = (subscriber.Name, navigation.Name, target.Name);
                if (!groups.TryGetValue(key, out var group)) {
                    group = (subscriber, target, navigation, []);
                    groups[key] = group;
                }
                foreach (var stage in subscription.StageNames) {
                    if (!group.Stages.Contains(stage, StringComparer.Ordinal))
                        group.Stages.Add(stage);
                }
            }
        }
        var watchers = new List<SubscriptionWatcher>();
        var fieldNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in groups.Values) {
            if (group.Stages.Count == 0)
                continue;
            var store = _storageLookup[group.Subscriber.Name];
            var navigation = store.CollectionNavigations.Concat(store.ReferenceNavigations)
                .FirstOrDefault(n => string.Equals(n.Source.Name, group.Relationship.Name, StringComparison.Ordinal));
            var inversePropertyName = navigation?.InversePropertyName;
            var inverseIsCollection = navigation?.InverseIsCollection ?? false;
            // A resolved inverse navigation is the notify-time dispatch path itself, so the
            // subscription never uses a registry field or registration method. No restoration
            // walk is needed for it.
            if (inversePropertyName is not null)
                continue;
            string? trackedFieldName = null;
            if (inversePropertyName is null) {
                var baseName = $"_tracked{group.Subscriber.Name}{DomainTypeMapping.ToPascalCase(group.Relationship.Name)}Subscribers";
                trackedFieldName = baseName;
                for (var suffix = 2; !fieldNames.Add(trackedFieldName); suffix++)
                    trackedFieldName = baseName + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            var registerMethods = group.Stages
                .Select(stage => $"Register{group.Subscriber.Name}{DomainTypeMapping.ToPascalCase(group.Relationship.Name)}{stage}Subscriber")
                .ToList();
            watchers.Add(new SubscriptionWatcher(
                group.Subscriber, group.Target, group.Relationship,
                inversePropertyName, inverseIsCollection, navigation?.IsCollection ?? true,
                registerMethods, trackedFieldName));
        }
        _watchers = watchers;
        _subscriberNames = watchers.Select(w => w.Subscriber.Name).ToHashSet(StringComparer.Ordinal);
        _watchersByTarget = new Dictionary<string, List<SubscriptionWatcher>>(StringComparer.Ordinal);
        _oneWayWatchersBySubscriber = new Dictionary<string, List<SubscriptionWatcher>>(StringComparer.Ordinal);
        foreach (var watcher in _watchers) {
            if (!_watchersByTarget.TryGetValue(watcher.Target.Name, out var targetWatchers))
                _watchersByTarget[watcher.Target.Name] = targetWatchers = [];
            targetWatchers.Add(watcher);
            if (watcher.TrackedFieldName is null)
                continue;
            if (!_oneWayWatchersBySubscriber.TryGetValue(watcher.Subscriber.Name, out var subscriberWatchers))
                _oneWayWatchersBySubscriber[watcher.Subscriber.Name] = subscriberWatchers = [];
            subscriberWatchers.Add(watcher);
        }
        _referencedNavigationNames = CollectReferencedNavigationNames();
        _autoIncludeCollections = SelectAutoIncludeCollections();
        _hasCollectionNavigations = _storageModel.Entities.Any(store => store.CollectionNavigations.Count > 0);
    }

    private static IEnumerable<StageSubscription> SubscriptionsOf(Entity entity) =>
        entity.Subscriptions.Concat(entity.Stages.SelectMany(stage => stage.Subscriptions));

    /// <summary>Generates the complete DbContext C# source via IR.</summary>
    public string Generate(string? @namespace = null) {
        @namespace ??= CSharpEmit.CSharpNamespace(_domain);
        return new CSharpWriter(DomainSessionEmitExtensions.MemberNameMap(_domain), @namespace, CSharpEmit.DomainTypeNames(_domain))
            .Write(GenerateCompilationUnit(@namespace));
    }

    /// <summary>Generates the DbContext as a Syntax IR compilation unit.</summary>
    public CompilationUnitNode GenerateCompilationUnit(string? @namespace = null) {
        @namespace ??= CSharpEmit.CSharpNamespace(_domain);
        var props = new List<PropertyDefinitionNode>();
        var entityConfigMethods = new List<Node>();

        // Constructor parameter
        var optionsParam = new Parameter("options",
            new NamedTypeReference("DbContextOptions",
                TypeArguments: [new NamedTypeReference(_contextName)]));

        // DbSet properties for all entities
        foreach (var entity in _entities) {
            var setName = Pluralizer.Pluralize(entity.Name);
            props.Add(new PropertyDefinitionNode(
                setName,
                new NamedTypeReference("DbSet",
                    TypeArguments: [new NamedTypeReference(entity.Name)]),
                Getter: new PropertyGetterDefinitionNode(
                    Body: new Invoke(new TypeReference("Set")) {
                        TypeArguments = [new TypeReference(entity.Name)]
                    })
            ));

            // Build OnModelCreating entity config block
            entityConfigMethods.Add(BuildEntityConfig(entity));
        }

        // Relationships come after every entity block: each one needs both ends' keys, declared above.
        entityConfigMethods.AddRange(BuildRelationshipConfigs());

        // OnModelCreating body
        var modelBuilderParam = new Parameter("modelBuilder", new TypeReference("ModelBuilder"));
        var onModelCreatingBody = new Block(
            expressions: entityConfigMethods,
            variables: []
        );

        var onModelCreatingMethod = new MethodDefinitionNode(
            "OnModelCreating",
            new TypeReference("void"),
            Parameters: [modelBuilderParam],
            Body: onModelCreatingBody,
            IsOverride: true,
            AccessModifier: AccessModifier.Protected
        );

        var methods = new List<MethodDefinitionNode>();
        if (OnConfiguringMethod() is { } onConfiguringMethod)
            methods.Add(onConfiguringMethod);
        methods.AddRange([
            onModelCreatingMethod,
            BumpVersionsMethod(),
            UnbumpVersionsMethod(),
            ClearTouchedMarkersMethod(),
        ]);
        if (_hasCollectionNavigations)
            methods.Add(MarkAddedCollectionsLoadedMethod());
        methods.AddRange([SaveChangesMethod(), SaveChangesAsyncMethod()]);
        var trackedMethod = TrackedSubscriptionsMethod();
        if (trackedMethod is not null)
            methods.Add(trackedMethod);
        var fields = new List<FieldDefinitionNode>();
        foreach (var watcher in _watchers.Where(w => w.TrackedFieldName is not null)) {
            var setType = new NamedTypeReference("HashSet",
                TypeArguments: [new TypeReference(watcher.Subscriber.Name)]);
            fields.Add(new FieldDefinitionNode(
                watcher.TrackedFieldName!,
                setType,
                DefaultValue: new New(setType),
                IsReadOnly: true,
                AccessModifier: AccessModifier.Private));
        }
        List<Node>? interfaces = null;
        var usings = new List<string> {
            "Microsoft.EntityFrameworkCore",
            "System.Threading",
            "System.Threading.Tasks",
        };
        // A DateTime column's UTC converter names DateTimeKind, which no other emitted member needs (#937).
        if (_entities.Any(e => _storageLookup.TryGetValue(e.Name, out var store)
                && store.Columns.Any(c => string.Equals(c.ClrTypeName, "DateTime", StringComparison.Ordinal))))
            usings.Add("System");
        if (trackedMethod is not null) {
            usings.Add("Microsoft.EntityFrameworkCore.ChangeTracking");
            usings.Add("System.Collections.Generic");
        }
        if (_hasCollectionNavigations)
            usings.Add("System.Collections.Generic");
        if (_implementsStoragePort) {
            usings.Add("System");
            usings.Add("System.Collections.Generic");
            usings.Add("System.Linq");
            var keyPlan = PlanKeys();
            fields.Insert(0, ReservedKeysField());
            methods.Add(ValidateKeyMethod(keyPlan));
            methods.Add(ExistsMethod(keyPlan));
            methods.Add(TryReserveMethod());
            methods.Add(RecordMethod());
            methods.Add(ReleaseMethod());
            methods.Add(ClearReservationsMethod());
            interfaces = [new NamedTypeReference("IStoragePort", "Poly.Runtime")];
        }
        usings = usings.Distinct(StringComparer.Ordinal).ToList();

        var contextType = new TypeDefinitionNode(
            _contextName,
            BaseType: new TypeReference("DbContext"),
            Constructors: [
                new ConstructorDefinitionNode(
                    Parameters: [optionsParam],
                    Body: trackedMethod is null ? null : SubscribeTrackedHandler()
                ) {
                    BaseConstructorInvocation = new BaseConstructorInvocationNode(
                        [new Parameter("options")]
                    )
                }
            ],
            Properties: props,
            Methods: methods,
            Fields: fields.Count > 0 ? fields : null,
            Interfaces: interfaces,
            AccessModifier: Poly.DomainModeling.Lowering.DomainAccess.ForInfrastructure(
                _domain, _entities.Select(e => e.Name))
        );

        var unit = new CompilationUnitNode(
            Usings: usings,
            Namespace: @namespace,
            Types: [contextType],
            TopLevelStatements: null
        );

        return unit;
    }

    // ── Helpers ────────────────────────────────────────────────

    /// <summary>
    /// <c>BumpVersions(object? entity = null)</c>: the optimistic-concurrency step, called by the save overrides with
    /// no argument and by the HTTP action route with its own entity. It detects changes first, because a
    /// snapshot-tracked property the action wrote is still reported <c>Unchanged</c> until then. Every modified row's
    /// token is set to <c>(long)OriginalValue + 1</c>, so calling it twice before a save leaves the same value and a
    /// sequential save refreshes <c>OriginalValue</c>; a non-null <paramref name="entity"/> also bumps that route
    /// entity while it is <c>Unchanged</c>, so two actions on one aggregate serialise on that row even when the
    /// action changed none of its columns. A root touched by a committed action scope bumps even when only its child
    /// collection changed (#1579), so collection guards are covered by optimistic concurrency. Added rows keep their
    /// initial 0 and deleted rows are never bumped. A row that lost the race updates nothing and EF raises
    /// <c>DbUpdateConcurrencyException</c>, which the route answers as 409.
    /// </summary>
    private MethodDefinitionNode BumpVersionsMethod() {
        var entryParam = new Parameter("entry");
        var workspace = Poly.DomainModeling.Lowering.DomainAccess.WorkspaceDomainApi(_domain);
        var entityParam = new Parameter("entity",
            new OptionalTypeReference(TypeReference.To(typeof(object))),
            new Constant(null!));

        var bump = new Assignment(
            new Member(
                new Invoke(new Member(new Variable("entry"), "Property"), new Constant(_versionProperty)),
                "CurrentValue"),
            new Poly.AbstractSyntax.Nodes.Add(
                new TypeCast(
                    new NullForgiving(new Member(
                        new Invoke(new Member(new Variable("entry"), "Property"), new Constant(_versionProperty)),
                        "OriginalValue")),
                    TypeReference.To(typeof(long))),
                new Constant(1L)));

        var noToken = new Equal(
            new Invoke(new Member(new Member(entryParam, "Metadata"), "FindProperty"), new Constant(_versionProperty)),
            new Constant(null!));
        var touchedVar = new Variable("touched");
        var peekTouched = new Assignment(
            touchedVar,
            new Invoke(
                new Member(new TypeReference("Poly.Runtime.ActionScope"), "PeekVersion"),
                new Member(entryParam, "Entity")));
        var modified = new Equal(
            new Member(entryParam, "State"), new Member(new TypeReference("EntityState"), "Modified"));
        var unchanged = new Equal(
            new Member(entryParam, "State"), new Member(new TypeReference("EntityState"), "Unchanged"));
        Node bumpThisRow = new Poly.AbstractSyntax.Nodes.Or(
            modified,
            new Poly.AbstractSyntax.Nodes.And(unchanged, touchedVar));
        if (!workspace) {
            var routeEntityUnchanged = new Poly.AbstractSyntax.Nodes.And(
                new Equal(new Member(entryParam, "Entity"), entityParam),
                unchanged);
            bumpThisRow = new Poly.AbstractSyntax.Nodes.Or(bumpThisRow, routeEntityUnchanged);
        }
        var requiredList = new Variable("required");
        var requiredCollection = new Variable("requiredCollection");
        var navigation = new Variable("navigation");
        var recordedCount = new Variable("recordedCount");
        var collectionEntry = new Variable("collection");
        var persisted = new Variable("persisted");
        var item = new Variable("item");
        var collectionOfItem = new Invoke(new Member(new ThisReference(), "Entry"), item);
        var isStored = new NotEqual(
            new Member(collectionOfItem, "State"),
            new Member(new TypeReference("EntityState"), "Added"));
        var items = new Variable("items");
        var persistedCheck = new IfStatement(
            new TypeIs(new Member(collectionEntry, "CurrentValue"), new TypeReference("System.Collections.IEnumerable")) {
                VariableName = items.Name,
            },
            new Block([
                new ForEachLoop(
                    item,
                    items,
                    new Block([
                        new IfStatement(
                            isStored,
                            new Block([
                                new Assignment(persisted, new Poly.AbstractSyntax.Nodes.Add(persisted, new Constant(1))),
                            ])),
                    ])),
            ]));
        var staleCheck = new IfStatement(
            new Poly.AbstractSyntax.Nodes.Or(
                new Poly.AbstractSyntax.Nodes.Not(new Member(collectionEntry, "IsLoaded")),
                new GreaterThan(persisted, recordedCount)),
            new Block([
                new ThrowStatement(new New(
                    TypeReference.To(typeof(InvalidOperationException)),
                    new Poly.AbstractSyntax.Nodes.Add(
                        new Poly.AbstractSyntax.Nodes.Add(new Constant("A collection guard read navigation '"), navigation),
                        new Constant("' while it was not loaded or its stored rows changed; load the collection before saving.")))),
            ]));
        var requiredScan = new ForEachLoop(
            requiredCollection,
            requiredList,
            new Block([
                new Assignment(navigation, new Member(requiredCollection, "Navigation")),
                new Assignment(recordedCount, new Member(requiredCollection, "Count")),
                new Assignment(collectionEntry, new Invoke(
                    new Member(new Invoke(new Member(new ThisReference(), "Entry"), new Member(entryParam, "Entity")),
                        "Collection"),
                    navigation)),
                new Assignment(persisted, new Constant(0)),
                persistedCheck,
                staleCheck,
            ], [navigation, recordedCount, collectionEntry, persisted]));
        var requiredListAssignment = new Assignment(requiredList, new Invoke(
            new Member(new TypeReference("Poly.Runtime.ActionScope"), "RequiredCollections"),
            new Member(entryParam, "Entity")));
        var requiredChecks = new IfStatement(
            new NotEqual(
                new Member(entryParam, "State"),
                new Member(new TypeReference("EntityState"), "Added")),
            new Block([requiredScan]));

        return new MethodDefinitionNode(
            "BumpVersions",
            new TypeReference("void"),
            Parameters: workspace ? null : [entityParam],
            Body: new Block([
                new IfStatement(
                    new Member(new Member(new ThisReference(), "ChangeTracker"), "AutoDetectChangesEnabled"),
                    new Block([
                        new Invoke(new Member(new Member(new ThisReference(), "ChangeTracker"), "DetectChanges")),
                    ])),
                new ForEachLoop(
                    new Variable("entry"),
                    new Invoke(new Member(new Member(new ThisReference(), "ChangeTracker"), "Entries")),
                    new Block([
                        new IfStatement(noToken, new Block(new ContinueStatement())),
                        peekTouched,
                        requiredListAssignment,
                        requiredChecks,
                        new IfStatement(bumpThisRow, new Block(bump)),
                    ], [touchedVar, requiredList])),
            ]),
            AccessModifier: Poly.DomainModeling.Lowering.DomainAccess.WorkspaceDomainApi(_domain)
                ? AccessModifier.Private
                : AccessModifier.Public);
    }

    /// <summary>
    /// Reverts the optimistic-concurrency bump after a failed save: every row's token returns to the
    /// value it had before <see cref="BumpVersionsMethod"/> ran, and DetectChanges returns a row that
    /// was only touched (no domain change) to Unchanged so a failed save leaves no dirty concurrency marker.
    /// </summary>
    private MethodDefinitionNode UnbumpVersionsMethod() {
        var entry = new Variable("entry");
        var property = new Variable("property");
        var differs = new Variable("differs") { DeclaredType = TypeReference.To(typeof(bool)) };
        Node Token(string name) => new Member(
            new Invoke(new Member(entry, "Property"), new Constant(_versionProperty)),
            name);
        var noToken = new Equal(
            new Invoke(new Member(new Member(entry, "Metadata"), "FindProperty"), new Constant(_versionProperty)),
            new Constant(null!));
        var bodyNodes = new List<Node> {
                new ForEachLoop(
                    entry,
                    new Invoke(new Member(new Member(new ThisReference(), "ChangeTracker"), "Entries")),
                    new Block([
                        new IfStatement(noToken, new Block([new ContinueStatement()])),
                        new Assignment(Token("CurrentValue"), Token("OriginalValue")),
                        new IfStatement(
                            new Equal(new Member(entry, "State"), new Member(new TypeReference("EntityState"), "Modified")),
                            new Block([
                                new Assignment(differs, new Constant(false)),
                                new ForEachLoop(
                                    property,
                                    new Member(entry, "Properties"),
                                    new Block([
                                        new IfStatement(
                                            new Poly.AbstractSyntax.Nodes.Not(new Invoke(
                                                new Member(new TypeReference("object"), "Equals"),
                                                new Member(property, "CurrentValue"),
                                                new Member(property, "OriginalValue"))),
                                            new Block([
                                                new Assignment(differs, new Constant(true)),
                                                new BreakStatement(),
                                            ])),
                                    ])),
                                new IfStatement(
                                    new Poly.AbstractSyntax.Nodes.Not(differs),
                                    new Assignment(
                                        new Member(entry, "State"),
                                        new Member(new TypeReference("EntityState"), "Unchanged"))),
                            ], [differs])),
                    ])),
        };
        bodyNodes.Add(new IfStatement(
            new Member(new Member(new ThisReference(), "ChangeTracker"), "AutoDetectChangesEnabled"),
            new Block([
                new Invoke(new Member(new Member(new ThisReference(), "ChangeTracker"), "DetectChanges")),
            ])));
        return new MethodDefinitionNode(
            "UnbumpVersions",
            new TypeReference("void"),
            Body: new Block(bodyNodes),
            AccessModifier: AccessModifier.Private);
    }

    /// <summary>
    /// Configures split queries when at least one entity auto-includes two or more collections: EF's default
    /// single-query shaping would otherwise multiply the rows of every collection against every sibling.
    /// </summary>
    private MethodDefinitionNode? OnConfiguringMethod() {
        if (!_autoIncludeCollections.GroupBy(item => item.Entity).Any(group => group.Count() >= 2))
            return null;
        var optionsParam = new Parameter("optionsBuilder", new TypeReference("DbContextOptionsBuilder"));
        var extension = new Variable("extension");
        var relationalType = new NamedTypeReference(
            "RelationalOptionsExtension", "Microsoft.EntityFrameworkCore.Infrastructure");
        var infrastructureType = new NamedTypeReference(
            "IDbContextOptionsBuilderInfrastructure", "Microsoft.EntityFrameworkCore.Infrastructure");
        var splitQuery = new Member(
            new NamedTypeReference("QuerySplittingBehavior", "Microsoft.EntityFrameworkCore"),
            "SplitQuery");
        var configure = new Invoke(
            new Member(
                new TypeCast(optionsParam, infrastructureType),
                "AddOrUpdateExtension"),
            new Invoke(
                new Member(new Variable("relational"), "WithUseQuerySplittingBehavior"),
                splitQuery));
        return new MethodDefinitionNode(
            "OnConfiguring",
            new TypeReference("void"),
            Parameters: [optionsParam],
            Body: new Block([
                new ForEachLoop(
                    extension,
                    new Member(new Member(optionsParam, "Options"), "Extensions"),
                    new Block([
                        new IfStatement(
                            new TypeIs(extension, relationalType) { VariableName = "relational" },
                            new Block([
                                configure,
                                new BreakStatement(),
                            ])),
                    ])),
            ]),
            IsOverride: true,
            AccessModifier: AccessModifier.Protected);
    }

    /// <summary>Clears the action-scope touch and required-collection markers after a save succeeds, so a failed save
    /// keeps them pending for its retry (#1579/#1580).</summary>
    private MethodDefinitionNode ClearTouchedMarkersMethod() {
        var entry = new Variable("entry");
        return new MethodDefinitionNode(
            "ClearTouchedMarkers",
            new TypeReference("void"),
            Body: new Block([
                new ForEachLoop(
                    entry,
                    new Invoke(new Member(new Member(new ThisReference(), "ChangeTracker"), "Entries")),
                    new Block([
                        new Invoke(
                            new Member(new TypeReference("Poly.Runtime.ActionScope"), "ConsumeTouched"),
                            new Member(entry, "Entity")),
                    ])),
            ]),
            AccessModifier: AccessModifier.Private);
    }

    /// <summary>Marks the collection navigations of entities inserted by this save as loaded; EF leaves them unloaded
    /// after an insert, so a second action on the same tracked aggregate would otherwise fail closed on its guard.</summary>
    private MethodDefinitionNode MarkAddedCollectionsLoadedMethod() {
        var addedParam = new Parameter("added",
            new NamedTypeReference("List", TypeArguments: [TypeReference.To(typeof(object))]));
        var entity = new Variable("entity");
        var collection = new Variable("collection");
        return new MethodDefinitionNode(
            "MarkAddedCollectionsLoaded",
            new TypeReference("void"),
            Parameters: [addedParam],
            Body: new Block([
                new ForEachLoop(
                    entity,
                    addedParam,
                    new Block([
                        new ForEachLoop(
                            collection,
                            new Member(
                                new Invoke(new Member(new ThisReference(), "Entry"), entity),
                                "Collections"),
                            new Block([
                                new Assignment(
                                    new Member(collection, "IsLoaded"),
                                    new Constant(true)),
                            ])),
                    ])),
            ]),
            AccessModifier: AccessModifier.Private);
    }

    /// <summary>
    /// <c>SaveChanges(bool acceptAllChangesOnSuccess)</c>: bumps every modified row's concurrency token before the
    /// save, so its <c>UPDATE</c> carries the token read with it in <c>WHERE</c> and a concurrent writer that already
    /// advanced the row raises <c>DbUpdateConcurrencyException</c>.
    /// </summary>
    private MethodDefinitionNode SaveChangesMethod() {
        var acceptParam = new Parameter("acceptAllChangesOnSuccess", TypeReference.To(typeof(bool)));
        var saved = new Variable("saved");
        var baseSave = new Assignment(saved, new Invoke(
            new Member(new BaseConstructorInvocationNode([]), "SaveChanges"),
            new Parameter("acceptAllChangesOnSuccess")));
        return SaveChangesOverride(
            "SaveChanges",
            TypeReference.To(typeof(int)),
            [acceptParam],
            saved,
            baseSave,
            isAsync: false);
    }

    /// <summary>
    /// <c>SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)</c>: the
    /// asynchronous half of <see cref="SaveChangesMethod"/>.
    /// </summary>
    private MethodDefinitionNode SaveChangesAsyncMethod() {
        var acceptParam = new Parameter("acceptAllChangesOnSuccess", TypeReference.To(typeof(bool)));
        var cancellationParam = new Parameter(
            "cancellationToken",
            new NamedTypeReference("CancellationToken"),
            new Default());
        var saved = new Variable("saved");
        var baseSave = new Assignment(saved, new Await(new Invoke(
            new Member(new Invoke(
                new Member(new BaseConstructorInvocationNode([]), "SaveChangesAsync"),
                new Parameter("acceptAllChangesOnSuccess"),
                new Parameter("cancellationToken")), "ConfigureAwait"),
            new Constant(false))));
        return SaveChangesOverride(
            "SaveChangesAsync",
            new NamedTypeReference("Task", TypeArguments: [TypeReference.To(typeof(int))]),
            [acceptParam, cancellationParam],
            saved,
            baseSave,
            isAsync: true);
    }

    private MethodDefinitionNode SaveChangesOverride(
        string name,
        Node returnType,
        IReadOnlyList<Parameter> parameters,
        Variable saved,
        Node baseSave,
        bool isAsync) {
        var autoDetect = new Variable("autoDetect");
        var added = new Variable("added");
        var changeTracker = new Member(new ThisReference(), "ChangeTracker");
        var successNodes = new List<Node> {
            baseSave,
        };
        if (_hasCollectionNavigations)
            successNodes.Add(new Invoke(new Member(new ThisReference(), "MarkAddedCollectionsLoaded"), added));
        successNodes.Add(new Invoke(new Member(new ThisReference(), "ClearTouchedMarkers")));
        if (_implementsStoragePort)
            successNodes.Add(new Invoke(new Member(new ThisReference(), "ClearReservations")));
        successNodes.Add(new Return(saved));

        var tryNodes = new List<Node> {
            new Assignment(new Member(changeTracker, "AutoDetectChangesEnabled"), new Constant(false)),
            new IfStatement(autoDetect, new Block([
                new Invoke(new Member(changeTracker, "DetectChanges")),
            ])),
            new Invoke(new Member(new ThisReference(), "BumpVersions")),
        };
        if (_hasCollectionNavigations) {
            var entry = new Variable("entry");
            tryNodes.Add(new ForEachLoop(
                entry,
                new Invoke(new Member(changeTracker, "Entries")),
                new Block([
                    new IfStatement(
                        new Equal(
                            new Member(entry, "State"),
                            new Member(new TypeReference("EntityState"), "Added")),
                        new Block([
                            new Invoke(new Member(added, "Add"), new Member(entry, "Entity")),
                        ])),
                ])));
        }
        tryNodes.Add(new Block(successNodes, [saved]));

        var outerNodes = new List<Node> {
            new Assignment(autoDetect, new Member(changeTracker, "AutoDetectChangesEnabled")),
        };
        var outerVariables = new List<Node> { autoDetect };
        if (_hasCollectionNavigations) {
            outerNodes.Add(new Assignment(added,
                new New(new NamedTypeReference("List", TypeArguments: [TypeReference.To(typeof(object))]))));
            outerVariables.Add(added);
        }
        outerNodes.Add(new TryCatchFinally(
            new Block(tryNodes),
            CatchClauses: [new CatchClause(
                null,
                null,
                new Block([
                    new Invoke(new Member(new ThisReference(), "UnbumpVersions")),
                    new ThrowStatement(new Constant(null)) { IsRethrow = true },
                ]))],
            FinallyBlock: new Block([
                new Assignment(new Member(changeTracker, "AutoDetectChangesEnabled"), autoDetect),
            ])));
        return new MethodDefinitionNode(
            name,
            returnType,
            Parameters: parameters,
            Body: new Block(outerNodes, outerVariables),
            IsOverride: true,
            IsAsync: isAsync);
    }

    /// <summary>
    /// Subscribes the context to <c>ChangeTracker.Tracked</c> from its constructor.
    /// </summary>
    private static Node SubscribeTrackedHandler() {
        var tracked = new Member(new Variable("ChangeTracker"), "Tracked");
        return new Block([
            new Assignment(
                tracked,
                new Poly.AbstractSyntax.Nodes.Add(tracked, new Variable("OnEntityTracked"))) {
                IsCompound = true,
            },
        ]);
    }

    /// <summary>
    /// <c>OnEntityTracked</c>: restores one subscriber without re-registering every child of every tracked subscriber.
    /// A subscriber entity calls its own <c>InitializeSubscriptions</c> once (linear in its loaded children). A target
    /// with a resolved inverse navigation registers only the subscriber(s) reached from that inverse on the target;
    /// a one-way target scans the tracked subscribers of that relationship and registers only itself on the subscriber
    /// whose navigation contains it. Register methods dedupe by reference, so repeated tracking or a host's own
    /// restoration never duplicates a handler.
    /// </summary>
    private MethodDefinitionNode? TrackedSubscriptionsMethod() {
        if (_watchers.Count == 0)
            return null;
        var cases = new List<SwitchCase>();
        var usedLocals = new HashSet<string>(["e", "sender", "entry"], StringComparer.Ordinal);
        foreach (var tracked in _entities) {
            var isSubscriber = _subscriberNames.Contains(tracked.Name);
            _watchersByTarget.TryGetValue(tracked.Name, out var targetWatchers);
            if (!isSubscriber && targetWatchers is null)
                continue;
            var trackedVariable = TrackedLocalName(tracked.Name, usedLocals);
            var branch = new List<Node>();
            if (isSubscriber) {
                branch.Add(new Invoke(new Member(new Variable(trackedVariable), "InitializeSubscriptions")));
                if (_oneWayWatchersBySubscriber.TryGetValue(tracked.Name, out var oneWay)) {
                    foreach (var watcher in oneWay) {
                        branch.Add(new Invoke(
                            new Member(new Member(new ThisReference(), watcher.TrackedFieldName!), "Add"),
                            [new Variable(trackedVariable)]));
                    }
                }
            }
            if (targetWatchers is not null) {
                foreach (var watcher in targetWatchers)
                    branch.AddRange(TargetRegistrationNodes(trackedVariable, watcher));
            }
            cases.Add(new SwitchCase(
                new TypePattern(new TypeReference(tracked.Name), trackedVariable),
                new Block(branch)));
        }
        var e = new Variable("e");
        return new MethodDefinitionNode(
            "OnEntityTracked",
            new TypeReference("void"),
            Parameters: [
                new Parameter("sender", new OptionalTypeReference(TypeReference.To(typeof(object)))),
                new Parameter("e", new NamedTypeReference("EntityTrackedEventArgs")),
            ],
            Body: new Block([
                new SwitchStatement(
                    new Member(new Member(e, "Entry"), "Entity"),
                    cases),
            ]),
            AccessModifier: AccessModifier.Private);
    }

    private static string TrackedLocalName(string entityName, HashSet<string> used) {
        var baseName = DomainTypeMapping.ToCamelCase(entityName);
        if (baseName is "e" or "sender" or "entry" or "value")
            baseName = "tracked" + entityName;
        var name = baseName;
        for (var suffix = 2; !used.Add(name); suffix++)
            name = baseName + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return name;
    }

    private static List<Node> TargetRegistrationNodes(
        string trackedVariable, SubscriptionWatcher watcher) {
        var nodes = new List<Node>();
        if (watcher.InversePropertyName is { } inverseName) {
            if (watcher.InverseIsCollection) {
                var subscriber = new Variable("subscriber");
                var calls = watcher.RegisterMethods
                    .Select(name => (Node)new Invoke(
                        new Member(new Variable(trackedVariable), name),
                        [subscriber]))
                    .ToList();
                nodes.Add(new ForEachLoop(
                    subscriber,
                    new Member(new Variable(trackedVariable), inverseName),
                    new Block(calls)));
            }
            else {
                var calls = watcher.RegisterMethods
                    .Select(name => (Node)new Invoke(
                        new Member(new Variable(trackedVariable), name),
                        [new Member(new Variable(trackedVariable), inverseName)]))
                    .ToList();
                nodes.Add(new IfStatement(
                    new NotEqual(
                        new Member(new Variable(trackedVariable), inverseName),
                        new Constant(null!)),
                    new Block(calls)));
            }
            return nodes;
        }
        var oneWaySubscriber = new Variable("subscriber");
        var linked = new Variable("linked");
        var navigation = DomainTypeMapping.ToPascalCase(watcher.Relationship.Name);
        var registerCalls = watcher.RegisterMethods
            .Select(name => (Node)new Invoke(
                new Member(new Variable(trackedVariable), name),
                [oneWaySubscriber]))
            .ToList();
        if (watcher.SubscriberIsCollection) {
            var membership = new ForEachLoop(
                linked,
                new Member(oneWaySubscriber, navigation),
                new Block([
                    new IfStatement(
                        new Invoke(
                            new Member(new TypeReference("object"), "ReferenceEquals"),
                            [linked, new Variable(trackedVariable)]),
                        new Block([.. registerCalls, new BreakStatement()])),
                ]));
            nodes.Add(new ForEachLoop(
                oneWaySubscriber,
                new Member(new ThisReference(), watcher.TrackedFieldName!),
                new Block([membership])));
        }
        else {
            nodes.Add(new ForEachLoop(
                oneWaySubscriber,
                new Member(new ThisReference(), watcher.TrackedFieldName!),
                new Block([
                    new IfStatement(
                        new Invoke(
                            new Member(new TypeReference("object"), "ReferenceEquals"),
                            [new Member(oneWaySubscriber, navigation), new Variable(trackedVariable)]),
                        new Block(registerCalls)),
                ])));
        }
        return nodes;
    }
}
