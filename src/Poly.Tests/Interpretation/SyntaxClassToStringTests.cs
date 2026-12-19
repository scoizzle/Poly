using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Plain Syntax class instances convert to strings as Roslyn does: the most-derived user
/// ToString override, else the namespace-qualified/generic type name.</summary>
public class SyntaxClassToStringTests {
    private const string Usings = "using System; using System.Text; using System.Collections.Generic; ";

    private sealed record Shape(string Name, string Namespace, string Types, string Decl, string Expected);

    private static readonly Shape[] Shapes = [
        new("plain", "", "public class C { public C() { } }", "C x = new C();", "C"),
        new("override", "", "public class C { public C() { } public override string ToString() => \"K\"; }", "C x = new C();", "K"),
        new("interface", "", "public interface I { long Tag() => 1; } public class C : I { public C() { } }", "I x = new C();", "C"),
        new("namespaced", "Foo", "public class C { public C() { } }", "C x = new C();", "Foo.C"),
        new("generic", "", "public class Box<T> { public Box() { } }", "Box<long> x = new Box<long>();", "Box`1[System.Int64]"),
    ];

    private static string Source(Shape shape, string body) =>
        Usings
        + (shape.Namespace.Length > 0 ? $"namespace {shape.Namespace}; " : "")
        + shape.Types
        + " public class H { public H() { } " + body + " } new H().M();";

    private static string Run(string source) {
        var unit = CSharpScript.ReadUnit(source);
        var analysis = Interpreter.Analyze(unit, CSharpTypeSystem.Shared);
        var program = Interpreter.Compile(CSharpScript.ProgramBlock(unit), analysis, CompilationMode.Normal);
        using var exec = Interpreter.Execute(program, _ => { });
        return exec.Result.Value?.ToString() ?? "<null>";
    }

    [Test]
    public async Task Interpolation_SyntaxClass_PrintsRoslynValue() {
        foreach (var shape in Shapes) {
            var source = Source(shape, $"public string M() {{ {shape.Decl} return $\"{{x}}\"; }}");
            await Assert.That(Run(source)).IsEqualTo(shape.Expected).Because(shape.Name);
        }
    }

    [Test]
    public async Task Plus_SyntaxClass_PrintsRoslynValue() {
        foreach (var shape in Shapes) {
            var source = Source(shape, $"public string M() {{ {shape.Decl} return \"a\" + x; }}");
            await Assert.That(Run(source)).IsEqualTo("a" + shape.Expected).Because(shape.Name);
        }
    }

    [Test]
    public async Task StringBuilderAppend_SyntaxClass_PrintsRoslynValue() {
        foreach (var shape in Shapes) {
            var source = Source(shape, $"public string M() {{ {shape.Decl} var sb = new StringBuilder(); sb.Append(x); return sb.ToString(); }}");
            await Assert.That(Run(source)).IsEqualTo(shape.Expected).Because(shape.Name);
        }
    }

    [Test]
    public async Task ObjectReceiverToString_SyntaxClass_PrintsRoslynValue() {
        foreach (var shape in Shapes) {
            var source = Source(shape, $"public string M() {{ {shape.Decl} object o = x; return o.ToString(); }}");
            await Assert.That(Run(source)).IsEqualTo(shape.Expected).Because(shape.Name);
        }
    }
}
