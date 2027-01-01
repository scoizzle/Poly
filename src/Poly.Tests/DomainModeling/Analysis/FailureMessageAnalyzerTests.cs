using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.Extensions.Dsl;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// #1982: compile-time checks on authored failure messages and message catalogs (DMMSG). Each case is one
/// document in, one typed diagnostic code out.
/// </summary>
public sealed class FailureMessageAnalyzerTests {
    private static string Doc(string requires, string catalog = "", string members = "") => $$"""
        domain Orders

        Order: entity {
          Code: Text default("A-1")
          Amount: Number default(0)
          Held: Boolean default(false)
          Lines: many Line
          NotHeld: policy { Held is false }
          {{members}}
          Pay: action (amount: Number)
            {{requires}}
          {
            assign Amount to amount
          }
        }

        Line: entity {
          Qty: Number default(1)
        }

        {{catalog}}
        """;

    private static IReadOnlyList<Diagnostic> Diagnostics(string poly) {
        var changes = new PolyDslParser(poly).Parse();
        return new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(changes).Analysis.Diagnostics;
    }

    private static async Task AssertReports(string poly, string code, DiagnosticSeverity severity = DiagnosticSeverity.Error) {
        var all = Diagnostics(poly);
        var found = all.Where(d => d.Code == code).ToList();
        await Assert.That(found.Count).IsGreaterThanOrEqualTo(1).Because(string.Join("; ", all.Select(d => $"{d.Code} {d.Message}")));
        await Assert.That(found[0].Severity).IsEqualTo(severity);
    }

    private static async Task AssertClean(string poly) {
        var messages = Diagnostics(poly).Where(d => d.Code is { } code && code.StartsWith("DMMSG", StringComparison.Ordinal)
            || d.Severity == DiagnosticSeverity.Error).Select(d => $"{d.Code}: {d.Message}");
        await Assert.That(string.Join("\n", messages)).IsEmpty();
    }

    private const string Catalog = """
        Messages: messages {
          locale "en"
          orders.held: "Order {Code} is on hold"
          culture "fr" {
            orders.held: "La commande {Code} est bloquée"
          }
        }
        """;

    [Test]
    public async Task WellFormedMessages_AreClean() =>
        await AssertClean(Doc("""
            require InvalidAmount: amount > 0 or "Amount must be positive, got {amount:number(2)}"
            require NotHeld or Messages.orders.held
            """, Catalog));

    [Test]
    public async Task CatalogKey_WithNoLocaleEntry_IsMissingKey() =>
        await AssertReports(Doc("require NotHeld or Messages.orders.gone", Catalog), DomainModelDiagnosticCodes.FailureMessageMissingKey);

    [Test]
    public async Task CodeKeyedTail_WithNoEntryForTheCode_IsMissingKey() =>
        await AssertReports(Doc("require NotHeld or Messages", Catalog), DomainModelDiagnosticCodes.FailureMessageMissingKey);

    [Test]
    public async Task CultureEntry_WithNoLocaleEntry_IsMissingKey() =>
        await AssertReports(Doc("require NotHeld or Messages.orders.held", """
            Messages: messages {
              locale "en"
              orders.held: "Order {Code} is on hold"
              culture "fr" {
                orders.held: "La commande {Code} est bloquée"
                orders.extra: "Extra"
              }
            }
            """), DomainModelDiagnosticCodes.FailureMessageMissingKey);

    [Test]
    public async Task SameKeyInTwoCatalogs_IsDuplicateKey() =>
        await AssertReports(Doc("require NotHeld or Messages.orders.held", Catalog + """

            More: messages {
              locale "en"
              orders.held: "Held again"
            }
            """), DomainModelDiagnosticCodes.FailureMessageDuplicateKey);

    /// <summary>A failure carries its key, not its catalog, so a key belongs to one catalog even when the
    /// catalogs' cultures differ: otherwise a request in one catalog's culture renders the other catalog's text.</summary>
    [Test]
    public async Task SameKeyInTwoCatalogs_WithDifferentLocales_IsDuplicateKey() =>
        await AssertReports(Doc("require NotHeld or Messages.orders.held", Catalog + """

            More: messages {
              locale "de"
              orders.held: "Bestellung gesperrt"
            }
            """), DomainModelDiagnosticCodes.FailureMessageDuplicateKey);

    [Test]
    public async Task CultureEntry_UsingAPlaceholderTheLocaleEntryDoesNot_IsPlaceholderMismatch() =>
        await AssertReports(Doc("require NotHeld or Messages.orders.held", """
            Messages: messages {
              locale "en"
              orders.held: "Order {Code} is on hold"
              culture "fr" {
                orders.held: "La commande {Code} ({Amount}) est bloquée"
              }
            }
            """), DomainModelDiagnosticCodes.FailureMessagePlaceholderMismatch);

    [Test]
    public async Task EntryNoGuardUses_IsAnUnusedWarning() =>
        await AssertReports(Doc("require NotHeld or Messages.orders.held", """
            Messages: messages {
              locale "en"
              orders.held: "Order {Code} is on hold"
              orders.spare: "Never raised"
            }
            """), DomainModelDiagnosticCodes.FailureMessageUnusedEntry, DiagnosticSeverity.Warning);

    [Test]
    public async Task CodeKeyedEntry_CountsAsUsed() =>
        await AssertClean(Doc("require NotHeld or Messages", """
            Messages: messages {
              locale "en"
              Orders.Order.Pay.NotHeld: "Order {Code} is on hold"
            }
            """));

    [Test]
    public async Task CollectionPlaceholder_IsNotInterpolable() =>
        await AssertReports(Doc("require InvalidAmount: amount > 0 or \"Lines {Lines}\""), DomainModelDiagnosticCodes.FailureMessagePlaceholderNotInterpolable);

    [Test]
    public async Task UnknownPlaceholder_IsAnError() {
        var errors = Diagnostics(Doc("require InvalidAmount: amount > 0 or \"Bad {nothing}\""))
            .Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        await Assert.That(errors.Count).IsGreaterThanOrEqualTo(1);
    }

    [Test]
    public async Task CatalogNamedLikeAProperty_IsACollision() =>
        await AssertReports(Doc("require NotHeld or Held.orders.held", """
            Held: messages {
              locale "en"
              orders.held: "Order {Code} is on hold"
            }
            """), DomainModelDiagnosticCodes.FailureMessageCatalogNameCollision);

    [Test]
    public async Task BooleanOr_StillWorks_WithCatalogsDeclared() =>
        await AssertClean(Doc("require amount > 0 or Held", Catalog,
            members: "Probe: action require NotHeld or Messages.orders.held { assign Held to false }"));

    /// <summary>An entity or stage policy fails under one code per action that requires it, so a tail keyed by
    /// the code cannot name one entry; it must name a key. Refused even when one action's code has an entry.</summary>
    [Test]
    public async Task CodeKeyedTail_OnAnEntityPolicy_IsMissingKey() =>
        await AssertReports(Doc("require Payable", """
            Messages: messages {
              locale "en"
              Orders.Order.Pay.Payable: "Order {Code} cannot be paid"
            }
            """, members: "Payable: policy { Amount >= 0 } or Messages"), DomainModelDiagnosticCodes.FailureMessageMissingKey);

    /// <summary>A number format on text, or a date format on a number, cannot render: refused, never a runtime throw.</summary>
    [Test]
    [Arguments("{Code:number}")]
    [Arguments("{amount:date}")]
    [Arguments("{Held:number(2)}")]
    public async Task PlaceholderFormat_ThatDoesNotFitTheValueType_IsNotInterpolable(string placeholder) =>
        await AssertReports(Doc($"require Ok: amount > 0 or \"Got {placeholder}\""), DomainModelDiagnosticCodes.FailureMessagePlaceholderNotInterpolable);

    [Test]
    public async Task PlaceholderFormat_ThatFitsTheValueType_IsClean() =>
        await AssertClean(Doc("require Ok: amount > 0 or \"Got {amount:number(2)} for {Code}\""));

    [Test]
    public async Task ValueTypePlaceholder_IsNotInterpolable() =>
        await AssertReports("""
            domain Orders
            Money: value { Amount: Number }
            Order: entity {
              Total: Number default(0)
              Pay: action (price: Money)
                require Positive: price.Amount > 0 or "Bad price {price}"
              {
                assign Total to price.Amount
              }
            }
            """, DomainModelDiagnosticCodes.FailureMessagePlaceholderNotInterpolable);
}
