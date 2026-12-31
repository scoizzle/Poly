using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
// PolyDslParser

namespace Poly.Tests.DomainModeling.Parsing;

public class PolyDslRoundTripTests {
    [Test]
    public async Task Parse_When_WithPeerBinding_RoundTrips() {
        var poly = """
            domain Test

            Tracker: entity {
              Status: Text
              Tracks: Order

              Pending: stage {
                when Tracks Active as order {
                  assign Status to order Code
                }
              }
            }

            Order: entity {
              Code: Text
              trackers: many Tracker via Tracks
              Draft: stage { }
              Active: stage { }
            }
            """;

        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();

        var tracker = result.Root.Types.OfType<Entity>().Single(e => e.Name == "Tracker");
        var pending = tracker.Stages.Single(s => s.Name == "Pending");
        await Assert.That(pending.Subscriptions.Count).IsEqualTo(1);
        await Assert.That(pending.Subscriptions[0].PeerBinding).IsEqualTo("order");
        var assign = pending.Subscriptions[0].Effects.OfType<AssignEffect>().Single();
        await Assert.That(assign.Value).IsTypeOf<RelationshipNavigation>();
        var nav = (RelationshipNavigation)assign.Value;
        await Assert.That(nav.RelationshipName).IsEqualTo("order");

        var printed = new DomainDslPrinter().Print(result.Root);
        await Assert.That(printed.Contains("as order", StringComparison.Ordinal)).IsTrue();

        var reparsed = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(new PolyDslParser(printed).Parse());
        await Assert.That(reparsed.Succeeded).IsTrue();
        var sub2 = reparsed.Root.Types.OfType<Entity>().Single(e => e.Name == "Tracker")
            .Stages.Single(s => s.Name == "Pending").Subscriptions[0];
        await Assert.That(sub2.PeerBinding).IsEqualTo("order");
    }

    [Test]
    public async Task Parse_StagePrev_Rejected() {
        // P2′′′′′.3: Using the removed 'prev' keyword should produce a clear error.
        var poly = """
            domain Test

            Item: entity {
              Active: stage prev Draft {
              }
            }
            """;

        var parser = new PolyDslParser(poly);
        var ex = Assert.Throws<FormatException>(() => parser.Parse());
        await Assert.That(ex.Message).Contains("prev");
        await Assert.That(ex.Message).Contains("no longer supported");
    }

    [Test]
    public async Task Parse_MinimalEntity_ProducesChangeList() {
        var poly = """
            domain Minimal

            Person: entity {
              Name: Text
              Age: Number range(0, 150)
            }
            """;

        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();

        var person = result.Root!.Types.OfType<Entity>().Single(e => e.Name == "Person");
        await Assert.That(person.Properties.Count).IsEqualTo(2);
    }

    [Test]
    public async Task C2_IsNotNull_ProducesNotEqual() {
        var poly = """
            domain Test

            Item: entity {
              Name: Text
              HasName: policy { Name is not null }
            }
            """;

        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        await Assert.That(changes.Any(c => c is AddPolicyToEntityChange)).IsTrue();

        var policyChange = changes.OfType<AddPolicyToEntityChange>().First();
        await Assert.That(policyChange.Policy.Expression).IsTypeOf<Comparison>();
        var comp = (Comparison)policyChange.Policy.Expression;
        await Assert.That(comp.Kind).IsEqualTo(ComparisonKind.NotEqual);
    }

    [Test]
    public async Task C3_PatternConstraint_StoresRegex() {
        var poly = """
            domain Test

            User: entity {
              Email: Text pattern("[^@]+@[^@]+")
            }
            """;

        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();

        var prop = result.Root!.Types.OfType<Entity>().Single().Properties[0];
        await Assert.That(prop.Constraints.Any(c => c is PatternConstraint)).IsTrue();
    }

    [Test]
    public async Task C4_MultiEntity_PrimitivesOnce() {
        var poly = """
            domain Test

            Order: entity {
              Total: Number
            }

            Customer: entity {
              Name: Text
            }
            """;

        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();

        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();

        var primitives = result.Root!.Types.OfType<Poly.DomainModeling.Ontology.PrimitiveType>().ToList();
        await Assert.That(primitives.Count).IsEqualTo(10);
        await Assert.That(primitives.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count()).IsEqualTo(10);
        var entities = result.Root.Types.OfType<Entity>().ToList();
        await Assert.That(entities.Count).IsEqualTo(2);
    }

    [Test]
    public async Task C5_Relationship_Subscription_RoundTrips() {
        var poly = """
            domain Test

            Tracker: entity {
              Status: Text
              Tracks: Order

              Pending: stage {
                when Tracks Active {
                  assign Status to "Triggered"
                }
              }
            }

            Order: entity {
              trackers: many Tracker via Tracks
              Draft: stage {
                Activate: action {
                  transition to Active
                }
              }
              Active: stage {}
            }
            """;

        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();

        // S-13a: Order.trackers (via Tracks) is the subscription's explicit inverse, so the pair is two relationships.
        await Assert.That(result.Relationships().Count).IsEqualTo(2);
        await Assert.That(result.Relationships()[0].Name).IsEqualTo("Tracks");

        var tracker = result.Root.Types.OfType<Entity>().Single(e => e.Name == "Tracker");
        var pending = tracker.Stages.Single(s => s.Name == "Pending");
        await Assert.That(pending.Subscriptions.Count).IsEqualTo(1);

        var analysis = result.Analysis;
        await Assert.That(analysis.Diagnostics.Any(d =>
            d.Code == DomainModelDiagnosticCodes.SubscriptionContractMismatch)).IsFalse();

        var printer = new DomainDslPrinter();
        var printed = printer.Print(result.Root);
        var parser2 = new PolyDslParser(printed);
        var changes2 = parser2.Parse();
        var emptyDomain2 = DomainTestFactory.Create("_", [], []);
        var result2 = new DomainEvolution(TestCatalogs.Core, emptyDomain2).ApplyAndAnalyze(changes2);
        await Assert.That(result2.Succeeded).IsTrue();
        // S-13a: the printed form keeps the pair, so it still re-parses to two relationships.
        await Assert.That(result2.Relationships().Count).IsEqualTo(2);
    }

    [Test]
    public async Task C1_Require_AfterPolicy_BindsRealExpression() {
        var poly = """
            domain Test

            Item: entity {
              HasName: policy { Name is not null }

              Draft: stage {
                Activate: action
                  require HasName
                {
                  transition to Active
                }
              }
              Active: stage {}
              Name: Text
            }
            """;

        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();

        var entity = result.Root!.Types.OfType<Entity>().Single();
        var activate = entity.Stages.SelectMany(s => s.Actions)
            .Single(a => a.Name == "Activate");
        await Assert.That(activate.Policies.Count).IsEqualTo(1);
        var policy = activate.Policies[0];
        await Assert.That(policy.Name).IsEqualTo("HasName");
        // Should be the real expression (Comparison for "is not null"), not Literal(true)
        await Assert.That(policy.Expression).IsTypeOf<Comparison>();
    }

    [Test]
    public async Task C1_MissingRequire_ThrowsParseError() {
        var poly = """
            domain Test

            Item: entity {
              Draft: stage {
                Activate: action
                  require NonExistent
                {
                  transition to Active
                }
              }
              Active: stage {}
            }
            """;

        var parser = new PolyDslParser(poly);
        var threw = false;
        try {
            parser.Parse();
        }
        catch (FormatException ex) {
            await Assert.That(ex.Message.Contains("NonExistent")).IsTrue();
            threw = true;
        }
        await Assert.That(threw).IsTrue();
    }

    [Test]
    public async Task C1_RequireNot_BindsRealExpression() {
        var poly = """
            domain Test

            Item: entity {
              IsBlocked: policy { Status is "Blocked" }

              Draft: stage {
                Activate: action
                  require not IsBlocked
                {
                  transition to Active
                }
              }
              Active: stage {}
              Status: Text
            }
            """;

        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();

        var entity2 = result.Root!.Types.OfType<Entity>().Single();
        var activate2 = entity2.Stages.SelectMany(s => s.Actions)
            .Single(a => a.Name == "Activate");
        await Assert.That(activate2.Policies.Count).IsEqualTo(1);
        var policy2 = activate2.Policies[0];
        await Assert.That(policy2.Name).IsEqualTo("not_IsBlocked");
        await Assert.That(policy2.Expression).IsTypeOf<Poly.DomainModeling.Ontology.Not>();
    }

    [Test]
    public async Task C2_NoWhenPolicies_Emitted() {
        // An action's stage is its placement: `Activate: action when Draft` is refused at parse (#492,
        // ActionWhenStageTests). This pins the shape that replaces it: no policies, and no `when` printed.
        var poly = """
            domain Test

            Item: entity {
              Draft: stage {
                Activate: action
                {
                  transition to Active
                }
              }
              Active: stage {}
            }
            """;

        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();

        var entity3 = result.Root!.Types.OfType<Entity>().Single();
        var activate3 = entity3.Stages.SelectMany(s => s.Actions)
            .Single(a => a.Name == "Activate");
        // No policies are attached to a stage-placed action
        await Assert.That(activate3.Policies.Count).IsEqualTo(0);

        // Round-trip: printer should not output when either
        var printer = new DomainDslPrinter();
        var printed = printer.Print(result.Root);
        await Assert.That(printed.Contains("when")).IsFalse();
    }

    [Test]
    public async Task Actor_Declaration_ParsesPrintsAndRoundTrips() {
        var poly = """
            domain Test
            Person: actor {
              Email: Text key
              Department: Text claim
            }
            """;

        var changes = new PolyDslParser(poly).Parse();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();
        var person = result.Root.Types.OfType<Entity>().Single(e => e.Name == "Person");
        await Assert.That(person.Actor).IsNotNull();
        await Assert.That(person.Actor!.PrincipalKeyProperty).IsEqualTo("Email");

        var printed = new DomainDslPrinter().Print(result.Root);
        await Assert.That(printed).Contains("Person: actor {");
        await Assert.That(printed).Contains("Email: Text key");
        await Assert.That(printed).Contains("Department: Text claim");
        var reparsed = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(new PolyDslParser(printed).Parse());
        await Assert.That(reparsed.Succeeded).IsTrue();
        await Assert.That(new DomainDslPrinter().Print(reparsed.Root)).IsEqualTo(printed);
    }

    // A contract source or version prints bare only when the parser reads it back as one
    // identifier (letters include non-ASCII ones); keywords, digit-first and punctuated values
    // print as escaped string literals. sourceBare / versionBare: true when that value must print bare.
    [Test]
    [Arguments("default", false, "1", false)]
    [Arguments("stripe", true, "1", false)]
    [Arguments("entity", false, "2026", false)]
    [Arguments("Text", false, "1v", false)]
    [Arguments("stripe-eu", false, "1.0", false)]
    [Arguments("stripe", true, "v1", true)]
    [Arguments("x\"y", false, "a\\", false)]
    [Arguments("Straße", true, "é", true)]
    [Arguments("Zürich 1", false, "v\\\"é", false)]
    public async Task Print_ContractSourceAndVersion_ReparsesToSameValues(
        string source, bool sourceBare, string version, bool versionBare) {
        static string Quoted(string value) => $"\"{DomainDslPrinter.EscapeStringLiteral(value)}\"";
        var first = Apply($$"""
            domain Test
            Stripe: contract external {{Quoted(source)}} {{Quoted(version)}} {}
            """);

        var printed = new DomainDslPrinter().Print(first);
        var second = Apply(printed);

        var header = $"Stripe: contract external {(sourceBare ? source : Quoted(source))} {(versionBare ? version : Quoted(version))} {{";
        await Assert.That(printed.Split('\n').Select(line => line.TrimEnd('\r'))).Contains(header);
        var contract = second.ImportedContracts.Single();
        await Assert.That(contract.SourceIdentifier).IsEqualTo(source);
        await Assert.That(contract.Version).IsEqualTo(version);
        await Assert.That(new DomainDslPrinter().Print(second)).IsEqualTo(printed);
    }

    [Test]
    public async Task Parse_CreateInEffect_RoundTrips() {
        var poly = """
            domain Test

            Customer: entity {
              Name: Text
              Pending: stage {
                Go: action {
                  create in orders { }
                }
              }
              orders: many Order
            }

            Order: entity {
              Title: Text optional
            }
            """;

        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();

        // Verify the create-in effect parsed as CreateEntityInRelationshipEffect
        var customer = result.Root.Types.OfType<Entity>().Single(e => e.Name == "Customer");
        var go = customer.Stages.SelectMany(s => s.Actions).FirstOrDefault(a => a.Name == "Go");
        await Assert.That(go).IsNotNull();
        await Assert.That(go!.Effects.Count).IsEqualTo(1);
        await Assert.That(go.Effects[0]).IsTypeOf<CreateEntityInRelationshipEffect>();
        var createIn = (CreateEntityInRelationshipEffect)go.Effects[0];
        await Assert.That(createIn.RelationshipName).IsEqualTo("orders");

        var printer = new DomainDslPrinter();
        var printed = printer.Print(result.Root);

        // Re-parse and verify structural identity
        var parser2 = new PolyDslParser(printed);
        var changes2 = parser2.Parse();
        var emptyDomain2 = DomainTestFactory.Create("_", [], []);
        var result2 = new DomainEvolution(TestCatalogs.Core, emptyDomain2).ApplyAndAnalyze(changes2);
        await Assert.That(result2.Succeeded).IsTrue();

        var customer2 = result2.Root.Types.OfType<Entity>().Single(e => e.Name == "Customer");
        var go2 = customer2.Stages.SelectMany(s => s.Actions).FirstOrDefault(a => a.Name == "Go");
        await Assert.That(go2).IsNotNull();
        await Assert.That(go2!.Effects.Count).IsEqualTo(1);
        await Assert.That(go2.Effects[0]).IsTypeOf<CreateEntityInRelationshipEffect>();
    }

    [Test]
    public async Task Malformed_UnclosedEntity_ThrowsError() {
        var poly = """
            domain Test
            Item: entity {
              Name: Text
            """;

        var parser = new PolyDslParser(poly);
        var threw = false;
        try { parser.Parse(); }
        catch (FormatException) {
            threw = true;
        }
        await Assert.That(threw).IsTrue();
    }

    [Test]
    public async Task C3_RequireNot_EntityLevel_BindsRealExpression() {
        // Verify entity-level "require not PolicyName" works (not only stage-level)
        var poly = """
            domain Test

            Item: entity {
              IsBlocked: policy { Status is "Blocked" }

              Validate: action
                require not IsBlocked
              {
                assign Status to "Validated"
              }
              Status: Text
            }
            """;

        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();

        var entity = result.Root!.Types.OfType<Entity>().Single();
        var validate = entity.Actions.Single(a => a.Name == "Validate");
        await Assert.That(validate.Policies.Count).IsEqualTo(1);
        var policy = validate.Policies[0];
        await Assert.That(policy.Name).IsEqualTo("not_IsBlocked");
        await Assert.That(policy.Expression).IsTypeOf<Poly.DomainModeling.Ontology.Not>();
    }

    [Test]
    public async Task EqualityConstraint_ParseAndRoundTrip() {
        var first = Apply("""
            domain Test

            Item: entity {
              Status: Text equals("Active")
              Level: Number equals(5)
              Rate: Number equals(5.0)
            }
            """);
        var item = first.Types.OfType<Entity>().Single();
        var status = item.Properties.Single(p => p.Name == "Status")
            .Constraints.OfType<EqualityConstraint>().Single();
        await Assert.That(status.ExpectedValue).IsEqualTo("Active");
        var level = item.Properties.Single(p => p.Name == "Level")
            .Constraints.OfType<EqualityConstraint>().Single();
        await Assert.That(level.ExpectedValue).IsEqualTo(5L);
        var rate = item.Properties.Single(p => p.Name == "Rate")
            .Constraints.OfType<EqualityConstraint>().Single();
        await Assert.That(rate.ExpectedValue).IsEqualTo(5L);

        var printed = new DomainDslPrinter().Print(first);
        await Assert.That(printed.Contains("equals(\"Active\")")).IsTrue();
        await Assert.That(printed.Contains("equals(5)")).IsTrue();
        await Assert.That(printed.Contains("equals(5.0)")).IsFalse();
        var second = Apply(printed);
        var again = second.Types.OfType<Entity>().Single();
        await Assert.That(again.Properties.Single(p => p.Name == "Status")
            .Constraints.OfType<EqualityConstraint>().Single().ExpectedValue).IsEqualTo("Active");
        await Assert.That(again.Properties.Single(p => p.Name == "Level")
            .Constraints.OfType<EqualityConstraint>().Single().ExpectedValue).IsEqualTo(5L);
        await Assert.That(again.Properties.Single(p => p.Name == "Rate")
            .Constraints.OfType<EqualityConstraint>().Single().ExpectedValue).IsEqualTo(5L);
    }

    [Test]
    public async Task InvokeKeyword_NoLongerRejected() {
        // Verify that 'invoke' is accepted (removed from unsupported keywords)
        var poly = """
            domain Test

            Item: entity {
              DoIt: action {
                invoke Validate
              }
              Validate: action { }
            }
            """;
        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        await Assert.That(changes.Count > 0).IsTrue();
    }

    [Test]
    public async Task OwnedKeyword_IsTokenized() {
        var poly = """
            domain Test

            Customer: entity {
              passport: owned Passport optional
            }
            Passport: entity {
              Number: Text
            }
            """;
        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();
        // Verify the relationship exists and has SourceOwnsTarget=true
        var rel = result.Relationships().FirstOrDefault(r => r.Name == "passport");
        await Assert.That(rel).IsNotNull();
        await Assert.That(rel!.SourceOwnsTarget).IsTrue();
    }

    [Test]
    public async Task EqualsConstraint_EscapedQuote_RoundTrips() {
        var poly = """
            domain Test

            Item: entity {
              Note: Text default("say \"hi\"")
            }
            """;
        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();

        var prop = result.Root!.Types.OfType<Entity>().Single().Properties.Single();
        var dv = prop.Constraints.OfType<DefaultValueConstraint>().Single();
        var lit = dv.Expression as Literal;
        await Assert.That(lit?.Value).IsEqualTo("say \"hi\"");

        var printed = new DomainDslPrinter().Print(result.Root);
        await Assert.That(printed.Contains("\\\"")).IsTrue();

        var result2 = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(new PolyDslParser(printed).Parse());
        await Assert.That(result2.Succeeded).IsTrue();
        var dv2 = result2.Root!.Types.OfType<Entity>().Single().Properties.Single()
            .Constraints.OfType<DefaultValueConstraint>().Single();
        var lit2 = dv2.Expression as Literal;
        await Assert.That(lit2?.Value).IsEqualTo("say \"hi\"");
    }

    [Test]
    public async Task Print_CreateInMultiInitializer_WhitespaceSeparators() {
        var poly = """
            domain Test

            Customer: entity {
              Name: Text
              Place: action {
                create in orders { Title: "A" Total: 1 }
              }
              orders: many Order
            }

            Order: entity {
              Title: Text
              Total: Number
            }
            """;
        var first = Apply(poly);
        var printed = new DomainDslPrinter().Print(first);
        await Assert.That(printed.Contains("Title:")).IsTrue();
        await Assert.That(printed.Contains(",")).IsFalse();
        var second = Apply(printed);
        var place = second.Types.OfType<Entity>().Single(e => e.Name == "Customer")
            .Actions.Single(a => a.Name == "Place");
        var createIn = (CreateEntityInRelationshipEffect)place.Effects[0];
        await Assert.That(createIn.Initializers.Count).IsEqualTo(2);
    }

    private static Domain Apply(string poly) => EvolvedDomain.FromDsl(poly).Domain;

    [Test]
    public async Task ProduceFillPrintParse_FilledInternalContract_RoundTripsValueTypesAndEndpoints() {
        // pack-3b-3: a producer-filled `contract internal` body must print back as
        // hand-authored `contract internal` DSL that re-parses to the same types/endpoints.
        var source = Apply("""
            domain billing

            ChargeRequest: public value {
              Amount: Number
              Currency: Text
            }

            Ledger: public entity {
              Charge: public action (request: ChargeRequest) {
              }
            }
            """);

        var parent = Apply("""
            domain Parent
            Billing: contract internal billing v1 {}
            """);
        var filled = new DomainSuite([source, parent]).FillInternalContracts(parent);

        var printed = new DomainDslPrinter().Print(filled);
        await Assert.That(printed.Contains("Billing: contract internal billing v1", StringComparison.Ordinal)).IsTrue();

        var reparsed = Apply(printed);
        var contract = reparsed.ImportedContracts.Single(c => c.Name == "Billing");

        await Assert.That(contract.SourceKind).IsEqualTo(ContractSourceKind.InternalDomain);
        await Assert.That(contract.SourceIdentifier).IsEqualTo("billing");
        await Assert.That(contract.Version).IsEqualTo("v1");

        await Assert.That(contract.Types.Select(t => t.Name)).Contains("ChargeRequest");
        var request = contract.Types.Single(t => t.Name == "ChargeRequest");
        await Assert.That(request.Properties.Count).IsEqualTo(2);
        await Assert.That(request.Properties.Select(p => p.Name)).Contains("Amount");
        await Assert.That(request.Properties.Select(p => p.Name)).Contains("Currency");

        await Assert.That(contract.Endpoints.Select(e => e.Name)).Contains("Charge");
        var charge = contract.Endpoints.Single(e => e.Name == "Charge");
        await Assert.That(charge.Kind).IsEqualTo(ContractEndpointKind.Operation);
        await Assert.That(charge.Direction).IsEqualTo(ContractEndpointDirection.Outbound);
        await Assert.That(charge.PayloadType.TypeName).IsEqualTo("ChargeRequest");
    }
}