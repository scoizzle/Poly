using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Loader;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

using Poly.Compilation;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;

namespace Poly.Tests.TestHelpers;

/// <summary>
/// The generated DbContext of a fixture, built in-process: poly's own compile over the product catalog,
/// Roslyn-emitted into a collectible load context, instantiated over an open in-memory SQLite connection.
/// The EF model (<see cref="Model"/>) is the authority for what the generator declared; the connection
/// carries the schema EF creates from it (<see cref="Create"/> runs <c>EnsureCreated</c>), so a test can also
/// read the real SQLite schema and try raw SQL against it.
/// </summary>
public sealed class EfModel : IDisposable {
    private static int _sequence;
    private static readonly ConcurrentDictionary<string, Lazy<(Assembly Assembly, Type ContextType)>> CompiledFixtures =
        new(StringComparer.Ordinal);
    private readonly AssemblyLoadContext? _context;
    private readonly Type _contextType;
    private readonly DbContextOptions _options;
    private bool _created;

    private EfModel(DbContext db, SqliteConnection connection, Assembly assembly,
        Type contextType, DbContextOptions options, AssemblyLoadContext? context) {
        Db = db;
        Connection = connection;
        Assembly = assembly;
        _contextType = contextType;
        _options = options;
        _context = context;
    }

    public DbContext Db { get; }

    public SqliteConnection Connection { get; }

    public Assembly Assembly { get; }

    public IModel Model => Db.Model;

    /// <summary>Null when EF accepts the model; otherwise EF's own message (the generated mapping is invalid).</summary>
    public string? BuildError {
        get {
            try {
                _ = Db.Model;
                return null;
            }
            catch (InvalidOperationException ex) {
                return ex.Message;
            }
        }
    }

    /// <summary>A second DbContext over the same open SQLite connection and schema, for concurrent-writer tests.</summary>
    public DbContext NewContext() => (DbContext)Activator.CreateInstance(_contextType, _options)!;

    /// <summary>Creates the schema EF derives from the model in the open connection (once).</summary>
    public EfModel EnsureSchema() {
        if (!_created) {
            Db.Database.EnsureCreated();
            _created = true;
        }
        return this;
    }

    /// <summary>The entity type of the generated CLR type named <paramref name="entity"/> (any namespace).</summary>
    public IEntityType Entity(string entity) =>
        Model.GetEntityTypes().Single(e => e.ClrType.Name == entity);

    /// <summary>The one foreign key held by <paramref name="dependent"/> that references <paramref name="principal"/>.</summary>
    public IForeignKey Fk(string dependent, string principal) =>
        Entity(dependent).GetForeignKeys().Single(fk => fk.PrincipalEntityType.ClrType.Name == principal);

    /// <summary>The same emitted sources compiled with warnings as errors, for a codegen compile gate.</summary>
    public static IReadOnlyList<Microsoft.CodeAnalysis.Diagnostic> WarningsAsErrors(string poly, string name = "Probe") {
        var result = new PolyCompiler(ProductCatalog.Catalog, new SessionOptions(ProductCatalog.Catalog, ProductCatalog.AuthoringSeed))
            .Compile(poly, name + ".poly");
        if (!result.Succeeded) {
            throw new InvalidOperationException(
                "poly refused the fixture: " + string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        }
        var files = result.Files
            .Where(f => f.FileName.EndsWith(".cs", StringComparison.Ordinal) && !IsHostFile(f.FileName))
            .ToList();
        return ExportedCSharp.CompileWithWarningsAsErrors(name, files);
    }

    public static EfModel Create(string poly, string name = "Probe") {
        var compiled = CompiledFixtures.GetOrAdd(poly, _ => new Lazy<(Assembly Assembly, Type ContextType)>(() => {
            var result = new PolyCompiler(ProductCatalog.Catalog, new SessionOptions(ProductCatalog.Catalog, ProductCatalog.AuthoringSeed))
                .Compile(poly, name + ".poly");
            if (!result.Succeeded) {
                throw new InvalidOperationException(
                    "poly refused the fixture: " + string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
            }
            return Compile(result.Files);
        })).Value;
        return Instantiate(compiled.Assembly, compiled.ContextType);
    }

    /// <summary>
    /// The same in-process model for a domain a test builds through the model API, which is the only way a
    /// many-to-many navigation exists (the DSL cannot write one). The session is the product catalog's, so the
    /// emitted files are the ones poly produces for a document with the same <c>uses</c>; the domain's
    /// <see cref="Domain.Extensions"/> name them.
    /// </summary>
    /// <summary>Builds the model from an already-compiled product file set (e.g. a vendor catalog
    /// other than <see cref="ProductCatalog"/>), keeping the same SQLite test host.</summary>
    public static EfModel CreateFromFiles(IReadOnlyList<(string FileName, string Source)> files) => Build(files);

    public static EfModel Create(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        var session = DomainSession.Create(
            domain.Extensions, new SessionOptions(ProductCatalog.Catalog, ProductCatalog.AuthoringSeed));
        var bound = domain with { Extensions = session.Extensions };
        var result = PolyCompiler.Produce(session, bound, session.Analyze(bound));
        if (!result.Succeeded) {
            throw new InvalidOperationException(
                "poly refused the fixture: " + string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        }
        return Build(result.Files);
    }

    private static EfModel Build(IReadOnlyList<(string FileName, string Source)> files) {
        var (assembly, contextType) = Compile(files);
        return Instantiate(assembly, contextType);
    }

    private static bool IsHostFile(string fileName) =>
        fileName is "Program.cs" or Poly.Extensions.Product.DomainFailureStatusSupport.ProblemFileName;

    private static (Assembly Assembly, Type ContextType) Compile(IReadOnlyList<(string FileName, string Source)> files) {
        var trees = files
            // The host (Program.cs and its failure transport) needs the ASP.NET Core shared framework, which the test
            // process does not load; the entities and the DbContext are all the EF model needs.
            .Where(f => f.FileName.EndsWith(".cs", StringComparison.Ordinal) && !IsHostFile(f.FileName))
            .Select(f => CSharpSyntaxTree.ParseText(f.Source, path: f.FileName))
            .ToList();
        var assemblyName = "EfModel" + Interlocked.Increment(ref _sequence);
        var compilation = CSharpCompilation.Create(
            assemblyName,
            trees,
            RoslynReferences.Host,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        TestTimingCounters.RecordRoslynEmit();
        var emitted = compilation.Emit(stream);
        if (!emitted.Success) {
            throw new InvalidOperationException("The generated host did not compile:\n" + string.Join(
                "\n", emitted.Diagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).Take(20)));
        }

        stream.Position = 0;
        var context = new AssemblyLoadContext(assemblyName, isCollectible: true);
        var assembly = context.LoadFromStream(stream);
        var contextType = assembly.GetTypes().Single(t => !t.IsAbstract && typeof(DbContext).IsAssignableFrom(t));
        return (assembly, contextType);
    }

    private static EfModel Instantiate(Assembly assembly, Type contextType) {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var optionsType = typeof(DbContextOptionsBuilder<>).MakeGenericType(contextType);
        var builder = (DbContextOptionsBuilder)Activator.CreateInstance(optionsType)!;
        builder.UseSqlite(connection);
        var db = (DbContext)Activator.CreateInstance(contextType, builder.Options)!;
        return new EfModel(db, connection, assembly, contextType, builder.Options, context: null);
    }

    public void Dispose() {
        Db.Dispose();
        Connection.Dispose();
        _context?.Unload();
    }
}