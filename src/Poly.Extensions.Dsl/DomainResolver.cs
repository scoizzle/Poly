using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Bootstrap;
using Poly.Grammar;

using TokenKind = Poly.Extensions.Dsl.DslTokenKind;

namespace Poly.Extensions.Dsl;

/// <summary>The resolver's domain changes, or the positioned grammar error that stopped it.</summary>
public union ResolveChangesResult(DomainChanges, ParseFailure);

/// <summary>A resolved document's change list.</summary>
public sealed record DomainChanges(List<DomainChange> Items);

/// <summary>
/// Applies the loaded session's meaning to a parsed <see cref="DslSyntaxTree"/>.
/// Structure/annotations: Matcher over <see cref="DslGrammar"/>.
/// Expressions: <see cref="DslExpressionParser"/> (product shapes + session concept folds).
/// Cursor mechanics (Current/Advance/Expect/MatchRule/Consume/Error) come from
/// <see cref="DslCursor"/> — the reader owns the committed position.
/// </summary>
public sealed partial class DomainResolver : DslCursor {
    private readonly DslExpressionParser _expressions;
    private int _entityIndex;
    private int _guardSequence;
    private bool _primitivesAdded;

    // Accumulated changes for the current entity
    private string _currentEntityName = "";
    private readonly Dictionary<string, DomainExpression> _entityPolicies = new(StringComparer.Ordinal);

    // Pending requires that must be resolved after the full entity body is parsed
    private readonly List<PendingRequire> _pendingRequires = new();
    private readonly List<PendingStageRequire> _pendingStageRequires = new();

    // Pending navigation properties (N1 form) resolved after all entities are known
    private readonly List<PendingNav> _pendingNavs = new();

    // The document's declared type names, known before any body is parsed (IndexDeclaredTypeNames), so
    // whether `Name: Type` is a property or a navigation never depends on declaration order.
    private readonly HashSet<string> _entityNames = new(StringComparer.Ordinal);
    private HashSet<string>? _actorNames;
    private string _domainName = "";
    private readonly HashSet<string> _enumTypeNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _valueTypeNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _namedTypeNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _namedTypeBaseNames = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Entity, string Property), string> _entityPropertyTypeHints = new();
    private bool _hasPropertyReferences;
    // Imported public entity names are navigation targets for cross-domain direct relationships,
    // not value/property types: a stored reference is the exported <Entity>Ref or the key scalar.
    private readonly HashSet<string> _importedEntityNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _primitiveTypeNames = new(StringComparer.Ordinal);

    private readonly Dictionary<string, HashSet<string>> _entityStageNames = new(StringComparer.Ordinal);

    // Q1′′′.5 / Q1'''''.2: Prevents recursive `Rel where ...` parsing inside a where body.
    // (Flag lives on DslParseCursorBase as _inWhereBody.)

    // Explicit parse inputs / annotation support
    private readonly AnnotationRegistry? _annotations;
    private readonly DomainSession _session;
    private readonly DslSyntaxTree _tree;

    // Contract names seeded from a `uses` id, and names a body block already declared.
    private readonly Dictionary<string, string> _seededContracts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _authoredContracts = new(StringComparer.Ordinal);

    private readonly record struct PendingRequire(
        string ActionName,
        string? StageName,
        string PolicyName,
        bool Negated,
        DslToken At,
        DomainExpression? InlineExpression = null,
        List<Property>? Parameters = null,
        bool HasAuthoredName = false,
        string? QualifiedEntity = null,
        FailureMessage? Message = null);

    private readonly record struct PendingStageRequire(
        string StageName,
        string PolicyName,
        bool Negated,
        DslToken At,
        string? QualifiedEntity = null,
        FailureMessage? Message = null);

    private readonly record struct PendingNav(
        string SourceEntityName,
        string PropertyName,
        string TargetTypeName,
        RelationshipCardinality Cardinality,
        bool SourceOwnsTarget,
        DslToken At,
        bool IsOptional = false);

    public DomainResolver(DslSyntaxTree tree, DomainSession session)
        : base(TokenReaderFor(tree), reader => new Matcher<DslToken, DslTokenKind>(DslGrammar.For(session.Annotations, session.ExpressionForms), reader)) {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(session);
        _tree = tree;
        _session = session;
        _annotations = session.Annotations;
        _expressions = new DslExpressionParser(this, session.ExpressionForms, DslExpressionForms.FoldsFor(session.ExpressionForms));
    }

    private static ListTokenReader<DslToken, DslTokenKind> TokenReaderFor(DslSyntaxTree tree) {
        ArgumentNullException.ThrowIfNull(tree);
        return new(tree.Tokens, kind => kind == DslTokenKind.EndOfFile);
    }

    private DomainExpression ParseExpression() =>
        DslExpressionFragment.RejectUnresolvedDuration(_expressions.ParseExpression());

    /// <summary>
    /// Resolves the document and returns a list of <see cref="DomainChange"/>
    /// that, when applied via evolution, produces the declared domain.
    /// </summary>
    public List<DomainChange> Resolve() =>
        // The single resolve point, so every facade that reaches the resolver (PolyDslParser,
        // DomainCompilation, PolyCompiler) parses statements on the shared large stack.
        DslLimits.RunOnParseStack(ResolveOnParseStack);

    /// <summary>
    /// The failure-returning form of <see cref="Resolve"/>: the same positioned grammar error a malformed or
    /// unsupported document raises, so a host branches on the result instead of catching it.
    /// </summary>
    public ResolveChangesResult TryResolve() {
        try {
            return new DomainChanges(Resolve());
        }
        // LOCAL: the resolver's grammar errors unwind to this entry point, which turns them into the
        // failure case; they never cross this public API.
        catch (FormatException ex) {
            return new ParseFailure(ex);
        }
    }

    private List<DomainChange> ResolveOnParseStack() {
        var changes = new List<DomainChange>();

        // ── Domain header ─────────────────────────────────────
        Expect(TokenKind.Domain);
        var domainName = ExpectIdentifier(TokenKind.Identifier, "domain name");
        _domainName = domainName;
        changes.Add(new SetDomainNameChange(domainName));

        // The reader owns the header shape (including an optional same-line pin); the cursor
        // only has to move past the tokens it consumed, so the two cannot disagree.
        for (var headerIndex = 2; headerIndex < _tree.HeaderEnd; headerIndex++)
            Advance();

        for (var useIndex = 0; useIndex < _tree.Uses.Count; useIndex++) {
            var extensionId = _tree.Uses[useIndex];
            var pin = useIndex < _tree.UsesVersions.Count ? _tree.UsesVersions[useIndex] : null;
            changes.Add(new AddDomainLibraryChange(extensionId));

            var contribution = _session.FindContractContribution(extensionId);
            if (contribution is not null) {
                _seededContracts[contribution.Surface.Name] = extensionId;
                changes.AddRange(contribution.ToChanges(pin));
            }
            else if (pin is not null) {
                throw ErrorAtUse(extensionId,
                    $"Extension '{extensionId}' pins surface version '{pin}' but contributed no contract.");
            }
        }

        // Every document carries the canonical built-in primitives, plus whichever primitives
        // the loaded libraries seed — an entity-free document included (#478).
        EnsurePrimitivesOnce(changes);

        IndexDeclaredTypeNames(changes);
        IndexDeclaredPropertyTypeHints();

        // ── Enum type definitions + entity definitions ─────────
        // Dispatch is matcher-driven over the "top" rule; unmodeled shapes get
        // the same targeted diagnostics ParseEntity would produce.
        while (Current.Kind == TokenKind.Identifier || Current.Kind == TokenKind.Public || Current.Kind == TokenKind.Internal) {
            if (Current.Kind == TokenKind.Public
                || (IsInternalWord(Current) && !PeekIs(TokenKind.Colon))) {
                if (Peek(1).Kind == TokenKind.Identifier && Peek(1).TextEquals("actor"))
                    ActorSyntax.VisibilityNotAllowed(Current,
                        Peek(2).Kind == TokenKind.Identifier ? Peek(2).Name() : "");
                throw LeadingPublicError();
            }
            if (Current.Kind == TokenKind.Identifier && Current.TextEquals("seed")
                && Peek(1).Kind == TokenKind.Identifier && Peek(2).Kind == TokenKind.LBrace) {
                ParseSeedKeywordForm(changes);
                continue;
            }
            if (IsRetiredFunctionDeclarationStart())
                throw FunctionDeclarationError();
            if (IsFunctionDeclarationStart()) {
                ParseFunction(changes);
                continue;
            }
            if (IsMarkedTopStart()) {
                FoldMarkedTop(changes);
                continue;
            }
            switch (MatchRule("top")?.PatternName) {
                case "enum":
                    ParseEnumType(changes);
                    break;
                case "entity":
                    ParseEntity(changes);
                    break;
                default:
                    if (TryParseNamedTopLevel(changes))
                        break;
                    throw TopLevelRejection();
            }
        }

        // ── Resolve N1 navigation properties ───────────────────
        ResolvePendingNavs(changes);
        BindFailureMessageArguments(changes);

        if (Current.Kind == TokenKind.Relationship)
            throw N2RelationshipNotSupported();

        Expect(TokenKind.EndOfFile);
        return changes;
    }

    /// <summary>Positions a header finding on the <c>uses</c> id token for <paramref name="extensionId"/>.</summary>
    private FormatException ErrorAtUse(string extensionId, string message) {
        for (var i = 2; i + 1 < _tree.Tokens.Count && i < _tree.HeaderEnd; i++) {
            if (_tree.Tokens[i].Kind != TokenKind.Uses
                || _tree.Tokens[i + 1].Kind != TokenKind.Identifier
                || !_tree.Tokens[i + 1].TextEquals(extensionId))
                continue;
            var token = _tree.Tokens[i + 1];
            return GrammarError.Error(message, token.Line, token.Col);
        }
        return GrammarError.Error(message);
    }

    private void EnsurePrimitivesOnce(List<DomainChange> changes) {
        if (_primitivesAdded) return;
        _primitivesAdded = true;
        foreach (var change in CanonicalBuiltInTypeCatalog.CreateChanges())
            changes.Add(change);
        var adding = changes.OfType<AddDomainLibraryChange>()
            .Select(c => c.ExtensionId)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var (libraryId, name, semantics) in _session.PrimitiveSeeds) {
            if (adding.Contains(libraryId))
                continue;
            changes.Add(new AddPrimitiveTypeChange(name, semantics, []));
        }
        IndexPrimitiveNames(changes);
    }

    /// <summary>
    /// Collects every type name the document declares, from the declaration heads alone: <c>Name: entity</c>,
    /// <c>Name: enum</c>, <c>Name: value {</c> (top level or inside a contract block) and their <c>Name: public …</c>
    /// forms, plus the value types a <c>uses</c> library's contract contributed. No other line has these shapes.
    /// </summary>
    private void IndexDeclaredTypeNames(List<DomainChange> changes) {
        foreach (var contributed in changes.OfType<AddContractValueTypeChange>())
            _valueTypeNames.Add(contributed.ValueType.Name);
        foreach (var contract in changes.OfType<AddImportedContractChange>()) {
            foreach (var importedEnum in contract.Enums)
                _enumTypeNames.Add(importedEnum.Name);
            foreach (var namedType in contract.NamedTypes) {
                _namedTypeNames.Add(namedType.Name);
                _valueTypeNames.Add(namedType.Name);
            }
            foreach (var entity in contract.Entities) {
                _valueTypeNames.Add(entity + "Ref");
                _importedEntityNames.Add(entity);
            }
        }

        var tokens = _tree.Tokens;
        for (var i = _tree.HeaderEnd; i + 3 < tokens.Count; i++) {
            if (tokens[i].Kind is TokenKind.Identifier or TokenKind.Internal && tokens[i + 1].Kind == TokenKind.Colon
                && tokens[i + 2].Kind == TokenKind.Identifier && tokens[i + 3].Kind == TokenKind.Dot) {
                _hasPropertyReferences = true;
                break;
            }
        }
        var depth = 0;
        for (var i = _tree.HeaderEnd; i + 2 < tokens.Count; i++) {
            var head = tokens[i];
            if (head.Kind == TokenKind.LBrace) { depth++; continue; }
            if (head.Kind == TokenKind.RBrace) { if (depth > 0) depth--; continue; }
            var second = tokens[i + 1];
            var third = tokens[i + 2];
            if (depth != 0) {
                // A contract block may declare value types; forward references to them must
                // keep resolving before they are parsed. Other body members are not top-level
                // type declarations.
                if (head.Kind == TokenKind.Identifier && second.Kind == TokenKind.Colon
                    && third.Kind == TokenKind.Identifier && third.TextEquals("value")
                    && i + 3 < tokens.Count && tokens[i + 3].Kind == TokenKind.LBrace)
                    _valueTypeNames.Add(head.Name());
                continue;
            }
            if (head.Kind == TokenKind.Identifier && second.Kind == TokenKind.Colon
                && third.Kind == TokenKind.Identifier && third.TextEquals("messages")
                && i + 3 < tokens.Count && tokens[i + 3].Kind == TokenKind.LBrace) {
                IndexMessageCatalogName(head.Name());
                continue;
            }
            if (head.Kind == TokenKind.Identifier && second.Kind == TokenKind.Colon && IsVisibilityModifier(third)) {
                if (i + 3 >= tokens.Count)
                    continue;
                var marked = tokens[i + 3];
                if (marked.Kind == TokenKind.Entity)
                    _entityNames.Add(head.Name());
                else if (marked.Kind == TokenKind.Identifier && marked.TextEquals("actor")) {
                    _entityNames.Add(head.Name());
                    (_actorNames ??= new HashSet<string>(StringComparer.Ordinal)).Add(head.Name());
                }
                else if (marked.Kind == TokenKind.Enum)
                    _enumTypeNames.Add(head.Name());
                else if (marked.Kind == TokenKind.Identifier && marked.TextEquals("value")
                    && i + 4 < tokens.Count && tokens[i + 4].Kind == TokenKind.LBrace)
                    _valueTypeNames.Add(head.Name());
                else if (!(marked.Kind == TokenKind.Identifier
                    && (marked.TextEquals("view") || marked.TextEquals("hub") || marked.TextEquals("port")
                        || marked.TextEquals("seed") || marked.TextEquals("contract") || marked.TextEquals("bind")
                        || marked.TextEquals("event") || marked.TextEquals("function")))) {
                    _namedTypeNames.Add(head.Name());
                    _valueTypeNames.Add(head.Name());
                    IndexNamedTypeBaseName(head.Name(), tokens, i + 3);
                }
                continue;
            }
            if (head.Kind == TokenKind.Identifier && second.Kind == TokenKind.Colon) {
                if (third.Kind == TokenKind.Entity)
                    _entityNames.Add(head.Name());
                else if (third.Kind == TokenKind.Identifier && third.TextEquals("actor")) {
                    _entityNames.Add(head.Name());
                    (_actorNames ??= new HashSet<string>(StringComparer.Ordinal)).Add(head.Name());
                }
                else if (third.Kind == TokenKind.Enum)
                    _enumTypeNames.Add(head.Name());
                else if (third.Kind == TokenKind.Identifier && third.TextEquals("value")
                    && i + 3 < tokens.Count && tokens[i + 3].Kind == TokenKind.LBrace)
                    _valueTypeNames.Add(head.Name());
                else if (third.Kind is TokenKind.Text or TokenKind.NumberType or TokenKind.BooleanType
                    || (third.Kind == TokenKind.Identifier
                        && !third.TextEquals("value") && !third.TextEquals("contract")
                        && !third.TextEquals("bind") && !third.TextEquals("event")
                        && !third.TextEquals("function") && !third.TextEquals("view")
                        && !third.TextEquals("hub") && !third.TextEquals("port") && !third.TextEquals("seed"))) {
                    _namedTypeNames.Add(head.Name());
                    _valueTypeNames.Add(head.Name());
                    IndexNamedTypeBaseName(head.Name(), tokens, i + 2);
                }
            }
        }
    }

    private void IndexNamedTypeBaseName(string name, IReadOnlyList<DslToken> tokens, int index) {
        if (index >= tokens.Count || TypeTokenName(tokens[index]) is not { } baseName)
            return;
        if (tokens[index].Kind == TokenKind.Identifier && index + 2 < tokens.Count
            && tokens[index + 1].Kind == TokenKind.Dot && TypeTokenName(tokens[index + 2]) is { } member)
            baseName = $"{baseName}.{member}";
        _namedTypeBaseNames.TryAdd(name, baseName);
    }

    private static string? TypeTokenName(DslToken token) => token.Kind switch {
        TokenKind.Text => "Text",
        TokenKind.NumberType => "Number",
        TokenKind.BooleanType => "Boolean",
        TokenKind.Identifier => token.Name(),
        _ => null,
    };

    /// <summary>
    /// Collects each entity property's declared type before bodies are parsed, so a property-reference
    /// type hint resolves the same way whichever entity is declared first.
    /// </summary>
    private void IndexDeclaredPropertyTypeHints() {
        if (!_hasPropertyReferences)
            return;
        var tokens = _tree.Tokens;
        var raw = new Dictionary<(string Entity, string Property), string>();
        var i = _tree.HeaderEnd;
        while (i + 2 < tokens.Count) {
            if (tokens[i].Kind != TokenKind.Identifier || tokens[i + 1].Kind != TokenKind.Colon
                || !TryEntityHead(tokens, i + 2, out var bodyStart)) {
                i++;
                continue;
            }
            var entityName = tokens[i].Name();
            var open = bodyStart;
            while (open < tokens.Count && tokens[open].Kind is not (TokenKind.LBrace or TokenKind.EndOfFile))
                open++;
            if (open >= tokens.Count || tokens[open].Kind != TokenKind.LBrace) {
                i = open;
                continue;
            }
            var k = open + 1;
            var depth = 1;
            var paren = 0;
            var bracket = 0;
            var skipHeader = false;
            while (k < tokens.Count && depth > 0) {
                var token = tokens[k];
                if (skipHeader) {
                    if (token.Kind == TokenKind.LBrace) {
                        skipHeader = false;
                        depth++;
                    }
                    else if (token.Kind == TokenKind.RBrace) {
                        depth--;
                    }
                    k++;
                    continue;
                }
                switch (token.Kind) {
                    case TokenKind.LBrace: depth++; k++; continue;
                    case TokenKind.RBrace: depth--; k++; continue;
                    case TokenKind.LParen: paren++; k++; continue;
                    case TokenKind.RParen: if (paren > 0) paren--; k++; continue;
                    case TokenKind.LBracket: bracket++; k++; continue;
                    case TokenKind.RBracket: if (bracket > 0) bracket--; k++; continue;
                }
                if (depth == 1 && paren == 0 && bracket == 0) {
                    if (token.Kind == TokenKind.Colon && k + 1 < tokens.Count
                        && tokens[k + 1].Kind is TokenKind.Action or TokenKind.Policy or TokenKind.Stage) {
                        skipHeader = true;
                        k++;
                        continue;
                    }
                    if ((token.Kind == TokenKind.Identifier || DslGrammar.IsPrimitiveTypeKind(token.Kind))
                        && k + 2 < tokens.Count && tokens[k + 1].Kind == TokenKind.Colon
                        && TypeTokenName(tokens[k + 2]) is { } hint) {
                        var consumed = 1;
                        if (tokens[k + 2].Kind == TokenKind.Identifier
                            && k + 4 < tokens.Count && tokens[k + 3].Kind == TokenKind.Dot
                            && TypeTokenName(tokens[k + 4]) is { } member) {
                            hint = $"{hint}.{member}";
                            consumed = 3;
                        }
                        raw[(entityName, token.Name())] = hint;
                        k += 2 + consumed;
                        continue;
                    }
                }
                k++;
            }
            i = k;
        }
        foreach (var ((entity, property), rawHint) in raw) {
            var resolved = ResolvePropertyHint(rawHint, raw);
            if (IsStoredPropertyTypeHint(resolved))
                _entityPropertyTypeHints[(entity, property)] = resolved;
        }
    }

    private string ResolvePropertyHint(string hint, Dictionary<(string Entity, string Property), string> raw) {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = hint;
        while (seen.Add(current)) {
            var dot = current.IndexOf('.');
            if (dot > 0 && dot < current.Length - 1) {
                if (!raw.TryGetValue((current[..dot], current[(dot + 1)..]), out var next))
                    break;
                current = next;
                continue;
            }
            if (_namedTypeBaseNames.TryGetValue(current, out var baseName) && baseName is not null) {
                current = baseName;
                continue;
            }
            break;
        }
        return current;
    }

    private static bool TryEntityHead(IReadOnlyList<DslToken> tokens, int index, out int bodyStart) {
        var i = index;
        if (i < tokens.Count && tokens[i].Kind is TokenKind.Public or TokenKind.Internal)
            i++;
        if (i < tokens.Count && (tokens[i].Kind == TokenKind.Entity
            || (tokens[i].Kind == TokenKind.Identifier && tokens[i].TextEquals("actor")))) {
            bodyStart = i + 1;
            return true;
        }
        bodyStart = index;
        return false;
    }

    /// <summary>
    /// True when a member typed <paramref name="name"/> is a property: a primitive, an enum or a value type. An entity
    /// of the same name wins (a contract's value types are its own names), so the member is a navigation.
    /// </summary>
    private bool IsPropertyTypeName(string name) =>
        IsKnownPrimitiveName(name)
        || (_namedTypeNames.Contains(name) && !_entityNames.Contains(name) && !_importedEntityNames.Contains(name))
        || (!_entityNames.Contains(name)
            && !_importedEntityNames.Contains(name)
            && (_enumTypeNames.Contains(name) || _valueTypeNames.Contains(name)));

    private void IndexPrimitiveNames(List<DomainChange> changes) {
        foreach (var def in CanonicalBuiltInTypeCatalog.Definitions)
            _primitiveTypeNames.Add(def.Name);
        foreach (var (_, name, _) in _session.PrimitiveSeeds)
            _primitiveTypeNames.Add(name);
        foreach (var add in changes.OfType<AddDomainLibraryChange>()) {
            var catalog = _session.Options.Catalog;
            if (!catalog.Contains(add.ExtensionId))
                continue;
            foreach (var (name, _) in catalog.Resolve(add.ExtensionId).PrimitiveSeeds)
                _primitiveTypeNames.Add(name);
        }
    }

    /// <summary>
    /// A property name is an identifier or a primitive type keyword (<c>Text</c>,
    /// <c>Number</c>, <c>Boolean</c>), the same words the entity declaration accepts.
    /// </summary>
    private string ExpectPropertyName() {
        if (Current.Kind == TokenKind.Identifier || DslGrammar.IsPrimitiveTypeKind(Current.Kind)) {
            var name = Current.Name();
            Advance();
            return name;
        }
        // `Name: Type` is the only shape here, so a reserved word only reads as a name when the colon follows.
        throw Error(PeekIs(TokenKind.Colon) && ReservedMemberWord(Current) is { Length: > 0 } reserved
            ? $"'{reserved}' is a reserved word and cannot name a property; " +
              $"rename it (e.g. '{char.ToUpperInvariant(reserved[0])}{reserved[1..]}' or a synonym)."
            : $"Expected property name, got '{Shown(Current)}'");
    }

    /// <summary>
    /// The word a DSL keyword token spells when it cannot name a member — <c>from</c>, <c>to</c>, <c>entity</c>,
    /// and every other keyword — or <c>""</c> for a token that could never be a word (<c>Identifier</c> included,
    /// since the callers report those generically). The primitive type keywords are legal property names
    /// (<c>Text: Text</c>), so they are not reserved here.
    /// </summary>
    private static string ReservedMemberWord(DslToken token) {
        if (token.Kind is TokenKind.Identifier or TokenKind.Number or TokenKind.StringLiteral
            or TokenKind.Text or TokenKind.NumberType or TokenKind.BooleanType
            or TokenKind.EndOfFile)
            return "";
#pragma warning disable POLYTOK002 // reviewed unchecked-kind read (G-13c)
        var word = DslTokenText.Word(token);
#pragma warning restore POLYTOK002
        return word.Length > 0 && char.IsLetter(word[0]) ? word : "";
    }

    // ── Helpers ───────────────────────────────────────────────

    /// <summary>
    /// Parses <c>( item, item, … )</c>, possibly empty. <paramref name="parseItem"/> reads one item; a missing, doubled,
    /// leading or trailing comma is a positioned error naming <paramref name="what"/>.
    /// </summary>
    private void ParseCommaList(string what, System.Action parseItem) {
        Expect(TokenKind.LParen);
        while (Current.Kind != TokenKind.RParen) {
            parseItem();
            if (Current.Kind == TokenKind.Comma) {
                Advance();
                if (Current.Kind == TokenKind.RParen)
                    throw Error($"Trailing comma in {what}");
            }
            else if (Current.Kind != TokenKind.RParen) {
                throw Error($"Expected ',' or ')' in {what}, got '{Shown(Current)}'");
            }
        }
        Expect(TokenKind.RParen);
    }

    /// <summary>
    /// Parses a comma list of identifiers and qualified references (<c>Policy</c> or <c>Actor.Policy</c>,
    /// #1504 slice 5). The dotted continuation recurses through this same method, keeping the two
    /// existing resolver error sites for the frozen diagnostics baseline.
    /// </summary>
    private List<string> ParseIdentifierList() {
        var list = new List<string>();
        list.Add(ExpectIdentifier(TokenKind.Identifier, "identifier"));
        if (Current.Kind == TokenKind.Dot) {
            Advance(); // '.'
            var tail = ParseIdentifierList();
            list[0] = list[0] + "." + tail[0];
            for (var i = 1; i < tail.Count; i++)
                list.Add(tail[i]);
            return list;
        }
        while (Current.Kind == TokenKind.Comma) {
            Advance();
            list.Add(ExpectIdentifier(TokenKind.Identifier, "identifier"));
        }
        return list;
    }

    /// <summary>
    /// <c>required</c> is not a constraint. A property is required unless it is marked
    /// <c>optional</c>. A member whose name is <c>required</c> stays legal
    /// (<c>required: Text</c>).
    /// </summary>
    private void RejectRetiredRequiredWord() {
        if (Current.Kind == TokenKind.Identifier
            && Current.TextEquals("required")
            && !PeekIs(TokenKind.Colon)) {
            throw Error(
                "'required' is not a constraint. A property is required unless it is marked 'optional'.");
        }
    }

    private static readonly HashSet<string> _unsupportedKeywords = new(StringComparer.OrdinalIgnoreCase) {
        "actor", "schedule", "parallel", "for", "function"
    };
}