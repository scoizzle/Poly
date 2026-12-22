using Poly.Compilation;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;

namespace Poly.Tests.DomainModeling.Parsing;

/// <summary>
/// Tests for N1 navigation property parsing: "orders: many Order" inside entity blocks.
/// </summary>
public class N1NavigationTests {
    [Test]
    public async Task Parse_ManyNav_CreatesOneToManyRelationship() {
        var poly = """
            domain Test

            Customer: entity {
              Name: Text
            }

            Order: entity {
              Title: Text
              customer: many Customer
            }
            """;

        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();

        await Assert.That(result.Relationships().Count).IsEqualTo(1);
        var rel = result.Relationships()[0];
        await Assert.That(rel.Name).IsEqualTo("customer");
        await Assert.That(rel.Source.TypeName).IsEqualTo("Order");
        await Assert.That(rel.Target.TypeName).IsEqualTo("Customer");
        await Assert.That(rel.Cardinality).IsEqualTo(RelationshipCardinality.OneToMany);
        await Assert.That(rel.SourceOwnsTarget).IsFalse();
    }

    [Test]
    public async Task Parse_OneNav_CreatesOneToOneRelationship() {
        var poly = """
            domain Test

            Employee: entity {
              Name: Text
            }

            Company: entity {
              Name: Text
              ceo: Employee
            }
            """;

        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();

        await Assert.That(result.Relationships().Count).IsEqualTo(1);
        var rel = result.Relationships()[0];
        await Assert.That(rel.Name).IsEqualTo("ceo");
        await Assert.That(rel.Source.TypeName).IsEqualTo("Company");
        await Assert.That(rel.Target.TypeName).IsEqualTo("Employee");
        await Assert.That(rel.Cardinality).IsEqualTo(RelationshipCardinality.OneToOne);
        await Assert.That(rel.SourceOwnsTarget).IsFalse();
    }

    [Test]
    public async Task Parse_ManyOwnedNav_CreatesOwnedOneToMany() {
        var poly = """
            domain Test

            Customer: entity {
              Name: Text
            }

            Order: entity {
              Title: Text
              lineItems: many owned LineItem
            }

            LineItem: entity {
              Product: Text
            }
            """;

        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();

        await Assert.That(result.Relationships().Count).IsEqualTo(1);
        var rel = result.Relationships()[0];
        await Assert.That(rel.Name).IsEqualTo("lineItems");
        await Assert.That(rel.Source.TypeName).IsEqualTo("Order");
        await Assert.That(rel.Target.TypeName).IsEqualTo("LineItem");
        await Assert.That(rel.Cardinality).IsEqualTo(RelationshipCardinality.OneToMany);
        await Assert.That(rel.SourceOwnsTarget).IsTrue();
    }

    [Test]
    public async Task Parse_OwnedNav_CreatesOwnedOneToOne() {
        var poly = """
            domain Test
            uses persistence

            Passport: entity {
              PassNum: Text unique
            }

            Person: entity {
              Name: Text
              passport: owned Passport optional
            }
            """;

        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();

        await Assert.That(result.Relationships().Count).IsEqualTo(1);
        var rel = result.Relationships()[0];
        await Assert.That(rel.Name).IsEqualTo("passport");
        await Assert.That(rel.Source.TypeName).IsEqualTo("Person");
        await Assert.That(rel.Cardinality).IsEqualTo(RelationshipCardinality.OneToOne);
        await Assert.That(rel.SourceOwnsTarget).IsTrue();
    }

    [Test]
    public async Task Parse_OneOwnedNav_CreatesOneToOneOwned() {
        var poly = """
            domain Test

            Profile: entity {
              Bio: Text
            }

            User: entity {
              Name: Text
              profile: one owned Profile optional
            }
            """;

        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();

        await Assert.That(result.Relationships().Count).IsEqualTo(1);
        var rel = result.Relationships()[0];
        await Assert.That(rel.Name).IsEqualTo("profile");
        await Assert.That(rel.Cardinality).IsEqualTo(RelationshipCardinality.OneToOne);
        await Assert.That(rel.SourceOwnsTarget).IsTrue();
    }

    [Test]
    public async Task Parse_NavThenProperty_DisambiguatesCorrectly() {
        var poly = """
            domain Test

            Customer: entity {
              Name: Text
            }

            Order: entity {
              Title: Text
              customer: many Customer
              count: Number
            }
            """;

        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();

        var order = result.Root!.Types.OfType<Entity>().Single(e => e.Name == "Order");
        await Assert.That(order.Properties.Count).IsEqualTo(2);
        await Assert.That(order.Properties.Any(p => p.Name == "count")).IsTrue();
        await Assert.That(order.Properties.Any(p => p.Name == "Title")).IsTrue();
        await Assert.That(result.Relationships().Count).IsEqualTo(1);
    }

    [Test]
    public async Task Parse_UnknownTargetEntity_ThrowsError() {
        var poly = """
            domain Test

            Order: entity {
              customer: many UnknownEntity
            }
            """;

        var parser = new PolyDslParser(poly);
        var threw = false;
        try {
            parser.Parse();
        }
        catch (FormatException ex) {
            await Assert.That(ex.Message.Contains("neither an entity in this domain nor a value type")).IsTrue();
            threw = true;
        }
        await Assert.That(threw).IsTrue();
    }

    [Test]
    public async Task Parse_PropertyTypeGuideKeyword_NamesTheValueKeywordCase() {
        // S27: `Ref: Guid` is a plausible property; the diagnostic must say it is not a
        // property type rather than blaming an unknown navigation.
        var poly = """
            domain Test

            Item: entity {
              Name: Text
              Ref: Guid
            }
            """;

        var parser = new PolyDslParser(poly);
        var threw = false;
        try {
            parser.Parse();
        }
        catch (FormatException ex) {
            await Assert.That(ex.Message.Contains("neither an entity in this domain nor a value type")).IsTrue();
            await Assert.That(ex.Message.Contains("default(Guid)")).IsTrue();
            threw = true;
        }
        await Assert.That(threw).IsTrue();
    }

    [Test]
    public async Task Parse_PrimitiveTarget_ThrowsError() {
        var poly = """
            domain Test

            Order: entity {
              name: many Text
            }
            """;

        var parser = new PolyDslParser(poly);
        var threw = false;
        try {
            parser.Parse();
        }
        catch (FormatException ex) {
            await Assert.That(ex.Message.Contains("primitive type")).IsTrue();
            threw = true;
        }
        await Assert.That(threw).IsTrue();
    }

    [Test]
    public async Task Parse_N2TopLevel_Rejected() {
        var poly = """
            domain Test

            Tracker: entity {
              Status: Text
            }

            Order: entity {
              Name: Text
            }

            relationship Tracks from Tracker to Order one
            """;

        var parser = new PolyDslParser(poly);
        var threw = false;
        try {
            parser.Parse();
        }
        catch (FormatException ex) {
            await Assert.That(ex.Message.Contains("navigation property")).IsTrue();
            threw = true;
        }
        await Assert.That(threw).IsTrue();
    }

    [Test]
    public async Task Parse_N2InsideEntity_Rejected() {
        var poly = """
            domain Test

            Tracker: entity {
              Status: Text
              relationship Tracks from Tracker to Order one
            }

            Order: entity {
              Draft: stage {}
            }
            """;

        var parser = new PolyDslParser(poly);
        var threw = false;
        try {
            parser.Parse();
        }
        catch (FormatException ex) {
            await Assert.That(ex.Message.Contains("navigation property")).IsTrue();
            threw = true;
        }
        await Assert.That(threw).IsTrue();
    }

    [Test]
    public async Task N1Nav_RoundTrips_StructurallyIdentical() {
        var poly = """
            domain Test

            Customer: entity {
              Name: Text
            }

            Order: entity {
              Title: Text
              customer: many Customer
              items: many owned LineItem
            }

            LineItem: entity {
              Product: Text
              price: Number
            }
            """;

        // First parse: N1 input
        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(result.Relationships().Count).IsEqualTo(2);

        // First print: N1 output
        var printer = new DomainDslPrinter();
        var printed = printer.Print(result.Root);

        // Second parse: re-parse N1 output
        var parser2 = new PolyDslParser(printed);
        var changes2 = parser2.Parse();
        var emptyDomain2 = DomainTestFactory.Create("_", [], []);
        var result2 = new DomainEvolution(TestCatalogs.Core, emptyDomain2).ApplyAndAnalyze(changes2);
        await Assert.That(result2.Succeeded).IsTrue();

        // Structural comparison
        await Assert.That(result2.Relationships().Count).IsEqualTo(result.Relationships().Count);
        await Assert.That(result2.Root.Types.OfType<Entity>().Count())
            .IsEqualTo(result.Root.Types.OfType<Entity>().Count());

        foreach (var rel in result2.Relationships()) {
            var orig = result.Relationships().FirstOrDefault(r => r.Name == rel.Name);
            await Assert.That(orig).IsNotNull();
            await Assert.That(rel.Source.TypeName).IsEqualTo(orig!.Source.TypeName);
            await Assert.That(rel.Target.TypeName).IsEqualTo(orig.Target.TypeName);
            await Assert.That(rel.Cardinality).IsEqualTo(orig.Cardinality);
            await Assert.That(rel.SourceOwnsTarget).IsEqualTo(orig.SourceOwnsTarget);
        }

        // Analysis should be clean
        var analysis = result2.Analysis;
        await Assert.That(analysis.HasErrors).IsFalse();
    }

    [Test]
    public async Task MultipleNavs_MultipleEntities_AllResolve() {
        var poly = """
            domain HR

            Company: entity {
              Name: Text
              departments: many Department
              employees: many Employee
            }

            Department: entity {
              Name: Text
              manager: Employee
            }

            Employee: entity {
              Name: Text
              reviews: many PerformanceReview
            }

            PerformanceReview: entity {
              Score: Number
            }
            """;

        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();

        await Assert.That(result.Relationships().Count).IsEqualTo(4);

        // Company → Department (OneToMany)
        await Assert.That(result.Relationships().Any(r =>
            r.Name == "departments" &&
            r.Source.TypeName == "Company" &&
            r.Target.TypeName == "Department" &&
            r.Cardinality == RelationshipCardinality.OneToMany)).IsTrue();

        // Company → Employee (OneToMany)
        await Assert.That(result.Relationships().Any(r =>
            r.Name == "employees" &&
            r.Source.TypeName == "Company" &&
            r.Target.TypeName == "Employee" &&
            r.Cardinality == RelationshipCardinality.OneToMany)).IsTrue();

        // Department → Employee (OneToOne)
        await Assert.That(result.Relationships().Any(r =>
            r.Name == "manager" &&
            r.Source.TypeName == "Department" &&
            r.Target.TypeName == "Employee" &&
            r.Cardinality == RelationshipCardinality.OneToOne)).IsTrue();

        // Employee → PerformanceReview (OneToMany)
        await Assert.That(result.Relationships().Any(r =>
            r.Name == "reviews" &&
            r.Source.TypeName == "Employee" &&
            r.Target.TypeName == "PerformanceReview" &&
            r.Cardinality == RelationshipCardinality.OneToMany)).IsTrue();

        var analysis = result.Analysis;
        await Assert.That(analysis.HasErrors).IsFalse();
    }

    [Test]
    public async Task Analyze_PropertyNavCollision_IsAStructuralDuplicateAtTheNavigation() {
        // Nav name conflicts with an existing property on the same entity
        var poly = """
            domain Test

            Order: entity {
              Name: Text
              Name: many Customer
            }

            Customer: entity {}
            """;

        var error = new PolyCompiler(ProductCatalog.Catalog, new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(poly, "test.poly").Diagnostics.Single(d => d.IsError);

        await Assert.That((error.Code, error.Path)).IsEqualTo((DomainModelDiagnosticCodes.StructuralDuplicate, "Test/Order/Name"));
    }

    [Test]
    public async Task Parse_SameNavNameOnDifferentEntities_Succeeds() {
        // Relationship identity is (source entity, name): the same nav name may be
        // declared on different source entities (e.g. back-references both named 'customer').
        var poly = """
            domain Test

            Order: entity {
              customer: many Customer
              primary: many Customer
            }

            Customer: entity {
              customer: many Order
            }
            """;

        var parser = new PolyDslParser(poly);
        var result = parser.Parse();
        await Assert.That(result.OfType<AddRelationshipChange>().Count()).IsEqualTo(3);
    }

    [Test]
    public async Task Analyze_DuplicateNavNameOnSameEntity_IsAStructuralDuplicateAtTheNavigation() {
        var poly = """
            domain Test

            Order: entity {
              customer: many Customer
              customer: many Customer
            }

            Customer: entity { }
            """;

        var errors = new PolyCompiler(ProductCatalog.Catalog, new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(poly, "test.poly").Diagnostics.Where(d => d.IsError).ToList();

        await Assert.That(errors.Select(e => e.Code)).Contains(DomainModelDiagnosticCodes.StructuralDuplicate);
        await Assert.That(errors.All(e => e.Path == "Test/Order/customer")).IsTrue();
    }

    [Test]
    public async Task Parse_TwoN1Navs_Succeeds() {
        var poly = """
            domain Test

            Tracker: entity {
              Status: Text
              tracks: many Order
            }

            Order: entity {
              Name: Text
            }

            Auditor: entity {
              Name: Text
              Audits: Order
            }
            """;

        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();

        await Assert.That(result.Relationships().Count).IsEqualTo(2);
        await Assert.That(result.Relationships().Any(r => r.Name == "tracks")).IsTrue();
        await Assert.That(result.Relationships().Any(r => r.Name == "Audits")).IsTrue();

        var analysis = result.Analysis;
        await Assert.That(analysis.HasErrors).IsFalse();
    }

    [Test]
    public async Task Parse_SelfReferentialNav_Allowed() {
        // Self-referential navigation (Friends-style) should be allowed
        var poly = """
            domain Test

            Person: entity {
              Name: Text
              friends: many Person
            }
            """;

        var parser = new PolyDslParser(poly);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        await Assert.That(result.Succeeded).IsTrue();

        await Assert.That(result.Relationships().Count).IsEqualTo(1);
        var rel = result.Relationships()[0];
        await Assert.That(rel.Name).IsEqualTo("friends");
        await Assert.That(rel.Source.TypeName).IsEqualTo("Person");
        await Assert.That(rel.Target.TypeName).IsEqualTo("Person");
        await Assert.That(rel.Cardinality).IsEqualTo(RelationshipCardinality.OneToMany);
        await Assert.That(rel.SourceOwnsTarget).IsFalse();

        var analysis = result.Analysis;
        await Assert.That(analysis.HasErrors).IsFalse();
    }

    [Test]
    public async Task N1NavWithSubscription_RoundTrips() {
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
        // S-13a: the subscription now has its explicit inverse (Order.trackers via Tracks), so the pair is two relationships.
        await Assert.That(result.Relationships().Count).IsEqualTo(2);

        var printer = new DomainDslPrinter();
        var printed = printer.Print(result.Root);

        await Assert.That(printed.Contains("relationship ")).IsFalse();
        await Assert.That(printed.Contains("Tracks: one Order")).IsTrue();

        var parser2 = new PolyDslParser(printed);
        var changes2 = parser2.Parse();
        var emptyDomain2 = DomainTestFactory.Create("_", [], []);
        var result2 = new DomainEvolution(TestCatalogs.Core, emptyDomain2).ApplyAndAnalyze(changes2);
        await Assert.That(result2.Succeeded).IsTrue();
        // S-13a: the subscription now has its explicit inverse (Order.trackers via Tracks), so the pair is two relationships.
        await Assert.That(result2.Relationships().Count).IsEqualTo(2);

        var tracker = result2.Root.Types.OfType<Entity>().Single(e => e.Name == "Tracker");
        var pending = tracker.Stages.Single(s => s.Name == "Pending");
        await Assert.That(pending.Subscriptions.Count).IsEqualTo(1);
        await Assert.That(pending.Subscriptions[0].RelationshipName).IsEqualTo("Tracks");

        var analysis = result2.Analysis;
        await Assert.That(analysis.Diagnostics.Any(d =>
            d.Code == DomainModelDiagnosticCodes.SubscriptionContractMismatch)).IsFalse();
    }

    [Test]
    public async Task N1NavAuthored_RoundTrips_WithSubscription() {
        var poly = """
            domain Test

            Tracker: entity {
              Status: Text
              Pending: stage {
                when Tracks Active {
                  assign Status to "Triggered"
                }
              }
              Tracks: Order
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
        // S-13a: the subscription now has its explicit inverse (Order.trackers via Tracks), so the pair is two relationships.
        await Assert.That(result.Relationships().Count).IsEqualTo(2);
        var rel = result.Relationships()[0];
        await Assert.That(rel.Name).IsEqualTo("Tracks");
        await Assert.That(rel.Source.TypeName).IsEqualTo("Tracker");
        await Assert.That(rel.Target.TypeName).IsEqualTo("Order");

        var printer = new DomainDslPrinter();
        var printed = printer.Print(result.Root);

        var parser2 = new PolyDslParser(printed);
        var changes2 = parser2.Parse();
        var emptyDomain2 = DomainTestFactory.Create("_", [], []);
        var result2 = new DomainEvolution(TestCatalogs.Core, emptyDomain2).ApplyAndAnalyze(changes2);
        await Assert.That(result2.Succeeded).IsTrue();
        // S-13a: the subscription now has its explicit inverse (Order.trackers via Tracks), so the pair is two relationships.
        await Assert.That(result2.Relationships().Count).IsEqualTo(2);
        await Assert.That(result2.Relationships()[0].Name).IsEqualTo("Tracks");

        var tracker = result2.Root.Types.OfType<Entity>().Single(e => e.Name == "Tracker");
        var pending = tracker.Stages.Single(s => s.Name == "Pending");
        await Assert.That(pending.Subscriptions.Count).IsEqualTo(1);
        await Assert.That(pending.Subscriptions[0].RelationshipName).IsEqualTo("Tracks");

        var analysis = result2.Analysis;
        await Assert.That(analysis.HasErrors).IsFalse();
        await Assert.That(analysis.Diagnostics.Any(d =>
            d.Code == DomainModelDiagnosticCodes.SubscriptionContractMismatch)).IsFalse();
    }

    /// <summary>Parses <paramref name="poly"/>; a parse failure is returned, not thrown, so a red run fails by assertion.</summary>
    private static (IReadOnlyList<DomainChange>? Changes, FormatException? Error) TryParse(string poly) {
        try {
            return (new PolyDslParser(poly).Parse(), null);
        }
        catch (FormatException ex) {
            return (null, ex);
        }
    }

    [Test]
    public async Task OptionalToOne_SetsFactAndRoundTrips() {
        const string Poly = """
            domain OptNavFact
            OptNavHolder: entity {
              Name: Text
              tickets: many OptNavTicket
            }
            OptNavTicket: entity {
              Code: Text
              holder: OptNavHolder via tickets optional
            }
            """;
        var (changes, error) = TryParse(Poly);
        await Assert.That(error?.Message).IsNull();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(changes!);
        await Assert.That(result.Succeeded).IsTrue();
        var holder = result.Relationships().Single(r => r.Name == "holder");
        await Assert.That(holder.IsOptional).IsTrue();
        await Assert.That(result.Relationships().Single(r => r.Name == "tickets").IsOptional).IsFalse();

        var printed = new DomainDslPrinter().Print(result.Root);
        await Assert.That(printed).Contains("holder: one OptNavHolder via tickets optional");
        var (again, againError) = TryParse(printed);
        await Assert.That(againError?.Message).IsNull();
        var reparsed = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(again!);
        await Assert.That(reparsed.Relationships().Single(r => r.Name == "holder").IsOptional).IsTrue();
        await Assert.That(new DomainDslPrinter().Print(reparsed.Root)).IsEqualTo(printed);
    }

    [Test]
    public async Task OptionalOnMany_IsPositionedError() {
        var (_, error) = TryParse("""
            domain OptNavMany
            OptManyHolder: entity {
              Name: Text
              tickets: many OptManyTicket optional
            }
            OptManyTicket: entity { Code: Text }
            """);
        await Assert.That(error).IsTypeOf<Poly.Grammar.GrammarException>();
        var grammar = (Poly.Grammar.GrammarException)error!;
        await Assert.That(grammar.Detail).Contains("'tickets'");
        await Assert.That(grammar.Detail).Contains("'optional'");
        await Assert.That(grammar.Line).IsEqualTo(4);
    }

    [Test]
    public async Task OwnedSinglePartWithoutOptional_IsPositionedError() {
        // Owner ruling A (#677): an owned single part is filled after its owner exists, so it is
        // never required at create, and it must be written `optional`.
        var (_, error) = TryParse("""
            domain OwnedBare
            OwnedBareAccount: entity {
              Name: Text
              hq: owned OwnedBareAddress
            }
            OwnedBareAddress: entity { Street: Text }
            """);
        await Assert.That(error).IsTypeOf<Poly.Grammar.GrammarException>();
        var grammar = (Poly.Grammar.GrammarException)error!;
        await Assert.That(grammar.Detail).Contains("'hq'");
        await Assert.That(grammar.Detail).Contains("hq: owned OwnedBareAddress optional");
        await Assert.That(grammar.Line).IsEqualTo(4);
    }

    [Test]
    public async Task OwnedSinglePartWithOptional_ParsesAndRoundTrips() {
        const string Poly = """
            domain OwnedOpt
            OwnedOptAccount: entity {
              Name: Text
              hq: one owned OwnedOptAddress optional
            }
            OwnedOptAddress: entity { Street: Text }
            """;
        var (changes, error) = TryParse(Poly);
        await Assert.That(error?.Message).IsNull();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(changes!);
        await Assert.That(result.Succeeded).IsTrue();
        var hq = result.Relationships().Single(r => r.Name == "hq");
        await Assert.That(hq.SourceOwnsTarget).IsTrue();
        await Assert.That(hq.IsOptional).IsTrue();
        await Assert.That(new DomainDslPrinter().Print(result.Root)).Contains("hq: one owned OwnedOptAddress optional");
    }
}