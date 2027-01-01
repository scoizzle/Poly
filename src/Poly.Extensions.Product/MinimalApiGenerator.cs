using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Lowering;
using Poly.Extensions.CSharp;
using Poly.Extensions.Storage;
using Poly.Interpretation;
namespace Poly.Extensions.Product;

/// <summary>
/// Generates an ASP.NET Minimal API Program.cs from a <see cref="Domain"/>.
///
/// Consumes AggregateModel / StorageModel / BehaviorModel from infrastructure
/// analysis for root detection, parent routing, keys, and action shapes.
/// </summary>
public sealed partial class MinimalApiGenerator {
    private readonly Domain _domain;
    private readonly List<Entity> _entities;
    private readonly string _domainName;
    private readonly StorageModel _storageModel;
    private readonly IReadOnlyDictionary<string, StorageEntity> _storageLookup;
    private readonly IReadOnlyDictionary<string, BehaviorEntity> _behaviorLookup;
    private readonly IReadOnlyDictionary<string, AggregateEntity> _aggregateLookup;
    private readonly Dictionary<string, EnumType> _enumLookup;
    private readonly Dictionary<string, EntityStructureMetadata> _entityStructureLookup;
    private readonly CatalogIndex? _catalog;
    private readonly AnalysisResult _analysis;
    private readonly Lazy<IReadOnlyList<ApiRoute>> _routes;
    private CrossDomainAccessPlan? _crossDomainPlan;

    private readonly string? _vendor;
    private readonly bool _http;

    /// <summary>The first typed domain-shape refusal met while generating, or null when the host emits.</summary>
    internal ArtifactRefusal? Refusal { get; private set; }

    /// <param name="catalog">
    /// The lowered module the host reads. Without one (shape-only generation, a few tests) there is nothing to read, so an action
    /// route preloads the one-hop floor only; production always passes one (<c>MinimalApiHostArtifactContributor</c>), and a test
    /// pins that it does.
    /// </param>
    public MinimalApiGenerator(Domain domain,
        AnalysisResult analysis,
        StorageModel storageModel,
        BehaviorModel behaviorModel,
        AggregateModel aggregateModel,
        string? vendor = null,
        CatalogIndex? catalog = null)
        : this(domain, analysis, new DerivedDomainModels(storageModel, behaviorModel, aggregateModel), vendor, catalog) { }

    public MinimalApiGenerator(Domain domain,
        AnalysisResult analysis,
        DerivedDomainModels models,
        string? vendor = null,
        CatalogIndex? catalog = null) {
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(analysis);
        _analysis = analysis;
        _vendor = vendor;
        _catalog = catalog;
        _domain = domain;
        _storageModel = models.Storage;
        _http = domain.Extensions.Contains("http", StringComparer.Ordinal);
        _entities = domain.Types.OfType<Entity>()
            .Where(entity => models.Storage.Entities.Any(store => string.Equals(store.Name, entity.Name, StringComparison.Ordinal)))
            .ToList();
        _domainName = domain.Name;
        _storageLookup = models.StorageLookup;
        _behaviorLookup = models.BehaviorLookup;
        _aggregateLookup = models.AggregateLookup;
        _enumLookup = new Dictionary<string, EnumType>(DomainEnums.ByName(domain), StringComparer.Ordinal);
        _entityStructureLookup = _entities
            .Select(entity => new { entity.Name, Metadata = analysis.GetStructure(entity) })
            .Where(x => x.Metadata is not null)
            .ToDictionary(x => x.Name, x => x.Metadata!, StringComparer.Ordinal);
        _actionDtoCollisions = new Lazy<HashSet<string>>(ComputeActionDtoCollisions);
        _routes = new Lazy<IReadOnlyList<ApiRoute>>(() =>
            ApiRouteTable.Build(_domain, _analysis, models, GetActionDtoName, _catalog));
    }

    internal IReadOnlyList<ApiRoute> Routes => _routes.Value;

    private bool Exposed(Entity entity) => entity.Actor is null && (!_http || entity.Visibility == Visibility.Public);

    /// <summary>True when the domain declares any actor entity, so generated hosts wire principal auth (#1504 slice 6a).</summary>
    private bool NeedsActorAuth => _domain.Types.OfType<Entity>().Any(entity => entity.Actor is not null);

    /// <summary>True when at least one actor stores a row, so the host needs the Identity store and ApplicationUser.</summary>
    private bool UsesIdentityStore => _entities.Any(entity => entity.Actor is not null);

    private bool ActionExposed(string entityName, string actionName) {
        if (!_http)
            return true;
        var entity = _domain.Types.OfType<Entity>()
            .FirstOrDefault(candidate => string.Equals(candidate.Name, entityName, StringComparison.Ordinal));
        if (entity is null)
            return false;
        return entity.Actions.Concat(entity.Stages.SelectMany(stage => stage.Actions))
            .Any(action => string.Equals(action.Name, actionName, StringComparison.Ordinal)
                && action.Visibility == Visibility.Public);
    }

    private CrossDomainAccessPlan CrossDomainPlan =>
        _crossDomainPlan ??= _catalog?.CrossDomainPlan ?? CrossDomainAccessPlan.Create(
            _domain,
            _catalog?.AllTypes() ?? [],
            _catalog?.AsyncSubscriptionHookInterfaces ?? new HashSet<string>(StringComparer.Ordinal),
            _catalog is null
                ? Poly.DomainModeling.Compile.DomainSession.AnalyzeModule([], CSharpTypeSystem.Shared)
                : RuntimeAnalysisCache.Session(_domain).Compile(_domain, _analysis.RequireClean()).VmAnalysis);

    private bool IsAsyncEntityMethod(string entityName, string methodName) =>
        CrossDomainPlan.IsAsync(entityName, methodName);

    private bool MayMutateAcrossDomain(string entityName, string methodName) =>
        CrossDomainPlan.ActionMayMutateAcrossDomain(entityName, methodName);

    private Node CrossDomainReadScope(Node body, bool readsCache) =>
        readsCache && CrossDomainPlan.HasCrossDomainCalls
            ? new UsingStatement(
                new Invoke(new Member(
                    new NamedTypeReference("CrossDomainReadCache", "Poly.Runtime"), "BeginScope")),
                body)
            : body;

    private Node EntityInvocation(
        string entityName, string methodName, Node target, IReadOnlyList<Node> arguments, Node? ct) {
        var isAsync = IsAsyncEntityMethod(entityName, methodName);
        List<Node> callArguments = [.. arguments];
        if (isAsync && ct is not null)
            callArguments.Add(ct);
        var call = new Invoke(
            new Member(target, isAsync ? CrossDomainAccessPlan.AsyncName(methodName) : methodName),
            [.. callArguments]);
        return isAsync ? ConfiguredAwait(call) : call;
    }

    private Node AwaitIfAsync(string entityName, string methodName, Invoke call) {
        if (!IsAsyncEntityMethod(entityName, methodName))
            return call;
        var asyncName = CrossDomainAccessPlan.AsyncName(methodName);
        var renamed = call.Delegate is Member member
            ? call with { Delegate = new Member(member.Value, asyncName) }
            : call;
        return ConfiguredAwait(renamed with { Arguments = [.. renamed.Arguments, new Variable("ct")] });
    }

    private ApiRoute RouteFor(ApiRouteKind kind, Entity entity, string? action = null) =>
        Routes.FirstOrDefault(route => route.Kind == kind
            && ReferenceEquals(route.Entity, entity)
            && (action is null || string.Equals(route.ActionName, action, StringComparison.Ordinal)))
        ?? throw new InvalidOperationException(
            $"No generated route {kind} for entity '{entity.Name}'" + (action is null ? "." : $" action '{action}'."));

    /// <summary>Action DTO type name for an endpoint contract: <c>{Action}Dto</c>, or
    /// <c>{Entity}{Action}Dto</c> when the plain name collides (see
    /// <see cref="_actionDtoCollisions"/>) so Program.cs stays a single compilation unit.</summary>
    private string GetActionDtoName(Entity entity, string actionName) =>
        ApiRouteTable.ActionDtoName(_actionDtoCollisions.Value, entity, actionName);

    /// <summary>The route-ordered action handler method used by the generated HTTP endpoint.</summary>
    internal string ActionRouteMethodName(Entity entity, string actionName) {
        var taken = new HashSet<string>(StringComparer.Ordinal) { CreateHandlerMethodName(entity) };
        foreach (var candidate in GetBehaviorActions(entity)) {
            var pascal = DomainTypeMapping.ToPascalCase(candidate.Name);
            taken.Add(pascal + "Async");
            taken.Add(pascal + "ByKeyAsync");
        }
        var stem = "HttpRoute" + DomainTypeMapping.ToPascalCase(actionName);
        var name = stem + "Async";
        for (var suffix = 2; taken.Contains(name); suffix++)
            name = stem + suffix + "Async";
        return name;
    }

    private IReadOnlyList<BehaviorAction> GetBehaviorActions(Entity entity) =>
        _behaviorLookup.TryGetValue(entity.Name, out var beh) ? beh.Actions : [];

    private IReadOnlyList<Property> GetEffectiveProperties(Entity entity) =>
        DirectRelationshipFacts.GetProperties(_domain, entity, _analysis);

    private bool TryGetEffectiveProperty(Entity entity, string name, out Property property) =>
        DirectRelationshipFacts.TryGetProperty(_domain, entity, name, _analysis, out property);

    private StorageEntity GetStorageEntity(Entity entity) => _storageLookup[entity.Name];

    /// <summary>The base scalar value of an entity property read; a named-typed property unwraps its struct Value.</summary>
    internal Node PropertyValueRead(Property property, Node target) {
        var member = (Node)new Member(target, property.Name);
        if (!ConstraintRules.IsNamedStructMember(_domain, property))
            return member;
        return new Member(member, "Value");
    }

    /// <summary>
    /// EF-translatable equality for a property against a base-scalar key/parameter. A named-typed
    /// struct property compares against the value object (its converter makes the predicate
    /// provider-safe); plain scalars compare directly.
    /// </summary>
    internal Node PropertyKeyEquality(Property property, Node row, Node keyValue) {
        if (ConstraintRules.IsNamedStructMember(_domain, property))
            return new Equal(
                new Member(row, property.Name),
                new New(new NamedTypeReference(property.Type.NamedType!), [keyValue]));
        return new Equal(PropertyValueRead(property, row), keyValue);
    }

    private AggregateEntity GetAggregateEntity(Entity entity) => _aggregateLookup[entity.Name];

    private IReadOnlyList<CreateSlot> GetCreateSlots(Entity entity) {
        if (!_entityStructureLookup.TryGetValue(entity.Name, out var metadata)) {
            throw new InvalidOperationException(
                $"EntityStructureMetadata is required for the create slots of entity '{entity.Name}'.");
        }

        return metadata.CreateSlots;
    }

    /// <summary>The Required scalar create slots: a caller must supply these values.</summary>
    private IReadOnlyList<CreateSlot> GetRequiredScalarSlots(Entity entity) =>
        [.. GetCreateSlots(entity).Where(s => s is { Shape: CreateSlotShape.Scalar, Kind: CreateSlotKind.Required })];

    /// <summary>Every caller-supplied scalar create slot: Required, Defaulted and Optional. These are the create DTO's members
    /// (#588) — a Defaulted member's null takes the authored default, an Optional member's null is stored. A Generated
    /// slot is minted by Create and never travels on the transport contract.</summary>
    private IReadOnlyList<CreateSlot> GetScalarSlots(Entity entity) =>
        [.. GetCreateSlots(entity).Where(s => s is { Shape: CreateSlotShape.Scalar, Kind: not (CreateSlotKind.Generated or CreateSlotKind.ActionInitialized) })];

    private bool HasCreateDto(Entity entity) =>
        GetCreateSlots(entity).Any(static s => s is { Shape: CreateSlotShape.Scalar, Kind: not (CreateSlotKind.Generated or CreateSlotKind.ActionInitialized) })
        || GetRequiredLinkSlots(entity).Count > 0;

    /// <summary>A Required link: a Required singular-navigation create slot, which the POST body carries as the target's key.</summary>
    internal static bool IsRequiredLink(CreateSlot slot) =>
        slot is { Shape: CreateSlotShape.Reference, Kind: CreateSlotKind.Required };

    private IReadOnlyList<CreateSlot> GetRequiredLinkSlots(Entity entity) =>
        [.. GetCreateSlots(entity).Where(IsRequiredLink)];

    /// <summary>The create DTO member that carries a Required link: named as an action DTO names an entity ref.</summary>
    internal static string CreateLinkMemberName(string slotName) => DomainTypeMapping.ToPascalCase(slotName) + "Id";

    /// <summary>
    /// One argument per create slot, in slot order: a Required scalar slot comes from
    /// <paramref name="scalar"/>, a Required link from <paramref name="link"/> when given, and every other slot is
    /// <c>null</c>, which the lowered <c>Create</c> reads as "not supplied" (its default applies, or it stays unset,
    /// or a Required link answers Required). With <paramref name="passAllScalars"/>, a Defaulted or Optional scalar
    /// slot also comes from <paramref name="scalar"/>: the POST body carries it (#588).
    /// </summary>
    private Dictionary<string, Node> BuildCreateArgs(Entity entity, Func<Property, Node> scalar, Func<CreateSlot, Node>? link = null,
        bool passAllScalars = false) {
        var args = new Dictionary<string, Node>(StringComparer.Ordinal);
        foreach (var slot in GetCreateSlots(entity)) {
            if (slot.Kind is CreateSlotKind.Generated or CreateSlotKind.ActionInitialized)
                continue;
            if (link is not null && slot.Shape == CreateSlotShape.Reference) {
                args[DomainTypeMapping.ToCamelCase(slot.Name)] = link(slot);
                continue;
            }
            if (slot is not { Shape: CreateSlotShape.Scalar, Kind: CreateSlotKind.Required }
                && !(passAllScalars && slot.Shape == CreateSlotShape.Scalar)) {
                args[DomainTypeMapping.ToCamelCase(slot.Name)] = new Constant(null!);
                continue;
            }
            if (!TryGetEffectiveProperty(entity, slot.Name, out var prop))
                throw new InvalidOperationException(
                    $"Create slot '{slot.Name}' on entity '{entity.Name}' does not match a property.");
            args[DomainTypeMapping.ToCamelCase(slot.Name)] = scalar(prop);
        }
        return args;
    }

    /// <summary>
    /// Parent context for a child entity from AggregateModel.
    /// </summary>
    private (Entity Parent, string RelName, string? BackRefName)? GetAggregateParent(Entity child) {
        var agg = GetAggregateEntity(child);
        if (agg.IsRoot || agg.AggregateParentName is null || agg.ParentRelationshipName is null)
            return null;
        var parent = _entities.FirstOrDefault(e =>
            string.Equals(e.Name, agg.AggregateParentName, StringComparison.Ordinal));
        if (parent is null) return null;
        return (parent, agg.ParentRelationshipName, agg.BackReferencePropertyName);
    }

    /// <summary>
    /// Renders each generated host file separately (Program.cs, then its DTO file and standalone
    /// access file when present) via Syntax IR. They are separate compilation units, never one file.
    /// </summary>
    public IReadOnlyList<string> GenerateHostFiles(string dbContextName) {
        var units = GenerateHostUnits(dbContextName);
        var writer = new CSharpWriter(
            DomainSessionEmitExtensions.MemberNameMap(_domain), CSharpEmit.CSharpNamespace(_domain),
            CSharpEmit.DomainTypeNames(_domain));
        var files = new List<string> { writer.Write(units.Program) };
        if (units.Dtos.Types.Count > 0)
            files.Add(writer.Write(units.Dtos));
        if (units.HostAccess.Types.Count > 0)
            files.Add(writer.Write(units.HostAccess));
        if (units.Projections.Types.Count > 0)
            files.Add(writer.Write(units.Projections));
        return files;
    }

    private readonly string BuilderVar = "builder";
    private readonly string AppVar = "app";

    /// <summary>The catalogs' cultures, the first catalog's locale first (the default request culture).</summary>
    private IReadOnlyList<string> CatalogCultures() {
        var cultures = new List<string>();
        foreach (var catalog in _domain.MessageCatalogs) {
            foreach (var culture in catalog.Cultures.Prepend(catalog.Locale)) {
                if (!cultures.Contains(culture, StringComparer.OrdinalIgnoreCase))
                    cultures.Add(culture);
            }
        }
        return cultures;
    }

    private static Node ConfiguredAwait(Node awaitable) =>
        new Await(new Invoke(new Member(awaitable, "ConfigureAwait"), new Constant(false)));

    private static Assignment Init(string name, Node value) =>
        new(new Variable(name), value);

    private static Block Stmts(IEnumerable<Node> nodes) {
        var list = nodes as IList<Node> ?? nodes.ToList();
        var locals = new List<Node>();
        var seen = new HashSet<Variable>(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        foreach (var n in list) {
            if (n is Assignment { Destination: Variable v } && seen.Add(v))
                locals.Add(v);
        }
        return new Block(list, locals);
    }


    /// <summary>Action DTO member: PascalCase, like an entity DTO. An entity ref is the id string.</summary>
    internal static string ActionDtoPropertyName(BehaviorParameter param) =>
        param.IsEntityRef ? DomainTypeMapping.ToPascalCase(param.Name) + "Id" : DomainTypeMapping.ToPascalCase(param.Name);

    /// <summary>
    /// When parent and child share a key token (both shadow <c>id</c>), the child
    /// route/param becomes <c>{entity}{Key}</c> so ASP.NET does not see two <c>{id}</c>.
    /// </summary>
    internal static string DistinctChildKeyParam(string parentKey, string childKey, string childEntityName) {
        if (!string.Equals(parentKey, childKey, StringComparison.OrdinalIgnoreCase))
            return childKey;
        return DomainTypeMapping.ToCamelCase(childEntityName) + DomainTypeMapping.ToPascalCase(childKey);
    }

    private static bool IsCollectionNavigation(StorageEntity parentStore, string pascalRel) =>
        parentStore.CollectionNavigations.Any(n =>
            string.Equals(n.PropertyName, pascalRel, StringComparison.Ordinal));
    /// <summary>Host top-level statements synthesize global <c>Program</c>, and the host's
    /// <c>using &lt;ns&gt;;</c> does not outrank a namespace named like a domain type, so such an
    /// entity is spelled <c>&lt;ns&gt;.&lt;name&gt;</c> (<see cref="CSharpEmit.QualifyForHost"/>).</summary>
    private string VisibleType(string typeName) => CSharpEmit.QualifyForHost(_domain, typeName);

    private string GetClrTypeName(string domainType) =>
        VisibleType(StorageTypeName(domainType));

    /// <summary>
    /// The spelling of a type inside the domain-namespaced DTO file: own domain types need no
    /// host-style namespace qualifier, which would bind to a same-named entity inside the
    /// namespace (for example a domain <c>Library</c> with an entity <c>Library</c>).
    /// </summary>
    private string DtoTypeName(string typeName) {
        var qualified = VisibleType(typeName);
        var prefix = CSharpEmit.CSharpNamespace(_domain) + ".";
        return qualified.StartsWith(prefix, StringComparison.Ordinal)
            ? qualified[prefix.Length..]
            : qualified;
    }

    private string GetDtoClrTypeName(string domainType) =>
        DtoTypeName(StorageTypeName(domainType));

    // Storage's registry owns the CLR spelling (target spelling or the no-target host fallback),
    // so generated host DTOs agree with the storage model's columns in every session.
    private string StorageTypeName(string domainType) =>
        RuntimeAnalysisCache.Session(_domain).StorageTypeMaps.ToClrTypeName(domainType);

    /// <summary>Generates the Minimal API Program.cs as a Syntax IR compilation unit; throws on a domain-shape refusal.</summary>
    public CompilationUnitNode GenerateCompilationUnit(string dbContextName) =>
        GenerateHostUnits(dbContextName).Program;

    /// <summary>Generates both host units: Program.cs top-level statements and the domain-namespaced DTO file.</summary>
    internal MinimalApiHostUnits GenerateHostUnits(string dbContextName) {
        var units = TryGenerateHostUnits(dbContextName);
        if (Refusal is { } refusal)
            throw new InvalidOperationException(refusal.Message);
        return units;
    }

    /// <summary>
    /// Builds the host units and records any domain-shape refusal on <see cref="Refusal"/>; the
    /// contributor observes the typed refusal and emits none of the partial unit.
    /// </summary>
    internal MinimalApiHostUnits TryGenerateHostUnits(string dbContextName) {
        var dtoTypes = new List<TypeDefinitionNode>();
        var topLevelStatements = new List<Node>();
        var standalonePorts = BuildStandaloneAccessPorts();
        if (_catalog is not null) {
            foreach (var entity in _entities) {
                var actions = GetBehaviorActions(entity)
                    .GroupBy(action => action.Name, StringComparer.Ordinal)
                    .Select(RepresentativeAction)
                    .ToList();
                _ = ContractDependenciesOf(entity, actions);
                if (Refusal is not null)
                    return new MinimalApiHostUnits(
                        new CompilationUnitNode([], null, [], null),
                        new CompilationUnitNode([], CSharpEmit.CSharpNamespace(_domain), [], null),
                        new CompilationUnitNode([], CSharpEmit.CSharpNamespace(_domain), [], null),
                        new CompilationUnitNode([], CSharpEmit.CSharpNamespace(_domain), [], null));
            }
        }

        // ── Builder setup (Issue 9: CreateBuilder(args) not args.Clone) ──
        topLevelStatements.Add(Init(BuilderVar,
            new Invoke(new Member(new TypeReference("WebApplication"), "CreateBuilder"),
                new Variable("args"))));

        // ── JSON config ──
        var optionsParam = new Parameter("options");
        topLevelStatements.Add(new Invoke(
            new Member(
                new Member(new TypeReference(BuilderVar), "Services"),
                "ConfigureHttpJsonOptions"),
            new Lambda([optionsParam], new Block(
                new Assignment(
                    new Member(new Member(optionsParam, "SerializerOptions"), "ReferenceHandler"),
                    new Member(new TypeReference("ReferenceHandler"), "IgnoreCycles")),
                new Invoke(
                    new Member(
                        new Member(new Member(optionsParam, "SerializerOptions"), "Converters"),
                        "Add"),
                    new New(new TypeReference("JsonStringEnumConverter")))))));

        // ── EF Core provider (pack-driven; InMemory fallback for generic) ──
        var dbOptionsParam = new Parameter("options");
        topLevelStatements.Add(new Invoke(
            new Member(
                new Member(new TypeReference(BuilderVar), "Services"),
                "AddDbContext"),
            new Lambda([dbOptionsParam],
                BuildProviderRegistration(dbOptionsParam))) {
            TypeArguments = [new TypeReference(dbContextName)]
        });

        // A route that carries the storage port names IStoragePort, not the
        // context. The generated context implements the port, so register it
        // as the scoped implementation.
        if (_catalog?.RequiresStoragePort == true) {
            topLevelStatements.Add(new Invoke(
                new Member(
                    new Member(new TypeReference(BuilderVar), "Services"),
                    "AddScoped")) {
                TypeArguments = [
                    new NamedTypeReference("IStoragePort", "Poly.Runtime"),
                    new TypeReference(dbContextName)
                ]
            });
        }

        // Standalone host composition: a sibling domain's database is absent, so required
        // cross-domain access ports get an explicit MissingHandler answer instead of null.
        foreach (var port in standalonePorts) {
            topLevelStatements.Add(new Invoke(
                new Member(
                    new Member(new TypeReference(BuilderVar), "Services"),
                    "AddScoped")) {
                TypeArguments = [new NamedTypeReference(port.InterfaceName), new NamedTypeReference(port.UnavailableTypeName)]
            });
        }

        // Generated per-aggregate action/query services are the host's entry points.
        foreach (var handlerType in HandlerTypeNames()) {
            topLevelStatements.Add(new Invoke(
                new Member(
                    new Member(new TypeReference(BuilderVar), "Services"),
                    "AddScoped")) {
                TypeArguments = [new TypeReference(handlerType)]
            });
        }

        if (NeedsActorAuth)
            AppendAuthenticationStatements(topLevelStatements);

        // ── Build + seed ──
        topLevelStatements.Add(Init(AppVar,
            new Invoke(new Member(new TypeReference(BuilderVar), "Build"))));

        var dbVar = new Variable("db");
        var scopeBody = new List<Node> {
            new Assignment(dbVar,
                new Invoke(
                    new Member(
                        new Member(new Variable("scope"), "ServiceProvider"),
                        "GetRequiredService")) {
                    TypeArguments = [new TypeReference(dbContextName)]
                })
        };
        var scopeVariables = new List<Variable> { dbVar };
        if (string.Equals(_vendor, "sqlite", StringComparison.Ordinal)) {
            var schemaId = SchemaId();
            var createdVar = new Variable("created");
            topLevelStatements.Add(Init("schemaId", new Constant(schemaId)));
            scopeBody.AddRange(BuildSqliteSchemaCheck(dbVar, createdVar, schemaId));
            scopeVariables.Add(createdVar);
        }
        else {
            // #591: every other provider creates its schema before the seed reads a table. The generated
            // program emits no migration, so EnsureCreated is the only schema creation it has; seeding
            // first made a fresh database fail on the missing table instead of creating it.
            scopeBody.Add(new Await(new Invoke(
                new Member(new Member(dbVar, "Database"), "EnsureCreatedAsync"))));
        }
        // #595: seeding writes placeholder rows into whatever database the host points at,
        // so it runs only when the operator asks for it ("SeedDemoData": true).
        scopeBody.Add(new IfStatement(
            new Invoke(
                new Member(new Member(new TypeReference(BuilderVar), "Configuration"), "GetValue"),
                new Constant("SeedDemoData")) {
                TypeArguments = [TypeReference.To(typeof(bool))]
            },
            new Block(new Await(new Invoke(new Variable("SeedAsync"), new Variable("db"))))));
        topLevelStatements.Add(new UsingStatement(
            Init("scope",
                new Invoke(new Member(
                    new Member(new TypeReference(AppVar), "Services"),
                    "CreateScope"))),
            new Block(scopeBody, [.. scopeVariables])));

        // #1982: a request's Accept-Language picks the failure-message culture among the catalogs' cultures.
        if (CatalogCultures() is { Count: > 0 } cultures) {
            var supported = cultures.Select(static culture => (Node)new Constant(culture)).ToArray();
            Node options = new New(new TypeReference("Microsoft.AspNetCore.Builder.RequestLocalizationOptions"));
            options = new Invoke(new Member(options, "SetDefaultCulture"), new Constant(cultures[0]));
            options = new Invoke(new Member(options, "AddSupportedCultures"), supported);
            options = new Invoke(new Member(options, "AddSupportedUICultures"), supported);
            topLevelStatements.Add(new Invoke(new Member(new TypeReference(AppVar), "UseRequestLocalization"), options));
        }

        if (NeedsActorAuth) {
            topLevelStatements.Add(new Invoke(new Member(new TypeReference(AppVar), "UseAuthentication")));
            topLevelStatements.Add(new Invoke(new Member(new TypeReference(AppVar), "UseAuthorization")));
        }

        // ── Endpoints ──
        foreach (var entity in _entities.Where(e => GetStorageEntity(e).IsRoot && Exposed(e))) {
            AppendEndpointStatements(topLevelStatements, entity, dbContextName);
            if (Refusal is not null)
                break;
        }

        // Child list endpoints (S4)
        if (Refusal is null) {
            foreach (var entity in _entities.Where(e => !GetStorageEntity(e).IsRoot && Exposed(e))) {
                var parentCtx = GetAggregateParent(entity);
                if (parentCtx is null) continue;
                if (!Exposed(parentCtx.Value.Parent))
                    continue;
                var ctx = parentCtx.Value;
                AppendChildEndpointStatements(topLevelStatements, entity, ctx.Parent, ctx.RelName, ctx.BackRefName, dbContextName);
            }
        }

        // Action endpoints (S4)
        if (Refusal is null) {
            foreach (var entity in _entities.Where(Exposed)) {
                AppendActionEndpointStatements(topLevelStatements, entity, dbContextName);
                if (Refusal is not null)
                    break;
            }
        }

        // ── SeedAsync local function followed by DTOs ──
        if (_entities.Any(Exposed))
            AppendProblemMethodStatements(topLevelStatements);
        AppendSeedMethodStatements(topLevelStatements, dbContextName);

        // ── DTOs ──
        _emittedDtoNames.Clear();
        BuildReadDtoTypes(dtoTypes);
        foreach (var entity in _entities.Where(Exposed))
            BuildDtoTypes(dtoTypes, entity);
        // Action DTOs
        foreach (var entity in _entities.Where(Exposed))
            BuildActionDtoTypes(dtoTypes, entity);
        foreach (var dto in dtoTypes) {
            var domainType = _domain.Types.FirstOrDefault(type =>
                type is not Poly.DomainModeling.Ontology.PrimitiveType
                && string.Equals(type.Name, dto.Name, StringComparison.Ordinal));
            if (domainType is null)
                continue;
            Refusal = new ArtifactRefusal(
                $"Generated HTTP DTO '{dto.Name}' would collide with domain type '{domainType.Name}' in namespace '{CSharpEmit.CSharpNamespace(_domain)}'. "
                + "Rename the domain type or the entity/action that produces this DTO.",
                DomainElementPath.Resolve(_domain, domainType),
                domainType.Location ?? _domain.Location);
            return new MinimalApiHostUnits(
                new CompilationUnitNode([], null, [], null),
                new CompilationUnitNode([], CSharpEmit.CSharpNamespace(_domain), [], null),
                new CompilationUnitNode([], CSharpEmit.CSharpNamespace(_domain), [], null),
                new CompilationUnitNode([], CSharpEmit.CSharpNamespace(_domain), [], null));
        }

        // ── app.Run() ──
        topLevelStatements.Add(new Invoke(new Member(new TypeReference(AppVar), "Run")));

        List<string> programUsings = [
            "System", "System.Linq", "System.Text.Json", "System.Text.Json.Serialization",
            "Microsoft.AspNetCore.Builder", "Microsoft.AspNetCore.Http", "Microsoft.EntityFrameworkCore",
            "Microsoft.Extensions.Configuration", "Microsoft.Extensions.DependencyInjection", "Microsoft.Extensions.Logging",
            CSharpEmit.CSharpNamespace(_domain)];
        if (NeedsActorAuth) {
            programUsings.Add("System.Security.Claims");
            programUsings.Add("Microsoft.AspNetCore.Authentication.JwtBearer");
        }
        var program = new CompilationUnitNode(
            Usings: programUsings,
            Namespace: null,
            Types: [],
            TopLevelStatements: topLevelStatements
        );
        var dtoUsesAnnotations = dtoTypes.Any(type =>
            type.Properties?.Any(property => property.Attributes is { Count: > 0 }) == true);
        var dtos = new CompilationUnitNode(
            Usings: dtoUsesAnnotations ? ["System.ComponentModel.DataAnnotations"] : [],
            Namespace: CSharpEmit.CSharpNamespace(_domain),
            Types: dtoTypes,
            TopLevelStatements: null);

        var hostAccess = new CompilationUnitNode(
            Usings: [],
            Namespace: CSharpEmit.CSharpNamespace(_domain),
            Types: standalonePorts.Select(port => port.Type).ToList(),
            TopLevelStatements: null);

        var projections = BuildReadDtoProjectionsUnit();
        return new MinimalApiHostUnits(program, dtos, hostAccess, projections, GenerateAuthorizationSource());
    }

    /// <summary>
    /// Registers the slice 5 authorization policies/handlers and the generated JwtBearer scheme
    /// driven by deploy configuration (<c>Authentication:JwtBearer:*</c>, environment-safe). No
    /// secrets are stored or generated (#1504 D6/slice 6a).
    /// </summary>
    private void AppendAuthenticationStatements(List<Node> statements) {
        statements.Add(new Invoke(
            new Member(
                new Member(new TypeReference(BuilderVar), "Services"),
                "AddActorAuthorization")));
        statements.Add(new Invoke(
            new Member(new Member(new TypeReference(BuilderVar), "Services"), "AddSingleton")) {
            TypeArguments = [
                new NamedTypeReference("IPolyPrincipalMapper", CSharpEmit.CSharpNamespace(_domain)),
                new NamedTypeReference("DefaultPolyPrincipalMapper", CSharpEmit.CSharpNamespace(_domain)),
            ]
        });
        var options = new Parameter("options");
        var config = new Member(new TypeReference(BuilderVar), "Configuration");
        Node Config(string key) => new IndexAccess(config, new Constant($"Authentication:JwtBearer:{key}"));
        var optionsBody = new Block([
            new Assignment(new Member(options, "Authority"), Config("Authority")),
            new Assignment(new Member(options, "Audience"), Config("Audience")),
            new Assignment(new Member(new Member(options, "TokenValidationParameters"), "ValidIssuer"), Config("Issuer")),
            new Assignment(new Member(options, "RequireHttpsMetadata"), new Poly.AbstractSyntax.Nodes.Not(new Invoke(
                new Member(new TypeReference("string"), "Equals"),
                [Config("RequireHttpsMetadata"), new Constant("false"),
                 new Member(new NamedTypeReference("StringComparison"), "OrdinalIgnoreCase")]))),
        ]);
        var authentication = new Invoke(
            new Member(
                new Member(new TypeReference(BuilderVar), "Services"),
                "AddAuthentication"),
            new Member(new NamedTypeReference("JwtBearerDefaults"), "AuthenticationScheme"));
        statements.Add(new Invoke(
            new Member(authentication, "AddJwtBearer"),
            new Lambda([options], optionsBody)));
    }

    /// <summary>
    /// Builds the positional arguments for a static <c>Create</c> call, one per create
    /// slot in slot order. A contributed dependency sits where the lowered signature
    /// puts it, so it is woven into the slot arguments rather than appended.
    /// </summary>
    private List<Node> BuildCreateCallArgs(Entity entity, Func<Property, Node> scalar, Func<CreateSlot, Node>? link = null,
        bool passAllScalars = false, IReadOnlyDictionary<string, ContractDependency>? dependencies = null) {
        var declared = BuildCreateArgs(entity, scalar, link, passAllScalars);
        var slotsByName = GetCreateSlots(entity)
            .GroupBy(slot => DomainTypeMapping.ToCamelCase(slot.Name), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var method = ModuleMethod(entity, "Create");
        var needsModule = RuntimeAnalysisCache.Session(_domain).ConstraintCompilers.Count > 0
            || (method?.Parameters is { Count: > 0 } candidateParameters
                && candidateParameters.Any(parameter =>
                    ContractInterfaceName(parameter.TypeReference) is { } interfaceName
                    && IsContractInterface(interfaceName)));
        if (!needsModule || method?.Parameters is not { Count: > 0 } parameters)
            return [.. declared.Values];

        var result = new List<Node>(parameters.Count);
        foreach (var parameter in parameters) {
            if (declared.TryGetValue(parameter.Name, out var argument)) {
                var slotKnown = slotsByName.TryGetValue(parameter.Name, out var slot);
                var requiredValueSlot = slotKnown && IsRequiredValueTypeCreateSlot(slot!);
                if (requiredValueSlot) {
                    // M7: the lowered Create parameter is non-nullable T while every DTO member is T?;
                    // the host has already returned Required for a null member, so pass its .Value.
                    if (argument is Member { Value: Variable { Name: "dto" } })
                        argument = new Member(argument, "Value");
                }
                else if (argument is not NullForgiving and not Constant
                         && slotKnown
                         && slot!.Shape is not (CreateSlotShape.Collection or CreateSlotShape.Reference)
                         && !IsScalarValueTypeSlot(slot)) {
                    argument = new NullForgiving(argument);
                }
                result.Add(argument);
                continue;
            }
            if (string.Equals(parameter.Name, "db", StringComparison.Ordinal)) {
                result.Add(new Variable("db"));
                continue;
            }
            if (ContractInterfaceName(parameter.TypeReference) is { } interfaceName
                && IsContractInterface(interfaceName)
                && dependencies is not null
                && dependencies.TryGetValue(interfaceName, out var dependency)) {
                result.Add(new Variable(dependency.FieldName));
                continue;
            }
            throw new InvalidOperationException(
                $"Create on '{entity.Name}' requires contributed parameter '{parameter.Name}', "
                + "which the host cannot supply.");
        }
        return result;
    }

    private bool IsRequiredValueTypeCreateSlot(CreateSlot slot) =>
        slot.Kind == CreateSlotKind.Required && IsScalarValueTypeSlot(slot);

    /// <summary>True when the slot is a CLR value type (number, boolean, temporal, decimal, Guid, enum),
    /// not a reference scalar (Text string / Binary byte[]), an entity link or a collection.</summary>
    private bool IsScalarValueTypeSlot(CreateSlot slot) {
        if (slot.Shape != CreateSlotShape.Scalar)
            return false;
        var clr = GetClrTypeName(slot.Type.TypeName);
        return clr is not ("string" or "byte[]");
    }

    private MethodDefinitionNode? ModuleMethod(Entity entity, string methodName) {
        // The host contributor supplies the lowered catalog. Direct callers
        // without one get the un-contributed shape rather than a false failure.
        if (_catalog is null)
            return null;
        return _catalog.Method(entity.Name, methodName);
    }

    /// <summary>The failure's typed kind picks the status; the body is ProblemDetails.</summary>
    private static Return DomainFailureReturn(Node result) =>
        new(new Invoke(new Variable("Problem"), new NullForgiving(new Member(result, "Error"))));

    /// <summary>A ProblemDetails response with no domain failure behind it.</summary>
    private static Node ProblemResponse(int status, string title, string? detail = null, string? code = null) {
        if (code is not null)
            return new Invoke(
                new Variable("StatusProblem"),
                new Constant(status),
                new Constant(title),
                detail is null ? new Constant(null!) : new Constant(detail),
                new Constant(code));
        return detail is null
            ? new Invoke(new Variable("StatusProblem"), new Constant(status), new Constant(title))
            : new Invoke(new Variable("StatusProblem"), new Constant(status), new Constant(title), new Constant(detail));
    }

    /// <summary>
    /// A shadow key is the primary key, so <c>FindAsync</c> matches it. A natural
    /// key is a unique index; the primary key is the synthetic int, so the lookup
    /// compares that property.
    /// </summary>
    private Node LoadByRouteKey(string setName, StorageEntity store, Node keyExpr) {
        var set = new Member(new TypeReference("db"), setName);
        if (RouteKeyFor(store).Property is not { } keyProperty)
            return new Await(new Invoke(new Member(set, "FindAsync"), keyExpr));
        var row = new Parameter("e");
        return new Await(new Invoke(
            new Member(set, "FirstOrDefaultAsync"),
            new Lambda([row], PropertyKeyEquality(keyProperty, new Variable(row.Name), keyExpr))));
    }

    /// <summary><see cref="ClrTypeNode"/> with the nullable annotation (<c>T?</c>).</summary>
    private static Node NullableClrTypeNode(string clrType) => new OptionalTypeReference(ClrTypeNode(clrType));

    /// <summary>CLR keyword names are the CLR definitions the keywords name, so a
    /// domain type of the same name can print with <c>@</c> in type position.</summary>
    private static Node ClrTypeNode(string clrType) => clrType switch {
        "bool" => TypeReference.To(typeof(bool)),
        "byte" => TypeReference.To(typeof(byte)),
        "char" => TypeReference.To(typeof(char)),
        "decimal" => TypeReference.To(typeof(decimal)),
        "double" => TypeReference.To(typeof(double)),
        "float" => TypeReference.To(typeof(float)),
        "int" => TypeReference.To(typeof(int)),
        "long" => TypeReference.To(typeof(long)),
        "object" => TypeReference.To(typeof(object)),
        "sbyte" => TypeReference.To(typeof(sbyte)),
        "short" => TypeReference.To(typeof(short)),
        "string" => TypeReference.To(typeof(string)),
        "uint" => TypeReference.To(typeof(uint)),
        "ulong" => TypeReference.To(typeof(ulong)),
        "ushort" => TypeReference.To(typeof(ushort)),
        _ => new TypeReference(clrType),
    };
}

/// <summary>The generated per-domain host units: Program.cs, its DTO file, and standalone access fallbacks.</summary>
internal sealed record MinimalApiHostUnits(
    CompilationUnitNode Program,
    CompilationUnitNode Dtos,
    CompilationUnitNode HostAccess,
    CompilationUnitNode Projections,
    string? AuthorizationSource = null);