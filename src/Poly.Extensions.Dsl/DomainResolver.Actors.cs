using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;

using TokenKind = Poly.Extensions.Dsl.DslTokenKind;

namespace Poly.Extensions.Dsl;

// DomainResolver (Actors) — actor declarations and body key/claim property modifiers (#1504).
public sealed partial class DomainResolver {
    private bool _inActorBody;
    private readonly List<string> _actorKeyProperties = new();
    private readonly List<string> _actorClaimProperties = new();

    /// <summary>
    /// Parses the noun-first actor head <c>Name: actor { ... }</c>. The name, colon and actor
    /// word are already known to be present; the body shares the entity-body parser.
    /// </summary>
    private void ParseActor(List<DomainChange> changes) {
        var name = Current.Name();
        Advance(); // name
        Advance(); // ':'
        Advance(); // 'actor'
        _actorKeyProperties.Clear();
        _actorClaimProperties.Clear();
        _inActorBody = true;
        try {
            ParseEntityAfterKind(changes, name, Visibility.Private, isActor: true);
        }
        finally {
            _inActorBody = false;
            _actorKeyProperties.Clear();
            _actorClaimProperties.Clear();
        }
    }

    private bool IsActorPropertyModifierStart() {
        if (!_inActorBody || Current.Kind != TokenKind.Identifier)
            return false;
        var word = Current.Name();
        return (word is "key" or "claim") && !PeekIs(TokenKind.LParen) && !PeekIs(TokenKind.Colon);
    }

    /// <summary>
    /// Consumes a contextual <c>key</c> or <c>claim</c> property modifier inside an actor body.
    /// Returns false for a normal member name or annotation call.
    /// </summary>
    private bool TryParseActorPropertyModifier(string propertyName) {
        if (!_inActorBody || Current.Kind != TokenKind.Identifier)
            return false;
        var word = Current.Name();
        if (word is not ("key" or "claim"))
            return false;
        if (PeekIs(TokenKind.LParen) || PeekIs(TokenKind.Colon))
            return false;

        var at = Current;
        Advance();
        if (word == "key") {
            if (_actorKeyProperties.Count > 0)
                ActorSyntax.DuplicateKeyModifier(at, _currentEntityName, _actorKeyProperties[0], propertyName);
            _actorKeyProperties.Add(propertyName);
        }
        else {
            if (_actorClaimProperties.Contains(propertyName, StringComparer.Ordinal))
                ActorSyntax.DuplicateClaimModifier(at, _currentEntityName, propertyName);
            _actorClaimProperties.Add(propertyName);
        }
        return true;
    }
}
