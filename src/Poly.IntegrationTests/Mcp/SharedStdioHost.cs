using System.Text.Json.Nodes;

namespace Poly.IntegrationTests.Mcp;

/// <summary>A stdio <c>poly mcp</c> child shared by the cases of one combined test. A case that fails
/// (including a dead child) disposes and restarts the host, so the next case runs on a fresh process.</summary>
internal sealed class SharedStdioHost : IDisposable {
    McpClient? _client;

    public async Task RunAsync(Func<Func<string, Dictionary<string, object?>, Task<JsonNode>>, Task> script) =>
        await RunClientAsync(async client => await script(async (name, arguments) => await client.CallAsync("tools/call", new JsonObject {
            ["name"] = name,
            ["arguments"] = System.Text.Json.JsonSerializer.SerializeToNode(arguments),
        })));

    public async Task RunClientAsync(Func<McpClient, Task> script) {
        var client = await EnsureAsync();
        try {
            await script(client);
        }
        catch {
            Reset();
            throw;
        }
    }

    async Task<McpClient> EnsureAsync() {
        if (_client is not null)
            return _client;
        var client = await PolyProcess.McpAsync(TimeSpan.FromSeconds(30));
        try {
            await client.InitializeAsync("2024-11-05");
        }
        catch {
            client.Dispose();
            throw;
        }
        _client = client;
        return client;
    }

    public void Reset() {
        _client?.Dispose();
        _client = null;
    }

    public void Dispose() => Reset();
}
