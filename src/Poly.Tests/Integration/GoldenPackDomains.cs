using Poly.Tests.TestHelpers;

namespace Poly.Tests.Integration;

/// <summary>
/// The golden corpus as <see cref="PackOracleDomain"/> fixtures. A golden domain declares neither
/// <c>uses http</c> nor <c>uses sqlite</c>, so each fixture is derived: <c>uses persistence</c> is replaced by
/// <c>uses sqlite</c> (the two both register the storage pass and must never load together), the other
/// <c>uses</c> lines are kept, and <c>uses http</c> and then the vendor are added last.
/// </summary>
public static class GoldenPackDomains {
    public const string Provider = "sqlite";

    /// <summary>The PR-tier boot set: exactly two golden domains, both with a unique-key root entity and an action.</summary>
    public static IReadOnlyList<GoldenDomain> Subset { get; } =
        [.. GoldenDomains.Compilable.Where(d => d.Name is "mcp-library" or "warehouse")];

    /// <summary>Every <see cref="GoldenDomains.Compilable"/> domain that boots.</summary>
    public static IReadOnlyList<GoldenDomain> Full { get; } = [.. GoldenDomains.Compilable];

    public static PackOracleDomain FromGolden(GoldenDomain golden, IReadOnlyList<DomainMatrix>? matrices = null) {
        ArgumentNullException.ThrowIfNull(golden);
        var lines = golden.Poly.ReplaceLineEndings("\n").Split('\n').ToList();
        lines.RemoveAll(l => l.Trim() is "uses persistence" or "uses sqlite" or "uses http");
        var at = lines.FindLastIndex(l => l.TrimStart().StartsWith("uses ", StringComparison.Ordinal));
        if (at < 0)
            at = lines.FindIndex(l => l.TrimStart().StartsWith("domain ", StringComparison.Ordinal));
        lines.InsertRange(at + 1, ["uses http", "uses sqlite"]);
        return new PackOracleDomain("golden-" + golden.Name, string.Join('\n', lines), (matrices ?? RequestMatrix.All).FirstOrDefault(m => m.Domain == golden.Name)?.Entities[0].Route ?? "/");
    }
}
