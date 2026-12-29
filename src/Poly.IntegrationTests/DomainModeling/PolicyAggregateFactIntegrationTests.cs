using System.Data.Common;
using System.Reflection;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

using Poly.Compilation;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// An ApplyReview-shaped action whose named requires add collection counts (a fallible policy: the addition is checked)
/// and test a collection for emptiness. The handler projects every aggregate those policies read as a scalar subquery
/// beside the tracked root, an emptiness test as an EXISTS, and an aggregate read in two places once: one SELECT, no
/// child row loaded or tracked. The facts method decides like the entity method over the fully loaded rows, including
/// the typed <c>FailureKind.Arithmetic</c> the policy's checked addition returns on overflow.
/// </summary>
public sealed class PolicyAggregateFactIntegrationTests {
    private const string Fixture = """
        domain Accounting
        uses sqlite

        MappingRow: entity key(Id) {
          Id: Text unique prefixed("row_")
          emitsColumn: Boolean default(false)
          result: ProjectionResult
        }

        ExcludedRow: entity key(Id) {
          Id: Text unique prefixed("exc_")
          factPresent: Boolean default(false)
          result: ProjectionResult
        }

        MappingReview: entity key(Id) {
          Id: Text unique prefixed("rev_")
          proposalKey: Text
          result: ProjectionResult
        }

        ProjectionResult: entity key(Id) {
          Id: Text unique prefixed("proj_")
          success: Boolean default(false)
          catalogColumns: Number default(0)
          adjustment: Number default(0)
          mappingRows: many MappingRow
          excludedRows: many ExcludedRow
          reviews: many MappingReview

          ColumnAccounting: policy {
            not success
            or (count mappingRows where emitsColumn == true) + (count excludedRows where factPresent == true) + adjustment == catalogColumns
          }
          NoSilentRows: policy { count mappingRows where emitsColumn == false == 0 }

          AddMappingRow: action (emitsColumnValue: Boolean) -> MappingRow {
            create in mappingRows { emitsColumn: emitsColumnValue }
          }

          AddExcludedRow: action (presentValue: Boolean) -> ExcludedRow {
            create in excludedRows { factPresent: presentValue }
          }

          ApplyReview: action (proposalKeyText: Text) -> MappingReview
            require success
            require ColumnAccounting
            require NoSilentRows
            require count mappingRows where emitsColumn == false == 0
            require none reviews where proposalKey == proposalKeyText
          {
            create in reviews { proposalKey: proposalKeyText }
          }
        }
        """;

    private static readonly Lazy<string> Handlers = new(() => {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(Fixture, CompileMode.All, DbmsPack.Sqlite);
        if (!result.Success)
            throw new InvalidOperationException(result.Errors is null ? "compile failed" : string.Join("; ", result.Errors));
        return result.Files!.Single(file => file.FileName == "AccountingHandlers.cs").Source;
    });

    private sealed class SelectRecorder : DbCommandInterceptor {
        public List<string> Selects { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) {
            if (command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
                Selects.Add(command.CommandText);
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

    private static async Task<object> InvokeHandler(EfModel model, DbContext context, string methodName, params object?[] args) {
        var type = model.Assembly.GetTypes().Single(t => t.Name == "ProjectionResultActions");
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

    private static async Task<object> Act(EfModel model, string id, string methodName, params object?[] args) {
        using var context = model.NewContext();
        return await InvokeHandler(model, context, methodName, [id, .. args]);
    }

    /// <summary>The handler's result, the SELECTs it ran, and the existing child rows it left tracked.</summary>
    private static async Task<(object Result, IReadOnlyList<string> Selects, int TrackedChildren)> Measure(
        EfModel model, string id, string proposalKey) {
        var recorder = new SelectRecorder();
        using var context = NewContextWith(model, recorder);
        var result = await InvokeHandler(model, context, "ApplyReviewAsync", id, proposalKey);
        var created = Succeeded(result) ? result.GetType().GetProperty("Value")?.GetValue(result) : null;
        var tracked = context.ChangeTracker.Entries()
            .Count(entry => entry.Entity.GetType().Name is "MappingRow" or "ExcludedRow" or "MappingReview"
                && !ReferenceEquals(entry.Entity, created));
        return (result, recorder.Selects, tracked);
    }

    private static bool Succeeded(object result) =>
        (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;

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

    /// <summary>The entity method over every child row, in a context that is thrown away.</summary>
    private static object EntityResultOverFullAggregate(EfModel model, string proposalKey) {
        using var context = model.NewContext();
        var root = GeneratedEntity.LoadWithIncludeChain(model, context, "ProjectionResult",
            "MappingRows", "ExcludedRows", "Reviews");
        return GeneratedEntity.InvokeResult(model, root, "ApplyReview", ("proposalKeyText", proposalKey));
    }

    private static async Task<string> Seed(EfModel model, long catalogColumns, long adjustment,
        bool[] mappingRows, bool[] excludedRows) {
        var root = GeneratedEntity.Create(model, "ProjectionResult",
            ("success", true), ("catalogColumns", catalogColumns), ("adjustment", adjustment));
        model.Db.Add(root);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        var id = (string)GeneratedEntity.Property(root, "Id")!;
        foreach (var emits in mappingRows)
            await Assert.That(Succeeded(await Act(model, id, "AddMappingRowAsync", emits))).IsTrue();
        foreach (var present in excludedRows)
            await Assert.That(Succeeded(await Act(model, id, "AddExcludedRowAsync", present))).IsTrue();
        return id;
    }

    private static string Method(string signature) {
        var source = Handlers.Value;
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        if (start < 0)
            throw new InvalidOperationException($"Could not locate {signature}.");
        var end = source.IndexOf("\n    }\n", start, StringComparison.Ordinal);
        return source[start..(end < 0 ? source.Length : end)];
    }

    private static int Occurrences(string text, string value) {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal); index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    [Test]
    public async Task ApplyReview_PolicyAggregates_AreProjectedIntoTheOneLoad() {
        var applyReview = Method("ApplyReviewAsync(string id");

        await Assert.That(applyReview).Contains(
            "var loaded = await _db.ProjectionResults.Where(x => x.Id == id).Select(x => new ApplyReviewLoad(x, "
            + "x.MappingRows.Count(item0 => item0.EmitsColumn == true), x.ExcludedRows.Count(item0 => item0.FactPresent == true), "
            + "!x.MappingRows.Any(item0 => item0.EmitsColumn == false), !x.Reviews.Any(item0 => ");
        await Assert.That(applyReview).Contains("SingleOrDefaultAsync(ct)");
        await Assert.That(applyReview).DoesNotContain(".Include(");
        await Assert.That(applyReview).DoesNotContain("AsSplitQuery");
        // NoSilentRows and the inline require read the same emptiness test: one EXISTS, no COUNT for it.
        await Assert.That(Occurrences(applyReview, "x.MappingRows.Any(")).IsEqualTo(1);
        await Assert.That(applyReview).DoesNotContain("item0.EmitsColumn == false) ==");
        await Assert.That(applyReview).Contains(
            "var result = entity.__ApplyReviewWithFacts(proposalKeyText, new ProjectionResultApplyReviewFacts("
            + "loaded.MappingRowsEmitsColumnIsTrueCount, loaded.ExcludedRowsFactPresentIsTrueCount, "
            + "loaded.NoMappingRowsEmitsColumnIsFalse, loaded.NoReviewsProposalKeyIsProposalKeyText));");
    }

    [Test]
    public async Task ApplyReview_AccountedRows_SucceedsInOneSelect_TrackingNoChildRow() {
        using var model = EfModel.Create(Fixture, "PolicyFactsSuccess").EnsureSchema();
        var id = await Seed(model, catalogColumns: 3, adjustment: 0, mappingRows: [true, true], excludedRows: [true, false]);

        await Assert.That(Succeeded(EntityResultOverFullAggregate(model, "p1"))).IsTrue();
        var (result, selects, tracked) = await Measure(model, id, "p1");
        await Assert.That(Succeeded(result)).IsTrue();
        await Assert.That(selects.Count).IsEqualTo(1);
        await Assert.That(selects[0]).Contains("EXISTS");
        await Assert.That(tracked).IsEqualTo(0);
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM MappingReviews")).IsEqualTo("1");
    }

    [Test]
    public async Task ApplyReview_UnaccountedRows_IsRefusedByThePolicy_LikeTheEntityMethod() {
        using var model = EfModel.Create(Fixture, "PolicyFactsUnaccounted").EnsureSchema();
        var id = await Seed(model, catalogColumns: 5, adjustment: 0, mappingRows: [true], excludedRows: [true]);

        var expected = FailureShape(EntityResultOverFullAggregate(model, "p1"));
        await Assert.That(expected).IsEqualTo(("Policy", "ProjectionResult.ApplyReview", "ColumnAccounting"));
        var (result, selects, tracked) = await Measure(model, id, "p1");
        await Assert.That(FailureShape(result)).IsEqualTo(expected);
        await Assert.That(selects.Count).IsEqualTo(1);
        await Assert.That(tracked).IsEqualTo(0);
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM MappingReviews")).IsEqualTo("0");
    }

    [Test]
    public async Task ApplyReview_OverflowingAccounting_FailsAsArithmetic_LikeTheEntityMethod() {
        using var model = EfModel.Create(Fixture, "PolicyFactsOverflow").EnsureSchema();
        var id = await Seed(model, catalogColumns: 0, adjustment: long.MaxValue, mappingRows: [true], excludedRows: []);

        // The policy's checked addition overflows: the failure its result method returns, at the guard's path.
        var expected = FailureShape(EntityResultOverFullAggregate(model, "p1"));
        await Assert.That(expected).IsEqualTo(("Arithmetic", "ProjectionResult.ApplyReview", "ColumnAccounting"));
        var (result, selects, tracked) = await Measure(model, id, "p1");
        await Assert.That(FailureShape(result)).IsEqualTo(expected);
        await Assert.That(selects.Count).IsEqualTo(1);
        await Assert.That(tracked).IsEqualTo(0);
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM MappingReviews")).IsEqualTo("0");
    }

    [Test]
    public async Task ApplyReview_SilentRow_IsRefusedByTheEmptinessPolicy_LikeTheEntityMethod() {
        using var model = EfModel.Create(Fixture, "PolicyFactsSilentRow").EnsureSchema();
        var id = await Seed(model, catalogColumns: 1, adjustment: 0, mappingRows: [true, false], excludedRows: []);

        var expected = FailureShape(EntityResultOverFullAggregate(model, "p1"));
        await Assert.That(expected).IsEqualTo(("Policy", "ProjectionResult.ApplyReview", "NoSilentRows"));
        var (result, selects, tracked) = await Measure(model, id, "p1");
        await Assert.That(FailureShape(result)).IsEqualTo(expected);
        await Assert.That(selects.Count).IsEqualTo(1);
        await Assert.That(tracked).IsEqualTo(0);
    }

    [Test]
    public async Task ApplyReview_DuplicateProposal_IsRefusedByTheInlineNone_LikeTheEntityMethod() {
        using var model = EfModel.Create(Fixture, "PolicyFactsDuplicate").EnsureSchema();
        var id = await Seed(model, catalogColumns: 1, adjustment: 0, mappingRows: [true], excludedRows: []);
        await Assert.That(Succeeded(await Act(model, id, "ApplyReviewAsync", "p1"))).IsTrue();

        var expected = FailureShape(EntityResultOverFullAggregate(model, "p1"));
        await Assert.That(expected.Kind).IsEqualTo("Policy");
        var (result, selects, tracked) = await Measure(model, id, "p1");
        await Assert.That(FailureShape(result)).IsEqualTo(expected);
        await Assert.That(selects.Count).IsEqualTo(1);
        await Assert.That(tracked).IsEqualTo(0);
    }
}
