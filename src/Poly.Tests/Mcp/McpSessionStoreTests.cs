using System.Collections.Concurrent;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;

using Poly.Mcp;
using Poly.Mcp.Sessions;

namespace Poly.Tests.Mcp;

/// <summary>
/// MCP2 store behavior: idle eviction, per-session locking, and the tool
/// exception boundary that keeps the response envelope.
/// </summary>
public class McpSessionStoreTests {
    private static McpSessionStore NewStore(TimeProvider time, TimeSpan idleTimeout) =>
        new(time, Options.Create(new McpSessionOptions { IdleTimeout = idleTimeout, SweepInterval = TimeSpan.Zero }),
            new McpSessionCatalog(ProductCatalog.Model, ProductCatalog.ImplicitIds),
            NullLogger<McpSessionStore>.Instance);

    private sealed class FakeTime(DateTimeOffset start) : TimeProvider {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    [Test]
    public async Task EvictIdle_RemovesIdleSession_KeepsTouchedSession() {
        var time = new FakeTime(new DateTimeOffset(2026, 10, 14, 12, 0, 0, TimeSpan.Zero));
        var store = NewStore(time, TimeSpan.FromHours(1));

        var (idle, _) = store.Create("Idle");
        var (touched, _) = store.Create("Touched");

        time.Advance(TimeSpan.FromMinutes(30));
        await Assert.That(store.TryGet(touched, out _)).IsTrue();

        time.Advance(TimeSpan.FromMinutes(45));
        await Assert.That(store.EvictIdle()).IsEqualTo(1);

        var remaining = store.ListSessions();
        await Assert.That(remaining).Contains(touched);
        await Assert.That(remaining).DoesNotContain(idle);
    }

    [Test]
    public async Task EvictIdle_DeletesExportFilesOfEvictedSession_KeepsTouchedSessionFiles() {
        var time = new FakeTime(new DateTimeOffset(2026, 10, 14, 12, 0, 0, TimeSpan.Zero));
        var store = NewStore(time, TimeSpan.FromHours(1));
        var (idle, _) = store.Create("Idle");
        var (touched, _) = store.Create("Touched");
        var idleFile = Path.Combine(Path.GetTempPath(), $"poly-{Guid.NewGuid():N}-idle.cs");
        var touchedFile = Path.Combine(Path.GetTempPath(), $"poly-{Guid.NewGuid():N}-touched.cs");
        await File.WriteAllTextAsync(idleFile, "idle");
        await File.WriteAllTextAsync(touchedFile, "touched");
        try {
            store.RecordExportedFile(idle, idleFile);
            store.RecordExportedFile(touched, touchedFile);

            time.Advance(TimeSpan.FromMinutes(30));
            await Assert.That(store.TryGet(touched, out _)).IsTrue();
            time.Advance(TimeSpan.FromMinutes(45));
            await Assert.That(store.EvictIdle()).IsEqualTo(1);

            await Assert.That(File.Exists(idleFile)).IsFalse();
            await Assert.That(File.Exists(touchedFile)).IsTrue();
        }
        finally {
            File.Delete(idleFile);
            File.Delete(touchedFile);
        }
    }

    [Test]
    public async Task EvictIdle_WhenTimeoutDisabled_DoesNotEvict() {
        var time = new FakeTime(new DateTimeOffset(2026, 10, 14, 12, 0, 0, TimeSpan.Zero));
        var store = NewStore(time, TimeSpan.Zero);
        var (sessionId, _) = store.Create("Kept");

        time.Advance(TimeSpan.FromDays(100));

        await Assert.That(store.EvictIdle()).IsEqualTo(0);
        await Assert.That(store.ListSessions()).Contains(sessionId);
    }

    [Test]
    public async Task Create_OverMaxSessions_EvictsLeastRecentlyUsedAndItsExportFiles() {
        var time = new FakeTime(new DateTimeOffset(2026, 10, 14, 12, 0, 0, TimeSpan.Zero));
        var store = new McpSessionStore(
            time,
            Options.Create(new McpSessionOptions { IdleTimeout = TimeSpan.FromHours(1), MaxSessions = 4, SweepInterval = TimeSpan.Zero }),
            new McpSessionCatalog(ProductCatalog.Model, ProductCatalog.ImplicitIds),
            NullLogger<McpSessionStore>.Instance);
        var ids = new List<string>();
        for (var i = 0; i < 4; i++) {
            time.Advance(TimeSpan.FromSeconds(1));
            ids.Add(store.Create($"S{i}").SessionId);
        }
        var evictedFile = Path.Combine(Path.GetTempPath(), $"poly-{Guid.NewGuid():N}-capacity.cs");
        await File.WriteAllTextAsync(evictedFile, "evicted");
        try {
            store.RecordExportedFile(ids[0], evictedFile);
            time.Advance(TimeSpan.FromSeconds(1));
            await Assert.That(store.TryGet(ids[1], out _)).IsTrue();

            time.Advance(TimeSpan.FromSeconds(1));
            var newest = store.Create("S4").SessionId;

            var remaining = store.ListSessions();
            await Assert.That(remaining.Count).IsEqualTo(4);
            await Assert.That(remaining).DoesNotContain(ids[0]);
            await Assert.That(remaining).Contains(ids[1]);
            await Assert.That(remaining).Contains(newest);
            await Assert.That(File.Exists(evictedFile)).IsFalse();
        }
        finally {
            File.Delete(evictedFile);
        }
    }

    [Test]
    public async Task TryModifyInstances_DifferentSessions_DoNotBlockEachOther() {
        var store = NewStore(TimeProvider.System, TimeSpan.FromHours(1));
        var (first, _) = store.Create("First");
        var (second, _) = store.Create("Second");

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var holding = Task.Run(() => store.TryModifyInstances(first, _ => {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        }));

        await Assert.That(entered.Wait(TimeSpan.FromSeconds(5))).IsTrue();

        var other = Task.Run(() => store.TryModifyInstances(second, _ => { }));
        var winner = await Task.WhenAny(other, Task.Delay(TimeSpan.FromSeconds(5)));
        await Assert.That(winner).IsSameReferenceAs(other);

        release.Set();
        await holding;
    }


    /// <summary>
    /// N7: TryGet reads the per-session state while Replace and Evolve swap it under entry.Sync.
    /// The volatile read publishes one whole immutable snapshot; this overlaps readers and writers,
    /// checks every observed snapshot is one of the two domains, and checks the serialized writers
    /// count every accepted revision exactly once.
    /// </summary>
    [Test]
    public async Task TryGet_OverlappingEvolveAndReplace_ObservesWholeSnapshots() {
        var store = NewStore(TimeProvider.System, TimeSpan.FromHours(1));
        var (sessionId, initial) = store.Create("Race");
        var alternate = initial.Domain with { Name = "RaceNext" };
        var failures = new ConcurrentBag<string>();
        using var start = new ManualResetEventSlim(false);

        const int replaceIterations = 100;
        const int evolveIterations = 100;

        var readers = Enumerable.Range(0, 4).Select(reader => Task.Run(() => {
            start.Wait(TimeSpan.FromSeconds(10));
            for (var i = 0; i < 400; i++) {
                if (!store.TryGet(sessionId, out var state)) {
                    failures.Add($"reader {reader}: session missing");
                    return;
                }
                if (state.Domain.Name is not ("Race" or "RaceNext"))
                    failures.Add($"reader {reader}: unexpected domain '{state.Domain.Name}'");
                if (state.Revision < 0)
                    failures.Add($"reader {reader}: invalid revision {state.Revision}");
            }
        })).ToArray();

        var replacer = Task.Run(() => {
            start.Wait(TimeSpan.FromSeconds(10));
            for (var i = 0; i < replaceIterations; i++) {
                var domain = i % 2 == 0 ? initial.Domain : alternate;
                if (!store.Replace(sessionId, domain, null, initial.Modeling))
                    failures.Add($"replace {i} was refused");
            }
        });

        var evolver = Task.Run(() => {
            start.Wait(TimeSpan.FromSeconds(10));
            for (var i = 0; i < evolveIterations; i++) {
                var outcome = store.Evolve(sessionId, (domain, session, _) =>
                    new DomainEvolution(TestCatalogs.Core, domain).Evolve()
                        .AddEntity($"Extra{i}")
                        .Apply(session: session));
                if (outcome is not { Succeeded: true })
                    failures.Add($"evolve {i} was refused: {outcome?.FailureSummary}");
            }
        });

        start.Set();
        await Task.WhenAll(readers.Append<Task>(replacer).Append(evolver));

        await Assert.That(failures).IsEmpty();
        await Assert.That(store.TryGet(sessionId, out var final)).IsTrue();
        await Assert.That(final.Revision).IsEqualTo(replaceIterations + evolveIterations);
    }

    [Test]
    public async Task GetOrCreateDefault_ConcurrentFirstCalls_CreateOneDefaultSession() {
        var store = NewStore(TimeProvider.System, TimeSpan.FromHours(1));
        using var start = new ManualResetEventSlim(false);

        var calls = Enumerable.Range(0, 8).Select(_ => Task.Run(() => {
            start.Wait(TimeSpan.FromSeconds(10));
            return store.GetOrCreateDefault("Domain");
        })).ToArray();
        start.Set();
        var ids = await Task.WhenAll(calls);

        await Assert.That(ids.Distinct(StringComparer.Ordinal).Count()).IsEqualTo(1);
        await Assert.That(store.DefaultSessionId).IsEqualTo(ids[0]);
        await Assert.That(store.ListSessions()).IsEquivalentTo(new[] { ids[0] });
    }

    [Test]
    public async Task ToolExceptionBoundary_Failure_CarriesEnvelope() {
        var result = ToolExceptionBoundary.Failure(new InvalidOperationException("boom"));

        await Assert.That(result.IsError).IsTrue();
        var envelope = result.StructuredContent!.Value;
        // Rationale: the boundary used to emit the v1 DomainToolResponse shape (success/message),
        // which violated the outputSchema every v2 tool advertises (ok/summary). Same assertion
        // intent (failed call, carries the exception message), now in the advertised shape.
        await Assert.That(envelope.GetProperty("ok").GetBoolean()).IsFalse();
        await Assert.That(envelope.GetProperty("summary").GetString()).Contains("boom");
        await Assert.That(result.Content[0]).IsTypeOf<ModelContextProtocol.Protocol.TextContentBlock>();
    }
}