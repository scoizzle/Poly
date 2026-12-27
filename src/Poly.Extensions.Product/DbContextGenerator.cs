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
        var implementsUnitOfWork = Poly.DomainModeling.Lowering.DomainAccess.WorkspaceDomainApi(_domain);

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

        if (implementsUnitOfWork) {
            props.Add(new PropertyDefinitionNode(
                "IsActive",
                TypeReference.To(typeof(bool)),
                Getter: new PropertyGetterDefinitionNode(
                    Body: new IsPattern(
                        new Member(new Member(new ThisReference(), "Database"), "CurrentTransaction"),
                        new LogicalPattern(LogicalPatternKind.Not, new ConstantPattern(new Constant(null!)))))));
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
        methods.AddRange([
            onModelCreatingMethod,
            BeforeSaveMethod(),
            VersionPropertyMethod(),
            BumpVersionsMethod(),
            SaveChangesMethod(),
            SaveChangesAsyncMethod(),
        ]);
        var trackedMethod = TrackedSubscriptionsMethod();
        if (trackedMethod is not null)
            methods.Add(trackedMethod);
        var sharedTransactionVendor = Poly.DomainModeling.Lowering.DomainAccess.WorkspaceDomainApi(_domain)
            && _dialect.Name is "sqlite" or "sqlserver"
            ? _dialect.Name
            : null;
        if (sharedTransactionVendor is not null) {
            methods.Add(BuildCreateSharedTransactionOptionsMethod(sharedTransactionVendor));
            methods.Add(BuildCanJoinSharedTransactionMethod(sharedTransactionVendor));
        }
        var fields = new List<FieldDefinitionNode>();
        var versionCacheType = new NamedTypeReference("Dictionary",
            TypeArguments: [
                new NamedTypeReference("IEntityType"),
                new OptionalTypeReference(new NamedTypeReference("IProperty")),
            ]);
        fields.Add(new FieldDefinitionNode(
            "_versionProperties",
            versionCacheType,
            DefaultValue: new New(versionCacheType),
            IsReadOnly: true,
            AccessModifier: AccessModifier.Private));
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
        var usings = new List<string> {
            "Microsoft.EntityFrameworkCore",
            "Microsoft.EntityFrameworkCore.Metadata",
            "System.Collections.Generic",
            "System.Threading",
            "System.Threading.Tasks",
        };
        if (sharedTransactionVendor is not null)
            usings.Add("Poly.Runtime");
        if (_entities.Any(e => _storageLookup.TryGetValue(e.Name, out var store)
                && store.Columns.Any(c => string.Equals(c.ClrTypeName, "DateTime", StringComparison.Ordinal))))
            usings.Add("System");
        // A DateTime column's UTC converter names DateTimeKind, which no other emitted member needs (#937).
        if (trackedMethod is not null)
            usings.Add("Microsoft.EntityFrameworkCore.ChangeTracking");
        var interfaceList = new List<Node>();
        if (implementsUnitOfWork)
            interfaceList.Add(new NamedTypeReference("Poly.@Generated.Contracts.IStorageUnitOfWork"));
        if (_implementsStoragePort) {
            usings.Add("System.Linq");
            methods.Add(ExistsMethod());
            methods.Add(ExistsKeyMethod());
            interfaceList.Add(new NamedTypeReference("IStoragePort", "Poly.Runtime"));
        }
        List<Node>? interfaces = interfaceList.Count > 0 ? interfaceList : null;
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

    private MethodDefinitionNode BuildCreateSharedTransactionOptionsMethod(string vendor) {
        const string connectionName = "connection";
        var connectionParam = new Parameter(connectionName,
            new NamedTypeReference("DbConnection", "System.Data.Common"));
        var builderType = new NamedTypeReference("DbContextOptionsBuilder", "Microsoft.EntityFrameworkCore",
            TypeArguments: [new NamedTypeReference(_contextName)]);
        var providerMethod = vendor switch {
            "sqlite" => "UseSqlite",
            "sqlserver" => "UseSqlServer",
            _ => throw new InvalidOperationException($"Unknown shared transaction vendor '{vendor}'."),
        };
        var options = new Member(
            new Invoke(
                new Member(new New(builderType), providerMethod),
                new Variable(connectionName),
                new Constant(false)),
            "Options");
        return new MethodDefinitionNode(
            "CreateSharedTransactionOptions",
            new NamedTypeReference("DbContextOptions", "Microsoft.EntityFrameworkCore",
                TypeArguments: [new NamedTypeReference(_contextName)]),
            Parameters: [connectionParam],
            Body: new Block([
                new Invoke(
                    new Member(new NamedTypeReference("ArgumentNullException", "System"), "ThrowIfNull"),
                    new Variable(connectionName)),
                new Return(options),
            ]),
            IsStatic: true,
            AccessModifier: AccessModifier.Public);
    }

    private MethodDefinitionNode BuildCanJoinSharedTransactionMethod(string vendor) {
        var transactionName = "transaction";
        var transactionParam = new Parameter(transactionName,
            new NamedTypeReference("DbTransaction", "System.Data.Common"));
        var currentConnection = new Invoke(new Member(
            new Member(new ThisReference(), "Database"), "GetDbConnection"));
        var sameTarget = new Invoke(
            new Member(new NamedTypeReference("WorkspaceTransactionDatabase", "Poly.Runtime"), "IsSameTarget"),
            new Constant(vendor),
            currentConnection,
            new Variable(transactionName));
        return new MethodDefinitionNode(
            "CanJoinSharedTransaction",
            TypeReference.To(typeof(bool)),
            Parameters: [transactionParam],
            Body: new Block([new Return(sameTarget)]),
            AccessModifier: AccessModifier.Public);
    }

    /// <summary>
    /// <c>BumpVersions</c>: the optimistic-concurrency step. It detects changes first, because a
    /// mutation the action wrote is still reported <c>Unchanged</c> until then. Every modified row's
    /// token is set to <c>(long)OriginalValue + 1</c>; a non-null <paramref name="entity"/> also
    /// bumps that route entity while it is <c>Unchanged</c>, so two actions on one aggregate
    /// serialize on that row even when the action changed none of its columns. Added rows keep
    /// their initial 0 and deleted rows are never bumped.
    /// </summary>
    private MethodDefinitionNode BeforeSaveMethod() {
        var autoDetect = new Variable("autoDetect");
        var changeTracker = new Member(new ThisReference(), "ChangeTracker");
        return new MethodDefinitionNode(
            "BeforeSave",
            TypeReference.To(typeof(bool)),
            Parameters: null,
            Body: new Block([
                new Assignment(autoDetect, new Member(changeTracker, "AutoDetectChangesEnabled")),
                new Assignment(new Member(changeTracker, "AutoDetectChangesEnabled"), new Constant(false)),
                new IfStatement(autoDetect, new Block([
                    new Invoke(new Member(changeTracker, "DetectChanges")),
                ])),
                new Invoke(new Member(new ThisReference(), "BumpVersions")),
                new Return(autoDetect),
            ], [autoDetect]),
            AccessModifier: AccessModifier.Private);
    }

    private MethodDefinitionNode VersionPropertyMethod() {
        var entityType = new Variable("entityType");
        var versionProperty = new Variable("versionProperty");
        return new MethodDefinitionNode(
            "VersionProperty",
            new OptionalTypeReference(new NamedTypeReference("IProperty")),
            [new Parameter("entityType", new NamedTypeReference("IEntityType"))],
            new Block([
                new IfStatement(
                    new Invoke(new Member(new Member(new ThisReference(), "_versionProperties"), "ContainsKey"), entityType),
                    new Block([
                        new Return(new IndexAccess(
                            new Member(new ThisReference(), "_versionProperties"), entityType)),
                    ])),
                new Assignment(versionProperty, new Invoke(new Member(entityType, "FindProperty"), new Constant(_versionProperty))),
                new Assignment(new IndexAccess(
                    new Member(new ThisReference(), "_versionProperties"), entityType), versionProperty),
                new Return(versionProperty),
            ], [versionProperty]),
            AccessModifier: AccessModifier.Private);
    }

    /// <summary>
    /// <c>BumpVersions</c>: every modified row's concurrency token becomes <c>(long)OriginalValue + 1</c>.
    /// The <c>Version</c> property is cached per <c>IEntityType</c>. Added rows keep their initial 0 and
    /// deleted rows are never bumped.
    /// </summary>
    private MethodDefinitionNode BumpVersionsMethod() {
        var entry = new Variable("entry");
        var versionProperty = new Variable("versionProperty");
        var propertyEntry = new Invoke(new Member(entry, "Property"), versionProperty);
        var bump = new Assignment(
            new Member(propertyEntry, "CurrentValue"),
            new Poly.AbstractSyntax.Nodes.Add(
                new TypeCast(
                    new NullForgiving(new Member(propertyEntry, "OriginalValue")),
                    TypeReference.To(typeof(long))),
                new Constant(1L)));
        var loopBody = new Block([
            new IfStatement(
                new NotEqual(new Member(entry, "State"), new Member(new TypeReference("EntityState"), "Modified")),
                new Block([new ContinueStatement()])),
            new Assignment(versionProperty, new Invoke(
                new Member(new ThisReference(), "VersionProperty"),
                new Member(entry, "Metadata"))),
            new IfStatement(
                new NotEqual(versionProperty, new Constant(null!)),
                new Block([bump])),
        ], [versionProperty]);
        return new MethodDefinitionNode(
            "BumpVersions",
            new TypeReference("void"),
            Parameters: null,
            Body: new Block([
                new ForEachLoop(
                    entry,
                    new Invoke(new Member(new Member(new ThisReference(), "ChangeTracker"), "Entries")),
                    loopBody),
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
        var autoDetect = new Variable("autoDetect");
        return new MethodDefinitionNode(
            "SaveChanges",
            TypeReference.To(typeof(int)),
            Parameters: [acceptParam],
            Body: new Block([
                new Assignment(autoDetect, new Invoke(new Member(new ThisReference(), "BeforeSave"))),
                new TryCatchFinally(
                    new Block([
                        new Return(new Invoke(
                            new Member(new BaseConstructorInvocationNode([]), "SaveChanges"),
                            new Parameter("acceptAllChangesOnSuccess"))),
                    ]),
                    FinallyBlock: new Block([
                        new Assignment(
                            new Member(new Member(new ThisReference(), "ChangeTracker"), "AutoDetectChangesEnabled"),
                            autoDetect),
                    ])),
            ], [autoDetect]),
            IsOverride: true);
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
        var autoDetect = new Variable("autoDetect");
        return new MethodDefinitionNode(
            "SaveChangesAsync",
            new NamedTypeReference("Task", TypeArguments: [TypeReference.To(typeof(int))]),
            Parameters: [acceptParam, cancellationParam],
            Body: new Block([
                new Assignment(autoDetect, new Invoke(new Member(new ThisReference(), "BeforeSave"))),
                new TryCatchFinally(
                    new Block([
                        new Return(new Await(new Invoke(
                            new Member(new Invoke(
                                new Member(new BaseConstructorInvocationNode([]), "SaveChangesAsync"),
                                new Parameter("acceptAllChangesOnSuccess"),
                                new Parameter("cancellationToken")), "ConfigureAwait"),
                            new Constant(false)))),
                    ]),
                    FinallyBlock: new Block([
                        new Assignment(
                            new Member(new Member(new ThisReference(), "ChangeTracker"), "AutoDetectChangesEnabled"),
                            autoDetect),
                    ])),
            ], [autoDetect]),
            IsOverride: true,
            IsAsync: true);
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
