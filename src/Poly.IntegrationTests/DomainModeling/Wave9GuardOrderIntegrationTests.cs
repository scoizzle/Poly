using System.Reflection;

using Microsoft.EntityFrameworkCore;

using Poly.Compilation;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// Wave 9 slice 1 review F1: the generated action handler checks value-type payload constraints
/// before required references, client-only guards and the SQL guard-state read, matching the
/// entity method so an invalid payload never reports a later Policy failure.
/// </summary>
public sealed class Wave9GuardOrderIntegrationTests {
    private const string PayloadOrderFixture = """
        domain PayloadOrder
        uses sqlite

        Window: public value {
          Start: Number range(0, 10)
        }

        Entry: public entity key(Id) {
          Id: Text unique prefixed("ent_")
          code: Text default("")
          ledger: Ledger
        }

        Ledger: public entity key(Id) {
          Id: Text unique prefixed("led_")
          entries: many Entry

          Add: public action (window: Window, label: Text)
            require Length(label) > 0
            require none entries where code == label
          {
            create in entries { code: label }
          }
        }
        """;

    private const string PayloadAfterStateGuardFixture = """
        domain PayloadOrderState
        uses sqlite

        Window: public value {
          Start: Number range(0, 10)
        }

        Entry: public entity key(Id) {
          Id: Text unique prefixed("ent_")
          code: Text default("")
          ledger: Ledger
        }

        Ledger: public entity key(Id) {
          Id: Text unique prefixed("led_")
          status: Text default("open")
          entries: many Entry

          Add: public action (window: Window, label: Text)
            require status is "closed"
            require Length(label) > 0
            require none entries where code == label
          {
            create in entries { code: label }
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

    private static object NewValue(EfModel model, string typeName, params (string Name, object? Value)[] properties) {
        var type = model.Assembly.GetTypes().Single(t => t.Name == typeName);
        var parameterless = type.GetConstructor(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, Type.EmptyTypes);
        if (parameterless is not null) {
            var instance = parameterless.Invoke(null);
            foreach (var (name, value) in properties) {
                var property = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
                property.SetValue(instance, value);
            }
            return instance;
        }
        var constructor = type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .OrderByDescending(candidate => candidate.GetParameters().Length)
            .First();
        var arguments = constructor.GetParameters()
            .Select(parameter => properties.Single(property =>
                string.Equals(property.Name, parameter.Name, StringComparison.OrdinalIgnoreCase)).Value)
            .ToArray();
        return constructor.Invoke(arguments);
    }

    private const string MissingRowGuardFixture = """
        domain MissingRowGuard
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

          Add: public action (label: Text)
            require Length(label) > 0
            require status is "open"
            require none entries where code == label
          {
            create in entries { code: label }
          }
        }
        """;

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
    public async Task InvalidValuePayload_FailsRangeBeforeClientGuard_AndMatchesSimulator() {
        using var model = EfModel.Create(PayloadOrderFixture, "PayloadOrder").EnsureSchema();
        var source = HandlerSource(PayloadOrderFixture, "PayloadOrderHandlers.cs");
        var ledgerSource = HandlerSource(PayloadOrderFixture, "Ledger.cs");
        var add = MethodSource(source, "AddAsync(string id", "\n    }\n");
        var validate = MethodSource(ledgerSource, "DomainFailure? __ValidateAdd(", "\n    }\n");
        var payloadGuard = validate.IndexOf("'Start'", StringComparison.Ordinal);
        var clientGuard = validate.IndexOf("label.Length > 0", StringComparison.Ordinal);
        var validationCall = add.IndexOf("Ledger.__ValidateAdd(", StringComparison.Ordinal);
        var query = add.IndexOf(".SingleOrDefaultAsync", StringComparison.Ordinal);
        await Assert.That(payloadGuard).IsGreaterThanOrEqualTo(0);
        await Assert.That(clientGuard).IsGreaterThan(payloadGuard);
        await Assert.That(validationCall).IsGreaterThanOrEqualTo(0);
        await Assert.That(query).IsGreaterThan(validationCall);
        await Assert.That(add).DoesNotContain("'Start'");
        await Assert.That(add).DoesNotContain("label.Length > 0");

        var scenario = ParityScenario.FromDsl(
            PayloadOrderFixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal),
            "PayloadOrderParity");
        var (simulate, _) = scenario.Run(side => {
            var ledger = side.Create("Ledger");
            side.Use(ledger);
            side.Invoke("Add",
                ("window", new Dictionary<string, object?> { ["Start"] = 99L }),
                ("label", ""));
        });
        var expected = simulate.Single(outcome => outcome.Step.StartsWith("invoke ", StringComparison.Ordinal));

        var ledgerEntity = GeneratedEntity.Create(model, "Ledger");
        var ledgerId = (string)GeneratedEntity.Property(ledgerEntity, "Id")!;
        model.Db.Add(ledgerEntity);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using var context = model.NewContext();
        var actions = NewHandler(model, context, "LedgerActions");
        var result = await InvokeHandler(actions, "AddAsync", ledgerId,
            NewValue(model, "Window", ("Start", 99L)), "");

        await Assert.That(Succeeded(result)).IsFalse();
        await Assert.That(FailureKindOf(result)).IsEqualTo("Range");
        await Assert.That(FailureKindOf(result)).IsEqualTo(expected.FailureKind);
        await Assert.That(FailureText(result, "Message")).IsEqualTo(expected.Message);
        await Assert.That(FailureText(result, "ElementPath")).IsEqualTo(expected.FailurePath);
    }

    [Test]
    public async Task InvalidValuePayload_AfterStateGuard_FailsRangeBeforeGuardStateFallback() {
        using var model = EfModel.Create(PayloadAfterStateGuardFixture, "PayloadOrderState").EnsureSchema();
        var source = HandlerSource(PayloadAfterStateGuardFixture, "PayloadOrderStateHandlers.cs");
        var ledgerSource = HandlerSource(PayloadAfterStateGuardFixture, "Ledger.cs");
        var add = MethodSource(source, "AddAsync(string id", "\n    }\n");
        var validate = MethodSource(ledgerSource, "DomainFailure? __ValidateAdd(", "\n    }\n");
        var payloadGuard = validate.IndexOf("'Start'", StringComparison.Ordinal);
        var validationCall = add.IndexOf("Ledger.__ValidateAdd(", StringComparison.Ordinal);
        var entityLoad = add.IndexOf(".SingleOrDefaultAsync", StringComparison.Ordinal);
        await Assert.That(payloadGuard).IsGreaterThanOrEqualTo(0);
        await Assert.That(validationCall).IsGreaterThanOrEqualTo(0);
        await Assert.That(entityLoad).IsGreaterThan(validationCall);
        await Assert.That(add).DoesNotContain("'Start'");
        await Assert.That(add).DoesNotContain("GuardState(");
        await Assert.That(add).Contains("entity.__AddWithFacts(window, label, new LedgerAddFacts(loaded.NoEntriesCode))");

        var scenario = ParityScenario.FromDsl(
            PayloadAfterStateGuardFixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal),
            "PayloadOrderStateParity");
        var (simulate, _) = scenario.Run(side => {
            var ledger = side.Create("Ledger");
            side.Use(ledger);
            side.Invoke("Add",
                ("window", new Dictionary<string, object?> { ["Start"] = 99L }),
                ("label", ""));
        });
        var expected = simulate.Single(outcome => outcome.Step.StartsWith("invoke ", StringComparison.Ordinal));
        await Assert.That(expected.FailureKind).IsEqualTo("Range");

        var ledgerEntity = GeneratedEntity.Create(model, "Ledger");
        var ledgerId = (string)GeneratedEntity.Property(ledgerEntity, "Id")!;
        model.Db.Add(ledgerEntity);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using var context = model.NewContext();
        var actions = NewHandler(model, context, "LedgerActions");
        var result = await InvokeHandler(actions, "AddAsync", ledgerId,
            NewValue(model, "Window", ("Start", 99L)), "");

        await Assert.That(Succeeded(result)).IsFalse();
        await Assert.That(FailureKindOf(result)).IsEqualTo("Range");
        await Assert.That(FailureKindOf(result)).IsEqualTo(expected.FailureKind);
        await Assert.That(FailureText(result, "Message")).IsEqualTo(expected.Message);
        await Assert.That(FailureText(result, "ElementPath")).IsEqualTo(expected.FailurePath);
    }
    [Test]
    public async Task InvalidArgument_FailsBeforeMissingTarget_AndMatchesSimulator() {
        using var model = EfModel.Create(MissingRowGuardFixture, "MissingRowGuard").EnsureSchema();
        var source = HandlerSource(MissingRowGuardFixture, "MissingRowGuardHandlers.cs");
        var add = MethodSource(source, "AddAsync(string id", "\n    }\n");
        await Assert.That(add).Contains("Ledger.__ValidateAdd(label)");

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "LedgerActions");
            var missingLabel = await InvokeHandler(actions, "AddAsync", "led_missing", (object?)null);
            await Assert.That(Succeeded(missingLabel)).IsFalse();
            await Assert.That(FailureKindOf(missingLabel)).IsEqualTo("Required");
            await Assert.That(FailureText(missingLabel, "Message")).IsEqualTo("'label' is required.");
            await Assert.That(FailureText(missingLabel, "ElementPath")).IsEqualTo("Ledger.Add");
        }
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "LedgerActions");
            var emptyLabel = await InvokeHandler(actions, "AddAsync", "led_missing", "");
            await Assert.That(Succeeded(emptyLabel)).IsFalse();
            await Assert.That(FailureKindOf(emptyLabel)).IsEqualTo("Policy");
            await Assert.That(FailureText(emptyLabel, "Guard")).IsEqualTo("Length(label) > 0");
            await Assert.That(FailureText(emptyLabel, "ElementPath")).IsEqualTo("Ledger.Add");
        }
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "LedgerActions");
            var missingRow = await InvokeHandler(actions, "AddAsync", "led_missing", "ok");
            await Assert.That(Succeeded(missingRow)).IsFalse();
            await Assert.That(FailureKindOf(missingRow)).IsEqualTo("MissingTarget");
            await Assert.That(FailureText(missingRow, "ElementPath")).IsEqualTo("Ledger.id");
        }

        var scenario = ParityScenario.FromDsl(
            MissingRowGuardFixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal),
            "MissingRowGuardParity");
        var (simulate, printed) = scenario.Run(side => {
            var ledger = side.Create("Ledger");
            side.Use(ledger);
            side.Invoke("Add", ("label", null));
            side.Invoke("Add", ("label", ""));
            side.Invoke("Add", ("label", "ok"));
        });
        foreach (var outcomes in new[] { simulate, printed }) {
            await Assert.That(string.Join(",", outcomes.Select(outcome => outcome.Success)))
                .IsEqualTo("True,True,False,False,True");
            await Assert.That(outcomes[2].FailureKind).IsEqualTo("Required");
            await Assert.That(outcomes[2].FailurePath).IsEqualTo("Ledger.Add");
            await Assert.That(outcomes[3].FailureKind).IsEqualTo("Policy");
            await Assert.That(outcomes[3].FailurePath).IsEqualTo("Ledger.Add");
        }
    }

}
