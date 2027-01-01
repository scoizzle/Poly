using System.Collections.Concurrent;

using Poly.Tests.Integration;

namespace Poly.IntegrationTests.Quality;

/// <summary>One memoised observation per <c>(provider, domain)</c>, so every test reads the same boot.</summary>
public static class MatrixObservations {
    private static readonly ConcurrentDictionary<string, Lazy<Task<DomainObservation>>> Runs = new();
    private static readonly ConcurrentBag<int> Booted = new();

    /// <summary>The children this matrix booted. Like <c>PackOracle.RecordedChildPidsOf</c>, scoped to one class: another class's live child must not fail this class.</summary>
    public static IReadOnlyCollection<int> BootedChildPids => Booted;

    public static Task<DomainObservation> ObserveAsync(string provider, GoldenDomain golden) =>
        Runs.GetOrAdd($"{provider}/{golden.Name}", _ => new Lazy<Task<DomainObservation>>(() => RunCoreAsync(provider, golden))).Value;

    private static async Task<DomainObservation> RunCoreAsync(string provider, GoldenDomain golden) {
        var phase = "compile";
        try {
            var fixture = GoldenPackDomains.FromGolden(golden);
            _ = await PackOracle.CompileAsync(fixture);
            phase = "boot";
            PackOracle oracle;
            try {
                oracle = await PackOracle.BootAsync(fixture, provider);
            }
            catch (PackOracleBootException failure) when (failure.ChildPid is int failedPid) {
                Booted.Add(failedPid);
                throw;
            }
            await using var owned = oracle;
            Booted.Add(oracle.ChildPid);
            phase = "probe";
            var probes = await RequestMatrix.RunAsync(new HttpSide(oracle.Client), RequestMatrix.For(golden.Name));
            return new DomainObservation(provider, golden.Name, null, probes);
        }
        catch (Exception ex) {
            var message = ex.Message.ReplaceLineEndings(" ");
            return new DomainObservation(provider, golden.Name,
                $"{phase}: {ex.GetType().Name}: {(message.Length > 300 ? message[..300] : message)}", []);
        }
    }
}