using Poly.Compilation;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;
using Poly.Extensions.Dsl;
using Poly.Grammar;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Parsing;

/// <summary>
/// #1982: the <c>or</c> failure-message tail on guards, policies, stage requires and failure mappings,
/// and <c>messages</c> catalogs. The tail is the final top-level <c>or</c> operand when it is a string or
/// a catalog path; every other <c>or</c> stays boolean.
/// </summary>
public sealed class FailureMessageDslTests {
    private const string Orders = """
        domain Orders

        Order: entity {
          Code: Text
          Amount: Number default(0)
          Paid: Boolean default(false)
          Held: Boolean default(false)
          Payable: policy { Amount > 0 } or "Order {Code} has nothing to pay"
          NotHeld: policy { Held is false }
          Pay: action (amount: Number, rush: Boolean)
            require InvalidAmount: amount > 0 or rush or "Amount must be positive, got {amount}"
            require amount < 1000 or "Too large: {amount:number(2)}"
            require Payable
            require NotHeld or Messages.orders.held
          {
            assign Amount to amount
          }
          Cleared: stage require NotHeld or "Clear the hold on {Code} first" {
            Ship: action { assign Paid to true }
          }
        }

        Messages: messages {
          locale "en"
          orders.held: "Order {Code} is on hold"
          title Forbidden: "Not allowed"
          culture "fr" {
            orders.held: "La commande {Code} est bloquée"
          }
        }
        """;

    private static Domain Parse(string poly) => EvolvedDomain.FromDsl(poly).Domain;

    private static Entity Entity(Domain domain, string name) => domain.Types.OfType<Entity>().Single(e => e.Name == name);

    private static Policy Guard(Entity entity, string action, string name) =>
        entity.Actions.Single(a => a.Name == action).Policies.Single(p => p.Name == name);

    [Test]
    public async Task NamedGuard_OrTail_SplitsConditionFromMessage() {
        var order = Entity(Parse(Orders), "Order");
        var guard = Guard(order, "Pay", "InvalidAmount");

        // `amount > 0 or rush or "…"`: the condition keeps its boolean `or`; the string is the message.
        await Assert.That(guard.Expression).IsTypeOf<Poly.DomainModeling.Ontology.Or>();
        await Assert.That(guard.Message!.Template!.PlaceholderPaths.ToArray()).IsEquivalentTo(["amount"]);
        await Assert.That(guard.Message.Arguments.Select(a => a.Name).ToArray()).IsEquivalentTo(["amount"]);
    }

    [Test]
    public async Task UnnamedGuard_OrTail_KeepsThePlaceholderFormat() {
        var order = Entity(Parse(Orders), "Order");
        var guard = order.Actions.Single(a => a.Name == "Pay").Policies.Single(p => p.IsInlineGuard && !p.HasAuthoredName);

        var placeholder = guard.Message!.Template!.Parts.OfType<MessagePlaceholder>().Single();
        await Assert.That(placeholder.Path).IsEqualTo("amount");
        await Assert.That(placeholder.Format).IsEqualTo("number(2)");
    }

    [Test]
    public async Task PolicyAndStageRequire_OrTails_AreKept() {
        var order = Entity(Parse(Orders), "Order");

        await Assert.That(order.Policies.Single(p => p.Name == "Payable").Message!.Arguments.Select(a => a.Name).ToArray())
            .IsEquivalentTo(["Code"]);
        await Assert.That(order.Stages.Single(s => s.Name == "Cleared").Policies.Single().Message!.Template!.Text)
            .IsEqualTo("Clear the hold on {Code} first");
    }

    [Test]
    public async Task CatalogReference_CapturesEveryCulturesPlaceholders() {
        var domain = Parse(Orders);
        var reference = Guard(Entity(domain, "Order"), "Pay", "NotHeld");

        await Assert.That(reference.Message!.Catalog).IsEqualTo("Messages");
        await Assert.That(reference.Message.Key).IsEqualTo("orders.held");
        await Assert.That(reference.Message.Arguments.Select(a => a.Name).ToArray()).IsEquivalentTo(["Code"]);
        var catalog = domain.MessageCatalogs.Single();
        await Assert.That(catalog.Locale).IsEqualTo("en");
        await Assert.That(catalog.Cultures.ToArray()).IsEquivalentTo(["en", "fr"]);
        await Assert.That(catalog.Entries.Count(e => e.Title)).IsEqualTo(1);
    }

    [Test]
    public async Task Print_ThenParse_IsIdempotent() {
        var domain = Parse(Orders);
        var printed = new DomainDslPrinter().Print(domain);
        var reprinted = new DomainDslPrinter().Print(Parse(printed));

        await Assert.That(reprinted).IsEqualTo(printed);
        await Assert.That(printed).Contains("or \"Amount must be positive, got {amount}\"");
        await Assert.That(printed).Contains("or Messages.orders.held");
    }

    [Test]
    public async Task BooleanOr_WithoutATail_StaysBoolean() {
        var domain = Parse("""
            domain Lab
            Ticket: entity {
              A: Boolean default(false)
              B: Boolean default(false)
              Either: policy { A or B }
              Go: action (c: Boolean) require Either require Ok: c or A or B { assign A to true }
            }
            """);
        var ticket = Entity(domain, "Ticket");

        await Assert.That(ticket.Policies.Single().Message).IsNull();
        await Assert.That(ticket.Policies.Single().Expression).IsTypeOf<Poly.DomainModeling.Ontology.Or>();
        var guard = Guard(ticket, "Go", "Ok");
        await Assert.That(guard.Message).IsNull();
        await Assert.That(guard.Expression).IsTypeOf<Poly.DomainModeling.Ontology.Or>();
    }

    [Test]
    public async Task FailureMapping_OrTail_OverridesTheMessage() {
        var poly = """
            domain Lab
            uses http
            Ticket: public entity key(Id) {
              Id: Text
              Go: public action (c: Boolean) require Ok: c or "Not ok" {
                route POST "/tickets/{Id}/go"
                failure Lab.Ticket.Go.Ok status 409 alias "lab.not_ok" or "Nope"
              }
            }
            """;
        var route = new PolyDslParser(poly).Parse().OfType<SetActionRouteChange>().Single().Route;

        await Assert.That(route.Failures!.Single().Message!.Text).IsEqualTo("Nope");
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Analyze([new WorkspaceDocument("lab.poly", poly)]);
        await Assert.That(string.Join("; ", compiled.Diagnostics.Where(d => d.IsError).Select(d => d.Code + " " + d.Message))).IsEqualTo("");
        await Assert.That(new DomainDslPrinter().Print(compiled.Documents.Single().Domain!))
            .Contains("alias \"lab.not_ok\" or \"Nope\"");
    }

    [Test]
    public async Task MessageBeforeAnotherOrOperand_IsAPositionedError() {
        var error = ParseError("""
            domain Lab
            Ticket: entity {
              A: Boolean default(false)
              Go: action (c: Boolean) require Ok: c or "msg" or A { assign A to true }
            }
            """);

        await Assert.That(error.Line).IsEqualTo(4);
    }

    [Test]
    public async Task MessageInsideParentheses_IsAPositionedError() {
        var error = ParseError("""
            domain Lab
            Ticket: entity {
              A: Boolean default(false)
              Go: action (c: Boolean) require Ok: (c or "msg") { assign A to true }
            }
            """);

        await Assert.That(error.Line).IsEqualTo(4);
        await Assert.That(error.Column).IsEqualTo(42);
    }

    [Test]
    public async Task MalformedTemplate_IsPositionedInsideTheString() {
        var error = ParseError("""
            domain Lab
            Ticket: entity {
              A: Boolean default(false)
              Go: action (c: Boolean) require Ok: c or "bad {" { assign A to true }
            }
            """);

        await Assert.That(error.Line).IsEqualTo(4);
        await Assert.That(error.Column).IsEqualTo(49);
    }

    [Test]
    [Arguments("currency")]
    [Arguments("number(10)")]
    public async Task PlaceholderFormatOutsideTheClosedSet_IsPositionedAtThePlaceholder(string format) {
        var error = ParseError($$"""
            domain Lab
            Ticket: entity {
              A: Boolean default(false)
              Go: action (c: Boolean) require Ok: c or "x {c:{{format}}}" { assign A to true }
            }
            """);

        await Assert.That(error.Line).IsEqualTo(4);
        await Assert.That(error.Column).IsEqualTo(47);
    }

    [Test]
    public async Task CodeKeyedCatalogTail_OnAnUnnamedGuard_IsRefused() {
        var error = ParseError("""
            domain Lab
            Ticket: entity {
              A: Boolean default(false)
              Go: action (c: Boolean) require c or Messages { assign A to true }
            }
            Messages: messages { locale "en" }
            """);

        await Assert.That(error.Line).IsEqualTo(4);
    }

    [Test]
    public async Task TailOnAPolicyList_IsRefused() {
        var error = ParseError("""
            domain Lab
            Ticket: entity {
              A: Boolean default(false)
              P: policy { A }
              Q: policy { A }
              Go: action require P, Q or "msg" { assign A to true }
            }
            """);

        await Assert.That(error.Line).IsEqualTo(6);
    }

    [Test]
    public async Task Catalog_DuplicateCultureOrMissingLocale_IsRefused() {
        var missingLocale = ParseError("""
            domain Lab
            Messages: messages { a.b: "x" }
            """);
        var duplicateCulture = ParseError("""
            domain Lab
            Messages: messages { locale "en" culture "fr" { a: "x" } culture "fr" { a: "y" } }
            """);

        await Assert.That(missingLocale.Line).IsEqualTo(2);
        await Assert.That(duplicateCulture.Line).IsEqualTo(2);
    }

    private static (int Line, int Column) ParseError(string poly) {
        try {
            var changes = new PolyDslParser(poly).Parse();
            throw new InvalidOperationException($"Expected a parse error, got {changes.Count} changes.");
        }
        catch (GrammarException ex) {
            return (ex.Line, ex.Column);
        }
    }
}
