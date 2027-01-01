using System.Text;
using System.Text.Json;

using Poly.IntegrationTests.Hosting;
using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// Wave 11 route-key unification (#1646/#1647): a workspace domain whose declared single
/// <c>key(...)</c> has no <c>unique</c> builds a working HTTP host, routes and DTOs by that key,
/// and resolves an entity-reference action parameter by that same declared Text key.
/// </summary>
[ParallelLimiter<ChildProcessTestLimit>]
public sealed class Wave11WorkspaceRouteKeyIntegrationTests {
    private const string Fixture = """
        domain WorkspaceKeys
        uses sqlite
        uses http

        Plan: public entity key(Id) {
          Id: Text
          Price: Number
        }

        Acct: public entity key(Id) {
          Id: Text
          Cost: Number default(0)
          Change: public action (plan: Plan) { assign Cost to plan Price }
        }
        """;

    private static Task<ProcessResult> Poly(params string[] args) =>
        PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles("Poly").Dll, args));

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static long NumberProperty(string json, string name) {
        using var document = JsonDocument.Parse(json);
        foreach (var property in document.RootElement.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value.GetInt64();
        throw new InvalidOperationException($"Property '{name}' not found in {json}");
    }

    [Test]
    [Timeout(480_000)]
    public async Task WorkspaceHttpHost_DeclaredKeyWithoutUnique_BuildsAndServesEntityRefAction(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "workspacekeys.poly"), Fixture);
        var output = Path.Combine(directory, "out");

        var build = await Poly("build", directory, "--out", output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);

        await EmittedProjectTests.SdkBuild(Path.Combine(output, "WorkspaceKeys"));
        var dll = Path.Combine(output, "WorkspaceKeys", "bin", "Debug", "net11.0", "WorkspaceKeys.dll");
        await using var oracle = await PackOracle.BootAppAsync(
            new CompiledApp(Path.GetDirectoryName(dll)!, dll, "WorkspaceKeys", "workspace-wave11-route-key"));

        using (var plan = await oracle.Client.PostAsync("/api/plans", Json("""{"Id":"p1","Price":10}""")))
            await Assert.That((int)plan.StatusCode).IsEqualTo(201).Because(await plan.Content.ReadAsStringAsync());
        using (var acct = await oracle.Client.PostAsync("/api/accts", Json("""{"Id":"a1","Cost":0}""")))
            await Assert.That((int)acct.StatusCode).IsEqualTo(201).Because(await acct.Content.ReadAsStringAsync());
        using (var other = await oracle.Client.PostAsync("/api/accts", Json("""{"Id":"a2","Cost":0}""")))
            await Assert.That((int)other.StatusCode).IsEqualTo(201).Because(await other.Content.ReadAsStringAsync());

        using (var changed = await oracle.Client.PostAsync("/api/accts/a1/change", Json("""{"PlanId":"p1"}""")))
            await Assert.That((int)changed.StatusCode).IsEqualTo(204).Because(await changed.Content.ReadAsStringAsync());
        using (var read = await oracle.Client.GetAsync("/api/accts/a1"))
            await Assert.That(NumberProperty(await read.Content.ReadAsStringAsync(), "Cost")).IsEqualTo(10);

        foreach (var body in new[] { """{"PlanId":"missing"}""", "{}", """{"PlanId":null}""" }) {
            using var missing = await oracle.Client.PostAsync("/api/accts/a2/change", Json(body));
            await Assert.That((int)missing.StatusCode).IsEqualTo(404)
                .Because(body + ": " + await missing.Content.ReadAsStringAsync());
        }
        using (var unchanged = await oracle.Client.GetAsync("/api/accts/a2"))
            await Assert.That(NumberProperty(await unchanged.Content.ReadAsStringAsync(), "Cost")).IsEqualTo(0);
    }
}