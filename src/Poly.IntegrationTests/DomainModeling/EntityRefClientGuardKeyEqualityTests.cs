using System.Reflection;

using Poly.Compilation;
using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// Wave 3 review repro: a leading client-only guard that compares two entity-reference parameters
/// (<c>require first == second</c>) must accept the same target passed by two equal keys. The handler
/// receives keys as separate string instances (as JSON/route binding produces them).
/// </summary>
public sealed class EntityRefClientGuardKeyEqualityTests {
    private const string Fixture = """
        domain PairGuard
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
          Pair: public action (first: Entitlement, second: Entitlement, label: Text) -> Ledger
            require first == second
          {
            create in ledgers { note: label }
          }
        }
        """;

    private const string InequalityFixture = """
        domain PairInequalityGuard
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
          Pair: public action (first: Entitlement, second: Entitlement, label: Text) -> Ledger
            require first != second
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
        var method = handler.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        var parameters = method.GetParameters();
        var call = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++) {
            if (i < args.Length)
                call[i] = args[i];
            else if (parameters[i].HasDefaultValue)
                call[i] = parameters[i].DefaultValue;
            else
                call[i] = CancellationToken.None;
        }
        var task = (Task)method.Invoke(handler, call)!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static bool Succeeded(object result) =>
        (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;

    private static string? FailureKind(object result) =>
        result.GetType().GetProperty("Error")!.GetValue(result)?.GetType().GetProperty("Kind")!.GetValue(
            result.GetType().GetProperty("Error")!.GetValue(result))?.ToString();

    private static string? FailureGuard(object result) {
        var error = result.GetType().GetProperty("Error")!.GetValue(result);
        return error?.GetType().GetProperty("Guard")!.GetValue(error) as string;
    }

    [Test]
    public async Task SameTargetByEqualKeys_PassesEntityEqualityGuard_InHandlerAndSimulator() {
        using var model = EfModel.Create(Fixture, "PairGuard").EnsureSchema();
        var tenant = GeneratedEntity.Create(model, "Tenant");
        var entitlement = GeneratedEntity.Create(model, "Entitlement");
        var tenantId = (string)GeneratedEntity.Property(tenant, "Id")!;
        var entitlementId = (string)GeneratedEntity.Property(entitlement, "Id")!;
        model.Db.AddRange(tenant, entitlement);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        // Two equal keys in distinct string instances, as two bound request fields arrive.
        var firstKey = new string(entitlementId.AsSpan());
        var secondKey = new string(entitlementId.AsSpan());

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TenantActions");
            var result = await InvokeHandler(actions, "PairAsync", tenantId, firstKey, secondKey, "ok");
            await Assert.That(Succeeded(result)).IsTrue().Because($"guard={FailureGuard(result)}");
        }

        var scenario = ParityScenario.FromDsl(
            Fixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal), "PairGuardParity");
        var (simulate, printed) = scenario.Run(side => {
            var owner = side.Create("Tenant")!;
            var target = side.Create("Entitlement")!;
            side.Use(owner);
            side.Invoke("Pair", ("first", target), ("second", target), ("label", "ok"));
        });
        await Assert.That(simulate[^1].Success).IsTrue();
        await Assert.That(printed[^1].Success).IsTrue();
    }

    [Test]
    public async Task EqualKeys_FailInequalityGuard_WithPolicyBeforeMissingOwner() {
        using var model = EfModel.Create(InequalityFixture, "PairInequalityGuard").EnsureSchema();
        var tenant = GeneratedEntity.Create(model, "Tenant");
        var first = GeneratedEntity.Create(model, "Entitlement");
        var second = GeneratedEntity.Create(model, "Entitlement");
        var tenantId = (string)GeneratedEntity.Property(tenant, "Id")!;
        var firstId = (string)GeneratedEntity.Property(first, "Id")!;
        var secondId = (string)GeneratedEntity.Property(second, "Id")!;
        model.Db.AddRange(tenant, first, second);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TenantActions");
            var same = await InvokeHandler(actions, "PairAsync", tenantId, firstId, firstId, "ok");
            await Assert.That(Succeeded(same)).IsFalse();
            await Assert.That(FailureKind(same)).IsEqualTo("Policy");

            var differentKeys = await InvokeHandler(actions, "PairAsync", tenantId, firstId, secondId, "ok");
            await Assert.That(Succeeded(differentKeys)).IsTrue();
        }

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TenantActions");
            var missingOwner = await InvokeHandler(actions, "PairAsync", "ten_missing", firstId, firstId, "ok");
            await Assert.That(Succeeded(missingOwner)).IsFalse();
            await Assert.That(FailureKind(missingOwner)).IsEqualTo("Policy");
        }
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TenantActions");
            var missingOwnerDifferent = await InvokeHandler(actions, "PairAsync", "ten_missing", firstId, secondId, "ok");
            await Assert.That(Succeeded(missingOwnerDifferent)).IsFalse();
            await Assert.That(FailureKind(missingOwnerDifferent)).IsEqualTo("MissingTarget");
        }

        var scenario = ParityScenario.FromDsl(
            InequalityFixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal),
            "PairInequalityGuardParity");
        var (simulate, printed) = scenario.Run(side => {
            var owner = side.Create("Tenant")!;
            var first = side.Create("Entitlement")!;
            var second = side.Create("Entitlement")!;
            side.Use(owner);
            side.Invoke("Pair", ("first", first), ("second", first), ("label", "ok"));
            side.Invoke("Pair", ("first", first), ("second", second), ("label", "ok"));
        });
        foreach (var outcomes in new[] { simulate, printed }) {
            await Assert.That(outcomes[^2].Success).IsFalse();
            await Assert.That(outcomes[^2].FailureKind).IsEqualTo("Policy");
            await Assert.That(outcomes[^1].Success).IsTrue();
        }
    }

    [Test]
    public async Task MismatchedKeys_FailEqualityGuard_WithPolicyBeforeMissingOwner() {
        using var model = EfModel.Create(Fixture, "PairGuardOrdering").EnsureSchema();
        var first = GeneratedEntity.Create(model, "Entitlement");
        var second = GeneratedEntity.Create(model, "Entitlement");
        var firstId = (string)GeneratedEntity.Property(first, "Id")!;
        var secondId = (string)GeneratedEntity.Property(second, "Id")!;
        model.Db.AddRange(first, second);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TenantActions");
            var missingOwner = await InvokeHandler(actions, "PairAsync", "ten_missing", firstId, secondId, "ok");
            await Assert.That(Succeeded(missingOwner)).IsFalse();
            await Assert.That(FailureKind(missingOwner)).IsEqualTo("Policy");
        }
    }
}
