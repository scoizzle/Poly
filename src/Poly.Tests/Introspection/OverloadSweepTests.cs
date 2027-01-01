using System.Text;

using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Http;
using Poly.Extensions.Storage.Sqlite;
using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;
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
        ("poly file demo/invoicing/invoicing.poly",
         "  System.DateTime.get_UtcNow()\n  System.Collections.ICollection.get_Count()\n",
         "  System.Collections.ICollection.get_Count()\n  System.DateTime.get_UtcNow()\n",
         "Wave 4 aggregate facts compute the count guard in the action facts wrapper before the body's temporal Now call; both call sites bind the same single overload."),
        ("poly file docs/missions/evolve-2026-10-13/library.poly",
         "  System.DateTime.get_UtcNow()\n  System.DateOnly.FromDateTime(System.DateTime)\n  System.DateOnly.AddDays(System.Int32)\n  System.Collections.ICollection.get_Count()\n",
         "  System.Collections.ICollection.get_Count()\n  System.DateTime.get_UtcNow()\n  System.DateOnly.FromDateTime(System.DateTime)\n  System.DateOnly.AddDays(System.Int32)\n",
         "Wave 4 aggregate facts compute the count guard in the action facts wrapper before the body's temporal Today calls; both call sites bind the same single overload."),

        ("poly file docs/missions/evolve-2026-10-13/library.poly",
         "  System.String.Concat(System.String,System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "",
         "Subscription runtime support no longer emits the old runtime-support string concat/exception sequence before the action guards."),
        ("poly file docs/missions/evolve-2026-10-13/library.poly",
         "  System.ArgumentException.ctor(System.String,System.String)\n",
         "  System.ArgumentException.ctor(System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "Subscription runtime support orders the shared state guard exception after the argument guard; identical overloads bind at both sites."),
        ("poly file docs/missions/evolve-2026-10-13/smarthome.poly",
         "  System.String.Concat(System.String,System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "",
         "Subscription runtime support no longer emits the old runtime-support string concat/exception sequence before the action guards."),
        ("poly file docs/missions/evolve-2026-10-13/smarthome.poly",
         "  System.ArgumentException.ctor(System.String,System.String)\n",
         "  System.ArgumentException.ctor(System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "Subscription runtime support orders the shared state guard exception after the argument guard; identical overloads bind at both sites."),
        ("poly file docs/missions/evolve-2026-10-14/jobqueue.poly",
         "  System.String.Concat(System.String,System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "",
         "Subscription runtime support no longer emits the old runtime-support string concat/exception sequence before the action guards."),
        ("poly file docs/missions/evolve-2026-10-14/jobqueue.poly",
         "  System.ArgumentException.ctor(System.String,System.String)\n",
         "  System.ArgumentException.ctor(System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "Subscription runtime support orders the shared state guard exception after the argument guard; identical overloads bind at both sites."),
        ("poly file docs/missions/evolve-2026-10-14/notifications.poly",
         "  System.String.Concat(System.String,System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "",
         "Subscription runtime support no longer emits the old runtime-support string concat/exception sequence before the action guards."),
        ("poly file docs/missions/evolve-2026-10-14/notifications.poly",
         "  System.ArgumentException.ctor(System.String,System.String)\n",
         "  System.ArgumentException.ctor(System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "Subscription runtime support orders the shared state guard exception after the argument guard; identical overloads bind at both sites."),
        ("poly file docs/probes/dogfood/crm.poly",
         "  System.String.Concat(System.String,System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "",
         "Subscription runtime support no longer emits the old runtime-support string concat/exception sequence before the action guards."),
        ("poly file docs/probes/dogfood/crm.poly",
         "  System.ArgumentException.ctor(System.String,System.String)\n",
         "  System.ArgumentException.ctor(System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "Subscription runtime support orders the shared state guard exception after the argument guard; identical overloads bind at both sites."),
        ("poly file docs/probes/dogfood/hotel.poly",
         "  System.String.Concat(System.String,System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "",
         "Subscription runtime support no longer emits the old runtime-support string concat/exception sequence before the action guards."),
        ("poly file docs/probes/dogfood/hotel.poly",
         "  System.ArgumentException.ctor(System.String,System.String)\n",
         "  System.ArgumentException.ctor(System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "Subscription runtime support orders the shared state guard exception after the argument guard; identical overloads bind at both sites."),
        ("poly file docs/probes/dogfood/peer-tracking-transition.poly",
         "  System.String.Concat(System.String,System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "",
         "Subscription runtime support no longer emits the old runtime-support string concat/exception sequence before the action guards."),
        ("poly file docs/probes/dogfood/peer-tracking-transition.poly",
         "  System.ArgumentException.ctor(System.String,System.String)\n",
         "  System.ArgumentException.ctor(System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "Subscription runtime support orders the shared state guard exception after the argument guard; identical overloads bind at both sites."),
        ("poly file docs/probes/dogfood/university.poly",
         "  System.String.Concat(System.String,System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "",
         "Subscription runtime support no longer emits the old runtime-support string concat/exception sequence before the action guards."),
        ("poly file docs/probes/dogfood/university.poly",
         "  System.ArgumentException.ctor(System.String,System.String)\n",
         "  System.ArgumentException.ctor(System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "Subscription runtime support orders the shared state guard exception after the argument guard; identical overloads bind at both sites."),
        ("poly file docs/probes/fleet-eval/12-mcp/mcp-library.poly",
         "  System.String.Concat(System.String,System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "",
         "Subscription runtime support no longer emits the old runtime-support string concat/exception sequence before the action guards."),
        ("poly file docs/probes/fleet-eval/12-mcp/mcp-library.poly",
         "  System.ArgumentException.ctor(System.String,System.String)\n",
         "  System.ArgumentException.ctor(System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "Subscription runtime support orders the shared state guard exception after the argument guard; identical overloads bind at both sites."),
        ("poly file docs/probes/grep-2026-10-17/grep.poly",
         "  System.String.Concat(System.String,System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "",
         "Subscription runtime support no longer emits the old runtime-support string concat/exception sequence before the action guards."),
        ("poly file docs/probes/grep-2026-10-17/grep.poly",
         "  System.ArgumentException.ctor(System.String,System.String)\n",
         "  System.ArgumentException.ctor(System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "Subscription runtime support orders the shared state guard exception after the argument guard; identical overloads bind at both sites."),
        ("poly file docs/probes/scratch-2026-10-14/banking.poly",
         "  System.String.Concat(System.String,System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "",
         "Subscription runtime support no longer emits the old runtime-support string concat/exception sequence before the action guards."),
        ("poly file docs/probes/scratch-2026-10-14/banking.poly",
         "  System.ArgumentException.ctor(System.String,System.String)\n",
         "  System.ArgumentException.ctor(System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "Subscription runtime support orders the shared state guard exception after the argument guard; identical overloads bind at both sites."),
        ("poly file docs/probes/scratch-2026-10-14/fleet.poly",
         "  System.String.Concat(System.String,System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "",
         "Subscription runtime support no longer emits the old runtime-support string concat/exception sequence before the action guards."),
        ("poly file docs/probes/scratch-2026-10-14/fleet.poly",
         "  System.ArgumentException.ctor(System.String,System.String)\n",
         "  System.ArgumentException.ctor(System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "Subscription runtime support orders the shared state guard exception after the argument guard; identical overloads bind at both sites."),
        ("poly file docs/probes/scratch-2026-10-14/gym.poly",
         "  System.String.Concat(System.String,System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "",
         "Subscription runtime support no longer emits the old runtime-support string concat/exception sequence before the action guards."),
        ("poly file docs/probes/scratch-2026-10-14/gym.poly",
         "  System.ArgumentException.ctor(System.String,System.String)\n",
         "  System.ArgumentException.ctor(System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "Subscription runtime support orders the shared state guard exception after the argument guard; identical overloads bind at both sites."),
        ("poly file docs/probes/scratch-2026-10-14/insurance.poly",
         "  System.String.Concat(System.String,System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "",
         "Subscription runtime support no longer emits the old runtime-support string concat/exception sequence before the action guards."),
        ("poly file docs/probes/scratch-2026-10-14/insurance.poly",
         "  System.ArgumentException.ctor(System.String,System.String)\n",
         "  System.ArgumentException.ctor(System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "Subscription runtime support orders the shared state guard exception after the argument guard; identical overloads bind at both sites."),
        ("poly file docs/probes/scratch-2026-10-14/logistics.poly",
         "  System.String.Concat(System.String,System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "",
         "Subscription runtime support no longer emits the old runtime-support string concat/exception sequence before the action guards."),
        ("poly file docs/probes/scratch-2026-10-14/logistics.poly",
         "  System.ArgumentException.ctor(System.String,System.String)\n",
         "  System.ArgumentException.ctor(System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "Subscription runtime support orders the shared state guard exception after the argument guard; identical overloads bind at both sites."),
        ("poly file docs/probes/scratch-2026-10-14/payroll.poly",
         "  System.String.Concat(System.String,System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "",
         "Subscription runtime support no longer emits the old runtime-support string concat/exception sequence before the action guards."),
        ("poly file docs/probes/scratch-2026-10-14/payroll.poly",
         "  System.ArgumentException.ctor(System.String,System.String)\n",
         "  System.ArgumentException.ctor(System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "Subscription runtime support orders the shared state guard exception after the argument guard; identical overloads bind at both sites."),
        ("poly file docs/probes/scratch-2026-10-14/roastery.poly",
         "  System.String.Concat(System.String,System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "",
         "Subscription runtime support no longer emits the old runtime-support string concat/exception sequence before the action guards."),
        ("poly file docs/probes/scratch-2026-10-14/roastery.poly",
         "  System.ArgumentException.ctor(System.String,System.String)\n",
         "  System.ArgumentException.ctor(System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "Subscription runtime support orders the shared state guard exception after the argument guard; identical overloads bind at both sites."),
        ("poly file src/Poly.RestApi/library.poly",
         "  System.String.Concat(System.String,System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "",
         "Subscription runtime support no longer emits the old runtime-support string concat/exception sequence before the action guards."),
        ("poly file src/Poly.RestApi/library.poly",
         "  System.ArgumentException.ctor(System.String,System.String)\n",
         "  System.ArgumentException.ctor(System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "Subscription runtime support orders the shared state guard exception after the argument guard; identical overloads bind at both sites."),
        ("poly guide Pending: stage { #0",
         "  System.String.Concat(System.String,System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "",
         "Subscription runtime support no longer emits the old runtime-support string concat/exception sequence before the action guards."),
        ("poly guide Pending: stage { #0",
         "  System.ArgumentException.ctor(System.String,System.String)\n",
         "  System.ArgumentException.ctor(System.String,System.String)\n  System.InvalidOperationException.ctor(System.String)\n",
         "Subscription runtime support orders the shared state guard exception after the argument guard; identical overloads bind at both sites."),
        ("csharp src/Poly.Tests/Interpretation/CSharpGeneratorTests.cs #9",
         "  errors: 3\n",
         "  errors: 1\n",
         "checked/unchecked expressions now fold to a checked cast or their operand instead of an unresolved invocation of a variable named checked/unchecked; the remaining errors are the snippet's surrounding context."),
        ("csharp src/Poly.Tests/Interpretation/CSharpGeneratorTests.cs #10",
         "  errors: 3\n",
         "  errors: 1\n",
         "checked/unchecked expressions now fold to a checked cast or their operand instead of an unresolved invocation of a variable named checked/unchecked; the remaining errors are the snippet's surrounding context."),
        ("csharp src/Poly.Tests/Interpretation/CSharpGeneratorTests.cs #11",
         "  errors: 3\n",
         "  errors: 1\n",
         "checked/unchecked expressions now fold to a checked cast or their operand instead of an unresolved invocation of a variable named checked/unchecked; the remaining errors are the snippet's surrounding context."),
        ("csharp src/Poly.Tests/Interpretation/CSharpGeneratorTests.cs #14",
         "  errors: 3\n",
         "  errors: 1\n",
         "checked/unchecked expressions now fold to a checked cast or their operand instead of an unresolved invocation of a variable named checked/unchecked; the remaining errors are the snippet's surrounding context."),
        ("csharp src/Poly.Tests/Interpretation/CSharpGeneratorTests.cs #91",
         "  errors: 3\n",
         "  errors: 1\n",
         "checked/unchecked expressions now fold to a checked cast or their operand instead of an unresolved invocation of a variable named checked/unchecked; the remaining errors are the snippet's surrounding context."),
        ("csharp src/Poly.Tests/Interpretation/Vm/Abi/ValueCastTests.cs #12",
         "  errors: 4\n",
         "  errors: 2\n",
         "checked/unchecked expressions now fold to a checked cast or their operand instead of an unresolved invocation of a variable named checked/unchecked; the remaining errors are the snippet's surrounding context."),
        ("csharp src/Poly.Tests/Interpretation/Vm/Abi/ValueCastTests.cs #13",
         "  errors: 4\n",
         "  errors: 2\n",
         "checked/unchecked expressions now fold to a checked cast or their operand instead of an unresolved invocation of a variable named checked/unchecked; the remaining errors are the snippet's surrounding context."),
    ];

    /// <summary>
    /// Identities a slice adds at new call sites, where nothing rebinds: each method has exactly one overload, so the
    /// line can only appear, never change winner. The run drops these lines before comparing, so every baseline entry is
    /// still compared on what it had; a changed winner anywhere still fails. Each row names its slice and is pinned below.
    /// </summary>
    private static readonly (string Identity, string Why)[] ExplainedAdditions = [
        ("System.Collections.IList.Clear()",
         "Action rollback list restore clears a captured list snapshot at a new generated site."),
        ("System.Collections.IList.RemoveAt(System.Int32)",
         "Action rollback list restore removes a trailing list entry at a new generated site."),
        ("System.Collections.Generic.List`1[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].get_Count()",
         "Action rollback list restore reads the list count at a new generated site."),
        ("System.Nullable`1[[System.Int32, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].get_Value()",
         "Action rollback list restore reads the captured optional count at a new generated site."),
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
        ("System.String.IsNullOrWhiteSpace(System.String)",
         "#1504 slice 2: the generated Poly.Runtime.Principal constructor validates its id at a new support-scaffold site."),
        ("System.Collections.Generic.List`1[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].ctor()",
         "#1504 slice 2: Poly.Runtime.Principal.CopyRoles copies roles into a new List<string>."),
        ("System.Collections.Generic.List`1[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].Add(System.String)",
         "#1504 slice 2: Poly.Runtime.Principal.CopyRoles adds each role to its copied list."),
        ("System.Collections.Generic.Dictionary`2[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e],[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].ctor()",
         "#1504 slice 2: Poly.Runtime.Principal.CopyClaims copies claims into a new Dictionary<string,string>."),
        ("System.Collections.Generic.Dictionary`2[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e],[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].Add(System.String,System.String)",
         "#1504 slice 2: Poly.Runtime.Principal.CopyClaims adds each claim to its copied dictionary."),
        ("System.Collections.Generic.KeyValuePair`2[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e],[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].get_Key()",
         "#1504 slice 2: Poly.Runtime.Principal.CopyClaims reads each claim key while copying."),
        ("System.Collections.Generic.KeyValuePair`2[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e],[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].get_Value()",
         "#1504 slice 2: Poly.Runtime.Principal.CopyClaims reads each claim value while validating and copying."),
        ("System.Collections.ICollection.get_Count()",
         "Action rollback list restore reads the list count through ICollection at new generated sites."),
        ("System.Collections.Generic.HashSet`1[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].Add(System.String)",
         "Action rollback set restore copies a captured set at new generated sites."),
        ("System.Globalization.CultureInfo.get_InvariantCulture()",
         "#1982: DomainFailure.Templated renders the default message in the invariant culture, so the first site moves earlier in the support scaffold."),
        ("System.Array.get_Length()",
         "#1982: Poly.Runtime.FailureMessageFormat walks the captured message arguments at a new support-scaffold site."),
    ];

    /// <summary>
    /// #1982: the support scaffold's <c>Poly.Runtime.FailureMessageFormat</c> (the closed placeholder formatter every
    /// module carries) adds sites of these overloaded members. A line is dropped from a run entry only when that
    /// baseline entry lacks it, so an entry that already bound the member still compares every one of its sites'
    /// winners. Pinned below.
    /// </summary>
    private static readonly string[] FailureMessageFormatIdentities = [
        "System.String.Substring(System.Int32,System.Int32)",
        "System.String.Substring(System.Int32)",
        "System.String.CompareOrdinal(System.String,System.Int32,System.String,System.Int32,System.Int32)",
        "System.Math.Min(System.Int32,System.Int32)",
        "System.String.IndexOf(System.String,System.StringComparison)",
        "System.String.IndexOf(System.String,System.Int32,System.StringComparison)",
        "System.String.StartsWith(System.String,System.StringComparison)",
        "System.String.EndsWith(System.String,System.StringComparison)",
        "System.Char.IsDigit(System.String,System.Int32)",
        "System.String.Format(System.IFormatProvider,System.String,System.Object)",
        "System.String.Trim()",
    ];

    private static string WithoutNewFailureMessageFormatSites(string runBody, string? baselineBody) {
        if (baselineBody is null)
            return runBody;
        var baselineLines = baselineBody.Split('\n').ToHashSet(StringComparer.Ordinal);
        return string.Join('\n', runBody.Split('\n')
            .Where(line => baselineLines.Contains(line) || !FailureMessageFormatIdentities.Any(identity => line == "  " + identity)));
    }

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

    private static readonly (string Key, string Why)[] ExplainedRemovals = [];

    /// <summary>
    /// #1619 removed the generated <c>InMemoryStoragePort</c>/TrackKey journal from the runtime support
    /// scaffold; its HashSet/Monitor call sites disappear from every poly module analysis that included
    /// the scaffold. The unique probe is now the host live-instance check, so no domain loses a winner.
    /// </summary>
    private static readonly string[] RemovedStoragePortJournalIdentities = [
        "System.Object.ctor()",
        "System.StringComparer.get_Ordinal()",
        "System.Collections.Generic.HashSet`1[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].ctor(System.Collections.Generic.IEqualityComparer`1[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]])",
        "System.Threading.Monitor.Enter(System.Object)",
        "System.Collections.Generic.HashSet`1[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].Contains(System.String)",
        "System.Threading.Monitor.Exit(System.Object)",
        "System.Collections.Generic.HashSet`1[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].Add(System.String)",
        "System.Collections.Generic.HashSet`1[[System.String, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]].Remove(System.String)",
    ];

    private static string WithoutExplainedRemovals(string key, string body, string? runBody = null) {
        var explained = ExplainedRemovals.Any(entry => string.Equals(entry.Key, key, StringComparison.Ordinal));
        var runLines = runBody?.Split('\n').ToHashSet(StringComparer.Ordinal);
        return string.Concat(body.Split('\n')
            .Where(line => {
                if (RemovedStoragePortJournalIdentities.Any(identity => line == "  " + identity))
                    return runLines is not null && runLines.Contains(line);
                return !(explained && DeferralQueueListIdentities.Any(identity => line == "  " + identity));
            })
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
    private static readonly (string Identity, string Why)[] ExplainedOverloadedAdditions = [];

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
        var runBodies = run.ToDictionary(static e => e.Key, static e => e.Body, StringComparer.Ordinal);
        baseline = [.. baseline.Select(e => (e.Key, WithoutExplainedRemovals(e.Key, WithoutExplainedAdditions(e.Body), runBodies[e.Key])))];
        var baselineBodies = baseline.ToDictionary(static e => e.Key, static e => e.Body, StringComparer.Ordinal);
        run = [.. run.Select(e => (e.Key, WithoutNewFailureMessageFormatSites(e.Body, baselineBodies.GetValueOrDefault(e.Key))))];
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
        await Assert.That(WithoutExplainedAdditions("  errors: 0\n  X.M(Int32)\n"))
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

    // Each formatter identity is a real new site of the run, and the filter keeps a line its baseline entry already has.
    [Test]
    public async Task FailureMessageFormatIdentities_AreNewSites_AndKeepAnExistingSite() {
        var run = Sweep.Value;
        var baseline = Parse((await File.ReadAllTextAsync(BaselinePath())).Replace("\r\n", "\n"))
            .ToDictionary(static e => e.Key, static e => e.Body, StringComparer.Ordinal);
        foreach (var identity in FailureMessageFormatIdentities)
            await Assert.That(run.Any(e => baseline.TryGetValue(e.Key, out var before)
                && e.Body.Split('\n').Contains("  " + identity)
                && !before.Split('\n').Contains("  " + identity))).IsTrue().Because(identity);
        var line = "  " + FailureMessageFormatIdentities[0];
        await Assert.That(WithoutNewFailureMessageFormatSites("  errors: 0\n" + line, "  errors: 0\n" + line)).IsEqualTo("  errors: 0\n" + line);
        await Assert.That(WithoutNewFailureMessageFormatSites("  errors: 0\n" + line, "  errors: 0")).IsEqualTo("  errors: 0");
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