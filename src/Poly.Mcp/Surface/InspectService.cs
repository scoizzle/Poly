using System.Text;
using System.Text.Json.Serialization;

using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Queries;
using Poly.Mcp.Sessions;
using Poly.Mcp.Tools;

using Entity = Poly.DomainModeling.Ontology.Entity;
using EnumType = Poly.DomainModeling.Ontology.EnumType;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.Mcp.Surface;

/// <summary>What <c>poly_inspect</c> answers: ok with a summary and data, or an error with an optional code.</summary>
internal sealed record InspectOutcome(bool Ok, string Summary, object? Data, string? ErrorCode = null);

internal sealed record DescribeExpressionData(
    [property: JsonPropertyName("structured")] string Structured,
    [property: JsonPropertyName("plainEnglish")] string PlainEnglish);

/// <summary>One inspected element. <c>kind</c> is the lowerCamel <see cref="ElementKind"/>; the extras appear only for the kinds that have them.</summary>
internal sealed record InspectedElement(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("parentEntity")] string? ParentEntity,
    [property: JsonPropertyName("detail")] string Detail,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("expression")] DescribeExpressionData? Expression = null) {
    [JsonPropertyName("path"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Path { get; init; }

    [JsonPropertyName("stage"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Stage { get; init; }

    [JsonPropertyName("type"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Type { get; init; }

    [JsonPropertyName("constraints"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Constraints { get; init; }

    [JsonPropertyName("target"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Target { get; init; }

    [JsonPropertyName("cardinality"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Cardinality { get; init; }

    [JsonPropertyName("members"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Members { get; init; }

    [JsonPropertyName("properties"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Properties { get; init; }

    [JsonPropertyName("parameters"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Parameters { get; init; }

    [JsonPropertyName("returnType"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReturnType { get; init; }

    [JsonPropertyName("commitGroups"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<CommitGroupFact>? CommitGroups { get; init; }

    [JsonPropertyName("actionWrites"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Poly.Mcp.Tools.ActionWriteFact>? ActionWrites { get; init; }

    [JsonPropertyName("sqlGuardRefusals"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SqlGuardRefusalFact>? SqlGuardRefusals { get; init; }

    [JsonPropertyName("visibility"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Visibility { get; init; }
}

internal sealed record ElementMatchData(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("path")] string Path);

internal sealed record ElementNotFoundData(
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("candidates")] IReadOnlyList<string> Candidates) {
    [JsonPropertyName("partial"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Partial { get; init; }

    [JsonPropertyName("matches"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ElementMatchData>? Matches { get; init; }
}

/// <summary>
/// <c>poly_inspect</c>: parse one <see cref="ElementPath"/>, resolve it once through
/// <see cref="ElementPathResolver"/>, describe the element. The resolver is pure over the domain; the
/// analysis is consulted only for the kinds whose detail needs it, and a missing analysis or metadata
/// bag is its own error, never "not found".
/// </summary>
internal static class InspectService {
    public const string ElementNotFoundCode = "ELEMENT_NOT_FOUND";

    private abstract record Resolution;
    private sealed record ResolvedDomainElement(McpWorkspaceDomain Domain, ElementRef Element) : Resolution;
    private sealed record AmbiguousResolution(IReadOnlyList<ResolvedDomainElement> Matches) : Resolution;
    private sealed record NotFoundResolution(
        NotFoundReason Reason,
        IReadOnlyList<string> Candidates,
        McpWorkspaceDomain? Domain,
        ElementRef? Partial,
        string Message) : Resolution;

    public static InspectOutcome Inspect(string workspace, McpSessionState state, string? select, QueryTool query) {
        var domains = state.DomainStates;
        if (string.IsNullOrWhiteSpace(select)) {
            if (state.WorkspaceDomains.Count > 1)
                return WorkspaceOverview(workspace, state, domains);
            return FromResponse(query.GetDomainOverview(workspace));
        }

        if (!TryResolveSelection(state, select, out var domain, out var element, out var failure))
            return failure!;

        return Describe(workspace, state, domains, domain!, element!, query);
    }

    /// <summary>Resolves a select path across every document of the workspace; a failure is the inspect refusal to return.</summary>
    internal static bool TryResolveSelection(
        McpSessionState state,
        string select,
        out McpWorkspaceDomain? domain,
        out ElementRef? element,
        out InspectOutcome? failure) {
        domain = null;
        element = null;
        failure = null;
        var domains = state.DomainStates;
        if (!ElementPath.TryParse(select, out var path, out var parseError)) {
            failure = new InspectOutcome(false, $"The select path is malformed: {parseError}",
                new ElementNotFoundData("unknown", []), ElementNotFoundCode);
            return false;
        }

        switch (Resolve(domains, path!)) {
            case ResolvedDomainElement resolved:
                domain = resolved.Domain;
                element = resolved.Element;
                return true;
            case AmbiguousResolution ambiguous:
                failure = Ambiguous(domains, select, ambiguous);
                return false;
            case NotFoundResolution notFound:
                failure = NotFound(domains, notFound);
                return false;
            default:
                throw new InvalidOperationException("Unknown element resolution.");
        }
    }

    private static Resolution Resolve(IReadOnlyList<McpWorkspaceDomain> domains, ElementPath path) {
        var multi = domains.Count > 1;
        var perDomain = domains
            .Select(d => ToResolution(d, ElementPathResolver.Resolve(d.Domain, path), multi))
            .ToList();
        var matches = perDomain.SelectMany(MatchesOf).ToList();
        if (matches.Count == 1)
            return matches[0];
        if (matches.Count > 1)
            return new AmbiguousResolution(matches);

        var notFounds = perDomain.OfType<NotFoundResolution>().ToList();
        if (notFounds.Count == 0)
            throw new InvalidOperationException("Unknown element resolution.");
        var deepestDepth = notFounds.Max(candidate => Depth(candidate.Partial));
        var deepest = notFounds.Where(candidate => Depth(candidate.Partial) == deepestDepth).ToList();
        var best = deepest[0];
        if (deepest.Count == 1)
            return best;
        var candidates = deepest
            .SelectMany(candidate => candidate.Candidates)
            .Distinct(StringComparer.Ordinal)
            .Take(10)
            .ToList();
        return best with { Candidates = candidates };
    }

    private static Resolution ToResolution(McpWorkspaceDomain domain, ElementResolution resolution, bool multi) =>
        resolution switch {
            ElementRef element => new ResolvedDomainElement(domain, element),
            ElementAmbiguous ambiguous => new AmbiguousResolution(
                [.. ambiguous.Matches.Select(match => new ResolvedDomainElement(domain, match))]),
            ElementNotFound notFound => new NotFoundResolution(
                notFound.Reason,
                multi
                    ? [.. notFound.Candidates.Select(candidate => $"{domain.Domain.Name}.{candidate}")]
                    : notFound.Candidates,
                domain,
                notFound.Partial,
                notFound.Message),
            _ => throw new InvalidOperationException("Unknown element resolution."),
        };

    private static IEnumerable<ResolvedDomainElement> MatchesOf(Resolution resolution) => resolution switch {
        ResolvedDomainElement resolved => [resolved],
        AmbiguousResolution ambiguous => ambiguous.Matches,
        _ => [],
    };

    private static int Depth(ElementRef? partial) =>
        partial is { Kind: not ElementKind.Domain } element
            ? element.Canonical.Count(static c => c == '.') + 1
            : 0;

    private static InspectOutcome WorkspaceOverview(
        string workspace, McpSessionState state, IReadOnlyList<McpWorkspaceDomain> domains) {
        var entries = domains.Select(domain => QueryTool.OverviewData(domain.Domain, domain.Analysis)).ToList();
        var primary = QueryTool.OverviewData(state.Domain, state.LatestAnalysis);
        var commitGroups = entries.SelectMany(entry => entry.CommitGroups ?? []).ToList();
        var actionWrites = entries.SelectMany(entry => entry.ActionWrites ?? []).ToList();
        var refusals = entries.SelectMany(entry => entry.SqlGuardRefusals ?? []).ToList();
        var overview = primary with {
            EntityCount = entries.Sum(entry => entry.EntityCount),
            EntityNames = [.. entries.SelectMany(entry => entry.EntityNames).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            PrimitiveCount = entries.Sum(entry => entry.PrimitiveCount),
            RelationshipCount = entries.Sum(entry => entry.RelationshipCount),
            ValueTypeCount = entries.Sum(entry => entry.ValueTypeCount),
            CommitGroups = commitGroups.Count > 0 ? commitGroups : null,
            ActionWrites = actionWrites.Count > 0 ? actionWrites : null,
            SqlGuardRefusals = refusals.Count > 0 ? refusals : null,
            Domains = entries,
        };
        var names = string.Join(", ", entries.Select(entry => $"{entry.Name} ({entry.EntityCount} entities)"));
        return new InspectOutcome(
            true,
            $"Workspace '{workspace}' has {entries.Count} domains: {names}. Select an element by name or Domain.Element.",
            overview);
    }

    private static InspectOutcome FromResponse(DomainToolResponse response) =>
        new(response.Success, response.Message, response.Data);

    private static InspectOutcome NotFound(IReadOnlyList<McpWorkspaceDomain> domains, NotFoundResolution notFound) {
        var partialPath = notFound.Partial is { } partial && notFound.Domain is { } domain
            ? SelectingPath(domains, domain, partial) ?? DisplayPath(domain, partial.Canonical, domains.Count > 1)
            : null;
        return new InspectOutcome(false, notFound.Message,
            new ElementNotFoundData(notFound.Reason == NotFoundReason.Unknown ? "unknown" : "notAddressable", notFound.Candidates) {
                Partial = partialPath,
            },
            ElementNotFoundCode);
    }

    private static InspectOutcome Ambiguous(IReadOnlyList<McpWorkspaceDomain> domains, string select, AmbiguousResolution ambiguous) {
        // A path the tool offers must select: each match is offered in the first form that
        // re-resolves to that very element.
        var multi = domains.Count > 1;
        var offered = ambiguous.Matches.Select(m => (Match: m, Path: SelectingPath(domains, m.Domain, m.Element))).ToList();
        var matches = offered
            .Select(o => new ElementMatchData(
                KindName(o.Match.Element.Kind),
                o.Path ?? DisplayPath(o.Match.Domain, o.Match.Element.Canonical, multi)))
            .ToList();
        var unselectable = offered.Where(static o => o.Path is null)
            .Select(o => $"{KindName(o.Match.Element.Kind)} {DisplayPath(o.Match.Domain, o.Match.Element.Canonical, multi)}")
            .ToList();
        var summary = $"'{select}' is ambiguous: it matches "
            + string.Join("; ", matches.Select(m => $"{m.Kind} {m.Path}"))
            + (unselectable.Count == 0
                ? ". Pass one of these paths to pick one."
                : $". No path selects {string.Join(" or ", unselectable)}; rename an element.");
        IReadOnlyList<string> candidates = [.. offered.Where(static o => o.Path is not null).Select(static o => o.Path!)];
        return new InspectOutcome(false, summary,
            new ElementNotFoundData("ambiguous", candidates) { Matches = matches },
            ElementNotFoundCode);
    }

    private static string DisplayPath(McpWorkspaceDomain domain, string canonical, bool multi) =>
        multi
        && !string.Equals(canonical, domain.Domain.Name, StringComparison.Ordinal)
        && !canonical.StartsWith(domain.Domain.Name + ".", StringComparison.Ordinal)
            ? $"{domain.Domain.Name}.{canonical}"
            : canonical;

    /// <summary>The dotted or exact form of <paramref name="element"/> that re-resolves to that element, or null when none does.</summary>
    private static string? SelectingPath(IReadOnlyList<McpWorkspaceDomain> domains, McpWorkspaceDomain context, ElementRef element) {
        var multi = domains.Count > 1;
        string[] forms = multi
            ? [element.Canonical, $"{context.Domain.Name}.{element.Canonical}", element.AnalysisPath]
            : [element.Canonical, element.AnalysisPath];
        foreach (var form in forms) {
            if (ElementPath.TryParse(form, out var path, out _)
                && Resolve(domains, path!) is ResolvedDomainElement resolved
                && ReferenceEquals(resolved.Domain.Domain, context.Domain)
                && (element.Node is null ? resolved.Element.AnalysisPath == element.AnalysisPath : ReferenceEquals(resolved.Element.Node, element.Node)))
                return form;
        }

        return null;
    }

    private static InspectOutcome Describe(
        string workspace,
        McpSessionState state,
        IReadOnlyList<McpWorkspaceDomain> domains,
        McpWorkspaceDomain context,
        ElementRef element,
        QueryTool query) {
        var domain = context.Domain;
        var outcome = element.Kind switch {
            ElementKind.Domain => FromResponse(query.GetDomainOverview(workspace, domain, context.Analysis, state.Revision)),
            ElementKind.Entity => FromResponse(query.GetEntityDetail(workspace, domain, context.Analysis, element.Name, state.Revision)),
            ElementKind.Property => DescribeProperty(element, (Property)element.Node!),
            ElementKind.Enum => DescribeEnum(element, (EnumType)element.Node!),
            ElementKind.EnumMember => DescribeEnumMember(element, domain),
            ElementKind.ValueType => DescribeValueType(element, (ValueType)element.Node!),
            ElementKind.Function => DescribeFunction(element, (DomainFunction)element.Node!),
            ElementKind.Navigation => DescribeNavigation(workspace, context, element, (Relationship)element.Node!),
            ElementKind.Stage => DescribeStage(workspace, context, element, (Stage)element.Node!),
            ElementKind.EntityAction or ElementKind.StageAction => DescribeAction(workspace, context, element, (Poly.DomainModeling.Ontology.Action)element.Node!),
            ElementKind.Policy => DescribePolicy(workspace, context, element, (Policy)element.Node!),
            _ => throw new InvalidOperationException($"Unhandled element kind {element.Kind}."),
        };
        // data.path is a selector: the form that selects this element, not just its dotted name.
        return outcome.Data is InspectedElement described
            ? outcome with { Data = described with { Path = SelectingPath(domains, context, element) ?? element.Canonical } }
            : outcome;
    }

    // ── Pure-domain kinds ───────────────────────────────────────

    private static InspectOutcome DescribeProperty(ElementRef element, Property property) {
        var constraints = DomainPresentation.Constraints(property);
        var typeName = DomainPresentation.TypeReference(property.Type);
        var summary = $"Property '{element.Name}' on entity '{element.Entity}': {typeName}"
            + (constraints is null ? "" : $" ({constraints})") + ".";
        return Ok(element, summary, e => e with { Type = typeName, Constraints = constraints });
    }

    private static InspectOutcome DescribeEnum(ElementRef element, EnumType enumType) {
        var visibility = VisibilityName(enumType.Visibility);
        var summary = $"Enum '{element.Name}' ({visibility}) with {enumType.MemberNames.Count} member(s): {string.Join(", ", enumType.MemberNames)}.";
        return Ok(element, summary, e => e with { Members = [.. enumType.MemberNames], Visibility = visibility });
    }

    private static InspectOutcome DescribeEnumMember(ElementRef element, Domain domain) {
        var parent = element.Canonical[..element.Canonical.LastIndexOf('.')];
        var summary = $"Member '{element.Name}' of enum '{parent}' ({domain.Name}).";
        return Ok(element, summary);
    }

    private static InspectOutcome DescribeValueType(ElementRef element, ValueType valueType) {
        var names = valueType.Properties.Select(static p => p.Name).ToList();
        var visibility = VisibilityName(valueType.Visibility);
        var summary = $"Value type '{element.Name}' ({visibility}) with {names.Count} propert{(names.Count == 1 ? "y" : "ies")}: {string.Join(", ", names)}.";
        return Ok(element, summary, e => e with { Properties = names, Visibility = visibility });
    }

    private static InspectOutcome DescribeFunction(ElementRef element, DomainFunction function) {
        var parameters = function.Parameters.Select(static p => p.Name).ToList();
        var signature = string.Join(", ", function.Parameters.Select(static p => $"{p.Name}: {DomainPresentation.TypeReference(p.Type)}"));
        var returnType = DomainPresentation.TypeReference(function.ReturnType);
        var summary = $"Function '{element.Name}({signature})': {returnType}.";
        return Ok(element, summary, e => e with { Parameters = parameters, ReturnType = returnType, Visibility = VisibilityName(function.Visibility) });
    }

    // ── Kinds whose detail needs the analysis ───────────────────

    private static InspectOutcome DescribeNavigation(string workspace, McpWorkspaceDomain context, ElementRef element, Relationship relationship) {
        if (context.Analysis is null)
            return NoAnalysis(workspace);
        if (context.Analysis.GetRelationshipLookup(context.Domain) is null)
            return new InspectOutcome(false, $"Session analysis is missing DomainCatalogMetadata (relationship lookup) required to describe relationship '{element.Name}'.", null);

        var cardinality = relationship.Cardinality switch {
            RelationshipCardinality.OneToOne => "one-to-one",
            RelationshipCardinality.OneToMany => "one-to-many",
            RelationshipCardinality.ManyToMany => "many-to-many",
            _ => relationship.Cardinality.ToString(),
        };
        var sb = new StringBuilder();
        sb.Append($"Relationship '{element.Name}': {relationship.Source.TypeName} → {relationship.Target.TypeName} ({cardinality})");
        if (relationship.SourceOwnsTarget)
            sb.Append(", source owns target");
        if (relationship.Stages.Count > 0)
            sb.Append($", {relationship.Stages.Count} stage(s)");
        return Ok(element, sb.ToString(), e => e with { Target = relationship.Target.TypeName, Cardinality = cardinality });
    }

    private static InspectOutcome DescribeStage(string workspace, McpWorkspaceDomain context, ElementRef element, Stage stage) {
        var analysis = context.Analysis;
        if (analysis is null)
            return NoAnalysis(workspace);

        var domain = context.Domain;
        var entity = domain.Types.OfType<Entity>().First(e => string.Equals(e.Name, element.Entity, StringComparison.Ordinal));
        if (analysis.GetStructure(entity) is null)
            return new InspectOutcome(false, $"Session analysis is missing EntityStructureMetadata required to describe stage '{element.Name}'.", null);

        var effectiveActionCount = analysis.GetEffectiveActions(domain, entity, element.Name).Count;
        var effectivePolicyCount = analysis.GetEffectivePolicies(domain, entity, element.Name).Count;
        var sb = new StringBuilder();
        sb.Append($"Stage '{element.Name}' on entity '{entity.Name}' with {effectiveActionCount} effective actions, {effectivePolicyCount} effective policies, {stage.Subscriptions.Count} subscriptions.");
        if (stage.OnEntryEffects.Count > 0)
            sb.Append($" Has {stage.OnEntryEffects.Count} entry effect(s).");
        if (stage.OnExitEffects.Count > 0)
            sb.Append($" Has {stage.OnExitEffects.Count} exit effect(s).");
        if (effectiveActionCount > stage.Actions.Count)
            sb.Append($" Includes {effectiveActionCount - stage.Actions.Count} inherited action(s).");
        return Ok(element, sb.ToString());
    }

    private static InspectOutcome DescribeAction(string workspace, McpWorkspaceDomain context, ElementRef element, Poly.DomainModeling.Ontology.Action action) {
        var analysis = context.Analysis;
        if (analysis is null)
            return NoAnalysis(workspace);
        var domain = context.Domain;
        if (!analysis.HasCatalog(domain))
            return new InspectOutcome(false, $"Session analysis is missing DomainCatalogMetadata required to describe action '{element.Name}'.", null);

        var transitionTargets = analysis.GetMetadata<ActionCapabilityMetadata>(action)?.View.TransitionTargets.Select(static t => t.Name).ToList() ?? [];
        var sb = new StringBuilder();
        var visibility = VisibilityName(action.Visibility);
        sb.Append($"Action '{element.Name}' on entity '{element.Entity}' ({visibility})");
        if (element.Stage is not null)
            sb.Append($" in stage '{element.Stage}'");
        if (action.Parameters.Count > 0)
            sb.Append($" with parameters: {string.Join(", ", action.Parameters.Select(static p => $"{p.Name}: {DomainPresentation.TypeReference(p.Type)}"))}");
        sb.Append($", {action.Effects.Count} effect(s), {action.Policies.Count} guard(s).");
        if (transitionTargets.Count > 0)
            sb.Append($" Transitions to: {string.Join(", ", transitionTargets)}.");

        // Read-only facts (#1773): action writes, cross-aggregate commit groups the action
        // participates in, and typed non-SQL guard refusals. Facts never change the summary or a verdict.
        var actionWrites = QueryTool.BuildActionWrites(analysis.GetMetadata<CommitGroupPlanMetadata>(domain))
            .Where(w => string.Equals(w.EntityName, element.Entity, StringComparison.Ordinal)
                && string.Equals(w.ActionName, element.Name, StringComparison.Ordinal)
                && string.Equals(w.StageName, element.Stage, StringComparison.Ordinal))
            .ToList();
        var refusals = QueryTool.BuildSqlGuardRefusals(analysis, domain)
            .Where(r => string.Equals(r.EntityName, element.Entity, StringComparison.Ordinal)
                && string.Equals(r.ActionName, element.Name, StringComparison.Ordinal)
                && string.Equals(r.StageName, element.Stage, StringComparison.Ordinal))
            .ToList();
        var commitGroups = QueryTool.BuildCommitGroups(analysis, domain)
            .Where(g => (string.Equals(g.ProducerEntityName, element.Entity, StringComparison.Ordinal)
                    && string.Equals(g.ObservableKind, nameof(SubscriptionObservableKind.Stage), StringComparison.Ordinal)
                    && transitionTargets.Contains(g.ObservableName, StringComparer.Ordinal))
                || (element.Stage is not null
                    && g.SubscriberSteps.Any(s => string.Equals(s.ConsumerEntityName, element.Entity, StringComparison.Ordinal)
                        && string.Equals(s.ConsumerStageName, element.Stage, StringComparison.Ordinal)))
                || (g.CrossAggregateWrites?.Any(w => string.Equals(w.ConsumerEntityName, element.Entity, StringComparison.Ordinal)
                    && string.Equals(w.ConsumerStageName, element.Stage, StringComparison.Ordinal)) ?? false))
            .ToList();
        return Ok(element, sb.ToString(), e => e with {
            Visibility = visibility,
            ActionWrites = actionWrites.Count > 0 ? actionWrites : null,
            CommitGroups = commitGroups.Count > 0 ? commitGroups : null,
            SqlGuardRefusals = refusals.Count > 0 ? refusals : null,
        });
    }

    private static InspectOutcome DescribePolicy(string workspace, McpWorkspaceDomain context, ElementRef element, Policy policy) {
        var analysis = context.Analysis;
        if (analysis is null)
            return NoAnalysis(workspace);
        var domain = context.Domain;
        if (!analysis.HasCatalog(domain))
            return new InspectOutcome(false, $"Session analysis is missing DomainCatalogMetadata required to describe policy '{element.Name}'.", null);

        var entity = domain.Types.OfType<Entity>().First(e => string.Equals(e.Name, element.Entity, StringComparison.Ordinal));
        var expression = DescribeExpression(policy.Expression);
        var sb = new StringBuilder();
        sb.Append($"Policy '{element.Name}' on entity '{entity.Name}' ({ScopeOf(entity, policy)} scope): {expression.PlainEnglish}.");
        var refusals = QueryTool.BuildSqlGuardRefusals(analysis, domain)
            .Where(r => string.Equals(r.EntityName, element.Entity, StringComparison.Ordinal)
                && string.Equals(r.GuardName, policy.Name, StringComparison.Ordinal))
            .ToList();
        return Ok(element, sb.ToString(), e => e with {
            SqlGuardRefusals = refusals.Count > 0 ? refusals : null,
        }, expression: expression);
    }

    private static string ScopeOf(Entity entity, Policy policy) {
        if (entity.Policies.Any(p => ReferenceEquals(p, policy)))
            return "entity";
        var stage = entity.Stages.FirstOrDefault(s => s.Policies.Any(p => ReferenceEquals(p, policy)));
        if (stage is not null)
            return $"stage '{stage.Name}'";
        var action = entity.Actions.Concat(entity.Stages.SelectMany(static s => s.Actions))
            .First(a => a.Policies.Any(p => ReferenceEquals(p, policy)));
        return $"action '{action.Name}'";
    }

    // ── Shaping ─────────────────────────────────────────────────

    private static InspectOutcome NoAnalysis(string workspace) =>
        new(false, $"Session '{workspace}' has no analysis. Apply a domain first (apply_dsl or evolution).", null);

    private static string KindName(ElementKind kind) => char.ToLowerInvariant(kind.ToString()[0]) + kind.ToString()[1..];

    internal static string VisibilityName(Visibility visibility) => visibility switch {
        Visibility.Public => "public",
        Visibility.Internal => "internal",
        _ => "private",
    };

    private static InspectOutcome Ok(
        ElementRef element,
        string summary,
        Func<InspectedElement, InspectedElement>? shape = null,
        DescribeExpressionData? expression = null) {
        var data = new InspectedElement(KindName(element.Kind), element.Name, element.Entity, summary, summary, expression) {
            Path = element.Canonical,
            Stage = element.Stage,
        };
        return new InspectOutcome(true, summary, shape is null ? data : shape(data));
    }

    // ── Expression description (moved from OracleTool with the policy detail) ──

    private static DescribeExpressionData DescribeExpression(DomainExpression expr) =>
        new(DescribeStructured(expr, 0), DescribePlainEnglish(expr));

    private static string DescribeStructured(DomainExpression expr, int indent) {
        var pad = new string(' ', indent * 2);
        return expr switch {
            PropertyAccess p => $"{pad}Property: {p.Name}",
            ParameterAccess p => $"{pad}Parameter: {p.Name}",
            Literal l => $"{pad}Literal: {l.Value ?? "null"}",
            OwnedAccess oa => $"{pad}Owned: {oa.OwnedName}\n{DescribeStructured(oa.Inner, indent + 1)}",
            RelationshipNavigation rn => $"{pad}Nav: {rn.RelationshipName}\n{DescribeStructured(rn.TargetProperty, indent + 1)}",
            Comparison c => $"{pad}{OpName(c.Kind)}\n{DescribeStructured(c.Left, indent + 1)}\n{DescribeStructured(c.Right, indent + 1)}",
            And a => $"{pad}And\n{DescribeStructured(a.Left, indent + 1)}\n{DescribeStructured(a.Right, indent + 1)}",
            Or o => $"{pad}Or\n{DescribeStructured(o.Left, indent + 1)}\n{DescribeStructured(o.Right, indent + 1)}",
            Not n => $"{pad}Not\n{DescribeStructured(n.Operand, indent + 1)}",
            Add a => $"{pad}Add\n{DescribeStructured(a.Left, indent + 1)}\n{DescribeStructured(a.Right, indent + 1)}",
            Subtract s => $"{pad}Subtract\n{DescribeStructured(s.Left, indent + 1)}\n{DescribeStructured(s.Right, indent + 1)}",
            Multiply m => $"{pad}Multiply\n{DescribeStructured(m.Left, indent + 1)}\n{DescribeStructured(m.Right, indent + 1)}",
            Divide d => $"{pad}Divide\n{DescribeStructured(d.Left, indent + 1)}\n{DescribeStructured(d.Right, indent + 1)}",
            Modulo m => $"{pad}Modulo\n{DescribeStructured(m.Left, indent + 1)}\n{DescribeStructured(m.Right, indent + 1)}",
            Exists e => $"{pad}Exists\n{DescribeStructured(e.Target, indent + 1)}",
            NotExists ne => $"{pad}NotExists\n{DescribeStructured(ne.Target, indent + 1)}",
            DateOperation d => $"{pad}DateOp ({d.Kind})\n{DescribeStructured(d.Date, indent + 1)}\n{DescribeStructured(d.Offset, indent + 1)}",
            _ => $"{pad}{expr.GetType().Name}: {expr}"
        };
    }

    private static string DescribePlainEnglish(DomainExpression expr) => expr switch {
        PropertyAccess p => $"the value of '{p.Name}'",
        ParameterAccess p => $"parameter '{p.Name}'",
        Literal l => FormatLiteral(l.Value),
        OwnedAccess oa => $"{DescribePlainEnglish(oa.Inner)} of '{oa.OwnedName}'",
        RelationshipNavigation rn => $"{DescribePlainEnglish(rn.TargetProperty)} via '{rn.RelationshipName}'",
        Comparison c => $"{DescribePlainEnglish(c.Left)} {OpEnglish(c.Kind)} {DescribePlainEnglish(c.Right)}",
        And a => $"{DescribePlainEnglish(a.Left)} and {DescribePlainEnglish(a.Right)}",
        Or o => $"{DescribePlainEnglish(o.Left)} or {DescribePlainEnglish(o.Right)}",
        Not n => $"not ({DescribePlainEnglish(n.Operand)})",
        Add a => $"{DescribePlainEnglish(a.Left)} plus {DescribePlainEnglish(a.Right)}",
        Subtract s => $"{DescribePlainEnglish(s.Left)} minus {DescribePlainEnglish(s.Right)}",
        Multiply m => $"{DescribePlainEnglish(m.Left)} times {DescribePlainEnglish(m.Right)}",
        Divide d => $"{DescribePlainEnglish(d.Left)} divided by {DescribePlainEnglish(d.Right)}",
        Modulo m => $"the remainder of {DescribePlainEnglish(m.Left)} divided by {DescribePlainEnglish(m.Right)}",
        Exists e => $"{DescribePlainEnglish(e.Target)} exists",
        NotExists ne => $"{DescribePlainEnglish(ne.Target)} does not exist",
        DateOperation d => $"date operation ({d.Kind}) on {DescribePlainEnglish(d.Date)} with {DescribePlainEnglish(d.Offset)}",
        _ => expr.ToString() ?? "unknown"
    };

    private static string OpName(ComparisonKind kind) => kind switch {
        ComparisonKind.Equal => "==",
        ComparisonKind.NotEqual => "!=",
        ComparisonKind.LessThan => "<",
        ComparisonKind.LessThanOrEqual => "<=",
        ComparisonKind.GreaterThan => ">",
        ComparisonKind.GreaterThanOrEqual => ">=",
        _ => kind.ToString()
    };

    private static string OpEnglish(ComparisonKind kind) => kind switch {
        ComparisonKind.Equal => "equals",
        ComparisonKind.NotEqual => "does not equal",
        ComparisonKind.LessThan => "is less than",
        ComparisonKind.LessThanOrEqual => "is at most",
        ComparisonKind.GreaterThan => "is greater than",
        ComparisonKind.GreaterThanOrEqual => "is at least",
        _ => kind.ToString()
    };

    private static string FormatLiteral(object? value) => value switch {
        null => "null",
        string s => $"\"{s}\"",
        bool b => b ? "true" : "false",
        _ => value.ToString() ?? "null"
    };
}