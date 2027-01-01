using Poly.DomainModeling;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Grammar;

using Action = Poly.DomainModeling.Ontology.Action;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.Tests.DomainModeling.Parsing;

/// <summary>#1942: <c>internal</c> stays a visibility keyword in visibility slots and is an ordinary name everywhere else.</summary>
public sealed class InternalMemberNameTests {
    private static Entity EntityOf(Domain domain, string name) =>
        domain.Types.OfType<Entity>().Single(e => e.Name == name);

    [Test]
    public async Task Action_AssignsAndReadsPropertyNamedInternal() {
        const string poly = """
            domain Test

            Thing: entity {
              internal: Text
              Bump: action {
                assign internal to "x"
              }
            }
            """;

        var thing = EntityOf(EvolvedDomain.FromDsl(poly).Domain, "Thing");
        var bump = thing.Actions.Single(a => a.Name == "Bump");
        var assign = bump.Effects.OfType<AssignEffect>().Single();

        var target = (PropertyAccess)assign.Target;
        await Assert.That(target.Name).IsEqualTo("internal");
        await Assert.That(((Literal)assign.Value).Value).IsEqualTo("x");
    }

    [Test]
    public async Task PolicyExpression_ReferencesPropertyNamedInternal() {
        const string poly = """
            domain Test

            Thing: entity {
              internal: Text
              P: policy {
                internal != ""
              }
              Go: action require P {
                assign internal to "y"
              }
            }
            """;

        var thing = EntityOf(EvolvedDomain.FromDsl(poly).Domain, "Thing");
        var policy = thing.Policies.Single(p => p.Name == "P");

        var comparison = (Comparison)policy.Expression;
        await Assert.That(comparison.Kind).IsEqualTo(ComparisonKind.NotEqual);
        await Assert.That(((PropertyAccess)comparison.Left).Name).IsEqualTo("internal");
        await Assert.That(((Literal)comparison.Right).Value).IsEqualTo("");
    }

    [Test]
    public async Task CreateInitializer_SetsPropertyNamedInternal() {
        const string poly = """
            domain Test

            Thing: entity {
              internal: Text
              Make: action {
                create Thing {
                  internal: "a"
                }
              }
            }
            """;

        var thing = EntityOf(EvolvedDomain.FromDsl(poly).Domain, "Thing");
        var make = thing.Actions.Single(a => a.Name == "Make");
        var create = make.Effects.OfType<CreateEntityInstance>().Single();

        await Assert.That(create.Initializers.Single().PropertyName).IsEqualTo("internal");
        await Assert.That(((Literal)create.Initializers.Single().Expression).Value).IsEqualTo("a");
    }

    [Test]
    public async Task ValueType_PropertyNamedInternal_RoundTrips() {
        const string poly = """
            domain Test

            Money: value {
              internal: Text
            }
            """;

        var domain = EvolvedDomain.FromDsl(poly).Domain;
        var money = domain.Types.OfType<ValueType>().Single();
        await Assert.That(money.Properties.Single().Name).IsEqualTo("internal");

        var printed = new DomainDslPrinter().Print(domain);
        await Assert.That(printed).Contains("internal: Text", StringComparison.Ordinal);
        await Assert.That(new DomainDslPrinter().Print(EvolvedDomain.FromDsl(printed).Domain)).IsEqualTo(printed);
    }

    [Test]
    public async Task InternalMemberNames_RoundTripPrint() {
        const string poly = """
            domain Test

            Money: value {
              internal: Text
            }

            Thing: entity {
              internal: Text
              P: policy {
                internal != ""
              }
              Bump: action {
                assign internal to "x"
              }
              Make: action {
                create Thing {
                  internal: "a"
                }
              }
            }

            Flow: entity {
              Total: Number
              Open: stage {
                internal: action {
                  assign Total to Total + 1
                }
              }
            }
            """;

        var domain = EvolvedDomain.FromDsl(poly).Domain;
        var printed = new DomainDslPrinter().Print(domain);

        await Assert.That(printed).Contains("Thing: entity {", StringComparison.Ordinal);
        await Assert.That(printed).Contains("  internal: Text", StringComparison.Ordinal);
        await Assert.That(printed).Contains("assign internal to \"x\"", StringComparison.Ordinal);
        await Assert.That(printed).Contains("create Thing { internal: \"a\" }", StringComparison.Ordinal);
        await Assert.That(printed).Contains("    internal: action {", StringComparison.Ordinal);

        var replayed = EvolvedDomain.FromDsl(printed).Domain;
        await Assert.That(EntityOf(replayed, "Thing").Properties.Any(p => p.Name == "internal")).IsTrue();
        await Assert.That(new DomainDslPrinter().Print(replayed)).IsEqualTo(printed);
    }

    [Test]
    public async Task NavigationAndPath_NamedInternal_ParseAndRoundTrip() {
        const string poly = """
            domain Test

            Child: entity {
              Name: Text
            }

            Thing: entity {
              internal: one Child optional
              P: policy {
                internal Name != ""
              }
            }
            """;

        var domain = EvolvedDomain.FromDsl(poly).Domain;
        var thing = EntityOf(domain, "Thing");
        await Assert.That(thing.Navigations.Single().Name).IsEqualTo("internal");

        var printed = new DomainDslPrinter().Print(domain);
        await Assert.That(printed).Contains("internal: one Child optional", StringComparison.Ordinal);
        await Assert.That(printed).Contains("internal Name is not \"\"", StringComparison.Ordinal);

        var replayed = EvolvedDomain.FromDsl(printed).Domain;
        await Assert.That(new DomainDslPrinter().Print(replayed)).IsEqualTo(printed);
    }

    [Test]
    public async Task StageActionNamedInternal_WithVisibilityAfterLegacyParameterList_IsRejectedLikeAnyOtherName() {
        const string internalPoly = """
            domain Test

            Thing: public entity {
              Open: stage {
                internal(x: Number): public action { }
              }
            }
            """;
        const string normalPoly = """
            domain Test

            Thing: public entity {
              Open: stage {
                Foo(x: Number): public action { }
              }
            }
            """;

        var internalError = Assert.Throws<GrammarException>(() => new PolyDslParser(internalPoly).Parse())!;
        var normalError = Assert.Throws<GrammarException>(() => new PolyDslParser(normalPoly).Parse())!;

        await Assert.That(internalError.Detail).IsEqualTo(normalError.Detail);
        await Assert.That(internalError.Detail).Contains("Expected LBrace");
    }

    [Test]
    public async Task EntityLegacyActionNamedInternal_WithVisibilityAfterLegacyParameterList_IsRejectedLikeAnyOtherName() {
        const string internalPoly = """
            domain Test

            Thing: public entity {
              internal(x: Number): public action { }
            }
            """;
        const string normalPoly = """
            domain Test

            Thing: public entity {
              Foo(x: Number): public action { }
            }
            """;

        var internalError = Assert.Throws<GrammarException>(() => new PolyDslParser(internalPoly).Parse())!;
        var normalError = Assert.Throws<GrammarException>(() => new PolyDslParser(normalPoly).Parse())!;

        await Assert.That(internalError.Detail).IsEqualTo("Expected action after 'internal(...)', got 'public'");
        await Assert.That(normalError.Detail).IsEqualTo("Expected action after 'Foo(...)', got 'public'");
    }
}
