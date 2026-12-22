using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.Grammar;

namespace Poly.Tests.DomainModeling.Parsing;

/// <summary>A malformed constraint bound list or argument list is a positioned error, never a looser reading (#1353).</summary>
public sealed class MalformedListTests {
    private static List<DomainChange> Parse(string member) => new PolyDslParser($$"""
        domain A
        Item: entity { Pay: action (a: Number, b: Number) { } }
        X: entity {
          Kids: many Item
          One: Item
        {{member}}
        }
        """).Parse();

    [Test]
    [Arguments("Code: Text length()", 18)]
    [Arguments("Code: Text length(,)", 19)]
    [Arguments("Code: Text length(3 5)", 20)]
    [Arguments("N: Number range()", 16)]
    [Arguments("N: Number range(,)", 17)]
    [Arguments("N: Number range(5 9)", 18)]
    [Arguments("N: Number range(5 -9)", 18)]
    [Arguments("Go: action (a: Number b: Number) { }", 22)]
    [Arguments("Go: action (a: Number,) { }", 22)]
    [Arguments("Go: action (, a: Number) { }", 12)]
    [Arguments("Go: action (a: Number,, b: Number) { }", 22)]
    [Arguments("Go(a: Number b: Number): action { }", 13)]
    [Arguments("Go: action { invoke One.Pay(a: 1 b: 2) }", 33)]
    [Arguments("Go: action { invoke One.Pay(a: 1, b: 2,) }", 39)]
    [Arguments("Go: action { for Kids as k invoke k.Pay(a: 1 b: 2) }", 45)]
    [Arguments("Go: action { for Kids as k invoke k.Pay(a: 1, b: 2,) }", 51)]
    public async Task Parse_MalformedList_IsAPositionedError(string member, int offset) {
        var ex = Assert.Throws<GrammarException>(() => Parse(member));

        await Assert.That((ex.Line, ex.Column)).IsEqualTo((6, offset + 1));
    }

    [Test]
    [Arguments("Code: Text length(3)", 3, 3)]
    [Arguments("Code: Text length(3, )", 3, int.MaxValue)]
    [Arguments("Code: Text length(, 5)", 0, 5)]
    [Arguments("Code: Text length(3, 5)", 3, 5)]
    public async Task Parse_LengthWithABound_KeepsItsMeaning(string member, int min, int max) {
        var length = (LengthConstraint)Constraint(member);

        await Assert.That((length.MinLength, length.MaxLength)).IsEqualTo((min, max));
    }

    [Test]
    [Arguments("N: Number range(5)", 5L, null)]
    [Arguments("N: Number range(5, )", 5L, null)]
    [Arguments("N: Number range(, 9)", null, 9L)]
    [Arguments("N: Number range(-5, 9)", -5L, 9L)]
    public async Task Parse_RangeWithABound_KeepsItsMeaning(string member, long? min, long? max) {
        var range = (RangeConstraint)Constraint(member);

        await Assert.That(((long?)range.Minimum, (long?)range.Maximum)).IsEqualTo((min, max));
    }

    private static Constraint Constraint(string member) =>
        Parse(member).OfType<AddConstraintToPropertyChange>().Single().Constraint;
}
