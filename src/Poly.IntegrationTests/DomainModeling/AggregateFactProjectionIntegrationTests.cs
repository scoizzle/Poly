using System.Data.Common;
using System.Reflection;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

using Poly.Compilation;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// The aggregates a transition's destination-stage invariants and a stage invariant re-checked after an assign read
/// (count, sum, none) are projected as scalar subqueries next to the tracked root in the handler's one load, then
/// passed to the entity's facts method: one SELECT, no child row tracked, and the same typed failure as the entity
/// method over the fully loaded aggregate. An action that changes the collection the invariant reads loads that
/// collection and calls the entity method itself.
/// </summary>
public sealed class AggregateFactProjectionIntegrationTests {
    private const string Fixture = """
        domain FactBatch
        uses sqlite

        Item: public entity key(Id) {
          Id: Text unique prefixed("itm_")
          weight: Number default(0)
          batch: Batch
        }

        Batch: public entity key(Id) {
          Id: Text unique prefixed("bat_")
          capacity: Number default(10)
          items: many Item

          HasItems: policy { count items > 0 }
          WithinCapacity: policy { sum items weight <= capacity }
          NoNegativeWeight: policy { none items where weight < 0 }

          Draft: stage {
            AddItem: public action (w: Number) -> Item {
              create in items { weight: w }
            }
            Submit: public action ()
              require any items where weight > 0
            {
              transition to Submitted
            }
          }
          Submitted: stage require HasItems require WithinCapacity require NoNegativeWeight {
            Resize: public action (newCapacity: Number) {
              assign capacity to newCapacity
            }
            AddLate: public action (w: Number) -> Item {
              create in items { weight: w }
            }
          }
        }
        """;

    private static readonly Lazy<string> Handlers = new(() => {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(Fixture, CompileMode.All, DbmsPack.Sqlite);
        if (!result.Success)
            throw new InvalidOperationException(result.Errors is null ? "compile failed" : string.Join("; ", result.Errors));
        return result.Files!.Single(file => file.FileName == "FactBatchHandlers.cs").Source;
    });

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

    private static async Task<object> InvokeHandler(EfModel model, DbContext context, string methodName, params object?[] args) {
        var type = model.Assembly.GetTypes().Single(t => t.Name == "BatchActions");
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

    /// <summary>The handler's result with the SELECTs it ran and the existing child rows it left tracked.</summary>
    private static async Task<(object Result, int Selects, int TrackedItems)> Measure(EfModel model, string id, string methodName,
        params object?[] args) {
        var counter = new SelectCounter();
        using var context = NewContextWith(model, counter);
        var result = await InvokeHandler(model, context, methodName, [id, .. args]);
        var created = Succeeded(result) ? ResultValue(result) : null;
        var tracked = context.ChangeTracker.Entries()
            .Count(entry => entry.Entity.GetType().Name == "Item" && !ReferenceEquals(entry.Entity, created));
        return (result, counter.Selects, tracked);
    }

    private static bool Succeeded(object result) =>
        (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;

    private static object? ResultValue(object result) =>
        result.GetType().GetProperty("Value")?.GetValue(result);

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

    /// <summary>The entity method over the whole aggregate, in a context that is thrown away.</summary>
    private static object EntityResultOverFullAggregate(EfModel model, string actionName, params (string, object?)[] arguments) {
        using var context = model.NewContext();
        var batch = GeneratedEntity.LoadWithInclude(model, context, "Batch", "Items");
        return GeneratedEntity.InvokeResult(model, batch, actionName, arguments);
    }

    private static async Task<string> SeedBatch(EfModel model, params long[] weights) {
        var batch = GeneratedEntity.Create(model, "Batch");
        model.Db.Add(batch);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        var id = (string)GeneratedEntity.Property(batch, "Id")!;
        foreach (var weight in weights)
            await Assert.That(Succeeded(await Act(model, id, "AddItemAsync", weight))).IsTrue();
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

    [Test]
    public async Task Submit_DestinationStageInvariants_AreProjectedIntoTheOneLoad() {
        var submit = Method("SubmitAsync(string id");
        // HasItems (`count items > 0`) only asks for emptiness: an EXISTS, not a COUNT.
        await Assert.That(submit).Contains(".Select(x => new SubmitLoad(x, x.Items.Any(item0 => item0.Weight > 0L), x.Items.Any(), x.Items.Sum(item0 => (long?)item0.Weight) ?? 0L, !x.Items.Any(item0 => item0.Weight < 0L)))");
        await Assert.That(submit).Contains("var result = entity.__SubmitWithFacts(new BatchSubmitFacts(loaded.AnyItemsWeight, loaded.AnyItems, loaded.ItemsWeightSum, loaded.NoItemsWeight));");
        await Assert.That(submit).DoesNotContain(".Count");
        await Assert.That(submit).DoesNotContain(".Include(");

        var resize = Method("ResizeAsync(string id");
        await Assert.That(resize).Contains(".Select(x => new ResizeLoad(x, x.Items.Any(), x.Items.Sum(item0 => (long?)item0.Weight) ?? 0L, !x.Items.Any(item0 => item0.Weight < 0L)))");
        await Assert.That(resize).DoesNotContain(".Include(");
    }

    [Test]
    public async Task AddLate_ChangesTheInvariantsCollection_LoadsItAndCallsTheEntityMethod() {
        var addLate = Method("AddLateAsync(string id");
        await Assert.That(addLate).Contains(".Include(x => x.Items)");
        await Assert.That(addLate).Contains("var result = entity.AddLate(w);");
        await Assert.That(addLate).DoesNotContain("WithFacts");
    }

    [Test]
    public async Task Submit_WithinCapacity_TransitionsInOneSelect_TrackingNoItem() {
        using var model = EfModel.Create(Fixture, "FactBatchSubmit").EnsureSchema();
        var id = await SeedBatch(model, 3, 4);
        var draft = Scalar(model, "SELECT CurrentStage FROM Batches");

        var (result, selects, tracked) = await Measure(model, id, "SubmitAsync");
        await Assert.That(Succeeded(result)).IsTrue();
        await Assert.That(selects).IsEqualTo(1);
        await Assert.That(tracked).IsEqualTo(0);
        await Assert.That(Scalar(model, "SELECT CurrentStage FROM Batches")).IsNotEqualTo(draft);
    }

    [Test]
    public async Task Submit_OverCapacity_IsRefusedByTheDestinationInvariant_LikeTheEntityMethod() {
        using var model = EfModel.Create(Fixture, "FactBatchOverCapacity").EnsureSchema();
        var id = await SeedBatch(model, 6, 6);
        var stageBefore = Scalar(model, "SELECT CurrentStage FROM Batches");

        var expected = FailureShape(EntityResultOverFullAggregate(model, "Submit"));
        await Assert.That(expected.Guard).IsEqualTo("WithinCapacity");
        var (result, selects, tracked) = await Measure(model, id, "SubmitAsync");
        await Assert.That(Succeeded(result)).IsFalse();
        await Assert.That(FailureShape(result)).IsEqualTo(expected);
        await Assert.That(selects).IsEqualTo(1);
        await Assert.That(tracked).IsEqualTo(0);
        await Assert.That(Scalar(model, "SELECT CurrentStage FROM Batches")).IsEqualTo(stageBefore);
    }

    [Test]
    public async Task Submit_WithANegativeWeight_IsRefusedByTheNoneInvariant_LikeTheEntityMethod() {
        using var model = EfModel.Create(Fixture, "FactBatchNegative").EnsureSchema();
        var id = await SeedBatch(model, 5, -1);

        var expected = FailureShape(EntityResultOverFullAggregate(model, "Submit"));
        await Assert.That(expected.Guard).IsEqualTo("NoNegativeWeight");
        var (result, selects, _) = await Measure(model, id, "SubmitAsync");
        await Assert.That(FailureShape(result)).IsEqualTo(expected);
        await Assert.That(selects).IsEqualTo(1);
    }

    [Test]
    public async Task Submit_WithNoPositiveWeight_IsRefusedByTheEntryAny_LikeTheEntityMethod() {
        using var model = EfModel.Create(Fixture, "FactBatchNoPositive").EnsureSchema();
        var id = await SeedBatch(model, 0);

        var expected = FailureShape(EntityResultOverFullAggregate(model, "Submit"));
        await Assert.That(expected.Guard).IsEqualTo("any items where weight > 0");
        var (result, selects, _) = await Measure(model, id, "SubmitAsync");
        await Assert.That(FailureShape(result)).IsEqualTo(expected);
        await Assert.That(selects).IsEqualTo(1);
    }

    [Test]
    public async Task Resize_StageInvariantAfterTheAssign_ComparesTheProjectedSumWithTheNewCapacity() {
        using var model = EfModel.Create(Fixture, "FactBatchResize").EnsureSchema();
        var id = await SeedBatch(model, 3, 4);
        await Assert.That(Succeeded(await Act(model, id, "SubmitAsync"))).IsTrue();

        var expected = FailureShape(EntityResultOverFullAggregate(model, "Resize", ("newCapacity", 5L)));
        await Assert.That(expected.Guard).IsEqualTo("WithinCapacity");
        var (refused, refusedSelects, refusedTracked) = await Measure(model, id, "ResizeAsync", 5L);
        await Assert.That(FailureShape(refused)).IsEqualTo(expected);
        await Assert.That(refusedSelects).IsEqualTo(1);
        await Assert.That(refusedTracked).IsEqualTo(0);
        await Assert.That(Scalar(model, "SELECT capacity FROM Batches")).IsEqualTo("10");

        var (resized, selects, tracked) = await Measure(model, id, "ResizeAsync", 7L);
        await Assert.That(Succeeded(resized)).IsTrue();
        await Assert.That(selects).IsEqualTo(1);
        await Assert.That(tracked).IsEqualTo(0);
        await Assert.That(Scalar(model, "SELECT capacity FROM Batches")).IsEqualTo("7");
    }

    [Test]
    public async Task AddLate_StageInvariantOverTheChangedCollection_DecidesLikeTheEntityMethod() {
        using var model = EfModel.Create(Fixture, "FactBatchAddLate").EnsureSchema();
        var id = await SeedBatch(model, 3, 4);
        await Assert.That(Succeeded(await Act(model, id, "SubmitAsync"))).IsTrue();

        var expected = FailureShape(EntityResultOverFullAggregate(model, "AddLate", ("w", 5L)));
        await Assert.That(expected.Guard).IsEqualTo("WithinCapacity");
        var refused = await Act(model, id, "AddLateAsync", 5L);
        await Assert.That(FailureShape(refused)).IsEqualTo(expected);
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Items")).IsEqualTo("2");

        await Assert.That(Succeeded(await Act(model, id, "AddLateAsync", 3L))).IsTrue();
        await Assert.That(Scalar(model, "SELECT SUM(weight) FROM Items")).IsEqualTo("10");
    }
}
