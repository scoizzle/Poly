using System.Reflection;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

using Poly.Compilation;
using Poly.DomainModeling.Compile;
using Poly.Extensions.CSharp;
using Poly.Extensions.Product;
using Poly.Extensions.Storage;
using Poly.Extensions.Storage.MySql;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// Wave 9 slice 4 (#1626/#1628): scoped uniqueness guards become database composite unique indexes
/// and typed Unique failures, entity collection guards stay enforced on loaded relevant rows, and
/// staged/compound/count/arithmetic guards lower without unbounded collection loads.
/// </summary>
public sealed class Wave9Slice4IntegrationTests {
    private const string ScopedFixture = """
        domain Wave9Scoped
        uses sqlite

        Meter: public enum { Documents, Writes }

        Tenant: public entity key(Id) {
          Id: Text unique prefixed("ten_")
          entitlements: many Entitlement
          GrantEntitlement: public action (meterKind: Meter, limit: Number)
            require none entitlements where meter == meterKind
          {
            create in entitlements { meter: meterKind  limit: limit }
          }
        }

        Entitlement: public entity key(Id) {
          Id: Text unique prefixed("ent_")
          meter: Meter
          limit: Number
          tenant: Tenant
        }
        """;

    private const string StagedFixture = """
        domain Wave9Staged
        uses sqlite

        Plan: public entity key(Id) {
          Id: Text unique prefixed("pln_")
          rows: many Row
          Open: stage {
            AddRow: public action (rowName: Text)
              require none rows where name == rowName
            {
              create in rows { name: rowName }
            }
            Close: public action { transition to Closed }
          }
          Closed: stage { }
        }

        Row: public entity {
          name: Text length(1, 40)
          plan: Plan
        }
        """;

    private const string CountArithmeticFixture = """
        domain Wave9Count
        uses sqlite

        Item: public entity {
          active: Boolean default(false)
          counter: Counter
        }

        Counter: public entity key(Id) {
          Id: Text unique prefixed("cnt_")
          total: Number range(0, 100) default(0)
          items: many Item
          Add: public action (flag: Boolean)
            require total + 1 <= 100
            require count items where active == true < 2
          {
            create in items { active: flag }
            assign total to total + 1
          }
          Bump: public action (delta: Number)
            require total + delta <= 100
          {
            assign total to total + delta
          }
          ExactCount: public action (expected: Number)
            require count items == expected
          {
            assign total to total
          }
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

    private sealed class RunCompetingOnSave(Func<Task> compete) : SaveChangesInterceptor {
        private bool _ran;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) {
            if (!_ran) {
                _ran = true;
                await compete();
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
            if (i < args.Length) {
                call[i] = args[i];
            }
            else if (parameters[i].HasDefaultValue) {
                call[i] = parameters[i].DefaultValue;
            }
            else if (parameters[i].ParameterType == typeof(CancellationToken)) {
                call[i] = CancellationToken.None;
            }
            else {
                throw new InvalidOperationException($"Missing argument {parameters[i].Name} for {methodName}.");
            }
        }
        var task = (Task)method.Invoke(handler, call)!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static bool Succeeded(object result) =>
        (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;

    private static object? Failure(object result) =>
        result.GetType().GetProperty("Error")!.GetValue(result);

    private static string? FailureKindOf(object result) =>
        Failure(result)?.GetType().GetProperty("Kind")!.GetValue(Failure(result))?.ToString();

    private static string? FailureText(object result, string member) =>
        Failure(result)?.GetType().GetProperty(member)!.GetValue(Failure(result)) as string;

    private static object EnumValue(EfModel model, string typeName, string member) =>
        Enum.Parse(model.Assembly.GetTypes().Single(t => t.Name == typeName), member);

    private static string Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    private static string HandlerSource(string dsl, string fileName) {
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

    [Test]
    public async Task ScopedUniqueness_EmitsCompositeUniqueIndex_AndEntityAndHandlerRefuseDuplicates() {
        using var model = EfModel.Create(ScopedFixture, "Wave9Scoped").EnsureSchema();
        var entitlementEntity = model.Entity("Entitlement");
        var fk = model.Fk("Entitlement", "Tenant");
        var fkProperty = fk.Properties.Single().Name;
        var composite = entitlementEntity.GetIndexes()
            .Where(index => index.IsUnique && index.Properties.Count > 1)
            .ToList();
        await Assert.That(composite.Count).IsEqualTo(1);
        await Assert.That(composite[0].Properties.Select(property => property.Name).ToList())
            .IsEquivalentTo(new[] { "Meter", fkProperty });

        var tenant = GeneratedEntity.Create(model, "Tenant");
        var tenantId = (string)GeneratedEntity.Property(tenant, "Id")!;
        var documents = EnumValue(model, "Meter", "Documents");
        model.Db.Add(tenant);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TenantActions");
            var granted = await InvokeHandler(actions, "GrantEntitlementAsync", tenantId, documents, 10L);
            await Assert.That(Succeeded(granted)).IsTrue();
            var duplicate = await InvokeHandler(actions, "GrantEntitlementAsync", tenantId, documents, 20L);
            await Assert.That(Succeeded(duplicate)).IsFalse();
            await Assert.That(FailureKindOf(duplicate)).IsEqualTo("Policy");
            await Assert.That(FailureText(duplicate, "ElementPath")).IsEqualTo("Tenant.GrantEntitlement");
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Entitlements")).IsEqualTo("1");

        // Direct entity calls enforce the collection invariant on the loaded child rows.
        using (var context = model.NewContext()) {
            var loaded = GeneratedEntity.LoadWithInclude(model, context, "Tenant", "Entitlements");
            var direct = GeneratedEntity.InvokeResult(model, loaded, "GrantEntitlement",
                ("meterKind", documents), ("limit", 30L));
            await Assert.That(Succeeded(direct)).IsFalse();
            await Assert.That(FailureKindOf(direct)).IsEqualTo("Policy");
            await Assert.That(FailureText(direct, "ElementPath")).IsEqualTo("Tenant.GrantEntitlement");
        }
    }

    [Test]
    [Arguments("sqlserver")]
    [Arguments("mysql")]
    public async Task ScopedUniqueness_UnindexableColumn_SkipsDerivedIndexAndHandlerRemainsFailClosed(string provider) {
        var dsl = """
            domain Wave9Unindexable
            uses PROVIDER

            Ledger: public entity key(Id) {
              Id: Text unique prefixed("led_") column("Id", "varchar(50)")
              entries: many Entry
              AddEntry: public action (codeText: Text)
                require none entries where code == codeText
              {
                create in entries { code: codeText }
              }
            }

            Entry: public entity key(Id) {
              Id: Text unique prefixed("ent_") column("Id", "varchar(50)")
              code: Text
              ledger: Ledger
            }
            """.Replace("PROVIDER", provider, StringComparison.Ordinal);
        CompileResult result;
        if (provider == "mysql") {
            var catalog = new LibraryCatalog()
                .With(new StorageFacetLibrary())
                .With(new MySqlLibrary(new DbContextArtifactContributor()))
                .WithTargetTypeSystem(CSharpTypeSystem.Shared);
            result = new PolyCompiler(catalog, SessionOptions.Bare(catalog)).Compile(dsl, "mysql.poly");
        }
        else {
            result = new PolyCompiler(ProductCatalog.Catalog,
                    new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
                .Compile(dsl, "Fixture.poly");
        }
        await Assert.That(result.Succeeded).IsTrue()
            .Because(string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        await Assert.That(result.Diagnostics.Any(d => d.IsError && d.Code == "DMSTG004")).IsFalse();
        var contextSource = result.Files!.Single(file => file.FileName.EndsWith("DbContext.cs", StringComparison.Ordinal)).Source;
        await Assert.That(contextSource).DoesNotContain("HasIndex(\"Code\"");

        // SQL Server's generated handler LINQ needs the SQL Server provider's EF.Functions.DataLength,
        // which the SQLite test host cannot bind; MySQL's provider-neutral handler runs here.
        if (provider != "mysql")
            return;
        using var model = EfModel.CreateFromFiles(result.Files).EnsureSchema();
        await Assert.That(model.Entity("Entry").GetIndexes()
            .Any(index => index.IsUnique && index.Properties.Count > 1)).IsFalse();

        var ledger = GeneratedEntity.Create(model, "Ledger");
        var ledgerId = (string)GeneratedEntity.Property(ledger, "Id")!;
        model.Db.Add(ledger);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        // The entity/loaded-data guard still refuses a duplicate sequentially.
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "LedgerActions");
            var first = await InvokeHandler(actions, "AddEntryAsync", ledgerId, "a");
            await Assert.That(Succeeded(first)).IsTrue();
            var duplicate = await InvokeHandler(actions, "AddEntryAsync", ledgerId, "a");
            await Assert.That(Succeeded(duplicate)).IsFalse();
            await Assert.That(FailureKindOf(duplicate)).IsEqualTo("Policy");
        }

        // Two racing handlers: the second commits while the first is saving; parent optimistic
        // concurrency refuses the stale save and its child insert rolls back, leaving one row.
        async Task Compete() {
            using var other = model.NewContext();
            var raced = await InvokeHandler(NewHandler(model, other, "LedgerActions"), "AddEntryAsync", ledgerId, "b");
            await Assert.That(Succeeded(raced)).IsTrue();
        }
        using (var context = NewContextWithInterceptor(model, new RunCompetingOnSave(Compete))) {
            var raced = await InvokeHandler(NewHandler(model, context, "LedgerActions"), "AddEntryAsync", ledgerId, "b");
            await Assert.That(Succeeded(raced)).IsFalse();
            await Assert.That(FailureKindOf(raced)).IsEqualTo("Conflict");
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Entries")).IsEqualTo("2");
    }

    private const string RenameFixture = """
        domain Wave9Rename
        uses sqlite

        Entry: public entity key(Id) {
          Id: Text unique prefixed("ent_")
          code: Text default("")
          ledger: Ledger
          Rename: public action (newCode: Text) {
            assign code to newCode
          }
        }

        Ledger: public entity key(Id) {
          Id: Text unique prefixed("led_")
          entries: many Entry
          AddEntry: public action (label: Text)
            require none entries where code == label
          {
            create in entries { code: label }
          }
        }
        """;

    [Test]
    public async Task ScopedUniqueIndex_ChildRenameTheDomainAllows_HandlerAgreesWithSimulator() {
        var scenario = ParityScenario.FromDsl(
            RenameFixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal),
            "Wave9RenameParity");
        var (simulate, printed) = scenario.Run(side => {
            var ledger = side.Create("Ledger");
            side.Use(ledger);
            side.Invoke("AddEntry", ("label", "a"));
            side.Invoke("AddEntry", ("label", "b"));
            side.UseLinked("entries", 1);
            side.Invoke("Rename", ("newCode", "a"));
        });
        var differences = ParityScenario.Differences(simulate, printed)
            .Where(difference => !difference.Contains("'Id' differs", StringComparison.Ordinal))
            .ToList();
        await Assert.That(differences).IsEmpty();
        await Assert.That(simulate[^1].Success).IsTrue();

        using var model = EfModel.Create(RenameFixture, "Wave9Rename").EnsureSchema();
        await Assert.That(model.Entity("Entry").GetIndexes()
            .Any(index => index.IsUnique && index.Properties.Count > 1)).IsFalse();
        var ledgerEntity = GeneratedEntity.Create(model, "Ledger");
        var ledgerId = (string)GeneratedEntity.Property(ledgerEntity, "Id")!;
        model.Db.Add(ledgerEntity);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "LedgerActions");
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddEntryAsync", ledgerId, "a"))).IsTrue();
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddEntryAsync", ledgerId, "b"))).IsTrue();
        }
        var entryIdB = Scalar(model, "SELECT Id FROM Entries WHERE code = 'b'");
        using (var context = model.NewContext()) {
            var renamed = await InvokeHandler(NewHandler(model, context, "EntryActions"), "RenameAsync", entryIdB, "a");
            await Assert.That(Succeeded(renamed)).IsTrue();
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Entries WHERE code = 'a'")).IsEqualTo("2");
    }

    [Test]
    public async Task ScopedUniqueness_RacingInsert_IsRefusedByDbIndexAsTypedUniqueFailure() {
        using var model = EfModel.Create(ScopedFixture, "Wave9ScopedRace").EnsureSchema();
        var tenant = GeneratedEntity.Create(model, "Tenant");
        var tenantId = (string)GeneratedEntity.Property(tenant, "Id")!;
        model.Db.Add(tenant);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        var tenantShadowKey = Scalar(model, "SELECT PolyId FROM Tenants");
        var writes = Convert.ToInt32(EnumValue(model, "Meter", "Writes"), System.Globalization.CultureInfo.InvariantCulture);
        var entitlementType = model.Entity("Entitlement");
        var table = entitlementType.GetTableName()!;
        string Column(string propertyName) =>
            entitlementType.FindProperty(propertyName)!.GetColumnName();
        var fkProperty = model.Fk("Entitlement", "Tenant").Properties.Single().Name;
        var sql = $"INSERT INTO \"{table}\" (\"{Column("Id")}\", \"{Column("Meter")}\", \"{Column("Limit")}\", "
            + $"\"{Column(fkProperty)}\", \"{Column("Version")}\") VALUES "
            + $"('ent_competing', {writes}, 999, {tenantShadowKey}, 0)";
        var interceptor = new InsertCompetingRowOnSave(sql);

        using (var context = NewContextWithInterceptor(model, interceptor)) {
            var actions = NewHandler(model, context, "TenantActions");
            var raced = await InvokeHandler(actions, "GrantEntitlementAsync", tenantId, EnumValue(model, "Meter", "Writes"), 5L);
            await Assert.That(Succeeded(raced)).IsFalse();
            await Assert.That(FailureKindOf(raced)).IsEqualTo("Unique");
            await Assert.That(FailureText(raced, "ElementPath")).IsEqualTo("Entitlement");
            await Assert.That(FailureText(raced, "Message")).Contains("Unique constraint violated:");
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Entitlements WHERE Meter = " + writes)).IsEqualTo("1");
    }

    [Test]
    public async Task StagedAction_HandlerProjectsTheGuardFact_NoSplitQuery_AndMatchesSimulatorFailures() {
        using var model = EfModel.Create(StagedFixture, "Wave9Staged").EnsureSchema();
        var source = HandlerSource(StagedFixture, "Wave9StagedHandlers.cs");
        var addRow = MethodSource(source, "AddRowAsync(string id", "\n    }\n");
        // The existence fact is a scalar subquery; the stage gate and the guard stay in the entity's facts method.
        await Assert.That(addRow).Contains(".Select(x => new AddRowLoad(x, !x.Rows.Any(item0 => ");
        await Assert.That(addRow).DoesNotContain(".Include(");
        await Assert.That(addRow).DoesNotContain(".AsSplitQuery()");
        await Assert.That(addRow).DoesNotContain("AnyAsync");
        await Assert.That(addRow).DoesNotContain("GuardState(");
        await Assert.That(addRow).DoesNotContain("CurrentStage == PlanStage.Open");
        await Assert.That(addRow).Contains("entity.__AddRowWithFacts(rowName, new PlanAddRowFacts(loaded.NoRowsName))");

        var scenario = ParityScenario.FromDsl(
            StagedFixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal),
            "Wave9StagedParity");
        var (simulate, _) = scenario.Run(side => {
            var plan = side.Create("Plan");
            side.Use(plan);
            side.Invoke("AddRow", ("rowName", "a"));
            side.Invoke("AddRow", ("rowName", "a"));
            side.Invoke("Close");
            side.Invoke("AddRow", ("rowName", "b"));
        });
        var expected = simulate.Where(outcome => outcome.Step.StartsWith("invoke ", StringComparison.Ordinal)).ToList();
        await Assert.That(expected.Count).IsEqualTo(4);

        var planEntity = GeneratedEntity.Create(model, "Plan");
        var planId = (string)GeneratedEntity.Property(planEntity, "Id")!;
        model.Db.Add(planEntity);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var results = new List<object>();
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "PlanActions");
            results.Add(await InvokeHandler(actions, "AddRowAsync", planId, "a"));
            results.Add(await InvokeHandler(actions, "AddRowAsync", planId, "a"));
            results.Add(await InvokeHandler(actions, "CloseAsync", planId));
            results.Add(await InvokeHandler(actions, "AddRowAsync", planId, "b"));
        }
        for (var i = 0; i < expected.Count; i++) {
            await Assert.That(Succeeded(results[i])).IsEqualTo(expected[i].Success).Because(expected[i].Step);
            if (expected[i].Success)
                continue;
            await Assert.That(FailureKindOf(results[i])).IsEqualTo(expected[i].FailureKind).Because(expected[i].Step);
            await Assert.That(FailureText(results[i], "ElementPath")).IsEqualTo(expected[i].FailurePath).Because(expected[i].Step);
            await Assert.That(FailureText(results[i], "Guard")).IsEqualTo(expected[i].FailureGuard).Because(expected[i].Step);
            await Assert.That(FailureText(results[i], "Message")).IsEqualTo(expected[i].Message).Because(expected[i].Step);
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Rows")).IsEqualTo("1");
    }

    [Test]
    public async Task CountAndArithmeticGuards_ProjectedCount_AndMatchSimulatorParity() {
        using var model = EfModel.Create(CountArithmeticFixture, "Wave9Count").EnsureSchema();
        var source = HandlerSource(CountArithmeticFixture, "Wave9CountHandlers.cs");
        var add = MethodSource(source, "AddAsync(string id", "\n    }\n");
        // SQL computes the filtered count; the comparison and the arithmetic guard stay in the entity.
        await Assert.That(add).Contains(".Select(x => new AddLoad(x, x.Items.Count(item0 => item0.Active)))");
        await Assert.That(add).DoesNotContain(".Include(");
        await Assert.That(add).DoesNotContain(".AsSplitQuery()");
        await Assert.That(add).DoesNotContain("GuardState(");
        await Assert.That(add).DoesNotContain("x.Total + 1L <= 100L");
        await Assert.That(add).DoesNotContain("< 2");
        await Assert.That(add).DoesNotContain("AnyAsync");
        await Assert.That(add).Contains("entity.__AddWithFacts(flag, new CounterAddFacts(loaded.ItemsActiveCount))");
        var bump = MethodSource(source, "BumpAsync(string id", "\n    }\n");
        await Assert.That(bump).DoesNotContain("x.Total + delta");

        var scenario = ParityScenario.FromDsl(
            CountArithmeticFixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal),
            "Wave9CountParity");
        var (simulate, _) = scenario.Run(side => {
            var first = side.Create("Counter");
            side.Use(first);
            side.Invoke("Add", ("flag", true));
            side.Invoke("Add", ("flag", true));
            side.Invoke("Add", ("flag", true));
            var second = side.Create("Counter");
            side.Use(second);
            side.Invoke("Bump", ("delta", 99L));
            side.Invoke("Add", ("flag", false));
            side.Invoke("Add", ("flag", false));
            side.Invoke("Bump", ("delta", long.MaxValue));
        });
        var expected = simulate.Where(outcome => outcome.Step.StartsWith("invoke ", StringComparison.Ordinal)).ToList();
        await Assert.That(expected.Count).IsEqualTo(7);

        var firstEntity = GeneratedEntity.Create(model, "Counter");
        var secondEntity = GeneratedEntity.Create(model, "Counter");
        var firstId = (string)GeneratedEntity.Property(firstEntity, "Id")!;
        var secondId = (string)GeneratedEntity.Property(secondEntity, "Id")!;
        model.Db.AddRange(firstEntity, secondEntity);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var results = new List<object>();
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "CounterActions");
            results.Add(await InvokeHandler(actions, "AddAsync", firstId, true));
            results.Add(await InvokeHandler(actions, "AddAsync", firstId, true));
            results.Add(await InvokeHandler(actions, "AddAsync", firstId, true));
            results.Add(await InvokeHandler(actions, "BumpAsync", secondId, 99L));
            results.Add(await InvokeHandler(actions, "AddAsync", secondId, false));
            results.Add(await InvokeHandler(actions, "AddAsync", secondId, false));
            results.Add(await InvokeHandler(actions, "BumpAsync", secondId, long.MaxValue));
        }
        for (var i = 0; i < expected.Count; i++) {
            await Assert.That(Succeeded(results[i])).IsEqualTo(expected[i].Success).Because(expected[i].Step);
            if (expected[i].Success)
                continue;
            await Assert.That(FailureKindOf(results[i])).IsEqualTo(expected[i].FailureKind).Because(expected[i].Step);
            await Assert.That(FailureText(results[i], "ElementPath")).IsEqualTo(expected[i].FailurePath).Because(expected[i].Step);
            await Assert.That(FailureText(results[i], "Guard")).IsEqualTo(expected[i].FailureGuard).Because(expected[i].Step);
            await Assert.That(FailureText(results[i], "Message")).IsEqualTo(expected[i].Message).Because(expected[i].Step);
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Items WHERE active = 1")).IsEqualTo("2");
        await Assert.That(Scalar(model, "SELECT total FROM Counters ORDER BY PolyId LIMIT 1")).IsEqualTo("2");
        await Assert.That(Scalar(model, "SELECT total FROM Counters ORDER BY PolyId DESC LIMIT 1")).IsEqualTo("100");
    }

    [Test]
    public async Task BareCountGuard_ProjectsTheCount_AndMatchesSimulatorParity() {
        using var model = EfModel.Create(CountArithmeticFixture, "Wave9BareCount").EnsureSchema();
        var source = HandlerSource(CountArithmeticFixture, "Wave9CountHandlers.cs");
        var exact = MethodSource(source, "ExactCountAsync(string id", "\n    }\n");
        await Assert.That(exact).Contains(".Select(x => new ExactCountLoad(x, x.Items.Count))");
        await Assert.That(exact).DoesNotContain(".Include(");
        await Assert.That(exact).DoesNotContain(".AsSplitQuery()");
        await Assert.That(exact).DoesNotContain("GuardState(");
        await Assert.That(exact).DoesNotContain("x.Items.Count == expected");
        await Assert.That(exact).DoesNotContain("AnyAsync");
        await Assert.That(exact).Contains("entity.__ExactCountWithFacts(expected, new CounterExactCountFacts(loaded.ItemsCount))");

        var scenario = ParityScenario.FromDsl(
            CountArithmeticFixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal),
            "Wave9BareCountParity");
        var (simulate, _) = scenario.Run(side => {
            var counter = side.Create("Counter");
            side.Use(counter);
            side.Invoke("Add", ("flag", true));
            side.Invoke("Add", ("flag", true));
            side.Invoke("ExactCount", ("expected", 2L));
            side.Invoke("ExactCount", ("expected", 3L));
            side.Invoke("ExactCount", ("expected", 1L));
        });
        var expected = simulate.Where(outcome => outcome.Step.StartsWith("invoke ", StringComparison.Ordinal)).ToList();
        await Assert.That(expected.Count).IsEqualTo(5);

        var counterEntity = GeneratedEntity.Create(model, "Counter");
        var counterId = (string)GeneratedEntity.Property(counterEntity, "Id")!;
        model.Db.Add(counterEntity);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var results = new List<object>();
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "CounterActions");
            results.Add(await InvokeHandler(actions, "AddAsync", counterId, true));
            results.Add(await InvokeHandler(actions, "AddAsync", counterId, true));
            results.Add(await InvokeHandler(actions, "ExactCountAsync", counterId, 2L));
            results.Add(await InvokeHandler(actions, "ExactCountAsync", counterId, 3L));
            results.Add(await InvokeHandler(actions, "ExactCountAsync", counterId, 1L));
        }
        for (var i = 0; i < expected.Count; i++) {
            await Assert.That(Succeeded(results[i])).IsEqualTo(expected[i].Success).Because(expected[i].Step);
            if (expected[i].Success)
                continue;
            await Assert.That(FailureKindOf(results[i])).IsEqualTo(expected[i].FailureKind).Because(expected[i].Step);
            await Assert.That(FailureText(results[i], "ElementPath")).IsEqualTo(expected[i].FailurePath).Because(expected[i].Step);
            await Assert.That(FailureText(results[i], "Guard")).IsEqualTo(expected[i].FailureGuard).Because(expected[i].Step);
            await Assert.That(FailureText(results[i], "Message")).IsEqualTo(expected[i].Message).Because(expected[i].Step);
        }
    }
}
