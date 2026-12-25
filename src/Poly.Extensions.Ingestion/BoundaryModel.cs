using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Extensions.Ingestion;

/// <summary>Where a provider callable or provider failure path was found, for boundary evidence and SARIF.</summary>
public sealed record FailureProviderReference(
    string Language,
    string Root,
    string? Document,
    SourceSpan? Span,
    string Member,
    string CallableId) {
    public string Language { get; } = Required(Language, nameof(Language));
    public string Root { get; } = Required(Root, nameof(Root));
    public string? Document { get; } = Document is null ? null : PackagePath.Normalize(Document);
    public SourceSpan? Span { get; } = Span;
    public string Member { get; } = Required(Member, nameof(Member));
    public string CallableId { get; } = Required(CallableId, nameof(CallableId));

    private static string Required(string value, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }
}

/// <summary>One neutral command-text sink candidate in a consumer package: text and closed enums only.</summary>
public sealed record BoundaryCandidateFact(
    string Language,
    SourceSpan Span,
    string Site,
    string Member,
    string ConsumerCallableId,
    BoundarySinkKind SinkKind,
    BoundaryCommandKind CommandKind,
    string? CommandText,
    int SinkArgumentCount,
    bool Awaited,
    bool Returned,
    bool DiscardedTask,
    bool AsyncVoidEnclosing,
    BoundaryCatchContext CatchContext,
    FailureHandler? Handler,
    int Occurrence = 0) {
    public string Language { get; } = Required(Language, nameof(Language));
    public SourceSpan Span { get; } = Span ?? throw new ArgumentNullException(nameof(Span));
    public string Site { get; } = Required(Site, nameof(Site));
    public string Member { get; } = Required(Member, nameof(Member));
    public string ConsumerCallableId { get; } = Required(ConsumerCallableId, nameof(ConsumerCallableId));
    public BoundarySinkKind SinkKind { get; } = SinkKind;
    public BoundaryCommandKind CommandKind { get; } = CommandKind;
    public string? CommandText { get; } = ValidateText(CommandKind, CommandText);
    public int SinkArgumentCount { get; } = SinkArgumentCount >= 0
        ? SinkArgumentCount : throw new ArgumentOutOfRangeException(nameof(SinkArgumentCount));
    public bool Awaited { get; } = Awaited;
    public bool Returned { get; } = Returned;
    public bool DiscardedTask { get; } = DiscardedTask;
    public bool AsyncVoidEnclosing { get; } = AsyncVoidEnclosing;
    public BoundaryCatchContext CatchContext { get; } = CatchContext;
    public FailureHandler? Handler { get; } = Handler;
    public int Occurrence { get; } = Occurrence >= 0
        ? Occurrence : throw new ArgumentOutOfRangeException(nameof(Occurrence));

    public string Id { get; } = ComputeId(
        Language, Span, Site, Member, ConsumerCallableId, SinkKind, CommandKind, CommandText, SinkArgumentCount,
        Awaited, Returned, DiscardedTask, AsyncVoidEnclosing, CatchContext, Handler, Occurrence);

    internal BoundaryCandidateFact WithOccurrence(int occurrence) => occurrence == Occurrence ? this : new(
        Language, Span, Site, Member, ConsumerCallableId, SinkKind, CommandKind, CommandText, SinkArgumentCount,
        Awaited, Returned, DiscardedTask, AsyncVoidEnclosing, CatchContext, Handler, occurrence);

    private static string? ValidateText(BoundaryCommandKind kind, string? text) => kind switch {
        BoundaryCommandKind.Dynamic when text is not null =>
            throw new ArgumentException("A dynamic boundary candidate has no command text.", nameof(text)),
        BoundaryCommandKind.Dynamic => null,
        _ => text ?? throw new ArgumentException("A non-dynamic boundary candidate states its command text.", nameof(text)),
    };

    private static string Required(string value, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }

    private static string ComputeId(
        string language, SourceSpan span, string site, string member, string callableId,
        BoundarySinkKind sinkKind, BoundaryCommandKind commandKind, string? commandText, int argumentCount,
        bool awaited, bool returned, bool discarded, bool asyncVoid, BoundaryCatchContext catchContext,
        FailureHandler? handler, int occurrence) {
        List<string> parts = ["language", language, "document", span.Document];
        if (span is SourceRange range)
            parts.AddRange(["bytes", Number(range.Offset), Number(range.Length)]);
        else
            parts.AddRange(["text", Number(span.Line), Number(span.Column), Number(span.EndLine), Number(span.EndColumn)]);
        parts.AddRange(["site", site, "member", member, "callable", callableId]);
        parts.AddRange(["sink", sinkKind.ToString(), "command", commandKind.ToString()]);
        parts.AddRange(["text", commandText is null ? "none" : "some", commandText ?? ""]);
        parts.AddRange(["arguments", Number(argumentCount)]);
        parts.AddRange(["context", awaited ? "awaited" : "-", returned ? "returned" : "-",
            discarded ? "discarded" : "-", asyncVoid ? "async-void" : "-", catchContext.ToString()]);
        if (handler is null) {
            parts.AddRange(["handler", "none"]);
        }
        else {
            parts.AddRange(["handler", "some",
                handler.CatchesAll ? "catches-all" : "specific",
                handler.HasFilter ? "filtered" : "unfiltered",
                handler.BodyEmpty ? "empty" : "body",
                handler.Outcome.ToString(),
                Number(handler.ExceptionNames.Count)]);
            parts.AddRange(handler.ExceptionNames);
        }
        parts.AddRange(["occurrence", Number(occurrence)]);
        var text = new StringBuilder();
        foreach (var part in parts)
            text.Append(CultureInfo.InvariantCulture, $"{part.Length}:{part};");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>A routine call extracted from command text: a folded qualified name and its argument count.</summary>
public sealed record BoundaryRoutineRef(string Routine, int ArgumentCount) {
    public string Routine { get; } = Required(Routine, nameof(Routine));
    public int ArgumentCount { get; } = ArgumentCount >= 0
        ? ArgumentCount : throw new ArgumentOutOfRangeException(nameof(ArgumentCount));

    private static string Required(string value, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }
}

/// <summary>One provider callable endpoint named by its neutral id and member.</summary>
public sealed record BoundaryEndpoint(string CallableId, string Member) {
    public string CallableId { get; } = Required(CallableId, nameof(CallableId));
    public string Member { get; } = Required(Member, nameof(Member));

    private static string Required(string value, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }
}

public enum BoundaryCallResolution {
    Resolved,
    Unmapped,
    Ambiguous,
}

/// <summary>What one extracted routine call resolved to among the provider callables.</summary>
public sealed record BoundaryResolvedCall(
    BoundaryRoutineRef Call,
    BoundaryCallResolution Outcome,
    IReadOnlyList<BoundaryEndpoint> Endpoints);

/// <summary>What a resolver understood of one command text. An unparseable or unresolved text never names an endpoint
/// by guess.</summary>
public sealed record BoundaryTextResolution(
    IReadOnlyList<BoundaryResolvedCall> Calls,
    bool Unparseable = false) {
    public IReadOnlyList<BoundaryResolvedCall> Calls { get; } = Calls ?? throw new ArgumentNullException(nameof(Calls));
    public bool Unparseable { get; } = Unparseable;

    public static BoundaryTextResolution Unresolved(bool unparseable = true) => new([], unparseable);
}

/// <summary>Extracts provider routine calls from literal command text and matches them to provider callables.</summary>
public interface IBoundaryTextResolver {
    BoundaryTextResolution Resolve(string commandText, IReadOnlyList<CallableFact> providerCallables);
}

/// <summary>One explicit consumer-to-provider edge. Consumer and site are optional; a provider endpoint is required.</summary>
public sealed record BoundaryMapEdge(
    string? Consumer = null,
    string? Site = null,
    string? Provider = null,
    string? ProviderCallableId = null) {
    public string? Consumer { get; } = Optional(Consumer, nameof(Consumer));
    public string? Site { get; } = Optional(Site, nameof(Site));
    public string? Provider { get; } = Optional(Provider, nameof(Provider));
    public string? ProviderCallableId { get; } = Optional(ProviderCallableId, nameof(ProviderCallableId));

    private static string? Optional(string? value, string name) {
        if (value is null)
            return null;
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }
}

/// <summary>A malformed, unknown or conflicting explicit boundary map; the caller reports it as bad input.</summary>
public sealed class BoundaryMapException(string message) : Exception(message);

/// <summary>The explicit boundary map: a strict JSON document with a version and consumer-to-provider edges.</summary>
public sealed class BoundaryMap {
    private BoundaryMap(IReadOnlyList<BoundaryMapEdge> edges) => Edges = edges;

    public IReadOnlyList<BoundaryMapEdge> Edges { get; }

    public static BoundaryMap Parse(string json) {
        ArgumentNullException.ThrowIfNull(json);
        JsonDocument document;
        try {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException exception) {
            throw new BoundaryMapException($"the boundary map is not valid JSON: {exception.Message}");
        }
        using (document) {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new BoundaryMapException("the boundary map must be a JSON object with version and edges.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject()) {
                if (!seen.Add(property.Name) || property.Name is not ("version" or "edges"))
                    throw new BoundaryMapException($"the boundary map has an unknown or repeated property '{property.Name}'; only version and edges are allowed.");
            }
            if (!root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var versionNumber) || versionNumber != 1)
                throw new BoundaryMapException("the boundary map version must be the number 1.");
            if (!root.TryGetProperty("edges", out var edgesElement) || edgesElement.ValueKind != JsonValueKind.Array)
                throw new BoundaryMapException("the boundary map needs an edges array.");
            var edges = new List<BoundaryMapEdge>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var index = 0;
            foreach (var item in edgesElement.EnumerateArray()) {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new BoundaryMapException($"boundary map edge {index} must be an object.");
                string? consumer = null, site = null, provider = null, callableId = null;
                var fields = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in item.EnumerateObject()) {
                    if (!fields.Add(property.Name) || property.Name is not ("consumer" or "site" or "provider" or "providerCallableId"))
                        throw new BoundaryMapException($"boundary map edge {index} has an unknown or repeated property '{property.Name}'.");
                    var value = ReadString(property.Value, $"edge {index} property '{property.Name}'");
                    switch (property.Name) {
                        case "consumer": consumer = value; break;
                        case "site": site = value; break;
                        case "provider": provider = value; break;
                        default: callableId = value; break;
                    }
                }
                if (provider is null && callableId is null)
                    throw new BoundaryMapException($"boundary map edge {index} names no provider endpoint; give provider or providerCallableId.");
                if (provider is not null && callableId is not null)
                    throw new BoundaryMapException($"boundary map edge {index} names both provider and providerCallableId; give one.");
                var edge = new BoundaryMapEdge(consumer, site, provider, callableId);
                var key = $"{consumer}\u001f{site}\u001f{provider}\u001f{callableId}";
                if (!keys.Add(key))
                    throw new BoundaryMapException($"boundary map edge {index} is repeated.");
                edges.Add(edge);
                index++;
            }
            return new BoundaryMap(edges);
        }
    }

    /// <summary>Checks every edge against the provider callables and returns the matching endpoints per edge.</summary>
    public IReadOnlyList<(BoundaryMapEdge Edge, BoundaryEndpoint Endpoint)> Resolve(IReadOnlyList<CallableFact> providerCallables) {
        ArgumentNullException.ThrowIfNull(providerCallables);
        var resolved = new List<(BoundaryMapEdge, BoundaryEndpoint)>(Edges.Count);
        for (var index = 0; index < Edges.Count; index++) {
            var edge = Edges[index];
            var matches = new List<CallableFact>();
            if (edge.ProviderCallableId is { } id) {
                var match = providerCallables.FirstOrDefault(callable => callable.Id == id);
                if (match is not null)
                    matches.Add(match);
            }
            else if (edge.Provider is { } provider) {
                foreach (var callable in providerCallables) {
                    if (callable.Signature == provider || callable.Member == provider)
                        matches.Add(callable);
                }
                matches = [.. matches.DistinctBy(static callable => callable.Id)];
            }
            if (matches.Count == 0)
                throw new BoundaryMapException($"boundary map edge {index} names provider '{edge.Provider ?? edge.ProviderCallableId}', which no provider package defines.");
            if (matches.Count > 1)
                throw new BoundaryMapException($"boundary map edge {index} names provider '{edge.Provider}', which matches more than one provider callable; name its signature or callable id.");
            resolved.Add((edge, new BoundaryEndpoint(matches[0].Id, matches[0].Member)));
        }
        return resolved;
    }

    private static string ReadString(JsonElement value, string where) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text && !string.IsNullOrWhiteSpace(text)
            ? text : throw new BoundaryMapException($"the boundary map {where} must be a non-empty string.");
}
