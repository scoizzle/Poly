using System.Reflection;

using Microsoft.EntityFrameworkCore;

using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// #1625: a declared composite <c>key(...)</c> is a database unique index, duplicate inserts are
/// refused, and the generated handler maps the database refusal to <c>DomainFailure.Unique</c>.
/// </summary>
public sealed class CompositeKeyIntegrationTests {
    private const string CompositeKeyFixture = """
        domain Decomposition
        uses sqlite

        CrossDomainReferenceLedger: entity key(Id) {
          Id: Text unique prefixed("led_")
          references: many CrossDomainReference
          Record: action (
              callerDocumentId: Text,
              calleeName: Text,
              repository: Text,
              path: Text,
              startLine: Number,
              endLine: Number,
              commitSha: Text
          ) -> CrossDomainReference {
            create in references {
              callerDocumentId: callerDocumentId
              calleeName: calleeName
              repository: repository
              path: path
              startLine: startLine
              endLine: endLine
              commitSha: commitSha
            }
          }
        }

        CrossDomainReference: entity key(callerDocumentId, calleeName, repository, path, startLine, endLine, commitSha) {
          callerDocumentId: Text length(1, 128)
          calleeName: Text length(1, 1024)
          repository: Text length(1, 512)
          path: Text length(1, 1024)
          startLine: Number range(1, 1000000)
          endLine: Number range(1, 1000000)
          commitSha: Text length(40, 64)
        }
        """;

    private const string DeclaredKeyFixture = """
        domain DeclaredKey
        uses sqlite

        Ledger: entity key(Id) {
          Id: Text length(1, 64)
          refs: many Ref
          Record: action (callerText: Text, calleeText: Text) -> Ref {
            create in refs {
              caller: callerText
              callee: calleeText
            }
          }
        }

        Ref: entity key(caller, callee) {
          caller: Text length(1, 64)
          callee: Text length(1, 64)
        }
        """;

    private const string IndexShapeFixture = """
        domain KeyIndexes
        uses sqlite

        Composite: entity key(Second, First) {
          First: Text length(1, 20)
          Second: Text length(1, 20)
          Note: Text
        }
        SingleUnique: entity key(Code) {
          Code: Text unique length(1, 20)
        }
        SingleKeyOnly: entity key(Code) {
          Code: Text length(1, 20)
        }
        """;

    private const string UnmappedUniqueFixture = """
        domain Fallback
        uses sqlite

        Item: entity key(Id) {
          Id: Text unique prefixed("item_")
          Code: Text
        }
        Pair: entity key(Left, Right) {
          Left: Text length(1, 10)
          Right: Text length(1, 10)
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

    private static object? Error(object result) =>
        result.GetType().GetProperty("Error")!.GetValue(result);

    private static string? FailureKindOf(object result) =>
        Error(result)?.GetType().GetProperty("Kind")!.GetValue(Error(result))?.ToString();

    private static string? FailureText(object result, string member) =>
        Error(result)?.GetType().GetProperty(member)!.GetValue(Error(result)) as string;

    private static string Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    [Test]
    public async Task CompositeKey_ModelMapsOneUniqueIndexInKeyOrder_AndSingleColumnKeysDoNotDuplicate() {
        using var model = EfModel.Create(IndexShapeFixture, "KeyIndexes").EnsureSchema();

        var compositeIndexes = model.Entity("Composite").GetIndexes().Where(index => index.IsUnique).ToList();
        await Assert.That(compositeIndexes.Count).IsEqualTo(1);
        await Assert.That(compositeIndexes[0].Properties.Select(property => property.Name).ToList())
            .IsEquivalentTo(new[] { "Second", "First" });
        await Assert.That(compositeIndexes[0].Properties[0].Name).IsEqualTo("Second");

        var singleUniqueIndexes = model.Entity("SingleUnique").GetIndexes().Where(index => index.IsUnique).ToList();
        await Assert.That(singleUniqueIndexes.Count).IsEqualTo(1);
        await Assert.That(singleUniqueIndexes[0].Properties.Select(property => property.Name).ToList())
            .IsEquivalentTo(new[] { "Code" });

        var singleKeyIndexes = model.Entity("SingleKeyOnly").GetIndexes().Where(index => index.IsUnique).ToList();
        await Assert.That(singleKeyIndexes.Count).IsEqualTo(1);
        await Assert.That(singleKeyIndexes[0].Properties.Select(property => property.Name).ToList())
            .IsEquivalentTo(new[] { "Code" });

        var single = GeneratedEntity.Create(model, "SingleKeyOnly", ("Code", "k1"));
        model.Db.Add(single);
        await model.Db.SaveChangesAsync();
        var exists = model.Db.GetType().GetMethod("Exists")!;
        await Assert.That((bool)exists.Invoke(model.Db, ["KeyIndexes.SingleKeyOnly", "Code", "k1"])!).IsTrue();
        await Assert.That((bool)exists.Invoke(model.Db, ["KeyIndexes.SingleKeyOnly", "Code", "missing"])!).IsFalse();
        Exception? compositeExists = null;
        try {
            exists.Invoke(model.Db, ["KeyIndexes.Composite", "First", "k1"]);
        }
        catch (TargetInvocationException ex) {
            compositeExists = ex.InnerException;
        }
        await Assert.That(compositeExists).IsTypeOf<ArgumentException>();
    }

    [Test]
    public async Task CompositeKey_DuplicateReferenceInsert_IsRefusedAsDomainFailureUnique() {
        using var model = EfModel.Create(CompositeKeyFixture, "Decomposition").EnsureSchema();
        var ledger = GeneratedEntity.Create(model, "CrossDomainReferenceLedger");
        var ledgerId = (string)GeneratedEntity.Property(ledger, "Id")!;
        model.Db.Add(ledger);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        object?[] RecordArgs() => [
            ledgerId, "doc_a", "Convert", "repo", "src/File.cs", 1L, 2L, "0123456789012345678901234567890123456789",
        ];

        using (var first = model.NewContext()) {
            var created = await InvokeHandler(NewHandler(model, first, "CrossDomainReferenceLedgerActions"),
                "RecordAsync", RecordArgs());
            await Assert.That(Succeeded(created)).IsTrue();
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM CrossDomainReferences")).IsEqualTo("1");

        using (var second = model.NewContext()) {
            var duplicate = await InvokeHandler(NewHandler(model, second, "CrossDomainReferenceLedgerActions"),
                "RecordAsync", RecordArgs());
            await Assert.That(Succeeded(duplicate)).IsFalse();
            await Assert.That(FailureKindOf(duplicate)).IsEqualTo("Unique");
            await Assert.That(FailureText(duplicate, "ElementPath"))
                .IsEqualTo("CrossDomainReferenceLedger.Record.CrossDomainReference");
            await Assert.That(FailureText(duplicate, "Message")).Contains("Unique constraint violated:");
            await Assert.That(FailureText(duplicate, "Message")).Contains("CrossDomainReference");
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM CrossDomainReferences")).IsEqualTo("1");
    }

    [Test]
    public async Task DeclaredKey_DuplicateRecord_FailsBeforeSaveUnique_AndDistinctSucceeds() {
        using var model = EfModel.Create(DeclaredKeyFixture, "DeclaredKey").EnsureSchema();
        var ledger = GeneratedEntity.Create(model, "Ledger", ("Id", "led_1"));
        model.Db.Add(ledger);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        object?[] RecordArgs() => [1, "a", "b"];
        using (var first = model.NewContext()) {
            var created = await InvokeHandler(NewHandler(model, first, "LedgerActions"), "RecordAsync", RecordArgs());
            await Assert.That(Succeeded(created)).IsTrue();
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Refs")).IsEqualTo("1");

        using (var second = model.NewContext()) {
            var duplicate = await InvokeHandler(NewHandler(model, second, "LedgerActions"), "RecordAsync", RecordArgs());
            await Assert.That(Succeeded(duplicate)).IsFalse();
            await Assert.That(FailureKindOf(duplicate)).IsEqualTo("Unique");
            await Assert.That(FailureText(duplicate, "Message"))
                .IsEqualTo("Unique constraint violated: 'caller, callee' value is already used on another 'Ref'.");
            await Assert.That(FailureText(duplicate, "ElementPath")).IsEqualTo("Ledger.Record.Ref");
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Refs")).IsEqualTo("1");

        using (var direct = model.NewContext()) {
            var refType = model.Assembly.GetTypes().Single(type => type.Name == "Ref");
            var directCreate = refType.GetMethod("Create",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
            var made = directCreate.Invoke(null, ["a", "b", direct])!;
            await Assert.That(Succeeded(made)).IsFalse();
            await Assert.That(FailureKindOf(made)).IsEqualTo("Unique");
            await Assert.That(FailureText(made, "Message"))
                .IsEqualTo("Unique constraint violated: 'caller, callee' value is already used on another 'Ref'.");
            await Assert.That(FailureText(made, "ElementPath")).IsEqualTo("Ref");

            var ledgerType = model.Assembly.GetTypes().Single(type => type.Name == "Ledger");
            var ledgerCreate = ledgerType.GetMethod("Create",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
            var other = ledgerCreate.Invoke(null, ["led_2", direct])!;
            await Assert.That(Succeeded(other)).IsTrue();
            var otherLedger = other.GetType().GetProperty("Value")!.GetValue(other)!;
            var record = ledgerType.GetMethod("Record",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
            var directAction = record.Invoke(otherLedger, ["a", "b", direct])!;
            await Assert.That(Succeeded(directAction)).IsFalse();
            await Assert.That(FailureKindOf(directAction)).IsEqualTo("Unique");
            await Assert.That(FailureText(directAction, "Message"))
                .IsEqualTo("Unique constraint violated: 'caller, callee' value is already used on another 'Ref'.");
        }

        using (var third = model.NewContext()) {
            var distinct = await InvokeHandler(NewHandler(model, third, "LedgerActions"), "RecordAsync", [1, "a", "c"]);
            await Assert.That(Succeeded(distinct)).IsTrue();
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Refs")).IsEqualTo("2");
    }

    private sealed class SqliteException(string message) : Exception(message) {
        public int SqliteExtendedErrorCode { get; } = 2067;
    }

    private sealed class SqlException(string message) : Exception(message) {
        public int Number { get; } = 2601;
    }

    [Test]
    public async Task CompositeKey_UniqueFailureMatchesSqliteAndSqlServerIndexMessages() {
        using var model = EfModel.Create(CompositeKeyFixture, "Decomposition").EnsureSchema();
        var support = model.Assembly.GetTypes().Single(type => type.Name == "DecompositionHandlerSupport");
        var columns = (string[])support.GetField("UniqueColumns", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var indexes = (string[]?)support.GetField("UniqueIndexes", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) ?? [];
        var runtimeStorage = model.Assembly.GetTypes().Single(type => type.Name == "PolyRuntimeStorage");
        var uniqueFailure = runtimeStorage.GetMethod("UniqueFailure",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        string? PathFor(Exception inner) {
            var ex = new DbUpdateException("save failed", inner);
            var result = uniqueFailure.Invoke(null, [ex, columns, indexes]);
            return result?.GetType().GetProperty("ElementPath")!.GetValue(result) as string;
        }

        await Assert.That(indexes.Length % 4).IsEqualTo(0);
        await Assert.That(indexes.Length).IsEqualTo(4);
        await Assert.That(indexes[0]).IsEqualTo("CrossDomainReferences");
        await Assert.That(indexes[1]).IsEqualTo(
            "callerDocumentId,calleeName,repository,path,startLine,endLine,commitSha");
        await Assert.That(indexes[2]).IsEqualTo("CrossDomainReference");
        await Assert.That(indexes.Any(value =>
            value.Contains("IX_", StringComparison.Ordinal)
            || value.Contains("UQ_", StringComparison.Ordinal)
            || value.Contains("UX_", StringComparison.Ordinal)
            || value.Contains("AK_", StringComparison.Ordinal))).IsFalse();

        await Assert.That(PathFor(new SqliteException(
                "UNIQUE constraint failed: CrossDomainReferences.callerDocumentId, CrossDomainReferences.calleeName, "
                + "CrossDomainReferences.repository, CrossDomainReferences.path, CrossDomainReferences.startLine, "
                + "CrossDomainReferences.endLine, CrossDomainReferences.commitSha.")))
            .IsEqualTo("CrossDomainReference");
        await Assert.That(PathFor(new SqlException(
                "Cannot insert duplicate key row in object 'dbo.CrossDomainReferences' with unique index "
                + "'IX_CrossDomainReferences_callerDocumentId_calleeName_repository_path_startLine_endLine_commitSha'.")))
            .IsEqualTo("CrossDomainReference");
        await Assert.That(PathFor(new SqlException(
                "Cannot insert duplicate key row in object 'dbo.CrossDomainReferences' with unique index "
                + "'UQ_CrossDomainReferences_callerDocumentId_calleeName_repository_path_startLine_endLine_commitSha'.")))
            .IsEqualTo("CrossDomainReference");
        await Assert.That(PathFor(new SqlException(
                "Cannot insert duplicate key row in object 'dbo.CrossDomainReferences' with unique index "
                + "'UX_CrossDomainReferences_callerDocumentId_calleeName_repository_path_startLine_endLine_commitSha'.")))
            .IsEqualTo("CrossDomainReference");
        await Assert.That(PathFor(new SqlException(
                "Cannot insert duplicate key row in object 'dbo.CrossDomainReferences' with unique index "
                + "'AK_CrossDomainReferences_callerDocumentId_calleeName_repository_path_startLine_endLine_commitSha'.")))
            .IsEqualTo("CrossDomainReference");
        await Assert.That(PathFor(new SqlException(
                "Cannot insert duplicate key row in object 'dbo.CrossDomainReferences' with unique index "
                + "'IX_CrossDomainReferences_callerDocumentId'."))).IsNull();
        await Assert.That(PathFor(new SqlException(
                "Cannot insert duplicate key row in object 'dbo.CrossDomainReferences' with unique index "
                + "'IX_CrossDomainReferences_callerDocumentId_calleeName_repository_path_startLine_endLine_commitShaExtra'.")))
            .IsNull();
    }

    [Test]
    public async Task UnmappedUniqueViolation_FailsClosedAsUniqueInsteadOfCrashing() {
        using var model = EfModel.Create(UnmappedUniqueFixture, "Fallback").EnsureSchema();
        using (var command = model.Connection.CreateCommand()) {
            command.CommandText = "CREATE UNIQUE INDEX UX_Items_code_unmapped ON Items(code);";
            command.ExecuteNonQuery();
        }

        using (var first = model.NewContext()) {
            var created = await InvokeHandler(NewHandler(model, first, "ItemActions"), "CreateAsync", "same");
            await Assert.That(Succeeded(created)).IsTrue();
        }

        using (var second = model.NewContext()) {
            var duplicate = await InvokeHandler(NewHandler(model, second, "ItemActions"), "CreateAsync", "same");
            await Assert.That(Succeeded(duplicate)).IsFalse();
            await Assert.That(FailureKindOf(duplicate)).IsEqualTo("Unique");
            await Assert.That(FailureText(duplicate, "ElementPath")).IsEqualTo("Item");
            await Assert.That(FailureText(duplicate, "Message")).Contains("Unique constraint violated:");
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Items")).IsEqualTo("1");
    }
}
