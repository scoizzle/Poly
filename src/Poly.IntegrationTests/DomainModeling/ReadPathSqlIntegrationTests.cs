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

        Tag: public entity key(Id) {
          Id: Text unique prefixed("tag_")
          label: Text default("")
        }

        Note: public entity key(Id) {
          Id: Text unique prefixed("note_")
          status: Text optional
          label: Text default("")
          flag: Boolean default(false)
          score: Number default(0)
          bucket: Bucket
        }

        Bucket: public entity key(Id) {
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

        Entry: public entity key(Id) {
          Id: Text unique prefixed("ent_")
          code: Text default("")
          key: Text optional
          ledger: Ledger
        }

        Ledger: public entity key(Id) {
          Id: Text unique prefixed("led_")
          label: Text default("")
          entries: many Entry

          AddEntry: public action (codeText: Text)
            require none entries where code == codeText
          {
            create in entries { code: codeText }
          }

          AddKeyed: public action (keyText: Text)
            require none entries where key == keyText
          {
            create in entries { key: keyText }
          }

          AppendEntry: public action (codeText: Text)
          {
            create in entries { code: codeText }
          }
        }
        """;

    private const string HopGuardFixture = """
        domain HopGuard
        uses sqlite

        Tag: public entity key(Id) {
          Id: Text unique prefixed("tag_")
          label: Text default("")
        }

        Box: public entity key(Id) {
          Id: Text unique prefixed("box_")
          label: Text default("")
          tag: Tag optional
          notes: many Note
          Retag: public action (nextLabel: Text)
            require tag label is "hot"
            require none notes where status is "OPEN"
          {
            assign label to nextLabel
            create in notes { status: "OPEN" }
          }
        }

        Note: public entity key(Id) {
          Id: Text unique prefixed("note_")
          status: Text optional
          box: Box
        }
        """;

    private const string EntityParamGuardFixture = """
        domain EntityParamGuard
        uses sqlite

        Entitlement: public entity key(Id) {
          Id: Text unique prefixed("ent_")
          code: Text default("")
        }

        LedgerRow: public entity {
          code: Text default("")
        }

        Tenant: public entity key(Id) {
          Id: Text unique prefixed("ten_")
          rows: many LedgerRow
          Open: public action (kind: Text, ref: Entitlement)
            require ref code == kind
            require none rows where code == kind
          {
            create in rows { code: kind }
          }
        }
        """;

    private const string TextParityFixture = """
        domain TextParity
        uses sqlite

        Item: public entity key(Id) {
          Id: Text unique prefixed("item_")
          label: Text default("")
          LenIsOne: policy { Length(label) == 1 }
          LenIsTwo: policy { Length(label) == 2 }
          LenIsThree: policy { Length(label) == 3 }
          LiteralLen: policy { Length("a😀") == 3 }
          IsAbc: policy { label == "abc" }
          NotAbc: policy { label != "abc" }
        }
        """;

    private const string DateTimeGuardFixture = """
        domain DateTimeGuard
        uses sqlite

        Row: public entity {
          at: DateTime
        }

        Stamp: public entity key(Id) {
          Id: Text unique prefixed("st_")
          rows: many Row
          Mark: public action (startAt: DateTime, endAt: DateTime)
            require startAt < endAt
            require none rows where at == startAt
          {
            create in rows { at: startAt }
          }
        }
        """;


    private const string DateTimeFilterFixture = """
        domain DateTimeFilter
        uses sqlite
        uses temporal

        PlanChange: public entity {
          EffectiveFrom: DateTime
          Deadline: DateTime optional
          Note: Text default("")
        }

        UsageEntry: public entity {
          IdempotencyKey: Text
          quantity: Number
          at: DateTime
        }

        Tenant: public entity key(Id) {
          Id: Text unique prefixed("ten_")
          planChanges: many PlanChange
          events: many UsageEntry

          AddPlan: public action (startAt: DateTime) {
            create in planChanges { EffectiveFrom: startAt }
          }
          AddPlanWithDeadline: public action (startAt: DateTime, deadline: DateTime) {
            create in planChanges { EffectiveFrom: startAt Deadline: deadline }
          }
          ChangePlan: public action (at: DateTime)
            require none planChanges where EffectiveFrom >= at
          {
            create in planChanges { EffectiveFrom: at }
          }
          ChangePlanDeadlineOrdering: public action (at: DateTime)
            require none planChanges where Deadline >= at
          {
            create in planChanges { EffectiveFrom: at }
          }
          ChangePlanDeadlineEquality: public action (at: DateTime)
            require none planChanges where Deadline == at
          {
            create in planChanges { EffectiveFrom: at }
          }
          ReplayKeyedUsage: public action (keyText: Text, eventQuantity: Number, eventAt: DateTime)
            require none events where IdempotencyKey == keyText and quantity == eventQuantity and at == eventAt
          {
            create in events {
              IdempotencyKey: keyText
              quantity: eventQuantity
              at: eventAt
            }
          }
        }
        """;

    private const string GuardClientFixture = """
        domain GuardClient
        uses sqlite

        Entry: public entity key(Id) {
          Id: Text unique prefixed("ent_")
          code: Text default("")
          ledger: Ledger
        }

        Ledger: public entity key(Id) {
          Id: Text unique prefixed("led_")
          status: Text default("open")
          entries: many Entry

          AddBefore: public action (label: Text)
            require Length(label) > 0
            require status is "open"
            require none entries where code == label
          {
            create in entries { code: label }
          }

          AddAfter: public action (label: Text)
            require status is "open"
            require Length(label) > 0
            require none entries where code == label
          {
            create in entries { code: label }
          }
        }
        """;

    private const string ArithmeticGuardFixture = """
        domain GuardArithmetic
        uses sqlite

        Entitlement: public entity key(Id) {
          Id: Text unique prefixed("ent_")
          limit: Number range(0, )
          used: Number range(0, ) default(0)

          AddUsage: public action (quantity: Number)
            require quantity >= 1
            require used + quantity <= limit
          {
            assign used to used + quantity
          }

          Step: public action (stepFrom: Number, stepTo: Number)
            require stepFrom >= 1
            require stepFrom <= 1000
            require stepTo >= 1
            require stepTo <= 1001
            require stepTo == stepFrom + 1
          { }
        }

        UsageLedger: public entity key(Id) {
          Id: Text unique prefixed("ulg_")
          total: Number range(0, ) default(0)
          entitlement: Entitlement

          RecordUsage: public action (quantity: Number)
            require quantity >= 1
            require total + quantity <= entitlement limit
          {
            assign total to total + quantity
          }
        }

        MigrationStep: public entity key(Id) {
          Id: Text unique prefixed("step_")
          fromVersion: Number range(1, )
          toVersion: Number range(2, )

          Advances: policy { toVersion == fromVersion + 1 }
          Fits: policy { fromVersion + 1 <= toVersion }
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
            ("TagIsHot", true, false, false, false),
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
        // `count notes where p > 0` and `== 0` only ask for emptiness: EXISTS, never a COUNT over every note.
        await Assert.That(hasOpen).Contains("(bool?)x.Notes.Any(item0 => Microsoft.EntityFrameworkCore.EF.Functions.Collate(item0.Status, \"BINARY\") == \"OPEN\")");
        await Assert.That(hasOpen).DoesNotContain(".Count(");
        var noOpen = MethodSource(source, "NoOpenAsync(string id", "\n    }\n");
        await Assert.That(noOpen).Contains("(bool?)!x.Notes.Any(item0 => ");
        await Assert.That(noOpen).DoesNotContain(".Count(");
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
        await Assert.That(recorder.Readers[0]).Contains("EXISTS");
        await Assert.That(recorder.Readers[0]).DoesNotContain("COUNT(");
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
        // The guard's existence fact is a scalar subquery beside the root; the entity's facts method decides it.
        await Assert.That(addEntry).Contains(".Select(x => new AddEntryLoad(x, !x.Entries.Any(item0 =>");
        await Assert.That(addEntry).Contains("item0.Code");
        await Assert.That(addEntry).DoesNotContain(".Include(");
        await Assert.That(addEntry).Contains("entity.__AddEntryWithFacts(codeText, new LedgerAddEntryFacts(loaded.NoEntriesCode))");
        var addKeyed = MethodSource(source, "AddKeyedAsync(string id", "\n    }\n");
        await Assert.That(addKeyed).Contains(".Select(x => new AddKeyedLoad(x, !x.Entries.Any(item0 => Microsoft.EntityFrameworkCore.EF.Functions.Collate(item0.Key, \"BINARY\") == Microsoft.EntityFrameworkCore.EF.Functions.Collate(keyText, \"BINARY\")))");
        await Assert.That(addKeyed).DoesNotContain(".Include(");
        await Assert.That(addKeyed).Contains("entity.__AddKeyedWithFacts(keyText, new LedgerAddKeyedFacts(loaded.NoEntriesKey))");
        var append = MethodSource(source, "AppendEntryAsync(string id", "\n    }\n");
        await Assert.That(append).DoesNotContain(".Include(x => x.Entries)");

        // Success path is one reader carrying the guard's existence fact, not child rows.
        var successRecorder = new CommandRecorder();
        using (var context = NewContextWith(model, successRecorder)) {
            var actions = NewHandler(model, context, "LedgerActions");
            var added = await InvokeHandler(actions, "AddEntryAsync", ledgerId, "C1");
            await Assert.That(Succeeded(added)).IsTrue();
            // The entity's facts method enforces its invariant on the projected fact without loading the collection.
            await Assert.That(context.Entry(GeneratedEntity.Find(model, context, "Ledger", 1))
                .Collection("Entries").IsLoaded).IsFalse();
        }
        await Assert.That(successRecorder.Readers.Count(t => t.Contains("SELECT", StringComparison.OrdinalIgnoreCase))).IsEqualTo(1);
        await Assert.That(successRecorder.Readers.Any(t => t.Contains("\"Entries\"", StringComparison.Ordinal))).IsTrue();

        // Failed guard keeps the exact reused Policy failure fields and does not add the child.
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "LedgerActions");
            var duplicate = await InvokeHandler(actions, "AddEntryAsync", ledgerId, "C1");
            await Assert.That(Succeeded(duplicate)).IsFalse();
            await Assert.That(FailureKindOf(duplicate)).IsEqualTo("Policy");
            await Assert.That(FailureProperty(duplicate, "Message")).IsEqualTo(
                "'AddEntry' blocked by guard 'none entries where code == codeText'.");
            await Assert.That(FailureProperty(duplicate, "ElementPath")).IsEqualTo("Ledger.AddEntry");
            await Assert.That(FailureProperty(duplicate, "Guard")).IsEqualTo("none entries where code == codeText");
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

    [Test]
    public async Task OptionalHopGuard_AllowsValidMutation_AndBlocksInvalidOrAbsentHop() {
        using var model = EfModel.Create(HopGuardFixture, "HopGuardSql").EnsureSchema();
        var hotTag = GeneratedEntity.Create(model, "Tag", ("label", "hot"));
        var warmTag = GeneratedEntity.Create(model, "Tag", ("label", "warm"));
        var valid = GeneratedEntity.Create(model, "Box", ("label", "before"), ("tag", hotTag));
        var invalid = GeneratedEntity.Create(model, "Box", ("label", "before"), ("tag", warmTag));
        var absent = GeneratedEntity.Create(model, "Box", ("label", "before"));
        model.Db.AddRange(hotTag, warmTag, valid, invalid, absent);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var source = HandlerSource(HopGuardFixture, "HopGuardHandlers.cs");
        var retag = MethodSource(source, "RetagAsync(string id", "\n    }\n");
        // The hop is still loaded for the entity's guard; the collection guard is a projected fact beside it.
        await Assert.That(retag).Contains(".Include(x => x.Tag)");
        await Assert.That(retag).Contains(".Select(x => new RetagLoad(x, !x.Notes.Any(item0 => Microsoft.EntityFrameworkCore.EF.Functions.Collate(item0.Status, \"BINARY\") == \"OPEN\")))");
        await Assert.That(retag).DoesNotContain(".Include(x => x.Notes");
        await Assert.That(retag).Contains("entity.__RetagWithFacts(nextLabel, new BoxRetagFacts(loaded.NoNotesStatus))");

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "BoxActions");
            var ok = await InvokeHandler(actions, "RetagAsync", Text(valid, "Id")!, "after");
            await Assert.That(Succeeded(ok)).IsTrue().Because(ok.ToString() ?? "");
        }
        using var verify = model.NewContext();
        await Assert.That(Text(GeneratedEntity.LoadAllWithIncludeNoTracking(model, verify, "Box", "Notes").Single(box => Text(box, "label") == "after"), "label")).IsEqualTo("after");

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "BoxActions");
            var blocked = await InvokeHandler(actions, "RetagAsync", Text(invalid, "Id")!, "after");
            await Assert.That(Succeeded(blocked)).IsFalse();
            await Assert.That(FailureKindOf(blocked)).IsEqualTo("Policy");
            await Assert.That(FailureProperty(blocked, "ElementPath")).IsEqualTo("Box.Retag");
            await Assert.That(FailureProperty(blocked, "Guard")).IsEqualTo("tag label == \"hot\"");
        }
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "BoxActions");
            var blocked = await InvokeHandler(actions, "RetagAsync", Text(absent, "Id")!, "after");
            await Assert.That(Succeeded(blocked)).IsFalse();
            await Assert.That(FailureKindOf(blocked)).IsEqualTo("Policy");
            await Assert.That(FailureProperty(blocked, "ElementPath")).IsEqualTo("Box.Retag");
        }
    }

    [Test]
    public async Task EntityParameterGuard_NullParameter_ReturnsRequired_AndNonNullKeepsGuardPolicy() {
        using var model = EfModel.Create(EntityParamGuardFixture, "EntityParamGuardSql").EnsureSchema();
        var tenant = GeneratedEntity.Create(model, "Tenant");
        var entitlement = GeneratedEntity.Create(model, "Entitlement", ("code", "A"));
        model.Db.AddRange(tenant, entitlement);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        var tenantId = Text(tenant, "Id")!;
        var entitlementId = Text(entitlement, "Id")!;

        var source = HandlerSource(EntityParamGuardFixture, "EntityParamGuardHandlers.cs");
        var open = MethodSource(source, "OpenAsync(string id", "\n    }\n");
        await Assert.That(open).DoesNotContain("ref.Code");
        await Assert.That(open).Contains("OpenAsync(string id, string kind, string? refId, CancellationToken ct = default)");
        await Assert.That(open).DoesNotContain("Entitlement @ref");
        await Assert.That(open).Contains("var @ref = await _db.Entitlements.SingleOrDefaultAsync(x => x.Id == refId, ct).ConfigureAwait(false);");

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TenantActions");
            var missing = await InvokeHandler(actions, "OpenAsync", tenantId, "A", null);
            await Assert.That(Succeeded(missing)).IsFalse();
            await Assert.That(FailureKindOf(missing)).IsEqualTo("Required");
            await Assert.That(FailureProperty(missing, "Message")).IsEqualTo("'ref' is required.");
            await Assert.That(FailureProperty(missing, "ElementPath")).IsEqualTo("Tenant.Open");
        }
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TenantActions");
            var unknown = await InvokeHandler(actions, "OpenAsync", tenantId, "A", "ent_missing");
            await Assert.That(Succeeded(unknown)).IsFalse();
            await Assert.That(FailureKindOf(unknown)).IsEqualTo("MissingTarget");
            await Assert.That(FailureProperty(unknown, "Message")).IsEqualTo("Entitlement not found.");
        }
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TenantActions");
            var blocked = await InvokeHandler(actions, "OpenAsync", tenantId, "B", entitlementId);
            await Assert.That(Succeeded(blocked)).IsFalse();
            await Assert.That(FailureKindOf(blocked)).IsEqualTo("Policy");
            await Assert.That(FailureProperty(blocked, "Message")).IsEqualTo("'Open' blocked by guard 'ref code == kind'.");
            await Assert.That(FailureProperty(blocked, "ElementPath")).IsEqualTo("Tenant.Open");
        }
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TenantActions");
            var ok = await InvokeHandler(actions, "OpenAsync", tenantId, "A", entitlementId);
            await Assert.That(Succeeded(ok)).IsTrue().Because(ok.ToString() ?? "");
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM LedgerRows")).IsEqualTo("1");
    }

    [Test]
    public async Task SqliteTextPolicies_MatchCSharpUtf16LengthAndOrdinalEquality() {
        using var model = EfModel.Create(TextParityFixture, "TextParitySql").EnsureSchema();
        var rows = new[] {
            GeneratedEntity.Create(model, "Item", ("label", "a😀")),
            GeneratedEntity.Create(model, "Item", ("label", "😀")),
            GeneratedEntity.Create(model, "Item", ("label", "abc")),
            GeneratedEntity.Create(model, "Item", ("label", "abc ")),
            GeneratedEntity.Create(model, "Item", ("label", "a\0b")),
            GeneratedEntity.Create(model, "Item", ("label", "x")),
        };
        model.Db.AddRange(rows);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var source = HandlerSource(TextParityFixture, "TextParityHandlers.cs");
        var lenIsTwo = MethodSource(source, "LenIsTwoAsync(string id", "\n    }\n");
        await Assert.That(lenIsTwo).DoesNotContain("Select(x => (bool?)");
        await Assert.That(lenIsTwo).Contains("AsNoTracking()");
        await Assert.That(lenIsTwo).Contains("entity.LenIsTwo()");
        var literalLen = MethodSource(source, "LiteralLenAsync(string id", "\n    }\n");
        await Assert.That(literalLen).Contains("Select(x => (bool?)");

        var ids = rows.Select(row => Text(row, "Id")!).ToArray();
        var expectations = new (string Policy, bool[] Values)[] {
            ("LenIsOne", [false, false, false, false, false, true]),
            ("LenIsTwo", [false, true, false, false, false, false]),
            ("LenIsThree", [true, false, true, false, true, false]),
            ("LiteralLen", [true, true, true, true, true, true]),
            ("IsAbc", [false, false, true, false, false, false]),
            ("NotAbc", [true, true, false, true, true, true]),
        };
        using (var context = model.NewContext()) {
            var queries = NewHandler(model, context, "ItemQueries");
            foreach (var (policy, values) in expectations) {
                for (var i = 0; i < ids.Length; i++) {
                    var result = await InvokeHandler(queries, policy + "Async", ids[i]);
                    await Assert.That(Succeeded(result)).IsTrue().Because($"{policy} row {i}: {result}");
                    await Assert.That((bool)ResultValue(result)!).IsEqualTo(values[i]).Because($"{policy} row {i}");
                }
            }
        }
    }

    [Test]
    public async Task DateTimeParameterGuards_ProjectTheNormalizedInstant_AndMatchNormalizedInstants() {
        using var model = EfModel.Create(DateTimeGuardFixture, "DateTimeGuardSql").EnsureSchema();
        var stamp = GeneratedEntity.Create(model, "Stamp");
        var stampId = Text(stamp, "Id")!;
        model.Db.Add(stamp);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var source = HandlerSource(DateTimeGuardFixture, "DateTimeGuardHandlers.cs");
        var mark = MethodSource(source, "MarkAsync(string id", "\n    }\n");
        await Assert.That(mark).Contains("var startAtUtc = DateTimeInstant.ToUtc(startAt);");
        // The SQL fact compares the stored instant with the normalized parameter, never the caller's raw Kind.
        await Assert.That(mark).Contains(".Select(x => new MarkLoad(x, !x.Rows.Any(item0 => item0.At == startAtUtc)))");
        await Assert.That(mark).DoesNotContain("== startAt)");
        await Assert.That(mark).DoesNotContain(".Include(");
        await Assert.That(mark).Contains("entity.__MarkWithFacts(startAt, endAt, new StampMarkFacts(loaded.NoRowsAt))");

        var utc = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var offset = TimeZoneInfo.Local.GetUtcOffset(utc);
        var startAt = offset > TimeSpan.Zero
            ? DateTime.SpecifyKind(utc, DateTimeKind.Local)
            : utc;
        var endAt = offset > TimeSpan.Zero
            ? utc.AddMinutes(1)
            : DateTime.SpecifyKind(utc.AddMinutes(1), DateTimeKind.Local);
        if (offset == TimeSpan.Zero) {
            startAt = utc;
            endAt = utc.AddMinutes(1);
        }

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "StampActions");
            var ok = await InvokeHandler(actions, "MarkAsync", stampId, startAt, endAt);
            await Assert.That(Succeeded(ok)).IsTrue().Because(ok.ToString() ?? "");
        }

        // A value with the same raw ticks as the stored instant but a different Kind names a different
        // instant unless the host is UTC; duplicate detection must use the normalized instant.
        var rawTicksLocal = DateTime.SpecifyKind(utc, DateTimeKind.Local);
        var expectedDuplicate = offset == TimeSpan.Zero;
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "StampActions");
            var second = await InvokeHandler(actions, "MarkAsync", stampId, rawTicksLocal, rawTicksLocal.AddMinutes(1));
            if (expectedDuplicate) {
                await Assert.That(Succeeded(second)).IsFalse();
                await Assert.That(FailureKindOf(second)).IsEqualTo("Policy");
            }
            else {
                await Assert.That(Succeeded(second)).IsTrue().Because(second.ToString() ?? "");
            }
        }

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "StampActions");
            var sameInstantLocal = utc.ToLocalTime();
            var blocked = await InvokeHandler(actions, "MarkAsync", stampId, sameInstantLocal, sameInstantLocal.AddMinutes(1));
            await Assert.That(Succeeded(blocked)).IsFalse();
            await Assert.That(FailureKindOf(blocked)).IsEqualTo("Policy");
            await Assert.That(FailureProperty(blocked, "Guard")).Contains("none rows where at == startAt");
        }
    }


    [Test]
    public async Task DateTimeAndKeyedGuardFacts_FilterInSql_AndMatchSimulatorAcrossMixedKindsAndOptionalNulls() {
        using var model = EfModel.Create(DateTimeFilterFixture, "DateTimeFilterSql").EnsureSchema();
        var tenant = GeneratedEntity.Create(model, "Tenant");
        model.Db.Add(tenant);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        var tenantId = Text(tenant, "Id")!;

        var source = HandlerSource(DateTimeFilterFixture, "DateTimeFilterHandlers.cs");
        var changePlan = MethodSource(source, "ChangePlanAsync(string id", "\n    }\n");
        await Assert.That(changePlan).Contains("var atUtc = DateTimeInstant.ToUtc(at);");
        await Assert.That(changePlan).Contains(".Select(x => new ChangePlanLoad(x, !x.PlanChanges.Any(item0 => item0.EffectiveFrom >= atUtc)))");
        await Assert.That(changePlan).DoesNotContain(".Include(");
        await Assert.That(changePlan).DoesNotContain("AnyAsync");
        await Assert.That(CountOccurrences(changePlan, ".SingleOrDefaultAsync")).IsEqualTo(1);

        var deadlineOrdering = MethodSource(source, "ChangePlanDeadlineOrderingAsync(string id", "\n    }\n");
        await Assert.That(deadlineOrdering).Contains("var atUtc = DateTimeInstant.ToUtc(at);");
        await Assert.That(deadlineOrdering).Contains("!x.PlanChanges.Any(item0 => item0.Deadline != null && item0.Deadline >= atUtc)");
        var deadlineEquality = MethodSource(source, "ChangePlanDeadlineEqualityAsync(string id", "\n    }\n");
        await Assert.That(deadlineEquality).Contains("!x.PlanChanges.Any(item0 => item0.Deadline == atUtc)");

        var replay = MethodSource(source, "ReplayKeyedUsageAsync(string id", "\n    }\n");
        await Assert.That(replay).Contains("var eventAtUtc = DateTimeInstant.ToUtc(eventAt);");
        await Assert.That(replay).Contains(".Select(x => new ReplayKeyedUsageLoad(x, !x.Events.Any(item0 =>");
        await Assert.That(replay).Contains("item0.IdempotencyKey");
        await Assert.That(replay).Contains("item0.Quantity == eventQuantity");
        await Assert.That(replay).Contains("item0.At == eventAtUtc");
        await Assert.That(replay).DoesNotContain(".Include(");
        await Assert.That(replay).DoesNotContain("AnyAsync");

        var t = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var changeBase = t.AddHours(10);
        var sameLocal = changeBase.ToLocalTime();
        var sameUnspecified = DateTime.SpecifyKind(changeBase, DateTimeKind.Unspecified);
        var laterLocal = changeBase.AddHours(1).ToLocalTime();
        var earlierLocal = changeBase.AddMinutes(-30).ToLocalTime();
        var deadlineFuture = t.AddHours(2);
        var steps = new (string Action, (string Name, object? Value)[] Args)[] {
            ("AddPlan", [("startAt", t)]),
            ("ChangePlanDeadlineOrdering", [("at", t)]),
            ("ChangePlanDeadlineOrdering", [("at", t)]),
            ("AddPlanWithDeadline", [("startAt", t), ("deadline", deadlineFuture)]),
            ("ChangePlanDeadlineOrdering", [("at", t)]),
            ("ChangePlanDeadlineOrdering", [("at", t.AddHours(3))]),
            ("ChangePlanDeadlineEquality", [("at", deadlineFuture.ToLocalTime())]),
            ("ChangePlanDeadlineEquality", [("at", t.AddHours(4))]),
            ("ChangePlan", [("at", changeBase)]),
            ("ChangePlan", [("at", sameLocal)]),
            ("ChangePlan", [("at", sameUnspecified)]),
            ("ChangePlan", [("at", laterLocal)]),
            ("ChangePlan", [("at", earlierLocal)]),
            ("ReplayKeyedUsage", [("keyText", "k"), ("eventQuantity", 2L), ("eventAt", t)]),
            ("ReplayKeyedUsage", [("keyText", "k"), ("eventQuantity", 2L), ("eventAt", t.ToLocalTime())]),
            ("ReplayKeyedUsage", [("keyText", "k"), ("eventQuantity", 3L), ("eventAt", t)]),
            ("ReplayKeyedUsage", [("keyText", "k"), ("eventQuantity", 2L), ("eventAt", t.AddHours(1).ToLocalTime())]),
            ("ReplayKeyedUsage", [("keyText", "other"), ("eventQuantity", 2L), ("eventAt", t)]),
        };
        var expectedSuccess = new[] {
            true, true, true, true, false, true, false, true,
            true, false, false, true, false,
            true, false, true, true, true,
        };

        var scenario = ParityScenario.FromDsl(
            DateTimeFilterFixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal),
            "DateTimeFilterParity");
        var (simulate, _) = scenario.Run(side => {
            var created = side.Create("Tenant")!;
            side.Use(created);
            foreach (var step in steps)
                side.Invoke(step.Action, step.Args);
        });
        var simulated = simulate.Where(outcome => outcome.Step.StartsWith("invoke ", StringComparison.Ordinal)).ToList();
        await Assert.That(simulated.Count).IsEqualTo(steps.Length);

        for (var i = 0; i < steps.Length; i++) {
            using var context = model.NewContext();
            var actions = NewHandler(model, context, "TenantActions");
            var callArgs = new object?[steps[i].Args.Length + 1];
            callArgs[0] = tenantId;
            for (var arg = 0; arg < steps[i].Args.Length; arg++)
                callArgs[arg + 1] = steps[i].Args[arg].Value;
            var result = await InvokeHandler(actions, steps[i].Action + "Async", callArgs);
            await Assert.That(Succeeded(result)).IsEqualTo(expectedSuccess[i])
                .Because($"SQLite step {i} {steps[i].Action}: {result}");
            await Assert.That(Succeeded(result)).IsEqualTo(simulated[i].Success)
                .Because($"step {i} {steps[i].Action} must agree with simulator: {simulated[i].Message}");
            if (!Succeeded(result)) {
                await Assert.That(FailureKindOf(result)).IsEqualTo(simulated[i].FailureKind)
                    .Because($"step {i} {steps[i].Action} failure kind");
                await Assert.That(FailureProperty(result, "ElementPath")).IsEqualTo(simulated[i].FailurePath)
                    .Because($"step {i} {steps[i].Action} failure path");
            }
        }

        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM UsageEntries")).IsEqualTo("4");
    }

    private static int CountOccurrences(string source, string value) {
        var count = 0;
        var index = source.IndexOf(value, StringComparison.Ordinal);
        while (index >= 0) {
            count++;
            index = source.IndexOf(value, index + value.Length, StringComparison.Ordinal);
        }
        return count;
    }

    [Test]
    public async Task ClientOnlyStringGuard_NullArgument_ReturnsRequired_AndMatchesSimulator() {
        using var model = EfModel.Create(GuardClientFixture, "GuardClientSql").EnsureSchema();
        var ledger = GeneratedEntity.Create(model, "Ledger");
        model.Db.Add(ledger);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        var ledgerId = Text(ledger, "Id")!;

        var source = HandlerSource(GuardClientFixture, "GuardClientHandlers.cs");
        var ledgerSource = HandlerSource(GuardClientFixture, "Ledger.cs");
        var addBefore = MethodSource(source, "AddBeforeAsync(string id", "\n    }\n");
        var addAfter = MethodSource(source, "AddAfterAsync(string id", "\n    }\n");
        var validateBefore = MethodSource(ledgerSource, "DomainFailure? __ValidateAddBefore(", "\n    }\n");
        var validateAfter = MethodSource(ledgerSource, "DomainFailure? __ValidateAddAfter(", "\n    }\n");
        foreach (var (method, validationCall) in new[] {
            (addBefore, "Ledger.__ValidateAddBefore(label)"),
            (addAfter, "Ledger.__ValidateAddAfter(label)"),
        }) {
            await Assert.That(method).DoesNotContain("AnyAsync");
            var validationAt = method.IndexOf(validationCall, StringComparison.Ordinal);
            var queryAt = method.IndexOf(".SingleOrDefaultAsync", StringComparison.Ordinal);
            await Assert.That(validationAt).IsGreaterThanOrEqualTo(0);
            await Assert.That(queryAt).IsGreaterThan(validationAt);
            var entityQuery = method[queryAt..method.IndexOf('\n', queryAt)];
            await Assert.That(entityQuery).DoesNotContain("label.Length");
        }
        foreach (var validate in new[] { validateBefore, validateAfter }) {
            await Assert.That(validate).Contains("DomainFailure.Required(\"'label' is required.\", \"Ledger.");
        }
        await Assert.That(validateBefore).Contains("if (!(label.Length > 0))");
        await Assert.That(validateAfter).DoesNotContain("label.Length");
        await Assert.That(addBefore).DoesNotContain("GuardState(");
        await Assert.That(addAfter).DoesNotContain("GuardState(");
        await Assert.That(addBefore).Contains("entity.__AddBeforeWithFacts(label, new LedgerAddBeforeFacts(loaded.NoEntriesCode))");
        await Assert.That(addAfter).Contains("entity.__AddAfterWithFacts(label, new LedgerAddAfterFacts(loaded.NoEntriesCode))");

        var scenario = ParityScenario.FromDsl(GuardClientFixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal), "GuardClientParity");
        var (simulate, _) = scenario.Run(side => {
            var created = side.Create("Ledger")!;
            side.Use(created);
            side.Invoke("AddBefore", ("label", null));
            side.Invoke("AddAfter", ("label", null));
        });
        await Assert.That(simulate[^2].FailureKind).IsEqualTo("Required");
        await Assert.That(simulate[^2].FailurePath).IsEqualTo("Ledger.AddBefore");
        await Assert.That(simulate[^2].FailureGuard).IsNull();
        await Assert.That(simulate[^2].Message).IsEqualTo("'label' is required.");
        await Assert.That(simulate[^1].FailureKind).IsEqualTo("Required");
        await Assert.That(simulate[^1].FailurePath).IsEqualTo("Ledger.AddAfter");
        await Assert.That(simulate[^1].FailureGuard).IsNull();

        object beforeResult, afterResult;
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "LedgerActions");
            beforeResult = await InvokeHandler(actions, "AddBeforeAsync", ledgerId, null);
            afterResult = await InvokeHandler(actions, "AddAfterAsync", ledgerId, null);
        }
        foreach (var (result, expectedPath, expectedMessage) in new[] {
            (beforeResult, "Ledger.AddBefore", "'AddBefore' blocked by guard 'Length(label) > 0'."),
            (afterResult, "Ledger.AddAfter", "'AddAfter' blocked by guard 'Length(label) > 0'."),
        }) {
            await Assert.That(Succeeded(result)).IsFalse();
            await Assert.That(FailureKindOf(result)).IsEqualTo("Required");
            await Assert.That(FailureProperty(result, "ElementPath")).IsEqualTo(expectedPath);
            await Assert.That(FailureProperty(result, "Message")).IsEqualTo("'label' is required.");
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Entries")).IsEqualTo("0");
    }

    [Test]
    public async Task GuardOrder_MixedClientAndState_MatchesSimulator_AndUsesOneFailureRead() {
        using var model = EfModel.Create(GuardClientFixture, "GuardOrderSql").EnsureSchema();
        var closed = GeneratedEntity.Create(model, "Ledger", ("status", "closed"));
        var open = GeneratedEntity.Create(model, "Ledger", ("status", "open"));
        model.Db.AddRange(closed, open);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        var closedId = Text(closed, "Id")!;
        var openId = Text(open, "Id")!;

        var scenario = ParityScenario.FromDsl(GuardClientFixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal), "GuardOrderParity");
        var (simulate, _) = scenario.Run(side => {
            var created = side.Create("Ledger", ("status", "closed"))!;
            side.Use(created);
            side.Invoke("AddBefore", ("label", ""));
            side.Invoke("AddAfter", ("label", ""));
            var opened = side.Create("Ledger", ("status", "open"))!;
            side.Use(opened);
            side.Invoke("AddAfter", ("label", ""));
            side.Invoke("AddBefore", ("label", "dup"));
            side.Invoke("AddBefore", ("label", "dup"));
        });

        // A parameter guard before any state guard fails without touching the database.
        var beforeRecorder = new CommandRecorder();
        object beforeFailure;
        using (var context = NewContextWith(model, beforeRecorder)) {
            var actions = NewHandler(model, context, "LedgerActions");
            beforeFailure = await InvokeHandler(actions, "AddBeforeAsync", closedId, "");
        }
        await Assert.That(beforeRecorder.Readers.Count).IsEqualTo(0);
        await Assert.That(Succeeded(beforeFailure)).IsFalse();
        await Assert.That(FailureKindOf(beforeFailure)).IsEqualTo(simulate[^7].FailureKind);
        await Assert.That(FailureProperty(beforeFailure, "ElementPath")).IsEqualTo(simulate[^7].FailurePath);
        await Assert.That(FailureProperty(beforeFailure, "Guard")).IsEqualTo(simulate[^7].FailureGuard);
        await Assert.That(FailureProperty(beforeFailure, "Message")).IsEqualTo(simulate[^7].Message);

        // The state guard precedes the parameter guard: status failure wins from the single entity load.
        var afterRecorder = new CommandRecorder();
        object afterFailure;
        using (var context = NewContextWith(model, afterRecorder)) {
            var actions = NewHandler(model, context, "LedgerActions");
            afterFailure = await InvokeHandler(actions, "AddAfterAsync", closedId, "");
        }
        await Assert.That(afterRecorder.Readers.Count).IsEqualTo(1);
        await Assert.That(Succeeded(afterFailure)).IsFalse();
        await Assert.That(FailureKindOf(afterFailure)).IsEqualTo(simulate[^6].FailureKind);
        await Assert.That(FailureProperty(afterFailure, "ElementPath")).IsEqualTo(simulate[^6].FailurePath);
        await Assert.That(FailureProperty(afterFailure, "Guard")).IsEqualTo(simulate[^6].FailureGuard);
        await Assert.That(FailureProperty(afterFailure, "Guard")).Contains("status");
        await Assert.That(FailureProperty(afterFailure, "Message")).IsEqualTo(simulate[^6].Message);

        // The state guard passes and the parameter guard fails in the entity method after one load.
        var openRecorder = new CommandRecorder();
        object openFailure;
        using (var context = NewContextWith(model, openRecorder)) {
            var actions = NewHandler(model, context, "LedgerActions");
            openFailure = await InvokeHandler(actions, "AddAfterAsync", openId, "");
        }
        await Assert.That(openRecorder.Readers.Count).IsEqualTo(1);
        await Assert.That(Succeeded(openFailure)).IsFalse();
        await Assert.That(FailureKindOf(openFailure)).IsEqualTo(simulate[^3].FailureKind);
        await Assert.That(FailureProperty(openFailure, "ElementPath")).IsEqualTo(simulate[^3].FailurePath);
        await Assert.That(FailureProperty(openFailure, "Guard")).IsEqualTo(simulate[^3].FailureGuard);
        await Assert.That(FailureProperty(openFailure, "Message")).IsEqualTo(simulate[^3].Message);
        await Assert.That(FailureProperty(openFailure, "Guard")).Contains("Length(label)");

        // A collection guard failure is reported by the entity method from the same single load.
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "LedgerActions");
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddBeforeAsync", openId, "dup"))).IsTrue();
        }
        var duplicateRecorder = new CommandRecorder();
        object duplicateFailure;
        using (var context = NewContextWith(model, duplicateRecorder)) {
            var actions = NewHandler(model, context, "LedgerActions");
            duplicateFailure = await InvokeHandler(actions, "AddBeforeAsync", openId, "dup");
        }
        await Assert.That(duplicateRecorder.Readers.Count).IsEqualTo(1);
        await Assert.That(Succeeded(duplicateFailure)).IsFalse();
        await Assert.That(FailureKindOf(duplicateFailure)).IsEqualTo(simulate[^1].FailureKind);
        await Assert.That(FailureProperty(duplicateFailure, "Guard")).IsEqualTo(simulate[^1].FailureGuard);
        await Assert.That(FailureProperty(duplicateFailure, "Guard")).Contains("none entries");

        // A missing row reports MissingTarget from the single load, never a guard failure.
        var missingRecorder = new CommandRecorder();
        object missingFailure;
        using (var context = NewContextWith(model, missingRecorder)) {
            var actions = NewHandler(model, context, "LedgerActions");
            missingFailure = await InvokeHandler(actions, "AddAfterAsync", "led_missing", "valid");
        }
        await Assert.That(missingRecorder.Readers.Count).IsEqualTo(1);
        await Assert.That(Succeeded(missingFailure)).IsFalse();
        await Assert.That(FailureKindOf(missingFailure)).IsEqualTo("MissingTarget");
        await Assert.That(FailureProperty(missingFailure, "Message")).IsEqualTo("Ledger not found.");
    }

    [Test]
    public async Task ArithmeticPolicyQuery_RewritesToOverflowSafeSql_AtIntegerBoundaries() {
        using var model = EfModel.Create(ArithmeticGuardFixture, "GuardArithmeticPolicy").EnsureSchema();
        var ordinary = GeneratedEntity.Create(model, "MigrationStep", ("fromVersion", 1L), ("toVersion", 2L));
        var gap = GeneratedEntity.Create(model, "MigrationStep", ("fromVersion", 1L), ("toVersion", 3L));
        var edge = GeneratedEntity.Create(model, "MigrationStep",
            ("fromVersion", long.MaxValue - 1), ("toVersion", long.MaxValue));
        var overflow = GeneratedEntity.Create(model, "MigrationStep",
            ("fromVersion", long.MaxValue), ("toVersion", long.MaxValue));
        var equal = GeneratedEntity.Create(model, "MigrationStep", ("fromVersion", 2L), ("toVersion", 2L));
        model.Db.Add(ordinary);
        model.Db.Add(gap);
        model.Db.Add(edge);
        model.Db.Add(overflow);
        model.Db.Add(equal);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var source = HandlerSource(ArithmeticGuardFixture, "GuardArithmeticHandlers.cs");
        var advances = MethodSource(source, "AdvancesAsync(string id", "\n    }\n");
        await Assert.That(advances).Contains("x.FromVersion == x.ToVersion - 1L");
        await Assert.That(advances).DoesNotContain("x.FromVersion + 1L");
        var fits = MethodSource(source, "FitsAsync(string id", "\n    }\n");
        await Assert.That(fits).Contains("x.FromVersion <= x.ToVersion - 1L");
        await Assert.That(fits).DoesNotContain("x.FromVersion + 1L");

        using var context = model.NewContext();
        var queries = NewHandler(model, context, "MigrationStepQueries");
        foreach (var (entity, advancesExpected, fitsExpected) in new[] {
            (ordinary, true, true),
            (gap, false, true),
            (edge, true, true),
            (overflow, false, false),
            (equal, false, false),
        }) {
            var advancesResult = await InvokeHandler(queries, "AdvancesAsync", Text(entity, "Id")!);
            await Assert.That(Succeeded(advancesResult)).IsTrue();
            await Assert.That((bool)ResultValue(advancesResult)!).IsEqualTo(advancesExpected)
                .Because($"Advances fromVersion/toVersion boundary for {Text(entity, "Id")}");
            var fitsResult = await InvokeHandler(queries, "FitsAsync", Text(entity, "Id")!);
            await Assert.That(Succeeded(fitsResult)).IsTrue();
            await Assert.That((bool)ResultValue(fitsResult)!).IsEqualTo(fitsExpected)
                .Because($"Fits fromVersion/toVersion boundary for {Text(entity, "Id")}");
        }
    }

    [Test]
    public async Task ArithmeticActionGuards_AtLimitEdgesAndIntegerMaximum_MatchCheckedSemantics() {
        using var model = EfModel.Create(ArithmeticGuardFixture, "GuardArithmeticActions").EnsureSchema();
        var atMax = GeneratedEntity.Create(model, "Entitlement",
            ("limit", long.MaxValue), ("used", 0L));
        var capped = GeneratedEntity.Create(model, "Entitlement", ("limit", 10L), ("used", 7L));
        var ledgerAtMax = GeneratedEntity.Create(model, "UsageLedger",
            ("total", 0L), ("entitlement", atMax));
        var ledgerCapped = GeneratedEntity.Create(model, "UsageLedger",
            ("total", 7L), ("entitlement", capped));
        model.Db.AddRange(atMax, capped, ledgerAtMax, ledgerCapped);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var entitySource = HandlerSource(ArithmeticGuardFixture, "Entitlement.cs");
        await Assert.That(entitySource).Contains("ArithmeticOverflow.AddOverflows(");

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "EntitlementActions");
            // used + quantity == limit at the integer maximum succeeds; the next unit overflows and fails closed.
            var exact = await InvokeHandler(actions, "AddUsageAsync", Text(atMax, "Id")!, long.MaxValue);
            await Assert.That(Succeeded(exact)).IsTrue();
            var overflow = await InvokeHandler(actions, "AddUsageAsync", Text(atMax, "Id")!, 1L);
            await Assert.That(Succeeded(overflow)).IsFalse();
            await Assert.That(FailureKindOf(overflow)).IsEqualTo("Arithmetic");

            var overLimit = await InvokeHandler(actions, "AddUsageAsync", Text(capped, "Id")!, 4L);
            await Assert.That(Succeeded(overLimit)).IsFalse();
            await Assert.That(FailureKindOf(overLimit)).IsEqualTo("Policy");
            var reachesLimit = await InvokeHandler(actions, "AddUsageAsync", Text(capped, "Id")!, 3L);
            await Assert.That(Succeeded(reachesLimit)).IsTrue();

            var stepEdge = await InvokeHandler(actions, "StepAsync", Text(capped, "Id")!, 1000L, 1001L);
            await Assert.That(Succeeded(stepEdge)).IsTrue();
            var stepGap = await InvokeHandler(actions, "StepAsync", Text(capped, "Id")!, 1000L, 1002L);
            await Assert.That(Succeeded(stepGap)).IsFalse();
            await Assert.That(FailureKindOf(stepGap)).IsEqualTo("Policy");

            var ledgerActions = NewHandler(model, context, "UsageLedgerActions");
            var ledgerExact = await InvokeHandler(ledgerActions, "RecordUsageAsync", Text(ledgerAtMax, "Id")!, long.MaxValue);
            await Assert.That(Succeeded(ledgerExact)).IsTrue();
            var ledgerOverflow = await InvokeHandler(ledgerActions, "RecordUsageAsync", Text(ledgerAtMax, "Id")!, 1L);
            await Assert.That(Succeeded(ledgerOverflow)).IsFalse();
            await Assert.That(FailureKindOf(ledgerOverflow)).IsEqualTo("Arithmetic");
            var ledgerOver = await InvokeHandler(ledgerActions, "RecordUsageAsync", Text(ledgerCapped, "Id")!, 4L);
            await Assert.That(Succeeded(ledgerOver)).IsFalse();
            await Assert.That(FailureKindOf(ledgerOver)).IsEqualTo("Policy");
            var ledgerReachesLimit = await InvokeHandler(ledgerActions, "RecordUsageAsync", Text(ledgerCapped, "Id")!, 3L);
            await Assert.That(Succeeded(ledgerReachesLimit)).IsTrue();
        }

        await Assert.That(Scalar(model, "SELECT \"Used\" FROM \"Entitlements\" WHERE \"Used\" = 9223372036854775807")).IsEqualTo("9223372036854775807");
        await Assert.That(Scalar(model, "SELECT \"Total\" FROM \"UsageLedgers\" WHERE \"Total\" = 9223372036854775807")).IsEqualTo("9223372036854775807");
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
