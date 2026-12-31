using Poly.AbstractSyntax.Nodes;
using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Runtime;
using Poly.Extensions.Product;
using Poly.Extensions.Storage;
using Poly.Interpretation;
using Poly.Tests.TestHelpers;

using TUnit.Assertions.Enums;

using CompileResult = Poly.Compilation.CompileResult;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// Slice 2 of derived direct-relationship keys: lowering, the module simulator, and storage
/// treat the derived key property as a normal stored required scalar. A relationship-only model
/// lowers to a real C# property/create slot/VM bag field, stores a real typed column, and key and
/// scoped-unique indexes over the derived column work; the cross-domain navigation contributes
/// no foreign-typed CLR member or storage navigation.
/// </summary>
public sealed class DerivedStoredKeyLoweringTests {
    private const string Producer = """
        domain Producer

        Run: public entity key(Id) {
          Id: Text unique prefixed("run_")
          Title: Text
        }
        """;

    private const string Consumer = """
        domain Consumer
        uses sqlite
        uses producer

        Projection: entity key(runId) {
          Id: Text unique prefixed("proj_")
          run: Run
          label: Text default("")
          HasRun: policy { runId != "" }
          Handle: action (value: Text) require runId != "blocked" {
            assign label to value
          }
          Mirror: action () {
            assign label to runId
          }
        }
        """;

    private const string ScopedConsumer = """
        domain Consumer
        uses sqlite
        uses producer

        Parent: entity key(Id) {
          Id: Text unique prefixed("par_")
          entries: many Entry
          Add: action (label: Text)
            require none entries where runId == label
          {
            create in entries { runId: label }
          }
        }

        Entry: entity key(Id) {
          Id: Text unique prefixed("ent_")
          run: Run
          parent: Parent
        }
        """;


    private const string OptionalConsumer = """
        domain Consumer
        uses sqlite
        uses producer

        Projection: entity key(Id) {
          Id: Text unique prefixed("proj_")
          run: Run optional
          label: Text default("")
        }
        """;

    private static WorkspaceCompileResult Compile(params (string File, string Source)[] documents) =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Analyze([.. documents.Select(document => new WorkspaceDocument(document.File, document.Source))]);

    private static string Diagnostics(WorkspaceCompileResult result) =>
        string.Join("; ", result.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));

    private static CompileResult Document(WorkspaceCompileResult result, string file) {
        var document = result.Documents.Single(candidate => Path.GetFileName(candidate.File) == file);
        if (!document.Succeeded)
            throw new InvalidOperationException(Diagnostics(result));
        return document;
    }

    private static MethodDefinitionNode Method(TypeDefinitionNode type, string name) =>
        type.Methods!.Single(method => string.Equals(method.Name, name, StringComparison.Ordinal));

    private static bool ContainsMember(Node? body, string memberName) =>
        body is not null && LoweredModuleTestHelpers.PreOrder(body)
            .Any(node => node is Member member && string.Equals(member.MemberName, memberName, StringComparison.Ordinal));

    [Test]
    public async Task Lowering_RelationshipOnlyModel_EmitsDerivedPropertyCreateSlotAndReads() {
        var document = Document(Compile(("producer.poly", Producer), ("consumer.poly", Consumer)), "consumer.poly");
        var domain = document.Domain!;
        var entity = domain.Types.OfType<Entity>().Single(candidate => candidate.Name == "Projection");
        await Assert.That(entity.Properties.Any(property => property.Name == "runId")).IsFalse();
        await Assert.That(entity.KeyProperties).IsEquivalentTo(["runId"]);

        var module = DomainProgramProjection.ToSyntax(domain, document.Analysis!.RequireClean());
        var projection = module.Single(type => type.Name == "Projection");

        var properties = projection.Properties ?? [];
        await Assert.That(properties.Select(property => property.Name).ToList())
            .IsEquivalentTo(["Id", "runId", "label"], CollectionOrdering.Matching);
        var derived = properties.Single(property => property.Name == "runId");
        await Assert.That(derived.MemberType!.States(typeof(string))).IsTrue();
        await Assert.That(derived.Constraints!.Any(constraint => constraint is Constant { Value: "required" })).IsTrue();
        await Assert.That(properties.Any(property =>
            property.MemberType is NamedTypeReference { TypeName: "Run" })).IsFalse();

        var create = Method(projection, "Create");
        await Assert.That(create.IsStatic).IsTrue();
        var runIdParameter = create.Parameters!.Single(parameter => parameter.Name == "runId");
        await Assert.That(runIdParameter.TypeReference.States(typeof(string))).IsTrue();
        await Assert.That(runIdParameter.DefaultValue).IsNull();

        await Assert.That(ContainsMember(Method(projection, "HasRun").Body, "runId")).IsTrue();
        await Assert.That(ContainsMember(Method(projection, "Handle").Body, "runId")).IsTrue();
        await Assert.That(ContainsMember(Method(projection, "Mirror").Body, "runId")).IsTrue();
    }

    [Test]
    public async Task Storage_DerivedKey_EmitsTypedRequiredColumnAndKeyIndex() {
        var document = Document(Compile(("producer.poly", Producer), ("consumer.poly", Consumer)), "consumer.poly");
        var domain = document.Domain!;
        var storage = document.Analysis!.GetMetadata<StorageMappingMetadata>(domain)!.Storage;
        var projection = storage.Entities.Single(entity => entity.Name == "Projection");

        await Assert.That(projection.Columns.Select(column => column.Name).ToList())
            .IsEquivalentTo(["Id", "runId", "label"], CollectionOrdering.Matching);
        var runId = projection.Columns.Single(column => column.Name == "runId");
        await Assert.That(runId.DomainType).IsEqualTo("Text");
        await Assert.That(runId.ClrTypeName).IsEqualTo("string");
        await Assert.That(runId.ColumnType).IsEqualTo("TEXT");
        await Assert.That(runId.IsRequired).IsTrue();
        await Assert.That(runId.IsUnique).IsFalse();
        await Assert.That(runId.HasDefault).IsFalse();
        await Assert.That(runId.Constraints).IsEmpty();

        await Assert.That(projection.KeyIndex).IsNotNull();
        await Assert.That(projection.KeyIndex!.Columns.Select(column => column.Name).ToList())
            .IsEquivalentTo(["runId"], CollectionOrdering.Matching);
        await Assert.That(projection.ReferenceNavigations.Any(navigation => navigation.PropertyName == "Run")).IsFalse();
        await Assert.That(storage.Relationships).IsEmpty();

        // Standalone StorageAnalyzer without analysis falls back to the domain's derived property.
        var standalone = new StorageAnalyzer(domain).Analyze();
        var standaloneRunId = standalone.Entities.Single(entity => entity.Name == "Projection")
            .Columns.Single(column => column.Name == "runId");
        await Assert.That(standaloneRunId.IsRequired).IsTrue();
    }

    [Test]
    public async Task Storage_ScopedUniqueIndex_DerivesOverDerivedKeyColumn() {
        var document = Document(Compile(("producer.poly", Producer), ("consumer.poly", ScopedConsumer)), "consumer.poly");
        var domain = document.Domain!;
        var storage = document.Analysis!.GetMetadata<StorageMappingMetadata>(domain)!.Storage;
        var entry = storage.Entities.Single(entity => entity.Name == "Entry");
        var runId = entry.Columns.Single(column => column.Name == "runId");
        await Assert.That(runId.IsRequired).IsTrue();
        await Assert.That(runId.ColumnType).IsEqualTo("TEXT");

        var index = storage.ScopedUniqueIndexes.Single();
        await Assert.That(index.EntityName).IsEqualTo("Entry");
        await Assert.That(index.KeyProperties).IsEquivalentTo(["RunId"]);
        await Assert.That(index.Columns).Contains("runId");
    }

    [Test]
    public async Task Runtime_CreateRequiresDerivedKey_StoresIt_AndActionReadsIt() {
        var document = Document(Compile(("producer.poly", Producer), ("consumer.poly", Consumer)), "consumer.poly");
        var domain = document.Domain!;
        var session = document.Session!;
        _ = RuntimeAnalysisCache.GetOrLower(domain, session, document.Analysis!.RequireClean());
        var executor = new ModuleInstanceExecutor(domain);

        var missing = executor.Create("Projection", new Dictionary<string, object?>());
        await Assert.That(missing.Succeeded).IsFalse();
        await Assert.That(missing.Failure!.Kind).IsEqualTo(FailureKind.Required);
        await Assert.That(missing.Failure.ElementPath).IsEqualTo("Projection.runId");

        var created = executor.Create("Projection", new Dictionary<string, object?> {
            ["runId"] = "run_abc",
        });
        await Assert.That(created.Succeeded).IsTrue().Because(created.Error ?? "");
        var instance = created.Instance!;
        await Assert.That(instance.Bag["runId"]).IsEqualTo("run_abc");

        var mirrored = executor.Invoke(instance, "Mirror");
        await Assert.That(mirrored.Succeeded).IsTrue().Because(mirrored.Error ?? "");
        await Assert.That(instance.Bag["label"]).IsEqualTo("run_abc");

        await Assert.That(executor.EvaluatePolicy(instance, "HasRun")).IsTrue();
    }

    [Test]
    public async Task Lowering_OptionalRelationship_DerivesNullableOptionalPropertyAndCreateParameter() {
        var document = Document(Compile(("producer.poly", Producer), ("consumer.poly", OptionalConsumer)), "consumer.poly");
        var domain = document.Domain!;
        var entity = domain.Types.OfType<Entity>().Single(candidate => candidate.Name == "Projection");
        await Assert.That(entity.Properties.Any(property => property.Name == "runId")).IsFalse();

        var module = DomainProgramProjection.ToSyntax(domain, document.Analysis!.RequireClean());
        var projection = module.Single(type => type.Name == "Projection");
        var properties = projection.Properties ?? [];
        var derived = properties.Single(property => property.Name == "runId");
        await Assert.That(derived.MemberType).IsTypeOf<OptionalTypeReference>();
        await Assert.That(((OptionalTypeReference)derived.MemberType!).InnerType.States(typeof(string))).IsTrue();
        await Assert.That(derived.Constraints).IsNull();

        var create = Method(projection, "Create");
        var runIdParameter = create.Parameters!.Single(parameter => parameter.Name == "runId");
        await Assert.That(runIdParameter.TypeReference).IsTypeOf<OptionalTypeReference>();
        await Assert.That(runIdParameter.DefaultValue).IsTypeOf<Default>();
    }

    [Test]
    public async Task Storage_OptionalRelationship_DerivesNullableColumnAndIndex() {
        var document = Document(Compile(("producer.poly", Producer), ("consumer.poly", OptionalConsumer)), "consumer.poly");
        var domain = document.Domain!;
        var storage = document.Analysis!.GetMetadata<StorageMappingMetadata>(domain)!.Storage;
        var projection = storage.Entities.Single(entity => entity.Name == "Projection");
        var runId = projection.Columns.Single(column => column.Name == "runId");
        await Assert.That(runId.DomainType).IsEqualTo("Text");
        await Assert.That(runId.ClrTypeName).IsEqualTo("string");
        await Assert.That(runId.ColumnType).IsEqualTo("TEXT");
        await Assert.That(runId.IsRequired).IsFalse();
        await Assert.That(runId.IsUnique).IsFalse();

        await Assert.That(projection.KeyIndex).IsNotNull();
        await Assert.That(projection.KeyIndex!.Columns.Select(column => column.Name).ToList())
            .IsEquivalentTo(["Id"], CollectionOrdering.Matching);

        var standalone = new StorageAnalyzer(domain).Analyze();
        var standaloneRunId = standalone.Entities.Single(entity => entity.Name == "Projection")
            .Columns.Single(column => column.Name == "runId");
        await Assert.That(standaloneRunId.IsRequired).IsFalse();
    }

    [Test]
    public async Task Runtime_CreateWithoutOptionalDerivedKey_SucceedsAndStoresNull() {
        var document = Document(Compile(("producer.poly", Producer), ("consumer.poly", OptionalConsumer)), "consumer.poly");
        var domain = document.Domain!;
        var session = document.Session!;
        _ = RuntimeAnalysisCache.GetOrLower(domain, session, document.Analysis!.RequireClean());
        var executor = new ModuleInstanceExecutor(domain);

        var created = executor.Create("Projection", new Dictionary<string, object?>());
        await Assert.That(created.Succeeded).IsTrue().Because(created.Error ?? "");
        await Assert.That(created.Instance!.Bag.TryGetValue("runId", out var unlinked)).IsTrue();
        await Assert.That(unlinked).IsNull();

        var linked = executor.Create("Projection", new Dictionary<string, object?> { ["runId"] = "run_abc" });
        await Assert.That(linked.Succeeded).IsTrue().Because(linked.Error ?? "");
        await Assert.That(linked.Instance!.Bag["runId"]).IsEqualTo("run_abc");
    }
}
