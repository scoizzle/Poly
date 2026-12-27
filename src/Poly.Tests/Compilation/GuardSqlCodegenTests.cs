using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// #1633/#1623: parameter-only guards stay in C# before any EF predicate (a null string returns
/// Required), state guards reconstruct the exact first failure from one projection read, and the
/// generated handler has no per-guard AnyAsync fallback chain.
/// </summary>
public sealed class GuardSqlCodegenTests {
    private const string GuardClient = """
        domain GuardClient
        uses sqlite

        Entry: entity key(Id) {
          Id: Text unique prefixed("ent_")
          code: Text default("")
          ledger: Ledger
        }

        Ledger: entity key(Id) {
          Id: Text unique prefixed("led_")
          status: Text default("open")
          entries: many Entry

          AddBefore: action (label: Text)
            require Length(label) > 0
            require status is "open"
            require none entries where code == label
          {
            create in entries { code: label }
          }

          AddAfter: action (label: Text)
            require status is "open"
            require Length(label) > 0
            require none entries where code == label
          {
            create in entries { code: label }
          }
        }
        """;

    private const string GuardEnum = """
        domain GuardEnum
        uses sqlite

        Mode: enum { Open, Closed }

        Entry: entity key(Id) {
          Id: Text unique prefixed("ent_")
          code: Text default("")
          ledger: Ledger
        }

        Ledger: entity key(Id) {
          Id: Text unique prefixed("led_")
          entries: many Entry

          AddEnum: action (mode: Mode, tag: Text)
            require mode == Open
            require tag == "admin"
            require none entries where code == tag
          {
            create in entries { code: tag }
          }
        }
        """;

    private const string ConstGuard = """
        domain ConstGuard
        uses sqlite

        Entry: entity {
          code: Text default("")
          ledger: Ledger
        }

        Ledger: entity key(Id) {
          Id: Text unique prefixed("led_")
          entries: many Entry

          Add: action (label: Text)
            require none entries where code == label
            require false
          {
            create in entries { code: label }
          }
        }
        """;

    private static string HandlerSource(string dsl, string fileName) {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(dsl, CompileMode.All, DbmsPack.Sqlite);
        if (!result.Success)
            throw new InvalidOperationException(result.Errors is null ? "compile failed" : string.Join("; ", result.Errors));
        return result.Files!.Single(file => file.FileName == fileName).Source;
    }

    private static string MethodSource(string source, string signature, string nextSignature) {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        if (start < 0)
            throw new InvalidOperationException($"Could not locate {signature}.");
        var end = source.IndexOf(nextSignature, start, StringComparison.Ordinal);
        return source[start..(end < 0 ? source.Length : end)];
    }

    [Test]
    public async Task ClientGuard_EvaluatedBeforeQuery_AndStateFailureUsesOneProjectionWithoutAnyAsyncChain() {
        var source = HandlerSource(GuardClient, "GuardClientHandlers.cs");
        var addBefore = MethodSource(source, "AddBeforeAsync(string id", "\n    }\n");
        var addAfter = MethodSource(source, "AddAfterAsync(string id", "\n    }\n");

        foreach (var method in new[] { addBefore, addAfter }) {
            await Assert.That(method).DoesNotContain("AnyAsync");
            var required = method.IndexOf("DomainFailure.Required(\"'label' is required.\", \"Ledger.", StringComparison.Ordinal);
            var query = method.IndexOf(".SingleOrDefaultAsync", StringComparison.Ordinal);
            await Assert.That(required).IsGreaterThanOrEqualTo(0);
            await Assert.That(query).IsGreaterThan(required);
            var firstQueryLine = method[query..method.IndexOf('\n', query)];
            await Assert.That(firstQueryLine).DoesNotContain("label.Length");
        }

        await Assert.That(addBefore).Contains("if (!(label.Length > 0))");
        var addBeforeLength = addBefore.IndexOf("if (!(label.Length > 0))", StringComparison.Ordinal);
        await Assert.That(addBeforeLength).IsLessThan(addBefore.IndexOf(".SingleOrDefaultAsync", StringComparison.Ordinal));
        await Assert.That(addBefore).Contains("Select(x => new LedgerAddBeforeGuardState(");
        await Assert.That(addBefore).Contains("if (!guardState.G0)");
        await Assert.That(source).Contains("private sealed record LedgerAddBeforeGuardState(bool G0, bool G1);");

        // The state guard precedes the parameter guard: the projected state is checked first, then
        // the client guard, then the next projected state guard.
        var afterQuery = addAfter.IndexOf("Select(x => new LedgerAddAfterGuardState(", StringComparison.Ordinal);
        var afterStatus = addAfter.IndexOf("if (!guardState.G0)", afterQuery, StringComparison.Ordinal);
        var afterLength = addAfter.IndexOf("if (!(label.Length > 0))", afterQuery, StringComparison.Ordinal);
        var afterCollection = addAfter.IndexOf("if (!guardState.G1)", afterQuery, StringComparison.Ordinal);
        await Assert.That(afterQuery).IsGreaterThanOrEqualTo(0);
        await Assert.That(afterStatus).IsGreaterThan(afterQuery);
        await Assert.That(afterLength).IsGreaterThan(afterStatus);
        await Assert.That(afterCollection).IsGreaterThan(afterLength);
    }

    [Test]
    public async Task ClientGuard_EnumAndEqualityPredicates_AreCSharpBeforeTheCollectionSqlGuard() {
        var source = HandlerSource(GuardEnum, "GuardEnumHandlers.cs");
        var method = MethodSource(source, "AddEnumAsync(string id", "\n    }\n");
        await Assert.That(method).DoesNotContain("AnyAsync");
        await Assert.That(method).Contains("if (mode != Mode.Open)");
        await Assert.That(method).Contains("if (tag != \"admin\")");
        var query = method.IndexOf(".SingleOrDefaultAsync", StringComparison.Ordinal);
        var queryLine = method[query..method.IndexOf('\n', query)];
        await Assert.That(queryLine).DoesNotContain("Mode.Open");
        await Assert.That(queryLine).DoesNotContain("\"admin\"");
        var modeAt = method.IndexOf("if (mode != Mode.Open)", StringComparison.Ordinal);
        var tagAt = method.IndexOf("if (tag != \"admin\")", StringComparison.Ordinal);
        await Assert.That(modeAt).IsGreaterThanOrEqualTo(0);
        await Assert.That(tagAt).IsGreaterThan(modeAt);
        await Assert.That(query).IsGreaterThan(tagAt);
        await Assert.That(method).Contains("bool? guardState = await");
        await Assert.That(method).Contains("if (!guardState.Value)");
    }

    [Test]
    public async Task ConstantFalseClientGuard_AfterCollectionGuard_EmitsNoUnreachableCode() {
        var diagnostics = EfModel.WarningsAsErrors(ConstGuard, "ConstGuard");
        await Assert.That(diagnostics).IsEmpty();

        var source = HandlerSource(ConstGuard, "ConstGuardHandlers.cs");
        var method = MethodSource(source, "AddAsync(string id", "\n    }\n");
        var falseReturn = method.IndexOf("DomainFailure.Policy(\"'Add' blocked by guard 'false'.\"", StringComparison.Ordinal);
        await Assert.That(falseReturn).IsGreaterThanOrEqualTo(0);
        // The unconditional guard return closes the fallback block: no retry load or MissingTarget
        // check follows it as dead code.
        await Assert.That(method.IndexOf("DomainFailure.MissingTarget", falseReturn, StringComparison.Ordinal))
            .IsEqualTo(-1);
    }
}
