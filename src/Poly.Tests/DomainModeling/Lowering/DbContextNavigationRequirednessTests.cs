using Poly.Extensions.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Poly.Compilation;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.Extensions.Product;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// L-15b: the generated EF model says what the language says. A required link's foreign key is required and its
/// principal cannot be deleted while a dependent references it (Restrict); an owned part goes with its owner
/// (Cascade); an optional link stays as it was (optional, ClientSetNull). The EF model, read in-process from the
/// generated DbContext, is the authority; the database rows prove the schema EF derives from it.
/// </summary>
public class DbContextNavigationRequirednessTests {
    private const string Head = "domain Probe\nuses sqlite\nuses http\n\n";

    private const string Shapes = Head + """
        Course: entity {
          Code: Text unique
          sections: many Section
        }
        Section: entity {
          Cap: Number
          course: Course
        }
        Room: entity { Label: Text }
        Booking: entity {
          Note: Text
          room: Room
        }
        Lead: entity {
          Name: Text
          account: Account optional
        }
        Account: entity {
          Name: Text
          parent: Account optional
          hq: owned Site optional
          parts: many owned LineItem
          notes: many Note via account
          seats: many Seat
        }
        Site: entity { City: Text }
        LineItem: entity { Qty: Number }
        Note: entity {
          Body: Text
          account: Account via notes
        }
        Seat: entity { Label: Text }
        Invoice: entity {
          Code: Text
          rows: many owned Row
        }
        Row: entity {
          Qty: Number
          invoice: Invoice
        }
        """;

    private const string OwnedPair = Head + """
        Reservation: entity {
          Nights: Number
          folio: owned Folio optional
        }
        Folio: entity {
          Balance: Number default(0)
          reservation: Reservation
        }
        """;

    private const string OptionalPair = Head + """
        Person: entity {
          Name: Text
          badge: Badge optional
        }
        Badge: entity {
          Code: Text
          holder: Person optional
        }
        """;

    private const string RequiredFirstPair = Head + """
        Driver: entity {
          Name: Text
          licence: Licence
        }
        Licence: entity {
          Code: Text
          driver: Driver optional
        }
        """;

    private const string RequiredSecondPair = Head + """
        Owner: entity {
          Name: Text
          stamp: Stamp optional
        }
        Stamp: entity {
          Code: Text
          owner: Owner
        }
        """;

    private const string OwnedPairOptionalBackReference = Head + """
        Reservation: entity {
          Nights: Number
          folio: owned Folio optional
        }
        Folio: entity {
          Balance: Number default(0)
          reservation: Reservation optional
        }
        """;

    private const string SelfTree = Head + """
        Node: entity {
          Label: Text
          parent: Node optional
          children: many Node via parent
        }
        """;

    private static async Task<EfModel> Build(string poly, string name = "Probe") {
        var model = EfModel.Create(poly, name);
        await Assert.That(model.BuildError).IsNull();
        return model;
    }

    // ── the EF model, row by row ─────────────────────────────────────────────────────────────────────

    [Test]
    public async Task RequiredToOne_ForeignKeyIsRequired_AndRestricts() {
        using var m = await Build(Shapes);
        var fk = m.Fk("Section", "Course");
        await Assert.That(fk.IsRequired).IsTrue();
        await Assert.That(fk.DeleteBehavior).IsEqualTo(DeleteBehavior.Restrict);
        await Assert.That(fk.Properties.Single().IsNullable).IsFalse();
    }

    [Test]
    public async Task RequiredToOne_WithoutACollectionEnd_ForeignKeyIsRequired_AndRestricts() {
        using var m = await Build(Shapes);
        var fk = m.Fk("Booking", "Room");
        await Assert.That(fk.IsRequired).IsTrue();
        await Assert.That(fk.DeleteBehavior).IsEqualTo(DeleteBehavior.Restrict);
    }

    [Test]
    public async Task OptionalToOne_ForeignKeyIsOptional_AsBefore() {
        using var m = await Build(Shapes);
        var fk = m.Fk("Lead", "Account");
        await Assert.That(fk.IsRequired).IsFalse();
        await Assert.That(fk.DeleteBehavior).IsEqualTo(DeleteBehavior.ClientSetNull);
        await Assert.That(fk.Properties.Single().IsNullable).IsTrue();
    }

    [Test]
    public async Task OptionalSelfReference_ForeignKeyIsOptional_AsBefore() {
        using var m = await Build(Shapes);
        var fk = m.Fk("Account", "Account");
        await Assert.That(fk.IsRequired).IsFalse();
        await Assert.That(fk.DeleteBehavior).IsEqualTo(DeleteBehavior.ClientSetNull);
    }

    [Test]
    public async Task OwnedSinglePart_WithoutBackNavigation_IsUnchanged_KeyOnTheOwner() {
        // The key sits on the owner, so cascading would delete the owner with its part: it stays optional, ClientSetNull.
        using var m = await Build(Shapes);
        var fk = m.Fk("Account", "Site");
        await Assert.That(fk.IsRequired).IsFalse();
        await Assert.That(fk.DeleteBehavior).IsEqualTo(DeleteBehavior.ClientSetNull);
        await Assert.That(fk.Properties.Single().Name).IsEqualTo("HqId");
    }

    [Test]
    public async Task OwnedMany_WithoutBackNavigation_CascadesFromTheOwner() {
        using var m = await Build(Shapes);
        var fk = m.Fk("LineItem", "Account");
        await Assert.That(fk.DeleteBehavior).IsEqualTo(DeleteBehavior.Cascade);
        // The language states no requiredness for a part with no back-navigation: the column stays nullable.
        await Assert.That(fk.IsRequired).IsFalse();
    }

    [Test]
    public async Task OwnedMany_WithRequiredBackNavigation_IsRequired_AndCascades() {
        using var m = await Build(Shapes);
        var fk = m.Fk("Row", "Invoice");
        await Assert.That(fk.IsRequired).IsTrue();
        await Assert.That(fk.DeleteBehavior).IsEqualTo(DeleteBehavior.Cascade);
    }

    [Test]
    public async Task PlainMany_Via_RequiredBackNavigation_IsRequired_AndRestricts() {
        using var m = await Build(Shapes);
        var fk = m.Fk("Note", "Account");
        await Assert.That(fk.IsRequired).IsTrue();
        await Assert.That(fk.DeleteBehavior).IsEqualTo(DeleteBehavior.Restrict);
    }

    [Test]
    public async Task PlainMany_WithoutBackNavigation_IsOptional_AsBefore() {
        using var m = await Build(Shapes);
        var fk = m.Fk("Seat", "Account");
        await Assert.That(fk.IsRequired).IsFalse();
        await Assert.That(fk.DeleteBehavior).IsEqualTo(DeleteBehavior.ClientSetNull);
    }

    [Test]
    public async Task OneToOne_OwnedPair_TheRequiredPartHoldsTheKey_AndCascades() {
        using var m = await Build(OwnedPair);
        var fk = m.Fk("Folio", "Reservation");
        await Assert.That(fk.IsRequired).IsTrue();
        await Assert.That(fk.IsUnique).IsTrue();
        await Assert.That(fk.DeleteBehavior).IsEqualTo(DeleteBehavior.Cascade);
    }

    [Test]
    public async Task OneToOne_OwnedPair_WithOptionalBackReference_ThePartStillHoldsTheKey() {
        using var m = await Build(OwnedPairOptionalBackReference);
        var fk = m.Fk("Folio", "Reservation");
        await Assert.That(fk.IsRequired).IsFalse();
        await Assert.That(fk.DeleteBehavior).IsEqualTo(DeleteBehavior.Cascade);
    }

    [Test]
    public async Task OneToOne_TheRequiredSideIsDependent_WhenDeclaredFirst() {
        using var m = await Build(RequiredFirstPair);
        var fk = m.Fk("Driver", "Licence");
        await Assert.That(fk.IsRequired).IsTrue();
        await Assert.That(fk.DeleteBehavior).IsEqualTo(DeleteBehavior.Restrict);
    }

    [Test]
    public async Task OneToOne_TheRequiredSideIsDependent_WhenDeclaredSecond() {
        using var m = await Build(RequiredSecondPair);
        var fk = m.Fk("Stamp", "Owner");
        await Assert.That(fk.IsRequired).IsTrue();
        await Assert.That(fk.DeleteBehavior).IsEqualTo(DeleteBehavior.Restrict);
    }

    [Test]
    public async Task OneToOne_BothOptional_TheFirstDeclaredIsDependent() {
        using var m = await Build(OptionalPair);
        var fk = m.Fk("Person", "Badge");
        await Assert.That(fk.IsRequired).IsFalse();
        await Assert.That(fk.DeleteBehavior).IsEqualTo(DeleteBehavior.ClientSetNull);
    }

    [Test]
    public async Task ShippedHotel_OneToOnePair_BuildsAndTheFolioHoldsTheKey() {
        // Hotel's Reservation.folio / Folio.reservation pair did not build before (#791: EF could not pick a dependent side).
        var hotel = await File.ReadAllTextAsync(Path.Combine(GoldenDomains.RepoRoot, "docs/probes/dogfood/hotel.poly"));
        using var m = await Build(hotel, "hotel");
        var fk = m.Fk("Folio", "Reservation");
        await Assert.That(fk.IsRequired).IsTrue();
        await Assert.That(fk.DeleteBehavior).IsEqualTo(DeleteBehavior.Cascade);
    }

    [Test]
    public async Task ShippedCrm_Contact_HasExactlyOneAccountForeignKey() {
        // crm: Account.opportunities and Account.tickets declare `via account` into other entities; before the resolver fix
        // Account.contacts and Contact.account did not pair, and explicit statements would have added AccountId1.
        var crm = await File.ReadAllTextAsync(Path.Combine(GoldenDomains.RepoRoot, "docs/probes/dogfood/crm.poly"));
        using var m = await Build(crm, "crm");
        var contact = m.Entity("Contact");
        await Assert.That(contact.GetForeignKeys().Count(fk => fk.PrincipalEntityType.ClrType.Name == "Account")).IsEqualTo(1);
        await Assert.That(contact.GetProperties().Select(p => p.Name).Where(n => n.StartsWith("AccountId", StringComparison.Ordinal)).ToList())
            .IsEquivalentTo(new[] { "AccountId" });
        await Assert.That(m.Fk("Contact", "Account").PrincipalToDependent!.Name).IsEqualTo("Contacts");
    }

    [Test]
    public async Task SelfReference_DroppedChildrenKeepsWriteOnlyParentAsOneForeignKey_Optional() {
        using var m = await Build(SelfTree);
        var keys = m.Entity("Node").GetForeignKeys().ToList();
        await Assert.That(keys.Count).IsEqualTo(1);
        await Assert.That(keys[0].IsRequired).IsFalse();
        await Assert.That(keys[0].DeleteBehavior).IsEqualTo(DeleteBehavior.ClientSetNull);
        await Assert.That(keys[0].DependentToPrincipal!.Name).IsEqualTo("Parent");
        // Children is an unread collection, so the entity drops it and EF maps only the write-only Parent.
        await Assert.That(keys[0].PrincipalToDependent).IsNull();
    }

    // ── fail closed ──────────────────────────────────────────────────────────────────────────────────

    [Test]
    public async Task ManyToMany_DecidesNoDeleteBehavior() {
        const string Dsl = """
            domain Test

            Student: entity {
              Name: Text
              courses: many Course
            }

            Course: entity {
              Title: Text
              students: many Student
            }
            """;
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(new PolyDslParser(Dsl).Parse());
        var storage = new StorageAnalyzer(result.Root, result.Analysis).Analyze();
        var navigations = storage.Entities.SelectMany(e => e.CollectionNavigations.Concat(e.ReferenceNavigations)).ToList();
        await Assert.That(navigations.Count).IsEqualTo(2);
        await Assert.That(navigations.All(n => n.OnDelete is null && !n.ConfiguresForeignKey)).IsTrue();
    }

    // ── the database, row by row ─────────────────────────────────────────────────────────────────────

    [Test]
    public async Task Schema_RequiredLinkIsNotNull_OptionalLinkIsNullable() {
        using var m = (await Build(Shapes)).EnsureSchema();
        await Assert.That(Scalar(m, "SELECT \"notnull\" FROM pragma_table_info('Sections') WHERE name = 'CourseId'")).IsEqualTo("1");
        await Assert.That(Scalar(m, "SELECT \"notnull\" FROM pragma_table_info('Leads') WHERE name = 'AccountId'")).IsEqualTo("0");
        await Assert.That(Scalar(m, "SELECT \"notnull\" FROM pragma_table_info('Accounts') WHERE name = 'HqId'")).IsEqualTo("0");
        await Assert.That(Scalar(m, "SELECT \"notnull\" FROM pragma_table_info('Rows') WHERE name = 'InvoiceId'")).IsEqualTo("1");
    }

    [Test]
    public async Task Schema_DeleteActionsFollowTheRule() {
        using var m = (await Build(Shapes)).EnsureSchema();
        await Assert.That(Scalar(m, "SELECT on_delete FROM pragma_foreign_key_list('Sections')")).IsEqualTo("RESTRICT");
        await Assert.That(Scalar(m, "SELECT on_delete FROM pragma_foreign_key_list('LineItems')")).IsEqualTo("CASCADE");
        await Assert.That(Scalar(m, "SELECT on_delete FROM pragma_foreign_key_list('Rows')")).IsEqualTo("CASCADE");
        await Assert.That(Scalar(m, "SELECT on_delete FROM pragma_foreign_key_list('Leads')")).IsEqualTo("NO ACTION");
    }

    [Test]
    public async Task Database_EnforcesForeignKeys_ByDefault() {
        // The generated host opens "Data Source=<domain>.db" with no foreign-key keyword; the bundled SQLite compiles
        // enforcement in, so ON DELETE is a rule the database applies, not a declaration.
        using var m = (await Build(Shapes)).EnsureSchema();
        await Assert.That(Scalar(m, "PRAGMA foreign_keys")).IsEqualTo("1");
    }

    [Test]
    public async Task Database_RefusesANullRequiredForeignKey_AcceptsANullOptionalOne() {
        using var m = (await Build(Shapes)).EnsureSchema();
        await Assert.That(Exec(m, "INSERT INTO Sections (cap) VALUES (1)")).Contains("NOT NULL constraint failed");
        await Assert.That(Exec(m, "INSERT INTO Leads (name) VALUES ('x')")).IsNull();
    }

    [Test]
    public async Task DeletingAnOwner_RemovesItsOwnedParts() {
        using var m = (await Build(Shapes)).EnsureSchema();
        Exec(m, "INSERT INTO Accounts (name) VALUES ('a')");
        Exec(m, "INSERT INTO LineItems (qty, AccountId) VALUES (1, 1)");
        Exec(m, "INSERT INTO Invoices (code) VALUES ('i')");
        Exec(m, "INSERT INTO Rows (qty, InvoiceId) VALUES (1, 1)");

        RemoveWithDependent(m, "Account", 1, "LineItem");
        RemoveWithDependent(m, "Invoice", 1, "Row");

        await Assert.That(Scalar(m, "SELECT COUNT(*) FROM LineItems")).IsEqualTo("0");
        await Assert.That(Scalar(m, "SELECT COUNT(*) FROM Rows")).IsEqualTo("0");
    }

    [Test]
    public async Task DeletingAnOwner_InTheDatabase_RemovesItsOwnedParts() {
        using var m = (await Build(Shapes)).EnsureSchema();
        Exec(m, "INSERT INTO Accounts (name) VALUES ('a')");
        Exec(m, "INSERT INTO LineItems (qty, AccountId) VALUES (1, 1)");
        await Assert.That(Exec(m, "DELETE FROM Accounts")).IsNull();
        await Assert.That(Scalar(m, "SELECT COUNT(*) FROM LineItems")).IsEqualTo("0");
    }

    [Test]
    public async Task DeletingThePrincipalOfARequiredLink_IsRefused() {
        using var m = (await Build(Shapes)).EnsureSchema();
        Exec(m, "INSERT INTO Courses (code) VALUES ('c')");
        Exec(m, "INSERT INTO Sections (cap, CourseId) VALUES (1, 1)");

        await Assert.That(Exec(m, "DELETE FROM Courses")).Contains("FOREIGN KEY constraint failed");
        await Assert.That(() => RemoveWithDependent(m, "Course", 1, "Section")).Throws<InvalidOperationException>();
        await Assert.That(Scalar(m, "SELECT COUNT(*) FROM Sections")).IsEqualTo("1");
        await Assert.That(Scalar(m, "SELECT CourseId FROM Sections")).IsEqualTo("1");
    }

    [Test]
    public async Task DeletingThePrincipalOfAnOptionalLink_NullsTheKey_AsBefore() {
        using var m = (await Build(Shapes)).EnsureSchema();
        Exec(m, "INSERT INTO Accounts (name) VALUES ('a')");
        Exec(m, "INSERT INTO Leads (name, AccountId) VALUES ('l', 1)");

        RemoveWithDependent(m, "Account", 1, "Lead");

        await Assert.That(Scalar(m, "SELECT COUNT(*) FROM Leads")).IsEqualTo("1");
        await Assert.That(Scalar(m, "SELECT AccountId IS NULL FROM Leads")).IsEqualTo("1");
    }

    [Test]
    public async Task DeletingTheReservation_RemovesItsFolio() {
        using var m = (await Build(OwnedPair)).EnsureSchema();
        Exec(m, "INSERT INTO Reservations (nights) VALUES (2)");
        Exec(m, "INSERT INTO Folios (balance, ReservationId) VALUES (0, 1)");
        await Assert.That(Exec(m, "INSERT INTO Folios (balance) VALUES (0)")).Contains("NOT NULL constraint failed");
        await Assert.That(Exec(m, "DELETE FROM Reservations")).IsNull();
        await Assert.That(Scalar(m, "SELECT COUNT(*) FROM Folios")).IsEqualTo("0");
    }


    // ── proven scalar FK reuse (decomposition CrossDomainReference shape) ────────────────────────────

    private const string ProvenScalarForeignKey = Head + """
        DomainDocument: entity key(Id) {
          Id: Text unique prefixed("doc_")
        }
        Ledger: entity key(Id) {
          Id: Text unique prefixed("led_")
          references: many CrossRef
          Record: action (callerDocument: DomainDocument) -> CrossRef {
            create in references {
              callerDocumentId: callerDocument Id
              caller: callerDocument
            }
          }
        }
        CrossRef: entity key(Id) {
          Id: Text unique prefixed("xref_")
          callerDocumentId: Text
          caller: DomainDocument
        }
        """;

    private const string UnprovenScalarForeignKey = Head + """
        DomainDocument: entity key(Id) {
          Id: Text unique prefixed("doc_")
        }
        Ledger: entity key(Id) {
          Id: Text unique prefixed("led_")
          references: many CrossRef
          Record: action (callerDocument: DomainDocument, callerIdText: Text) -> CrossRef {
            create in references {
              callerDocumentId: callerIdText
              caller: callerDocument
            }
          }
        }
        CrossRef: entity key(Id) {
          Id: Text unique prefixed("xref_")
          callerDocumentId: Text
          caller: DomainDocument
        }
        """;

    private const string MutatedScalarForeignKey = Head + """
        DomainDocument: entity key(Id) {
          Id: Text unique prefixed("doc_")
        }
        Ledger: entity key(Id) {
          Id: Text unique prefixed("led_")
          references: many CrossRef
          Record: action (callerDocument: DomainDocument) -> CrossRef {
            create in references {
              callerDocumentId: callerDocument Id
              caller: callerDocument
            }
          }
        }
        CrossRef: entity key(Id) {
          Id: Text unique prefixed("xref_")
          callerDocumentId: Text
          caller: DomainDocument
          RenameCaller: action (next: Text) {
            assign callerDocumentId to next
          }
        }
        """;

    [Test]
    public async Task ProvenScalarForeignKey_ReusesTheExistingColumn_AndNamesThePrincipalKey() {
        using var m = await Build(ProvenScalarForeignKey, "ScalarFk");
        var fk = m.Fk("CrossRef", "DomainDocument");
        await Assert.That(fk.Properties.Select(property => property.Name).ToList())
            .IsEquivalentTo(new[] { "CallerDocumentId" });
        await Assert.That(fk.Properties.Single().IsShadowProperty()).IsFalse();
        await Assert.That(fk.PrincipalKey.Properties.Select(property => property.Name).ToList())
            .IsEquivalentTo(new[] { "Id" });
        await Assert.That(fk.IsRequired).IsTrue();
        await Assert.That(fk.DeleteBehavior).IsEqualTo(DeleteBehavior.Restrict);
        await Assert.That(m.Entity("CrossRef").GetProperties().Any(property =>
            property.Name is "CallerPolyId" or "CallerId")).IsFalse();
    }

    [Test]
    public async Task ProvenScalarForeignKey_SchemaHasOneForeignKeyColumn_AndCrudReloadsTheNavigation() {
        using var m = (await Build(ProvenScalarForeignKey, "ScalarFkCrud")).EnsureSchema();
        await Assert.That(Scalar(m,
            "SELECT COUNT(*) FROM pragma_table_info('CrossRefs') WHERE name IN ('CallerDocumentId', 'CallerPolyId', 'CallerId')"))
            .IsEqualTo("1");
        await Assert.That(Scalar(m, "SELECT \"from\" FROM pragma_foreign_key_list('CrossRefs') WHERE \"table\" = 'DomainDocuments'"))
            .IsEqualTo("CallerDocumentId");
        await Assert.That(Scalar(m, "SELECT \"to\" FROM pragma_foreign_key_list('CrossRefs') WHERE \"table\" = 'DomainDocuments'"))
            .IsEqualTo("id");

        var document = GeneratedEntity.Create(m, "DomainDocument", ("Id", "doc_1"));
        var ledger = GeneratedEntity.Create(m, "Ledger", ("Id", "led_1"));
        GeneratedEntity.Invoke(m, ledger, "Record", ("callerDocument", document));
        m.Db.Add(document);
        m.Db.Add(ledger);
        await m.Db.SaveChangesAsync();
        m.Db.ChangeTracker.Clear();

        using var context = m.NewContext();
        var loaded = GeneratedEntity.LoadWithInclude(m, context, "CrossRef", "Caller");
        await Assert.That(GeneratedEntity.Property(loaded, "CallerDocumentId")).IsEqualTo("doc_1");
        var reloadedDocument = GeneratedEntity.Property(loaded, "Caller")!;
        await Assert.That(GeneratedEntity.Property(reloadedDocument, "Id")).IsEqualTo("doc_1");
    }

    [Test]
    public async Task UnprovenScalarForeignKey_KeepsBothScalarAndShadowForeignKey() {
        using var m = await Build(UnprovenScalarForeignKey, "ScalarFkUnproven");
        var fk = m.Fk("CrossRef", "DomainDocument");
        await Assert.That(fk.Properties.Single().IsShadowProperty()).IsTrue();
        await Assert.That(fk.Properties.Single().Name).IsNotEqualTo("CallerDocumentId");
        await Assert.That(m.Entity("CrossRef").GetProperties().Any(property =>
            property.Name == "CallerDocumentId" && !property.IsShadowProperty())).IsTrue();
    }

    [Test]
    public async Task ScalarForeignKey_IndependentAssignment_BreaksTheProof_AndKeepsShadowForeignKey() {
        using var m = await Build(MutatedScalarForeignKey, "ScalarFkMutated");
        var fk = m.Fk("CrossRef", "DomainDocument");
        await Assert.That(fk.Properties.Single().IsShadowProperty()).IsTrue();
        await Assert.That(m.Entity("CrossRef").GetProperties().Any(property =>
            property.Name == "CallerDocumentId" && !property.IsShadowProperty())).IsTrue();
    }

    // ── one-to-one proven scalar FK (generic ReferenceReferenceBuilder API) ─────────────────────────

    private const string OneToOneProvenScalarForeignKey = Head + """
        DomainDocument: entity key(Id) {
          Id: Text unique prefixed("doc_")
          binding: ReferenceLink via doc optional
        }
        ReferenceLink: entity key(Id) {
          Id: Text unique prefixed("link_")
          docId: Text
          doc: DomainDocument via binding
        }
        Holder: entity key(Id) {
          Id: Text unique prefixed("hold_")
          links: many ReferenceLink
          Make: action (d: DomainDocument) -> ReferenceLink {
            create in links {
              docId: d Id
              doc: d
            }
          }
        }
        """;

    [Test]
    public async Task OneToOne_ProvenScalarForeignKey_EmitsGenericHasForeignKey_AndPersists() {
        var compiled = new PolyCompiler(
                ProductCatalog.Catalog, new SessionOptions(ProductCatalog.Catalog, ProductCatalog.AuthoringSeed))
            .Compile(OneToOneProvenScalarForeignKey, "OneToOneScalarFk.poly");
        await Assert.That(string.Join("; ", compiled.Diagnostics.Where(d => d.IsError).Select(d => d.Message))).IsEmpty();
        var dbSource = compiled.Files.Single(file => file.FileName.EndsWith("DbContext.cs", StringComparison.Ordinal)).Source;
        await Assert.That(dbSource).Contains("HasForeignKey<ReferenceLink>(e => e.DocId)");
        await Assert.That(dbSource).Contains("HasPrincipalKey<DomainDocument>(e => e.Id)");

        using var m = await Build(OneToOneProvenScalarForeignKey, "OneToOneScalarFkModel");
        var fk = m.Fk("ReferenceLink", "DomainDocument");
        await Assert.That(fk.Properties.Select(property => property.Name).ToList())
            .IsEquivalentTo(new[] { "DocId" });
        await Assert.That(fk.Properties.Single().IsShadowProperty()).IsFalse();
        await Assert.That(fk.PrincipalKey.Properties.Select(property => property.Name).ToList())
            .IsEquivalentTo(new[] { "Id" });
        await Assert.That(fk.IsRequired).IsTrue();
        await Assert.That(fk.DeleteBehavior).IsEqualTo(DeleteBehavior.Restrict);
        await Assert.That(m.Entity("ReferenceLink").GetProperties().Any(property =>
            property.Name is "DocPolyId" or "DocId1")).IsFalse();
    }

    [Test]
    public async Task OneToOne_ProvenScalarForeignKey_SchemaAndCrudReload() {
        using var m = (await Build(OneToOneProvenScalarForeignKey, "OneToOneScalarFkCrud")).EnsureSchema();
        await Assert.That(Scalar(m,
            "SELECT COUNT(*) FROM pragma_table_info('ReferenceLinks') WHERE name IN ('DocId', 'DocPolyId', 'DocId1')"))
            .IsEqualTo("1");
        await Assert.That(Scalar(m, "SELECT \"from\" FROM pragma_foreign_key_list('ReferenceLinks') WHERE \"table\" = 'DomainDocuments'"))
            .IsEqualTo("DocId");
        await Assert.That(Scalar(m, "SELECT \"to\" FROM pragma_foreign_key_list('ReferenceLinks') WHERE \"table\" = 'DomainDocuments'"))
            .IsEqualTo("id");

        var document = GeneratedEntity.Create(m, "DomainDocument", ("Id", "doc_1"));
        var holder = GeneratedEntity.Create(m, "Holder", ("Id", "hold_1"));
        GeneratedEntity.Invoke(m, holder, "Make", ("d", document));
        m.Db.Add(document);
        m.Db.Add(holder);
        await m.Db.SaveChangesAsync();
        m.Db.ChangeTracker.Clear();

        using var context = m.NewContext();
        // ReferenceLink.doc is unread and dropped; the scalar FK DocId remains the user-visible link.
        var loaded = GeneratedEntity.LoadSingle(m, context, "ReferenceLink");
        await Assert.That(GeneratedEntity.Property(loaded, "DocId")).IsEqualTo("doc_1");
        await Assert.That(GeneratedEntity.Type(m, "ReferenceLink").GetProperty("Doc",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)).IsNull();
        var documentWithBinding = GeneratedEntity.LoadWithInclude(m, context, "DomainDocument", "Binding");
        var binding = GeneratedEntity.Property(documentWithBinding, "Binding")!;
        await Assert.That(GeneratedEntity.Property(binding, "DocId")).IsEqualTo("doc_1");
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────────────────────

    private static string Scalar(EfModel m, string sql) {
        using var c = m.Connection.CreateCommand();
        c.CommandText = sql;
        return Convert.ToString(c.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    /// <summary>Null when the statement ran; otherwise SQLite's message.</summary>
    private static string? Exec(EfModel m, string sql) {
        try {
            using var c = m.Connection.CreateCommand();
            c.CommandText = sql;
            c.ExecuteNonQuery();
            return null;
        }
        catch (SqliteException ex) {
            return ex.Message;
        }
    }

    /// <summary>Loads the principal and its dependent through EF, removes the principal and saves.</summary>
    private static void RemoveWithDependent(EfModel m, string principal, int id, string dependent) {
        _ = m.Db.Find(m.Entity(dependent).ClrType, id);
        m.Db.Remove(m.Db.Find(m.Entity(principal).ClrType, id)!);
        m.Db.SaveChanges();
    }
}