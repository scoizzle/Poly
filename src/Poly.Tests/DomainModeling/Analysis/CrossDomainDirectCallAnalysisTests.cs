using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.ContractFill;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Extensions.Product;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// Direct cross-domain access surface: producer entity surfaces, direct relationship and
/// &lt;Entity&gt;Ref parameter invoke/field/policy reads, analysis metadata, and operation bind removal.
/// </summary>
public sealed class CrossDomainDirectCallAnalysisTests {
    private static WorkspaceCompiler Compiler() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

    private static WorkspaceCompileResult Compile(params (string File, string Source)[] documents) =>
        Compiler().Analyze([.. documents.Select(document => new WorkspaceDocument(document.File, document.Source))]);

    private static CompileResult Document(WorkspaceCompileResult result, string file) =>
        result.Documents.Single(document => Path.GetFileName(document.File) == file);

    private static string Diagnostics(WorkspaceCompileResult result) =>
        string.Join("; ", result.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));

    private static ImportedContract SurfaceOf(string source) {
        var result = Compile(("producer.poly", source));
        var document = result.Documents.Single();
        if (document.Domain is null)
            throw new InvalidOperationException(Diagnostics(result));
        return new InternalDomainProducer().Produce(document.Domain);
    }

    private const string Producer = """
        domain Authoring

        public value Note {
          text: Text
        }

        public entity Proposal key(Id) {
          Id: Text
          Title: Text
          Limit: Number default(0)
          Ready: policy { Limit > 0 }
          public action Noop { }
          public action Ping (note: Note) { }
          public action Tag (count: Number, label: Text) { }
          public action Touch { assign Limit to Limit + 1 }
          Hidden: action { }
        }
        """;

    [Test]
    public async Task Producer_EntitySurface_ExportsPublicActionsFieldsPolicies_AndFingerprintTracksSurface() {
        const string surfaceSource = """
            domain Authoring
            public value Payload { text: Text }
            public entity Proposal key(Id) {
              Id: Text
              Title: Text
              Limit: Number
              Ready: policy { Limit > 0 }
              public action Noop { }
              public action One (request: Payload) require Ready { }
              public action Two (a: Number, b: Text) { }
              Hidden: action { }
            }
            """;
        var mutated = surfaceSource.Replace(
            "public action Noop { }",
            "public action Noop { assign Limit to Limit + 1 }");

        var contract = SurfaceOf(surfaceSource);
        var surface = contract.EntitySurfaces.Single(s => s.Entity == "Proposal");
        await Assert.That(surface.Actions.Select(a => a.Name).OrderBy(n => n, StringComparer.Ordinal))
            .IsEquivalentTo(new[] { "Noop", "One", "Two" });
        var one = surface.Actions.Single(a => a.Name == "One");
        await Assert.That(one.Parameters.Select(p => (p.Name, p.TypeName)))
            .IsEquivalentTo(new[] { ("request", "Payload") });
        await Assert.That(one.IsReadOnly).IsTrue();
        await Assert.That(one.Preconditions.Select(p => p.Name)).Contains("Ready");
        var two = surface.Actions.Single(a => a.Name == "Two");
        await Assert.That(two.Parameters.Select(p => (p.Name, p.TypeName)))
            .IsEquivalentTo(new[] { ("a", "Number"), ("b", "Text") });
        await Assert.That(surface.Actions.Single(a => a.Name == "Noop").Parameters).IsEmpty();
        await Assert.That(surface.Fields.Select(f => (f.Name, f.TypeName)))
            .IsEquivalentTo(new[] { ("Id", "Text"), ("Title", "Text"), ("Limit", "Number") });
        await Assert.That(surface.Policies).IsEquivalentTo(new[] { "Ready" });

        await Assert.That(SurfaceOf(mutated).Fingerprint).IsNotEqualTo(contract.Fingerprint);
    }

    [Test]
    public async Task DirectRelationship_InvokeAndMemberRead_CompileForReadAndMutatingPublicActions() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              Link: Proposal optional
              TitleCopy: Text default("")
              Go: action (note: Note) {
                invoke Link.Ping(note: note)
                invoke Link.Noop
                invoke Link.Touch
                invoke Link.Tag(count: 1, label: "x")
                assign TitleCopy to Link.Title
                assign TitleCopy to Link Title
              }
              PolicyCheck: action {
                if (Link.Ready) { assign TitleCopy to Link.Title }
                if (Link Ready) { assign TitleCopy to Link Title }
              }
            }
            """;
        var result = Compile(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsTrue().Because(Diagnostics(result));
        await Assert.That(document.Diagnostics.Any(d => d.Code == "DMCON021")).IsFalse();

        var domain = document.Domain!;
        var feed = domain.Types.OfType<Entity>().Single(e => e.Name == "Feed");
        var relation = feed.Navigations.Single(n => n.Name == "Link");
        var target = CrossDomainAccess.ResolveRoot(
            domain, feed, null, "Link", out var resolved, out _);
        await Assert.That(target).IsEqualTo(CrossDomainRootStatus.Resolved);
        await Assert.That(resolved!.Entity).IsEqualTo("Proposal");
        await Assert.That(resolved.RelationshipName).IsEqualTo("Link");
        await Assert.That(resolved.DerivedKeyPropertyName).IsEqualTo("LinkId");
        await Assert.That(CrossDomainAccess.TryResolveRelationshipTarget(
            domain, relation, out _, out _, out var surface)).IsTrue();
        await Assert.That(surface).IsNotNull();
        await Assert.That(surface!.Actions.Select(a => a.Name)).Contains("Touch");
        var go = feed.Actions.Single(a => a.Name == "Go");
        var invokes = go.Effects.OfType<InvokeActionEffect>().ToList();
        await Assert.That(invokes.Count).IsEqualTo(4);
        await Assert.That(invokes.All(effect =>
            document.Analysis!.GetMetadata<CrossDomainInvokeMetadata>(effect) is not null)).IsTrue();
        var policyCheck = feed.Actions.Single(a => a.Name == "PolicyCheck");
        var condition = policyCheck.Effects.OfType<ConditionalEffect>().First().Condition;
        var read = document.Analysis!.GetMetadata<CrossDomainMemberReadMetadata>(condition);
        await Assert.That(read).IsNotNull();
        await Assert.That(read!.PolicyName).IsEqualTo("Ready");
    }

    [Test]
    public async Task RefParameter_InvokeAndMemberRead_Compile() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              TitleCopy: Text default("")
              Go: action (run: ProposalRef) {
                invoke run.Noop
                assign TitleCopy to run.Title
                assign TitleCopy to run Title
                if (run.Ready) { assign TitleCopy to run.Title }
              }
            }
            """;
        var result = Compile(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsTrue().Because(Diagnostics(result));
        var domain = document.Domain!;
        var feed = domain.Types.OfType<Entity>().Single(e => e.Name == "Feed");
        var go = feed.Actions.Single(a => a.Name == "Go");
        var status = CrossDomainAccess.ResolveRoot(
            domain, feed, new Dictionary<string, string> { ["run"] = "ProposalRef" },
            "run", out var resolved, out _);
        await Assert.That(status).IsEqualTo(CrossDomainRootStatus.Resolved);
        await Assert.That(resolved!.SourceKind).IsEqualTo(CrossDomainAccessSourceKind.RefParameter);
        await Assert.That(resolved.RefParameterName).IsEqualTo("run");
        await Assert.That(CrossDomainAccess.TryResolveRefParameterTarget(
            domain, go, "run", out _, out _, out _)).IsTrue();
    }

    [Test]
    public async Task ExternalContract_OutboundOperation_RemainsSurfaceMetadata_WithoutNotBoundPort() {
        const string dsl = """
            domain Shop

            Mailer: contract external mailer v1 {
              Message: value { To: Text }
              Send: outbound operation Message
            }

            Order: entity {
              Id: Text
              Notify: action (message: Message) { }
            }
            """;
        var result = Compile(("shop.poly", dsl));
        var document = Document(result, "shop.poly");
        await Assert.That(document.Succeeded).IsTrue().Because(Diagnostics(result));
        var contract = document.Domain!.ImportedContracts.Single();
        var endpoint = contract.Endpoints.Single();
        await Assert.That(endpoint.Name).IsEqualTo("Send");
        await Assert.That(endpoint.Kind).IsEqualTo(ContractEndpointKind.Operation);
        await Assert.That(endpoint.Direction).IsEqualTo(ContractEndpointDirection.Outbound);
        var emitted = document.Files.Select(file => file.Source).ToList();
        await Assert.That(emitted.Any(source =>
            source.Contains("IMailerOperations", StringComparison.Ordinal)
            || source.Contains("is not bound in this workspace", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task RefParameter_ForwardedToLocalAction_Compiles() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              TitleCopy: Text default("")
              Go: action (run: ProposalRef) {
                invoke Helper(other: run)
              }
              Helper: action (other: ProposalRef) {
                assign TitleCopy to other.Title
                invoke other.Noop
              }
            }
            """;
        var result = Compile(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsTrue().Because(Diagnostics(result));
    }

    [Test]
    public async Task DirectRelationship_InvokeInternalAction_FailsWithClearError() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              Link: Proposal optional
              Go: action { invoke Link.Hidden }
            }
            """;
        var result = Compile(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        await Assert.That(document.Diagnostics.Any(d =>
            d.Code == DomainModelDiagnosticCodes.CrossDomainAccess && d.IsError
            && d.Message.Contains("Hidden") && d.Message.Contains("not a public action"))).IsTrue();
    }

    [Test]
    public async Task DirectRelationship_InvokeArgumentType_IsCheckedAgainstImportedAction() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              Link: Proposal optional
              Go: action {
                invoke Link.Ping(note: "wrong")
              }
            }
            """;
        var result = Compile(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        await Assert.That(document.Diagnostics.Any(d =>
            d.IsError && d.Message.Contains("type mismatch") && d.Message.Contains("note")
            && d.Message.Contains("Ping"))).IsTrue();
    }

    [Test]
    public async Task DirectRelationship_ReadMissingField_FailsWithClearError() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              Link: Proposal optional
              TitleCopy: Text default("")
              Go: action {
                assign TitleCopy to Link.Missing
              }
              Path: action {
                assign TitleCopy to Link Missing
              }
            }
            """;
        var result = Compile(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        await Assert.That(document.Diagnostics.Any(d =>
            d.Code == DomainModelDiagnosticCodes.CrossDomainAccess && d.IsError
            && d.Message.Contains("Missing") && d.Message.Contains("not a public field or policy"))).IsTrue();
    }

    [Test]
    public async Task NoRelationshipOrRefTarget_Invoke_FailsWithClearError() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              Go: action { invoke run.Noop }
            }
            """;
        var result = Compile(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        await Assert.That(document.Diagnostics.Any(d =>
            d.IsError && d.Message.Contains("relationship") && d.Message.Contains("<Entity>Ref")
            && d.Message.Contains("action parameter"))).IsTrue();
    }

    [Test]
    public async Task OperationBind_IsRemoved_DirectFormRequired_AndNotReadOnlyError() {
        const string billing = """
            domain Billing
            public value UsageCharge { Quantity: Number }
            public entity Ledger key(Id) {
              Id: Text
              Total: Number
              public action Record (request: UsageCharge) { assign Total to Total }
              public action Read (request: UsageCharge) { }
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
        var mcp = Document(result, "mcp.poly");
        await Assert.That(mcp.Succeeded).IsFalse();
        await Assert.That(mcp.Diagnostics.Any(d => d.Code == "DMCON021")).IsFalse();
        var operationErrors = mcp.Diagnostics.Where(d =>
            d.Code == DomainModelDiagnosticCodes.ContractOperationBindRemoved && d.IsError).ToList();
        await Assert.That(operationErrors.Count).IsEqualTo(2);
        await Assert.That(operationErrors.All(d =>
            d.Message.Contains("bind") && d.Message.Contains("removed")
            && d.Message.Contains("invoke") && d.Message.Contains("relationship")
            && d.Message.Contains("<Entity>Ref"))).IsTrue();
    }

    [Test]
    public async Task EventBind_RemainsAccepted() {
        const string authoring = """
            domain Authoring
            public value NotePayload { documentId: Text }
            public entity Proposal key(Id) {
              Id: Text
              public action Accept (request: NotePayload) { }
            }
            Accepted: event NotePayload on Proposal.Accept
            """;
        const string consumer = """
            domain Realtime
            uses authoring
            Feed: entity {
              Id: Text
              sourceProposal: Proposal optional
              Accepted: action (request: NotePayload) { }
            }
            Observe: bind Authoring Accepted to Accepted request
            """;
        var result = Compile(("authoring.poly", authoring), ("realtime.poly", consumer));
        var realtime = Document(result, "realtime.poly");
        await Assert.That(realtime.Succeeded).IsTrue().Because(Diagnostics(result));
        var binding = realtime.Domain!.ContractBindings.Single();
        var metadata = realtime.Analysis!.GetMetadata<ContractBindingMetadata>(binding);
        await Assert.That(metadata).IsNotNull();
        await Assert.That(metadata!.EndpointKind).IsEqualTo(ContractEndpointKind.Event);
    }

    [Test]
    public async Task StageVariant_WithAnyMutation_IsMutatingOnSurface() {
        const string billing = """
            domain Billing
            public entity Entitlement key(Id) {
              Id: Text
              Limit: Number default(0)
              Draft: stage {
                public action StageBump { }
              }
              Live: stage {
                public action StageBump { assign Limit to Limit + 1 }
              }
            }
            """;
        var contract = SurfaceOf(billing);
        var surface = contract.EntitySurfaces.Single(surface => surface.Entity == "Entitlement");
        await Assert.That(surface.Actions.Single(action => action.Name == "StageBump").IsReadOnly).IsFalse();
    }

    [Test]
    public async Task StageOrConstructionPolicy_CrossDomainRead_IsDmcon028() {
        const string billing = """
            domain Billing
            public entity Entitlement key(Id) {
              Id: Text
              Limit: Number default(0)
              Positive: policy { Limit > 0 }
            }
            """;
        const string stageRequire = """
            domain Mcp
            uses billing
            Quota: entity key(Id) {
              Id: Text
              entitlement: Entitlement optional
              Open: stage require LinkOk {
                Go: action { }
              }
              LinkOk: policy { entitlement.Positive }
            }
            """;
        const string invariant = """
            domain Mcp
            uses billing
            Quota: entity key(Id) {
              Id: Text
              entitlement: Entitlement optional
              Limit: Number default(0)
              Checked: policy { Limit <= entitlement.Limit }
            }
            """;
        var stageResult = Compile(("billing.poly", billing), ("mcp.poly", stageRequire));
        var stageDoc = Document(stageResult, "mcp.poly");
        await Assert.That(stageDoc.Succeeded).IsFalse();
        await Assert.That(stageDoc.Diagnostics.Any(d =>
            d.Code == DomainModelDiagnosticCodes.CrossDomainAccess && d.IsError
            && d.Message.Contains("Create"))).IsTrue().Because(Diagnostics(stageResult));
        var invariantResult = Compile(("billing.poly", billing), ("mcp.poly", invariant));
        var invariantDoc = Document(invariantResult, "mcp.poly");
        await Assert.That(invariantDoc.Succeeded).IsFalse();
        await Assert.That(invariantDoc.Diagnostics.Any(d =>
            (d.Code == DomainModelDiagnosticCodes.CrossDomainAccess
                || d.Code == DomainModelDiagnosticCodes.UnsupportedConstructionInvariant)
            && d.IsError)).IsTrue().Because(Diagnostics(invariantResult));
    }
}
