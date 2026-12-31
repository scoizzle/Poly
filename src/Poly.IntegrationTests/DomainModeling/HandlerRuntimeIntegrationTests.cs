using System.Reflection;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

using Microsoft.Extensions.DependencyInjection;
using Poly.Compilation;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// Wave 8 Slice 1 proof at the generated SQLite boundary: per-aggregate handlers load exactly the graph
/// their policies/guards/effects read (A1/A2/A3), append-only child inserts bump the aggregate root
/// version once and stale saves map to Conflict (A5), generated runtime/entities contain no ActionScope
/// or process-wide markers (A6/A7), and DbContext storage-port existence checks query the DbSet without
/// a ChangeTracker scan (A8).
/// </summary>
public sealed class HandlerRuntimeIntegrationTests {
    private const string Fixture = """
        domain Simpler
        uses sqlite

        Precondition: public entity {
          blocked: Boolean default(false)
          profile: Profile
        }
        Profile: public entity key(Id) {
          Id: Text unique prefixed("prof_")
          status: Text default("new")
          preconditions: many Precondition
          Ready: policy { none preconditions where blocked == true }
          AddPrecondition: public action (blockedFlag: Boolean) {
            create in preconditions { blocked: blockedFlag }
          }
          Evaluate: public action {
            if (Ready) { assign status to "ready" } else { assign status to "blocked" }
          }
        }

        Contradiction: public entity {
          open: Boolean default(false)
          document: Document
        }
        Document: public entity key(Id) {
          Id: Text unique prefixed("doc_")
          contradictions: many Contradiction
          AddContradiction: public action (openFlag: Boolean) {
            create in contradictions { open: openFlag }
          }
          ProduceAllowed: policy { none contradictions where open == true }
        }

        Entitlement: public entity {
          Closed: Boolean default(false)
          Active: policy { not Closed }
        }
        PeriodWindow: public entity key(Id) {
          Id: Text unique prefixed("pw_")
          entitlement: Entitlement
          recorded: Boolean default(false)
          RecordInWindow: public action require entitlement Active { assign recorded to true }
        }

        AuditLog: public entity key(Id) {
          Id: Text unique prefixed("log_")
          entries: many AuditEntry
          Record: public action (message: Text) { create in entries { Message: message } }
        }
        AuditEntry: public entity {
          Message: Text
        }

        Account: public entity key(Id) {
          Id: Text unique length(1, 40)
          Code: Text unique default("code")
          Rename: public action (code: Text) { assign Code to code }
        }
        """;

    private static readonly Lazy<IReadOnlyDictionary<string, string>> Sources = new(() => {
        var result = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(Fixture, "Simpler.poly");
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        return result.Files.ToDictionary(file => file.FileName, file => file.Source, StringComparer.Ordinal);
    });

    private static object NewHandler(EfModel model, object db, string name) {
        var type = model.Assembly.GetTypes().Single(t => t.Name == name);
        return Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [db], null)!;
    }

    private static async Task<object> InvokeHandler(object handler, string methodName, params object?[] args) {
        var method = handler.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            ?? throw new InvalidOperationException($"No handler method {methodName}.");
        var parameters = method.GetParameters();
        var call = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++) {
            if (i < args.Length)
                call[i] = args[i];
            else if (parameters[i].HasDefaultValue)
                call[i] = parameters[i].DefaultValue;
            else if (parameters[i].ParameterType == typeof(CancellationToken))
                call[i] = CancellationToken.None;
            else
                throw new InvalidOperationException($"Missing argument {parameters[i].Name} for {methodName}.");
        }
        var task = (Task)method.Invoke(handler, call)!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static bool Succeeded(object? result) =>
        result is not null && (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;

    private static object? ResultValue(object result) =>
        result.GetType().GetProperty("Value")!.GetValue(result);

    private static string? FailureKindOf(object result)
    {
        var error = result.GetType().GetProperty("Error")!.GetValue(result);
        return error is null ? null : error.GetType().GetProperty("Kind")!.GetValue(error)?.ToString();
    }

    private static string? Text(object entity, string property) =>
        GeneratedEntity.Property(entity, property) as string;

    private static bool Flag(object entity, string property) =>
        (bool)GeneratedEntity.Property(entity, property)!;

    private static string Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    private static string MethodSource(string source, string signature, string nextSignature) {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        var end = source.IndexOf(nextSignature, start, StringComparison.Ordinal);
        if (start < 0 || end < 0)
            throw new InvalidOperationException($"Could not locate {signature}..{nextSignature}.");
        return source[start..end];
    }

    [Test]
    public async Task A1_ActionReadingPolicyInIfEffect_HandlerLoadsCollectionOnReload() {
        using var model = EfModel.Create(Fixture, "SimplerA1").EnsureSchema();
        var profile = GeneratedEntity.Create(model, "Profile");
        var id = Text(profile, "Id")!;
        model.Db.Add(profile);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "ProfileActions");
            var added = await InvokeHandler(actions, "AddPreconditionAsync", id, true);
            await Assert.That(Succeeded(added)).IsTrue();
            await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Preconditions WHERE blocked = 1")).IsEqualTo("1");
        }

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "ProfileActions");
            var evaluated = await InvokeHandler(actions, "EvaluateAsync", id);
            await Assert.That(Succeeded(evaluated)).IsTrue();
        }

        using var verify = model.NewContext();
        var reloaded = GeneratedEntity.Find(model, verify, "Profile", 1);
        await Assert.That(Text(reloaded, "status")).IsEqualTo("blocked");
        await Assert.That(Sources.Value["SimplerHandlers.cs"]).Contains(
            "_db.Profiles.Where(x => x.Id == id).Select(x => new EvaluateLoad(x, !x.Preconditions.Any(item0 => item0.Blocked))).SingleOrDefaultAsync(ct)");
    }

    [Test]
    public async Task A2_PublicPolicyQuery_LoadsCollectionAndAnswersAfterReload() {
        using var model = EfModel.Create(Fixture, "SimplerA2").EnsureSchema();
        var dirty = GeneratedEntity.Create(model, "Document");
        var clean = GeneratedEntity.Create(model, "Document");
        var dirtyId = Text(dirty, "Id")!;
        var cleanId = Text(clean, "Id")!;
        model.Db.AddRange(dirty, clean);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "DocumentActions");
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddContradictionAsync", dirtyId, true))).IsTrue();
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddContradictionAsync", cleanId, false))).IsTrue();
        }

        using (var context = model.NewContext()) {
            var queries = NewHandler(model, context, "DocumentQueries");
            var dirtyAllowed = await InvokeHandler(queries, "ProduceAllowedAsync", dirtyId);
            var cleanAllowed = await InvokeHandler(queries, "ProduceAllowedAsync", cleanId);
            await Assert.That(Succeeded(dirtyAllowed)).IsTrue();
            await Assert.That(Succeeded(cleanAllowed)).IsTrue();
            await Assert.That((bool)ResultValue(dirtyAllowed)!).IsFalse();
            await Assert.That((bool)ResultValue(cleanAllowed)!).IsTrue();
            var missing = await InvokeHandler(queries, "ProduceAllowedAsync", "doc_missing");
            await Assert.That(Succeeded(missing)).IsFalse();
            await Assert.That(FailureKindOf(missing)).IsEqualTo("MissingTarget");
        }
        var handlers = Sources.Value["SimplerHandlers.cs"];
        var query = MethodSource(handlers, "ProduceAllowedAsync(string id", "\n    }\n}");
        await Assert.That(query).Contains("AsNoTracking()");
        await Assert.That(query).Contains("Select(x => (bool?)");
        await Assert.That(query).Contains("!x.Contradictions.Any(item0 => item0.Open)");
        await Assert.That(query).DoesNotContain(".Include(x => x.Contradictions)");
        await Assert.That(query).Contains("DomainResult<bool>.Failure(DomainFailure.MissingTarget(");
    }

    [Test]
    public async Task A3_ReferenceNavigationGuard_HandlerIncludesNavAndActionSucceeds() {
        using var model = EfModel.Create(Fixture, "SimplerA3").EnsureSchema();
        var entitlement = GeneratedEntity.Create(model, "Entitlement");
        var window = GeneratedEntity.Create(model, "PeriodWindow", ("entitlement", entitlement));
        var id = Text(window, "Id")!;
        model.Db.AddRange(entitlement, window);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "PeriodWindowActions");
            var result = await InvokeHandler(actions, "RecordInWindowAsync", id);
            await Assert.That(Succeeded(result)).IsTrue();
        }
        using var verify = model.NewContext();
        var reloaded = GeneratedEntity.Find(model, verify, "PeriodWindow", 1);
        await Assert.That(Flag(reloaded, "recorded")).IsTrue();
        var handlers = Sources.Value["SimplerHandlers.cs"];
        await Assert.That(handlers).Contains(
            ".Select(x => new RecordInWindowLoad(x, !x.Entitlement.Closed))");
        await Assert.That(handlers).DoesNotContain(".Include(x => x.Entitlement)");
    }

    [Test]
    public async Task A5_AppendOnlyHandler_InsertsChildAndBumpsRootVersionOnce() {
        using var model = EfModel.Create(Fixture, "SimplerA5").EnsureSchema();
        var log = GeneratedEntity.Create(model, "AuditLog");
        var id = Text(log, "Id")!;
        model.Db.Add(log);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "AuditLogActions");
            var result = await InvokeHandler(actions, "RecordAsync", id, "hello");
            await Assert.That(Succeeded(result)).IsTrue();
        }

        await Assert.That(Scalar(model, "SELECT Version FROM AuditLogs")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM AuditEntries")).IsEqualTo("1");
        var handlers = Sources.Value["SimplerHandlers.cs"];
        var record = MethodSource(handlers, "RecordAsync(string id, string message", "\n    }\n}");
        await Assert.That(record).DoesNotContain("BumpVersions");
        await Assert.That(record).DoesNotContain(".Include(x => x.Entries)");
        await Assert.That(record).Contains("HandlerSupport.SaveAsync(");
        await Assert.That(handlers.Split("await db.SaveChangesAsync(").Length - 1).IsEqualTo(0);
        await Assert.That(Sources.Value["Poly.Runtime.cs"].Split("await db.SaveChangesAsync(").Length - 1).IsEqualTo(1);
    }

    [Test]
    public async Task A5_AppendOnlyHandlers_SequentialSavesAdvanceRootVersionOnceEach() {
        using var model = EfModel.Create(Fixture, "SimplerA5Concurrent").EnsureSchema();
        var log = GeneratedEntity.Create(model, "AuditLog");
        var id = Text(log, "Id")!;
        model.Db.Add(log);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using var first = model.NewContext();
        using var second = model.NewContext();
        var firstResult = await InvokeHandler(NewHandler(model, first, "AuditLogActions"), "RecordAsync", id, "one");
        await Assert.That(Succeeded(firstResult)).IsTrue();
        await Assert.That(Scalar(model, "SELECT Version FROM AuditLogs")).IsEqualTo("1");
        var secondResult = await InvokeHandler(NewHandler(model, second, "AuditLogActions"), "RecordAsync", id, "two");
        await Assert.That(Succeeded(secondResult)).IsTrue();
        await Assert.That(Scalar(model, "SELECT Version FROM AuditLogs")).IsEqualTo("2");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM AuditEntries")).IsEqualTo("2");
    }

    private const string CoverageHandlerFixture = """
        domain CoverageHandler
        uses sqlite

        CoverageReport: public entity key(Id) {
          Id: Text unique prefixed("crep_")
          revision: Number range(1, )
          isComplete: Boolean default(false)
          problems: many CoverageProblem
          entries: many CoverageEntry
          CompleteHasNoProblems: policy { not isComplete or count problems == 0 }
          CompleteHasNoUnaccounted: policy { not isComplete or count entries where state == "Unmapped" == 0 }
          MarkComplete: public action require CompleteHasNoUnaccounted { assign isComplete to true }
          AddProblem: public action (kind: Text) -> CoverageProblem {
            create in problems { kind: kind }
          }
        }

        CoverageProblem: public entity key(Id) {
          Id: Text unique prefixed("cprob_")
          kind: Text
          report: CoverageReport
        }

        CoverageEntry: public entity key(Id) {
          Id: Text unique prefixed("cent_")
          state: Text default("Mapped")
          report: CoverageReport
        }
        """;

    private sealed class RunOnSave(Func<Task> action) : SaveChangesInterceptor {
        private bool _ran;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) {
            if (!_ran) {
                _ran = true;
                await action();
            }
            return result;
        }
    }

    [Test]
    public async Task CoverageHandler_AddProblemAsync_BumpsRootVersionFromZeroToOne() {
        using var model = EfModel.Create(CoverageHandlerFixture, "CoverageHandlerAdd").EnsureSchema();
        var report = GeneratedEntity.Create(model, "CoverageReport", ("revision", 1L));
        var id = Text(report, "Id")!;
        model.Db.Add(report);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        await Assert.That(Scalar(model, "SELECT Version FROM CoverageReports")).IsEqualTo("0");

        using (var context = model.NewContext()) {
            var result = await InvokeHandler(NewHandler(model, context, "CoverageReportActions"), "AddProblemAsync", id, "MissingFile");
            await Assert.That(Succeeded(result)).IsTrue();
        }
        await Assert.That(Scalar(model, "SELECT Version FROM CoverageReports")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM CoverageProblems")).IsEqualTo("1");
    }

    [Test]
    public async Task CoverageHandler_StaleMarkCompleteAsync_ReturnsConflictAndCompleteHasNoProblemsHolds() {
        using var model = EfModel.Create(CoverageHandlerFixture, "CoverageHandlerRace").EnsureSchema();
        var report = GeneratedEntity.Create(model, "CoverageReport", ("revision", 1L));
        var id = Text(report, "Id")!;
        model.Db.Add(report);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using var writer = model.NewContext();
        var interceptor = new RunOnSave(async () => {
            var result = await InvokeHandler(NewHandler(model, writer, "CoverageReportActions"), "AddProblemAsync", id, "MissingFile");
            if (!Succeeded(result))
                throw new InvalidOperationException($"AddProblemAsync failed: {FailureKindOf(result)}");
        });
        using var reviewer = NewContextWithInterceptor(model, interceptor);
        var reviewerResult = await InvokeHandler(NewHandler(model, reviewer, "CoverageReportActions"), "MarkCompleteAsync", id);
        await Assert.That(Succeeded(reviewerResult)).IsFalse();
        await Assert.That(FailureKindOf(reviewerResult)).IsEqualTo("Conflict");
        await Assert.That(Scalar(model, "SELECT Version FROM CoverageReports")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM CoverageProblems")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT isComplete FROM CoverageReports")).IsEqualTo("0");
        await Assert.That(Scalar(model,
            "SELECT CASE WHEN isComplete = 1 AND (SELECT COUNT(*) FROM CoverageProblems) > 0 THEN 0 ELSE 1 END FROM CoverageReports"))
            .IsEqualTo("1");
    }

    [Test]
    public async Task A6_A7_GeneratedSources_HaveNoActionScopeSnapshotsOrProcessWideMarkers() {
        var all = string.Join("\n", Sources.Value.Values);
        foreach (var forbidden in new[] {
            "ActionScope", "IActionScoped", "ConditionalWeakTable", "RequiredCollection", "PendingTouched",
            "FrameState", "__Snapshot", "__Restore", "SnapshotState", "Savepoint", "__CreateWithState",
            "CaptureActionState", "RestoreActionState", "ActionState", "__succeeded",
        })
            await Assert.That(all).DoesNotContain(forbidden);

        var context = Sources.Value["SimplerDbContext.cs"];
        await Assert.That(context).DoesNotContain("_reservedKeys");
        await Assert.That(context).DoesNotContain("AutoInclude");
        await Assert.That(context).DoesNotContain("OnConfiguring");
        var entities = Sources.Value["AuditLog.cs"];
        await Assert.That(entities).DoesNotContain("ActionScope");
        await Assert.That(entities).DoesNotContain("__Snapshot");
    }

    [Test]
    public async Task A8_StoragePortExists_UsesDbSetAnyWithoutChangeTrackerScan() {
        using var model = EfModel.Create(Fixture, "SimplerA8").EnsureSchema();
        var account = GeneratedEntity.Create(model, "Account", ("id", "acct_1"));
        model.Db.Add(account);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var exists = model.Db.GetType().GetMethod("Exists")!;
        await Assert.That((bool)exists.Invoke(model.Db, ["Simpler.Account", "Id", "acct_1"])!).IsTrue();
        await Assert.That((bool)exists.Invoke(model.Db, ["Simpler.Account", "Id", "acct_missing"])!).IsFalse();

        var context = Sources.Value["SimplerDbContext.cs"];
        var method = MethodSource(context, "public bool Exists(", "\n    }\n}");
        await Assert.That(method).Contains("this.Accounts.Any(e => e.Id == value)");
        await Assert.That(method).DoesNotContain("ChangeTracker");
        await Assert.That(method).DoesNotContain(".Entries(");
        await Assert.That(method).DoesNotContain("_reservedKeys");
        await Assert.That(Sources.Value["AuditEntry.cs"]).DoesNotContain("ActionScope");
    }
    private const string SubscriptionFixture = """
        domain Scratch
        uses sqlite

        Owner: public entity key(Id) {
          Id: Text unique prefixed("own_")
          Done: Number default(0)
          items: many Item via owner
          Add: public action { create in items { } }
          when items Finished { assign Done to Done + 1 }
        }
        Item: public entity key(Id) {
          Id: Text unique prefixed("itm_")
          owner: Owner
          Open: stage { Finish: public action { transition to Finished } }
          Finished: stage { }
        }
        """;

    [Test]
    public async Task ChildStageTransition_LoadsSubscriberBackReferenceAndPersistsParentMutation() {
        using var model = EfModel.Create(SubscriptionFixture, "ScratchSubscription").EnsureSchema();
        var owner = GeneratedEntity.Create(model, "Owner");
        var ownerId = (string)GeneratedEntity.Property(owner, "Id")!;
        model.Db.Add(owner);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var added = await InvokeHandler(NewHandler(model, context, "OwnerActions"), "AddAsync", ownerId);
            await Assert.That(Succeeded(added)).IsTrue();
        }
        var itemId = Scalar(model, "SELECT Id FROM Items");

        using (var context = model.NewContext()) {
            var finished = await InvokeHandler(NewHandler(model, context, "ItemActions"), "FinishAsync", itemId);
            await Assert.That(Succeeded(finished)).IsTrue();
        }

        await Assert.That(Scalar(model, "SELECT Done FROM Owners")).IsEqualTo("1");
        var sources = SourcesFor(SubscriptionFixture, "ScratchHandlers.cs");
        var finish = MethodSource(sources, "FinishAsync(string id", "\n    }\n");
        await Assert.That(finish).Contains(".Include(x => x.Owner)");
    }

    [Test]
    public async Task NonUniqueDbUpdateException_IsNotMisclassifiedAsUnique() {
        using var model = EfModel.Create(SubscriptionFixture, "ScratchNonUnique").EnsureSchema();
        var owner = GeneratedEntity.Create(model, "Owner");
        var ownerId = (string)GeneratedEntity.Property(owner, "Id")!;
        model.Db.Add(owner);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        using (var command = model.Connection.CreateCommand()) {
            command.CommandText = "CREATE TRIGGER boom BEFORE INSERT ON Items BEGIN SELECT RAISE(ABORT, 'not a unique violation'); END;";
            command.ExecuteNonQuery();
        }

        Exception? thrown = null;
        object? result = null;
        using (var context = model.NewContext()) {
            try {
                result = await InvokeHandler(NewHandler(model, context, "OwnerActions"), "AddAsync", ownerId);
            }
            catch (Exception ex) {
                thrown = ex;
            }
        }

        await Assert.That(result).IsNull();
        await Assert.That(thrown).IsNotNull();
        await Assert.That(thrown!.GetType().Name).Contains("DbUpdateException");
    }

    private const string PolicyQuantifierFixture = """
        domain QueryPolicy
        uses sqlite

        Borrower: public entity key(Id) {
          Id: Text unique prefixed("bor_")
          loans: many Loan
          HasLate: policy { any loans where Late }
          NoLate: policy { none loans where Late }
          HasOverdue: policy { any loans where overdue == true }
          AddLoan: public action (overdueFlag: Boolean) {
            create in loans { overdue: overdueFlag }
          }
        }

        Loan: public entity key(Id) {
          Id: Text unique prefixed("loan_")
          overdue: Boolean default(false)
          borrower: Borrower
          Late: policy { overdue == true }
        }
        """;

    [Test]
    public async Task QuantifierPolicyReferencingAnotherPolicy_FallsBackToLoadAndEvaluateOnSqlite() {
        using var model = EfModel.Create(PolicyQuantifierFixture, "QueryPolicyQuantifier").EnsureSchema();
        var late = GeneratedEntity.Create(model, "Borrower");
        var clean = GeneratedEntity.Create(model, "Borrower");
        var lateId = Text(late, "Id")!;
        var cleanId = Text(clean, "Id")!;
        model.Db.AddRange(late, clean);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "BorrowerActions");
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddLoanAsync", lateId, true))).IsTrue();
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddLoanAsync", cleanId, false))).IsTrue();
        }

        using (var context = model.NewContext()) {
            var queries = NewHandler(model, context, "BorrowerQueries");
            var lateHas = await InvokeHandler(queries, "HasLateAsync", lateId);
            var lateNone = await InvokeHandler(queries, "NoLateAsync", lateId);
            var cleanHas = await InvokeHandler(queries, "HasLateAsync", cleanId);
            var cleanNone = await InvokeHandler(queries, "NoLateAsync", cleanId);
            var missing = await InvokeHandler(queries, "HasLateAsync", "bor_missing");
            await Assert.That(Succeeded(lateHas)).IsTrue();
            await Assert.That((bool)ResultValue(lateHas)!).IsTrue();
            await Assert.That(Succeeded(lateNone)).IsTrue();
            await Assert.That((bool)ResultValue(lateNone)!).IsFalse();
            await Assert.That(Succeeded(cleanHas)).IsTrue();
            await Assert.That((bool)ResultValue(cleanHas)!).IsFalse();
            await Assert.That(Succeeded(cleanNone)).IsTrue();
            await Assert.That((bool)ResultValue(cleanNone)!).IsTrue();
            await Assert.That(Succeeded(missing)).IsFalse();
            await Assert.That(FailureKindOf(missing)).IsEqualTo("MissingTarget");
        }

        var handlers = SourcesFor(PolicyQuantifierFixture, "QueryPolicyHandlers.cs");
        var hasLate = MethodSource(handlers, "HasLateAsync(string id", "\n    }\n");
        await Assert.That(hasLate).Contains(".AsNoTracking()");
        await Assert.That(hasLate).Contains("Select(x => (bool?)");
        await Assert.That(hasLate).Contains("x.Loans.Any(item0 => item0.Overdue)");
        await Assert.That(hasLate).DoesNotContain(".Include(x => x.Loans)");
        var noLate = MethodSource(handlers, "NoLateAsync(string id", "\n    }\n");
        await Assert.That(noLate).Contains(".AsNoTracking()");
        await Assert.That(noLate).Contains("!x.Loans.Any(item0 => item0.Overdue)");
        await Assert.That(noLate).DoesNotContain(".Include(x => x.Loans)");
        var hasOverdue = MethodSource(handlers, "HasOverdueAsync(string id", "\n    }\n");
        await Assert.That(hasOverdue).Contains(".AsNoTracking()");
        await Assert.That(hasOverdue).Contains("x.Loans.Any(item0 => item0.Overdue)");
        await Assert.That(hasOverdue).DoesNotContain(".Include(x => x.Loans)");
        foreach (var query in new[] { hasLate, noLate, hasOverdue })
            await Assert.That(query).Contains("DomainResult<bool>.Failure(DomainFailure.MissingTarget(");
    }


    private const string ReadPlanFixture = """
        domain ReadPlan
        uses sqlite

        Entitlement: public entity key(Id) {
          Id: Text unique prefixed("ent_")
          Active: Boolean default(true)
        }
        Precondition: public entity {
          blocked: Boolean default(false)
          profile: Profile
        }
        Note: public entity {
          flagged: Boolean default(false)
          profile: Profile
        }
        Profile: public entity key(Id) {
          Id: Text unique prefixed("prof_")
          status: Text default("new")
          touched: Number default(0)
          entitlement: Entitlement
          preconditions: many Precondition
          notes: many Note
          CheckPreconditions: policy { none preconditions where blocked == true }
          CheckNotes: policy { none notes where flagged == true }
          AddPrecondition: public action (flag: Boolean) {
            create in preconditions { blocked: flag }
          }
          AddNote: public action (flag: Boolean) {
            create in notes { flagged: flag }
          }
          Touch: public action require entitlement Active {
            assign touched to touched + 1
          }
          Evaluate: public action require CheckPreconditions {
            if (CheckNotes) {
              invoke Touch
              assign status to "ok"
            } else {
              assign status to "flagged"
            }
          }
        }
        """;

    [Test]
    public async Task PerActionReadPlan_LoadsConditionalPoliciesSplitQueriesAndInvokedActionReference() {
        using var model = EfModel.Create(ReadPlanFixture, "ReadPlanScope").EnsureSchema();
        var entitlement = GeneratedEntity.Create(model, "Entitlement");
        var profile = GeneratedEntity.Create(model, "Profile", ("entitlement", entitlement));
        var cleanId = Text(profile, "Id")!;
        var flaggedEntitlement = GeneratedEntity.Create(model, "Entitlement");
        var flaggedProfile = GeneratedEntity.Create(model, "Profile", ("entitlement", flaggedEntitlement));
        var flaggedId = Text(flaggedProfile, "Id")!;
        var blockedEntitlement = GeneratedEntity.Create(model, "Entitlement");
        var blockedProfile = GeneratedEntity.Create(model, "Profile", ("entitlement", blockedEntitlement));
        var blockedId = Text(blockedProfile, "Id")!;
        model.Db.AddRange(entitlement, profile, flaggedEntitlement, flaggedProfile, blockedEntitlement, blockedProfile);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "ProfileActions");
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddPreconditionAsync", cleanId, false))).IsTrue();
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddNoteAsync", cleanId, false))).IsTrue();
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddPreconditionAsync", flaggedId, false))).IsTrue();
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddNoteAsync", flaggedId, true))).IsTrue();
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddPreconditionAsync", blockedId, true))).IsTrue();
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddNoteAsync", blockedId, true))).IsTrue();
        }
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "ProfileActions");
            await Assert.That(Succeeded(await InvokeHandler(actions, "EvaluateAsync", cleanId))).IsTrue();
        }
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "ProfileActions");
            await Assert.That(Succeeded(await InvokeHandler(actions, "EvaluateAsync", flaggedId))).IsTrue();
        }
        object? blockedResult;
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "ProfileActions");
            blockedResult = await InvokeHandler(actions, "EvaluateAsync", blockedId);
        }

        // Each load is proven by behavior after the reload: a missing Preconditions include would
        // let Evaluate pass its require and mark the blocked profile ok, and a missing Notes
        // include would take the un-flagged branch instead of the recorded flagged branch.
        using (var verify = model.NewContext()) {
            var reloadedClean = GeneratedEntity.Find(model, verify, "Profile", 1);
            var reloadedFlagged = GeneratedEntity.Find(model, verify, "Profile", 2);
            var reloadedBlocked = GeneratedEntity.Find(model, verify, "Profile", 3);
            await Assert.That(Text(reloadedClean, "status")).IsEqualTo("ok");
            await Assert.That(Convert.ToInt64(GeneratedEntity.Property(reloadedClean, "touched"))).IsEqualTo(1L);
            await Assert.That(Text(reloadedFlagged, "status")).IsEqualTo("flagged");
            await Assert.That(Convert.ToInt64(GeneratedEntity.Property(reloadedFlagged, "touched"))).IsEqualTo(0L);
            await Assert.That(Text(reloadedBlocked, "status")).IsEqualTo("new");
        }
        await Assert.That(Succeeded(blockedResult)).IsFalse();
        await Assert.That(FailureKindOf(blockedResult!)).IsEqualTo("Policy");

        var handlers = SourcesFor(ReadPlanFixture, "ReadPlanHandlers.cs");
        var evaluate = MethodSource(handlers, "EvaluateAsync(string id", "\n    }\n");
        // The handler loads the graph the body reads once, projects the guard's existence fact beside the root,
        // and lets the entity's facts method evaluate its guards.
        await Assert.That(evaluate).DoesNotContain("GuardState(");
        await Assert.That(evaluate).Contains(".Select(x => new EvaluateLoad(x, !x.Preconditions.Any(item0 => item0.Blocked)))");
        await Assert.That(evaluate).DoesNotContain(".Include(x => x.Preconditions");
        await Assert.That(evaluate).Contains(".Include(x => x.Notes)");
        await Assert.That(evaluate).Contains(".Include(x => x.Entitlement)");
        // Notes is the one collection branch left, so one statement suffices.
        await Assert.That(evaluate).DoesNotContain(".AsSplitQuery()");
        await Assert.That(evaluate).Contains("entity.__EvaluateWithFacts(new ProfileEvaluateFacts(loaded.NoPreconditionsBlocked))");
        await Assert.That(evaluate).DoesNotContain(".Include(x => x.Profiles)");
    }

    private const string UniqueRaceFixture = """
        domain Race
        uses sqlite

        Tag: public entity key(Id) {
          Id: Text unique prefixed("tag_")
          Code: Text unique length(1, 20)
        }
        """;

    private sealed class InsertCompetingRowOnSave(string sql) : SaveChangesInterceptor {
        private bool _inserted;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) {
            if (!_inserted) {
                _inserted = true;
                var connection = eventData.Context!.Database.GetDbConnection();
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            return result;
        }
    }

    private static DbContext NewContextWithInterceptor(EfModel model, IInterceptor interceptor) {
        var contextType = model.Db.GetType();
        var builderType = typeof(DbContextOptionsBuilder<>).MakeGenericType(contextType);
        var builder = (DbContextOptionsBuilder)Activator.CreateInstance(builderType)!;
        builder.UseSqlite(model.Connection);
        builder.AddInterceptors(interceptor);
        return (DbContext)Activator.CreateInstance(contextType, builder.Options)!;
    }

    [Test]
    public async Task UniqueConstraintRace_DbIndexFailureAfterPreCheck_MapsToDomainFailureUnique() {
        using var model = EfModel.Create(UniqueRaceFixture, "UniqueRace").EnsureSchema();
        var interceptor = new InsertCompetingRowOnSave(
            "INSERT INTO Tags (Id, code, Version) VALUES ('tag_other', 'dup', 0)");
        using (var context = NewContextWithInterceptor(model, interceptor)) {
            var actions = NewHandler(model, context, "TagActions");
            var raced = await InvokeHandler(actions, "CreateAsync", "dup");
            await Assert.That(Succeeded(raced)).IsFalse();
            await Assert.That(FailureKindOf(raced)).IsEqualTo("Unique");
            var error = raced.GetType().GetProperty("Error")!.GetValue(raced)!;
            await Assert.That(error.GetType().GetProperty("ElementPath")!.GetValue(error)).IsEqualTo("Tag.Code");
            // #1627: the failed insert must not remain an Added pending entry in this context.
            await Assert.That(context.ChangeTracker.HasChanges()).IsFalse();
            await Assert.That(context.ChangeTracker.Entries().Any()).IsFalse();
            await Assert.That(await context.SaveChangesAsync()).IsEqualTo(0);
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Tags WHERE code = 'dup'")).IsEqualTo("1");

        using (var retry = model.NewContext()) {
            var actions = NewHandler(model, retry, "TagActions");
            var created = await InvokeHandler(actions, "CreateAsync", "fresh");
            await Assert.That(Succeeded(created)).IsTrue();
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Tags")).IsEqualTo("2");
    }

    private static string SourcesFor(string poly, string fileName) {
        var result = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(poly, "Fixture.poly");
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        return result.Files.Single(file => file.FileName == fileName).Source;
    }


    private const string OneWaySubscriptionFixture = """
        domain WatchOnce
        uses sqlite

        Owner: public entity key(Id) {
          Id: Text unique prefixed("own_")
          Count: Number default(0)
          tickets: many Ticket
          Add: public action -> Ticket { create in tickets { } }
          when tickets Done { assign Count to Count + 1 }
        }

        Ticket: public entity key(Id) {
          Id: Text unique prefixed("tkt_")
          Open: stage { Close: public action { transition to Done } }
          Done: stage { }
        }
        """;

    [Test]
    public async Task OneWaySubscriptionAction_HandlerRestoresWatcherAndPersistsTransitionReaction() {
        using var model = EfModel.Create(OneWaySubscriptionFixture, "WatchOnce").EnsureSchema();
        var owner = GeneratedEntity.Create(model, "Owner");
        var ownerId = Text(owner, "Id")!;
        model.Db.Add(owner);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var added = await InvokeHandler(NewHandler(model, context, "OwnerActions"), "AddAsync", ownerId);
            await Assert.That(Succeeded(added)).IsTrue();
        }
        var ticketId = Scalar(model, "SELECT Id FROM Tickets");

        using (var context = model.NewContext()) {
            var closed = await InvokeHandler(NewHandler(model, context, "TicketActions"), "CloseAsync", ticketId);
            await Assert.That(Succeeded(closed)).IsTrue();
        }

        await Assert.That(Scalar(model, "SELECT Count FROM Owners")).IsEqualTo("1");
        var handlers = SourcesFor(OneWaySubscriptionFixture, "WatchOnceHandlers.cs");
        var close = MethodSource(handlers, "CloseAsync(string id", "\n    }\n");
        await Assert.That(close).Contains("WatchOnceSubscriberLoader.LoadAsync(_db,");
        await Assert.That(handlers).DoesNotContain(".LoadAsync()");
        await Assert.That(handlers).Contains("InitializeSubscriptions()");
    }

    private sealed class SqliteException(string message) : Exception(message) {
        public int SqliteExtendedErrorCode { get; } = 2067;
    }

    private const string UniqueBoundaryFixture = """
        domain Threads
        uses sqlite

        Tag: public entity key(Id) {
          Id: Text unique prefixed("tag_")
          code: Text unique
          codeName: Text unique
        }
        """;

    [Test]
    public async Task SharedUniqueFailure_MatchesOnlyIdentifierBoundaries() {
        using var model = EfModel.Create(UniqueBoundaryFixture, "UniqueBoundary").EnsureSchema();
        var support = model.Assembly.GetTypes().Single(type => type.Name == "ThreadsHandlerSupport");
        var columns = (string[])support.GetField("UniqueColumns", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        var indexes = (string[]?)support.GetField("UniqueIndexes", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)?.GetValue(null) ?? [];
        var runtimeStorage = model.Assembly.GetTypes().Single(type => type.Name == "PolyRuntimeStorage");
        var uniqueFailure = runtimeStorage.GetMethod("UniqueFailure",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        string? PathFor(string message) {
            var ex = new DbUpdateException("save failed", new SqliteException(message));
            var result = uniqueFailure.Invoke(null, [ex, columns, indexes]);
            return result?.GetType().GetProperty("ElementPath")!.GetValue(result) as string;
        }

        await Assert.That(PathFor("SQLite Error 19: 'UNIQUE constraint failed: Tags.codeName'.")).IsEqualTo("Tag.codeName");
        await Assert.That(PathFor("UNIQUE constraint failed: Tags.code")).IsEqualTo("Tag.code");
        await Assert.That(PathFor("Cannot insert duplicate key row in object 'dbo.Tags' with unique index 'IX_Tags_code'.")).IsEqualTo("Tag.code");
        await Assert.That(PathFor("duplicate key value violates unique constraint \"Tags.code\"")).IsEqualTo("Tag.code");
        await Assert.That(PathFor("duplicate key value violates unique constraint \"Tags\".\"code\"")).IsEqualTo("Tag.code");
        await Assert.That(PathFor("duplicate key value violates unique constraint [Tags].[code]")).IsEqualTo("Tag.code");
        await Assert.That(PathFor("duplicate key value violates unique constraint (Tags.code)")).IsEqualTo("Tag.code");
        await Assert.That(PathFor("duplicate key value violates unique constraint 'UQ_Tags_code'")).IsEqualTo("Tag.code");
        await Assert.That(PathFor("duplicate key value violates unique constraint \"Tags_code_key\"")).IsEqualTo("Tag.code");
        await Assert.That(PathFor("UNIQUE constraint failed: Tags.Code")).IsEqualTo("Tag.code");

        // Prefix collisions must not match the shorter column.
        await Assert.That(PathFor("duplicate key value violates unique constraint \"IX_Tags_codeName\"")).IsEqualTo("Tag.codeName");
        await Assert.That(PathFor("UNIQUE constraint failed: Tags.codeName2")).IsNull();
        await Assert.That(PathFor("UNIQUE constraint failed: Tags.codeMore")).IsNull();
        await Assert.That(PathFor("duplicate key value violates unique constraint \"IX_Tags_codeNameExtra\"")).IsNull();
        await Assert.That(PathFor("UNIQUE constraint failed: Tags2.code")).IsNull();
        await Assert.That(PathFor("duplicate key value violates unique constraint (Tags.codeName)")).IsEqualTo("Tag.codeName");
        await Assert.That(PathFor("duplicate key value violates unique constraint (Tags.codeMore)")).IsNull();
    }

    private const string UniqueMessageFixture = """
        domain Threads
        uses sqlite

        Note: public entity key(Id) {
          Id: Text unique prefixed("note_")
          label: Text unique
        }

        Tag: public entity key(Id) {
          Id: Text unique prefixed("tag_")
          code: Text unique
          codeName: Text unique
        }
        """;

    [Test]
    public async Task SharedUniqueFailure_IgnoresDuplicateKeyValueTextAndMatchesAlternateKeyNames() {
        using var model = EfModel.Create(UniqueMessageFixture, "UniqueMessage").EnsureSchema();
        var support = model.Assembly.GetTypes().Single(type => type.Name == "ThreadsHandlerSupport");
        var columns = (string[])support.GetField("UniqueColumns", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        var indexes = (string[]?)support.GetField("UniqueIndexes", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)?.GetValue(null) ?? [];
        var runtimeStorage = model.Assembly.GetTypes().Single(type => type.Name == "PolyRuntimeStorage");
        var uniqueFailure = runtimeStorage.GetMethod("UniqueFailure",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        string? PathFor(string message) {
            var ex = new DbUpdateException("save failed", new SqliteException(message));
            var result = uniqueFailure.Invoke(null, [ex, columns, indexes]);
            return result?.GetType().GetProperty("ElementPath")!.GetValue(result) as string;
        }

        // A duplicate key value containing another table's or column's token must not
        // steal the match from the identifying index/constraint clause.
        await Assert.That(PathFor(
                "Cannot insert duplicate key row in object 'dbo.Tags' with unique index 'IX_Tags_codeName'. The duplicate key value is (Notes.label)."))
            .IsEqualTo("Tag.codeName");
        await Assert.That(PathFor(
                "Cannot insert duplicate key row in object 'dbo.Tags' with unique index 'IX_Tags_codeName'. The duplicate key value is (Tags.code)."))
            .IsEqualTo("Tag.codeName");
        await Assert.That(PathFor(
                "Violation of UNIQUE KEY constraint 'UQ_Tags_code'. Cannot insert duplicate key in object 'dbo.Tags'. The duplicate key value is (Notes.label)."))
            .IsEqualTo("Tag.code");

        // Alternate-key index names (AK_) identify their column with identifier boundaries.
        await Assert.That(PathFor(
                "Cannot insert duplicate key row in object 'dbo.Tags' with unique index 'AK_Tags_code'."))
            .IsEqualTo("Tag.code");
        await Assert.That(PathFor(
                "Cannot insert duplicate key row in object 'dbo.Tags' with unique index 'AK_Tags_codeName'."))
            .IsEqualTo("Tag.codeName");
        await Assert.That(PathFor(
                "Cannot insert duplicate key row in object 'dbo.Tags' with unique index 'AK_Tags_codeMore'."))
            .IsNull();

        // Realistic SQLite and PostgreSQL messages with an identifying column/constraint.
        await Assert.That(PathFor(
                "Microsoft.Data.Sqlite.SqliteException (0x80004005): SQLite Error 19: 'UNIQUE constraint failed: Tags.codeName'."))
            .IsEqualTo("Tag.codeName");
        await Assert.That(PathFor(
                "duplicate key value violates unique constraint \"IX_Tags_codeName\"\nDETAIL: Key (code)=(Notes.label) already exists."))
            .IsEqualTo("Tag.codeName");
    }

    private const string MintedUniqueFixture = """
        domain Billing
        uses sqlite

        Account: public entity key(Id) {
          Id: Text unique prefixed("acct_")
          Email: Text unique
        }

        Token: public entity key(Id) {
          Id: Uuid unique default(Guid)
          Code: Text unique
        }

        Natural: public entity key(Code) {
          Code: Text
        }
        """;

    [Test]
    public async Task UniqueMetadata_IncludesMintedIdentitiesAndKeepsUserUniqueColumns() {
        using var model = EfModel.Create(MintedUniqueFixture, "MintedUnique").EnsureSchema();
        var support = model.Assembly.GetTypes().Single(type => type.Name == "BillingHandlerSupport");
        var columns = (string[])support.GetField("UniqueColumns",
            BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        await Assert.That(columns.Length % 6).IsEqualTo(0);
        var entries = new List<(string Table, string DbColumn, string Column, string Code)>();
        for (var i = 0; i < columns.Length; i += 6)
            entries.Add((columns[i], columns[i + 1], columns[i + 2], columns[i + 5]));
        await Assert.That(entries).IsEquivalentTo([
            ("Accounts", "id", "Id", "Billing.Account.Id.Unique"),
            ("Accounts", "email", "Email", "Billing.Account.Email.Unique"),
            ("Tokens", "id", "Id", "Billing.Token.Id.Unique"),
            ("Tokens", "code", "Code", "Billing.Token.Code.Unique"),
            ("Naturals", "code", "Code", "Billing.Natural.Code.Unique"),
        ]);

        var minted = (string[])support.GetField("MintedColumns",
            BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        await Assert.That(minted.Length % 6).IsEqualTo(0);
        await Assert.That(minted).IsEquivalentTo([
            "Account", "Accounts", "id", "Id", "acct_", "prefixed",
            "Token", "Tokens", "id", "Id", "", "guid",
        ]);
    }

    private sealed class ChainlessException(string message) : Exception(message);

    [Test]
    public async Task SharedRuntime_ReadIntProperty_CachesMissingPropertyAsNull() {
        using var model = EfModel.Create(UniqueBoundaryFixture, "UniqueBoundary").EnsureSchema();
        var runtimeStorage = model.Assembly.GetTypes().Single(type => type.Name == "PolyRuntimeStorage");
        var readInt = runtimeStorage.GetMethod("ReadIntProperty",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var exceptionType = typeof(ChainlessException);
        await Assert.That(readInt.Invoke(null, [new ChainlessException("x"), exceptionType, "SqliteExtendedErrorCode"]))
            .IsNull();
        await Assert.That(readInt.Invoke(null, [new ChainlessException("x"), exceptionType, "SqliteExtendedErrorCode"]))
            .IsNull();
        var cache = runtimeStorage.GetField("IntProperties",
            BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var containsKey = cache.GetType().GetMethod("ContainsKey", [typeof(string)])!;
        var key = exceptionType.FullName + "|SqliteExtendedErrorCode";
        await Assert.That((bool)containsKey.Invoke(cache, [key])!).IsTrue();
    }

    private interface IOptionalContractProbe;

    private sealed class OptionalContractConsumer(IOptionalContractProbe? dependency = null) {
        public IOptionalContractProbe? Dependency => dependency;
    }

    [Test]
    public async Task AspNetDi_ResolvesOptionalConstructorDefaultToNull() {
        var services = new ServiceCollection();
        services.AddScoped<OptionalContractConsumer>();
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var resolved = scope.ServiceProvider.GetRequiredService<OptionalContractConsumer>();
        await Assert.That(resolved.Dependency).IsNull();
    }

}
