using System.Text;
using System.Text.Json;

using Poly.IntegrationTests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// The HTTP boundary of an unanchored pattern matches the domain search semantics:
/// a substring match is accepted and a missing match is a typed Pattern failure.
/// </summary>
[ParallelLimiter<ChildProcessTestLimit>]
public sealed class PatternBoundaryIntegrationTests {
    private const string Fixture = """
        domain PatternBoundary
        uses sqlite
        uses http

        Code: public entity key(Id) {
          Id: Text
          Value: Text pattern("[A-Z]{3}")
        }
        """;

    [Test]
    public async Task UnanchoredPattern_HttpHostAcceptsSubstringMatchAndRejectsNonMatch() {
        var fixture = new PackOracleDomain("PatternBoundary", Fixture, "/api/codes");
        await using var oracle = await PackOracle.BootAsync(fixture);

        using (var accepted = await oracle.Client.PostAsync("/api/codes",
            new StringContent("""{"Id":"c1","Value":"xABCx"}""", Encoding.UTF8, "application/json"))) {
            await Assert.That((int)accepted.StatusCode).IsEqualTo(201)
                .Because(await accepted.Content.ReadAsStringAsync());
        }
        using (var prefix = await oracle.Client.PostAsync("/api/codes",
            new StringContent("""{"Id":"c2","Value":"ABCx"}""", Encoding.UTF8, "application/json"))) {
            await Assert.That((int)prefix.StatusCode).IsEqualTo(201)
                .Because(await prefix.Content.ReadAsStringAsync());
        }
        using (var rejected = await oracle.Client.PostAsync("/api/codes",
            new StringContent("""{"Id":"c3","Value":"xABx"}""", Encoding.UTF8, "application/json"))) {
            await Assert.That((int)rejected.StatusCode).IsEqualTo(400)
                .Because(await rejected.Content.ReadAsStringAsync());
            using var problem = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
            await Assert.That(problem.RootElement.GetProperty("title").GetString()).IsEqualTo("Pattern");
        }
    }
}