using System.Data.Common;
using System.Reflection;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// The generated action handler loads only what the entity method will evaluate, in one SQL
/// statement: a collection policy an earlier require makes vacuous loads nothing; an existence,
/// count or sum check is a scalar subquery projected next to the tracked root, so no child row is
/// loaded or tracked for it; an effect condition over a relationship the action does not change is
/// projected like a guard. The entity's facts method stays the single guard evaluator, so a rejected
/// guard returns the same typed failure as the entity method over the fully loaded aggregate, and the
/// root stays tracked for its optimistic-concurrency save.
/// </summary>
public sealed class GuardLoadPruningIntegrationTests {
    private const string Fixture = """
        domain GuardLoad
        uses sqlite

        Problem: public entity key(Id) {
          Id: Text unique prefixed("prob_")
          detail: Text default("")
          report: Report
        }

        Row: public entity key(Id) {
          Id: Text unique prefixed("row_")
          sliceName: Text default("")
          ready: Boolean default(false)
          report: Report
        }

        Review: public entity key(Id) {
          Id: Text unique prefixed("rev_")
          proposalKey: Text default("")
          report: Report
        }

        Slice: public entity key(Id) {
          Id: Text unique prefixed("slc_")
          name: Text default("")
          mayMove: Boolean default(false)
          report: Report
        }

        Report: public entity key(Id) {
          Id: Text unique prefixed("rep_")
          isComplete: Boolean default(false)
          readyRows: Number default(0)
          problems: many Problem
          rows: many Row
          reviews: many Review
          slices: many Slice

          CompleteHasNoProblems: policy { not isComplete or count problems == 0 }
          RowAccounting: policy { not isComplete or count rows where ready == true == readyRows }

          AddRow: public action (sliceText: Text, readyValue: Boolean) -> Row
            require not isComplete
            require RowAccounting
            require CompleteHasNoProblems
            require Length(sliceText) > 0
          {
            create in rows {
              sliceName: sliceText
              ready: readyValue
            }
          }

          CountReady: public action (readyCount: Number)
            require readyCount >= 0
            require RowAccounting
          {
            assign readyRows to readyCount
          }

          SyncReadyRows: public action ()
            require count rows == readyRows
          {
            assign readyRows to 0
          }

          AddProblem: public action (detailText: Text) -> Problem
            require not isComplete
          {
            create in problems {
              detail: detailText
            }
          }

          MarkComplete: public action ()
            require not isComplete
            require count problems == 0
            require CompleteHasNoProblems
          {
            assign isComplete to true
          }

          ApplyReview: public action (keyText: Text) -> Review
            require isComplete
            require Length(keyText) > 0
            require none reviews where proposalKey == keyText
          {
            create in reviews {
              proposalKey: keyText
            }
          }

          EvaluateSlice: public action (sliceText: Text) -> Slice
            require Length(sliceText) > 0
            require none slices where name == sliceText
            require count rows where sliceName == sliceText > 0
          {
            if (count problems > 0) {
              create in slices {
                name: sliceText
                mayMove: false
              }
            } else if (count rows where sliceName == sliceText and ready == false > 0) {
              create in slices {
                name: sliceText
                mayMove: false
              }
            } else {
              create in slices {
                name: sliceText
                mayMove: true
              }
            }
          }
        }
        """;

    private sealed class CommandRecorder : DbCommandInterceptor {
        public List<string> Commands { get; } = [];

        public int Selects => Commands.Count(text => text.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default) {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
            CancellationToken cancellationToken = default) {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class RunSqlOnSave(string sql) : SaveChangesInterceptor {
        private bool _ran;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) {
            if (!_ran) {
                _ran = true;
                await using var command = eventData.Context!.Database.GetDbConnection().CreateCommand();
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            return result;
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

    private static object NewHandler(EfModel model, object db, string name) {
        var type = model.Assembly.GetTypes().Single(t => t.Name == name);
        return Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [db], null)!;
    }

    private static async Task<object> InvokeHandler(object handler, string methodName, params object?[] args) {
        var method = handler.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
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

    private static bool Succeeded(object result) =>
        (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;

    private static object? ResultValue(object result) =>
        result.GetType().GetProperty("Value")!.GetValue(result);

    /// <summary>The typed facts of a failure: kind, element path and guard.</summary>
    private static (string? Kind, string? ElementPath, string? Guard) FailureShape(object result) {
        var error = result.GetType().GetProperty("Error")!.GetValue(result);
        if (error is null)
            return (null, null, null);
        var type = error.GetType();
        return (type.GetProperty("Kind")!.GetValue(error)?.ToString(),
            type.GetProperty("ElementPath")!.GetValue(error) as string,
            type.GetProperty("Guard")!.GetValue(error) as string);
    }

    private static string Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    private static int TrackedChildren(DbContext context) =>
        context.ChangeTracker.Entries().Count(entry => entry.Entity.GetType().Name != "Report");

    /// <summary>Tracked child rows other than the one the action created.</summary>
    private static int TrackedExistingChildren(DbContext context, object? created) =>
        context.ChangeTracker.Entries().Count(entry =>
            entry.Entity.GetType().Name != "Report" && !ReferenceEquals(entry.Entity, created));

    private static async Task<string> SeedReport(EfModel model) {
        var report = GeneratedEntity.Create(model, "Report");
        model.Db.Add(report);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        return (string)GeneratedEntity.Property(report, "Id")!;
    }

    private static async Task<object> Act(EfModel model, string id, string handlerMethod, params object?[] args) {
        using var context = model.NewContext();
        var actions = NewHandler(model, context, "ReportActions");
        return await InvokeHandler(actions, handlerMethod, [id, .. args]);
    }

    /// <summary>The entity method over the whole aggregate: the shape a handler failure must keep.</summary>
    private static object EntityResultOverFullAggregate(EfModel model, string actionName, params (string, object?)[] arguments) {
        using var context = model.NewContext();
        var report = GeneratedEntity.LoadWithIncludeChain(model, context, "Report", "Problems");
        foreach (var navigation in new[] { "Rows", "Reviews", "Slices" })
            context.Entry(report).Collection(navigation).Load();
        return GeneratedEntity.InvokeResult(model, report, actionName, arguments);
    }

    [Test]
    public async Task MarkComplete_LoadsRootInOneSelect_TracksNoChild_AndSavesWithConcurrencyToken() {
        using var model = EfModel.Create(Fixture, "GuardLoadMarkComplete").EnsureSchema();
        var id = await SeedReport(model);
        var versionBefore = Scalar(model, $"SELECT Version FROM Reports WHERE id = '{id}'");

        var recorder = new CommandRecorder();
        using (var context = NewContextWith(model, recorder)) {
            var actions = NewHandler(model, context, "ReportActions");
            var result = await InvokeHandler(actions, "MarkCompleteAsync", id);
            await Assert.That(Succeeded(result)).IsTrue();
            await Assert.That(TrackedChildren(context)).IsEqualTo(0);
        }
        await Assert.That(recorder.Selects).IsEqualTo(1);
        var update = recorder.Commands.Single(text => text.Contains("UPDATE", StringComparison.Ordinal));
        await Assert.That(update).Contains("\"Version\"");
        await Assert.That(Scalar(model, $"SELECT IsComplete FROM Reports WHERE id = '{id}'")).IsEqualTo("1");
        await Assert.That(Scalar(model, $"SELECT Version FROM Reports WHERE id = '{id}'")).IsNotEqualTo(versionBefore);
    }

    [Test]
    public async Task MarkComplete_RacedRootSave_IsConflict() {
        using var model = EfModel.Create(Fixture, "GuardLoadMarkCompleteRace").EnsureSchema();
        var id = await SeedReport(model);

        var race = new RunSqlOnSave($"UPDATE Reports SET Version = Version + 1 WHERE id = '{id}'");
        using var context = NewContextWith(model, race);
        var actions = NewHandler(model, context, "ReportActions");
        var result = await InvokeHandler(actions, "MarkCompleteAsync", id);
        await Assert.That(Succeeded(result)).IsFalse();
        await Assert.That(FailureShape(result).Kind).IsEqualTo("Conflict");
        await Assert.That(Scalar(model, $"SELECT IsComplete FROM Reports WHERE id = '{id}'")).IsEqualTo("0");
    }

    [Test]
    public async Task MarkComplete_WithAProblem_ReturnsTheEntityGuardFailure_InOneSelect() {
        using var model = EfModel.Create(Fixture, "GuardLoadMarkCompleteRejected").EnsureSchema();
        var id = await SeedReport(model);
        await Assert.That(Succeeded(await Act(model, id, "AddProblemAsync", "p1"))).IsTrue();
        await Assert.That(Succeeded(await Act(model, id, "AddProblemAsync", "p2"))).IsTrue();

        var expected = FailureShape(EntityResultOverFullAggregate(model, "MarkComplete"));
        await Assert.That(expected.Kind).IsEqualTo("Policy");

        var recorder = new CommandRecorder();
        using (var context = NewContextWith(model, recorder)) {
            var actions = NewHandler(model, context, "ReportActions");
            var result = await InvokeHandler(actions, "MarkCompleteAsync", id);
            await Assert.That(Succeeded(result)).IsFalse();
            await Assert.That(FailureShape(result)).IsEqualTo(expected);
            // The failing count check is a projected scalar: no problem row is loaded or tracked.
            await Assert.That(TrackedChildren(context)).IsEqualTo(0);
        }
        await Assert.That(recorder.Selects).IsEqualTo(1);
        await Assert.That(Scalar(model, $"SELECT IsComplete FROM Reports WHERE id = '{id}'")).IsEqualTo("0");
    }

    [Test]
    public async Task AddRow_VacuousAccountingPolicies_LoadOnlyTheRoot_AndScaleLinearly() {
        using var model = EfModel.Create(Fixture, "GuardLoadAddRow").EnsureSchema();
        var id = await SeedReport(model);
        await Assert.That(Succeeded(await Act(model, id, "AddProblemAsync", "p1"))).IsTrue();

        const int rows = 2000;
        var recorder = new CommandRecorder();
        for (var i = 0; i < rows; i++) {
            recorder.Commands.Clear();
            using var context = NewContextWith(model, recorder);
            var actions = NewHandler(model, context, "ReportActions");
            var result = await InvokeHandler(actions, "AddRowAsync", id, "s" + (i % 7), i % 2 == 0);
            if (!Succeeded(result))
                throw new InvalidOperationException($"AddRow {i} failed: {FailureShape(result)}");
            // Every add reads one root row and no existing child, however many rows exist.
            var existing = TrackedExistingChildren(context, ResultValue(result));
            if (recorder.Selects != 1 || existing != 0)
                throw new InvalidOperationException(
                    $"AddRow {i}: {recorder.Selects} SELECT(s), {existing} existing child row(s) tracked.");
        }
        await Assert.That(Scalar(model, $"SELECT COUNT(*) FROM Rows r JOIN Reports p ON r.ReportPolyId = p.PolyId WHERE p.id = '{id}'")).IsEqualTo(rows.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Test]
    public async Task AddRow_OnACompleteReport_FailsOnNotIsComplete_LikeTheEntityMethod() {
        using var model = EfModel.Create(Fixture, "GuardLoadAddRowRejected").EnsureSchema();
        var id = await SeedReport(model);
        await Assert.That(Succeeded(await Act(model, id, "MarkCompleteAsync"))).IsTrue();

        var expected = FailureShape(EntityResultOverFullAggregate(model, "AddRow", ("sliceText", "s"), ("readyValue", true)));
        var result = await Act(model, id, "AddRowAsync", "s", true);
        await Assert.That(Succeeded(result)).IsFalse();
        await Assert.That(FailureShape(result)).IsEqualTo(expected);
        await Assert.That(expected.Guard).IsEqualTo("not isComplete");
    }

    [Test]
    public async Task CountReady_RealAccountingPolicy_IsStillChecked() {
        using var model = EfModel.Create(Fixture, "GuardLoadCountReady").EnsureSchema();
        var id = await SeedReport(model);
        await Assert.That(Succeeded(await Act(model, id, "AddRowAsync", "s", true))).IsTrue();
        await Assert.That(Succeeded(await Act(model, id, "AddRowAsync", "s", true))).IsTrue();
        await Assert.That(Succeeded(await Act(model, id, "CountReadyAsync", 2L))).IsTrue();
        await Assert.That(Succeeded(await Act(model, id, "MarkCompleteAsync"))).IsTrue();

        // isComplete is true, so RowAccounting compares the ready-row count with readyRows: a projected count.
        var recorder = new CommandRecorder();
        using (var context = NewContextWith(model, recorder)) {
            var actions = NewHandler(model, context, "ReportActions");
            await Assert.That(Succeeded(await InvokeHandler(actions, "CountReadyAsync", id, 2L))).IsTrue();
            await Assert.That(TrackedChildren(context)).IsEqualTo(0);
        }
        await Assert.That(recorder.Selects).IsEqualTo(1);
        await Assert.That(Succeeded(await Act(model, id, "CountReadyAsync", 1L))).IsTrue();
        var expected = FailureShape(EntityResultOverFullAggregate(model, "CountReady", ("readyCount", 1L)));
        var rejected = await Act(model, id, "CountReadyAsync", 1L);
        await Assert.That(Succeeded(rejected)).IsFalse();
        await Assert.That(FailureShape(rejected)).IsEqualTo(expected);
        await Assert.That(expected.Guard).IsEqualTo("RowAccounting");
    }

    [Test]
    public async Task CountComparedWithARootProperty_ProjectsTheCount_AndDecidesLikeTheEntityMethod() {
        using var model = EfModel.Create(Fixture, "GuardLoadRootBound").EnsureSchema();
        var id = await SeedReport(model);
        await Assert.That(Succeeded(await Act(model, id, "SyncReadyRowsAsync"))).IsTrue();
        await Assert.That(Succeeded(await Act(model, id, "AddRowAsync", "s", true))).IsTrue();

        var expected = FailureShape(EntityResultOverFullAggregate(model, "SyncReadyRows"));
        var recorder = new CommandRecorder();
        using (var context = NewContextWith(model, recorder)) {
            var actions = NewHandler(model, context, "ReportActions");
            var rejected = await InvokeHandler(actions, "SyncReadyRowsAsync", id);
            await Assert.That(Succeeded(rejected)).IsFalse();
            await Assert.That(FailureShape(rejected)).IsEqualTo(expected);
            await Assert.That(TrackedChildren(context)).IsEqualTo(0);
        }
        await Assert.That(recorder.Selects).IsEqualTo(1);
        await Assert.That(expected.Kind).IsEqualTo("Policy");
    }

    [Test]
    public async Task ApplyReview_ExistenceCheck_IsOneSelect_WithNoTrackedReview() {
        using var model = EfModel.Create(Fixture, "GuardLoadApplyReview").EnsureSchema();
        var id = await SeedReport(model);
        await Assert.That(Succeeded(await Act(model, id, "MarkCompleteAsync"))).IsTrue();
        for (var i = 0; i < 25; i++)
            await Assert.That(Succeeded(await Act(model, id, "ApplyReviewAsync", "k" + i))).IsTrue();

        var recorder = new CommandRecorder();
        using (var context = NewContextWith(model, recorder)) {
            var actions = NewHandler(model, context, "ReportActions");
            var result = await InvokeHandler(actions, "ApplyReviewAsync", id, "fresh");
            await Assert.That(Succeeded(result)).IsTrue();
            await Assert.That(TrackedExistingChildren(context, ResultValue(result))).IsEqualTo(0);
        }
        await Assert.That(recorder.Selects).IsEqualTo(1);

        var expected = FailureShape(EntityResultOverFullAggregate(model, "ApplyReview", ("keyText", "k3")));
        var duplicate = await Act(model, id, "ApplyReviewAsync", "k3");
        await Assert.That(Succeeded(duplicate)).IsFalse();
        await Assert.That(FailureShape(duplicate)).IsEqualTo(expected);
        await Assert.That(expected.Kind).IsEqualTo("Policy");
    }

    [Test]
    public async Task EvaluateSlice_GuardAndBranchCounts_AreOneSelect_AndDecideLikeTheEntityMethod() {
        using var model = EfModel.Create(Fixture, "GuardLoadEvaluateSlice").EnsureSchema();
        var id = await SeedReport(model);
        foreach (var (slice, ready) in new[] { ("ok", true), ("ok", true), ("wait", true), ("wait", false), ("other", false) })
            await Assert.That(Succeeded(await Act(model, id, "AddRowAsync", slice, ready))).IsTrue();

        async Task<(bool MayMove, int Selects, int TrackedProblems, int TrackedSlices, int TrackedRows)> Evaluate(string slice) {
            var recorder = new CommandRecorder();
            using var context = NewContextWith(model, recorder);
            var actions = NewHandler(model, context, "ReportActions");
            var result = await InvokeHandler(actions, "EvaluateSliceAsync", id, slice);
            if (!Succeeded(result))
                throw new InvalidOperationException($"EvaluateSlice {slice} failed: {FailureShape(result)}");
            var created = ResultValue(result)!;
            var existing = context.ChangeTracker.Entries().Where(entry => !ReferenceEquals(entry.Entity, created)).ToList();
            return ((bool)GeneratedEntity.Property(created, "MayMove")!,
                recorder.Selects,
                existing.Count(entry => entry.Entity.GetType().Name == "Problem"),
                existing.Count(entry => entry.Entity.GetType().Name == "Slice"),
                existing.Count(entry => entry.Entity.GetType().Name == "Row"));
        }

        // Every guard and branch count is a projected scalar: no existing child row is loaded or tracked.
        var ok = await Evaluate("ok");
        await Assert.That(ok.MayMove).IsTrue();
        await Assert.That(ok.Selects).IsEqualTo(1);
        await Assert.That(ok.TrackedProblems).IsEqualTo(0);
        await Assert.That(ok.TrackedSlices).IsEqualTo(0);
        await Assert.That(ok.TrackedRows).IsEqualTo(0);

        var wait = await Evaluate("wait");
        await Assert.That(wait.MayMove).IsFalse();
        await Assert.That(wait.Selects).IsEqualTo(1);
        await Assert.That(wait.TrackedRows).IsEqualTo(0);

        await Assert.That(Succeeded(await Act(model, id, "AddProblemAsync", "p1"))).IsTrue();
        await Assert.That(Succeeded(await Act(model, id, "AddProblemAsync", "p2"))).IsTrue();
        var blocked = await Evaluate("other");
        await Assert.That(blocked.MayMove).IsFalse();
        await Assert.That(blocked.Selects).IsEqualTo(1);
        await Assert.That(blocked.TrackedProblems).IsEqualTo(0);
        await Assert.That(blocked.TrackedRows).IsEqualTo(0);
        await Assert.That(Scalar(model, "SELECT group_concat(name || ':' || mayMove, ',') FROM (SELECT name, mayMove FROM Slices ORDER BY name)"))
            .IsEqualTo("ok:1,other:0,wait:0");

        var expectedDuplicate = FailureShape(EntityResultOverFullAggregate(model, "EvaluateSlice", ("sliceText", "ok")));
        var duplicate = await Act(model, id, "EvaluateSliceAsync", "ok");
        await Assert.That(FailureShape(duplicate)).IsEqualTo(expectedDuplicate);
        await Assert.That(expectedDuplicate.Kind).IsEqualTo("Policy");

        var expectedEmpty = FailureShape(EntityResultOverFullAggregate(model, "EvaluateSlice", ("sliceText", "none")));
        var empty = await Act(model, id, "EvaluateSliceAsync", "none");
        await Assert.That(FailureShape(empty)).IsEqualTo(expectedEmpty);
        await Assert.That(expectedEmpty.Kind).IsEqualTo("Policy");
    }
}
