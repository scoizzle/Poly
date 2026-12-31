using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// #1633/#1623/#1696: parameter-only guards stay in C# before the single route-key entity load
/// (a null string returns Required), the entity action is the single state/collection guard
/// evaluator with the exact typed Policy failure, and the generated handler has no guardState
/// projection, no per-guard AnyAsync chain, and no guard-miss retry query. A read-only aggregate a
/// guard needs is a scalar subquery next to the tracked root in that one load, passed to the
/// entity's facts method, instead of an Include of child rows.
/// </summary>
public sealed class GuardSqlCodegenTests {
    private const string GuardClient = """
        domain GuardClient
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

          AddBefore: internal action (label: Text)
            require Length(label) > 0
            require status is "open"
            require none entries where code == label
          {
            create in entries { code: label }
          }

          AddAfter: internal action (label: Text)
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

        Mode: internal enum { Open, Closed }

        Entry: internal entity key(Id) {
          Id: Text unique prefixed("ent_")
          code: Text default("")
          ledger: Ledger
        }

        Ledger: internal entity key(Id) {
          Id: Text unique prefixed("led_")
          entries: many Entry

          AddEnum: internal action (mode: Mode, tag: Text)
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

        Entry: internal entity {
          code: Text default("")
          ledger: Ledger
        }

        Ledger: internal entity key(Id) {
          Id: Text unique prefixed("led_")
          entries: many Entry

          Add: internal action (label: Text)
            require none entries where code == label
            require false
          {
            create in entries { code: label }
          }
        }
        """;

    private static string FileSource(string dsl, string fileName, DbmsPack pack = DbmsPack.Sqlite) {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(dsl, CompileMode.All, pack);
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
        var addBefore = MethodSource(source, "AddBeforeAsyncCore(string id", "\n    }\n");
        var addAfter = MethodSource(source, "AddAfterAsyncCore(string id", "\n    }\n");

        foreach (var method in new[] { addBefore, addAfter }) {
            await Assert.That(method).DoesNotContain("AnyAsync");
            var query = method.IndexOf(".SingleOrDefaultAsync", StringComparison.Ordinal);
            await Assert.That(query).IsGreaterThanOrEqualTo(0);
            var validationCall = method.IndexOf("Ledger.__ValidateAdd", StringComparison.Ordinal);
            await Assert.That(validationCall).IsGreaterThanOrEqualTo(0);
            await Assert.That(query).IsGreaterThan(validationCall);
            await Assert.That(method).DoesNotContain("guardState");
            await Assert.That(method).DoesNotContain("GuardState");
            // The collection guard's existence fact is a scalar subquery beside the root, not loaded child rows.
            await Assert.That(method).Contains("!x.Entries.Any(item0 => ");
            await Assert.That(method).DoesNotContain(".Include(");
            await Assert.That(CountOccurrences(method, ".SingleOrDefaultAsync")).IsEqualTo(1);
            await Assert.That(CountOccurrences(method, "DomainFailure.MissingTarget")).IsEqualTo(1);
            await Assert.That(method).Contains("if (!result.IsSuccess)");
            await Assert.That(method).Contains("return result;");
            await Assert.That(method).DoesNotContain("__activity");
            // The state and collection guards are evaluated by the entity action, not the handler.
            await Assert.That(method).DoesNotContain("blocked by guard 'status");
            await Assert.That(method).DoesNotContain("blocked by guard 'none entries");
            await Assert.That(method).DoesNotContain("label.Length");
        }

        var validateAddBefore = MethodSource(ledgerSource, "DomainFailure? __ValidateAddBefore(", "\n    }\n");
        var validateAddAfter = MethodSource(ledgerSource, "DomainFailure? __ValidateAddAfter(", "\n    }\n");
        await Assert.That(validateAddBefore).Contains("DomainFailure.Required(\"'label' is required.\", \"Ledger.AddBefore\", null, \"GuardClient.Ledger.AddBefore.label.Required\")");
        await Assert.That(validateAddBefore).Contains("if (!(label.Length > 0))");
        await Assert.That(validateAddAfter).Contains("DomainFailure.Required(\"'label' is required.\", \"Ledger.AddAfter\", null, \"GuardClient.Ledger.AddAfter.label.Required\")");
        await Assert.That(validateAddAfter).DoesNotContain("DomainFailure.Policy");
        await Assert.That(validateAddAfter).DoesNotContain("label.Length");
        await Assert.That(addBefore).Contains("Ledger.__ValidateAddBefore(label)");
        await Assert.That(addBefore).Contains(".Where(x => x.Id == id).Select(x => new AddBeforeLoad(x, ");
        await Assert.That(addBefore).Contains("var result = entity.__AddBeforeWithFacts(label, new LedgerAddBeforeFacts(loaded.NoEntriesCode));");
        await Assert.That(addAfter).Contains("Ledger.__ValidateAddAfter(label)");
        await Assert.That(addAfter).Contains("var result = entity.__AddAfterWithFacts(label, new LedgerAddAfterFacts(loaded.NoEntriesCode));");
        await Assert.That(source).Contains("private sealed record AddBeforeLoad(Ledger Entity, bool NoEntriesCode);");
        await Assert.That(source).DoesNotContain("GuardState");
        await Assert.That(source).DoesNotContain("guardState");

        // State and collection guards keep their exact typed Policy failure with elementPath/guard
        // from the entity action; the handler returns that result unchanged.
        await Assert.That(ledgerSource).Contains(
            "DomainFailure.Policy(\"'AddBefore' blocked by guard 'status == \\\"open\\\"'.\", \"Ledger.AddBefore\", \"status == \\\"open\\\"\", \"GuardClient.Ledger.AddBefore.Policy\")");
        await Assert.That(ledgerSource).Contains(
            "DomainFailure.Policy(\"'AddBefore' blocked by guard 'none entries where code == label'.\", \"Ledger.AddBefore\", \"none entries where code == label\", \"GuardClient.Ledger.AddBefore.Policy\")");
        await Assert.That(ledgerSource).Contains(
            "DomainFailure.Policy(\"'AddAfter' blocked by guard 'status == \\\"open\\\"'.\", \"Ledger.AddAfter\", \"status == \\\"open\\\"\", \"GuardClient.Ledger.AddAfter.Policy\")");
        await Assert.That(ledgerSource).Contains(
            "DomainFailure.Policy(\"'AddAfter' blocked by guard 'none entries where code == label'.\", \"Ledger.AddAfter\", \"none entries where code == label\", \"GuardClient.Ledger.AddAfter.Policy\")");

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
            "DomainFailure.Policy(\"'AddEnum' blocked by guard 'mode is Open'.\", \"Ledger.AddEnum\", \"mode is Open\", \"GuardEnum.Ledger.AddEnum.Policy\")");
        await Assert.That(validate).Contains(
            "DomainFailure.Policy(\"'AddEnum' blocked by guard 'tag == \\\"admin\\\"'.\", \"Ledger.AddEnum\", \"tag == \\\"admin\\\"\", \"GuardEnum.Ledger.AddEnum.Policy\")");
        await Assert.That(method).DoesNotContain("guardState");
        await Assert.That(method).DoesNotContain("GuardState");
        await Assert.That(CountOccurrences(method, ".SingleOrDefaultAsync")).IsEqualTo(1);
        await Assert.That(method).Contains(".Select(x => new AddEnumLoad(x, !x.Entries.Any(item0 => ");
        await Assert.That(method).DoesNotContain(".Include(");
        await Assert.That(method).Contains("var result = entity.__AddEnumWithFacts(mode, tag, new LedgerAddEnumFacts(loaded.NoEntriesCode));");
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
        var entityCall = method.IndexOf("var result = entity.__AddWithFacts(label, new LedgerAddFacts(loaded.NoEntriesCode));", StringComparison.Ordinal);
        await Assert.That(missingTarget).IsGreaterThanOrEqualTo(0);
        await Assert.That(entityCall).IsGreaterThan(missingTarget);
        await Assert.That(CountOccurrences(method, "DomainFailure.MissingTarget")).IsEqualTo(1);
        await Assert.That(CountOccurrences(method, ".SingleOrDefaultAsync")).IsEqualTo(1);
        await Assert.That(method).DoesNotContain("guardState");
        await Assert.That(ledgerSource).Contains(
            "DomainFailure.Policy(\"'Add' blocked by guard 'false'.\", \"Ledger.Add\", \"false\", \"ConstGuard.Ledger.Add.Policy\")");
    }

    private const string DateTimeGuardFilter = """
        domain DateTimeGuardFilter
        uses sqlite

        PlanChange: internal entity {
          EffectiveFrom: DateTime
        }

        Tenant: internal entity key(Id) {
          Id: Text unique prefixed("ten_")
          planChanges: many PlanChange
          ChangePlan: internal action (at: DateTime)
            require none planChanges where EffectiveFrom >= at
          {
            create in planChanges { EffectiveFrom: at }
          }
        }
        """;

    private const string KeyedUsageGuardFilter = """
        domain KeyedUsageGuardFilter
        uses sqlite

        UsageEntry: internal entity {
          IdempotencyKey: Text
          quantity: Number
          at: DateTime
        }

        UsageLedger: internal entity key(Id) {
          Id: Text unique prefixed("led_")
          events: many UsageEntry
          ReplayKeyedUsage: internal action (keyText: Text, eventQuantity: Number, eventAt: DateTime)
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

        Entry: internal entity {
          code: Text
          note: Text
        }

        Ledger: internal entity key(Id) {
          Id: Text unique prefixed("led_")
          entries: many Entry
          Add: internal action (label: Text)
            require none entries where code == label and Length(note) > 0
          {
            create in entries { code: label note: "x" }
          }
        }
        """;

    [Test]
    public async Task DateTimeGuard_IsProjectedAsAScalarSubquery_WithANormalizedUtcParameter() {
        var source = FileSource(DateTimeGuardFilter, "DateTimeGuardFilterHandlers.cs");
        var method = MethodSource(source, "ChangePlanAsync(string id", "\n    }\n");

        await Assert.That(method).Contains("var atUtc = DateTimeInstant.ToUtc(at);");
        await Assert.That(method).Contains(".Select(x => new ChangePlanLoad(x, !x.PlanChanges.Any(item0 => item0.EffectiveFrom >= atUtc)))");
        await Assert.That(method).DoesNotContain(".Include(");
        await Assert.That(method).DoesNotContain("AnyAsync");
        await Assert.That(CountOccurrences(method, ".SingleOrDefaultAsync")).IsEqualTo(1);
        await Assert.That(method).Contains("var result = entity.__ChangePlanWithFacts(at, new TenantChangePlanFacts(loaded.NoPlanChangesEffectiveFrom));");
    }

    [Test]
    public async Task KeyedUsageGuard_IsProjectedAsAScalarSubquery_WithKeyAndNormalizedDateTimeConjuncts() {
        var source = FileSource(KeyedUsageGuardFilter, "KeyedUsageGuardFilterHandlers.cs");
        var method = MethodSource(source, "ReplayKeyedUsageAsync(string id", "\n    }\n");

        await Assert.That(method).Contains("var eventAtUtc = DateTimeInstant.ToUtc(eventAt);");
        await Assert.That(method).Contains(".Select(x => new ReplayKeyedUsageLoad(x, !x.Events.Any(item0 =>");
        await Assert.That(method).Contains("item0.IdempotencyKey");
        await Assert.That(method).Contains("item0.Quantity == eventQuantity");
        await Assert.That(method).Contains("item0.At == eventAtUtc");
        await Assert.That(method).DoesNotContain(".Include(");
        await Assert.That(method).DoesNotContain("AnyAsync");
        await Assert.That(CountOccurrences(method, ".SingleOrDefaultAsync")).IsEqualTo(1);
    }

    [Test]
    public async Task PartialConjunction_WithAnUntranslatableConjunct_FiltersByTheTranslatableKeyEquality() {
        var source = FileSource(PartialConjunctionGuardFilter, "PartialConjunctionGuardFilterHandlers.cs");
        var method = MethodSource(source, "AddAsync(string id", "\n    }\n");

        // `Length(note) > 0` now translates to the equivalent non-empty string test, so the
        // whole conjunction is one projected existence fact beside the root.
        await Assert.That(method).Contains(".Select(x => new AddLoad(x, !x.Entries.Any(item0 => ");
        await Assert.That(method).Contains("item0.Code");
        await Assert.That(method).Contains("item0.Note != \"\"");
        await Assert.That(method).Contains("label");
        await Assert.That(method).DoesNotContain("Length(note)");
        await Assert.That(method).DoesNotContain(".Include(");
        await Assert.That(method).DoesNotContain(".Take(");
        await Assert.That(method).Contains("var result = entity.__AddWithFacts(label, new LedgerAddFacts(loaded.NoEntriesCodeLength));");
    }

    private const string GuardLoadShapes = """
        domain GuardLoadShapes
        uses sqlite

        Problem: internal entity key(Id) {
          Id: Text unique prefixed("prob_")
          detail: Text default("")
          report: Report
        }

        Row: internal entity key(Id) {
          Id: Text unique prefixed("row_")
          sliceName: Text default("")
          ready: Boolean default(false)
          report: Report
        }

        Slice: internal entity key(Id) {
          Id: Text unique prefixed("slc_")
          name: Text default("")
          report: Report
        }

        Report: internal entity key(Id) {
          Id: Text unique prefixed("rep_")
          isComplete: Boolean default(false)
          readyRows: Number default(0)
          problems: many Problem
          rows: many Row
          slices: many Slice

          CompleteHasNoProblems: policy { not isComplete or count problems == 0 }
          RowAccounting: policy { not isComplete or count rows where ready == true == readyRows }

          AddRow: internal action (sliceText: Text) -> Row
            require not isComplete
            require RowAccounting
            require CompleteHasNoProblems
          {
            create in rows { sliceName: sliceText }
          }

          AddRowGuardLast: internal action (sliceText: Text) -> Row
            require RowAccounting
            require not isComplete
          {
            create in rows { sliceName: sliceText }
          }

          MarkComplete: internal action ()
            require not isComplete
            require count problems == 0
            require CompleteHasNoProblems
          {
            assign isComplete to true
          }

          EvaluateSlice: internal action (sliceText: Text) -> Slice
            require none slices where name == sliceText
            require count rows where sliceName == sliceText > 0
          {
            if (count problems > 0) {
              create in slices { name: sliceText }
            } else if (count rows where sliceName == sliceText and ready == false > 0) {
              create in slices { name: sliceText }
            } else {
              create in slices { name: sliceText }
            }
          }

          LogProblems: internal action (detailText: Text)
          {
            if (count problems > 0) {
              create in problems { detail: detailText }
            }
          }
        }
        """;

    [Test]
    public async Task VacuousCollectionPolicy_AfterARequireFixingItsLeftOperand_LoadsOnlyTheRoot() {
        var source = FileSource(GuardLoadShapes, "GuardLoadShapesHandlers.cs");
        var method = MethodSource(source, "AddRowAsync(string id", "\n    }\n");

        await Assert.That(method).Contains("var entity = await _db.Reports.SingleOrDefaultAsync(x => x.Id == id, ct)");
        await Assert.That(method).DoesNotContain(".Include(");
        await Assert.That(method).Contains("var result = entity.AddRow(sliceText);");
    }

    [Test]
    public async Task CollectionPolicy_BeforeTheRequireThatFixesItsLeftOperand_KeepsItsCount() {
        var source = FileSource(GuardLoadShapes, "GuardLoadShapesHandlers.cs");
        var method = MethodSource(source, "AddRowGuardLastAsync(string id", "\n    }\n");

        await Assert.That(method).Contains(".Select(x => new AddRowGuardLastLoad(x, x.Rows.Count(item0 => item0.Ready)))");
        await Assert.That(method).Contains("var result = entity.__AddRowGuardLastWithFacts(sliceText, new ReportAddRowGuardLastFacts(loaded.RowsReadyCount));");
        await Assert.That(method).DoesNotContain(".Include(");
    }

    [Test]
    public async Task CountIsZeroGuard_ProjectsAnExistenceTest_InOneStatement() {
        var source = FileSource(GuardLoadShapes, "GuardLoadShapesHandlers.cs");
        var method = MethodSource(source, "MarkCompleteAsync(string id", "\n    }\n");

        // `count problems == 0` (the require and CompleteHasNoProblems) is one EXISTS that stops at the first row.
        await Assert.That(method).Contains("var loaded = await _db.Reports.Where(x => x.Id == id).Select(x => new MarkCompleteLoad(x, !x.Problems.Any())).SingleOrDefaultAsync(ct)");
        await Assert.That(method).DoesNotContain(".Count");
        await Assert.That(method).Contains("var entity = loaded.Entity;");
        await Assert.That(method).Contains("var result = entity.__MarkCompleteWithFacts(new ReportMarkCompleteFacts(loaded.NoProblems));");
        await Assert.That(method).DoesNotContain(".Include(");
        await Assert.That(method).DoesNotContain("AsSplitQuery");
        await Assert.That(source).Contains("private sealed record MarkCompleteLoad(Report Entity, bool NoProblems);");
    }

    [Test]
    public async Task EffectConditionsOverUnchangedCollections_AreProjectedLikeGuards_InOneStatement() {
        var source = FileSource(GuardLoadShapes, "GuardLoadShapesHandlers.cs");
        var method = MethodSource(source, "EvaluateSliceAsync(string id", "\n    }\n");

        await Assert.That(method).Contains(".Select(x => new EvaluateSliceLoad(x, !x.Slices.Any(item0 => ");
        // Every `count ... > 0` only asks for emptiness: an EXISTS per test, no COUNT.
        await Assert.That(method).Contains(", x.Problems.Any(), ");
        await Assert.That(method).Contains("x.Rows.Any(item0 => ");
        await Assert.That(method).DoesNotContain(".Count");
        await Assert.That(method).Contains("var result = entity.__EvaluateSliceWithFacts(sliceText, new ReportEvaluateSliceFacts(loaded.NoSlicesName, loaded.AnyRowsSliceName, loaded.AnyProblems, loaded.AnyRowsSliceNameReady));");
        await Assert.That(method).DoesNotContain(".Include(");
        await Assert.That(method).DoesNotContain("AsSplitQuery");
        await Assert.That(CountOccurrences(method, ".SingleOrDefaultAsync")).IsEqualTo(1);
    }

    private const string GuardStringColumnFixture = """
        domain GuardStringColumn
        uses sqlserver

        Entry: internal entity key(Id) {
          Id: Text unique length(1, 128) prefixed("ent_")
          code: Text default("")__COLUMN__
          note: Text optional
          ledger: Ledger
        }

        Ledger: internal entity key(Id) {
          Id: Text unique length(1, 128) prefixed("led_")
          entries: many Entry

          AddCode: internal action (label: Text)
            require none entries where code == label
          {
            create in entries { code: label }
          }

          AddLong: internal action ()
            require none entries where Length(code) > 3
          {
          }

          AddNonEmpty: internal action ()
            require none entries where Length(code) > 0
          {
          }

          AddEmpty: internal action ()
            require none entries where Length(code) == 0
          {
          }

          AddNoteNonEmpty: internal action ()
            require none entries where Length(note) > 0
          {
          }

          AddNoteEmpty: internal action ()
            require none entries where Length(note) == 0
          {
          }
        }
        """;

    [Test]
    public async Task SqlServerGuard_DefaultNvarcharKeepsDataLengthPushdown_ExplicitVarcharFallsBackToCSharp() {
        var nvarchar = FileSource(GuardStringColumnFixture.Replace("__COLUMN__", "", StringComparison.Ordinal),
            "GuardStringColumnHandlers.cs", DbmsPack.SqlServer);
        var nvarcharAdd = MethodSource(nvarchar, "AddCodeAsync(string id", "\n    }\n");
        await Assert.That(nvarcharAdd).Contains("AddCodeLoad");
        await Assert.That(nvarcharAdd).Contains("Latin1_General_100_BIN2");
        await Assert.That(nvarcharAdd).Contains("EF.Functions.DataLength");
        await Assert.That(nvarcharAdd).DoesNotContain(".Include(x => x.Entries)");
        var nvarcharLong = MethodSource(nvarchar, "AddLongAsync(string id", "\n    }\n");
        await Assert.That(nvarcharLong).Contains(".Select(x => new AddLongLoad(x, !x.Entries.Any(item0 => ");
        await Assert.That(nvarcharLong).Contains("EF.Functions.DataLength(item0.Code) / 2 > 3L");
        await Assert.That(nvarcharLong).Contains("new LedgerAddLongFacts(loaded.NoEntriesLength)");
        await Assert.That(nvarcharLong).DoesNotContain(".Include(");

        var varchar = FileSource(
            GuardStringColumnFixture.Replace("__COLUMN__", " column(\"CODE\", \"varchar(20)\")", StringComparison.Ordinal),
            "GuardStringColumnHandlers.cs", DbmsPack.SqlServer);
        var varcharAdd = MethodSource(varchar, "AddCodeAsync(string id", "\n    }\n");
        await Assert.That(varcharAdd).DoesNotContain("AddCodeLoad");
        await Assert.That(varcharAdd).DoesNotContain("EF.Functions.DataLength");
        await Assert.That(varcharAdd).DoesNotContain("EF.Functions.Collate");
        await Assert.That(varcharAdd).Contains(".Include(x => x.Entries)");
        await Assert.That(varcharAdd).Contains("entity.AddCode(label)");
        var varcharLong = MethodSource(varchar, "AddLongAsync(string id", "\n    }\n");
        await Assert.That(varcharLong).DoesNotContain("AddLongLoad");
        await Assert.That(varcharLong).DoesNotContain("EF.Functions.DataLength");
        await Assert.That(varcharLong).Contains(".Include(x => x.Entries)");
        await Assert.That(varcharLong).Contains("entity.AddLong()");
    }

    [Test]
    public async Task SqlServerLengthEmptinessGuard_UsesDataLength_SoWhitespaceIsNotEmpty() {
        var nvarchar = FileSource(GuardStringColumnFixture.Replace("__COLUMN__", "", StringComparison.Ordinal),
            "GuardStringColumnHandlers.cs", DbmsPack.SqlServer);

        var nonEmpty = MethodSource(nvarchar, "AddNonEmptyAsync(string id", "\n    }\n");
        await Assert.That(nonEmpty).Contains("AddNonEmptyLoad");
        await Assert.That(nonEmpty).Contains("EF.Functions.DataLength(item0.Code) > 0");
        await Assert.That(nonEmpty).DoesNotContain("item0.Code != \"\"");

        var empty = MethodSource(nvarchar, "AddEmptyAsync(string id", "\n    }\n");
        await Assert.That(empty).Contains("AddEmptyLoad");
        await Assert.That(empty).Contains("EF.Functions.DataLength(item0.Code) == 0");
        await Assert.That(empty).DoesNotContain("item0.Code == \"\"");

        var noteNonEmpty = MethodSource(nvarchar, "AddNoteNonEmptyAsync(string id", "\n    }\n");
        await Assert.That(noteNonEmpty).Contains("AddNoteNonEmptyLoad");
        await Assert.That(noteNonEmpty).Contains("item0.Note != null");
        await Assert.That(noteNonEmpty).Contains("EF.Functions.DataLength(item0.Note) > 0");
        await Assert.That(noteNonEmpty).DoesNotContain("item0.Note != \"\"");

        var noteEmpty = MethodSource(nvarchar, "AddNoteEmptyAsync(string id", "\n    }\n");
        await Assert.That(noteEmpty).Contains("AddNoteEmptyLoad");
        await Assert.That(noteEmpty).Contains("item0.Note == null");
        await Assert.That(noteEmpty).Contains("EF.Functions.DataLength(item0.Note) == 0");
        await Assert.That(noteEmpty).DoesNotContain("item0.Note == \"\"");

        var varchar = FileSource(
            GuardStringColumnFixture.Replace("__COLUMN__", " column(\"CODE\", \"varchar(20)\")", StringComparison.Ordinal),
            "GuardStringColumnHandlers.cs", DbmsPack.SqlServer);
        var varcharNonEmpty = MethodSource(varchar, "AddNonEmptyAsync(string id", "\n    }\n");
        await Assert.That(varcharNonEmpty).DoesNotContain("EF.Functions.DataLength");
        await Assert.That(varcharNonEmpty).Contains("entity.AddNonEmpty()");
    }

    [Test]
    public async Task EffectConditionOverACollectionTheActionChanges_LoadsTheWholeCollection() {
        var source = FileSource(GuardLoadShapes, "GuardLoadShapesHandlers.cs");
        var method = MethodSource(source, "LogProblemsAsync(string id", "\n    }\n");

        await Assert.That(method).Contains(".Include(x => x.Problems)");
        await Assert.That(method).DoesNotContain(".Take(");
    }
}