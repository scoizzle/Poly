using System.Reflection;
using System.Text.RegularExpressions;

using Microsoft.Extensions.Logging.Abstractions;

using ModelContextProtocol.Server;

using Poly.Mcp.Tools;

namespace Poly.Mcp.Surface;

/// <summary>
/// The guide content served as MCP resources and the resource registration for
/// <c>poly://guide</c>, <c>poly://guide/{section}</c>, <c>poly://guide/simulate</c> and
/// <c>poly://guide/analyze-codes</c>. Static reference text is a resource, not a tool choice.
/// </summary>
internal static class PolyGuide {
    private static readonly Regex VerifyMarkerLine = new(
        @"^[ \t]*<!--\s*poly-verify:.*?-->[ \t]*\r?\n", RegexOptions.Multiline | RegexOptions.Compiled);

    // GetDslGuide reads only the embedded resource; it never touches the store.
    private static readonly DslTool GuideTool = new(null!, NullLogger<DslTool>.Instance);

    internal static string StripVerifyMarkers(string guide) => VerifyMarkerLine.Replace(guide, "");

    /// <summary>The guide text for one topic, or null when the topic names no section.</summary>
    internal static string? Text(string? topic) {
        if (string.IsNullOrWhiteSpace(topic))
            return Quickstart;
        var key = topic.Trim();
        if (key.Equals("analyze-codes", StringComparison.OrdinalIgnoreCase))
            return AnalyzeCodes;
        var requested = key.Equals("simulate", StringComparison.OrdinalIgnoreCase) ? "15" : key;
        var response = GuideTool.GetDslGuide(requested);
        if (!response.Success || response.Data is null)
            return null;
        var data = System.Text.Json.JsonSerializer.SerializeToNode(response.Data);
        return data?["guide"]?.GetValue<string>() is { } guide ? StripVerifyMarkers(guide) : null;
    }

    internal const string Quickstart = """
        Poly models a domain as one executable .poly document: entities, typed properties
        with constraints, stages, actions, and policies. Write the domain down, let the
        analyzer prove it, then export or simulate it.

        Workflow: poly_define(poly) -> poly_check -> poly_export or poly_simulate.
        The first stateful call creates the implicit default workspace; its handle is
        returned in state.workspace. Pass workspace only to target another handle.

        domain Shop
        Product: entity {
          Sku: Text unique
          Price: Number range(0, 10000)
          Draft: stage { Publish: action { transition to Live } }
          Live: stage {}
        }

        Rules: properties are required unless `optional`; navigations are inline
        (`lines: many Line`); guards use `require Policy`; a first-stage
        `entry { assign Field to value }` initializes a field. Read poly://guide/{section}
        (e.g. poly://guide/3, poly://guide/http, poly://guide/simulate,
        poly://guide/analyze-codes) for depth.

        To get a running app, list `uses http` and `uses sqlite` under the domain line, then
        poly_export(format: "project", out: "/absolute/dir"). It writes a project and returns
        the `dotnet run` command. poly://guide/http is that app's contract.
        """;

    internal const string AnalyzeCodes = """
        # Analysis codes and traits

        `poly_analyze` reports findings as attributes; filter by `fact` (conversion,
        failure-path, data-contract), `kind`, `site`, `trait`, `implicitOnly`, `from` and
        `to`. Conversion filters imply conversions only. `fact:["conversion"]` lists every
        conversion fact, including ones without a CNV0001 diagnostic.

        ## Conversion findings (CNV)
        - `CNV0001` — a conversion the source writes or the language applies implicitly
          between types (numeric narrowing/widening, reference/boxing, nullable lift/unwrap,
          enum/numeric, declared or built-in conversion).

        Conversion kinds: Identity, ReferenceOrBoxing, ExplicitReference, NullableLift,
        NullableUnwrap, NullableLifted, Numeric, NativeInteger, EnumNumeric, Declared, BuiltIn.
        Conversion traits: `Lossy` (some source values lose precision, range or a fraction),
        `MayFail` (some source values fail at runtime), `EnvironmentDependent` (result depends
        on date format or decimal separator), `UnsoundRegion` (source was read with errors).

        ## Failure-path findings (FLP)
        - `FLP0001` — SwallowedFailure: a caught failure is not propagated (empty or swallowing
          handler).
        - `FLP0002` — ExceptionOriginLost: an exception is replaced by another without keeping
          the original as inner exception.
        - `FLP0003` — UnobservedTask: a task failure is never observed.
        - `FLP0004` — AsyncVoid: an async void method's failure cannot be observed.
        - `FLP0005` — TransactionInHandler: commit/rollback/savepoint work inside a failure
          handler.
        - `FLP0100` — BoundaryReachability: a consumer failure path reaches a provider sink
          across an explicit or resolved boundary.

        Failure-path kinds: SwallowedFailure, ExceptionOriginLost, UnobservedTask, AsyncVoid,
        TransactionInHandler, BoundaryReachability. Propagation: Escapes, Swallowed, Replaced,
        Unobserved, Unknown. Traits: `UnsoundRegion`, `Interprocedural`, `Boundary`,
        `Conditional`.

        ## Data-contract findings (DCT)
        - `DCT0001` — Type: consumer C# field and provider column types disagree.
        - `DCT0002` — LengthPrecisionScale: length, precision or scale disagrees.
        - `DCT0003` — Nullability: nullable/required mismatch.
        - `DCT0004` — PercentType: Oracle `%TYPE` column with no independent type assertion.

        Data-contract dimensions: Type, LengthPrecisionScale, Nullability, PercentType.
        """;
}

/// <summary>The guide resource methods; see <see cref="PolyGuide"/> for the text.</summary>
internal sealed class PolySurfaceResources {
    public string Guide() => PolyGuide.Text(null)!;

    public string Simulate() => PolyGuide.Text("simulate")!;

    public string AnalyzeCodes() => PolyGuide.Text("analyze-codes")!;

    public string GuideSection(string section) =>
        PolyGuide.Text(Uri.UnescapeDataString(section))
        ?? $"Unknown guide section '{section}'. Read poly://guide for the section index.";

    /// <summary>The one resource list the host registers, mirroring <c>PolySurfaceTools.McpTools</c>.</summary>
    internal static IReadOnlyList<McpServerResource> McpResources() => [
        Create(nameof(Guide), "poly://guide", "poly-guide", "Poly DSL quickstart",
            "Quickstart and workflow for the .poly DSL."),
        Create(nameof(Simulate), "poly://guide/simulate", "poly-guide-simulate", "Poly scenario step reference",
            "Step shapes, fields and semantics for poly_simulate."),
        Create(nameof(AnalyzeCodes), "poly://guide/analyze-codes", "poly-guide-analyze-codes", "Poly analysis codes and traits",
            "CNV, FLP and DCT codes and their kinds and traits for poly_analyze."),
        Create(nameof(GuideSection), "poly://guide/{section}", "poly-guide-section", "Poly DSL guide section",
            "One section of the Poly DSL guide by heading number or title (also http, simulate, analyze-codes)."),
    ];

    private static McpServerResource Create(string methodName, string uriTemplate, string name, string title, string description) {
        var method = typeof(PolySurfaceResources).GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Missing guide resource method '{methodName}'.");
        return McpServerResource.Create(method, new PolySurfaceResources(), new McpServerResourceCreateOptions {
            UriTemplate = uriTemplate,
            Name = name,
            Title = title,
            Description = description,
            MimeType = "text/markdown",
        });
    }
}
