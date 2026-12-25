using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// S3 (#313): the writer's coverage is an exhaustive switch over the closed
/// <see cref="Constraint"/> hierarchy, so a new record without a row does not compile.
/// This checks the behaviour the rows claim: ChecksFor emits exactly the row's kinds.
/// </summary>
public class ConstraintWriterCoverageTests {
    [Test]
    public async Task CoverageRows_WithKinds_AreEmittedByChecksFor() {
        foreach (var (typeName, sample) in ConstraintSamples.All) {
            var coverage = ConstraintCheckWriter.CoverageOf(sample);
            // Text is required by default; every row but Required marks the property optional so
            // the Required kind does not mask what the sampled constraint itself emits.
            IReadOnlyList<Constraint> constraints = sample is RequiredConstraint
                ? [sample]
                : [sample, new OptionalConstraint()];
            var property = new Property("P", new DomainTypeReference(typeName), constraints);
            var entity = new Entity("E", [property], [], [], []);
            var (domain, analysis) = LoweringFixtures.Analyze(entity);

            foreach (var style in new[] {
                         ConstraintCheckWriter.ConstraintCheckStyle.Create,
                         ConstraintCheckWriter.ConstraintCheckStyle.Assign,
                     }) {
                var emitted = ConstraintCheckWriter.ChecksFor(
                        entity,
                        property,
                        domain,
                        analysis,
                        style,
                        new Constant(sample is RangeConstraint ? 5L : "value"),
                        nullableValue: false,
                        includeRequired: true)
                    .Select(check => check.Kind)
                    .Distinct()
                    .OrderBy(kind => kind)
                    .ToList();

                await Assert.That(emitted.SequenceEqual(coverage.Kinds.Distinct().OrderBy(kind => kind))).IsTrue()
                    .Because($"'{sample.GetType().Name}' coverage row says [{string.Join(", ", coverage.Kinds)}] "
                        + $"but ChecksFor ({style.Order}) emitted [{string.Join(", ", emitted)}].");
            }
        }
    }
}

/// <summary>
/// The one explicit sample per <see cref="Constraint"/> record the constraint suites share.
/// </summary>
internal static class ConstraintSamples {
    /// <summary>A property type name and a representative record for every constraint record.</summary>
    public static IReadOnlyList<(string TypeName, Constraint Sample)> All { get; } = [
        ("Text", new RequiredConstraint()),
        ("Number", new RangeConstraint(1L, 10L)),
        ("Text", new LengthConstraint(1, 20)),
        ("Text", new PatternConstraint("^[A-Z]+$")),
        ("Text", new EqualityConstraint("gold")),
        ("Text", new UniqueConstraint()),
        ("Text", new OptionalConstraint()),
        ("Text", new DefaultValueConstraint(DomainExpression.Literal("x"))),
        ("Text", new PrefixedConstraint("p_")),
        ("Number", new RelationalConstraint("Other", RelationalOrdering.Less)),
    ];
}