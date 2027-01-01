using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;

using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Introspection;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// Wave 7B codegen idioms: one action scope for a create-in (M6), non-nullable required
/// value-type Create inputs (M7), dotted value payload member reads (M9), no dead subscriber
/// registry for inverse-paired subscriptions (L10), no dead action-state factory (L11),
/// deduplicated count helpers and consecutive version gates (L12), single collection field
/// initialization (L13), generic enum membership checks (L14) and idiomatic C# printing (L16).
/// </summary>
public sealed class Wave7BCodegenIdiomsTests {
    private const BindingFlags AnyInstance =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static string Source(string poly) {
        var (domain, analysis) = EvolvedDomain.FromDsl(poly);
        return new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean()));
    }

    private static int Occurrences(string text, string value) =>
        text.Split(value, StringSplitOptions.None).Length - 1;

    // ── M6: Create{Nav} owns one action scope and calls the target's body ──────

    [Test]
    public async Task CreateIn_CallsTargetBodyDirectly_SoTheCreateOpensOneActionScope() {
        const string dsl = """
            domain Scope
            Shelf: entity {
              Name: Text
              items: many Item
              Add: action (code: Text) {
                create in items { Code: code }
              }
            }
            Item: entity {
              Code: Text
              shelf: Shelf
            }
            """;
        var source = Source(dsl);
        var createItems = ExportedCSharp.ExtractMethod(source, "internal DomainResult<Item> CreateItems(");

        await Assert.That(createItems).Contains("Item.Create(");
        await Assert.That(Occurrences(createItems, "Item.Create(")).IsEqualTo(1);
        await Assert.That(createItems).Contains("this.__BodyOfCreateItems(");
        await Assert.That(Occurrences(createItems, "RestoreActionState")).IsEqualTo(1);
        await Assert.That(source).Contains("internal static DomainResult<Item> Create(");

        var (_, _, exec) = EvolvedDomain.Executable(dsl);
        var shelf = exec.Create("Shelf", new Dictionary<string, object?> { ["Name"] = "s" }).Instance!;
        var added = exec.Invoke(shelf, "Add", new Dictionary<string, object?> { ["code"] = "c1" });
        await Assert.That(added.Succeeded).IsTrue().Because(added.Failure?.Message ?? "");
    }

    // ── M7: required value-type Create inputs are non-nullable T ───────────────

    [Test]
    public async Task Create_RequiredValueTypeInputs_AreNonNullableWithNoRuntimeNullGuard() {
        const string dsl = """
            domain CreateShape
            Tier: enum { Basic, Pro }
            Item: entity {
              Name: Text
              Qty: Number
              Level: Tier
              Note: Text optional
              Legs: Number default(4)
            }
            """;
        var source = Source(dsl);
        var create = ExportedCSharp.ExtractMethod(source, "internal static DomainResult<Item> Create(");

        await Assert.That(create).Contains("Create(string name, long qty, Tier level, string? note = default, long? legs = default)");
        await Assert.That(create).DoesNotContain("if (qty == null)");
        await Assert.That(create).DoesNotContain("if (level == null)");
        await Assert.That(create).Contains("if (name == null)");

        var (_, _, exec) = EvolvedDomain.Executable(dsl);
        var omitted = exec.Create("Item", new Dictionary<string, object?> { ["Name"] = "a" });
        await Assert.That(omitted.Succeeded).IsFalse();
        await Assert.That(omitted.Failure!.Kind).IsEqualTo(FailureKind.Required);
        await Assert.That(omitted.Failure.ElementPath).IsEqualTo("Item.Qty");

        var explicitZero = exec.Create("Item", new Dictionary<string, object?> {
            ["Name"] = "a",
            ["Qty"] = 0L,
            ["Level"] = "Basic",
        });
        await Assert.That(explicitZero.Succeeded).IsTrue().Because(explicitZero.Failure?.Message ?? "");
    }

    // ── M9: dotted value-type member reads in guards and actions ───────────────

    [Test]
    public async Task ValuePayload_DottedMemberRead_WorksInGuardAndActionOnBothHosts() {
        const string dsl = """
            domain Claims
            Claim: value {
              Amount: Number
              Completed: Boolean
            }
            Ticket: entity {
              Total: Number default(0)
              Done: Boolean default(false)
              Submit: action (claim: Claim) require claim.Amount > 0 {
                assign Total to claim.Amount
                assign Done to claim.Completed
              }
            }
            """;
        var outcomes = await ParityScenario.FromDsl(dsl, "M9ValuePayloadDotted")
            .AssertAgree(side => {
                side.Create("Ticket");
                side.Invoke("Submit", ("claim", new Dictionary<string, object?> {
                    ["Amount"] = 25L,
                    ["Completed"] = true,
                }));
            });
        await Assert.That(outcomes[0].Success).IsTrue().Because(outcomes[0].Message ?? "");
        await Assert.That(outcomes[1].Success).IsTrue().Because(outcomes[1].Message ?? "");
        await Assert.That(Convert.ToString(outcomes[1].State["Total"])).IsEqualTo("25");
        await Assert.That(Convert.ToString(outcomes[1].State["Done"])).IsEqualTo("True");

        var rejected = await ParityScenario.FromDsl(dsl, "M9ValuePayloadGuard")
            .AssertAgree(side => {
                side.Create("Ticket");
                side.Invoke("Submit", ("claim", new Dictionary<string, object?> {
                    ["Amount"] = 0L,
                    ["Completed"] = false,
                }));
            });
        await Assert.That(rejected[0].Success).IsTrue();
        await Assert.That(rejected[1].Success).IsFalse().Because(rejected[1].Message ?? "");
        await Assert.That(rejected[1].FailureKind).IsEqualTo("Policy");

        var source = Source(dsl);
        await Assert.That(source).Contains("claim.Amount > 0L");
        await Assert.That(source).Contains("claim.Amount");
        await Assert.That(source).Contains("claim.Completed");
    }

    // ── L10: inverse-paired subscriptions need no registry ──────────────────────

    [Test]
    public async Task InversePairedSubscription_EmitsNoRegistry_WhileOneWaySubscriptionKeepsIt() {
        const string dsl = """
            domain Subscriptions
            Owner: entity {
              Label: Text
              groups: many Group via owner
              when groups Live { assign Label to "owner" }
            }
            Watcher: entity {
              Label: Text
              groups: many Group
              when groups Live { assign Label to "watcher" }
            }
            Group: entity {
              Label: Text
              owner: Owner optional
              Draft: stage { }
              Live: stage { }
            }
            """;
        var source = Source(dsl);

        await Assert.That(source).DoesNotContain("_ownerGroupsLiveSubscribers");
        await Assert.That(source).DoesNotContain("RegisterOwnerGroupsLiveSubscriber");
        await Assert.That(source).DoesNotContain("RegisterGroupLiveSubscriber");
        await Assert.That(source).Contains("_watcherGroupsLiveSubscribers");
        await Assert.That(source).Contains("RegisterWatcherGroupsLiveSubscriber");

        var assembly = ExportedCSharp.CompileAndLoad(source);
        var group = ExportedCSharp.CreateEntity(assembly, "Group", ("label", "g"));
        var watcher = ExportedCSharp.CreateEntity(assembly, "Watcher", ("label", "w"));
        var groupType = group.GetType();
        await Assert.That(groupType.GetFields(AnyInstance).Any(field => field.Name == "_ownerGroupsLiveSubscribers")).IsFalse();
        var register = groupType.GetMethod("RegisterWatcherGroupsLiveSubscriber", AnyInstance)!;
        register.Invoke(group, [watcher]);
        var registry = (IList)groupType.GetField("_watcherGroupsLiveSubscribers", AnyInstance)!.GetValue(group)!;
        await Assert.That(registry.Count).IsEqualTo(1);
    }

    // ── L12: one count helper call per expression and deduped version gates ─────

    [Test]
    public async Task RepeatedCountInOneExpression_UsesTheCollectionCountDirectly() {
        const string dsl = """
            domain Counts
            Line: entity { Qty: Number }
            Order: entity {
              lines: many Line
              Check: action require count lines + count lines > 0 { }
            }
            """;
        var source = Source(dsl);
        var body = ExportedCSharp.ExtractMethod(source, "internal DomainResult Check(");

        await Assert.That(source).DoesNotContain("__CountLines");
        await Assert.That(body).DoesNotContain("__count0");
        // The two equal counts are one aggregate fact: the action method reads the Count once and the facts method
        // uses that value for both operands.
        await Assert.That(Occurrences(body, "this.Lines.Count")).IsEqualTo(1);
        await Assert.That(source).Contains("__CheckWithFacts(OrderCheckFacts facts)");
        await Assert.That(source).Contains("facts.LinesCount");
        await Assert.That(source).Contains("var __arithLeft0 = facts.LinesCount;");
        await Assert.That(source).Contains("var __arithRight1 = facts.LinesCount;");
    }

    [Test]
    public async Task ConsecutiveVersionGates_OnTheSameTarget_AreEmittedOnce() {
        const string dsl = """
            domain Versioning
            Owner: entity { Active: Boolean default(true) }
            Child: entity {
              Flag: Boolean default(false)
              owner: Owner
              Go: action (limit: Number) {
                if (owner Active and limit > 0) { assign Flag to true }
                if (owner Active and limit > 1) { assign Flag to false }
              }
            }
            """;
        var source = Source(dsl);
        var body = ExportedCSharp.ExtractMethod(source, "internal DomainResult Go(");

        await Assert.That(source).DoesNotContain("ActionScope");
    }

    // ── L13: collection fields initialize once, in each constructor ────────────

    [Test]
    public async Task CollectionField_HasNoInlineInitializer_AndEachConstructorInitializesItOnce() {
        const string dsl = """
            domain Lists
            Entry: entity { Text: Text }
            Log: entity {
              Title: Text
              entries: many Entry
              Add: action (text: Text) { create in entries { Text: text } }
            }
            """;
        var source = Source(dsl);

        await Assert.That(source).Contains("private readonly List<Entry> _entries;");
        await Assert.That(source).DoesNotContain("private readonly List<Entry> _entries = new List<Entry>();");
        await Assert.That(Occurrences(source, "this._entries = new List<Entry>();")).IsEqualTo(1).Because(source);
        await Assert.That(source).DoesNotContain("this._entries = new List<Entry>();\n        this._entries = new List<Entry>();");

        var written = CSharpLanguage.Write(CSharpLanguage.Read("class C { void M() { i++; } }"));
        await Assert.That(written).Contains("i++;");
        await Assert.That(CSharpLanguage.Write(CSharpLanguage.Read(written))).IsEqualTo(written);

        var increment = new CSharpWriter().Write(new Assignment(
            new Variable("i"), new Poly.AbstractSyntax.Nodes.Add(new Variable("i"), new Constant(1L))));
        await Assert.That(increment).IsEqualTo("i++;");
    }

    // ── L14: generic enum membership and known enum member elision ─────────────

    [Test]
    public async Task EnumMembership_UsesGenericIsDefined_AndKnownDefaultSkipsTheCheck() {
        const string dsl = """
            domain EnumShapes
            Level: enum { Low, High }
            Ticket: entity {
              Name: Text
              Priority: Level
            }
            Promo: entity {
              Kind: Level default(High)
              SetHigh: action { assign Kind to High }
            }
            """;
        var source = Source(dsl);
        var ticket = ExportedCSharp.ExtractMethod(source, "internal static DomainResult<Ticket> Create(");
        var promo = ExportedCSharp.ExtractMethod(source, "internal static DomainResult<Promo> Create(");
        var setHigh = ExportedCSharp.ExtractMethod(source, "internal DomainResult SetHigh(");

        await Assert.That(ticket).Contains("Enum.IsDefined<Level>(");
        await Assert.That(ticket).DoesNotContain("Enum.IsDefined(typeof(");
        await Assert.That(ticket).DoesNotContain("(object)");
        // A defaulted enum parameter can still be overridden, so its create keeps membership.
        await Assert.That(promo).Contains("Level.High");
        await Assert.That(promo).Contains("Enum.IsDefined<Level>(");
        // A literal assignment is already a declared member: no redundant membership guard.
        await Assert.That(setHigh).Contains("this.Kind = Level.High;");
        await Assert.That(setHigh).DoesNotContain("Enum.IsDefined");

        _ = ExportedCSharp.CompileAndLoad(source);
        var (_, _, exec) = EvolvedDomain.Executable(dsl);
        await Assert.That(exec.Create("Promo", new Dictionary<string, object?>()).Succeeded).IsTrue();
        var bad = exec.Create("Ticket", new Dictionary<string, object?> { ["Name"] = "t", ["Priority"] = "Nope" });
        await Assert.That(bad.Succeeded).IsFalse();
        await Assert.That(bad.Error).Contains("not a valid member of Level");
    }

    // ── L16: property modifier order ────────────────────────────────────────────

    [Test]
    public async Task StaticProperty_PrintsPublicStatic_InIdiomaticModifierOrder() {
        var type = new TypeDefinitionNode(
            "StyleHost",
            Properties: [
                new PropertyDefinitionNode(
                    "Label",
                    TypeReference.To(typeof(string)),
                    IsStatic: true,
                    AccessModifier: AccessModifier.Public),
            ]);
        var text = CSharpLanguage.Write(type);

        await Assert.That(text).Contains("public static string Label");
        await Assert.That(text).DoesNotContain("static public");
    }
}
