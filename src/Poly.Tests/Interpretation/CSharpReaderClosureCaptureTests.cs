using Poly.Interpretation;

namespace Poly.Tests.Interpretation;

/// <summary>
/// Stored closures read from C# source capture the declaration's upvalue cell:
/// the reader gives every identifier occurrence its own <see cref="Variable"/>.
/// </summary>
public class CSharpReaderClosureCaptureTests {
    [Test]
    [Arguments("var k = 2;\nvar f = (int p) => p * k;\nreturn f(5);", "10")]
    [Arguments("var k = 2;\nvar f = () => k;\nk = 9;\nreturn f();", "9")]
    [Arguments("var k = 1;\nvar f = () => k;\nvar g = () => k * 2;\nk = 5;\nreturn f() + g();", "15")]
    [Arguments("var outer = (long p) => { var g = () => p; return g(); };\nreturn outer(7);", "7")]
    [Arguments("var outer = (long p) => { var g = () => p; p = 9; return g(); };\nreturn outer(7);", "9")]
    [Arguments("var outer = (long p) => { var g = () => { p = p + 1; return p; }; g(); return p; };\nreturn outer(7);", "8")]
    [Arguments("var f = (object o) => { if (o is int n) { return n; } return 0; };\nreturn f((object)3);", "3")]
    [Arguments("var f = () => { try { throw new System.Exception(); } catch (System.Exception e) { return e == null ? 0 : 1; } return 0; };\nreturn f();", "1")]
    [Arguments("object o = 4;\nif (o is int n) { var g = () => n; return g(); }\nreturn 0;", "4")]
    [Arguments("var result = 0;\ntry { throw new System.Exception(); } catch (System.Exception e) { var g = () => e == null ? 0 : 1; result = g(); }\nreturn result;", "1")]
    public async Task ClosureCapture_MatchesRoslyn(string body, string expected) {
        await Assert.That(RoslynSnippetOracle.Run(body)).IsEqualTo(expected);
        var result = CSharpScript.Run(body);
        await Assert.That(result.Success).IsTrue().Because(string.Join(" | ", result.Diagnostics));
        await Assert.That(result.Value).IsEqualTo(expected);
    }
}
