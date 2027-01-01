using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;
using Poly.Grammar;

using TokenKind = Poly.Extensions.Dsl.DslTokenKind;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.Extensions.Dsl;

// DomainResolver (TopLevel) — top-level declarations: visibility, enum/value/function/contract/bind and the top-level rejection.

public sealed partial class DomainResolver {
    // The post-colon visibility slot is a table over modifier tokens, not a hard-coded word:
    // a later `internal` modifier adds one row here and one grammar pattern under `visibility`.
    private static readonly (TokenKind Kind, Visibility Visibility)[] VisibilityModifiers = [
        (TokenKind.Public, Visibility.Public),
        (TokenKind.Internal, Visibility.Internal),
    ];

    /// <summary>The visibility a <c>visibility</c> row names.</summary>
    private Visibility VisibilityOf(MatchResult<DslToken, TokenKind> visibility) {
        foreach (var (kind, value) in VisibilityModifiers) {
            if (string.Equals(visibility.PatternName, DslGrammar.CanonicalText(kind), StringComparison.Ordinal))
                return value;
        }
        throw Error($"Unknown visibility '{visibility.PatternName}'.");
    }

    private static bool TryGetVisibilityModifier(DslToken token, out Visibility visibility) {
        foreach (var (kind, value) in VisibilityModifiers) {
            if (token.Kind == kind) {
                visibility = value;
                return true;
            }
        }
        visibility = Visibility.Private;
        return false;
    }

    private static bool IsVisibilityModifier(DslToken token) => TryGetVisibilityModifier(token, out _);

    private static bool IsInternalWord(DslToken token) =>
        token.Kind == TokenKind.Internal
        || (token.Kind == TokenKind.Identifier && token.TextEquals("internal"));

    private Visibility ParseOptionalVisibility() {
        if (TryGetVisibilityModifier(Current, out var visibility)) {
            Advance();
            return visibility;
        }
        return Visibility.Private;
    }

    private bool IsMarkedTopStart() =>
        Current.Kind == TokenKind.Identifier
        && PeekIs(TokenKind.Colon)
        && IsVisibilityModifier(Peek(2))
        && (Peek(3).Kind is TokenKind.Entity or TokenKind.Enum
            || (Peek(3).Kind == TokenKind.Identifier && Peek(3).TextEquals("value"))
            // A non-identifier, non-primitive token after the visibility can never begin a
            // valid declaration kind: let the marked-top row report it.
            || Peek(3).Kind is not (TokenKind.Identifier or TokenKind.Text or TokenKind.NumberType or TokenKind.BooleanType));

    /// <summary>
    /// <c>Name: public entity|value|enum</c>: the <c>marked-top</c> row matches the head and reports
    /// what it expected when it does not; this folds the match.
    /// </summary>
    private void FoldMarkedTop(List<DomainChange> changes) {
        var match = MatchOrThrow("marked-top");
        Consume(match);
        var visibility = VisibilityOf(match.Children[0]);
        var name = match.Captures["name"][0].Name();
        switch (match.PatternName) {
            case "entity":
                ParseEntityAfterKind(changes, name, visibility);
                break;
            case "value":
                FinishValueType(changes, name, visibility);
                break;
            case "enum":
                ParseEnumType(changes, name, visibility);
                break;
            default:
                throw Error($"Unknown marked top-level row '{match.PatternName}'.");
        }
    }

    /// <summary>A retired leading-<c>internal</c> member; same guidance as <see cref="LeadingPublicMemberError"/>.</summary>
    /// <remarks>Not inlined: keeps the internal guard's throw a distinct call site in optimized builds so an exception's stack attributes it to that guard, not the public one.</remarks>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private Exception LeadingInternalMemberError() => LeadingPublicMemberError();

    /// <summary>A retired leading-<c>public</c> member; properties take no visibility, actions do.</summary>
    private Exception LeadingPublicMemberError() {
        if (Peek(1).Kind == TokenKind.Identifier && Peek(2).Kind == TokenKind.Colon) {
            var at = Current;
            var word = IsInternalWord(Current) ? "internal" : "public";
            return GrammarError.Error(
                $"Leading '{word}' is not valid on a member declaration. Properties and navigations take no visibility; " +
                $"an action's visibility follows the colon, as in 'Pay: {word} action (…) {{ … }}'.",
                at.Line, at.Col);
        }
        return LeadingPublicError();
    }

    /// <summary>A retired leading-<c>public</c> declaration, positioned with the new noun-first spelling as a fix-it.</summary>
    private Exception LeadingPublicError() {
        var at = Current;
        var word = IsInternalWord(Current) ? "internal" : "public";
        return GrammarError.Error(
            $"Leading '{word}' is no longer supported. Write visibility after ':' before the kind: '{LeadingPublicSuggestion()}'.",
            at.Line, at.Col);
    }

    private string LeadingPublicSuggestion() {
        var keyword = IsInternalWord(Current) ? "internal" : "public";
        var second = Peek(1);
        if (second.Kind == TokenKind.Identifier && Peek(2).Kind == TokenKind.Colon) {
            var lineEnd = LineEndAfter(Peek(2).Start + Peek(2).Length);
            var rest = SourceText(Peek(2).Start + Peek(2).Length, lineEnd).Trim();
            var marked = rest.StartsWith("seed ", StringComparison.Ordinal) || rest.StartsWith("function ", StringComparison.Ordinal)
                ? rest
                : $"{keyword} {rest}";
            return $"{second.Span}: {marked}";
        }
        if (second.Kind == TokenKind.Identifier || second.Kind is TokenKind.Entity or TokenKind.Enum or TokenKind.Action) {
            var third = Peek(2);
            if (third.Kind == TokenKind.Identifier || third.Kind is TokenKind.Text or TokenKind.NumberType or TokenKind.BooleanType) {
                var rest = SameLineRemainder(third);
                var marker = second.Kind == TokenKind.Identifier && (second.TextEquals("seed") || second.TextEquals("function"))
                    ? second.Span
                    : $"{keyword} {second.Span}";
                return $"{third.Span}: {marker}{rest}";
            }
        }
        return $"Name: {keyword} entity {{ … }}";
    }

    /// <summary>A retired leading-<c>function</c> declaration, positioned with the noun-first spelling as a fix-it.</summary>
    private Exception FunctionDeclarationError() {
        var at = Current;
        return GrammarError.Error(
            $"Functions are declared noun-first, as '{FunctionSuggestion()}'.",
            at.Line, at.Col);
    }

    private string FunctionSuggestion() {
        const string fallback = "Add: function (a: Number, b: Number) -> Number = a + b";
        var name = Peek(1);
        if (name.Kind != TokenKind.Identifier)
            return fallback;
        var i = 2;
        if (Peek(i).Kind != TokenKind.LParen)
            return fallback;
        var depth = 0;
        var open = i;
        for (; i < 256; i++) {
            var t = Peek(i);
            if (t.Kind == TokenKind.EndOfFile)
                return fallback;
            if (t.Kind == TokenKind.LParen) depth++;
            else if (t.Kind == TokenKind.RParen && --depth == 0) break;
        }
        if (Peek(i).Kind != TokenKind.RParen)
            return fallback;
        var close = i;
        var parameters = SourceText(Peek(open).Start + Peek(open).Length, Peek(close).Start).Trim();
        i++;
        if (Peek(i).Kind != TokenKind.Colon)
            return $"{name.Span}: function ({parameters}) -> ReturnType = …";
        var returnStart = Peek(i).Start + Peek(i).Length;
        i++;
        var returnEnd = LineEndAfter(returnStart);
        var eqIndex = -1;
        for (var j = i; j < i + 64; j++) {
            var t = Peek(j);
            if (t.Kind == TokenKind.SingleEq) { eqIndex = j; returnEnd = t.Start; break; }
            if (t.Kind == TokenKind.EndOfFile || t.Line != Peek(i).Line) break;
        }
        var returnType = SourceText(returnStart, returnEnd).Trim();
        if (string.IsNullOrEmpty(returnType))
            return $"{name.Span}: function ({parameters}) -> ReturnType = …";
        if (eqIndex < 0)
            return $"{name.Span}: function ({parameters}) -> {returnType} = …";
        var eq = Peek(eqIndex);
        var body = SourceText(eq.Start, LineEndAfter(eq.Start)).Trim();
        return $"{name.Span}: function ({parameters}) -> {returnType} {body}";
    }

    private int LineEndAfter(int offset) {
        var text = Current.Source.Text.Span;
        var end = offset;
        while (end < text.Length && text[end] is not ('\n' or '\r'))
            end++;
        return end;
    }

    private string SameLineRemainder(DslToken token) {
        var lineEnd = LineEndAfter(token.Start + token.Length);
        return SourceText(token.Start + token.Length, lineEnd).TrimEnd();
    }

    private string SourceText(int start, int end) {
        var text = Current.Source.Text.Span;
        if (start < 0) start = 0;
        if (end > text.Length) end = text.Length;
        if (end <= start) return "";
        return text[start..end].ToString();
    }

    /// <summary>
    /// Fail-closed rejection for top-level shapes the grammar table does not
    /// model: unsupported keywords (e.g. 'actor') and the removed inheritance
    /// form ('Parent: Base entity'). Mirrors the diagnostics ParseEntity
    /// previously produced at the same position.
    /// </summary>
    private Exception TopLevelRejection() {
        if (PeekIs(TokenKind.Colon)) {
            var name = Shown(Current);
            var typeWord = Peek(2);
            if (IsVisibilityModifier(typeWord) && Peek(3).Kind == TokenKind.Identifier && Peek(3).TextEquals("function")) {
                return GrammarError.Error(
                    $"Functions take no visibility mark; remove '{Shown(typeWord)}' from function '{name}'.",
                    typeWord.Line, typeWord.Col);
            }
            if (typeWord.Kind == TokenKind.Identifier && typeWord.TextEquals("function")) {
                // The canonical function head is handled before the top-level rejection; a malformed
                // `Name: function` reaches here only when the colon head did not parse.
                return GrammarError.Error(
                    $"Functions are declared noun-first, as '{name}: function (x: Number) -> Number = x'.",
                    typeWord.Line, typeWord.Col);
            }
            if (typeWord.Kind == TokenKind.Identifier && _unsupportedKeywords.Contains(typeWord.Name())) {
                return GrammarError.Error(
                    $"'{Shown(typeWord)}' is not supported in Phase 1a (use 'entity' instead)",
                    typeWord.Line, typeWord.Col);
            }
            if (typeWord.Kind == TokenKind.Identifier
                && Peek(3).Kind == TokenKind.Entity) {
                return GrammarError.Error(
                    $"Entity inheritance ('{name}: {Shown(typeWord)} entity') is no longer supported. " +
                    $"Define '{Shown(typeWord)}' properties directly on '{name}'.",
                    typeWord.Line, typeWord.Col);
            }
        }
        return Error($"Expected 'entity', 'enum', 'value', 'contract', 'view', 'hub', 'port', 'seed', or 'function' definition, got '{Shown(Current)}'");
    }

    /// <summary>
    /// Top-level <c>Name: value|contract</c> — words stay identifiers so
    /// <c>action (value: Text)</c> does not collide with a reserved keyword.
    /// Removed <c>bind</c> and <c>event</c> declarations get a clear positioned error.
    /// </summary>
    private bool TryParseNamedTopLevel(List<DomainChange> changes) {
        if (Current.Kind != TokenKind.Identifier || !PeekIs(TokenKind.Colon))
            return false;
        var isPublic = IsVisibilityModifier(Peek(2));
        var kindIndex = isPublic ? 3 : 2;
        var kindTok = Peek(kindIndex);
        var afterKind = Peek(kindIndex + 1);
        if (kindTok.Kind == TokenKind.Identifier && kindTok.TextEquals("actor")) {
            if (isPublic)
                ActorSyntax.VisibilityNotAllowed(Peek(2), Current.Name());
            ParseActor(changes);
            return true;
        }
        if (afterKind.Kind == TokenKind.Entity
            || (afterKind.Kind == TokenKind.LBrace
                && !(kindTok.Kind == TokenKind.Identifier
                    && (kindTok.TextEquals("value") || kindTok.TextEquals("view") || kindTok.TextEquals("port") || kindTok.TextEquals("seed")))))
            return false; // typo like `X: entiy {` or removed `X: Base entity`
        if (kindTok.Kind is TokenKind.Text or TokenKind.NumberType or TokenKind.BooleanType) {
            if (isPublic) {
                ParseNamedConstrainedTypeWithVisibility(changes);
                return true;
            }
            ParseNamedConstrainedType(changes);
            return true;
        }
        if (kindTok.Kind != TokenKind.Identifier)
            return false;
        switch (kindTok.Name()) {
            case "value":
                if (isPublic) {
                    ParseNamedConstrainedTypeWithVisibility(changes, isValueType: true);
                    return true;
                }
                ParseValueType(changes);
                return true;
            case "contract":
                ParseContract(changes);
                return true;
            case "view":
                ParseView(changes);
                return true;
            case "hub":
                ParseHub(changes);
                return true;
            case "port":
                ParsePort(changes);
                return true;
            case "seed":
                ParseSeed(changes);
                return true;
            case "bind":
                throw GrammarError.Error(
                    "Top-level 'bind' declarations are removed. Cross-domain operations are direct calls: " +
                    "declare a direct relationship to the imported public keyed entity and invoke or read it " +
                    "(for example 'invoke run.Action(...)'), or accept an <Entity>Ref action parameter; " +
                    "subscriptions are declared by the consuming entity via " +
                    "'when <relationship> <Stage> [as peer] { ... }'.",
                    Current.Line, Current.Col);
            case "event":
                throw GrammarError.Error(
                    "Top-level 'event' declarations are removed. Producers never declare events; " +
                    "declare a subscription on the consuming entity via " +
                    "'when <relationship> <Stage> [as peer] { ... }'.",
                    Current.Line, Current.Col);
            default:
                if (_unsupportedKeywords.Contains(kindTok.Name()) || kindTok.TextEquals("enum")
                    || kindTok.TextEquals("entity") || kindTok.TextEquals("action")
                    || kindTok.TextEquals("stage") || kindTok.TextEquals("policy")
                    || kindTok.TextEquals("function"))
                    return false;
                if (isPublic)
                    ParseNamedConstrainedTypeWithVisibility(changes);
                else
                    ParseNamedConstrainedType(changes);
                return true;
        }
    }

    private void ParseNamedConstrainedTypeWithVisibility(List<DomainChange> changes, bool isValueType = false) {
        var name = Current.Name();
        Advance(); // name
        Expect(TokenKind.Colon);
        var visibility = ParseOptionalVisibility();
        if (isValueType) {
            ExpectWord("value");
            FinishValueType(changes, name, visibility);
            return;
        }
        ParseNamedConstrainedTypeAfterColon(changes, name, visibility);
    }

    /// <summary>
    /// <c>Name: Type [facets]</c> — a top-level named constrained scalar type.
    /// </summary>
    private void ParseNamedConstrainedType(List<DomainChange> changes, Visibility visibility = Visibility.Private) {
        // Callers tested `Identifier Colon` (or `public Identifier Colon`) before entering.
        var name = Current.Name();
        Advance(); // name
        Advance(); // ':'
        ParseNamedConstrainedTypeAfterColon(changes, name, visibility);
    }

    private void ParseNamedConstrainedTypeAfterColon(
        List<DomainChange> changes, string name, Visibility visibility) {
        var baseType = ParseTypeReference();
        var baseHint = TypeHint(baseType);
        _namedTypeBaseNames[name] = baseHint;
        var constraints = new List<Constraint>();
        while (IsConstraint(Current.Kind) || IsPrefixedConstraint()) {
            var constraint = ParseConstraint(baseHint);
            if (constraint is not null)
                constraints.Add(constraint);
        }
        RejectRetiredRequiredWord();
        changes.Add(new AddNamedConstrainedTypeChange(name, baseType, constraints, visibility));
    }

    /// <summary>
    /// Parses a top-level enum type declaration: <c>Name: enum { Member1, Member2 }</c> or
    /// <c>Name: public enum { Member1, Member2 }</c>. The marked form's grammar row already
    /// consumed its head and passes <paramref name="declaredName"/>.
    /// </summary>
    private void ParseEnumType(List<DomainChange> changes, string? declaredName = null, Visibility visibility = Visibility.Private) {
        string name;
        if (declaredName is null) {
            name = ExpectIdentifier(TokenKind.Identifier, "enum type name");
            Expect(TokenKind.Colon);
            Expect(TokenKind.Enum);
        }
        else {
            name = declaredName;
        }
        var typeFacets = new List<Facet>();
        var typeTermKeywords = new HashSet<string>(StringComparer.Ordinal);
        while (TryParseRegisteredAnnotation(FacetTargets.DomainType, out var headerFacet)) {
            ValidateTermFacet(headerFacet, typeTermKeywords, $"enum '{name}'", allowTerm: false);
            typeFacets.Add(headerFacet);
        }

        Expect(TokenKind.LBrace);

        var members = new List<string>();
        var memberFacets = new Dictionary<string, IReadOnlyList<Facet>>(StringComparer.Ordinal);
        while (Current.Kind == TokenKind.Identifier) {
            var member = Current.Name();
            members.Add(member);
            Advance();

            // Per-member term metadata: `Red iri("...") term("red")`.
            var facets = new List<Facet>();
            var memberTermKeywords = new HashSet<string>(StringComparer.Ordinal);
            while (Current.Kind == TokenKind.Identifier && PeekIs(TokenKind.LParen)) {
                var keyword = Current.Name();
                if (!TryParseRegisteredAnnotation(FacetTargets.EnumMember, out var facet)) {
                    throw Error(
                        $"Unknown or unregistered annotation '{keyword}' on enum member '{member}'. " +
                        "Enum members accept only iri, term, label, or description.");
                }
                if (facet is not Annotation annotation || !TermFacets.IsTermKeyword(annotation.Name)) {
                    throw Error(
                        $"Only term annotations (iri, term, label, description) are allowed " +
                        $"on enum member '{member}'.");
                }
                ValidateTermFacet(facet, memberTermKeywords, $"enum member '{member}'", allowTerm: true);
                facets.Add(facet);
            }
            if (facets.Count > 0)
                memberFacets[member] = facets;

            if (Current.Kind == TokenKind.Comma)
                Advance();
        }

        // Enum members must be identifiers — a member named after a DSL keyword
        // (e.g. `Number`, `Text`, `Create`, `In`, `Stage`, `Entry`) lexes as that
        // keyword token and would otherwise fail cryptically on the RBrace expect
        // below. A letter-led token here that is not a valid member terminator is
        // necessarily a reserved word (symbols like `,`/`:` fall through to the
        // normal RBrace error; EndOfFile has no text).
        if (Current.Kind is not (TokenKind.RBrace or TokenKind.Comma or TokenKind.EndOfFile)
#pragma warning disable POLYTOK002 // reviewed unchecked-kind read (G-13c)
            && DslTokenText.Word(Current) is { Length: > 0 } word
#pragma warning restore POLYTOK002
            && char.IsLetter(word[0])) {
            throw Error(
                $"Enum member '{word}' is a reserved keyword and cannot be used as an enum member. " +
                "Rename it (e.g. 'Number' → 'Numeric').");
        }

        Expect(TokenKind.RBrace);

        changes.Add(new AddEnumTypeChange(
            name,
            members,
            memberFacets.Count > 0 ? memberFacets : null,
            typeFacets.Count > 0 ? typeFacets : null) {
            Visibility = visibility,
        });
    }

    /// <summary>
    /// <c>Name: value { Prop: Type … }</c>.
    /// </summary>
    private void ParseValueType(List<DomainChange> changes) {
        var name = ExpectIdentifier(TokenKind.Identifier, "value type name");
        Expect(TokenKind.Colon);
        ExpectWord("value");
        FinishValueType(changes, name, Visibility.Private);
    }

    /// <summary>
    /// A retired leading-<c>function</c> declaration starts with the word and is not the
    /// legacy <c>function: entity</c> name form.
    /// </summary>
    private bool IsRetiredFunctionDeclarationStart() =>
        Current.Kind == TokenKind.Identifier
        && Current.TextEquals("function")
        && !PeekIs(TokenKind.Colon);

    /// <summary>True at the canonical <c>Name: function</c> declaration head.</summary>
    private bool IsFunctionDeclarationStart() =>
        Current.Kind == TokenKind.Identifier
        && PeekIs(TokenKind.Colon)
        && Peek(2).Kind == TokenKind.Identifier
        && Peek(2).TextEquals("function");

    /// <summary>
    /// <c>Name: function (p: T, …) -> T = expr</c> — one expression body. Parameter names
    /// bind inside the body as <see cref="ParameterAccess"/>, so parse → print →
    /// parse stays lossless beyond the text.
    /// </summary>
    private void ParseFunction(List<DomainChange> changes) {
        var name = ExpectIdentifier(TokenKind.Identifier, "function name");
        Expect(TokenKind.Colon);
        ExpectWord("function");

        var parameters = new List<Property>();
        ParseCommaList($"function '{name}' parameter list", () => {
            var parameterName = ExpectIdentifier(TokenKind.Identifier, "parameter name");
            Expect(TokenKind.Colon);
            var parameterType = ParseTypeReference();
            parameters.Add(new Property(parameterName, parameterType, []));
        });
        if (Current.Kind != TokenKind.Arrow)
            throw Error($"Expected '->' after function '{name}' parameter list, got '{Shown(Current)}'");
        Advance();
        var returnType = ParseTypeReference();
        if (Current.Kind != TokenKind.SingleEq)
            throw Error($"Expected '=' after function '{name}' return type, got '{Shown(Current)}'");
        Advance();

        var parameterNames = parameters.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var body = new ParameterBinder(parameterNames).Route(ParseExpression());
        changes.Add(new AddFunctionChange(name, parameters, returnType, body));
    }

    /// <summary>Rewrites body identifiers that name a declared parameter to parameter access.</summary>
    private sealed class ParameterBinder(ISet<string> parameterNames) : DomainExpressionRewriteBase {
        protected override DomainExpression PropertyAccess(PropertyAccess e) =>
            parameterNames.Contains(e.Name) ? DomainExpression.Parameter(e.Name) : e;
    }

    private void FinishValueType(List<DomainChange> changes, string name, Visibility visibility) {
        var properties = ParseValueTypeProperties();
        changes.Add(new AddValueTypeChange(name, properties, visibility));
    }

    private IReadOnlyList<Property> ParseValueTypeProperties() {
        Expect(TokenKind.LBrace);
        var properties = new List<Property>();
        while (Current.Kind != TokenKind.RBrace && Current.Kind != TokenKind.EndOfFile) {
            var propName = ExpectPropertyName();
            Expect(TokenKind.Colon);
            string typeName;
            DomainTypeReference typeRef;
            if (IsPrimitiveType(Current.Kind)) {
                typeName = Current.Name();
                Advance();
                typeRef = new DomainTypeReference(typeName);
            }
            else {
                typeName = ExpectIdentifier(TokenKind.Identifier, "type name");
                typeRef = Current.Kind == TokenKind.Dot
                    ? ParsePropertyReferenceTail(typeName)
                    : new DomainTypeReference(typeName);
            }
            var constraints = new List<Constraint>();
            while (IsConstraint(Current.Kind)) {
                if (Current.Kind == TokenKind.Optional) {
                    throw Error(
                        "'optional' applies to entity properties; " +
                        "value-type members are contract payload fields and are always required.");
                }
                var c = ParseConstraint(typeName);
                if (c is not null)
                    constraints.Add(c);
            }
            RejectRetiredRequiredWord();
            properties.Add(new Property(propName, typeRef, constraints));
        }
        Expect(TokenKind.RBrace);
        return properties;
    }

    /// <summary>
    /// <c>Name: contract external|internal source version { Endpoint: inbound|outbound operation|event Type }</c>
    /// </summary>
    private void ParseContract(List<DomainChange> changes) {
        var nameToken = Current;
        var name = ExpectIdentifier(TokenKind.Identifier, "contract name");
        if (_seededContracts.TryGetValue(name, out var seededBy))
            throw GrammarError.Error(
                $"Contract '{name}' is contributed by `uses {seededBy}`. A hand-written contract block beside the seeded surface is a duplicate.",
                nameToken.Line, nameToken.Col);
        if (!_authoredContracts.Add(name))
            throw GrammarError.Error(
                $"Contract '{name}' is already declared. One contract block per name.",
                nameToken.Line, nameToken.Col);
        Expect(TokenKind.Colon);
        ExpectWord("contract");

        ContractSourceKind sourceKind;
        if (Current.Kind == TokenKind.Identifier && Current.TextEquals("external")) {
            Advance();
            sourceKind = ContractSourceKind.ExternalProvider;
        }
        else if (Current.Kind == TokenKind.Internal
            || (Current.Kind == TokenKind.Identifier && Current.TextEquals("internal"))) {
            Advance();
            sourceKind = ContractSourceKind.InternalDomain;
        }
        else {
            throw Error($"Expected 'external' or 'internal' after contract '{name}'");
        }

        string sourceId;
        if (Current.Kind == TokenKind.StringLiteral) {
            sourceId = Current.Unescape();
            Advance();
        }
        else {
            sourceId = ExpectIdentifier(TokenKind.Identifier, "contract source");
        }

        string version;
        if (Current.Kind == TokenKind.StringLiteral) {
            version = Current.Unescape();
            Advance();
        }
        else {
            version = ExpectIdentifier(TokenKind.Identifier, "contract version");
        }

        changes.Add(new AddImportedContractChange(name, sourceKind, sourceId, version));
        Expect(TokenKind.LBrace);

        while (Current.Kind != TokenKind.RBrace && Current.Kind != TokenKind.EndOfFile) {
            if (Current.Kind == TokenKind.Identifier
                && PeekIs(TokenKind.Colon)
                && Peek(2).Kind == TokenKind.Identifier
                && Peek(2).TextEquals("value")) {
                var vtName = ExpectIdentifier(TokenKind.Identifier, "value type name");
                Expect(TokenKind.Colon);
                ExpectWord("value");
                var properties = ParseValueTypeProperties();
                changes.Add(new AddContractValueTypeChange(name, new ValueType(vtName, properties, [])));
                continue;
            }

            var endpointName = ExpectIdentifier(TokenKind.Identifier, "endpoint name");
            Expect(TokenKind.Colon);

            ContractEndpointDirection direction;
            if (Current.Kind == TokenKind.Identifier && Current.TextEquals("inbound")) {
                Advance();
                direction = ContractEndpointDirection.Inbound;
            }
            else if (Current.Kind == TokenKind.Identifier && Current.TextEquals("outbound")) {
                Advance();
                direction = ContractEndpointDirection.Outbound;
            }
            else {
                throw Error($"Expected 'inbound' or 'outbound' on endpoint '{endpointName}'");
            }

            if (Current.Kind == TokenKind.Identifier && Current.TextEquals("event")) {
                throw GrammarError.Error(
                    $"Contract endpoint '{endpointName}' is 'event': event contract endpoints are removed. " +
                    "Contract blocks accept only 'inbound operation' or 'outbound operation'; " +
                    "declare subscriptions on the consuming entity via " +
                    "'when <relationship> <Stage> [as peer] { ... }'.",
                    Current.Line, Current.Col);
            }
            if (Current.Kind != TokenKind.Identifier || !Current.TextEquals("operation")) {
                throw Error($"Expected 'operation' on endpoint '{endpointName}'");
            }
            Advance();
            var kind = ContractEndpointKind.Operation;

            string payloadType;
            if (IsPrimitiveType(Current.Kind)) {
                payloadType = Current.Name();
                Advance();
            }
            else {
                payloadType = ExpectIdentifier(TokenKind.Identifier, "payload type");
            }

            changes.Add(new AddContractEndpointChange(name,
                new ContractEndpoint(endpointName, kind, direction, new DomainTypeReference(payloadType))));
        }

        Expect(TokenKind.RBrace);
    }

    private void ExpectWord(string word) {
        if (Current.Kind != TokenKind.Identifier
            || !Current.TextEquals(word))
            throw Error($"Expected '{word}', got '{Shown(Current)}'");
        Advance();
    }
}