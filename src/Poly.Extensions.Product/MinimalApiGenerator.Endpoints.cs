using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.Extensions.Storage;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (Endpoints) — CRUD and child-entity endpoint statements.
public sealed partial class MinimalApiGenerator {
    /// <summary>Appends Syntax IR for a root entity's CRUD endpoints (matching string path).</summary>
    private void AppendEndpointStatements(List<Node> statements, Entity entity, string dbContextName) {
        if (Refusal is not null)
            return;
        var store = GetStorageEntity(entity);
        var route = RouteFor(ApiRouteKind.List, entity).Template;
        var key = RouteKeyFor(store);
        var keyName = key.Name;
        var keyType = key.ClrType;
        // A route key arrives as a path segment, which ASP.NET binds only for a type it can parse from text, and
        // the created row's Location is the key's Convert.ToString (for byte[] that is "System.Byte[]"). Refuse the
        // shape when the app is generated instead of serving a key no route can find (#905).
        if (keyType == "byte[]") {
            var keyProperty = key.Property ?? entity.Properties.FirstOrDefault(p =>
                string.Equals(p.Name, keyName, StringComparison.Ordinal));
            var elementPath = keyProperty is not null
                ? DomainElementPath.Resolve(_domain, keyProperty)
                : $"{_domainName}/{entity.Name}/{keyName}";
            Refusal = new ArtifactRefusal(
                $"Entity '{entity.Name}' has a Binary route key ('{key.Property?.Name ?? keyName}'): the HTTP host cannot bind a Binary key from a path segment. " +
                "Give the entity a Text, Number, Uuid or Date unique property to be its key, or remove 'unique' from the Binary property.",
                elementPath,
                keyProperty?.Location ?? entity.Location ?? _domain.Location);
            return;
        }
        var dbParam = new Parameter("db", new TypeReference(dbContextName));
        var locals = new HashSet<string>(["db"], StringComparer.Ordinal);
        var rowName = FreshLocal(locals, DomainTypeMapping.ToCamelCase(entity.Name));

        // app.MapGet("/api/books", async (dbContextName db) => await db.Books.ToListAsync())
        // Each row's navigations load first (#594): a GET answers as the simulator's `get` does.
        var rowLoads = NavigationLoads(store, rowName);
        if (rowLoads.Count == 0) {
            statements.Add(new Invoke(
                new Member(new TypeReference(AppVar), "MapGet"),
                new Constant(route),
                new Lambda([dbParam],
                    new Await(
                        new Invoke(
                            new Member(
                                new Member(new TypeReference("db"), Pluralizer.Pluralize(entity.Name)),
                                "ToListAsync"))))));
        }
        else {
            var rowsName = FreshLocal(locals, DomainTypeMapping.ToCamelCase(Pluralizer.Pluralize(entity.Name)));
            statements.Add(new Invoke(
                new Member(new TypeReference(AppVar), "MapGet"),
                new Constant(route),
                new Lambda([dbParam], Stmts([
                    Init(rowsName, new Await(
                        new Invoke(new Member(new Member(new TypeReference("db"), Pluralizer.Pluralize(entity.Name)), "ToListAsync")))),
                    new ForEachLoop(new Variable(rowName), new Variable(rowsName), Stmts(rowLoads)),
                    new Return(new Variable(rowsName)),
                ]))));
        }

        // app.MapGet("/api/books/{key}", async (keyType key, dbContextName db) =>
        //     await db.Books.FindAsync(key) is Book book ? Results.Ok(book) : a 404 ProblemDetails)
        // A natural key compares the unique property; FindAsync is the shadow key.
        var keyParam = new Parameter(keyName, ClrTypeNode(keyType));
        var camelName = DomainTypeMapping.ToCamelCase(entity.Name);
        if (rowLoads.Count == 0) {
            statements.Add(new Invoke(
                new Member(new TypeReference(AppVar), "MapGet"),
                new Constant($"{route}/{{{keyName}}}"),
                new Lambda([keyParam, dbParam],
                    new Conditional(
                        new TypeIs(
                            LoadByRouteKey(Pluralizer.Pluralize(entity.Name), store, new Variable(keyName)),
                            new NamedTypeReference(VisibleType(entity.Name))) {
                            VariableName = camelName
                        },
                        new Invoke(new Member(new TypeReference("Results"), "Ok"),
                            new Variable(camelName)),
                        ProblemResponse(404, "Not Found")))));
        }
        else {
            statements.Add(new Invoke(
                new Member(new TypeReference(AppVar), "MapGet"),
                new Constant($"{route}/{{{keyName}}}"),
                new Lambda([keyParam, dbParam], Stmts([
                    Init(rowName, LoadByRouteKey(Pluralizer.Pluralize(entity.Name), store, new Variable(keyName))),
                    new IfStatement(new Equal(new Variable(rowName), new Constant(null!)),
                        new Block(new Return(ProblemResponse(404, "Not Found")))),
                    .. rowLoads,
                    new Return(new Invoke(new Member(new TypeReference("Results"), "Ok"), new Variable(rowName))),
                ]))));
        }

        // POST endpoint for root entities (S3: proper Entity.Create + result handling)
        if (store.IsRoot && CreatesDirectly(_entities, entity, GetCreateSlots(entity), _storageLookup, _domain, _analysis)) {
            // No member means no body: binding an undeclared record is a compile error (#641).
            var dtoParam = HasCreateDto(entity) ? new Parameter("dto", new TypeReference($"{entity.Name}Dto")) : null;
            AppendCreateCallStatements(statements, entity, dtoParam, dbParam, route, key);
        }
    }

    /// <summary>
    /// The loads a GET runs for one row of <paramref name="store"/>: each collection, then each single link, one level.
    /// That is the navigation state the simulator's <c>get</c> names, and the same one-hop floor an action route loads.
    /// A navigation back to the row's owner is fixed up by EF and the host's <c>ReferenceHandler.IgnoreCycles</c> breaks
    /// the cycle in the body, so one level is enough and no navigation loops.
    /// </summary>
    private static List<Node> NavigationLoads(StorageEntity store, string rowVariable) {
        List<Node> loads = [];
        foreach (var nav in store.CollectionNavigations)
            loads.Add(LoadCollection(rowVariable, nav.PropertyName));
        foreach (var nav in store.ReferenceNavigations)
            loads.Add(LoadReference(rowVariable, nav.PropertyName));
        return loads;
    }

    /// <summary>
    /// True when a POST body can carry everything the entity's <c>Create</c> requires: every Required slot is a
    /// scalar, or a link whose target has a natural route key (the body carries the target's key; a target with a
    /// shadow key has no value a client could send). Otherwise the entity has no POST route, no create DTO, no
    /// sample request and no seed row, never a route that always answers 400; it is created through a parent
    /// action's <c>create in</c>. An entity-typed property or a Required collection also has no route; the DSL
    /// cannot declare either, only an API-built model reaches them. A link member that would share a name with a
    /// scalar member refuses the route too (two DTO members of one name).
    /// </summary>
    internal static bool CreatesDirectly(IEnumerable<Entity> entities, Entity entity, IReadOnlyList<CreateSlot> slots,
        IReadOnlyDictionary<string, StorageEntity> storage, Domain domain, AnalysisResult analysis) {
        if (entity.Properties.Any(p => entities.Any(e => string.Equals(e.Name, p.Type.TypeName, StringComparison.Ordinal))))
            return false;
        // #1596: a child whose factory attaches into an owning parent collection is internal and created only
        // through the owning aggregate's declared action; it gets no direct POST route.
        if (EntityStructureFacts.CreatesIntoParentCollection(entity, domain, analysis))
            return false;
        var scalarNames = slots.Where(s => s is { Shape: CreateSlotShape.Scalar, Kind: CreateSlotKind.Required })
            .Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var slot in slots.Where(s => s is { Kind: CreateSlotKind.Required, Shape: not CreateSlotShape.Scalar })) {
            if (!IsRequiredLink(slot) || slot.IsSelfNavigation
                || !storage.TryGetValue(slot.Type.TypeName, out var target) || RouteKeyFor(target).Property is null
                || scalarNames.Contains(CreateLinkMemberName(slot.Name)))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Appends Syntax IR for POST /api/entities endpoint — calls Entity.Create with result handling. Each Required
    /// link arrives as the target's route key and is looked up exactly as an action's entity argument is (404 when
    /// it does not exist); a missing or null key passes a null link, and the lowered <c>Create</c> answers Required.
    /// What the lowered create reads or writes on each loaded target (<see cref="ReadsOfCreate"/>) is loaded before the call.
    /// <paramref name="dtoParam"/> is null when the create DTO would have no members: the route then takes no body.
    /// </summary>
    private void AppendCreateCallStatements(List<Node> statements, Entity entity,
        Parameter? dtoParam, Parameter dbParam,
        string route, RouteKey key) {
        var resultVarName = $"{DomainTypeMapping.ToCamelCase(entity.Name)}Result";
        var locals = new HashSet<string>(["dto", "db", resultVarName], StringComparer.Ordinal);
        var bodyNodes = new List<Node>();

        // #592: ASP.NET leaves %2F encoded in a route value, so a natural key containing '/' has no Location that can
        // read it back. Refuse it with a 400 before the row is saved, never a 201 whose Location reaches nothing.
        // Only a Required scalar is a create DTO member: an optional or defaulted key never arrives from the body.
        if (key.Property is { Name: var keyMember } && key.ClrType == "string"
            && GetRequiredScalarSlots(entity).Any(slot => string.Equals(slot.Name, keyMember, StringComparison.Ordinal))) {
            var member = new Member(new Variable("dto"), keyMember);
            bodyNodes.Add(new IfStatement(
                new Poly.AbstractSyntax.Nodes.And(
                    new NotEqual(member, new Constant(null!)),
                    new Invoke(new Member(member, "Contains"), new Constant("/"))),
                new Block(new Return(ProblemResponse(400, "Bad Request",
                    $"the natural key '{keyMember}' contains '/', which no route can read back; use a key without '/'")))));
        }

        var reads = _catalog is null ? null : ReadsOfCreate(entity);
        var loadedRoots = new HashSet<string>(StringComparer.Ordinal) { "this" };
        var linkLocals = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var slot in GetRequiredLinkSlots(entity)) {
            var target = slot.Type.TypeName;
            var local = FreshLocal(locals, DomainTypeMapping.ToCamelCase(target));
            linkLocals[slot.Name] = local;
            Node Given() => new Member(new Variable("dto"), CreateLinkMemberName(slot.Name));
            bodyNodes.Add(Init(local, new Conditional(
                new Equal(Given(), new Constant(null!)),
                new Constant(null!),
                LoadByRouteKey(Pluralizer.Pluralize(target), _storageLookup[target], Given()))));
            bodyNodes.Add(new IfStatement(
                new Poly.AbstractSyntax.Nodes.And(
                    new NotEqual(Given(), new Constant(null!)),
                    new Equal(new Variable(local), new Constant(null!))),
                new Block(new Return(ProblemResponse(404, "Not Found", $"{target} not found")))));
            var below = new List<Node>();
            if (reads is null) {
                // Shape-only generation has no lowered module to read: the one-hop floor of the target, the same floor an
                // action route loads. Production always passes the catalog (MinimalApiHostArtifactContributor).
                var targetStore = _storageLookup[target];
                below.AddRange(targetStore.CollectionNavigations.Select(n => LoadCollection(local, n.PropertyName)));
                below.AddRange(targetStore.ReferenceNavigations.Select(n => LoadReference(local, n.PropertyName)));
            }
            else if (reads.Roots.FirstOrDefault(r => r.Name == DomainTypeMapping.ToCamelCase(slot.Name)) is { } linkReads) {
                loadedRoots.Add(linkReads.Name);
                AppendReadLoads(below, local, linkReads.Children, new HashSet<string>(), locals);
            }
            if (below.Count > 0)
                bodyNodes.Add(new IfStatement(new NotEqual(new Variable(local), new Constant(null!)), Stmts(below)));
        }
        if (reads is not null)
            RequireEveryRootLoaded(reads, loadedRoots);

        if (dtoParam is not null) {
            // M7: a required value-type Create parameter is non-nullable T; a missing DTO member
            // answers the same Required failure the module supplied before the parameter tightened.
            foreach (var slot in GetScalarSlots(entity).Where(slot =>
                         slot.Kind == CreateSlotKind.Required && IsRequiredValueTypeCreateSlot(slot))) {
                var member = new Member(new Variable("dto"), slot.Name);
                bodyNodes.Add(new IfStatement(
                    new Equal(member, new Constant(null!)),
                    new Block([DomainFailureProblem(
                        "Required",
                        $"'{slot.Name}' is required.",
                        $"{entity.Name}.{slot.Name}")])));
            }
        }
        var createArgs = BuildCreateCallArgs(entity,
            prop => new Member(new Variable("dto"), prop.Name),
            slot => new Variable(linkLocals[slot.Name]),
            passAllScalars: dtoParam is not null);

        bodyNodes.AddRange(RestoreSubscribersCall(MovesOfCreate(entity)));

        // var result = Entity.Create(...)
        bodyNodes.Add(Init(resultVarName,
            new Invoke(new Member(new TypeReference(VisibleType(entity.Name)), "Create"), [.. createArgs])));

        // The failure's typed kind picks the status (DomainFailureStatus.Http).
        bodyNodes.Add(new IfStatement(
            new Poly.AbstractSyntax.Nodes.Not(new Member(new Variable(resultVarName), "IsSuccess")),
            new Block(DomainFailureReturn(new Variable(resultVarName)))));

        // db.Set.Add(result.Value)
        bodyNodes.Add(new Invoke(
            new Member(
                new Member(new TypeReference("db"), Pluralizer.Pluralize(entity.Name)),
                "Add"),
            new Member(new Variable(resultVarName), "Value")));

        // await db.SaveChangesAsync(), and on a host with a unique index, that index's refusal mapped to
        // the same 409 the pre-check gives (#562).
        bodyNodes.Add(SaveChangesWithUniqueConflict(entity, resultVarName, locals));

        // return Results.Ok(result.Value) or Results.Created(uri, result.Value)
        if (key.Property is not null) {
            var uri = new Invoke(
                new Member(new TypeReference("string"), "Concat"),
                new Constant(route + "/"),
                RouteKeySegment(key, new Member(
                    new Member(new Variable(resultVarName), "Value"),
                    key.Property.Name)));
            bodyNodes.Add(new Return(
                new Invoke(
                    new Member(new TypeReference("Results"), "Created"),
                    uri,
                    new Member(new Variable(resultVarName), "Value"))));
        }
        else {
            // #589: no natural key means EF owns a shadow key, so the row's id is read back from the tracked
            // entry. Publishing it in the Location is what makes the per-id routes this host maps reachable.
            var entry = new Invoke(
                new Member(new TypeReference("db"), "Entry"),
                new Member(new Variable(resultVarName), "Value"));
            bodyNodes.Add(Init("createdId", new Member(
                new Invoke(new Member(entry, "Property"),
                    new Constant(DbContextGenerator.ShadowKeyName(entity, GetStorageEntity(entity)))) {
                    TypeArguments = [ClrTypeNode(key.ClrType)]
                },
                "CurrentValue")));
            var uri = new Invoke(
                new Member(new TypeReference("string"), "Concat"),
                new Constant(route + "/"),
                RouteKeySegment(key, new Variable("createdId")));
            bodyNodes.Add(new Return(
                new Invoke(
                    new Member(new TypeReference("Results"), "Created"),
                    uri,
                    new Member(new Variable(resultVarName), "Value"))));
        }

        statements.Add(new Invoke(
            new Member(new TypeReference(AppVar), "MapPost"),
            new Constant(route),
            new Lambda(dtoParam is null ? [dbParam] : [dtoParam, dbParam],
                Stmts(bodyNodes))));
    }

    /// <summary>
    /// <c>await db.SaveChangesAsync()</c>, and on a host whose provider enforces the unique index, the
    /// mapping of that index's refusal to the same 409 body the create's own pre-check gives (#562). The
    /// pre-check is check-then-act: two concurrent creates of one key both pass it, so the index is the
    /// authority. The catch re-reads the entity's unique columns against the value the create settled on
    /// (never the DTO's, which an applied default can differ from): the winning row is committed by the
    /// time the loser's save returns, so a property that now holds the value is the one that collided. A
    /// save failure no unique property accounts for keeps the 500 — the provider is never named, because
    /// naming its exception type forces its assembly into the host's reference closure (CS1701).
    /// </summary>
    private Node SaveChangesWithUniqueConflict(Entity entity, string resultVarName, ISet<string> locals) {
        var save = new Await(new Invoke(new Member(new TypeReference("db"), "SaveChangesAsync")));
        var uniqueColumns = GetStorageEntity(entity).Columns.Where(static column => column.IsUnique).ToList();
        if (!EnforcesUniqueIndex || uniqueColumns.Count == 0)
            return save;

        var created = new Member(new Variable(resultVarName), "Value");
        var row = new Parameter(FreshLocal(locals, "row"));
        var conflictBody = new List<Node>();
        foreach (var column in uniqueColumns) {
            var current = new Member(created, column.Name);
            // Both sides are the entity's CLR property, so EF translates the equality through the
            // provider's type mapping and value converters (the port's canonical text is only its key).
            Node comparison = new Equal(new Member(row, column.Name), current);
            conflictBody.Add(new IfStatement(
                new Await(new Invoke(
                    new Member(new Member(new TypeReference("db"), Pluralizer.Pluralize(entity.Name)), "AnyAsync"),
                    new Lambda([row], comparison))),
                new Block(DomainFailureProblem(
                    "Unique",
                    UniqueConstraintCompiler.Violation(entity.Name, column.Name),
                    $"{entity.Name}.{column.Name}"))));
        }

        return new TryCatchFinally(
            Stmts([save]),
            CatchClauses: [new CatchClause(new NamedTypeReference("DbUpdateException"), null, new Block([
                .. conflictBody,
                new Return(ProblemResponse(500, "Internal Server Error"))]))]);
    }

    /// <summary><c>return Problem(Poly.Runtime.DomainFailure.&lt;kind&gt;(…));</c> for a failure with no module behind it.</summary>
    private static Node DomainFailureProblem(string kind, string message, string? elementPath) {
        var failure = new Invoke(new Member(new NamedTypeReference("Poly.Runtime.DomainFailure"), kind),
            [new Constant(message), .. elementPath is null ? Array.Empty<Node>() : [new Constant(elementPath)]]);
        return new Return(new Invoke(new Variable("Problem"), failure));
    }

    /// <summary>Builds Syntax IR for child entity list/detail endpoints (matching string oracle).</summary>
    private void AppendChildEndpointStatements(List<Node> statements, Entity entity,
        Entity parentEntity, string relNameRaw, string? backRefRaw, string dbContextName) {
        var childStore = GetStorageEntity(entity);
        var parentStore = GetStorageEntity(parentEntity);
        var relName = DomainTypeMapping.ToCamelCase(relNameRaw);
        var parentRouteKey = RouteKeyFor(parentStore);
        var childRouteKey = RouteKeyFor(childStore);
        var parentKey = parentRouteKey.Name;
        var parentKeyType = parentRouteKey.ClrType;
        var childKey = childRouteKey.Name;
        var childKeyType = childRouteKey.ClrType;
        var childKeyParam = DistinctChildKeyParam(parentKey, childKey, entity.Name);
        var pascalRel = DomainTypeMapping.ToPascalCase(relNameRaw);
        var isCollection = IsCollectionNavigation(parentStore, pascalRel);
        var pluralParent = Pluralizer.Pluralize(parentEntity.Name);
        var listRoute = RouteFor(ApiRouteKind.ChildList, entity).Template;
        var parentKeyP = new Parameter(parentKey, ClrTypeNode(parentKeyType));
        var childKeyP = new Parameter(childKeyParam, ClrTypeNode(childKeyType));
        var dbP = new Parameter("db", new TypeReference(dbContextName));

        // List: Collection for many, Reference for to-one — use lambda param e, not parent
        var eParam = new Parameter("e");
        var entryCall = new Invoke(new Member(new TypeReference("db"), "Entry"), new Variable("parent"));
        var loadMember = isCollection ? "Collection" : "Reference";
        var collCall = new Invoke(
            new Member(entryCall, loadMember),
            new Lambda([eParam], new Member(eParam, pascalRel)));

        // Each child's own navigations load too (#594), one level, as the simulator's `get` shows them.
        var childLocals = new HashSet<string>(["parent", "db", parentKey, childKeyParam, "e"], StringComparer.Ordinal);
        var childRow = FreshLocal(childLocals, DomainTypeMapping.ToCamelCase(entity.Name));
        var childLoads = NavigationLoads(childStore, childRow);
        var listBody = new List<Node> {
            Init("parent",
                LoadByRouteKey(pluralParent, parentStore, new Variable(parentKey))),
            new IfStatement(new Equal(new Variable("parent"), new Constant(null!)),
                new Block(new Return(
                    ProblemResponse(404, "Not Found")))),
            new Await(new Invoke(new Member(collCall, "LoadAsync"))),
        };
        if (childLoads.Count > 0) {
            if (isCollection) {
                listBody.Add(new ForEachLoop(new Variable(childRow),
                    new Invoke(new Member(new Member(new Variable("parent"), pascalRel), "ToList")),
                    Stmts(childLoads)));
            }
            else {
                // A to-one child is returned as the reference itself, so its loads guard the empty link.
                listBody.Add(Init(childRow, new Member(new Variable("parent"), pascalRel)));
                listBody.Add(new IfStatement(new NotEqual(new Variable(childRow), new Constant(null!)),
                    Stmts(childLoads)));
            }
        }
        // The entity's navigation getter is a cached read-only view (#1553). A collection route returns a
        // snapshot list so the root is not the same reference as the navigation property serialized inside
        // each child's owner; ReferenceHandler.IgnoreCycles then breaks the child cycle inside the array as
        // before (array [null]) instead of nulling the owner's whole collection property.
        Node childResult = isCollection
            ? new Invoke(new Member(new Member(new Variable("parent"), pascalRel), "ToList"))
            : new Member(new Variable("parent"), pascalRel);
        listBody.Add(new Return(new Invoke(new Member(new TypeReference("Results"), "Ok"), childResult)));

        statements.Add(new Invoke(
            new Member(new TypeReference(AppVar), "MapGet"),
            new Constant(listRoute),
            new Lambda([parentKeyP, dbP], Stmts(listBody))));

        if (!isCollection)
            return;

        var detailRoute = RouteFor(ApiRouteKind.ChildDetail, entity).Template;

        // Detail: back-ref filtering matching string oracle
        var detailBody = new List<Node>();
        var backRefName = backRefRaw != null ? DomainTypeMapping.ToPascalCase(backRefRaw) : null;
        var parentKeyPropName = parentRouteKey.Property?.Name;
        var childKeyPropName = childRouteKey.Property?.Name;

        if (childKeyPropName != null && backRefName != null && parentKeyPropName != null) {
            var eParam2 = new Parameter("e");
            detailBody.Add(Init("child",
                new Await(
                    new Invoke(
                        new Member(
                            new Invoke(
                                new Member(
                                    new Member(new TypeReference("db"), Pluralizer.Pluralize(entity.Name)),
                                    "Where"),
                                new Lambda([eParam2],
                                    new Poly.AbstractSyntax.Nodes.And(
                                        new Poly.AbstractSyntax.Nodes.Not(new Equal(
                                            new Member(eParam2, backRefName),
                                            new Constant(null!))),
                                        new Equal(
                                            new Member(new Member(eParam2, backRefName), parentKeyPropName),
                                            new Variable(parentKey))))),
                            "FirstOrDefaultAsync"),
                        new Lambda([eParam2],
                            new Equal(
                                new Member(eParam2, childKeyPropName),
                                new Variable(childKeyParam)))))));
            detailBody.Add(new IfStatement(new Equal(new Variable("child"), new Constant(null!)),
                new Block(new Return(ProblemResponse(404, "Not Found")))));
        }
        else {
            detailBody.Add(Init("parent",
                LoadByRouteKey(pluralParent, parentStore, new Variable(parentKey))));
            detailBody.Add(new IfStatement(new Equal(new Variable("parent"), new Constant(null!)),
                new Block(new Return(ProblemResponse(404, "Not Found")))));
            var colParam = new Parameter("e");
            var detailCollCall = new Invoke(
                new Member(
                    new Invoke(new Member(new TypeReference("db"), "Entry"), new Variable("parent")),
                    "Collection"),
                new Lambda([colParam], new Member(colParam, pascalRel)));
            detailBody.Add(new Await(new Invoke(new Member(detailCollCall, "LoadAsync"))));
            if (childKeyPropName != null) {
                var match = new Parameter("e");
                detailBody.Add(Init("child",
                    new Invoke(
                        new Member(new Member(new Variable("parent"), pascalRel), "FirstOrDefault"),
                        new Lambda([match],
                            new Equal(
                                new Member(match, childKeyPropName),
                                new Variable(childKeyParam))))));
                detailBody.Add(new IfStatement(new Equal(new Variable("child"), new Constant(null!)),
                    new Block(new Return(ProblemResponse(404, "Not Found")))));
            }
            else {
                // Shadow key: no CLR property to compare. The route id is that key.
                detailBody.Add(Init("child",
                    LoadByRouteKey(Pluralizer.Pluralize(entity.Name), childStore, new Variable(childKeyParam))));
                var match = new Parameter("e");
                detailBody.Add(new IfStatement(
                    new Poly.AbstractSyntax.Nodes.Or(
                        new Equal(new Variable("child"), new Constant(null!)),
                        new Poly.AbstractSyntax.Nodes.Not(
                            new Invoke(
                                new Member(new Member(new Variable("parent"), pascalRel), "Any"),
                                new Lambda([match],
                                    new Equal(new Variable("e"), new Variable("child")))))),
                    new Block(new Return(
                        ProblemResponse(404, "Not Found")))));
            }
        }
        // The child's own navigations load before it answers (#594), as on the parent's own routes. `child` is non-null
        // on every path that reaches here.
        detailBody.AddRange(NavigationLoads(childStore, "child"));
        detailBody.Add(new Return(new Invoke(new Member(new TypeReference("Results"), "Ok"),
            new Variable("child"))));

        statements.Add(new Invoke(
            new Member(new TypeReference(AppVar), "MapGet"),
            new Constant(detailRoute),
            new Lambda([parentKeyP, childKeyP, dbP],
                Stmts(detailBody))));
    }
}