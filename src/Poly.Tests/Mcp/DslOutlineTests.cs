namespace Poly.Tests.Mcp;

public class DslOutlineTests {
    private const string Doc = """
        domain Shop

        // Orders come first
        Zebra: entity {
          Total: Number range(0, 100) // sum so far
          Note: Text optional
        }

        Alpha: entity {
          Name: Text
        }
        """;

    private static string Slice(string text, OutlineNode node) => text[node.StartOffset..node.EndOffset];

    [Test]
    public async Task Outline_FindsTopLevelEntitiesInOrder() {
        var outline = DslOutline.Build(Doc);

        var entities = outline.Roots.Where(n => n.Kind == "entity").ToList();

        await Assert.That(entities.Select(e => e.Name).ToArray()).IsEquivalentTo(new[] { "Zebra", "Alpha" });
        await Assert.That(Slice(Doc, entities[0])).StartsWith("Zebra: entity {");
        await Assert.That(Slice(Doc, entities[0])).EndsWith("}");
        await Assert.That(entities[0].Children.Select(c => c.Path).ToArray())
            .IsEquivalentTo(new[] { "Zebra.Total", "Zebra.Note" });
        await Assert.That(Slice(Doc, entities[0].Children[0])).IsEqualTo("Total: Number range(0, 100)");
    }

    [Test]
    public async Task Outline_HandlesSingleLineBlock() {
        const string text = "domain D\nE: entity {\n  Live: stage {}\n  Name: Text\n}";

        var outline = DslOutline.Build(text);
        var live = outline.Find("E.Live", out var code, out _);

        await Assert.That(code).IsNull();
        await Assert.That(live).IsNotNull();
        await Assert.That(Slice(text, live!)).IsEqualTo("Live: stage {}");
        await Assert.That(Slice(text, outline.Find("E.Name", out _, out _)!)).IsEqualTo("Name: Text");
    }

    [Test]
    public async Task Outline_HandlesSameLineMembers() {
        const string text = "domain D\nE: entity {\n  Lexeme: Text Note: Text optional\n  Other: Text\n}";

        var outline = DslOutline.Build(text);
        var lexeme = outline.Find("E.Lexeme", out var code, out var error);

        await Assert.That(lexeme).IsNull();
        await Assert.That(code).IsEqualTo("EDIT_NOT_ADDRESSABLE");
        await Assert.That(error!).Contains("line 3");
        await Assert.That(outline.Find("E.Other", out var otherCode, out _)).IsNotNull();
        await Assert.That(otherCode).IsNull();
    }

    [Test]
    public async Task Outline_SkipsBracesInCommentsAndStrings() {
        const string text = "domain D\nE: entity {\n  // stray } and {\n  Code: Text pattern(\"}{\")\n  Next: Text\n}\nF: entity {\n  X: Text\n}";

        var outline = DslOutline.Build(text);

        await Assert.That(outline.Roots.Where(n => n.Kind == "entity").Select(n => n.Name).ToArray())
            .IsEquivalentTo(new[] { "E", "F" });
        await Assert.That(outline.Find("E.Next", out _, out _)).IsNotNull();
        await Assert.That(Slice(text, outline.Find("E.Code", out _, out _)!)).IsEqualTo("Code: Text pattern(\"}{\")");
    }

    [Test]
    public async Task Outline_UsesTabsAndCrlfIndent() {
        const string text = "domain D\r\nE: entity {\r\n\tName: Text\r\n\tAge: Number\r\n}";

        var outline = DslOutline.Build(text);
        var name = outline.Find("E.Name", out _, out _);

        await Assert.That(name).IsNotNull();
        await Assert.That(name!.Indent).IsEqualTo("\t");
        await Assert.That(Slice(text, name)).IsEqualTo("Name: Text");
        await Assert.That(name.StartLine).IsEqualTo(3);
    }

    [Test]
    public async Task Outline_RejectsUnnamedMembers() {
        const string text = "domain D\nE: entity {\n  Draft: stage {\n    entry { }\n    Submit: action { transition to Active }\n  }\n  Active: stage {}\n}";

        var outline = DslOutline.Build(text);
        var entry = outline.Find("E.Draft.entry", out var code, out _);

        await Assert.That(entry).IsNull();
        await Assert.That(code).IsEqualTo("EDIT_NOT_ADDRESSABLE");
        await Assert.That(outline.Find("E.Draft.Submit", out _, out _)).IsNotNull();
        await Assert.That(outline.Find("E.Missing", out var missing, out _)).IsNull();
        await Assert.That(missing).IsEqualTo("EDIT_PATH_NOT_FOUND");
    }

    [Test]
    public async Task Outline_FindsMarkedEntityValueAndAction() {
        const string text = """
            domain Shop

            Money: public value {
              Amount: Number
            }

            Order: public entity {
              Total: Number
              Pay: public action {
              }
            }
            """;

        var outline = DslOutline.Build(text);

        var money = outline.Find("Money", out var moneyCode, out _);
        await Assert.That(moneyCode).IsNull();
        await Assert.That(money).IsNotNull();
        await Assert.That(money!.Kind).IsEqualTo("value");
        await Assert.That(Slice(text, money)).StartsWith("Money: public value");
        await Assert.That(Slice(text, money)).EndsWith("}");

        var order = outline.Find("Order", out var orderCode, out _);
        await Assert.That(orderCode).IsNull();
        await Assert.That(order).IsNotNull();
        await Assert.That(order!.Kind).IsEqualTo("entity");
        await Assert.That(Slice(text, order)).StartsWith("Order: public entity");
        await Assert.That(order.Children.Select(c => c.Path).ToArray())
            .IsEquivalentTo(new[] { "Order.Total", "Order.Pay" });

        var pay = outline.Find("Order.Pay", out var payCode, out _);
        await Assert.That(payCode).IsNull();
        await Assert.That(pay).IsNotNull();
        await Assert.That(pay!.Kind).IsEqualTo("action");
        await Assert.That(Slice(text, pay)).StartsWith("Pay: public action");
    }

    [Test]
    public async Task Outline_FindsMembersNamedInternal() {
        const string text = "domain D\nE: entity {\n  internal: Text\n  Open: stage {\n    internal: action { }\n  }\n}";
        var outline = DslOutline.Build(text);

        var property = outline.Find("E.internal", out var propertyCode, out _);
        var action = outline.Find("E.Open.internal", out var actionCode, out _);

        await Assert.That(propertyCode).IsNull();
        await Assert.That(property).IsNotNull();
        await Assert.That(Slice(text, property!)).IsEqualTo("internal: Text");
        await Assert.That(actionCode).IsNull();
        await Assert.That(action).IsNotNull();
        await Assert.That(Slice(text, action!)).IsEqualTo("internal: action { }");
        await Assert.That(outline.Find("E", out _, out _)!.Children.Select(c => c.Path).ToArray())
            .IsEquivalentTo(new[] { "E.internal", "E.Open" });
    }

    [Test]
    public async Task Token_OffsetAndLengthAreSourceExact() {
        const string text = "A: \"x\\\"y\"\n  B 12 \"open";
        var reader = new DslTokenReader(text);
        var tokens = new List<DslToken>();
        for (var t = reader.Peek(); t.Kind != DslTokenKind.EndOfFile; t = reader.Peek()) {
            tokens.Add(t);
            reader.Consume(1);
        }

        await Assert.That(tokens.Select(t => text.Substring(t.Start, t.Length)).ToArray())
            .IsEquivalentTo(new[] { "A", ":", "\"x\\\"y\"", "B", "12", "\"open" });
        await Assert.That(tokens[2].Unescape()).IsEqualTo("x\"y");
        await Assert.That(tokens.Select(t => (t.Line, t.Col)).ToArray())
            .IsEquivalentTo(new[] { (1, 1), (1, 2), (1, 4), (2, 3), (2, 5), (2, 8) });
    }

    /// <summary>A legacy <c>bind</c> is an unknown declaration with no block, so the next declaration ends it even when that starts with a keyword.</summary>
    [Test]
    public async Task Outline_BindEndsBeforeAFunctionOrMarkedEntity() {
        const string text = """
            domain Shop
            ChargeOrder: bind Billing ProposalAccepted to Pay request
            Fee: function (amount: Number) -> Number = amount * 2
            Refund: bind Billing ProposalRevised to Undo request
            Order: public entity { Total: Number }
            """;
        var outline = DslOutline.Build(text);

        await Assert.That(string.Join("|", outline.Roots.Select(n => $"{n.Kind} {n.Name} {n.StartLine}-{n.EndLine}")))
            .IsEqualTo("domain Shop 1-1|unknown ChargeOrder 2-2|unknown Refund 4-4|entity Order 5-5");
        await Assert.That(outline.Declarations.Single().Name).IsEqualTo("Fee");
    }

    /// <summary><c>function</c> is a contextual word: as a contract source or a legacy binding's action name it ends nothing.</summary>
    [Test]
    public async Task Outline_FunctionAsAHeaderName_StaysInsideItsDeclaration() {
        const string text = """
            domain Shop
            C: contract external function v1 {
              E: inbound operation Text
            }
            B: bind C E to function function
            Fee: function (amount: Number) -> Number = amount * 2
            X: entity { N: Text }
            """;
        var outline = DslOutline.Build(text);

        await Assert.That(string.Join("|", outline.Roots.Select(n => $"{n.Kind} {n.Name} {n.StartLine}-{n.EndLine}")))
            .IsEqualTo("domain Shop 1-1|contract C 2-4|unknown B 5-5|entity X 7-7");
        var bind = outline.Roots.Single(n => n.Name == "B");
        await Assert.That(text[bind.StartOffset..bind.EndOffset]).IsEqualTo("B: bind C E to function function");
    }
}