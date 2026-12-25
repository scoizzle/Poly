using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// #1490: <c>EnvFingerprint</c> is the action-walk cache key. Constraint nodes carry a unique
/// <see cref="Poly.AbstractSyntax.Node.Id"/>, so equality must compare constraint semantics
/// (<see cref="ConstraintMerge.Identical"/>) and the hash must stay consistent with that equality.
/// Tested directly because the cache-key contract (every constraint kind's semantic hash matching
/// its <see cref="ConstraintMerge.Identical"/> arm) is not observable through one DSL document's
/// diagnostics; the public-surface regression is in <c>NestedLoopInvokeAnalysisTests</c>.
/// </summary>
public class EnvFingerprintTests {
    private static EffectInvariantAnalyzer.EnvFingerprint Fingerprint(params AbstractValue[] values) {
        var env = new Dictionary<string, AbstractValue>(StringComparer.Ordinal);
        for (var i = 0; i < values.Length; i++) env[$"P{i}"] = values[i];
        return EffectInvariantAnalyzer.EnvFingerprint.Of(env);
    }

    private static AbstractValue Value(params Constraint[] constraints) => AbstractValue.From(constraints);

    [Test]
    public async Task SemanticallyEqualDistinctConstraintNodes_AreEqualWithSameHash() {
        var leftConstraint = new RangeConstraint(0L, 10L);
        var rightConstraint = new RangeConstraint(0L, 10L);
        await Assert.That(leftConstraint.Id).IsNotEqualTo(rightConstraint.Id);
        await Assert.That(ReferenceEquals(leftConstraint, rightConstraint)).IsFalse();

        var left = Fingerprint(Value(leftConstraint));
        var right = Fingerprint(Value(rightConstraint));
        await Assert.That(left.Equals(right)).IsTrue();
        await Assert.That(left.GetHashCode()).IsEqualTo(right.GetHashCode());
    }

    [Test]
    public async Task EveryConstraintKind_IdenticalAcrossFreshNodes_MatchesEqualityAndHash() {
        var pairs = new (string Kind, Constraint Left, Constraint Right)[] {
            ("range", new RangeConstraint(0L, 10L), new RangeConstraint(0L, 10L)),
            ("range across numeric types", new RangeConstraint(0L, 10L), new RangeConstraint(0m, 10m)),
            ("range union",
                new RangeConstraint(0L, 10L).Join(new RangeConstraint(20L, 30L))!,
                new RangeConstraint(0L, 10L).Join(new RangeConstraint(20L, 30L))!),
            ("length", new LengthConstraint(1, 5), new LengthConstraint(1, 5)),
            ("required", new RequiredConstraint(), new RequiredConstraint()),
            ("optional", new OptionalConstraint(), new OptionalConstraint()),
            ("equality", new EqualityConstraint("x"), new EqualityConstraint("x")),
            ("pattern", new PatternConstraint("a+"), new PatternConstraint("a+")),
            ("unique", new UniqueConstraint(), new UniqueConstraint()),
            ("default", new DefaultValueConstraint(new Literal(1)), new DefaultValueConstraint(new Literal(1))),
            ("prefixed", new PrefixedConstraint("p_"), new PrefixedConstraint("p_")),
            ("relational", new RelationalConstraint("End", RelationalOrdering.Less),
                new RelationalConstraint("End", RelationalOrdering.Less)),
        };

        foreach (var (kind, leftConstraint, rightConstraint) in pairs) {
            await Assert.That(ReferenceEquals(leftConstraint, rightConstraint)).IsFalse();
            await Assert.That(leftConstraint.Id).IsNotEqualTo(rightConstraint.Id);
            await Assert.That(ConstraintMerge.Identical(leftConstraint, rightConstraint)).IsTrue();
            var left = Fingerprint(Value(leftConstraint));
            var right = Fingerprint(Value(rightConstraint));
            if (!left.Equals(right)) throw new InvalidOperationException($"{kind}: fingerprints should be equal");
            if (left.GetHashCode() != right.GetHashCode())
                throw new InvalidOperationException($"{kind}: equal fingerprints must hash equal");
        }
    }

    [Test]
    public async Task SemanticallyDistinctConstraints_AreNotEqual() {
        var pairs = new (string Kind, Constraint Left, Constraint Right)[] {
            ("range bounds", new RangeConstraint(0L, 10L), new RangeConstraint(0L, 11L)),
            ("range union", new RangeConstraint(0L, 10L).Join(new RangeConstraint(20L, 30L))!,
                new RangeConstraint(0L, 10L).Join(new RangeConstraint(20L, 31L))!),
            ("length", new LengthConstraint(1, 5), new LengthConstraint(1, 6)),
            ("equality", new EqualityConstraint("x"), new EqualityConstraint("y")),
            ("pattern", new PatternConstraint("a+"), new PatternConstraint("b+")),
            ("default", new DefaultValueConstraint(new Literal(1)), new DefaultValueConstraint(new Literal(2))),
            ("prefixed prefix", new PrefixedConstraint("p_"), new PrefixedConstraint("q_")),
            ("relational other", new RelationalConstraint("End", RelationalOrdering.Less),
                new RelationalConstraint("Start", RelationalOrdering.Less)),
            ("relational ordering", new RelationalConstraint("End", RelationalOrdering.Less),
                new RelationalConstraint("End", RelationalOrdering.Less | RelationalOrdering.Equal)),
            ("different kinds", new RangeConstraint(0L, 10L), new LengthConstraint(0, 10)),
        };

        foreach (var (kind, leftConstraint, rightConstraint) in pairs) {
            var left = Fingerprint(Value(leftConstraint));
            var right = Fingerprint(Value(rightConstraint));
            if (left.Equals(right)) throw new InvalidOperationException($"{kind}: fingerprints should be unequal");
        }
    }

    [Test]
    public async Task ConstraintOrder_DoesNotChangeEqualityOrHash() {
        var range = new RangeConstraint(0L, 10L);
        var pattern = new PatternConstraint("a+");
        var left = Fingerprint(Value(range, pattern));
        var right = Fingerprint(Value(new PatternConstraint("a+"), new RangeConstraint(0m, 10m)));
        await Assert.That(left.Equals(right)).IsTrue();
        await Assert.That(left.GetHashCode()).IsEqualTo(right.GetHashCode());
    }

    [Test]
    public async Task UnsatisfiableDifference_IsNotEqual() {
        var range = new RangeConstraint(0L, 10L);
        var satisfiable = Fingerprint(Value(range));
        var unsatisfiable = Fingerprint(Value(range).AsUnsatisfiable());
        await Assert.That(satisfiable.Equals(unsatisfiable)).IsFalse();
    }
}
