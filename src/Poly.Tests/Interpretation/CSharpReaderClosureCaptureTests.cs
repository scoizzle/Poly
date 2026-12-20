using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.Interpretation;

namespace Poly.Tests.Interpretation;

/// <summary>
/// Stored closures read from C# source capture the declaration's upvalue cell:
/// the reader gives every identifier occurrence its own <see cref="Variable"/>.
/// </summary>
public class CSharpReaderClosureCaptureTests {
    [Test]
    public async Task CaptureRead_MatchesRoslyn() {
        await AssertMatchesRoslyn(
            "var k = 2;\nvar f = (int p) => p * k;\nreturn f(5);");
    }

    [Test]
    public async Task CaptureWrittenAfterCreation_MatchesRoslyn() {
        await AssertMatchesRoslyn(
            "var k = 2;\nvar f = () => k;\nk = 9;\nreturn f();");
    }

    [Test]
    public async Task TwoClosuresShareCapturedLocal_MatchesRoslyn() {
        await AssertMatchesRoslyn(
            "var k = 1;\nvar f = () => k;\nvar g = () => k * 2;\nk = 5;\nreturn f() + g();");
    }

    [Test]
    public async Task CapturedParameter_MatchesRoslyn() {
        await AssertMatchesRoslyn(
            "var outer = (long p) => { var g = () => p; return g(); };\nreturn outer(7);");
    }

    private static async Task AssertMatchesRoslyn(string body) {
        var expected = RoslynRun(body);
        var result = CSharpScript.Run(body);
        await Assert.That(result.Success).IsTrue().Because(string.Join(" | ", result.Diagnostics));
        await Assert.That(result.Value).IsEqualTo(expected);
    }

    private static string RoslynRun(string body) {
        var text = $"public static class __Snippet {{ public static object __Run() {{ {body} }} }}";
        var tree = CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.CSharp11));
        var compilation = CSharpCompilation.Create(
            "SnippetOracle",
            [tree],
            RoslynReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var pe = new MemoryStream();
        var emit = compilation.Emit(pe);
        if (!emit.Success) {
            throw new InvalidOperationException(
                "Roslyn oracle failed: " + string.Join(" | ", emit.Diagnostics
                    .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
                    .Select(d => d.ToString())));
        }
        pe.Position = 0;
        var context = new AssemblyLoadContext("SnippetOracle", isCollectible: true);
        try {
            var assembly = context.LoadFromStream(pe);
            var method = assembly.GetType("__Snippet")!.GetMethod("__Run", BindingFlags.Public | BindingFlags.Static)!;
            var value = method.Invoke(null, null);
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null";
        }
        finally {
            context.Unload();
        }
    }
}
