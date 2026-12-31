using Poly.Extensions.CSharp;
using Poly.Extensions.CSharp.Roslyn;

namespace Poly.Tests.Hosting;

public class IdentifierLexerTests {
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

        var names = new RoslynCSharpIdentifierLexer().LexIdentifiers(text);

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

        var names = new RoslynCSharpIdentifierLexer().LexIdentifiers(text);

        await Assert.That(names).Contains("X");
        await Assert.That(names).Contains("Target");
        await Assert.That(names).Contains("nameof");
        await Assert.That(names).Contains("Value");
    }

    [Test]
    public async Task PolyLexer_StripsAtAndReadsPlainInterpolationHoles() {
        var text = """public class @class { void M() { var value = $"{Lib.Api.Target()}"; } }""";

        var names = new PolyCSharpIdentifierLexer().LexIdentifiers(text);

        await Assert.That(names).Contains("class");
        await Assert.That(names).Contains("Lib");
        await Assert.That(names).Contains("Api");
        await Assert.That(names).Contains("Target");
        await Assert.That(names).DoesNotContain("@class");
    }
}
