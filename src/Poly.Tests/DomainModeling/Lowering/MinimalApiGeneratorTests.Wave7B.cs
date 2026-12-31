namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// Wave 7B M7: a required value-type Create parameter is non-nullable <c>T</c>; the HTTP
/// host answers a missing or null DTO member with the same Required ProblemDetails the
/// lowered module used to, and unwraps the nullable DTO value into the call.
/// </summary>
public partial class MinimalApiGeneratorTests {
    [Test]
    public async Task CreateRoute_RequiredValueTypeMember_GuardsNullAndPassesValue() {
        var host = RenderHost("""
            domain Lab
            Note: public entity {
              Title: Text
              Qty: Number
            }
            """);

        await Assert.That(host).Contains("if (dto.Qty == null)");
        await Assert.That(host).Contains(
            "return Problem(DomainFailure.Required(\"'Qty' is required.\", \"Note.Qty\", null, \"Lab.Note.Qty.Required\"));");
        await Assert.That(host).Contains("await actions.CreateAsync(dto.Title!, dto.Qty.Value)");
    }
}
