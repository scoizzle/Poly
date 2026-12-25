using Poly.Grammar;

namespace Poly.Tests.Grammar;

/// <summary>
/// Matcher row state and memo lifetime: empty matches use shared read-only collections, failed kinds leave
/// no state behind, backtracking discards a failed row's captures, and nested/re-entrant calls keep their own
/// memo and failure tracker.
/// </summary>
public sealed class MatcherStateTests {
    private static Grammar<TestToken, TestKind> EmptyGrammar() =>
        new GrammarBuilder<TestToken, TestKind>()
            .Define("empty")
            .Pattern("nothing").Optional(TestKind.Plus).Commit()
            .Build();

    [Test]
    public async Task EmptyMatch_UsesSharedReadOnlyCollections() {
        var grammar = EmptyGrammar();
        var first = new Matcher<TestToken, TestKind>(grammar, new TestTokenizer("x")).TryMatch("empty");
        var second = new Matcher<TestToken, TestKind>(grammar, new TestTokenizer("x")).TryMatch("empty");

        await Assert.That(first).IsNotNull();
        await Assert.That(first!.PatternName).IsEqualTo("nothing");
        await Assert.That(first.Consumed).IsEqualTo(0);
        await Assert.That(first.Tokens).IsEmpty();
        await Assert.That(first.Children).IsEmpty();
        await Assert.That(first.Operators).IsEmpty();
        await Assert.That(first.Captures).IsEmpty();

        await Assert.That(ReferenceEquals(first.Tokens, second!.Tokens)).IsTrue();
        await Assert.That(ReferenceEquals(first.Children, second.Children)).IsTrue();
        await Assert.That(ReferenceEquals(first.Operators, second.Operators)).IsTrue();
        await Assert.That(ReferenceEquals(first.Captures, second.Captures)).IsTrue();

        _ = Assert.Throws<NotSupportedException>(() => ((IList<TestToken>)first.Tokens).Add(new TestToken(TestKind.Identifier, "x")));
        _ = Assert.Throws<NotSupportedException>(() => ((IList<MatchResult<TestToken, TestKind>>)first.Children).Add(first));
        _ = Assert.Throws<NotSupportedException>(() => ((IList<TestToken>)first.Operators).Add(new TestToken(TestKind.Plus, "+")));
        _ = Assert.Throws<NotSupportedException>(() =>
            ((IDictionary<string, IReadOnlyList<TestToken>>)first.Captures).Add("x", new List<TestToken>()));
    }

    [Test]
    public async Task MatchEmpty_ReturnsTheSameReadOnlyEmptyResult() {
        var grammar = EmptyGrammar();
        var outcome = new Matcher<TestToken, TestKind>(grammar, new TestTokenizer("x")).Match("empty");

        await Assert.That(outcome.Failure).IsNull();
        await Assert.That(outcome.Result).IsNotNull();
        await Assert.That(outcome.Result!.Consumed).IsEqualTo(0);
        await Assert.That(outcome.Result.Captures).IsEmpty();
        _ = Assert.Throws<NotSupportedException>(() => ((ICollection<TestToken>)outcome.Result.Tokens).Add(new TestToken(TestKind.Identifier, "x")));
    }

    [Test]
    public async Task FailedKindCheck_MidRow_ReportsTheFailureWithItsCaptures() {
        var grammar = new GrammarBuilder<TestToken, TestKind>()
            .Define("r")
            .Pattern("p").Value(TestKind.Identifier, "name").Kind(TestKind.Number).Expect("number").Commit()
            .Build();
        var matcher = new Matcher<TestToken, TestKind>(grammar, new TestTokenizer("who :"));

        await Assert.That(matcher.TryMatch("r")).IsNull();

        var outcome = new Matcher<TestToken, TestKind>(grammar, new TestTokenizer("who :")).Match("r");
        await Assert.That(outcome.Result).IsNull();
        await Assert.That(outcome.Failure).IsNotNull();
        await Assert.That(outcome.Failure!.Offset).IsEqualTo(1);
        await Assert.That(outcome.Failure.Expected.Single().Label).IsEqualTo("number");
        await Assert.That(outcome.Failure.Captures["name"][0].Text).IsEqualTo("who");
    }

    [Test]
    public async Task FailedKindCheck_FirstElement_ReturnsNull() {
        var grammar = new GrammarBuilder<TestToken, TestKind>()
            .Define("r").Pattern("p").Kind(TestKind.Number).Commit()
            .Build();
        var matcher = new Matcher<TestToken, TestKind>(grammar, new TestTokenizer(":"));

        await Assert.That(matcher.TryMatch("r")).IsNull();
    }

    [Test]
    public async Task Backtracking_DiscardsAFailedRowsCapturesAndTokens() {
        var grammar = new GrammarBuilder<TestToken, TestKind>()
            .Define("r")
            .Pattern("long").Value(TestKind.Identifier, "outer").Kind(TestKind.Colon).Kind(TestKind.Number).Commit()
            .Pattern("short").Value(TestKind.Identifier, "inner").Commit()
            .Build();
        var result = new Matcher<TestToken, TestKind>(grammar, new TestTokenizer("alpha beta")).TryMatch("r");

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.PatternName).IsEqualTo("short");
        await Assert.That(result.Consumed).IsEqualTo(1);
        await Assert.That(result.Tokens.Count).IsEqualTo(1);
        await Assert.That(result.Tokens[0].Text).IsEqualTo("alpha");
        await Assert.That(result.Captures.Keys).IsEquivalentTo(["inner"]);
        await Assert.That(result.Captures["inner"][0].Text).IsEqualTo("alpha");
    }

    [Test]
    public async Task Captures_UnnamedValue_SharesTheReadOnlyEmptyDictionary() {
        var grammar = new GrammarBuilder<TestToken, TestKind>()
            .Define("r").Pattern("p").Value(TestKind.Identifier).Commit()
            .Build();
        var result = new Matcher<TestToken, TestKind>(grammar, new TestTokenizer("alpha")).TryMatch("r");

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Captures).IsEmpty();
        _ = Assert.Throws<NotSupportedException>(() =>
            ((IDictionary<string, IReadOnlyList<TestToken>>)result.Captures).Add("x", new List<TestToken>()));
    }

    [Test]
    public async Task Captures_OptionalAbsent_DoesNotCreateTheAbsentKey() {
        var grammar = new GrammarBuilder<TestToken, TestKind>()
            .Define("r")
            .Pattern("p").Value(TestKind.Identifier, "name")
                .Optional(new Value<TestToken, TestKind>(TestKind.Number, "count"))
                .Commit()
            .Build();
        var result = new Matcher<TestToken, TestKind>(grammar, new TestTokenizer("alpha")).TryMatch("r");

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Captures.Keys).IsEquivalentTo(["name"]);
        await Assert.That(result.Captures["name"][0].Text).IsEqualTo("alpha");
    }

    [Test]
    public async Task NestedTryMatch_InsideAPredicate_KeepsTheOuterMemoAndResult() {
        var firstCalls = 0;
        var nestedSeen = new List<int>();
        Matcher<TestToken, TestKind>? matcher = null;
        var grammar = new GrammarBuilder<TestToken, TestKind>()
            .Define("leaf")
                .Pattern("id").Kind(TestKind.Identifier).Commit()
            .Define("first")
                .Pattern("id").Predicate(t => { firstCalls++; return t.Kind == TestKind.Identifier; }, "head").Commit()
            .Define("second")
                .Pattern("num").Predicate(t => {
                    var nested = matcher!.TryMatch("leaf");
                    nestedSeen.Add(nested?.Consumed ?? -1);
                    return t.Kind == TestKind.Number;
                }, "num").Commit()
            .Define("top")
                .Pattern("a").Ref("first").Ref("second").Kind(TestKind.Colon).Commit()
                .Pattern("b").Ref("first").Kind(TestKind.Number).Commit()
            .Build();
        matcher = new Matcher<TestToken, TestKind>(grammar, new TestTokenizer("who 1 2"));

        var result = matcher.TryMatch("top");

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.PatternName).IsEqualTo("b");
        await Assert.That(result.Consumed).IsEqualTo(2);
        await Assert.That(firstCalls).IsEqualTo(1);
        await Assert.That(nestedSeen).IsEquivalentTo([1]);
    }

    [Test]
    public async Task NestedMatch_ReentrantSuccess_KeepsTheOuterMemoAndResult() {
        var firstCalls = 0;
        var nestedSeen = new List<int>();
        Matcher<TestToken, TestKind>? matcher = null;
        var grammar = new GrammarBuilder<TestToken, TestKind>()
            .Define("leaf")
                .Pattern("id").Kind(TestKind.Identifier).Commit()
            .Define("first")
                .Pattern("id").Predicate(t => { firstCalls++; return t.Kind == TestKind.Identifier; }, "head").Commit()
            .Define("second")
                .Pattern("num").Predicate(t => {
                    var nested = matcher!.Match("leaf");
                    nestedSeen.Add(nested.Result?.Consumed ?? -1);
                    return t.Kind == TestKind.Number;
                }, "num").Commit()
            .Define("top")
                .Pattern("a").Ref("first").Ref("second").Kind(TestKind.Colon).Commit()
                .Pattern("b").Ref("first").Kind(TestKind.Number).Commit()
            .Build();
        matcher = new Matcher<TestToken, TestKind>(grammar, new TestTokenizer("who 1 2"));

        var outcome = matcher.Match("top");

        await Assert.That(outcome.Failure).IsNull();
        await Assert.That(outcome.Result).IsNotNull();
        await Assert.That(outcome.Result!.PatternName).IsEqualTo("b");
        await Assert.That(outcome.Result.Consumed).IsEqualTo(2);
        await Assert.That(firstCalls).IsEqualTo(1);
        await Assert.That(nestedSeen).IsEquivalentTo([1]);
    }

    [Test]
    public async Task NestedMatch_InsideAPredicate_DoesNotLeakItsFailureIntoTheOuterReport() {
        var nestedOffsets = new List<int>();
        Matcher<TestToken, TestKind>? matcher = null;
        var grammar = new GrammarBuilder<TestToken, TestKind>()
            .Define("deep")
                .Pattern("d").Kind(TestKind.Identifier).Kind(TestKind.Stage).Commit()
            .Define("outer")
                .Pattern("p").Predicate(t => {
                    var nested = matcher!.Match("deep");
                    nestedOffsets.Add(nested.Failure?.Offset ?? -1);
                    return t.Kind == TestKind.Number;
                }, "head").Commit()
            .Build();
        matcher = new Matcher<TestToken, TestKind>(grammar, new TestTokenizer("who x"));

        var outcome = matcher.Match("outer");

        await Assert.That(nestedOffsets).IsEquivalentTo([1]);
        await Assert.That(outcome.Result).IsNull();
        await Assert.That(outcome.Failure).IsNotNull();
        await Assert.That(outcome.Failure!.Offset).IsEqualTo(0);
        await Assert.That(outcome.Failure.Pattern).IsEqualTo("p");
        await Assert.That(outcome.Failure.Expected).IsEmpty();
    }

    [Test]
    public async Task TopLevelMatch_AfterReaderConsume_StartsWithAFreshMemo() {
        var grammar = new GrammarBuilder<TestToken, TestKind>()
            .Define("pair")
                .Pattern("p").Value(TestKind.Identifier, "name").Kind(TestKind.Colon).Commit()
            .Build();
        var reader = new TestTokenizer("first : second :");
        var matcher = new Matcher<TestToken, TestKind>(grammar, reader);

        var first = matcher.TryMatch("pair");
        reader.Consume(first!.Consumed);
        var second = matcher.TryMatch("pair");

        await Assert.That(first.Captures["name"][0].Text).IsEqualTo("first");
        await Assert.That(second).IsNotNull();
        await Assert.That(second!.Captures["name"][0].Text).IsEqualTo("second");
    }
}
