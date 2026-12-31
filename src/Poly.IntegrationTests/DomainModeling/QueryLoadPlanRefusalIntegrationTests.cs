using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// Slice 5: a guard/fact that cannot be lowered to SQL forces its referenced navigation paths to
/// stay row-hydrated. The generated handler loads the full collection instead of pruning it with a
/// fact projection or filtered include, so the entity method's in-memory fallback evaluates it.
/// </summary>
public sealed class QueryLoadPlanRefusalIntegrationTests {
    private const string Fixture = """
        domain QueryLoadRefusal
        uses sqlite

        Entry: public entity {
          Code: Text default("")
          due: Date
          score: Number default(0)
          ledger: Ledger
        }

        Ledger: public entity key(Id) {
          Id: Text unique prefixed("led_")
          entries: many Entry

          DateCompare(at: Date): action
            require none entries where due >= at
            require none entries where score > 0
          { }
        }
        """;

    private static string FileSource(string dsl, string fileName) {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(dsl, CompileMode.All, DbmsPack.Sqlite);
        if (!result.Success)
            throw new InvalidOperationException(result.Errors is null ? "compile failed" : string.Join("; ", result.Errors));
        return result.Files!.Single(file => file.FileName == fileName).Source;
    }

    private static string MethodSource(string source, string signature) {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        if (start < 0)
            throw new InvalidOperationException($"Could not locate {signature}.");
        var end = source.IndexOf("\n    }\n", start, StringComparison.Ordinal);
        return source[start..(end < 0 ? source.Length : end)];
    }

    [Test]
    public async Task RefusedGuard_LoadsReferencedCollectionInsteadOfPruningIt() {
        var handlers = FileSource(Fixture, "QueryLoadRefusalHandlers.cs");
        var method = MethodSource(handlers, "DateCompareAsync(string id");
        await Assert.That(method).Contains(".Include(x => x.Entries)");
        await Assert.That(method).DoesNotContain(".Select(x => new DateCompareLoad");
        await Assert.That(method).DoesNotContain("x.Entries.Any(");
        await Assert.That(method).DoesNotContain("x.Entries.Where(");
    }
}
