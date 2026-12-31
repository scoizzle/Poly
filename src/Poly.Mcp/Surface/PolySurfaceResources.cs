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
        if (key.Equals("simulate", StringComparison.OrdinalIgnoreCase))
            return SimulateReference;
        var response = GuideTool.GetDslGuide(key);
        if (!response.Success || response.Data is null)
            return null;
        var data = System.Text.Json.JsonSerializer.SerializeToNode(response.Data);
        return data?["guide"]?.GetValue<string>() is { } guide ? StripVerifyMarkers(guide) : null;
    }

    internal const string Quickstart = """
        Poly models a domain as one executable .poly document: entities, typed properties
        with constraints, stages, actions and policies. Write it down, prove it, then
        export or simulate it.

        Workflow: poly_define(poly) -> poly_check -> poly_export or poly_simulate.
        The first stateful call creates the implicit default workspace; its handle is
        returned in state.workspace. Pass workspace only to target another handle.
        First call: name (single-domain) or path (dir; files name domains), one only.
        poly_define(edit: "[...]") edits the document in place with ops:
        {"op":"add","parent":"Product","dsl":"Amount: Decimal"}, add a top-level
        uses line with {"op":"add","parent":"","dsl":"uses http"}, remove a member
        with {"op":"remove","path":"Product.Note"}, or replace with
        {"op":"replace","path":"Product.Note","dsl":"Note: Text optional"}.

        domain Shop
        Product: entity {
          Sku: Text unique
          Price: Number range(0, 10000)
          Note: Text optional
          CanPublish: policy { Price > 0 }
          Draft: stage { Publish: action require CanPublish { transition to Live } }
          Live: stage {}
        }

        Rules: properties are required unless `optional`; types are Text, Number
        (int64), Decimal, Boolean, Date, DateTime, Time, Duration, Guid,
        enums or inline navigations (`lines: many Line`). Constraints follow the
        type, e.g. Number/Decimal range(min,max) inclusive, Text length(min,max);
        guards use `require Policy`; a first-stage `entry { assign Field to value }`
        initializes a field.

        Guide (poly://guide/{number or title}): 0 principles, 2 enums,
        3 entities/properties, 4 navigations, 5 stages, 6 actions, 7 subscriptions,
        8 policies, 9 effects, 10 unsupported, 11 additional, 12 authoring,
        13 example, 14 stability, 15 simulating; poly://guide/http,
        poly://guide/simulate, poly://guide/analyze-codes.

        For a running app, list `uses http` and `uses sqlite` under the domain line, then
        poly_export(format: "project", out: "/absolute/dir"). It writes a project and returns
        the `dotnet run` command; poly://guide/http is its contract.
        """;

    internal const string SimulateReference = """
        # Simulating a scenario

        Before create/invoke, call poly_inspect on the entity for required properties and the
        action's exact bare name; missing required properties fail that trace step.
        `steps` is a JSON array (or its JSON text) of objects; each carries `op` plus that op's keys.
        Unknown keys fail the step and name the valid keys.

        | op | required | optional |
        |---|---|---|
        | create | entity | properties (object), as (alias) |
        | link | sourceInstanceId, relationship, targetInstanceId | |
        | unlink | sourceInstanceId, relationship, targetInstanceId | |
        | invoke | instanceId, action (bare name, e.g. Publish) | args (object), as (alias for returned instance) |
        | evaluate | entity, policy, instanceId | |
        | get | instanceId | |
        | list | | entity |
        | drain | | domain (workspace) |

        Example:
        [{"op":"create","entity":"Account","properties":{"Name":"Acme"},"as":"acme"},
         {"op":"invoke","instanceId":"acme","action":"Publish"},
         {"op":"get","instanceId":"acme"}]

        A failed step is traced (`trace[i].ok=false`); earlier steps stay committed and the call
        itself is ok when the scenario ran. `reset:true` clears instances first; a successful
        poly_define clears them too. `stopOnError` default true. In a directory workspace each
        step may carry `domain` (default primary). `autoDeliver` (default true) dispatches
        subscription events synchronously; false defers them to `drain`.

        Full subscription, relay and failure semantics: poly://guide/15.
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
        - `FLP0006` — NullNotInSubquery: PL/SQL `NOT IN (subquery)` selects a nullable column
          without an `IS NOT NULL` filter.
        - `FLP0007` — NullNotInList: PL/SQL `NOT IN (list)` contains a NULL literal or a
          nullable expression.
        - `FLP0008` — NullableColumnComparison: PL/SQL static SQL compares a provably nullable
          column with `=`, `<>`, `!=` or `NOT (...)` without handling NULL.
        - `FLP0009` — NullLiteralComparison: `= NULL` or `<> NULL`, which is always unknown.
        - `FLP0010` — NullableVariableComparison: a PL/SQL `IF` compares a variable from a
          nullable column (via `%TYPE` or a fetch) without handling NULL.
        - `FLP0100` — BoundaryReachability: a consumer failure path reaches a provider sink
          across an explicit or resolved boundary.

        Failure-path kinds: SwallowedFailure, ExceptionOriginLost, UnobservedTask, AsyncVoid,
        TransactionInHandler, BoundaryReachability, NullNotInSubquery, NullNotInList,
        NullableColumnComparison, NullLiteralComparison, NullableVariableComparison.
        Propagation: Escapes, Swallowed, Replaced, Unobserved, Unknown. Severities:
        information, warning, hint. Traits: `UnsoundRegion`, `Interprocedural`, `Boundary`,
        `Conditional`. Unknown SQL column nullability produces no NULL-trap finding and a
        `nullability-unknown` coverage entry (`sql-nullability`).

        ## Data-contract findings (DCT)
        - `DCT0001` — Type: consumer C# field and provider column types disagree.
        - `DCT0002` — LengthPrecisionScale: length, precision or scale disagrees.
        - `DCT0003` — Nullability: nullable/required mismatch.
        - `DCT0004` — PercentType: Oracle `%TYPE` column with no independent type assertion.

        Data-contract dimensions: Type, LengthPrecisionScale, Nullability, PercentType.

        ## Contract and boundary map files
        contracts.contract: {"version":1,"contracts":[{"csharp":"Ns.Type.Prop","column":"ODPT.TABLE.COLUMN","plsql":["PKG.PROC.X"]}]}
        contracts.boundary: {"version":1,"edges":[{"consumer":"C.M","site":"csharp.boundary.dbcommand-text","provider":"PKG.PROC"}]}
        Both are strict JSON files inside the code root; malformed or ambiguous maps are refused.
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

    public string Http() => GuideSection("http");

    /// <summary>The one resource list the host registers, mirroring <c>PolySurfaceTools.McpTools</c>.</summary>
    internal static IReadOnlyList<McpServerResource> McpResources() => [
        Create(nameof(Guide), "poly://guide", "poly-guide", "Poly DSL quickstart",
            "Quickstart and workflow for the .poly DSL."),
        Create(nameof(Simulate), "poly://guide/simulate", "poly-guide-simulate", "Poly scenario step reference",
            "Step shapes, fields and semantics for poly_simulate."),
        Create(nameof(AnalyzeCodes), "poly://guide/analyze-codes", "poly-guide-analyze-codes", "Poly analysis codes and traits",
            "CNV, FLP and DCT codes and their kinds and traits for poly_analyze."),
        Create(nameof(Http), "poly://guide/http", "poly-guide-http", "Poly HTTP app contract",
            "The HTTP app contract a project export writes."),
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
