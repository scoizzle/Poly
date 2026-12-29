using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// #1644: a DateTime stored by a domain assignment or create factory is normalized to its UTC
/// instant at the boundary, the same rule the comparison lowering and the EF column converter use.
/// A Local value becomes its universal instant; an Unspecified value is the UTC clock with its
/// Kind fixed; a Utc value is unchanged. The normalization lives in the module tree, so the
/// interpreter, the printed C#, and a reloaded EF row observe the same instant.
/// </summary>
internal static class DateTimeNormalization {
    internal static bool IsDateTimeType(string? typeName) => DateTimeShapeWalker.IsDateTimeType(typeName);

    internal static Node ToUtc(Node value) => DateTimeShapeWalker.ToUtc(value);

    internal static Node? NormalizeValue(Domain domain, string? typeName, Node value) =>
        DateTimeShapeWalker.NormalizeValue(domain, typeName, value);
}

/// <summary>
/// #1657: the one shape-driven walker over value types and imported contract value records. It
/// returns the member paths whose leaves are DateTime, so lowering, event payloads and Host bridges
/// normalize the same nested members and cannot drift.
/// </summary>
public static class DateTimeShapeWalker {
    /// <summary>True for the domain temporal scalar types that map to <c>DateTime</c>.</summary>
    public static bool IsDateTimeType(string? typeName) => typeName is "DateTime" or "Timestamp";

    /// <summary>The UTC normalization helper call for one value (#1644).</summary>
    public static Node ToUtc(Node value) {
        ArgumentNullException.ThrowIfNull(value);
        return new Invoke(
            new Member(new TypeReference("Poly.Runtime.DateTimeInstant"), "ToUtc"),
            value);
    }

    /// <summary>
    /// #1657: recursively normalizes every DateTime member reachable through value and contract
    /// records. Null when the shape has no DateTime leaf, so callers keep the original expression.
    /// </summary>
    public static Node? NormalizeValue(Domain domain, string? typeName, Node value) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(value);
        var paths = DateTimePaths(domain, typeName);
        return paths.Count == 0 ? null : NormalizeRecord(paths, value);
    }

    private static Node NormalizeRecord(IReadOnlyList<IReadOnlyList<string>> paths, Node target) {
        var assignments = new List<WithMemberAssignment>();
        foreach (var group in paths.GroupBy(path => path[0], StringComparer.Ordinal)) {
            var member = group.Key;
            var memberValue = new Member(target, member);
            Node assigned;
            if (group.Any(path => path.Count == 1)) {
                assigned = ToUtc(memberValue);
            }
            else {
                var tails = group.Select(path => (IReadOnlyList<string>)path.Skip(1).ToList()).ToList();
                assigned = NormalizeRecord(tails, memberValue);
            }
            assignments.Add(new WithMemberAssignment(member, assigned));
        }
        return new WithExpression(target, assignments);
    }

    /// <summary>DateTime member paths (authored member names, root first) for <paramref name="typeName"/>.</summary>
    public static IReadOnlyList<IReadOnlyList<string>> DateTimePaths(Domain domain, string? typeName) {
        ArgumentNullException.ThrowIfNull(domain);
        return DateTimePaths(ValueTypesOf(domain), typeName);
    }

    /// <summary>DateTime member paths over an explicit value-type universe (for a contract surface with no domain).</summary>
    public static IReadOnlyList<IReadOnlyList<string>> DateTimePaths(
        IEnumerable<ValueType> typeUniverse, string? typeName) {
        ArgumentNullException.ThrowIfNull(typeUniverse);
        if (string.IsNullOrEmpty(typeName))
            return [];
        var types = new Dictionary<string, ValueType>(StringComparer.Ordinal);
        foreach (var type in typeUniverse)
            types.TryAdd(type.Name, type);
        return PathsFor(typeName, types, new HashSet<string>(StringComparer.Ordinal));
    }

    private static IEnumerable<ValueType> ValueTypesOf(Domain domain) =>
        domain.Types.OfType<ValueType>()
            .Concat(domain.ImportedContracts.SelectMany(contract => contract.Types))
            .Concat(domain.ImportedContracts.SelectMany(contract =>
                contract.EntityKeys.Select(key => key.ToReferenceValueType())));

    private static IReadOnlyList<IReadOnlyList<string>> PathsFor(
        string typeName, IReadOnlyDictionary<string, ValueType> types, HashSet<string> active) {
        if (!types.TryGetValue(typeName, out var valueType))
            return [];
        if (!active.Add(typeName))
            throw new InvalidOperationException(
                $"Value type '{typeName}' contains itself, so its DateTime members cannot be normalized recursively.");
        try {
            var paths = new List<IReadOnlyList<string>>();
            foreach (var property in valueType.Properties) {
                if (IsDateTimeType(property.Type.TypeName)) {
                    paths.Add([property.Name]);
                    continue;
                }
                foreach (var nested in PathsFor(property.Type.TypeName, types, active))
                    paths.Add([property.Name, .. nested]);
            }
            return paths;
        }
        finally {
            active.Remove(typeName);
        }
    }
}
