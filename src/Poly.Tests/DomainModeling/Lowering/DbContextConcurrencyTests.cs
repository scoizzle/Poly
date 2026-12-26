using Microsoft.EntityFrameworkCore;

using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1542: the generated DbContext bumps its shadow optimistic-concurrency token on every modified row in
/// <c>SaveChanges</c>/<c>SaveChangesAsync</c>. Two contexts that loaded the same row contend on the token, and a
/// sequential save in one context advances it from the refreshed original.
/// </summary>
public class DbContextConcurrencyTests {
    private const string Fixture = """
        domain Ledger
        uses sqlite

        Document: entity {
          Title: Text
          Revision: Number default(1)
          ApplyDirect: action (nextTitle: Text) {
            assign Title to nextTitle
            assign Revision to Revision + 1
          }
        }
        """;

    private const string ChildAddFixture = """
        domain Billing
        uses sqlite

        Meter: enum { Documents, Writes }
        Tenant: entity {
          Code: Text unique
          entitlements: many Entitlement
          GrantEntitlement: action (meter: Meter, limit: Number) require none entitlements where Meter is meter {
            create in entitlements { Meter: meter  Limit: limit }
          }
        }
        Entitlement: entity {
          Meter: Meter
          Limit: Number
        }
        """;

    private static long StateVersion(DbContext db, object entity) =>
        (long)db.Entry(entity).Property(DbContextGenerator.VersionProperty).CurrentValue!;

    private static string Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    private static void Apply(EfModel model, DbContext db, object document, string title) =>
        GeneratedEntity.Invoke(model, document, "ApplyDirect", ("nextTitle", title));

    private static void Bump(DbContext db, object entity) =>
        db.GetType().GetMethod("BumpVersions")!.Invoke(db, [entity]);

    private static EfModel Seeded() {
        var model = EfModel.Create(Fixture, "Ledger").EnsureSchema();
        var document = GeneratedEntity.Create(model, "Document", ("Title", "initial"));
        model.Db.Add(document);
        model.Db.SaveChanges();
        model.Db.ChangeTracker.Clear();
        return model;
    }

    [Test]
    public async Task GeneratedCode_CompilesWithWarningsAsErrors() {
        var diagnostics = EfModel.WarningsAsErrors(Fixture, "Ledger");
        await Assert.That(diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    public async Task AddedRowKeepsZero_ModifiedRowBumpsOnSave_SequentialSavesAdvance() {
        using var model = EfModel.Create(Fixture, "Ledger").EnsureSchema();
        var document = GeneratedEntity.Create(model, "Document", ("Title", "first"));
        model.Db.Add(document);
        await model.Db.SaveChangesAsync();

        await Assert.That(StateVersion(model.Db, document)).IsEqualTo(0L);
        await Assert.That(Scalar(model, "SELECT Version FROM Documents WHERE Id = 1")).IsEqualTo("0");

        Apply(model, model.Db, document, "second");
        await model.Db.SaveChangesAsync();
        await Assert.That(StateVersion(model.Db, document)).IsEqualTo(1L);
        await Assert.That(Scalar(model, "SELECT Version FROM Documents WHERE Id = 1")).IsEqualTo("1");

        Apply(model, model.Db, document, "third");
        await model.Db.SaveChangesAsync();
        await Assert.That(StateVersion(model.Db, document)).IsEqualTo(2L);
        await Assert.That(Scalar(model, "SELECT Version FROM Documents WHERE Id = 1")).IsEqualTo("2");

        var added = GeneratedEntity.Create(model, "Document", ("Title", "another"));
        model.Db.Add(added);
        await model.Db.SaveChangesAsync();
        await Assert.That(StateVersion(model.Db, added)).IsEqualTo(0L);
        await Assert.That(Scalar(model, "SELECT Version FROM Documents WHERE Id = 2")).IsEqualTo("0");
    }

    [Test]
    public async Task TwoContexts_LoadAndModifySameRow_SecondSaveThrowsConcurrencyAndFirstWins() {
        using var model = Seeded();
        using var first = model.NewContext();
        using var second = model.NewContext();
        var firstDocument = GeneratedEntity.LoadSingle(model, first, "Document");
        var secondDocument = GeneratedEntity.LoadSingle(model, second, "Document");

        Apply(model, first, firstDocument, "A");
        Apply(model, second, secondDocument, "B");

        await first.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT Title FROM Documents WHERE Id = 1")).IsEqualTo("A");
        await Assert.That(Scalar(model, "SELECT Version FROM Documents WHERE Id = 1")).IsEqualTo("1");

        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
        await Assert.That(exception).IsNotNull();
        await Assert.That(Scalar(model, "SELECT Title FROM Documents WHERE Id = 1")).IsEqualTo("A");
        await Assert.That(Scalar(model, "SELECT Version FROM Documents WHERE Id = 1")).IsEqualTo("1");
    }

    [Test]
    public async Task BumpVersions_UnchangedRouteEntity_BumpsOnceAndConflictsWithStaleWriter() {
        using var model = Seeded();
        using var first = model.NewContext();
        using var second = model.NewContext();
        var firstDocument = GeneratedEntity.LoadSingle(model, first, "Document");
        var secondDocument = GeneratedEntity.LoadSingle(model, second, "Document");

        Bump(first, firstDocument);
        Bump(first, firstDocument);
        await first.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT Version FROM Documents WHERE Id = 1")).IsEqualTo("1");

        Bump(second, secondDocument);
        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
        await Assert.That(exception).IsNotNull();
        await Assert.That(Scalar(model, "SELECT Version FROM Documents WHERE Id = 1")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT Title FROM Documents WHERE Id = 1")).IsEqualTo("initial");
    }

    [Test]
    public async Task DeletedRow_IsNotBumped() {
        using var model = Seeded();
        using var context = model.NewContext();
        var document = GeneratedEntity.LoadSingle(model, context, "Document");
        context.Remove(document);
        await context.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Documents")).IsEqualTo("0");
    }

    /// <summary>#1579: a collection-guard action only adds a child; the root is touched by the action scope and
    /// must still advance its concurrency token, so two concurrent child adds cannot both commit.</summary>
    [Test]
    public async Task TwoContexts_AddChildThroughCollectionGuard_SecondSaveThrowsConcurrencyAndInvariantHolds() {
        using var model = EfModel.Create(ChildAddFixture, "BillingChildAdd").EnsureSchema();
        var tenant = GeneratedEntity.Create(model, "Tenant", ("Code", "t1"));
        model.Db.Add(tenant);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var meterType = model.Assembly.GetTypes().Single(t => t.Name == "Meter");
        var documents = Enum.Parse(meterType, "Documents");
        using var first = model.NewContext();
        using var second = model.NewContext();
        var firstTenant = GeneratedEntity.LoadWithInclude(model, first, "Tenant", "Entitlements");
        var secondTenant = GeneratedEntity.LoadWithInclude(model, second, "Tenant", "Entitlements");

        GeneratedEntity.Invoke(model, firstTenant, "GrantEntitlement", ("meter", documents), ("limit", 10L));
        GeneratedEntity.Invoke(model, secondTenant, "GrantEntitlement", ("meter", documents), ("limit", 99L));

        await first.SaveChangesAsync();
        await Assert.That(StateVersion(first, firstTenant)).IsEqualTo(1L);
        await Assert.That(Scalar(model, "SELECT Version FROM Tenants WHERE Id = 1")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Entitlements")).IsEqualTo("1");

        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
        await Assert.That(exception).IsNotNull();
        await Assert.That(Scalar(model, "SELECT Version FROM Tenants WHERE Id = 1")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Entitlements")).IsEqualTo("1");
    }

    /// <summary>#1579: the save-time bump consumes the action-scope touch marker, so a later unrelated save in the
    /// same context does not advance the root's token again.</summary>
    [Test]
    public async Task TouchedRoot_BumpsOnce_AndMarkerIsConsumed() {
        using var model = EfModel.Create(ChildAddFixture, "BillingChildAddOnce").EnsureSchema();
        var tenant = GeneratedEntity.Create(model, "Tenant", ("Code", "t1"));
        model.Db.Add(tenant);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var meterType = model.Assembly.GetTypes().Single(t => t.Name == "Meter");
        var documents = Enum.Parse(meterType, "Documents");
        using var context = model.NewContext();
        var loaded = GeneratedEntity.LoadWithInclude(model, context, "Tenant", "Entitlements");
        GeneratedEntity.Invoke(model, loaded, "GrantEntitlement", ("meter", documents), ("limit", 10L));
        await context.SaveChangesAsync();
        await Assert.That(StateVersion(context, loaded)).IsEqualTo(1L);

        // No action ran since; SaveChanges must not bump the root again.
        await context.SaveChangesAsync();
        await Assert.That(StateVersion(context, loaded)).IsEqualTo(1L);
        await Assert.That(Scalar(model, "SELECT Version FROM Tenants WHERE Id = 1")).IsEqualTo("1");
    }
}
