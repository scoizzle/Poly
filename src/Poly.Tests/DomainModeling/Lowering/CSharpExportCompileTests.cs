using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.Extensions.Http;
using Poly.DomainModeling.Ontology;
using Poly.Compilation;
using Poly.Extensions.Storage.Sqlite;

using Compiler = Poly.Compilation.HostCompilation;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// L-22 (#604): the generated C# honours DSL visibility. A type or action prints <c>public</c> iff it is
/// marked <c>public</c>, otherwise <c>internal</c>; a member of a public type whose signature would name an
/// internal type is demoted to <c>internal</c>; the host's DbContext and DTOs follow. Every export compiles
/// with warnings as errors. Created standalone here; later export slices extend it.
/// </summary>
public sealed class CSharpExportCompileTests {
    private static readonly LibraryCatalog Catalog = TestCatalogs.Core
        .With(new SqliteLibrary())
        .With(new HttpLibrary());

    private static readonly string[] Seed = [.. ProductCatalog.AuthoringSeed, "sqlite"];

    private sealed record Exported(IReadOnlyList<(string FileName, string Source)> Files, CSharpCompilation Compilation) {
        public string AllText => string.Join("\n", Files.Select(f => f.Source));

        public IReadOnlyList<string> Diagnostics => Compilation.GetDiagnostics()
            .Where(d => d.Severity is Microsoft.CodeAnalysis.DiagnosticSeverity.Error
                or Microsoft.CodeAnalysis.DiagnosticSeverity.Warning)
            .Select(d => d.ToString())
            .ToArray();

        public INamedTypeSymbol Type(string name) =>
            AllTypes(Compilation.GlobalNamespace).First(t => t.Name == name && t.ContainingType is null);

        public IEnumerable<IMethodSymbol> Methods(string type, string name) =>
            Type(type).GetMembers(name).OfType<IMethodSymbol>();
    }

    private static IEnumerable<INamedTypeSymbol> AllTypes(INamespaceSymbol ns) {
        foreach (var type in ns.GetTypeMembers())
            yield return type;
        foreach (var child in ns.GetNamespaceMembers())
            foreach (var type in AllTypes(child))
                yield return type;
    }

    private static Exported Export(string poly) {
        var session = DomainSession.ForSource(DslFrontEnd.Instance, poly, Seed, Catalog);
        var changes = DomainCompilation.WithSeed(new PolyDslParser(poly, session).Parse(), Seed);
        var outcome = new DomainEvolution(TestCatalogs.Core, new Domain("_", [])).ApplyAndAnalyze(changes, session: session);
        if (!outcome.Succeeded) {
            throw new InvalidOperationException(string.Join("; ", outcome.Analysis.Diagnostics
                .Where(d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error)
                .Select(d => d.Message)));
        }

        return Compile(session.Emit(outcome.Root, outcome.Analysis.RequireClean()));
    }

    private static Exported ExportHost(string poly) {
        var result = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(poly, CompileMode.All, DbmsPack.Sqlite);
        if (!result.Success)
            throw new InvalidOperationException(string.Join("; ", result.Errors ?? []));
        // Program.cs is a top-level ASP.NET host: it needs the web SDK references this gate does not load,
        // so the booted PackOracle fixtures cover it. The DbContext, entities and DTO file compile here.
        var all = result.Files!.Select(f => (f.FileName, f.Source)).ToArray();
        return Compile(all, all
            .Where(f => f.FileName.EndsWith(".cs", StringComparison.Ordinal) && f.FileName != "Program.cs")
            .ToArray());
    }

    private static Exported Compile(
        IReadOnlyList<(string FileName, string Source)> files,
        IReadOnlyList<(string FileName, string Source)>? compiled = null) {
        var trees = (compiled ?? files).Select(f => CSharpSyntaxTree.ParseText(f.Source, path: f.FileName)).ToArray();
        var references = RoslynReferences.Platform
            .Append(RoslynReferences.Of(typeof(System.ComponentModel.DataAnnotations.RequiredAttribute).Assembly))
            .ToArray();
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            .WithGeneralDiagnosticOption(ReportDiagnostic.Error);
        return new Exported(files, CSharpCompilation.Create("L22_" + Guid.NewGuid().ToString("N"), trees, references, options));
    }

    private const string Repro604 = """
        domain Vis

        Money: value {
          Amount: Number
        }

        Pub: public value {
          Amount: Number
        }

        Hidden: entity {
          Count: Number default(0)
          Bump: action { assign Count to Count + 1 }
        }

        Shown: public entity {
          Count: Number default(0)
          Secret: action { assign Count to Count + 1 }
          Set: public action { assign Count to 1 }
        }
        """;

    private const string InternalOrderInternalLine = """
        domain Shop

        Line: entity {
          Qty: Number default(1)
        }

        Order: entity {
          Total: Number default(0)
          lines: many Line
          main: Line
          AddLine: action (qty: Number) {
            create in lines { Qty: qty }
          }
        }
        """;

    [Test]
    public async Task Export_WhenEntityNotPublic_EmitsInternalAndCompiles() {
        var e = Export(Repro604);

        await Assert.That(e.Type("Hidden").DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        await Assert.That(e.Type("Money").DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        await Assert.That(e.Type("Shown").DeclaredAccessibility).IsEqualTo(Accessibility.Public);
        await Assert.That(e.Type("Pub").DeclaredAccessibility).IsEqualTo(Accessibility.Public);
        await Assert.That(e.Methods("Shown", "Set").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Public);
        await Assert.That(e.Methods("Shown", "Secret").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        await Assert.That(e.Methods("Hidden", "Bump").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        await Assert.That(e.Methods("Hidden", "Create").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        await Assert.That(e.Diagnostics).IsEmpty();
    }

    [Test]
    public async Task Export_Issue604Repro_HidesInternalAndKeepsPublicSurface() {
        var e = Export("""
            domain Vis

            Money: value {
              Amount: Number
            }

            Pub: public value {
              Amount: Number
            }

            Hidden: entity {
              Total: Number
              Bump: action (n: Number) { assign Total to n }
            }

            Shown: public entity {
              Total: Number
              Set: public action (n: Number, p: Pub) { assign Total to n }
              Secret: action (n: Number) { assign Total to n }
            }
            """);

        await Assert.That(e.Type("Hidden").DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        await Assert.That(e.Type("Money").DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        await Assert.That(e.Type("Shown").DeclaredAccessibility).IsEqualTo(Accessibility.Public);
        await Assert.That(e.Type("Pub").DeclaredAccessibility).IsEqualTo(Accessibility.Public);
        await Assert.That(e.Methods("Shown", "Set").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Public);
        await Assert.That(e.Methods("Shown", "Secret").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        await Assert.That(e.Diagnostics).IsEmpty();
    }

    [Test]
    public async Task Export_WhenActionNotPublic_PrintsInternalMethod() {
        var text = Export(Repro604).AllText;

        await Assert.That(text).Contains("internal DomainResult Secret(");
        await Assert.That(text).Contains("public DomainResult Set(");
    }

    [Test]
    public async Task Export_WhenInternalEntityRelatesToInternalEntity_WriteOnlyNavigationsAreInternalCreateIsInternalAndCompile() {
        var e = Export(InternalOrderInternalLine);

        await Assert.That(e.Type("Order").DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        await Assert.That(e.Type("Line").DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        var order = e.Type("Order");
        await Assert.That(order.GetMembers("Lines").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        await Assert.That(order.GetMembers("Main").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        var creates = order.GetMembers().OfType<IMethodSymbol>()
            .Where(m => m.Name.StartsWith("Create", StringComparison.Ordinal)).ToArray();
        await Assert.That(creates.Length).IsGreaterThan(0);
        await Assert.That(creates.All(m => m.DeclaredAccessibility == Accessibility.Internal)).IsTrue();
        await Assert.That(e.Diagnostics).IsEmpty();
    }

    // L-16a: Create{Nav} is internal on every entity, public ones included. Read from the compiled compilation's
    // symbols (the wrapper and its private body), never from printed text.
    [Test]
    public async Task CreateNav_OnPublicEntity_IsInternal() {
        var e = Export("""
            domain Shop

            Line: public entity {
              Qty: Number default(1)
            }

            Order: public entity {
              Total: Number default(0)
              lines: many Line
              AddLine: action (qty: Number) {
                create in lines { Qty: qty }
              }
            }
            """);

        var order = e.Type("Order");
        await Assert.That(order.DeclaredAccessibility).IsEqualTo(Accessibility.Public);
        var createNav = e.Methods("Order", "CreateLines").ToArray();
        await Assert.That(createNav.Length).IsEqualTo(1);
        await Assert.That(createNav[0].DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        await Assert.That(order.GetMembers().OfType<IMethodSymbol>()
            .Where(m => m.Name.Contains("CreateLines", StringComparison.Ordinal))
            .All(m => m.DeclaredAccessibility is Accessibility.Internal or Accessibility.Private)).IsTrue();
        await Assert.That(e.Diagnostics).IsEmpty();
    }

    private static string DbContextText(Exported e) =>
        e.Files.Single(f => f.FileName.EndsWith("DbContext.cs", StringComparison.Ordinal)).Source;

    // L-22b: the navigation prints internal (the surface stays closed), the pack maps it explicitly, and the whole
    // host compiles with warnings as errors. A8 pins the F2 consequence: Create and Create{Nav} are internal too.
    // #913: a `Time` property prints `TimeOnly`, which is the file's only System type when the document has no
    // Date, DateTime, TimeSpan or Guid property — so the `using System;` inference has to list TimeOnly too.
    [Test]
    public async Task Export_WhenTimeIsTheOnlySystemType_EmitsUsingSystemAndCompiles() {
        var e = Export("""
            domain Slot
            Meeting: entity {
              Starts: Time
            }
            """);

        var meeting = e.Files.Single(f => string.Equals(f.FileName, "Meeting.cs", StringComparison.Ordinal)).Source;
        await Assert.That(meeting).Contains("TimeOnly");
        await Assert.That(meeting).Contains("using System;");
        await Assert.That(e.Diagnostics).IsEmpty();
    }

    [Test]
    public async Task Export_WhenPublicEntityHasManyNavToInternalEntity_NavigationIsInternalAndMappedAndCompiles() {
        var e = ExportHost("""
            domain Shop
            uses sqlite
            uses http

            Line: entity {
              Qty: Number range(1, 100)
            }

            Order: public entity {
              Code: Text unique length(3, 8)
              lines: many Line
              AddLine: public action (qty: Number) { create in lines { Qty: qty } }
            }
            """);

        await Assert.That(e.Type("Order").GetMembers("Lines").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        await Assert.That(e.Methods("Order", "Create").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Public);
        await Assert.That(e.Methods("Order", "CreateLines").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        await Assert.That(e.Methods("Order", "AddLine").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Public);
        var db = DbContextText(e);
        await Assert.That(db).Contains("modelBuilder.Entity<Order>().HasMany(e => e.Lines).WithOne()");
        await Assert.That(db).DoesNotContain("b.HasMany(");
        await Assert.That(db).Contains("b.Navigation(e => e.Lines).UsePropertyAccessMode(PropertyAccessMode.Field)");
        await Assert.That(db.IndexOf("HasMany(", StringComparison.Ordinal))
            .IsLessThan(db.IndexOf("Navigation(e => e.Lines)", StringComparison.Ordinal));
        await Assert.That(e.Diagnostics).IsEmpty();
    }

    // #1012: inside a class deriving from DbContext, `nameof(Entry.Children)` binds Entry to the inherited method
    // DbContext.Entry<TEntity>(TEntity) (CS0119). The navigation's entity is spelled `<namespace>.<name>` there, as
    // every other host file spells a generated domain type.
    [Test]
    public async Task ExportHost_EntityNamedLikeADbContextMember_QualifiesTheNameofAndCompiles() {
        var e = ExportHost("""
            domain Filesystem
            uses sqlite
            uses http

            Entry: entity {
              Name: Text unique
              Size: Number range(0, )
              children: many owned Entry
              Directory: stage {
                Put: action (child: Text) { create in children { Name: child Size: 0 } }
              }
              File: stage { }
            }
            """);

        await Assert.That(DbContextText(e)).Contains("b.Navigation(e => e.Children).UsePropertyAccessMode(PropertyAccessMode.Field)");
        await Assert.That(e.Diagnostics).IsEmpty();
    }

    [Test]
    public async Task Export_WhenPublicEntityHasSingularNavToInternalEntity_NavigationIsInternalAndMappedAndCompiles() {
        var e = ExportHost("""
            domain Shop
            uses sqlite
            uses http

            Receipt: entity {
              Note: Text
            }

            Order: public entity {
              Code: Text unique length(3, 8)
              receipt: one Receipt optional
              Issue: public action (note: Text) { create in receipt { Note: note } }
            }
            """);

        await Assert.That(e.Type("Order").GetMembers("Receipt").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        await Assert.That(e.Methods("Order", "Create").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        await Assert.That(e.Methods("Order", "CreateReceipt").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        await Assert.That(DbContextText(e)).Contains("modelBuilder.Entity<Order>().HasOne(e => e.Receipt).WithMany()");
        await Assert.That(DbContextText(e)).DoesNotContain("b.HasOne(");
        await Assert.That(e.Diagnostics).IsEmpty();
    }

    // The peer declares the pairing (`via` on the target): analysis resolves it once, the pack reads that fact.
    [Test]
    public async Task Export_WhenPeerDeclaresVia_ManyNavMapsWithTheResolvedInverse() {
        var e = ExportHost("""
            domain Shop
            uses sqlite
            uses http

            Line: entity {
              Qty: Number range(1, 100)
              order: Order via lines
            }

            Order: public entity {
              Code: Text unique length(3, 8)
              lines: many owned Line
              AddLine: public action (qty: Number) { create in lines { Qty: qty } }
            }
            """);

        await Assert.That(e.Type("Order").GetMembers("Lines").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        // Line.order is unread and dropped; the write-only collection maps with an unnamed inverse.
        await Assert.That(e.Type("Line").GetMembers("Order")).IsEmpty();
        // #526: Create no longer takes the internal Line collection, so it exposes no internal type and stays public.
        await Assert.That(e.Methods("Order", "Create").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Public);
        await Assert.That(e.Methods("Order", "CreateLines").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        await Assert.That(DbContextText(e)).Contains("modelBuilder.Entity<Line>().HasOne<Order>().WithMany(i => i.Lines)");
        await Assert.That(DbContextText(e)).DoesNotContain("b.HasMany(");
        await Assert.That(e.Diagnostics).IsEmpty();
    }

    // Reverse shape: the public entity is the child; its singular nav to the internal parent is the internal one.
    [Test]
    public async Task Export_WhenPublicChildNavigatesToInternalParent_SingularNavIsInternalAndMapsWithItsCollectionInverse() {
        var e = ExportHost("""
            domain Shop
            uses sqlite
            uses http

            Order: entity {
              Code: Text unique length(3, 8)
              lines: many Line
            }

            Line: public entity {
              Qty: Number range(1, 100)
              order: Order
            }
            """);

        await Assert.That(e.Type("Line").GetMembers("Order").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        // Order.lines is an unread collection and is dropped; only the write-only Line.order remains.
        await Assert.That(e.Type("Order").GetMembers("Lines")).IsEmpty();
        await Assert.That(e.Methods("Line", "Create").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        var db = DbContextText(e);
        await Assert.That(db).Contains("modelBuilder.Entity<Line>().HasOne(e => e.Order).WithMany()");
        await Assert.That(e.Diagnostics).IsEmpty();
    }

    // The predicate is exactly "owner public AND target internal": every other pairing prints and maps as before.
    // A decided relationship is mapped once after the entity blocks (`modelBuilder.Entity<T>().HasMany(`); a
    // printed-internal navigation does not add a second bare mapping inside the entity block.
    [Test]
    [Arguments("public", "public")]
    [Arguments("", "")]
    [Arguments("", "public")]
    public async Task Export_WhenNavigationIsNotPublicOwnerToInternalTarget_EmitsNoExplicitMapping(string ownerVisibility, string lineVisibility) {
        var owner = ownerVisibility.Length == 0 ? "Order: entity" : "Order: public entity";
        var line = lineVisibility.Length == 0 ? "Line: entity" : "Line: public entity";
        var e = ExportHost($$"""
            domain Shop
            uses sqlite
            uses http

            {{line}} {
              Qty: Number range(1, 100)
            }

            {{owner}} {
              Code: Text unique length(3, 8)
              lines: many Line
            }
            """);

        // An unread one-way collection is dropped from the entity and mapped through a shadow FK only.
        await Assert.That(e.Type("Order").GetMembers("Lines")).IsEmpty();
        var db = DbContextText(e);
        await Assert.That(db).DoesNotContain("b.HasMany(");
        await Assert.That(db).DoesNotContain("b.HasOne(");
        await Assert.That(e.Diagnostics).IsEmpty();
    }

    [Test]
    [Arguments("public", "public")]
    [Arguments("", "")]
    [Arguments("", "public")]
    public async Task Export_WhenSingularNavigationIsNotPublicOwnerToInternalTarget_EmitsExplicitMappingForWriteOnlyNavigation(string ownerVisibility, string targetVisibility) {
        var owner = ownerVisibility.Length == 0 ? "Order: entity" : "Order: public entity";
        var target = targetVisibility.Length == 0 ? "Receipt: entity" : "Receipt: public entity";
        var e = ExportHost($$"""
            domain Shop
            uses sqlite
            uses http

            {{target}} {
              Note: Text
            }

            {{owner}} {
              Code: Text unique length(3, 8)
              receipt: one Receipt
            }
            """);

        await Assert.That(e.Type("Order").GetMembers("Receipt").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        var db = DbContextText(e);
        await Assert.That(db).Contains("modelBuilder.Entity<Order>().HasOne(e => e.Receipt).WithMany()");
        await Assert.That(db).DoesNotContain("b.HasOne(");
        await Assert.That(db).DoesNotContain("b.HasMany(");
        await Assert.That(e.Diagnostics).IsEmpty();
    }

    // E-03 binding re-check: printed types live in the domain namespace, and the host qualifies an entity
    // named `Program` or like its domain. DomainAccess matches domain types by simple name, so a qualified
    // name must never reach it: demotion, the explicit EF mapping and the host clamp still apply on those shapes.
    [Test]
    [Arguments("Shop", "Order")]
    [Arguments("Registration", "Program")]
    [Arguments("Library", "Library")]
    public async Task Export_NamespacedDomain_PublicOwnerWithInternalTargets_StaysDemotedMappedAndClamped(string domainName, string owner) {
        var e = ExportHost($$"""
            domain {{domainName}}
            uses sqlite
            uses http

            Money: value {
              Amount: Number
            }

            Line: entity {
              Qty: Number range(1, 100)
            }

            {{owner}}: public entity {
              Code: Text unique length(3, 8)
              Total: Number default(0)
              lines: many Line
              Pay: action (bill: Money) { assign Total to Total + 1 }
            }
            """);

        var db = DbContextText(e);
        await Assert.That(e.AllText).Contains($"namespace {domainName};");
        // By metadata name: a referenced assembly may declare its own global `Program`.
        var ownerType = e.Compilation.GetTypeByMetadataName($"{domainName}.{owner}")!;
        // The unread collection is dropped from the entity and mapped through the shadow FK.
        await Assert.That(ownerType.GetMembers("Lines")).IsEmpty();
        await Assert.That(ownerType.GetMembers("Pay").OfType<IMethodSymbol>().Single().DeclaredAccessibility).IsEqualTo(Accessibility.Internal);
        await Assert.That(db).Contains("HasOne<");
        await Assert.That(e.AllText).Contains($"internal class {domainName}DbContext");
        await Assert.That(e.AllText).Contains("internal record PayDto");
        await Assert.That(e.Diagnostics).IsEmpty();
    }

    [Test]
    [Arguments("Registration", "Program")]
    [Arguments("Library", "Library")]
    public async Task Export_NamespacedDomain_AllPublicEntities_KeepsDbContextAndDtoPublic(string domainName, string owner) {
        var e = ExportHost($$"""
            domain {{domainName}}
            uses sqlite
            uses http

            {{owner}}: public entity {
              Code: Text unique length(3, 8)
            }
            """);

        await Assert.That(e.AllText).Contains($"public class {domainName}DbContext");
        await Assert.That(e.AllText).Contains($"public record {owner}Dto");
        await Assert.That(e.Diagnostics).IsEmpty();
    }

    [Test]
    public async Task Export_WhenAllMarkedPublic_EmitsPublicSurfaceUnchanged() {
        var e = Export("""
            domain Open

            Money: public value {
              Amount: Number
            }

            Account: public entity {
              Count: Number default(0)
              Bump: public action { assign Count to Count + 1 }
            }
            """);

        await Assert.That(e.Type("Account").DeclaredAccessibility).IsEqualTo(Accessibility.Public);
        await Assert.That(e.Type("Money").DeclaredAccessibility).IsEqualTo(Accessibility.Public);
        await Assert.That(e.Methods("Account", "Bump").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Public);
        await Assert.That(e.Methods("Account", "Create").Single().DeclaredAccessibility).IsEqualTo(Accessibility.Public);
        await Assert.That(e.Diagnostics).IsEmpty();
    }

    [Test]
    public async Task Export_WhenInternalEntity_PacksStillCompile() {
        var e = ExportHost("""
            domain Shop
            uses sqlite
            uses http

            Line: entity {
              Qty: Number default(1)
            }

            Order: entity {
              Total: Number default(0)
              lines: many Line
            }
            """);

        await Assert.That(e.Diagnostics).IsEmpty();
    }

    [Test]
    public async Task Export_WhenInternalEntity_HostTypesAreInternal() {
        var text = ExportHost("""
            domain Shop
            uses sqlite
            uses http

            Order: entity {
              Total: Number range(0, 100)
            }
            """).AllText;

        await Assert.That(text).Contains("internal class ShopDbContext");
        await Assert.That(text).Contains("internal record OrderDto");
    }

    [Test]
    public async Task Export_WhenPublicEntity_HostTypesStayPublic() {
        var text = ExportHost("""
            domain Shop
            uses sqlite
            uses http

            Order: public entity {
              Total: Number range(0, 100)
            }
            """).AllText;

        await Assert.That(text).Contains("public class ShopDbContext");
        await Assert.That(text).Contains("public record OrderDto");
    }

    [Test]
    public async Task Export_WhenStagedEntity_StageEnumFollowsItsEntity() {
        var e = Export("""
            domain Flow

            Hidden: entity {
              Draft: stage { Go: action { transition to Done } }
              Done: stage {}
            }

            Shown: public entity {
              Draft: stage { Go: action { transition to Done } }
              Done: stage {}
            }
            """);

        var enums = AllTypes(e.Compilation.GlobalNamespace).Where(t => t.TypeKind == TypeKind.Enum).ToArray();
        await Assert.That(enums.Single(t => t.Name.StartsWith("Hidden", StringComparison.Ordinal)).DeclaredAccessibility)
            .IsEqualTo(Accessibility.Internal);
        await Assert.That(enums.Single(t => t.Name.StartsWith("Shown", StringComparison.Ordinal)).DeclaredAccessibility)
            .IsEqualTo(Accessibility.Public);
        await Assert.That(e.Diagnostics).IsEmpty();
    }

    // F6 (fix round 1): the host clamp's two other branches.
    [Test]
    public async Task Export_WhenPublicEntityHasInternalActionWithInternalValueParameter_ActionDtoIsInternal() {
        var text = ExportHost("""
            domain Shop
            uses sqlite
            uses http

            Money: value {
              Amount: Number
            }

            Order: public entity {
              Code: Text length(1, 10)
              Total: Number default(0)
              Pay: action (bill: Money) { assign Total to Total + 1 }
            }
            """).AllText;

        await Assert.That(text).Contains("internal record PayDto");
        await Assert.That(text).Contains("public record OrderDto");
    }

    [Test]
    public async Task Export_WhenDomainMixesPublicAndInternalEntities_DbContextIsInternalAndPublicEntityDtoStaysPublic() {
        var text = ExportHost("""
            domain Shop
            uses sqlite
            uses http

            Order: public entity {
              Total: Number range(0, 100)
            }

            Audit: entity {
              Note: Text length(1, 50)
            }
            """).AllText;

        await Assert.That(text).Contains("internal class ShopDbContext");
        await Assert.That(text).Contains("public record OrderDto");
    }

    /// <summary>F10 follow-up: a negated optional equality policy in a projected query prints its nullable cast
    /// over a parenthesized comparison, not a bare <c>!=</c> whose cast would bind only to the left operand.</summary>
    [Test]
    public async Task ExportHost_NegatedOptionalEqualityPolicy_PrintsCompilableNullableProjection() {
        var e = ExportHost("""
            domain NullCase
            uses sqlite

            Acct: entity key(Id) {
              Id: Text unique prefixed("acc_")
              city: Text optional
              Urban: policy { city == "Metropolis" }
              NotUrban: policy { not (city == "Metropolis") }
            }
            """);

        await Assert.That(e.Diagnostics).IsEmpty();
        var handlers = e.Files.Single(f => f.FileName == "NullCaseHandlers.cs").Source;
        await Assert.That(handlers).Contains(
            "(bool?)(Microsoft.EntityFrameworkCore.EF.Functions.Collate(x.City, \"BINARY\") != \"Metropolis\")");
        await Assert.That(handlers).DoesNotContain("(bool?)Microsoft.EntityFrameworkCore.EF.Functions.Collate");
    }

    /// <summary>#1563: value records use deterministic defaults instead of <c>= default!</c>, keep enum members nullable,
    /// and spell members with the shared PascalCase contract shape.</summary>
    [Test]
    public async Task ValueRecords_UseDeterministicDefaults_AndSharedPascalCaseShape() {
        var e = Export("""
            domain Vals

            Status: enum { Open, Closed }

            Cost: value {
              amount: Number
              currency: Text
              status: Status
            }

            Holder: entity {
              Count: Number default(0)
            }
            """);
        await Assert.That(e.Diagnostics).IsEmpty();
        var text = e.AllText;
        await Assert.That(text).DoesNotContain("= default!");
        await Assert.That(text).Contains("public required long Amount { get; init; }");
        await Assert.That(text).Contains("public required string Currency { get; init; }");
        await Assert.That(text).Contains("public required Vals.Status? Status { get; init; }");
    }

    /// <summary>L-24b: a generated value type's properties are init-only, so a setter can be removed later without breaking a caller.</summary>
    [Test]
    public async Task ValueType_PropertiesAreInitOnly() {
        var e = Export("""
            domain Vals

            Cost: value {
              Amount: Number
              Currency: Text
            }

            PubCost: public value {
              Amount: Number
            }

            Holder: entity {
              Count: Number default(0)
            }
            """);

        foreach (var typeName in new[] { "Cost", "PubCost" }) {
            var props = e.Type(typeName).GetMembers().OfType<IPropertySymbol>().Where(p => !p.IsImplicitlyDeclared).ToArray();
            await Assert.That(props).IsNotEmpty();
            foreach (var prop in props) {
                await Assert.That(prop.GetMethod).IsNotNull();
                await Assert.That(prop.SetMethod).IsNotNull().Because($"{typeName}.{prop.Name} has no init accessor");
                await Assert.That(prop.SetMethod!.IsInitOnly).IsTrue().Because($"{typeName}.{prop.Name} is settable, not init-only");
            }
        }
        await Assert.That(e.Diagnostics).IsEmpty();
    }
}