using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Extensions.Ingestion;

/// <summary>One source callable's stable identity and package-wide failure summary, in any language: text and closed
/// enums only. <see cref="Id"/> is the neutral callable id and is the same value a fact's crossing names.</summary>
public sealed record CallableFact {
    public CallableFact(
        string language,
        string member,
        IReadOnlyList<string> parameterTypes,
        bool alwaysRaises,
        bool returnsNormally,
        bool unknown,
        IReadOnlyList<string> exceptionNames,
        IReadOnlyList<FailureTransaction> transactions,
        IReadOnlyList<string> callEdges) {
        var identity = new FailureCallable(language, member, parameterTypes);
        Language = identity.Language;
        Member = identity.QualifiedName;
        ParameterTypes = identity.ParameterTypes;
        Id = identity.Id;
        Signature = $"{identity.QualifiedName}({string.Join(", ", identity.ParameterTypes)})";
        AlwaysRaises = alwaysRaises;
        ReturnsNormally = returnsNormally;
        Unknown = unknown;
        ExceptionNames = CopyNames(exceptionNames);
        Transactions = CopyTransactions(transactions);
        CallEdges = CopyNames(callEdges);
    }

    public string Language { get; }
    public string Member { get; }
    public IReadOnlyList<string> ParameterTypes { get; }
    public string Id { get; }
    public string Signature { get; }
    public bool AlwaysRaises { get; }
    public bool ReturnsNormally { get; }
    public bool Unknown { get; }
    public IReadOnlyList<string> ExceptionNames { get; }
    public IReadOnlyList<FailureTransaction> Transactions { get; }
    public IReadOnlyList<string> CallEdges { get; }

    private static IReadOnlyList<string> CopyNames(IReadOnlyList<string> names) {
        ArgumentNullException.ThrowIfNull(names);
        var copy = new string[names.Count];
        for (var i = 0; i < names.Count; i++) {
            ArgumentException.ThrowIfNullOrWhiteSpace(names[i], nameof(names));
            copy[i] = names[i];
        }
        return copy;
    }

    private static IReadOnlyList<FailureTransaction> CopyTransactions(IReadOnlyList<FailureTransaction> transactions) {
        ArgumentNullException.ThrowIfNull(transactions);
        var copy = new FailureTransaction[transactions.Count];
        for (var i = 0; i < transactions.Count; i++)
            copy[i] = transactions[i] ?? throw new ArgumentNullException(nameof(transactions));
        return copy;
    }
}

/// <summary>Bridges the shared package summary to the neutral persisted callable fact.</summary>
public static class CallableFactAdapter {
    public static CallableFact From(FailureCallableSummary summary) {
        ArgumentNullException.ThrowIfNull(summary);
        return new CallableFact(
            summary.Callable.Language,
            summary.Callable.QualifiedName,
            summary.Callable.ParameterTypes,
            summary.AlwaysRaises,
            summary.ReturnsNormally,
            summary.Unknown,
            summary.ExceptionNames,
            summary.Transactions,
            summary.CallEdges);
    }
}
