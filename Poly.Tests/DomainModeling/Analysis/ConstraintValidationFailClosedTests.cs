using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// #367 D-1: modelled constraint kinds keep their verdicts. The closed hierarchy makes an
/// unregistered constraint kind unrepresentable.
/// </summary>
public class ConstraintValidationFailClosedTests {
    [Test]
    public async Task Evaluate_ModelledKinds_KeepTheirVerdicts() {
        await Assert.That(ConstraintValidation.Evaluate(new RangeConstraint(0, 10), 5L))
            .IsEqualTo(ConstraintVerdict.Satisfied);
        await Assert.That(ConstraintValidation.Evaluate(new RangeConstraint(0, 10), 50L))
            .IsEqualTo(ConstraintVerdict.Violated);
        await Assert.That(ConstraintValidation.Evaluate(new UniqueConstraint(), 1L))
            .IsEqualTo(ConstraintVerdict.Satisfied);
    }
}