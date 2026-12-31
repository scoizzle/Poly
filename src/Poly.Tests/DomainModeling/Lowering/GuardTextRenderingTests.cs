using Poly.Compilation;
using Poly.Extensions.Product;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// Client-facing guard text renders scalar equality as <c>==</c> while keeping the DSL's
/// <c>is</c> spelling for enum checks. The generated ProblemDetails guard field and message
/// come from this text.
/// </summary>
public sealed class GuardTextRenderingTests {
    private const string GuardPoly = """
        domain Guards
        uses sqlite
        uses http

        Kind: public enum { Create, Replace }

        Document: public entity key(Id) {
          Id: Text unique
          revision: Number default(1)
          code: Text default("")
          Propose: public action (baseRevision: Number, payloadKind: Kind, codeText: Text)
            require baseRevision == revision
            require payloadKind is Replace
            require codeText == code
          { }
        }
        """;

    [Test]
    public async Task GeneratedGuardText_UsesEqualsForScalars_AndIsForEnums() {
        var result = new Poly.Compilation.HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(GuardPoly, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue().Because(result.Errors is null ? "" : string.Join("; ", result.Errors));
        var document = result.Files!.Single(file => file.FileName == "Document.cs").Source;
        await Assert.That(document).Contains("baseRevision == revision");
        await Assert.That(document).Contains("payloadKind is Replace");
        await Assert.That(document).Contains("codeText == code");
        await Assert.That(document).DoesNotContain("baseRevision is revision");
        await Assert.That(document).DoesNotContain("codeText is code");
    }
}
