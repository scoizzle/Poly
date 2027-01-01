using System.Net;
using System.Text;
using System.Text.Json;

using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// The standalone per-domain host's action route loads the record once, still returns the missing-record
/// 404 before invalid-input validation, and keeps the 404 status/body stable.
/// </summary>
[ParallelLimiter<ChildProcessTestLimit>]
public sealed class StandaloneHostActionRouteIntegrationTests {
    private const string Fixture = """
        domain ActionRouteOnce
        uses sqlite
        uses http

        Window: public value {
          Start: Number range(0, 10)
        }

        Ledger: public entity key(Code) {
          Code: Text unique length(1, 16)
          status: Text default("open")
          Post: public action (window: Window)
            require status is "open"
          {
            assign status to "closed"
          }
        }
        """;

    private static int CountOccurrences(string text, string value) {
        var count = 0;
        var index = text.IndexOf(value, StringComparison.Ordinal);
        while (index >= 0) {
            count++;
            index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal);
        }
        return count;
    }

    private static async Task WaitForStableOutputAsync(PackOracle oracle) {
        var previous = oracle.StandardOutput;
        var stable = 0;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && stable < 3) {
            await Task.Delay(50);
            var current = oracle.StandardOutput;
            if (current == previous) {
                stable++;
            }
            else {
                previous = current;
                stable = 0;
            }
        }
    }

    private static async Task<(HttpStatusCode Status, string Body, int Selects)> SendAsync(
        PackOracle oracle, Func<Task<HttpResponseMessage>> send) {
        await WaitForStableOutputAsync(oracle);
        var before = oracle.StandardOutput;
        using var response = await send();
        var body = await response.Content.ReadAsStringAsync();

        var previous = oracle.StandardOutput;
        var stable = 0;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && stable < 3) {
            await Task.Delay(50);
            var current = oracle.StandardOutput;
            if (current == previous) {
                stable++;
            }
            else {
                previous = current;
                stable = 0;
            }
        }
        var after = oracle.StandardOutput;
        var added = after.StartsWith(before, StringComparison.Ordinal) ? after[before.Length..] : after;
        return (response.StatusCode, body, CountOccurrences(added, "SELECT "));
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [Test]
    public async Task ActionRoute_LoadsOnce_MissingRow404BeatsInvalidInput_AndKeepsBody() {
        var fixture = new PackOracleDomain("ActionRouteOnce", Fixture, "/api/ledgers");
        await using var oracle = await PackOracle.BootAsync(fixture, options: new PackOracleBootOptions { LogSql = true });

        using (var created = await oracle.Client.PostAsync("/api/ledgers", Json("""{"Code":"L1"}"""))) {
            await Assert.That((int)created.StatusCode).IsEqualTo(201)
                .Because(await created.Content.ReadAsStringAsync());
        }

        // Missing record plus an invalid value payload is still the missing-record 404, with the old body.
        var missing = await SendAsync(oracle, () => oracle.Client.PostAsync(
            "/api/ledgers/MISSING/post", Json("""{"Window":{"Start":99}}""")));
        await Assert.That((int)missing.Status).IsEqualTo(404).Because(missing.Body);
        using (var problem = JsonDocument.Parse(missing.Body)) {
            await Assert.That(problem.RootElement.GetProperty("title").GetString()).IsEqualTo("Not Found");
            await Assert.That(problem.RootElement.GetProperty("detail").GetString()).IsEqualTo("Ledger not found");
            await Assert.That(problem.RootElement.GetProperty("code").GetString()).IsEqualTo("actionrouteonce.ledger_not_found");
        }
        await Assert.That(missing.Selects).IsEqualTo(1);

        // The existing record with the same invalid payload still reaches validation and answers 400.
        var invalid = await SendAsync(oracle, () => oracle.Client.PostAsync(
            "/api/ledgers/L1/post", Json("""{"Window":{"Start":99}}""")));
        await Assert.That((int)invalid.Status).IsEqualTo(400).Because(invalid.Body);
        await Assert.That(invalid.Selects).IsEqualTo(1);

        // The valid request executes exactly one SELECT: the route no longer preloads and reloads.
        var valid = await SendAsync(oracle, () => oracle.Client.PostAsync(
            "/api/ledgers/L1/post", Json("""{"Window":{"Start":5}}""")));
        await Assert.That((int)valid.Status).IsEqualTo(204).Because(valid.Body);
        await Assert.That(valid.Selects).IsEqualTo(1);
    }
}
