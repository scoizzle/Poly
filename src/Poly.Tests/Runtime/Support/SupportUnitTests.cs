using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.DomainModeling.Runtime.Support;
using Poly.Interpretation;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Runtime.Support;

/// <summary>
/// Slice 16c: the printed support unit is BCL-only, warnings-as-errors clean and round-trips
/// through the C# reader/writer without moving.
/// </summary>
public class SupportUnitTests {
    [Test]
    public async Task PrintedSupportUnit_CompilesAgainstBclOnly_WithWarningsAsErrors() {
        var diagnostics = SupportSides.SupportUnitDiagnostics();
        await Assert.That(string.Join("\n", diagnostics.Select(static d => d.ToString()))).IsEmpty()
            .Because(SupportSides.SupportUnitText());
    }

    [Test]
    public async Task SupportGolden_MatchesPrintedUnit() {
        var path = Path.Combine(GoldenDomains.RepoRoot, "src", "Poly.Tests", "DomainModeling",
            "Compile", "EmitGolden", "_support", "Poly.Runtime.cs.golden");
        var golden = (await File.ReadAllTextAsync(path)).Replace("\r\n", "\n");
        await Assert.That(golden).IsEqualTo(SupportSides.SupportUnitText());
    }

    [Test]
    public async Task PrintedSupportUnit_WriteReadWrite_IsIdempotent() {
        var text = SupportSides.SupportUnitText();
        var reread = CSharpLanguage.Write(CSharpLanguage.Read(text));
        await Assert.That(reread).IsEqualTo(text);
    }

    [Test]
    public async Task RuntimeSupportTypes_AnalyzeCleanly() {
        var unit = new CompilationUnitNode([], "Poly.Runtime", RuntimeSupport.Types, [new Constant(0)]);
        var analysis = CSharpInterpreter.Analyze(unit);
        var errors = analysis.Diagnostics
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
            .Select(static d => d.Message)
            .ToArray();
        await Assert.That(string.Join("\n", errors)).IsEmpty();
    }

    [Test]
    public async Task RuntimeSupport_TypeLookup_RefAndDenotes() {
        var strings = RuntimeSupport.Type("KeyCodec");
        var reference = RuntimeSupport.Ref(strings);
        await Assert.That(reference.FullName).IsEqualTo(strings.FullName);
        await Assert.That(RuntimeSupport.Denotes(reference, strings)).IsTrue();
        await Assert.That(RuntimeSupport.Denotes(new NamedTypeReference("KeyCodec", "Poly.Runtime"), strings)).IsTrue();
        await Assert.That(RuntimeSupport.Denotes(RuntimeSupport.Ref(RuntimeSupport.Type("IStoragePort")), strings)).IsFalse();
    }
}
