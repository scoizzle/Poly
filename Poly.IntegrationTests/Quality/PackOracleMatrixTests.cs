using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.Quality;

/// <summary>
/// The pack oracle request matrix (theme #691, slice Q-07): every <see cref="GoldenDomains.Compilable"/> domain is
/// derived into an app (<c>uses http</c> and <c>uses sqlite</c>), booted once by <see cref="PackOracle"/> and driven
/// through the <see cref="RequestMatrix"/>. Every probe must pass.
/// The boot-class tests run after <c>PackOracleTests</c>: that class's <c>[After(Class)]</c> checks every recorded
/// child, so a child this matrix still had alive would fail it.
/// </summary>
[NotInParallel("PackOracleMatrix")]
public class PackOracleMatrixTests {
    public static IEnumerable<Func<string>> SubsetDomains() =>
        GoldenPackDomains.Subset.Select<GoldenDomain, Func<string>>(d => () => d.Name);

    public static IEnumerable<Func<string>> FullDomains() =>
        GoldenPackDomains.Full.Select<GoldenDomain, Func<string>>(d => () => d.Name);

    [After(Class)]
    public static async Task NoRecordedChildSurvivesTheClass() {
        var alive = MatrixObservations.BootedChildPids.Where(PackOracle.IsProcessAlive).ToArray();
        await Assert.That(alive).IsEmpty();
    }

    private static GoldenDomain Golden(string name) => GoldenDomains.Compilable.Single(d => d.Name == name);

    // ───────────────────────────── oracle: boot, observe ─────────────────────────────

    private static async Task AssertAllProbesPass(GoldenDomain golden) {
        var live = await MatrixObservations.ObserveAsync(GoldenPackDomains.Provider, golden);
        await Assert.That(live.Fault).IsNull();
        await Assert.That(live.Probes.Where(p => !p.Passed).Select(p => $"{p.Probe}: {p.Observed}")).IsEmpty();
    }

    [Test]
    [Category("OracleSubset")]
    [Timeout(300_000)]
    [DependsOn(typeof(Poly.IntegrationTests.DomainModeling.Packs.PackOracleTests), ProceedOnFailure = true)]
    [MethodDataSource(nameof(SubsetDomains))]
    public async Task Boot_SubsetDomain_BaselineMatrix_MatchesLedger(string domain, CancellationToken cancellationToken) {
        _ = cancellationToken;
        await AssertAllProbesPass(Golden(domain));
    }

    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    [DependsOn(typeof(Poly.IntegrationTests.DomainModeling.Packs.PackOracleTests), ProceedOnFailure = true)]
    [MethodDataSource(nameof(FullDomains))]
    public async Task Boot_FullSetDomain_BaselineMatrix_MatchesLedger(string domain, CancellationToken cancellationToken) {
        _ = cancellationToken;
        await AssertAllProbesPass(Golden(domain));
    }

    /// <summary>A domain's probe passes and its coarse observation starts with its contract.</summary>
    private static async Task AssertProbeMatchesContract(string domainName, string probe, string contract) {
        var live = await MatrixObservations.ObserveAsync(GoldenPackDomains.Provider, Golden(domainName));
        await Assert.That(live.Fault).IsNull();
        var got = live.Probes.Single(p => p.Probe == probe);
        await Assert.That(got.Passed).IsTrue();
        await Assert.That(got.Observed).StartsWith(contract);
    }

    [Test]
    [Category("OracleSubset")]
    [Timeout(300_000)]
    [DependsOn(typeof(Poly.IntegrationTests.DomainModeling.Packs.PackOracleTests), ProceedOnFailure = true)]
    public async Task Library_PostThenGetById_RoundTripsOnSqlite(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await AssertProbeMatchesContract("mcp-library", "Patron.CreateValid", "status=201;location=yes");
        await AssertProbeMatchesContract("mcp-library", "Patron.ReadCreated", "status=200");
    }

    /// <summary>#559: crm <c>Product.ListPrice</c> is a <c>Decimal range(0, 100000000)</c> stored as TEXT, so the request
    /// matrix's own value is the one the old textual CHECK refused (<c>"9" &gt; "100000000"</c>); it is now a 201.</summary>
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    [DependsOn(typeof(Poly.IntegrationTests.DomainModeling.Packs.PackOracleTests), ProceedOnFailure = true)]
    public async Task DecimalRange_PostValidValue_Succeeds(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await AssertProbeMatchesContract("crm", "Product.CreateValid", "status=201");
    }
}