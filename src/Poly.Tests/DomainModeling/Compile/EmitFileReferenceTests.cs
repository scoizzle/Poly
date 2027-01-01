using Poly.DomainModeling.Analysis;
using Poly.Extensions.CSharp;

using CompileMode = Poly.Compilation.CompileMode;
using Compiler = Poly.Compilation.HostCompilation;
using DbmsPack = Poly.Compilation.DbmsPack;

namespace Poly.Tests.DomainModeling.Compile;

/// <summary>
/// A5b: every printed file artifact references the tree it was printed from.
/// <see cref="AllowedWithoutTreeReference"/> is the only exception.
/// </summary>
public sealed class EmitFileReferenceTests {
    /// <summary>Printed file names allowed to have no tree reference: demo.http and appsettings.json.</summary>
    private static readonly string[] AllowedWithoutTreeReference = ["demo.http", "appsettings.json"];

    private const string Parking = """
        domain Parking

        Permit: entity {
          Plate: Text
          Open: stage { }
        }

        Garage: entity {
          Name: Text
        }
        """;

    private const string Hosted = """
        domain Catalog
        uses temporal
        uses storage
        uses sqlite
        uses http

        Item: public entity {
          Name: Text
          Qty: Number
        }
        """;

    [Test]
    public async Task Emit_RegistersEachCsFile_WithAReferenceToItsTree() {
        var (domain, analysis, session) = SliceCProducerLoopCatalogTests.Evolve(Parking);

        var files = session.Emit(domain, analysis.RequireClean());
        var catalog = session.ArtifactCatalog;

        await Assert.That(catalog.FindDanglingOrWrongType()).IsEmpty();
        foreach (var (fileName, source) in files) {
            var artifact = catalog.Artifacts.Single(a =>
                a.Descriptor.Id.Type == ContributedFile.Type && ContributedFile.FileName(a) == fileName);
            await Assert.That(artifact.Descriptor.Producer).IsEqualTo("Emit");
            await Assert.That(ContributedFile.Text(artifact)).IsEqualTo(source);
            var target = artifact.Descriptor.References.Single();
            var tree = catalog.Find(target);
            await Assert.That(tree).IsNotNull();
            await Assert.That(tree!.Descriptor.Id.Type).IsEqualTo(target.Type);
            if (fileName == "Poly.Types.cs") {
                await Assert.That(target.Type).IsEqualTo("scaffolding");
                await Assert.That(target.Path).IsEqualTo(domain.Name);
                await Assert.That(tree.Payload is IReadOnlyList<TypeDefinitionNode>).IsTrue();
            }
            else if (fileName == "Poly.Runtime.cs") {
                await Assert.That(target.Type).IsEqualTo(GeneratedTree.Type);
                await Assert.That(tree.Payload).IsTypeOf<CompilationUnitNode>();
            }
            else {
                await Assert.That(target.Type).IsEqualTo("entity");
                await Assert.That(target.Segments[^1] + ".cs").IsEqualTo(fileName);
                await Assert.That(tree.Payload is IReadOnlyList<TypeDefinitionNode>).IsTrue();
            }
        }
    }

    [Test]
    public async Task Compile_EveryPrintedFile_ReferencesItsTree_ExceptDemoHttp() {
        await Assert.That(AllowedWithoutTreeReference).IsEquivalentTo(["demo.http", "appsettings.json"]);

        var result = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds).Compile(Hosted, CompileMode.Entities, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue().Because(
            result.Errors is null ? "" : string.Join("; ", result.Errors));
        var catalog = result.Catalog!;
        var files = catalog.Artifacts.Where(a => a.Descriptor.Id.Type == ContributedFile.Type).ToList();
        await Assert.That(files.Select(ContributedFile.FileName).ToList()).Contains("Item.cs");
        await Assert.That(files.Select(ContributedFile.FileName).ToList()).Contains("Poly.Types.cs");
        await Assert.That(files.Select(ContributedFile.FileName).ToList()).Contains("Program.cs");
        await Assert.That(files.Select(ContributedFile.FileName).ToList()).Contains("demo.http");
        await Assert.That(files.Select(ContributedFile.FileName).ToList()).Contains("appsettings.json");
        await Assert.That(files.Any(f => ContributedFile.FileName(f).EndsWith("DbContext.cs", StringComparison.Ordinal)))
            .IsTrue();

        foreach (var file in files) {
            var name = ContributedFile.FileName(file);
            if (AllowedWithoutTreeReference.Contains(name, StringComparer.Ordinal)) {
                await Assert.That(file.Descriptor.References).IsEmpty();
                continue;
            }

            var target = file.Descriptor.References.Single();
            var tree = catalog.Find(target);
            await Assert.That(tree).IsNotNull();
            await Assert.That(tree!.Descriptor.Id.Type).IsEqualTo(target.Type);
            await Assert.That(target.Type).IsEqualTo(ExpectedTreeType(name));
            if (tree.Payload is CompilationUnitNode unit) {
                // The emitter prints through its generated-code writer (member-name projection and idiom
                // simplification), so predict with the same writer and strip the redundant qualifier from both.
                var domain = (Poly.DomainModeling.Ontology.Domain)catalog
                    .Find(ArtifactId.Create(["Catalog"], "source-domain"))!.Payload!;
                var expected = new CSharpWriter(DomainSessionEmitExtensions.MemberNameMap(domain)).Write(unit)
                    .Replace("System.Collections.Generic.", "", StringComparison.Ordinal);
                var actual = ContributedFile.Text(file).Replace("System.Collections.Generic.", "", StringComparison.Ordinal);
                if (name == "Poly.Runtime.cs") {
                    // Single-domain EF apps append the shared storage/transaction helper source after the
                    // support tree; the tree still prints its own prefix verbatim.
                    await Assert.That(actual).StartsWith(expected);
                    if (actual.Length > expected.Length)
                        await Assert.That(actual).Contains("public static class PolyRuntimeStorage");
                }
                else {
                    await Assert.That(actual).IsEqualTo(expected);
                }
            }
        }

        await Assert.That(catalog.FindDanglingOrWrongType()).IsEmpty();
    }

    [Test]
    public async Task Emit_FilePointingAtTheWrongTreeType_FailsTheDanglingCheck() {
        var (domain, analysis, session) = SliceCProducerLoopCatalogTests.Evolve(Parking);
        session.Emit(domain, analysis.RequireClean());
        var catalog = session.ArtifactCatalog;
        await Assert.That(catalog.FindDanglingOrWrongType()).IsEmpty();

        // Path Parking exists (scaffolding, source-domain), but not as an entity tree.
        catalog.Register(ContributedFile.Create(
            domain,
            "extra.cs",
            "class Extra {}",
            "Test",
            [ArtifactId.Create([domain.Name], "entity")]));

        var problem = catalog.FindDanglingOrWrongType().Single();
        await Assert.That(problem.Kind).IsEqualTo(ArtifactReferenceProblemKind.WrongType);
        await Assert.That(problem.From).IsEqualTo(ArtifactId.Parse("Parking/extra.cs#file"));
        await Assert.That(problem.Target).IsEqualTo(ArtifactId.Parse("Parking#entity"));
    }

    private static string ExpectedTreeType(string fileName) => fileName switch {
        "Poly.Types.cs" => "scaffolding",
        "Program.cs" or "Poly.Runtime.cs" or "Poly.Runtime.Http.cs" or "Poly.Runtime.Problem.cs" => GeneratedTree.Type,
        _ when fileName.EndsWith("DbContext.cs", StringComparison.Ordinal) => GeneratedTree.Type,
        _ when fileName.EndsWith("Handlers.cs", StringComparison.Ordinal) => GeneratedTree.Type,
        _ when fileName.EndsWith("Dtos.cs", StringComparison.Ordinal) => GeneratedTree.Type,
        _ when fileName.EndsWith("HostAccess.cs", StringComparison.Ordinal) => GeneratedTree.Type,
        _ when fileName.EndsWith("Projections.cs", StringComparison.Ordinal) => GeneratedTree.Type,
        _ => "entity",
    };
}