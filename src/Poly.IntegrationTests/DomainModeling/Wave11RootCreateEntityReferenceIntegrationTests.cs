using System.Reflection;
using System.Text;

using Microsoft.EntityFrameworkCore;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// #1662: a root entity's generated CreateAsync takes an entity-reference create slot as the target's
/// route key, resolves the tracked target with the navigations Create reads through it inside its own
/// DbContext, and fails closed with typed MissingTarget/Required. The persisted root references the
/// existing row without inserting a second target or accepting a detached graph.
/// </summary>
public sealed class Wave11RootCreateEntityReferenceIntegrationTests {
    private const string Fixture = """
        domain ParityRootCreate
        uses sqlite

        ProcedureSeed: entity key(Id) {
          Id: Text unique prefixed("seed_")
          procedureName: Text length(1, 1024)
          note: Text optional
        }

        ExtractedAction: entity key(Id) {
          Id: Text unique prefixed("xact_")
          proposalKey: Text unique length(1, 128)
          procedureName: Text length(1, 1024)
          seed: ProcedureSeed
        }
        """;

    private const string HttpFixture = """
        domain ParityRootCreateHttp
        uses sqlite
        uses http

        ProcedureSeed: entity key(Id) {
          Id: Text unique length(1, 64)
          procedureName: Text length(1, 1024)
        }

        ExtractedAction: entity key(Id) {
          Id: Text unique length(1, 64)
          proposalKey: Text unique length(1, 128)
          procedureName: Text length(1, 1024)
          seed: ProcedureSeed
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

    private static object? ResultValue(object result) =>
        result.GetType().GetProperty("Value")!.GetValue(result);

    private static object? Failure(object result) =>
        result.GetType().GetProperty("Error")!.GetValue(result);

    private static string? FailureKindOf(object result) =>
        Failure(result)?.GetType().GetProperty("Kind")!.GetValue(Failure(result))?.ToString();

    private static string? FailureProperty(object result, string member) =>
        Failure(result)?.GetType().GetProperty(member)!.GetValue(Failure(result)) as string;

    private static string? Text(object? entity, string property) =>
        entity is null ? null : GeneratedEntity.Property(entity, property) as string;

    private static string Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    [Test]
    public async Task Handler_RootCreate_WithExistingSeed_ReferencesTrackedSeedAndPersistsOneRow() {
        using var model = EfModel.Create(Fixture, "RootCreateSeed").EnsureSchema();
        var seed = GeneratedEntity.Create(model, "ProcedureSeed",
            ("procedureName", "infer_orders"), ("note", "existing seed"));
        var seedId = Text(seed, "Id")!;
        model.Db.Add(seed);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        string rootId;
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "ExtractedActionActions");
            var method = actions.GetType().GetMethod("CreateAsync",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
            var parameterTypes = method.GetParameters().Select(parameter => parameter.ParameterType.Name).ToArray();
            await Assert.That(string.Join(",", parameterTypes)).IsEqualTo("String,String,String,CancellationToken");
            await Assert.That(method.GetParameters().Any(parameter => parameter.ParameterType.Name == "ProcedureSeed")).IsFalse();

            var result = await InvokeHandler(actions, "CreateAsync", "prop-1", "proc-one", seedId);
            await Assert.That(Succeeded(result)).IsTrue()
                .Because(FailureProperty(result, "Message") ?? "");
            var created = ResultValue(result)!;
            rootId = Text(created, "Id")!;
            await Assert.That(rootId).StartsWith("xact_");
            await Assert.That(Text(created, "procedureName")).IsEqualTo("proc-one");
            await Assert.That(context.ChangeTracker.Entries()
                .Single(entry => entry.Metadata.ClrType.Name == "ProcedureSeed").State.ToString())
                .IsEqualTo("Unchanged");
            await Assert.That(context.ChangeTracker.Entries()
                .Count(entry => entry.Metadata.ClrType.Name == "ExtractedAction")).IsEqualTo(1);
        }

        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM ProcedureSeeds")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM ExtractedActions")).IsEqualTo("1");
        using (var reload = model.NewContext()) {
            var root = GeneratedEntity.LoadWithInclude(model, reload, "ExtractedAction", "Seed");
            await Assert.That(Text(root, "Id")).IsEqualTo(rootId);
            var loadedSeed = GeneratedEntity.Property(root, "Seed");
            await Assert.That(loadedSeed).IsNotNull();
            await Assert.That(Text(loadedSeed, "Id")).IsEqualTo(seedId);
            await Assert.That(Text(loadedSeed, "procedureName")).IsEqualTo("infer_orders");
        }
    }

    [Test]
    public async Task Handler_RootCreate_MissingOrNullSeedFailsTyped_AndDetachedSeedGraphIsNeverAdded() {
        using var model = EfModel.Create(Fixture, "RootCreateSeedDetached").EnsureSchema();
        var seed = GeneratedEntity.Create(model, "ProcedureSeed", ("procedureName", "infer_orders"));
        var seedId = Text(seed, "Id")!;
        model.Db.Add(seed);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        // A caller-constructed, detached seed graph that is never persisted as a side effect.
        var detached = GeneratedEntity.Create(model, "ProcedureSeed", ("Id", seedId), ("procedureName", "detached"));
        await Assert.That(Text(detached, "Id")).IsEqualTo(seedId);

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "ExtractedActionActions");
            var missing = await InvokeHandler(actions, "CreateAsync", "prop-missing", "proc", "seed_missing");
            await Assert.That(Succeeded(missing)).IsFalse();
            await Assert.That(FailureKindOf(missing)).IsEqualTo("MissingTarget");
            await Assert.That(FailureProperty(missing, "Message")).IsEqualTo("ProcedureSeed not found.");
            await Assert.That(FailureProperty(missing, "ElementPath")).IsEqualTo("ProcedureSeed.id");

            var absent = await InvokeHandler(actions, "CreateAsync", "prop-null", "proc", null);
            await Assert.That(Succeeded(absent)).IsFalse();
            await Assert.That(FailureKindOf(absent)).IsEqualTo("Required");
            await Assert.That(FailureProperty(absent, "Message")).IsEqualTo("'seed' is required.");
            await Assert.That(FailureProperty(absent, "ElementPath")).IsEqualTo("ExtractedAction.seed");

            var created = await InvokeHandler(actions, "CreateAsync", "prop-ok", "proc", seedId);
            await Assert.That(Succeeded(created)).IsTrue()
                .Because(FailureProperty(created, "Message") ?? "");
            await Assert.That(context.ChangeTracker.Entries()
                .Any(entry => ReferenceEquals(entry.Entity, detached))).IsFalse();
        }

        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM ProcedureSeeds")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM ExtractedActions")).IsEqualTo("1");
    }

    [Test]
    public async Task Simulator_RootCreateWithSeedReference_ResolvesInstanceAndKeepsOneSeed() {
        var compiled = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(Fixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal), "RootCreateParity.poly");
        await Assert.That(compiled.Succeeded).IsTrue();
        var simulator = new WorkspaceSimulator([compiled]);
        var domainId = simulator.DomainIds.Single();
        var seed = simulator.Create(domainId, "ProcedureSeed", new Dictionary<string, object?> {
            ["procedureName"] = "infer_orders",
        });
        await Assert.That(seed.Succeeded).IsTrue();

        var created = simulator.Create(domainId, "ExtractedAction", new Dictionary<string, object?> {
            ["proposalKey"] = "p1",
            ["procedureName"] = "proc",
            ["seed"] = seed.InstanceId!,
        });
        await Assert.That(created.Succeeded).IsTrue().Because(created.Message ?? "");
        var instances = simulator.Instances(domainId);
        await Assert.That(instances.Count(instance => instance.EntityName == "ProcedureSeed")).IsEqualTo(1);
        await Assert.That(instances.Count(instance => instance.EntityName == "ExtractedAction")).IsEqualTo(1);
    }

    [Test]
    [NotInParallel]
    public async Task Http_RootCreateWithRequiredSeed_ResolvesKeyOnceAndMapsMissingTo404() {
        var fixture = new PackOracleDomain("RootCreateHttp1662", HttpFixture, "/api/procedureseeds");
        await using var oracle = await PackOracle.BootAsync(fixture);

        using (var seed = await oracle.Client.PostAsync("/api/procedureseeds",
            new StringContent("""{"Id":"seed1","procedureName":"infer_orders"}""", Encoding.UTF8, "application/json")))
            await Assert.That((int)seed.StatusCode).IsEqualTo(201).Because(await seed.Content.ReadAsStringAsync());
        using (var created = await oracle.Client.PostAsync("/api/extractedactions",
            new StringContent("""{"Id":"xact1","proposalKey":"p1","procedureName":"proc","SeedId":"seed1"}""", Encoding.UTF8, "application/json")))
            await Assert.That((int)created.StatusCode).IsEqualTo(201).Because(await created.Content.ReadAsStringAsync());

        using (var got = await oracle.Client.GetAsync("/api/extractedactions/xact1"))
            await Assert.That((int)got.StatusCode).IsEqualTo(200).Because(await got.Content.ReadAsStringAsync());
        using (var missing = await oracle.Client.PostAsync("/api/extractedactions",
            new StringContent("""{"Id":"xact2","proposalKey":"p2","procedureName":"proc","SeedId":"seed_missing"}""", Encoding.UTF8, "application/json")))
            await Assert.That((int)missing.StatusCode).IsEqualTo(404).Because(await missing.Content.ReadAsStringAsync());
        using (var absent = await oracle.Client.PostAsync("/api/extractedactions",
            new StringContent("""{"Id":"xact3","proposalKey":"p3","procedureName":"proc"}""", Encoding.UTF8, "application/json")))
            await Assert.That((int)absent.StatusCode).IsEqualTo(400).Because(await absent.Content.ReadAsStringAsync());
        using (var seeds = await oracle.Client.GetAsync("/api/procedureseeds"))
            await Assert.That((int)seeds.StatusCode).IsEqualTo(200);
        using (var actions = await oracle.Client.GetAsync("/api/extractedactions"))
            await Assert.That((int)actions.StatusCode).IsEqualTo(200);
    }
}
