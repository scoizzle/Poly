using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// #1696: an action handler with state/collection guards loads the entity once by route key with
/// the full action read plan; a guard miss is the entity action's Policy failure, never a filtered
/// load followed by a guardState projection and a second retry query. A read-only aggregate a guard
/// needs rides that one load as a scalar subquery the entity's facts method takes.
/// </summary>
public sealed class ActionHandlerSingleLoadTests {
    private const string GuardMiss = """
        domain GuardMiss
        uses sqlite

        Entry: internal entity key(Id) {
          Id: Text unique prefixed("ent_")
          code: Text default("")
          ledger: Ledger
        }

        Ledger: internal entity key(Id) {
          Id: Text unique prefixed("led_")
          status: Text default("open")
          entries: many Entry

          Add: internal action (label: Text)
            require Length(label) > 0
            require status is "open"
            require none entries where code == label
          {
            create in entries { code: label }
          }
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

    private static int CountOccurrences(string source, string value) {
        var count = 0;
        var index = source.IndexOf(value, StringComparison.Ordinal);
        while (index >= 0) {
            count++;
            index = source.IndexOf(value, index + value.Length, StringComparison.Ordinal);
        }
        return count;
    }

    [Test]
    public async Task GuardMissHandler_HasExactlyOneEntityLoadAndNoSecondQuery() {
        var source = FileSource(GuardMiss, "GuardMissHandlers.cs");
        var start = source.IndexOf("AddAsync(string id", StringComparison.Ordinal);
        var end = source.IndexOf("\n    }\n", start, StringComparison.Ordinal);
        var method = source[start..end];

        await Assert.That(CountOccurrences(method, ".SingleOrDefaultAsync")).IsEqualTo(1);
        await Assert.That(CountOccurrences(method, "_db.Ledgers")).IsEqualTo(1);
        await Assert.That(CountOccurrences(method, "DomainFailure.MissingTarget")).IsEqualTo(1);
        await Assert.That(method).DoesNotContain("AnyAsync");
        await Assert.That(CountOccurrences(method, "Select(")).IsEqualTo(1);
        await Assert.That(method).DoesNotContain("guardState");
        await Assert.That(method).DoesNotContain("GuardState");
        await Assert.That(method).DoesNotContain("AsSplitQuery");

        var query = method.IndexOf(".SingleOrDefaultAsync", StringComparison.Ordinal);
        var queryLine = method[method.LastIndexOf('\n', query)..method.IndexOf('\n', query)];
        await Assert.That(queryLine).Contains(".Select(x => new AddLoad(x, !x.Entries.Any(item0 => ");
        await Assert.That(queryLine).Contains("x => x.Id == id");
        await Assert.That(queryLine).DoesNotContain(".Include(");
        await Assert.That(queryLine).DoesNotContain("Status");

        await Assert.That(method).DoesNotContain("blocked by guard 'status");
        await Assert.That(method).DoesNotContain("blocked by guard 'none entries");
        await Assert.That(method).Contains("var result = entity.__AddWithFacts(label, new LedgerAddFacts(loaded.NoEntriesCode));");
        await Assert.That(method).Contains("if (!result.IsSuccess)");
        await Assert.That(source).DoesNotContain("GuardState");
    }
    private const string GuardAndBodyRead = """
        domain GuardBodyRead
        uses sqlite

        Entry: internal entity key(Id) {
          Id: Text unique prefixed("ent_")
          code: Text default("")
          ledger: Ledger
        }

        Ledger: internal entity key(Id) {
          Id: Text unique prefixed("led_")
          status: Text default("open")
          entries: many Entry

          Inspect: internal action (label: Text)
            require none entries where code == label
          {
            if (count entries > 0) { assign status to "nonempty" }
          }

          Grow: internal action (label: Text)
            require none entries where code == label
          {
            if (count entries > 0) { create in entries { code: label } }
          }
        }
        """;

    [Test]
    public async Task GuardOnlyCollection_IsProjected_ButBodyCollectionChange_KeepsFullInclude() {
        var guardOnly = FileSource(GuardMiss, "GuardMissHandlers.cs");
        var add = guardOnly[guardOnly.IndexOf("AddAsync(string id", StringComparison.Ordinal)..];
        add = add[..add.IndexOf("\n    }\n", StringComparison.Ordinal)];
        await Assert.That(add).Contains(".Select(x => new AddLoad(x, !x.Entries.Any(");
        await Assert.That(add).DoesNotContain(".Include(");

        var bodyRead = FileSource(GuardAndBodyRead, "GuardBodyReadHandlers.cs");
        // A body condition over a collection no effect changes is projected like the guard; `count entries > 0` only
        // asks for emptiness, so it is an EXISTS, not a COUNT.
        var inspect = bodyRead[bodyRead.IndexOf("InspectAsync(string id", StringComparison.Ordinal)..];
        inspect = inspect[..inspect.IndexOf("\n    }\n", StringComparison.Ordinal)];
        await Assert.That(inspect).Contains(", x.Entries.Any())");
        await Assert.That(inspect).DoesNotContain(".Count");
        await Assert.That(inspect).Contains("var result = entity.__InspectWithFacts(label, new LedgerInspectFacts(loaded.NoEntriesCode, loaded.AnyEntries));");
        await Assert.That(inspect).DoesNotContain(".Include(");
        // A body that changes the collection it reads loads it, and the entity method computes every aggregate
        // over those rows: no redundant subquery.
        var grow = bodyRead[bodyRead.IndexOf("GrowAsync(string id", StringComparison.Ordinal)..];
        grow = grow[..grow.IndexOf("\n    }\n", StringComparison.Ordinal)];
        await Assert.That(grow).Contains(".Include(x => x.Entries)");
        await Assert.That(grow).DoesNotContain(".Include(x => x.Entries.Where(");
        await Assert.That(grow).DoesNotContain("Select(");
        await Assert.That(grow).Contains("var result = entity.Grow(label);");
    }

}
