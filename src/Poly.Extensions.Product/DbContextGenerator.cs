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
    private readonly IReadOnlyList<Entity> _subscribers;
    private readonly Dictionary<string, List<Entity>> _watchersByTarget;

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
        _subscribers = _entities
            .Where(entity => SubscriptionsOf(entity).Any(s => TargetEntityOf(entity, s) is not null))
            .ToList();
        _watchersByTarget = new Dictionary<string, List<Entity>>(StringComparer.Ordinal);
        foreach (var subscriber in _subscribers) {
            foreach (var subscription in SubscriptionsOf(subscriber)) {
                if (TargetEntityOf(subscriber, subscription) is not { } target)
                    continue;
                if (!_watchersByTarget.TryGetValue(target.Name, out var watchers))
                    _watchersByTarget[target.Name] = watchers = [];
                if (!watchers.Any(w => string.Equals(w.Name, subscriber.Name, StringComparison.Ordinal)))
                    watchers.Add(subscriber);
            }
        }
    }

    private static IEnumerable<StageSubscription> SubscriptionsOf(Entity entity) =>
        entity.Subscriptions.Concat(entity.Stages.SelectMany(stage => stage.Subscriptions));

    private Entity? TargetEntityOf(Entity subscriber, StageSubscription subscription) {
        var navigation = subscriber.Navigations.FirstOrDefault(n =>
            string.Equals(n.Name, subscription.RelationshipName, StringComparison.Ordinal));
        return navigation is null
            ? null
            : _entities.FirstOrDefault(e => string.Equals(e.Name, navigation.Target.TypeName, StringComparison.Ordinal));
    }

    /// <summary>Generates the complete DbContext C# source via IR.</summary>
    public string Generate(string? @namespace = null) =>
        new CSharpWriter().Write(GenerateCompilationUnit(@namespace));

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

        var methods = new List<MethodDefinitionNode> {
            onModelCreatingMethod,
            BumpVersionsMethod(),
            BumpVersionsCoreMethod(),
            SaveChangesMethod(),
            SaveChangesAsyncMethod(),
        };
        var trackedMethod = TrackedSubscriptionsMethod();
        if (trackedMethod is not null)
            methods.Add(trackedMethod);
        List<FieldDefinitionNode>? fields = null;
        List<Node>? interfaces = null;
        var usings = new List<string> { "Microsoft.EntityFrameworkCore" };
        // A DateTime column's UTC converter names DateTimeKind, which no other emitted member needs (#937).
        if (_entities.Any(e => _storageLookup.TryGetValue(e.Name, out var store)
                && store.Columns.Any(c => string.Equals(c.ClrTypeName, "DateTime", StringComparison.Ordinal))))
            usings.Add("System");
        if (_implementsStoragePort) {
            usings.Add("System.Collections.Generic");
            usings.Add("System.Linq");
            fields = [PendingKeysField()];
            methods.Add(ExistsMethod());
            methods.Add(TryReserveMethod());
            methods.Add(RecordMethod());
            methods.Add(ReleaseMethod());
            interfaces = [new NamedTypeReference("IStoragePort", "Poly.Runtime")];
        }

        var contextType = new TypeDefinitionNode(
            _contextName,
            BaseType: new TypeReference("DbContext"),
            Constructors: [
                new ConstructorDefinitionNode(
                    Parameters: [optionsParam],
                    Body: trackedMethod is null ? null : SubscribeTrackedMethod()
                ) {
                    BaseConstructorInvocation = new BaseConstructorInvocationNode(
                        [new Parameter("options")]
                    )
                }
            ],
            Properties: props,
            Methods: methods,
            Fields: fields,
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
    /// <c>BumpVersions(entity)</c>: the optimistic-concurrency step for the HTTP route's own entity, called before
    /// <c>SaveChanges</c> so two actions on one aggregate serialise on that row even when the action changed none of
    /// its columns. A modified row is bumped too, as the save override would; the value is always
    /// <c>OriginalValue + 1</c>, so a second call or the save override that follows is idempotent. A row that lost the
    /// race updates nothing and EF raises <c>DbUpdateConcurrencyException</c>, which the route answers as 409.
    /// </summary>
    private MethodDefinitionNode BumpVersionsMethod() {
        var entityParam = new Parameter("entity", TypeReference.To(typeof(object)));
        return new MethodDefinitionNode(
            "BumpVersions",
            new TypeReference("void"),
            Parameters: [entityParam],
            Body: new Block([
                new Invoke(new Member(new ThisReference(), "BumpVersionsCore"), new Parameter("entity")),
            ]),
            AccessModifier: AccessModifier.Public);
    }

    /// <summary>
    /// <c>BumpVersionsCore(entity)</c>: the shared version bump. It detects changes first, because a snapshot-tracked
    /// property the action wrote is still reported <c>Unchanged</c> until then. Every modified row's token is set to
    /// <c>(long)OriginalValue + 1</c>, so calling it twice before a save leaves the same value and a sequential save
    /// refreshes <c>OriginalValue</c>. A non-null <paramref name="entity"/> also bumps that route entity while it is
    /// <c>Unchanged</c>. Added rows keep their initial 0 and deleted rows are never bumped.
    /// </summary>
    private MethodDefinitionNode BumpVersionsCoreMethod() {
        var entryParam = new Parameter("entry");
        var entityParam = new Parameter("entity",
            new OptionalTypeReference(TypeReference.To(typeof(object))));

        // entry.Property("Version") is the non-generic PropertyEntry (ChangeTracker.Entries() hands out the
        // non-generic EntityEntry), and its value is boxed: a read is an unboxing cast back to long. Built per use,
        // so the writer never sees one node in two positions.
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
        var routeEntityUnchanged = new Poly.AbstractSyntax.Nodes.And(
            new Equal(new Member(entryParam, "Entity"), new Parameter("entity")),
            new Equal(new Member(entryParam, "State"), new Member(new TypeReference("EntityState"), "Unchanged")));
        var bumpThisRow = new Poly.AbstractSyntax.Nodes.Or(
            new Equal(new Member(entryParam, "State"), new Member(new TypeReference("EntityState"), "Modified")),
            routeEntityUnchanged);

        return new MethodDefinitionNode(
            "BumpVersionsCore",
            new TypeReference("void"),
            Parameters: [entityParam],
            Body: new Block([
                new Invoke(new Member(new Member(new ThisReference(), "ChangeTracker"), "DetectChanges")),
                new ForEachLoop(
                    new Variable("entry"),
                    new Invoke(new Member(new Member(new ThisReference(), "ChangeTracker"), "Entries")),
                    new Block([
                        new IfStatement(noToken, new Block(new ContinueStatement())),
                        new IfStatement(bumpThisRow, new Block(bump)),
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
        return new MethodDefinitionNode(
            "SaveChanges",
            TypeReference.To(typeof(int)),
            Parameters: [acceptParam],
            Body: new Block([
                new Invoke(new Member(new ThisReference(), "BumpVersionsCore"), new Constant(null!)),
                new Return(new Invoke(
                    new Member(new BaseConstructorInvocationNode([]), "SaveChanges"),
                    new Parameter("acceptAllChangesOnSuccess"))),
            ]),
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
            new NamedTypeReference("System.Threading.CancellationToken"),
            new Default());
        return new MethodDefinitionNode(
            "SaveChangesAsync",
            new NamedTypeReference("System.Threading.Tasks.Task",
                TypeArguments: [TypeReference.To(typeof(int))]),
            Parameters: [acceptParam, cancellationParam],
            Body: new Block([
                new Invoke(new Member(new ThisReference(), "BumpVersionsCore"), new Constant(null!)),
                new Return(new Invoke(
                    new Member(new BaseConstructorInvocationNode([]), "SaveChangesAsync"),
                    new Parameter("acceptAllChangesOnSuccess"),
                    new Parameter("cancellationToken"))),
            ]),
            IsOverride: true);
    }

    /// <summary>
    /// Subscribes the context to <c>ChangeTracker.Tracked</c> from its constructor.
    /// </summary>
    private static Node SubscribeTrackedMethod() {
        return new Block([
            new Assignment(
                new Member(new Member(new ThisReference(), "ChangeTracker"), "Tracked"),
                new Member(new ThisReference(), "OnEntityTracked")) {
                IsCompound = true,
            },
        ]);
    }

    /// <summary>
    /// <c>OnEntityTracked</c>: calls a subscriber entity's <c>InitializeSubscriptions</c> once EF has fixed up its
    /// navigations, and re-initializes tracked subscribers of every entity type they watch when a target is tracked.
    /// Register methods dedupe by reference, so repeated tracking or a host's own restoration never duplicates a
    /// handler.
    /// </summary>
    private MethodDefinitionNode? TrackedSubscriptionsMethod() {
        if (_subscribers.Count == 0)
            return null;
        var statements = new List<Node>();
        var trackedTypes = _entities
            .Where(entity => _subscribers.Any(s => string.Equals(s.Name, entity.Name, StringComparison.Ordinal))
                || _watchersByTarget.ContainsKey(entity.Name))
            .ToList();
        var index = 0;
        var e = new Variable("e");
        foreach (var tracked in trackedTypes) {
            var isSubscriber = _subscribers.Any(s => string.Equals(s.Name, tracked.Name, StringComparison.Ordinal));
            var watchers = _watchersByTarget.TryGetValue(tracked.Name, out var watching) ? watching : [];
            var selfWatched = watchers.Any(w => string.Equals(w.Name, tracked.Name, StringComparison.Ordinal));
            var branch = new List<Node>();
            string? trackedVariable = null;
            if (isSubscriber && !selfWatched) {
                trackedVariable = $"__tracked{index}";
                branch.Add(new Invoke(new Member(new Variable(trackedVariable), "InitializeSubscriptions")));
            }
            if (isSubscriber && selfWatched)
                branch.Add(InitializeTracked(tracked.Name));
            foreach (var watcher in watchers.Where(w =>
                !string.Equals(w.Name, tracked.Name, StringComparison.Ordinal)))
                branch.Add(InitializeTracked(watcher.Name));
            var condition = new TypeIs(
                new Member(new Member(e, "Entry"), "Entity"),
                new TypeReference(tracked.Name)) {
                VariableName = trackedVariable,
            };
            statements.Add(new IfStatement(condition, new Block(branch)));
            index++;
        }
        if (statements.Count == 0)
            return null;
        return new MethodDefinitionNode(
            "OnEntityTracked",
            new TypeReference("void"),
            Parameters: [
                new Parameter("sender", new OptionalTypeReference(TypeReference.To(typeof(object)))),
                new Parameter("e", new NamedTypeReference("Microsoft.EntityFrameworkCore.ChangeTracking.EntityTrackedEventArgs")),
            ],
            Body: new Block(statements),
            AccessModifier: AccessModifier.Private);
    }

    private static Node InitializeTracked(string entityName) {
        var entry = new Variable("__entry");
        var entries = new Invoke(new Member(new Member(new ThisReference(), "ChangeTracker"), "Entries")) {
            TypeArguments = [new TypeReference(entityName)],
        };
        return new ForEachLoop(
            entry,
            entries,
            new Block([
                new Invoke(new Member(new Member(entry, "Entity"), "InitializeSubscriptions")),
            ]));
    }
}
