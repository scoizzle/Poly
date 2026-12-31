using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Grammar;

using TokenKind = Poly.Extensions.Dsl.DslTokenKind;

namespace Poly.Extensions.Dsl;

// DomainResolver (Seeds) — modeled idempotent seed blocks over local entities and natural keys.

public sealed partial class DomainResolver {
    /// <summary><c>public seed Name { … }</c>, the keyword form of a public seed block.</summary>
    private void ParsePublicSeed(List<DomainChange> changes) {
        Advance(); // 'public'
        ExpectWord("seed");
        var name = ExpectIdentifier(TokenKind.Identifier, "seed name");
        ParseSeedAfterKind(changes, name);
    }

    private void ParseSeed(List<DomainChange> changes) {
        var name = ExpectIdentifier(TokenKind.Identifier, "seed name");
        Expect(TokenKind.Colon);
        ExpectWord("seed");
        ParseSeedAfterKind(changes, name);
    }

    private void ParseSeedKeywordForm(List<DomainChange> changes) {
        Advance();
        var name = ExpectIdentifier(TokenKind.Identifier, "seed name");
        ParseSeedAfterKind(changes, name);
    }

    private void ParseSeedAfterKind(List<DomainChange> changes, string name) {
        var records = new List<SeedRecord>();
        Expect(TokenKind.LBrace);
        while (Current.Kind != TokenKind.RBrace && Current.Kind != TokenKind.EndOfFile) {
            var entity = ExpectIdentifier(TokenKind.Identifier, "seed entity name");
            ExpectWord("natural");
            var naturalKey = new List<string>();
            while (true) {
                naturalKey.Add(ExpectIdentifier(TokenKind.Identifier, "seed natural key field"));
                if (Current.Kind != TokenKind.Comma)
                    break;
                Advance();
            }
            Expect(TokenKind.LBrace);
            var fields = new List<SeedField>();
            while (Current.Kind != TokenKind.RBrace && Current.Kind != TokenKind.EndOfFile) {
                var fieldName = ExpectIdentifier(TokenKind.Identifier, "seed field name");
                Expect(TokenKind.Colon);
                var value = ParseSeedValue();
                fields.Add(new SeedField(fieldName, value));
            }
            Expect(TokenKind.RBrace);
            records.Add(new SeedRecord(entity, naturalKey, fields));
        }
        Expect(TokenKind.RBrace);
        changes.Add(new AddSeedChange(new DomainSeed(name, records)));
    }

    private SeedValue ParseSeedValue() {
        if (Current.Kind == TokenKind.Identifier && Peek(1).Kind == TokenKind.LParen) {
            var entity = Current.Name();
            Advance();
            var keyValues = new List<object>();
            ParseCommaList("seed reference key", () => keyValues.Add(ParseSeedLiteral()));
            return new SeedValue(SeedValueKind.Reference, ReferenceEntity: entity, ReferenceKey: keyValues);
        }
        return new SeedValue(SeedValueKind.Literal, Literal: ParseSeedLiteral());
    }

    private object ParseSeedLiteral() {
        if (Current.Kind == TokenKind.StringLiteral) {
            var text = Current.Unescape();
            Advance();
            return text;
        }
        if (Current.Kind == TokenKind.True) {
            Advance();
            return true;
        }
        if (Current.Kind == TokenKind.False) {
            Advance();
            return false;
        }
        var negative = false;
        if (Current.Kind == TokenKind.Minus) {
            negative = true;
            Advance();
        }
        if (Current.Kind != TokenKind.Number)
            throw Error($"Expected a seed literal value, got '{Shown(Current)}'");
        var value = DslNumberText.ParseLiteral(Current);
        Advance();
        if (!negative)
            return value;
        return value switch {
            long whole => -whole,
            decimal fractional => -fractional,
            _ => throw Error("Seed number literal must be an integer or decimal."),
        };
    }
}
