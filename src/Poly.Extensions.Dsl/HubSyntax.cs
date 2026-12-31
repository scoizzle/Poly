using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Grammar;

using TokenKind = Poly.Extensions.Dsl.DslTokenKind;

namespace Poly.Extensions.Dsl;

// DomainResolver (Hubs) — realtime SignalR hub declarations: groups, subscriptions, notices and presence.

public sealed partial class DomainResolver {
    /// <summary><c>public hub Name "/path" { … }</c>, the keyword form of a public hub.</summary>
    private void ParsePublicHub(List<DomainChange> changes) {
        Advance(); // 'public'
        ExpectWord("hub");
        var name = ExpectIdentifier(TokenKind.Identifier, "hub name");
        ParseHubAfterKind(changes, name, Visibility.Public);
    }

    private void ParseHub(List<DomainChange> changes, Visibility visibility) {
        var name = ExpectIdentifier(TokenKind.Identifier, "hub name");
        Expect(TokenKind.Colon);
        ExpectWord("hub");
        ParseHubAfterKind(changes, name, visibility);
    }

    private void ParseHubAfterKind(List<DomainChange> changes, string name, Visibility visibility) {
        if (Current.Kind != TokenKind.StringLiteral)
            throw Error($"Hub '{name}' must declare a quoted route path after 'hub', got '{Shown(Current)}'");
        var pathToken = Current;
        var path = pathToken.Unescape();
        if (!path.StartsWith("/", StringComparison.Ordinal))
            throw GrammarError.Error($"Hub '{name}' route path must start with '/', got \"{path}\".", pathToken.Line, pathToken.Col);
        Advance();

        var groups = new List<HubGroup>();
        var subscriptions = new List<HubSubscription>();
        var notices = new List<HubNotice>();
        HubPresence? presence = null;

        Expect(TokenKind.LBrace);
        while (Current.Kind != TokenKind.RBrace && Current.Kind != TokenKind.EndOfFile) {
            if (Current.Kind != TokenKind.Identifier)
                throw Error($"Expected a hub statement in hub '{name}', got '{Shown(Current)}'");
            var statement = Current.Name();
            switch (statement) {
                case "group":
                    groups.Add(ParseHubGroup());
                    break;
                case "subscribe":
                    subscriptions.Add(ParseHubSubscription(name, subscribe: true));
                    break;
                case "unsubscribe":
                    subscriptions.Add(ParseHubSubscription(name, subscribe: false));
                    break;
                case "notice":
                    notices.Add(ParseHubNotice());
                    break;
                case "presence":
                    if (presence is not null)
                        throw Error($"Hub '{name}' declares more than one presence block.");
                    presence = ParseHubPresence();
                    break;
                default:
                    throw Error($"Unknown hub statement '{statement}' in hub '{name}'; expected group, subscribe, unsubscribe, notice or presence.");
            }
        }
        Expect(TokenKind.RBrace);

        changes.Add(new AddHubChange(new DomainHub(
            name, path, groups, subscriptions, notices, presence, visibility)));
    }

    private HubGroup ParseHubGroup() {
        ExpectWord("group");
        var groupName = ExpectIdentifier(TokenKind.Identifier, "group name");
        Expect(TokenKind.LParen);
        var keyField = ExpectIdentifier(TokenKind.Identifier, "group key field");
        Expect(TokenKind.Colon);
        var keyType = ParseTypeReference();
        Expect(TokenKind.RParen);
        return new HubGroup(groupName, keyField, keyType);
    }

    private HubSubscription ParseHubSubscription(string hubName, bool subscribe) {
        Advance(); // subscribe/unsubscribe
        var methodName = ExpectIdentifier(TokenKind.Identifier, "subscription method name");
        var parameters = ParseHubFields($"{methodName} parameter list");
        ExpectWord("on");
        var groupName = ExpectIdentifier(TokenKind.Identifier, "group name");
        Expect(TokenKind.LParen);
        var keyField = ExpectIdentifier(TokenKind.Identifier, "group key field");
        Expect(TokenKind.RParen);
        return new HubSubscription(methodName, subscribe, parameters, groupName, keyField);
    }

    private HubNotice ParseHubNotice() {
        ExpectWord("notice");
        var noticeName = ExpectIdentifier(TokenKind.Identifier, "notice name");
        var fields = ParseHubFields($"{noticeName} payload");
        ExpectWord("on");
        var groupName = ExpectIdentifier(TokenKind.Identifier, "group name");
        Expect(TokenKind.LParen);
        var keyField = ExpectIdentifier(TokenKind.Identifier, "group key field");
        Expect(TokenKind.RParen);
        ExpectWord("after");
        var entity = ExpectIdentifier(TokenKind.Identifier, "action entity name");
        Expect(TokenKind.Dot);
        var action = ExpectIdentifier(TokenKind.Identifier, "action name");
        return new HubNotice(noticeName, fields, groupName, keyField, entity, action);
    }

    private HubPresence ParseHubPresence() {
        ExpectWord("presence");
        var presenceName = ExpectIdentifier(TokenKind.Identifier, "presence record name");
        var fields = ParseHubFields($"{presenceName} presence");
        ExpectWord("on");
        var groupName = ExpectIdentifier(TokenKind.Identifier, "group name");
        Expect(TokenKind.LParen);
        var keyField = ExpectIdentifier(TokenKind.Identifier, "group key field");
        Expect(TokenKind.RParen);
        return new HubPresence(presenceName, fields, groupName, keyField);
    }

    private List<HubField> ParseHubFields(string what) {
        var fields = new List<HubField>();
        ParseCommaList($"hub {what}", () => {
            var fieldName = ExpectIdentifier(TokenKind.Identifier, "field name");
            Expect(TokenKind.Colon);
            var type = ParseTypeReference();
            if (Current.Kind == TokenKind.Optional || IsConstraint(Current.Kind) || IsPrefixedConstraint()) {
                throw Error($"Hub field '{fieldName}' does not support constraints; realtime fields are plain scalar, enum or value types.");
            }
            fields.Add(new HubField(fieldName, type));
        });
        return fields;
    }
}
