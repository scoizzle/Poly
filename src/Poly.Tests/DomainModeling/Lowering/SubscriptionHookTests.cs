using System.Collections;
using System.Reflection;
using System.Runtime.Loader;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.EntityFrameworkCore;

using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;
using Poly.Interpretation;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// Slice 2 subscriber-only subscription plan: producer hook lowering/dispatch and generated
/// consumer subscription handlers (set-based fast path and ordered row-wise fallback).
/// </summary>
public sealed class SubscriptionHookTests {
    private static Domain ParseDomain(string poly) {
        var parser = new PolyDslParser(poly, TestCatalogs.Core.Authoring);
        var changes = parser.Parse();
        var empty = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, empty).ApplyAndAnalyze(changes);
        if (!result.Succeeded)
            throw new InvalidOperationException("Domain evolution failed: " + string.Join("; ",
                result.Analysis.Diagnostics.Where(d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error)
                    .Select(d => $"{d.Code}: {d.Message}")));
        return result.Root!;
    }

    private static (Domain Domain, CleanAnalysis Analysis, DomainSession Session) LowerWithHooks(
        string source, params SubscriptionHook[] hooks) {
        var domain = ParseDomain(source);
        var options = new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds) {
            WorkspaceDomainApi = true,
            SubscriptionHooks = hooks,
        };
        var session = DomainSession.Create(domain.Extensions, options).WithDomain(domain);
        var result = session.Analyze(domain);
        if (result.HasErrors)
            throw new InvalidOperationException(string.Join("; ",
                result.Diagnostics.Where(d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error).Select(d => d.Message)));
        var clean = result.RequireClean();
        return (domain, clean, session);
    }

    private static TypeDefinitionNode ModuleType(IReadOnlyList<TypeDefinitionNode> module, string name) =>
        module.Single(type => string.Equals(type.Name, name, StringComparison.Ordinal));

    private static MethodDefinitionNode Method(TypeDefinitionNode type, string name) =>
        type.Methods!.Single(method => string.Equals(method.Name, name, StringComparison.Ordinal));

    private static bool ContainsInvoke(Node? body, string methodName, string? receiverParameter = null) =>
        body is not null && LoweredModuleTestHelpers.PreOrder(body).Any(node =>
            node is Invoke { Delegate: Member member }
            && string.Equals(member.MemberName, methodName, StringComparison.Ordinal)
            && (receiverParameter is null
                || member.Value is Parameter parameter
                    && string.Equals(parameter.Name, receiverParameter, StringComparison.Ordinal)));

    private const string ProducerSource = """
        domain Shop

        Run: entity key(Id) {
          Id: Text
          Title: Text
          Draft: stage {
            Publish: action { transition to Published }
            FailPublish: action () require Title == "never" { transition to Published }
            Rename: action { assign Title to Title }
          }
          Published: stage { }
        }
        """;

    private static SubscriptionHook ProducerHook(
        SubscriptionObservableKind kind = SubscriptionObservableKind.Stage, string observable = "Published") =>
        new(
            SubscriptionId: "sub:Shop.Tracker.-.run." + kind.ToString().ToLowerInvariant() + "." + observable,
            ConsumerDomainName: "Shop",
            ConsumerEntityName: "Tracker",
            ConsumerStageName: null,
            RelationshipName: "run",
            ProducerDomainName: "Shop",
            ProducerEntityName: "Run",
            ObservableKind: kind,
            ObservableName: observable,
            ProducerKeyPropertyName: "Id",
            CarriedFields: [new SubscriptionHookField("Title", "Text")]);

    [Test]
    public async Task ProducerHookLowering_EmitsInterfaceParameterAndDispatch() {
        var hook = ProducerHook();
        var (domain, clean, session) = LowerWithHooks(ProducerSource, hook);
        var module = session.Lower(domain, clean);

        var hookInterface = ModuleType(module, SubscriptionHookFacts.InterfaceName(hook));
        await Assert.That(hookInterface.Form).IsEqualTo(TypeDeclarationForm.Interface);
        var handle = Method(hookInterface, SubscriptionHookFacts.HandlerMethodName);
        await Assert.That(handle.Parameters!.Select(p => p.Name).ToList())
            .IsEquivalentTo(["aggregateId", "version", "carried0"]);
        await Assert.That(handle.Parameters![2].TypeReference!.States(typeof(string))).IsTrue();

        var run = ModuleType(module, "Run");
        var publish = Method(run, "Publish");
        var handlerParameter = SubscriptionHookFacts.HandlerParameterName(hook);
        await Assert.That(publish.Parameters!.Any(p => p.Name == handlerParameter)).IsTrue();
        var parameter = publish.Parameters!.Single(p => p.Name == handlerParameter);
        await Assert.That(parameter.TypeReference is OptionalTypeReference).IsTrue();
        await Assert.That(ContainsInvoke(publish.Body, SubscriptionHookFacts.HandlerMethodName, handlerParameter)).IsTrue();
        await Assert.That(ContainsInvoke(Method(run, "__BodyOfPublish").Body, SubscriptionHookFacts.HandlerMethodName, handlerParameter)
            || ContainsInvoke(publish.Body, SubscriptionHookFacts.HandlerMethodName, handlerParameter)).IsTrue();
        // Rename cannot reach Published, so the stage hook is not threaded into it.
        await Assert.That(Method(run, "Rename").Parameters!.Any(p =>
            p.Name == SubscriptionHookFacts.HandlerParameterName(hook))).IsFalse();
        await Assert.That(Method(run, "FailPublish").Parameters!.Any(p =>
            p.Name == SubscriptionHookFacts.HandlerParameterName(hook))).IsTrue();
    }

    [Test]
    public async Task ProducerHookPrintedCSharp_MissingHandlerFailsClosed_SuccessDispatchesAndBumpsVersion() {
        var hook = ProducerHook(SubscriptionObservableKind.Stage, "Published");
        var (domain, clean, session) = LowerWithHooks(ProducerSource, hook);
        var source = session.EmitSingleUnit(domain, clean);
        var interfaceName = SubscriptionHookFacts.InterfaceName(hook);
        var probe = $$"""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Poly.Runtime;
            using Shop;
            namespace HookProbe;
            public sealed class Handler : {{interfaceName}}
            {
                public int Calls;
                public string? SeenId;
                public long SeenVersion;
                public string? SeenTitle;
                public CancellationToken SeenToken;
                public Task<DomainResult> HandleAsync(
                    string aggregateId, long version, string carried0, CancellationToken ct = default)
                {
                    Calls++;
                    SeenId = aggregateId;
                    SeenVersion = version;
                    SeenTitle = carried0;
                    SeenToken = ct;
                    return Task.FromResult(DomainResult.Success());
                }
            }
            public static class Runner
            {
                public static async Task<string> Execute()
                {
                    var created = Run.Create(id: "r1", title: "hello");
                    if (!created.IsSuccess) return "create failed: " + created.ErrorMessage;
                    var handler = new Handler();
                    using var cts = new CancellationTokenSource();
                    var failed = await created.Value.FailPublishAsync(handler, cts.Token);
                    if (failed.IsSuccess) return "guard did not fail";
                    if (handler.Calls != 0)
                        return "failed action emitted hook: " + handler.Calls;
                    if (created.Value.CurrentStage != RunStage.Draft)
                        return "failed action transitioned stage";
                    var unwired = await created.Value.PublishAsync(null, cts.Token);
                    if (unwired.IsSuccess || unwired.Error?.Kind != DomainFailureKind.MissingHandler)
                        return "unwired did not fail MissingHandler: " + unwired.Error?.Kind;

                    var fresh = Run.Create(id: "r2", title: "hello");
                    if (!fresh.IsSuccess) return "create2 failed";
                    var wired = await fresh.Value.PublishAsync(handler, cts.Token);
                    if (!wired.IsSuccess)
                        return "wired failed: " + wired.ErrorMessage;
                    if (handler.Calls != 1 || handler.SeenId != "r2" || handler.SeenVersion != 1 || handler.SeenTitle != "hello")
                        return $"dispatch mismatch: calls={handler.Calls} id={handler.SeenId} version={handler.SeenVersion} title={handler.SeenTitle}";
                    if (handler.SeenToken != cts.Token)
                        return "cancellation token was not forwarded to HandleAsync";
                    if (fresh.Value.CurrentStage != RunStage.Published)
                        return "stage not transitioned";
                    return "ok";
                }
            }
            """;
        await Assert.That(source).Contains(
            "Task<DomainResult> HandleAsync(string aggregateId, long version, string carried0, CancellationToken ct = default);");
        await Assert.That(source).Contains("CancellationToken ct = default");
        await Assert.That(source).Contains("await ");
        await Assert.That(source).Contains("HandleAsync(");
        await Assert.That(source).Contains(", ct)");
        var assembly = CompileAndLoad("ProducerHookProbe", [source, probe]);
        var runner = assembly.GetType("HookProbe.Runner")!;
        var task = (Task<string>)runner.GetMethod("Execute")!.Invoke(null, null)!;
        await Assert.That(await task).IsEqualTo("ok");
    }

    private static Assembly CompileAndLoad(string assemblyName, IReadOnlyList<string> sources) {
        var trees = sources.Select((source, index) => CSharpSyntaxTree.ParseText(source, path: $"Source{index}.cs")).ToArray();
        var compilation = CSharpCompilation.Create(
            assemblyName,
            trees,
            RoslynReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        if (!emit.Success)
            throw new InvalidOperationException(string.Join("\n",
                emit.Diagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).Take(30)));
        stream.Position = 0;
        var context = new AssemblyLoadContext(assemblyName, isCollectible: true);
        return context.LoadFromStream(stream);
    }

    // ── Consumer generated handler tests ────────────────────────────────

    private const string ConsumerSetBasedSource = """
        domain Sub
        uses persistence
        Run: entity key(Id) {
          Id: Text
          Title: Text
          Draft: stage {
            Publish: action { transition to Published }
          }
          Published: stage { }
        }
        Tracker: entity key(Id) {
          Id: Text
          run: Run optional
          draftRecorded: Boolean default(false)
          when run Published { assign draftRecorded to true }
        }
        """;

    private static string? StringProperty(object target, string name) =>
        GeneratedEntity.Property(target, name) as string;

    private static bool BoolProperty(object target, string name) =>
        (bool)GeneratedEntity.Property(target, name)!;

    private static long VersionOf(EfModel model, DbContext db, object entity) {
        var entry = db.Entry(entity);
        return Convert.ToInt64(entry.Property("Version").CurrentValue, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static IReadOnlyList<object> Rows(EfModel model, DbContext db, string entityName) {
        var set = (IEnumerable)typeof(DbContext).GetMethod("Set", Type.EmptyTypes)!
            .MakeGenericMethod(GeneratedEntity.Type(model, entityName))
            .Invoke(db, null)!;
        return set.Cast<object>().ToList();
    }

    private static object HandlerInstance(EfModel model, string entityName, DbContext db) {
        var actionsType = model.Assembly.GetTypes().Single(type => type.Name == entityName + "Actions");
        var constructor = actionsType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .OrderByDescending(candidate => candidate.GetParameters().Length)
            .First();
        var args = new object?[constructor.GetParameters().Length];
        for (var i = 0; i < args.Length; i++) {
            var parameter = constructor.GetParameters()[i];
            if (parameter.ParameterType.IsInstanceOfType(db))
                args[i] = db;
            else if (parameter.HasDefaultValue)
                args[i] = parameter.DefaultValue;
            else if (!parameter.ParameterType.IsValueType || Nullable.GetUnderlyingType(parameter.ParameterType) is not null)
                args[i] = null;
            else
                args[i] = Activator.CreateInstance(parameter.ParameterType);
        }
        return constructor.Invoke(args);
    }

    private static object InvokeSubscription(
        EfModel model, string entityName, DbContext db, string methodName,
        string? aggregateId, IReadOnlyList<object?>? carried = null, bool? checkTracked = null) {
        var actions = HandlerInstance(model, entityName, db);
        var method = actions.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(candidate => string.Equals(candidate.Name, methodName, StringComparison.Ordinal));
        var parameters = method.GetParameters();
        var args = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++) {
            var parameter = parameters[i];
            if (parameter.Name == "aggregateId") args[i] = aggregateId;
            else if (parameter.Name == "version") args[i] = 0L;
            else if (parameter.Name == "ct") args[i] = CancellationToken.None;
            else if (parameter.Name == "checkTracked") args[i] = checkTracked ?? (bool)parameter.DefaultValue!;
            else if (parameter.Name!.StartsWith("carried", StringComparison.Ordinal)) {
                var index = int.Parse(parameter.Name["carried".Length..], System.Globalization.CultureInfo.InvariantCulture);
                args[i] = carried is not null && index < carried.Count ? carried[index] : null;
            }
            else args[i] = parameter.HasDefaultValue ? parameter.DefaultValue : null;
        }
        var result = method.Invoke(actions, args)!;
        if (result is Task task) {
            try {
                task.GetAwaiter().GetResult();
            }
            catch (Exception exception) {
                throw new InvalidOperationException("Generated subscription handler threw: " + exception, exception);
            }
            result = result.GetType().GetProperty("Result")!.GetValue(result)!;
        }
        return result;
    }

    private static bool IsSuccess(object result) =>
        (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;

    private static string? FailureKind(object result) {
        var error = result.GetType().GetProperty("Error")!.GetValue(result);
        return error?.GetType().GetProperty("Kind")!.GetValue(error)?.ToString();
    }

    private static void SetProperty(object target, string name, object? value) {
        var property = target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"No property {name}");
        property.GetSetMethod(nonPublic: true)!.Invoke(target, [PrintedSupport.AdaptArgument(property.PropertyType, value)]);
    }

    private static string MethodNameFor(string domain, string consumer, string relationship, string kind, string observable, string? stage = null) =>
        SubscriptionHookFacts.ConsumerActionMethodName(
            $"sub:{domain}.{consumer}.{stage ?? "-"}.{relationship}.{kind}.{observable}");

    [Test]
    public async Task ConsumerHandler_SetBasedFlushesTrackedThenUpdatesUntrackedAndBumpsVersion() {
        var model = EfModel.Create(ConsumerSetBasedSource, "SbsSetBased").EnsureSchema();
        var run1 = GeneratedEntity.Create(model, "Run", ("Id", "r1"), ("Title", "one"));
        var run2 = GeneratedEntity.Create(model, "Run", ("Id", "r2"), ("Title", "two"));
        var t1 = GeneratedEntity.Create(model, "Tracker", ("Id", "t1"));
        var t2 = GeneratedEntity.Create(model, "Tracker", ("Id", "t2"));
        var t3 = GeneratedEntity.Create(model, "Tracker", ("Id", "t3"));
        SetProperty(t1, "Run", run1);
        SetProperty(t2, "Run", run1);
        SetProperty(t3, "Run", run2);
        model.Db.AddRange(run1, run2, t1, t2, t3);
        model.Db.SaveChanges();
        model.Db.ChangeTracker.Clear();

        // Seed exactly one tracked matching row; the other two stay untracked.
        var trackerType = GeneratedEntity.Type(model, "Tracker");
        var trackedT1 = Rows(model, model.Db, "Tracker").Single(row => StringProperty(row, "Id") == "t1");
        var methodName = MethodNameFor("Sub", "Tracker", "run", "stage", "Published");
        var result = InvokeSubscription(model, "Tracker", model.Db, methodName, "r1");
        await Assert.That(IsSuccess(result)).IsTrue().Because(FailureKind(result) ?? "");
        await Assert.That(BoolProperty(trackedT1, "draftRecorded")).IsTrue();

        model.Db.ChangeTracker.Clear();
        var rows = Rows(model, model.Db, "Tracker").ToDictionary(row => StringProperty(row, "Id")!, row => row);
        await Assert.That(BoolProperty(rows["t1"], "draftRecorded")).IsTrue();
        await Assert.That(BoolProperty(rows["t2"], "draftRecorded")).IsTrue();
        await Assert.That(BoolProperty(rows["t3"], "draftRecorded")).IsFalse();
        await Assert.That(VersionOf(model, model.Db, rows["t1"])).IsEqualTo(1L);
        await Assert.That(VersionOf(model, model.Db, rows["t2"])).IsEqualTo(1L);
        await Assert.That(VersionOf(model, model.Db, rows["t3"])).IsEqualTo(0L);
    }

    [Test]
    public async Task ConsumerHandler_FreshContextSkipsTrackedFlushAndUpdatesRowsOnce() {
        const string source = """
            domain Sub
            uses persistence
            Run: entity key(Id) {
              Id: Text
              Title: Text
              Draft: stage {
                Publish: action { transition to Published }
              }
              Published: stage { }
            }
            Tracker: entity key(Id) {
              Id: Text
              Note: Text default("")
              run: Run optional
              draftRecorded: Boolean default(false)
              when run Published { assign draftRecorded to true }
            }
            """;
        var model = EfModel.Create(source, "SbsFresh").EnsureSchema();
        var run = GeneratedEntity.Create(model, "Run", ("Id", "r1"), ("Title", "one"));
        var t1 = GeneratedEntity.Create(model, "Tracker", ("Id", "t1"));
        var t2 = GeneratedEntity.Create(model, "Tracker", ("Id", "t2"));
        SetProperty(t1, "Run", run);
        SetProperty(t2, "Run", run);
        model.Db.AddRange(run, t1, t2);
        model.Db.SaveChanges();
        model.Db.ChangeTracker.Clear();

        var tracked = Rows(model, model.Db, "Tracker").Single(row => StringProperty(row, "Id") == "t1");
        SetProperty(tracked, "Note", "dirty");
        var methodName = MethodNameFor("Sub", "Tracker", "run", "stage", "Published");
        var result = InvokeSubscription(model, "Tracker", model.Db, methodName, "r1", checkTracked: false);
        await Assert.That(IsSuccess(result)).IsTrue().Because(FailureKind(result) ?? "");

        model.Db.ChangeTracker.Clear();
        var rows = Rows(model, model.Db, "Tracker").ToDictionary(row => StringProperty(row, "Id")!, row => row);
        await Assert.That(BoolProperty(rows["t1"], "draftRecorded")).IsTrue();
        await Assert.That(BoolProperty(rows["t2"], "draftRecorded")).IsTrue();
        await Assert.That(VersionOf(model, model.Db, rows["t1"])).IsEqualTo(1L);
        await Assert.That(VersionOf(model, model.Db, rows["t2"])).IsEqualTo(1L);
        // The fresh-context path skips the change-tracker scan and tracked save; the dirty tracked
        // property is not flushed and only ExecuteUpdate's one Version bump lands.
        await Assert.That(StringProperty(rows["t1"], "Note")).IsEqualTo("");
    }

    [Test]
    public async Task ConsumerHandler_RequiredKeyFailsAndOptionalEmptyKeyIsNoOp() {
        const string requiredSource = """
            domain Sub
            uses persistence
            Run: entity key(Id) { Id: Text Title: Text default("") Draft: stage { Publish: action { transition to Published } } Published: stage { } }
            Tracker: entity key(Id) {
              Id: Text
              run: Run
              flag: Boolean default(false)
              when run Published { assign flag to true }
            }
            """;
        var model = EfModel.Create(requiredSource, "SbsRequired").EnsureSchema();
        var run = GeneratedEntity.Create(model, "Run", ("Id", "r1"));
        var tracker = GeneratedEntity.Create(model, "Tracker", ("Id", "t1"), ("run", run));
        model.Db.AddRange(run, tracker);
        model.Db.SaveChanges();
        model.Db.ChangeTracker.Clear();
        var methodName = MethodNameFor("Sub", "Tracker", "run", "stage", "Published");
        var missing = InvokeSubscription(model, "Tracker", model.Db, methodName, "");
        await Assert.That(IsSuccess(missing)).IsTrue();
        await Assert.That(BoolProperty(Rows(model, model.Db, "Tracker").Single(), "flag")).IsFalse();
        // Required empty keys are rejected at the producer boundary before a subscription fact exists.
        var requiredCompiled = new Poly.Compilation.WorkspaceCompiler(
            ProductCatalog.Catalog, new Poly.DomainModeling.Compile.SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile([
                new Poly.Compilation.WorkspaceDocument("producer.poly", """
                    domain Producer
                    uses sqlite
                    Run: internal entity key(Id) { Id: Text Title: Text default("") Draft: stage { Publish: internal action { transition to Published } } Published: stage { } }
                    """),
                new Poly.Compilation.WorkspaceDocument("consumer.poly", """
                    domain Consumer
                    uses sqlite
                    uses producer
                    Tracker: entity key(Id) { Id: Text run: Run flag: Boolean default(false) when run Published { assign flag to true } }
                    """),
            ]);
        var producer = requiredCompiled.Documents.Single(document => document.Domain?.Name == "Producer");
        await Assert.That(producer.Succeeded).IsTrue().Because(string.Join("; ", requiredCompiled.Diagnostics.Select(d => d.Message)));
        var producerSource = producer.Files.Single(file => file.FileName == "Run.cs").Source;
        await Assert.That(producerSource).Contains("Aggregate key is required");

        var optionalModel = EfModel.Create(ConsumerSetBasedSource, "SbsOptionalNoOp").EnsureSchema();
        var optionalRun = GeneratedEntity.Create(optionalModel, "Run", ("Id", "r1"), ("Title", "x"));
        var optionalTracker = GeneratedEntity.Create(optionalModel, "Tracker", ("Id", "t1"));
        SetProperty(optionalTracker, "Run", optionalRun);
        optionalModel.Db.AddRange(optionalRun, optionalTracker);
        optionalModel.Db.SaveChanges();
        optionalModel.Db.ChangeTracker.Clear();
        var noOp = InvokeSubscription(optionalModel, "Tracker", optionalModel.Db,
            MethodNameFor("Sub", "Tracker", "run", "stage", "Published"), "");
        await Assert.That(IsSuccess(noOp)).IsTrue();
        var row = Rows(optionalModel, optionalModel.Db, "Tracker").Single();
        await Assert.That(BoolProperty(row, "draftRecorded")).IsFalse();
        await Assert.That(VersionOf(optionalModel, optionalModel.Db, row)).IsEqualTo(0L);
    }

    [Test]
    public async Task ConsumerHandler_RowWiseCarriedFieldAndStageGate() {
        const string source = """
            domain Sub
            uses persistence
            Run: entity key(Id) {
              Id: Text
              Title: Text
              Draft: stage { Publish: action { transition to Published } }
              Published: stage { }
            }
            Tracker: entity key(Id) {
              Id: Text
              titleCopy: Text default("")
              run: Run optional
              Idle: stage {
                Activate: action { transition to Active }
              }
              Active: stage {
                when run Published as p { assign titleCopy to p Title }
              }
            }
            """;
        var model = EfModel.Create(source, "SbsRowWise").EnsureSchema();
        var run = GeneratedEntity.Create(model, "Run", ("Id", "r1"), ("Title", "copied"));
        var tracker = GeneratedEntity.Create(model, "Tracker", ("Id", "t1"));
        SetProperty(tracker, "Run", run);
        model.Db.AddRange(run, tracker);
        model.Db.SaveChanges();
        model.Db.ChangeTracker.Clear();
        var methodName = MethodNameFor("Sub", "Tracker", "run", "stage", "Published", "Active");
        // Tracker starts in Idle, not the Active receiver stage: the gate returns success without writing.
        var gated = InvokeSubscription(model, "Tracker", model.Db, methodName, "r1", ["copied"]);
        await Assert.That(IsSuccess(gated)).IsTrue();
        var before = Rows(model, model.Db, "Tracker").Single();
        await Assert.That(StringProperty(before, "titleCopy")).IsEqualTo("");
        GeneratedEntity.Invoke(model, before, "Activate");
        model.Db.SaveChanges();
        model.Db.ChangeTracker.Clear();
        var applied = InvokeSubscription(model, "Tracker", model.Db, methodName, "r1", ["copied"]);
        await Assert.That(IsSuccess(applied)).IsTrue().Because(FailureKind(applied) ?? "");
        var after = Rows(model, model.Db, "Tracker").Single();
        await Assert.That(StringProperty(after, "titleCopy")).IsEqualTo("copied");
    }

    [Test]
    public async Task ConsumerHandler_RowWiseOrdersReceiversByOrdinalRouteKey() {
        const string source = """
            domain Sub
            uses persistence
            Run: entity key(Id) {
              Id: Text
              Draft: stage { Publish: action { transition to Published } }
              Published: stage { }
            }
            Sink: internal entity key(Id) {
              Id: Text
              last: Text default("")
              Record: internal action (value: Text) { assign last to value }
            }
            Tracker: entity {
              Code: Text unique
              run: Run optional
              sink: Sink
              when run Published { invoke sink.Record(value: Code) }
            }
            """;
        var model = EfModel.Create(source, "SbsOrder").EnsureSchema();
        var run = GeneratedEntity.Create(model, "Run", ("Id", "r1"));
        var sink = GeneratedEntity.Create(model, "Sink", ("Id", "s1"));
        // Insert out of ordinal order; sorted processing ends at "b".
        var tb = GeneratedEntity.Create(model, "Tracker", ("Code", "b"), ("sink", sink));
        var ta = GeneratedEntity.Create(model, "Tracker", ("Code", "a"), ("sink", sink));
        SetProperty(tb, "Run", run);
        SetProperty(ta, "Run", run);
        model.Db.AddRange(run, sink, tb, ta);
        model.Db.SaveChanges();
        model.Db.ChangeTracker.Clear();
        var methodName = MethodNameFor("Sub", "Tracker", "run", "stage", "Published");
        var result = InvokeSubscription(model, "Tracker", model.Db, methodName, "r1");
        await Assert.That(IsSuccess(result)).IsTrue().Because(FailureKind(result) ?? "");
        model.Db.ChangeTracker.Clear();
        var reloaded = Rows(model, model.Db, "Sink").Single();
        await Assert.That(StringProperty(reloaded, "last")).IsEqualTo("b");
    }
}
