// C# emit path: module printing and contributed artifacts (moved out of DomainModeling).

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Diagnostics;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Runtime.Support;

namespace Poly.Extensions.CSharp;

/// <summary>The single-unit C# source, or the VM's refusal messages.</summary>
public union SingleUnitResult(GeneratedSource, EmitRefusal);

/// <summary>The one compilation unit a domain lowers and prints to.</summary>
public sealed record GeneratedSource(string Source) {
    /// <summary>The catalog the single unit was printed from, when a caller ran it through the gate.</summary>
    public ArtifactCatalog? Catalog { get; init; }
}

/// <summary>The VM analysis error messages that refused an emit.</summary>
public sealed record EmitRefusal(IReadOnlyList<string> Errors) {
    /// <summary>The catalog the refused emit produced, when one exists.</summary>
    public ArtifactCatalog? Catalog { get; init; }
}

/// <summary>The files and the catalog one Emit produced; the gate reads reports from this catalog, never from session state.</summary>
public sealed record EmitResult(
    IReadOnlyList<(string FileName, string Source)> Files,
    ArtifactCatalog Catalog,
    IReadOnlyList<string>? Refusal = null) {
    /// <summary>True when emit did not refuse the lowered module.</summary>
    public bool Succeeded => Refusal is null || Refusal.Count == 0;
}

/// <summary>C# naming rules the emission path and generated host files share.</summary>
public static class CSharpEmit {
    /// <summary>The domain's C# namespace: its name, when every dot-separated segment is an ASCII
    /// identifier that is not a C# keyword and the first is not <c>Poly</c> or <c>System</c>. Anything
    /// else fails closed: keyword and non-ASCII names are rejected until E-10 (@-escaping).</summary>
    public static string CSharpNamespace(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        var name = domain.Name;
        var segments = name.Split('.');
        foreach (var segment in segments) {
            if (!CSharpWriter.IsIdentifierSegment(segment))
                throw RefusedNamespace(name, $"segment '{segment}' is not an ASCII C# identifier");
            if (CSharpWriter.IsKeyword(segment))
                throw RefusedNamespace(name, $"segment '{segment}' is a C# keyword");
        }
        if (segments[0] is "Poly" or "System")
            throw RefusedNamespace(name, $"'{segments[0]}' is reserved for the generated runtime namespaces");
        return name;
    }

    private static InvalidOperationException RefusedNamespace(string name, string reason) =>
        new($"Domain '{name}' cannot name a C# namespace: {reason}. Keyword and non-ASCII names are rejected until E-10 escapes them.");

    /// <summary>A host file (global scope, <c>using &lt;ns&gt;;</c>) sees the global <c>Program</c>, the domain's
    /// own root namespace and every type its other usings import (an entity named <c>Task</c> is ambiguous with
    /// <c>System.Threading.Tasks.Task</c>) ahead of or beside a using-imported domain type, so a generated domain type is
    /// spelled <c>&lt;ns&gt;.&lt;name&gt;</c> there, with a keyword name escaped (<c>&lt;ns&gt;.@event</c>). Any other
    /// name stays bare: a CLR type, and a library primitive such as the temporal <c>DateTime</c>, which is no generated type.</summary>
    public static string QualifyForHost(Domain domain, string typeName) =>
        domain.Types.Any(t => t is not Poly.DomainModeling.Ontology.PrimitiveType && t.Name == typeName)
            ? CSharpNamespace(domain) + "." + (CSharpWriter.IsKeyword(typeName) ? "@" + typeName : typeName)
            : typeName;

    /// <summary>The generated type names of <paramref name="domain"/>: the non-primitive types whose
    /// emitted references resolve in the domain's own namespace ahead of a same-named BCL or runtime type.</summary>
    public static IReadOnlySet<string> DomainTypeNames(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        return domain.Types
            .Where(static type => type is not Poly.DomainModeling.Ontology.PrimitiveType)
            .Select(static type => type.Name)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static readonly Lazy<string> RuntimeSourceValue =
        new(() => BuildRuntimeSource(includeCrossDomainReadCache: true), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The one shared <c>Poly.Runtime.cs</c> source a workspace emits once.</summary>
    private static readonly Lazy<string> RuntimeSourceWithoutCacheValue =
        new(() => BuildRuntimeSource(includeCrossDomainReadCache: false), LazyThreadSafetyMode.ExecutionAndPublication);

    public static string RuntimeSource() => RuntimeSourceValue.Value;

    /// <summary>The shared runtime source, with the cross-domain read cache only when a generated adapter reads through it.</summary>
    public static string RuntimeSource(bool includeCrossDomainReadCache) =>
        includeCrossDomainReadCache ? RuntimeSourceValue.Value : RuntimeSourceWithoutCacheValue.Value;

    private static string BuildRuntimeSource(bool includeCrossDomainReadCache) {
        var unit = new CompilationUnitNode(
            ["System.Diagnostics.CodeAnalysis", "System.Threading", "System.Threading.Tasks", "Microsoft.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.Storage"],
            "Poly.Runtime", RuntimeSupport.Types, null);
        var runtime = new CSharpWriter(simplifyGenerated: true).Write(unit);
        return runtime + WorkspaceTransactionSource() + RuntimeStorageSource(includeCrossDomainReadCache)
            + (includeCrossDomainReadCache ? CrossDomainReadSource() : "") + DbContextSource()
            + PolyRuntimeTracingSource();
    }

    /// <summary>
    /// Built-in <c>System.Diagnostics.ActivitySource</c> tracing helpers for generated apps. No package
    /// dependency: a host subscribes with OpenTelemetry <c>AddSource("Poly.Generated")</c> or a standard
    /// <c>ActivityListener</c>.
    /// </summary>
    internal static string PolyRuntimeTracingSource() => """


        /// <summary>Generated-app tracing on the built-in source "Poly.Generated"; subscribe with OpenTelemetry AddSource("Poly.Generated").</summary>
        public static class PolyRuntimeTracing
        {
            public const string SourceName = "Poly.Generated";

            public static System.Diagnostics.ActivitySource Source { get; } = new(SourceName);

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            public static bool IsEnabled() => Source.HasListeners();

            public static async System.Threading.Tasks.Task<DomainResult> TraceAsync(Scope scope, System.Threading.Tasks.Task<DomainResult> task) {
                try {
                    return scope.Complete(await task.ConfigureAwait(false));
                } finally {
                    scope.Dispose();
                }
            }

            public static async System.Threading.Tasks.Task<DomainResult<T>> TraceAsync<T>(Scope scope, System.Threading.Tasks.Task<DomainResult<T>> task) {
                try {
                    return scope.Complete(await task.ConfigureAwait(false));
                } finally {
                    scope.Dispose();
                }
            }

            public static async System.Threading.Tasks.Task<DomainFailure?> TraceAsync(Scope scope, System.Threading.Tasks.Task<DomainFailure?> task) {
                try {
                    return scope.Complete(await task.ConfigureAwait(false));
                } finally {
                    scope.Dispose();
                }
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            public static Scope StartAction(string domain, string entity, string action, System.Threading.CancellationToken ct = default) =>
                Source.HasListeners() ? StartActionCore(domain, entity, action, ct) : default;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            public static Scope StartCommit(string domain, string entity, System.Threading.CancellationToken ct = default) =>
                Source.HasListeners() ? StartCommitCore(domain, entity, ct) : default;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            public static Scope StartCrossDomainCall(string domain, string entity, string action, System.Threading.CancellationToken ct = default) =>
                Source.HasListeners() ? StartCrossDomainCallCore(domain, entity, action, ct) : default;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            public static Scope StartSubscription(string domain, string entity, string subscriptionId, System.Threading.CancellationToken ct = default) =>
                Source.HasListeners() ? StartSubscriptionCore(domain, entity, subscriptionId, ct) : default;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            public static Scope StartOutboxDrain(string domain, string entity, string subscriptionId, System.Threading.CancellationToken ct = default) =>
                Source.HasListeners() ? StartOutboxDrainCore(domain, entity, subscriptionId, ct) : default;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            private static Scope StartActionCore(string domain, string entity, string action, System.Threading.CancellationToken ct) =>
                Start(domain, entity, action, $"{entity}.{action}", ct);

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            private static Scope StartCommitCore(string domain, string entity, System.Threading.CancellationToken ct) =>
                Start(domain, entity, "commit", $"commit.{entity}", ct);

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            private static Scope StartCrossDomainCallCore(string domain, string entity, string action, System.Threading.CancellationToken ct) =>
                Start(domain, entity, action, $"call.{domain}.{entity}.{action}", ct);

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            private static Scope StartSubscriptionCore(string domain, string entity, string subscriptionId, System.Threading.CancellationToken ct) =>
                Start(domain, entity, subscriptionId, $"subscription.{entity}.{subscriptionId}", ct);

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            private static Scope StartOutboxDrainCore(string domain, string entity, string subscriptionId, System.Threading.CancellationToken ct) =>
                Start(domain, entity, subscriptionId, "outbox.drain", ct);

            private static Scope Start(string domain, string entity, string action, string name, System.Threading.CancellationToken ct) {
                var activity = Source.StartActivity(name);
                if (activity is null)
                    return default;
                activity.SetTag("domain", domain);
                activity.SetTag("entity", entity);
                activity.SetTag("action", action);
                return new Scope(activity, ct);
            }

            /// <summary>One active span and its cancellation token; disposing completes an unfinished span.</summary>
            public readonly struct Scope : System.IDisposable
            {
                private readonly System.Diagnostics.Activity? _activity;
                private readonly System.Threading.CancellationToken _ct;

                public Scope(System.Diagnostics.Activity? activity, System.Threading.CancellationToken ct) {
                    _activity = activity;
                    _ct = ct;
                }

                public System.Diagnostics.Activity? Activity => _activity;

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
                public DomainResult Complete(DomainResult result) =>
                    _activity is null ? result : CompleteCore(result);

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
                public DomainResult<T> Complete<T>(DomainResult<T> result) =>
                    _activity is null ? result : CompleteCore(result);

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
                public DomainFailure? Complete(DomainFailure? failure) =>
                    _activity is null ? failure : CompleteCore(failure);

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
                public void CompleteOutcome(string? failureOutcome) {
                    if (_activity is not null)
                        CompleteOutcomeCore(failureOutcome);
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
                private DomainResult CompleteCore(DomainResult result) {
                    if (result.IsSuccess) {
                        _activity!.SetTag("outcome", "success");
                    } else {
                        var outcome = result.Error!.Kind.ToString();
                        _activity!.SetTag("outcome", outcome);
                        _activity.SetStatus(System.Diagnostics.ActivityStatusCode.Error, outcome);
                    }
                    return result;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
                private DomainResult<T> CompleteCore<T>(DomainResult<T> result) {
                    if (result.IsSuccess) {
                        _activity!.SetTag("outcome", "success");
                    } else {
                        var outcome = result.Error!.Kind.ToString();
                        _activity!.SetTag("outcome", outcome);
                        _activity.SetStatus(System.Diagnostics.ActivityStatusCode.Error, outcome);
                    }
                    return result;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
                private DomainFailure? CompleteCore(DomainFailure? failure) {
                    if (failure is null) {
                        _activity!.SetTag("outcome", "success");
                    } else {
                        var outcome = failure.Kind.ToString();
                        _activity!.SetTag("outcome", outcome);
                        _activity.SetStatus(System.Diagnostics.ActivityStatusCode.Error, outcome);
                    }
                    return failure;
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
                private void CompleteOutcomeCore(string? failureOutcome) {
                    if (failureOutcome is null) {
                        _activity!.SetTag("outcome", "success");
                    } else {
                        _activity!.SetTag("outcome", failureOutcome);
                        _activity.SetStatus(System.Diagnostics.ActivityStatusCode.Error, failureOutcome);
                    }
                }

                /// <summary>Records an unfinished span: cancellation records <c>outcome="canceled"</c>
                /// without an Error status; any other unhandled exception records <c>outcome="exception"</c>
                /// with Error status and the fixed description <c>exception</c> (no user text).</summary>
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
                public void Dispose() {
                    if (_activity is not null)
                        DisposeCore();
                }

                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
                private void DisposeCore() {
                    if (_activity!.GetTagItem("outcome") is null) {
                        if (_ct.IsCancellationRequested) {
                            _activity.SetTag("outcome", "canceled");
                        } else {
                            _activity.SetTag("outcome", "exception");
                            _activity.SetStatus(System.Diagnostics.ActivityStatusCode.Error, "exception");
                        }
                    }
                    _activity.Dispose();
                }
            }
        }
        """;

    /// <summary>The shared ambient transaction scope and provider connection matching for workspace hosts.</summary>
    internal static string WorkspaceTransactionSource() => """


            /// <summary>Ambient storage transaction shared by subscriber and direct-call cross-domain propagation.</summary>
            public sealed class WorkspaceTransactionScope : System.IDisposable
            {
                private static readonly System.Threading.AsyncLocal<System.Data.Common.DbTransaction?> Current = new();
                private readonly System.Data.Common.DbTransaction? _previous;
                private bool _disposed;

                private WorkspaceTransactionScope(System.Data.Common.DbTransaction? previous) {
                    _previous = previous;
                }

                /// <summary>The transaction enlisted by the current synchronous execution flow, or null outside one.</summary>
                public static System.Data.Common.DbTransaction? CurrentTransaction => Current.Value;

                /// <summary>Reads the ambient transaction, when one is active.</summary>
                public static bool TryGetCurrent(out System.Data.Common.DbTransaction? transaction) {
                    transaction = Current.Value;
                    return transaction is not null;
                }

                /// <summary>Enters an ambient scope for <paramref name="transaction"/>; disposing restores the previous scope.</summary>
                public static WorkspaceTransactionScope Enter(System.Data.Common.DbTransaction transaction) {
                    System.ArgumentNullException.ThrowIfNull(transaction);
                    var scope = new WorkspaceTransactionScope(Current.Value);
                    Current.Value = transaction;
                    return scope;
                }

                public void Dispose() {
                    if (_disposed)
                        return;
                    _disposed = true;
                    Current.Value = _previous;
                }
            }

            /// <summary>
            /// Ambient outbox delivery hop for one execution flow: top-level producer actions see -1
            /// and write hop 0; an outbox delivery enters the row's hop so nested boundary hooks write
            /// the next hop. Disposing restores the previous hop.
            /// </summary>
            public sealed class WorkspaceOutboxHopScope : System.IDisposable
            {
                private static readonly System.Threading.AsyncLocal<int?> Current = new();
                private readonly int? _previous;
                private bool _disposed;

                private WorkspaceOutboxHopScope(int? previous) {
                    _previous = previous;
                }

                /// <summary>The current delivery hop, or -1 outside a delivery (a top-level hook writes hop 0).</summary>
                public static int CurrentHop => Current.Value ?? -1;

                /// <summary>Enters <paramref name="hop"/> for nested boundary hooks; disposing restores the previous hop.</summary>
                public static WorkspaceOutboxHopScope Enter(int hop) {
                    var scope = new WorkspaceOutboxHopScope(Current.Value);
                    Current.Value = hop;
                    return scope;
                }

                public void Dispose() {
                    if (_disposed)
                        return;
                    _disposed = true;
                    Current.Value = _previous;
                }
            }

            /// <summary>
            /// Ambient per-group subscription guard: counts receiver occurrences per (subscriptionId, receiverKey)
            /// and coalesces duplicate deliveries of the same (subscriptionId, producerKey, version, receiverKey)
            /// fact within one synchronous subscription group.
            /// </summary>
            public sealed class WorkspaceSubscriptionGroup : System.IDisposable
            {
                private sealed class State
                {
                    public System.Collections.Generic.Dictionary<(string SubscriptionId, string ReceiverKey), int> Counts { get; } = new();
                    public System.Collections.Generic.HashSet<string> Delivered { get; } = new(System.StringComparer.Ordinal);
                }

                private static readonly System.Threading.AsyncLocal<State?> Current = new();
                private readonly State _state;
                private readonly bool _owner;
                private bool _disposed;

                private WorkspaceSubscriptionGroup(State state, bool owner) {
                    _state = state;
                    _owner = owner;
                }

                /// <summary>Enters the active subscription group, or starts a new one for this execution flow.</summary>
                public static WorkspaceSubscriptionGroup Enter() {
                    if (Current.Value is { } active)
                        return new WorkspaceSubscriptionGroup(active, false);
                    var state = new State();
                    Current.Value = state;
                    return new WorkspaceSubscriptionGroup(state, true);
                }

                /// <summary>Records one receiver occurrence; returns a Cascade failure once the cycle limit is exceeded.</summary>
                public DomainFailure? TryEnter(string subscriptionId, string receiverKey, int limit, string? elementPath = null) {
                    System.ArgumentNullException.ThrowIfNull(subscriptionId);
                    System.ArgumentNullException.ThrowIfNull(receiverKey);
                    var key = (subscriptionId, receiverKey);
                    _state.Counts.TryGetValue(key, out var count);
                    count++;
                    _state.Counts[key] = count;
                    if (count > limit)
                        return DomainFailure.Cascade(
                            $"subscription cycle limit {limit} exceeded for subscription '{subscriptionId}' on receiver '{receiverKey}'.",
                            elementPath);
                    return null;
                }

                /// <summary>Marks a delivered fact; returns false when the same fact was already delivered in this group.</summary>
                public bool TryRecordDelivery(string subscriptionId, string producerKey, long version, string receiverKey) {
                    System.ArgumentNullException.ThrowIfNull(subscriptionId);
                    System.ArgumentNullException.ThrowIfNull(producerKey);
                    System.ArgumentNullException.ThrowIfNull(receiverKey);
                    return _state.Delivered.Add(KeyCodec.Canonical(subscriptionId, producerKey, version, receiverKey));
                }

                public void Dispose() {
                    if (_disposed || !_owner)
                        return;
                    _disposed = true;
                    Current.Value = null;
                }
            }

            /// <summary>
            /// Ambient active DbContexts shared by nested subscription delivery in one execution flow.
            /// A nested same-domain subscription reuses the active producer context so it sees uncommitted
            /// changes and tracking state; disposal remains with the creator.
            /// </summary>
            public sealed class WorkspaceDbContextScope : System.IDisposable
            {
                private static readonly System.Threading.AsyncLocal<System.Collections.Generic.List<Microsoft.EntityFrameworkCore.DbContext>?> Current = new();
                private readonly System.Collections.Generic.List<Microsoft.EntityFrameworkCore.DbContext>? _previous;
                private bool _disposed;

                private WorkspaceDbContextScope(System.Collections.Generic.List<Microsoft.EntityFrameworkCore.DbContext>? previous) {
                    _previous = previous;
                }

                /// <summary>The active DbContexts in this execution flow, oldest first.</summary>
                public static System.Collections.Generic.IReadOnlyList<Microsoft.EntityFrameworkCore.DbContext> Active =>
                    Current.Value is { } active ? active : System.Array.Empty<Microsoft.EntityFrameworkCore.DbContext>();

                /// <summary>The most recently active context of type <typeparamref name="T"/>, or null.</summary>
                public static T? TryGet<T>() where T : Microsoft.EntityFrameworkCore.DbContext {
                    if (Current.Value is not { } active)
                        return null;
                    for (var index = active.Count - 1; index >= 0; index--)
                        if (active[index] is T match)
                            return match;
                    return null;
                }

                /// <summary>Adds <paramref name="db"/> to the ambient active contexts; disposing restores the previous set.</summary>
                public static WorkspaceDbContextScope Enter(Microsoft.EntityFrameworkCore.DbContext db) {
                    System.ArgumentNullException.ThrowIfNull(db);
                    var previous = Current.Value;
                    var next = previous is null
                        ? new System.Collections.Generic.List<Microsoft.EntityFrameworkCore.DbContext>()
                        : new System.Collections.Generic.List<Microsoft.EntityFrameworkCore.DbContext>(previous);
                    if (!next.Exists(candidate => System.Object.ReferenceEquals(candidate, db)))
                        next.Add(db);
                    Current.Value = next;
                    return new WorkspaceDbContextScope(previous);
                }

                public void Dispose() {
                    if (_disposed)
                        return;
                    _disposed = true;
                    Current.Value = _previous;
                }
            }

            /// <summary>Compares two ADO.NET connections by physical database target for shared-transaction enlistment.</summary>
            public static class WorkspaceTransactionDatabase
            {
                /// <summary>True when <paramref name="transaction"/> is active on the same provider database as <paramref name="current"/>.</summary>
                public static bool IsSameTarget(
                    string provider,
                    System.Data.Common.DbConnection current,
                    System.Data.Common.DbTransaction? transaction) {
                    System.ArgumentNullException.ThrowIfNull(provider);
                    System.ArgumentNullException.ThrowIfNull(current);
                    if (transaction?.Connection is not { } other)
                        return false;
                    if (System.Object.ReferenceEquals(current, other))
                        return true;
                    return provider switch {
                        "sqlite" => SameSqliteDatabase(current, other),
                        "sqlserver" => SameSqlServerDatabase(current, other),
                        _ => false,
                    };
                }

                private static bool SameSqliteDatabase(
                    System.Data.Common.DbConnection current,
                    System.Data.Common.DbConnection other) {
                    if (!IsConnectionType(current, "Microsoft.Data.Sqlite.SqliteConnection")
                        || !IsConnectionType(other, "Microsoft.Data.Sqlite.SqliteConnection"))
                        return false;
                    var left = ConnectionStringValue(current.ConnectionString, "Data Source", "DataSource", "Filename");
                    var right = ConnectionStringValue(other.ConnectionString, "Data Source", "DataSource", "Filename");
                    if (left is null || right is null)
                        return false;
                    if (IsSqliteInMemory(left) || IsSqliteInMemory(right))
                        return false;
                    try {
                        var leftPath = System.IO.Path.GetFullPath(left);
                        var rightPath = System.IO.Path.GetFullPath(right);
                        var comparison = System.OperatingSystem.IsWindows()
                            ? System.StringComparison.OrdinalIgnoreCase
                            : System.StringComparison.Ordinal;
                        return System.String.Equals(leftPath, rightPath, comparison);
                    }
                    catch (System.Exception ex) when (ex is System.ArgumentException
                        or System.NotSupportedException
                        or System.IO.PathTooLongException
                        or System.Security.SecurityException) {
                        return false;
                    }
                }

                private static bool IsSqliteInMemory(string dataSource) =>
                    System.String.Equals(dataSource, ":memory:", System.StringComparison.OrdinalIgnoreCase)
                    || dataSource.StartsWith("file:", System.StringComparison.OrdinalIgnoreCase);

                private static bool SameSqlServerDatabase(
                    System.Data.Common.DbConnection current,
                    System.Data.Common.DbConnection other) {
                    if (!IsConnectionType(current, "Microsoft.Data.SqlClient.SqlConnection")
                        || !IsConnectionType(other, "Microsoft.Data.SqlClient.SqlConnection"))
                        return false;
                    var leftServer = ConnectionStringValue(current.ConnectionString,
                        "Data Source", "Server", "Address", "Addr", "Network Address");
                    var rightServer = ConnectionStringValue(other.ConnectionString,
                        "Data Source", "Server", "Address", "Addr", "Network Address");
                    if (leftServer is null || rightServer is null)
                        return false;
                    var leftDatabase = ConnectionStringValue(current.ConnectionString,
                        "Initial Catalog", "Database", "AttachDbFilename", "Initial File Name") ?? string.Empty;
                    var rightDatabase = ConnectionStringValue(other.ConnectionString,
                        "Initial Catalog", "Database", "AttachDbFilename", "Initial File Name") ?? string.Empty;
                    return System.String.Equals(leftServer, rightServer, System.StringComparison.OrdinalIgnoreCase)
                        && System.String.Equals(leftDatabase, rightDatabase, System.StringComparison.OrdinalIgnoreCase);
                }

                private static bool IsConnectionType(System.Data.Common.DbConnection connection, string fullName) =>
                    System.String.Equals(connection.GetType().FullName, fullName, System.StringComparison.Ordinal);

                private static string? ConnectionStringValue(string? connectionString, params string[] names) {
                    if (System.String.IsNullOrWhiteSpace(connectionString))
                        return null;
                    var builder = new System.Data.Common.DbConnectionStringBuilder();
                    try {
                        builder.ConnectionString = connectionString;
                    }
                    catch (System.ArgumentException) {
                        return null;
                    }
                    foreach (var name in names) {
                        foreach (var key in builder.Keys) {
                            if (key is not string text
                                || !System.String.Equals(text, name, System.StringComparison.OrdinalIgnoreCase))
                                continue;
                            return builder[text] is string value && !System.String.IsNullOrWhiteSpace(value)
                                ? value.Trim()
                                : null;
                        }
                    }
                    return null;
                }
            }
            """;

    /// <summary>
    /// The shared EF Core DbContext base one generated runtime emits once: optimistic-concurrency
    /// version bumping around SaveChanges and change-tracker auto-detection restoration.
    /// </summary>
    internal static string DbContextSource() => """


        /// <summary>Shared EF Core DbContext base for generated domains: optimistic-concurrency version bumping around saves.</summary>
        public abstract class PolyDbContext : Microsoft.EntityFrameworkCore.DbContext
        {
            private readonly string _versionPropertyName;

            protected PolyDbContext(
                Microsoft.EntityFrameworkCore.DbContextOptions options,
                string versionPropertyName = "Version") : base(options) {
                System.ArgumentNullException.ThrowIfNull(versionPropertyName);
                _versionPropertyName = versionPropertyName;
            }

            /// <summary>The shadow concurrency property name; a domain that already uses <c>Version</c> passes its renamed token.</summary>
            protected virtual string VersionPropertyName => _versionPropertyName;

            /// <summary>
            /// False after a request dispatched a subscription hook or cross-domain handler (which can
            /// write through another context), so a minted-id collision returns the typed Unique failure
            /// instead of retrying with an id another writer already observed.
            /// </summary>
            internal bool AllowMintedIdRetry { get; private set; } = true;

            /// <summary>Stops minted-id collision retry after an external contract-event dispatch observed the id.</summary>
            public void DisableMintedIdRetry() => this.AllowMintedIdRetry = false;

            /// <summary>True when <paramref name="transaction"/> is active on this context's database target; a provider-aware generated context overrides this for same-target enlistment across connections.</summary>
            public virtual bool CanJoinSharedTransaction(System.Data.Common.DbTransaction transaction) =>
                System.Object.ReferenceEquals(Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.GetDbConnection(this.Database), transaction?.Connection);

            private bool BeforeSave() {
                var autoDetect = this.ChangeTracker.AutoDetectChangesEnabled;
                this.ChangeTracker.AutoDetectChangesEnabled = false;
                if (autoDetect) {
                    this.ChangeTracker.DetectChanges();
                }
                this.BumpVersions();
                return autoDetect;
            }

            private Microsoft.EntityFrameworkCore.Metadata.IProperty? VersionProperty(
                Microsoft.EntityFrameworkCore.Metadata.IEntityType entityType) =>
                entityType.FindProperty(this.VersionPropertyName);

            private void BumpVersions() {
                void Bump(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry) {
                    var versionProperty = this.VersionProperty(entry.Metadata);
                    if (versionProperty != null) {
                        entry.Property(versionProperty).CurrentValue =
                            (long)entry.Property(versionProperty).OriginalValue! + 1L;
                    }
                }
                System.Collections.Generic.List<Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry>? relationshipChanges = null;
                foreach (var entry in this.ChangeTracker.Entries()) {
                    if (entry.State == Microsoft.EntityFrameworkCore.EntityState.Modified) {
                        Bump(entry);
                        if (RelationshipChanged(entry)) {
                            relationshipChanges ??= new System.Collections.Generic.List<Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry>();
                            relationshipChanges.Add(entry);
                        }
                    }
                    else if ((entry.State == Microsoft.EntityFrameworkCore.EntityState.Added
                            || entry.State == Microsoft.EntityFrameworkCore.EntityState.Deleted)
                        && HasAggregateParent(entry.Metadata)) {
                        relationshipChanges ??= new System.Collections.Generic.List<Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry>();
                        relationshipChanges.Add(entry);
                    }
                }
                if (relationshipChanges is null)
                    return;
                System.Collections.Generic.Dictionary<(Microsoft.EntityFrameworkCore.Metadata.IEntityType, Microsoft.EntityFrameworkCore.Metadata.IKey), System.Collections.Generic.Dictionary<object?[], Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry>>? principals = null;
                System.Collections.Generic.List<Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry>? parents = null;
                foreach (var entry in relationshipChanges) {
                    if (entry.State == Microsoft.EntityFrameworkCore.EntityState.Modified) {
                        foreach (var foreignKey in entry.Metadata.GetForeignKeys()) {
                            if (!IsAggregateParent(foreignKey) || !ForeignKeyChanged(entry, foreignKey))
                                continue;
                            var original = this.FindPrincipal(foreignKey, KeyValues(entry, foreignKey, original: true), ref principals);
                            if (original is not null)
                                AddParent(original, ref parents);
                            var current = this.FindPrincipal(foreignKey, KeyValues(entry, foreignKey, original: false), ref principals);
                            if (current is not null)
                                AddParent(current, ref parents);
                        }
                    }
                    else {
                        foreach (var foreignKey in entry.Metadata.GetForeignKeys()) {
                            if (!IsAggregateParent(foreignKey))
                                continue;
                            var parent = this.FindPrincipal(foreignKey, KeyValues(entry, foreignKey,
                                original: entry.State == Microsoft.EntityFrameworkCore.EntityState.Deleted), ref principals);
                            if (parent is not null)
                                AddParent(parent, ref parents);
                        }
                    }
                }
                if (parents is null)
                    return;
                foreach (var root in parents) {
                    if (root.State != Microsoft.EntityFrameworkCore.EntityState.Unchanged)
                        continue;
                    var versionProperty = this.VersionProperty(root.Metadata);
                    if (versionProperty is null)
                        continue;
                    root.State = Microsoft.EntityFrameworkCore.EntityState.Modified;
                    foreach (var property in root.Properties) {
                        if (!object.ReferenceEquals(property.Metadata, versionProperty))
                            property.IsModified = false;
                    }
                    Bump(root);
                }
            }

            private static bool IsAggregateParent(Microsoft.EntityFrameworkCore.Metadata.IForeignKey foreignKey) =>
                foreignKey.FindAnnotation("Poly:AggregateParent")?.Value is true;

            private static bool HasAggregateParent(Microsoft.EntityFrameworkCore.Metadata.IEntityType entityType) {
                foreach (var foreignKey in entityType.GetForeignKeys()) {
                    if (IsAggregateParent(foreignKey))
                        return true;
                }
                return false;
            }

            private static bool RelationshipChanged(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry) {
                foreach (var foreignKey in entry.Metadata.GetForeignKeys()) {
                    if (IsAggregateParent(foreignKey) && ForeignKeyChanged(entry, foreignKey))
                        return true;
                }
                return false;
            }

            private static bool ForeignKeyChanged(
                Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry,
                Microsoft.EntityFrameworkCore.Metadata.IForeignKey foreignKey) {
                foreach (var property in foreignKey.Properties) {
                    var value = entry.Property(property);
                    if (!object.Equals(value.OriginalValue, value.CurrentValue))
                        return true;
                }
                return false;
            }

            private static object?[] KeyValues(
                Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry,
                Microsoft.EntityFrameworkCore.Metadata.IForeignKey foreignKey,
                bool original) {
                var values = new object?[foreignKey.Properties.Count];
                for (var i = 0; i < values.Length; i++) {
                    var property = entry.Property(foreignKey.Properties[i]);
                    var value = original ? property.OriginalValue : property.CurrentValue;
                    if (value is null)
                        value = original ? property.CurrentValue : property.OriginalValue;
                    values[i] = value;
                }
                return values;
            }

            private Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry? FindPrincipal(
                Microsoft.EntityFrameworkCore.Metadata.IForeignKey foreignKey,
                object?[] values,
                ref System.Collections.Generic.Dictionary<(Microsoft.EntityFrameworkCore.Metadata.IEntityType, Microsoft.EntityFrameworkCore.Metadata.IKey), System.Collections.Generic.Dictionary<object?[], Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry>>? index) {
                var any = false;
                foreach (var value in values) {
                    if (value is not null) {
                        any = true;
                        break;
                    }
                }
                if (!any)
                    return null;
                index ??= new System.Collections.Generic.Dictionary<(Microsoft.EntityFrameworkCore.Metadata.IEntityType, Microsoft.EntityFrameworkCore.Metadata.IKey), System.Collections.Generic.Dictionary<object?[], Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry>>();
                var slot = (foreignKey.PrincipalEntityType, foreignKey.PrincipalKey);
                if (!index.TryGetValue(slot, out var entries)) {
                    entries = new System.Collections.Generic.Dictionary<object?[], Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry>(KeyValuesComparer.Instance);
                    var keyProperties = foreignKey.PrincipalKey.Properties;
                    foreach (var candidate in this.ChangeTracker.Entries()) {
                        if (!object.ReferenceEquals(candidate.Metadata, foreignKey.PrincipalEntityType))
                            continue;
                        var key = new object?[keyProperties.Count];
                        for (var i = 0; i < key.Length; i++)
                            key[i] = candidate.Property(keyProperties[i]).CurrentValue;
                        entries.TryAdd(key, candidate);
                    }
                    index.Add(slot, entries);
                }
                return entries.TryGetValue(values, out var principal) ? principal : null;
            }

            private static void AddParent(
                Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry parent,
                ref System.Collections.Generic.List<Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry>? parents) {
                if (parent.State != Microsoft.EntityFrameworkCore.EntityState.Unchanged)
                    return;
                parents ??= new System.Collections.Generic.List<Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry>();
                foreach (var existing in parents) {
                    if (object.ReferenceEquals(existing.Entity, parent.Entity))
                        return;
                }
                parents.Add(parent);
            }

            private sealed class KeyValuesComparer : System.Collections.Generic.IEqualityComparer<object?[]> {
                public static readonly KeyValuesComparer Instance = new KeyValuesComparer();

                public bool Equals(object?[]? x, object?[]? y) {
                    if (object.ReferenceEquals(x, y))
                        return true;
                    if (x is null || y is null || x.Length != y.Length)
                        return false;
                    for (var i = 0; i < x.Length; i++) {
                        if (!object.Equals(x[i], y[i]))
                            return false;
                    }
                    return true;
                }

                public int GetHashCode(object?[] obj) {
                    var hash = new System.HashCode();
                    foreach (var value in obj)
                        hash.Add(value);
                    return hash.ToHashCode();
                }
            }

            public override int SaveChanges(bool acceptAllChangesOnSuccess) {
                var autoDetect = this.BeforeSave();
                try {
                    return base.SaveChanges(acceptAllChangesOnSuccess);
                }
                finally {
                    this.ChangeTracker.AutoDetectChangesEnabled = autoDetect;
                }
            }

            public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default) {
                var autoDetect = this.BeforeSave();
                try {
                    return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken).ConfigureAwait(false);
                }
                finally {
                    this.ChangeTracker.AutoDetectChangesEnabled = autoDetect;
                }
            }
        }
        """;

    /// <summary>
    /// The per-action ambient cache shared by generated direct cross-domain access adapters: repeated
    /// reads of one referenced producer entity within one action execution reuse the loaded row or
    /// policy result, and a mutating call invalidates every enclosing scope.
    /// </summary>
    internal static string CrossDomainReadSource() => """


        /// <summary>Per-action direct cross-domain read cache; a mutating call invalidates enclosing scopes.</summary>
        public sealed class CrossDomainReadScope : System.IDisposable
        {
            private static readonly System.Threading.AsyncLocal<CrossDomainReadScope?> Current = new();
            private readonly System.Collections.Generic.Dictionary<string, object?> _values = new(System.StringComparer.Ordinal);
            private readonly CrossDomainReadScope? _parent;
            private bool _disposed;

            private CrossDomainReadScope(CrossDomainReadScope? parent) {
                _parent = parent;
            }

            public static CrossDomainReadScope Begin() {
                var scope = new CrossDomainReadScope(Current.Value);
                Current.Value = scope;
                return scope;
            }

            public static bool TryGet(string key, out object? value) {
                for (var scope = Current.Value; scope is not null; scope = scope._parent) {
                    lock (scope._values) {
                        if (scope._values.TryGetValue(key, out value))
                            return true;
                    }
                }
                value = null;
                return false;
            }

            public static void Set(string key, object? value) {
                var scope = Current.Value;
                if (scope is null)
                    return;
                lock (scope._values)
                    scope._values[key] = value;
            }

            public static void Invalidate() {
                for (var scope = Current.Value; scope is not null; scope = scope._parent) {
                    lock (scope._values)
                        scope._values.Clear();
                }
            }

            public void Dispose() {
                if (_disposed)
                    return;
                _disposed = true;
                if (System.Object.ReferenceEquals(Current.Value, this))
                    Current.Value = _parent;
            }
        }

        /// <summary>Cache helpers for generated direct cross-domain access adapters.</summary>
        public static class CrossDomainReadCache
        {
            public static CrossDomainReadScope BeginScope() => CrossDomainReadScope.Begin();

            public static string CacheKey(string scope, params object?[] parts) {
                var builder = new System.Text.StringBuilder(scope);
                foreach (var part in parts) {
                    if (part is null) {
                        builder.Append("|null");
                        continue;
                    }
                    var text = System.Convert.ToString(part, System.Globalization.CultureInfo.InvariantCulture) ?? "";
                    builder.Append('|').Append(text.Length).Append(':').Append(text);
                }
                return builder.ToString();
            }

            public static bool TryGet<T>(string key, out T? value) where T : class {
                if (CrossDomainReadScope.TryGet(key, out var raw)) {
                    value = raw as T;
                    return true;
                }
                value = null;
                return false;
            }

            public static void Set(string key, object? value) => CrossDomainReadScope.Set(key, value);

            public static void Invalidate() => CrossDomainReadScope.Invalidate();
        }
        """;

    /// <summary>
    /// The shared generic EF storage helpers one generated runtime emits once: save with concurrency
    /// and unique-failure mapping, unique-message identification, and the transactional event dispatch
    /// scope. Each domain passes its own unique metadata arrays to <see cref="PolyRuntimeStorage"/>.
    /// </summary>
    internal static string RuntimeStorageSource(bool includeCrossDomainReadCache = true) {
        const string source = """


        /// <summary>Shared EF storage save, unique-failure and transaction helpers for generated domains.</summary>
        public static class PolyRuntimeStorage
        {
            private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Reflection.PropertyInfo?> IntProperties = new();

            private const int MaxMintedIdRetries = 5;

            public static System.Threading.Tasks.Task<DomainFailure?> SaveAsync(
                Microsoft.EntityFrameworkCore.DbContext db,
                string entity,
                object? key,
                System.Threading.CancellationToken ct,
                string[] uniqueColumns,
                string[] uniqueIndexes) =>
                SaveAsync(db, entity, key, ct, uniqueColumns, uniqueIndexes, System.Array.Empty<string>());

            public static async System.Threading.Tasks.Task<DomainFailure?> SaveAsync(
                Microsoft.EntityFrameworkCore.DbContext db,
                string entity,
                object? key,
                System.Threading.CancellationToken ct,
                string[] uniqueColumns,
                string[] uniqueIndexes,
                string[] mintedColumns) {
                if (IsInMemory(db)) {
                    var inMemoryFailure = await InMemoryUniqueFailureAsync(db, uniqueColumns, uniqueIndexes, ct).ConfigureAwait(false);
                    if (inMemoryFailure != null) {
                        db.ChangeTracker.Clear();
                        return inMemoryFailure;
                    }
                }
                for (var attempt = 0; ; attempt++) {
                    try {
                        await db.SaveChangesAsync(ct).ConfigureAwait(false);
                        return null;
                    }
                    catch (Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException) {
                        db.ChangeTracker.Clear();
                        return DomainFailure.Conflict($"Concurrency conflict on '{entity}' '{key}': the row changed after this request read it, so the request was not applied; retry it.");
                    }
                    catch (Microsoft.EntityFrameworkCore.DbUpdateException ex) {
                        var mintedOffset = FindMintedColumn(ex, mintedColumns);
                        if (mintedOffset >= 0 && attempt < MaxMintedIdRetries
                            && (db is not PolyDbContext retryPolicy || retryPolicy.AllowMintedIdRetry)
                            && ReassignMintedColumn(db, mintedColumns, mintedOffset))
                            continue;
                        return MapUpdateFailure(db, entity, ex, uniqueColumns, uniqueIndexes);
                    }
                    catch (System.Exception) {
                        db.ChangeTracker.Clear();
                        throw;
                    }
                }
            }

            public static DomainFailure? Save(
                Microsoft.EntityFrameworkCore.DbContext db,
                string entity,
                object? key,
                string[] uniqueColumns,
                string[] uniqueIndexes) =>
                Save(db, entity, key, uniqueColumns, uniqueIndexes, System.Array.Empty<string>());

            public static DomainFailure? Save(
                Microsoft.EntityFrameworkCore.DbContext db,
                string entity,
                object? key,
                string[] uniqueColumns,
                string[] uniqueIndexes,
                string[] mintedColumns) {
                if (IsInMemory(db)) {
                    var inMemoryFailure = InMemoryUniqueFailure(db, uniqueColumns, uniqueIndexes);
                    if (inMemoryFailure != null) {
                        db.ChangeTracker.Clear();
                        return inMemoryFailure;
                    }
                }
                for (var attempt = 0; ; attempt++) {
                    try {
                        db.SaveChanges();
                        return null;
                    }
                    catch (Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException) {
                        db.ChangeTracker.Clear();
                        return DomainFailure.Conflict($"Concurrency conflict on '{entity}' '{key}': the row changed after this request read it, so the request was not applied; retry it.");
                    }
                    catch (Microsoft.EntityFrameworkCore.DbUpdateException ex) {
                        var mintedOffset = FindMintedColumn(ex, mintedColumns);
                        if (mintedOffset >= 0 && attempt < MaxMintedIdRetries
                            && (db is not PolyDbContext retryPolicy || retryPolicy.AllowMintedIdRetry)
                            && ReassignMintedColumn(db, mintedColumns, mintedOffset))
                            continue;
                        return MapUpdateFailure(db, entity, ex, uniqueColumns, uniqueIndexes);
                    }
                    catch (System.Exception) {
                        db.ChangeTracker.Clear();
                        throw;
                    }
                }
            }

            /// <summary>Matches a unique violation to a Poly-minted column (entity, table, dbColumn, property, prefix, form).</summary>
            private static int FindMintedColumn(
                Microsoft.EntityFrameworkCore.DbUpdateException ex,
                string[] mintedColumns) {
                if (mintedColumns.Length == 0 || !IsUniqueViolation(ex))
                    return -1;
                var normalized = UniqueIdentifyingClause(NormalizeIdentifierText(ex.InnerException!.Message));
                for (var i = 0; i < mintedColumns.Length; i += 6) {
                    if (MatchesUniqueColumn(normalized, mintedColumns[i + 1], mintedColumns[i + 2], mintedColumns[i + 3]))
                        return i;
                }
                return -1;
            }

            /// <summary>
            /// Mints fresh UUID v7 values for colliding minted entities and rewrites only the minted column plus the
            /// foreign-key properties the EF model maps to it (scalar or shadow). A pending property holding an old
            /// id that is not that key or a mapped foreign key fails closed instead of guessing.
            /// </summary>
            private static bool ReassignMintedColumn(
                Microsoft.EntityFrameworkCore.DbContext db,
                string[] mintedColumns,
                int offset) {
                var entityName = mintedColumns[offset];
                var propertyName = mintedColumns[offset + 3];
                var prefix = mintedColumns[offset + 4];
                var form = mintedColumns[offset + 5];
                var principals = new System.Collections.Generic.List<(
                    Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry Entry,
                    Microsoft.EntityFrameworkCore.Metadata.IProperty Property,
                    object OldValue,
                    object NewValue)>();
                foreach (var entry in db.ChangeTracker.Entries()) {
                    if (entry.State != Microsoft.EntityFrameworkCore.EntityState.Added)
                        continue;
                    if (!string.Equals(entry.Metadata.ClrType.Name, entityName, StringComparison.Ordinal))
                        continue;
                    var property = entry.Metadata.FindProperty(propertyName);
                    if (property is null)
                        continue;
                    var oldValue = entry.Property(propertyName).CurrentValue;
                    if (oldValue is null)
                        continue;
                    var newGuid = System.Guid.CreateVersion7();
                    object newValue;
                    if (string.Equals(form, "prefixed", StringComparison.Ordinal))
                        newValue = prefix + newGuid.ToString("N");
                    else if (oldValue is System.Guid)
                        newValue = newGuid;
                    else
                        newValue = newGuid.ToString();
                    principals.Add((entry, property, oldValue, newValue));
                }
                if (principals.Count == 0)
                    return false;
                var assignments = new System.Collections.Generic.List<(
                    Microsoft.EntityFrameworkCore.ChangeTracking.PropertyEntry Property,
                    object NewValue)>();
                foreach (var entry in db.ChangeTracker.Entries()) {
                    if (entry.State == Microsoft.EntityFrameworkCore.EntityState.Deleted)
                        continue;
                    if (entry.State == Microsoft.EntityFrameworkCore.EntityState.Unchanged) {
                        foreach (var candidate in entry.Properties) {
                            var current = candidate.CurrentValue;
                            if (current is null)
                                continue;
                            foreach (var principal in principals) {
                                if (IsMintedKey(entry.Metadata, candidate.Metadata,
                                        principal.Entry.Metadata, principal.Property))
                                    continue;
                                if (ValuesEqual(current, principal.OldValue))
                                    return false;
                            }
                        }
                        continue;
                    }
                    if (entry.State != Microsoft.EntityFrameworkCore.EntityState.Added
                        && entry.State != Microsoft.EntityFrameworkCore.EntityState.Modified)
                        continue;
                    foreach (var candidate in entry.Properties) {
                        var current = candidate.CurrentValue;
                        if (current is null)
                            continue;
                        if (entry.State == Microsoft.EntityFrameworkCore.EntityState.Modified) {
                            var original = candidate.OriginalValue;
                            if (original is not null) {
                                foreach (var principal in principals) {
                                    if (IsMintedKey(entry.Metadata, candidate.Metadata,
                                            principal.Entry.Metadata, principal.Property))
                                        continue;
                                    if (ValuesEqual(original, principal.OldValue))
                                        return false;
                                }
                            }
                        }
                        var identified = false;
                        var ambiguous = false;
                        foreach (var principal in principals) {
                            if (IsMintedKey(entry.Metadata, candidate.Metadata,
                                    principal.Entry.Metadata, principal.Property)) {
                                identified = true;
                                break;
                            }
                            if (!ValuesEqual(current, principal.OldValue))
                                continue;
                            if (ForeignKeyTargets(entry.Metadata, candidate.Metadata,
                                    principal.Entry.Metadata, principal.Property)) {
                                assignments.Add((candidate, principal.NewValue));
                                identified = true;
                                break;
                            }
                            ambiguous = true;
                        }
                        if (identified)
                            continue;
                        if (ambiguous)
                            return false;
                    }
                }
                foreach (var principal in principals)
                    principal.Entry.Property(principal.Property.Name).CurrentValue = principal.NewValue;
                foreach (var assignment in assignments)
                    assignment.Property.CurrentValue = assignment.NewValue;
                db.ChangeTracker.DetectChanges();
                return true;
            }

            private static bool ValuesEqual(object? left, object? right) =>
                left is string leftText && right is string rightText
                    ? string.Equals(leftText, rightText, StringComparison.Ordinal)
                    : System.Object.Equals(left, right);

            private static bool IsMintedKey(
                Microsoft.EntityFrameworkCore.Metadata.IEntityType entryType,
                Microsoft.EntityFrameworkCore.Metadata.IProperty candidate,
                Microsoft.EntityFrameworkCore.Metadata.IEntityType principalType,
                Microsoft.EntityFrameworkCore.Metadata.IProperty principalProperty) =>
                string.Equals(entryType.Name, principalType.Name, StringComparison.Ordinal)
                && string.Equals(candidate.Name, principalProperty.Name, StringComparison.Ordinal);

            private static bool ForeignKeyTargets(
                Microsoft.EntityFrameworkCore.Metadata.IEntityType dependentType,
                Microsoft.EntityFrameworkCore.Metadata.IProperty dependentProperty,
                Microsoft.EntityFrameworkCore.Metadata.IEntityType principalType,
                Microsoft.EntityFrameworkCore.Metadata.IProperty principalProperty) {
                foreach (var foreignKey in dependentType.GetForeignKeys()) {
                    var targetsPrincipal = false;
                    for (var type = foreignKey.PrincipalEntityType; type is not null; type = type.BaseType) {
                        if (string.Equals(type.Name, principalType.Name, StringComparison.Ordinal)) {
                            targetsPrincipal = true;
                            break;
                        }
                    }
                    if (!targetsPrincipal)
                        continue;
                    var principalProperties = foreignKey.PrincipalKey.Properties;
                    var dependentProperties = foreignKey.Properties;
                    for (var i = 0; i < principalProperties.Count && i < dependentProperties.Count; i++) {
                        if (string.Equals(principalProperties[i].Name, principalProperty.Name, StringComparison.Ordinal)
                            && string.Equals(dependentProperties[i].Name, dependentProperty.Name, StringComparison.Ordinal))
                            return true;
                    }
                }
                return false;
            }

            private static bool IsInMemory(Microsoft.EntityFrameworkCore.DbContext db) =>
                string.Equals(db.Database.ProviderName, "Microsoft.EntityFrameworkCore.InMemory", System.StringComparison.Ordinal);

            private static async System.Threading.Tasks.Task<DomainFailure?> InMemoryUniqueFailureAsync(
                Microsoft.EntityFrameworkCore.DbContext db, string[] uniqueColumns, string[] uniqueIndexes,
                System.Threading.CancellationToken ct) {
                var pending = InMemoryPendingUniques(db, uniqueColumns, uniqueIndexes, out var duplicateFailure);
                if (duplicateFailure != null)
                    return duplicateFailure;
                var exists = typeof(PolyRuntimeStorage).GetMethod(nameof(InMemoryExistsAsync),
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                foreach (var candidate in pending) {
                    var task = (System.Threading.Tasks.Task<bool>)exists.MakeGenericMethod(candidate.Type.ClrType).Invoke(
                        null, [db, candidate.Properties, candidate.Values, candidate.Entity, ct])!;
                    if (await task.ConfigureAwait(false))
                        return candidate.Failure;
                }
                return null;
            }

            private static DomainFailure? InMemoryUniqueFailure(
                Microsoft.EntityFrameworkCore.DbContext db, string[] uniqueColumns, string[] uniqueIndexes) {
                var pending = InMemoryPendingUniques(db, uniqueColumns, uniqueIndexes, out var duplicateFailure);
                if (duplicateFailure != null)
                    return duplicateFailure;
                var exists = typeof(PolyRuntimeStorage).GetMethod(nameof(InMemoryExists),
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                foreach (var candidate in pending) {
                    if ((bool)exists.MakeGenericMethod(candidate.Type.ClrType).Invoke(
                        null, [db, candidate.Properties, candidate.Values, candidate.Entity])!)
                        return candidate.Failure;
                }
                return null;
            }

            private sealed record InMemoryCandidate(
                Microsoft.EntityFrameworkCore.Metadata.IEntityType Type,
                Microsoft.EntityFrameworkCore.Metadata.IProperty[] Properties,
                object?[] Values,
                object Entity,
                DomainFailure Failure);

            private static System.Collections.Generic.List<InMemoryCandidate> InMemoryPendingUniques(
                Microsoft.EntityFrameworkCore.DbContext db, string[] uniqueColumns, string[] uniqueIndexes,
                out DomainFailure? duplicateFailure) {
                duplicateFailure = null;
                var pending = new System.Collections.Generic.List<InMemoryCandidate>();
                var seen = new System.Collections.Generic.Dictionary<string, object>();
                foreach (var entry in db.ChangeTracker.Entries()) {
                    if (entry.State != Microsoft.EntityFrameworkCore.EntityState.Added
                        && entry.State != Microsoft.EntityFrameworkCore.EntityState.Modified)
                        continue;
                    var entityType = db.Model.FindEntityType(entry.Entity.GetType());
                    if (entityType is null)
                        continue;
                    foreach (var index in entityType.GetIndexes()) {
                        if (!index.IsUnique)
                            continue;
                        var indexProperties = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.OfType<Microsoft.EntityFrameworkCore.Metadata.IProperty>(index.Properties));
                        var values = new object?[indexProperties.Length];
                        var usable = true;
                        var keyBuilder = new System.Text.StringBuilder();
                        keyBuilder.Append(entityType.Name).Append('|').Append(indexProperties.Length).Append('|');
                        foreach (var property in indexProperties)
                            keyBuilder.Append(property.Name).Append('|');
                        for (var i = 0; i < indexProperties.Length; i++) {
                            var value = entry.Property(indexProperties[i].Name).CurrentValue;
                            values[i] = value;
                            if (value is null) {
                                usable = false;
                                break;
                            }
                            keyBuilder.Append(System.Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)).Append('|');
                        }
                        if (!usable)
                            continue;
                        var failure = InMemoryFailureFor(entityType, index, uniqueColumns, uniqueIndexes);
                        var identityKey = keyBuilder.ToString();
                        if (seen.TryGetValue(identityKey, out var first) && !System.Object.ReferenceEquals(first, entry.Entity)) {
                            duplicateFailure = failure;
                            return pending;
                        }
                        seen[identityKey] = entry.Entity;
                        pending.Add(new InMemoryCandidate(entityType, indexProperties, values, entry.Entity, failure));
                    }
                }
                return pending;
            }

            private static DomainFailure InMemoryFailureFor(
                Microsoft.EntityFrameworkCore.Metadata.IEntityType type,
                Microsoft.EntityFrameworkCore.Metadata.IIndex index,
                string[] uniqueColumns, string[] uniqueIndexes) {
                var clrName = type.ClrType.Name;
                var table = type.GetTableName() ?? clrName;
                bool SameEntity(string path) =>
                    string.Equals(path, clrName, System.StringComparison.Ordinal)
                    || path.StartsWith(clrName + ".", System.StringComparison.Ordinal)
                    || path.EndsWith("." + clrName, System.StringComparison.Ordinal);
                bool SameTable(string name) =>
                    string.Equals(name, table, System.StringComparison.Ordinal)
                    || string.Equals(name, clrName, System.StringComparison.Ordinal);
                var indexProperties = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.OfType<Microsoft.EntityFrameworkCore.Metadata.IProperty>(index.Properties));
                var columns = new string[indexProperties.Length];
                for (var i = 0; i < indexProperties.Length; i++) {
                    var property = indexProperties[i];
                    var storeObject = Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier.Create(property.DeclaringType, Microsoft.EntityFrameworkCore.Metadata.StoreObjectType.Table);
                    columns[i] = (storeObject is { } store ? property.GetColumnName(store) : null) ?? property.Name;
                }
                for (var i = 0; i + 4 < uniqueColumns.Length; i += 5) {
                    if (!SameEntity(uniqueColumns[i + 3]))
                        continue;
                    if (columns.Length == 1
                        && (string.Equals(uniqueColumns[i + 1], columns[0], System.StringComparison.OrdinalIgnoreCase)
                            || string.Equals(uniqueColumns[i + 2], columns[0], System.StringComparison.OrdinalIgnoreCase)))
                        return DomainFailure.Unique(uniqueColumns[i + 4], uniqueColumns[i + 3]);
                    if (columns.Length > 1
                        && string.Equals(uniqueColumns[i + 2], string.Join(", ", columns), System.StringComparison.OrdinalIgnoreCase))
                        return DomainFailure.Unique(uniqueColumns[i + 4], uniqueColumns[i + 3]);
                }
                for (var i = 0; i + 3 < uniqueIndexes.Length; i += 4) {
                    if (!SameEntity(uniqueIndexes[i + 2]) && !SameTable(uniqueIndexes[i]))
                        continue;
                    var keyColumns = uniqueIndexes[i + 1].Split(',');
                    if (keyColumns.Length != columns.Length)
                        continue;
                    var matched = true;
                    foreach (var column in columns) {
                        var found = false;
                        foreach (var keyColumn in keyColumns)
                            if (string.Equals(keyColumn, column, System.StringComparison.OrdinalIgnoreCase)) { found = true; break; }
                        if (!found) { matched = false; break; }
                    }
                    if (matched)
                        return DomainFailure.Unique(uniqueIndexes[i + 3], uniqueIndexes[i + 2]);
                }
                var names = string.Join(", ", System.Linq.Enumerable.Select(indexProperties, property => property.Name));
                var path = indexProperties.Length == 1 ? $"{type.ClrType.Name}.{indexProperties[0].Name}" : type.ClrType.Name;
                return DomainFailure.Unique(
                    $"Unique constraint violated: '{names}' value is already used on another '{type.ClrType.Name}'.",
                    path);
            }

            private static async System.Threading.Tasks.Task<bool> InMemoryExistsAsync<T>(
                Microsoft.EntityFrameworkCore.DbContext db,
                Microsoft.EntityFrameworkCore.Metadata.IProperty[] properties,
                object?[] values,
                object? exclude,
                System.Threading.CancellationToken ct) where T : class {
                var parameter = System.Linq.Expressions.Expression.Parameter(typeof(T), "row");
                System.Linq.Expressions.Expression? body = null;
                for (var i = 0; i < properties.Length; i++) {
                    var propertyCall = System.Linq.Expressions.Expression.Call(
                        typeof(Microsoft.EntityFrameworkCore.EF).GetMethod("Property", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!
                            .MakeGenericMethod(properties[i].ClrType),
                        parameter,
                        System.Linq.Expressions.Expression.Constant(properties[i].Name));
                    var equal = System.Linq.Expressions.Expression.Equal(
                        propertyCall, System.Linq.Expressions.Expression.Constant(values[i], properties[i].ClrType));
                    body = body is null ? equal : System.Linq.Expressions.Expression.AndAlso(body, equal);
                }
                var predicate = System.Linq.Expressions.Expression.Lambda<System.Func<T, bool>>(body!, parameter);
                var query = System.Linq.Queryable.Where(db.Set<T>(), predicate);
                var rows = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(query, ct).ConfigureAwait(false);
                foreach (var row in rows)
                    if (!System.Object.ReferenceEquals(row, exclude) && !InMemoryDeleted(db, row))
                        return true;
                return false;
            }

            private static bool InMemoryDeleted(Microsoft.EntityFrameworkCore.DbContext db, object? row) {
                foreach (var entry in db.ChangeTracker.Entries()) {
                    if (entry.State == Microsoft.EntityFrameworkCore.EntityState.Deleted
                        && System.Object.ReferenceEquals(entry.Entity, row))
                        return true;
                }
                return false;
            }

            private static bool InMemoryExists<T>(
                Microsoft.EntityFrameworkCore.DbContext db,
                Microsoft.EntityFrameworkCore.Metadata.IProperty[] properties,
                object?[] values,
                object? exclude) where T : class {
                var parameter = System.Linq.Expressions.Expression.Parameter(typeof(T), "row");
                System.Linq.Expressions.Expression? body = null;
                for (var i = 0; i < properties.Length; i++) {
                    var propertyCall = System.Linq.Expressions.Expression.Call(
                        typeof(Microsoft.EntityFrameworkCore.EF).GetMethod("Property", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!
                            .MakeGenericMethod(properties[i].ClrType),
                        parameter,
                        System.Linq.Expressions.Expression.Constant(properties[i].Name));
                    var equal = System.Linq.Expressions.Expression.Equal(
                        propertyCall, System.Linq.Expressions.Expression.Constant(values[i], properties[i].ClrType));
                    body = body is null ? equal : System.Linq.Expressions.Expression.AndAlso(body, equal);
                }
                var predicate = System.Linq.Expressions.Expression.Lambda<System.Func<T, bool>>(body!, parameter);
                var query = System.Linq.Queryable.Where(db.Set<T>(), predicate);
                foreach (var row in System.Linq.Enumerable.ToList(query))
                    if (!System.Object.ReferenceEquals(row, exclude) && !InMemoryDeleted(db, row))
                        return true;
                return false;
            }

            private static DomainFailure? MapUpdateFailure(
                Microsoft.EntityFrameworkCore.DbContext db,
                string entity,
                Microsoft.EntityFrameworkCore.DbUpdateException ex,
                string[] uniqueColumns,
                string[] uniqueIndexes) {
                db.ChangeTracker.Clear();
                if (uniqueColumns.Length == 0 && uniqueIndexes.Length == 0)
                    throw ex;
                var failure = UniqueFailure(ex, uniqueColumns, uniqueIndexes);
                if (failure != null)
                    return failure;
                // A composite unique violation that no metadata entry attributes (for example a
                // provider whose message names no known index) must still fail closed as Unique,
                // never crash as an unhandled update exception.
                if (uniqueIndexes.Length > 0 && IsUniqueViolation(ex))
                    return DomainFailure.Unique($"Unique constraint violated: a unique constraint on '{entity}' rejected the write.", entity);
                throw ex;
            }

            public static async System.Threading.Tasks.Task<DomainResult> RunCommitGroupTransactionAsync(
                Microsoft.EntityFrameworkCore.DbContext db,
                System.Func<System.Threading.Tasks.Task<DomainResult>> body,
                System.Threading.CancellationToken ct) =>
                await RunCommitGroupTransactionCoreAsync(db, body, ct).ConfigureAwait(false);

            public static async System.Threading.Tasks.Task<DomainResult<T>> RunCommitGroupTransactionAsync<T>(
                Microsoft.EntityFrameworkCore.DbContext db,
                System.Func<System.Threading.Tasks.Task<DomainResult<T>>> body,
                System.Threading.CancellationToken ct) =>
                await RunCommitGroupTransactionCoreAsync(db, body, ct).ConfigureAwait(false);

            public static DomainResult RunCommitGroupTransaction(
                Microsoft.EntityFrameworkCore.DbContext db,
                System.Func<DomainResult> body) =>
                RunCommitGroupTransactionCore(db, body);

            public static DomainResult<T> RunCommitGroupTransaction<T>(
                Microsoft.EntityFrameworkCore.DbContext db,
                System.Func<DomainResult<T>> body) =>
                RunCommitGroupTransactionCore(db, body);

            /// <summary>Enlists <paramref name="db"/> in the ambient workspace transaction, when one is active and joinable, before the handler's first load.</summary>
            public static void JoinAmbientTransaction(Microsoft.EntityFrameworkCore.DbContext db) {
                System.ArgumentNullException.ThrowIfNull(db);
                if (WorkspaceTransactionScope.CurrentTransaction is { } ambient)
                    _ = TryEnlistAmbientTransaction(db, ambient);
            }

            /// <summary>
            /// Saves pending changes on every active ambient DbContext inside the current transaction so a
            /// cross-domain subscriber opening a fresh context for the same database sees producer writes.
            /// </summary>
            public static async System.Threading.Tasks.Task<DomainFailure?> FlushAmbientContextsAsync(System.Threading.CancellationToken ct) {
                foreach (var context in WorkspaceDbContextScope.Active) {
                    if (!context.ChangeTracker.HasChanges())
                        continue;
                    try {
                        await context.SaveChangesAsync(ct).ConfigureAwait(false);
                    }
                    catch (Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException) {
                        context.ChangeTracker.Clear();
                        return DomainFailure.Conflict("Concurrency conflict while flushing the active workspace context before subscription dispatch; retry it.");
                    }
                    catch (Microsoft.EntityFrameworkCore.DbUpdateException ex) {
                        context.ChangeTracker.Clear();
                        return DomainFailure.Constraint("Saving the active workspace context before subscription dispatch failed: " + (ex.InnerException?.Message ?? ex.Message));
                    }
                    catch (System.Exception) {
                        context.ChangeTracker.Clear();
                        throw;
                    }
                }
                return null;
            }

            /// <summary>
            /// The atomicity guard for a direct cross-domain mutation: when a caller transaction is
            /// ambient, the producer context must join it before any write, so a later caller failure
            /// rolls back both sides. Returns a typed failure when the producer cannot join (different
            /// storage target/provider or a conflicting transaction) and never mutates first. Outside
            /// an ambient transaction the caller entry point starts and owns the shared transaction.
            /// </summary>
            public static DomainFailure? RequireAmbientTransaction(
                Microsoft.EntityFrameworkCore.DbContext db,
                string elementPath) {
                System.ArgumentNullException.ThrowIfNull(db);
                if (WorkspaceTransactionScope.CurrentTransaction is not { } ambient)
                    return null;
                if (TryEnlistAmbientTransaction(db, ambient))
                    return null;
                return DomainFailure.Constraint(
                    "Direct cross-domain mutation cannot join the caller's transaction because the producer uses a different storage target or transaction; the mutation was not applied.",
                    elementPath);
            }

            private static bool TryEnlistAmbientTransaction(
                Microsoft.EntityFrameworkCore.DbContext db,
                System.Data.Common.DbTransaction ambient) {
                if (db.Database.CurrentTransaction is { } current)
                    return System.Object.ReferenceEquals(current.GetDbTransaction(), ambient);
                if (ambient.Connection is not { } sharedConnection)
                    return false;
                var connection = Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.GetDbConnection(db.Database);
                var canJoin = db is PolyDbContext shared
                    ? shared.CanJoinSharedTransaction(ambient)
                    : System.Object.ReferenceEquals(connection, sharedConnection);
                if (!canJoin)
                    return false;
                if (!System.Object.ReferenceEquals(connection, sharedConnection))
                    db.Database.SetDbConnection(sharedConnection, false);
                db.Database.UseTransaction(ambient);
                return true;
            }

            private static void EnlistAmbientTransaction(
                Microsoft.EntityFrameworkCore.DbContext db,
                System.Data.Common.DbTransaction ambient) {
                _ = TryEnlistAmbientTransaction(db, ambient);
            }

            private static TResult RunCommitGroupTransactionCore<TResult>(
                Microsoft.EntityFrameworkCore.DbContext db,
                System.Func<TResult> body) where TResult : IDomainResult {
                CrossDomainReadCache.Invalidate();
                var ambient = WorkspaceTransactionScope.CurrentTransaction;
                if (ambient != null) {
                    EnlistAmbientTransaction(db, ambient);
                    using var contextScope = WorkspaceDbContextScope.Enter(db);
                    try { return body(); }
                    finally { CrossDomainReadCache.Invalidate(); }
                }
                var callerTransaction = db.Database.CurrentTransaction;
                if (callerTransaction != null) {
                    using (var callerScope = WorkspaceTransactionScope.Enter(callerTransaction.GetDbTransaction()))
                    using (var contextScope = WorkspaceDbContextScope.Enter(db)) {
                        try { return body(); }
                        finally { CrossDomainReadCache.Invalidate(); }
                    }
                }
                var transaction = db.Database.BeginTransaction();
                var scope = WorkspaceTransactionScope.Enter(transaction.GetDbTransaction());
                try {
                    using var contextScope = WorkspaceDbContextScope.Enter(db);
                    var result = body();
                    if (!result.IsSuccess) {
                        RollbackSharedTransaction(transaction);
                        db.ChangeTracker.Clear();
                        return result;
                    }
                    transaction.Commit();
                    return result;
                }
                catch {
                    RollbackSharedTransaction(transaction);
                    db.ChangeTracker.Clear();
                    throw;
                }
                finally {
                    CrossDomainReadCache.Invalidate();
                    scope.Dispose();
                    transaction.Dispose();
                }
            }

            private static void RollbackSharedTransaction(
                Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction) {
                try {
                    transaction.Rollback();
                }
                catch (System.Exception) {
                }
            }

            private static async System.Threading.Tasks.Task<TResult> RunCommitGroupTransactionCoreAsync<TResult>(
                Microsoft.EntityFrameworkCore.DbContext db,
                System.Func<System.Threading.Tasks.Task<TResult>> body,
                System.Threading.CancellationToken ct) where TResult : IDomainResult {
                CrossDomainReadCache.Invalidate();
                var ambient = WorkspaceTransactionScope.CurrentTransaction;
                if (ambient != null) {
                    EnlistAmbientTransaction(db, ambient);
                    using var contextScope = WorkspaceDbContextScope.Enter(db);
                    try { return await body().ConfigureAwait(false); }
                    finally { CrossDomainReadCache.Invalidate(); }
                }
                var callerTransaction = db.Database.CurrentTransaction;
                if (callerTransaction != null) {
                    using (var callerScope = WorkspaceTransactionScope.Enter(callerTransaction.GetDbTransaction()))
                    using (var contextScope = WorkspaceDbContextScope.Enter(db)) {
                        try { return await body().ConfigureAwait(false); }
                        finally { CrossDomainReadCache.Invalidate(); }
                    }
                }
                var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                var scope = WorkspaceTransactionScope.Enter(transaction.GetDbTransaction());
                try {
                    using var contextScope = WorkspaceDbContextScope.Enter(db);
                    var result = await body().ConfigureAwait(false);
                    if (!result.IsSuccess) {
                        await RollbackSharedTransactionAsync(transaction).ConfigureAwait(false);
                        db.ChangeTracker.Clear();
                        return result;
                    }
                    await transaction.CommitAsync(ct).ConfigureAwait(false);
                    return result;
                }
                catch {
                    await RollbackSharedTransactionAsync(transaction).ConfigureAwait(false);
                    db.ChangeTracker.Clear();
                    throw;
                }
                finally {
                    CrossDomainReadCache.Invalidate();
                    scope.Dispose();
                    await transaction.DisposeAsync().ConfigureAwait(false);
                }
            }

            public static async System.Threading.Tasks.Task RollbackQuietlyAsync(
                Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction) {
                System.ArgumentNullException.ThrowIfNull(transaction);
                try {
                    await transaction.RollbackAsync(System.Threading.CancellationToken.None).ConfigureAwait(false);
                }
                catch (System.Exception) {
                }
            }

            private static async System.Threading.Tasks.Task RollbackSharedTransactionAsync(
                Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction) =>
                await RollbackQuietlyAsync(transaction).ConfigureAwait(false);

            private static DomainFailure? UniqueFailure(
                Microsoft.EntityFrameworkCore.DbUpdateException ex,
                string[] uniqueColumns,
                string[] uniqueIndexes) {
                if (!IsUniqueViolation(ex))
                    return null;
                var inner = ex.InnerException!;
                var message = inner.Message;
                var normalized = UniqueIdentifyingClause(NormalizeIdentifierText(message));
                for (var i = 0; i < uniqueIndexes.Length; i += 4) {
                    if (MatchesUniqueIndex(normalized, uniqueIndexes[i], uniqueIndexes[i + 1]))
                        return DomainFailure.Unique(uniqueIndexes[i + 3], uniqueIndexes[i + 2]);
                }
                for (var i = 0; i < uniqueColumns.Length; i += 5) {
                    if (MatchesUniqueColumn(normalized, uniqueColumns[i], uniqueColumns[i + 1], uniqueColumns[i + 2]))
                        return DomainFailure.Unique(uniqueColumns[i + 4], uniqueColumns[i + 3]);
                }
                return null;
            }

            private static bool MatchesUniqueIndex(string normalized, string table, string keyColumns) {
                var columns = keyColumns.Split(',');
                var joined = string.Join("_", columns);
                bool HasName(string prefix) => ContainsIdentifier(normalized, prefix + table + "_" + joined);
                if (HasName("IX_") || HasName("UQ_") || HasName("UX_") || HasName("AK_") || HasName(""))
                    return true;
                foreach (var column in columns) {
                    if (!ContainsIdentifier(normalized, table + "." + column))
                        return false;
                }
                return keyColumns.Length > 0;
            }

            private static string UniqueIdentifyingClause(string message) {
                var clause = message;
                var cut = clause.IndexOf("duplicate key value is", System.StringComparison.OrdinalIgnoreCase);
                if (cut >= 0)
                    clause = clause.Substring(0, cut);
                cut = clause.IndexOf("DETAIL:", System.StringComparison.OrdinalIgnoreCase);
                if (cut >= 0)
                    clause = clause.Substring(0, cut);
                cut = clause.IndexOf(" for key ", System.StringComparison.OrdinalIgnoreCase);
                if (cut >= 0)
                    clause = clause.Substring(cut + 9);
                return clause;
            }

            private static bool MatchesUniqueColumn(string normalized, string table, string dbColumn, string column) {
                bool Contains(string pattern) => ContainsIdentifier(normalized, pattern);
                return Contains(table + "." + dbColumn)
                    || Contains(table + "." + column)
                    || Contains("IX_" + table + "_" + dbColumn)
                    || Contains(table + "_" + dbColumn)
                    || Contains(table + "_" + column)
                    || Contains(table + "_" + dbColumn + "_key")
                    || Contains(table + "_" + column + "_key")
                    || Contains("UQ_" + table + "_" + dbColumn)
                    || Contains("UX_" + table + "_" + dbColumn)
                    || Contains("AK_" + table + "_" + dbColumn)
                    || Contains("AK_" + table + "_" + column)
                    || Contains(table + "(" + dbColumn + ")")
                    || Contains(table + "(" + column + ")");
            }

            private static bool ContainsIdentifier(string message, string pattern) {
                var index = message.IndexOf(pattern, System.StringComparison.OrdinalIgnoreCase);
                while (index >= 0) {
                    var before = index == 0 || !IsIdentifierCharacter(message[index - 1]);
                    var afterIndex = index + pattern.Length;
                    var after = afterIndex == message.Length || !IsIdentifierCharacter(message[afterIndex]);
                    if (before && after)
                        return true;
                    index = message.IndexOf(pattern, index + 1, System.StringComparison.OrdinalIgnoreCase);
                }
                return false;
            }

            private static string NormalizeIdentifierText(string message) =>
                message.Replace("\"", "").Replace("[", "").Replace("]", "").Replace("`", "");

            private static bool IsIdentifierCharacter(char character) =>
                char.IsLetterOrDigit(character) || character == '_';

            private static bool IsUniqueViolation(Microsoft.EntityFrameworkCore.DbUpdateException ex) {
                var inner = ex.InnerException;
                if (inner == null)
                    return false;
                var type = inner.GetType();
                var name = type.Name;
                if (name == "SqliteException") {
                    var code = ReadIntProperty(inner, type, "SqliteExtendedErrorCode");
                    if (code == 2067 || code == 1555)
                        return true;
                }
                if (name == "SqlException") {
                    var number = ReadIntProperty(inner, type, "Number");
                    if (number == 2601 || number == 2627)
                        return true;
                }
                return false;
            }

            private static int? ReadIntProperty(System.Exception inner, System.Type type, string name) {
                var key = type.FullName + "|" + name;
                var stored = IntProperties.GetOrAdd(key, _ => type.GetProperty(name));
                var value = stored?.GetValue(inner);
                if (value == null)
                    return null;
                return System.Convert.ToInt32(value);
            }
        }
        """;
        return includeCrossDomainReadCache ? source : WithoutCrossDomainReadInvalidations(source);
    }

    private static string WithoutCrossDomainReadInvalidations(string source) {
        var lines = source.Split('\n');
        var kept = new List<string>(lines.Length);
        foreach (var line in lines) {
            var trimmed = line.Trim();
            if (trimmed == "CrossDomainReadCache.Invalidate();")
                continue;
            if (trimmed == "finally { CrossDomainReadCache.Invalidate(); }") {
                var tryLine = kept[^1];
                var indent = tryLine[..(tryLine.Length - tryLine.TrimStart().Length)];
                var body = tryLine.Trim()["try { ".Length..^2];
                kept[^1] = indent + body;
                continue;
            }
            kept.Add(line);
        }
        return string.Join('\n', kept);
    }
}

/// <summary>C# emission extensions on the platform-neutral session.</summary>
public static class DomainSessionEmitExtensions {
    private const string VmAnalysisReportType = "vm-analysis-report";
    private const string EmitProducer = "Emit";
    private const string EntityType = "entity";
    private const string ScaffoldingType = "scaffolding";

    private static readonly IReadOnlySet<string> EmptyAsyncSubscriptionInterfaces =
        new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Entity-module C# files from the lowered module, then each new
    /// <see cref="ContributedFile"/> from <see cref="DomainSession.Artifacts"/>. The writer consumes
    /// the <see cref="CompiledDomain"/> from <see cref="DomainSession.Compile"/>. VM analysis of the
    /// module runs once for a domain, its domain analysis, and that module reference
    /// on this session. Contributors run once per call, against that call's catalog,
    /// so a second Emit of the same compilation lists each host file once. A contributor
    /// refusal registers its refusal artifact in the catalog and this direct call returns
    /// an empty file list; the compiler reports it as a positioned <c>DSL0004</c>.
    /// </summary>
    public static IReadOnlyList<(string FileName, string Source)> Emit(
        this DomainSession session, Domain domain, CleanAnalysis analysis) {
        var result = session.EmitToCatalog(domain, analysis);
        if (result.Refusal is { Count: > 0 } refusal)
            throw new InvalidOperationException(refusal[0]);
        return result.Files;
    }

    /// <summary>
    /// The whole produce of <see cref="Emit"/> as a result: its files and the fresh catalog it
    /// built, with the VM analysis report, every printed file, each contributor's artifacts and
    /// the catalog-reference report. A refused lowered module returns no files plus its errors and
    /// the catalog holding the VM report; a contributor refusal registers its refusal artifact and
    /// returns no files. No gate reads the session's last catalog.
    /// </summary>
    public static EmitResult EmitToCatalog(
        this DomainSession session, Domain domain, CleanAnalysis analysis) =>
        EmitToCatalog(session, domain, analysis, EmptyAsyncSubscriptionInterfaces);

    /// <summary>
    /// Like <see cref="EmitToCatalog(DomainSession, Domain, CleanAnalysis)"/>, but marks the named
    /// subscription hook interfaces as async so their producer dispatches await
    /// <c>HandleAsync</c>. Workspace compilation supplies the subscription hook interfaces that
    /// run through async host adapters.
    /// </summary>
    public static EmitResult EmitToCatalog(
        this DomainSession session,
        Domain domain,
        CleanAnalysis analysis,
        IReadOnlySet<string> asyncSubscriptionInterfaces,
        IReadOnlySet<string>? neededCompositePolicyMethods = null,
        bool includeRuntimeSource = true) {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(asyncSubscriptionInterfaces);
        session.RequireCoreLoaded();
        var ns = CSharpEmit.CSharpNamespace(domain);
        var files = new List<(string FileName, string Source)>();
        var attempt = TryLowerAndPrint(session, domain, analysis);
        if (attempt.Writer is null)
            return new EmitResult([], attempt.Catalog, attempt.Errors);
        var writer = attempt.Writer;
        var catalog = attempt.Catalog;
        catalog.AsyncSubscriptionHookInterfaces = asyncSubscriptionInterfaces;
        catalog.NeededCompositePolicyMethods = neededCompositePolicyMethods;
        using (var printSpan = PolyTracing.Start("compile.print")) {
            printSpan?.SetTag("domain", domain.Name);
            // Files come in registration order: entities in domain order, then the scaffolding.
            // Snapshot first: registering a file appends to the catalog being enumerated.
            var entityTrees = catalog.Artifacts.Where(a => a.Descriptor.Id.Type == EntityType).ToList();
            printSpan?.SetTag("entity.count", entityTrees.Count);
            var accessPlan = catalog.GetOrCreateCrossDomainPlan(domain, attempt.VmAnalysis, asyncSubscriptionInterfaces);
            foreach (var tree in entityTrees) {
                var entityName = tree.Descriptor.Id.Segments[^1];
                // Host top-level statements are global Program, so an entity of that name keeps its
                // class name but lands in Program.Entity.cs: the file name is deduped against the host Program.cs.
                var printed = TypesOf(tree).Select(accessPlan.TransformType).Select(PrintType).ToList();
                AddPrintedFile(
                    catalog,
                    domain,
                    files,
                    entityName == "Program" ? "Program.Entity.cs" : $"{entityName}.cs",
                    writer.Write(Unit(ns, printed)),
                    tree);
            }
            var scaffolding = catalog.Find(ArtifactId.Create([domain.Name], ScaffoldingType))!;
            var scaffoldingTypes = TypesOf(scaffolding).Select(accessPlan.TransformType).ToList();
            // An empty types file is the nullable header alone (R-03 / O-R2(a)): no banner, no namespace.
            var scaffoldingSource = scaffoldingTypes.Count == 0
                ? writer.Write(scaffoldingTypes)
                : writer.Write(Unit(ns, scaffoldingTypes));
            AddPrintedFile(catalog, domain, files, "Poly.Types.cs", scaffoldingSource, scaffolding);
            if (includeRuntimeSource) {
                var needsEfRuntime = session.SessionExtensions.Of<PackageRequirement>().Any(static requirement =>
                        requirement.Id.Contains("EntityFrameworkCore", StringComparison.Ordinal))
                    || session.Artifacts.Any(static contributor =>
                        string.Equals(contributor.GetType().FullName, "Poly.Extensions.Product.DbContextArtifactContributor", StringComparison.Ordinal));
                var runtimeUnit = Unit("Poly.Runtime", RuntimeSupport.Types,
                    needsEfRuntime
                        ? [.. SupportUsings, "System.Threading", "System.Threading.Tasks", "Microsoft.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.Storage"]
                        : SupportUsings);
                var runtimeTree = GeneratedTree.Create(domain, "Poly.Runtime.cs", runtimeUnit, EmitProducer);
                catalog.Register(runtimeTree);
                var runtimeSource = writer.Write(runtimeUnit);
                if (needsEfRuntime) {
                    var includeCrossDomainReadCache = accessPlan.HasCacheableReads;
                    runtimeSource += CSharpEmit.WorkspaceTransactionSource()
                        + CSharpEmit.RuntimeStorageSource(includeCrossDomainReadCache)
                        + (includeCrossDomainReadCache ? CSharpEmit.CrossDomainReadSource() : "")
                        + CSharpEmit.DbContextSource()
                        + CSharpEmit.PolyRuntimeTracingSource();
                }
                files.Add(("Poly.Runtime.cs", runtimeSource));
                catalog.Register(ContributedFile.Create(
                    domain, "Poly.Runtime.cs", runtimeSource, EmitProducer, [runtimeTree.Descriptor.Id]));
            }
            printSpan?.SetTag("files", files.Count);
        }
        bool accepted;
        using var generateSpan = PolyTracing.Start("compile.generate");
        generateSpan?.SetTag("domain", domain.Name);
        generateSpan?.SetTag("contributors", session.Artifacts.Count);
        try {
            accepted = RegisterContributedArtifacts(session, domain, analysis.Result, catalog, files);
        }
        catch (OperationCanceledException ex) {
            PolyTracing.RecordException(generateSpan, ex);
            throw;
        }
        catch (Exception ex) {
            PolyTracing.RecordException(generateSpan, ex);
            return new EmitResult([], catalog, [ex.Message]);
        }
        if (!accepted)
            PolyTracing.RecordError(generateSpan, "an artifact contributor refused");
        generateSpan?.SetTag("files", files.Count);
        DomainSession.RegisterCatalogReferenceReport(catalog, domain, EmitProducer);
        return new EmitResult(accepted ? files : [], catalog);
    }

    /// <summary>
    /// The whole module as <b>one</b> compilation unit: one banner, one <c>#nullable enable</c>, the merged
    /// using set, one file-scoped namespace, then every entity and the scaffolding types in emission order.
    /// It is the single-file form of <see cref="Emit"/>'s per-entity units, for a consumer that saves the
    /// C# export as one <c>.cs</c> file (#489): a <c>using</c> after a type, or a second file-scoped
    /// namespace, is CS1529/CS8954.
    /// </summary>
    public static string EmitSingleUnit(this DomainSession session, Domain domain, CleanAnalysis analysis) {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        session.RequireCoreLoaded();
        var ns = CSharpEmit.CSharpNamespace(domain);
        var attempt = TryLowerAndPrint(session, domain, analysis);
        if (attempt.Writer is null)
            throw new InvalidOperationException(
                attempt.Errors.Count > 0 ? attempt.Errors[0] : "VM analysis reported errors.");
        using var printSpan = PolyTracing.Start("compile.print");
        printSpan?.SetTag("domain", domain.Name);
        var catalog = attempt.Catalog;
        var accessPlan = catalog.GetOrCreateCrossDomainPlan(
            domain, attempt.VmAnalysis, new HashSet<string>(StringComparer.Ordinal));
        var types = catalog.Artifacts
            .Where(static a => a.Descriptor.Id.Type is EntityType or ScaffoldingType)
            .SelectMany(TypesOf)
            .Select(accessPlan.TransformType)
            .Select(PrintType)
            .ToList();
        printSpan?.SetTag("type.count", types.Count);
        var source = attempt.Writer.WriteBlockUnit(
            [(ns, types), ("Poly.Runtime", RuntimeSupport.Types)], SupportUsings);
        printSpan?.SetTag("characters", source.Length);
        DomainSession.RegisterCatalogReferenceReport(catalog, domain, EmitProducer);
        return source;
    }

    /// <summary>
    /// <see cref="EmitSingleUnit"/> as a result: the refusal case when the VM refuses the lowered module,
    /// carrying every error message and the catalog this run built. The catalog and the VM report stay
    /// on the session's last view for inspection, as the throwing form leaves them.
    /// </summary>
    public static SingleUnitResult TryEmitSingleUnit(this DomainSession session, Domain domain, CleanAnalysis analysis) {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        session.RequireCoreLoaded();
        // A domain name that is not a C# namespace is the domain's own refusal, not the VM's: it still throws.
        var ns = CSharpEmit.CSharpNamespace(domain);
        var attempt = TryLowerAndPrint(session, domain, analysis);
        if (attempt.Writer is null)
            return new EmitRefusal(attempt.Errors) { Catalog = attempt.Catalog };
        using var printSpan = PolyTracing.Start("compile.print");
        printSpan?.SetTag("domain", domain.Name);
        var catalog = attempt.Catalog;
        var accessPlan = catalog.GetOrCreateCrossDomainPlan(
            domain, attempt.VmAnalysis, new HashSet<string>(StringComparer.Ordinal));
        var types = catalog.Artifacts
            .Where(static a => a.Descriptor.Id.Type is EntityType or ScaffoldingType)
            .SelectMany(TypesOf)
            .Select(accessPlan.TransformType)
            .Select(PrintType)
            .ToList();
        printSpan?.SetTag("type.count", types.Count);
        var source = attempt.Writer.WriteBlockUnit(
            [(ns, types), ("Poly.Runtime", RuntimeSupport.Types)], SupportUsings);
        printSpan?.SetTag("characters", source.Length);
        DomainSession.RegisterCatalogReferenceReport(catalog, domain, EmitProducer);
        return new GeneratedSource(source) { Catalog = catalog };
    }

    /// <summary>
    /// Prints the single-unit C# source from a catalog a prior <see cref="EmitToCatalog"/> produced
    /// for the same compilation. It reuses the cached lowered module and VM analysis; it does not
    /// lower, analyze the module again, run contributors, or register another reference report.
    /// </summary>
    public static SingleUnitResult PrintSingleUnit(
        this DomainSession session, Domain domain, CleanAnalysis analysis, ArtifactCatalog catalog) {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(catalog);
        if (!ReferenceEquals(catalog.Session, session))
            throw new ArgumentException("The catalog was not produced by this session.", nameof(catalog));
        var sourceElement = catalog.Find(ArtifactId.Create([domain.Name], "source-domain"))?.Payload;
        if (!ReferenceEquals(sourceElement, domain))
            throw new ArgumentException("The catalog was not produced for this domain.", nameof(catalog));
        session.RequireCoreLoaded();
        var ns = CSharpEmit.CSharpNamespace(domain);
        var compiled = session.Compile(domain, analysis);
        var errors = compiled.VmAnalysis.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.Message)
            .ToList();
        if (errors.Count > 0)
            return new EmitRefusal(errors) { Catalog = catalog };
        using var printSpan = PolyTracing.Start("compile.print");
        printSpan?.SetTag("domain", domain.Name);
        var accessPlan = catalog.GetOrCreateCrossDomainPlan(
            domain, compiled.VmAnalysis, new HashSet<string>(StringComparer.Ordinal));
        var types = catalog.Artifacts
            .Where(static a => a.Descriptor.Id.Type is EntityType or ScaffoldingType)
            .SelectMany(TypesOf)
            .Select(accessPlan.TransformType)
            .Select(PrintType)
            .ToList();
        printSpan?.SetTag("type.count", types.Count);
        var source = new CSharpWriter(compiled.VmAnalysis, MemberNameMap(domain), ns, CSharpEmit.DomainTypeNames(domain))
            .WriteBlockUnit([(ns, types), ("Poly.Runtime", RuntimeSupport.Types)], SupportUsings);
        printSpan?.SetTag("characters", source.Length);
        return new GeneratedSource(source) { Catalog = catalog };
    }

    /// <summary>A lowered-and-printed module attempt, or the VM refusal that stopped it.</summary>
    private sealed record LowerAttempt(
        CSharpWriter? Writer, ArtifactCatalog Catalog, IReadOnlyList<string> Errors, AnalysisResult VmAnalysis) {
        public bool Refused => Writer is null;
    }

    internal static TypeDefinitionNode PrintType(TypeDefinitionNode type) =>
        PruneDeadPrivateMethods(RewriteUnwiredSubscriptionHandlers(
            RewriteQuantifierHelpers(PrintTypeCore(type))));

    /// <summary>#1599: the lowered placeholder for an unwired workspace subscription handler returns success
    /// so the simulator host can dispatch the subscription itself; the printed C# replaces it with the fail-closed
    /// <c>DomainFailure.MissingHandler</c> return (the action wrapper's <c>finally</c> rolls the scope back).</summary>
    private static TypeDefinitionNode RewriteUnwiredSubscriptionHandlers(TypeDefinitionNode type) {
        if (type.Methods is not { Count: > 0 } methods)
            return type;
        const string prefix = "__UnwiredSubscriptionHandler_";
        var changed = false;
        var rewritten = new List<MethodDefinitionNode>(methods.Count);
        foreach (var method in methods) {
            if (!method.Name.StartsWith(prefix, StringComparison.Ordinal)) {
                rewritten.Add(method);
                continue;
            }
            changed = true;
            var actionName = method.Name[prefix.Length..];
            var path = $"{type.Name}.{actionName}";
            var missing = new Invoke(
                new Member(new TypeReference("Poly.Runtime.DomainFailure"), "MissingHandler"),
                new Constant($"No subscription handler is wired for {path}."),
                new Constant(path));
            var failure = new Invoke(new Member(method.ReturnType, "Failure"), missing);
            rewritten.Add(method with { Body = new Block([new Return(failure)]) });
        }
        return changed ? type with { Methods = rewritten } : type;
    }

    /// <summary>Drops the unreferenced private <c>EnsureUnique</c> fail-closed body (#524/#1591: the
    /// storage compiler rewrites every unique assign onto the port, so printing it would be dead
    /// private code, IDE0051). A domain without the storage rewrite keeps it while a call names it.</summary>
    private static TypeDefinitionNode PruneDeadPrivateMethods(TypeDefinitionNode type) {
        if (type.Methods is not { Count: > 0 } methods
            || !methods.Any(m => m.AccessModifier == Poly.Introspection.AccessModifier.Private
                && string.Equals(m.Name, "EnsureUnique", StringComparison.Ordinal)))
            return type;
        static bool NamesEnsureUnique(Node? node) {
            if (node is null) return false;
            if (node is Member { MemberName: "EnsureUnique" }) return true;
            foreach (var child in node.Children)
                if (NamesEnsureUnique(child)) return true;
            return false;
        }
        var referenced = methods.Where(m => m.Name != "EnsureUnique").Any(m => NamesEnsureUnique(m.Body))
            || (type.Constructors ?? []).Any(c => NamesEnsureUnique(c.Body))
            || (type.Properties ?? []).Any(p => NamesEnsureUnique(p.Getter?.Body) || NamesEnsureUnique(p.Setter?.Body));
        if (referenced)
            return type;
        var kept = methods.Where(m => !(m.AccessModifier == Poly.Introspection.AccessModifier.Private
            && string.Equals(m.Name, "EnsureUnique", StringComparison.Ordinal))).ToList();
        return type with { Methods = kept };
    }

    private static TypeDefinitionNode PrintTypeCore(TypeDefinitionNode type) {
        type = HoistCollectionFieldInitializers(type);
        var properties = type.Properties?.ToList();
        var fields = type.Fields?.ToList();
        var viewFields = new List<(string Field, string Backing, Node ReadOnlyType)>();
        if (properties is not null) {
            for (var index = 0; index < properties.Count; index++) {
                var property = properties[index];
                if (property.Getter?.Body is not New {
                    Type: NamedTypeReference { TypeName: "List", TypeArguments: [var elementType] },
                    Arguments: [Member { Value: ThisReference, MemberName: var backingField }]
                })
                    continue;
                var viewField = backingField + "View";
                if (fields?.Any(field => string.Equals(field.Name, viewField, StringComparison.Ordinal)) == true)
                    continue;
                var readOnlyType = new NamedTypeReference("IReadOnlyList", TypeArguments: [elementType]);
                viewFields.Add((viewField, backingField, readOnlyType));
                properties[index] = new PropertyDefinitionNode(
                    property.Name,
                    property.MemberType,
                    Getter: new PropertyGetterDefinitionNode(LazyReadOnlyView(viewField, backingField)),
                    Setter: property.Setter,
                    Initializer: property.Initializer,
                    IsStatic: property.IsStatic,
                    IsVolatile: property.IsVolatile,
                    IsReadOnly: property.IsReadOnly,
                    IsConst: property.IsConst,
                    IndexParameters: property.IndexParameters,
                    Constraints: property.Constraints,
                    AccessModifier: property.AccessModifier) {
                    Attributes = property.Attributes,
                };
            }
        }
        if (viewFields.Count > 0 && type.Constructors is not { Count: > 0 })
            return type;
        if (viewFields.Count > 0) {
            fields ??= [];
            foreach (var (field, _, readOnlyType) in viewFields)
                fields.Add(new FieldDefinitionNode(
                    field, new OptionalTypeReference(readOnlyType), AccessModifier: AccessModifier.Private));
        }
        if (viewFields.Count == 0)
            return type;
        return type with {
            Properties = properties,
            Fields = fields,
            Constructors = type.Constructors,
        };
    }

    /// <summary>
    /// Moves the repeated <c>this._items = new List&lt;T&gt;();</c> constructor prologue into the
    /// field declaration (<c>private readonly List&lt;T&gt; _items = new List&lt;T&gt;();</c>), so the
    /// EF materialization constructor and the full constructor stay free of duplicated setup.
    /// </summary>
    private static TypeDefinitionNode HoistCollectionFieldInitializers(TypeDefinitionNode type) {
        if (type.Fields is not { Count: > 0 } fields
            || type.Constructors is not { Count: > 0 } constructors)
            return type;
        var listFields = fields
            .Where(field => field.IsReadOnly
                && field.DefaultValue is null
                && field.FieldType is NamedTypeReference { TypeName: "List" or "System.Collections.Generic.List" })
            .Select(field => field.Name)
            .ToHashSet(StringComparer.Ordinal);
        if (listFields.Count == 0)
            return type;
        var initialized = new HashSet<string>(StringComparer.Ordinal);
        var rewrittenConstructors = new List<ConstructorDefinitionNode>(constructors.Count);
        foreach (var constructor in constructors) {
            if (constructor.Body is not Block block) {
                rewrittenConstructors.Add(constructor);
                continue;
            }
            var kept = new List<Node>(block.Nodes.Count);
            foreach (var node in block.Nodes) {
                if (node is Assignment {
                    Destination: Member { Value: ThisReference, MemberName: var fieldName },
                    Value: New {
                        Type: NamedTypeReference { TypeName: "List" or "System.Collections.Generic.List" },
                        Arguments.Length: 0
                    }
                }
                    && listFields.Contains(fieldName)) {
                    initialized.Add(fieldName);
                    continue;
                }
                kept.Add(node);
            }
            if (kept.Count == block.Nodes.Count) {
                rewrittenConstructors.Add(constructor);
                continue;
            }
            rewrittenConstructors.Add(constructor with {
                Body = kept.Count == 0 ? null : new Block(kept, block.Variables),
            });
        }
        if (initialized.Count == 0 || rewrittenConstructors.Count == 0)
            return type;
        var updatedFields = fields
            .Select(field => initialized.Contains(field.Name)
                ? field with { DefaultValue = new New(field.FieldType) }
                : field)
            .ToList();
        return type with { Fields = updatedFields, Constructors = rewrittenConstructors };
    }

    /// <summary>
    /// Prints a lowered quantifier helper whose loop only computes a bool/count as the equivalent
    /// LINQ call (<c>.Any</c>, <c>.All</c>, <c>.Count</c>). The VM runs the lowered loop; the printed
    /// entity uses the idiomatic collection query. Only the simple single-statement shapes rewrite;
    /// a nested or statement-carrying body keeps its loop.
    /// </summary>
    private static TypeDefinitionNode RewriteQuantifierHelpers(TypeDefinitionNode type) {
        if (type.Methods is not { Count: > 0 } methods)
            return type;
        List<MethodDefinitionNode>? rewritten = null;
        for (var index = 0; index < methods.Count; index++) {
            if (!TryRewriteQuantifierHelper(methods[index], out var replacement))
                continue;
            rewritten ??= [.. methods];
            rewritten[index] = replacement;
        }
        return rewritten is null ? type : type with { Methods = rewritten };
    }

    private static bool TryRewriteQuantifierHelper(MethodDefinitionNode method, out MethodDefinitionNode replacement) {
        replacement = method;
        if (method.AccessModifier != AccessModifier.Private
            || method.IsStatic
            || method.Parameters is { Count: > 0 }
            || method.Body is not Block block
            || block.Variables.Count == 0)
            return false;
        var nodes = block.Nodes;
        if (nodes.Count is not (3 or 4))
            return false;
        if (nodes[0] is not Assignment { Destination: Variable resultVar, Value: Constant { Value: bool or long } })
            return false;
        var returnNode = nodes[^1];
        if (returnNode is not Return { Value: var returnValue })
            return false;
        ForEachLoop? loop;
        string? sawName = null;
        if (nodes.Count == 3) {
            if (nodes[1] is not ForEachLoop threeLoop
                || block.Variables.Count != 1
                || !IsVariable(returnValue, resultVar.Name))
                return false;
            loop = threeLoop;
        }
        else {
            if (nodes[1] is not Assignment { Destination: Variable sawVar, Value: Constant { Value: false } }
                || nodes[2] is not ForEachLoop fourLoop
                || block.Variables.Count != 2
                || returnValue is not Poly.AbstractSyntax.Nodes.And {
                    LeftHandValue: var left,
                    RightHandValue: var right
                }
                || !IsVariable(left, sawVar.Name)
                || !IsVariable(right, resultVar.Name))
                return false;
            loop = fourLoop;
            sawName = sawVar.Name;
        }
        if (loop.Body is not Block loopBody
            || loopBody.Variables.Count != 0
            || loop.Collection is null)
            return false;
        var name = resultVar.Name;
        var lambda = (Node predicate) => new Lambda([new Parameter(loop.LoopVariable.Name)], predicate);
        Node collection = loop.Collection;
        if (nodes.Count == 4) {
            if (nodes[0] is not Assignment { Value: Constant { Value: true } }
                || loopBody.Nodes.Count != 2
                || loopBody.Nodes[0] is not Assignment { Destination: Variable sawSet, Value: Constant { Value: true } }
                || !string.Equals(sawSet.Name, sawName, StringComparison.Ordinal)
                || loopBody.Nodes[1] is not IfStatement {
                    Condition: Poly.AbstractSyntax.Nodes.Not { Value: var allPredicate },
                    ThenBranch: Block { Variables.Count: 0, Nodes: [Assignment { Value: Constant { Value: false } }, BreakStatement] }
                } allIf
                || allIf.ElseBranch is not null)
                return false;
            var all = new Invoke(new Member(collection, "All"), lambda(allPredicate));
            var nonEmpty = new GreaterThan(new Member(collection, "Count"), new Constant(0));
            replacement = method with {
                Body = new Block([new Return(new Poly.AbstractSyntax.Nodes.And(nonEmpty, all))], [])
            };
            return true;
        }
        if (loopBody.Nodes.Count != 1 || loopBody.Nodes[0] is not IfStatement { ElseBranch: null } ifs)
            return false;
        if (TryBooleanLoopBody(ifs, name, expectedOnMatch: true, breakAfter: true, out var anyPredicate)
            && nodes[0] is Assignment { Value: Constant { Value: false } }) {
            replacement = method with {
                Body = new Block([new Return(new Invoke(new Member(collection, "Any"), lambda(anyPredicate)))], [])
            };
            return true;
        }
        if (TryBooleanLoopBody(ifs, name, expectedOnMatch: false, breakAfter: true, out var nonePredicate)
            && nodes[0] is Assignment { Value: Constant { Value: true } }) {
            replacement = method with {
                Body = new Block([new Return(new Poly.AbstractSyntax.Nodes.Not(new Invoke(new Member(collection, "Any"), lambda(nonePredicate))))], [])
            };
            return true;
        }
        if (ifs.ThenBranch is Block {
            Variables.Count: 0, Nodes: [Assignment {
                Destination: Variable countDest,
                Value: Poly.AbstractSyntax.Nodes.Add { LeftHandValue: var countLeft, RightHandValue: Constant { Value: 1L } }
            }]
        }
            && string.Equals(countDest.Name, name, StringComparison.Ordinal)
            && IsVariable(countLeft, name)
            && nodes[0] is Assignment { Value: Constant { Value: 0L } }) {
            replacement = method with {
                Body = new Block([new Return(new Invoke(new Member(collection, "Count"), lambda(ifs.Condition)))], [])
            };
            return true;
        }
        return false;
    }

    private static bool TryBooleanLoopBody(
        IfStatement ifs, string resultName, bool expectedOnMatch, bool breakAfter, out Node predicate) {
        predicate = ifs.Condition;
        if (ifs.ElseBranch is not null
            || ifs.ThenBranch is not Block { Variables.Count: 0 } body
            || body.Nodes.Count != (breakAfter ? 2 : 1))
            return false;
        if (body.Nodes[0] is not Assignment { Destination: Variable assigned } assignedNode
            || !string.Equals(assigned.Name, resultName, StringComparison.Ordinal)
            || assignedNode.Value is not Constant { Value: bool value }
            || value != expectedOnMatch)
            return false;
        return !breakAfter || body.Nodes[1] is BreakStatement { Label: null };
    }

    private static bool IsVariable(Node? node, string name) =>
        node is Variable variable && string.Equals(variable.Name, name, StringComparison.Ordinal);

    /// <summary>
    /// <c>this._xView ?? (this._xView = this._x.AsReadOnly())</c>: the cached read-only wrapper is built
    /// on first read, so an entity materialized with an untouched collection allocates no wrapper, and
    /// callers can never cast the public view to the mutable backing list.
    /// </summary>
    private static Node LazyReadOnlyView(string viewField, string backingField) {
        var field = new Member(new ThisReference(), viewField);
        return new Coalesce(field, new Assignment(
            new Member(new ThisReference(), viewField),
            new Invoke(new Member(new Member(new ThisReference(), backingField), "AsReadOnly"))));
    }

    /// <summary>Maps DSL property names to the PascalCase C# members the printed module declares, while
    /// the VM keeps the domain model's own property names for its dictionary bags and type lookup.</summary>
    public static Func<string, string> MemberNameMap(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string name) {
            var mapped = DomainTypeMapping.ToPascalCase(name);
            if (!string.Equals(mapped, name, StringComparison.Ordinal))
                map[name] = mapped;
        }
        foreach (var entity in domain.Types.OfType<Entity>())
            foreach (var property in DirectRelationshipFacts.GetProperties(domain, entity))
                Add(property.Name);
        foreach (var valueType in domain.Types.OfType<Poly.DomainModeling.Ontology.ValueType>())
            foreach (var property in valueType.Properties)
                Add(property.Name);
        foreach (var contract in domain.ImportedContracts)
            foreach (var valueType in contract.Types)
                foreach (var property in valueType.Properties)
                    Add(property.Name);
        return map.Count == 0 ? static name => name : name => map.TryGetValue(name, out var mapped) ? mapped : name;
    }

    /// <summary>
    /// The shared body of <see cref="EmitToCatalog"/> and the single-unit printers: lower to this call's
    /// own catalog, compile, register the VM analysis report, and refuse a module the VM rejects (leaving
    /// the reference report registered, as before). Returns the writer bound to that analysis and the
    /// catalog it printed from.
    /// </summary>
    private static LowerAttempt TryLowerAndPrint(
        DomainSession session, Domain domain, CleanAnalysis analysis) {
        var (module, catalog) = session.LowerToCatalog(domain, analysis);
        var compiled = session.Compile(domain, analysis);
        RegisterVmAnalysisReport(catalog, domain, module, compiled.VmAnalysis, compiled.LoweringProvenance);
        var errors = new List<string>(compiled.VmAnalysis.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.Message));
        if (errors.Count > 0) {
            // A refused Emit returns the catalog (with the VM report above) so the failure is
            // inspectable; the reference report is normally registered after printing.
            DomainSession.RegisterCatalogReferenceReport(catalog, domain, EmitProducer);
            return new LowerAttempt(null, catalog, errors, compiled.VmAnalysis);
        }
        return new LowerAttempt(
            new CSharpWriter(compiled.VmAnalysis, MemberNameMap(domain), CSharpEmit.CSharpNamespace(domain),
                CSharpEmit.DomainTypeNames(domain)), catalog, [], compiled.VmAnalysis);
    }

    /// <summary>
    /// Prints the domain's <c>Poly.Types.cs</c> scaffolding without the type declarations a
    /// workspace's <c>Contracts</c> project owns. The caller supplies the exact set of names it
    /// emits into <c>Contracts</c>; the returned source keeps every other generated value/enum/ref.
    /// </summary>
    public static string PrintScaffoldingWithout(
        this DomainSession session,
        Domain domain,
        AnalysisResult analysis,
        ArtifactCatalog catalog,
        IReadOnlySet<string> excludedTypeNames) =>
        PrintScaffoldingWithout(session, domain, analysis, catalog, excludedTypeNames, EmptyAsyncSubscriptionInterfaces);

    /// <summary>
    /// Like <see cref="PrintScaffoldingWithout(DomainSession, Domain, AnalysisResult, ArtifactCatalog, IReadOnlySet{string})"/>,
    /// preserving the async subscription hook interfaces printed for a workspace whose subscription
    /// handler runs through async host adapters.
    /// </summary>
    public static string PrintScaffoldingWithout(
        this DomainSession session,
        Domain domain,
        AnalysisResult analysis,
        ArtifactCatalog catalog,
        IReadOnlySet<string> excludedTypeNames,
        IReadOnlySet<string> asyncSubscriptionInterfaces) {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(excludedTypeNames);
        ArgumentNullException.ThrowIfNull(asyncSubscriptionInterfaces);
        session.RequireCoreLoaded();
        var ns = CSharpEmit.CSharpNamespace(domain);
        using var printSpan = PolyTracing.Start("compile.print");
        printSpan?.SetTag("domain", domain.Name);
        var scaffolding = catalog.Find(ArtifactId.Create([domain.Name], ScaffoldingType))
            ?? throw new InvalidOperationException(
                $"Domain '{domain.Name}' has no scaffolding artifact to print.");
        var includedTypes = TypesOf(scaffolding)
            .Where(type => !excludedTypeNames.Contains(type.Name))
            .ToList();
        if (includedTypes.Count == 0)
            return "#nullable enable";
        var compiled = session.Compile(domain, analysis.RequireClean());
        var accessPlan = catalog.GetOrCreateCrossDomainPlan(
            domain, compiled.VmAnalysis, asyncSubscriptionInterfaces);
        var types = includedTypes.Select(accessPlan.TransformType).ToList();
        var typeNames = CSharpEmit.DomainTypeNames(domain);
        return new CSharpWriter(compiled.VmAnalysis, MemberNameMap(domain), ns, typeNames).Write(Unit(ns, types));
    }

    /// <summary>
    /// Runs each <see cref="DomainSession.Artifacts"/> contributor once and registers what it
    /// returns. A contributed text file whose name is not already in
    /// <paramref name="files"/> is appended. The artifact is stored as returned.
    /// </summary>
    private static bool RegisterContributedArtifacts(
        DomainSession session,
        Domain domain,
        AnalysisResult analysis,
        ArtifactCatalog catalog,
        List<(string FileName, string Source)> files) {
        var seen = new HashSet<string>(files.Select(f => f.FileName), StringComparer.Ordinal);
        foreach (var contributor in session.Artifacts) {
            var contribution = contributor.Contribute(domain, analysis, catalog);
            if (contribution.Refusal is { } refusal) {
                catalog.DeclareType(ArtifactRefusal.ArtifactType, mayPointAt: []);
                var producer = contributor.GetType().Name;
                catalog.Register(new Artifact(
                    new ArtifactDescriptor(
                        ArtifactId.Create([domain.Name, producer], ArtifactRefusal.ArtifactType),
                        producer),
                    refusal));
                return false;
            }
            foreach (var artifact in contribution.Artifacts) {
                catalog.Register(artifact);
                if (artifact.Descriptor.Id.Type != ContributedFile.Type)
                    continue;
                var name = ContributedFile.FileName(artifact);
                if (!seen.Add(name))
                    continue;
                files.Add((name, ContributedFile.Text(artifact)));
            }
        }
        return true;
    }

    /// <summary>
    /// One <c>vm-analysis-report</c> per domain, from interpretation analysis of the
    /// whole lowered module. Always registered on Emit (empty when the analyzer
    /// reported nothing). Each finding is mapped through lowering provenance to its
    /// source domain element path and nearest source location; a module with no
    /// provenance (hand-built or injected) stays on the domain-root fallback.
    /// </summary>
    private static void RegisterVmAnalysisReport(
        ArtifactCatalog catalog,
        Domain domain,
        IReadOnlyList<TypeDefinitionNode> module,
        AnalysisResult analysis,
        LoweringProvenance provenance) {
        catalog.DeclareType(VmAnalysisReportType, mayPointAt: []);
        LoweringProvenance.ModuleIndex? index = null;
        DomainElementPath.Paths? paths = null;
        var findings = analysis.Diagnostics
            .Select(d => {
                if ((index ??= provenance.Index(module)).TryResolve(d.Node, out var elementPath, out var location))
                    return new AnalysisFinding(d.Code, d.Severity, d.Message, elementPath, location);
                return new AnalysisFinding(
                    d.Code,
                    d.Severity,
                    d.Message,
                    (paths ??= DomainElementPath.Index(domain)).Resolve(d.Node));
            })
            .ToArray();
        catalog.Register(new Artifact(
            new ArtifactDescriptor(ArtifactId.Create([domain.Name], VmAnalysisReportType), EmitProducer),
            Payload: new AnalysisReport(findings)));
    }

    private static void AddPrintedFile(
        ArtifactCatalog catalog,
        Domain domain,
        List<(string FileName, string Source)> files,
        string fileName,
        string source,
        Artifact tree) {
        files.Add((fileName, source));
        catalog.Register(ContributedFile.Create(domain, fileName, source, EmitProducer, [tree.Descriptor.Id]));
    }

    private static readonly string[] SupportUsings = ["System.Diagnostics.CodeAnalysis"];

    private static CompilationUnitNode Unit(
        string ns, IReadOnlyList<TypeDefinitionNode> types, IReadOnlyList<string>? usings = null) =>
        new(usings ?? [], ns, types, null);

    private static IReadOnlyList<TypeDefinitionNode> TypesOf(Artifact tree) =>
        (IReadOnlyList<TypeDefinitionNode>)tree.Payload!;
}