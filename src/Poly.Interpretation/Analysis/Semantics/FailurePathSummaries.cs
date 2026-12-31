using System.Globalization;
using System.Security.Cryptography;
using System.Text;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;

namespace Poly.Interpretation.Analysis.Semantics;

/// <summary>A source callable's stable, package-independent identity: language, qualified package/type/member and
/// parameter type spellings. Root and revision are not part of it.</summary>
public sealed record FailureCallable(string Language, string QualifiedName, IReadOnlyList<string> ParameterTypes) {
    public string Language { get; } = Required(Language, nameof(Language));
    public string QualifiedName { get; } = Required(QualifiedName, nameof(QualifiedName));
    public IReadOnlyList<string> ParameterTypes { get; } = Copy(ParameterTypes);
    public string Id { get; } = ComputeId(Language, QualifiedName, Copy(ParameterTypes));

    private static string Required(string value, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }

    private static IReadOnlyList<string> Copy(IReadOnlyList<string> values) {
        ArgumentNullException.ThrowIfNull(values);
        var copy = new string[values.Count];
        for (var i = 0; i < values.Count; i++) {
            ArgumentException.ThrowIfNullOrWhiteSpace(values[i], nameof(values));
            copy[i] = values[i];
        }
        return copy;
    }

    private static string ComputeId(string language, string qualifiedName, IReadOnlyList<string> parameters) {
        var text = new StringBuilder();
        Append(text, "language");
        Append(text, language);
        Append(text, "member");
        Append(text, qualifiedName);
        Append(text, "parameters");
        Append(text, parameters.Count.ToString(CultureInfo.InvariantCulture));
        foreach (var parameter in parameters)
            Append(text, parameter);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static void Append(StringBuilder text, string part) =>
        text.Append(CultureInfo.InvariantCulture, $"{part.Length}:{part};");
}

/// <summary>What one call must do for a path condition to hold.</summary>
public enum FailureCallableOutcome {
    ReturnsNormally,
    AlwaysRaises,
}

/// <summary>One call outcome a path condition requires.</summary>
public sealed record FailurePathConditionAtom(string CallableId, FailureCallableOutcome Outcome) {
    public string CallableId { get; } = Required(CallableId, nameof(CallableId));
    public FailureCallableOutcome Outcome { get; } = Outcome;

    private static string Required(string value, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }
}

/// <summary>A conjunction of call outcomes: all atoms must hold. The empty condition is always true.</summary>
public sealed record FailurePathCondition(IReadOnlyList<FailurePathConditionAtom> Atoms) {
    public static FailurePathCondition True { get; } = new([]);

    public IReadOnlyList<FailurePathConditionAtom> Atoms { get; } = Copy(Atoms);

    private static IReadOnlyList<FailurePathConditionAtom> Copy(IReadOnlyList<FailurePathConditionAtom> atoms) {
        ArgumentNullException.ThrowIfNull(atoms);
        var copy = new FailurePathConditionAtom[atoms.Count];
        for (var i = 0; i < atoms.Count; i++)
            copy[i] = atoms[i] ?? throw new ArgumentNullException(nameof(atoms));
        return copy;
    }
}

/// <summary>Builds path-condition sets as antichains: a condition with more required call outcomes than another
/// condition is redundant, so keeping only the minimal sets avoids exponential DNF growth on long methods while
/// preserving whether any path can be proved normal or raising.</summary>
internal static class FailurePathConditionSet {
    public static void Add(
        List<FailurePathCondition> conditions, IReadOnlyList<FailurePathConditionAtom> atoms) {
        IReadOnlyList<FailurePathConditionAtom> normalized = atoms;
        if (HasDuplicates(atoms)) {
            var unique = new List<FailurePathConditionAtom>(atoms.Count);
            foreach (var atom in atoms) {
                if (!unique.Contains(atom))
                    unique.Add(atom);
            }
            normalized = unique;
        }
        foreach (var existing in conditions) {
            if (existing.Atoms.Count <= normalized.Count && IsSubset(existing.Atoms, normalized))
                return;
        }
        for (var i = conditions.Count - 1; i >= 0; i--) {
            if (normalized.Count <= conditions[i].Atoms.Count && IsSubset(normalized, conditions[i].Atoms))
                conditions.RemoveAt(i);
        }
        conditions.Add(normalized.Count == 0
            ? FailurePathCondition.True : new FailurePathCondition(normalized));
    }

    private static bool HasDuplicates(IReadOnlyList<FailurePathConditionAtom> atoms) {
        for (var i = 0; i < atoms.Count; i++)
            for (var j = 0; j < i; j++)
                if (atoms[i] == atoms[j])
                    return true;
        return false;
    }

    private static bool IsSubset(
        IReadOnlyList<FailurePathConditionAtom> subset, IReadOnlyList<FailurePathConditionAtom> superset) {
        foreach (var atom in subset) {
            if (!superset.Contains(atom))
                return false;
        }
        return true;
    }
}

/// <summary>One source callable's local effects and call edges, published by the shared failure-path pass before
/// package-level summaries resolve recursion and cross-document edges.</summary>
public sealed record FailureCallableEffect(
    FailureCallable Callable,
    bool MissingBody,
    bool ContainsUnknown,
    IReadOnlyList<FailurePathCondition> NormalPaths,
    IReadOnlyList<FailurePathCondition> RaisePaths,
    IReadOnlyList<string> DirectExceptionNames,
    IReadOnlyList<FailureTransaction> DirectTransactions,
    IReadOnlyList<string> CallEdges) {
    public FailureCallable Callable { get; } = Callable ?? throw new ArgumentNullException(nameof(Callable));
    public bool MissingBody { get; } = MissingBody;
    public bool ContainsUnknown { get; } = ContainsUnknown;
    public IReadOnlyList<FailurePathCondition> NormalPaths { get; } = CopyConditions(NormalPaths);
    public IReadOnlyList<FailurePathCondition> RaisePaths { get; } = CopyConditions(RaisePaths);
    public IReadOnlyList<string> DirectExceptionNames { get; } = CopyNames(DirectExceptionNames);
    public IReadOnlyList<FailureTransaction> DirectTransactions { get; } = CopyTransactions(DirectTransactions);
    public IReadOnlyList<string> CallEdges { get; } = CopyNames(CallEdges);

    private static IReadOnlyList<FailurePathCondition> CopyConditions(IReadOnlyList<FailurePathCondition> conditions) {
        ArgumentNullException.ThrowIfNull(conditions);
        var copy = new FailurePathCondition[conditions.Count];
        for (var i = 0; i < conditions.Count; i++)
            copy[i] = conditions[i] ?? throw new ArgumentNullException(nameof(conditions));
        return copy;
    }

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

/// <summary>The fixed-point summary of one source callable across a package.</summary>
public sealed record FailureCallableSummary(
    FailureCallable Callable,
    bool AlwaysRaises,
    bool ReturnsNormally,
    bool Unknown,
    IReadOnlyList<string> ExceptionNames,
    IReadOnlyList<FailureTransaction> Transactions,
    IReadOnlyList<string> CallEdges) {
    public FailureCallable Callable { get; } = Callable ?? throw new ArgumentNullException(nameof(Callable));
    public bool AlwaysRaises { get; } = AlwaysRaises;
    public bool ReturnsNormally { get; } = ReturnsNormally;
    public bool Unknown { get; } = Unknown;
    public IReadOnlyList<string> ExceptionNames { get; } = CopyNames(ExceptionNames);
    public IReadOnlyList<FailureTransaction> Transactions { get; } = CopyTransactions(Transactions);
    public IReadOnlyList<string> CallEdges { get; } = CopyNames(CallEdges);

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

/// <summary>A source helper called inside a failure handler; package resolution turns the helper's transaction
/// summary into findings at this call site.</summary>
public sealed record FailurePathHelperCallSite(
    FailureCallable Caller,
    FailureCallable Callee,
    Node Node,
    FailureHandler? Handler,
    FailurePropagation Propagation) {
    public FailureCallable Caller { get; } = Caller ?? throw new ArgumentNullException(nameof(Caller));
    public FailureCallable Callee { get; } = Callee ?? throw new ArgumentNullException(nameof(Callee));
    public Node Node { get; } = Node ?? throw new ArgumentNullException(nameof(Node));
    public FailureHandler? Handler { get; } = Handler;
    public FailurePropagation Propagation { get; } = Propagation;
}

/// <summary>The package-level fixed-point resolution: final findings (local plus interprocedural) and every
/// callable summary.</summary>
public sealed record FailurePathResolution(
    IReadOnlyList<FailurePathMetadata> Findings,
    IReadOnlyList<FailureCallableSummary> Callables) {
    public IReadOnlyList<FailurePathMetadata> Findings { get; } = Findings ?? throw new ArgumentNullException(nameof(Findings));
    public IReadOnlyList<FailureCallableSummary> Callables { get; } = Callables ?? throw new ArgumentNullException(nameof(Callables));
}

/// <summary>Aggregates the shared pass's per-callable local effects across one tree or a C# package's documents and
/// resolves summaries, candidates and helper transaction findings to a fixed point.</summary>
public static class FailurePathSummarizer {
    private const string TransactionInHandlerCode = "FLP0005";
    private const string CommitInHandlerMessage =
        "Transaction control inside a failure handler commits partial work before the handler completes; move the commit outside the handler or let the failure roll back.";
    private const string RollbackInHandlerMessage =
        "Transaction control inside a failure handler rolls back inside the handler; move transaction control outside the handler.";
    private const string RollbackToSavepointInHandlerMessage =
        "Transaction control inside a failure handler rolls back to a savepoint inside the handler; move transaction control outside the handler.";
    private const string SavepointInHandlerMessage =
        "Transaction control inside a failure handler creates a savepoint inside the handler; move transaction control outside the handler.";

    public static FailurePathResolution Resolve(IReadOnlyList<FailurePathCatalogMetadata> catalogs) {
        ArgumentNullException.ThrowIfNull(catalogs);
        var effects = new Dictionary<string, FailureCallableEffect>(StringComparer.Ordinal);
        foreach (var catalog in catalogs) {
            ArgumentNullException.ThrowIfNull(catalog);
            foreach (var effect in catalog.Callables) {
                if (!effects.TryGetValue(effect.Callable.Id, out var existing))
                    effects.Add(effect.Callable.Id, effect);
                else if (existing.MissingBody && !effect.MissingBody)
                    effects[effect.Callable.Id] = effect;
            }
        }

        var summaries = Summarize(effects);
        var findings = new List<FailurePathMetadata>();
        foreach (var catalog in catalogs) {
            foreach (var candidate in catalog.Candidates) {
                if (candidate.Clearance is FailurePathClearance.None) {
                    if (candidate.Propagation != FailurePropagation.Unknown
                        || FailurePathCatalogMetadata.IsNullTrapKind(candidate.Kind))
                        findings.Add(candidate);
                    continue;
                }
                if (candidate.Kind != FailurePathKind.SwallowedFailure
                    || candidate.Clearance != FailurePathClearance.UnknownCallee
                    || candidate.ClearingPaths is not { Count: > 0 } paths)
                    continue;
                var satisfied = paths.FirstOrDefault(condition =>
                    condition.Atoms.Count > 0
                    && condition.Atoms.All(atom => IsProvedNormal(summaries, atom.CallableId)));
                if (satisfied is null)
                    continue;
                var callee = satisfied.Atoms[0].CallableId;
                findings.Add(new FailurePathMetadata(
                    candidate.Node, candidate.Kind, candidate.Site, candidate.Category, candidate.Severity,
                    candidate.Code, candidate.Message, candidate.Handler, FailurePropagation.Swallowed,
                    new FailureCrossing(true, Callee: callee),
                    candidate.Traits | FailurePathTraits.Interprocedural, FailurePathClearance.None,
                    candidate.Transaction) {
                    Caller = candidate.Caller,
                });
            }
        }

        var seenTransactions = new HashSet<(string Node, string Callee, FailureTransactionAction Action, string? Savepoint)>();
        foreach (var catalog in catalogs) {
            foreach (var call in catalog.HelperCalls) {
                if (!summaries.TryGetValue(call.Callee.Id, out var summary) || summary.Transactions.Count == 0)
                    continue;
                foreach (var transaction in summary.Transactions) {
                    if (!seenTransactions.Add((call.Node.Id.Value, call.Callee.Id, transaction.Action, transaction.Savepoint)))
                        continue;
                    var (site, severity, message) = transaction.Action switch {
                        FailureTransactionAction.Commit => ("plsql.handler.commit", FailurePathSeverity.Warning, CommitInHandlerMessage),
                        FailureTransactionAction.Rollback => ("plsql.handler.rollback", FailurePathSeverity.Hint, RollbackInHandlerMessage),
                        FailureTransactionAction.RollbackToSavepoint => ("plsql.handler.rollback-to-savepoint", FailurePathSeverity.Hint, RollbackToSavepointInHandlerMessage),
                        FailureTransactionAction.Savepoint => ("plsql.handler.savepoint", FailurePathSeverity.Hint, SavepointInHandlerMessage),
                        FailureTransactionAction.None => throw new InvalidOperationException("A transaction action cannot be None."),
                    };
                    findings.Add(new FailurePathMetadata(
                        call.Node, FailurePathKind.TransactionInHandler, site, $"{call.Callee.Language}.transaction",
                        severity, TransactionInHandlerCode, message, call.Handler, call.Propagation,
                        new FailureCrossing(true, Callee: call.Callee.Id),
                        FailurePathTraits.Interprocedural, FailurePathClearance.None, transaction) {
                        Caller = call.Caller,
                    });
                }
            }
        }

        var orderedSummaries = summaries.Values
            .OrderBy(static summary => summary.Callable.Language, StringComparer.Ordinal)
            .ThenBy(static summary => summary.Callable.QualifiedName, StringComparer.Ordinal)
            .ThenBy(static summary => string.Join("\u001f", summary.Callable.ParameterTypes), StringComparer.Ordinal)
            .ThenBy(static summary => summary.Callable.Id, StringComparer.Ordinal)
            .ToList();
        return new FailurePathResolution(findings, orderedSummaries);
    }

    private static bool IsProvedNormal(IReadOnlyDictionary<string, FailureCallableSummary> summaries, string id) =>
        summaries.TryGetValue(id, out var summary)
        && summary.ReturnsNormally && !summary.AlwaysRaises && !summary.Unknown;

    private static Dictionary<string, FailureCallableSummary> Summarize(
        IReadOnlyDictionary<string, FailureCallableEffect> effects) {
        var ids = effects.Keys.Order(StringComparer.Ordinal).ToArray();
        var normal = ids.ToDictionary(static id => id, static _ => false, StringComparer.Ordinal);
        var alwaysRaises = ids.ToDictionary(static id => id, static _ => false, StringComparer.Ordinal);
        var changed = true;
        while (changed) {
            changed = false;
            foreach (var id in ids) {
                var effect = effects[id];
                if (normal[id] || effect.MissingBody)
                    continue;
                var proved = effect.NormalPaths.Any(condition => condition.Atoms.All(atom =>
                    atom.Outcome == FailureCallableOutcome.ReturnsNormally
                    && normal.TryGetValue(atom.CallableId, out var value) && value));
                if (proved) {
                    normal[id] = true;
                    changed = true;
                }
            }
        }
        changed = true;
        while (changed) {
            changed = false;
            foreach (var id in ids) {
                var effect = effects[id];
                if (alwaysRaises[id] || normal[id] || effect.MissingBody || effect.ContainsUnknown)
                    continue;
                var proved = effect.RaisePaths.Any(condition => condition.Atoms.All(atom =>
                    atom.Outcome == FailureCallableOutcome.AlwaysRaises
                    && alwaysRaises.TryGetValue(atom.CallableId, out var value) && value));
                if (proved) {
                    alwaysRaises[id] = true;
                    changed = true;
                }
            }
        }

        var summaries = new Dictionary<string, FailureCallableSummary>(StringComparer.Ordinal);
        foreach (var id in ids) {
            var effect = effects[id];
            var exceptions = new SortedSet<string>(StringComparer.Ordinal);
            var transactions = new Dictionary<(FailureTransactionAction, string?), FailureTransaction>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Queue<string>();
            pending.Enqueue(id);
            while (pending.TryDequeue(out var next)) {
                if (!visited.Add(next) || !effects.TryGetValue(next, out var reachable))
                    continue;
                foreach (var name in reachable.DirectExceptionNames)
                    exceptions.Add(name);
                foreach (var transaction in reachable.DirectTransactions)
                    transactions.TryAdd((transaction.Action, transaction.Savepoint), transaction);
                foreach (var edge in reachable.CallEdges)
                    pending.Enqueue(edge);
            }
            var orderedTransactions = transactions.Values
                .OrderBy(static transaction => transaction.Action)
                .ThenBy(static transaction => transaction.Savepoint, StringComparer.Ordinal)
                .ToList();
            var edges = effect.CallEdges.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var raises = alwaysRaises[id] && !normal[id] && !effect.MissingBody && !effect.ContainsUnknown;
            summaries.Add(id, new FailureCallableSummary(
                effect.Callable, raises, normal[id],
                effect.MissingBody || effect.ContainsUnknown || (!normal[id] && !raises),
                [.. exceptions], orderedTransactions, edges));
        }
        return summaries;
    }
}
