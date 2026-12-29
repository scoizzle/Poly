using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using ModelContextProtocol.Server;

using Poly.DomainModeling.Compile;
using Poly.Mcp.Sessions;
using Poly.Mcp.Surface;

namespace Poly.Mcp;

/// <summary>
/// The one MCP host entry. <c>poly mcp</c> calls it. Stdio transport, logs to stderr, the two
/// call filters, and the seven outcome tools, plus <c>poly_conversions</c> and <c>poly_analyze</c> when the caller can
/// answer them. The composition root supplies the model catalog and implicit library ids; this host library composes no
/// fixed catalog of its own.
/// </summary>
public static class PolyMcpHost {
    public static async Task RunAsync(
        string[] args,
        LibraryCatalog catalog,
        IReadOnlyList<string> implicitIds,
        CancellationToken cancel = default,
        string? executionOverlayId = null,
        LibraryCatalog? gateCatalog = null,
        Func<ConversionsRequest, CancellationToken, Task<ConversionsAnswer>>? conversions = null,
        Func<AnalyzeRequest, CancellationToken, Task<AnalyzeAnswer>>? analyze = null,
        Func<ImpactRequest, CancellationToken, Task<ImpactAnswer>>? impact = null,
        bool allowProjectEvaluation = false) {
        ArgumentNullException.ThrowIfNull(args);
        var composition = new McpSessionCatalog(catalog, implicitIds, executionOverlayId, gateCatalog);
        var builder = Host.CreateApplicationBuilder(args);

        builder.Logging.AddConsole(consoleLogOptions => {
            // Configure all logs to go to stderr
            consoleLogOptions.LogToStandardErrorThreshold = LogLevel.Trace;
        });

        builder.Services.Configure<McpSessionOptions>(builder.Configuration.GetSection("Mcp:Sessions"));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(composition);
        builder.Services.AddSingleton<ISessionStore, McpSessionStore>();
        builder.Services.AddHostedService<SessionEvictionService>();

        var mcp = builder.Services
            .AddMcpServer(options => options.ServerInstructions = PolyMcpInstructions.Text)
            .WithStdioServerTransport()
            .WithRequestFilters(filters => filters
                .AddCallToolFilter(TracingCallToolFilter.Filter)
                .AddCallToolFilter(ToolExceptionBoundary.Filter)
                .AddCallToolFilter(ArgumentValidationFilter.Filter)
                // Registered last = innermost: it sees the tool result before the outer filters.
                .AddCallToolFilter(EnvelopeTextFilter.Filter));

        // v2 is the only default surface: seven outcome tools. The old operation adapters remain
        // internal to PolySurfaceTools and are not registered as MCP tools. The tools are built
        // by the one factory so the published schema — `steps` takes an array or its JSON
        // text — is the same one the tests exercise.
        mcp.WithTools(PolySurfaceTools.McpTools());
        if (conversions is not null)
            mcp.WithTools([ConversionsMcpTool.Create(conversions, allowProjectEvaluation)]);
        if (analyze is not null)
            mcp.WithTools([AnalyzeMcpTool.Create(analyze, allowProjectEvaluation)]);
        if (impact is not null)
            mcp.WithTools([ImpactMcpTool.Create(impact, allowProjectEvaluation)]);

        var app = builder.Build();

        // Startup self-check: every registered tool's published inputSchema must map, or the host
        // refuses to serve. An unmapped tool would let a caller error reach the binder untyped.
        ArgumentSpecCatalog.SelfCheck(
            app.Services.GetRequiredService<IOptions<McpServerOptions>>().Value.ToolCollection
            ?? throw new InvalidOperationException("The MCP host has no tool collection to validate."));

        await app.RunAsync(cancel);
    }
}