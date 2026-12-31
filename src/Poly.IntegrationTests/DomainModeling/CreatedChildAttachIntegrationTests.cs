using System.Reflection;

using Poly.Compilation;
using Poly.DomainModeling.Runtime;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// A dropped collection create-in whose action returns its target attaches the returned row even when
/// another action on the same entity records a captured child, and both rows persist through the
/// generated SQLite handlers and agree with the workspace simulator (#1753 follow-up).
/// </summary>
public sealed class CreatedChildAttachIntegrationTests {
    private const string Fixture = """
        domain AttachCase
        uses sqlite

        Doc: public entity key(Id) {
          Id: Text unique prefixed("doc_")
          title: Text
          ticks: Number default(0)
          entries: many Entry
          notes: many Note

          Capture: public action (text: Text) {
            create in notes { text: text }
          }
          Join: public action (text: Text) -> Entry {
            create in entries { text: text }
          }
          Tick: public action { assign ticks to ticks + 1 }
        }

        Entry: public entity key(Id) {
          Id: Text unique prefixed("ent_")
          text: Text
          doc: Doc

          Ping: public action { invoke doc.Tick }
        }

        Note: public entity key(Id) {
          Id: Text unique prefixed("note_")
          text: Text
          doc: Doc

          Ping: public action { invoke doc.Tick }
        }
        """;

    private const string StageAndInvokeFixture = """
        domain EntryCaptureCase
        uses sqlite

        Doc: public entity key(Id) {
          Id: Text unique prefixed("doc_")
          title: Text
          ticks: Number default(0)
          notes: many Note

          Capture: public action (text: Text) {
            create in notes { text: text }
          }
          Relay: public action (text: Text) {
            invoke Capture(text: text)
          }
          Tick: public action { assign ticks to ticks + 1 }
          Draft: stage { Publish: public action { transition to Published } }
          Published: stage { entry { create in notes { text: "published" } } }
        }

        Note: public entity key(Id) {
          Id: Text unique prefixed("note_")
          text: Text
          doc: Doc

          Ping: public action { invoke doc.Tick }
        }
        """;

    private const string SubscriptionFixture = """
        domain SubscriptionCaptureCase
        uses sqlite

        Run: public entity key(Id) {
          Id: Text unique prefixed("run_")
          title: Text
          Draft: stage { Publish: public action { transition to Published } }
          Published: stage { }
        }

        Tracker: public entity key(Id) {
          Id: Text unique prefixed("trk_")
          ticks: Number default(0)
          run: Run optional
          notes: many Note

          Tick: public action { assign ticks to ticks + 1 }
          when run Published { create in notes { text: "from subscription" } }
        }

        Note: public entity key(Id) {
          Id: Text unique prefixed("note_")
          text: Text
          tracker: Tracker

          Ping: public action { invoke tracker.Tick }
        }
        """;

    private const string CreateInitialEntryFixture = """
        domain CreateEntryCase
        uses sqlite

        Doc: public entity key(Id) {
          Id: Text unique prefixed("doc_")
          title: Text
          ticks: Number default(0)
          notes: many Note

          Tick: public action { assign ticks to ticks + 1 }
          Draft: stage { entry { create in notes { text: "draft" } } }
        }

        Note: public entity key(Id) {
          Id: Text unique prefixed("note_")
          text: Text
          doc: Doc

          Ping: public action { invoke doc.Tick }
        }
        """;

    private const string EmittedEntryFixture = """
        domain EmittedEntryCase
        uses sqlite

        Doc: public entity key(Id) {
          Id: Text unique prefixed("doc_")
          title: Text
          notes: many Note

          Capture: public action (text: Text) { create in notes { text: text } }
          Draft: stage { Publish: public action { transition to Published } }
          Published: stage { entry { create in notes { text: "published" } } }
        }

        Note: public entity key(Id) {
          Id: Text unique prefixed("note_")
          text: Text
          doc: Doc
        }
        """;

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

    private static string Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    [Test]
    public async Task ReturnedChildAttachesWhenSameEntityAlsoCaptures_AndSimulatorMatches() {
        var handlers = Source(Fixture, "AttachCaseHandlers.cs");
        var joinSource = MethodSource(handlers, "JoinAsync(string id", "\n    }\n");
        var captureSource = MethodSource(handlers, "CaptureAsync(string id", "\n    }\n");
        var tickSource = MethodSource(handlers, "TickAsync(string id", "\n    }\n");
        await Assert.That(joinSource).Contains("_db.Entries.Add(result.Value);");
        await Assert.That(joinSource).DoesNotContain("__TakeCreated");
        await Assert.That(captureSource).Contains("entity.__TakeCreated()");
        await Assert.That(captureSource).Contains("_db.Notes.Add(__created0)");
        await Assert.That(tickSource).DoesNotContain("__TakeCreated");
        await Assert.That(handlers).DoesNotContain("new List<object>()");
        var docSource = Source(Fixture, "Doc.cs");
        await Assert.That(docSource).Contains("return System.Array.Empty<object>();");
        await Assert.That(docSource).Contains("return __create0;");
        await Assert.That(docSource).DoesNotContain("DomainResult<Entry>.Success(__create0.Value)");

        using var model = EfModel.Create(Fixture, "CreatedChildAttach").EnsureSchema();
        var doc = GeneratedEntity.Create(model, "Doc", ("title", "seed"));
        var docId = (string)GeneratedEntity.Property(doc, "Id")!;
        model.Db.Add(doc);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "DocActions");
            var captured = await InvokeHandler(actions, "CaptureAsync", docId, "captured note");
            await Assert.That(Succeeded(captured)).IsTrue();
        }
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "DocActions");
            var joined = await InvokeHandler(actions, "JoinAsync", docId, "returned entry");
            await Assert.That(Succeeded(joined)).IsTrue();
            var entry = ResultValue(joined);
            await Assert.That(entry).IsNotNull();
            await Assert.That((string)GeneratedEntity.Property(entry!, "Id")!).StartsWith("ent_");
        }

        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Notes")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT text FROM Notes")).IsEqualTo("captured note");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Entries")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT text FROM Entries")).IsEqualTo("returned entry");

        var simulatorCompiled = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(Fixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal), "AttachCaseParity.poly");
        await Assert.That(simulatorCompiled.Succeeded).IsTrue();
        var simulator = new WorkspaceSimulator([simulatorCompiled]);
        var domainId = simulator.DomainIds.Single();
        var created = simulator.Create(domainId, "Doc", new Dictionary<string, object?> { ["title"] = "sim" });
        await Assert.That(created.Succeeded).IsTrue();
        var simDocId = created.InstanceId!;
        var simCapture = simulator.Invoke(domainId, simDocId, "Capture",
            new Dictionary<string, object?> { ["text"] = "captured note" });
        await Assert.That(simCapture.Succeeded).IsTrue().Because(simCapture.Message ?? "");
        var simJoin = simulator.Invoke(domainId, simDocId, "Join",
            new Dictionary<string, object?> { ["text"] = "returned entry" });
        await Assert.That(simJoin.Succeeded).IsTrue().Because(simJoin.Message ?? "");
        var instances = simulator.Instances(domainId);
        var notes = instances.Where(instance => instance.EntityName == "Note").ToList();
        var entries = instances.Where(instance => instance.EntityName == "Entry").ToList();
        await Assert.That(notes.Count).IsEqualTo(1);
        await Assert.That(notes[0].Properties["text"]).IsEqualTo("captured note");
        await Assert.That(entries.Count).IsEqualTo(1);
        await Assert.That(entries[0].Properties["text"]).IsEqualTo("returned entry");
        await Assert.That(simJoin.Value as ModuleInstance).IsNotNull();
    }

    [Test]
    public async Task StageEntryAndSameEntityInvokeCapturesDrain_AndSimulatorMatches() {
        var handlers = Source(StageAndInvokeFixture, "EntryCaptureCaseHandlers.cs");
        var publishSource = MethodSource(handlers, "PublishAsync(string id", "\n    }\n");
        var relaySource = MethodSource(handlers, "RelayAsync(string id", "\n    }\n");
        var tickSource = MethodSource(handlers, "TickAsync(string id", "\n    }\n");
        await Assert.That(publishSource).Contains("entity.__TakeCreated()");
        await Assert.That(publishSource).Contains("_db.Notes.Add(__created0)");
        await Assert.That(relaySource).Contains("entity.__TakeCreated()");
        await Assert.That(relaySource).Contains("_db.Notes.Add(__created0)");
        await Assert.That(tickSource).DoesNotContain("__TakeCreated");

        using var model = EfModel.Create(StageAndInvokeFixture, "EntryCapture").EnsureSchema();
        var doc = GeneratedEntity.Create(model, "Doc", ("title", "seed"));
        var docId = (string)GeneratedEntity.Property(doc, "Id")!;
        model.Db.Add(doc);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "DocActions");
            var published = await InvokeHandler(actions, "PublishAsync", docId);
            await Assert.That(Succeeded(published)).IsTrue();
        }
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "DocActions");
            var relayed = await InvokeHandler(actions, "RelayAsync", docId, "relayed");
            await Assert.That(Succeeded(relayed)).IsTrue();
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Notes")).IsEqualTo("2");
        await Assert.That(Scalar(model, "SELECT text FROM Notes WHERE text = 'published'")).IsEqualTo("published");
        await Assert.That(Scalar(model, "SELECT text FROM Notes WHERE text = 'relayed'")).IsEqualTo("relayed");

        var simulatorCompiled = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(StageAndInvokeFixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal), "EntryCaptureParity.poly");
        await Assert.That(simulatorCompiled.Succeeded).IsTrue();
        var simulator = new WorkspaceSimulator([simulatorCompiled]);
        var domainId = simulator.DomainIds.Single();
        var created = simulator.Create(domainId, "Doc", new Dictionary<string, object?> { ["title"] = "sim" });
        await Assert.That(created.Succeeded).IsTrue().Because(created.Message ?? "");
        var simDocId = created.InstanceId!;
        var simPublish = simulator.Invoke(domainId, simDocId, "Publish");
        await Assert.That(simPublish.Succeeded).IsTrue().Because(simPublish.Message ?? "");
        var simRelay = simulator.Invoke(domainId, simDocId, "Relay",
            new Dictionary<string, object?> { ["text"] = "relayed" });
        await Assert.That(simRelay.Succeeded).IsTrue().Because(simRelay.Message ?? "");
        var notes = simulator.Instances(domainId).Where(instance => instance.EntityName == "Note").ToList();
        await Assert.That(notes.Count).IsEqualTo(2);
        await Assert.That(notes.Select(note =>
                Convert.ToString(note.Properties["text"], System.Globalization.CultureInfo.InvariantCulture) ?? ""))
            .IsEquivalentTo(["published", "relayed"]);
    }

    [Test]
    public async Task SubscriptionHandler_CreatedChildDrains_AndSimulatorMatches() {
        var handlers = Source(SubscriptionFixture, "SubscriptionCaptureCaseHandlers.cs");
        var applySource = MethodSource(handlers, "ApplyTrackerRunPublishedAsync(", "\n    }\n");
        await Assert.That(applySource).Contains("entity.__TakeCreated()");
        await Assert.That(applySource).Contains("_db.Notes.Add(__created0)");

        using var model = EfModel.Create(SubscriptionFixture, "SubscriptionCapture").EnsureSchema();
        var run = GeneratedEntity.Create(model, "Run", ("title", "seed"));
        var runId = (string)GeneratedEntity.Property(run, "Id")!;
        var tracker = GeneratedEntity.Create(model, "Tracker", ("run", run));
        model.Db.AddRange(run, tracker);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "RunActions");
            var published = await InvokeHandler(actions, "PublishAsync", runId);
            await Assert.That(Succeeded(published)).IsTrue();
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Notes")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT text FROM Notes")).IsEqualTo("from subscription");

        var secondRun = GeneratedEntity.Create(model, "Run", ("title", "second"));
        var secondRunId = (string)GeneratedEntity.Property(secondRun, "Id")!;
        var secondTracker = GeneratedEntity.Create(model, "Tracker", ("run", secondRun));
        model.Db.AddRange(secondRun, secondTracker);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TrackerActions");
            var applied = await InvokeHandler(actions, "ApplyTrackerRunPublishedAsync", secondRunId, 1L,
                CancellationToken.None, true);
            await Assert.That(Succeeded(applied)).IsTrue();
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Notes")).IsEqualTo("2");

        var simulatorCompiled = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(SubscriptionFixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal), "SubscriptionCaptureParity.poly");
        await Assert.That(simulatorCompiled.Succeeded).IsTrue();
        var simulator = new WorkspaceSimulator([simulatorCompiled]);
        var domainId = simulator.DomainIds.Single();
        var simRun = simulator.Create(domainId, "Run", new Dictionary<string, object?> { ["title"] = "sim" });
        await Assert.That(simRun.Succeeded).IsTrue().Because(simRun.Message ?? "");
        var simTracker = simulator.Create(domainId, "Tracker",
            new Dictionary<string, object?> { ["run"] = simRun.InstanceId });
        await Assert.That(simTracker.Succeeded).IsTrue().Because(simTracker.Message ?? "");
        var simPublish = simulator.Invoke(domainId, simRun.InstanceId!, "Publish");
        await Assert.That(simPublish.Succeeded).IsTrue().Because(simPublish.Message ?? "");
        var notes = simulator.Instances(domainId).Where(instance => instance.EntityName == "Note").ToList();
        await Assert.That(notes.Count).IsEqualTo(1);
        await Assert.That(notes[0].Properties["text"]).IsEqualTo("from subscription");
    }

    [Test]
    public async Task CreateInitialEntryCaptureDrains_AndSimulatorMatches() {
        using var model = EfModel.Create(CreateInitialEntryFixture, "CreateInitialEntry").EnsureSchema();
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "DocActions");
            var created = await InvokeHandler(actions, "CreateAsync", "seed", null);
            await Assert.That(Succeeded(created)).IsTrue();
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Notes")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT text FROM Notes")).IsEqualTo("draft");

        var simulatorCompiled = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(CreateInitialEntryFixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal), "CreateInitialEntryParity.poly");
        await Assert.That(simulatorCompiled.Succeeded).IsTrue();
        var simulator = new WorkspaceSimulator([simulatorCompiled]);
        var domainId = simulator.DomainIds.Single();
        var simCreated = simulator.Create(domainId, "Doc", new Dictionary<string, object?> { ["title"] = "sim" });
        await Assert.That(simCreated.Succeeded).IsTrue().Because(simCreated.Message ?? "");
        var notes = simulator.Instances(domainId).Where(instance => instance.EntityName == "Note").ToList();
        await Assert.That(notes.Count).IsEqualTo(1);
        await Assert.That(notes[0].Properties["text"]).IsEqualTo("draft");
    }

    [Test]
    public async Task EmittedCollectionEntryCreatedChildAttaches_AndSimulatorMatches() {
        var docSource = Source(EmittedEntryFixture, "Doc.cs");
        var noteSource = Source(EmittedEntryFixture, "Note.cs");
        await Assert.That(docSource).Contains("CreateNotes(\"published\")");
        await Assert.That(noteSource + docSource).Contains("AttachNotes");

        using var model = EfModel.Create(EmittedEntryFixture, "EmittedEntry").EnsureSchema();
        var doc = GeneratedEntity.Create(model, "Doc", ("title", "seed"));
        var docId = (string)GeneratedEntity.Property(doc, "Id")!;
        model.Db.Add(doc);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "DocActions");
            var published = await InvokeHandler(actions, "PublishAsync", docId);
            await Assert.That(Succeeded(published)).IsTrue();
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Notes")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT text FROM Notes")).IsEqualTo("published");

        var simulatorCompiled = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(EmittedEntryFixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal), "EmittedEntryParity.poly");
        await Assert.That(simulatorCompiled.Succeeded).IsTrue();
        var simulator = new WorkspaceSimulator([simulatorCompiled]);
        var domainId = simulator.DomainIds.Single();
        var simDoc = simulator.Create(domainId, "Doc", new Dictionary<string, object?> { ["title"] = "sim" });
        await Assert.That(simDoc.Succeeded).IsTrue().Because(simDoc.Message ?? "");
        var simPublish = simulator.Invoke(domainId, simDoc.InstanceId!, "Publish");
        await Assert.That(simPublish.Succeeded).IsTrue().Because(simPublish.Message ?? "");
        var notes = simulator.Instances(domainId).Where(instance => instance.EntityName == "Note").ToList();
        await Assert.That(notes.Count).IsEqualTo(1);
        await Assert.That(notes[0].Properties["text"]).IsEqualTo("published");
    }
}
