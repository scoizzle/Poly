using System.Collections;
using System.Reflection;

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

    private const string VersionCollisionFixture = """
        domain VersionCollision
        uses sqlite

        Document: entity {
          Version: Text
          Title: Text
          Rename: action (nextTitle: Text) { assign Title to nextTitle }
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

    private const string AppendOnlyFixture = """
        domain Mcp
        uses sqlite

        Principal: entity {
          Id: Text unique
          decisions: many AuthDecision
          Authorize: action (allowed: Boolean) {
            create in decisions { Allowed: allowed }
          }
        }
        AuthDecision: entity {
          Allowed: Boolean
        }

        AuditLog: entity {
          Id: Text unique
          entries: many AuditEntry
          Record: action (message: Text) {
            create in entries { Message: message }
          }
        }
        AuditEntry: entity {
          Message: Text
        }
        """;

    private const string FailedSaveRecoveryFixture = """
        domain Recovery
        uses sqlite

        Ledger: entity key(Id) {
          Id: Text unique
          Closed: Boolean default(false)
          Open: policy { not Closed }
          Close: action { assign Closed to true }
          entries: many Entry
          AddEntry: action (code: Text) require Open {
            create in entries { Code: code }
          }
        }

        Entry: entity key(Id) {
          Id: Text unique prefixed("ent_")
          Code: Text unique
        }
        """;

    private const string WriteSkewCutoverFixture = """
        domain Cutover
        uses sqlite

        CutoverPlan: entity key(Id) {
          Id: Text unique prefixed("cutover_")
          parityLinked: Boolean default(false)
          problems: many CutoverProblem
          slices: many CutoverSlice
          IsComplete: policy { count problems == 0 }
          EvaluateSlice: action (sliceNameText: Text) -> CutoverSlice
            require parityLinked
            require Length(sliceNameText) > 0
          {
            if (count problems > 0) {
              create in slices { name: sliceNameText  mayMove: false  reason: "problems" }
            } else {
              create in slices { name: sliceNameText  mayMove: true  reason: "" }
            }
          }
          AddProblem: action (kind: Text, subjectText: Text) -> CutoverProblem
            require Length(subjectText) > 0
          {
            create in problems { kind: kind  subject: subjectText }
          }
        }

        CutoverProblem: entity key(Id) {
          Id: Text unique prefixed("cprob_")
          kind: Text
          subject: Text
          plan: CutoverPlan
        }

        CutoverSlice: entity key(Id) {
          Id: Text unique prefixed("slice_")
          name: Text
          mayMove: Boolean default(false)
          reason: Text length(0, 256) default("")
          plan: CutoverPlan
        }
        """;

    private const string WriteSkewStorageFixture = """
        domain DurableStorage
        uses sqlite

        Shard: entity key(Id) {
          Id: Text unique prefixed("shrd_")
          tenantId: Text
          deleted: Boolean default(false)
          documents: many ShardDocument
          deletions: many TenantDeletion
          NotDeleted: policy { not deleted }
          DeleteTenant: action (acknowledgedUnreadable: Boolean) -> TenantDeletion
            require NotDeleted
            require acknowledgedUnreadable or count documents where unreadable == true == 0
          {
            assign deleted to true
            create in deletions {
              tenantRef: tenantId
              acknowledged: acknowledgedUnreadable
            }
          }
        }

        ShardDocument: entity key(Id) {
          Id: Text unique prefixed("doc_")
          documentId: Text unique
          unreadable: Boolean default(false)
          blocked: Boolean default(false)
          blockedReason: Text length(0, 1024) default("")
          shard: Shard
          NotBlocked: policy { not blocked }
          FailLoad: action (reasonText: Text)
            require NotBlocked
            require shard NotDeleted
          {
            assign blocked to true
            assign blockedReason to reasonText
            assign unreadable to true
          }
        }

        TenantDeletion: entity key(Id) {
          Id: Text unique prefixed("tdel_")
          tenantRef: Text
          acknowledged: Boolean default(false)
          shard: Shard
        }
        """;

    private const string WriteSkewGuardPathsFixture = """
        domain Paths
        uses sqlite

        Folder: entity key(Id) {
          Id: Text unique prefixed("fld_")
          locked: Boolean default(false)
          parent: Folder optional
          NotLocked: policy { not locked }
          Lock: action require NotLocked { assign locked to true }
          Rename: action (nameText: Text) require parent NotLocked { assign locked to false }
        }

        Org: entity key(Id) {
          Id: Text unique prefixed("org_")
          suspended: Boolean default(false)
          Active: policy { not suspended }
          Suspend: action require Active { assign suspended to true }
        }

        Team: entity key(Id) {
          Id: Text unique prefixed("team_")
          org: Org
        }

        Member: entity key(Id) {
          Id: Text unique prefixed("mem_")
          team: Team
          posts: Number default(0)
          Post: action require team org Active { assign posts to posts + 1 }
        }

        Basket: entity key(Id) {
          Id: Text unique prefixed("bsk_")
          lines: many Line
          closed: Boolean default(false)
          Close: action require none lines where product discontinued == true { assign closed to true }
        }

        Product: entity key(Id) {
          Id: Text unique prefixed("prd_")
          discontinued: Boolean default(false)
          Discontinue: action { assign discontinued to true }
        }

        Line: entity key(Id) {
          Id: Text unique prefixed("ln_")
          basket: Basket
          product: Product
        }
        """;

    private const string WriteSkewChildPolicyFixture = """
        domain PolicySkew
        uses sqlite

        Shard: entity key(Id) {
          Id: Text unique prefixed("shrd_")
          deleted: Boolean default(false)
          documents: many ShardDocument
          DeleteTenant: action require none documents where IsUnreadable { assign deleted to true }
        }

        ShardDocument: entity key(Id) {
          Id: Text unique prefixed("doc_")
          unreadable: Boolean default(false)
          shard: Shard
          IsUnreadable: policy { unreadable }
          FailLoad: action { assign unreadable to true }
        }
        """;

    private const string CoverageReportFixture = """
        domain Coverage
        uses sqlite

        CoverageReport: entity key(Id) {
          Id: Text unique prefixed("crep_")
          revision: Number range(1, )
          isComplete: Boolean default(false)
          problems: many CoverageProblem
          entries: many CoverageEntry
          CompleteHasNoProblems: policy { not isComplete or count problems == 0 }
          CompleteHasNoUnaccounted: policy { not isComplete or count entries where state == "Unmapped" == 0 }
          MarkComplete: action require CompleteHasNoUnaccounted { assign isComplete to true }
          AddProblem: action (kind: Text) -> CoverageProblem {
            create in problems { kind: kind }
          }
          BumpRevision: action { assign revision to revision + 1 }
        }

        CoverageProblem: entity key(Id) {
          Id: Text unique prefixed("cprob_")
          kind: Text
          report: CoverageReport
        }

        CoverageEntry: entity key(Id) {
          Id: Text unique prefixed("cent_")
          state: Text default("Mapped")
          report: CoverageReport
        }
        """;

    private const string AppendOnlyInvoiceFixture = """
        domain BillingAppend
        uses sqlite

        Invoice: entity {
          periodStart: DateTime
          periodEnd: DateTime
          lines: many InvoiceLine
          PeriodOrdered: policy { periodStart <= periodEnd }
          AddLine: action (segStart: DateTime, segEnd: DateTime, quantity: Number) -> InvoiceLine
            require PeriodOrdered
            require segStart < segEnd
            require segStart >= periodStart
            require segEnd <= periodEnd
            require quantity >= 0
          {
            create in lines { segmentStart: segStart  segmentEnd: segEnd  quantity: quantity }
          }
        }

        InvoiceLine: entity {
          segmentStart: DateTime
          segmentEnd: DateTime
          quantity: Number
          invoice: Invoice
          SegmentOrdered: policy { segmentStart < segmentEnd }
        }
        """;

    private const string DraftSubmitFixture = """
        domain DecompositionSkew
        uses sqlite

        Run: entity {
          draftSuccess: Boolean default(false)
          polyText: Text length(0, 1000) default("")
          submissions: many Submission
          DraftErrorFree: policy { not draftSuccess or Length(polyText) > 0 }
          RecordDraft: action (succeeded: Boolean, text: Text)
            require Length(text) <= 1000
            require not succeeded or Length(text) > 0
          {
            assign draftSuccess to succeeded
            assign polyText to text
          }
          Submit: action (rebuiltText: Text) -> Submission
            require Length(rebuiltText) <= 1000
          {
            if (not draftSuccess or Length(polyText) == 0) {
              create in submissions { outcome: "failed" }
            } else if (rebuiltText != polyText) {
              create in submissions { outcome: "mismatch" }
            } else {
              create in submissions { outcome: "submitted" }
            }
          }
        }

        Submission: entity {
          outcome: Text
          run: Run
        }
        """;

    private const string StageGateFixture = """
        domain Contracts
        uses sqlite

        Contract: entity {
          Code: Text unique
          claims: many Claim
          InForce: stage {
            FileClaim: action (amount: Number) require amount > 0 {
              create in claims { Amount: amount }
            }
            Close: action { transition to Closed }
          }
          Closed: stage { }
        }
        Claim: entity {
          Amount: Number
        }
        """;

    private const string TenantPrincipalFixture = """
        domain McpTenant
        uses sqlite

        Tenant: entity {
          Id: Text unique
          Name: Text default("")
          principals: many Principal
          AddPrincipal: action (pid: Text) -> Principal {
            create in principals { Id: pid }
          }
          Rename: action (nameText: Text) { assign Name to nameText }
        }
        Principal: entity {
          Id: Text unique
          tenant: Tenant
          decisions: many AuthDecision
          Authorize: action (allowed: Boolean) {
            create in decisions { Allowed: allowed }
          }
        }
        AuthDecision: entity {
          Allowed: Boolean
        }
        """;

    private const string CoverageContainerFixture = """
        domain CoverageContainer
        uses sqlite

        Document: entity key(Id) {
          Id: Text unique prefixed("doc_")
          reports: many CoverageReport
        }

        CoverageReport: entity key(Id) {
          Id: Text unique prefixed("crep_")
          isComplete: Boolean default(false)
          document: Document
          problems: many CoverageProblem
          CompleteHasNoProblems: policy { not isComplete or count problems == 0 }
          MarkComplete: action { assign isComplete to true }
          AddProblem: action (kind: Text) -> CoverageProblem {
            create in problems { kind: kind }
          }
        }

        CoverageProblem: entity key(Id) {
          Id: Text unique prefixed("cprob_")
          kind: Text
          report: CoverageReport
        }
        """;

    private static EfModel SeedTenant(string name) {
        var model = EfModel.Create(TenantPrincipalFixture, name).EnsureSchema();
        var tenant = GeneratedEntity.Create(model, "Tenant", ("Id", "t1"));
        GeneratedEntity.Invoke(model, tenant, "AddPrincipal", ("pid", "p1"));
        GeneratedEntity.Invoke(model, tenant, "AddPrincipal", ("pid", "p2"));
        model.Db.Add(tenant);
        model.Db.SaveChanges();
        model.Db.ChangeTracker.Clear();
        return model;
    }

    private static object LoadPrincipal(EfModel model, DbContext db, string id) =>
        GeneratedEntity.LoadAll(model, db, "Principal")
            .Single(p => (string)GeneratedEntity.Property(p, "Id")! == id);

    private static EfModel SeedAppendOnly() {
        var model = EfModel.Create(AppendOnlyFixture, "McpAppendOnly").EnsureSchema();
        var principal = GeneratedEntity.Create(model, "Principal", ("Id", "p1"));
        var log = GeneratedEntity.Create(model, "AuditLog", ("Id", "a1"));
        model.Db.AddRange(principal, log);
        model.Db.SaveChanges();
        model.Db.ChangeTracker.Clear();
        return model;
    }

    private static string? TextPropertyForRecovery(object entity, string name) =>
        GeneratedEntity.Property(entity, name) as string;

    private static long StateVersion(DbContext db, object entity) =>
        (long)db.Entry(entity).Property(DbContextGenerator.VersionProperty).CurrentValue!;

    private static string Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    private static void Apply(EfModel model, DbContext db, object document, string title) =>
        GeneratedEntity.Invoke(model, document, "ApplyDirect", ("nextTitle", title));

    // The generated handler marks the route aggregate root Modified before its single SaveChanges;
    // the context's save override bumps every modified row's concurrency token once.
    private static void Bump(DbContext db, object entity) =>
        db.Entry(entity).State = EntityState.Modified;

    private static object SingleChild(object parent, string navigation) {
        var children = ((IEnumerable)GeneratedEntity.Property(parent, navigation)!).Cast<object>().ToList();
        return children.Single();
    }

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
    public async Task GeneratedContext_InheritsOneSharedPolyDbContextBase_WithoutPerContextSaveMachinery() {
        using var model = EfModel.Create(Fixture, "LedgerSharedBase");
        var contextType = model.Db.GetType();
        var baseType = contextType.BaseType!;

        await Assert.That(baseType.FullName).IsEqualTo("Poly.Runtime.PolyDbContext");
        await Assert.That(model.Assembly.GetTypes().Count(type => type.Name == "PolyDbContext")).IsEqualTo(1);
        var declaredMethods = contextType.GetMethods(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Select(method => method.Name)
            .ToList();
        await Assert.That(declaredMethods).DoesNotContain("SaveChanges");
        await Assert.That(declaredMethods).DoesNotContain("SaveChangesAsync");
        await Assert.That(declaredMethods).DoesNotContain("BeforeSave");
        await Assert.That(declaredMethods).DoesNotContain("VersionProperty");
        await Assert.That(declaredMethods).DoesNotContain("BumpVersions");
        await Assert.That(contextType.GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Any(field => field.Name == "_versionProperties")).IsFalse();
        var runtimeType = model.Assembly.GetTypes().Single(type => type.Name == "PolyDbContextRuntime");
        await Assert.That(runtimeType.GetMethod("BeforeSave", BindingFlags.Static | BindingFlags.Public)).IsNotNull();
        await Assert.That(runtimeType.GetMethod("VersionProperty", BindingFlags.Static | BindingFlags.NonPublic)).IsNotNull();
        await Assert.That(runtimeType.GetMethod("BumpVersions", BindingFlags.Static | BindingFlags.NonPublic)).IsNotNull();
        await Assert.That(baseType.GetMethod("SaveChanges", [typeof(bool)])).IsNotNull();
        await Assert.That(baseType.GetMethod("SaveChangesAsync", [typeof(bool), typeof(System.Threading.CancellationToken)])).IsNotNull();
    }

    [Test]
    public async Task VersionNameCollision_SharedBaseBumpsRenamedToken_AndLeavesDomainVersionAlone() {
        using var model = EfModel.Create(VersionCollisionFixture, "VersionCollision").EnsureSchema();
        var document = GeneratedEntity.Create(model, "Document", ("Version", "domain-v1"), ("Title", "first"));
        model.Db.Add(document);
        await model.Db.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT PolyVersion FROM Documents WHERE Id = 1")).IsEqualTo("0");
        await Assert.That(Scalar(model, "SELECT Version FROM Documents WHERE Id = 1")).IsEqualTo("domain-v1");

        GeneratedEntity.Invoke(model, document, "Rename", ("nextTitle", "second"));
        await model.Db.SaveChangesAsync();

        await Assert.That(Scalar(model, "SELECT PolyVersion FROM Documents WHERE Id = 1")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT Version FROM Documents WHERE Id = 1")).IsEqualTo("domain-v1");
        await Assert.That(Scalar(model, "SELECT Title FROM Documents WHERE Id = 1")).IsEqualTo("second");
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
        // Distinct scoped keys: the database composite unique index covers the same-key race, so
        // this row proves the root concurrency token still refuses two different child adds.
        var writes = Enum.Parse(meterType, "Writes");
        using var first = model.NewContext();
        using var second = model.NewContext();
        var firstTenant = GeneratedEntity.LoadWithInclude(model, first, "Tenant", "Entitlements");
        var secondTenant = GeneratedEntity.LoadWithInclude(model, second, "Tenant", "Entitlements");

        GeneratedEntity.Invoke(model, firstTenant, "GrantEntitlement", ("meter", documents), ("limit", 10L));
        GeneratedEntity.Invoke(model, secondTenant, "GrantEntitlement", ("meter", writes), ("limit", 99L));

        Bump(first, firstTenant);
        Bump(second, secondTenant);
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
        Bump(context, loaded);
        await context.SaveChangesAsync();
        await Assert.That(StateVersion(context, loaded)).IsEqualTo(1L);

        // No modified row since; SaveChanges must not bump the root again.
        await context.SaveChangesAsync();
        await Assert.That(StateVersion(context, loaded)).IsEqualTo(1L);
        await Assert.That(Scalar(model, "SELECT Version FROM Tenants WHERE Id = 1")).IsEqualTo("1");
    }

    /// <summary>Adding a child bumps the aggregate root's Version even when no root scalar changes, so two
    /// concurrent append-only actions on the same root cannot both commit.</summary>
    [Test]
    public async Task TwoContexts_ConcurrentAppendOnlyActions_OnPrincipalAuthorize_SecondSaveThrowsConcurrency() {
        using var model = SeedAppendOnly();
        using var first = model.NewContext();
        using var second = model.NewContext();
        var firstPrincipal = GeneratedEntity.LoadWithInclude(model, first, "Principal", "Decisions");
        var secondPrincipal = GeneratedEntity.LoadWithInclude(model, second, "Principal", "Decisions");

        GeneratedEntity.Invoke(model, firstPrincipal, "Authorize", ("allowed", true));
        GeneratedEntity.Invoke(model, secondPrincipal, "Authorize", ("allowed", false));

        await first.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT Version FROM Principals")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM AuthDecisions")).IsEqualTo("1");

        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
        await Assert.That(exception).IsNotNull();
        await Assert.That(Scalar(model, "SELECT Version FROM Principals")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM AuthDecisions")).IsEqualTo("1");
    }

    [Test]
    public async Task TwoContexts_ConcurrentAppendOnlyActions_OnAuditLogRecord_SecondSaveThrowsConcurrency() {
        using var model = SeedAppendOnly();
        using var first = model.NewContext();
        using var second = model.NewContext();
        var firstLog = GeneratedEntity.LoadWithInclude(model, first, "AuditLog", "Entries");
        var secondLog = GeneratedEntity.LoadWithInclude(model, second, "AuditLog", "Entries");

        GeneratedEntity.Invoke(model, firstLog, "Record", ("message", "one"));
        GeneratedEntity.Invoke(model, secondLog, "Record", ("message", "two"));

        await first.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT Version FROM AuditLogs")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM AuditEntries")).IsEqualTo("1");

        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
        await Assert.That(exception).IsNotNull();
        await Assert.That(Scalar(model, "SELECT Version FROM AuditLogs")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM AuditEntries")).IsEqualTo("1");
    }

    /// <summary>#1590: a stage-gated action reads CurrentStage, so a concurrent transition on the same root conflicts.</summary>
    [Test]
    public async Task TwoContexts_StageGatedAction_ConflictsWithConcurrentStageTransition() {
        using var model = EfModel.Create(StageGateFixture, "ContractsStageGate").EnsureSchema();
        var contract = GeneratedEntity.Create(model, "Contract", ("Code", "c1"));
        model.Db.Add(contract);
        model.Db.SaveChanges();
        model.Db.ChangeTracker.Clear();

        using var first = model.NewContext();
        using var second = model.NewContext();
        var firstContract = GeneratedEntity.LoadWithInclude(model, first, "Contract", "Claims");
        var secondContract = GeneratedEntity.LoadWithInclude(model, second, "Contract", "Claims");

        GeneratedEntity.Invoke(model, firstContract, "FileClaim", ("amount", 5L));
        GeneratedEntity.Invoke(model, secondContract, "Close");

        await second.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT Version FROM Contracts")).IsEqualTo("1");
        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => first.SaveChangesAsync());
        await Assert.That(exception).IsNotNull();
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Claims")).IsEqualTo("0");
        await Assert.That(Scalar(model, "SELECT Version FROM Contracts")).IsEqualTo("1");
    }

    /// <summary>#1597: AddProblem appends to Problems, which EvaluateSlice reads in a guard/branch.
    /// Both actions must register a Version dependency on the plan so the second save conflicts.</summary>
    [Test]
    public async Task TwoContexts_CutoverEvaluateSlice_AndAddProblem_SecondSaveThrowsConcurrency() {
        using var model = EfModel.Create(WriteSkewCutoverFixture, "CutoverWriteSkew").EnsureSchema();
        var plan = GeneratedEntity.Create(model, "CutoverPlan", ("parityLinked", true));
        model.Db.Add(plan);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using var first = model.NewContext();
        using var second = model.NewContext();
        var firstPlan = GeneratedEntity.LoadSingle(model, first, "CutoverPlan");
        var secondPlan = GeneratedEntity.LoadSingle(model, second, "CutoverPlan");

        GeneratedEntity.Invoke(model, firstPlan, "EvaluateSlice", ("sliceNameText", "s"));
        GeneratedEntity.Invoke(model, secondPlan, "AddProblem", ("kind", "Duplicate"), ("subjectText", "T1"));

        await second.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT Version FROM CutoverPlans WHERE PolyId = 1")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM CutoverProblems")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM CutoverSlices")).IsEqualTo("0");
        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => first.SaveChangesAsync());
        await Assert.That(exception).IsNotNull();
        await Assert.That(Scalar(model, "SELECT Version FROM CutoverPlans WHERE PolyId = 1")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM CutoverProblems")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM CutoverSlices")).IsEqualTo("0");
    }

    /// <summary>#1597: DeleteTenant reads Documents[].Unreadable while FailLoad mutates Unreadable; both
    /// sides must depend on the Shard version so deleting a tenant and failing a load cannot both commit.</summary>
    [Test]
    public async Task TwoContexts_ShardDeleteTenant_AndShardDocumentFailLoad_SecondSaveThrowsConcurrency() {
        using var model = EfModel.Create(WriteSkewStorageFixture, "StorageWriteSkew").EnsureSchema();
        var shard = GeneratedEntity.Create(model, "Shard", ("Id", "s1"), ("tenantId", "t1"));
        var document = GeneratedEntity.Create(model, "ShardDocument", ("documentId", "d1"), ("shard", shard));
        model.Db.AddRange(shard, document);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using var first = model.NewContext();
        using var second = model.NewContext();
        var firstShard = GeneratedEntity.LoadWithInclude(model, first, "Shard", "Documents");
        var secondDocument = GeneratedEntity.LoadWithInclude(model, second, "ShardDocument", "Shard");

        GeneratedEntity.Invoke(model, firstShard, "DeleteTenant", ("acknowledgedUnreadable", false));
        GeneratedEntity.Invoke(model, secondDocument, "FailLoad", ("reasonText", "boom"));

        await first.SaveChangesAsync();
        await second.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT deleted FROM Shards WHERE PolyId = 1")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT unreadable FROM ShardDocuments WHERE PolyId = 1")).IsEqualTo("1");
    }

    /// <summary>#1597 review finding 1: a guard reading another instance of the same entity type
    /// (Folder.parent.NotLocked) registers the parent dependency too.</summary>
    [Test]
    public async Task TwoContexts_SameTypeParentGuardRename_ConflictsWithParentLock() {
        using var model = EfModel.Create(WriteSkewGuardPathsFixture, "PathsSelfGuard").EnsureSchema();
        var parent = GeneratedEntity.Create(model, "Folder");
        var child = GeneratedEntity.Create(model, "Folder", ("parent", parent));
        model.Db.AddRange(parent, child);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using var first = model.NewContext();
        using var second = model.NewContext();
        var firstChild = GeneratedEntity.LoadAllWithInclude(model, first, "Folder", "Parent")
            .Single(folder => GeneratedEntity.Property(folder, "Parent") is not null);
        var secondParent = GeneratedEntity.LoadAllWithInclude(model, second, "Folder", "Parent")
            .Single(folder => GeneratedEntity.Property(folder, "Parent") is null);

        GeneratedEntity.Invoke(model, firstChild, "Rename", ("nameText", "n"));
        GeneratedEntity.Invoke(model, secondParent, "Lock");
        await second.SaveChangesAsync();
        await first.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT locked FROM Folders WHERE PolyId = 1")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT locked FROM Folders WHERE PolyId = 2")).IsEqualTo("0");
    }

    /// <summary>#1597 review finding 2: a multi-hop guard read (team org Active) registers the final
    /// entity dependency and conflicts with a concurrent suspension.</summary>
    [Test]
    public async Task TwoContexts_TwoHopGuardPost_ConflictsWithOrgSuspend() {
        using var model = EfModel.Create(WriteSkewGuardPathsFixture, "PathsTwoHopGuard").EnsureSchema();
        var org = GeneratedEntity.Create(model, "Org");
        var team = GeneratedEntity.Create(model, "Team", ("org", org));
        var member = GeneratedEntity.Create(model, "Member", ("team", team));
        model.Db.AddRange(org, team, member);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using var first = model.NewContext();
        using var second = model.NewContext();
        var firstMember = GeneratedEntity.LoadWithIncludeChain(model, first, "Member", "Team.Org");
        var secondOrg = GeneratedEntity.LoadSingle(model, second, "Org");

        GeneratedEntity.Invoke(model, firstMember, "Post");
        GeneratedEntity.Invoke(model, secondOrg, "Suspend");
        await second.SaveChangesAsync();
        await first.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT posts FROM Members WHERE PolyId = 1")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT suspended FROM Orgs WHERE PolyId = 1")).IsEqualTo("1");
    }

    /// <summary>#1597 review finding 3: a quantifier that reads through a child's navigation
    /// (line.product.discontinued) registers each child read and conflicts with the product mutation.</summary>
    [Test]
    public async Task TwoContexts_QuantifierThroughChildNavigationClose_ConflictsWithProductDiscontinue() {
        using var model = EfModel.Create(WriteSkewGuardPathsFixture, "PathsQuantifierGuard").EnsureSchema();
        var basket = GeneratedEntity.Create(model, "Basket");
        var product = GeneratedEntity.Create(model, "Product");
        var line = GeneratedEntity.Create(model, "Line", ("basket", basket), ("product", product));
        model.Db.AddRange(basket, product, line);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using var first = model.NewContext();
        using var second = model.NewContext();
        var firstBasket = GeneratedEntity.LoadWithIncludeChain(model, first, "Basket", "Lines.Product");
        var secondProduct = GeneratedEntity.LoadSingle(model, second, "Product");

        GeneratedEntity.Invoke(model, firstBasket, "Close");
        GeneratedEntity.Invoke(model, secondProduct, "Discontinue");
        await second.SaveChangesAsync();
        await first.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT closed FROM Baskets WHERE PolyId = 1")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT discontinued FROM Products WHERE PolyId = 1")).IsEqualTo("1");
    }

    /// <summary>#1597 review finding 7: a quantifier calling a child policy (IsUnreadable) tracks the
    /// property that policy reads; saving FailLoad first still conflicts with DeleteTenant second.</summary>
    [Test]
    public async Task TwoContexts_ChildPolicyQuantifierFailLoadFirst_DeleteTenantSecond_Conflicts() {
        using var model = EfModel.Create(WriteSkewChildPolicyFixture, "PolicySkewChildGuard").EnsureSchema();
        var shard = GeneratedEntity.Create(model, "Shard");
        var document = GeneratedEntity.Create(model, "ShardDocument", ("shard", shard));
        model.Db.AddRange(shard, document);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using var first = model.NewContext();
        using var second = model.NewContext();
        var firstShard = GeneratedEntity.LoadWithInclude(model, first, "Shard", "Documents");
        var secondDocument = GeneratedEntity.LoadSingle(model, second, "ShardDocument");

        GeneratedEntity.Invoke(model, firstShard, "DeleteTenant");
        GeneratedEntity.Invoke(model, secondDocument, "FailLoad");
        await second.SaveChangesAsync();
        await first.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT deleted FROM Shards WHERE PolyId = 1")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT unreadable FROM ShardDocuments WHERE PolyId = 1")).IsEqualTo("1");
    }
    [Test]
    public async Task FailedSaveChangesAsync_DiscardsScopedContext_AndFreshContextRetrySucceeds() {
        using var model = EfModel.Create(FailedSaveRecoveryFixture, "Wave6FailedSaveUnit").EnsureSchema();
        var l1 = GeneratedEntity.Create(model, "Ledger", ("Id", "l1"));
        var l2 = GeneratedEntity.Create(model, "Ledger", ("Id", "l2"));
        model.Db.AddRange(l1, l2);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        static object InvokeAddEntry(object entity, DbContext db, string code) {
            var method = entity.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Single(candidate => candidate.Name == "AddEntry");
            var arguments = method.GetParameters().Select(parameter =>
                parameter.Name == "code" ? (object?)code
                : parameter.ParameterType.IsInstanceOfType(db) ? db
                : throw new InvalidOperationException($"Unexpected parameter '{parameter.Name}'.")).ToArray();
            return method.Invoke(entity, arguments)!;
        }

        using (var first = model.NewContext()) {
            var firstLedger = GeneratedEntity.LoadAllWithInclude(model, first, "Ledger", "Entries").Single(ledger => TextPropertyForRecovery(ledger, "Id") == "l1");
            InvokeAddEntry(firstLedger, first, "dup");
            using var other = model.NewContext();
            var otherLedger = GeneratedEntity.LoadAllWithInclude(model, other, "Ledger", "Entries").Single(ledger => TextPropertyForRecovery(ledger, "Id") == "l2");
            InvokeAddEntry(otherLedger, other, "dup");
            await other.SaveChangesAsync();
            await Assert.ThrowsAsync<DbUpdateException>(() => first.SaveChangesAsync());
            // The failed request's scoped DbContext is discarded; nothing is unbumped or reserved in memory.
        }

        using (var retry = model.NewContext()) {
            var fresh = GeneratedEntity.LoadAllWithInclude(model, retry, "Ledger", "Entries").Single(ledger => TextPropertyForRecovery(ledger, "Id") == "l1");
            await Assert.That(((System.Collections.IEnumerable)GeneratedEntity.Property(fresh, "Entries")!).Cast<object>().Count()).IsEqualTo(0);
            InvokeAddEntry(fresh, retry, "dup2");
            await retry.SaveChangesAsync();
            await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Entries WHERE Code = 'dup2'")).IsEqualTo("1");
            await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Entries WHERE Code = 'dup'")).IsEqualTo("1");
        }
    }

    /// <summary>Adding a line bumps the owning invoice's Version even when the action's guards read only
    /// immutable construction fields, so two concurrent line appends cannot both commit.</summary>
    [Test]
    public async Task TwoContexts_AppendOnlyInvoiceAddLine_GuardsReadImmutableFields_SecondSaveThrowsConcurrency() {
        using var model = EfModel.Create(AppendOnlyInvoiceFixture, "BillingAppendOnly").EnsureSchema();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2026, 1, 31, 0, 0, 0, DateTimeKind.Utc);
        var invoice = GeneratedEntity.Create(model, "Invoice", ("periodStart", start), ("periodEnd", end));
        model.Db.Add(invoice);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using var first = model.NewContext();
        using var second = model.NewContext();
        var firstInvoice = GeneratedEntity.LoadWithInclude(model, first, "Invoice", "Lines");
        var secondInvoice = GeneratedEntity.LoadWithInclude(model, second, "Invoice", "Lines");
        var segStart = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        var segEnd = new DateTime(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc);

        GeneratedEntity.Invoke(model, firstInvoice, "AddLine", ("segStart", segStart), ("segEnd", segEnd), ("quantity", 1L));
        GeneratedEntity.Invoke(model, secondInvoice, "AddLine", ("segStart", segStart), ("segEnd", segEnd), ("quantity", 2L));

        await first.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT Version FROM Invoices")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM InvoiceLines")).IsEqualTo("1");

        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
        await Assert.That(exception).IsNotNull();
        await Assert.That(Scalar(model, "SELECT Version FROM Invoices")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM InvoiceLines")).IsEqualTo("1");
    }

    /// <summary>#1597 follow-up: an action whose body condition reads its own mutable draft state
    /// (Submit reading draftSuccess/polyText) registers the receiver's version, so it conflicts with
    /// a concurrent RecordDraft instead of writing a submission from stale state.</summary>
    [Test]
    public async Task TwoContexts_SubmitReadingMutableDraftState_ConflictsWithRecordDraft() {
        using var model = EfModel.Create(DraftSubmitFixture, "DecompositionSubmitSkew").EnsureSchema();
        var run = GeneratedEntity.Create(model, "Run");
        model.Db.Add(run);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using var first = model.NewContext();
        using var second = model.NewContext();
        var firstRun = GeneratedEntity.LoadWithInclude(model, first, "Run", "Submissions");
        var secondRun = GeneratedEntity.LoadWithInclude(model, second, "Run", "Submissions");

        GeneratedEntity.Invoke(model, firstRun, "Submit", ("rebuiltText", "draft-text"));
        Bump(first, firstRun);
        GeneratedEntity.Invoke(model, secondRun, "RecordDraft", ("succeeded", true), ("text", "draft-text"));

        await second.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT Version FROM Runs")).IsEqualTo("1");

        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => first.SaveChangesAsync());
        await Assert.That(exception).IsNotNull();
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Submissions")).IsEqualTo("0");
        await Assert.That(Scalar(model, "SELECT draftSuccess FROM Runs")).IsEqualTo("1");
    }
    [Test]
    public async Task CoverageRace_AddProblemCommitsFirst_MarkCompleteFailsAndCompleteHasNoProblemsHolds() {
        using var model = EfModel.Create(CoverageReportFixture, "CoverageAddFirst").EnsureSchema();
        var report = GeneratedEntity.Create(model, "CoverageReport", ("revision", 1L));
        model.Db.Add(report);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using var writer = model.NewContext();
        using var reviewer = model.NewContext();
        var writerReport = GeneratedEntity.LoadWithIncludeChain(model, writer, "CoverageReport", "Problems", "Entries");
        var reviewerReport = GeneratedEntity.LoadWithIncludeChain(model, reviewer, "CoverageReport", "Problems", "Entries");

        GeneratedEntity.Invoke(model, writerReport, "AddProblem", ("kind", "MissingFile"));
        await writer.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT Version FROM CoverageReports")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM CoverageProblems")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT isComplete FROM CoverageReports")).IsEqualTo("0");

        GeneratedEntity.Invoke(model, reviewerReport, "MarkComplete");
        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => reviewer.SaveChangesAsync());
        await Assert.That(exception).IsNotNull();
        await Assert.That(Scalar(model, "SELECT Version FROM CoverageReports")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM CoverageProblems")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT isComplete FROM CoverageReports")).IsEqualTo("0");
        await Assert.That(Scalar(model,
            "SELECT CASE WHEN isComplete = 1 AND (SELECT COUNT(*) FROM CoverageProblems) > 0 THEN 0 ELSE 1 END FROM CoverageReports"))
            .IsEqualTo("1");
    }

    [Test]
    public async Task CoverageRace_MarkCompleteCommitsFirst_AddProblemFailsAndCompleteHasNoProblemsHolds() {
        using var model = EfModel.Create(CoverageReportFixture, "CoverageCompleteFirst").EnsureSchema();
        var report = GeneratedEntity.Create(model, "CoverageReport", ("revision", 1L));
        model.Db.Add(report);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using var writer = model.NewContext();
        using var reviewer = model.NewContext();
        var writerReport = GeneratedEntity.LoadWithIncludeChain(model, writer, "CoverageReport", "Problems", "Entries");
        var reviewerReport = GeneratedEntity.LoadWithIncludeChain(model, reviewer, "CoverageReport", "Problems", "Entries");

        GeneratedEntity.Invoke(model, reviewerReport, "MarkComplete");
        await reviewer.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT Version FROM CoverageReports")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT isComplete FROM CoverageReports")).IsEqualTo("1");

        GeneratedEntity.Invoke(model, writerReport, "AddProblem", ("kind", "MissingFile"));
        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => writer.SaveChangesAsync());
        await Assert.That(exception).IsNotNull();
        await Assert.That(Scalar(model, "SELECT Version FROM CoverageReports")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM CoverageProblems")).IsEqualTo("0");
        await Assert.That(Scalar(model, "SELECT isComplete FROM CoverageReports")).IsEqualTo("1");
        await Assert.That(Scalar(model,
            "SELECT CASE WHEN isComplete = 1 AND (SELECT COUNT(*) FROM CoverageProblems) > 0 THEN 0 ELSE 1 END FROM CoverageReports"))
            .IsEqualTo("1");
    }

    [Test]
    public async Task CoverageReport_AddProblemBumpsRootOnce_AndScalarMutationStillBumpsOnce() {
        using var model = EfModel.Create(CoverageReportFixture, "CoverageVersionOnce").EnsureSchema();
        var report = GeneratedEntity.Create(model, "CoverageReport", ("revision", 1L));
        model.Db.Add(report);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using var context = model.NewContext();
        var loaded = GeneratedEntity.LoadWithInclude(model, context, "CoverageReport", "Problems");
        GeneratedEntity.Invoke(model, loaded, "AddProblem", ("kind", "MissingFile"));
        await context.SaveChangesAsync();
        await Assert.That(StateVersion(context, loaded)).IsEqualTo(1L);
        await Assert.That(Scalar(model, "SELECT Version FROM CoverageReports")).IsEqualTo("1");

        await context.SaveChangesAsync();
        await Assert.That(StateVersion(context, loaded)).IsEqualTo(1L);
        await Assert.That(Scalar(model, "SELECT Version FROM CoverageReports")).IsEqualTo("1");

        GeneratedEntity.Invoke(model, loaded, "BumpRevision");
        await context.SaveChangesAsync();
        await Assert.That(StateVersion(context, loaded)).IsEqualTo(2L);
        await Assert.That(Scalar(model, "SELECT Version FROM CoverageReports")).IsEqualTo("2");
        await Assert.That(Scalar(model, "SELECT revision FROM CoverageReports")).IsEqualTo("2");

        await context.SaveChangesAsync();
        await Assert.That(StateVersion(context, loaded)).IsEqualTo(2L);
        await Assert.That(Scalar(model, "SELECT Version FROM CoverageReports")).IsEqualTo("2");
    }

    [Test]
    public async Task CoverageReport_RemoveTrackedChild_BumpsRootAndStaleRemovalConflicts() {
        using var model = EfModel.Create(CoverageReportFixture, "CoverageRemoveChild").EnsureSchema();
        var report = GeneratedEntity.Create(model, "CoverageReport", ("revision", 1L));
        var problem = GeneratedEntity.Create(model, "CoverageProblem", ("kind", "MissingFile"), ("report", report));
        model.Db.AddRange(report, problem);
        await model.Db.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT Version FROM CoverageReports")).IsEqualTo("0");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM CoverageProblems")).IsEqualTo("1");
        model.Db.ChangeTracker.Clear();

        using var first = model.NewContext();
        using var second = model.NewContext();
        var firstReport = GeneratedEntity.LoadWithInclude(model, first, "CoverageReport", "Problems");
        var secondReport = GeneratedEntity.LoadWithInclude(model, second, "CoverageReport", "Problems");
        first.Remove(SingleChild(firstReport, "Problems"));
        second.Remove(SingleChild(secondReport, "Problems"));

        await first.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT Version FROM CoverageReports")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM CoverageProblems")).IsEqualTo("0");

        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
        await Assert.That(exception).IsNotNull();
        await Assert.That(Scalar(model, "SELECT Version FROM CoverageReports")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM CoverageProblems")).IsEqualTo("0");
    }

    [Test]
    public async Task AuthorizeOnTwoPrincipals_BothCommitAndOnlyEachDirectParentBumps() {
        using var model = SeedTenant("McpTenantDirectParent");
        var baseline = Scalar(model, "SELECT Version FROM Tenants");

        using var first = model.NewContext();
        using var second = model.NewContext();
        var p1 = LoadPrincipal(model, first, "p1");
        var p2 = LoadPrincipal(model, second, "p2");
        GeneratedEntity.Invoke(model, p1, "Authorize", ("allowed", true));
        GeneratedEntity.Invoke(model, p2, "Authorize", ("allowed", true));
        await first.SaveChangesAsync();
        await second.SaveChangesAsync();

        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM AuthDecisions")).IsEqualTo("2");
        await Assert.That(Scalar(model, "SELECT Version FROM Principals WHERE Id = 'p1'")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT Version FROM Principals WHERE Id = 'p2'")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT Version FROM Tenants")).IsEqualTo(baseline);
        // The unread Principal.tenant navigation is dropped; the principal's tenant FK is still tracked.
        await Assert.That(GeneratedEntity.Type(model, "Principal").GetProperty("Tenant",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)).IsNull();
    }

    [Test]
    public async Task SiblingRootsUnderLoadedAncestor_HandlerMarksRootModified_NeitherConflictsAndAncestorUnchanged() {
        using var model = SeedTenant("McpTenantSiblings");
        var baseline = Scalar(model, "SELECT Version FROM Tenants");

        using var first = model.NewContext();
        using var second = model.NewContext();
        using var renamer = model.NewContext();
        var p1 = LoadPrincipal(model, first, "p1");
        var p2 = LoadPrincipal(model, second, "p2");
        var tenant = GeneratedEntity.LoadSingle(model, renamer, "Tenant");
        Bump(first, p1);
        GeneratedEntity.Invoke(model, p1, "Authorize", ("allowed", true));
        Bump(second, p2);
        GeneratedEntity.Invoke(model, p2, "Authorize", ("allowed", false));
        GeneratedEntity.Invoke(model, tenant, "Rename", ("nameText", "renamed"));
        await first.SaveChangesAsync();
        await second.SaveChangesAsync();
        await renamer.SaveChangesAsync();

        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM AuthDecisions")).IsEqualTo("2");
        await Assert.That(Scalar(model, "SELECT Version FROM Principals WHERE Id = 'p1'")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT Version FROM Principals WHERE Id = 'p2'")).IsEqualTo("1");
        await Assert.That(baseline).IsEqualTo("0");
        await Assert.That(Scalar(model, "SELECT Version FROM Tenants")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT Name FROM Tenants")).IsEqualTo("renamed");
    }

    [Test]
    public async Task ReparentPrincipal_BumpsOriginalAndCurrentDirectParentsOnce() {
        using var model = EfModel.Create(TenantPrincipalFixture, "McpTenantReparent").EnsureSchema();
        var t1 = GeneratedEntity.Create(model, "Tenant", ("Id", "t1"));
        var t2 = GeneratedEntity.Create(model, "Tenant", ("Id", "t2"));
        GeneratedEntity.Invoke(model, t1, "AddPrincipal", ("pid", "p1"));
        model.Db.AddRange(t1, t2);
        model.Db.SaveChanges();
        model.Db.ChangeTracker.Clear();

        var fk = model.Fk("Principal", "Tenant");
        var fkName = fk.Properties.Single().Name;
        var principalKeyName = fk.PrincipalKey.Properties.Single().Name;
        using var context = model.NewContext();
        var tenants = GeneratedEntity.LoadAll(model, context, "Tenant");
        var target = tenants.Single(t => (string)GeneratedEntity.Property(t, "Id")! == "t2");
        var principal = LoadPrincipal(model, context, "p1");
        context.Entry(principal).Property(fkName).CurrentValue =
            context.Entry(target).Property(principalKeyName).CurrentValue;
        await context.SaveChangesAsync();

        await Assert.That(Scalar(model, "SELECT Version FROM Tenants WHERE Id = 't1'")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT Version FROM Tenants WHERE Id = 't2'")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT Version FROM Principals")).IsEqualTo("1");
        using var fresh = model.NewContext();
        var reloaded = LoadPrincipal(model, fresh, "p1");
        var freshTarget = GeneratedEntity.LoadAll(model, fresh, "Tenant")
            .Single(t => (string)GeneratedEntity.Property(t, "Id")! == "t2");
        await Assert.That(fresh.Entry(reloaded).Property(fkName).CurrentValue)
            .IsEqualTo(fresh.Entry(freshTarget).Property(principalKeyName).CurrentValue);
    }

    [Test]
    public async Task CoverageRace_ContainerIncluded_AddProblemBumpsDirectReport_MarkCompleteConflicts() {
        using var model = EfModel.Create(CoverageContainerFixture, "CoverageContainerSkew").EnsureSchema();
        var document = GeneratedEntity.Create(model, "Document");
        var report = GeneratedEntity.Create(model, "CoverageReport", ("document", document));
        model.Db.AddRange(document, report);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using var writer = model.NewContext();
        using var reviewer = model.NewContext();
        var writerReport = GeneratedEntity.LoadWithIncludeChain(model, writer, "CoverageReport", "Problems", "Document");
        var reviewerReport = GeneratedEntity.LoadWithIncludeChain(model, reviewer, "CoverageReport", "Problems", "Document");

        GeneratedEntity.Invoke(model, writerReport, "AddProblem", ("kind", "MissingFile"));
        await writer.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT Version FROM CoverageReports")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT Version FROM Documents")).IsEqualTo("0");

        GeneratedEntity.Invoke(model, reviewerReport, "MarkComplete");
        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => reviewer.SaveChangesAsync());
        await Assert.That(exception).IsNotNull();
        await Assert.That(Scalar(model, "SELECT isComplete FROM CoverageReports")).IsEqualTo("0");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM CoverageProblems")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT Version FROM Documents")).IsEqualTo("0");
    }

}
