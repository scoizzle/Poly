using System.Text;

using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.Extensions.Http;
using Poly.DomainModeling.Ontology;
using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Extensions.Storage.Sqlite;
using Poly.Tests.Docs;
using Poly.Tests.Interpretation;

namespace Poly.Tests.Introspection;

/// <summary>
/// T-16 amendment 1: which overload every call site binds, for every shipped document and for the C# reader
/// corpus. The instrument is <see cref="CallSiteCatalogMetadata"/>: one identity
/// (<c>Ns.Type.Method(ParamType1,ParamType2)</c>) per Invoke, New and getter site. The emitted C# cannot show a
/// winner change, because the C# compiler rebinds. <c>OverloadSweepBaseline.txt</c> was regenerated at slice 16d,
/// when the generated <c>Poly.Runtime</c> support scaffold became part of the analysis unit and its internal CLR
/// call sites joined the catalog; a later difference is a defect or a row in <see cref="ExplainedDeltas"/> and the PR,
/// never a new baseline. Entries are keyed by document path, wrapper id, guide
/// block first line (with an ordinal) or C# source path plus ordinal within that source, never by a running index, and the
/// comparison is per baseline entry: a missing or changed entry fails, an entry the baseline lacks is listed in the test
/// output and does not fail. The first capture (master 072d8803) also swept the printed
/// goldens; one of them analyzed or threw depending on the run's test order, so they were dropped and the baseline was
/// captured again from master, with no production change in between. The keys were later changed from running indexes to
/// path plus ordinal as a pure re-key: every body is byte-identical. Blind spots: a per-unit set of identities (a swap at two
/// sites could cancel), nothing recorded for unresolved or modeled-method sites, and 29 of 100 documents record no identity.
/// Set <c>POLY_SWEEP_OUT</c> to a path to write the current sweep there instead of comparing.
/// </summary>
public class OverloadSweepTests {
    private static readonly LibraryCatalog Catalog = TestCatalogs.Core
        .With(new SqliteLibrary())
        .With(new HttpLibrary());

    private static readonly string[] Seed = [.. ProductCatalog.AuthoringSeed, "sqlite"];

    private static readonly string[] SkippedDirectories = ["bin", "obj", ".git", ".t3", "node_modules", ".vs", "artifacts"];

    /// <summary>The sweep is the same document set for every row that reads it, so the four rung rows share one run.</summary>
    private static readonly Lazy<List<(string Key, string Body)>> Sweep = new(Run, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Every difference from the baseline a slice causes, keyed by the entry it changes: the body text it replaces (found
    /// exactly once in that entry) and what stands there now. The baseline file is never rewritten for a behaviour change;
    /// <b>a later slice that legitimately changes a winner adds a row here and explains it in its PR</b>, as T-16 does for
    /// <c>PopCount(1)</c>. Each row is pinned in a test of its own.
    /// </summary>
    private static readonly (string Key, string Before, string After, string Why)[] ExplainedDeltas = [
        ("csharp src/Poly.Tests/Interpretation/CSharpQualifiedNameTests.cs #4",
         "  errors: 1\n",
         "  errors: 1\n  System.Numerics.BitOperations.PopCount(System.UInt32)\n",
         "#847: the CLR overload resolver now lets a constant-converted candidate compete, so this already-refused "
         + "shadowed-receiver unit records the PopCount(uint) site too; its error count and refusal are unchanged"),
        ("csharp src/Poly.Tests/Interpretation/RecordReviewFollowupTests.cs #64",
         "  errors: 0\n",
         "  errors: 1\n",
         "#1445 1a: the refused user ToString test now keeps the class and the top-level call in one literal, so the "
         + "sweep records its analysis error instead of a clean unit; no production overload winner changed"),
        ("poly guide // ✅ Correct — create is the final statement #0",
         "  errors: 0\n  System.NotSupportedException.ctor(System.String)\n",
         "  errors: 0\n",
         "#1521: a returning action whose final if/else produces the entity now returns DomainResult<T>.Success from "
         + "each branch instead of appending the structural NotSupportedException throw; no overload winner changed"),
    ];

    /// <summary>
    /// Identities a slice adds at new call sites, where nothing rebinds: each method has exactly one overload, so the
    /// line can only appear, never change winner. The run drops these lines before comparing, so every baseline entry is
    /// still compared on what it had; a changed winner anywhere still fails. Each row names its slice and is pinned below.
    /// </summary>
    private static readonly (string Identity, string Why)[] ExplainedAdditions = [
        ("System.Object.GetType()",
         "16d: the generated RuntimeSupport ActionScope.Touch failure path names the unsupported instance's runtime type; "
         + "support-scaffold-only (no module-level site emits get_Type)"),
        ("System.IFormattable.ToString(System.String,System.IFormatProvider)",
         "#847: the C#-aligned overload resolver binds the null-literal format argument in RuntimeSupport PortSupport's "
         + "IFormattable key-part formatting; support-scaffold-only (no module-level site emits IFormattable.ToString)"),
        ("System.Nullable`1[[System.Int64, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].get_HasValue()",
         "#624: ArithmeticOverflow nullable overloads read Nullable<T>.HasValue/Value in the generated support scaffold; "
         + "support-scaffold-only single-overload Nullable<T> members"),
        ("System.Nullable`1[[System.Int64, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].get_Value()",
         "#624: ArithmeticOverflow nullable overloads read Nullable<T>.HasValue/Value in the generated support scaffold; "
         + "support-scaffold-only single-overload Nullable<T> members"),
        ("System.Nullable`1[[System.Decimal, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].get_HasValue()",
         "#624: ArithmeticOverflow nullable overloads read Nullable<T>.HasValue/Value in the generated support scaffold; "
         + "support-scaffold-only single-overload Nullable<T> members"),
        ("System.Nullable`1[[System.Decimal, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].get_Value()",
         "#624: ArithmeticOverflow nullable overloads read Nullable<T>.HasValue/Value in the generated support scaffold; "
         + "support-scaffold-only single-overload Nullable<T> members"),
        ("System.DateTime.get_Kind()",
         "#1550: DateTimeInstant.ToUtc switches on DateTime.Kind in the generated support scaffold; "
         + "support-scaffold-only single-overload member"),
        ("System.DateTime.ToUniversalTime()",
         "#1550: DateTimeInstant.ToUtc converts a Local value with ToUniversalTime in the generated support scaffold; "
         + "support-scaffold-only single-overload member"),
        ("System.DateTime.SpecifyKind(System.DateTime,System.DateTimeKind)",
         "#1550: DateTimeInstant.ToUtc fixes an Unspecified value to Utc in the generated support scaffold; "
         + "support-scaffold-only single-overload member"),
        ("System.Nullable`1[[System.DateTime, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].get_HasValue()",
         "#1550: DateTimeInstant.ToUtc nullable overload reads Nullable<DateTime>.HasValue in the generated support scaffold; "
         + "support-scaffold-only single-overload member"),
        ("System.Nullable`1[[System.DateTime, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].get_Value()",
         "#1550: DateTimeInstant.ToUtc nullable overload reads Nullable<DateTime>.Value in the generated support scaffold; "
         + "support-scaffold-only single-overload member"),
        ("System.Runtime.CompilerServices.ConditionalWeakTable`2[[System.Object, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e],[System.Object, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].ctor()",
         "#1579: ActionScope keeps committed touched entities in a ConditionalWeakTable pending the next save, so the "
         + "root bumps when only a child collection changed; support-scaffold-only single constructor"),
        ("System.Runtime.CompilerServices.ConditionalWeakTable`2[[System.Object, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e],[System.Object, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].AddOrUpdate(System.Object,System.Object)",
         "#1579: ActionScope commit and ConsumeTouched record and consume each touched entity in the support scaffold's "
         + "ConditionalWeakTable; support-scaffold-only single-overload member"),
        ("System.Runtime.CompilerServices.ConditionalWeakTable`2[[System.Object, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e],[System.Object, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].GetOrCreateValue(System.Object)",
         "Wave 7A H2/M5: ActionScope guards per-entity required-collection lists with a process-local gate object "
         + "in a ConditionalWeakTable instead of a global lock; support-scaffold-only single-overload member"),
        ("System.Runtime.CompilerServices.ConditionalWeakTable`2[[System.Object, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e],[System.Collections.Generic.List`1[[System.Object, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]], System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].ctor()",
         "#1580: ActionScope records guard-read collection navigations in a ConditionalWeakTable keyed by entity; "
         + "support-scaffold-only single constructor"),
        ("System.Runtime.CompilerServices.ConditionalWeakTable`2[[System.Object, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e],[System.Collections.Generic.List`1[[System.Object, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]], System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].GetOrCreateValue(System.Object)",
         "#1580: ActionScope commit records guard-read collection navigations per entity in the support scaffold's "
         + "ConditionalWeakTable; support-scaffold-only single-overload member"),
        ("System.Collections.IList.RemoveAt(System.Int32)",
         "Wave 6B: append-only collection snapshots trim the appended tail by count watermark through IList.RemoveAt; "
         + "single-overload interface member"),
        ("System.Decimal.Multiply(System.Decimal,System.Decimal)",
         "#1600: ArithmeticOverflow detects decimal multiplication overflow by calling the platform operation "
         + "inside its catch, replacing dead MaxValue/MinValue comparisons; support-scaffold-only single-overload member"),
        ("System.Decimal.Divide(System.Decimal,System.Decimal)",
         "#1600: ArithmeticOverflow detects decimal division overflow by calling the platform operation "
         + "inside its catch, replacing dead MaxValue/MinValue comparisons; support-scaffold-only single-overload member"),
    ];

    /// <summary>
    /// Identities of single-overload methods whose sites a slice adds, removes or moves: the filter hides both the presence
    /// and the absence of these members, not only a move, in documents the baseline already has them
    /// in (L-04b: every generated <c>Create</c> and <c>Create{Nav}</c> is a root-scope wrapper, so the
    /// <c>Commit</c>, <c>Rollback</c> and <c>IsSuccess</c> sites of an action wrapper now appear in every entity's factory and
    /// the first occurrence of those lines moves). Like <see cref="ExplainedAdditions"/> the lines are dropped before comparing,
    /// from the run AND from the baseline, so every other line of every entry is still compared and a changed winner anywhere
    /// else still fails. Pinned below.
    /// </summary>
    private static readonly (string Identity, string Why)[] ExplainedSites = [
        ("System.Object.ReferenceEquals(System.Object,System.Object)",
         "Wave 7B L10: the dead subscriber-registry dedupe site left inverse-subscription entities; the support "
         + "scaffold still sites ReferenceEquals, so its first-occurrence line moved."),
        ("System.Type.get_FullName()",
         "16d: the generated RuntimeSupport ActionScope.Touch failure path reads the runtime type's full name; "
         + "support-scaffold-only (no module-level site emits get_FullName)"),
        ("System.Collections.Generic.List`1[[System.Object, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].ctor()",
         "#1580: ActionScope initializes its shared empty required-collection list in the support scaffold; the "
         + "parameterless List<object> constructor identity's first site moved"),
        ("System.Collections.Generic.List`1[[System.Object, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].get_Count()",
         "#1580: ActionScope commit records guard-read collections through the support scaffold's List<object>.Count; "
         + "the support-only Count site moved"),
        ("System.Collections.ICollection.get_Count()",
         "#1580: quantifier and for-each lowering record the collection navigation's Count at the read site so a "
         + "stale guard cannot commit; IReadOnlyList<T>.Count resolves through ICollection.Count"),
        ("System.Threading.AsyncLocal`1[[System.Object, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].get_Value()",
         "Wave 7A H2: ActionScope reads the ambient frame before locking that frame, moving the support-scaffold "
         + "AsyncLocal.get_Value site relative to Monitor.Enter"),
    ];

    /// <summary>
    /// Identities of the create-time deferral queue that #1553 stops emitting for entities whose initial stage has no
    /// entry effects. The lines are dropped only from the listed baseline entries, never from the run, so a regression
    /// that brings the dead queue back fails as a changed entry; each row is pinned below.
    /// </summary>
    private static readonly string[] DeferralQueueListIdentities = [
        "System.Collections.Generic.List`1[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].ctor()",
        "System.Collections.Generic.List`1[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].Add(System.String)",
        "System.Collections.Generic.List`1[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].ctor(System.Collections.Generic.IEnumerable`1[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]])",
    ];

    private static readonly (string Key, string Why)[] ExplainedRemovals = [
        ("poly file docs/missions/evolve-2026-10-14/jobqueue.poly",
         "#1553: no watched entity has entry effects on its initial stage, so the dead deferral queue leaves"),
        ("poly file docs/probes/dogfood/hotel.poly",
         "#1553: no watched entity has entry effects on its initial stage, so the dead deferral queue leaves"),
        ("poly file docs/probes/dogfood/peer-tracking-transition.poly",
         "#1553: no watched entity has entry effects on its initial stage, so the dead deferral queue leaves"),
        ("poly file docs/probes/dogfood/university.poly",
         "#1553: no watched entity has entry effects on its initial stage, so the dead deferral queue leaves"),
        ("poly file docs/probes/fleet-eval/12-mcp/mcp-library.poly",
         "#1553: no watched entity has entry effects on its initial stage, so the dead deferral queue leaves"),
        ("poly file docs/probes/grep-2026-10-17/grep.poly",
         "#1553: no watched entity has entry effects on its initial stage, so the dead deferral queue leaves"),
        ("poly file docs/probes/scratch-2026-10-14/banking.poly",
         "#1553: no watched entity has entry effects on its initial stage, so the dead deferral queue leaves"),
        ("poly file docs/probes/scratch-2026-10-14/fleet.poly",
         "#1553: no watched entity has entry effects on its initial stage, so the dead deferral queue leaves"),
        ("poly file docs/probes/scratch-2026-10-14/gym.poly",
         "#1553: no watched entity has entry effects on its initial stage, so the dead deferral queue leaves"),
        ("poly file docs/probes/scratch-2026-10-14/insurance.poly",
         "#1553: no watched entity has entry effects on its initial stage, so the dead deferral queue leaves"),
        ("poly file docs/probes/scratch-2026-10-14/logistics.poly",
         "#1553: no watched entity has entry effects on its initial stage, so the dead deferral queue leaves"),
        ("poly file docs/probes/scratch-2026-10-14/payroll.poly",
         "#1553: no watched entity has entry effects on its initial stage, so the dead deferral queue leaves"),
        ("poly file docs/probes/scratch-2026-10-14/roastery.poly",
         "#1553: no watched entity has entry effects on its initial stage, so the dead deferral queue leaves"),
        ("poly guide Pending: stage { #0",
         "#1553: no watched entity has entry effects on its initial stage, so the dead deferral queue leaves"),
    ];

    private static string WithoutExplainedRemovals(string key, string body) {
        if (!ExplainedRemovals.Any(entry => string.Equals(entry.Key, key, StringComparison.Ordinal)))
            return body;
        return string.Concat(body.Split('\n')
            .Where(line => !DeferralQueueListIdentities.Any(identity => line == "  " + identity))
            .Select(line => line + "\n"))[..^1];
    }

    /// <summary>
    /// Corpus snippets excluded from the sweep because they are not standalone units. Each row names the snippet
    /// and why it cannot be compared as one.
    /// </summary>
    private static readonly (string Key, string Why)[] ExplainedExclusions = [
        ("csharp src/Poly.Tests/Interpretation/RecordAndDimTests.cs #6",
         "16d review round 2: this Roslyn harness snippet contains `using Poly.Runtime;` and is not a standalone unit"),
    ];

    /// <summary>
    /// Identities added at new call sites whose method name has more than one overload, but whose exact identity
    /// names one signature. #1591 replaces the enum-membership chain with <c>Enum.IsDefined(Type, object)</c>;
    /// the generic <c>IsDefined&lt;T&gt;(T)</c> sibling has a different identity and cannot rebind these sites.
    /// </summary>
    private static readonly (string Identity, string Why)[] ExplainedOverloadedAdditions = [
        ("System.Enum.IsDefined(System.Type,System.Object)",
         "#1591: enum validation emits Enum.IsDefined(typeof(E), value) instead of a member inequality chain; "
         + "the non-generic (Type, object) overload is the one exact signature at every generated enum guard site"),
    ];

    private static string WithoutExplainedAdditions(string body) =>
        string.Concat(body.Split('\n')
            .Where(line => !ExplainedAdditions.Any(a => line == "  " + a.Identity)
                && !ExplainedOverloadedAdditions.Any(a => line == "  " + a.Identity)
                && !ExplainedSites.Any(a => line == "  " + a.Identity))
            .Select(line => line + "\n"))[..^1];

    private const string GoldenPrefix = "src/Poly.Tests/DomainModeling/Compile/EmitGolden/";

    private static string BaselinePath() =>
        Path.Combine(GoldenDomains.RepoRoot, "src", "Poly.Tests", "Introspection", "OverloadSweepBaseline.txt");

    /// <summary>The outcome of comparing a run to the baseline, entry by entry.</summary>
    internal sealed record SweepComparison(IReadOnlyList<string> Changed, IReadOnlyList<string> Missing, IReadOnlyList<string> Added, int Matched);

    /// <summary>
    /// A baseline entry missing from the run, or whose text changed, is a failure. An entry the baseline does not have
    /// (a new document, guide block or corpus unit) is listed, not a failure: it has no earlier binding to compare to.
    /// </summary>
    internal static SweepComparison Compare(
        IReadOnlyList<(string Key, string Body)> baseline, IReadOnlyList<(string Key, string Body)> run) {
        var runByKey = run.ToDictionary(static e => e.Key, static e => e.Body, StringComparer.Ordinal);
        var baselineKeys = baseline.Select(static e => e.Key).ToHashSet(StringComparer.Ordinal);
        var changed = new List<string>();
        var missing = new List<string>();
        var matched = 0;
        foreach (var (key, body) in baseline) {
            if (!runByKey.TryGetValue(key, out var actual))
                missing.Add(key);
            else if (!string.Equals(actual, body, StringComparison.Ordinal))
                changed.Add(key);
            else
                matched++;
        }
        var added = run.Select(static e => e.Key).Where(key => !baselineKeys.Contains(key)).ToList();
        return new SweepComparison(changed, missing, added, matched);
    }

    internal static string Format(IEnumerable<(string Key, string Body)> entries) =>
        string.Concat(entries.Select(static e => $"## {e.Key}\n{e.Body}"));

    internal static List<(string Key, string Body)> Parse(string text) {
        var entries = new List<(string Key, string Body)>();
        string? key = null;
        var body = new StringBuilder();
        foreach (var line in text.Split('\n')) {
            if (line.StartsWith("## ", StringComparison.Ordinal)) {
                if (key is not null)
                    entries.Add((key, body.ToString()));
                key = line[3..];
                body.Clear();
            }
            else if (key is not null && line.Length > 0)
                body.Append(line).Append('\n');
        }
        if (key is not null)
            entries.Add((key, body.ToString()));
        return entries;
    }

    [Test]
    public async Task EveryBaselineEntry_BindsTheSameOverloads_AndNewEntriesAreListed() {
        var run = Sweep.Value;
        run = [.. run.Select(static e => (e.Key, WithoutExplainedAdditions(e.Body)))];
        var baseline = Parse((await File.ReadAllTextAsync(BaselinePath())).Replace("\r\n", "\n"));
        await Assert.That(baseline.Count).IsGreaterThan(0).Because("an empty baseline compares nothing");
        for (var i = 0; i < baseline.Count; i++) {
            foreach (var (key, before, after, why) in ExplainedDeltas.Where(d => d.Key == baseline[i].Key)) {
                var body = baseline[i].Body;
                var first = body.IndexOf(before, StringComparison.Ordinal);
                await Assert.That(first).IsGreaterThanOrEqualTo(0).Because(why);
                await Assert.That(body.IndexOf(before, first + 1, StringComparison.Ordinal)).IsEqualTo(-1);
                baseline[i] = (key, body.Replace(before, after, StringComparison.Ordinal));
            }
        }
        await Assert.That(run.Select(static e => e.Key).Distinct(StringComparer.Ordinal).Count()).IsEqualTo(run.Count)
            .Because("a key names one document or unit");
        await Assert.That(run.Sum(static e => e.Body.Split('\n').Count(static l => l.StartsWith("  ", StringComparison.Ordinal) && !l.StartsWith("  errors:", StringComparison.Ordinal) && !l.StartsWith("  status:", StringComparison.Ordinal))))
            .IsGreaterThan(0).Because("a run that records no identity proves nothing");

        // The explained removals and sites also leave the baseline (after the deltas above, whose text they may sit in).
        baseline = [.. baseline.Select(static e => (e.Key, WithoutExplainedRemovals(e.Key, WithoutExplainedAdditions(e.Body))))];
        var comparison = Compare(baseline, run);
        if (comparison.Added.Count > 0)
            Console.WriteLine($"OverloadSweep: {comparison.Added.Count} entries not in the baseline (reported, not compared):\n  " + string.Join("\n  ", comparison.Added));
        await Assert.That(comparison.Missing).IsEmpty();
        await Assert.That(comparison.Changed).IsEmpty();
        await Assert.That(comparison.Matched).IsEqualTo(baseline.Count);
    }

    /// <summary>
    /// A tool, not a pin: with <c>POLY_SWEEP_OUT</c> set to a file path, writes the current sweep there so a slice can
    /// diff the call-site catalog on its base against its head. Explicit, so a default run only compares.
    /// </summary>
    [Test]
    [Explicit]
    public async Task Dump_WhenRequested_WritesTheSweep() {
        var output = Environment.GetEnvironmentVariable("POLY_SWEEP_OUT");
        await Assert.That(output).IsNotNull().Because("set POLY_SWEEP_OUT to the file path to write");
        var text = Format(Sweep.Value);
        await File.WriteAllTextAsync(output!, text);
        await Assert.That(await File.ReadAllTextAsync(output!)).IsEqualTo(text);
        await Assert.That(text.Length).IsGreaterThan(0);
    }

    // Each explained addition is a real identity of the run, absent from the baseline, of a method with one overload.
    [Test]
    public async Task ExplainedAdditions_AreNewSitesOfASingleOverloadMethod() {
        var run = Sweep.Value;
        var baseline = await File.ReadAllTextAsync(BaselinePath());
        foreach (var (identity, why) in ExplainedAdditions) {
            await Assert.That(run.Any(e => e.Body.Split('\n').Contains("  " + identity))).IsTrue().Because(why);
            await Assert.That(baseline).DoesNotContain(identity).Because(why);
            var open = identity.IndexOf('(', StringComparison.Ordinal);
            var dot = identity.LastIndexOf('.', open);
            var type = typeof(object).Assembly.GetType(identity[..dot]) ?? Type.GetType(identity[..dot])!;
            var memberName = identity[(dot + 1)..open];
            var overloads = memberName == "ctor"
                ? type.GetConstructors().Length
                : type.GetMethods().Count(m => m.Name == memberName);
            await Assert.That(overloads).IsEqualTo(1).Because(why);
        }
        await Assert.That(WithoutExplainedAdditions("  errors: 0\n  " + ExplainedAdditions[0].Identity + "\n  X.M(Int32)\n"))
            .IsEqualTo("  errors: 0\n  X.M(Int32)\n");
    }

    [Test]
    public async Task ExplainedOverloadedAdditions_AreNewSitesOfOneExactSignature() {
        var run = Sweep.Value;
        var baseline = await File.ReadAllTextAsync(BaselinePath());
        foreach (var (identity, why) in ExplainedOverloadedAdditions) {
            await Assert.That(run.Any(e => e.Body.Split('\n').Contains("  " + identity))).IsTrue().Because(why);
            await Assert.That(baseline).DoesNotContain(identity).Because(why);
            var open = identity.IndexOf('(', StringComparison.Ordinal);
            var dot = identity.LastIndexOf('.', open);
            var type = typeof(object).Assembly.GetType(identity[..dot]) ?? Type.GetType(identity[..dot])!;
            var memberName = identity[(dot + 1)..open];
            await Assert.That(type.GetMethods().Count(m => m.Name == memberName
                && !m.IsGenericMethod
                && m.GetParameters().Length == identity.Split(',').Length)).IsEqualTo(1).Because(why);
        }
    }

    // Each explained removal names a real baseline entry that contains the deferral queue sites the run no longer has.
    [Test]
    public async Task ExplainedRemovals_RemoveOnlyTheDeferralQueueSites() {
        var baseline = Parse((await File.ReadAllTextAsync(BaselinePath())).Replace("\r\n", "\n"));
        var run = Sweep.Value.ToDictionary(static e => e.Key, static e => e.Body, StringComparer.Ordinal);
        foreach (var (key, why) in ExplainedRemovals) {
            var entry = baseline.SingleOrDefault(e => e.Key == key);
            await Assert.That(entry.Key).IsEqualTo(key).Because(why);
            await Assert.That(run.ContainsKey(key)).IsTrue().Because(why);
            foreach (var identity in DeferralQueueListIdentities) {
                await Assert.That(entry.Body).Contains("  " + identity + "\n").Because(why);
                await Assert.That(run[key]).DoesNotContain("  " + identity + "\n").Because(why);
            }
            var stripped = WithoutExplainedRemovals(key, entry.Body);
            foreach (var identity in DeferralQueueListIdentities)
                await Assert.That(stripped).DoesNotContain("  " + identity + "\n").Because(why);
        }
        await Assert.That(WithoutExplainedRemovals("not a listed key", "  errors: 0\n  " + DeferralQueueListIdentities[1] + "\n"))
            .IsEqualTo("  errors: 0\n  " + DeferralQueueListIdentities[1] + "\n");
    }

    // Excluded corpus entries are explained and absent from the sweep; each key names a real corpus source.
    [Test]
    public async Task ExplainedExclusions_AreNotStandaloneUnits() {
        var keys = Sweep.Value.Select(static e => e.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var (key, why) in ExplainedExclusions) {
            await Assert.That(keys.Contains(key)).IsFalse().Because(why);
            var rest = key["csharp ".Length..];
            var hash = rest.LastIndexOf(" #", StringComparison.Ordinal);
            var path = hash > 0 ? rest[..hash] : rest;
            await Assert.That(NodeFactCorpus.Units.Any(u => u.Source.StartsWith(path + ": ", StringComparison.Ordinal)))
                .IsTrue().Because(why);
        }
    }

    // Each explained site is a real identity of the run, of a method with one overload, so a line can only appear or move.
    [Test]
    public async Task ExplainedSites_AreSitesOfASingleOverloadMethod() {
        var run = Sweep.Value;
        foreach (var (identity, why) in ExplainedSites) {
            await Assert.That(run.Any(e => e.Body.Split('\n').Contains("  " + identity))).IsTrue().Because(why);
            var open = identity.IndexOf('(', StringComparison.Ordinal);
            var dot = identity.LastIndexOf('.', open);
            var type = typeof(object).Assembly.GetType(identity[..dot]) ?? Type.GetType(identity[..dot])!;
            var memberName = identity[(dot + 1)..open];
            if (memberName == "ctor") {
                await Assert.That(type.GetConstructor(Type.EmptyTypes)).IsNotNull().Because(why);
                continue;
            }
            var overloads = type.GetMethods().Count(m => m.Name == memberName);
            await Assert.That(overloads).IsEqualTo(1).Because(why);
        }
    }

    [Test]
    public async Task Comparer_FailsAChangedEntry_FailsAMissingEntry_ListsAnAddedEntry() {
        (string, string)[] baseline = [("a", "  errors: 0\n  X.M(Int32)\n"), ("b", "  errors: 0\n  X.N(Int32)\n"), ("c", "  errors: 0\n  X.O(Int32)\n")];
        (string, string)[] run = [("a", "  errors: 0\n  X.M(Int64)\n"), ("c", "  errors: 0\n  X.O(Int32)\n"), ("d", "  errors: 0\n  X.P(Int32)\n")];
        var result = Compare(baseline, run);
        await Assert.That(result.Changed).IsEquivalentTo(["a"]);
        await Assert.That(result.Missing).IsEquivalentTo(["b"]);
        await Assert.That(result.Added).IsEquivalentTo(["d"]);
        await Assert.That(result.Matched).IsEqualTo(1);
        // Only an added entry: nothing to fail on.
        var onlyAdded = Compare(baseline, [.. baseline, ("e", "  errors: 0\n")]);
        await Assert.That(onlyAdded.Changed).IsEmpty();
        await Assert.That(onlyAdded.Missing).IsEmpty();
        await Assert.That(onlyAdded.Added).IsEquivalentTo(["e"]);
        await Assert.That(onlyAdded.Matched).IsEqualTo(3);
    }

    [Test]
    public async Task ParseAndFormat_RoundTrip() {
        (string, string)[] entries = [("a b", "  errors: 0\n  X.M(Int32)\n"), ("c", "  status: exception InvalidOperationException\n")];
        await Assert.That(Parse(Format(entries))).IsEquivalentTo(entries);
    }

    [Test]
    public async Task Sweep_CoversEnoughSites_ToBeAnInstrument() {
        var run = Sweep.Value;
        var identities = run.Sum(static e => e.Body.Split('\n').Count(static l => l.StartsWith("  ", StringComparison.Ordinal) && !l.StartsWith("  errors:", StringComparison.Ordinal) && !l.StartsWith("  status:", StringComparison.Ordinal)));
        await Assert.That(run.Count(static e => e.Key.StartsWith("poly ", StringComparison.Ordinal))).IsGreaterThan(40);
        await Assert.That(run.Count(static e => e.Key.StartsWith("csharp ", StringComparison.Ordinal))).IsGreaterThan(20);
        await Assert.That(identities).IsGreaterThan(200);
    }

    private static List<(string Key, string Body)> Run() {
        var entries = new List<(string Key, string Body)>();
        foreach (var (name, source) in PolyDocuments())
            entries.Add(($"poly {name}", SweepPoly(source)));
        var ordinals = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (source, unit) in NodeFactCorpus.Units) {
            // The printed goldens name types a sibling golden declares (Order in OrderItem.cs), and whether those resolve
            // depends on what the run has already registered: the same unit threw alone and analyzed in the full suite.
            // The domains they print are swept above, from their .poly sources.
            if (source.StartsWith(GoldenPrefix, StringComparison.Ordinal))
                continue;
            // A unit is its source path and its ordinal within that source, never a position in the whole corpus.
            var separator = source.IndexOf(": ", StringComparison.Ordinal);
            var path = separator > 0 ? source[..separator] : "?";
            var ordinal = ordinals.GetValueOrDefault(path);
            ordinals[path] = ordinal + 1;
            var key = $"csharp {path} #{ordinal}";
            if (ExplainedExclusions.Any(entry => string.Equals(entry.Key, key, StringComparison.Ordinal)))
                continue;
            entries.Add((key, SweepCSharp(unit)));
        }
        return entries;
    }

    private static IEnumerable<(string Name, string Source)> PolyDocuments() {
        var guideOrdinals = new Dictionary<string, int>(StringComparer.Ordinal);
        var root = GoldenDomains.RepoRoot;
        var files = Directory.EnumerateFiles(root, "*.poly", SearchOption.AllDirectories)
            .Where(path => !Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar)
                .Any(segment => SkippedDirectories.Contains(segment, StringComparer.Ordinal)))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Order(StringComparer.Ordinal);
        foreach (var relative in files)
            yield return ($"file {relative}", File.ReadAllText(Path.Combine(root, relative)));

        foreach (var (id, wrapper) in GuideBlocks.Wrappers().OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            yield return ($"wrapper {id}", GuideBlocks.Splice(wrapper, [""]).Text);

        var guide = GuideBlocks.Load();
        foreach (var block in guide.Blocks) {
            string composed;
            try {
                composed = (block.Marker is null ? GuideBlocks.Probe(block) : GuideBlocks.Compose(block, guide.Wrappers)).Text;
            }
            catch (InvalidOperationException) {
                composed = GuideBlocks.Probe(block).Text;
            }
            var firstLine = block.FirstLine.Length > 60 ? block.FirstLine[..60] : block.FirstLine;
            var ordinal = guideOrdinals.GetValueOrDefault(firstLine);
            guideOrdinals[firstLine] = ordinal + 1;
            yield return ($"guide {firstLine} #{ordinal}", composed);
        }
    }

    private static string SweepPoly(string source) {
        var text = new StringBuilder();
        try {
            var session = DomainSession.ForSource(DslFrontEnd.Instance, source, Seed, Catalog);
            var changes = DomainCompilation.WithSeed(new PolyDslParser(source, session).Parse(), Seed);
            var outcome = new DomainEvolution(TestCatalogs.Core, new Domain("_", [])).ApplyAndAnalyze(changes, session: session);
            if (!outcome.Succeeded) {
                var codes = outcome.Analysis.Diagnostics
                    .Where(static d => d.Severity == DiagnosticSeverity.Error)
                    .Select(static d => d.Code)
                    .Order(StringComparer.Ordinal);
                text.Append("  status: analysis-errors ").Append(string.Join(',', codes)).Append('\n');
                return text.ToString();
            }
            var compiled = session.Compile(outcome.Root, outcome.Analysis.RequireClean());
            AppendIdentities(text, compiled.VmAnalysis);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) {
            text.Append("  status: exception ").Append(ex.GetType().Name).Append('\n');
        }
        return text.ToString();
    }

    private static string SweepCSharp(Node unit) {
        var text = new StringBuilder();
        try {
            AppendIdentities(text, CSharpInterpreter.Analyze(unit));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) {
            text.Append("  status: exception ").Append(ex.GetType().Name).Append('\n');
        }
        return text.ToString();
    }

    private static void AppendIdentities(StringBuilder text, AnalysisResult analysis) {
        var errors = analysis.Diagnostics.Count(static d => d.Severity == DiagnosticSeverity.Error);
        text.Append("  errors: ").Append(errors).Append('\n');
        foreach (var site in analysis.GetCallSiteCatalog() ?? [])
            text.Append("  ").Append(site.Identity).Append('\n');
    }
}