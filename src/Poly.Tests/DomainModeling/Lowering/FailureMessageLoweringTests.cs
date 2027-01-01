using System.Globalization;
using System.Reflection;

using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.Extensions.CSharp;

using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1982: an authored <c>or</c> message lowers into the failure branch. The simulator renders the default
/// template (invariant culture) from the values the guard saw, keeps the template, key and values for a host
/// to localize, and never changes the failure code.
/// </summary>
public sealed class FailureMessageLoweringTests {
    private const string Orders = """
        domain Orders

        Order: entity {
          Code: Text default("A-1")
          Amount: Number default(0)
          Held: Boolean default(false)
          NotHeld: policy { Held is false } or "Order {Code} is on hold"
          Pay: action (amount: Number)
            require InvalidAmount: amount > 0 or "Amount must be positive, got {amount:number(2)}"
            require amount < 1000
            require NotHeld
          {
            assign Amount to amount
          }
          Hold: action { assign Held to true }
          Ship: action require Ready: Amount > 0 or Messages.orders.notReady { assign Held to false }
          Close: action require NotHeld or Messages { assign Amount to 0 }
        }

        Messages: messages {
          locale "en"
          orders.notReady: "Order {Code} has nothing to ship"
          Orders.Order.Close.NotHeld: "Order {Code} cannot close while held"
          culture "fr" {
            orders.notReady: "La commande {Code} n'a rien à expédier"
          }
        }
        """;

    private static (ModuleInstanceExecutor Exec, ModuleInstance Order) Start() {
        var (_, _, exec) = EvolvedDomain.Executable(Orders);
        return (exec, exec.Create("Order", new Dictionary<string, object?>()).Instance!);
    }

    [Test]
    public async Task InlineGuardMessage_RendersTheArgumentTheGuardSaw_AndKeepsTheCode() {
        var (exec, order) = Start();
        var failure = exec.Invoke(order, "Pay", new Dictionary<string, object?> { ["amount"] = -5m }).Failure!;

        await Assert.That(failure.Code).IsEqualTo("Orders.Order.Pay.InvalidAmount");
        await Assert.That(failure.Message).IsEqualTo("Amount must be positive, got -5.00");
        await Assert.That(failure.MessageTemplate).IsEqualTo("Amount must be positive, got {amount:number(2)}");
        await Assert.That(failure.MessageKey).IsNull();
        await Assert.That(failure.MessageArguments.Single().Key).IsEqualTo("amount");
    }

    [Test]
    public async Task UnmessagedGuard_KeepsTheGeneratedWording() {
        var (exec, order) = Start();
        var failure = exec.Invoke(order, "Pay", new Dictionary<string, object?> { ["amount"] = 5000m }).Failure!;

        await Assert.That(failure.Code).IsEqualTo("Orders.Order.Pay.Policy");
        await Assert.That(failure.MessageTemplate).IsNull();
        await Assert.That(failure.MessageArguments.Count).IsEqualTo(0);
    }

    [Test]
    public async Task PolicyMessage_IsTheDefaultOfEveryRequireOfIt() {
        var (exec, order) = Start();
        await Assert.That(exec.Invoke(order, "Hold", new Dictionary<string, object?>()).Succeeded).IsTrue();
        var failure = exec.Invoke(order, "Pay", new Dictionary<string, object?> { ["amount"] = 5m }).Failure!;

        await Assert.That(failure.Code).IsEqualTo("Orders.Order.Pay.NotHeld");
        await Assert.That(failure.Message).IsEqualTo("Order A-1 is on hold");
    }

    [Test]
    public async Task CatalogMessage_UsesTheLocaleEntry_AndCarriesItsKey() {
        var (exec, order) = Start();
        var keyed = exec.Invoke(order, "Ship", new Dictionary<string, object?>()).Failure!;

        await Assert.That(keyed.Code).IsEqualTo("Orders.Order.Ship.Ready");
        await Assert.That(keyed.Message).IsEqualTo("Order A-1 has nothing to ship");
        await Assert.That(keyed.MessageKey).IsEqualTo("orders.notReady");

        await Assert.That(exec.Invoke(order, "Hold", new Dictionary<string, object?>()).Succeeded).IsTrue();
        var coded = exec.Invoke(order, "Close", new Dictionary<string, object?>()).Failure!;
        await Assert.That(coded.Code).IsEqualTo("Orders.Order.Close.NotHeld");
        await Assert.That(coded.MessageKey).IsEqualTo("Orders.Order.Close.NotHeld");
        await Assert.That(coded.Message).IsEqualTo("Order A-1 cannot close while held");
    }

    [Test]
    public async Task Localize_FallsBackFromCultureToParentToLocale() {
        var (exec, order) = Start();
        var failure = exec.Invoke(order, "Ship", new Dictionary<string, object?>()).Failure!;

        await Assert.That(exec.LocalizeFailure(failure, CultureInfo.GetCultureInfo("fr"))).IsEqualTo("La commande A-1 n'a rien à expédier");
        await Assert.That(exec.LocalizeFailure(failure, CultureInfo.GetCultureInfo("fr-CA"))).IsEqualTo("La commande A-1 n'a rien à expédier");
        await Assert.That(exec.LocalizeFailure(failure, CultureInfo.GetCultureInfo("de-DE"))).IsEqualTo("Order A-1 has nothing to ship");
        await Assert.That(exec.LocalizeFailure(failure, CultureInfo.InvariantCulture)).IsEqualTo("Order A-1 has nothing to ship");
    }

    /// <summary>A culture tag is matched by its canonical casing, the name a request culture carries.</summary>
    [Test]
    public async Task Localize_MatchesACatalogCultureWrittenInAnyCase() {
        var (_, _, exec) = EvolvedDomain.Executable("""
            domain Casing
            Order: entity {
              Amount: Number default(0)
              Ship: action require Ready: Amount > 0 or Messages.notReady { assign Amount to 0 }
            }
            Messages: messages {
              locale "EN"
              notReady: "Nothing to ship"
              culture "FR-ca" {
                notReady: "Rien à expédier"
              }
            }
            """);
        var order = exec.Create("Order", new Dictionary<string, object?>()).Instance!;
        var failure = exec.Invoke(order, "Ship", new Dictionary<string, object?>()).Failure!;

        await Assert.That(exec.LocalizeFailure(failure, CultureInfo.GetCultureInfo("fr-CA"))).IsEqualTo("Rien à expédier");
        await Assert.That(exec.LocalizeFailure(failure, CultureInfo.GetCultureInfo("en-US"))).IsEqualTo("Nothing to ship");
    }

    [Test]
    public async Task Localize_FormatsAnInlineTemplateInTheCulture() {
        var (exec, order) = Start();
        var failure = exec.Invoke(order, "Pay", new Dictionary<string, object?> { ["amount"] = -1234m }).Failure!;

        await Assert.That(failure.Message).IsEqualTo("Amount must be positive, got -1,234.00");
        await Assert.That(exec.LocalizeFailure(failure, CultureInfo.GetCultureInfo("de-DE"))).IsEqualTo("Amount must be positive, got -1.234,00");
    }

    [Test]
    public async Task Localize_KeepsTheGeneratedWording_WhenNothingIsAuthored() {
        var (exec, order) = Start();
        var failure = exec.Invoke(order, "Pay", new Dictionary<string, object?> { ["amount"] = 5000m }).Failure!;

        await Assert.That(exec.LocalizeFailure(failure, CultureInfo.GetCultureInfo("fr"))).IsEqualTo(failure.Message);
    }

    [Test]
    public async Task PrintedLocalize_AgreesWithTheSimulator_AcrossCultures() {
        var (domain, analysis, exec) = EvolvedDomain.Executable(Orders);
        var assembly = ExportedCSharp.CompileAndLoad(
            new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean())),
            "FailureMessageParity");
        var orderType = assembly.GetType("Order")!;
        var localize = assembly.GetType(FailureMessageCatalogLowering.TypeName(domain))!
            .GetMethod("Localize", BindingFlags.Public | BindingFlags.Static)!;
        var cases = new (string Action, object? Amount)[] { ("Ship", null), ("Pay", -1234L), ("Pay", 5000L) };
        string[] cultures = ["", "en", "fr", "fr-CA", "de-DE"];

        foreach (var (action, amount) in cases) {
            var order = exec.Create("Order", new Dictionary<string, object?>()).Instance!;
            var arguments = amount is null ? new Dictionary<string, object?>() : new Dictionary<string, object?> { ["amount"] = amount };
            var simulated = exec.Invoke(order, action, arguments).Failure!;

            var printedOrder = ExportedCSharp.CreateEntity(orderType);
            var method = orderType.GetMethod(action, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
            var result = method.Invoke(printedOrder, amount is null ? [] : [amount])!;
            var printedFailure = result.GetType().GetProperty("Error", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(result)!;

            foreach (var name in cultures) {
                var culture = CultureInfo.GetCultureInfo(name);
                var printed = (string)localize.Invoke(null, [printedFailure, culture])!;
                await Assert.That(printed).IsEqualTo(exec.LocalizeFailure(simulated, culture));
            }
        }
    }

    [Test]
    public async Task FailureMessageFacts_ReadEveryAuthoredMessageFromTheModule() {
        var (domain, analysis) = EvolvedDomain.FromDsl(Orders);
        var facts = FailureMessageFacts.FromModule(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean()));

        await Assert.That(string.Join("|", facts.Select(fact => $"{fact.Code}={fact.Key}:{string.Join(",", fact.Placeholders)}")))
            .IsEqualTo("Orders.Order.Close.NotHeld=Orders.Order.Close.NotHeld:Code|Orders.Order.Pay.InvalidAmount=:amount|Orders.Order.Pay.NotHeld=:Code|Orders.Order.Ship.Ready=orders.notReady:Code");
    }
}
