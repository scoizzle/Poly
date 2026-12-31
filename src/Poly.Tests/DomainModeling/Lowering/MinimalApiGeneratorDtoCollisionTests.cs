using CompileMode = Poly.Compilation.CompileMode;
using DbmsPack = Poly.Compilation.DbmsPack;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// Generated HTTP DTOs live in the domain namespace, so a generated DTO name must not collide
/// with a domain type in that namespace. The host refuses the shape instead of emitting a
/// CS0101 compilation unit.
/// </summary>
public partial class MinimalApiGeneratorTests {
    [Test]
    [Arguments("TenantDto")]
    [Arguments("TenantReadDto")]
    public async Task GeneratedDtoNameCollidingWithDomainType_IsRefused(string collidingType) {
        var poly = $$"""
            domain Shop
            uses sqlite
            uses http

            {{collidingType}}: value {
              Label: Text
            }

            Tenant: public entity {
              Name: Text
            }
            """;
        var result = CompilerWithHttpHost().Compile(poly, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsFalse();
        var errors = string.Join("; ", result.Errors ?? []);
        await Assert.That(errors).Contains(collidingType);
        await Assert.That(errors).Contains("collide");
    }
}
