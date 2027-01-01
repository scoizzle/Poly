using System.Reflection;
using System.Text;
using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using Poly.Compilation;
using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// #1646: generated *Actions handlers take entity-reference action parameters as their target's
/// route key, resolve the tracked entity (and the navigations read through it) in the handler's
/// DbContext, and fail closed with typed failures. HTTP endpoints pass the key once and map a
/// missing key to 404; the simulator and printed module keep agreeing on the domain semantics.
/// </summary>
public sealed class Wave11EntityReferenceHandlerIntegrationTests {
    private const string Fixture = """
        domain EntityRef
        uses sqlite

        Entitlement: public entity key(Id) {
          Id: Text unique prefixed("ent_")
          tenant: Tenant
          active: Boolean default(true)
        }

        Tenant: public entity key(Id) {
          Id: Text unique prefixed("ten_")
          active: Boolean default(true)
          ledgers: many Ledger
          Open: public action (entitlementRef: Entitlement) -> Ledger
            require entitlementRef tenant Id == Id
            require entitlementRef tenant active
            require entitlementRef active
          {
            create in ledgers { entitlement: entitlementRef }
          }
        }

        Ledger: public entity key(Id) {
          Id: Text unique prefixed("led_")
          entitlement: Entitlement
          tenant: Tenant
        }
        """;

    private const string SplitGuardFixture = """
        domain SplitGuard
        uses sqlite

        Entitlement: public entity key(Id) {
          Id: Text unique prefixed("ent_")
        }

        Ledger: public entity key(Id) {
          Id: Text unique prefixed("led_")
          note: Text default("")
        }

        Tenant: public entity key(Id) {
          Id: Text unique prefixed("ten_")
          ledgers: many Ledger
          Open: public action (entitlementRef: Entitlement, label: Text) -> Ledger
            require Length(label) > 0
          {
            create in ledgers { note: label }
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

    private static bool Succeeded(object? result) =>
        result is not null && (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;

    private static string? FailureKindOf(object result) =>
        result.GetType().GetProperty("Error")!.GetValue(result)?.GetType().GetProperty("Kind")!.GetValue(
            result.GetType().GetProperty("Error")!.GetValue(result))?.ToString();

    private static string? FailureProperty(object result, string member) =>
        result.GetType().GetProperty("Error")!.GetValue(result)?.GetType().GetProperty(member)!.GetValue(
            result.GetType().GetProperty("Error")!.GetValue(result)) as string;

    private static string? Text(object entity, string property) =>
        GeneratedEntity.Property(entity, property) as string;

    private static string Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    private static string Source(string poly, string fileName) {
        var result = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(poly, "Fixture.poly");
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
    public async Task Handler_EntityRefParameter_IsAKey_LoadsTrackedTargetAndReadNavigations() {
        var handlers = Source(Fixture, "EntityRefHandlers.cs");
        var open = MethodSource(handlers, "OpenAsync(string id", "\n    }\n");
        await Assert.That(open).Contains("OpenAsync(string id, string? entitlementRefId, CancellationToken ct = default)");
        await Assert.That(open).DoesNotContain("Entitlement entitlementRef");
        await Assert.That(open).Contains(
            "var entitlementRef = await _db.Entitlements.Include(x => x.Tenant).SingleOrDefaultAsync(x => x.Id == entitlementRefId, ct).ConfigureAwait(false);");

        using var model = EfModel.Create(Fixture, "EntityRefHandlers").EnsureSchema();
        var tenant = GeneratedEntity.Create(model, "Tenant");
        var tenantId = Text(tenant, "Id")!;
        var entitlement = GeneratedEntity.Create(model, "Entitlement", ("tenant", tenant));
        var entitlementId = Text(entitlement, "Id")!;
        model.Db.AddRange(tenant, entitlement);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TenantActions");
            var method = actions.GetType().GetMethod("OpenAsync", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
            var parameterTypes = method.GetParameters().Select(parameter => parameter.ParameterType.Name).ToArray();
            await Assert.That(string.Join(",", parameterTypes)).IsEqualTo("String,String,CancellationToken");
            await Assert.That(method.GetParameters().Any(parameter => parameter.ParameterType.Name == "Entitlement")).IsFalse();

            var result = await InvokeHandler(actions, "OpenAsync", tenantId, entitlementId);
            await Assert.That(Succeeded(result)).IsTrue()
                .Because($"a tracked entitlement key should resolve and pass the navigation guards: {FailureProperty(result, "Message")}");
        }

        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Ledgers")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Entitlements")).IsEqualTo("1");
    }

    [Test]
    public async Task Handler_MissingOrNullReference_FailsClosedWithTypedFailureAndNoMutation() {
        using var model = EfModel.Create(Fixture, "EntityRefMissing").EnsureSchema();
        var tenant = GeneratedEntity.Create(model, "Tenant");
        var tenantId = Text(tenant, "Id")!;
        var entitlement = GeneratedEntity.Create(model, "Entitlement", ("tenant", tenant));
        model.Db.AddRange(tenant, entitlement);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TenantActions");
            var missing = await InvokeHandler(actions, "OpenAsync", tenantId, "ent_missing");
            await Assert.That(Succeeded(missing)).IsFalse();
            await Assert.That(FailureKindOf(missing)).IsEqualTo("MissingTarget");
            await Assert.That(FailureProperty(missing, "Message")).IsEqualTo("Entitlement not found.");
            await Assert.That(FailureProperty(missing, "ElementPath")).IsEqualTo("Entitlement.id");
        }
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TenantActions");
            var absent = await InvokeHandler(actions, "OpenAsync", tenantId, null);
            await Assert.That(Succeeded(absent)).IsFalse();
            await Assert.That(FailureKindOf(absent)).IsEqualTo("Required");
            await Assert.That(FailureProperty(absent, "Message")).IsEqualTo("'entitlementRef' is required.");
        }
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TenantActions");
            var missingTenant = await InvokeHandler(actions, "OpenAsync", "ten_missing", "ent_missing");
            await Assert.That(Succeeded(missingTenant)).IsFalse();
            await Assert.That(FailureKindOf(missingTenant)).IsEqualTo("MissingTarget");
        }

        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Ledgers")).IsEqualTo("0");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Entitlements")).IsEqualTo("1");
    }

    [Test]
    public async Task Handler_MismatchedOrInactiveReference_FailsClosedAtGuard() {
        using var model = EfModel.Create(Fixture, "EntityRefGuard").EnsureSchema();
        var callerTenant = GeneratedEntity.Create(model, "Tenant");
        var foreignTenant = GeneratedEntity.Create(model, "Tenant");
        var inactiveTenant = GeneratedEntity.Create(model, "Tenant", ("active", false));
        var callerTenantId = Text(callerTenant, "Id")!;
        var foreignEntitlement = GeneratedEntity.Create(model, "Entitlement", ("tenant", foreignTenant));
        var foreignEntitlementId = Text(foreignEntitlement, "Id")!;
        var inactiveEntitlement = GeneratedEntity.Create(model, "Entitlement", ("tenant", inactiveTenant));
        var inactiveEntitlementId = Text(inactiveEntitlement, "Id")!;
        model.Db.AddRange(callerTenant, foreignTenant, inactiveTenant, foreignEntitlement, inactiveEntitlement);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TenantActions");
            var foreign = await InvokeHandler(actions, "OpenAsync", callerTenantId, foreignEntitlementId);
            await Assert.That(Succeeded(foreign)).IsFalse();
            await Assert.That(FailureKindOf(foreign)).IsEqualTo("Policy");
            await Assert.That(FailureProperty(foreign, "Message"))
                .IsEqualTo("'Open' blocked by guard 'entitlementRef where tenant Id == Id'.");
            await Assert.That(FailureProperty(foreign, "ElementPath")).IsEqualTo("Tenant.Open");
        }
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TenantActions");
            var inactive = await InvokeHandler(actions, "OpenAsync", Text(inactiveTenant, "Id")!, inactiveEntitlementId);
            await Assert.That(Succeeded(inactive)).IsFalse();
            await Assert.That(FailureKindOf(inactive)).IsEqualTo("Policy");
            await Assert.That(FailureProperty(inactive, "Message"))
                .IsEqualTo("'Open' blocked by guard 'entitlementRef where tenant active'.");
        }

        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Ledgers")).IsEqualTo("0");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Entitlements")).IsEqualTo("2");
    }

    private const string HttpFixture = """
        domain EntityRefHttp
        uses sqlite
        uses http

        Plan: public entity key(Id) {
          Id: Text unique length(1, 64)
          name: Text length(1, 64)
        }

        PlanChange: public entity key(Id) {
          Id: Text unique prefixed("pchg_")
          plan: Plan
          tenant: Tenant
        }

        Tenant: public entity key(Id) {
          Id: Text unique length(1, 64)
          planChanges: many PlanChange
          ChangePlan: public action (nextPlan: Plan) -> PlanChange
            require nextPlan name == "paid"
          {
            create in planChanges { plan: nextPlan }
          }
        }
        """;

    [Test]
    [ParallelLimiter<ChildProcessTestLimit>]
    public async Task Http_ActionWithEntityReference_ResolvesKeyOnceAndMapsMissingTo404() {
        var fixture = new PackOracleDomain("EntityRefHttp1646", HttpFixture, "/api/plans");
        await using var oracle = await PackOracle.BootAsync(fixture);

        using (var paid = await oracle.Client.PostAsync("/api/plans",
            new StringContent("""{"Id":"p1","name":"paid"}""", Encoding.UTF8, "application/json")))
            await Assert.That((int)paid.StatusCode).IsEqualTo(201).Because(await paid.Content.ReadAsStringAsync());
        using (var free = await oracle.Client.PostAsync("/api/plans",
            new StringContent("""{"Id":"p2","name":"free"}""", Encoding.UTF8, "application/json")))
            await Assert.That((int)free.StatusCode).IsEqualTo(201).Because(await free.Content.ReadAsStringAsync());
        using (var tenant = await oracle.Client.PostAsync("/api/tenants",
            new StringContent("""{"Id":"t1"}""", Encoding.UTF8, "application/json")))
            await Assert.That((int)tenant.StatusCode).IsEqualTo(201).Because(await tenant.Content.ReadAsStringAsync());

        using (var applied = await oracle.Client.PostAsync("/api/tenants/t1/changeplan",
            new StringContent("""{"NextPlanId":"p1"}""", Encoding.UTF8, "application/json")))
            await Assert.That((int)applied.StatusCode).IsEqualTo(200).Because(await applied.Content.ReadAsStringAsync());

        foreach (var body in new[] { """{"NextPlanId":"missing"}""", "{}", """{"NextPlanId":null}""" }) {
            using var missing = await oracle.Client.PostAsync("/api/tenants/t1/changeplan",
                new StringContent(body, Encoding.UTF8, "application/json"));
            await Assert.That((int)missing.StatusCode).IsEqualTo(404)
                .Because(body + ": " + await missing.Content.ReadAsStringAsync());
        }
        using (var rejected = await oracle.Client.PostAsync("/api/tenants/t1/changeplan",
            new StringContent("""{"NextPlanId":"p2"}""", Encoding.UTF8, "application/json")))
            await Assert.That((int)rejected.StatusCode).IsEqualTo(422).Because(await rejected.Content.ReadAsStringAsync());

        using var plans = await oracle.Client.GetAsync("/api/plans");
        await Assert.That((int)plans.StatusCode).IsEqualTo(200);
        using var json = JsonDocument.Parse(await plans.Content.ReadAsStringAsync());
        await Assert.That(json.RootElement.GetArrayLength()).IsEqualTo(2);
    }

    [Test]
    public async Task SimulatorAndPrintedModule_AgreeOnEntityReferenceGuardSemantics() {
        var scenario = ParityScenario.FromDsl(
            Fixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal), "EntityRefParity1646");
        var (simulate, printed) = scenario.Run(side => {
            var tenant = side.Create("Tenant")!;
            var other = side.Create("Tenant")!;
            var entitlement = side.Create("Entitlement", ("tenant", tenant))!;
            var foreign = side.Create("Entitlement", ("tenant", other))!;
            side.Use(tenant);
            side.Invoke("Open", ("entitlementRef", entitlement));
            side.Invoke("Open", ("entitlementRef", foreign));
        });
        var differences = ParityScenario.Differences(simulate, printed)
            .Where(difference => !difference.Contains("'Id' differs", StringComparison.Ordinal))
            .ToList();
        await Assert.That(differences).IsEmpty();

        await Assert.That(simulate[^2].Success).IsTrue();
        await Assert.That(simulate[^2].State["ledgers"]).IsEqualTo("1");
        await Assert.That(simulate[^1].Success).IsFalse();
        await Assert.That(simulate[^1].FailureKind).IsEqualTo("Policy");
        await Assert.That(simulate[^1].FailureGuard).IsEqualTo("entitlementRef where tenant Id == Id");
    }
    [Test]
    public async Task EntityRefAndClientGuard_KeepReferenceOrder_WithSharedValidationPhases() {
        var handlers = Source(SplitGuardFixture, "SplitGuardHandlers.cs");
        var tenant = Source(SplitGuardFixture, "Tenant.cs");
        var open = MethodSource(handlers, "OpenAsync(string id", "\n    }\n");
        var entryCall = open.IndexOf("Tenant.__ValidateOpen(entitlementRefId, label, true, false)", StringComparison.Ordinal);
        var refLoad = open.IndexOf("_db.Entitlements.SingleOrDefaultAsync(x => x.Id == entitlementRefId", StringComparison.Ordinal);
        var clientCall = open.IndexOf("Tenant.__ValidateOpen(entitlementRef, label, false, true)", StringComparison.Ordinal);
        var entityLoad = open.IndexOf("_db.Tenants.SingleOrDefaultAsync(x => x.Id == id", StringComparison.Ordinal);
        await Assert.That(entryCall).IsGreaterThanOrEqualTo(0);
        await Assert.That(refLoad).IsGreaterThan(entryCall);
        await Assert.That(clientCall).IsGreaterThan(refLoad);
        await Assert.That(entityLoad).IsGreaterThan(clientCall);
        await Assert.That(tenant).Contains("DomainFailure? __ValidateOpen(object? entitlementRef, string label, bool __validateEntry, bool __validateClient)");
        await Assert.That(tenant).Contains("if (!(label.Length > 0))");

        using var model = EfModel.Create(SplitGuardFixture, "SplitGuard").EnsureSchema();
        var tenantEntity = GeneratedEntity.Create(model, "Tenant");
        var entitlement = GeneratedEntity.Create(model, "Entitlement");
        var tenantId = Text(tenantEntity, "Id")!;
        var entitlementId = Text(entitlement, "Id")!;
        model.Db.AddRange(tenantEntity, entitlement);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TenantActions");
            var missing = await InvokeHandler(actions, "OpenAsync", tenantId, "ent_missing", "");
            await Assert.That(Succeeded(missing)).IsFalse();
            await Assert.That(FailureKindOf(missing)).IsEqualTo("MissingTarget");
        }
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TenantActions");
            var required = await InvokeHandler(actions, "OpenAsync", tenantId, "ent_missing", null);
            await Assert.That(Succeeded(required)).IsFalse();
            await Assert.That(FailureKindOf(required)).IsEqualTo("Required");
            await Assert.That(FailureProperty(required, "ElementPath")).IsEqualTo("Tenant.Open");
        }
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TenantActions");
            var guarded = await InvokeHandler(actions, "OpenAsync", tenantId, entitlementId, "");
            await Assert.That(Succeeded(guarded)).IsFalse();
            await Assert.That(FailureKindOf(guarded)).IsEqualTo("Policy");
            await Assert.That(FailureProperty(guarded, "Guard")).IsEqualTo("Length(label) > 0");
        }
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TenantActions");
            var opened = await InvokeHandler(actions, "OpenAsync", tenantId, entitlementId, "ok");
            await Assert.That(Succeeded(opened)).IsTrue();
        }

        var scenario = ParityScenario.FromDsl(
            SplitGuardFixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal), "SplitGuardParity");
        var (simulate, printed) = scenario.Run(side => {
            var owner = side.Create("Tenant")!;
            var target = side.Create("Entitlement")!;
            side.Use(owner);
            side.Invoke("Open", ("entitlementRef", target), ("label", ""));
            side.Invoke("Open", ("entitlementRef", target), ("label", "ok"));
        });
        foreach (var outcomes in new[] { simulate, printed }) {
            await Assert.That(outcomes[^2].Success).IsFalse();
            await Assert.That(outcomes[^2].FailureKind).IsEqualTo("Policy");
            await Assert.That(outcomes[^2].FailureGuard).IsEqualTo("Length(label) > 0");
            await Assert.That(outcomes[^1].Success).IsTrue();
        }
    }

}
