using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;
using Microsoft.CodeAnalysis.CSharp;
using Poly.Grammar;

namespace Poly.Tests.Interpretation;

/// <summary>Broadened pattern matching through the shared reader, analysis, VM and writer.</summary>
public class PatternMatchingVmTests {
    [Test]
    [Arguments("var x = 7L; x is > 5 and < 10", "true")]
    [Arguments("var x = 7L; x is > 5 and < 8", "true")]
    [Arguments("var x = 7L; x is > 8 or 7L", "true")]
    [Arguments("var x = 7L; x is not 8L", "true")]
    [Arguments("var x = 7L; x is (<= 5 or >= 7)", "true")]
    [Arguments("var x = 7L; x is not (> 5 and < 10)", "false")]
    [Arguments("var x = 7L; x is >= 7", "true")]
    [Arguments("var x = 7L; x is <= 7", "true")]
    [Arguments("var x = 7L; x is < 7", "false")]
    [Arguments("string s = \"hi\"; s is \"hi\"", "true")]
    [Arguments("string s = null; s is null", "true")]
    [Arguments("long x = 7; x is 7", "true")]
    [Arguments("object o = 5L; o is 5L", "true")]
    [Arguments("object o = 5L; o is long n && n == 5L", "true")]
    [Arguments("object o = \"hi\"; o is string s && s.Length == 2", "true")]
    public async Task IsPattern_Executes(string snippet, string expected) {
        var result = CSharpScript.Run(snippet);
        await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Diagnostics));
        await Assert.That(result.Value).IsEqualTo(expected);
    }

    [Test]
    public async Task SwitchStatement_TypePattern_BindsInBody() {
        var result = CSharpScript.Run("""
            object o = 5L;
            long r = 0;
            switch (o) {
                case long n:
                    r = n + 1;
                    break;
                default:
                    r = -1;
                    break;
            }
            r
            """);
        await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Diagnostics));
        await Assert.That(result.Value).IsEqualTo("6");
    }

    [Test]
    public async Task SwitchStatement_RelationalAndGuard() {
        var result = CSharpScript.Run("""
            long x = 7;
            long r = 0;
            switch (x) {
                case > 10:
                    r = 1;
                    break;
                case > 5 when x < 8:
                    r = 2;
                    break;
                default:
                    r = 3;
                    break;
            }
            r
            """);
        await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Diagnostics));
        await Assert.That(result.Value).IsEqualTo("2");
    }

    [Test]
    [Arguments("long x = 7; var s = x switch { > 5 => \"big\", 0 => \"zero\", _ => \"small\" }; s", "\"big\"")]
    [Arguments("long x = 0; var s = x switch { > 5 => \"big\", 0 => \"zero\", _ => \"small\" }; s", "\"zero\"")]
    [Arguments("long x = 2; var s = x switch { > 5 => \"big\", 0 => \"zero\", _ => \"small\" }; s", "\"small\"")]
    [Arguments("object o = \"hi\"; var s = o switch { string t => t, _ => \"none\" }; s", "\"hi\"")]
    public async Task SwitchExpression_Executes(string snippet, string expected) {
        var result = CSharpScript.Run(snippet);
        await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Diagnostics));
        await Assert.That(result.Value).IsEqualTo(expected);
    }

    [Test]
    public async Task PropertyPattern_Executes() {
        var result = CSharpScript.Run("""
            class C {
                public C() { }
                public long X { get; set; }
                public long M() {
                    var c = new C();
                    c.X = 5;
                    return c is { X: > 3 } ? 1 : 0;
                }
            }
            new C().M()
            """);
        await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Diagnostics));
        await Assert.That(result.Value).IsEqualTo("1");
    }

    [Test]
    public async Task ListPattern_ArrayAndString_Execute() {
        var array = CSharpScript.Run("""
            long[] a = new long[3];
            a[0] = 1;
            a[1] = 2;
            a[2] = 3;
            a is [1, .., 3]
            """);
        await Assert.That(array.Success).IsTrue().Because(string.Join("; ", array.Diagnostics));
        await Assert.That(array.Value).IsEqualTo("true");

        var text = CSharpScript.Run("""
            string s = "abc";
            s is ['a', .., 'c']
            """);
        await Assert.That(text.Success).IsTrue().Because(string.Join("; ", text.Diagnostics));
        await Assert.That(text.Value).IsEqualTo("true");
    }


    [Test]
    public async Task SwitchExpression_GuardBindsDeclarationPattern() {
        var result = CSharpScript.Run("""
            object o = "hi";
            var s = o switch { string t when t.Length == 2 => t, _ => "none" };
            s
            """);
        await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Diagnostics));
        await Assert.That(result.Value).IsEqualTo("\"hi\"");
    }

    [Test]
    public async Task PropertyPattern_Declaration_BindsSubject() {
        var result = CSharpScript.Run("""
            class C {
                public C() { }
                public long X { get; set; }
                public long M() {
                    var c = new C();
                    c.X = 5;
                    if (c is { X: 5 } d) {
                        return d.X;
                    }
                    return 0;
                }
            }
            new C().M()
            """);
        await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Diagnostics));
        await Assert.That(result.Value).IsEqualTo("5");
    }

    [Test]
    public async Task ScalarTypeIsPattern_BindsVariable() {
        var result = CSharpScript.Run("""
            class C {
                public C() { }
                long M() {
                    long x = 5;
                    if (x is long i) {
                        return i;
                    }
                    return 0;
                }
            }
            new C().M()
            """);
        await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Diagnostics));
        await Assert.That(result.Value).IsEqualTo("5");
    }

    [Test]
    public async Task RecordPropertyPattern_AndTypedDeclaration_Bind() {
        var result = CSharpScript.Run("""
            public record R(long X);
            public class H {
                public H() { }
                public long M() {
                    object o = new R(5);
                    return o is R { X: > 3 } d ? d.X : 0;
                }
            }
            new H().M()
            """);
        await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Diagnostics));
        await Assert.That(result.Value).IsEqualTo("5");
    }

    [Test]
    public async Task SwitchExpression_DoubleResult_AndConstants() {
        var d = CSharpScript.Run("long x = 1; var d = x switch { > 0 => 1.5, _ => 2.5 }; d");
        await Assert.That(d.Success).IsTrue().Because(string.Join("; ", d.Diagnostics));
        await Assert.That(d.Value).IsEqualTo("1.5");
        var c = CSharpScript.Run("char c = 'a'; c is 'a' and not 'b'");
        await Assert.That(c.Success).IsTrue().Because(string.Join("; ", c.Diagnostics));
        await Assert.That(c.Value).IsEqualTo("true");
        var m = CSharpScript.Run("decimal m = 5m; m is 5m");
        await Assert.That(m.Success).IsTrue().Because(string.Join("; ", m.Diagnostics));
        await Assert.That(m.Value).IsEqualTo("true");
    }

    [Test]
    [MethodDataSource(nameof(InvalidPatterns))]
    public async Task InvalidPattern_FailsClosedWithPositionedAnalysisDiagnostic(string source) {
        var unit = CSharpLanguage.Read(source);
        var analysis = CSharpInterpreter.Analyze(unit);
        await Assert.That(analysis.HasErrors).IsTrue();
        var error = analysis.Diagnostics.First(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        await Assert.That(error.Node).IsNotNull();
        await Assert.That(error.Node!.Location.HasValue).IsTrue();
    }

    public static IEnumerable<string> InvalidPatterns() {
        yield return "class C { bool M(int x) { return x is \"a\"; } }";
        yield return "class C { bool M(object o) { return o is int i or string s; } }";
        yield return "class C { bool M(object o) { return o is not int i; } }";
        yield return "class C { bool M(int x) { return x is { Length: 1 }; } }";
        yield return "class C { bool M(long[] a) { return a is [.. var rest]; } }";
        yield return "class C { bool M(int x) { return x is > \"a\"; } }";
        yield return "class C { bool M(int x) { switch (x) { case string s: return true; default: return false; } } }";
    }

    [Test]
    public async Task UnsupportedPatternSyntax_ReaderFailsClosedPositioned() {
        var exception = Assert.Throws<FormatException>(() =>
            CSharpLanguage.Read("class C { bool M(object o) { return o is (1, 2); } }"));
        var grammar = await Assert.That(exception).IsTypeOf<Poly.Grammar.GrammarException>();
        await Assert.That(grammar!.Line).IsGreaterThan(0);
        await Assert.That(grammar.Column).IsGreaterThan(0);
    }

    [Test]
    public async Task PatternCompileFailure_IsARejectedCompileNotARawException() {
        var result = CSharpScript.Run("""
            class C {
                public C() { }
                public long X => 5;
                public long M() {
                    var c = new C();
                    return c is { X: 5 } ? 1 : 0;
                }
            }
            new C().M()
            """);
        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Diagnostics).IsNotEmpty();
    }

    [Test]
    public async Task PatternConstant_RecordsImplicitSubjectConversion() {
        var unit = CSharpLanguage.Read("class C { bool M(long x) { return x is > 5; } }");
        var analysis = CSharpInterpreter.Analyze(unit);
        await Assert.That(analysis.HasErrors).IsFalse();
        var conversion = analysis.GetConversions().Single(static item =>
            item.SourceType.FullName == "System.Int32" && item.TargetType.FullName == "System.Int64");
        await Assert.That(conversion.IsImplicit).IsTrue();
    }

    [Test]
    public async Task ReaderWriter_PatternForms_RoundTrip() {
        const string source = """
            class C {
                public long X { get; set; }
                bool M(object o, long x, long[] a) {
                    var r = x switch { > 5 => "big", 0 => "zero", _ => "small" };
                    if (o is C { X: > 3 } v && v.X > 3) {
                        return true;
                    }
                    switch (x) {
                        case > 5 when x < 10:
                            return o is string s && s.Length > 0;
                        case 1:
                            return a is [1, .., 3];
                        default:
                            return o is not null;
                    }
                }
            }
            """;
        var unit = CSharpLanguage.Read(source);
        var printed = CSharpLanguage.Write(unit);
        var reread = CSharpLanguage.Write(CSharpLanguage.Read(printed));
        await Assert.That(reread).IsEqualTo(printed);
        await Assert.That(printed).Contains("case > 5 when x < 10:");
        await Assert.That(printed).Contains("is [1, .., 3]");
        await Assert.That(printed).Contains("is not null");
        await Assert.That(printed).Contains("switch {");
        await Assert.That(printed).Contains("X: > 3");
        await Assert.That(printed).Contains("is C { X: > 3 } v");
        await Assert.That(CSharpSyntaxTree.ParseText(printed).GetDiagnostics()
            .Where(static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)).IsEmpty();
    }
}




