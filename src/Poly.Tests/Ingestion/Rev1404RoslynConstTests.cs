using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.Ingestion;

namespace Poly.Tests.Ingestion;

public class Rev1404RoslynConstTests {
    // F6: s is a string expression, so C# has an identity conversion (first row) or string -> object (second row).
    [Test]
    [Arguments("string M() { const string s = null; return s; }", "null -> string initializer")]
    [Arguments("object M() { const string s = null; return s; }", "null -> string initializer|string -> object return")]
    public async Task ConstNullStringLocal_Read_KeepsItsDeclaredType(string member, string expected) {
        using var package = new RoslynPackage(("A.cs", $"class C {{ {member} }}"));
        var facts = package.Ingest(options: (RoslynCSharpFrontEnd.IncludeExplicitOption, "true")).Conversions
            .Select(static f => $"{f.SourceType} -> {f.TargetType} {f.Site}");
        await Assert.That(string.Join("|", facts)).IsEqualTo(expected);
    }
}
