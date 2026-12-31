using System.Reflection;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// #1718: an unspecified provider (<c>uses persistence</c>) must not push provider-sensitive string
/// comparisons or <c>Length</c> to SQL. Guard facts fall back to loading the complete rows and
/// evaluating in C#, policy queries fall back to the entity policy method, and non-string facts stay
/// projected. An explicit provider (a build DbmsPack or a workspace's <c>uses sqlite</c>) keeps the
/// single-query SQL shape.
/// </summary>
public sealed class UnspecifiedProviderStringSqlIntegrationTests {
    private const string Fixture = """
        domain ProviderParity
        uses persistence

        Entry: public entity key(Id) {
          Id: Text unique prefixed("ent_")
          code: Text default("")
          flag: Boolean default(false)
          ledger: Ledger
        }

        Ledger: public entity key(Id) {
          Id: Text unique prefixed("led_")
          label: Text default("")
          closed: Boolean default(false)
          entries: many Entry

          AddString: public action (codeText: Text)
            require none entries where code == codeText
          {
            create in entries { code: codeText }
          }

          AddBoolean: public action (mark: Boolean)
            require none entries where flag == mark
          {
            create in entries { flag: mark }
          }

          LabelIs: policy { label is "A" }
          IsLabel: policy { Length(label) > 0 }
          IsOpen: policy { not closed }
        }
        """;

    private static string Source(string dsl, string fileName, DbmsPack pack = DbmsPack.Sqlite, string? replaceUses = null) {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(replaceUses is null ? dsl : dsl.Replace("uses persistence", replaceUses, StringComparison.Ordinal),
                CompileMode.All, pack);
        if (!result.Success)
            throw new InvalidOperationException(result.Errors is null ? "compile failed" : string.Join("; ", result.Errors));
        return result.Files!.Single(file => file.FileName == fileName).Source;
    }

    private static string MethodSource(string source, string signature, string nextSignature) {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        if (start < 0)
            throw new InvalidOperationException($"Could not locate {signature}.");
        var end = source.IndexOf(nextSignature, start, StringComparison.Ordinal);
        return source[start..(end < 0 ? source.Length : end)];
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

    private static string? FailureKindOf(object result) =>
        result.GetType().GetProperty("Error")!.GetValue(result)?.GetType().GetProperty("Kind")!.GetValue(
            result.GetType().GetProperty("Error")!.GetValue(result))?.ToString();

    private static string? Text(object entity, string property) =>
        GeneratedEntity.Property(entity, property) as string;

    [Test]
    public async Task UnspecifiedProvider_StringComparisonsAndLengthStayInCSharp_NonStringFactsStayProjected() {
        // HostCompilation CompileMode.All with DbmsPack.Generic on uses persistence keeps the vendor unspecified.
        var handlers = Source(Fixture, "ProviderParityHandlers.cs", DbmsPack.Generic);
        var addString = MethodSource(handlers, "AddStringAsync(string id", "\n    }\n");
        await Assert.That(addString).DoesNotContain("AddStringLoad");
        await Assert.That(addString).DoesNotContain("Collate");
        await Assert.That(addString).DoesNotContain("Any(");
        await Assert.That(addString).DoesNotContain(".Where(");
        await Assert.That(addString).Contains(".Include(x => x.Entries)");
        await Assert.That(addString).Contains("entity.AddString(codeText)");

        var addBoolean = MethodSource(handlers, "AddBooleanAsync(string id", "\n    }\n");
        await Assert.That(addBoolean).Contains("AddBooleanLoad");
        await Assert.That(addBoolean).Contains(".Any(item0 => item0.Flag == mark)");
        await Assert.That(addBoolean).DoesNotContain(".Include(");

        var labelIs = MethodSource(handlers, "LabelIsAsync(string id", "\n    }\n");
        await Assert.That(labelIs).DoesNotContain("Select(x => (bool?)");
        await Assert.That(labelIs).DoesNotContain("Collate");
        await Assert.That(labelIs).Contains("entity.LabelIs()");

        var isLabel = MethodSource(handlers, "IsLabelAsync(string id", "\n    }\n");
        await Assert.That(isLabel).DoesNotContain("Select(x => (bool?)");
        await Assert.That(isLabel).DoesNotContain(".Length");
        await Assert.That(isLabel).Contains("entity.IsLabel()");

        var isOpen = MethodSource(handlers, "IsOpenAsync(string id", "\n    }\n");
        await Assert.That(isOpen).Contains("Select(x => (bool?)");
        await Assert.That(isOpen).DoesNotContain("entity.IsOpen()");

        using var model = EfModel.Create(Fixture, "ProviderParityFallback").EnsureSchema();
        var ledger = GeneratedEntity.Create(model, "Ledger");
        var ledgerId = Text(ledger, "Id")!;
        model.Db.Add(ledger);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "LedgerActions");
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddStringAsync", ledgerId, "A"))).IsTrue();
            var duplicate = await InvokeHandler(actions, "AddStringAsync", ledgerId, "A");
            await Assert.That(Succeeded(duplicate)).IsFalse();
            await Assert.That(FailureKindOf(duplicate)).IsEqualTo("Policy");
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddStringAsync", ledgerId, "a"))).IsTrue()
                .Because("ordinal equality distinguishes A and a");
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddStringAsync", ledgerId, "A "))).IsTrue()
                .Because("ordinal equality distinguishes A and A with a trailing space");
        }
        var booleanLedger = GeneratedEntity.Create(model, "Ledger");
        var booleanLedgerId = Text(booleanLedger, "Id")!;
        model.Db.Add(booleanLedger);
        await model.Db.SaveChangesAsync();
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "LedgerActions");
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddBooleanAsync", booleanLedgerId, true))).IsTrue();
            var duplicate = await InvokeHandler(actions, "AddBooleanAsync", booleanLedgerId, true);
            await Assert.That(Succeeded(duplicate)).IsFalse();
            await Assert.That(FailureKindOf(duplicate)).IsEqualTo("Policy");
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddBooleanAsync", booleanLedgerId, false))).IsTrue();
        }
        using (var command = model.Connection.CreateCommand()) {
            command.CommandText = "SELECT COUNT(*) FROM Entries";
            await Assert.That(Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture))
                .IsEqualTo(5L);
        }

        // Policy queries fall back to the generated entity policy and keep ordinal/Length semantics.
        var policyLedgers = new List<(string Id, string Label, bool LabelIs, bool IsLabel)>();
        model.Db.ChangeTracker.Clear();
        foreach (var (label, expectedLabelIs, expectedIsLabel) in new[] {
            ("A", true, true),
            ("a", false, true),
            ("A ", false, true),
            ("", false, false),
        }) {
            var row = GeneratedEntity.Create(model, "Ledger", ("label", label));
            model.Db.Add(row);
            policyLedgers.Add((Text(row, "Id")!, label, expectedLabelIs, expectedIsLabel));
        }
        await model.Db.SaveChangesAsync();
        using (var context = model.NewContext()) {
            var queries = NewHandler(model, context, "LedgerQueries");
            foreach (var (id, label, expectedLabelIs, expectedIsLabel) in policyLedgers) {
                var labelIsResult = await InvokeHandler(queries, "LabelIsAsync", id);
                var isLabelResult = await InvokeHandler(queries, "IsLabelAsync", id);
                var isOpenResult = await InvokeHandler(queries, "IsOpenAsync", id);
                await Assert.That(Succeeded(labelIsResult) && Succeeded(isLabelResult) && Succeeded(isOpenResult)).IsTrue();
                await Assert.That((bool)ResultValue(labelIsResult)!).IsEqualTo(expectedLabelIs).Because($"LabelIs on '{label}'");
                await Assert.That((bool)ResultValue(isLabelResult)!).IsEqualTo(expectedIsLabel).Because($"IsLabel on '{label}'");
                await Assert.That((bool)ResultValue(isOpenResult)!).IsTrue();
            }
        }

        // The same policy answers on the simulator.
        var scenario = ParityScenario.FromDsl(Fixture, "ProviderParityPolicies");
        var (simulate, printed) = scenario.Run(side => {
            foreach (var label in new[] { "A", "a", "A ", "" }) {
                var row = side.Create("Ledger", ("label", label))!;
                side.Use(row);
                side.EvaluatePolicy("LabelIs");
                side.EvaluatePolicy("IsLabel");
            }
        });
        var differences = ParityScenario.Differences(simulate, printed)
            .Where(difference => !difference.Contains("'Id' differs", StringComparison.Ordinal))
            .ToList();
        await Assert.That(differences).IsEmpty();
        var answers = simulate.Where(outcome => outcome.Step.StartsWith("policy ", StringComparison.Ordinal)).ToList();
        var expected = new List<string>();
        foreach (var (label, expectedLabelIs, expectedIsLabel) in new[] {
            ("A", true, true), ("a", false, true), ("A ", false, true), ("", false, false),
        }) {
            expected.Add(expectedLabelIs.ToString());
            expected.Add(expectedIsLabel.ToString());
        }
        var actual = new List<string?>();
        foreach (var answer in answers) {
            var policy = answer.Step.Split(' ', StringSplitOptions.RemoveEmptyEntries)[^1];
            actual.Add(answer.State[policy]);
        }
        await Assert.That(actual.SequenceEqual(expected)).IsTrue().Because(
            $"simulator policy answers were {string.Join(",", actual)} for {string.Join(",", expected)}");
    }

    [Test]
    public async Task ExplicitProvider_BuildAndWorkspace_KeepSingleQueryStringPushdown() {
        // Build supplies the provider through the existing DbmsPack/selection-rule mechanism.
        var built = Source(Fixture, "ProviderParityHandlers.cs", DbmsPack.Sqlite);
        var addString = MethodSource(built, "AddStringAsync(string id", "\n    }\n");
        await Assert.That(addString).Contains("AddStringLoad");
        await Assert.That(addString).Contains("Collate");
        await Assert.That(addString).Contains("BINARY");
        await Assert.That(addString).DoesNotContain(".Include(x => x.Entries)");
        var addBoolean = MethodSource(built, "AddBooleanAsync(string id", "\n    }\n");
        await Assert.That(addBoolean).Contains("AddBooleanLoad");
        await Assert.That(addBoolean).DoesNotContain(".Include(");
        var labelIs = MethodSource(built, "LabelIsAsync(string id", "\n    }\n");
        await Assert.That(labelIs).Contains("Select(x => (bool?)");
        await Assert.That(labelIs).Contains("Collate");
        await Assert.That(labelIs).DoesNotContain("entity.LabelIs()");

        // A workspace supplies the provider explicitly by listing its vendor library; no build pack is needed.
        var sqliteDoc = Source(Fixture, "ProviderParityHandlers.cs", DbmsPack.Generic, "uses sqlite");
        var workspaceAddString = MethodSource(sqliteDoc, "AddStringAsync(string id", "\n    }\n");
        await Assert.That(workspaceAddString).Contains("AddStringLoad");
        await Assert.That(workspaceAddString).Contains("Collate");
        await Assert.That(workspaceAddString).DoesNotContain(".Include(x => x.Entries)");
    }
}
