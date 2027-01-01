using System.Text.Json.Nodes;

using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.ContractFill;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;

using ValueType = Poly.DomainModeling.Ontology.ValueType;
using Poly.DomainModeling.Queries;
using Poly.Extensions.CSharp;
using Poly.Extensions.Dsl;
using Poly.Extensions.Product;
using Poly.Grammar;
using Poly.Mcp.Tools;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// #1504 slice 1: noun-first actor declarations with body key/claim statements, ActorMetadata,
/// storage classification, structural validation, evolution, contract exclusion, exports and
/// two-host parity for plain actor actions.
/// </summary>
public sealed class ActorDeclarationTests {
    private static (Domain Domain, AnalysisResult Analysis) Analyze(string poly) => EvolvedDomain.FromDsl(poly);

    private static GrammarException ParseError(string poly) =>
        Assert.Throws<GrammarException>(() => new PolyDslParser(poly).Parse());

    private static Entity EntityOf(Domain domain, string name) =>
        domain.Types.OfType<Entity>().Single(e => e.Name == name);

    private static EntityStructureMetadata StructureOf(Domain domain, AnalysisResult analysis, string name) =>
        analysis.GetMetadata<EntityStructureMetadata>(EntityOf(domain, name))!;

    private static bool HasError(IReadOnlyList<Diagnostic> diagnostics, string code) =>
        diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error && d.Code == code);

    private static IReadOnlyList<Diagnostic> ActorErrors(IReadOnlyList<Diagnostic> diagnostics) =>
        [.. diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error && d.Code == DomainModelDiagnosticCodes.InvalidActorMetadata)];

    private const string FullActorDocument = """
        domain Actors

        Employee: actor {
          Email: Text key
          Department: Text claim
          Role: Text claim
          Title: Text optional
          Active: stage {
            Promote: action {
              assign Title to "ops"
            }
          }
        }

        ServiceAccount: actor {
          Subject: Text key
        }

        Contractor: actor {
          Email: Text key length(3, 120)
          DisplayName: Text
        }
        """;

    [Test]
    public async Task ActorDocument_ParsesMetadata_AndPrintsCanonicalRoundTrip() {
        var (domain, analysis) = Analyze(FullActorDocument);
        await Assert.That(analysis.HasErrors).IsFalse();

        var employee = EntityOf(domain, "Employee");
        await Assert.That(employee.Actor).IsNotNull();
        await Assert.That(employee.Actor!.PrincipalKeyProperty).IsEqualTo("Email");
        await Assert.That(employee.Actor.ClaimProperties).IsEquivalentTo(new[] { "Department", "Role" });
        await Assert.That(employee.Stages.Single().Name).IsEqualTo("Active");

        var service = EntityOf(domain, "ServiceAccount");
        await Assert.That(service.Actor!.PrincipalKeyProperty).IsEqualTo("Subject");
        await Assert.That(service.Actor.ClaimProperties).IsEmpty();
        await Assert.That(service.Stages).IsEmpty();

        await Assert.That(StructureOf(domain, analysis, "Employee").ActorStorage).IsEqualTo(ActorStorageMode.Profile);
        await Assert.That(StructureOf(domain, analysis, "ServiceAccount").ActorStorage).IsEqualTo(ActorStorageMode.PrincipalOnly);
        await Assert.That(StructureOf(domain, analysis, "Contractor").ActorStorage).IsEqualTo(ActorStorageMode.Profile);

        var contractor = EntityOf(domain, "Contractor");
        await Assert.That(contractor.Actor!.ClaimProperties).IsEmpty();
        await Assert.That(employee.KeyProperties).IsEquivalentTo(new[] { "Email" });

        var printed = new DomainDslPrinter().Print(domain);
        await Assert.That(printed).Contains("Employee: actor {");
        await Assert.That(printed).Contains("Email: Text key");
        await Assert.That(printed).Contains("Department: Text claim");
        await Assert.That(printed).Contains("ServiceAccount: actor {");
        await Assert.That(printed).Contains("Email: Text key length(3, 120)");

        var (reparsed, reanalysis) = Analyze(printed);
        await Assert.That(reanalysis.HasErrors).IsFalse();
        await Assert.That(new DomainDslPrinter().Print(reparsed)).IsEqualTo(printed);
    }

    [Test]
    public async Task Actor_StorageClassification_DistinguishesPrincipalOnlyProfileAndSnapshot() {
        const string poly = """
            domain ActorStorage

            Auditor: actor {
              Subject: Text key
              Region: Text claim
            }

            ProfileActor: actor {
              Email: Text key
              DisplayName: Text
            }

            SnapshotActor: actor {
              Email: Text key
              Department: Text claim
            }

            Ticket: entity {
              Title: Text
              Reviewer: SnapshotActor optional
            }
            """;

        var (domain, analysis) = Analyze(poly);
        await Assert.That(analysis.HasErrors).IsFalse();

        await Assert.That(StructureOf(domain, analysis, "Auditor").ActorStorage).IsEqualTo(ActorStorageMode.PrincipalOnly);
        await Assert.That(StructureOf(domain, analysis, "ProfileActor").ActorStorage).IsEqualTo(ActorStorageMode.Profile);
        await Assert.That(StructureOf(domain, analysis, "SnapshotActor").ActorStorage).IsEqualTo(ActorStorageMode.PrincipalSnapshot);
        await Assert.That(StructureOf(domain, analysis, "Ticket").ActorStorage).IsNull();

        var auditor = EntityOf(domain, "Auditor");
        await Assert.That(auditor.Actor!.ClassifyStorage(auditor, referencedAsEntity: false)).IsEqualTo(ActorStorageMode.PrincipalOnly);
        var snapshot = EntityOf(domain, "SnapshotActor");
        await Assert.That(snapshot.Actor!.ClassifyStorage(snapshot, referencedAsEntity: true)).IsEqualTo(ActorStorageMode.PrincipalSnapshot);
    }

    [Test]
    public async Task Actor_MissingKey_IsInvalidActorMetadata() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain D
            Person: actor {
              Name: Text
            }
            """);

        await Assert.That(ActorErrors(errors).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Actor_DuplicateKeyModifiers_AreAPositionedParseError() {
        var ex = ParseError("""
            domain D
            Person: actor {
              Email: Text key
              Other: Text key
            }
            """);

        await Assert.That(ex.Line).IsEqualTo(4);
        await Assert.That(ex.Column).IsGreaterThan(0);
    }

    [Test]
    public async Task Actor_OptionalKey_IsInvalidActorMetadata() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain D
            Person: actor {
              Email: Text optional key
            }
            """);

        await Assert.That(ActorErrors(errors).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Actor_PrefixedKey_IsInvalidActorMetadata() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain D
            Person: actor {
              Email: Text key prefixed("p_")
            }
            """);

        await Assert.That(ActorErrors(errors).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Actor_NonTextKey_IsInvalidActorMetadata() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain D
            Person: actor {
              Id: Number key
            }
            """);

        await Assert.That(ActorErrors(errors).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Actor_ValueTypeKey_IsInvalidActorMetadata() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain D
            Money: value {
              Amount: Number
            }
            Person: actor {
              Email: Money key
            }
            """);

        await Assert.That(ActorErrors(errors).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Actor_DefaultKey_IsInvalidActorMetadata() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain D
            Person: actor {
              Email: Text key default("x")
            }
            """);

        await Assert.That(ActorErrors(errors).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Actor_AssignedKey_IsInvalidActorMetadata() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain D
            Person: actor {
              Email: Text key
              Change: action {
                assign Email to "other@example.com"
              }
            }
            """);

        await Assert.That(ActorErrors(errors).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Actor_ClaimCannotAlsoBeTheKey() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain D
            Person: actor {
              Email: Text key claim
            }
            """);

        await Assert.That(ActorErrors(errors).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Actor_PrefixedClaim_IsInvalidActorMetadata() {
        var errors = EvolvedDomain.ErrorsOf("""
            domain D
            Person: actor {
              Email: Text key
              Department: Text claim prefixed("d_")
            }
            """);

        await Assert.That(ActorErrors(errors).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Actor_DuplicateClaimModifier_IsAPositionedParseError() {
        var ex = ParseError("""
            domain D
            Person: actor {
              Email: Text key
              Department: Text claim claim
            }
            """);

        await Assert.That(ex.Line).IsEqualTo(4);
        await Assert.That(ex.Column).IsGreaterThan(0);
    }

    [Test]
    public async Task Actor_ClaimsMustBeDistinctOwnProperties() {
        var (domain, _) = Analyze("""
            domain D
            Person: actor {
              Email: Text key
              Department: Text
            }
            """);

        var missing = new DomainEvolution(TestCatalogs.Core, domain)
            .ApplyAndAnalyze([new SetEntityActorChange("Person", new ActorMetadata("Email", ["Missing"]))]);
        await Assert.That(ActorErrors([.. missing.Analysis.Diagnostics]).Count).IsEqualTo(1);

        var duplicate = new DomainEvolution(TestCatalogs.Core, domain)
            .ApplyAndAnalyze([new SetEntityActorChange("Person", new ActorMetadata("Email", ["Department", "Department"]))]);
        await Assert.That(ActorErrors([.. duplicate.Analysis.Diagnostics]).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Actor_HeaderKeyClause_IsAPositionedParseError() {
        var ex = ParseError("""
            domain D
            Person: actor key(Email) {
              Email: Text
            }
            """);

        await Assert.That(ex.Line).IsEqualTo(2);
        await Assert.That(ex.Column).IsGreaterThan(0);
    }

    [Test]
    public async Task Actor_ContextualKeyAndClaimNames_StillWorkAsProperties() {
        var (domain, analysis) = Analyze("""
            domain D
            Person: actor {
              Email: Text key
              key: Text
              claim: Text
            }
            """);
        await Assert.That(analysis.HasErrors).IsFalse();
        var person = EntityOf(domain, "Person");
        await Assert.That(person.Properties.Select(p => p.Name)).IsEquivalentTo(new[] { "Email", "key", "claim" });
        await Assert.That(person.Actor!.PrincipalKeyProperty).IsEqualTo("Email");
        await Assert.That(person.KeyProperties).IsEquivalentTo(new[] { "Email" });
        var printed = new DomainDslPrinter().Print(domain);
        var (reparsed, reanalysis) = Analyze(printed);
        await Assert.That(reanalysis.HasErrors).IsFalse();
        await Assert.That(new DomainDslPrinter().Print(reparsed)).IsEqualTo(printed);
    }

    [Test]
    public async Task Actor_VisibilityMarks_ArePositionedParseErrors() {
        var cases = new[] {
            ("public actor Employee {\n  Email: Text key\n}", 2, 1),
            ("internal actor Employee {\n  Email: Text key\n}", 2, 1),
            ("Employee: public actor {\n  Email: Text key\n}", 2, 11),
            ("Employee: internal actor {\n  Email: Text key\n}", 2, 11),
        };
        foreach (var (body, line, column) in cases) {
            var ex = ParseError($"domain D\n{body}");
            await Assert.That(ex.Line).IsEqualTo(line).Because(body);
            await Assert.That(ex.Column).IsEqualTo(column).Because(body);
        }
    }

    [Test]
    public async Task Actor_ProgrammaticVisibilityMark_IsVisibilityUnsupported() {
        var entity = new Entity("Employee",
            [new Property("Email", new DomainTypeReference("Text"), [])], [], [], []) {
            Visibility = Visibility.Public,
            Actor = new ActorMetadata("Email", []),
        };
        var domain = ValidDomain.Create("D", [entity]);
        var analysis = DomainModelAnalyzer.Analyze(domain);

        await Assert.That(analysis.Diagnostics.Any(d =>
            d.Severity == DiagnosticSeverity.Error
            && d.Code == DomainModelDiagnosticCodes.VisibilityUnsupported)).IsTrue();
    }

    [Test]
    public async Task Actor_PropertyModifiersOnValueType_AreRefused() {
        var keyOnValue = ParseError("""
            domain D
            Money: value {
              Email: Text key
            }
            """);
        await Assert.That(keyOnValue.Line).IsGreaterThan(0);
        await Assert.That(keyOnValue.Column).IsGreaterThan(0);

        var claimOnValue = ParseError("""
            domain D
            Money: value {
              Department: Text claim
            }
            """);
        await Assert.That(claimOnValue.Line).IsGreaterThan(0);
        await Assert.That(claimOnValue.Column).IsGreaterThan(0);
    }

    [Test]
    public async Task Actor_MetadataOnValueType_EvolutionFailsClosed() {
        var start = ValidDomain.Create("D", [
            new ValueType("Money", [new Property("Amount", new DomainTypeReference("Number"), [])], []),
        ]);
        var result = new DomainEvolution(TestCatalogs.Core, start)
            .Apply([new SetEntityActorChange("Money", new ActorMetadata("Amount", []))]);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.WasRolledBack).IsTrue();
    }

    [Test]
    public async Task SetEntityActorChange_OnExistingEntity_SetsActor() {
        var (domain, _) = Analyze("""
            domain D
            Person: actor {
              Email: Text key
              Department: Text
            }
            """);
        var updated = new DomainEvolution(TestCatalogs.Core, domain)
            .ApplyAndAnalyze([new SetEntityActorChange("Person", new ActorMetadata("Email", ["Department"]))]);

        await Assert.That(updated.Succeeded).IsTrue();
        var actor = EntityOf(updated.Root, "Person").Actor!;
        await Assert.That(actor.PrincipalKeyProperty).IsEqualTo("Email");
        await Assert.That(actor.ClaimProperties).IsEquivalentTo(new[] { "Department" });
        await Assert.That(EntityOf(updated.Root, "Person").KeyProperties).IsEquivalentTo(new[] { "Email" });
    }

    [Test]
    public async Task Actors_AreExcludedFromContractSurfacesAndFingerprint() {
        const string actorDoc = """
            domain Billing
            Employee: actor {
              Email: Text key
              Department: Text claim
            }
            Order: public entity {
              Total: Number
              Charge: public action (amount: Number) {
              }
            }
            """;
        const string twinDoc = """
            domain Billing
            Order: public entity {
              Total: Number
              Charge: public action (amount: Number) {
              }
            }
            """;

        var (actorDomain, actorAnalysis) = Analyze(actorDoc);
        await Assert.That(actorAnalysis.HasErrors).IsFalse();
        var (twinDomain, twinAnalysis) = Analyze(twinDoc);
        await Assert.That(twinAnalysis.HasErrors).IsFalse();

        // Even a programmatically public actor never reaches the contract surface.
        var publicActor = EntityOf(actorDomain, "Employee") with {
            Visibility = Visibility.Public,
            Actions = [
                new Poly.DomainModeling.Ontology.Action("Ping", InvocationResult.Void,
                    [new Property("request", new DomainTypeReference("Text"), [])], [], []) {
                    Visibility = Visibility.Public,
                },
            ],
        };
        var publicActorDomain = actorDomain with {
            Types = [.. actorDomain.Types.Select(t => t is Entity e && e.Name == "Employee" ? publicActor : t)],
        };

        var producer = new InternalDomainProducer();
        var actorContract = producer.ProduceFamily(actorDomain);
        var publicActorContract = producer.ProduceFamily(publicActorDomain);
        var twinContract = producer.ProduceFamily(twinDomain);

        foreach (var contract in new[] { actorContract, publicActorContract }) {
            await Assert.That(contract.Entities).DoesNotContain("Employee");
            await Assert.That(contract.EntityKeys.Select(k => k.Entity)).DoesNotContain("Employee");
            await Assert.That(contract.EntitySurfaces.Select(s => s.Entity)).DoesNotContain("Employee");
            await Assert.That(contract.Endpoints.Select(e => e.SourceName)).DoesNotContain("Ping");
        }
        await Assert.That(actorContract.Fingerprint).IsEqualTo(twinContract.Fingerprint);
        await Assert.That(publicActorContract.Fingerprint).IsEqualTo(twinContract.Fingerprint);
        await Assert.That(producer.Produce(publicActorDomain).Entities).DoesNotContain("Employee");
    }

    [Test]
    public async Task Actor_EmitsIdenticalCSharpToTwinEntity() {
        const string actorWithStages = """
            domain Emit
            Employee: actor {
              Email: Text key
              Department: Text optional claim
              Title: Text optional
              Active: stage {
                Rename: action (name: Text) {
                  assign Title to name
                }
              }
              Inactive: stage { }
              Close: action {
                transition to Inactive
              }
            }
            """;
        const string twinWithStages = """
            domain Emit
            Employee: entity {
              Email: Text
              Department: Text optional
              Title: Text optional
              Active: stage {
                Rename: action (name: Text) {
                  assign Title to name
                }
              }
              Inactive: stage { }
              Close: action {
                transition to Inactive
              }
            }
            """;
        const string actorPlain = """
            domain Emit
            Employee: actor {
              Email: Text key
              Department: Text optional claim
              Title: Text optional
              Rename: action (name: Text) {
                assign Title to name
              }
            }
            """;
        const string twinPlain = """
            domain Emit
            Employee: entity {
              Email: Text
              Department: Text optional
              Title: Text optional
              Rename: action (name: Text) {
                assign Title to name
              }
            }
            """;

        foreach (var (actorDsl, twinDsl) in new[] { (actorWithStages, twinWithStages), (actorPlain, twinPlain) }) {
            var (actorDomain, actorAnalysis) = Analyze(actorDsl);
            var (twinDomain, twinAnalysis) = Analyze(twinDsl);
            await Assert.That(actorAnalysis.HasErrors).IsFalse();
            await Assert.That(twinAnalysis.HasErrors).IsFalse();

            var actorCs = new CSharpGenerator().Generate(
                DomainProgramProjection.ToSyntax(actorDomain, actorAnalysis.RequireClean()));
            var twinCs = new CSharpGenerator().Generate(
                DomainProgramProjection.ToSyntax(twinDomain, twinAnalysis.RequireClean()));
            // In a host without the storage materialization fact, even a stored actor's emitted
            // C# is identical to the twin entity; the upsert helpers only appear in a product host.
            await Assert.That(WithoutActorRowHelpers(actorCs)).IsEqualTo(twinCs);
        }
    }

    private static string WithoutActorRowHelpers(string cs) =>
        System.Text.RegularExpressions.Regex.Replace(
            cs,
            @"\n    internal [^\n]*__(?:NewStoredRow|RefreshClaims|CanCreateStoredRow)\([^\n]*\)(?:\n    \{[\s\S]*?\n    \}|[^\n]*;)",
            "",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    [Test]
    public async Task Actor_Actions_WithAndWithoutStages_AgreeAcrossHosts() {
        const string plain = """
            domain ActorParity
            Employee: actor {
              Email: Text key
              Department: Text optional claim
              Title: Text optional
              Rename: action (name: Text) {
                assign Title to name
              }
            }
            """;
        var plainOutcomes = await ParityScenario.FromDsl(plain, "ActorParityPlain").AssertAgree(side => {
            side.Create("Employee", ("Email", "a@example.com"));
            side.Invoke("Rename", ("name", "ops"));
            side.Create("Employee", ("Email", "b@example.com"), ("Title", "eng"));
            side.Invoke("Rename", ("name", ""));
        });
        await Assert.That(plainOutcomes[1].Success).IsTrue();
        await Assert.That(plainOutcomes[1].State["Title"]).IsEqualTo("ops");
        await Assert.That(plainOutcomes[3].Success).IsTrue();
        await Assert.That(plainOutcomes[3].State["Title"]).IsEqualTo("");

        const string staged = """
            domain ActorParity
            Employee: actor {
              Email: Text key
              Department: Text optional claim
              Title: Text optional
              Active: stage {
                Rename: action (name: Text) {
                  assign Title to name
                }
              }
              Inactive: stage { }
              Close: action {
                transition to Inactive
              }
            }
            """;
        var stagedOutcomes = await ParityScenario.FromDsl(staged, "ActorParityStaged").AssertAgree(side => {
            side.Create("Employee", ("Email", "a@example.com"));
            side.Invoke("Rename", ("name", "ops"));
            side.Invoke("Close");
        });
        await Assert.That(stagedOutcomes[1].Success).IsTrue();
        await Assert.That(stagedOutcomes[1].State["Title"]).IsEqualTo("ops");
        await Assert.That(stagedOutcomes[2].Success).IsTrue();
        await Assert.That(stagedOutcomes[2].State["Stage"]).IsEqualTo("Inactive");
    }

    [Test]
    public async Task Actor_ShowsInInspectAndDomainExportsWithoutChoking() {
        var (domain, analysis) = Analyze(FullActorDocument);

        var detail = DomainQueries.GetEntity(domain, "Employee", analysis)!;
        await Assert.That(detail.Actor).IsNotNull();
        await Assert.That(detail.Actor!.PrincipalKeyProperty).IsEqualTo("Email");
        await Assert.That(detail.Actor.ClaimProperties).IsEquivalentTo(new[] { "Department", "Role" });
        await Assert.That(detail.Actor.Mode).IsEqualTo(ActorStorageMode.Profile);

        var report = DomainReportExporter.Export(domain);
        await Assert.That(report).Contains("Actor — key: `Email`");
        await Assert.That(report).Contains("Department, Role");

        var html = DomainHtmlExporter.Export(domain);
        await Assert.That(html).Contains("Actor — key: <code>Email</code>");

        JsonNode.Parse(JsonLdExporter.Export(domain));
        JsonNode.Parse(ShaclExporter.Export(domain));
        JsonNode.Parse(JsonSchemaExporter.Export(domain));
    }

    [Test]
    public async Task Actor_McpInspectEntityDetail_IncludesActorMetadata() {
        var (sessionId, _) = McpTestTools.Store.Create("ActorInspect");
        var applied = McpTestTools.Dsl.ApplyDsl(sessionId, """
            domain ActorInspect
            Employee: actor {
              Email: Text key
              Department: Text claim
            }
            """);
        await Assert.That(applied.Success).IsTrue();

        var response = McpTestTools.Query.GetEntityDetail(sessionId, "Employee");
        await Assert.That(response.Success).IsTrue();
        var data = (EntityDetailData)response.Data!;
        await Assert.That(data.Actor).IsNotNull();
        await Assert.That(data.Actor!.PrincipalKeyProperty).IsEqualTo("Email");
        await Assert.That(data.Actor.ClaimProperties).IsEquivalentTo(new[] { "Department" });
        await Assert.That(data.Actor.StorageMode).IsEqualTo(ActorStorageMode.PrincipalOnly.ToString());
    }
}
