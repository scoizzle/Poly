using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Introspection;

namespace Poly.Interpretation.Analysis.Semantics;

/// <summary>The closed classification of one failure path.</summary>
public enum FailurePathKind {
    SwallowedFailure,
    ExceptionOriginLost,
    UnobservedTask,
    AsyncVoid,
    TransactionInHandler,
    BoundaryReachability,
    NullNotInSubquery,
    NullNotInList,
    NullableColumnComparison,
    NullLiteralComparison,
    NullableVariableComparison,
}

/// <summary>How a failure handler completes.</summary>
public enum FailureHandlerOutcome {
    ReturnsNormally,
    ReturnsValue,
    ReRaises,
    ThrowsReplacement,
    Unknown,
}

/// <summary>What happens to a failure at a site.</summary>
public enum FailurePropagation {
    Escapes,
    Swallowed,
    Replaced,
    Unobserved,
    Unknown,
}

/// <summary>The severity a failure-path finding is reported at.</summary>
public enum FailurePathSeverity {
    Information,
    Warning,
    Hint,
}

/// <summary>What is known about a failure-path finding.</summary>
[Flags]
public enum FailurePathTraits {
    None = 0,
    UnsoundRegion = 1,
    Interprocedural = 2,
    Boundary = 4,
    Conditional = 8,
}

/// <summary>Why a candidate failure path is not a finding.</summary>
public enum FailurePathClearance {
    None,
    ProvenRaises,
    UnknownCallee,
}

/// <summary>The closed classification of a called member for failure paths.</summary>
public enum FailureCallKind {
    None,
    Returns,
    AlwaysRaises,
    Unknown,
}

/// <summary>What text a recognized cross-boundary sink sends to an external provider.</summary>
public enum BoundarySinkKind {
    None,
    DbCommandText,
    StoredProcedureName,
    OracleCommandConstructor,
    DapperSql,
    EntityFrameworkSql,
}

/// <summary>How a boundary candidate's command text is understood.</summary>
public enum BoundaryCommandKind {
    SqlText,
    ProcedureName,
    Dynamic,
}

/// <summary>How the nearest enclosing failure handler handles a failure at a boundary sink.</summary>
public enum BoundaryCatchContext {
    None,
    Swallows,
    Rethrows,
    ThrowsReplacement,
    Unknown,
}

/// <summary>What evidence connects a consumer boundary site to a provider callable.</summary>
public enum BoundaryEvidence {
    None,
    Inferred,
    DeclaredMap,
}

/// <summary>The transaction action a resolved member performs.</summary>
public enum FailureTransactionAction {
    None,
    Commit,
    Rollback,
    RollbackToSavepoint,
    Savepoint,
}

/// <summary>The closed task-like shape of a type.</summary>
public enum FailureTaskKind {
    None,
    Task,
    TaskOfT,
    ValueTask,
    ValueTaskOfT,
}

/// <summary>A transaction action performed on a failure path.</summary>
public sealed record FailureTransaction(FailureTransactionAction Action, string? Savepoint = null) {
    public FailureTransactionAction Action { get; } = Action is not FailureTransactionAction.None
        ? Action : throw new ArgumentException("A transaction action cannot be None.", nameof(Action));

    public string? Savepoint { get; } = Savepoint is null ? null : Required(Savepoint, nameof(Savepoint));

    private static string Required(string value, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }
}

/// <summary>The structured handler description of a failure path.</summary>
public sealed record FailureHandler(
    IReadOnlyList<string> ExceptionNames,
    bool CatchesAll,
    bool HasFilter,
    bool BodyEmpty,
    FailureHandlerOutcome Outcome) {
    public IReadOnlyList<string> ExceptionNames { get; } = CopyNames(ExceptionNames);

    public bool Equals(FailureHandler? other) =>
        other is not null
        && CatchesAll == other.CatchesAll
        && HasFilter == other.HasFilter
        && BodyEmpty == other.BodyEmpty
        && Outcome == other.Outcome
        && ExceptionNames.SequenceEqual(other.ExceptionNames, StringComparer.Ordinal);

    public override int GetHashCode() =>
        HashCode.Combine(CatchesAll, HasFilter, BodyEmpty, Outcome, ExceptionNames.Count);

    private static IReadOnlyList<string> CopyNames(IReadOnlyList<string> names) {
        ArgumentNullException.ThrowIfNull(names);
        var copy = new string[names.Count];
        for (var i = 0; i < names.Count; i++) {
            var name = names[i];
            ArgumentException.ThrowIfNullOrWhiteSpace(name, nameof(ExceptionNames));
            copy[i] = name;
        }
        return copy;
    }
}

/// <summary>What a failure path crosses.</summary>
public sealed record FailureCrossing(
    bool CrossesCall,
    string? Callee = null,
    string? Boundary = null,
    string? Condition = null) {
    public string? Callee { get; } = Optional(Callee, nameof(Callee));
    public string? Boundary { get; } = Optional(Boundary, nameof(Boundary));
    public string? Condition { get; } = Optional(Condition, nameof(Condition));

    private static string? Optional(string? value, string name) {
        if (value is null)
            return null;
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }
}

/// <summary>One failure path recorded at an analysis site.</summary>
public sealed record FailurePathMetadata(
    Node Node,
    FailurePathKind Kind,
    string Site,
    string Category,
    FailurePathSeverity Severity,
    string Code,
    string Message,
    FailureHandler? Handler,
    FailurePropagation Propagation,
    FailureCrossing? Crossing,
    FailurePathTraits Traits,
    FailurePathClearance Clearance = FailurePathClearance.None,
    FailureTransaction? Transaction = null) : IAnalysisMetadata {
    public Node Node { get; } = Node ?? throw new ArgumentNullException(nameof(Node));
    public FailurePathKind Kind { get; } = Kind;
    public string Site { get; } = Required(Site, nameof(Site));
    public string Category { get; } = Required(Category, nameof(Category));
    public FailurePathSeverity Severity { get; } = Severity;
    public string Code { get; } = Required(Code, nameof(Code));
    public string Message { get; } = Required(Message, nameof(Message));
    public FailureHandler? Handler { get; } = Handler;
    public FailurePropagation Propagation { get; } = Propagation;
    public FailureCrossing? Crossing { get; } = Crossing;
    public FailurePathTraits Traits { get; } = Traits;
    public FailurePathClearance Clearance { get; } = Clearance;
    public FailureTransaction? Transaction { get; } = Transaction;
    /// <summary>The source callable that contains this site, when it is one of the package's source callables.</summary>
    public FailureCallable? Caller { get; init; }
    /// <summary>For a cleared swallowed-failure candidate, the normal-completion call conditions that cleared it.</summary>
    public IReadOnlyList<FailurePathCondition>? ClearingPaths { get; init; }

    private static string Required(string value, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }
}

/// <summary>The failure-path catalog for one analyzed tree: every candidate, and the findings among them.</summary>
public sealed record FailurePathCatalogMetadata : IAnalysisMetadata {
    public FailurePathCatalogMetadata(
        IReadOnlyList<FailurePathMetadata> candidates,
        IReadOnlyList<FailureCallableEffect>? callables = null,
        IReadOnlyList<FailurePathHelperCallSite>? helperCalls = null,
        IReadOnlyList<FailurePathMetadata>? resolvedFindings = null) {
        ArgumentNullException.ThrowIfNull(candidates);
        Candidates = [.. candidates];
        Callables = callables is null ? [] : [.. callables];
        HelperCalls = helperCalls is null ? [] : [.. helperCalls];
        Findings = resolvedFindings is not null
            ? [.. resolvedFindings]
            : [.. Candidates.Where(static candidate =>
                candidate.Clearance is FailurePathClearance.None
                && (candidate.Propagation is not FailurePropagation.Unknown
                    || IsNullTrapKind(candidate.Kind)))];
    }

    internal static bool IsNullTrapKind(FailurePathKind kind) => kind is
        FailurePathKind.NullNotInSubquery
        or FailurePathKind.NullNotInList
        or FailurePathKind.NullableColumnComparison
        or FailurePathKind.NullLiteralComparison
        or FailurePathKind.NullableVariableComparison;

    public IReadOnlyList<FailurePathMetadata> Candidates { get; }
    public IReadOnlyList<FailureCallableEffect> Callables { get; }
    public IReadOnlyList<FailurePathHelperCallSite> HelperCalls { get; }
    public IReadOnlyList<FailurePathMetadata> Findings { get; }
}

/// <summary>One neutral boundary sink candidate published by the shared failure-path pass.</summary>
public sealed record BoundaryCandidateMetadata(
    Node Node,
    string Site,
    string Member,
    BoundarySinkKind SinkKind,
    BoundaryCommandKind CommandKind,
    string? CommandText,
    int SinkArgumentCount,
    bool Awaited,
    bool Returned,
    bool DiscardedTask,
    bool AsyncVoidEnclosing,
    BoundaryCatchContext CatchContext,
    FailureHandler? Handler) : IAnalysisMetadata {
    public Node Node { get; } = Node ?? throw new ArgumentNullException(nameof(Node));
    public string Site { get; } = Required(Site, nameof(Site));
    public string Member { get; } = Required(Member, nameof(Member));
    public BoundarySinkKind SinkKind { get; } = SinkKind;
    public BoundaryCommandKind CommandKind { get; } = CommandKind;
    public string? CommandText { get; } = CommandText;
    public int SinkArgumentCount { get; } = SinkArgumentCount;
    public bool Awaited { get; } = Awaited;
    public bool Returned { get; } = Returned;
    public bool DiscardedTask { get; } = DiscardedTask;
    public bool AsyncVoidEnclosing { get; } = AsyncVoidEnclosing;
    public BoundaryCatchContext CatchContext { get; } = CatchContext;
    public FailureHandler? Handler { get; } = Handler;
    /// <summary>The consumer source callable that contains the sink, when the package has one.</summary>
    public FailureCallable? Caller { get; init; }

    private static string Required(string value, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }
}

/// <summary>The boundary candidates recorded for one analyzed tree, in traversal order.</summary>
public sealed record BoundaryCandidateCatalogMetadata(IReadOnlyList<BoundaryCandidateMetadata> Candidates) : IAnalysisMetadata {
    public IReadOnlyList<BoundaryCandidateMetadata> Candidates { get; } = Candidates ?? throw new ArgumentNullException(nameof(Candidates));
}

/// <summary>The language verdicts the shared failure-path pass asks its type system.</summary>
public interface IFailurePathRules : ITypeSystemRule {
    string Language { get; }
    bool Supports(FailurePathKind kind);
    bool IsCatchAll(ITypeDefinition? exceptionType, bool hasFilter);
    string HandlerSite(bool bodyEmpty, bool catchesAll, bool hasFilter);
    FailureCallKind ClassifyCall(ITypeMember? member);
    bool IsDynamicDispatch(ITypeMember? member);
    FailureCallable? CallableOf(ITypeMember? member);
    string? ExceptionName(ITypeDefinition? exceptionType);
    FailureTransactionAction TransactionActionOf(ITypeMember member);
    FailureTaskKind TaskLikeOf(ITypeDefinition type);
    bool IsVoid(ITypeDefinition type);
    /// <summary>The resolved sink kind of <paramref name="member"/> when the given argument carries command text, or
    /// null argument index for an assignment to a command-text property. Unrecognized members return None.</summary>
    BoundarySinkKind BoundarySinkKindOf(ITypeMember? member, int? argumentIndex);
}

/// <summary>Public queries over recorded failure-path metadata.</summary>
public static class FailurePathMetadataExtensions {
    extension(AnalyzerBuilder builder) {
        /// <summary>Records failure paths over the resolved shared tree. Register it after the binders that
        /// stamp resolved types and members.</summary>
        public AnalyzerBuilder UseFailurePathAnalysis() {
            builder.AddAnalyzer(new FailurePathAnalyzer());
            return builder;
        }
    }

    extension(INodeMetadataProvider provider) {
        /// <summary>The first failure-path metadata recorded for <paramref name="node"/> or its effective
        /// replacement, when one was recorded there.</summary>
        public FailurePathMetadata? GetFailurePathMetadata(Node node) =>
            provider.GetMetadata<FailurePathMetadata>(node)
            ?? provider.GetMetadata<FailurePathMetadata>(provider.GetEffectiveNode(node));

        /// <summary>Every failure-path finding recorded for the analyzed tree, in traversal order.</summary>
        public IReadOnlyList<FailurePathMetadata> GetFailurePaths() =>
            provider.GetModuleMetadata<FailurePathCatalogMetadata>()?.Findings ?? [];

        /// <summary>Every failure-path finding of <paramref name="kind"/> recorded for the analyzed tree.</summary>
        public IReadOnlyList<FailurePathMetadata> FindFailurePaths(FailurePathKind kind) =>
            [.. provider.GetFailurePaths().Where(path => path.Kind == kind)];

        /// <summary>Every neutral boundary sink candidate recorded for the analyzed tree, in traversal order.</summary>
        public IReadOnlyList<BoundaryCandidateMetadata> GetBoundaryCandidates() =>
            provider.GetModuleMetadata<BoundaryCandidateCatalogMetadata>()?.Candidates ?? [];
    }
}
