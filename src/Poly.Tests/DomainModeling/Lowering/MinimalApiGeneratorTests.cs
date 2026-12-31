using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

using Poly.Compilation;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;
using Poly.Extensions.Storage;

using CompileMode = Poly.Compilation.CompileMode;
using Compiler = Poly.Compilation.HostCompilation;
using DbmsPack = Poly.Compilation.DbmsPack;

namespace Poly.Tests.DomainModeling.Lowering;

public partial class MinimalApiGeneratorTests {
    private static string WithPersistence(string poly) {
        if (poly.Contains("uses persistence", StringComparison.Ordinal))
            return poly;
        var nl = poly.IndexOf('\n');
        return nl < 0 ? poly : poly[..(nl + 1)] + "uses persistence\n" + poly[(nl + 1)..];
    }

    private static Domain ParseDomain(string poly) {
        poly = WithPersistence(poly);
        var ctx = TestCatalogs.Core.Authoring;
        var parser = new PolyDslParser(poly, ctx);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        if (!result.Succeeded) throw new InvalidOperationException("Domain evolution failed");
        return result.Root!;
    }

    /// <summary>Returns the rendered C# from the IR-backed MinimalApi generator.</summary>
    private static string Render(Domain d) =>
        GenerationAssertions.RenderMinimalApiHost(d);

    /// <summary>Returns the IR CompilationUnitNode for structural assertions.</summary>
    private static CompilationUnitNode IrUnit(Domain d) =>
        GenerationAssertions.MinimalApiIr(d);

    /// <summary>Honest HTTP seed: AddHostId("http"), not CompileMode.All inventing a host.</summary>
    private static Compiler CompilerWithHttpHost() =>
        new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds).AddHostId("http");

    /// <summary>
    /// The whole Program.cs for one entity with a natural key and an action, against its golden: the builder and its
    /// DbContext, the opt-in seed, the list, detail, create and action routes, the create DTO. One expectation instead
    /// of a test per token. Set <c>POLY_UPDATE_GOLDEN=1</c> to write it.
    /// </summary>
    [Test]
    public async Task Program_ForAKeyedEntityWithAnAction_MatchesTheGolden() {
        var d = ParseDomain("domain T\nItem: entity {\n  Sku: Text unique\n  Name: Text\n  Freeze: action { }\n}");
        var program = Render(d).Replace("\r\n", "\n", StringComparison.Ordinal);
        var golden = Path.Combine(GoldenDomains.RepoRoot, "src", "Poly.Tests", "DomainModeling", "Lowering", "Golden", "MinimalApi", "keyed_item_with_action.program.txt");
        if (Environment.GetEnvironmentVariable("POLY_UPDATE_GOLDEN") == "1") {
            Directory.CreateDirectory(Path.GetDirectoryName(golden)!);
            File.WriteAllText(golden, program);
        }
        await Assert.That(program).IsEqualTo(File.ReadAllText(golden).Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    [Test]
    public async Task Seed_IsOptIn_BehindTheConfigurationGate() {
        // #595: a generated host must not write placeholder rows into whatever database
        // it points at. The seed stays available, but only when the operator asks.
        var d = ParseDomain("domain T\nItem: entity { Name: Text }");

        await Assert.That(Render(d)).Contains("if (builder.Configuration.GetValue<bool>(\"SeedDemoData\"))");
    }

    /// <summary>The text of one route registration, from its line to the line that closes it: the handler body alone, so an
    /// assertion about what that route does cannot match another route's statement.</summary>
    private static string HandlerOf(string program, string mapping, string route) {
        var lines = program.Split('\n');
        var start = Array.FindIndex(lines, l => l.Contains($"{mapping}(\"{route}\"", StringComparison.Ordinal));
        if (start < 0)
            throw new InvalidOperationException($"No {mapping} for route '{route}'.");
        var end = Array.FindIndex(lines, start, l => l.TrimStart().StartsWith("});", StringComparison.Ordinal));
        if (end < 0)
            throw new InvalidOperationException($"The {mapping} for route '{route}' is not closed.");
        return string.Join("\n", lines[start..(end + 1)]);
    }

    /// <summary>#594: a GET of an entity returns it with its declared navigations loaded, as the simulator's `get`
    /// shows them: one level, every collection and every single link, on the detail route and for each row of a list. An
    /// entity with no navigation keeps its one-expression handler, so the loads appear only where there is something to
    /// load.</summary>
    [Test]
    public async Task Get_LoadsEveryDeclaredNavigation() {
        var d = ParseDomain("""
            domain Shop
            Line: public entity {
              Qty: Number
            }
            Note: public entity {
              Body: Text
            }
            Order: public entity {
              Code: Text
              lines: many Line
              note: Note optional
            }
            """);
        var program = Render(d);
        var detail = HandlerOf(program, "MapGet", "/api/orders/{id}");
        var list = HandlerOf(program, "MapGet", "/api/orders");

        await Assert.That(detail).Contains("AsNoTracking()");
        await Assert.That(detail).Contains("new OrderReadDto(");
        // The unread Lines collection is dropped from the entity but projected by its FK.
        await Assert.That(detail).Contains("db.Lines.Where(");
        await Assert.That(detail).Contains("new LineReadDto(line.Qty)");
        await Assert.That(detail).DoesNotContain("row.Lines");
        await Assert.That(detail).Contains("new NoteReadDto(");
        await Assert.That(detail.Contains("LoadAsync")).IsFalse();

        await Assert.That(list).Contains("AsNoTracking()");
        await Assert.That(list).Contains("new OrderReadDto(");
        await Assert.That(list).Contains("db.Lines.Where(");
        await Assert.That(list).Contains("new LineReadDto(line.Qty)");
        await Assert.That(list).DoesNotContain("row.Lines");
        await Assert.That(list).Contains("new NoteReadDto(");
        await Assert.That(list.Contains("LoadAsync")).IsFalse();

        // No navigation: still a no-tracking read DTO projection, never the tracked entity set.
        await Assert.That(program).Contains("app.MapGet(\"/api/lines\", async (TDbCtx db) => await db.Lines.AsNoTracking().SelectLineReadDto()");
    }

    /// <summary>#594, the to-one child route: a single aggregate child is returned as the reference itself, so its own
    /// navigations load on a local that may be empty — never as an iteration over a value that is not a collection.</summary>
    [Test]
    public async Task Get_ChildToOneRoute_LoadsTheChildsNavigations() {
        var d = ParseDomain("""
            domain Ship
            Region: public entity {
              Name: Text
            }
            Address: public entity {
              City: Text
              region: Region optional
            }
            Account: public entity {
              Name: Text
              hq: owned Address optional
            }
            """);
        var route = HandlerOf(Render(d), "MapGet", "/api/accounts/{id}/hq");

        await Assert.That(route).Contains("AsNoTracking()");
        await Assert.That(route).Contains("new AddressReadDto(");
        await Assert.That(route).Contains("new RegionReadDto(");
        await Assert.That(route.Contains("LoadAsync")).IsFalse();
        await Assert.That(route.Contains("parent.Hq.ToList()")).IsFalse();
    }

    [Test]
    public async Task List_Route_EnglishPlural() {
        // S19: the route segment pluralizes with English rules, not name + "s".
        var d = ParseDomain("""
            domain Col
            Address: entity {
              Line1: Text
              City: Text
            }
            """);
        var rendered = Render(d);
        await Assert.That(rendered).Contains("\"/api/addresses\"");
        await Assert.That(rendered.Contains("addresss")).IsFalse();
        await Assert.That(rendered).Contains("db.Addresses");
    }

    [Test]
    [Arguments("Address", "addresses")]
    [Arguments("Box", "boxes")]
    [Arguments("Blitz", "blitzes")]
    [Arguments("Batch", "batches")]
    [Arguments("Brush", "brushes")]
    [Arguments("Company", "companies")]
    [Arguments("Key", "keys")]
    [Arguments("Person", "people")]
    [Arguments("Orders", "orders")]
    public async Task List_Route_PluralizesByShape(string entity, string segment) {
        var d = ParseDomain($"domain T\n{entity}: entity {{ Name: Text }}");
        await Assert.That(Render(d)).Contains($"\"/api/{segment}\"");
    }

    [Test]
    public async Task Post_EntityWithoutNaturalKey_ReturnsCreatedWithTheShadowId() {
        // #589: `Item` has no natural key, so its route key is EF's shadow `Id`. The create publishes it as
        // the Location the client GETs next, instead of a 200 that names no row.
        var d = ParseDomain("domain T\nItem: entity { Name: Text }");
        var program = Render(d);

        await Assert.That(program).Contains("Results.Created(");
        await Assert.That(program).Contains("Property<int>(\"Id\").CurrentValue");
    }

    /// <summary>#588: the create DTO carries every settable property, not only the Required ones. A
    /// defaulted, optional or enum-defaulted value the client sends is otherwise silently dropped
    /// (Create keeps the default) while <c>poly_simulate</c> keeps it, so HTTP and simulation disagree.</summary>
    [Test]
    public async Task CreateDto_CarriesDefaultedOptionalAndEnumProperties() {
        var d = ParseDomain("""
            domain T
            Category: enum { Tools, Toys }
            Item: entity {
              Sku: Text unique length(3, 12)
              Stock: Number range(0, 100000) default(0)
              Cat: Category default(Tools)
              Note: Text optional length(0, 100)
            }
            """);
        var dto = IrUnit(d).FindType("ItemDto");
        await Assert.That(dto).IsNotNull();
        foreach (var name in new[] { "Sku", "Stock", "Cat", "Note" }) {
            await Assert.That(dto!.FindProperty(name)).IsNotNull().Because(name);
        }

        // A member the caller may omit is never [Required]: only a Required slot fails on null.
        foreach (var name in new[] { "Stock", "Cat", "Note" }) {
            var prop = dto!.FindProperty(name)!;
            var attributes = prop.Attributes ?? [];
            await Assert.That(attributes.Any(a => a.Name == "Required")).IsFalse().Because(name);
        }

        // And the route passes them to Create, so a supplied value reaches the model.
        var rendered = Render(d);
        foreach (var name in new[] { "dto.Stock", "dto.Cat", "dto.Note" }) {
            await Assert.That(rendered).Contains(name).Because(name);
        }
    }

    /// <summary>#1497: a prefixed generated identity is minted by Create and never travels on the
    /// create DTO or the seed's Create call.</summary>
    [Test]
    public async Task CreateDto_ExcludesGeneratedPrefixedIdentity() {
        var d = ParseDomain("""
            domain Ids
            Item: entity {
              Id: Text unique prefixed("item_")
              Label: Text
            }
            """);
        var dto = IrUnit(d).FindType("ItemDto");
        await Assert.That(dto).IsNotNull();
        await Assert.That(dto!.FindProperty("Id")).IsNull();
        await Assert.That(dto.FindProperty("Label")).IsNotNull();
        var rendered = Render(d);
        await Assert.That(rendered).DoesNotContain("dto.Id");
        await Assert.That(rendered).Contains("Ids.Item.Create(");
    }

    /// <summary>#641: an entity whose create DTO would have no members takes no body parameter. The
    /// route used to bind <c>CartDto</c> and never declare the record, so the generated Web project
    /// did not compile (CS0246) while poly reported success.</summary>
    [Test]
    public async Task CreateRoute_EntityWithNoCreateMembers_BindsNoBody() {
        var d = ParseDomain("""
            domain T
            Cart: entity { lines: many CartLine }
            CartLine: entity {
              cart: Cart
              N: Number
            }
            """);
        var rendered = Render(d);
        await Assert.That(rendered).DoesNotContain("CartDto");
        await Assert.That(rendered).Contains("app.MapPost(\"/api/carts\", async (TDbCtx db, CartActions actions)");
    }

    [Test]
    public async Task ActionEndpoint_CatchAllLogsTheExceptionAndAnswersProblem500() {
        // Text oracle: no fixture action can be made to throw at run time (the module reports every domain
        // failure as a result, and the unique registry already catches a duplicate key), so the catch-all
        // is pinned on the generated text. The 500 body carries no exception text; the log does.
        var d = ParseDomain("domain T\nItem: entity {\n  Name: Text\n  Freeze: action { }\n}");
        var rendered = Render(d);
        await Assert.That(rendered).Contains("catch (Exception ex)");
        await Assert.That(rendered).Contains("app.Logger.LogError(ex, \"Action {Action} failed\", \"Item.Freeze\");");
        await Assert.That(rendered).Contains("StatusProblem(500, \"Internal Server Error\")");
    }

    /// <summary>P-03 (A4): every action handler saves inside its <c>if (result.IsSuccess)</c> true-branch
    /// and nowhere else, and each action handler saves exactly once. The domain carries one non-void
    /// (Patron.CheckOut -> Loan) and one void (Loan.Return) action: no booting oracle fixture exercises the
    /// non-void arm, so this structural check is its only automated, PR-tier oracle.</summary>
    [Test]
    public async Task ActionHandlers_SaveOnlyInsideSuccessBranch() {
        var d = ParseDomain("""
            domain T
            Patron: entity {
              Email: Text unique
              loans: many Loan
              CheckOut: action -> Loan { create in loans { DueDate: 30 } }
            }
            Loan: entity {
              DueDate: Number
              borrower: Patron
              Return: action { }
            }
            """);
        var programRoot = CSharpSyntaxTree.ParseText(Render(d)).GetRoot();
        var handlers = new MinimalApiGenerator(
            d,
            TestCatalogs.Analyze(d),
            TestCatalogs.Analyze(d).GetMetadata<Poly.Extensions.Storage.StorageMappingMetadata>(d)!.Storage,
            Poly.DomainModeling.Analysis.BehaviorMetadata.From(d, TestCatalogs.Analyze(d)),
            TestCatalogs.Analyze(d).GetMetadata<Poly.DomainModeling.Analysis.OwnershipAggregateMetadata>(d)!.Aggregate).RenderHandlers("TDbCtx");
        var handlerRoot = CSharpSyntaxTree.ParseText(handlers).GetRoot();

        // Action routes are the MapPost routes below a route key: /api/x/{k}/action (create is /api/x).
        var actionRoutes = programRoot.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Where(i => i.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "MapPost" })
            .Where(i => i.ArgumentList.Arguments[0].Expression is LiteralExpressionSyntax literal
                && literal.IsKind(SyntaxKind.StringLiteralExpression)
                && literal.Token.ValueText.Split('/').Length >= 4)
            .ToList();
        await Assert.That(actionRoutes.Count).IsEqualTo(2);
        foreach (var route in actionRoutes) {
            var routeText = route.ToString();
            await Assert.That(routeText).DoesNotContain("SaveChangesAsync");
            await Assert.That(routeText).DoesNotContain("BumpVersions");
        }

        var saveCalls = handlerRoot.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Where(i => i.Expression.ToString().EndsWith("HandlerSupport.SaveAsync", StringComparison.Ordinal))
            .ToList();
        // Patron.Create + Patron.CheckOut; Loan.Return is a read-only action and omits the save.
        await Assert.That(saveCalls.Count).IsEqualTo(2);
        var sharedSaveCalls = handlerRoot.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Where(i => i.Expression.ToString().EndsWith("PolyRuntimeStorage.SaveAsync", StringComparison.Ordinal))
            .ToList();
        await Assert.That(sharedSaveCalls.Count).IsEqualTo(1); // one per-domain delegate into the shared helper
        var saveChanges = handlerRoot.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Where(i => i.Expression.ToString().EndsWith("db.SaveChangesAsync", StringComparison.Ordinal))
            .ToList();
        await Assert.That(saveChanges.Count).IsEqualTo(0); // the single SaveChanges path lives in Poly.Runtime
    }

    [Test]
    public async Task NoCommentStubsInIr() {
        var d = ParseDomain("domain T\nItem: entity { Name: Text }");
        var rendered = Render(d);
        await Assert.That(rendered.Contains("/* child")).IsFalse();
        await Assert.That(rendered.Contains("/* action")).IsFalse();
    }

    [Test]
    public async Task Create_MissingEntityStructureMetadata_Throws() {
        var d = ParseDomain("domain T\nItem: entity { Name: Text }");
        var analysis = TestCatalogs.Analyze(d);
        var storage = analysis.GetMetadata<StorageMappingMetadata>(d)!.Storage;
        var behavior = BehaviorMetadata.From(d, analysis);
        var aggregate = analysis.GetMetadata<OwnershipAggregateMetadata>(d)!.Aggregate;
        var item = d.Types.OfType<Entity>().First();
        analysis = analysis.WithoutMetadata<EntityStructureMetadata>(item);
        var gen = new MinimalApiGenerator(d, analysis, storage, behavior, aggregate);

        var ex = Assert.Throws<InvalidOperationException>(() => gen.GenerateCompilationUnit("TDbCtx"));
        await Assert.That(ex!.Message).Contains("EntityStructureMetadata is required");
    }

    [Test]
    public async Task Seed_AsyncReturnType_IsFullyQualified() {
        // S26: a domain entity named `Task` shadows System.Threading.Tasks.Task in the
        // emitted host unless the seed's return type is qualified.
        var d = ParseDomain("""
            domain T
            Task: entity {
              Label: Text
            }
            """);

        await Assert.That(Render(d)).Contains("System.Threading.Tasks.Task SeedAsync");
    }

    [Test]
    public async Task ValueSetUnion_PropagatesAllowedValuesToDtos() {
        // Transport: equals(v) value-set constraints propagate as [AllowedValues] — the
        // member must equal the pinned value. On the entity create DTO from the declared
        // constraint; on the action DTO implicitly from `assign Status to value`.
        var d = ParseDomain("""
            domain T
            Item: entity {
              Status: Text
              SetStatus: action (value: Text) {
                assign Status to value
              }
            }
            """);
        // The DSL does not author equals(...) value-set constraints, so inject the
        // model-level EqualityConstraint directly — the transport must still propagate it.
        var item = d.Types.OfType<Entity>().First();
        item = item with {
            Properties = item.Properties.Select(p => p.Name == "Status"
                ? new Property("Status", p.Type, [new EqualityConstraint("Active")])
                : p).ToList()
        };
        var types = d.Types.Select(t => ReferenceEquals(t, d.Types.OfType<Entity>().First()) ? item : t).ToList();
        var rendered = Render(d with { Types = types });

        await Assert.That(rendered).Contains("[AllowedValues(\"Active\")]\n    public string? Status { get; init; }");
        await Assert.That(rendered).Contains("[AllowedValues(\"Active\")]\n    public string Value { get; init; }");
    }

    [Test]
    public async Task NestedChildAction_SkipsUnreadParentReferencesAndCollectionLoads_UsesForeignKeyMembership() {
        var host = RenderHost("""
            domain RouteLoads
            uses http
            uses sqlite
            Owner: public entity key(Name) { Name: Text unique }
            Manager: public entity key(Name) { Name: Text unique }
            Parent: public entity key(Code) {
              Code: Text unique
              Title: Text
              owner: Owner optional
              manager: Manager optional
              children: many Child
              CheckManager: public action require manager Name != "" { }
              AddChild: public action (title: Text) { create in children { Title: title } }
            }
            Child: public entity {
              Title: Text
              parent: Parent
              Finish: public action { assign Title to Title }
            }
            """);
        var route = HandlerOf(host, "MapPost", "/api/parents/{code}/children/{id}/finish");

        await Assert.That(route).Contains("db.Entry(parentEntity).Reference(e => e.Manager).LoadAsync()");
        await Assert.That(route).DoesNotContain("Reference(e => e.Owner)");
        await Assert.That(route).DoesNotContain("Collection(e => e.Children)");
        await Assert.That(route).DoesNotContain("parentEntity.Children");
        await Assert.That(route).Contains("AnyAsync");
        await Assert.That(route).Contains("EF.Property<int>");
        await Assert.That(route).Contains("\"ParentId\"");
        await Assert.That(route.Split("AnyAsync").Length - 1).IsEqualTo(1);
    }

    [Test]
    public async Task NestedChildAction_WithDroppedParentCollection_UsesForeignKeyMembership() {
        var host = RenderHost("""
            domain RouteLoadsDropped
            uses http
            uses sqlite
            Parent: public entity key(Code) {
              Code: Text unique
              Title: Text
              children: many Child
            }
            Child: public entity {
              Title: Text
              parent: Parent
              Finish: public action { assign Title to Title }
            }
            """);
        var route = HandlerOf(host, "MapPost", "/api/parents/{code}/children/{id}/finish");

        await Assert.That(route).DoesNotContain("Collection(");
        await Assert.That(route).DoesNotContain("LoadAsync");
        await Assert.That(route).Contains("AnyAsync");
        await Assert.That(route).Contains("EF.Property<int>");
        await Assert.That(route).Contains("\"ParentId\"");
        await Assert.That(route.Split("AnyAsync").Length - 1).IsEqualTo(1);
    }

    [Test]
    public async Task ChildAction_Parameterized_DeclaresDto() {
        var d = ParseDomain("""
            domain T
            Warehouse: entity {
              Code: Text unique
              trucks: many Truck
            }
            Truck: entity {
              Vin: Text unique
              warehouse: Warehouse
              Load: action (weight: Number) {
                assign Vin to Vin
              }
            }
            """);
        var rendered = Render(d);
        await Assert.That(rendered).Contains("LoadDto dto");
        await Assert.That(rendered).Contains("dto.Weight");
    }

    [Test]
    public async Task ChildRoute_DuplicateKeyNames_Disambiguates() {
        var d = ParseDomain("""
            domain T
            Doctor: entity {
              Name: Text
              visits: many Visit
            }
            Visit: entity {
              Notes: Text
              doctor: Doctor
              Record: action (notes: Text) {
                assign Notes to notes
              }
            }
            """);
        var rendered = Render(d);
        await Assert.That(rendered.Contains("{id}/{id}")).IsFalse();
        await Assert.That(rendered).Contains("visitId");
    }

    [Test]
    public async Task ToOneChild_UnreadReference_UsesForeignKeyQueryNotCollection() {
        var d = ParseDomain("""
            domain T
            Doctor: entity {
              Name: Text unique
              schedule: one Schedule optional
            }
            Schedule: entity {
              Day: Text
              doctor: Doctor
              Open: action {
                assign Day to Day
              }
            }
            """);
        var rendered = Render(d);
        await Assert.That(rendered).DoesNotContain("Reference(");
        await Assert.That(rendered).DoesNotContain("Collection(e => e.Schedule)");
        await Assert.That(rendered).Contains("db.Schedules.Where(row => Microsoft.EntityFrameworkCore.EF.Property<int>(row, \"DoctorId\")");
        var route = HandlerOf(rendered, "MapPost", "/api/doctors/{name}/schedule/open");
        await Assert.That(route).DoesNotContain("Reference(");
        await Assert.That(route).Contains("EF.Property<int>");
    }

    /// <summary>A billing domain whose Ledger entity must never surface as a public route
    /// when consumed as a produced <c>contract internal</c> (pack-3b producer).</summary>
    private static Domain BillingSource() => ParseDomain("""
        domain billing

        ChargeRequest: public value {
          Amount: Number
          Currency: Text
        }

        Ledger: public entity {
          Charge: public action (request: ChargeRequest) {
          }
        }
        """);

    /// <summary>Parent domain with a root entity and a declared internal billing contract.</summary>
    private static Domain ParentWithBillingContract() => ParseDomain("""
        domain Parent
        Invoice: public entity {
          Number: Text unique
        }
        Billing: contract internal billing v1 {}
        """);

    [Test]
    public async Task HostContributor_ParentWithProducedBillingContract_EmitsCompositionRootOnly() {
        // pack-3c-2: Program.cs + demo.http flow through the artifact-contributor hook and
        // emit the composition root only. A produced internal billing contract contributes
        // value types + operation endpoints — never Ledger routes.
        var filled = new DomainSuite([BillingSource(), ParentWithBillingContract()])
            .FillInternalContracts(ParentWithBillingContract());

        var analysis = TestCatalogs.Analyze(filled);
        var session = DomainSession.Open(filled, TestCatalogs.Core);
        session.Lower(filled, analysis.RequireClean());

        var contributor = new MinimalApiHostArtifactContributor();
        var contribution = contributor.Contribute(filled, analysis, session.ArtifactCatalog);
        await Assert.That(contribution.Refusal).IsNull();
        var files = contribution.Artifacts;
        var program = ContributedFile.Text(files.Single(f =>
            f.Descriptor.Id.Type == ContributedFile.Type && ContributedFile.FileName(f) == "Program.cs"));
        var http = ContributedFile.Text(files.Single(f =>
            f.Descriptor.Id.Type == ContributedFile.Type && ContributedFile.FileName(f) == "demo.http"));

        // Root routes exist.
        await Assert.That(program.Contains("/api/invoices")).IsTrue();
        await Assert.That(http.Contains("/api/invoices")).IsTrue();
        // The produced billing contract's Ledger entity never becomes a public route.
        await Assert.That(program.Contains("Ledger")).IsFalse();
        await Assert.That(http.Contains("ledgers")).IsFalse();
    }

    [Test]
    public async Task Compile_All_ParentWithProducedBillingContract_DoesNotEmitLedgerRoutes() {
        // pack-3c-2 end-to-end: AddHostId("http") + CompileMode.All persistence seed;
        // a filled internal billing contract still yields composition-root-only output.
        var filled = new DomainSuite([BillingSource(), ParentWithBillingContract()])
            .FillInternalContracts(ParentWithBillingContract());
        var poly = new DomainDslPrinter().Print(filled);

        var result = CompilerWithHttpHost().Compile(poly, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue();

        var program = result.Files!.Single(f => f.FileName == "Program.cs").Source;
        await Assert.That(program.Contains("/api/invoices")).IsTrue();
        await Assert.That(program.Contains("/api/ledgers")).IsFalse();
    }

    [Test]
    public async Task Compile_All_BoundActionHandler_IsRefusedAtParse() {
        // Top-level `bind` was removed; the parser reports DSL0001 instead of routing.
        const string poly = """
            domain Shop

            Order: entity {
              Number: Text unique
              Pay: action (request: ChargeRequest) {
              }
            }

            Billing: contract internal billing v1 {
              ChargeRequest: value {
                Amount: Number
                Currency: Text
              }
              Charge: outbound operation ChargeRequest
            }

            ChargeOrder: bind Billing Charge to Pay request
            """;
        var result = Poly.Compilation.HostCompilation
            .CreateCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile(poly, "bound.poly");
        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Diagnostics.Any(d =>
            d.Code == "DSL0001" && d.IsError
            && d.Message.Contains("bind", StringComparison.Ordinal)
            && d.Message.Contains("removed", StringComparison.Ordinal)
            && d.Message.Contains("when", StringComparison.Ordinal))).IsTrue();
        await Assert.That(result.Files).IsEmpty();
    }

    [Test]
    public async Task SharedActionName_QualifiesDtosPerEntity() {
        // CRM seam: Log/AddLine exist on several entities AND on multiple stages of the
        // same entity (stage-scoped actions are listed once per declaring stage). A plain
        // {Action}Dto would emit duplicate type definitions in one Program.cs (CS0101);
        // the generator qualifies colliding action DTOs as {Entity}{Action}Dto, emits
        // one per (entity, action), and each endpoint binds its own.
        var d = ParseDomain("""
            domain T
            Quote: entity {
              Log: action (subject: Text) { }
            }
            Order: entity {
              Log: action (subject: Text) { }
            }
            Opportunity: entity {
              Draft: stage {
                Log: action (subject: Text) { }
                AddLine: action (sku: Text, qty: Number) { }
              }
              Open: stage {
                Log: action (subject: Text) { }
                AddLine: action (sku: Text, qty: Number) { }
              }
            }
            """);
        var unit = IrUnit(d);
        await Assert.That(unit.FindType("QuoteLogDto")).IsNotNull();
        await Assert.That(unit.FindType("OrderLogDto")).IsNotNull();
        await Assert.That(unit.FindType("OpportunityLogDto")).IsNotNull();
        await Assert.That(unit.FindType("OpportunityAddLineDto")).IsNotNull();
        await Assert.That(unit.FindType("LogDto")).IsNull();
        await Assert.That(unit.FindType("AddLineDto")).IsNull();
        // One DTO per (entity, action) — stage-scoped duplicates collapse.
        var types = unit.Types.Select(t => t.Name).ToList();
        await Assert.That(types.Count(n => n == "OpportunityLogDto")).IsEqualTo(1);
        await Assert.That(types.Count(n => n == "OpportunityAddLineDto")).IsEqualTo(1);
    }

    [Test]
    public async Task StageScopedAction_EmitsOneRoute_AndChildGetUsesRouteId() {
        var d = ParseDomain("""
            domain T
            Book: entity { Isbn: Text unique }
            Patron: entity {
              Email: Text unique
              loans: many Loan
            }
            Loan: entity {
              book: Book
              Active: stage { Return: action { } }
              Overdue: stage { Return: action { } }
            }
            """);
        var rendered = Render(d);
        const string route = "\"/api/patrons/{email}/loans/{id}/return\"";
        await Assert.That(CountOf(rendered, route)).IsEqualTo(1);
        await Assert.That(rendered).Contains("\"/api/patrons/{email}\"");
        await Assert.That(rendered).Contains("\"/api/books/{isbn}\"");
        await Assert.That(rendered).Contains("\"/api/patrons/{email}/loans/{id}\"");
        await Assert.That(rendered.Contains("Loans.FirstOrDefault()")).IsFalse();
        await Assert.That(rendered).Contains("FindAsync(id)");
        await Assert.That(rendered.Contains("FindAsync(isbn)")).IsFalse();
        await Assert.That(rendered.Contains("FindAsync(email)")).IsFalse();
        await Assert.That(rendered).Contains("row.Isbn == isbn");
        await Assert.That(rendered).Contains("row.Email == email");
    }

    [Test]
    public async Task ChildGet_NaturalKey_FiltersTheParentsCollection() {
        var d = ParseDomain("""
            domain T
            Book: entity { Isbn: Text unique }
            Patron: entity {
              Email: Text unique
              fines: many Fine
            }
            Fine: entity {
              Code: Text unique
              book: Book
            }
            """);
        var rendered = Render(d);
        await Assert.That(rendered).Contains("\"/api/patrons/{email}/fines/{code}\"");
        await Assert.That(rendered).Contains("row.Code == code");
        await Assert.That(rendered.Contains("Fines.FirstOrDefault()")).IsFalse();
    }

    [Test]
    public async Task ProgramEntity_DbAndHttp_DoNotCollideWithHostProgram() {
        const string poly = """
            domain Registration
            Program: public entity {
              Code: Text unique
              Name: Text
            }
            Student: public entity {
              Email: Text unique
              program: Program
            }
            """;

        var db = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds).Compile(poly, CompileMode.Db, DbmsPack.Sqlite);
        await Assert.That(db.Success).IsTrue();
        await Assert.That(db.Files!.Any(f => f.FileName == "Program.cs")).IsFalse();
        var entity = db.Files!.Single(f => f.FileName == "Program.Entity.cs").Source;
        await Assert.That(entity).Contains("namespace Registration;");
        await Assert.That(entity).Contains("class Program");
        await Assert.That(db.Files!.Single(f => f.FileName == "Registration" + "DbContext.cs").Source)
            .Contains("namespace Registration;");
        await Assert.That(db.Files!.Single(f => f.FileName == "Student.cs").Source)
            .Contains("namespace Registration;");

        var http = CompilerWithHttpHost().Compile(poly, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(http.Success).IsTrue();
        await Assert.That(http.Files!.Count(f => f.FileName == "Program.cs")).IsEqualTo(1);
        await Assert.That(http.Files!.Any(f => f.FileName == "Program.Entity.cs")).IsTrue();
        var host = http.Files!.Single(f => f.FileName == "Program.cs").Source;
        await Assert.That(host).Contains("using Registration;");
        await Assert.That(host).Contains("Registration.Program");
        await Assert.That(host).DoesNotContain("Poly.Generated");

        var errors = CompileHost(http.Files!);
        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task EntityNamedLikeItsDomain_HostQualifiesItAndCompiles() {
        // A bare `Library` in the host (global scope, `using Library;`) binds to the namespace, not the entity.
        const string poly = """
            domain Library
            Library: public entity {
              Code: Text unique
              Name: Text
            }
            Shelf: public entity {
              Label: Text unique
              library: Library
            }
            """;

        var http = CompilerWithHttpHost().Compile(poly, CompileMode.All, DbmsPack.Sqlite);

        await Assert.That(http.Success).IsTrue();
        var host = http.Files!.Single(f => f.FileName == "Program.cs").Source;
        await Assert.That(host).Contains("using Library;");
        await Assert.That(host).Contains("Library.Library");
        var errors = CompileHost(http.Files!);
        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task EntityNamedLikeAnImportedBclType_HostQualifiesItAndCompiles() {
        // The host imports System.Threading.Tasks and the domain namespace: a bare `Task` is ambiguous (CS0104).
        // Red tail from the Desk658 oracle fixture before the fix: "'Task' is an ambiguous reference between
        // 'Desk.Task' and 'System.Threading.Tasks.Task'".
        const string poly = """
            domain Desk
            Project: public entity {
              Key: Text unique
              tasks: many Task
            }
            Task: public entity {
              Title: Text unique
            }
            """;

        var http = CompilerWithHttpHost().Compile(poly, CompileMode.All, DbmsPack.Sqlite);

        await Assert.That(http.Success).IsTrue();
        await Assert.That(http.Files!.Single(f => f.FileName == "Program.cs").Source).Contains("Desk.Task");
        await Assert.That(CompileHost(http.Files!)).IsEmpty();
    }

    [Test]
    public async Task Generate_WatcherRestore_CompilesWithEntitiesNamedLikeItsTypes() {
        const string poly = """
            domain Clash
            EF: public entity {
              Code: Text unique
              Open: stage { Fire: action { transition to Done } }
              Done: stage { }
            }
            Queue: public entity {
              Code: Text unique
              Seen: Number default(0)
              efs: many EF
              sets: many HashSet
              when efs Done { assign Seen to Seen + 1 }
              when sets Done { assign Seen to Seen + 1 }
            }
            HashSet: public entity {
              Code: Text unique
              Open: stage { Fire: action { transition to Done } }
              Done: stage { }
            }
            """;

        var http = CompilerWithHttpHost().Compile(poly, CompileMode.All, DbmsPack.Sqlite);

        await Assert.That(http.Success).IsTrue();
        var hostSource = http.Files!.Single(f => f.FileName == "Program.cs").Source;
        await Assert.That(hostSource).DoesNotContain("RestoreSubscribersAsync");
        await Assert.That(hostSource).Contains("AddScoped<EFActions>()");
        await Assert.That(CompileHost(http.Files!)).IsEmpty();
    }

    [Test]
    public async Task EnumNamedLikeAnImportedBclType_HostQualifiesEveryReferenceAndCompiles() {
        // typeof(DayOfWeek) in [EnumDataType] and the seed DayOfWeek.Mon must be qualified like the property type.
        const string poly = """
            domain Roster
            DayOfWeek: public enum { Mon, Tue }
            Shift: public entity {
              Code: Text unique
              Day: DayOfWeek
            }
            """;

        var http = CompilerWithHttpHost().Compile(poly, CompileMode.All, DbmsPack.Sqlite);

        await Assert.That(http.Success).IsTrue();
        var host = http.Files!.Single(f => f.FileName == "Program.cs").Source;
        var dtos = http.Files!.Single(f => f.FileName.EndsWith("Dtos.cs", StringComparison.Ordinal)).Source;
        await Assert.That(dtos).Contains("typeof(DayOfWeek)");
        await Assert.That(host).Contains("Roster.DayOfWeek.Mon");
        await Assert.That(CompileHost(http.Files!)).IsEmpty();
    }

    [Test]
    public async Task EnumNamedLikeAKeyword_NullableDtoMemberKeepsItsEscapeAndCompiles() {
        // L-08b half 2 fix round: the nullable DTO member must print Kw.@event?, not Kw.event?.
        const string poly = """
            domain Kw
            event: public enum { A, B }
            Thing: public entity {
              Name: Text unique
              Kind: event
            }
            """;

        var http = CompilerWithHttpHost().Compile(poly, CompileMode.All, DbmsPack.Sqlite);

        await Assert.That(http.Success).IsTrue();
        var dtos = http.Files!.Single(f => f.FileName.EndsWith("Dtos.cs", StringComparison.Ordinal)).Source;
        await Assert.That(dtos).Contains("@event? Kind");
        await Assert.That(CompileHost(http.Files!)).IsEmpty();
    }

    /// <summary>E-10a (#924): the hosts' own names reach C# through the expression position too.</summary>
    [Test]
    [Arguments("event: enum { A, B }\n            Thing: entity {\n              Name: Text unique\n              Kind: event\n            }")]
    [Arguments("class: entity {\n              Name: Text unique\n            }")]
    [Arguments("class: entity {\n              Name: Text unique\n              things: many Thing\n            }\n            Thing: entity {\n              Name: Text unique\n              owner: class\n            }")]
    public async Task KeywordNamedTypes_HostAndPlainExportCompile(string body) {
        var poly = "domain Kw\n            uses sqlite\n            " + body;

        var db = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds).Compile(poly, CompileMode.Db, DbmsPack.Sqlite);
        await Assert.That(db.Success).IsTrue();
        await Assert.That(CompileHost(db.Files!).Where(e => !e.Contains("CS5001", StringComparison.Ordinal))).IsEmpty();

        var http = CompilerWithHttpHost().Compile(poly, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(http.Success).IsTrue();
        await Assert.That(CompileHost(http.Files!)).IsEmpty();
    }

    [Test]
    public async Task KeywordNamedEnum_SimulatorAndGeneratedCSharpAgreeOnACreateAndAnAction() {
        var scenario = ParityScenario.FromDsl("""
            domain Kw
            uses persistence
            event: enum { A, B }
            Thing: entity {
              Name: Text unique
              Kind: event
              Flip: action { assign Kind to "B" }
            }
            """, "KeywordEnumParity");

        var outcomes = await scenario.AssertAgree(side => {
            side.Create("Thing", ("Name", "a"), ("Kind", "A"));
            side.Invoke("Flip");
        });

        await Assert.That(outcomes.Select(o => o.Success)).IsEquivalentTo([true, true]);
        await Assert.That(outcomes[1].State["Kind"]).IsEqualTo("B");
    }

    [Test]
    public async Task KeywordNamedEntity_SimulatorAndGeneratedCSharpAgreeOnACreateAndAnAction() {
        var scenario = ParityScenario.FromDsl("""
            domain Kw
            uses persistence
            class: entity {
              Name: Text unique
              Done: Boolean default(false)
              Finish: action { assign Done to true }
            }
            """, "KeywordEntityParity");

        var outcomes = await scenario.AssertAgree(side => {
            side.Create("class", ("Name", "a"));
            side.Invoke("Finish");
        });

        await Assert.That(outcomes.Select(o => o.Success)).IsEquivalentTo([true, true]);
        await Assert.That(outcomes[1].State["Done"]).IsEqualTo("True");
    }

    /// <summary>E-10a (#923): a primitive type of a library (the temporal <c>DateTime</c>) is not a generated
    /// domain type, so the host never namespace-qualifies it.</summary>
    [Test]
    public async Task RequiredTemporalMembers_HostCompiles() {
        const string poly = """
            domain Shop
            uses temporal
            uses sqlite
            uses http
            Thing: public entity {
              Name: Text unique
              Dt: DateTime
              Tm: Time
              Du: Duration
            }
            """;

        var http = CompilerWithHttpHost().Compile(poly, CompileMode.All, DbmsPack.Sqlite);

        await Assert.That(http.Success).IsTrue();
        await Assert.That(http.Files!.Single(f => f.FileName == "Program.cs").Source).DoesNotContain("Shop.DateTime");
        await Assert.That(CompileHost(http.Files!)).IsEmpty();
    }

    /// <summary>#905: a Binary member is <c>byte[]</c> in the generated host, encoded as base64 by System.Text.Json.
    /// Red tail before the fix: the seed passed <c>"Sample"</c> where <c>Create</c> takes <c>byte[]?</c>
    /// (<c>CS1503: cannot convert from 'string' to 'byte[]?'</c>), and the module's property carried no
    /// initializer (<c>CS8618</c> on <c>Data</c>).</summary>
    [Test]
    public async Task BinaryMember_DtoBindsByteArray_HostCompiles() {
        const string poly = """
            domain S
            uses sqlite
            uses http
            Blob: public entity {
              Code: Text unique
              Data: Binary
            }
            """;

        var http = CompilerWithHttpHost().Compile(poly, CompileMode.All, DbmsPack.Sqlite);

        await Assert.That(http.Success).IsTrue();
        await Assert.That(http.Files!.Single(f => f.FileName.EndsWith("Dtos.cs", StringComparison.Ordinal)).Source)
            .Contains("public byte[]? Data { get; init; }");
        await Assert.That(CompileHost(http.Files!)).IsEmpty();
    }

    /// <summary>#905 follow-through: a Binary route key reaches the host as a path segment that cannot bind, and its
    /// <c>Location</c> would be <c>byte[].ToString()</c>. The host refuses it when the app is generated rather than
    /// serving a key no route can find. Red tail: no refusal — the host compiled a <c>byte[] code</c> route parameter.</summary>
    [Test]
    public async Task BinaryRouteKey_IsRefused_WhenTheHostIsGenerated() {
        const string poly = """
            domain S
            uses sqlite
            uses http
            Blob: public entity {
              Code: Binary unique
              Data: Text
            }
            """;

        var http = CompilerWithHttpHost().Compile(poly, CompileMode.All, DbmsPack.Sqlite);

        await Assert.That(http.Success).IsFalse();
        var errors = string.Join("; ", http.Errors ?? []);
        await Assert.That(errors).Contains("'Blob'");
        await Assert.That(errors).Contains("'Code'");
    }

    /// <summary>#1286 review: the public generator API stays fail-closed on a Binary route key instead of
    /// returning a partial host missing the refused entity and every entity after it. The unrelated
    /// following entity makes a truncated result visible if the throw regresses.</summary>
    [Test]
    public async Task BinaryRouteKey_PublicGenerateAndGenerateCompilationUnit_ThrowInvalidOperation() {
        const string poly = """
            domain S
            uses sqlite
            uses http
            Blob: public entity {
              Code: Binary unique
              Data: Text
            }
            Note: public entity {
              Name: Text unique
            }
            """;
        var compiler = new PolyCompiler(ProductCatalog.Catalog, new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds));
        var analyzed = compiler.Analyze(poly, "binary-key.poly");
        await Assert.That(analyzed.Succeeded).IsTrue();
        var domain = analyzed.Domain!;
        var analysis = analyzed.Analysis!;
        var storage = analysis.GetMetadata<StorageMappingMetadata>(domain)!.Storage;
        var behavior = BehaviorMetadata.From(domain, analysis);
        var aggregate = analysis.GetMetadata<OwnershipAggregateMetadata>(domain)!.Aggregate;
        MinimalApiGenerator NewGenerator() => new(domain, analysis, storage, behavior, aggregate);

        Assert.Throws<InvalidOperationException>(() => NewGenerator().GenerateCompilationUnit("SDbCtx"));
        Assert.Throws<InvalidOperationException>(() => NewGenerator().GenerateHostFiles("SDbCtx"));
    }

    [Test]
    public async Task ActionParameterOfDateTime_HostCompiles() {
        const string poly = """
            domain Shop
            uses temporal
            uses sqlite
            uses http
            Thing: public entity {
              Name: Text unique
              Book: public action (at: DateTime) { }
            }
            """;

        var http = CompilerWithHttpHost().Compile(poly, CompileMode.All, DbmsPack.Sqlite);

        await Assert.That(http.Success).IsTrue();
        await Assert.That(CompileHost(http.Files!)).IsEmpty();
    }

    /// <summary>An entity whose create takes an entity-typed property gets no POST route and no DTO, not a route
    /// that always answers 400. The DSL cannot declare that property (a defaulted or optional one), so an
    /// API-built model is the only oracle there is; there is no running-app test for it.</summary>
    [Test]
    public async Task EntityWithEntityTypedProperty_HasNoPostRoute() {
        var domain = new Domain("T", [
            new Entity("Other", [new Property("Name", new DomainTypeReference("Text"), [])], [], [], []),
            new Entity("Item", [
                new Property("Sku", new DomainTypeReference("Text"), []),
                new Property("Peer", new DomainTypeReference("Other"), [new DefaultValueConstraint(new Literal(1))]),
            ], [], [], []),
        ]) { Extensions = ["persistence"] };

        var rendered = Render(domain);

        // Controls: the entity next to it has its POST route and DTO, and the entity itself is listed.
        await Assert.That(rendered).Contains("MapPost(\"/api/others\"");
        await Assert.That(rendered).Contains("OtherDto");
        await Assert.That(rendered).Contains("MapGet(\"/api/items\"");
        await Assert.That(rendered).DoesNotContain("MapPost(\"/api/items\"");
        await Assert.That(rendered).DoesNotContain("record ItemDto");
    }

    /// <summary>L-15a (#683): an entity with a required link and no parent is an aggregate root, but its
    /// <c>Create</c> answers Required whenever the link is absent, and a POST body cannot carry one. So it gets
    /// no POST route, no create DTO and no seed row; the entity next to it keeps all three.</summary>
    [Test]
    public async Task EntityWithRequiredLink_HasNoPostRouteAndNoSeedRow() {
        var rendered = Render(ParseDomain("""
            domain Shop
            Customer: entity { Name: Text }
            Order: entity {
              Number: Text
              customer: Customer
            }
            """));

        await Assert.That(rendered).Contains("MapPost(\"/api/customers\"");
        await Assert.That(rendered).Contains("MapGet(\"/api/orders\"");
        await Assert.That(rendered).DoesNotContain("MapPost(\"/api/orders\"");
        await Assert.That(rendered).DoesNotContain("OrderDto");
        await Assert.That(rendered).Contains("Shop.Customer.Create(\"Sample\")");
        await Assert.That(rendered).DoesNotContain("Shop.Order.Create(");
    }

    /// <summary>#1596: a child whose Create attaches into its owning parent's collection is internal and created
    /// only through the parent's declared action, so it gets no direct POST route or create DTO.</summary>
    [Test]
    public async Task ChildCreatedInParentCollection_HasNoPostRouteOrDto() {
        var rendered = Render(ParseDomain("""
            domain Shop
            Cart: entity key(Id) {
              Id: Text unique
              items: many Item
              AddItem: action (code: Text) { create in items { Code: code } }
            }
            Item: entity key(Id) {
              Id: Text unique prefixed("item_")
              Code: Text
              cart: Cart
            }
            """));

        await Assert.That(rendered).Contains("MapPost(\"/api/carts\"");
        await Assert.That(rendered).Contains("CartDto");
        await Assert.That(rendered).DoesNotContain("MapPost(\"/api/items\"");
        await Assert.That(rendered).DoesNotContain("record ItemDto");
    }

    [Test]
    public async Task GeneratedHost_ParsesNoFailureText() {
        var rendered = Render(ParseDomain("""
            domain T
            Item: entity { Name: Text }
            """));
        // Positive control: the typed path is present.
        await Assert.That(rendered).Contains("DomainFailureStatus.Http");
        await Assert.That(rendered).Contains("Results.Problem");
        // No failure text is read: not the old matching strings, not the old status function, not the shim.
        await Assert.That(rendered).DoesNotContain("Unique constraint");
        await Assert.That(rendered).DoesNotContain("already has a target");
        await Assert.That(rendered).DoesNotContain("FailureStatus(");
        await Assert.That(rendered).DoesNotContain("ErrorMessage");
        await Assert.That(rendered).DoesNotContain("Results.BadRequest");
        await Assert.That(rendered).DoesNotContain("Results.NotFound");
        await Assert.That(rendered).DoesNotContain("Results.Conflict");
    }

    [Test]
    public async Task ActionDto_PropertiesArePascalCase() {
        var rendered = Render(ParseDomain("""
            domain T
            Lead: entity { Email: Text unique }
            Account: entity {
              Name: Text
              PlaceHq: action (city: Text, region: Text) { }
              ConvertLead: action (lead: Lead) { }
            }
            """));
        await Assert.That(rendered).Contains("public string City");
        await Assert.That(rendered).Contains("public string Region");
        // An entity argument is the target's key and nullable since #940 (`Lead.Email` is the key): an absent key is
        // null — 404 — and not the key type's default, which a row could carry.
        await Assert.That(rendered).Contains("public string? LeadId");
        await Assert.That(rendered).Contains("dto.City");
        await Assert.That(rendered).Contains("dto.LeadId");
        await Assert.That(rendered.Contains("public string city")).IsFalse();
        await Assert.That(rendered.Contains("dto.leadId")).IsFalse();
    }

    /// <summary>#940/#1646: an action's entity argument is typed as the target's route key, not a string. A shadow key is
    /// <c>int?</c> and a Number key <c>long?</c>, so the lookup compares and binds against the column; and an absent
    /// key is the host's 404 instead of reaching <c>FindAsync(null)</c>. The handler takes the nullable key once and
    /// resolves the tracked entity in its own DbContext; the endpoint forwards the DTO key without loading the entity.</summary>
    [Test]
    public async Task ActionDto_EntityArgumentIsTheTargetsRouteKey() {
        var rendered = Render(ParseDomain("""
            domain T
            Ticket: entity { Seq: Number unique }
            Member: entity { Label: Text }
            Student: entity {
              Email: Text unique
              Join: action (ticket: Ticket) { }
              Pass: action (member: Member) { }
            }
            """));
        await Assert.That(rendered).Contains("public long? TicketId");
        await Assert.That(rendered).Contains("public int? MemberId");
        await Assert.That(rendered.Contains("public string TicketId")).IsFalse();
        await Assert.That(rendered).Contains("if (dto.TicketId == null)");
        await Assert.That(rendered).Contains("if (dto.MemberId == null)");
        await Assert.That(rendered).Contains("await actions.JoinAsync(email, dto.TicketId)");
        await Assert.That(rendered).Contains("await actions.PassAsync(email, dto.MemberId)");
        await Assert.That(rendered).DoesNotContain("await db.Tickets.FirstOrDefaultAsync(e => e.Seq == dto.TicketId)");
        await Assert.That(rendered).DoesNotContain("await db.Members.FindAsync(dto.MemberId)");
    }

    [Test]
    public async Task CreatedUri_DropsToStringOnStringKey() {
        var rendered = Render(ParseDomain("""
            domain T
            Item: entity { Sku: Text unique }
            """));
        await Assert.That(rendered).Contains("Value.Sku");
        await Assert.That(rendered.Contains("Sku.ToString()")).IsFalse();
    }

    [Test]
    public async Task CreatedUri_FormatsNonStringKeyInvariantlyAndEscaped() {
        var rendered = Render(ParseDomain("""
            domain T
            Item: entity { Code: Number unique }
            """));
        await Assert.That(rendered).Contains(
            "System.Uri.EscapeDataString(System.Convert.ToString(itemResult.Value.Code, System.Globalization.CultureInfo.InvariantCulture))");
    }

    private static int CountOf(string text, string value) {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0) {
            count++;
            index += value.Length;
        }
        return count;
    }

    [Test]
    public async Task SupportTypeNamedEntities_HttpHost_CompilesWithWarningsAsErrors() {
        // A generated app imports Poly.Runtime; an entity named after every support type must not
        // collide with the support scaffold the app also compiles.
        var names = new[] {
            "KeyCodec", "DomainFailure", "DomainFailureKind",
            "DomainFailureStatus", "IDomainResult", "IStoragePort",
        };
        var poly = new System.Text.StringBuilder("domain Collide\nuses http\nuses storage\nuses sqlite\n\n");
        foreach (var name in names) {
            poly.Append(name).Append(": public entity {\n")
                .Append("  Code: Text unique\n")
                .Append("  Qty: Number range(0, 10) default(0)\n")
                .Append("  Bump: action { assign Qty to 3 }\n")
                .Append("}\n");
        }
        var result = CompilerWithHttpHost().Compile(poly.ToString(), CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Errors ?? []));
        var errors = CompileHost(result.Files!, warningsAsErrors: true);
        await Assert.That(errors).IsEmpty().Because(string.Join("\n", errors));
    }

    private static string[] CompileHost(IReadOnlyList<(string FileName, string Source)> files, bool warningsAsErrors = false) {
        var trees = files
            .Where(f => f.FileName.EndsWith(".cs", StringComparison.Ordinal))
            .Select(f => CSharpSyntaxTree.ParseText(f.Source, path: f.FileName));
        var options = new CSharpCompilationOptions(OutputKind.ConsoleApplication);
        if (warningsAsErrors)
            options = options.WithGeneralDiagnosticOption(ReportDiagnostic.Error);
        var compilation = CSharpCompilation.Create(
            "ProgramEntityHost",
            trees,
            RoslynReferences.Host,
            options);
        return compilation.GetDiagnostics()
            .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .Select(d => $"{d.Location.SourceTree?.FilePath}: {d}")
            .ToArray();
    }

    // ── S-decl: the schema id in the generated host ─────────────────

    private const string CounterHeader = "domain Counter\nuses http\nuses sqlite\n";

    private const string CounterBody = """
        Tally: entity {
          Name: Text unique length(1, 20)
          N: Number default(0) range(0, 1000000)
          Bump: action { assign N to N + 1 }
        }
        """;

    private static string HostProgram(string poly) {
        var result = new PolyCompiler(ProductCatalog.Catalog, new SessionOptions(ProductCatalog.Catalog, ProductCatalog.AuthoringSeed))
            .Compile(poly, "Counter.poly", CancellationToken.None);
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        return result.Files.Single(f => f.FileName == "Program.cs").Source;
    }

    private static int? SchemaIdOf(string poly) {
        var match = System.Text.RegularExpressions.Regex.Match(HostProgram(poly), @"var schemaId = (\d+);");
        return match.Success ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    [Test]
    public async Task SchemaId_TwoGenerations_AreIdentical_AndPositive() {
        var first = SchemaIdOf(CounterHeader + CounterBody);
        var second = SchemaIdOf(CounterHeader + CounterBody);

        await Assert.That(first).IsNotNull();
        await Assert.That(first).IsEqualTo(second);
        await Assert.That(first!.Value).IsGreaterThan(0);
    }

    [Test]
    [Arguments("a required property is added", "Tally: entity {\n  Name: Text unique length(1, 20)\n  N: Number default(0) range(0, 1000000)\n  Label: Text length(1, 10)\n  Bump: action { assign N to N + 1 }\n}")]
    [Arguments("a property is renamed", "Tally: entity {\n  Name: Text unique length(1, 20)\n  Count: Number default(0) range(0, 1000000)\n  Bump: action { assign Count to Count + 1 }\n}")]
    [Arguments("an entity is added", CounterBody + "\nOther: entity {\n  Code: Text length(1, 5)\n}")]
    [Arguments("a Number becomes optional", "Tally: entity {\n  Name: Text unique length(1, 20)\n  N: Number optional range(0, 1000000)\n  Bump: action { assign N to N + 1 }\n}")]
    [Arguments("a unique index is dropped", "Tally: entity {\n  Name: Text length(1, 20)\n  N: Number default(0) range(0, 1000000)\n  Bump: action { assign N to N + 1 }\n}")]
    [Arguments("a length bound changes", "Tally: entity {\n  Name: Text unique length(1, 30)\n  N: Number default(0) range(0, 1000000)\n  Bump: action { assign N to N + 1 }\n}")]
    [Arguments("a link is added", CounterBody + "\nOwner: entity {\n  Code: Text length(1, 5)\n  tallies: many Tally\n}")]
    [Arguments("a stage is added", "Tally: entity {\n  Name: Text unique length(1, 20)\n  N: Number default(0) range(0, 1000000)\n  Bump: action { assign N to N + 1 }\n  Open: stage { Close: action { transition to Done } }\n  Done: stage { }\n}")]
    [Arguments("a column is removed", "Tally: entity {\n  Name: Text unique length(1, 20)\n}")]
    [Arguments("a Number becomes a Decimal", "Tally: entity {\n  Name: Text unique length(1, 20)\n  N: Decimal default(0) range(0, 1000000)\n  Bump: action { assign N to N + 1 }\n}")]
    [Arguments("an entity is renamed", "Count: entity {\n  Name: Text unique length(1, 20)\n  N: Number default(0) range(0, 1000000)\n  Bump: action { assign N to N + 1 }\n}")]
    [Arguments("a table name is set", "Tally: entity table(\"TALLY_ROWS\") {\n  Name: Text unique length(1, 20)\n  N: Number default(0) range(0, 1000000)\n  Bump: action { assign N to N + 1 }\n}")]
    public async Task SchemaId_SchemaChange_Differs(string change, string body) {
        var baseline = SchemaIdOf(CounterHeader + CounterBody);
        var changed = SchemaIdOf(CounterHeader + body);

        await Assert.That(changed).IsNotNull().Because(change);
        await Assert.That(changed).IsNotEqualTo(baseline).Because(change);
    }

    private const string Tally1 = "Tally: entity {\n  Name: Text unique length(1, 20)\n";

    [Test]
    [Arguments("Date becomes DateTime", Tally1 + "  When: Date optional\n}", Tally1 + "  When: DateTime optional\n}")]
    [Arguments("Text becomes an enum", Tally1 + "  Kind: Text optional\n}", "Level: enum { Low, High }\n" + Tally1 + "  Kind: Level optional\n}")]
    // The CHECK constraint is emitted only for a range the analysis proves; an action that writes N from a free parameter
    // removes the proof, so the CHECK goes: a real schema difference (the guide says so).
    [Arguments("an action changes whether a range is proven", "Tally: entity {\n  Name: Text unique length(1, 20)\n  N: Number default(0) range(0, 10)\n}", "Tally: entity {\n  Name: Text unique length(1, 20)\n  N: Number default(0) range(0, 10)\n  Set: action (v: Number) { assign N to v }\n}")]
    [Arguments("a stage is removed", Tally1 + "  Open: stage { Close: action { transition to Done } }\n  Done: stage { }\n}", Tally1 + "}")]
    [Arguments("a navigation is removed", Tally1 + "}\nOwner: entity {\n  Code: Text unique\n  tallies: many Tally\n}", Tally1 + "}\nOwner: entity {\n  Code: Text unique\n}")]
    [Arguments("a link becomes owned", Tally1 + "}\nOwner: entity {\n  Code: Text unique\n  tallies: many Tally\n}", Tally1 + "}\nOwner: entity {\n  Code: Text unique\n  tallies: many owned Tally\n}")]
    [Arguments("an entity is removed", Tally1 + "}\nOther: entity {\n  Code: Text unique\n}", Tally1 + "}")]
    [Arguments("an enum reorder", "Level: enum { Low, High }\n" + Tally1 + "  Kind: Level optional\n}", "Level: enum { High, Low }\n" + Tally1 + "  Kind: Level optional\n}")]
    [Arguments("an enum member inserted", "Level: enum { Low, High }\n" + Tally1 + "  Kind: Level optional\n}", "Level: enum { Low, Medium, High }\n" + Tally1 + "  Kind: Level optional\n}")]
    [Arguments("a stage reorder", Tally1 + "  Open: stage { Close: action { transition to Done } }\n  Done: stage { }\n}", Tally1 + "  Done: stage { }\n  Open: stage { Close: action { transition to Done } }\n}")]
    public async Task SchemaId_BetweenTwoDocuments_Differs(string change, string a, string b) {
        await Assert.That(SchemaIdOf(CounterHeader + b)).IsNotEqualTo(SchemaIdOf(CounterHeader + a)).Because(change);
    }

    /// <summary>A single-column <c>key(...)</c> over an already-unique column changes no table or index:
    /// the column's own unique index already enforces it, so the schema id stays.</summary>
    [Test]
    public async Task SchemaId_KeyDesignationChange_HasNoDatabaseEffect_SoTheIdStays() {
        var a = CounterHeader + "Tally: entity key(Name) {\n  Name: Text unique length(1, 20)\n  Code: Text unique length(1, 20)\n}";
        var b = CounterHeader + "Tally: entity key(Code) {\n  Name: Text unique length(1, 20)\n  Code: Text unique length(1, 20)\n}";

        await Assert.That(SchemaIdOf(b)).IsEqualTo(SchemaIdOf(a));
    }

    [Test]
    public async Task SchemaId_LineEndings_AreNormalisedBeforeHashing() {
        var unix = "poly-schema-id/1\nb.Property<int>(\"Id\");\nb.HasKey(\"Id\");\n";
        var windows = unix.Replace("\n", "\r\n", StringComparison.Ordinal);

        await Assert.That(MinimalApiGenerator.FoldSchemaId(MinimalApiGenerator.NormalizeSchemaIdInput(windows)))
            .IsEqualTo(MinimalApiGenerator.FoldSchemaId(MinimalApiGenerator.NormalizeSchemaIdInput(unix)));
        await Assert.That(MinimalApiGenerator.NormalizeSchemaIdInput(windows)).IsEqualTo(unix);
    }

    [Test]
    [Arguments("an action body", "Tally: entity {\n  Name: Text unique length(1, 20)\n  N: Number default(0) range(0, 1000000)\n  Bump: action { assign N to N + 2 }\n}")]
    [Arguments("an action is added", "Tally: entity {\n  Name: Text unique length(1, 20)\n  N: Number default(0) range(0, 1000000)\n  Bump: action { assign N to N + 1 }\n  Reset: action { assign N to 0 }\n}")]
    [Arguments("a policy is added", "Tally: entity {\n  Name: Text unique length(1, 20)\n  N: Number default(0) range(0, 1000000)\n  Positive: policy { N > 0 }\n  Bump: action { assign N to N + 1 }\n}")]
    [Arguments("a comment", "// a note\nTally: entity {\n  // another\n  Name: Text unique length(1, 20)\n  N: Number default(0) range(0, 1000000)\n  Bump: action { assign N to N + 1 }\n}")]
    public async Task SchemaId_NonSchemaChange_Unchanged(string change, string body) {
        var baseline = SchemaIdOf(CounterHeader + CounterBody);
        var changed = SchemaIdOf(CounterHeader + body);

        await Assert.That(changed).IsEqualTo(baseline).Because(change);
    }

    [Test]
    public async Task SchemaId_SqliteHost_CreatedSetsIt_ExistingIsCompared_AndNamesTheFile() {
        var program = HostProgram(CounterHeader + CounterBody);

        await Assert.That(program).Contains("var created = await db.Database.EnsureCreatedAsync();");
        await Assert.That(program).Contains("PRAGMA user_version");
        await Assert.That(program).Contains("different version of the model");
        await Assert.That(program.IndexOf("different version of the model", StringComparison.Ordinal))
            .IsLessThan(program.IndexOf("SeedAsync(db)", StringComparison.Ordinal));
    }

    [Test]
    [Arguments("uses persistence")]
    [Arguments("uses sqlserver")]
    public async Task SchemaId_NonSqliteHost_HasNoCheck(string store) {
        var program = HostProgram("domain Counter\nuses http\n" + store + "\n" + CounterBody);

        await Assert.That(program).DoesNotContain("user_version");
        await Assert.That(program).DoesNotContain("schemaId");
    }

    /// <summary>#591: every host creates the schema before the seed reads a table. The sqlserver host seeded
    /// against a database with no tables — it emits no migration and used to emit no EnsureCreated — so a
    /// fresh database failed at startup. The sqlite host's own EnsureCreated (with its schema id) is the
    /// same guarantee.</summary>
    [Test]
    [Arguments("uses sqlserver")]
    [Arguments("uses persistence")]
    public async Task Seed_RunsAfterEnsureCreated_OnEveryProvider(string store) {
        var program = HostProgram("domain Counter\nuses http\n" + store + "\n" + CounterBody);

        await Assert.That(program).Contains("await db.Database.EnsureCreatedAsync();");
        await Assert.That(program.IndexOf("EnsureCreatedAsync", StringComparison.Ordinal))
            .IsLessThan(program.IndexOf("SeedAsync(db)", StringComparison.Ordinal));
    }

    internal static MinimalApiGenerator GeneratorFor(string poly) => MinimalApiGeneratorFixture.For(poly);

    private static string WithoutWhitespace(string text) => new(text.Where(c => !char.IsWhiteSpace(c)).ToArray());

    /// <summary>The schema id is computed from the physical schema, so a drift from the emitted DbContext must
    /// fail here: every table, column, key, foreign key, check and index the EF model of the emitted files declares
    /// must be in the hashed input, with the same shape, and the input must add nothing the model does not have.</summary>
    [Test]
    public async Task SchemaId_Input_MatchesTheEmittedDbContextModel() {
        var poly = CounterHeader + "Level: enum { Low, High }\n"
            + CounterBody.Replace("Bump:", "Kind: Level optional\n  Open: stage { Close: action { transition to Done } }\n  Done: stage { }\n  Bump:", StringComparison.Ordinal)
            + "\nOwner: entity {\n  Code: Text unique\n  tallies: many Tally\n}";
        await AssertSchemaInputMatchesEmittedModel(poly, "SchemaIdDrift");
    }

    [Test]
    public async Task SchemaId_Input_MatchesEmittedModel_WithOneToOneAndAlternateKey() {
        const string poly = CounterHeader + """
            DomainDocument: entity key(Id) {
              Id: Text unique prefixed("doc_")
              binding: ReferenceLink via doc optional
            }
            Ledger: entity key(Id) {
              Id: Text unique prefixed("led_")
              references: many ReferenceLink
              Make: action (d: DomainDocument) -> ReferenceLink {
                create in references {
                  docId: d Id
                  doc: d
                }
              }
            }
            ReferenceLink: entity key(Id) {
              Id: Text unique prefixed("link_")
              docId: Text
              doc: DomainDocument via binding
              DocPresent: policy { doc Id != "" }
            }
            """;
        await AssertSchemaInputMatchesEmittedModel(poly, "SchemaIdOneToOne");
    }

    [Test]
    public async Task SchemaId_Input_MatchesEmittedModel_WithManyToManyJoinTable() {
        const string poly = CounterHeader + """
            Course: entity {
              Code: Text unique
              students: many Student
            }
            Student: entity {
              Code: Text unique
              courses: many Course via students
            }
            """;
        await AssertSchemaInputMatchesEmittedModel(poly, "SchemaIdManyToMany");
    }

    [Test]
    public async Task SchemaId_Input_MatchesEmittedModel_WithManyToManyActionsAndStages() {
        const string poly = CounterHeader + """
            Course: entity {
              Code: Text unique
              Gone: Number default(0)
              Size: Number default(0)
              students: many Student
              AddStudent: action (code: Text) -> Student { create in students { Code: code } }
              when students Left { assign Gone to Gone + 1  assign Size to count students }
            }
            Student: entity {
              Code: Text unique
              courses: many Course via students
              Here: stage { Leave: action { transition to Left } }
              Left: stage { }
            }
            """;
        await AssertSchemaInputMatchesEmittedModel(poly, "SchemaIdManyToManyActions");
    }

    [Test]
    public async Task SchemaId_Input_MatchesEmittedModel_WithManyToManyOneSideRead() {
        const string poly = CounterHeader + """
            Post: entity {
              Slug: Text unique
              Pinned: Boolean
              tags: many Tag
              Pin: action
                require any tags where Featured == true
              {
                assign Pinned to true
              }
            }
            Tag: entity {
              Name: Text unique
              Featured: Boolean
              posts: many Post
            }
            """;
        await AssertSchemaInputMatchesEmittedModel(poly, "SchemaIdManyToManyOneSideRead");
    }

    [Test]
    public async Task SchemaId_Input_MatchesEmittedModel_WithManyToManyNeitherRead() {
        const string poly = CounterHeader + """
            Post: entity {
              Slug: Text unique
              tags: many Tag
            }
            Tag: entity {
              Name: Text unique
              posts: many Post
            }
            """;
        await AssertSchemaInputMatchesEmittedModel(poly, "SchemaIdManyToManyNeitherRead");
    }

    [Test]
    public async Task SchemaId_Input_MatchesEmittedModel_WithOwnedSelfReferenceAndOptionalLinks() {
        const string poly = CounterHeader + """
            Course: entity {
              Code: Text unique
              sections: many Section
            }
            Section: entity {
              Cap: Number
              course: Course
            }
            Account: entity {
              Name: Text
              parent: Account optional
              hq: owned Site optional
              parts: many owned LineItem
            }
            Site: entity { City: Text }
            LineItem: entity { Qty: Number }
            """;
        await AssertSchemaInputMatchesEmittedModel(poly, "SchemaIdRelationships");
    }

    private static async Task AssertSchemaInputMatchesEmittedModel(string poly, string name) {
        var input = GeneratorFor(poly).SchemaIdInput();
        var lines = input.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToList();
        var tables = lines.Where(static line => line.StartsWith("table ", StringComparison.Ordinal))
            .Select(static line => line["table ".Length..]).ToHashSet(StringComparer.Ordinal);
        var columns = lines.Where(static line => line.StartsWith("column ", StringComparison.Ordinal))
            .Select(ParseSchemaColumn).ToDictionary(static c => (c.Table, c.Name));
        var primaryKeys = lines.Where(static line => line.StartsWith("primary-key ", StringComparison.Ordinal))
            .ToDictionary(static line => line.Split(' ')[1], static line => line);
        var uniqueKeys = lines.Where(static line => line.StartsWith("unique-key ", StringComparison.Ordinal)).ToList();
        var foreignKeys = lines.Where(static line => line.StartsWith("foreign-key ", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        var indexes = lines.Where(static line => line.StartsWith("index ", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        var checks = lines.Where(static line => line.StartsWith("check ", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);

        using var model = Poly.Tests.TestHelpers.EfModel.Create(poly, name).EnsureSchema();
        var designTimeModel = model.Db.GetService<IDesignTimeModel>().Model;
        var actualTables = designTimeModel.GetEntityTypes().Select(static entity => entity.GetTableName()!).ToHashSet(StringComparer.Ordinal);
        await Assert.That(tables).IsEquivalentTo(actualTables);

        var actualColumns = new Dictionary<(string Table, string Name), SchemaColumn>();
        var actualPrimaryKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        var actualUniqueKeys = new HashSet<string>(StringComparer.Ordinal);
        var actualForeignKeys = new HashSet<string>(StringComparer.Ordinal);
        var actualIndexes = new HashSet<string>(StringComparer.Ordinal);
        var actualChecks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in designTimeModel.GetEntityTypes()) {
            var table = entity.GetTableName()!;
            foreach (var property in entity.GetProperties()) {
                var physical = property.GetColumnName();
                var propertyType = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
                actualColumns[(table, physical)] = new SchemaColumn(
                    table, physical, ClrName(propertyType), property.GetColumnType(),
                    !property.IsNullable, propertyType.IsEnum, property.GetMaxLength()?.ToString() ?? "-",
                    false);
            }
            var primary = entity.FindPrimaryKey()!;
            actualPrimaryKeys[table] =
                $"primary-key {table} PK_{table} cols={string.Join(",", primary.Properties.Select(static p => p.GetColumnName()))}";
            foreach (var key in entity.GetKeys().Where(static key => !key.IsPrimaryKey())) {
                var keyColumns = string.Join(",", key.Properties.Select(static p => p.GetColumnName()));
                actualUniqueKeys.Add($"unique-key {table} {key.GetName()} cols={keyColumns}");
            }
            foreach (var foreignKey in entity.GetForeignKeys()) {
                var fkColumns = string.Join(",", foreignKey.Properties.Select(static p => p.GetColumnName()));
                var principalTable = foreignKey.PrincipalEntityType.GetTableName()!;
                var principalColumns = string.Join(",", foreignKey.PrincipalKey.Properties.Select(static p => p.GetColumnName()));
                actualForeignKeys.Add($"foreign-key {table} {foreignKey.GetConstraintName()} cols={fkColumns} "
                    + $"principal={principalTable}({principalColumns}) required={Bool(foreignKey.IsRequired)} delete={foreignKey.DeleteBehavior}");
            }
            foreach (var index in entity.GetIndexes()) {
                var indexColumns = string.Join(",", index.Properties.Select(static p => ((IProperty)p).GetColumnName()));
                actualIndexes.Add($"index {table} {index.GetDatabaseName()} unique={Bool(index.IsUnique)} cols={indexColumns}");
            }
            foreach (var check in entity.GetCheckConstraints())
                actualChecks.Add($"check {table} {check.Name} sql={check.Sql}");
        }

        await Assert.That(columns).IsEquivalentTo(actualColumns);
        await Assert.That(primaryKeys).IsEquivalentTo(actualPrimaryKeys);
        await Assert.That(uniqueKeys.ToHashSet(StringComparer.Ordinal)).IsEquivalentTo(actualUniqueKeys);
        await Assert.That(foreignKeys).IsEquivalentTo(actualForeignKeys);
        await Assert.That(indexes).IsEquivalentTo(actualIndexes);
        await Assert.That(checks).IsEquivalentTo(actualChecks);

        static string ClrName(Type type) => type switch {
            _ when type == typeof(string) => "string",
            _ when type == typeof(bool) => "bool",
            _ when type == typeof(int) => "int",
            _ when type == typeof(long) => "long",
            _ when type == typeof(short) => "short",
            _ when type == typeof(byte) => "byte",
            _ when type == typeof(decimal) => "decimal",
            _ when type == typeof(double) => "double",
            _ when type == typeof(float) => "float",
            _ when type == typeof(Guid) => "Guid",
            _ when type == typeof(DateTime) => "DateTime",
            _ when type == typeof(DateOnly) => "DateOnly",
            _ when type == typeof(TimeOnly) => "TimeOnly",
            _ when type == typeof(TimeSpan) => "TimeSpan",
            _ when type == typeof(byte[]) => "byte[]",
            _ => type.Name,
        };
        static string Bool(bool value) => value ? "true" : "false";
    }

    private sealed record SchemaColumn(
        string Table, string Name, string Clr, string Sql, bool Required, bool IsEnum, string MaxLength, bool HasDefault);

    private static SchemaColumn ParseSchemaColumn(string line) {
        var head = line.Split(' ');
        var table = head[1];
        var name = head[2];
        static string Value(string text, string key) {
            var marker = " " + key + "=";
            var start = text.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0)
                return "";
            start += marker.Length;
            var end = text.IndexOf(' ', start);
            return end < 0 ? text[start..] : text[start..end];
        }
        return new SchemaColumn(
            table, name, Value(line, "clr"), Value(line, "sql"),
            Value(line, "required") == "true", Value(line, "enum") == "true",
            Value(line, "maxLength"), false);
    }

    /// <summary>Navigation visibility and explicit relationship-config spelling are not physical schema: changing a
    /// navigation from public to internal changes the emitted mapping calls but not the tables EF creates.</summary>
    [Test]
    public async Task SchemaId_NavigationPublicShapeChange_KeepsTheId() {
        var internalShape = "domain Counter\nuses http\nuses sqlite\n"
            + "Tally: entity {\n  Name: Text unique length(1, 20)\n}\n"
            + "Owner: entity {\n  Code: Text unique\n  tallies: many Tally\n}";
        var publicShape = "domain Counter\nuses http\nuses sqlite\n"
            + "Tally: public entity {\n  Name: Text unique length(1, 20)\n}\n"
            + "Owner: public entity {\n  Code: Text unique\n  tallies: many Tally\n}";

        await Assert.That(SchemaIdOf(publicShape)).IsEqualTo(SchemaIdOf(internalShape));
    }

    /// <summary>Which side authored domain logic reads is not physical schema: a many-to-many join table
    /// keeps both FK column names from the authored navigations whatever the read plan drops, so the id
    /// stays put while a real navigation rename changes it.</summary>
    [Test]
    public async Task SchemaId_ManyToManyReadShapeChange_KeepsTheId() {
        const string bothRead = """
            domain Counter
            uses http
            uses sqlite
            Post: public entity {
              Slug: Text unique
              tags: many Tag
              HasTags: policy { count tags >= 0 }
            }
            Tag: public entity {
              Name: Text unique
              posts: many Post
              HasPosts: policy { count posts >= 0 }
            }
            """;
        const string oneSideRead = """
            domain Counter
            uses http
            uses sqlite
            Post: public entity {
              Slug: Text unique
              tags: many Tag
              HasTags: policy { count tags >= 0 }
            }
            Tag: public entity {
              Name: Text unique
              posts: many Post
            }
            """;
        const string neitherRead = """
            domain Counter
            uses http
            uses sqlite
            Post: public entity {
              Slug: Text unique
              tags: many Tag
            }
            Tag: public entity {
              Name: Text unique
              posts: many Post
            }
            """;
        const string renamedNavigation = """
            domain Counter
            uses http
            uses sqlite
            Post: public entity {
              Slug: Text unique
              labels: many Tag
            }
            Tag: public entity {
              Name: Text unique
              posts: many Post
            }
            """;
        await Assert.That(SchemaIdOf(bothRead)).IsNotNull();
        await Assert.That(SchemaIdOf(oneSideRead)).IsEqualTo(SchemaIdOf(bothRead));
        await Assert.That(SchemaIdOf(neitherRead)).IsEqualTo(SchemaIdOf(bothRead));
        await Assert.That(SchemaIdOf(renamedNavigation)).IsNotEqualTo(SchemaIdOf(bothRead));
    }

    [Test]
    public async Task Handlers_ReadOnlyActionsOmitSave_AndTransitiveMutationKeepsIt() {
        var d = ParseDomain("""
            domain T
            Item: entity {
              Id: Text unique prefixed("itm_")
              Code: Text unique
              N: Number default(0)
              Ready: Boolean default(true)
              IsReady: policy { Ready }
              children: many Child
              Check: action require IsReady { }
              Bump: action { assign N to N + 1 }
              InvokeBump: action { invoke Bump }
              FanOut: action { for children as c invoke c.Touch }
            }
            Child: entity {
              M: Number default(0)
              Touch: action { assign M to M + 1 }
            }
            """);
        var analysis = TestCatalogs.Analyze(d);
        var handlers = new MinimalApiGenerator(
            d, analysis,
            analysis.GetMetadata<Poly.Extensions.Storage.StorageMappingMetadata>(d)!.Storage,
            Poly.DomainModeling.Analysis.BehaviorMetadata.From(d, analysis),
            analysis.GetMetadata<Poly.DomainModeling.Analysis.OwnershipAggregateMetadata>(d)!.Aggregate).RenderHandlers("TDbCtx");
        var root = CSharpSyntaxTree.ParseText(handlers).GetRoot();
        string MethodText(string name) => root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == name).ToString();

        foreach (var name in new[] { "CheckAsync", "BumpAsync", "InvokeBumpAsync", "FanOutAsync" })
            await Assert.That(MethodText(name)).Contains($"{name}Core(");
        await Assert.That(MethodText("CheckAsyncCore")).DoesNotContain("SaveAsync");
        await Assert.That(MethodText("CheckAsyncCore")).DoesNotContain("EntityState");
        await Assert.That(MethodText("BumpAsyncCore")).Contains("SaveAsync");
        await Assert.That(MethodText("InvokeBumpAsyncCore")).Contains("SaveAsync");
        await Assert.That(MethodText("FanOutAsyncCore")).Contains("SaveAsync");

        // Per domain only the unique metadata holder remains; the generic save/unique helpers and
        // the single SaveChanges path live once in Poly.Runtime.PolyRuntimeStorage.
        await Assert.That(CountOf(handlers, "private static DomainFailure? UniqueFailure")).IsEqualTo(0);
        await Assert.That(CountOf(handlers, "SaveChangesAsync")).IsEqualTo(0);
        await Assert.That(CountOf(handlers, "PolyRuntimeStorage.SaveAsync")).IsEqualTo(1);
        await Assert.That(CountOf(handlers, "internal static class THandlerSupport")).IsEqualTo(1);
        await Assert.That(handlers).Contains("UniqueColumns");
        await Assert.That(handlers).Contains("UniqueIndexes");
        await Assert.That(handlers).Contains("MintedColumns");
        var runtime = Poly.Extensions.CSharp.CSharpEmit.RuntimeSource();
        await Assert.That(CountOf(runtime, "public static class PolyRuntimeStorage")).IsEqualTo(1);
        await Assert.That(CountOf(runtime, "await db.SaveChangesAsync(ct)")).IsEqualTo(1);
    }

}