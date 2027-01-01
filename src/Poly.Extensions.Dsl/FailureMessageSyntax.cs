using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.Grammar;

using TokenKind = Poly.Extensions.Dsl.DslTokenKind;

namespace Poly.Extensions.Dsl;

// DomainResolver (FailureMessages) — the `or` message tail on guards, policies and failure mappings, and
// `Name: messages { … }` catalogs (#1982).

public sealed partial class DomainResolver {
    // Catalog names declared anywhere in the document, indexed before any body is parsed so a guard's
    // `or Messages…` tail is recognized whatever the declaration order.
    private HashSet<string>? _messageCatalogNames;

    // Catalogs parsed so far, by name; the document-end argument pass reads them.
    private readonly Dictionary<string, MessageCatalog> _messageCatalogs = new(StringComparer.Ordinal);

    private void IndexMessageCatalogName(string name) =>
        (_messageCatalogNames ??= new HashSet<string>(StringComparer.Ordinal)).Add(name);

    private bool IsMessageCatalogName(DslToken token) =>
        token.Kind == TokenKind.Identifier && _messageCatalogNames?.Contains(token.Name()) == true;

    /// <summary>
    /// True when the token after an <c>or</c> starts a failure-message tail rather than a boolean operand:
    /// a string literal, or the name of a declared message catalog.
    /// </summary>
    private bool IsMessageTailOperand(DslToken next) =>
        next.Kind == TokenKind.StringLiteral || IsMessageCatalogName(next);

    /// <summary>True at <c>or "…"</c> or <c>or Catalog…</c>, <paramref name="offset"/> tokens ahead.</summary>
    private bool IsMessageTailStartAt(int offset) =>
        Peek(offset).Kind == TokenKind.Or && IsMessageTailOperand(Peek(offset + 1));

    /// <summary>
    /// Parses a guard expression that may end in a message tail. The expression parser stops before the
    /// final top-level <c>or</c> whose right side is a string or a catalog path, so <c>a or b or "msg"</c> is
    /// the condition <c>a or b</c> and the message <c>"msg"</c>.
    /// </summary>
    private DomainExpression ParseGuardExpression() =>
        DslExpressionFragment.RejectUnresolvedDuration(
            (_guardExpressions ??= _expressions.StoppingBeforeOr(IsMessageTailOperand)).ParseExpression());

    // Made on the first guard and reused, so a document parse allocates one more parser, not one per guard.
    private DslExpressionParser? _guardExpressions;

    /// <summary>
    /// Parses an optional <c>or "template"</c>, <c>or Catalog</c> or <c>or Catalog.key.path</c> tail. Returns
    /// null when the cursor is not at one.
    /// </summary>
    private FailureMessage? TryParseMessageTail() {
        if (!IsMessageTailStartAt(0))
            return null;
        var orToken = Current;
        Advance(); // 'or'
        FailureMessage message;
        if (Current.Kind == TokenKind.StringLiteral) {
            message = new FailureMessage(ParseMessageTemplate()) {
                Location = DslExpressionParser.LocationOf(orToken),
            };
        }
        else {
            var catalog = Current.Name();
            Advance();
            string? key = null;
            if (Current.Kind == TokenKind.Dot) {
                var segments = new List<string>();
                while (Current.Kind == TokenKind.Dot) {
                    Advance();
                    segments.Add(ExpectMessageKeySegment());
                }
                key = string.Join('.', segments);
            }
            message = new FailureMessage(null, catalog, key) {
                Location = DslExpressionParser.LocationOf(orToken),
            };
        }
        if (Current.Kind == TokenKind.Or)
            throw Error("A failure message must be the last 'or' operand of a guard: write 'require Name: a or b or \"message\"'.");
        return message;
    }

    /// <summary>A tail after a policy list belongs to one policy, so a list of more than one is refused.</summary>
    private FailureMessage? TryParsePolicyListMessageTail(int policyCount, DslToken requireToken) {
        var message = TryParseMessageTail();
        if (message is not null && policyCount > 1)
            throw GrammarError.Error(
                "A failure message belongs to one policy: write one 'require Policy or \"message\"' per policy.",
                requireToken.Line, requireToken.Col);
        return message;
    }

    /// <summary>An unnamed guard's code is kind-level, so it cannot key a catalog entry.</summary>
    private static void RefuseCodeKeyedMessageOnUnnamedGuard(PendingRequire pr) {
        if (pr.Message is { Catalog: not null, Key: null })
            throw GrammarError.Error(
                "A catalog message keyed by the failure code needs a named guard: write 'require Name: … or Catalog', or give a key.",
                pr.At.Line, pr.At.Col);
    }

    /// <summary>Parses the current string literal as a message template, positioning a malformed one.</summary>
    private MessageTemplate ParseMessageTemplate() {
        var token = Current;
        MessageTemplate template;
        try {
            template = MessageTemplate.Parse(token.Unescape());
        }
        catch (MessageTemplateException ex) {
            // +1 skips the opening quote; escapes before the offset may shift it slightly.
            throw GrammarError.Error(ex.Message, token.Line, token.Col + 1 + ex.Offset);
        }
        Advance();
        return template;
    }

    private string ExpectMessageKeySegment() {
        if (Current.Kind is TokenKind.EndOfFile or TokenKind.Number or TokenKind.StringLiteral
            || Current.Span.IsEmpty || !(char.IsLetter(Current.Span[0]) || Current.Span[0] == '_'))
            throw Error($"Expected a message key segment, got '{Shown(Current)}'");
        foreach (var character in Current.Span[1..]) {
            if (!char.IsLetterOrDigit(character) && character != '_')
                throw Error($"Message key segment '{Current.Span}' is not a valid identifier.");
        }
        var segment = Current.Span.ToString();
        Advance();
        return segment;
    }

    /// <summary>
    /// <c>Name: messages { locale "en"  key.path: "template"  title Kind: "title"  culture "fr" { … } }</c>.
    /// Entry keys are dotted paths (a failure code is one). A key may appear once per culture.
    /// </summary>
    private void ParseMessageCatalog(List<DomainChange> changes) {
        var nameToken = Current;
        var name = ExpectIdentifier(TokenKind.Identifier, "message catalog name");
        Expect(TokenKind.Colon);
        Advance(); // 'messages'
        if (_messageCatalogs.ContainsKey(name))
            throw GrammarError.Error($"Message catalog '{name}' is declared more than once.", nameToken.Line, nameToken.Col);
        Expect(TokenKind.LBrace);
        string? locale = null;
        var entries = new List<MessageCatalogEntry>();
        var cultures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (Current.Kind != TokenKind.RBrace && Current.Kind != TokenKind.EndOfFile) {
            if (Current.Kind == TokenKind.Identifier && Current.TextEquals("locale") && Peek(1).Kind == TokenKind.StringLiteral) {
                if (locale is not null)
                    throw Error($"Message catalog '{name}' declares more than one locale.");
                Advance();
                locale = ExpectCultureName();
                continue;
            }
            if (Current.Kind == TokenKind.Identifier && Current.TextEquals("culture") && Peek(1).Kind == TokenKind.StringLiteral) {
                Advance();
                var cultureToken = Current;
                var culture = ExpectCultureName();
                if (!cultures.Add(culture))
                    throw GrammarError.Error($"Message catalog '{name}' declares culture \"{culture}\" more than once.",
                        cultureToken.Line, cultureToken.Col);
                Expect(TokenKind.LBrace);
                while (Current.Kind != TokenKind.RBrace && Current.Kind != TokenKind.EndOfFile)
                    entries.Add(ParseMessageCatalogEntry(culture));
                Expect(TokenKind.RBrace);
                continue;
            }
            entries.Add(ParseMessageCatalogEntry(culture: null));
        }
        Expect(TokenKind.RBrace);
        if (locale is null)
            throw GrammarError.Error($"Message catalog '{name}' must declare its default culture: locale \"en\".",
                nameToken.Line, nameToken.Col);
        if (cultures.Contains(locale))
            throw GrammarError.Error(
                $"Message catalog '{name}' has a culture block for its own locale \"{locale}\"; write those entries at the top level.",
                nameToken.Line, nameToken.Col);
        var catalog = new MessageCatalog(name, locale, entries) { Location = DslExpressionParser.LocationOf(nameToken) };
        _messageCatalogs[name] = catalog;
        changes.Add(new AddMessageCatalogChange(catalog));
    }

    private string ExpectCultureName() {
        if (Current.Kind != TokenKind.StringLiteral)
            throw Error($"Expected a quoted culture name such as \"en\" or \"fr-CA\", got '{Shown(Current)}'");
        var culture = Current.Unescape();
        if (!IsCultureName(culture))
            throw Error($"\"{culture}\" is not a culture name such as \"en\" or \"fr-CA\".");
        Advance();
        return CanonicalCultureName(culture);
    }

    /// <summary>The canonical casing of a culture tag (<c>fr-ca</c> → <c>fr-CA</c>, <c>zh-hans</c> → <c>zh-Hans</c>),
    /// the form a request culture's name takes, so catalog lookups compare ordinally.</summary>
    private static string CanonicalCultureName(string culture) {
        var subtags = culture.Split('-');
        subtags[0] = subtags[0].ToLowerInvariant();
        for (var i = 1; i < subtags.Length; i++)
            subtags[i] = subtags[i].Length switch {
                2 when subtags[i].All(char.IsAsciiLetter) => subtags[i].ToUpperInvariant(),
                4 when subtags[i].All(char.IsAsciiLetter) => char.ToUpperInvariant(subtags[i][0]) + subtags[i][1..].ToLowerInvariant(),
                _ => subtags[i].ToLowerInvariant(),
            };
        return string.Join('-', subtags);
    }

    // A BCP 47-shaped tag: alphanumeric subtags of 1-8 characters joined by '-', the first alphabetic.
    private static bool IsCultureName(string culture) {
        if (culture.Length == 0)
            return false;
        var subtags = culture.Split('-');
        if (!subtags[0].All(char.IsAsciiLetter))
            return false;
        foreach (var subtag in subtags)
            if (subtag.Length is 0 or > 8 || !subtag.All(char.IsAsciiLetterOrDigit))
                return false;
        return true;
    }

    private MessageCatalogEntry ParseMessageCatalogEntry(string? culture) {
        var keyToken = Current;
        var title = false;
        if (Current.Kind == TokenKind.Identifier && Current.TextEquals("title") && Peek(1).Kind == TokenKind.Identifier
            && Peek(2).Kind == TokenKind.Colon) {
            title = true;
            Advance();
        }
        var segments = new List<string> { ExpectMessageKeySegment() };
        while (Current.Kind == TokenKind.Dot) {
            Advance();
            segments.Add(ExpectMessageKeySegment());
        }
        if (title && segments.Count != 1)
            throw GrammarError.Error("A catalog title names one failure kind: title Forbidden: \"…\".", keyToken.Line, keyToken.Col);
        Expect(TokenKind.Colon);
        if (Current.Kind != TokenKind.StringLiteral)
            throw Error($"Expected a quoted message template after '{string.Join('.', segments)}:', got '{Shown(Current)}'");
        return new MessageCatalogEntry(culture, string.Join('.', segments), ParseMessageTemplate(), title) {
            Location = DslExpressionParser.LocationOf(keyToken),
        };
    }

    /// <summary>
    /// Document-end pass: gives every policy with a message tail its captured arguments, one path expression
    /// per distinct placeholder of every template that can render it: the inline template, or the catalog's
    /// entries for its key in every culture. A code-keyed tail (<c>or Messages</c>) reads the entries whose
    /// key can be its failure code (<see cref="FailureMessageKeys"/>). Analysis binds each argument in the
    /// guard's scope.
    /// </summary>
    private void BindFailureMessageArguments(List<DomainChange> changes) {
        for (var i = 0; i < changes.Count; i++) {
            switch (changes[i]) {
                case AddPolicyToActionChange { Policy.Message: { } message } change:
                    changes[i] = change with {
                        Policy = change.Policy with {
                            Message = WithArguments(message, change.EntityName, change.ActionName, GuardIdOf(change.Policy)),
                        },
                    };
                    break;
                case AddPolicyToStageChange { Policy.Message: { } message } change:
                    changes[i] = change with {
                        Policy = change.Policy with {
                            Message = WithArguments(message, change.EntityName, null, GuardIdOf(change.Policy)),
                        },
                    };
                    break;
                case AddPolicyToEntityChange { Policy.Message: { } message } change:
                    changes[i] = change with {
                        Policy = change.Policy with {
                            Message = WithArguments(message, change.EntityName, null, change.Policy.Name),
                        },
                    };
                    break;
            }
        }
    }

    private static string GuardIdOf(Policy policy) =>
        PolicyNegation.TryGetNegated(policy.Name, out var realName) ? realName : policy.Name;

    private FailureMessage WithArguments(FailureMessage message, string entity, string? action, string id) {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        if (message.Template is { } template)
            names.UnionWith(template.PlaceholderPaths);
        else if (message.Catalog is { } catalogName && _messageCatalogs.TryGetValue(catalogName, out var catalog)) {
            foreach (var entry in catalog.Entries) {
                if (entry.Title)
                    continue;
                var matches = message.Key is { } key
                    ? string.Equals(entry.Key, key, StringComparison.Ordinal)
                    : FailureMessageKeys.CouldBeCode(entry.Key, _domainName, entity, action, id);
                if (matches)
                    names.UnionWith(entry.Template.PlaceholderPaths);
            }
        }
        if (names.Count == 0)
            return message;
        var arguments = new List<FailureMessageArgument>(names.Count);
        foreach (var name in names) {
            var value = DslExpressionFragment.ParseExpressionFragment(name);
            if (message.Location is { } location)
                value = value with { Location = location };
            arguments.Add(new FailureMessageArgument(name, value));
        }
        return message with { Arguments = arguments };
    }
}
