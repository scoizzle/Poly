using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// Synthetic adaptive split: one collection branch stays single, two unbounded branches use
/// AsSplitQuery, and QueryShapePlanner's bounded/wide/deep thresholds decide the rest.
/// </summary>
public sealed class AdaptiveSplitIntegrationTests {
    private const string Fixture = """
        domain SplitLab
        uses sqlite

        Entry: public entity key(Id) {
          Id: Text unique prefixed("ent_")
          score: Number default(0)
          parent: Parent
          Touch: public action () { assign score to score + 1 }
        }

        Note: public entity key(Id) {
          Id: Text unique prefixed("not_")
          score: Number default(0)
          parent: Parent
          Touch: public action () { assign score to score + 1 }
        }

        Parent: public entity key(Id) {
          Id: Text unique prefixed("par_")
          total: Number default(0)
          entries: many Entry
          notes: many Note

          One: public action () {
            for e in entries { invoke e.Touch }
          }

          Two: public action () {
            for e in entries { invoke e.Touch }
            for n in notes { invoke n.Touch }
          }
        }
        """;

    private static string HandlerSource() {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(Fixture, CompileMode.All, DbmsPack.Sqlite);
        if (!result.Success)
            throw new InvalidOperationException(result.Errors is null ? "compile failed" : string.Join("; ", result.Errors));
        return result.Files!.Single(file => file.FileName == "SplitLabHandlers.cs").Source;
    }

    private static string MethodSource(string source, string signature) {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        if (start < 0)
            throw new InvalidOperationException($"Could not locate {signature}.");
        var end = source.IndexOf("\n    }\n", start, StringComparison.Ordinal);
        return source[start..(end < 0 ? source.Length : end)];
    }

    [Test]
    public async Task OneCollectionBranch_IsSingleQuery_TwoUnboundedBranches_AreSplitQuery() {
        var source = HandlerSource();
        var one = MethodSource(source, "OneAsync(string id");
        var two = MethodSource(source, "TwoAsync(string id");
        await Assert.That(one).Contains(".Include(x => x.Entries)");
        await Assert.That(one).DoesNotContain(".Include(x => x.Notes)");
        await Assert.That(one).DoesNotContain("AsSplitQuery");
        await Assert.That(two).Contains(".Include(x => x.Entries)");
        await Assert.That(two).Contains(".Include(x => x.Notes)");
        await Assert.That(two).Contains(".AsSplitQuery()");
    }

    [Test]
    public async Task QueryShapePlanner_BoundedTinyBranchesStaySingle_WideOrDeepOrLargerSplit() {
        await Assert.That(QueryShapePlanner.ShouldSplit(0, [], 1, 1)).IsFalse();
        await Assert.That(QueryShapePlanner.ShouldSplit(1, [null], 1, 1)).IsFalse();
        await Assert.That(QueryShapePlanner.ShouldSplit(2, [null, null], 1, 1)).IsTrue();
        await Assert.That(QueryShapePlanner.ShouldSplit(2, [1, 1], 1, 16)).IsFalse();
        await Assert.That(QueryShapePlanner.ShouldSplit(2, [4, 5], 1, 1)).IsTrue();
        await Assert.That(QueryShapePlanner.ShouldSplit(2, [8, 8], 2, 8)).IsTrue();
        await Assert.That(QueryShapePlanner.ShouldSplit(2, [2, 2], 1, 129)).IsTrue();
    }
}
