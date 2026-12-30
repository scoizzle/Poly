using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using Poly.Compilation;
using Poly.Diagnostics;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Dsl;
using Poly.Mcp.Sessions;
using Poly.Mcp.Tools;

using Entity = Poly.DomainModeling.Ontology.Entity;

namespace Poly.Mcp.Surface;

/// <summary>
/// The v2 agent surface: seven outcome tools over the same domain engine. The framing is
/// "describe the domain you are working in, prove it, then produce the artifact or
/// simulation the task needs" — not session administration or one tool per endpoint.
/// </summary>
[McpServerToolType]
internal sealed class PolySurfaceTools(ISessionStore store, ILogger<PolySurfaceTools> logger) {
    private readonly DslTool _dsl = new(store, NullLogger<DslTool>.Instance);
    private readonly QueryTool _query = new(store, NullLogger<QueryTool>.Instance);
    private readonly OracleTool _oracle = new(store, NullLogger<OracleTool>.Instance);
    private readonly RuntimeTool _runtime = new(store, NullLogger<RuntimeTool>.Instance);
    private readonly PolicyTool _policy = new(store, NullLogger<PolicyTool>.Instance);
    private readonly SessionTool _session = new(store, NullLogger<SessionTool>.Instance);

    private const int FindingCap = 20;
    private const int InlineLimit = 4000;

    /// <summary>
    /// The one tool builder: the host serves exactly what this returns and every test builds its
    /// tools from here, so no caller can see a schema the host does not publish. The SDK's
    /// <c>WithTools&lt;T&gt;</c> cannot carry <see cref="McpServerToolCreateOptions"/>, and the
    /// published schema is the argument contract the pre-binder validator derives from.
    /// </summary>
    internal static IReadOnlyList<McpServerTool> McpTools() =>
        [.. typeof(PolySurfaceTools).GetMethods()
            .Select(method => (Method: method, Attribute: method.GetCustomAttribute<McpServerToolAttribute>()))
            .Where(pair => pair.Attribute?.Name is not null)
            .Select(pair => McpServerTool.Create(pair.Method, Instance, CreateOptions()))];

    /// <summary>One target per call, as <c>WithTools&lt;T&gt;</c> did: the tool adapters are per instance.</summary>
    private static readonly Func<RequestContext<CallToolRequestParams>, object> Instance =
        context => ActivatorUtilities.CreateInstance<PolySurfaceTools>(context.Services!);

    private static McpServerToolCreateOptions CreateOptions() => new() {
        SchemaCreateOptions = new AIJsonSchemaCreateOptions {
            TransformOptions = new AIJsonSchemaTransformOptions {
                TransformSchemaNode = (context, node) =>
                    context.Path.Length == 2 && context.Path[0] == "properties" && context.Path[1] == "steps"
                        && node is JsonObject property
                        ? StepsAsArrayOrText(property)
                        : node,
            },
        },
    };

    /// <summary>
    /// #488: an agent's natural `steps` is the array the description names, so the schema
    /// publishes the array beside the JSON text the binder takes. The rest of the property —
    /// its description, and the parent's required set — is carried through untouched.
    /// </summary>
    private static JsonNode StepsAsArrayOrText(JsonObject property) {
        property["type"] = new JsonArray("string", "array");
        return property;
    }

    // ── 1. guide ────────────────────────────────────────────────

    [McpServerTool(Name = "poly_guide", Title = "Learn the Poly DSL", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(PolyOutputSchema)), Description("Learn the .poly surface: the minimal document, the author→prove→export workflow, the unsupported constructs, and a section index. Omit topic for a short quickstart; pass a section number or title (or \"all\") for depth, or \"http\" for the contract of the HTTP app a project export writes. Start here on the first Poly task.")]
    public PolyResponse Guide(
        [Description("Optional guide section number or title, or a word from subsection titles such as \"http\"; omit for the quickstart.")] string? topic = null) {
        if (string.IsNullOrWhiteSpace(topic)) {
            return new PolyResponse(
                Ok: true,
                Summary: "Poly quickstart.",
                Findings: [],
                Data: new { guide = Quickstart },
                Next: ["poly_workspace", "poly_define", "poly_check"],
                State: null);
        }

        var response = _dsl.GetDslGuide(topic);
        return new PolyResponse(
            Ok: response.Success,
            Summary: response.Message,
            Findings: [],
            Data: WithoutVerifyMarkers(response.Data),
            Next: response.Success ? ["poly_define", "poly_check"] : ["poly_guide"],
            State: null);
    }

    // The guide file carries test-harness markers (<!-- poly-verify: ... -->) above its fences.
    // Every topic this tool serves passes here once; the markers stay in the file for the tests.
    private static readonly Regex VerifyMarkerLine = new(@"^[ \t]*<!--\s*poly-verify:.*?-->[ \t]*\r?\n", RegexOptions.Multiline | RegexOptions.Compiled);

    internal static string StripVerifyMarkers(string guide) => VerifyMarkerLine.Replace(guide, "");

    private static object? WithoutVerifyMarkers(object? data) {
        if (data is null)
            return null;
        var node = JsonSerializer.SerializeToNode(data)!.AsObject();
        if (node["guide"]?.GetValue<string>() is { } guide)
            node["guide"] = StripVerifyMarkers(guide);
        return node;
    }

    // ── 2. open ─────────────────────────────────────────────────

    [McpServerTool(Name = "poly_workspace", Title = "Manage the Poly workspace", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(PolyOutputSchema)), Description("Creates, lists, or closes a Poly workspace. A workspace is the handle every stateful call needs — keep one per task. op=create (default) returns the handle and state; op=list returns the current workspaces; op=close with workspace removes it when the task is done. An expired or unknown handle returns WORKSPACE_REQUIRED, never an empty model.")]
    public PolyResponse Workspace(
        [Description("create (default), list, or close")] string? op = null,
        [Description("Optional model name for create, e.g. \"Returns\".")] string? name = null,
        [Description("Workspace handle to close when op=close.")] string? workspace = null,
        [Description("For create: a directory of *.poly documents compiled as a multi-domain workspace. The returned workspace handle can be passed to poly_simulate.")] string? path = null) {
        var action = string.IsNullOrWhiteSpace(op) ? "create" : op.Trim().ToLowerInvariant();
        if (action == "list") {
            var workspaces = store.ListSessions()
                .Select(StateOf)
                .Where(state => state is not null)
                .ToList();
            return new PolyResponse(
                Ok: true,
                Summary: $"{workspaces.Count} workspace(s) in this process.",
                Findings: [],
                Data: new { sessions = workspaces },
                Next: ["poly_workspace"],
                State: null);
        }

        if (action == "close") {
            if (string.IsNullOrWhiteSpace(workspace) || !store.TryGet(workspace, out _)) {
                return new PolyResponse(
                    Ok: false,
                    Summary: "Workspace not found; nothing to close. Pass the handle returned by poly_workspace.",
                    Findings: [],
                    Data: null,
                    Next: ["poly_workspace"],
                    State: null,
                    ErrorCode: "WORKSPACE_NOT_FOUND");
            }
            store.Remove(workspace);
            return new PolyResponse(
                Ok: true,
                Summary: "Workspace closed. Its model, instances and temporary export files are gone; an exported project directory stays.",
                Findings: [],
                Data: null,
                Next: ["poly_workspace"],
                State: null);
        }

        if (action != "create") {
            return new PolyResponse(
                Ok: false,
                Summary: $"Unknown op '{op}'. Use create, list, or close.",
                Findings: [],
                Data: null,
                Next: ["poly_workspace"],
                State: null,
                ErrorCode: "UNKNOWN_OP");
        }

        if (!string.IsNullOrWhiteSpace(path)) {
            var workspaceCreated = store.CreateWorkspace(path!);
            if (workspaceCreated.State is not { } workspaceState) {
                var findings = workspaceCreated.Diagnostics
                    .Where(diagnostic => diagnostic.IsError)
                    .Take(FindingCap)
                    .Select(diagnostic => new PolyFinding(
                        diagnostic.IsError ? "error" : "warning", diagnostic.Code, "", diagnostic.Message))
                    .ToList();
                return new PolyResponse(
                    Ok: false,
                    Summary: findings.Count == 0
                        ? "Workspace could not be compiled."
                        : $"Workspace rejected: {findings[0].Message}",
                    Findings: findings,
                    Data: new { diagnostics = workspaceCreated.Diagnostics.Count },
                    Next: ["poly_workspace"],
                    State: null,
                    ErrorCode: "WORKSPACE_REJECTED");
            }
            return new PolyResponse(
                Ok: true,
                Summary: $"Workspace '{path}' compiled: {workspaceState.WorkspaceSimulator!.DomainIds.Count} domain(s) ({string.Join(", ", workspaceState.WorkspaceSimulator.DomainIds)}). Use poly_simulate with a domain on each step.",
                Findings: [],
                Data: new {
                    workspace = workspaceCreated.SessionId,
                    domains = workspaceState.WorkspaceSimulator.DomainIds,
                    primary = workspaceState.Domain.Name,
                },
                Next: Next(workspaceCreated.SessionId, "poly_simulate"),
                State: StateOf(workspaceCreated.SessionId));
        }

        var created = _session.CreateDomainSession(string.IsNullOrWhiteSpace(name) ? "Domain" : name);
        return new PolyResponse(
            Ok: created.Success,
            Summary: created.Message,
            Findings: [],
            Data: created.Data,
            Next: created.Success && created.SessionId is { } handle
                ? Next(handle, "poly_define", "poly_guide")
                : ["poly_workspace"],
            State: created.SessionId is null ? null : StateOf(created.SessionId));
    }

    // ── 3. define ───────────────────────────────────────────────

    [McpServerTool(Name = "poly_define", Title = "Define the domain", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(PolyOutputSchema)), Description("Validates and applies one .poly document to the workspace, or edits the document last applied. This is the only authoring path: write the domain down, let the constraint-aware analysis gate it, and fix what it reports. Pass poly to replace the model with a complete document, or edit to change the stored document in place. apply=false is a dry run that changes nothing. A rejected document or edit changes nothing, returns structured findings (severity, code, element path, message) and leaves the revision unchanged. A successful apply replaces the lowered module, so the workspace's simulated instances are cleared: the summary and data.instancesCleared say how many.")]
    public PolyResponse Define(
        [Description("Workspace handle from poly_workspace.")] string workspace,
        [Description("The complete .poly document. It replaces the current model; it does not merge. Pass exactly one of poly or edit.")] string? poly = null,
        [Description("Apply the document when valid (default true). false is a dry run.")] bool apply = true,
        [Description("A JSON array of ops that edit the stored document and keep the rest of it, comments and order included: [{\"op\":\"add\",\"parent\":\"Product\",\"dsl\":\"Amount: Decimal\"},{\"op\":\"remove\",\"path\":\"Product.Total\"},{\"op\":\"replace\",\"path\":\"Product.Note\",\"dsl\":\"Note: Text optional\"}]. add takes parent (\"\" for top level) and dsl; remove takes path (including a uses line as \"uses:<pack>\"); replace takes path and dsl. dsl must be one declaration (a member, a top-level declaration or a uses line) with balanced braces (EDIT_BAD_SNIPPET otherwise). Needs a document applied by poly_define first.")] string? edit = null) {
        if (!TryWorkspace(workspace, out var current))
            return WorkspaceRequired();

        if ((poly is null) == (edit is null))
            return DefineRejected(workspace, "EDIT_ARGUMENT_CONFLICT",
                "Pass exactly one of poly (the complete document) or edit (a JSON array of ops).");

        logger.LogDebug("poly_define {Workspace} apply={Apply} edit={Edit}", workspace, apply, edit is not null);
        var instancesBefore = current.ExecutorIfCreated?.Instances.Count() ?? 0;
        if (edit is null) {
            var replaced = apply
                ? _dsl.ApplyDsl(workspace, poly!)
                : _dsl.ValidateDsl(workspace, poly!);
            var cleared = apply && replaced.Success ? instancesBefore : 0;
            return DefineResponse(workspace, apply, replaced, WithInstancesCleared(ValidationData(replaced), cleared),
                ClearedSummary(replaced.Message, cleared));
        }

        if (current.SourceText is null)
            return DefineRejected(workspace, "EDIT_NO_SOURCE",
                "There is no applied document to edit. Send the complete document with poly first; edit only works on a document poly_define applied.");

        var outcome = PolyEdit.Apply(current.SourceText, edit);
        if (!outcome.Ok)
            return DefineRejected(workspace, outcome.ErrorCode!, outcome.Error!);

        var response = apply
            ? _dsl.ApplyDslAtRevision(workspace, outcome.Text!, current.Revision)
            : _dsl.ValidateDsl(workspace, outcome.Text!);

        if (!response.Success && apply && store.TryGet(workspace, out var after) && after.Revision != current.Revision)
            return DefineRejected(workspace, "EDIT_STALE",
                "The model changed while this edit was being applied; nothing was written. Re-read it and send the edit again.");

        var data = new Dictionary<string, object?>();
        if (ValidationData(response) is { } validation)
            foreach (var property in JsonSerializer.SerializeToElement(validation).EnumerateObject())
                data[property.Name] = property.Value.Clone();
        data["applied"] = outcome.Applied;
        data["spliced"] = outcome.Text!.Length <= InlineLimit ? outcome.Text : null;

        var summary = response.Message;
        if (!response.Success && FailedLine(response.Message) is { } line) {
            data["failedLine"] = line;
            if (outcome.Regions.FirstOrDefault(r => line >= r.StartLine && line <= r.EndLine) is { } region)
                summary = $"{summary} (in edit {region.Index})";
        }
        var clearedInstances = apply && response.Success ? instancesBefore : 0;
        if (clearedInstances > 0) {
            summary = ClearedSummary(summary, clearedInstances)!;
            data["instancesCleared"] = clearedInstances;
        }

        return DefineResponse(workspace, apply, response, data, summary);
    }

    /// <summary>The applied summary plus how many simulated instances the apply discarded (#575).</summary>
    private static string? ClearedSummary(string? summary, int cleared) =>
        cleared > 0
            ? $"{summary} {cleared} simulated instance{(cleared == 1 ? "" : "s")} cleared."
            : summary;

    /// <summary>Adds <c>instancesCleared</c> to the applied result's own payload; nothing was cleared, nothing is added.</summary>
    private static object? WithInstancesCleared(object? data, int cleared) {
        if (data is null || cleared == 0)
            return data;
        var node = JsonSerializer.SerializeToNode(data)!.AsObject();
        node["instancesCleared"] = cleared;
        return node;
    }

    private static int? FailedLine(string message) {
        var match = System.Text.RegularExpressions.Regex.Match(message, @"line (\d+)");
        return match.Success ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    private PolyResponse DefineRejected(string workspace, string errorCode, string summary) =>
        new(
            Ok: false,
            Summary: summary,
            Findings: [],
            Data: null,
            Next: Next(workspace, "poly_guide", "poly_define"),
            State: StateOf(workspace),
            ErrorCode: errorCode);

    private static object? ValidationData(DomainToolResponse response) =>
        response.Data is DslValidationData validation
            ? new {
                domainName = validation.DomainName,
                valid = validation.Valid,
                entityCount = validation.EntityCount,
                relationshipCount = validation.RelationshipCount,
                errorCount = validation.ErrorCount,
                warningCount = validation.WarningCount,
                hintCount = validation.HintCount,
            }
            : response.Data;

    private PolyResponse DefineResponse(
        string workspace, bool apply, DomainToolResponse response, object? data, string? summary = null) =>
        new(
            Ok: response.Success,
            Summary: apply ? summary ?? response.Message : $"Dry run: {summary ?? response.Message}",
            Findings: FindingsFrom(response),
            Data: data,
            Next: response.Success
                ? (apply
                    ? Next(workspace, "poly_check", "poly_export")
                    : Next(workspace, "poly_define", "poly_check"))
                : Next(workspace, "poly_guide", "poly_define"),
            State: StateOf(workspace));

    // ── 4. check ────────────────────────────────────────────────

    [McpServerTool(Name = "poly_check", Title = "Prove the model", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(PolyOutputSchema)), Description("Proves a fact about the current model: the whole-model verdict, or one selected action/property, or an expression against a binding bag. An expression is probed against the model's own functions and enums; every property it reads needs a value in bindings, and an expression that reads none needs no bindings. Returns proven, violated, or unknown: proven only when every write was verified against its range, length, pattern or equals constraints (unique, required and enum membership are checked elsewhere), unknown (with the count of unverified findings) while any write could not be or when the model is empty: bound the source, widen the target, or guard a non-parameter write; a Text or Number action parameter written into a bounded property stays unknown until parameter constraints exist. Findings carry the element path and the analyzer's message, with the source line and column poly_define reports for the applied document; data.hints lists the hints the summary counts (data.hintCount is the total). Does not change the model. Use poly_define to fix a violation.")]
    public PolyResponse Check(
        [Description("Workspace handle from poly_workspace.")] string workspace,
        [Description("Optional element path to focus, e.g. \"Product\" or \"Product.Submit\".")] string? select = null,
        [Description("Optional JSON object of action arguments; argument-specific proofs are not implemented yet and return unknown.")] string? args = null,
        [Description("Optional DSL expression fragment to evaluate, e.g. \"Total > 100\". The model's functions and enums are in scope. Each property it reads needs a value in bindings; an expression that reads none needs no bindings.")] string? expression = null,
        [Description("Optional JSON object of property values for expression, keyed by property name, e.g. \"{\\\"Total\\\":150}\".")] string? bindings = null) {
        if (!TryWorkspace(workspace, out var workspaceState))
            return WorkspaceRequired();

        if (!string.IsNullOrWhiteSpace(expression)) {
            var evaluated = _oracle.OracleExpression(
                expression, string.IsNullOrWhiteSpace(bindings) ? "{}" : bindings, workspaceState.Domain);
            var result = evaluated.Success
                ? JsonSerializer.SerializeToNode(evaluated.Data)?["result"]?.GetValue<bool>()
                : null;
            var expressionVerdict = !evaluated.Success ? "unknown" : result == true ? "proven" : "violated";
            var expressionFindings = evaluated.Success ? [] : FindingsFrom(evaluated);
            if (!evaluated.Success && expressionFindings.Count == 0)
                expressionFindings = [new PolyFinding("Error", null, "", evaluated.Message)];
            return new PolyResponse(
                Ok: evaluated.Success,
                Summary: evaluated.Success
                    ? $"Expression {expressionVerdict}: {evaluated.Message}"
                    : $"Unknown: {evaluated.Message}",
                Findings: expressionFindings,
                Data: new { verdict = expressionVerdict, result },
                Next: evaluated.Success
                    ? Next(workspace, "poly_check", "poly_simulate")
                    : Next(workspace, "poly_check"),
                State: StateOf(workspace));
        }

        var analysis = _query.GetDomainAnalysis(workspace);
        if (!analysis.Success) {
            return new PolyResponse(
                Ok: false,
                Summary: analysis.Message,
                Findings: FindingsFrom(analysis),
                Data: analysis.Data,
                Next: Next(workspace, "poly_define", "poly_check"),
                State: StateOf(workspace));
        }

        var allFindings = CheckFindings(analysis, workspaceState);
        var selectMatched = true;
        string? scopePath = null;
        IReadOnlyList<ActionInvariantFact>? witness = null;
        if (!string.IsNullOrWhiteSpace(select)) {
            var normalized = NormalizeSelect(select, workspaceState.Domain.Name);
            scopePath = normalized;
            var selectParts = normalized.Split('/');
            if (selectParts.Length == 2 && analysis.Data is AnalysisData { ActionInvariants: { } invariants }) {
                var contexts = invariants
                    .Where(i => string.Equals(i.EntityName, selectParts[0], StringComparison.Ordinal)
                        && string.Equals(i.ActionName, selectParts[1], StringComparison.Ordinal))
                    .ToList();
                witness = contexts.Count > 0 ? contexts : null;
            }
            var focused = allFindings.Where(f => PathMatches(f.Path, normalized)).ToList();
            selectMatched = focused.Count > 0 || ElementExists(workspaceState.Domain, normalized);
            allFindings = focused;

            // #534: a typo used to answer ok with an "unknown" verdict, indistinguishable from a
            // legitimately undecided proof. The resolver, not a second guess, says whether the path names anything.
            if (!selectMatched) {
                var inspected = InspectService.Inspect(workspace, workspaceState, select, _query);
                if (!inspected.Ok)
                    return new PolyResponse(
                        Ok: false,
                        Summary: inspected.Summary,
                        Findings: [],
                        Data: inspected.Data,
                        Next: Next(workspace, "poly_inspect", "poly_check"),
                        State: StateOf(workspace),
                        ErrorCode: inspected.ErrorCode ?? InspectService.ElementNotFoundCode);
            }
        }

        var hintCount = allFindings.Count(f => string.Equals(f.Severity, "Hint", StringComparison.OrdinalIgnoreCase));
        var hints = allFindings
            .Where(f => string.Equals(f.Severity, "Hint", StringComparison.OrdinalIgnoreCase))
            .Take(FindingCap)
            .ToList();
        var reportable = allFindings
            .Where(f => !string.Equals(f.Severity, "Hint", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var errorCount = reportable.Count(f => string.Equals(f.Severity, "Error", StringComparison.OrdinalIgnoreCase));
        var warningCount = reportable.Count(f => string.Equals(f.Severity, "Warning", StringComparison.OrdinalIgnoreCase));
        // The primitives are seeded, so a workspace that holds nothing else has nothing to prove.
        var emptyModel = workspaceState.Domain.Children.All(child => child is PrimitiveType);
        // "proven" is V-04's verdict, never "no errors": a write analysis could not verify is unknown.
        var verification = workspaceState.LatestAnalysis?.GetVerification(workspaceState.Domain, scopePath);
        var unverified = verification?.UnverifiedWrites.Count ?? 0;
        var verdict = !selectMatched
            ? "unknown"
            : !string.IsNullOrWhiteSpace(args)
                ? "unknown"
                : errorCount > 0 ? "violated"
                : emptyModel ? "unknown"
                : verification?.Verdict == CheckVerdict.Proven ? "proven" : "unknown";

        var summary = verdict switch {
            "violated" => $"Violated: {errorCount} error(s), {warningCount} warning(s), {hintCount} hint(s).",
            "unknown" when !selectMatched => $"Unknown: no finding matches '{select}'.",
            "unknown" when !string.IsNullOrWhiteSpace(args) => "Unknown: argument-specific proofs are not implemented yet; use poly_simulate to execute the action.",
            "unknown" when emptyModel => "Unknown: the model is empty, so there is nothing to prove. Apply a document with poly_define first.",
            "unknown" => $"Unknown: {unverified} finding(s) could not be verified (writes analysis could not prove inside their constraints, or a default() beside a range or length), {warningCount} warning(s), {hintCount} hint(s). Bound the source, widen the target or guard a non-parameter write; poly_simulate executes the action.",
            _ => $"Proven: no errors, every write verified, {warningCount} warning(s), {hintCount} hint(s).",
        };

        return new PolyResponse(
            Ok: true,
            Summary: summary,
            Findings: reportable.Take(FindingCap).ToList(),
            Data: new {
                verdict,
                reason = emptyModel && verdict == "unknown" ? "emptyModel" : null,
                select,
                errorCount,
                warningCount,
                hintCount,
                hints,
                unverifiedFindings = unverified,
                findingsTotal = reportable.Count,
                truncated = reportable.Count > FindingCap,
                witness,
            },
            Next: verdict == "violated" || emptyModel
                ? Next(workspace, "poly_guide", "poly_define")
                : Next(workspace, "poly_export", "poly_simulate"),
            State: StateOf(workspace));
    }

    // ── 5. inspect ──────────────────────────────────────────────

    [McpServerTool(Name = "poly_inspect", Title = "Inspect the model", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(PolyOutputSchema)), Description("Reads one part of the model: omit select for an overview, or pass one element path — an entity, enum, value type or function by name, \"Entity.Member\" for a property, navigation, stage, action or policy, or \"Entity.Stage.Action\" for a stage action. A path that is unknown, ambiguous or not addressable returns ELEMENT_NOT_FOUND with the reason and candidates. Brief by default returns the one-line summary; detail=\"full\" returns the full element. Read-only.")]
    public PolyResponse Inspect(
        [Description("Workspace handle from poly_workspace.")] string workspace,
        [Description("Optional element path: \"Entity\", \"Entity.Member\", \"Entity.Stage.Action\", or an enum, value type or function name. Case-sensitive; \".\" and \"/\" both separate segments.")] string? select = null,
        [Description("brief (default) or full.")] string? detail = null) {
        if (!TryWorkspace(workspace, out var state))
            return WorkspaceRequired();

        var outcome = InspectService.Inspect(workspace, state, select, _query);
        var brief = !string.Equals(detail, "full", StringComparison.OrdinalIgnoreCase);
        var data = !string.IsNullOrWhiteSpace(select) && brief && outcome.ErrorCode is null
            ? new { description = outcome.Summary }
            : outcome.Data;
        return new PolyResponse(
            Ok: outcome.Ok,
            Summary: outcome.Summary,
            Findings: [],
            Data: data,
            Next: outcome.Ok ? Next(workspace, "poly_inspect", "poly_check") : Next(workspace, "poly_check"),
            State: StateOf(workspace),
            ErrorCode: outcome.ErrorCode);
    }

    // ── 6. export ───────────────────────────────────────────────

    [McpServerTool(Name = "poly_export", Title = "Export an artifact", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(PolyOutputSchema)), Description("Produces the artifact the task needs from the current model: dsl, json-schema, csharp, markdown, html, json-ld, or shacl; or project, the runnable software. " +
        "format=project writes <out>/<Domain>/ as poly build does: the C#, the DbContext, the HTTP host when the document lists uses http, and the .csproj. It replaces the files an earlier export or build wrote there, removes the ones it no longer writes, touches no other file, and returns {directory, files, removed, command}; run command to start or build it. " +
        "Every other format returns one artifact and writes nothing but a temp file: small artifacts are inline; anything over 4 KB is written to a temp file named by its sha256 and returned as {path, bytes, sha256}, so identical content reuses one file and poly_workspace op=close removes those temp files. csharp is the model only; data.omitted names the HTTP host and DbContext it leaves out. The model, its revision and its instances are unchanged.")]
    public PolyResponse Export(
        [Description("Workspace handle from poly_workspace.")] string workspace,
        [Description("dsl | json-schema | csharp | markdown | html | json-ld | shacl | project")] string format,
        [Description("Return the whole artifact inline even when larger than 4 KB (default false). Not with format=project.")] bool inline = false,
        [Description("The absolute directory format=project writes under; the project is <out>/<Domain>/. Required for project, refused for every other format.")] string? @out = null) {
        if (!TryWorkspace(workspace, out var workspaceState))
            return WorkspaceRequired();

        var normalized = format.Trim().ToLowerInvariant();
        if (normalized == "project")
            return ExportProject(workspace, workspaceState, @out, inline);
        if (@out is not null)
            return ExportRefused(workspace, "INVALID_ARGUMENT", $"'out' only applies to format \"project\"; '{normalized}' returns its artifact. Nothing was exported.");

        var (response, property, extension) = normalized switch {
            "dsl" => (_dsl.ExportDsl(workspace), "poly", "poly"),
            "json-schema" => (_oracle.ExportDomainToJsonSchema(workspace), "json", "json"),
            "csharp" => (_oracle.ExportDomainToCSharp(workspace), "csharp", "cs"),
            "markdown" => (_query.GetDomainReport(workspace), "markdown", "md"),
            "html" => (_oracle.ExportDomainToHtml(workspace), "html", "html"),
            "json-ld" => (_oracle.ExportDomainToJsonLd(workspace), "jsonLd", "jsonld"),
            "shacl" => (_oracle.ExportDomainToShacl(workspace), "shapes", "jsonld"),
            _ => (new DomainToolResponse(false, $"Unknown format '{format}'. Use: dsl, json-schema, csharp, markdown, html, json-ld, shacl, project."), "", ""),
        };

        if (!response.Success)
            return new PolyResponse(false, response.Message, FindingsFrom(response), response.Data, Next(workspace, "poly_export"), StateOf(workspace));

        var content = ContentOf(response, property);
        if (string.IsNullOrWhiteSpace(content)) {
            return new PolyResponse(
                Ok: false,
                Summary: $"Export '{normalized}' produced no content; nothing was returned.",
                Findings: [new PolyFinding("Error", null, "", $"The '{normalized}' exporter returned no '{property}' payload.")],
                Data: null,
                Next: Next(workspace, "poly_export"),
                State: StateOf(workspace));
        }

        var bytes = Encoding.UTF8.GetByteCount(content);
        var omission = normalized == "csharp" ? McpProjectExport.OmittedFrom(workspaceState, response) : null;
        var data = new Dictionary<string, object?> { ["format"] = normalized, ["bytes"] = bytes };
        if (!inline && bytes > InlineLimit) {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
            var name = $"poly-{Sanitize(workspace)}-{normalized}-{hash[..16]}.{extension}";
            var path = Path.Combine(Path.GetTempPath(), name);
            if (!File.Exists(path))
                File.WriteAllText(path, content);
            store.RecordExportedFile(workspace, path);
            data["path"] = path;
            data["sha256"] = hash;
        }
        else {
            data["content"] = content;
        }
        if (omission is not null) {
            data["omitted"] = omission.Parts;
            data["omittedFiles"] = omission.Files;
        }

        return new PolyResponse(
            Ok: true,
            Summary: normalized == "csharp"
                ? $"Exported csharp ({bytes} bytes); compile it against {CSharpHostDependencies.Requirement(workspaceState.Execution.Session)}.{omission?.Notice}"
                : $"Exported {normalized} ({bytes} bytes).",
            Findings: [],
            Data: data,
            Next: Next(workspace, "poly_inspect", "poly_check"),
            State: StateOf(workspace));
    }

    /// <summary>
    /// The one door to host files (AD2): the caller asked for a project, so the accepted document compiles with
    /// the wired catalog and <see cref="ProjectOutput"/> writes it, as <c>poly build</c> does.
    /// </summary>
    private PolyResponse ExportProject(string workspace, McpSessionState state, string? directory, bool inline) {
        if (inline)
            return ExportRefused(workspace, "INVALID_ARGUMENT", "'inline' does not apply to format \"project\", which writes a directory. Nothing was written.");
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) || directory.Contains('\0'))
            return ExportRefused(workspace, "INVALID_ARGUMENT", "Format \"project\" needs 'out', an absolute directory path. Nothing was written.");
        if (store.GateCatalog is null)
            return ExportRefused(workspace, "PROJECT_UNAVAILABLE", "This host supplies no product catalog, so it cannot write a project. Nothing was written.");
        if (state.SourceBuild is not { } unit)
            return ExportRefused(workspace, "PROJECT_NO_DOCUMENT", "There is no applied document to build. Send one with poly_define first. Nothing was written.");
        if (!unit.Succeeded)
            return ExportRefused(workspace, "PROJECT_DOCUMENT_REFUSED",
                $"The document does not build as a project: {unit.Diagnostics.First(d => d.IsError).Message} Nothing was written.",
                [.. unit.Diagnostics.Where(d => d.IsError).Concat(unit.Diagnostics.Where(d => d.IsWarning))
                    .Take(FindingCap).Select(DslTool.FindingOf).Select(PolyFindingOf)]);

        try {
            switch (ProjectOutput.Plan(unit, directory)) {
                case ProjectOutputRefusal refusal:
                    return ExportRefused(workspace, "PROJECT_OUTPUT_REFUSED", $"{refusal.Message} Nothing was written.");
                case ProjectOutput output:
                    output.Write();
                    return ProjectWritten(workspace, output);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            // BOUNDARY: file I/O in a directory the caller chose.
            return ExportRefused(workspace, "PROJECT_WRITE_FAILED",
                $"Could not write the project: {ex.Message} The directory may be incomplete; export again to finish it.");
        }
        throw new UnreachableException("Unreachable project output plan.");
    }

    private PolyResponse ProjectWritten(string workspace, ProjectOutput output) {
        var files = output.WrittenFiles.Select(Path.GetFileName).ToList();
        var removed = output.RemovedFiles.Select(Path.GetFileName).ToList();
        var stale = removed.Count == 0 ? "" : $", removed {removed.Count} stale file(s)";
        return new PolyResponse(
            Ok: true,
            Summary: $"Wrote {files.Count} file(s) to {output.Directory}{stale}. "
                + (output.HasHost
                    ? $"Run it: {output.Command}"
                    : $"It is a library with no host, because the document does not list uses http. Build it: {output.Command}"),
            Findings: [],
            Data: new { format = "project", directory = output.Directory, hasHost = output.HasHost, command = output.Command, files, removed },
            Next: Next(workspace, "poly_define", "poly_simulate"),
            State: StateOf(workspace));
    }

    private PolyResponse ExportRefused(
        string workspace, string errorCode, string summary, IReadOnlyList<PolyFinding>? findings = null) =>
        new(
            Ok: false,
            Summary: summary,
            Findings: findings ?? [],
            Data: null,
            Next: Next(workspace, "poly_define", "poly_export"),
            State: StateOf(workspace),
            ErrorCode: errorCode);

    // ── 7. simulate ─────────────────────────────────────────────

    /// <summary>
    /// The keys each step op reads, in the order the tool description lists them. A step object's
    /// keys outside this set are a caller error: dropping them silently turned a misspelled key
    /// into a different, successful scenario (#536).
    /// </summary>
    private static readonly Dictionary<string, string[]> StepKeys = new(StringComparer.Ordinal) {
        ["create"] = ["op", "entity", "properties", "as"],
        ["link"] = ["op", "sourceInstanceId", "relationship", "targetInstanceId"],
        ["unlink"] = ["op", "sourceInstanceId", "relationship", "targetInstanceId"],
        ["invoke"] = ["op", "instanceId", "action", "args", "as"],
        ["evaluate"] = ["op", "entity", "policy", "instanceId"],
        ["get"] = ["op", "instanceId"],
        ["list"] = ["op", "entity"],
    };

    private static readonly Dictionary<string, string[]> WorkspaceStepKeys = new(StringComparer.Ordinal) {
        ["create"] = ["op", "domain", "entity", "properties", "as"],
        ["link"] = ["op", "domain", "sourceInstanceId", "relationship", "targetInstanceId"],
        ["unlink"] = ["op", "domain", "sourceInstanceId", "relationship", "targetInstanceId"],
        ["invoke"] = ["op", "domain", "instanceId", "action", "args", "as"],
        ["evaluate"] = ["op", "domain", "entity", "policy", "instanceId"],
        ["get"] = ["op", "domain", "instanceId"],
        ["list"] = ["op", "domain", "entity"],
        ["drain"] = ["op", "domain"],
        ["reset"] = ["op"],
    };

    [McpServerTool(Name = "poly_simulate", Title = "Run a scenario", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(PolyOutputSchema)), Description("Runs an ordered scenario against the model and returns one trace entry per step. steps is a JSON array of objects, or that array as its JSON text; every object carries op plus that op's own keys, and any other key is a failed step that names the valid ones: " +
        "create {entity, properties?, as?}; link {sourceInstanceId, relationship, targetInstanceId}; unlink (the same keys as link); " +
        "invoke {instanceId, action, args?, as?}; evaluate {entity, policy, instanceId}; get {instanceId}; list {entity?}. " +
        "properties and args are JSON objects of property and parameter values. An instanceId takes an instance id or an earlier step's as alias; a singular navigation in properties takes one too. " +
        "as on a create names the created instance; on an invoke it names the instance an action declared -> Entity returned, and any other action is a failed step that runs nothing. A failed step names nothing. " +
        "A guard-blocked step is a failed step, not a failed call; earlier steps stay committed. reset=true clears the instances first; a poly_define clears them too. " +
        "For a workspace created with poly_workspace path, each step takes an optional domain (default the primary domain); create/invoke dispatch contract events synchronously in the caller's execution context with trace entries for the event and each handler; autoDeliver=false simulates an external/cross-service outbox relay that holds events until a drain {} step.")]
    public PolyResponse Simulate(
        [Description("Workspace handle from poly_workspace.")] string workspace,
        [Description("The steps: a JSON array, or that array as its JSON text - both run the same scenario. " +
            "e.g. [{\"op\":\"create\",\"entity\":\"Product\",\"properties\":{\"Total\":42},\"as\":\"p\"}]. " +
            "A create's properties may name a singular navigation whose value is an instance id or an earlier step's alias, " +
            "e.g. {\"Name\":\"Grace\",\"account\":\"acme\"}; a required navigation must be given at create. " +
            "An invoke's entity-typed args value takes an instance id or an earlier step's alias the same way.")] JsonElement steps,
        [Description("Clear existing instances before running (default false).")] bool reset = false,
        [Description("Stop at the first failed step (default true).")] bool stopOnError = true,
        [Description("Dispatch producer contract events synchronously in the caller's execution context after the producing step (default true); false simulates an external/cross-service outbox relay that defers them to a drain step.")] bool autoDeliver = true) {
        if (!TryWorkspace(workspace, out var state))
            return WorkspaceRequired();

        using var simulateSpan = PolyTracing.Start("simulate");
        simulateSpan?.SetTag("workspace", workspace);
        simulateSpan?.SetTag("auto_deliver", autoDeliver);
        // The array an agent naturally writes and the JSON text of that array are one scenario:
        // normalise here, so no step can tell which form its caller sent.
        var json = steps.ValueKind switch {
            JsonValueKind.String => steps.GetString()!,
            JsonValueKind.Array => steps.GetRawText(),
            _ => null,
        };
        if (json is null) {
            PolyTracing.RecordError(simulateSpan, "steps must be a JSON array");
            return new PolyResponse(false, "steps must be a JSON array.", [], null, ["poly_simulate"], StateOf(workspace));
        }

        JsonDocument document;
        try {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex) {
            PolyTracing.RecordError(simulateSpan, "invalid steps JSON");
            return new PolyResponse(false, $"Invalid steps JSON: {ex.Message}", [], null, ["poly_simulate"], StateOf(workspace));
        }

        using var _ = document;
        if (document.RootElement.ValueKind != JsonValueKind.Array) {
            PolyTracing.RecordError(simulateSpan, "steps must be a JSON array");
            return new PolyResponse(false, "steps must be a JSON array.", [], null, ["poly_simulate"], StateOf(workspace));
        }
        simulateSpan?.SetTag("steps", document.RootElement.GetArrayLength());

        // Workspace simulation owns its multi-domain simulator and is serialized under the
        // session's lock; reset applies inside that lock.
        if (state.WorkspaceSimulator is { } workspaceSimulator)
            return SimulateWorkspace(workspace, state, workspaceSimulator, document.RootElement, reset, stopOnError, autoDeliver, simulateSpan);

        // Only mutate after the scenario is known to be well-formed; a rejected call
        // must not clear instances or bump the revision.
        if (reset) {
            state = ResetInstances(workspace, state);
        }

        var trace = new List<object>();
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        int? failedAt = null;
        var index = 0;
        foreach (var step in document.RootElement.EnumerateArray()) {
            using var stepSpan = PolyTracing.Start("simulate.step");
            stepSpan?.SetTag("index", index);
            DomainToolResponse response;
            var op = "";
            try {
                if (step.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException("Each step must be a JSON object.");
                op = step.TryGetProperty("op", out var opValue) ? opValue.GetString() ?? "" : "";
                stepSpan?.SetTag("op", op);
                if (StepKeys.TryGetValue(op, out var validKeys)) {
                    var unknownKeys = step.EnumerateObject()
                        .Select(property => property.Name)
                        .Where(name => !validKeys.Contains(name, StringComparer.Ordinal))
                        .ToList();
                    if (unknownKeys.Count > 0)
                        throw new InvalidOperationException(
                            $"Unknown key(s) {string.Join(", ", unknownKeys.Select(name => $"'{name}'"))} for op '{op}'. "
                            + $"Valid keys: {string.Join(", ", validKeys)}.");
                }
                var alias = step.TryGetProperty("as", out var asValue) && asValue.GetString() is { Length: > 0 } named ? named : null;
                response = op switch {
                    "create" => _runtime.CreateInstance(
                        workspace,
                        Required(step, "entity"),
                        OptionalJson(step, "properties"),
                        aliases),
                    "link" => _runtime.LinkInstances(
                        workspace,
                        Resolve(Required(step, "sourceInstanceId"), aliases),
                        Required(step, "relationship"),
                        Resolve(Required(step, "targetInstanceId"), aliases)),
                    "unlink" => _runtime.UnlinkInstances(
                        workspace,
                        Resolve(Required(step, "sourceInstanceId"), aliases),
                        Required(step, "relationship"),
                        Resolve(Required(step, "targetInstanceId"), aliases)),
                    "invoke" => _runtime.InvokeAction(
                        workspace,
                        Resolve(Required(step, "instanceId"), aliases),
                        Required(step, "action"),
                        OptionalJson(step, "args"),
                        aliases,
                        namesResult: alias is not null),
                    "evaluate" => _policy.EvaluatePolicy(
                        workspace,
                        Required(step, "entity"),
                        Required(step, "policy"),
                        Resolve(Required(step, "instanceId"), aliases)),
                    "get" => _runtime.GetInstance(
                        workspace, Resolve(Required(step, "instanceId"), aliases)),
                    "list" => _runtime.ListInstances(
                        workspace,
                        step.TryGetProperty("entity", out var entityValue) ? entityValue.GetString() : null),
                    _ => new DomainToolResponse(false, $"Unknown step op '{op}'. Use create, link, unlink, invoke, evaluate, get, list, or drain."),
                };

                if (response.Success && alias is not null)
                    aliases[alias] = InstanceIdOf(response)
                        ?? throw new InvalidOperationException($"The {op} returned no instance for 'as' to name.");
            }
            catch (Exception ex) {
                // Local: a malformed step is thrown by this loop's own helpers (Required, the key
                // check) and becomes a failed step here. It never leaves poly_simulate.
                response = new DomainToolResponse(false, $"Step {index} failed: {ex.Message}");
            }

            trace.Add(new { index, op, ok = response.Success, summary = response.Message, data = response.Data });
            stepSpan?.SetTag("ok", response.Success);
            if (!response.Success) {
                failedAt ??= index;
                if (stopOnError)
                    break;
            }
            index++;
        }

        simulateSpan?.SetTag("step.results", trace.Count);
        simulateSpan?.SetTag("failed_at", failedAt);
        if (simulateSpan is not null && failedAt is not null)
            PolyTracing.RecordError(simulateSpan, $"scenario failed at step {failedAt}");
        return new PolyResponse(
            Ok: true,
            Summary: failedAt is null
                ? $"Scenario ran: {trace.Count} step(s), all succeeded."
                : $"Scenario ran: {trace.Count} step(s), failed at {failedAt}.",
            Findings: [],
            Data: new { trace, count = trace.Count, failedAt },
            Next: Next(workspace, "poly_check", "poly_inspect"),
            State: StateOf(workspace));
    }

    private PolyResponse SimulateWorkspace(
        string workspace,
        McpSessionState state,
        WorkspaceSimulator simulator,
        JsonElement steps,
        bool reset,
        bool stopOnError,
        bool autoDeliver,
        Activity? simulateSpan) {
        lock (state) {
            if (reset)
                simulator.Reset();
            try {
                simulator.DeliveryMode = autoDeliver
                    ? WorkspaceDeliveryMode.Synchronous
                    : WorkspaceDeliveryMode.DeferredExternalRelay;
            }
            catch (InvalidOperationException ex) {
                PolyTracing.RecordException(simulateSpan, ex);
                return new PolyResponse(false, ex.Message, [], null, ["poly_simulate"], StateOf(workspace));
            }
            var primary = simulator.DomainIds[0];
            var trace = new List<object>();
            var aliases = new Dictionary<string, (string Domain, string InstanceId)>(StringComparer.Ordinal);
            int? failedAt = null;
            var inputIndex = 0;
            foreach (var step in steps.EnumerateArray()) {
                var currentStep = inputIndex++;
                using var stepSpan = PolyTracing.Start("simulate.step");
                stepSpan?.SetTag("index", currentStep);
                if (step.ValueKind != JsonValueKind.Object) {
                    stepSpan?.SetTag("op", "");
                    stepSpan?.SetTag("ok", false);
                    trace.Add(new { index = trace.Count, op = "", ok = false, summary = "Each step must be a JSON object.", data = (object?)null });
                    failedAt ??= currentStep;
                    if (stopOnError)
                        break;
                    continue;
                }
                var op = step.TryGetProperty("op", out var opValue) ? opValue.GetString() ?? "" : "";
                stepSpan?.SetTag("op", op);
                if (WorkspaceStepKeys.TryGetValue(op, out var validKeys)) {
                    var unknownKeys = step.EnumerateObject()
                        .Select(property => property.Name)
                        .Where(name => !validKeys.Contains(name, StringComparer.Ordinal))
                        .ToList();
                    if (unknownKeys.Count > 0) {
                        trace.Add(new {
                            index = trace.Count, op, ok = false,
                            summary = $"Unknown key(s) {string.Join(", ", unknownKeys.Select(name => $"'{name}'"))} for op '{op}'. Valid keys: {string.Join(", ", validKeys)}.",
                            data = (object?)null,
                        });
                        failedAt ??= currentStep;
                        if (stopOnError)
                            break;
                        continue;
                    }
                }
                var domain = step.TryGetProperty("domain", out var domainValue) && domainValue.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(domainValue.GetString())
                    ? domainValue.GetString()!
                    : primary;
                stepSpan?.SetTag("domain", domain);
                var alias = step.TryGetProperty("as", out var asValue) && asValue.GetString() is { Length: > 0 } named ? named : null;
                WorkspaceSimStep? stepOutcome = null;
                string message;
                string? returnedId = null;
                object? data = null;
                var deliveries = new List<WorkspaceSubscriptionDelivery>();
                var ok = false;
                try {
                    switch (op) {
                        case "create": {
                            var entity = Required(step, "entity");
                            var properties = WorkspaceProperties(step, "properties");
                            var created = simulator.Create(domain, entity, properties);
                            stepOutcome = created;
                            ok = created.Succeeded && !created.HasSubscriptionDeliveryFailure;
                            returnedId = created.InstanceId;
                            message = created.HasSubscriptionDeliveryFailure ? $"{created.Message} Subscription delivery failed." : created.Message ?? "";
                            if (ok && alias is not null && returnedId is not null)
                                aliases[alias] = (domain, returnedId);
                            data = WorkspaceStepData(created);
                            deliveries.AddRange(created.SubscriptionDeliveries);
                            break;
                        }
                        case "invoke": {
                            var (resolvedDomain, instanceId) = ResolveWorkspaceInstance(step, "instanceId", domain, aliases);
                            var action = Required(step, "action");
                            var args = WorkspaceProperties(step, "args");
                            var invoked = simulator.Invoke(resolvedDomain, instanceId, action, args);
                            stepOutcome = invoked;
                            ok = invoked.Succeeded && !invoked.HasSubscriptionDeliveryFailure;
                            returnedId = invoked.InstanceId;
                            message = invoked.HasSubscriptionDeliveryFailure ? $"{invoked.Message} Subscription delivery failed." : invoked.Message ?? "";
                            if (ok && alias is not null && returnedId is not null)
                                aliases[alias] = (resolvedDomain, returnedId);
                            data = WorkspaceStepData(invoked);
                            deliveries.AddRange(invoked.SubscriptionDeliveries);
                            break;
                        }
                        case "drain": {
                            deliveries.AddRange(simulator.Drain());
                            var failed = deliveries.Count(delivery => !delivery.Succeeded);
                            ok = true;
                            message = deliveries.Count == 0
                                ? "No pending external relay subscription facts."
                                : $"Delivered {deliveries.Count - failed} receiver(s); {failed} failed.";
                            data = new { deliveries, failed };
                            break;
                        }
                        case "get": {
                            var (resolvedDomain, instanceId) = ResolveWorkspaceInstance(step, "instanceId", domain, aliases);
                            var snapshot = simulator.FindInstance(resolvedDomain, instanceId);
                            if (snapshot is null) {
                                message = $"Instance '{instanceId}' not found in domain '{resolvedDomain}'.";
                            }
                            else {
                                ok = true;
                                message = $"Instance '{instanceId}' of '{snapshot.EntityName}', stage: '{snapshot.Stage ?? "(none)"}'.";
                                data = snapshot;
                            }
                            break;
                        }
                        case "list": {
                            var entity = step.TryGetProperty("entity", out var entityValue) ? entityValue.GetString() : null;
                            var instances = simulator.Instances(domain)
                                .Where(instance => entity is null || string.Equals(instance.EntityName, entity, StringComparison.Ordinal))
                                .ToList();
                            ok = true;
                            message = $"{instances.Count} instance(s) in domain '{domain}'.";
                            data = new { instances };
                            break;
                        }
                        case "reset": {
                            simulator.Reset();
                            aliases.Clear();
                            ok = true;
                            message = "Workspace simulation state cleared.";
                            break;
                        }
                        default:
                            message = $"Unknown or unsupported workspace step op '{op}'. Use create, invoke, drain, get, list, or reset.";
                            break;
                    }
                }
                catch (Exception ex) {
                    ok = false;
                    message = ex.Message;
                }
                trace.Add(new { index = trace.Count, op, ok, summary = message, data });
                stepSpan?.SetTag("ok", ok);
                if (!ok) {
                    failedAt ??= currentStep;
                    if (stopOnError)
                        break;
                }
                if (stepOutcome is { } outcome) {
                    foreach (var fact in outcome.SubscriptionFacts)
                        trace.Add(WorkspaceSubscriptionFactTraceEntry(trace.Count, fact));
                }
                foreach (var delivery in deliveries)
                    trace.Add(WorkspaceSubscriptionDeliveryTraceEntry(trace.Count, delivery));
            }
            simulateSpan?.SetTag("domains", simulator.DomainIds.Count);
            simulateSpan?.SetTag("step.results", trace.Count);
            simulateSpan?.SetTag("failed_at", failedAt);
            if (simulateSpan is not null && failedAt is not null)
                PolyTracing.RecordError(simulateSpan, $"scenario failed at step {failedAt}");
            return new PolyResponse(
                Ok: true,
                Summary: failedAt is null
                    ? $"Workspace scenario ran: {trace.Count} trace entry(ies), all succeeded."
                    : $"Workspace scenario ran: {trace.Count} trace entry(ies), failed at step {failedAt}.",
                Findings: [],
                Data: new { trace, count = trace.Count, failedAt, domains = simulator.DomainIds },
                Next: Next(workspace, "poly_check", "poly_inspect"),
                State: StateOf(workspace));
        }
    }

    private static object WorkspaceStepData(WorkspaceSimStep step) => new {
        domain = step.Domain,
        instanceId = step.InstanceId,
        subscriptionFacts = step.SubscriptionFacts,
        subscriptionDeliveries = step.SubscriptionDeliveries,
        failure = step.Failure,
    };

    private static object WorkspaceSubscriptionFactTraceEntry(int index, WorkspaceSubscriptionFact fact) => new {
        index,
        op = "subscription",
        ok = true,
        summary = $"Subscription {fact.SubscriptionId} observed for {fact.ProducerDomain}.{fact.ProducerEntity} key {fact.ProducerKey} version {fact.Version} (key {fact.IdempotencyKey}).",
        data = fact,
    };

    private static object WorkspaceSubscriptionDeliveryTraceEntry(int index, WorkspaceSubscriptionDelivery delivery) => new {
        index,
        op = "deliver",
        ok = delivery.Succeeded,
        summary = delivery.Succeeded
            ? $"Delivered subscription {delivery.SubscriptionId} to {delivery.ConsumerDomain}.{delivery.ConsumerEntity} ({delivery.InstanceId ?? "no receiver"})."
            : $"Delivery of subscription {delivery.SubscriptionId} to {delivery.ConsumerDomain}.{delivery.ConsumerEntity} failed: {delivery.Message}",
        data = delivery,
    };

    private static (string Domain, string InstanceId) ResolveWorkspaceInstance(
        JsonElement step, string name, string defaultDomain,
        IReadOnlyDictionary<string, (string Domain, string InstanceId)> aliases) {
        var raw = Required(step, name);
        if (aliases.TryGetValue(raw, out var aliased))
            return aliased;
        return (defaultDomain, raw);
    }

    private static IReadOnlyDictionary<string, object?>? WorkspaceProperties(JsonElement step, string name) {
        if (!step.TryGetProperty(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (value.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"Step key '{name}' must be a JSON object.");
        return value.EnumerateObject().ToDictionary(
            property => property.Name,
            property => WorkspaceValue(property.Value),
            StringComparer.Ordinal);
    }

    private static object? WorkspaceValue(JsonElement value) => value.ValueKind switch {
        JsonValueKind.Object => value.EnumerateObject().ToDictionary(
            property => property.Name, property => WorkspaceValue(property.Value), StringComparer.Ordinal),
        JsonValueKind.Array => value.EnumerateArray().Select(WorkspaceValue).ToList(),
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.TryGetInt64(out var integer) ? integer : value.GetDecimal(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    // ── helpers ─────────────────────────────────────────────────

    private bool TryWorkspace(string workspace, out McpSessionState state) {
        if (!string.IsNullOrWhiteSpace(workspace) && store.TryGet(workspace, out state))
            return true;
        state = null!;
        return false;
    }

    private static PolyResponse WorkspaceRequired() =>
        new(
            Ok: false,
            Summary: "A workspace handle is required. Call poly_workspace first, then pass the returned handle as workspace.",
            Findings: [],
            Data: null,
            Next: ["poly_workspace"],
            State: null,
            ErrorCode: "WORKSPACE_REQUIRED");

    private PolyState? StateOf(string workspace) {
        if (string.IsNullOrWhiteSpace(workspace) || !store.TryGet(workspace, out var state))
            return null;
        return new PolyState(
            Workspace: workspace,
            Model: state.Domain.Name,
            Revision: state.Revision,
            Entities: state.Domain.Types.OfType<Entity>().Count(),
            Instances: state.ExecutorIfCreated?.Instances.Count() ?? 0);
    }

    private McpSessionState ResetInstances(string workspace, McpSessionState state) {
        // Clear the instance set in place: the lowered module and the session that lowered
        // it stay bound. Replacing the state re-binds the same domain to a second session
        // and the cache refuses to evict the module, which broke the next create.
        state.ResetInstances();
        return state;
    }

    private static List<PolyFinding> AllFindings(DomainToolResponse response) {
        if (response.Data is DslValidationData validation)
            return validation.Findings.Select(PolyFindingOf).ToList();

        if (response.Data is AnalysisData analysis && analysis.DiagnosticFacts is { Count: > 0 } facts)
            return facts
                .Select(f => new PolyFinding(f.Severity, f.Code, f.ElementPath, f.Message))
                .DistinctBy(f => (f.Code, f.Path, f.Message))
                .ToList();

        if (response.Diagnostics is { Count: > 0 } diagnostics)
            return diagnostics
                .Select(message => new PolyFinding("Error", null, "", message))
                .ToList();

        return [];
    }

    /// <summary>
    /// The current model's findings. An applied document keeps the findings its compile placed, so poly_check names
    /// the position poly_define named; a model with no document reports the analysis without positions.
    /// </summary>
    private static List<PolyFinding> CheckFindings(DomainToolResponse analysis, McpSessionState state) =>
        state.SourceDiagnostics is not { } placed
            ? AllFindings(analysis)
            : placed
                .Where(d => d.Severity != Severities.Information)
                .Select(DslTool.FindingOf)
                .Select(PolyFindingOf)
                .DistinctBy(f => (f.Code, f.Path, f.Message, f.Line, f.Column))
                .ToList();

    private static PolyFinding PolyFindingOf(DslFinding finding) =>
        new(finding.Severity, finding.Code, finding.ElementPath, finding.Message, Line: finding.Line, Column: finding.Column);

    private static List<PolyFinding> FindingsFrom(DomainToolResponse response) =>
        AllFindings(response).Take(FindingCap).ToList();

    private static IReadOnlyList<string> Next(string workspace, params string[] tools) =>
        tools.Select(tool => $"{tool}(workspace:\"{workspace}\")").ToList();

    /// <summary>
    /// Analysis paths are <c>Domain/Entity/Member</c>; callers may write
    /// <c>Entity.Member</c> or the domain-qualified slash form. Normalize to
    /// <c>Entity/Member</c> so a documented selector cannot silently match nothing.
    /// </summary>
    private static string NormalizeSelect(string select, string domain) {
        var parts = select.Split(['.', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length > 1 && string.Equals(parts[0], domain, StringComparison.Ordinal))
            parts = parts[1..];
        return string.Join('/', parts);
    }

    private static bool PathMatches(string path, string normalized) =>
        path.Equals(normalized, StringComparison.Ordinal)
        || path.EndsWith("/" + normalized, StringComparison.Ordinal)
        || path.StartsWith(normalized + "/", StringComparison.Ordinal)
        || path.Contains("/" + normalized + "/", StringComparison.Ordinal)
        || StageActionPathMatches(path, normalized);

    /// <summary>
    /// #481: "Entity.Action" selects that action wherever it runs, so it also matches the action's
    /// own findings inside a stage ("Domain/Entity/Stage/Action"). Findings carry the stage segment;
    /// the unqualified select does not.
    /// </summary>
    private static bool StageActionPathMatches(string path, string normalized) {
        var selectParts = normalized.Split('/');
        var pathParts = path.Split('/');
        return selectParts.Length == 2
            && pathParts.Length == 4
            && string.Equals(pathParts[1], selectParts[0], StringComparison.Ordinal)
            && string.Equals(pathParts[3], selectParts[1], StringComparison.Ordinal);
    }

    private static bool ElementExists(Domain domain, string normalized) {
        var parts = normalized.Split('/');
        var entity = domain.Types.OfType<Entity>()
            .FirstOrDefault(e => string.Equals(e.Name, parts[0], StringComparison.Ordinal));
        if (entity is null)
            return false;
        if (parts.Length == 1)
            return true;

        var member = parts[1];
        return entity.Properties.Any(p => string.Equals(p.Name, member, StringComparison.Ordinal))
            || entity.Actions.Any(a => string.Equals(a.Name, member, StringComparison.Ordinal))
            || entity.Policies.Any(p => string.Equals(p.Name, member, StringComparison.Ordinal))
            || entity.Stages.Any(s => string.Equals(s.Name, member, StringComparison.Ordinal)
                || s.Actions.Any(a => string.Equals(a.Name, member, StringComparison.Ordinal)));
    }

    private static string? ContentOf(DomainToolResponse response, string property) {
        if (string.IsNullOrWhiteSpace(property))
            return null;
        var node = JsonSerializer.SerializeToNode(response.Data);
        return node?[property]?.GetValue<string>();
    }

    private static string Required(JsonElement step, string name) =>
        step.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? throw new InvalidOperationException($"Step is missing '{name}'.")
            : throw new InvalidOperationException($"Step is missing string '{name}'.");

    private static string Resolve(string instanceId, IReadOnlyDictionary<string, string> aliases) =>
        aliases.TryGetValue(instanceId, out var resolved) ? resolved : instanceId;

    private static string? InstanceIdOf(DomainToolResponse response) {
        var node = JsonSerializer.SerializeToNode(response.Data);
        return (node?["instance"]?["instanceId"] ?? node?["invokeActionResult"]?["returnInstanceId"])?.GetValue<string>();
    }

    private static string? OptionalJson(JsonElement step, string name) =>
        step.TryGetProperty(name, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            ? value.GetRawText()
            : null;

    private static string Sanitize(string value) =>
        string.Concat(value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));

    private const string Quickstart = """
        Poly models a domain as one executable .poly document: entities, typed properties
        with constraints, stages, actions, and policies. Write the domain down, let the
        analyzer prove it, then export or simulate it.

        Workflow: poly_guide -> poly_workspace -> poly_define(poly) -> poly_check -> poly_export or poly_simulate.

        domain Shop
        Product: entity {
          Sku: Text unique
          Price: Number range(0, 10000)
          Draft: stage { Publish: action { transition to Live } }
          Live: stage {}
        }

        Rules: properties are required unless `optional`; navigations are inline
        (`lines: many Line`); guards use `require Policy`; a first-stage
        `entry { assign Field to value }` initializes a field. Ask poly_guide for a
        section (e.g. "3") for depth.

        To get a running app, list `uses http` and `uses sqlite` under the domain line, then
        poly_export(format: "project", out: "/absolute/dir"). It writes a project and returns
        the `dotnet run` command. poly_guide(topic: "http") is that app's contract.
        """;
}