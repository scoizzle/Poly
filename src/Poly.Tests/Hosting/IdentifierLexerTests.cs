using Poly.Extensions.CSharp;
using Poly.Extensions.CSharp.Roslyn;

namespace Poly.Tests.Hosting;

public class IdentifierLexerTests {
    private static (string[] A, string[] B, bool CompleteA, bool CompleteB) Both(string text) {
        var namesA = new RoslynCSharpIdentifierLexer().LexIdentifiers(text, out var completeA);
        var namesB = new PolyCSharpIdentifierLexer().LexIdentifiers(text, out var completeB);
        return ([.. namesA.Order(StringComparer.Ordinal)], [.. namesB.Order(StringComparer.Ordinal)], completeA, completeB);
    }

    [Test]
    public async Task RoslynLexer_StripsAtAndReadsInterpolationHolesAndRawStrings() {
        var text = """""
            public class @class {
                void M() {
                    var value = $"{Lib.Api.Target()}";
                    var quoted = $"don't {Other.Call()} http://x";
                    var raw = $"""
                        {Raw.Hole()}
                        """;
                    var four = """"a"""b"""";
            #if NEVER_DEFINED
                    Hidden.Branch();
            #endif
                }
            }
            """"";

        var names = new RoslynCSharpIdentifierLexer().LexIdentifiers(text, out _);

        await Assert.That(names).Contains("class");
        await Assert.That(names).Contains("Lib");
        await Assert.That(names).Contains("Api");
        await Assert.That(names).Contains("Target");
        await Assert.That(names).Contains("Other");
        await Assert.That(names).Contains("Raw");
        await Assert.That(names).Contains("Hole");
        await Assert.That(names).Contains("Hidden");
        await Assert.That(names).Contains("Branch");
        await Assert.That(names).DoesNotContain("@class");
        await Assert.That(names).DoesNotContain("don't");
        await Assert.That(names).DoesNotContain("http");
    }

    [Test]
    public async Task RoslynLexer_ReadsAliasAndNameofReferences() {
        var text = "using X = Lib.Target; class C { void M() { var y = nameof(X); _ = X.Value; } }";

        var names = new RoslynCSharpIdentifierLexer().LexIdentifiers(text, out _);

        await Assert.That(names).Contains("X");
        await Assert.That(names).Contains("Target");
        await Assert.That(names).Contains("nameof");
        await Assert.That(names).Contains("Value");
    }

    [Test]
    public async Task RoslynLexer_DeepNestingFallsBackToCompleteFalseAndStillFindsIdentifiers() {
        var expression = new string('(', 5000) + "Target.Value()" + new string(')', 5000);
        var text = "class C { string M() => $\"{" + expression + "}\"; }";

        var names = new RoslynCSharpIdentifierLexer().LexIdentifiers(text, out var complete);

        await Assert.That(complete).IsFalse();
        await Assert.That(names).Contains("Target");
        await Assert.That(names).Contains("Value");
    }

    [Test]
    public async Task PolyLexer_StripsAtAndReadsPlainInterpolationHoles() {
        var text = """public class @class { void M() { var value = $"{Lib.Api.Target()}"; } }""";

        var names = new PolyCSharpIdentifierLexer().LexIdentifiers(text, out _);

        await Assert.That(names).Contains("class");
        await Assert.That(names).Contains("Lib");
        await Assert.That(names).Contains("Api");
        await Assert.That(names).Contains("Target");
        await Assert.That(names).DoesNotContain("@class");
    }

    [Test]
    public async Task PolyLexer_ContextualKeywordsMatchRoslyn() {
        // #1847: contextual keywords lex as identifiers at top level, and their keyword role inside
        // expression holes (pattern combinators, await, async, with) is not reported as a name.
        var text = """
            class C {
                async Task<int> M(int x, object o) {
                    var v = await F(x);
                    int get = 1, set = 2, init = 3, record = 4, yield = 5, required = 6;
                    var a = $"{o is A or B and not C ? x : v}";
                    var b = $"{await o}";
                    var c = $"{(async () => x)()}";
                    var d = $"{o with { }}";
                    return get + set + init + record + yield + required;
                }
            }
            """;

        var (a, b, completeA, completeB) = Both(text);

        await Assert.That(b).IsEquivalentTo(a);
        await Assert.That(completeA).IsEqualTo(completeB);
        foreach (var name in new[] { "var", "await", "async", "record", "get", "set", "init", "yield", "required" })
            await Assert.That(b).Contains(name);
    }

    [Test]
    public async Task PolyLexer_ReservedKeywordsMatchRoslyn() {
        // #1851: every reserved C# keyword is a keyword token, never an identifier.
        var text = """
            abstract class C {
                public delegate void H();
                public event H? Changed;
                extern void E();
                unsafe void U() { fixed (int* p = null) { } stackalloc int[1]; sizeof(int); }
                public static explicit operator int(C c) => 0;
                public static implicit operator C(int v) => new C();
                public virtual void V() { lock (this) { checked { } unchecked { } } }
                void P(params int[] xs, ref int x) { }
            }
            """;

        var (a, b, _, _) = Both(text);

        await Assert.That(b).IsEquivalentTo(a);
        foreach (var keyword in new[] {
            "abstract", "checked", "delegate", "event", "explicit", "extern", "fixed", "implicit",
            "lock", "operator", "params", "ref", "sizeof", "stackalloc", "unchecked", "unsafe", "virtual",
        })
            await Assert.That(b).DoesNotContain(keyword);
    }

    [Test]
    public async Task PolyLexer_InterpolationHolesMatchRoslyn() {
        // #1848: holes scan C# code (quotes, chars, comments, nested braces, pattern keywords), and
        // format text after the hole's colon is not lexed as identifiers.
        var text = """
            class C {
                string M(string name, int value, int pad, bool flag) {
                    var a = $"{(name == Target.Value ? Join.Value(x => x.Name) : "none")}";
                    var b = $"{value:X8} {value,pad:N2}";
                    var c = $"{(flag ? Select.Value : Replace.Value)}";
                    var d = $"{name is "domain" or "uses" ? name.Length : value}";
                    var e = $"{name switch { _ => Join.Value }}";
                    var f = $"{'\''}'} {CharHelper.Value}";
                    var g = $"{/* Hidden.Note */ Outer.Inner()}";
                    var h = $"{$"inner {Nested.Hole()}"}";
                    return a + b + c + d + e + f + g + h;
                }
            }
            """;

        var (a, b, _, _) = Both(text);

        await Assert.That(b).IsEquivalentTo(a);
        foreach (var name in new[] { "Target", "Join", "Select", "Replace", "CharHelper", "Outer", "Inner", "Nested", "Hole" })
            await Assert.That(b).Contains(name);
        foreach (var notName in new[] { "X8", "N2", "none", "Hidden", "Note" })
            await Assert.That(b).DoesNotContain(notName);
    }

    [Test]
    public async Task PolyLexer_VerbatimAndRawInterpolatedStringsMatchRoslyn() {
        // #1850: verbatim and raw interpolated forms are scanned whole instead of rejected.
        var text = """"
            class C {
                string M() {
                    var a = $@"C:\{Verbatim.Hole()} ""quoted""";
                    var b = @$"C:\{DollarAt.Hole()}";
                    var c = $"""
                        {Raw.Hole()}
                        """;
                    var d = $$"""
                        {{ braces }} {{Raw.Double.Dollar("arg")}}
                        """;
                    return a + b + c + d;
                }
            }
            """";

        var (a, b, completeA, completeB) = Both(text);

        await Assert.That(b).IsEquivalentTo(a);
        await Assert.That(completeA).IsTrue();
        await Assert.That(completeB).IsTrue();
        foreach (var name in new[] { "Verbatim", "Hole", "DollarAt", "Raw", "Double", "Dollar" })
            await Assert.That(b).Contains(name);
    }

    [Test]
    public async Task PolyLexer_Utf8StringSuffixMatchesRoslyn() {
        // #1849: u8 is part of the string literal, not a separate identifier.
        var text = """"
            class C {
                void M() {
                    ReadOnlySpan<byte> a = "hello"u8;
                    ReadOnlySpan<byte> b = @"raw\path"u8;
                    ReadOnlySpan<byte> c = """
                        content
                        """u8;
                    _ = a; _ = b; _ = c;
                }
            }
            """";

        var (a, b, _, _) = Both(text);

        await Assert.That(b).IsEquivalentTo(a);
        await Assert.That(b).DoesNotContain("u8");
    }

    [Test]
    public async Task PolyLexer_DeepNestingFallsBackLikeRoslyn() {
        // #1854: the same delimiter pre-scan guard protects the Poly lexer.
        var expression = new string('(', 5000) + "Target.Value()" + new string(')', 5000);
        var text = "class C { string M() => $\"{" + expression + "}\"; }";

        var (a, b, completeA, completeB) = Both(text);

        await Assert.That(completeA).IsFalse();
        await Assert.That(completeB).IsFalse();
        await Assert.That(b).IsEquivalentTo(a);
        await Assert.That(b).Contains("Target");
        await Assert.That(b).Contains("Value");
    }

    [Test]
    public async Task PolyLexer_DisabledPreprocessorTextDoesNotSwallowLiveCode() {
        // Review B1: an unterminated comment in disabled text ends at the directive boundary.
        var text = """
            class C {
            #if NEVER
              /* start of an old block
            #endif
              void M() { Visible(); }
              /* later */
            }
            """;

        var (a, b, completeA, completeB) = Both(text);

        await Assert.That(b).IsEquivalentTo(a);
        await Assert.That(completeA).IsTrue();
        await Assert.That(completeB).IsTrue();
        await Assert.That(b).Contains("Visible");
        await Assert.That(b).DoesNotContain("old");
        await Assert.That(b).DoesNotContain("block");
    }

    [Test]
    public async Task PolyLexer_UnterminatedStringStopsAtLineEnd() {
        // Review B2: a plain/interpolated string without its closing quote ends at the newline.
        var text = """
            class C { void M() {
              var s = $"abc
              var x = Foo();
              // note: "
              Bar(); } }
            """;

        var (a, b, completeA, completeB) = Both(text);

        await Assert.That(b).IsEquivalentTo(a);
        await Assert.That(completeA).IsTrue();
        await Assert.That(completeB).IsTrue();
        await Assert.That(b).Contains("Foo");
        await Assert.That(b).Contains("Bar");
    }

    [Test]
    public async Task PolyLexer_RawInterpolatedExtraBracesOpenHole() {
        // Review B3: a brace run longer than the dollar count opens a hole after literal braces.
        var text = """"
            class C {
                void M() {
                    var a = $$"""{{{Inner}}}""";
                    var b = $$"""{"a": {{{Val}}}}""";
                }
            }
            """";

        var (a, b, _, _) = Both(text);

        await Assert.That(b).IsEquivalentTo(a);
        await Assert.That(b).Contains("Inner");
        await Assert.That(b).Contains("Val");
    }

    [Test]
    public async Task PolyLexer_HoleKeywordRolesPreserveIdentifiers() {
        // Review B4: query state resets, &&/|| end pattern context, and a lambda parameter is not a discard.
        var text = """
            class C {
                void M(object x, object o, object[] xs, object a) {
                    var a1 = $"{(from x in xs select x).Concat(by)}";
                    var a2 = $"{x is null || not}";
                    var a3 = $"{(o is A) && and}";
                    var a4 = $"{F(a, _ => 1)}";
                    var a5 = $"{x is { A: 1 } or null}";
                    var a6 = $"{o switch { A when Guard => 1 }}";
                }
            }
            """;

        var (a, b, _, _) = Both(text);

        await Assert.That(b).IsEquivalentTo(a);
        foreach (var name in new[] { "by", "not", "and", "_", "Guard" })
            await Assert.That(b).Contains(name);
    }

    [Test]
    public async Task PolyLexer_DeepInterpolationNestingFallsBackOnWorkerThread() {
        // Review B5: nested interpolation literals recurse in the lexer; the guard must fire below
        // the crash depth even on a default-stack worker thread.
        var builder = new System.Text.StringBuilder("class C { string M() => ");
        const int depth = 1500;
        for (var i = 0; i < depth; i++)
            builder.Append("$\"{");
        builder.Append("Target.Value()");
        for (var i = 0; i < depth; i++)
            builder.Append("}\"");
        builder.Append("; }");
        var text = builder.ToString();
        string[] a = [];
        string[] b = [];
        var completeA = true;
        var completeB = true;
        Exception? failure = null;

        var thread = new Thread(() => {
            try {
                (a, b, completeA, completeB) = Both(text);
            }
            catch (Exception exception) {
                failure = exception;
            }
        });
        thread.Start();
        thread.Join();

        await Assert.That(failure).IsNull();
        await Assert.That(completeA).IsFalse();
        await Assert.That(completeB).IsFalse();
        await Assert.That(b).IsEquivalentTo(a);
        await Assert.That(b).Contains("Target");
        await Assert.That(b).Contains("Value");
    }

    [Test]
    public async Task PolyLexer_MatchesRoslyn_OnFixtureCorpus() {
        var root = Path.Combine(GoldenDomains.RepoRoot, "scripts", "identifier-harness", "fixtures");
        var files = Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .ToArray();

        await Assert.That(files.Length).IsGreaterThanOrEqualTo(7);
        foreach (var file in files) {
            var text = File.ReadAllText(file);
            var (a, b, completeA, completeB) = Both(text);
            await Assert.That(b).IsEquivalentTo(a).Because(Path.GetFileName(file));
            await Assert.That(completeB).IsEqualTo(completeA).Because(Path.GetFileName(file));
        }
    }
}