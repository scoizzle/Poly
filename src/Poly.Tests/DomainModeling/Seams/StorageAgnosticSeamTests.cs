using System.Reflection;

using Poly.Compile;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Libraries.Storage;
using Poly.DomainModeling.Libraries.Temporal;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;
using Poly.Introspection;
using Poly.Packs.Product;

namespace Poly.Tests.DomainModeling.Seams;

/// <summary>
/// Slice 11 storage-agnostic seams: core names no storage type, the composition catalog
/// registers the default libraries, and a document with no <c>uses</c> still emits the same
/// libraries and artifacts.
/// </summary>
public sealed class StorageAgnosticSeamTests {
    private const string UnboundDomain = """
        domain Sample
        Widget: entity {
          Code: Text unique length(1, 20)
          Name: Text
        }
        """;

    private sealed class MaterializationPass : INodeAnalyzer {
        public const string Id = "Materialization";
        public string PassName => Id;

        public void Analyze(Poly.AbstractSyntax.Analysis.AnalysisContext context, Poly.AbstractSyntax.Node node) {
            if (node is Domain domain)
                context.SetMetadata(domain, new ParameterlessConstructorMetadata());
        }
    }

    private sealed class MaterializationLibrary : IDomainLibrary {
        public string Id => "materialization";

        public void Register(SessionBuilder builder) =>
            builder.AddAnalyzer(new MaterializationPass());
    }

    private sealed class PrefixConvention : IStorageConvention {
        public StorageEntity? ProjectEntity(Entity entity, StorageEntity baseline) => null;

        public StorageColumn? ProjectColumn(Property property, StorageColumn baseline) => null;
    }

    [Test]
    public async Task CoreCatalog_KeepsNoStorageLibraries_CompositionRegistersThem() {
        await Assert.That(LibraryCatalog.Core.Contains(LibraryCatalog.TemporalId)).IsTrue();
        await Assert.That(LibraryCatalog.Core.Contains("storage")).IsFalse();
        await Assert.That(LibraryCatalog.Core.Contains("persistence")).IsFalse();
        await Assert.That(LibraryCatalog.Core.Contains("tests")).IsFalse();

        foreach (var catalog in new[] { ProductCatalog.Catalog, ProductCatalog.Model }) {
            await Assert.That(catalog.Contains("storage")).IsTrue();
            await Assert.That(catalog.Contains("persistence")).IsTrue();
            await Assert.That(catalog.Contains("tests")).IsTrue();
        }
    }

    [Test]
    public async Task NeutralSeams_ExposeNoStorageTypes() {
        var seamTypes = new[] {
            typeof(ConstraintCompileRequest), typeof(IConstraintCompiler), typeof(SessionBuilder),
            typeof(DomainSession), typeof(LibraryCatalog), typeof(SessionOptions),
            typeof(ILibrarySelectionRule), typeof(ILibrarySelectionRuleProvider),
            typeof(SessionExtensionRegistry),
        };
        var violations = new List<string>();
        foreach (var seam in seamTypes) {
            foreach (var member in seam.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)) {
                foreach (var type in ReferencedTypes(member)) {
                    if (IsStorageType(type))
                        violations.Add($"{seam.FullName}.{member.Name}: {type.FullName}");
                }
            }
        }

        var assembly = typeof(DomainSession).Assembly;
        foreach (var type in assembly.GetExportedTypes().Where(t =>
                     t.Namespace is "Poly.DomainModeling.Compile" or "Poly.DomainModeling.Meaning" or "Poly.DomainModeling.Lowering")) {
            foreach (var member in type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)) {
                foreach (var referenced in ReferencedTypes(member)) {
                    if (IsStorageType(referenced))
                        violations.Add($"{type.FullName}.{member.Name}: {referenced.FullName}");
                }
            }
        }

        await Assert.That(string.Join("\n", violations)).IsEmpty();
        await Assert.That(typeof(IStorageConvention).Namespace).IsEqualTo("Poly.DomainModeling.Libraries.Storage");
        await Assert.That(assembly.GetType("Poly.DomainModeling.Meaning.IStorageConvention")).IsNull();
    }

    private static bool IsStorageType(Type type) =>
        type == typeof(StorageModel)
        || type == typeof(StorageEntity)
        || type == typeof(StorageColumn)
        || type == typeof(StorageMappingMetadata)
        || type == typeof(PersistenceSurfaceMetadata)
        || type == typeof(IStorageConvention)
        || type.Namespace is not null && type.Namespace.StartsWith("Poly.DomainModeling.Libraries.Storage", StringComparison.Ordinal);

    private static IEnumerable<Type> ReferencedTypes(MemberInfo member) {
        switch (member) {
            case ConstructorInfo constructor:
                foreach (var type in constructor.GetParameters().SelectMany(p => Unwrap(p.ParameterType)))
                    yield return type;
                break;
            case MethodInfo method:
                foreach (var type in Unwrap(method.ReturnType))
                    yield return type;
                foreach (var type in method.GetParameters().SelectMany(p => Unwrap(p.ParameterType)))
                    yield return type;
                break;
            case PropertyInfo property:
                foreach (var type in Unwrap(property.PropertyType))
                    yield return type;
                break;
            case FieldInfo field:
                foreach (var type in Unwrap(field.FieldType))
                    yield return type;
                break;
            case EventInfo @event:
                foreach (var type in Unwrap(@event.EventHandlerType!))
                    yield return type;
                break;
        }
    }

    private static IEnumerable<Type> Unwrap(Type type) {
        if (type.IsGenericParameter)
            yield break;
        if (type.HasElementType) {
            foreach (var inner in Unwrap(type.GetElementType()!))
                yield return inner;
            yield break;
        }
        if (type.IsGenericType) {
            foreach (var argument in type.GetGenericArguments().SelectMany(Unwrap))
                yield return argument;
            yield break;
        }
        yield return type;
    }

    [Test]
    public async Task SessionExtensionSeam_IsFrozenAfterBuild() {
        var convention = new PrefixConvention();
        var builder = SessionBuilder.CreateEmpty();
        builder.AddStorageConvention(convention);

        await Assert.That(builder.StorageConventions.Single()).IsSameReferenceAs(convention);
        var session = builder.Build(SessionOptions.Bare(TestCatalogs.Core));
        await Assert.That(session.StorageConventions.Single()).IsSameReferenceAs(convention);
        await Assert.That(() => session.SessionExtensions.Add(new PrefixConvention()))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task NeutralMaterializationMetadata_DrivesTheParameterlessConstructor() {
        var catalog = TestCatalogs.Blank.With(new MaterializationLibrary());
        var session = DomainSession.ForExtensions(["materialization"], catalog);
        var changes = new DomainChange[] {
            new SetDomainNameChange("Shop"),
            new AddPrimitiveTypeChange("Text", PrimitiveSemantics.Text, []),
            new AddEntityChange("Item", [
                new Property("Name", new DomainTypeReference("Text"), [new RequiredConstraint()]),
            ]),
        };
        var outcome = new DomainEvolution(catalog, new Domain("_", [])).ApplyAndAnalyze(changes, session: session);
        await Assert.That(outcome.Succeeded).IsTrue()
            .Because(string.Join("; ", outcome.Analysis.Diagnostics.Select(d => d.Message)));
        var domain = outcome.Root!;
        await Assert.That(outcome.Analysis.GetMetadata<PersistenceSurfaceMetadata>(domain)).IsNull();

        var module = session.Lower(domain, outcome.Analysis.RequireClean());
        var item = module.Single(type => type.Name == "Item");
        await Assert.That(item.Constructors!.Any(ctor =>
            ctor.AccessModifier == AccessModifier.Private
            && (ctor.Parameters is null || ctor.Parameters.Count == 0))).IsTrue();
    }

    [Test]
    public async Task ConstraintRequest_ReadsStorageOnlyThroughTheStorageExtension() {
        var compiled = new PolyCompiler(ProductCatalog.Catalog, new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Analyze(UnboundDomain, "unbound.poly");
        await Assert.That(compiled.Succeeded).IsTrue();
        var domain = compiled.Domain!;
        var entity = domain.Types.OfType<Entity>().Single();
        var property = entity.Properties.Single(p => p.Name == "Code");
        var request = new ConstraintCompileRequest(
            entity,
            property,
            property.Constraints.OfType<Poly.DomainModeling.Ontology.Constraints.UniqueConstraint>().Single(),
            new Dictionary<string, Poly.AbstractSyntax.Nodes.Parameter>(StringComparer.Ordinal),
            compiled.Analysis!.TypeSystem,
            domain,
            compiled.Analysis);

        await Assert.That(request.Domain).IsSameReferenceAs(domain);
        await Assert.That(request.Analysis).IsSameReferenceAs(compiled.Analysis);
        await Assert.That(request.StorageModel).IsNotNull();
        await Assert.That(request.RequireStorage().Name).IsEqualTo("Widget");
    }

    [Test]
    public async Task UnboundDomain_StillGetsDefaultLibrariesAndArtifacts() {
        var compiled = new PolyCompiler(ProductCatalog.Catalog, new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(UnboundDomain, "unbound.poly");

        await Assert.That(compiled.Succeeded).IsTrue()
            .Because(string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
        await Assert.That(compiled.Session!.Extensions).IsEquivalentTo(new[] { "storage", "persistence" });
        var names = compiled.Files.Select(file => file.FileName).ToList();
        await Assert.That(names).Contains("Widget.cs");
        await Assert.That(names.Any(name => name.EndsWith("DbContext.cs", StringComparison.Ordinal))).IsTrue();
        var widget = compiled.Files.Single(file => file.FileName == "Widget.cs").Source;
        await Assert.That(widget).Contains("private Widget() { }");

        var domain = compiled.Domain!;
        await Assert.That(compiled.Analysis!.GetMetadata<StorageMappingMetadata>(domain)).IsNotNull();
        await Assert.That(compiled.Analysis.GetMetadata<PersistenceSurfaceMetadata>(domain)).IsNotNull();
        await Assert.That(compiled.Analysis.GetMetadata<ParameterlessConstructorMetadata>(domain)).IsNotNull();
    }

    [Test]
    public async Task Open_OnBoundDefaultDomain_UsesTheBoundCatalog() {
        var compiled = new PolyCompiler(ProductCatalog.Catalog, new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Analyze(UnboundDomain, "unbound.poly");
        await Assert.That(compiled.Succeeded).IsTrue();
        var domain = compiled.Domain!;

        var opened = DomainSession.Open(domain);

        await Assert.That(opened.Extensions).IsEquivalentTo(new[] { "storage", "persistence" });
        await Assert.That(opened.Options.Catalog.Contains("storage")).IsTrue();
    }

    [Test]
    public async Task NeutralCoreSession_HasNoStorageMetadataOrAnalyzer() {
        var catalog = LibraryCatalog.Core.WithTargetTypeSystem(ClrTypeSystem.Shared);
        var session = DomainSession.ForExtensions([], catalog);
        var domain = new Domain("Neutral", [
            new PrimitiveType("Number", PrimitiveSemantics.Number, []),
            new Entity("Reading", [
                new Property("Amount", new DomainTypeReference("Number"), [new RangeConstraint(0L, 100L)]),
            ], [], [], []),
        ]);

        var analysis = session.Analyze(domain);

        await Assert.That(analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty()
            .Because(string.Join("; ", analysis.Diagnostics.Select(d => d.Message)));
        await Assert.That(analysis.GetMetadata<StorageMappingMetadata>(domain)).IsNull();
        await Assert.That(analysis.GetMetadata<PersistenceSurfaceMetadata>(domain)).IsNull();
        await Assert.That(analysis.GetMetadata<ParameterlessConstructorMetadata>(domain)).IsNull();
    }
}
