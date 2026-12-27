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
        var camelName = DomainTypeMapping.ToCamelCase(entity.Name);

        // List: direct read DTO projection, no tracking and no navigation hydration.
        statements.Add(new Invoke(
            new Member(new TypeReference(AppVar), "MapGet"),
            new Constant(route),
            new Lambda([dbParam],
                ReadDtoList(entity, new Member(new Variable("db"), Pluralizer.Pluralize(entity.Name))))));

        // Detail: direct read DTO projection filtered by the route key (natural property or shadow key).
        var keyParam = new Parameter(keyName, ClrTypeNode(keyType));
        var detailRow = new Variable("__row");
        var detailPredicate = RouteKeyPredicate(entity, store, key, detailRow, new Variable(keyName));
        statements.Add(new Invoke(
            new Member(new TypeReference(AppVar), "MapGet"),
            new Constant($"{route}/{{{keyName}}}"),
            new Lambda([keyParam, dbParam],
                new Conditional(
                    new TypeIs(
                        ReadDtoFirstOrDefault(entity, new Member(new Variable("db"), Pluralizer.Pluralize(entity.Name)), detailPredicate),
                        new NamedTypeReference(ReadDtoTypeName(entity))) {
                        VariableName = camelName
                    },
                    new Invoke(new Member(new TypeReference("Results"), "Ok"),
                        new Variable(camelName)),
                    ProblemResponse(404, "Not Found")))));

        // POST endpoint for root entities (S3: proper Entity.Create + result handling)
        if (store.IsRoot && CreatesDirectly(_entities, entity, GetCreateSlots(entity), _storageLookup, _domain, _analysis)) {
            // No member means no body: binding an undeclared record is a compile error (#641).
            var dtoParam = HasCreateDto(entity) ? new Parameter("dto", new TypeReference($"{entity.Name}Dto")) : null;
            AppendCreateCallStatements(statements, entity, dtoParam, dbParam, route, key);
        }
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
                || !storage.TryGetValue(slot.Type.TypeName, out var target) || RouteKeyFor(domain, target).Property is null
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
        var createMethod = ModuleMethod(entity, "Create");
        var handlerArgs = new List<Node>();
        if (createMethod?.Parameters is { Count: > 0 } createParameters && createParameters.Count == createArgs.Count) {
            for (var i = 0; i < createParameters.Count; i++) {
                var parameter = createParameters[i];
                if (string.Equals(parameter.Name, "db", StringComparison.Ordinal)
                    || IsStoragePortType(parameter.TypeReference))
                    continue;
                handlerArgs.Add(createArgs[i]);
            }
        }
        else {
            handlerArgs.AddRange(createArgs);
        }
        var actionsParam = new Parameter("actions", new TypeReference($"{entity.Name}Actions"));

        // var result = await actions.CreateAsync(...)
        bodyNodes.Add(Init(resultVarName,
            new Await(new Invoke(
                new Member(new Variable("actions"), CreateHandlerMethodName(entity)),
                [.. handlerArgs]))));

        // The failure's typed kind picks the status (DomainFailureStatus.Http).
        bodyNodes.Add(new IfStatement(
            new Poly.AbstractSyntax.Nodes.Not(new Member(new Variable(resultVarName), "IsSuccess")),
            new Block(DomainFailureReturn(new Variable(resultVarName)))));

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
            new Lambda(dtoParam is null ? [dbParam, actionsParam] : [dtoParam, dbParam, actionsParam],
                Stmts(bodyNodes))));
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
        _ = backRefRaw;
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

        var parentRow = new Variable("__parent");
        var parentPredicate = RouteKeyPredicate(parentEntity, parentStore, parentRouteKey, parentRow, new Variable(parentKey));
        Node ParentsWhere() => new Invoke(
            new Member(new Member(new Variable("db"), pluralParent), "Where"),
            new Lambda([new Parameter("__parent")], parentPredicate));

        var listBody = new List<Node> {
            new IfStatement(
                new Poly.AbstractSyntax.Nodes.Not(ConfiguredAwait(new Invoke(
                    new Member(new Member(new Variable("db"), pluralParent), "AnyAsync"),
                    new Lambda([new Parameter("__parent")], parentPredicate)))),
                new Block(new Return(ProblemResponse(404, "Not Found")))),
        };
        if (isCollection) {
            var children = new Invoke(
                new Member(ParentsWhere(), "SelectMany"),
                new Lambda([new Parameter("__parent")], new Member(parentRow, pascalRel)));
            listBody.Add(Init("__children", ReadDtoList(entity, children)));
            listBody.Add(new Return(new Invoke(new Member(new TypeReference("Results"), "Ok"), new Variable("__children"))));
        }
        else {
            // A to-one child is optional, so project it from the parent query instead of calling
            // AsNoTracking on an IQueryable<Child?> (the class-constrained extension would warn).
            var childRow = new Member(parentRow, pascalRel);
            var childProjection = new Conditional(
                new Equal(childRow, new Constant(null!)),
                new Constant(null!),
                ReadDtoProjection(entity, childRow, 0, []));
            Node query = new Invoke(new Member(new Member(new Variable("db"), pluralParent), "AsNoTracking"));
            query = new Invoke(new Member(query, "Where"),
                new Lambda([new Parameter("__parent")], parentPredicate));
            query = new Invoke(new Member(query, "Select"),
                new Lambda([new Parameter("__parent")], childProjection));
            var load = ConfiguredAwait(new Invoke(new Member(query, "FirstOrDefaultAsync")));
            listBody.Add(Init("__child", load));
            listBody.Add(new Return(new Invoke(new Member(new TypeReference("Results"), "Ok"), new Variable("__child"))));
        }
        statements.Add(new Invoke(
            new Member(new TypeReference(AppVar), "MapGet"),
            new Constant(listRoute),
            new Lambda([parentKeyP, dbP], Stmts(listBody))));

        if (!isCollection)
            return;

        var detailRoute = RouteFor(ApiRouteKind.ChildDetail, entity).Template;
        var detailRow = new Variable("__row");
        var childPredicate = RouteKeyPredicate(entity, childStore, childRouteKey, detailRow, new Variable(childKeyParam));
        var parentChildren = new Invoke(
            new Member(ParentsWhere(), "SelectMany"),
            new Lambda([new Parameter("__parent")], new Member(parentRow, pascalRel)));
        var childLoad = ReadDtoFirstOrDefault(entity, parentChildren, childPredicate);
        var detailBody = new List<Node> {
            Init("__read", childLoad),
            new IfStatement(
                new Equal(new Variable("__read"), new Constant(null!)),
                new Block(new Return(ProblemResponse(404, "Not Found")))),
            new Return(new Invoke(new Member(new TypeReference("Results"), "Ok"), new Variable("__read"))),
        };
        statements.Add(new Invoke(
            new Member(new TypeReference(AppVar), "MapGet"),
            new Constant(detailRoute),
            new Lambda([parentKeyP, childKeyP, dbP], Stmts(detailBody))));
    }

}