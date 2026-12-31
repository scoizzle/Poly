using Poly.Compilation;
using Poly.DomainModeling;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.ContractFill;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;
using Poly.DomainModeling.Runtime;
using Poly.Extensions.Dsl;
using Poly.Extensions.Product;
using Poly.DomainModeling.Queries;

namespace Poly.Tests.Compilation;

/// <summary>
/// Slice v1.2 (#1518): public enum export and consumer resolution, plus key-based read-only
/// references and read-only query metadata on the shared ImportedContract model.
/// </summary>
public sealed class CrossDomainV12Tests {
    private const string BillingEnums = """
        domain Billing

        Meter: public enum { Documents, AnalysisSeconds, Actions, Agents, Writes }

        QuotaDenyReason: public enum { None, InvalidInput, TenantMismatch, UnknownMeter, NotEntitled, QuotaExceeded }

        UsageCharge: public value {
          Meter: Meter
          Quantity: Number
        }

        EntitlementView: public value {
          Meter: Meter
          Limit: Number
        }

        Entitlement: public entity key(Id) {
          Id: Text
          Meter: Meter
          Limit: Number
          View: public action (request: UsageCharge) {
          }
          Update: public action (request: UsageCharge) {
            assign Limit to Limit
          }
        }
        """;

    private const string McpConsumer = """
        domain Mcp
        uses billing

        Meter: enum { LocalOnly }

        QuotaDenyReason: enum { LocalOnly }

        Query: value {
          Entitlement: EntitlementRef
          Meter: Meter
        }
        """;

    private static WorkspaceCompiler Compiler() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

    private static WorkspaceCompileResult Compile(params (string File, string Text)[] documents) =>
        Compiler().Compile([.. documents.Select(document => new WorkspaceDocument(document.File, document.Text))]);

    private static WorkspaceCompileResult Analyze(params (string File, string Text)[] documents) =>
        Compiler().Analyze([.. documents.Select(document => new WorkspaceDocument(document.File, document.Text))]);

    private static CompileResult File(WorkspaceCompileResult result, string name) =>
        result.Documents.Single(document => Path.GetFileName(document.File) == name);

    private static string FingerprintOf(string text) {
        var result = Compile(("billing.poly", text));
        var domain = result.Documents.Single().Domain
            ?? throw new InvalidOperationException("Billing did not compile: " +
                string.Join("; ", result.Documents.Single().Diagnostics.Select(d => d.Message)));
        return new InternalDomainProducer().Produce(domain).Fingerprint;
    }

    private static ImportedContract SurfaceOf(string text) {
        var result = Compile(("billing.poly", text));
        var document = result.Documents.Single();
        if (document.Domain is null)
            throw new InvalidOperationException(string.Join("; ", document.Diagnostics.Select(d => d.Message)));
        return new InternalDomainProducer().Produce(document.Domain);
    }

    [Test]
    public async Task Producer_PublicEnum_IsExportedWithoutBeingReachedByASignature() {
        var contract = SurfaceOf(BillingEnums);

        await Assert.That(contract.Enums.Select(e => e.Name))
            .IsEquivalentTo(new[] { "Meter", "QuotaDenyReason" });
        await Assert.That(contract.Endpoints.Single(e => e.Name == "View").IsReadOnlyQuery).IsTrue();
        await Assert.That(contract.Endpoints.Single(e => e.Name == "Update").IsReadOnlyQuery).IsFalse();
    }

    [Test]
    public async Task Producer_UnmarkedEnum_IsExportedOnlyWhenAPublicSignatureReachesIt() {
        var contract = SurfaceOf("""
            domain Billing

            PublicReached: enum { A, B }
            Unreached: enum { C, D }

            Ledger: public entity {
              Paint: public action (kind: PublicReached) { }
            }
            """);

        await Assert.That(contract.Enums.Select(e => e.Name)).IsEquivalentTo(new[] { "PublicReached" });
    }

    [Test]
    public async Task Fingerprint_ChangesWhenPublicEnumMembersChange() {
        const string One = """
            domain Billing
            Meter: public enum { Documents, Writes }
            """;
        const string Two = """
            domain Billing
            Meter: public enum { Documents, Writes, Agents }
            """;
        const string LocalOnly = """
            domain Billing
            Meter: enum { Documents, Writes }
            """;

        var publicFingerprint = FingerprintOf(One);
        var changedFingerprint = FingerprintOf(Two);
        var internalFingerprint = FingerprintOf(LocalOnly);

        await Assert.That(changedFingerprint).IsNotEqualTo(publicFingerprint);
        await Assert.That(internalFingerprint).IsNotEqualTo(publicFingerprint);
    }

    [Test]
    public async Task Fingerprint_ChangesWhenPublicEntityKeyChanges() {
        const string Keyed = """
            domain Billing
            Ledger: public entity key(Id) {
              Id: Text
              Code: Text
            }
            """;
        const string Rekeyed = """
            domain Billing
            Ledger: public entity key(Code) {
              Id: Text
              Code: Text
            }
            """;

        var keyed = SurfaceOf(Keyed);
        var rekeyed = SurfaceOf(Rekeyed);

        await Assert.That(keyed.EntityKeys.Single().KeyFields.Select(f => f.Name)).IsEquivalentTo(new[] { "Id" });
        await Assert.That(rekeyed.EntityKeys.Single().KeyFields.Select(f => f.Name)).IsEquivalentTo(new[] { "Code" });
        await Assert.That(rekeyed.Fingerprint).IsNotEqualTo(keyed.Fingerprint);
    }

    [Test]
    public async Task PublicEnum_PrintsAndRoundTrips() {
        const string source = "domain Billing\nMeter: public enum { Documents, Writes }\n";
        var session = DomainSession.ForSource(DslFrontEnd.Instance, source,
            ProductCatalog.AuthoringSeed, ProductCatalog.Catalog);
        var outcome = new DomainEvolution(TestCatalogs.Core, new Domain("_", []))
            .ApplyAndAnalyze(new PolyDslParser(source, session).Parse(), session: session);
        var domain = outcome.Root!;
        var printed = new DomainDslPrinter(session).Print(domain);

        await Assert.That(printed).Contains("Meter: public enum");
        await Assert.That(printed).DoesNotContain("Meter: enum");
        var reparsed = new DomainEvolution(TestCatalogs.Core, new Domain("_", []))
            .ApplyAndAnalyze(new PolyDslParser(printed, session).Parse(), session: session).Root!;
        await Assert.That(reparsed.Types.OfType<EnumType>().Single().Visibility).IsEqualTo(Visibility.Public);
        await Assert.That(new DomainDslPrinter(session).Print(reparsed)).IsEqualTo(printed);
    }

    private const string CleanConsumer = """
        domain Mcp
        uses billing

        Quota: entity {
          Id: Text
          Meter: Meter
          Deny: QuotaDenyReason default(None)
          Counter: Number default(0)
          Read: action (meter: Meter) {
            assign Meter to meter
            assign Deny to None
          }
          Reserve: action (charge: UsageCharge) {
            assign Counter to Counter + 1
          }
          Local: action (payload: LocalCharge) {
            assign Deny to None
          }
        }

        LocalCharge: value {
          Meter: Meter
          Quantity: Number
        }
        """;

    [Test]
    public async Task Consumer_UsesImportedPublicEnumsInStoredPropertyActionGuardAndPayload() {
        const string billing = """
            domain Billing

            Meter: public enum { Documents, Writes }
            QuotaDenyReason: public enum { None, Exceeded }

            UsageCharge: public value {
              Meter: Meter
              Quantity: Number
            }

            Ledger: public entity key(Id) {
              Id: Text
              Total: Number
              Record: public action (request: UsageCharge) {
              }
            }
            """;
        const string mcp = """
            domain Mcp
            uses billing

            Quota: entity {
              Id: Text
              Meter: Meter
              Deny: QuotaDenyReason default(None)
              Counter: Number default(0)
              OnlyDocs: policy { Meter is Documents }
              Read: action (meter: Meter) require OnlyDocs {
                assign Meter to meter
                assign Deny to None
              }
              Reserve: action (charge: UsageCharge) {
                assign Counter to Counter + 1
              }
            }
            """;

        var result = Compile(("billing.poly", billing), ("mcp.poly", mcp));
        var mcpDocument = File(result, "mcp.poly");

        await Assert.That(result.Succeeded).IsTrue().Because(
            string.Join("; ", result.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        await Assert.That(mcpDocument.Domain!.Types.OfType<EnumType>().Select(e => e.Name)).IsEmpty();
        await Assert.That(mcpDocument.Domain.ImportedContracts.Single().Enums.Select(e => e.Name))
            .IsEquivalentTo(new[] { "Meter", "QuotaDenyReason" });

        var typesFile = mcpDocument.Files.Single(file => file.FileName == "Poly.Types.cs").Source;
        await Assert.That(typesFile).Contains("public enum Meter");
        await Assert.That(typesFile).Contains("public enum QuotaDenyReason");
        // The consumer module carries one definition of each imported enum, never a duplicate copy.
        await Assert.That(Occurrences(typesFile, "public enum Meter")).IsEqualTo(1);
    }

    private static int Occurrences(string text, string value) {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal);
            index >= 0;
            index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    [Test]
    public async Task Consumer_LocalEnumClashWithImportedPublicEnum_IsDmcon001() {
        const string billing = """
            domain Billing
            Meter: public enum { Documents, Writes }
            """;
        const string mcp = """
            domain Mcp
            uses billing

            Meter: enum { LocalOnly }
            Quota: entity { Meter: Meter }
            """;

        var result = Compile(("billing.poly", billing), ("mcp.poly", mcp));
        var mcpDocument = File(result, "mcp.poly");

        await Assert.That(mcpDocument.Succeeded).IsFalse();
        await Assert.That(mcpDocument.Diagnostics.Any(d =>
            d.Code == "DMCON001" && d.IsError
            && d.Message.Contains("Meter") && d.Message.Contains("clashes"))).IsTrue();
    }

    [Test]
    public async Task Consumer_TwoSiblingContractsExportingSameEnum_IsDmcon001() {
        const string parity = """
            domain Parity
            ParityVerdict: public enum { Match, Diverge }
            """;
        const string cutoverContract = """
            domain CutoverContract
            ParityVerdict: public enum { Match, Diverge }
            """;
        const string consumer = """
            domain Cutover
            uses parity
            uses cutovercontract

            Check: entity { Verdict: ParityVerdict }
            """;

        var result = Compile(("parity.poly", parity), ("cutovercontract.poly", cutoverContract), ("cutover.poly", consumer));
        var cutover = File(result, "cutover.poly");

        await Assert.That(cutover.Succeeded).IsFalse();
        await Assert.That(cutover.Diagnostics.Any(d =>
            d.Code == "DMCON001" && d.IsError
            && d.Message.Contains("ParityVerdict") && d.Message.Contains("clashes"))).IsTrue();
    }

    [Test]
    public async Task Consumer_ImportedPublicEnumInPayloadAndActionParameter_CompilesAndEmits() {
        const string billing = """
            domain Billing
            ParityVerdict: public enum { Match, Diverge, Unmapped }
            VerdictReport: public value {
              Verdict: ParityVerdict
            }
            Report: public entity key(Id) {
              Id: Text
              Count: Number
              Record: public action (request: VerdictReport) {
              }
            }
            """;
        const string cutover = """
            domain Cutover
            uses billing

            Outcome: entity {
              Id: Text
              Verdict: ParityVerdict default(Match)
              Record: action (report: VerdictReport) {
                assign Verdict to Diverge
              }
            }
            """;

        var result = Compile(("billing.poly", billing), ("cutover.poly", cutover));
        var cutoverDocument = File(result, "cutover.poly");

        await Assert.That(cutoverDocument.Succeeded).IsTrue().Because(
            string.Join("; ", cutoverDocument.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var types = cutoverDocument.Files.Single(f => f.FileName == "Poly.Types.cs").Source;
        await Assert.That(types).Contains("public enum ParityVerdict");
    }

    [Test]
    public async Task Consumer_StoredContractValueType_StillFailsClosed() {
        const string billing = """
            domain Billing
            Meter: public enum { Documents, Writes }
            UsageCharge: public value {
              Meter: Meter
              Quantity: Number
            }
            Ledger: public entity {
              Charge: public action (request: UsageCharge) { }
            }
            """;
        const string mcp = """
            domain Mcp
            uses billing

            Quota: entity { Charge: UsageCharge }
            """;

        var result = Compile(("billing.poly", billing), ("mcp.poly", mcp));
        var mcpDocument = File(result, "mcp.poly");

        await Assert.That(mcpDocument.Succeeded).IsFalse();
        await Assert.That(mcpDocument.Diagnostics.Any(d =>
            (d.Code is "DMCON001" or "DMSTR006") && d.IsError
            && d.Message.Contains("UsageCharge"))).IsTrue();
    }

    [Test]
    public async Task Consumer_UsesImportedEntityReferenceInPayloadAndActionParameter() {
        const string authoring = """
            domain Authoring

            Document: public entity key(Id) {
              Id: Text
              Title: Text
              Status: public action (request: Text) {
              }
            }
            """;
        const string decomposition = """
            domain Decomposition
            uses authoring

            DocumentQuery: value {
              Document: DocumentRef
            }
            Ledger: entity {
              Id: Text
              Query: action (query: DocumentQuery) {
                assign Id to Id
              }
            }
            """;

        var result = Compile(("authoring.poly", authoring), ("decomposition.poly", decomposition));
        var doc = File(result, "decomposition.poly");

        await Assert.That(doc.Succeeded).IsTrue().Because(
            string.Join("; ", doc.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var contract = doc.Domain!.ImportedContracts.Single();
        await Assert.That(contract.Entities).Contains("Document");
        await Assert.That(contract.EntityKeys.Single().Entity).IsEqualTo("Document");
        await Assert.That(contract.EntityKeys.Single().KeyFields.Select(f => (f.Name, f.TypeName)))
            .IsEquivalentTo(new[] { ("Id", "Text") });
        // No sibling entity merged into the consumer domain or generated entity types.
        await Assert.That(doc.Domain.Types.OfType<Entity>().Select(e => e.Name)).IsEquivalentTo(new[] { "Ledger" });
        var types = doc.Files.Single(f => f.FileName == "Poly.Types.cs").Source;
        await Assert.That(types).Contains("public record DocumentRef");
        await Assert.That(Occurrences(types, "public record DocumentRef")).IsEqualTo(1);
    }

    [Test]
    public async Task Consumer_ImportedEntityStoredRefValueFieldCollectionAndOwned_AreRejected() {
        const string authoring = """
            domain Authoring
            Document: public entity key(Id) {
              Id: Text
              Title: Text
            }
            """;
        const string held = """
            domain Decomposition
            uses authoring

            Held: entity { Document: DocumentRef }
            """;
        const string typedEntity = """
            domain Decomposition
            uses authoring

            Field: value { Document: Document }
            """;
        const string navigation = """
            domain Decomposition
            uses authoring

            Folder: entity { Docs: many Document }
            """;
        const string owned = """
            domain Decomposition
            uses authoring

            Folder: entity { Doc: owned Document optional }
            """;

        var heldResult = Compile(("authoring.poly", authoring), ("held.poly", held));
        var heldDoc = File(heldResult, "held.poly");
        await Assert.That(heldDoc.Succeeded).IsFalse();
        await Assert.That(heldDoc.Diagnostics.Any(d =>
            d.Code == "DMCON001" && d.IsError && d.Message.Contains("DocumentRef"))).IsTrue();

        var typedResult = Compile(("authoring.poly", authoring), ("typed.poly", typedEntity));
        var typedDoc = File(typedResult, "typed.poly");
        await Assert.That(typedDoc.Succeeded).IsFalse();
        await Assert.That(typedDoc.Diagnostics.Any(d => d.Code == "DMCON020" && d.IsError)).IsTrue();

        var navResult = Compile(("authoring.poly", authoring), ("nav.poly", navigation));
        var navDoc = File(navResult, "nav.poly");
        await Assert.That(navDoc.Succeeded).IsFalse();
        await Assert.That(navDoc.Diagnostics.Any(d => d.Code == "DMCON020" && d.IsError)).IsTrue();

        var ownedResult = Compile(("authoring.poly", authoring), ("owned.poly", owned));
        var ownedDoc = File(ownedResult, "owned.poly");
        await Assert.That(ownedDoc.Succeeded).IsFalse();
        await Assert.That(ownedDoc.Diagnostics.Any(d => d.Code == "DMCON020" && d.IsError)).IsTrue();
    }

    [Test]
    public async Task Consumer_SingularImportedEntityNavigation_DerivesStoredKey() {
        const string authoring = """
            domain Authoring
            Document: public entity key(Id) {
              Id: Text
              Title: Text
            }
            """;
        const string direct = """
            domain Decomposition
            uses authoring

            ProjectionResult: entity {
              Id: Text
              draft: Document optional
            }
            """;

        var result = Compile(("authoring.poly", authoring), ("direct.poly", direct));
        var doc = File(result, "direct.poly");
        await Assert.That(doc.Succeeded).IsTrue().Because(
            string.Join("; ", doc.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var entity = doc.Domain!.Types.OfType<Entity>().Single(e => e.Name == "ProjectionResult");
        var nav = entity.Navigations.Single(n => n.Name == "draft");
        await Assert.That(nav.Target.TypeName).IsEqualTo("Document");
        await Assert.That(nav.Cardinality).IsEqualTo(RelationshipCardinality.OneToOne);
        await Assert.That(nav.IsOptional).IsTrue();
        await Assert.That(entity.Properties.Any(p => p.Name == "draftId")).IsFalse();
        await Assert.That(DirectRelationshipFacts.TryGetDerivedProperty(doc.Domain!, nav, doc.Analysis, out var derived)).IsTrue();
        await Assert.That(derived.Name).IsEqualTo("draftId");
        await Assert.That(derived.Type.TypeName).IsEqualTo("Text");
        // Generated C# entity carries the derived scalar property, never a navigation of the foreign type.
        var sources = string.Join("\n", doc.Files.Select(f => f.Source));
        await Assert.That(sources).Contains("DraftId");
        await Assert.That(sources).DoesNotContain("Document Draft");
        await Assert.That(sources).DoesNotContain("Document? Draft");
        var types = doc.Files.Single(f => f.FileName == "Poly.Types.cs").Source;
        await Assert.That(types).Contains("public record DocumentRef");

        // The printed DSL stays authored-only: the relationship, never the derived scalar.
        var printed = new Poly.Extensions.Dsl.DomainDslPrinter().Print(doc.Domain!);
        await Assert.That(printed).Contains("draft: one Document optional");
        await Assert.That(printed).DoesNotContain("draftId");
        var reparsed = new Poly.Extensions.Dsl.PolyDslParser(printed, doc.Session!).Parse();
        await Assert.That(reparsed.OfType<AddRelationshipChange>().Any(change =>
            change.Name == "draft" && change.IsOptional && change.Target.TypeName == "Document")).IsTrue();
    }

    [Test]
    public async Task Consumer_ImportedEnum_LowersAndSimulatesInModuleExecutor() {
        const string billing = """
            domain Billing
            Meter: public enum { Documents, Writes }
            """;
        const string mcp = """
            domain Mcp
            uses billing

            Quota: entity {
              Id: Text
              Meter: Meter
              Last: Meter default(Documents)
              Count: Number default(0)
              OnlyDocs: policy { Meter is Documents }
              Record: action (meter: Meter) require OnlyDocs {
                assign Meter to meter
                assign Count to Count + 1
              }
              Reset: action {
                assign Meter to Writes
              }
            }
            """;

        var result = Compile(("billing.poly", billing), ("mcp.poly", mcp));
        var document = File(result, "mcp.poly");
        await Assert.That(document.Succeeded).IsTrue().Because(
            string.Join("; ", result.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var executor = new ModuleInstanceExecutor(document.Domain!);
        var created = executor.Create("Quota", new Dictionary<string, object?> { ["Id"] = "q1", ["Meter"] = "Documents" });
        await Assert.That(created.Succeeded).IsTrue().Because(created.Error ?? "");
        var quota = created.Instance!;
        await Assert.That(Convert.ToString(quota.Bag["Last"], System.Globalization.CultureInfo.InvariantCulture))
            .IsEqualTo("Documents");

        var permitted = executor.Invoke(quota, "Record", new Dictionary<string, object?> { ["meter"] = "Documents" });
        await Assert.That(permitted.Succeeded).IsTrue().Because(permitted.Error ?? "");
        await Assert.That(quota.Bag["Count"]).IsEqualTo(1L);

        var blockedInvoke = executor.Invoke(quota, "Reset");
        await Assert.That(blockedInvoke.Succeeded).IsTrue().Because(blockedInvoke.Error ?? "");
        var blocked = executor.Invoke(quota, "Record", new Dictionary<string, object?> { ["meter"] = "Writes" });
        await Assert.That(blocked.Succeeded).IsFalse();
        await Assert.That(blocked.Failure!.Kind).IsEqualTo(FailureKind.Policy);
        await Assert.That(quota.Bag["Count"]).IsEqualTo(1L);
    }

    [Test]
    public async Task Consumer_ImportedReferencePayload_CompilesThroughChecksAndBuildFiles() {
        const string billing = """
            domain Billing
            Meter: public entity key(Id) {
              Id: Text
              Name: Text
              View: public action (request: Text) { }
            }
            """;
        const string mcp = """
            domain Mcp
            uses billing

            MeterQuery: value {
              Meter: MeterRef
            }
            Quota: entity {
              Id: Text
              Lookup: action (query: MeterQuery) {
                assign Id to Id
              }
            }
            """;

        var result = Compile(("billing.poly", billing), ("mcp.poly", mcp));
        var doc = File(result, "mcp.poly");
        await Assert.That(doc.Succeeded).IsTrue().Because(
            string.Join("; ", result.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var types = doc.Files.Single(f => f.FileName == "Poly.Types.cs").Source;
        await Assert.That(types).Contains("public record MeterRef");
    }

    [Test]
    public async Task Seams_DecompositionOracleFactKind_ProjectionImportsWithoutCopying() {
        const string decomposition = """
            domain Decomposition
            OracleFactKind: public enum { Document, Revision, Actor, Operation }
            OracleFact: public entity key(Id) {
              Id: Text
              Kind: OracleFactKind
              View: public action (request: OracleFactQuery) { }
            }
            OracleFactQuery: public value {
              FactKey: Text
              Kind: OracleFactKind
            }
            """;
        const string projection = """
            domain Projection
            uses decomposition

            ProjectionQuery: value {
              Fact: OracleFactRef
            }
            Mapping: entity {
              Id: Text
              Kind: OracleFactKind
              Facts: action (query: OracleFactQuery) {
                assign Kind to Document
              }
              Ask: action (query: ProjectionQuery) {
                assign Kind to Revision
              }
            }
            """;

        var result = Compile(("decomposition.poly", decomposition), ("projection.poly", projection));
        var doc = File(result, "projection.poly");
        await Assert.That(doc.Succeeded).IsTrue().Because(
            string.Join("; ", result.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var contract = doc.Domain!.ImportedContracts.Single();
        await Assert.That(contract.Enums.Select(e => e.Name)).IsEquivalentTo(new[] { "OracleFactKind" });
        await Assert.That(contract.EntityKeys.Single().ReferenceTypeName).IsEqualTo("OracleFactRef");
        await Assert.That(contract.Endpoints.Single(e => e.Name == "View").IsReadOnlyQuery).IsTrue();
        await Assert.That(doc.Domain.Types.OfType<EnumType>().Select(e => e.Name)).IsEmpty();
    }

    [Test]
    public async Task KeylessPublicEntity_StaysNameOnlyAndHasNoReferencePayloadType() {
        const string authoring = """
            domain Authoring
            Note: public entity {
              Title: Text
            }
            """;
        const string consumer = """
            domain Consumer
            uses authoring

            Q: value { N: NoteRef }
            """;
        const string direct = """
            domain Consumer
            uses authoring

            Q: value { N: Note }
            """;

        var contract = SurfaceOf(authoring);
        await Assert.That(contract.Entities).Contains("Note");
        await Assert.That(contract.EntityKeys).IsEmpty();

        var withRef = Compile(("authoring.poly", authoring), ("consumer.poly", consumer));
        var refDoc = File(withRef, "consumer.poly");
        await Assert.That(refDoc.Succeeded).IsFalse();
        await Assert.That(refDoc.Diagnostics.Any(d => d.IsError && d.Message.Contains("NoteRef"))).IsTrue();

        var withEntity = Compile(("authoring.poly", authoring), ("direct.poly", direct));
        var directDoc = File(withEntity, "direct.poly");
        await Assert.That(directDoc.Succeeded).IsFalse();
        await Assert.That(directDoc.Diagnostics.Any(d =>
            d.Code == "DMCON020" && d.IsError && d.Message.Contains("no key schema"))).IsTrue();
    }

    [Test]
    public async Task Consumer_LocalEntityClashingWithImportedEntity_IsDmcon001() {
        const string authoring = """
            domain Authoring
            Document: public entity key(Id) {
              Id: Text
            }
            """;
        const string consumer = """
            domain Decomposition
            uses authoring

            Document: entity { Title: Text }
            Q: value { D: DocumentRef }
            """;

        var result = Compile(("authoring.poly", authoring), ("decomposition.poly", consumer));
        var doc = File(result, "decomposition.poly");
        await Assert.That(doc.Succeeded).IsFalse();
        await Assert.That(doc.Diagnostics.Any(d =>
            d.Code == "DMCON001" && d.IsError && d.Message.Contains("Document") && d.Message.Contains("clashes"))).IsTrue();
    }

    [Test]
    public async Task Consumer_BindingProducerOperation_IsOperationBindRemoved() {
        const string billing = """
            domain Billing
            UsageCharge: public value {
              Quantity: Number
            }
            Ledger: public entity key(Id) {
              Id: Text
              Total: Number
              Record: public action (request: UsageCharge) {
                assign Total to Total
              }
              Read: public action (request: UsageCharge) {
              }
            }
            """;
        const string consumer = """
            domain Mcp
            uses billing

            Quota: entity {
              Id: Text
              Record: action (request: UsageCharge) { }
              Read: action (request: UsageCharge) { }
            }
            Record: bind Billing Record to Record request
            Read: bind Billing Read to Read request
            """;

        var result = Compile(("billing.poly", billing), ("mcp.poly", consumer));
        var mcp = File(result, "mcp.poly");
        await Assert.That(mcp.Succeeded).IsFalse();
        await Assert.That(mcp.Diagnostics.Any(d => d.Code == "DMCON021")).IsFalse();
        var removed = mcp.Diagnostics.Where(d => d.IsError).ToList();
        await Assert.That(removed.Count).IsEqualTo(1);
        await Assert.That(removed[0].Message).Contains("bind");
        await Assert.That(removed[0].Message).Contains("removed");
        await Assert.That(removed[0].Message).Contains("invoke");
    }

    [Test]
    public async Task Consumer_ReadOnlyClassification_HandlesConditionalAndLoopBodies() {
        const string billing = """
            domain Billing
            UsageCharge: public value {
              Quantity: Number
            }
            Ledger: public entity key(Id) {
              Id: Text
              Total: Number
              Kids: many Kid
              ConditionalMutation: public action (request: UsageCharge) {
                if (Total > 0) { assign Total to Total }
              }
              LoopMutation: public action (request: UsageCharge) {
                for k in Kids { assign Total to Total }
              }
              ConditionalRead: public action (request: UsageCharge) {
                if (Total > 0) { }
              }
            }
            Kid: public entity { N: Number }
            """;

        var contract = SurfaceOf(billing);
        await Assert.That(contract.Endpoints.Single(e => e.Name == "ConditionalMutation").IsReadOnlyQuery).IsFalse();
        await Assert.That(contract.Endpoints.Single(e => e.Name == "LoopMutation").IsReadOnlyQuery).IsFalse();
        await Assert.That(contract.Endpoints.Single(e => e.Name == "ConditionalRead").IsReadOnlyQuery).IsTrue();
    }

    [Test]
    public async Task Consumer_LinkedDataExport_UsesOwnersIriAndOnlyReferencedImportedTypes() {
        const string billing = """
            domain Billing
            Meter: public enum { Documents, Writes }
            UnusedMeter: public enum { A, B }
            Ledger: public entity key(Id) {
              Id: Text
              Meter: Meter
            }
            """;
        const string mcp = """
            domain Mcp
            uses billing
            Quota: entity {
              Id: Text
              Meter: Meter
            }
            """;

        var result = Compile(("billing.poly", billing), ("mcp.poly", mcp));
        var mcpDocument = File(result, "mcp.poly");
        await Assert.That(mcpDocument.Succeeded).IsTrue().Because(
            string.Join("; ", result.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var jsonLd = JsonLdExporter.Export(mcpDocument.Domain!);
        await Assert.That(jsonLd).Contains("urn:poly:Billing/Meter");
        await Assert.That(jsonLd).DoesNotContain("urn:poly:Mcp/Meter");
        await Assert.That(jsonLd).DoesNotContain("UnusedMeter");
    }

    [Test]
    public async Task Consumer_PublicEnumBodyChange_InvalidatesFingerprintPin() {
        const string billing = """
            domain Billing
            Meter: public enum { Documents, Writes }
            """;
        const string changed = """
            domain Billing
            Meter: public enum { Documents, Writes, Agents }
            """;
        var fingerprint = FingerprintOf(billing);
        var pinnedConsumer = $$"""
            domain Mcp
            uses billing {{fingerprint}}

            Quota: entity { Meter: Meter }
            """;

        var matching = Compile(("billing.poly", billing), ("mcp.poly", pinnedConsumer));
        await Assert.That(matching.Succeeded).IsTrue();

        var stale = Compile(("billing.poly", changed), ("mcp.poly", pinnedConsumer));
        var mcp = File(stale, "mcp.poly");
        await Assert.That(mcp.Succeeded).IsFalse();
        await Assert.That(mcp.Diagnostics.Any(d => d.Code == "DMCON010" && d.IsError)).IsTrue();
    }
}
