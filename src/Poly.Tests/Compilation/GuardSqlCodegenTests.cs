using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// #1633/#1623/#1696: parameter-only guards stay in C# before the single route-key entity load
/// (a null string returns Required), the entity action is the single state/collection guard
/// evaluator with the exact typed Policy failure, and the generated handler has no guardState
/// projection, no per-guard AnyAsync chain, and no guard-miss retry query.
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

    private static string FileSource(string dsl, string fileName) {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(dsl, CompileMode.All, DbmsPack.Sqlite);
        if (!result.Success)
            throw new InvalidOperationException(result.Errors is null ? "compile failed" : string.Join("; ", result.Errors));
        return result.Files!.Single(file => file.FileName == fileName).Source;
    }

    private static string HandlerSource(string dsl, string fileName) => FileSource(dsl, fileName);

    private static string MethodSource(string source, string signature, string nextSignature) {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        if (start < 0)
            throw new InvalidOperationException($"Could not locate {signature}.");
        var end = source.IndexOf(nextSignature, start, StringComparison.Ordinal);
        return source[start..(end < 0 ? source.Length : end)];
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
    public async Task ClientGuard_EvaluatedBeforeQuery_AndEntityActionEvaluatesStateAndCollectionGuards() {
        var source = FileSource(GuardClient, "GuardClientHandlers.cs");
        var ledgerSource = FileSource(GuardClient, "Ledger.cs");
        var addBefore = MethodSource(source, "AddBeforeAsync(string id", "\n    }\n");
        var addAfter = MethodSource(source, "AddAfterAsync(string id", "\n    }\n");

        foreach (var method in new[] { addBefore, addAfter }) {
            await Assert.That(method).DoesNotContain("AnyAsync");
            var query = method.IndexOf(".SingleOrDefaultAsync", StringComparison.Ordinal);
            await Assert.That(query).IsGreaterThanOrEqualTo(0);
            var validationCall = method.IndexOf("Ledger.__ValidateAdd", StringComparison.Ordinal);
            await Assert.That(validationCall).IsGreaterThanOrEqualTo(0);
            await Assert.That(query).IsGreaterThan(validationCall);
            await Assert.That(method).DoesNotContain("guardState");
            await Assert.That(method).DoesNotContain("GuardState");
            await Assert.That(method).DoesNotContain("Select(x =>");
            await Assert.That(CountOccurrences(method, ".SingleOrDefaultAsync")).IsEqualTo(1);
            await Assert.That(CountOccurrences(method, "DomainFailure.MissingTarget")).IsEqualTo(1);
            await Assert.That(method).Contains("if (!result.IsSuccess)");
            await Assert.That(method).Contains("return result;");
            // The state and collection guards are evaluated by the entity action, not the handler.
            await Assert.That(method).DoesNotContain("blocked by guard 'status");
            await Assert.That(method).DoesNotContain("blocked by guard 'none entries");
            await Assert.That(method).DoesNotContain("label.Length");
        }

        var validateAddBefore = MethodSource(ledgerSource, "DomainFailure? __ValidateAddBefore(", "\n    }\n");
        var validateAddAfter = MethodSource(ledgerSource, "DomainFailure? __ValidateAddAfter(", "\n    }\n");
        await Assert.That(validateAddBefore).Contains("DomainFailure.Required(\"'label' is required.\", \"Ledger.AddBefore\")");
        await Assert.That(validateAddBefore).Contains("if (!(label.Length > 0))");
        await Assert.That(validateAddAfter).Contains("DomainFailure.Required(\"'label' is required.\", \"Ledger.AddAfter\")");
        await Assert.That(validateAddAfter).DoesNotContain("DomainFailure.Policy");
        await Assert.That(validateAddAfter).DoesNotContain("label.Length");
        await Assert.That(addBefore).Contains("Ledger.__ValidateAddBefore(label)");
        await Assert.That(addBefore).Contains("var result = entity.AddBefore(label);");
        await Assert.That(addBefore).Contains(".Include(x => x.Entries.Where(");
        await Assert.That(addAfter).Contains("Ledger.__ValidateAddAfter(label)");
        await Assert.That(addAfter).Contains("var result = entity.AddAfter(label);");
        await Assert.That(source).DoesNotContain("GuardState");
        await Assert.That(source).DoesNotContain("guardState");

        // State and collection guards keep their exact typed Policy failure with elementPath/guard
        // from the entity action; the handler returns that result unchanged.
        await Assert.That(ledgerSource).Contains(
            "DomainFailure.Policy(\"'AddBefore' blocked by guard 'status is \\\"open\\\"'.\", \"Ledger.AddBefore\", \"status is \\\"open\\\"\")");
        await Assert.That(ledgerSource).Contains(
            "DomainFailure.Policy(\"'AddBefore' blocked by guard 'none entries where code is label'.\", \"Ledger.AddBefore\", \"none entries where code is label\")");
        await Assert.That(ledgerSource).Contains(
            "DomainFailure.Policy(\"'AddAfter' blocked by guard 'status is \\\"open\\\"'.\", \"Ledger.AddAfter\", \"status is \\\"open\\\"\")");
        await Assert.That(ledgerSource).Contains(
            "DomainFailure.Policy(\"'AddAfter' blocked by guard 'none entries where code is label'.\", \"Ledger.AddAfter\", \"none entries where code is label\")");

        // The entity action order is the model guard order: a state guard before a parameter guard
        // stays before it, and the collection guard comes last.
        var addBeforeStatus = ledgerSource.IndexOf("'AddBefore' blocked by guard 'status", StringComparison.Ordinal);
        var addBeforeCollection = ledgerSource.IndexOf("'AddBefore' blocked by guard 'none entries", StringComparison.Ordinal);
        await Assert.That(addBeforeStatus).IsGreaterThanOrEqualTo(0);
        await Assert.That(addBeforeCollection).IsGreaterThan(addBeforeStatus);
        var addAfterStatus = ledgerSource.IndexOf("'AddAfter' blocked by guard 'status", StringComparison.Ordinal);
        var addAfterLength = ledgerSource.IndexOf("'AddAfter' blocked by guard 'Length(label) > 0'", StringComparison.Ordinal);
        var addAfterCollection = ledgerSource.IndexOf("'AddAfter' blocked by guard 'none entries", StringComparison.Ordinal);
        await Assert.That(addAfterStatus).IsGreaterThanOrEqualTo(0);
        await Assert.That(addAfterLength).IsGreaterThan(addAfterStatus);
        await Assert.That(addAfterCollection).IsGreaterThan(addAfterLength);
    }

    [Test]
    public async Task ClientGuard_EnumAndEqualityPredicates_AreCSharpBeforeTheCollectionSqlGuard() {
        var source = FileSource(GuardEnum, "GuardEnumHandlers.cs");
        var ledgerSource = FileSource(GuardEnum, "Ledger.cs");
        var method = MethodSource(source, "AddEnumAsync(string id", "\n    }\n");
        await Assert.That(method).DoesNotContain("AnyAsync");
        await Assert.That(method).Contains("Ledger.__ValidateAddEnum(mode, tag)");
        await Assert.That(method).DoesNotContain("if (mode != Mode.Open)");
        await Assert.That(method).DoesNotContain("if (tag != \"admin\")");
        var query = method.IndexOf(".SingleOrDefaultAsync", StringComparison.Ordinal);
        await Assert.That(query).IsGreaterThan(method.IndexOf("Ledger.__ValidateAddEnum", StringComparison.Ordinal));
        var queryLine = method[query..method.IndexOf('\n', query)];
        await Assert.That(queryLine).DoesNotContain("Mode.Open");
        await Assert.That(queryLine).DoesNotContain("\"admin\"");
        var validate = MethodSource(ledgerSource, "DomainFailure? __ValidateAddEnum(", "\n    }\n");
        await Assert.That(validate).Contains("if (mode != Mode.Open)");
        await Assert.That(validate).Contains("if (tag != \"admin\")");
        var modeAt = validate.IndexOf("if (mode != Mode.Open)", StringComparison.Ordinal);
        var tagAt = validate.IndexOf("if (tag != \"admin\")", StringComparison.Ordinal);
        await Assert.That(modeAt).IsGreaterThanOrEqualTo(0);
        await Assert.That(tagAt).IsGreaterThan(modeAt);
        await Assert.That(validate).Contains(
            "DomainFailure.Policy(\"'AddEnum' blocked by guard 'mode is Open'.\", \"Ledger.AddEnum\", \"mode is Open\")");
        await Assert.That(validate).Contains(
            "DomainFailure.Policy(\"'AddEnum' blocked by guard 'tag is \\\"admin\\\"'.\", \"Ledger.AddEnum\", \"tag is \\\"admin\\\"\")");
        await Assert.That(method).DoesNotContain("guardState");
        await Assert.That(method).DoesNotContain("GuardState");
        await Assert.That(method).DoesNotContain("Select(x =>");
        await Assert.That(CountOccurrences(method, ".SingleOrDefaultAsync")).IsEqualTo(1);
        await Assert.That(method).Contains(".Include(x => x.Entries.Where(");
        await Assert.That(method).Contains("var result = entity.AddEnum(mode, tag);");
    }

    [Test]
    public async Task ConstantFalseClientGuard_AfterCollectionGuard_EmitsNoUnreachableCode() {
        var diagnostics = EfModel.WarningsAsErrors(ConstGuard, "ConstGuard");
        await Assert.That(diagnostics).IsEmpty();

        var source = FileSource(ConstGuard, "ConstGuardHandlers.cs");
        var ledgerSource = FileSource(ConstGuard, "Ledger.cs");
        var method = MethodSource(source, "AddAsync(string id", "\n    }\n");
        // The single load's MissingTarget branch is reachable and precedes the entity action; the
        // constant-false guard return lives in the entity action, not after a handler retry load.
        var missingTarget = method.IndexOf("DomainFailure.MissingTarget", StringComparison.Ordinal);
        var entityCall = method.IndexOf("var result = entity.Add(label);", StringComparison.Ordinal);
        await Assert.That(missingTarget).IsGreaterThanOrEqualTo(0);
        await Assert.That(entityCall).IsGreaterThan(missingTarget);
        await Assert.That(CountOccurrences(method, "DomainFailure.MissingTarget")).IsEqualTo(1);
        await Assert.That(CountOccurrences(method, ".SingleOrDefaultAsync")).IsEqualTo(1);
        await Assert.That(method).DoesNotContain("guardState");
        await Assert.That(ledgerSource).Contains(
            "DomainFailure.Policy(\"'Add' blocked by guard 'false'.\", \"Ledger.Add\", \"false\")");
    }

    private const string DateTimeGuardFilter = """
        domain DateTimeGuardFilter
        uses sqlite

        PlanChange: entity {
          EffectiveFrom: DateTime
        }

        Tenant: entity key(Id) {
          Id: Text unique prefixed("ten_")
          planChanges: many PlanChange
          ChangePlan: action (at: DateTime)
            require none planChanges where EffectiveFrom >= at
          {
            create in planChanges { EffectiveFrom: at }
          }
        }
        """;

    private const string KeyedUsageGuardFilter = """
        domain KeyedUsageGuardFilter
        uses sqlite

        UsageEntry: entity {
          IdempotencyKey: Text
          quantity: Number
          at: DateTime
        }

        UsageLedger: entity key(Id) {
          Id: Text unique prefixed("led_")
          events: many UsageEntry
          ReplayKeyedUsage: action (keyText: Text, eventQuantity: Number, eventAt: DateTime)
            require none events where IdempotencyKey == keyText and quantity == eventQuantity and at == eventAt
          {
            create in events {
              IdempotencyKey: keyText
              quantity: eventQuantity
              at: eventAt
            }
          }
        }
        """;

    private const string PartialConjunctionGuardFilter = """
        domain PartialConjunctionGuardFilter
        uses sqlite

        Entry: entity {
          code: Text
          note: Text
        }

        Ledger: entity key(Id) {
          Id: Text unique prefixed("led_")
          entries: many Entry
          Add: action (label: Text)
            require none entries where code == label and Length(note) > 0
          {
            create in entries { code: label note: "x" }
          }
        }
        """;

    [Test]
    public async Task DateTimeGuard_IsFilteredIntoTheInclude_WithANormalizedUtcParameter() {
        var source = FileSource(DateTimeGuardFilter, "DateTimeGuardFilterHandlers.cs");
        var method = MethodSource(source, "ChangePlanAsync(string id", "\n    }\n");

        await Assert.That(method).Contains("var atUtc = DateTimeInstant.ToUtc(at);");
        await Assert.That(method).Contains(".Include(x => x.PlanChanges.Where(guardItem => guardItem.EffectiveFrom >= atUtc))");
        await Assert.That(method).DoesNotContain(".Include(x => x.PlanChanges)");
        await Assert.That(method).DoesNotContain("AnyAsync");
        await Assert.That(CountOccurrences(method, ".SingleOrDefaultAsync")).IsEqualTo(1);
        await Assert.That(method).Contains("var result = entity.ChangePlan(at);");
    }

    [Test]
    public async Task KeyedUsageGuard_IsFilteredIntoTheInclude_WithKeyAndNormalizedDateTimeConjuncts() {
        var source = FileSource(KeyedUsageGuardFilter, "KeyedUsageGuardFilterHandlers.cs");
        var method = MethodSource(source, "ReplayKeyedUsageAsync(string id", "\n    }\n");

        await Assert.That(method).Contains("var eventAtUtc = DateTimeInstant.ToUtc(eventAt);");
        await Assert.That(method).Contains(".Include(x => x.Events.Where(guardItem =>");
        await Assert.That(method).Contains("guardItem.IdempotencyKey");
        await Assert.That(method).Contains("guardItem.Quantity == eventQuantity");
        await Assert.That(method).Contains("guardItem.At == eventAtUtc");
        await Assert.That(method).DoesNotContain(".Include(x => x.Events)");
        await Assert.That(method).DoesNotContain("AnyAsync");
        await Assert.That(CountOccurrences(method, ".SingleOrDefaultAsync")).IsEqualTo(1);
    }

    [Test]
    public async Task PartialConjunction_WithAnUntranslatableConjunct_FiltersByTheTranslatableKeyEquality() {
        var source = FileSource(PartialConjunctionGuardFilter, "PartialConjunctionGuardFilterHandlers.cs");
        var method = MethodSource(source, "AddAsync(string id", "\n    }\n");

        await Assert.That(method).Contains(".Include(x => x.Entries.Where(guardItem =>");
        await Assert.That(method).Contains("guardItem.Code");
        await Assert.That(method).Contains("label");
        await Assert.That(method).DoesNotContain("Length(note)");
        await Assert.That(method).DoesNotContain(".Include(x => x.Entries)");
        await Assert.That(method).Contains("var result = entity.Add(label);");
    }
}
