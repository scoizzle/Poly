namespace Poly.Interpretation.Contracts;

/// <summary>Why an explicit map edge did not resolve to a unique pair.</summary>
public enum ContractFieldJoinErrorKind {
    UnknownLocal,
    UnknownRemote,
    AmbiguousLocal,
    AmbiguousRemote,
    DuplicateMap,
}

/// <summary>One resolved local/remote field pair and the map edge that named it.</summary>
public sealed record ContractFieldPair(ContractField Local, ContractField Remote, ContractFieldMap Map) {
    public ContractField Local { get; } = ContractValidation.RequiredRef(Local, nameof(Local));
    public ContractField Remote { get; } = ContractValidation.RequiredRef(Remote, nameof(Remote));
    public ContractFieldMap Map { get; } = ContractValidation.RequiredRef(Map, nameof(Map));
}

/// <summary>One typed join error for a map edge that could not be paired.</summary>
public sealed record ContractFieldJoinError(
    ContractFieldJoinErrorKind Kind,
    ContractFieldMap Map,
    string? Detail = null) {
    public ContractFieldJoinErrorKind Kind { get; } = ContractValidation.Defined(Kind, nameof(Kind));
    public ContractFieldMap Map { get; } = ContractValidation.RequiredRef(Map, nameof(Map));
    public string? Detail { get; } = ContractValidation.Optional(Detail, nameof(Detail));
}

/// <summary>The deterministic outcome of joining explicit map edges to field lists.</summary>
public sealed record ContractFieldJoinResult(
    IReadOnlyList<ContractFieldPair> Pairs,
    IReadOnlyList<ContractFieldJoinError> Errors) {
    public IReadOnlyList<ContractFieldPair> Pairs { get; } =
        CopyRequired(Pairs, nameof(Pairs));
    public IReadOnlyList<ContractFieldJoinError> Errors { get; } =
        CopyRequired(Errors, nameof(Errors));

    private static IReadOnlyList<T> CopyRequired<T>(IReadOnlyList<T>? items, string name) where T : class {
        ArgumentNullException.ThrowIfNull(items, name);
        var copy = new T[items.Count];
        for (var i = 0; i < items.Count; i++)
            copy[i] = items[i] ?? throw new ArgumentException("List must not contain null items.", name);
        return copy;
    }
}

/// <summary>Resolves map edges by exact origin identity, never by field name.</summary>
public static class ContractFieldJoin {
    public static ContractFieldJoinResult Join(
        IReadOnlyList<ContractFieldMap> maps,
        IReadOnlyList<ContractField> localFields,
        IReadOnlyList<ContractField> remoteFields) {
        ArgumentNullException.ThrowIfNull(maps);
        ArgumentNullException.ThrowIfNull(localFields);
        ArgumentNullException.ThrowIfNull(remoteFields);

        var mapList = CopyItems(maps, nameof(maps));
        var locals = CopyItems(localFields, nameof(localFields));
        var remotes = CopyItems(remoteFields, nameof(remoteFields));

        var counts = new Dictionary<(string Remote, string Local), int>();
        foreach (var map in mapList) {
            var key = (map.RemoteFieldName, map.LocalFieldName);
            counts[key] = counts.TryGetValue(key, out var count) ? count + 1 : 1;
        }

        var errors = new List<ContractFieldJoinError>();
        var pairs = new List<ContractFieldPair>();
        foreach (var ((remoteName, localName), count) in counts) {
            if (count <= 1)
                continue;
            var duplicate = mapList.First(map =>
                string.Equals(map.RemoteFieldName, remoteName, StringComparison.Ordinal)
                && string.Equals(map.LocalFieldName, localName, StringComparison.Ordinal));
            for (var i = 1; i < count; i++)
                errors.Add(new ContractFieldJoinError(ContractFieldJoinErrorKind.DuplicateMap, duplicate));
        }

        foreach (var map in mapList) {
            var key = (map.RemoteFieldName, map.LocalFieldName);
            if (counts[key] > 1)
                continue;

            var localMatches = locals
                .Where(field => string.Equals(field.Origin.Identity, map.LocalFieldName, StringComparison.Ordinal))
                .ToList();
            var remoteMatches = remotes
                .Where(field => string.Equals(field.Origin.Identity, map.RemoteFieldName, StringComparison.Ordinal))
                .ToList();

            if (localMatches.Count == 0)
                errors.Add(new ContractFieldJoinError(ContractFieldJoinErrorKind.UnknownLocal, map));
            else if (localMatches.Count > 1)
                errors.Add(new ContractFieldJoinError(ContractFieldJoinErrorKind.AmbiguousLocal, map));

            if (remoteMatches.Count == 0)
                errors.Add(new ContractFieldJoinError(ContractFieldJoinErrorKind.UnknownRemote, map));
            else if (remoteMatches.Count > 1)
                errors.Add(new ContractFieldJoinError(ContractFieldJoinErrorKind.AmbiguousRemote, map));

            if (localMatches.Count == 1 && remoteMatches.Count == 1) {
                pairs.Add(new ContractFieldPair(localMatches[0], remoteMatches[0], map));
            }
        }

        pairs.Sort(static (left, right) => {
            var order = string.CompareOrdinal(left.Local.Origin.Identity, right.Local.Origin.Identity);
            if (order != 0)
                return order;
            order = string.CompareOrdinal(left.Remote.Origin.Identity, right.Remote.Origin.Identity);
            if (order != 0)
                return order;
            order = string.CompareOrdinal(left.Map.RemoteFieldName, right.Map.RemoteFieldName);
            if (order != 0)
                return order;
            return string.CompareOrdinal(left.Map.LocalFieldName, right.Map.LocalFieldName);
        });

        errors.Sort(static (left, right) => {
            var order = left.Kind.CompareTo(right.Kind);
            if (order != 0)
                return order;
            order = string.CompareOrdinal(left.Map.LocalFieldName, right.Map.LocalFieldName);
            if (order != 0)
                return order;
            return string.CompareOrdinal(left.Map.RemoteFieldName, right.Map.RemoteFieldName);
        });

        return new ContractFieldJoinResult(pairs, errors);
    }

    private static IReadOnlyList<T> CopyItems<T>(IReadOnlyList<T> items, string name) where T : class {
        var copy = new T[items.Count];
        for (var i = 0; i < items.Count; i++)
            copy[i] = items[i] ?? throw new ArgumentException("List must not contain null items.", name);
        return copy;
    }
}
