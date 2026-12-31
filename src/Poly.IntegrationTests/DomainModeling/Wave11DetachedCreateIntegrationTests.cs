using System.Collections;
using System.Reflection;

using Microsoft.EntityFrameworkCore;

using Poly.Compilation;
using Poly.DomainModeling.Runtime;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// #1651: an action returning a by-type (detached) created root entity persists the returned root
/// through the generated SQLite handler, returns its minted identity and state, and agrees with the
/// workspace simulator. Guard failures, missing targets, re-invocation and unique conflicts keep
/// their behavior without mutating the loaded row.
/// </summary>
public sealed class Wave11DetachedCreateIntegrationTests {
    private const string Fixture = """
        domain McpTools
        uses sqlite

        ToolDefinition: public entity key(Id) {
          Id: Text unique prefixed("tool_")
          name: Text unique
          description: Text length(1, 2048)
          implemented: Boolean default(true)
          exposesTenantArgument: Boolean default(false)

          ClosedSchema: policy { not exposesTenantArgument }
          Available: policy { implemented }

          Define: public action (toolName: Text, toolDescription: Text) -> ToolDefinition
            require Available
            require Length(toolDescription) > 0
            require Length(toolDescription) <= 2048
          {
            create ToolDefinition {
              name: toolName
              description: toolDescription
            }
          }
        }
        """;

    private const string ShadowKeyFixture = """
        domain ShadowRoot
        uses sqlite

        Template: public entity key(Id) {
          Id: Text unique
          Name: Text

          Spawn: public action (label: Text) -> Note {
            create Note { Label: label }
          }
        }

        Note: public entity {
          Label: Text unique
        }
        """;

    private const string StageMixedFixture = """
        domain Tickets
        uses sqlite

        Ticket: public entity key(TicketId) {
          TicketId: Text unique prefixed("tic_")
          Memo: Text
          Draft: stage {
            Cancel: public action -> Receipt { create Receipt { Note: "done" } }
            Activate: public action { transition to Active }
          }
          Active: stage { Cancel: public action { transition to Closed } }
          Closed: stage { }
        }
        Receipt: public entity key(ReceiptId) {
          ReceiptId: Text unique prefixed("rcp_")
          Note: Text unique
        }
        """;

    private static object NewHandler(EfModel model, object db, string name) {
        var type = model.Assembly.GetTypes().Single(type => type.Name == name);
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

    private static string Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    private static string? Text(object? entity, string property) =>
        entity is null ? null : GeneratedEntity.Property(entity, property) as string;

    private static string Source(string dsl, string fileName) {
        var result = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(dsl, "Fixture.poly");
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                result.Diagnostics.Where(diagnostic => diagnostic.IsError).Select(diagnostic => diagnostic.Message)));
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
    public async Task DetachedDefine_PersistsCreatedRoot_AndMatchesSimulatorBehavior() {
        var handlers = Source(Fixture, "McpToolsHandlers.cs");
        var defineSource = MethodSource(handlers, "DefineAsync(string id", "\n    }\n");
        await Assert.That(defineSource).Contains("_db.ToolDefinitions.Add(result.Value);");
        await Assert.That(defineSource).Contains(
            "McpToolsHandlerSupport.SaveAsync(_db, \"ToolDefinition\", result.Value.Id, ct)");
        await Assert.That(defineSource).DoesNotContain(
            "McpToolsHandlerSupport.SaveAsync(_db, \"ToolDefinition\", id, ct)");

        using var model = EfModel.Create(Fixture, "DetachedDefineHandler").EnsureSchema();
        var seed = GeneratedEntity.Create(model, "ToolDefinition", ("name", "existing"), ("description", "seed"));
        var oldId = Text(seed, "Id")!;
        model.Db.Add(seed);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        string firstId;
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "ToolDefinitionActions");
            var defined = await InvokeHandler(actions, "DefineAsync", oldId, "fresh-tool", "fresh description");
            await Assert.That(Succeeded(defined)).IsTrue()
                .Because($"a valid Define should persist: {FailureKindOf(defined)}");
            var created = ResultValue(defined);
            firstId = Text(created, "Id")!;
            await Assert.That(firstId).StartsWith("tool_");
            await Assert.That(firstId).IsNotEqualTo(oldId);
            await Assert.That(Text(created, "name")).IsEqualTo("fresh-tool");
            await Assert.That(Text(created, "description")).IsEqualTo("fresh description");
        }

        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM ToolDefinitions")).IsEqualTo("2");
        await Assert.That(Scalar(model, $"SELECT COUNT(*) FROM ToolDefinitions WHERE Id = '{firstId}'")).IsEqualTo("1");
        await Assert.That(Scalar(model, $"SELECT name || '|' || description || '|' || implemented FROM ToolDefinitions WHERE Id = '{oldId}'"))
            .IsEqualTo("existing|seed|1");
        await Assert.That(Scalar(model, $"SELECT name || '|' || description FROM ToolDefinitions WHERE Id = '{firstId}'"))
            .IsEqualTo("fresh-tool|fresh description");

        // Missing target and guard failures do not create or mutate rows.
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "ToolDefinitionActions");
            var missing = await InvokeHandler(actions, "DefineAsync", "tool_missing", "nope", "desc");
            await Assert.That(Succeeded(missing)).IsFalse();
            await Assert.That(FailureKindOf(missing)).IsEqualTo("MissingTarget");
        }
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "ToolDefinitionActions");
            var guarded = await InvokeHandler(actions, "DefineAsync", oldId, "guarded-tool", "");
            await Assert.That(Succeeded(guarded)).IsFalse();
            await Assert.That(FailureKindOf(guarded)).IsEqualTo("Policy");
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM ToolDefinitions")).IsEqualTo("2");
        await Assert.That(Scalar(model, $"SELECT name || '|' || description || '|' || implemented FROM ToolDefinitions WHERE Id = '{oldId}'"))
            .IsEqualTo("existing|seed|1");

        // Re-invocation persists another distinct row; a duplicate unique name maps to Unique.
        string secondId;
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "ToolDefinitionActions");
            var defined = await InvokeHandler(actions, "DefineAsync", oldId, "second-tool", "second description");
            await Assert.That(Succeeded(defined)).IsTrue();
            secondId = Text(ResultValue(defined), "Id")!;
            await Assert.That(secondId).IsNotEqualTo(firstId);
            await Assert.That(secondId).IsNotEqualTo(oldId);
        }
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "ToolDefinitionActions");
            var duplicate = await InvokeHandler(actions, "DefineAsync", oldId, "fresh-tool", "duplicate description");
            await Assert.That(Succeeded(duplicate)).IsFalse();
            await Assert.That(FailureKindOf(duplicate)).IsEqualTo("Unique");
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM ToolDefinitions")).IsEqualTo("3");
        await Assert.That(Scalar(model, $"SELECT COUNT(*) FROM ToolDefinitions WHERE Id = '{secondId}'")).IsEqualTo("1");
        await Assert.That(Scalar(model, $"SELECT name || '|' || description || '|' || implemented FROM ToolDefinitions WHERE Id = '{oldId}'"))
            .IsEqualTo("existing|seed|1");

        // The workspace simulator persists the returned detached root with the same observable shape.
        var simulatorCompiled = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(Fixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal), "McpToolsParity.poly");
        await Assert.That(simulatorCompiled.Succeeded).IsTrue();
        var simulator = new WorkspaceSimulator([simulatorCompiled]);
        var domainId = simulator.DomainIds.Single();
        var seedStep = simulator.Create(domainId, "ToolDefinition", new Dictionary<string, object?> {
            ["name"] = "existing",
            ["description"] = "seed",
        });
        await Assert.That(seedStep.Succeeded).IsTrue();
        var simOldId = seedStep.InstanceId!;
        var invoke = simulator.Invoke(domainId, simOldId, "Define", new Dictionary<string, object?> {
            ["toolName"] = "fresh-tool",
            ["toolDescription"] = "fresh description",
        });
        await Assert.That(invoke.Succeeded).IsTrue().Because(invoke.Message ?? "");
        var returned = invoke.Value as ModuleInstance;
        await Assert.That(returned).IsNotNull();
        var instances = simulator.Instances(domainId);
        await Assert.That(instances.Count).IsEqualTo(2);
        var simOld = instances.Single(instance => instance.Id == simOldId);
        await Assert.That(simOld.Properties["name"]).IsEqualTo("existing");
        await Assert.That(simOld.Properties["description"]).IsEqualTo("seed");
        var simNew = instances.Single(instance => instance.Id == returned!.Id);
        await Assert.That(Convert.ToString(simNew.Properties["Id"], System.Globalization.CultureInfo.InvariantCulture))
            .StartsWith("tool_");
        await Assert.That(simNew.Properties["name"]).IsEqualTo("fresh-tool");
        await Assert.That(simNew.Properties["description"]).IsEqualTo("fresh description");
        await Assert.That(returned!.Bag["Id"]).IsEqualTo(simNew.Properties["Id"]);
    }

    [Test]
    public async Task DetachedSpawn_ShadowKeyRoot_PersistsReturnsKeyOnReload_AndUniqueFailureClearsAddedState() {
        using var model = EfModel.Create(ShadowKeyFixture, "DetachedShadowKey").EnsureSchema();
        var template = GeneratedEntity.Create(model, "Template", ("Id", "tmpl_one"), ("Name", "t"));
        model.Db.Add(template);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        int noteId;
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TemplateActions");
            var spawned = await InvokeHandler(actions, "SpawnAsync", "tmpl_one", "fresh");
            await Assert.That(Succeeded(spawned)).IsTrue()
                .Because($"a valid Spawn should persist: {FailureKindOf(spawned)}");
            var created = ResultValue(spawned)!;
            await Assert.That(Text(created, "Label")).IsEqualTo("fresh");
            var key = context.ChangeTracker.Entries()
                .Single(entry => entry.Entity.GetType().Name == "Note")
                .Property("Id").CurrentValue;
            await Assert.That(key).IsNotNull();
            noteId = Convert.ToInt32(key, System.Globalization.CultureInfo.InvariantCulture);
            await Assert.That(noteId).IsGreaterThan(0);
            await Assert.That(context.ChangeTracker.HasChanges()).IsFalse();
        }

        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Notes")).IsEqualTo("1");
        await Assert.That(Scalar(model, $"SELECT Label FROM Notes WHERE Id = {noteId}")).IsEqualTo("fresh");
        using (var reload = model.NewContext()) {
            var loaded = GeneratedEntity.Find(model, reload, "Note", noteId);
            await Assert.That(Text(loaded, "Label")).IsEqualTo("fresh");
        }

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TemplateActions");
            var duplicate = await InvokeHandler(actions, "SpawnAsync", "tmpl_one", "fresh");
            await Assert.That(Succeeded(duplicate)).IsFalse();
            await Assert.That(FailureKindOf(duplicate)).IsEqualTo("Unique");
            await Assert.That(context.ChangeTracker.HasChanges()).IsFalse();
            await Assert.That(context.ChangeTracker.Entries()
                .Any(entry => entry.State.ToString() is "Added" or "Modified" or "Deleted")).IsFalse();
            await Assert.That(await context.SaveChangesAsync()).IsEqualTo(0);
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Notes")).IsEqualTo("1");
    }

    [Test]
    public async Task StageVariants_TypedDetachedAndVoid_HandlersPersistPerStageAndMapUniqueFailure() {
        using var model = EfModel.Create(StageMixedFixture, "StageMixedDetached").EnsureSchema();
        var draftTicket = GeneratedEntity.Create(model, "Ticket", ("Memo", "draft"));
        model.Db.Add(draftTicket);
        var activeTicket = GeneratedEntity.Create(model, "Ticket", ("Memo", "active"));
        model.Db.Add(activeTicket);
        await model.Db.SaveChangesAsync();
        var draftId = Text(draftTicket, "TicketId")!;
        var activeId = Text(activeTicket, "TicketId")!;
        model.Db.ChangeTracker.Clear();

        string receiptId;
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TicketActions");
            var cancelled = await InvokeHandler(actions, "CancelAsync", draftId);
            await Assert.That(Succeeded(cancelled)).IsTrue()
                .Because($"Draft Cancel should persist the detached Receipt: {FailureKindOf(cancelled)}");
            var receipt = ResultValue(cancelled)!;
            receiptId = Text(receipt, "ReceiptId")!;
            await Assert.That(Text(receipt, "Note")).IsEqualTo("done");
            await Assert.That(context.ChangeTracker.HasChanges()).IsFalse();
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Receipts")).IsEqualTo("1");
        await Assert.That(Scalar(model, $"SELECT Note FROM Receipts WHERE ReceiptId = '{receiptId}'")).IsEqualTo("done");

        // A duplicate detached root maps the save-time unique violation through the conditional branch.
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TicketActions");
            var duplicate = await InvokeHandler(actions, "CancelAsync", draftId);
            await Assert.That(Succeeded(duplicate)).IsFalse();
            await Assert.That(FailureKindOf(duplicate)).IsEqualTo("Unique");
            await Assert.That(context.ChangeTracker.HasChanges()).IsFalse();
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Receipts")).IsEqualTo("1");

        // The void stage variant saves and transitions the acting root without adding a detached entity.
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TicketActions");
            var activated = await InvokeHandler(actions, "ActivateAsync", activeId);
            await Assert.That(Succeeded(activated)).IsTrue()
                .Because($"Activate should transition: {FailureKindOf(activated)}");
            var cancelled = await InvokeHandler(actions, "CancelAsync", activeId);
            await Assert.That(Succeeded(cancelled)).IsTrue()
                .Because($"Active Cancel should succeed as void: {FailureKindOf(cancelled)}");
            await Assert.That(ResultValue(cancelled)).IsNull();
            await Assert.That(context.ChangeTracker.HasChanges()).IsFalse();
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Receipts")).IsEqualTo("1");
        using (var reload = model.NewContext()) {
            var setMethod = typeof(DbContext).GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .Single(method => method.Name == "Set" && method.IsGenericMethodDefinition
                    && method.GetGenericArguments().Length == 1 && method.GetParameters().Length == 0)
                .MakeGenericMethod(GeneratedEntity.Type(model, "Ticket"));
            var persisted = ((IEnumerable)setMethod.Invoke(reload, null)!).Cast<object>().ToList();
            var persistedDraft = persisted.Single(ticket => Text(ticket, "TicketId") == draftId);
            var persistedActive = persisted.Single(ticket => Text(ticket, "TicketId") == activeId);
            await Assert.That(GeneratedEntity.Property(persistedDraft, "CurrentStage")!.ToString()).IsEqualTo("Draft");
            await Assert.That(GeneratedEntity.Property(persistedActive, "CurrentStage")!.ToString()).IsEqualTo("Closed");
        }
    }
}
