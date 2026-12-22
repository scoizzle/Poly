using Poly.Extensions.Storage;
using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>#1341: action routes load a structural navigation plan from StorageModel/AggregateModel;
/// Product has no walker over lowered module syntax.</summary>
public partial class MinimalApiGeneratorTests {
    private sealed record HostCompile(Domain Domain, AnalysisResult Analysis, ArtifactCatalog Catalog);

    private static HostCompile CompileForHost(string poly) {
        var catalog = ProductCatalog.Create("sqlite").WithSelectionRule(new StorageLibrarySelectionRule("sqlite"));
        var options = new SessionOptions(catalog, ProductCatalog.ImplicitIds) { HostIds = ["http"] };
        var compiled = new PolyCompiler(catalog, options).Compile(poly);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ", compiled.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        return new HostCompile(compiled.Domain!, compiled.Analysis!, compiled.Session!.ArtifactCatalog);
    }

    private static MinimalApiGenerator HostGenerator(HostCompile compile) {
        var storage = compile.Analysis.GetMetadata<StorageMappingMetadata>(compile.Domain)!.Storage;
        var behavior = BehaviorMetadata.From(compile.Domain, compile.Analysis);
        var aggregate = compile.Analysis.GetMetadata<OwnershipAggregateMetadata>(compile.Domain)!.Aggregate;
        return new MinimalApiGenerator(compile.Domain, compile.Analysis, storage, behavior, aggregate,
            catalog: new CatalogIndex(compile.Catalog));
    }

    [Test]
    public async Task ActionLoadPlan_IsStructural_NotAWalkerOverTheLoweredModule() {
        var assembly = typeof(MinimalApiGenerator).Assembly;
        await Assert.That(assembly.GetType("Poly.Extensions.Product.ActionReadsWalker")).IsNull();
    }

    [Test]
    public async Task ActionLoadPlan_CoversDeepOwnedAndLinkedReadsThroughTheHttpHost() {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(TestHelpers.PackOracleDomains.ReadDepth912.Poly, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue().Because(result.Errors is null ? "" : string.Join("; ", result.Errors));
        var program = result.Files!.Single(f => f.FileName == "Program.cs").Source;
        var lines = program.Split('\n');
        var start = Array.FindIndex(lines, l => l.Contains("MapPost(\"/api/orders/{code}/threehop\""));
        var end = Array.FindIndex(lines, start, l => l.TrimStart().StartsWith("var result", StringComparison.Ordinal));
        var preload = string.Join("\n", lines[(start + 1)..end]);
        await Assert.That(preload).Contains("db.Entry(entityCustomerRegion).Reference(e => e.Zone).LoadAsync()");
    }

    [Test]
    public async Task ActionLoadPlan_TwoNonOwnedLinkHops_LoadsTheSecondHop() {
        var compile = CompileForHost("""
            domain Shop
            uses http
            uses sqlite
            Region: entity { Code: Text unique  Name: Text }
            Warehouse: entity { Code: Text unique  region: Region }
            Customer: entity { Code: Text unique  region: Region }
            Invoice: entity { Code: Text unique  customer: Customer }
            Order: entity {
              Code: Text unique
              customer: Customer
              InRegion: policy { customer region Name is "north" }
              Go: action require InRegion { }
            }
            """);
        await Assert.That(HostGenerator(compile).ReadsOf("Order", "Go").Render())
            .IsEqualTo("this{Customer{Region}}");
    }

    [Test]
    public async Task ActionLoadPlan_SelfLinkThroughLinkTarget_LoadsTheSelfLink() {
        var compile = CompileForHost("""
            domain Shop
            uses http
            uses sqlite
            Customer: entity { Code: Text unique  Name: Text  referrer: Customer optional }
            Order: entity {
              Code: Text unique
              customer: Customer
              Referred: policy { customer referrer Name is "north" }
              Go: action require Referred { }
            }
            """);
        await Assert.That(HostGenerator(compile).ReadsOf("Order", "Go").Render())
            .Contains("Customer{Referrer");
    }

    [Test]
    public async Task ActionLoadPlan_SelfLinkReadOnlyByQuantifier_LoadsTheSelfLink() {
        var compile = CompileForHost("""
            domain Org
            uses http
            uses sqlite
            Employee: entity { Code: Text unique  Name: Text  reports: many Employee }
            Ticket: entity {
              Code: Text unique
              team: many Employee
              HasPat: policy { any team where count reports > 0 }
              Go: action require HasPat { }
            }
            """);
        await Assert.That(HostGenerator(compile).ReadsOf("Ticket", "Go").Render())
            .Contains("Team[items]{Reports");
    }

    [Test]
    public async Task ActionLoadPlan_DeeperRepeatVisit_LoadsTheBackEdgeTargetsLinks() {
        var compile = CompileForHost("""
            domain Shop
            uses http
            uses sqlite
            Customer: entity { Code: Text unique  Name: Text  lastOrder: Order optional }
            Order: entity {
              Code: Text unique
              customer: Customer
              Check: policy { customer lastOrder customer Name is "bob" }
              Go: action require Check { }
            }
            """);
        await Assert.That(HostGenerator(compile).ReadsOf("Order", "Go").Render())
            .Contains("Customer{LastOrder{Customer");
    }

    [Test]
    public async Task ActionLoadPlan_ActionCallChainRepeatVisit_LoadsTheBackEdgeTargetsLinks() {
        var compile = CompileForHost("""
            domain Support
            uses http
            uses sqlite
            Employee: entity {
              Code: Text unique
              N: Number default(0)
              tickets: many Ticket
              Hit: action { for t in tickets { invoke t.Mark } }
              Ping: action { assign N to 1 }
            }
            Ticket: entity {
              Code: Text unique
              team: many Employee
              Go: action { for e in team { invoke e.Hit } }
              Mark: action { for e in team { invoke e.Ping } }
            }
            """);
        await Assert.That(HostGenerator(compile).ReadsOf("Ticket", "Go").Render())
            .Contains("Tickets[items]{Team");
    }

    [Test]
    public async Task ActionLoadPlan_SameTypeReentryThroughAnotherLinkTarget_LoadsTheLeaf() {
        var compile = CompileForHost("""
            domain Shop
            uses http
            uses sqlite
            Customer: entity { Code: Text unique  Name: Text  lastOrder: Order optional }
            Order: entity {
              Code: Text unique
              customer: Customer
              Check: policy { customer lastOrder Code is "o2" }
              Go: action require Check { }
            }
            """);
        await Assert.That(HostGenerator(compile).ReadsOf("Order", "Go").Render())
            .Contains("Customer{LastOrder");
    }

    [Test]
    public async Task ActionLoadPlan_LoadsReachableNavigationPathsForCreateTarget() {
        var compile = CompileForHost("""
            domain Chain
            Region: entity { Code: Text unique  Name: Text }
            Course: entity {
              Code: Text unique
              region: owned Region optional
            }
            Section: entity {
              Code: Text unique
              Label: Text optional
              course: Course
              Open: stage { entry { assign Label to course region Name } }
            }
            """);
        var generator = HostGenerator(compile);
        var entities = compile.Domain.Types.OfType<Entity>().ToDictionary(e => e.Name);
        await Assert.That(generator.ReadsOfCreate(entities["Section"]).Render()).IsEqualTo("this{}; course{Region}");
        await Assert.That(generator.ReadsOfCreate(entities["Course"]).Render()).IsEqualTo("this{}");
    }
}
