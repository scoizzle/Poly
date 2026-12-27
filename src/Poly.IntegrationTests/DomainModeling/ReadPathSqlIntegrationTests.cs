using System.Data.Common;
using System.Reflection;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// #1619: read-path SQL lowering and guard collection removal at the generated SQLite boundary.
/// Policy queries decide from one no-tracking scalar SQL statement and keep MissingTarget for an
/// absent aggregate; nullable/ordinal string semantics match in-memory evaluation; collection
/// guards filter the entity query in SQL without loading the guarded collection; query counts do
/// not grow for read queries and append-only actions.
/// </summary>
public sealed class ReadPathSqlIntegrationTests {
    private const string PolicyFixture = """
        domain ReadPath
        uses sqlite

        Tag: entity key(Id) {
          Id: Text unique prefixed("tag_")
          label: Text default("")
        }

        Note: entity key(Id) {
          Id: Text unique prefixed("note_")
          status: Text optional
          label: Text default("")
          flag: Boolean default(false)
          score: Number default(0)
          bucket: Bucket
        }

        Bucket: entity key(Id) {
          Id: Text unique prefixed("bkt_")
          name: Text default("")
          status: Text optional
          amount: Number optional
          score: Number default(0)
          tag: Tag optional
          notes: many Note
          TagIsHot: policy { tag label is "hot" }

          DirectIsOpen: policy { status is "OPEN" }
          DirectNotOpen: policy { status != "OPEN" }
          DirectHasStatus: policy { status is not null }
          DirectNoStatus: policy { status is null }
          AmountPositive: policy { amount > 0 }
          NotAmountPositive: policy { not (amount > 0) }
          HasOpen: policy { count notes where status is "OPEN" > 0 }
          NoOpen: policy { count notes where status is "OPEN" == 0 }
          HasUpper: policy { any notes where status == "UP" }
          NoneUpper: policy { none notes where status == "UP" }
          AllFlagged: policy { all notes where flag == true }
          AnyFlagged: policy { any notes where flag == true }
          NotUpper: policy { any notes where status != "UP" }
          ScorePositive: policy { sum notes score > 0 }
          LenName: policy { Length(name) == 3 }
          LenStatusZero: policy { Length(status) == 0 }
          ScoreAbsolute: policy { Abs(score) > 0 }
          AnyScoreAbsolute: policy { any notes where Abs(score) > 0 }
        }
        """;

    private const string GuardFixture = """
        domain GuardPath
        uses sqlite

        Entry: entity key(Id) {
          Id: Text unique prefixed("ent_")
          code: Text default("")
          key: Text optional
          ledger: Ledger
        }

        Ledger: entity key(Id) {
          Id: Text unique prefixed("led_")
          label: Text default("")
          entries: many Entry

          AddEntry: action (codeText: Text)
            require none entries where code == codeText
          {
            create in entries { code: codeText }
          }

          AddKeyed: action (keyText: Text)
            require none entries where key == keyText
          {
            create in entries { key: keyText }
          }

          AppendEntry: action (codeText: Text)
          {
            create in entries { code: codeText }
          }
        }
        """;

    private sealed class CommandRecorder : DbCommandInterceptor {
        public List<string> Readers { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) {
            Readers.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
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

    private static bool Succeeded(object? result) =>
        result is not null && (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;

    private static object? ResultValue(object result) =>
        result.GetType().GetProperty("Value")!.GetValue(result);

    private static object? Failure(object result) =>
        result.GetType().GetProperty("Error")!.GetValue(result);

    private static string? FailureKindOf(object result) =>
        Failure(result)?.GetType().GetProperty("Kind")?.GetValue(Failure(result))?.ToString();

    private static string? FailureProperty(object result, string name) =>
        Failure(result)?.GetType().GetProperty(name)?.GetValue(Failure(result)) as string;

    private static string? Text(object? entity, string property) =>
        entity is null ? null : GeneratedEntity.Property(entity, property) as string;

    private static bool Flag(object entity, string property) =>
        (bool)GeneratedEntity.Property(entity, property)!;

    private static long Number(object entity, string property) =>
        Convert.ToInt64(GeneratedEntity.Property(entity, property), System.Globalization.CultureInfo.InvariantCulture);

    private static DbContext NewContextWith(EfModel model, params IInterceptor[] interceptors) {
        var contextType = model.Db.GetType();
        var builderType = typeof(DbContextOptionsBuilder<>).MakeGenericType(contextType);
        var builder = (DbContextOptionsBuilder)Activator.CreateInstance(builderType)!;
        builder.UseSqlite(model.Connection);
        builder.AddInterceptors(interceptors);
        return (DbContext)Activator.CreateInstance(contextType, builder.Options)!;
    }

    private static string HandlerSource(string poly, string fileName) {
        var result = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.AuthoringSeed))
            .Compile(poly, "Fixture.poly");
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        return result.Files.Single(file => file.FileName == fileName).Source;
    }

    private static async Task<object> SeedBucket(EfModel model, string name, string? status, long? amount, long score, string? tagLabel, params (string? Status, string Label, bool Flag, long Score)[] notes) {
        var bucket = GeneratedEntity.Create(model, "Bucket",
            ("name", name), ("status", status), ("amount", amount), ("score", score));
        if (tagLabel is not null) {
            var tag = GeneratedEntity.Create(model, "Tag", ("label", tagLabel));
            model.Db.Add(tag);
            model.Db.Add(bucket);
            bucket.GetType().GetProperty("Tag", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                .SetValue(bucket, tag);
        }
        else {
            model.Db.Add(bucket);
        }
        foreach (var note in notes) {
            var child = GeneratedEntity.Create(model, "Note",
                ("status", note.Status), ("label", note.Label), ("flag", note.Flag), ("score", note.Score), ("bucket", bucket));
            model.Db.Add(child);
        }
        await model.Db.SaveChangesAsync();
        return bucket;
    }

    [Test]
    public async Task PolicyQueries_SingleNoTrackingSqlQuery_MatchesInMemorySemanticsAndMissingTarget() {
        using var model = EfModel.Create(PolicyFixture, "ReadPathPolicy").EnsureSchema();
        var open = await SeedBucket(model, "abc", "OPEN", 5L, 2, "hot",
            ("OPEN", "l1", true, 3), ("open", "l2", false, 4));
        var lower = await SeedBucket(model, "xyz", "open", null, 0, "HOT",
            ("UP", "l3", false, 0), ("", "l4", true, 0));
        var noun = await SeedBucket(model, "q", null, 0L, 1, null,
            (null, "l5", false, 0), ("up", "l6", true, 0));
        var empty = await SeedBucket(model, "abc", "open", 0L, 5, "warm");
        model.Db.ChangeTracker.Clear();

        var ids = new[] {
            Text(open, "Id")!, Text(lower, "Id")!, Text(noun, "Id")!, Text(empty, "Id")!,
        };
        // (policy, OPEN bucket, open bucket, null bucket, empty-collection bucket)
        var expectations = new (string Policy, bool Open, bool Lower, bool Noun, bool Empty)[] {
            ("DirectIsOpen", true, false, false, false),
            ("DirectNotOpen", false, true, true, true),
            ("DirectHasStatus", true, true, false, true),
            ("DirectNoStatus", false, false, true, false),
            ("AmountPositive", true, false, false, false),
            ("NotAmountPositive", false, true, true, true),
            ("HasOpen", true, false, false, false),
            ("NoOpen", false, true, true, true),
            ("HasUpper", false, true, false, false),
            ("NoneUpper", true, false, true, true),
            ("AllFlagged", false, false, false, false),
            ("AnyFlagged", true, true, true, false),
            ("NotUpper", true, true, true, false),
            ("ScorePositive", true, false, false, false),
            ("LenName", true, true, false, true),
            ("LenStatusZero", false, false, true, false),
            ("ScoreAbsolute", true, false, true, true),
            ("AnyScoreAbsolute", true, false, false, false),
        };

        using (var context = model.NewContext()) {
            var queries = NewHandler(model, context, "BucketQueries");
            foreach (var row in expectations) {
                var expected = new[] { row.Open, row.Lower, row.Noun, row.Empty };
                for (var i = 0; i < ids.Length; i++) {
                    var result = await InvokeHandler(queries, row.Policy + "Async", ids[i]);
                    await Assert.That(Succeeded(result)).IsTrue().Because($"{row.Policy} bucket {i}");
                    await Assert.That((bool)ResultValue(result)!).IsEqualTo(expected[i]).Because($"{row.Policy} bucket {i}");
                }
            }
        }

        // MissingTarget is preserved for every translated and fallback query shape, never false.
        using (var context = model.NewContext()) {
            var queries = NewHandler(model, context, "BucketQueries");
            foreach (var policy in new[] { "HasOpen", "NoOpen", "DirectIsOpen", "ScoreAbsolute", "AnyScoreAbsolute" }) {
                var missing = await InvokeHandler(queries, policy + "Async", "bkt_missing");
                await Assert.That(Succeeded(missing)).IsFalse().Because(policy);
                await Assert.That(FailureKindOf(missing)).IsEqualTo("MissingTarget").Because(policy);
                await Assert.That(FailureProperty(missing, "Message")).IsEqualTo("Bucket not found.").Because(policy);
                await Assert.That(FailureProperty(missing, "ElementPath")).IsEqualTo("Bucket.id").Because(policy);
            }
        }

        var source = HandlerSource(PolicyFixture, "ReadPathHandlers.cs");
        await Assert.That(source).Contains("AsNoTracking().Where(x => x.Id == id).Select(x => (bool?)");
        await Assert.That(source).Contains("EF.Functions.Collate");
        await Assert.That(source).Contains("BINARY");
        var hasOpen = MethodSource(source, "HasOpenAsync(string id", "\n    }\n");
        await Assert.That(hasOpen).Contains("x.Notes.Count(item0 => item0.Status != null && Microsoft.EntityFrameworkCore.EF.Functions.Collate(item0.Status, \"BINARY\") == \"OPEN\") > 0L");
        await Assert.That(hasOpen).DoesNotContain(".Include(");
        await Assert.That(hasOpen).Contains("Select(x => (bool?)");
        var twiceNotes = MethodSource(source, "AnyScoreAbsoluteAsync(string id", "\n    }\n");
        await Assert.That(twiceNotes).Contains("AsNoTracking()");
        await Assert.That(twiceNotes).Contains(".Include(x => x.Notes)");
        await Assert.That(twiceNotes).Contains("MissingTarget");
    }

    [Test]
    public async Task PolicyQuery_UsesOneSqlCommand_AndNoIncludeForTranslatedShape() {
        using var model = EfModel.Create(PolicyFixture, "ReadPathPolicyCount").EnsureSchema();
        var bucket = await SeedBucket(model, "abc", "OPEN", 5L, 2, "hot", ("OPEN", "l1", true, 3));
        model.Db.ChangeTracker.Clear();

        var recorder = new CommandRecorder();
        using (var context = NewContextWith(model, recorder)) {
            var queries = NewHandler(model, context, "BucketQueries");
            var result = await InvokeHandler(queries, "HasOpenAsync", Text(bucket, "Id")!);
            await Assert.That(Succeeded(result)).IsTrue();
            await Assert.That((bool)ResultValue(result)!).IsTrue();
            await Assert.That(context.ChangeTracker.Entries().Count()).IsEqualTo(0);
        }
        await Assert.That(recorder.Readers.Count).IsEqualTo(1);
        await Assert.That(recorder.Readers[0]).Contains("FROM \"Buckets\" AS \"b\"");
        await Assert.That(recorder.Readers[0]).Contains("COLLATE \"BINARY\"");
        await Assert.That(recorder.Readers[0]).DoesNotContain("INNER JOIN");
    }

    [Test]
    public async Task CollectionGuards_AreSqlFilteredWithoutInclude_AndKeepFailureAndSuccessBehavior() {
        using var model = EfModel.Create(GuardFixture, "GuardPathSql").EnsureSchema();
        var ledger = GeneratedEntity.Create(model, "Ledger", ("label", "L"));
        var ledgerId = Text(ledger, "Id")!;
        model.Db.Add(ledger);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var source = HandlerSource(GuardFixture, "GuardPathHandlers.cs");
        var addEntry = MethodSource(source, "AddEntryAsync(string id", "\n    }\n");
        await Assert.That(addEntry).DoesNotContain(".Include(x => x.Entries)");
        await Assert.That(addEntry).Contains("!x.Entries.Any(item0 => Microsoft.EntityFrameworkCore.EF.Functions.Collate(item0.Code, \"BINARY\") == Microsoft.EntityFrameworkCore.EF.Functions.Collate(codeText, \"BINARY\"))");
        var addKeyed = MethodSource(source, "AddKeyedAsync(string id", "\n    }\n");
        await Assert.That(addKeyed).DoesNotContain(".Include(x => x.Entries)");
        await Assert.That(addKeyed).Contains("item0.Key != null && Microsoft.EntityFrameworkCore.EF.Functions.Collate(item0.Key, \"BINARY\") == Microsoft.EntityFrameworkCore.EF.Functions.Collate(keyText, \"BINARY\")");
        var append = MethodSource(source, "AppendEntryAsync(string id", "\n    }\n");
        await Assert.That(append).DoesNotContain(".Include(x => x.Entries)");

        // Success path is one reader: the guard is part of the entity load query.
        var successRecorder = new CommandRecorder();
        using (var context = NewContextWith(model, successRecorder)) {
            var actions = NewHandler(model, context, "LedgerActions");
            var added = await InvokeHandler(actions, "AddEntryAsync", ledgerId, "C1");
            await Assert.That(Succeeded(added)).IsTrue();
            await Assert.That(context.Entry(GeneratedEntity.Find(model, context, "Ledger", 1))
                .Collection("Entries").IsLoaded).IsFalse();
        }
        await Assert.That(successRecorder.Readers.Count(t => t.Contains("SELECT", StringComparison.OrdinalIgnoreCase))).IsEqualTo(1);
        await Assert.That(successRecorder.Readers.Any(t => t.Contains("FROM \"Entries\"", StringComparison.Ordinal))).IsTrue();

        // Failed guard keeps the exact reused Policy failure fields and does not add the child.
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "LedgerActions");
            var duplicate = await InvokeHandler(actions, "AddEntryAsync", ledgerId, "C1");
            await Assert.That(Succeeded(duplicate)).IsFalse();
            await Assert.That(FailureKindOf(duplicate)).IsEqualTo("Policy");
            await Assert.That(FailureProperty(duplicate, "Message")).IsEqualTo(
                "'AddEntry' blocked by guard 'none entries where code is codeText'.");
            await Assert.That(FailureProperty(duplicate, "ElementPath")).IsEqualTo("Ledger.AddEntry");
            await Assert.That(FailureProperty(duplicate, "Guard")).IsEqualTo("none entries where code is codeText");
            var missing = await InvokeHandler(actions, "AddEntryAsync", "led_missing", "C2");
            await Assert.That(Succeeded(missing)).IsFalse();
            await Assert.That(FailureKindOf(missing)).IsEqualTo("MissingTarget");
            await Assert.That(FailureProperty(missing, "Message")).IsEqualTo("Ledger not found.");
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Entries")).IsEqualTo("1");

        // Null optional key rows do not match a non-null key guard, matching in-memory ordinal equality.
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "LedgerActions");
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddKeyedAsync", ledgerId, "K1"))).IsTrue();
        }
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "LedgerActions");
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddKeyedAsync", ledgerId, "K2"))).IsTrue();
            var dup = await InvokeHandler(actions, "AddKeyedAsync", ledgerId, "K1");
            await Assert.That(Succeeded(dup)).IsFalse();
            await Assert.That(FailureKindOf(dup)).IsEqualTo("Policy");
        }

        // Append-only action adds the child with its FK and one reader, no parent collection load.
        var appendRecorder = new CommandRecorder();
        using (var context = NewContextWith(model, appendRecorder)) {
            var actions = NewHandler(model, context, "LedgerActions");
            var appended = await InvokeHandler(actions, "AppendEntryAsync", ledgerId, "C3");
            await Assert.That(Succeeded(appended)).IsTrue();
            await Assert.That(context.Entry(GeneratedEntity.Find(model, context, "Ledger", 1))
                .Collection("Entries").IsLoaded).IsFalse();
        }
        await Assert.That(appendRecorder.Readers.Count(t => t.Contains("SELECT", StringComparison.OrdinalIgnoreCase))).IsEqualTo(1);
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Entries")).IsEqualTo("4");
        var ledgerFkColumn = model.Fk("Entry", "Ledger").Properties[0].GetColumnName();
        await Assert.That(Scalar(model, $"SELECT COUNT(*) FROM Entries WHERE \"{ledgerFkColumn}\" IS NULL")).IsEqualTo("0");
    }

    private static string MethodSource(string source, string signature, string nextSignature) {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        if (start < 0)
            throw new InvalidOperationException($"Could not locate {signature}.");
        var end = source.IndexOf(nextSignature, start, StringComparison.Ordinal);
        if (end < 0)
            end = source.Length;
        return source[start..end];
    }

    private static string Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }
}
