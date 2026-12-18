using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Poly.Tests.Integration;

/// <summary>The probe runner over a fake handler: no host is booted.</summary>
public class RequestMatrixProbeTests {
    private sealed class Fake(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request, body);
        }
    }

    private static readonly DomainMatrix Matrix = new("d", [new EntityMatrix(
        "Thing", "/api/things", "Code",
        JsonNode.Parse("""{"Code":"a","Name":"x"}""")!.AsObject(),
        JsonNode.Parse("{}")!.AsObject(),
        new ActionProbe("Do", JsonNode.Parse("{}")!.AsObject(), JsonNode.Parse("""{"n":1}""")!.AsObject()))]);

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static async Task<Dictionary<string, ProbeObservation>> Run(bool listThrows = true) {
        var handler = new Fake((request, body) => {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/api/things")
                return listThrows ? throw new HttpRequestException("refused") : Json(HttpStatusCode.OK, "[]");
            if (request.Method == HttpMethod.Post && path == "/api/things") {
                if (body == "{}")
                    return Json(HttpStatusCode.BadRequest, "{}");
                var created = Json(HttpStatusCode.Created, "{}");
                created.Headers.Location = new Uri("/api/things/a", UriKind.Relative);
                return created;
            }
            if (request.Method == HttpMethod.Get && path == "/api/things/a")
                return Json(HttpStatusCode.OK, """{"code":"a","name":"x"}""");
            if (request.Method == HttpMethod.Post && path == "/api/things/a/do")
                return body == "{}" ? new HttpResponseMessage(HttpStatusCode.OK) : Json(HttpStatusCode.BadRequest, "{}");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var side = new HttpSide(new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000") });
        return (await RequestMatrix.RunAsync(side, Matrix)).ToDictionary(o => o.Probe);
    }

    [Test]
    public async Task RunAsync_TransportFailure_ObservesStatusErrNotStatusZero() {
        var all = await Run();

        await Assert.That(all["Thing.List"].Passed).IsFalse();
        await Assert.That(all["Thing.List"].Observed).IsEqualTo("status=err;location=none");
    }
}