using Poly.AbstractSyntax.Analysis;
using Poly.Extensions.CSharp;

namespace Poly.Tests.Interpretation.Vm.Abi;

public class Rev1404Round2FindingTests {
    private static string Source(string first, string second, string argument) => $$"""
        public class H {
            public H() { }
            public int F({{first}} x, params int[] r) => 1;
            public int F({{second}} x, params int[] r) => 2;
        }
        public class Ops { public Ops() { } public static int Run() { return new H().F({{argument}}); } }
        """;

    private static string[] Errors(string source) =>
        CSharpInterpreter.Analyze(CSharpScript.ReadUnit(source)).Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Code ?? "").ToArray();

    // F4: Roslyn reports CS0121; char is not a §12.6.4.7 "unsigned integral" target.
    [Test]
    [Arguments("char?", "short?")]
    [Arguments("short?", "char?")]
    [Arguments("char?", "sbyte?")]
    public async Task NullArgument_NullableCharVersusSignedOverloads_IsAmbiguous(string first, string second) {
        var source = Source(first, second, "null");
        await Assert.That(() => ExportedCSharp.CompileAndLoad(source, "Rev" + Guid.NewGuid().ToString("N"))).Throws<InvalidOperationException>();
        await Assert.That(Errors(source)).Contains("CS0121");
    }

    // F5: Roslyn picks the signed target (returns 1).
    [Test]
    [Arguments("System.IntPtr", "uint")]
    [Arguments("System.IntPtr?", "uint?")]
    [Arguments("long", "uint?")]
    public async Task ConstantInt_WiderSignedVersusUnsignedOverloads_PicksSigned(string first, string second) {
        var source = Source(first, second, "5");
        var run = ExportedCSharp.CompileAndLoad(source, "Rev" + Guid.NewGuid().ToString("N")).GetType("Ops")!.GetMethod("Run")!;
        await Assert.That((int)run.Invoke(null, null)!).IsEqualTo(1);
        await Assert.That(Errors(source)).IsEmpty();
    }
}
