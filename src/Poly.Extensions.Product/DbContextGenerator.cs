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
    private readonly bool _includeOutbox;
    private readonly bool _includeInbox;
    private readonly string _versionProperty;
    private readonly HashSet<string> _subscriberNames;
    private readonly Dictionary<string, List<SubscriptionWatcher>> _watchersByTarget;
    private readonly Dictionary<string, List<SubscriptionWatcher>> _oneWayWatchersBySubscriber;
    private readonly IReadOnlyList<SubscriptionWatcher> _watchers;
    private readonly bool _usesIdentity;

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
        bool implementsStoragePort = false,
        bool includeOutbox = false, bool includeInbox = false) {
        _implementsStoragePort = implementsStoragePort;
        _includeOutbox = includeOutbox;
        _includeInbox = includeInbox;
        _domain = domain;
        _entities = domain.Types.OfType<Entity>().Where(entity => storageModel.Entities.Any(store => string.Equals(store.Name, entity.Name, StringComparison.Ordinal))).ToList();
        _contextName = $"{domain.Name}DbContext";
        _storageModel = storageModel ?? throw new ArgumentNullException(nameof(storageModel));
        _dialect = _storageModel.Dialect;
        _storageLookup = _storageModel.Entities.ToDictionary(e => e.Name, StringComparer.Ordinal);
        _usesIdentity = _entities.Any(entity => entity.Actor is not null);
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
                    continue;
                var key = (subscriber.Name, navigation.Name, target.Name);
                if (!groups.TryGetValue(key, out var group)) {
                    group = (subscriber, target, navigation, []);
                    groups[key] = group;
                }
                foreach (var stage in subscription.StageNames) {
                    // Stage subscriptions may still name a refused action in an errored model; the
                    // stage registry restores only real stages on the target.
                    if (!target.Stages.Any(candidate => string.Equals(candidate.Name, stage, StringComparison.Ordinal)))
                        continue;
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

        if (_includeOutbox) {
            var outboxSet = new Invoke(new TypeReference("Set")) {
                TypeArguments = [new TypeReference(SubscriptionOutboxFacts.EntityName)]
            };
            props.Add(new PropertyDefinitionNode(
                SubscriptionOutboxFacts.DbSetName,
                new NamedTypeReference("DbSet",
                    TypeArguments: [new NamedTypeReference(SubscriptionOutboxFacts.EntityName)]),
                Getter: new PropertyGetterDefinitionNode(Body: outboxSet)));
        }

        if (_includeInbox) {
            var inboxSet = new Invoke(new TypeReference("Set")) {
                TypeArguments = [new TypeReference(SubscriptionOutboxFacts.InboxEntityName)]
            };
            props.Add(new PropertyDefinitionNode(
                SubscriptionOutboxFacts.InboxDbSetName,
                new NamedTypeReference("DbSet",
                    TypeArguments: [new NamedTypeReference(SubscriptionOutboxFacts.InboxEntityName)]),
                Getter: new PropertyGetterDefinitionNode(Body: inboxSet)));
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

        if (_includeOutbox)
            entityConfigMethods.Add(BuildOutboxConfig());
        if (_includeInbox)
            entityConfigMethods.Add(BuildInboxConfig());

        // Relationships come after every entity block: each one needs both ends' keys, declared above.
        entityConfigMethods.AddRange(BuildRelationshipConfigs());
        entityConfigMethods.AddRange(BuildDelayedNavigationConfigs());

        // OnModelCreating body
        var modelBuilderParam = new Parameter("modelBuilder", new TypeReference("ModelBuilder"));
        if (_usesIdentity)
            entityConfigMethods.Insert(0, new Invoke(
                new Member(new BaseConstructorInvocationNode([]), "OnModelCreating"), modelBuilderParam));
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

        var methods = new List<MethodDefinitionNode>
        {
            onModelCreatingMethod,
        };
        var trackedMethod = TrackedSubscriptionsMethod();
        if (trackedMethod is not null)
            methods.Add(trackedMethod);
        var sharedTransactionVendor = Poly.DomainModeling.Lowering.DomainAccess.WorkspaceDomainApi(_domain)
            && _dialect.Name is "sqlite" or "sqlserver"
            ? _dialect.Name
            : null;
        if (sharedTransactionVendor is not null && !_usesIdentity)
            methods.Add(BuildCanJoinSharedTransactionMethod(sharedTransactionVendor));
        var fields = new List<FieldDefinitionNode>();
        foreach (var nonNullable in new[] { true, false }) {
            var emitsConverter = _entities.Any(entity =>
                _storageLookup.TryGetValue(entity.Name, out var store)
                && store.Columns.Any(column =>
                    string.Equals(column.ClrTypeName, "DateTime", StringComparison.Ordinal)
                    && column.IsRequired == nonNullable));
            if (!emitsConverter)
                continue;
            fields.Add(new FieldDefinitionNode(
                UtcConverterFieldName(nonNullable),
                UtcConverterFieldType(nonNullable),
                DefaultValue: UtcToStore(nonNullable),
                IsStatic: true,
                IsReadOnly: true,
                AccessModifier: Poly.Introspection.AccessModifier.Private));
        }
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
            "Poly.Runtime",
        };
        if (_usesIdentity)
            usings.Add("Microsoft.AspNetCore.Identity.EntityFrameworkCore");
        if (_watchers.Any(w => w.TrackedFieldName is not null))
            usings.Add("System.Collections.Generic");
        if (_entities.Any(e => _storageLookup.TryGetValue(e.Name, out var store)
                && store.Columns.Any(c =>
                    string.Equals(c.ClrTypeName, "DateTime", StringComparison.Ordinal)
                    || _dialect.UsesTicksForDuration(c)
                    || (_dialect.IsProviderNeutral && string.Equals(c.ClrTypeName, "TimeSpan", StringComparison.Ordinal)))))
            usings.Add("System");
        // A DateTime column's UTC converter names DateTime and its nullable converter names DateTime? (#937).
        if (trackedMethod is not null)
            usings.Add("Microsoft.EntityFrameworkCore.ChangeTracking");
        var interfaceList = new List<Node>();
        if (_usesIdentity)
            interfaceList.Add(new NamedTypeReference("IPolyDbContext", "Poly.Runtime"));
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

        var baseOptions = new List<Expression> { new Parameter("options") };
        if (!_usesIdentity && !string.Equals(_versionProperty, VersionProperty, StringComparison.Ordinal))
            baseOptions.Add(new Constant(_versionProperty));
        Node contextBase;
        Node? ctorBody;
        if (_usesIdentity) {
            contextBase = new NamedTypeReference("IdentityDbContext", "Microsoft.AspNetCore.Identity.EntityFrameworkCore",
                TypeArguments: [new NamedTypeReference("ApplicationUser")]);
            fields.Add(new FieldDefinitionNode(
                "_versionPropertyName",
                TypeReference.To(typeof(string)),
                IsReadOnly: true,
                AccessModifier: AccessModifier.Private));
            var ctorNodes = new List<Node>();
            if (trackedMethod is not null && SubscribeTrackedHandler() is Block trackedBlock)
                ctorNodes.AddRange(trackedBlock.Nodes);
            ctorNodes.Add(new Assignment(new Variable("_versionPropertyName"), new Constant(_versionProperty)));
            ctorBody = new Block(ctorNodes, []);
            props.Add(new PropertyDefinitionNode(
                "AllowMintedIdRetry",
                TypeReference.To(typeof(bool)),
                Getter: new PropertyGetterDefinitionNode(),
                Setter: new PropertySetterDefinitionNode(AccessModifier: AccessModifier.Private),
                Initializer: new PropertyInitializerDefinitionNode(new Constant(true))));
            methods.Add(new MethodDefinitionNode(
                "DisableMintedIdRetry",
                new TypeReference("void"),
                [],
                new Block([new Assignment(
                    new Member(new ThisReference(), "AllowMintedIdRetry"), new Constant(false))])));
            if (sharedTransactionVendor is not null) {
                methods.Add(BuildCanJoinSharedTransactionMethod(sharedTransactionVendor, isOverride: false));
            }
            else {
                var transactionParam = new Parameter("transaction",
                    new NamedTypeReference("DbTransaction", "System.Data.Common"));
                Node connection = new Conditional(
                    new Equal(transactionParam, new Constant(null)),
                    new Constant(null),
                    new Member(transactionParam, "Connection"));
                methods.Add(new MethodDefinitionNode(
                    "CanJoinSharedTransaction",
                    TypeReference.To(typeof(bool)),
                    [transactionParam],
                    new Block([new Return(new Invoke(
                        new Member(new NamedTypeReference("System.Object"), "ReferenceEquals"),
                        new Invoke(new Member(
                            new NamedTypeReference("Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions"),
                            "GetDbConnection"),
                            new Member(new ThisReference(), "Database")),
                        connection))])));
            }
            methods.Add(IdentitySaveMethod("SaveChanges", isAsync: false));
            methods.Add(IdentitySaveMethod("SaveChangesAsync", isAsync: true));
        }
        else {
            contextBase = new NamedTypeReference("PolyDbContext", "Poly.Runtime");
            ctorBody = trackedMethod is null ? null : SubscribeTrackedHandler();
        }
        var contextType = new TypeDefinitionNode(
            _contextName,
            BaseType: contextBase,
            Constructors: [
                new ConstructorDefinitionNode(
                    Parameters: [optionsParam],
                    Body: ctorBody
                ) {
                    BaseConstructorInvocation = new BaseConstructorInvocationNode(baseOptions)
                }
            ],
            Properties: props,
            Methods: methods,
            Fields: fields.Count > 0 ? fields : null,
            Interfaces: interfaces,
            AccessModifier: Poly.DomainModeling.Lowering.DomainAccess.ForInfrastructure(
                _domain, _entities.Select(e => e.Name))
        );

        var types = new List<TypeDefinitionNode>();
        if (_usesIdentity) {
            var userPrincipal = new Parameter("principal", new NamedTypeReference("Principal", "Poly.Runtime"));
            types.Add(new TypeDefinitionNode(
                "ApplicationUser",
                BaseType: new NamedTypeReference("IdentityUser", "Microsoft.AspNetCore.Identity"),
                Constructors: [
                    new ConstructorDefinitionNode(),
                    new ConstructorDefinitionNode(
                        Parameters: [userPrincipal],
                        Body: new Block([
                            new Assignment(new Member(new ThisReference(), "Id"), new Member(new Variable("principal"), "Id")),
                            new Assignment(new Member(new ThisReference(), "UserName"), new Member(new Variable("principal"), "Id")),
                            new Assignment(new Member(new ThisReference(), "NormalizedUserName"),
                                new Invoke(new Member(new Member(new Variable("principal"), "Id"), "ToUpperInvariant"))),
                        ]))
                ],
                AccessModifier: AccessModifier.Public) { IsSealed = true });
        }
        types.Insert(0, contextType);
        var unit = new CompilationUnitNode(
            Usings: usings,
            Namespace: @namespace,
            Types: types,
            TopLevelStatements: null
        );

        return unit;
    }

    // ── Helpers ────────────────────────────────────────────────

    private MethodDefinitionNode IdentitySaveMethod(string name, bool isAsync) {
        var accept = new Parameter("acceptAllChangesOnSuccess", TypeReference.To(typeof(bool)));
        var parameters = new List<Parameter> { accept };
        if (isAsync)
            parameters.Add(new Parameter("cancellationToken", new NamedTypeReference("CancellationToken"), new Default()));
        var autoDetect = new Variable("autoDetect");
        var before = new Invoke(
            new Member(new NamedTypeReference("PolyDbContextRuntime", "Poly.Runtime"), "BeforeSave"),
            new ThisReference(), new Variable("_versionPropertyName"));
        Node invoke = isAsync
            ? new Invoke(new Member(new BaseConstructorInvocationNode([]), name),
                new Variable("acceptAllChangesOnSuccess"), new Variable("cancellationToken"))
            : new Invoke(new Member(new BaseConstructorInvocationNode([]), name),
                new Variable("acceptAllChangesOnSuccess"));
        if (isAsync)
            invoke = new Invoke(new Member(invoke, "ConfigureAwait"), new Constant(false));
        Node saveExpr = isAsync ? new Await(invoke) : invoke;
        var body = new Block([
            new Assignment(autoDetect, before),
            new TryCatchFinally(
                new Block([new Return(saveExpr)]),
                FinallyBlock: new Block([new Assignment(
                    new Member(new Member(new ThisReference(), "ChangeTracker"), "AutoDetectChangesEnabled"),
                    autoDetect)]))
        ], [autoDetect]);
        return new MethodDefinitionNode(
            name,
            isAsync ? new NamedTypeReference("Task", TypeArguments: [TypeReference.To(typeof(int))]) : TypeReference.To(typeof(int)),
            parameters,
            body,
            IsAsync: isAsync,
            IsOverride: true);
    }

    private MethodDefinitionNode BuildCanJoinSharedTransactionMethod(string vendor, bool isOverride = true) {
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
            IsOverride: isOverride,
            AccessModifier: AccessModifier.Public);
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
