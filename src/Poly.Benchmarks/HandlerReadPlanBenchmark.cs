using BenchmarkDotNet.Attributes;

using Poly.AbstractSyntax.Analysis;
using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;
using Poly.Extensions.Storage;

namespace Poly.Benchmarks;

/// <summary>
/// The generated handler/query/read-plan baseline: one product-domain fixture with two collection
/// read paths, public policies, and actions that compose them. The two rows measure the full
/// produce path that builds every per-action read plan and emits the <c>*Actions</c>/<c>*Queries</c>
/// source, and the host route generation that walks the same read plans. Run:
/// <code>dotnet run -c Release --project Poly.Benchmarks -- --job short --filter '*HandlerReadPlanBenchmark*'</code>
/// </summary>
[Config(typeof(PolyBenchmarkConfig))]
[MemoryDiagnoser]
public class HandlerReadPlanBenchmark {
    private const string Dsl = """
        domain Handlers
        uses sqlite

        Line: entity key(Id) {
          Id: Text unique prefixed("ln_")
          qty: Number range(0, 100) default(1)
          order: Order
        }

        Note: entity key(Id) {
          Id: Text unique prefixed("nt_")
          flagged: Boolean default(false)
          order: Order
        }

        Order: entity key(Id) {
          Id: Text unique prefixed("ord_")
          status: Text default("open")
          total: Number default(0)
          lines: many Line via order
          notes: many Note via order
          Pending: policy { any lines where qty == 0 }
          Clean: policy { none notes where flagged == true }
          AddLine: action (quantity: Number) {
            create in lines { qty: quantity }
          }
          AddNote: action (flagged: Boolean) {
            create in notes { flagged: flagged }
          }
          Review: action require Clean {
            if (Pending) { assign total to total + 1 }
            invoke Resolve
          }
          Resolve: action require Pending {
            assign status to "reviewed"
          }
        }
        """;

    private DomainSession _session = null!;
    private Domain _domain = null!;
    private AnalysisResult _analysis = null!;
    private MinimalApiGenerator _generator = null!;

    /// <summary>Loads the fixture once: parse, load and analyze, never the measured path.</summary>
    [GlobalSetup]
    public void Setup() {
        var analyzed = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.Catalog.Seed("authoring")))
            .Analyze(Dsl, "Handlers.poly");
        if (!analyzed.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                analyzed.Diagnostics.Where(diagnostic => diagnostic.IsError).Select(diagnostic => diagnostic.Message)));
        _session = analyzed.Session!;
        _domain = analyzed.Domain!;
        _analysis = analyzed.Analysis!;
        var storage = _analysis.GetMetadata<StorageMappingMetadata>(_domain)!.Storage;
        var behavior = BehaviorMetadata.From(_domain, _analysis);
        var aggregate = _analysis.GetMetadata<OwnershipAggregateMetadata>(_domain)!.Aggregate;
        _generator = new MinimalApiGenerator(_domain, _analysis, storage, behavior, aggregate);
    }

    /// <summary>Lowers and produces the domain: every per-action read plan plus the <c>*Actions</c>/<c>*Queries</c> files.</summary>
    [Benchmark]
    public int HandlersAndQueries_Produce() =>
        PolyCompiler.Produce(_session, _domain, _analysis).Files.Count;

    /// <summary>Generates the host routes, which walk each action and create read plan.</summary>
    [Benchmark]
    public string ReadPlan_GenerateHost() => _generator.Generate("HandlersDbContext");
}
