using System.Data.Common;
using System.Reflection;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

using Poly.Compilation;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// Navigation direction cleanup: public navigation members follow authored domain-logic use
/// (parent-only, child-only, both, neither), schema columns and indexes stay unchanged with explicit
/// shadow FK and principal key names, DTO shape and one-query projection stay, and aggregate-parent
/// version bumping reads the Poly:AggregateParent annotation instead of navigation shape.
/// </summary>
public sealed class NavigationDirectionTests {
    private static string HostSource(HostCompilation.CompileResult result) =>
        string.Join("\n", result.Files!
            .Where(file => file.FileName == "Program.cs" || file.FileName.EndsWith("Dtos.cs", StringComparison.Ordinal))
            .Select(file => file.Source));

    private const string DirectionsFixture = """
        domain NavDirections
        uses sqlite

        ParentOnlyOwner: entity key(Id) {
          Id: Text unique prefixed("po_")
          children: many ParentOnlyChild
          HasChildren: policy { count children >= 0 }
        }
        ParentOnlyChild: entity key(Id) {
          Id: Text unique prefixed("pc_")
          parent: ParentOnlyOwner
        }

        ChildOnlyOwner: entity key(Id) {
          Id: Text unique prefixed("co_")
          children: many ChildOnlyChild
        }
        ChildOnlyChild: entity key(Id) {
          Id: Text unique prefixed("cc_")
          owner: ChildOnlyOwner
          OwnerNamed: policy { owner Id != "" }
        }

        BothOwner: entity key(Id) {
          Id: Text unique prefixed("bo_")
          children: many BothChild
          HasChildren: policy { count children >= 0 }
        }
        BothChild: entity key(Id) {
          Id: Text unique prefixed("bc_")
          owner: BothOwner
          OwnerNamed: policy { owner Id != "" }
        }

        NeitherOwner: entity key(Id) {
          Id: Text unique prefixed("no_")
          children: many NeitherChild
        }
        NeitherChild: entity key(Id) {
          Id: Text unique prefixed("nc_")
          owner: NeitherOwner
        }
        """;

    private static bool HasPublicProperty(Type type, string name) =>
        type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public) is not null;

    [Test]
    public async Task FourDirections_PublicNavigationSurfaceMatchesAuthoredReads() {
        using var model = EfModel.Create(DirectionsFixture, "NavDirections");

        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var parentOnlyOwner = model.Entity("ParentOnlyOwner").ClrType;
        var parentOnlyChild = model.Entity("ParentOnlyChild").ClrType;
        await Assert.That(HasPublicProperty(parentOnlyOwner, "Children")).IsTrue();
        await Assert.That(parentOnlyOwner.GetMethod("AttachChildren", any)).IsNotNull();
        await Assert.That(HasPublicProperty(parentOnlyChild, "Parent")).IsFalse();
        await Assert.That(parentOnlyChild.GetProperty("Parent", any)).IsNull();
        await Assert.That(parentOnlyChild.GetMethod("AttachParent", any)).IsNull();

        var childOnlyOwner = model.Entity("ChildOnlyOwner").ClrType;
        var childOnlyChild = model.Entity("ChildOnlyChild").ClrType;
        await Assert.That(HasPublicProperty(childOnlyOwner, "Children")).IsFalse();
        await Assert.That(childOnlyOwner.GetProperty("Children", any)).IsNull();
        await Assert.That(childOnlyOwner.GetMethod("AttachChildren", any)).IsNull();
        await Assert.That(HasPublicProperty(childOnlyChild, "Owner")).IsTrue();
        await Assert.That(childOnlyChild.GetMethod("AttachOwner", any)).IsNotNull();

        var bothOwner = model.Entity("BothOwner").ClrType;
        var bothChild = model.Entity("BothChild").ClrType;
        await Assert.That(HasPublicProperty(bothOwner, "Children")).IsTrue();
        await Assert.That(bothOwner.GetMethod("AttachChildren", any)).IsNotNull();
        await Assert.That(HasPublicProperty(bothChild, "Owner")).IsTrue();
        await Assert.That(bothChild.GetMethod("AttachOwner", any)).IsNotNull();

        var neitherOwner = model.Entity("NeitherOwner").ClrType;
        var neitherChild = model.Entity("NeitherChild").ClrType;
        await Assert.That(HasPublicProperty(neitherOwner, "Children")).IsFalse();
        await Assert.That(neitherOwner.GetProperty("Children", any)).IsNull();
        await Assert.That(neitherOwner.GetMethod("AttachChildren", any)).IsNull();
        await Assert.That(HasPublicProperty(neitherChild, "Owner")).IsFalse();
        await Assert.That(neitherChild.GetProperty("Owner", any)).IsNotNull();
        await Assert.That(neitherChild.GetMethod("AttachOwner", any)).IsNull();
        await Assert.That(neitherChild.GetMethod("__SetOwner", any)).IsNull();
        await Assert.That(neitherOwner.GetMethod("__SetChildren", any)).IsNull();
    }

    [Test]
    public async Task Directions_ParentOnlyChildCreateLinksThroughParentCollection() {
        using var model = EfModel.Create(DirectionsFixture, "NavDirections.CreateSig").EnsureSchema();
        var owner = GeneratedEntity.Create(model, "ParentOnlyOwner", ("Id", "po_1"));
        var child = GeneratedEntity.Create(model, "ParentOnlyChild", ("Id", "pc_1"), ("parent", owner));
        model.Db.AddRange(owner, child);
        await model.Db.SaveChangesAsync();
        var owners = (System.Collections.IEnumerable)GeneratedEntity.Property(owner, "Children")!;
        await Assert.That(owners.Cast<object>().Single()).IsSameReferenceAs(child);
    }

    [Test]
    public async Task Directions_NeitherWithCreateIn_KeepsOnlyInternalWriteOnlyCollection() {
        const string dsl = """
            domain NavNeitherCreateIn
            uses sqlite
            uses http

            Owner: public entity key(Id) {
              Id: Text unique prefixed("own_")
              Name: Text default("")
              children: many Child
              Add: public action (name: Text) -> Child { create in children { Name: name } }
            }
            Child: public entity key(Id) {
              Id: Text unique prefixed("chd_")
              Name: Text default("")
              owner: Owner
            }
            """;
        using var model = EfModel.Create(dsl, "NavNeitherCreateIn").EnsureSchema();
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var owner = model.Entity("Owner").ClrType;
        var child = model.Entity("Child").ClrType;
        var childrenProperty = owner.GetProperty("Children", any);
        await Assert.That(childrenProperty).IsNotNull();
        await Assert.That(childrenProperty!.GetMethod!.IsPublic).IsFalse();
        await Assert.That(childrenProperty.GetMethod.IsAssembly).IsTrue();
        await Assert.That(owner.GetMethod("AttachChildren", any)).IsNotNull();
        await Assert.That(owner.GetMethod("__SetChildren", any)).IsNull();
        await Assert.That(child.GetProperty("Owner", any)).IsNull();
        await Assert.That(child.GetMethod("AttachOwner", any)).IsNull();
        await Assert.That(child.GetMethod("__SetOwner", any)).IsNull();

        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http").Compile(dsl, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue().Because(result.Errors is null ? "" : string.Join("; ", result.Errors));
        var program = HostSource(result);
        await Assert.That(program).Contains("db.Children.Where(");
        await Assert.That(program).Contains("Microsoft.EntityFrameworkCore.EF.Property<int>");
        await Assert.That(program).DoesNotContain("row.Children");
        // The dropped Owner reference is projected through the join's anonymous scope (alias Owner),
        // not by reading a navigation member from the Child row itself.
        await Assert.That(program).DoesNotContain("row.Current.Owner");

        var ownerObject = GeneratedEntity.Create(model, "Owner", ("Id", "own_1"), ("Name", "p"));
        model.Db.Add(ownerObject);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        using var context = model.NewContext();
        var loaded = GeneratedEntity.LoadWithInclude(model, context, "Owner", "Children");
        GeneratedEntity.Invoke(model, loaded, "Add", ("name", "child"));
        await context.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Children WHERE OwnerPolyId IS NOT NULL")).IsEqualTo("1");
    }

    [Test]
    public async Task Directions_ChildOnlyWithCreateIn_DropsParentCollectionAndLinksThroughReference() {
        const string dsl = """
            domain NavChildOnlyCreateIn
            uses sqlite

            Owner: entity key(Id) {
              Id: Text unique prefixed("own_")
              Name: Text default("")
              children: many Child
              Add: action (name: Text) -> Child { create in children { Name: name } }
            }
            Child: entity key(Id) {
              Id: Text unique prefixed("chd_")
              Name: Text default("")
              owner: Owner
              OwnerNamed: policy { owner Name != "" }
            }
            """;
        using var model = EfModel.Create(dsl, "NavChildOnlyCreateIn").EnsureSchema();
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var owner = model.Entity("Owner").ClrType;
        var child = model.Entity("Child").ClrType;
        await Assert.That(owner.GetProperty("Children", any)).IsNull();
        await Assert.That(owner.GetMethod("AttachChildren", any)).IsNull();
        await Assert.That(child.GetProperty("Owner", BindingFlags.Instance | BindingFlags.Public)).IsNotNull();
        await Assert.That(child.GetMethod("AttachOwner", any)).IsNotNull();
        var ownerObject = GeneratedEntity.Create(model, "Owner", ("Id", "own_1"), ("Name", "p"));
        model.Db.Add(ownerObject);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        using var context = model.NewContext();
        var result = await InvokeAction(model, context, "OwnerActions", "AddAsync", "own_1", "child");
        await Assert.That((bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!).IsTrue();
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Children WHERE OwnerPolyId IS NOT NULL")).IsEqualTo("1");
    }

    [Test]
    public async Task Directions_ChildOnlyVoidCreateIn_PersistsChildThroughReference() {
        const string dsl = """
            domain NavChildOnlyVoid
            uses sqlite
            uses http

            Owner: public entity key(Id) {
              Id: Text unique prefixed("own_")
              Name: Text default("")
              children: many Child
              Add: public action (name: Text) { create in children { Name: name } }
            }
            Child: public entity key(Id) {
              Id: Text unique prefixed("chd_")
              Name: Text default("")
              owner: Owner
              OwnerNamed: policy { owner Name != "" }
            }
            """;
        using var model = EfModel.Create(dsl, "NavChildOnlyVoid").EnsureSchema();
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        await Assert.That(model.Entity("Owner").ClrType.GetProperty("Children", any)).IsNull();
        await Assert.That(model.Entity("Child").ClrType.GetProperty("Owner",
            BindingFlags.Instance | BindingFlags.Public)).IsNotNull();
        var ownerObject = GeneratedEntity.Create(model, "Owner", ("Id", "own_1"), ("Name", "p"));
        model.Db.Add(ownerObject);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        using var context = model.NewContext();
        var result = await InvokeAction(model, context, "OwnerActions", "AddAsync", "own_1", "child");
        await Assert.That((bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!).IsTrue();
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Children WHERE OwnerPolyId IS NOT NULL")).IsEqualTo("1");
    }

    [Test]
    public async Task Directions_OneToOneDroppedParentSide_CompilesHostThroughInverseForeignKey() {
        const string dsl = """
            domain NavOneToOneDropped
            uses sqlite
            uses http

            Owner: public entity key(Id) {
              Id: Text unique prefixed("ow_")
              Name: Text default("")
              profile: owned Profile optional
            }
            Profile: public entity key(Id) {
              Id: Text unique prefixed("pr_")
              Bio: Text default("")
              owner: Owner
              OwnerNamed: policy { owner Name != "" }
              Rename: public action (bio: Text) { assign Bio to bio }
            }
            """;
        using var model = EfModel.Create(dsl, "NavOneToOneDropped").EnsureSchema();
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        await Assert.That(model.Entity("Owner").ClrType.GetProperty("Profile", any)).IsNull();
        await Assert.That(model.Entity("Profile").ClrType.GetProperty("Owner",
            BindingFlags.Instance | BindingFlags.Public)).IsNotNull();

        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http").Compile(dsl, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue().Because(result.Errors is null ? "" : string.Join("; ", result.Errors));
        var program = HostSource(result);
        await Assert.That(program).DoesNotContain("parentEntity.Profile");
        await Assert.That(program).Contains("EF.Property<int>");
        await Assert.That(program).Contains("public ProfileReadDto? Profile { get; }");
    }

    [Test]
    public async Task Directions_NeitherWithoutCreateIn_KeepsOnlyInternalChildReference() {
        const string dsl = """
            domain NavNeitherRef
            uses sqlite

            Owner: entity key(Id) {
              Id: Text unique prefixed("own_")
              children: many Child
            }
            Child: entity key(Id) {
              Id: Text unique prefixed("chd_")
              owner: Owner optional
            }
            """;
        using var model = EfModel.Create(dsl, "NavNeitherRef").EnsureSchema();
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var owner = model.Entity("Owner").ClrType;
        var child = model.Entity("Child").ClrType;
        await Assert.That(owner.GetProperty("Children", any)).IsNull();
        await Assert.That(owner.GetMethod("AttachChildren", any)).IsNull();
        var ownerProperty = child.GetProperty("Owner", any);
        await Assert.That(ownerProperty).IsNotNull();
        await Assert.That(ownerProperty!.GetMethod!.IsPublic).IsFalse();
        await Assert.That(child.GetMethod("AttachOwner", any)).IsNull();
        await Assert.That(child.GetMethod("__SetOwner", any)).IsNull();
    }

    [Test]
    public async Task Directions_SchemaForeignKeysAndPrincipalKeysStayUnchangedAndExplicit() {
        using var model = EfModel.Create(DirectionsFixture, "NavDirections").EnsureSchema();

        foreach (var (dependent, principal, fkName) in new[] {
            ("ParentOnlyChild", "ParentOnlyOwner", "ParentPolyId"),
            ("ChildOnlyChild", "ChildOnlyOwner", "OwnerPolyId"),
            ("BothChild", "BothOwner", "OwnerPolyId"),
            ("NeitherChild", "NeitherOwner", "OwnerPolyId"),
        }) {
            var fk = model.Fk(dependent, principal);
            await Assert.That(fk.Properties.Single().Name).IsEqualTo(fkName);
            await Assert.That(fk.Properties.Single().IsShadowProperty()).IsTrue();
            await Assert.That(fk.PrincipalKey.Properties.Single().Name).IsEqualTo("PolyId");
        }

        var dbSource = DbContextSource(DirectionsFixture);
        await Assert.That(dbSource).Contains("HasForeignKey(\"ParentPolyId\")");
        await Assert.That(dbSource).Contains("HasForeignKey(\"OwnerPolyId\")");
        await Assert.That(dbSource).Contains("HasPrincipalKey(\"PolyId\")");
        await Assert.That(dbSource).Contains("HasAnnotation(\"Poly:AggregateParent\", true)");
    }

    [Test]
    public async Task Directions_AnnotationDrivesVersionBump_SourceNoLongerReadsNavigationShape() {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .Compile(DirectionsFixture, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue().Because(result.Errors is null ? "" : string.Join("; ", result.Errors));
        var runtime = result.Files!.Single(file => file.FileName == "Poly.Runtime.cs").Source;
        await Assert.That(runtime).Contains("FindAnnotation(\"Poly:AggregateParent\")");
        await Assert.That(runtime).DoesNotContain("PrincipalToDependent is { IsCollection: true }");
        var db = result.Files!.Single(file => file.FileName.EndsWith("DbContext.cs", StringComparison.Ordinal)).Source;
        await Assert.That(db).Contains("HasAnnotation(\"Poly:AggregateParent\", true)");

        // A child-only relationship drops the parent's public collection but adding a child still bumps the parent.
        using var model = EfModel.Create(DirectionsFixture, "NavDirections").EnsureSchema();
        var owner = GeneratedEntity.Create(model, "ChildOnlyOwner", ("Id", "co_1"));
        model.Db.Add(owner);
        await model.Db.SaveChangesAsync();
        var child = GeneratedEntity.Create(model, "ChildOnlyChild", ("Id", "cc_1"), ("owner", owner));
        model.Db.Add(child);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        await Assert.That(Scalar(model, "SELECT Version FROM ChildOnlyOwners WHERE PolyId = 1")).IsEqualTo("1");
    }

    [Test]
    public async Task Directions_ReadDtoKeepsNavigationShapeAndOneNoTrackingQuery() {
        const string dsl = """
            domain NavDto
            uses sqlite
            uses http

            Parent: public entity key(Id) {
              Id: Text unique prefixed("par_")
              children: many Child
              HasChildren: policy { count children >= 0 }
            }
            Child: public entity key(Id) {
              Id: Text unique prefixed("chi_")
              parent: Parent
            }
            """;
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(dsl, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue().Because(result.Errors is null ? "" : string.Join("; ", result.Errors));
        var program = HostSource(result);
        await Assert.That(program).Contains("class ParentReadDto");
        await Assert.That(program).Contains("class ChildReadDto");
        await Assert.That(program).Contains("IReadOnlyList<ChildReadDto> Children");
        await Assert.That(program).Contains("ParentReadDto? Parent");
        await Assert.That(program).Contains("db.Parents.AsNoTracking().SelectParentReadDto()");
        await Assert.That(program).DoesNotContain("Include(");
        await Assert.That(program).DoesNotContain("db.Parents.ToListAsync()");

        using var model = EfModel.Create(dsl, "NavDto").EnsureSchema();
        // The dropped public child reference is still mapped internally, so one correlated projection owns the
        // read DTO shape without a second query or tracked children.
        var fk = model.Fk("Child", "Parent");
        await Assert.That(fk.Properties.Single().Name).IsEqualTo("ParentPolyId");
        await Assert.That(fk.PrincipalKey.Properties.Single().Name).IsEqualTo("PolyId");
    }

    [Test]
    public async Task Directions_OptionalToOne_NullableShadowForeignKeysStayClientSetNull() {
        const string dsl = """
            domain NavOptional
            uses sqlite

            Owner: entity key(Id) {
              Id: Text unique prefixed("own_")
              children: many Child
            }
            Child: entity key(Id) {
              Id: Text unique prefixed("chd_")
              owner: Owner optional
              HasOwner: policy { owner Id != "" }
            }
            """;
        using var model = EfModel.Create(dsl, "NavOptional").EnsureSchema();
        var fk = model.Fk("Child", "Owner");
        await Assert.That(fk.IsRequired).IsFalse();
        await Assert.That(fk.Properties.Single().Name).IsEqualTo("OwnerPolyId");
        await Assert.That(fk.Properties.Single().IsNullable).IsTrue();
        await Assert.That(fk.DeleteBehavior).IsEqualTo(DeleteBehavior.ClientSetNull);
        var childType = model.Entity("Child").ClrType;
        await Assert.That(childType.GetProperty("Owner", BindingFlags.Instance | BindingFlags.Public)).IsNotNull();
        await Assert.That(model.Entity("Owner").ClrType.GetProperty("Children", BindingFlags.Instance | BindingFlags.Public)).IsNull();
    }

    [Test]
    public async Task Directions_OneToOne_PublicEndpointFollowsReadsAndForeignKeyStaysShadow() {
        const string dsl = """
            domain NavOne
            uses sqlite

            Left: entity key(Id) {
              Id: Text unique prefixed("lft_")
              right: one Right optional
              HasRight: policy { right Note != "" }
            }
            Right: entity key(Id) {
              Id: Text unique prefixed("rgt_")
              Note: Text default("")
              left: Left optional
            }
            """;
        using var model = EfModel.Create(dsl, "NavOne").EnsureSchema();
        var leftType = model.Entity("Left").ClrType;
        var rightType = model.Entity("Right").ClrType;
        await Assert.That(HasPublicProperty(leftType, "Right")).IsTrue();
        await Assert.That(HasPublicProperty(rightType, "Left")).IsFalse();
        var fk = model.Fk("Left", "Right");
        await Assert.That(fk.IsUnique).IsTrue();
        await Assert.That(fk.Properties.Single().IsShadowProperty()).IsTrue();
    }

    [Test]
    public async Task Directions_ManyToManyNeitherReadStaysInternalAndBootsWithJoinTable() {
        var item = new Entity("Item", [], [], [], []);
        var order = new Entity("Order", [], [], [], []) with { Visibility = Visibility.Public };
        var navigation = new Relationship(
            "items", new DomainTypeReference("Order"), new DomainTypeReference("Item"),
            RelationshipCardinality.ManyToMany, []);
        var domain = DomainTestFactory.Create("Shop", [item, order], [navigation])
            with { Extensions = ["sqlite"] };
        using var model = EfModel.Create(domain);
        await Assert.That(model.BuildError).IsNull();
        model.EnsureSchema();
        await Assert.That(model.Entity("Order").ClrType.GetProperty("Items", BindingFlags.Instance | BindingFlags.Public)).IsNull();
        await Assert.That(model.Entity("Order").GetSkipNavigations().Any(n => n.Name == "Items")).IsTrue();
    }

    [Test]
    public async Task Directions_SimulatorParity_CreateInAndReadAndLinkAcrossShapes() {
        var dsl = """
            domain NavParity

            Parent: entity {
              Name: Text default("")
              children: many Child
              HasChildren: policy { count children >= 0 }
              Add: action (name: Text) { create in children { Name: name } }
            }
            Child: entity {
              Name: Text default("")
              parent: Parent
            }
            """;
        var outcomes = await ParityScenario.FromDsl(dsl, "NavParityCreateIn")
            .AssertAgree(side => {
                side.Create("Parent", ("Name", "p"));
                side.Invoke("Add", ("name", "a"));
                side.EvaluatePolicy("HasChildren");
                side.UseLinked("children");
            });
        await Assert.That(outcomes[0].State["children"]).IsEqualTo("0");
        await Assert.That(outcomes[1].Success).IsTrue();
        await Assert.That(outcomes[1].State["children"]).IsEqualTo("1");
        await Assert.That(outcomes[2].State["HasChildren"]).IsEqualTo("True");
        await Assert.That(outcomes[3].State["Name"]).IsEqualTo("a");
    }

    [Test]
    public async Task Directions_SimulatorParity_ChildOnlyReferenceReadAndLink() {
        var dsl = """
            domain NavChildParity

            Owner: entity {
              Name: Text default("")
              children: many Child
            }
            Child: entity {
              Name: Text default("")
              owner: Owner
              OwnerNamed: policy { owner Name != "" }
            }
            """;
        var outcomes = await ParityScenario.FromDsl(dsl, "NavChildParity")
            .AssertAgree(side => {
                var owner = side.Create("Owner", ("Name", "Pat"));
                var child = side.Create("Child", ("Name", "c"), ("owner", owner));
                side.Use(child);
                side.EvaluatePolicy("OwnerNamed");
                side.UseLinked("owner");
            });
        await Assert.That(outcomes[3].State["OwnerNamed"]).IsEqualTo("True");
        await Assert.That(outcomes[4].State["Name"]).IsEqualTo("Pat");
    }

    [Test]
    public async Task DroppedCollection_ReadDtoProjectsCorrelatedForeignKeySubquery() {
        const string dsl = """
            domain NavDroppedDto
            uses sqlite
            uses http

            Parent: public entity key(Id) {
              Id: Text unique prefixed("par_")
              Label: Text default("")
              children: many Child
            }
            Child: public entity key(Id) {
              Id: Text unique prefixed("chi_")
              Name: Text default("")
              parent: Parent
            }
            """;
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(dsl, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue().Because(result.Errors is null ? "" : string.Join("; ", result.Errors));
        var program = HostSource(result);
        await Assert.That(program).Contains("IReadOnlyList<ChildReadDto> Children");
        await Assert.That(program).Contains("db.Children.Where(");
        await Assert.That(program).Contains("Microsoft.EntityFrameworkCore.EF.Property<int>");
        await Assert.That(program).DoesNotContain("row.Children");
        await Assert.That(program).DoesNotContain("Include(");
    }

    [Test]
    public async Task Directions_SimulatorLink_OnDroppedCollectionPairsKeptInverse() {
        const string dsl = """
            domain NavLinkParity

            Owner: entity {
              Name: Text default("")
              children: many Child
            }
            Child: entity {
              Name: Text default("")
              owner: Owner optional
              OwnerNamed: policy { owner Name != "" }
            }
            """;
        var outcomes = await ParityScenario.FromDsl(dsl, "NavLinkDroppedCollection")
            .AssertAgree(side => {
                var owner = side.Create("Owner", ("Name", "Pat"));
                var child = side.Create("Child", ("Name", "c"));
                side.Use(owner);
                side.Link("children", child);
                side.Use(child);
                side.EvaluatePolicy("OwnerNamed");
            });
        await Assert.That(outcomes[4].State["owner"]).IsEqualTo("1");
        await Assert.That(outcomes[5].State["OwnerNamed"]).IsEqualTo("True");
    }

    [Test]
    public async Task DroppedCollection_SimulatorLinkAndUnlinkMaintainKeptInverse() {
        var (domain, _) = EvolvedDomain.FromDsl("""
            domain NavExec
            Owner: entity {
              Name: Text default("")
              children: many Child
            }
            Child: entity {
              Name: Text default("")
              owner: Owner optional
            }
            """);
        var exec = ModuleExec.For(domain);
        var owner = exec.Create("Owner", new Dictionary<string, object?> { ["Name"] = "Pat" }).Instance!;
        var child = exec.Create("Child", new Dictionary<string, object?> { ["Name"] = "c" }).Instance!;

        await Assert.That(exec.Link("children", owner, child).Succeeded).IsTrue();
        await Assert.That(exec.LinkedTargets("children", owner).Single().Id).IsEqualTo(child.Id);
        await Assert.That(exec.LinkedTargets("owner", child).Single().Id).IsEqualTo(owner.Id);
        await Assert.That(exec.Unlink("children", owner, child).Succeeded).IsTrue();
        await Assert.That(exec.LinkedTargets("children", owner)).IsEmpty();
        await Assert.That(exec.LinkedTargets("owner", child)).IsEmpty();
    }

    private static async Task<object> InvokeAction(EfModel model, DbContext context, string handlerName,
        string methodName, params object?[] args) {
        var type = model.Assembly.GetTypes().Single(t => t.Name == handlerName);
        var handler = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [context], null)!;
        var method = type.GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"No handler method {methodName}.");
        var parameters = method.GetParameters();
        var call = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
            call[i] = i < args.Length ? args[i] : parameters[i].HasDefaultValue ? parameters[i].DefaultValue : CancellationToken.None;
        var task = (Task)method.Invoke(handler, call)!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static string DbContextSource(string dsl) {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .Compile(dsl, CompileMode.All, DbmsPack.Sqlite);
        if (!result.Success)
            throw new InvalidOperationException(result.Errors is null ? "compile failed" : string.Join("; ", result.Errors));
        return result.Files!.Single(file => file.FileName.EndsWith("DbContext.cs", StringComparison.Ordinal)).Source;
    }

    private static object? GetProperty(object instance, string name) =>
        instance.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(instance);

    private static string Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    private sealed class SelectCounter : DbCommandInterceptor {
        public int Selects { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) {
            if (command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
                Selects++;
            return ValueTask.FromResult(result);
        }
    }

    private static DbContext NewContextWith(EfModel model, params IInterceptor[] interceptors) {
        var contextType = model.Db.GetType();
        var builderType = typeof(DbContextOptionsBuilder<>).MakeGenericType(contextType);
        var builder = (DbContextOptionsBuilder)Activator.CreateInstance(builderType)!;
        builder.UseSqlite(model.Connection);
        builder.AddInterceptors(interceptors);
        return (DbContext)Activator.CreateInstance(contextType, builder.Options)!;
    }
}