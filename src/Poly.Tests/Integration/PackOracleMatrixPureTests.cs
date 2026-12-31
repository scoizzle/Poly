using Poly.DomainModeling;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;

namespace Poly.Tests.Integration;

/// <summary>
/// The request matrix and its golden fixture derivation, in process: every golden domain derives one app fixture
/// (<c>uses http</c> and <c>uses sqlite</c> exactly once), the matrix covers every compilable domain, and each row
/// matches the domain it names.
/// </summary>
public class PackOracleMatrixTests {
    private static GoldenDomain Golden(string name) => GoldenDomains.Compilable.Single(d => d.Name == name);

    private static string[] Uses(string poly) =>
        [.. poly.ReplaceLineEndings("\n").Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("uses ", StringComparison.Ordinal))];

    [Test]
    public async Task FromGolden_Derived_InjectsHttpAndSqliteOnce_KeepsRest() {
        var hotel = GoldenPackDomains.FromGolden(Golden("hotel"));

        await Assert.That(Uses(hotel.Poly).Count(u => u == "uses http")).IsEqualTo(1);
        await Assert.That(Uses(hotel.Poly).Count(u => u == "uses sqlite")).IsEqualTo(1);
        await Assert.That(Uses(hotel.Poly)).Contains("uses temporal");
        await Assert.That(hotel.Poly).Contains("RoomType: public entity");
        await Assert.That(hotel.Name).IsEqualTo("golden-hotel");
    }

    [Test]
    public async Task FromGolden_ReplacesPersistence_NeverLoadsBothStoragePasses() {
        foreach (var golden in GoldenDomains.Compilable) {
            var uses = Uses(GoldenPackDomains.FromGolden(golden).Poly);
            await Assert.That(uses.Count(u => u == "uses http")).IsEqualTo(1);
            await Assert.That(uses.Count(u => u == "uses sqlite")).IsEqualTo(1);
            await Assert.That(uses.Contains("uses persistence") && uses.Contains("uses sqlite")).IsFalse();
            await Assert.That(uses[^1]).IsEqualTo("uses sqlite");
        }

        // hotel: temporal + persistence; mcp-library: no uses at all; simulate-create-in: temporal + storage.
        await Assert.That(Uses(GoldenPackDomains.FromGolden(Golden("hotel")).Poly))
            .IsEquivalentTo(new[] { "uses temporal", "uses http", "uses sqlite" });
        await Assert.That(Uses(GoldenPackDomains.FromGolden(Golden("mcp-library")).Poly))
            .IsEquivalentTo(new[] { "uses http", "uses sqlite" });
        await Assert.That(Uses(GoldenPackDomains.FromGolden(Golden("simulate-create-in")).Poly))
            .IsEquivalentTo(new[] { "uses temporal", "uses storage", "uses http", "uses sqlite" });
    }

    [Test]
    public async Task FromGolden_DomainWithoutMatrixRow_DoesNotThrow() {
        // A golden domain with no matrix row still derives a fixture (its list path falls back to "/"); hotel is filtered out here only to exercise that path.
        var withoutRow = RequestMatrix.All.Where(m => m.Domain != "hotel").ToList();

        var fixture = GoldenPackDomains.FromGolden(Golden("hotel"), withoutRow);

        await Assert.That(fixture.Name).IsEqualTo("golden-hotel");
        await Assert.That(fixture.ListPath).IsEqualTo("/");
        await Assert.That(Uses(fixture.Poly)).Contains("uses sqlite");
    }

    [Test]
    public async Task GoldenPackDomains_SubsetIsTwo_AndInFull() {
        await Assert.That(GoldenPackDomains.Subset.Select(d => d.Name)).IsEquivalentTo(new[] { "mcp-library", "warehouse" });
        await Assert.That(GoldenPackDomains.Subset.All(d => GoldenPackDomains.Full.Contains(d))).IsTrue();
        await Assert.That(GoldenPackDomains.Full.Count).IsEqualTo(GoldenDomains.Compilable.Count);
    }

    [Test]
    public async Task RequestMatrix_CoversEveryCompilableDomain() {
        var covered = RequestMatrix.All.Select(m => m.Domain).ToList();
        var problems = new List<string>();

        foreach (var golden in GoldenDomains.Compilable) {
            if (!covered.Contains(golden.Name))
                problems.Add($"'{golden.Name}': has no matrix row.");
        }
        foreach (var domain in covered.Where(n => GoldenDomains.Compilable.All(g => g.Name != n)))
            problems.Add($"'{domain}': not a Compilable golden domain.");

        await Assert.That(problems).IsEmpty();
    }

    private static Domain Parse(string poly) {
        if (!Uses(poly).Contains("uses persistence")) {
            var nl = poly.IndexOf('\n');
            poly = poly[..(nl + 1)] + "uses persistence\n" + poly[(nl + 1)..];
        }
        var changes = new PolyDslParser(poly, TestCatalogs.Core.Authoring).Parse();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(changes);
        if (!result.Succeeded)
            throw new InvalidOperationException("Domain evolution failed: " + string.Join("; ",
                result.Analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Message)));
        return result.Root!;
    }

    [Test]
    public async Task RequestMatrix_Rows_MatchTheirDomainModel() {
        var problems = new List<string>();
        foreach (var matrix in RequestMatrix.All) {
            var domain = Parse(Golden(matrix.Domain).Poly);
            foreach (var row in matrix.Entities) {
                var entity = domain.Types.OfType<Entity>().SingleOrDefault(e => e.Name == row.Entity);
                if (entity is null) {
                    problems.Add($"{matrix.Domain}: entity '{row.Entity}' does not exist.");
                    continue;
                }
                var required = entity.Properties
                    .Where(p => !p.Constraints.Any(c => c is OptionalConstraint or DefaultValueConstraint))
                    .Select(p => p.Name).Order(StringComparer.Ordinal).ToList();
                var bodyKeys = row.Valid.Select(kv => kv.Key).Order(StringComparer.Ordinal).ToList();
                if (!required.SequenceEqual(bodyKeys))
                    problems.Add($"{matrix.Domain}.{row.Entity}: valid body [{string.Join(",", bodyKeys)}] but required [{string.Join(",", required)}].");
                if (row.KeyProperty is not null
                    && !entity.Properties.Any(p => p.Name == row.KeyProperty && p.Constraints.Any(c => c is UniqueConstraint)))
                    problems.Add($"{matrix.Domain}.{row.Entity}: '{row.KeyProperty}' is not a unique property.");
                if (row.Action is { } probe) {
                    var action = entity.Actions.Concat(entity.Stages.SelectMany(s => s.Actions)).SingleOrDefault(a => a.Name == probe.Name);
                    if (action is null)
                        problems.Add($"{matrix.Domain}.{row.Entity}: action '{probe.Name}' does not exist.");
                    else {
                        var names = action.Parameters.Select(p => p.Name).Order(StringComparer.Ordinal).ToList();
                        foreach (var args in new[] { probe.Valid, probe.Rejected }.Where(a => a is not null)) {
                            var given = args!.Select(kv => kv.Key).Order(StringComparer.Ordinal).ToList();
                            if (!names.SequenceEqual(given))
                                problems.Add($"{matrix.Domain}.{row.Entity}.{probe.Name}: arguments [{string.Join(",", given)}] but parameters [{string.Join(",", names)}].");
                        }
                        if (action.Parameters.Count == 0 && probe.Rejected is not null)
                            problems.Add($"{matrix.Domain}.{row.Entity}.{probe.Name}: a parameterless action has nothing to reject.");
                    }
                }
            }
        }

        await Assert.That(problems).IsEmpty();
    }

    [Test]
    public async Task IsSliceId_SharedWithQ06_MatchesTheShape() {
        await Assert.That(SliceIdFormat.IsSliceId("P-12")).IsTrue();
        await Assert.That(SliceIdFormat.IsSliceId("QQ-07")).IsTrue();
        await Assert.That(SliceIdFormat.IsSliceId("p-12")).IsFalse();
        await Assert.That(SliceIdFormat.IsSliceId("P-1")).IsFalse();
        await Assert.That(SliceIdFormat.IsSliceId("PPP-12")).IsFalse();
        await Assert.That(SliceIdFormat.IsSliceId("P-12\n")).IsFalse();
        await Assert.That(SliceIdFormat.IsSliceId("T-09b")).IsTrue();
        await Assert.That(SliceIdFormat.IsSliceId("T-09B")).IsFalse();
        await Assert.That(SliceIdFormat.IsSliceId("T-09ab")).IsFalse();
    }
}