using System.Reflection;

using Microsoft.EntityFrameworkCore;

using Poly.Compilation;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// Wave 10 generated-C# correctness: #1643 keeps a collection-item property ahead of a same-named
/// action parameter in SQL guards/filtered Includes/guard-state projection/re-query, and #1644
/// normalizes DateTime parameters and stored state through DateTimeInstant.ToUtc so the handler,
/// entity method, SQLite reload and simulator agree on Local and Unspecified inputs.
/// </summary>
public sealed class Wave10GeneratedParityIntegrationTests {
    private const string ScopePrecedenceFixture = """
        domain ScopePrecedence
        uses sqlite

        Row: public entity {
          factPresent: Boolean default(false)
          ledger: Ledger
        }

        Ledger: public entity key(Id) {
          Id: Text unique prefixed("led_")
          rows: many Row
          NoPresent: policy { none rows where factPresent == true }
          AddRow: public action (factPresent: Boolean)
            require NoPresent
          {
            create in rows { factPresent: factPresent }
          }
        }
        """;

    private const string GuardInstantFixture = """
        domain GuardInstant
        uses temporal
        uses sqlite

        Record: public entity key(Id) {
          Id: Text unique prefixed("rec_")
          storedAt: DateTime
          Check: public action (fromAt: DateTime, toAt: DateTime)
            require fromAt < toAt
          {
            assign storedAt to fromAt
          }
          SetAt: public action (at: DateTime) {
            assign storedAt to at
          }
        }
        """;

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

    private static bool Succeeded(object result) =>
        (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;

    private static string? FailureKindOf(object result) =>
        result.GetType().GetProperty("Error")!.GetValue(result)?.GetType().GetProperty("Kind")!.GetValue(
            result.GetType().GetProperty("Error")!.GetValue(result))?.ToString();

    private static string? FailureText(object result, string member) =>
        result.GetType().GetProperty("Error")!.GetValue(result)?.GetType().GetProperty(member)!.GetValue(
            result.GetType().GetProperty("Error")!.GetValue(result)) as string;

    private static string Source(string dsl, string fileName) {
        var result = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(dsl, "Fixture.poly");
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        return result.Files.Single(file => file.FileName == fileName).Source;
    }

    private static string MethodSource(string source, string signature, string nextSignature) {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        if (start < 0)
            throw new InvalidOperationException($"Could not locate {signature}.");
        var end = source.IndexOf(nextSignature, start, StringComparison.Ordinal);
        return source[start..(end < 0 ? source.Length : end)];
    }

    private static int Count(string text, string value) {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal); index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    private static DateTime Normalize(DateTime value) => value.Kind switch {
        DateTimeKind.Local => value.ToUniversalTime(),
        DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        _ => value,
    };

    /// <summary>
    /// A Local and an Unspecified DateTime whose raw ticks say <c>from &lt; to</c> is false while
    /// <c>DateTimeInstant.ToUtc(from) &lt; DateTimeInstant.ToUtc(to)</c> is true. The pair therefore
    /// distinguishes a normalized guard from a raw Ticks comparison on any non-UTC machine zone.
    /// </summary>
    private static (DateTime From, DateTime To) RawFalseInstantTruePair() {
        var localClock = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Local);
        var offsetTicks = TimeZoneInfo.Local.GetUtcOffset(localClock).Ticks;
        if (offsetTicks > 0) {
            var from = localClock;
            var to = DateTime.SpecifyKind(
                new DateTime(localClock.Ticks - offsetTicks / 2, DateTimeKind.Unspecified), DateTimeKind.Unspecified);
            return (from, to);
        }
        if (offsetTicks < 0) {
            var to = localClock;
            var from = DateTime.SpecifyKind(
                new DateTime(localClock.Ticks + (-offsetTicks) / 2, DateTimeKind.Unspecified), DateTimeKind.Unspecified);
            return (from, to);
        }
        return (localClock, DateTime.SpecifyKind(localClock.AddHours(1), DateTimeKind.Unspecified));
    }

    [Test]
    public async Task CollectionItemProperty_WinsOverSameNamedActionParameter_InGuardSqlAndBehavior() {
        var source = Source(ScopePrecedenceFixture, "ScopePrecedenceHandlers.cs");
        var add = MethodSource(source, "AddRowAsync(string id", "\n    }\n");
        await Assert.That(Count(add, "guardItem.FactPresent")).IsEqualTo(1);
        await Assert.That(Count(add, "item0.FactPresent")).IsEqualTo(0);
        await Assert.That(add).DoesNotContain("factPresent == true");
        await Assert.That(add).DoesNotContain("GuardState(");
        await Assert.That(add).Contains(".Include(x => x.Rows.Where(guardItem => guardItem.FactPresent).Take(1))");
        await Assert.That(add).DoesNotContain(".Include(x => x.Rows)");
        await Assert.That(add).Contains("entity.AddRow(factPresent)");

        using var model = EfModel.Create(ScopePrecedenceFixture, "ScopePrecedence").EnsureSchema();
        var ledger = GeneratedEntity.Create(model, "Ledger");
        var ledgerId = (string)GeneratedEntity.Property(ledger, "Id")!;
        model.Db.Add(ledger);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "LedgerActions");
            var present = await InvokeHandler(actions, "AddRowAsync", ledgerId, true);
            await Assert.That(Succeeded(present)).IsTrue()
                .Because($"a first true row is allowed by NoPresent: {FailureText(present, "Message")}");
        }
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "LedgerActions");
            var refused = await InvokeHandler(actions, "AddRowAsync", ledgerId, false);
            await Assert.That(Succeeded(refused)).IsFalse()
                .Because("NoPresent reads the existing row's FactPresent=true, not the action parameter false");
            await Assert.That(FailureKindOf(refused)).IsEqualTo("Policy");
            await Assert.That(FailureText(refused, "Guard")).IsEqualTo("NoPresent");
        }
        using (var command = model.Connection.CreateCommand()) {
            command.CommandText = "SELECT COUNT(*) FROM Rows";
            await Assert.That(Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture))
                .IsEqualTo(1L);
        }

        var scenario = ParityScenario.FromDsl(
            ScopePrecedenceFixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal),
            "ScopePrecedenceParity");
        var (simulate, printed) = scenario.Run(side => {
            var created = side.Create("Ledger")!;
            side.Use(created);
            side.Invoke("AddRow", ("factPresent", true));
            side.Invoke("AddRow", ("factPresent", false));
        });
        var differences = ParityScenario.Differences(simulate, printed)
            .Where(difference => !difference.Contains("'Id' differs", StringComparison.Ordinal))
            .ToList();
        await Assert.That(differences).IsEmpty();
        await Assert.That(simulate[^2].Success).IsTrue();
        await Assert.That(simulate[^1].Success).IsFalse();
        await Assert.That(simulate[^1].FailureKind).IsEqualTo("Policy");
        await Assert.That(simulate[^1].FailureGuard).IsEqualTo("NoPresent");
    }

    [Test]
    public async Task ClientGuard_DateTimeParameters_NormalizeThroughToUtc_AndMatchEntityMethod() {
        var handlers = Source(GuardInstantFixture, "GuardInstantHandlers.cs");
        var checkHandler = MethodSource(handlers, "CheckAsync(string id", "\n    }\n");
        await Assert.That(checkHandler).Contains("Record.__ValidateCheck(fromAt, toAt)");
        await Assert.That(checkHandler).DoesNotContain("if (!(fromAt < toAt))");
        await Assert.That(checkHandler).DoesNotContain("DateTimeInstant.ToUtc");

        var record = Source(GuardInstantFixture, "Record.cs");
        await Assert.That(record).Contains("DateTimeInstant.ToUtc(fromAt) < DateTimeInstant.ToUtc(toAt)");
        await Assert.That(record).Contains("this.StoredAt = DateTimeInstant.ToUtc(storedAt)");
        await Assert.That(record).Contains("this.StoredAt = DateTimeInstant.ToUtc(fromAt)");

        var (from, to) = RawFalseInstantTruePair();
        using var model = EfModel.Create(GuardInstantFixture, "GuardInstant").EnsureSchema();
        var created = GeneratedEntity.Create(model, "Record",
            ("storedAt", new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc)));
        var id = (string)GeneratedEntity.Property(created, "Id")!;
        await Assert.That(((DateTime)GeneratedEntity.Property(created, "StoredAt")!).Kind).IsEqualTo(DateTimeKind.Utc);
        model.Db.Add(created);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "RecordActions");
            var result = await InvokeHandler(actions, "CheckAsync", id, from, to);
            await Assert.That(Succeeded(result)).IsTrue()
                .Because($"the UTC instants satisfy fromAt < toAt: {FailureText(result, "Message")}");
        }
        using (var context = model.NewContext()) {
            var loaded = GeneratedEntity.LoadSingle(model, context, "Record");
            var direct = GeneratedEntity.InvokeResult(model, loaded, "Check", ("fromAt", from), ("toAt", to));
            await Assert.That(Succeeded(direct)).IsTrue();
            var stored = (DateTime)GeneratedEntity.Property(loaded, "StoredAt")!;
            await Assert.That(stored).IsEqualTo(Normalize(from));
            await Assert.That(stored.Kind).IsEqualTo(DateTimeKind.Utc);
        }

        var scenario = ParityScenario.FromDsl(
            GuardInstantFixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal),
            "GuardInstantParity");
        var localInput = new DateTime(2026, 12, 2, 9, 30, 0, DateTimeKind.Local);
        var unspecifiedInput = new DateTime(2026, 12, 2, 15, 45, 0, DateTimeKind.Unspecified);
        var (simulate, printed) = scenario.Run(side => {
            var recordInstance = side.Create("Record", ("storedAt", localInput))!;
            side.Use(recordInstance);
            side.Invoke("Check", ("fromAt", from), ("toAt", to));
            side.Invoke("SetAt", ("at", unspecifiedInput));
        });
        var differences = ParityScenario.Differences(simulate, printed)
            .Where(difference => !difference.Contains("'Id' differs", StringComparison.Ordinal))
            .ToList();
        await Assert.That(differences).IsEmpty();
        await Assert.That(simulate[^2].Success).IsTrue();
        await Assert.That(simulate[^2].State["storedAt"]).IsEqualTo(Normalize(from).ToString());
        await Assert.That(simulate[^1].Success).IsTrue();
        await Assert.That(simulate[^1].State["storedAt"]).IsEqualTo(Normalize(unspecifiedInput).ToString());
    }

    [Test]
    public async Task DomainFactoryAndAssignment_NormalizeDateTime_AndSqliteReloadMatchesSimulator() {
        using var model = EfModel.Create(GuardInstantFixture, "GuardInstantState").EnsureSchema();
        var local = new DateTime(2026, 12, 3, 8, 15, 0, DateTimeKind.Local);
        var unspecified = new DateTime(2026, 12, 3, 14, 45, 0, DateTimeKind.Unspecified);

        // Factory boundary: the just-created in-memory entity already holds the UTC instant.
        var created = GeneratedEntity.Create(model, "Record", ("storedAt", local));
        var id = (string)GeneratedEntity.Property(created, "Id")!;
        var factoryStored = (DateTime)GeneratedEntity.Property(created, "StoredAt")!;
        await Assert.That(factoryStored).IsEqualTo(Normalize(local));
        await Assert.That(factoryStored.Kind).IsEqualTo(DateTimeKind.Utc);
        model.Db.Add(created);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var reloaded = GeneratedEntity.LoadSingle(model, context, "Record");
            var stored = (DateTime)GeneratedEntity.Property(reloaded, "StoredAt")!;
            await Assert.That(stored).IsEqualTo(Normalize(local));
            await Assert.That(stored.Kind).IsEqualTo(DateTimeKind.Utc);
        }

        // Action assignment boundary: SetAt normalizes before save, and the reloaded row agrees.
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "RecordActions");
            var result = await InvokeHandler(actions, "SetAtAsync", id, unspecified);
            await Assert.That(Succeeded(result)).IsTrue()
                .Because($"SetAt failed: {FailureText(result, "Message")}");
        }
        using (var context = model.NewContext()) {
            var reloaded = GeneratedEntity.LoadSingle(model, context, "Record");
            var stored = (DateTime)GeneratedEntity.Property(reloaded, "StoredAt")!;
            await Assert.That(stored).IsEqualTo(Normalize(unspecified));
            await Assert.That(stored.Kind).IsEqualTo(DateTimeKind.Utc);
        }

        // Direct entity action with a Local value normalizes the same way.
        using (var context = model.NewContext()) {
            var loaded = GeneratedEntity.LoadSingle(model, context, "Record");
            var result = GeneratedEntity.InvokeResult(model, loaded, "SetAt", ("at", local));
            await Assert.That(Succeeded(result)).IsTrue();
            var stored = (DateTime)GeneratedEntity.Property(loaded, "StoredAt")!;
            await Assert.That(stored).IsEqualTo(Normalize(local));
            await Assert.That(stored.Kind).IsEqualTo(DateTimeKind.Utc);
        }
    }
}
