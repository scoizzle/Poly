using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Lowering;
using Poly.Extensions.CSharp;
using Poly.Extensions.Http;
using Poly.Extensions.Storage;
using Poly.Interpretation;
namespace Poly.Extensions.Product;

// MinimalApiGenerator (Host) — Program.cs host wiring: provider registration, seeding, failure status.
public sealed partial class MinimalApiGenerator {
    /// <summary>
    /// Builds the <c>options =&gt; …</c> body for the EF Core DbContext registration,
    /// driven by the DBMS pack: sqlite → <c>UseSqlite("Data Source=library.db")</c>
    /// (matches the shipped demo), sqlserver → <c>UseSqlServer(...)</c>, generic →
    /// <c>UseInMemoryDatabase(domain)</c> (no provider package required).
    /// </summary>
    private Node BuildProviderRegistration(Parameter optionsParam) {
        var dbName = _domainName.ToLowerInvariant();
        return _vendor switch {
            "sqlite" => new Invoke(new Member(optionsParam, "UseSqlite"),
                new Constant($"Data Source={dbName}.db")),
            "sqlserver" => new Invoke(new Member(optionsParam, "UseSqlServer"),
                new Constant($"Server=(localdb)\\mssqllocaldb;Database={_domainName};Trusted_Connection=True")),
            null => new Invoke(new Member(optionsParam, "UseInMemoryDatabase"),
                new Constant(_domainName)),
            _ => throw new InvalidOperationException(
                $"Unknown host storage vendor '{_vendor}'; the Minimal API host supports 'sqlite' and 'sqlserver' (or no vendor for in-memory)."),
        };
    }

    /// <summary>
    /// The two functions every failure response goes through. <c>Problem(DomainFailure)</c> takes the status
    /// from the typed kind and carries the stable failure code plus the path and guard as extensions when present;
    /// <c>StatusProblem(int, string, string?)</c> is the same body for a response with no domain failure behind it
    /// (404, 400, 500). Neither reads failure text.
    /// </summary>
    private void AppendProblemMethodStatements(List<Node> statements) {
        var failure = new Variable("failure");
        var extensions = new Variable("extensions");
        const string runtime = "Poly.Runtime";
        Node Extension(string name, string member) => new IfStatement(
            new NotEqual(new Member(failure, member), new Constant(null!)),
            new Block(new Assignment(new IndexAccess(extensions, new Constant(name)), new Member(failure, member))));
        // #1982: the domain's lowered FailureMessages localizes the detail (and the title, with catalogs).
        Node localize = new Constant(null!);
        Node titles = new Constant(null!);
        if (FailureMessageCatalogLowering.BuildType(_domain) is { } messages) {
            var messagesType = new TypeReference(messages.Name);
            localize = new Member(messagesType, "Localize");
            if (_domain.MessageCatalogs.Count > 0)
                titles = new Member(messagesType, "Title");
        }

        statements.Add(new MethodDefinitionNode(
            "Problem",
            new TypeReference("IResult"),
            Parameters: [new Parameter("failure", new TypeReference($"{runtime}.DomainFailure"))],
            Body: new Block(
                Init("extensions", new New(new TypeReference("Dictionary<string, object?>"))),
                new Assignment(new IndexAccess(extensions, new Constant("code")), new Member(failure, "Code")),
                Extension("elementPath", "ElementPath"),
                Extension("guard", "Guard"),
                new Return(new New(
                    new TypeReference($"{runtime}.FailureProblem"),
                    failure,
                    new Invoke(new Member(new TypeReference($"{runtime}.DomainFailureStatus"), "Http"), new Member(failure, "Kind")),
                    new Invoke(new Member(new Member(failure, "Kind"), "ToString")),
                    extensions,
                    new Constant(null!),
                    localize,
                    titles))),
            IsStatic: true));

        statements.Add(new MethodDefinitionNode(
            "StatusProblem",
            new TypeReference("IResult"),
            Parameters: [
                new Parameter("status", TypeReference.To(typeof(int))),
                new Parameter("title", TypeReference.To(typeof(string))),
                new Parameter("detail", new OptionalTypeReference(TypeReference.To(typeof(string))), new Constant(null!)),
                new Parameter("code", new OptionalTypeReference(TypeReference.To(typeof(string))), new Constant(null!)),
            ],
            Body: Stmts([
                new IfStatement(
                    new NotEqual(new Variable("code"), new Constant(null!)),
                    Stmts([
                        Init("extensions", new New(new TypeReference("Dictionary<string, object?>"))),
                        new Assignment(
                            new IndexAccess(new Variable("extensions"), new Constant("code")),
                            new Variable("code")),
                        new Return(new Invoke(
                            new Member(new TypeReference("Results"), "Problem"),
                            new Variable("detail"),
                            new Constant(null!),
                            new Variable("status"),
                            new Variable("title"),
                            new Constant(null!),
                            new Variable("extensions"))),
                    ])),
                new Return(new Invoke(
                    new Member(new TypeReference("Results"), "Problem"),
                    new Variable("detail"),
                    new Constant(null!),
                    new Variable("status"),
                    new Variable("title"))),
            ]),
            IsStatic: true));
    }

    /// <summary>Appends the SeedAsync local function (Issue 11b).</summary>
    private void AppendSeedMethodStatements(List<Node> statements, string dbContextName) {
        // A root whose Create needs a link is not seeded, whether or not it has a POST route: the seed passes no link, so
        // its create would always fail and be skipped.
        var seedableEntities = _entities
            .Where(e => GetStorageEntity(e).IsRoot && CreatesDirectly(_entities, e, GetCreateSlots(e), _storageLookup, _domain, _analysis)
                && GetRequiredLinkSlots(e).Count == 0).ToList();
        var bodyNodes = new List<Node>();

        // if (db is null) return;
        bodyNodes.Add(new IfStatement(
            new Equal(new Variable("db"), new Constant(null!)),
            new Block(new Return(null))));

        if (seedableEntities.Count > 0) {
            var firstSet = Pluralizer.Pluralize(seedableEntities[0].Name);

            // if (await db.{FirstSet}.AnyAsync()) return;
            bodyNodes.Add(new IfStatement(
                new Await(
                    new Invoke(
                        new Member(
                            new Member(new Variable("db"), firstSet),
                            "AnyAsync"))),
                new Block(new Return(null))));

            foreach (var entity in seedableEntities) {
                var createArgs = BuildCreateCallArgs(entity, MakeSampleValue);

                var dtoVar = DomainTypeMapping.ToCamelCase(entity.Name);
                bodyNodes.Add(Init($"{dtoVar}Result",
                    new Invoke(new Member(new TypeReference(VisibleType(entity.Name)), "Create"), [.. createArgs])));
                bodyNodes.Add(new IfStatement(
                    new Member(new Variable($"{dtoVar}Result"), "IsSuccess"),
                    new Block(
                        new Invoke(new Member(new Variable("db"), "Add"),
                            new Member(new Variable($"{dtoVar}Result"), "Value")))));
            }

            bodyNodes.Add(new Await(
                new Invoke(new Member(new Variable("db"), "SaveChangesAsync"))));
        }

        statements.Add(new MethodDefinitionNode(
            "SeedAsync",
            // Fully qualified: a domain entity named `Task` would otherwise shadow the BCL
            // type in the emitted file and `async Task SeedAsync(…)` stops compiling (S26).
            new TypeReference("System.Threading.Tasks.Task"),
            Parameters: [new Parameter("db", new TypeReference(dbContextName))],
            Body: Stmts(bodyNodes),
            IsStatic: true,
            IsAsync: true
        ));
    }

    /// <summary>Creates a Syntax node representing a sample value for a property.</summary>
    private Node MakeSampleValue(Property prop) {
        var typeName = prop.Type.TypeName;
        var propNameLower = prop.Name.ToLowerInvariant();

        // Email pattern
        if (propNameLower is "email" or "emailaddress")
            return new Constant("user@test.com");

        // Range-constrained properties
        var range = prop.Constraints.OfType<RangeConstraint>().FirstOrDefault();
        if (range is not null) {
            // A Number bound is a long (#643). Narrow only when it fits an int; never truncate.
            if (range.Minimum is long l && l > 0) return new Constant(NarrowSeed(l));
            if (range.Maximum is long l2 && l2 > 0) return new Constant(NarrowSeed(l2 / 2));
            return new Constant(1);
        }

        var clr = StorageTypeName(typeName);
        if (clr is "string") {
            var length = prop.Constraints.OfType<LengthConstraint>().FirstOrDefault();
            if (length is not null && length.MinLength > 0)
                return new Constant(new string('X', Math.Max((int)length.MinLength, 8)));
            return new Constant("Sample");
        }

        return clr switch {
            "long" or "int" => new Constant(1),
            "bool" => new Constant(false),
            "DateTime" => new Member(new TypeReference("DateTime"), "UtcNow"),
            "DateOnly" => new Invoke(
                new Member(new TypeReference("DateOnly"), "FromDateTime"),
                new Member(new TypeReference("DateTime"), "UtcNow")),
            "TimeOnly" => new Member(new TypeReference("TimeOnly"), "MinValue"),
            "TimeSpan" => new Member(new TypeReference("TimeSpan"), "Zero"),
            "decimal" => new Constant(1m),
            "double" or "float" => new Constant(1.0),
            "Guid" => new Invoke(new Member(new TypeReference("Guid"), "CreateVersion7")),
            // Binary is base64 over JSON (System.Text.Json's byte[] encoding); the seed writes the two bytes
            // 0x00 0x01, the same value a POST body carries as "AAE=".
            "byte[]" => new Invoke(
                new Member(new TypeReference("System.Convert"), "FromBase64String"), new Constant("AAE=")),
            _ when _enumLookup.TryGetValue(typeName, out var enumType) && enumType.MemberNames.Count > 0
                => new Member(new TypeReference(VisibleType(typeName)), enumType.MemberNames[0]),
            _ => new Constant("Sample"),
        };
    }

    /// <summary>An int seed when it fits, else the exact long — never a truncating cast.</summary>
    private static object NarrowSeed(long value) => value <= int.MaxValue ? (object)(int)value : value;
}

/// <summary>
/// Emits the composition-root host files (<c>Program.cs</c> + <c>demo.http</c>) from the
/// analyzed domain via the artifact-contributor hook. Surfaces only the root domain's own
/// entities — produced internal contracts contribute value types and operation endpoints,
/// never child-entity routes.
/// </summary>
public sealed class MinimalApiHostArtifactContributor : IArtifactContributor {
    private readonly string? _vendorOverride;

    /// <summary>
    /// A non-null <paramref name="vendor"/> (a loaded library id such as <c>sqlite</c> or
    /// <c>sqlserver</c>; anything else means the generic in-memory provider) always wins for
    /// Program.cs provider selection. When null, the vendor is the first of those ids the
    /// domain lists, resolved at contribute time.
    /// </summary>
    public MinimalApiHostArtifactContributor(string? vendor = null) {
        _vendorOverride = vendor;
    }

    public ArtifactContribution Contribute(Domain domain, AnalysisResult analysis, ArtifactCatalog catalog) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(catalog);

        var http = analysis.GetMetadata<HttpSurfaceMetadata>(domain);
        var storage = analysis.GetMetadata<StorageMappingMetadata>(domain)?.Storage;
        var aggregate = analysis.GetMetadata<OwnershipAggregateMetadata>(domain)?.Aggregate;

        // NoOp only when both http and storage are null (Load gating + both-null harness).
        // http-null + storage-present still emits (intentional harness path).
        if (http is null && storage is null)
            return ArtifactContribution.From([]);

        // A non-persistent composition domain (views and/or routed actions) has no per-domain
        // host; its contract emits through ViewArtifactContributor and the workspace Host, so
        // this contributor emits no per-domain Program.cs and must not refuse the produce pass.
        if (storage is null && (domain.Views.Count > 0 || domain.Hubs.Count > 0 || domain.Ports.Count > 0
                || domain.Types.OfType<Poly.DomainModeling.Ontology.Entity>()
                .Any(entity => entity.Actions.Concat(entity.InitialStage?.Actions ?? []).Any(action => action.Route is not null))))
            return ArtifactContribution.From([]);

        if (domain.Seeds.Count > 0 && !Poly.DomainModeling.Lowering.DomainAccess.WorkspaceDomainApi(domain)) {
            return ArtifactContribution.Refused(new ArtifactRefusal(
                $"Domain '{domain.Name}' declares modeled seeds, which are emitted only by the workspace composition host. Build the domain in a workspace with a composition host, or remove the seed block from a standalone host build.",
                $"{domain.Name}/{domain.Seeds[0].Name}",
                domain.Location));
        }

        if (storage is null || aggregate is null) {
            throw new InvalidOperationException(
                "HTTP artifacts require storage and aggregate analysis metadata.");
        }

        var models = DerivedDomainModels.Require(domain, analysis);
        var vendor = _vendorOverride ?? ResolveVendor(domain);
        ValidateVendor(vendor);
        RequireHttpActionsInModule(domain, models.Behavior, catalog);

        var dbContextName = $"{domain.Name}DbContext";
        var apiGen = new MinimalApiGenerator(domain, analysis, models, vendor, catalog.Index);
        var httpGen = new HttpFileGenerator(domain, analysis, models, "http://localhost:5201", apiGen.Routes);
        var units = apiGen.TryGenerateHostUnits(dbContextName);
        if (apiGen.Refusal is { } refusal)
            return ArtifactContribution.Refused(refusal);
        var writer = new CSharpWriter(
            DomainSessionEmitExtensions.MemberNameMap(domain), CSharpEmit.CSharpNamespace(domain),
            CSharpEmit.DomainTypeNames(domain));
        var programTree = GeneratedTree.Create(
            domain, "Program.cs", units.Program, nameof(MinimalApiHostArtifactContributor));
        var artifacts = new List<Artifact> {
            programTree,
            ContributedFile.Create(
                domain,
                "Program.cs",
                writer.Write(units.Program),
                nameof(MinimalApiHostArtifactContributor),
                [programTree.Descriptor.Id]),
            ContributedFile.Create(domain, "demo.http", httpGen.Generate(), nameof(MinimalApiHostArtifactContributor)),
            ContributedFile.Create(domain, HostAppSettings.FileName,
                HostAppSettings.For(domain.Extensions.Contains("http", StringComparer.Ordinal)
                    && domain.Types.OfType<Poly.DomainModeling.Ontology.Entity>().Any(entity => entity.Actor is not null)),
                nameof(MinimalApiHostArtifactContributor)),
        };
        void AddUnit(CompilationUnitNode unit, string fileName) {
            if (unit.Types.Count == 0)
                return;
            var tree = GeneratedTree.Create(
                domain, fileName, unit, nameof(MinimalApiHostArtifactContributor));
            artifacts.Add(tree);
            artifacts.Add(ContributedFile.Create(
                domain,
                fileName,
                writer.Write(unit),
                nameof(MinimalApiHostArtifactContributor),
                [tree.Descriptor.Id]));
        }
        AddUnit(units.Dtos, $"{domain.Name}Dtos.cs");
        AddUnit(units.HostAccess, $"{domain.Name}HostAccess.cs");
        AddUnit(units.Projections, $"{domain.Name}Projections.cs");
        // The HTTP status table belongs to HTTP domains only; a storage-only domain never prints it.
        if (http is not null) {
            var httpTree = GeneratedTree.Create(
                domain, DomainFailureStatusSupport.FileName, DomainFailureStatusSupport.Unit(), nameof(MinimalApiHostArtifactContributor));
            artifacts.Add(httpTree);
            artifacts.Add(ContributedFile.Create(
                domain,
                DomainFailureStatusSupport.FileName,
                DomainFailureStatusSupport.Source(),
                nameof(MinimalApiHostArtifactContributor),
                [httpTree.Descriptor.Id]));
            var problemTree = GeneratedTree.Create(
                domain, DomainFailureStatusSupport.ProblemFileName, DomainFailureStatusSupport.ProblemUnit("Poly.Runtime"),
                nameof(MinimalApiHostArtifactContributor));
            artifacts.Add(problemTree);
            artifacts.Add(ContributedFile.Create(
                domain,
                DomainFailureStatusSupport.ProblemFileName,
                DomainFailureStatusSupport.ProblemSource("Poly.Runtime"),
                nameof(MinimalApiHostArtifactContributor),
                [problemTree.Descriptor.Id]));
            catalog.DeclareType(HttpContractModel.ArtifactType, mayPointAt: []);
            artifacts.Add(new Artifact(
                new ArtifactDescriptor(
                    ArtifactId.Create([domain.Name, "http-contract"], HttpContractModel.ArtifactType),
                    HttpContractModel.Producer,
                    []),
                apiGen.BuildHttpContract(units, catalog)));
        }
        return ArtifactContribution.From(artifacts);
    }

    private static string? ResolveVendor(Domain domain) {
        foreach (var id in domain.Extensions) {
            if (string.Equals(id, "sqlite", StringComparison.Ordinal)
                || string.Equals(id, "sqlserver", StringComparison.Ordinal))
                return id;
        }
        return null;
    }

    /// <summary>The closed set of host providers: a vendor the contributor cannot wire is refused.</summary>
    private static void ValidateVendor(string? vendor) {
        if (vendor is null or "sqlite" or "sqlserver")
            return;
        throw new InvalidOperationException(
            $"Unknown host storage vendor '{vendor}'; the Minimal API host supports 'sqlite' and 'sqlserver' (or no vendor for in-memory).");
    }

    /// <summary>
    /// HTTP names catalog actions; those operations must already exist on the
    /// entity and scaffolding trees Lower registered. Program.cs calls them —
    /// it does not copy effect walks.
    /// </summary>
    private static void RequireHttpActionsInModule(
        Domain domain, BehaviorModel behavior, ArtifactCatalog catalog) {
        var module = catalog.Artifacts
            .Where(a => a.Descriptor.Id.Type is "entity" or "scaffolding")
            .SelectMany(a => (IReadOnlyList<TypeDefinitionNode>)a.Payload!)
            .ToList();
        foreach (var entity in behavior.Entities) {
            var type = module.FirstOrDefault(t =>
                string.Equals(t.Name, entity.Name, StringComparison.Ordinal));
            if (type is null)
                throw new InvalidOperationException(
                    $"HTTP names entity '{entity.Name}' that is not in the operation module.");
            foreach (var action in entity.Actions) {
                if (type.Methods?.Any(m =>
                    string.Equals(m.Name, action.Name, StringComparison.Ordinal)) != true) {
                    throw new InvalidOperationException(
                        $"HTTP names action '{entity.Name}.{action.Name}' that is not in the operation module.");
                }
            }
        }
    }
}