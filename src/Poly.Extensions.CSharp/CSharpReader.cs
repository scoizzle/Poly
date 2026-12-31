using System.Globalization;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Grammar;
using Poly.Interpretation;
using Poly.Introspection.CommonLanguageRuntime;
namespace Poly.Extensions.CSharp;

/// <summary>
/// Reads C# source back into Poly Syntax AST nodes — the read half of the C#
/// language surface. The scanner decodes tokens; the engine's
/// <see cref="Matcher{TToken,TTokenKind}"/> recognises patterns from the shared
/// <see cref="CSharpGrammar"/> table; folds turn each matched form tree into the
/// same node types <see cref="CSharpWriter"/> prints.
///
/// The reader is a recogniser for the exported subset, not a C# compiler front
/// end: constructs outside the table fail closed with a positioned error rather
/// than folding to a wrong shape. Child matches are dispatched by rule name
/// (each optional slot wraps a distinct rule), so optional positions never shift
/// the fold order.
/// </summary>
public static class CSharpReader {
    /// <summary>Reads a compilation unit. Throws <see cref="FormatException"/>
    /// (via <c>GrammarError</c>) on unsupported or invalid input.</summary>
    public static CompilationUnitNode Read(string text) => new Parser(text).ReadUnit();

    private sealed class Parser {
        /// <summary>The banner text after the tokenizer strips <c>//</c> and trims.</summary>
        private static readonly string GeneratedFileBannerText = CSharpWriter.GeneratedFileBanner[2..].Trim();

        private readonly CSharpTokenizer _reader;
        private readonly Matcher<CSharpToken, CSharpTokenKind> _matcher;
        private readonly List<string> _usings = [];
        private readonly Stack<List<Node>> _outScopes = new();
        private readonly IReadOnlyList<CSharpComment> _comments;
        private int _nextComment;

        public Parser(string text, int line = 1, int col = 1) {
            _reader = new CSharpTokenizer(text, line, col);
            // Every comment must be known before folding: blocks are built while matching, and a
            // comment after the current token would otherwise be invisible to them.
            _reader.Prime();
            _comments = _reader.Comments;
            _matcher = new Matcher<CSharpToken, CSharpTokenKind>(CSharpGrammar.Table, _reader);
        }

        private CSharpToken Current => _reader.Peek(0);

        internal CompilationUnitNode ReadUnit() {
            var types = new List<TypeDefinitionNode>();
            var statements = new List<Node>();
            string? ns = null;

            // The writer's generated-file banner is header trivia, not file content.
            // Folding it like a normal comment would attach it to the first block and
            // make Write(Read(x)) move it inside a method.
            if (_comments.Count > 0) {
                var first = _comments[0];
                if (!first.IsBlock && first.Line == 1 && first.Col == 1
                    && first.Text == GeneratedFileBannerText)
                    _nextComment = 1;
            }

            while (Current.Kind != CSharpTokenKind.EndOfFile) {
                if (TryTake("using", out var usingMatch)) {
                    _usings.Add(FoldName(Child(usingMatch, "name")));
                    continue;
                }
                if (TryTake("namespace", out var nsMatch)) {
                    ns = FoldName(Child(nsMatch, "name"));
                    continue;
                }
                if (AtTypeDeclaration()) {
                    types.Add(FoldTypeDecl(Take("type-decl", "type declaration")));
                    continue;
                }
                statements.Add(FoldStatement(Take("statement", "statement")));
            }
            if (ns is not null)
                types = [.. types.Select(type => type with { Namespace = type.Namespace ?? ns })];
            return new CompilationUnitNode(_usings, ns, types, statements.Count > 0 ? statements : null);
        }

        private bool AtTypeDeclaration() => Current.Kind is
            CSharpTokenKind.KwClass or CSharpTokenKind.KwInterface
            or CSharpTokenKind.KwEnum or CSharpTokenKind.KwPublic or CSharpTokenKind.KwPrivate
            or CSharpTokenKind.KwInternal or CSharpTokenKind.KwProtected or CSharpTokenKind.KwSealed
            or CSharpTokenKind.KwReadonly or CSharpTokenKind.LBracket
            || (Current.Kind == CSharpTokenKind.Identifier && string.Equals(Current.Text, "record", StringComparison.Ordinal)
                && _reader.Peek(1).Kind is CSharpTokenKind.Identifier or CSharpTokenKind.KwStruct);

        // ── match plumbing ───────────────────────────────────────────────────

        private bool TryTake(string rule, out MatchResult<CSharpToken, CSharpTokenKind> match) {
            match = _matcher.TryMatch(rule)!;
            if (match is null)
                return false;
            _reader.Consume(match.Consumed);
            return true;
        }

        private MatchResult<CSharpToken, CSharpTokenKind> Take(string rule, string context) {
            var outcome = _matcher.Match(rule);
            if (outcome.Result is not { } match) {
                var failure = outcome.Failure!;
                var token = failure.Token;
                // A trailing binary operator with no operand (`A +;`) is a malformed span
                // that starts at the operator; report that start rather than the delimiter.
                if (token.Line > 0 && failure.Offset > 0 && IsExpressionTerminator(token.Kind)) {
                    var previous = _reader.Peek(failure.Offset - 1);
                    if (previous.Line > 0 && IsMissingOperandOperator(previous.Kind))
                        token = previous;
                }
                if (token.Line > 0)
                    throw GrammarError.Error($"Expected {context}, got '{token.Text}'", token.Line, token.Col);
                throw Error($"Expected {context}, got '{Current.Text}'");
            }
            _reader.Consume(match.Consumed);
            return match;
        }

        private static bool IsExpressionTerminator(CSharpTokenKind kind) => kind is
            CSharpTokenKind.Semicolon or CSharpTokenKind.Comma or CSharpTokenKind.RParen
            or CSharpTokenKind.RBracket or CSharpTokenKind.RBrace or CSharpTokenKind.Colon;

        private static bool IsMissingOperandOperator(CSharpTokenKind kind) => kind is
            CSharpTokenKind.Plus or CSharpTokenKind.Minus or CSharpTokenKind.Star or CSharpTokenKind.Slash
            or CSharpTokenKind.Percent or CSharpTokenKind.Amp or CSharpTokenKind.Pipe or CSharpTokenKind.Caret
            or CSharpTokenKind.AmpAmp or CSharpTokenKind.PipePipe or CSharpTokenKind.QuestionQuestion
            or CSharpTokenKind.EqEq or CSharpTokenKind.NotEq or CSharpTokenKind.Lt or CSharpTokenKind.Gt
            or CSharpTokenKind.LtEq or CSharpTokenKind.GtEq or CSharpTokenKind.Assign
            or CSharpTokenKind.Arrow;

        private FormatException Error(string message) => GrammarError.Error(message, Current.Line, Current.Col);

        private static MatchResult<CSharpToken, CSharpTokenKind> Child(
            MatchResult<CSharpToken, CSharpTokenKind> match, string rule) =>
            match.Children.FirstOrDefault(c => string.Equals(c.RuleName, rule, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Match '{match.RuleName}/{match.PatternName}' is missing child rule '{rule}'.");

        private static MatchResult<CSharpToken, CSharpTokenKind>? MaybeChild(
            MatchResult<CSharpToken, CSharpTokenKind> match, string rule) =>
            match.Children.FirstOrDefault(c => string.Equals(c.RuleName, rule, StringComparison.Ordinal));

        private static IEnumerable<MatchResult<CSharpToken, CSharpTokenKind>> Children(
            MatchResult<CSharpToken, CSharpTokenKind> match, string rule) =>
            match.Children.Where(c => string.Equals(c.RuleName, rule, StringComparison.Ordinal));

        private static string Capture(MatchResult<CSharpToken, CSharpTokenKind> match, string name) =>
            match.Captures.TryGetValue(name, out var tokens) && tokens.Count > 0
                ? tokens[0].Text
                : throw new InvalidOperationException($"Match '{match.RuleName}/{match.PatternName}' is missing capture '{name}'.");

        private static CSharpToken CapturedToken(MatchResult<CSharpToken, CSharpTokenKind> match, string name) =>
            match.Captures.TryGetValue(name, out var tokens) && tokens.Count > 0
                ? tokens[0]
                : throw new InvalidOperationException($"Match '{match.RuleName}/{match.PatternName}' is missing capture '{name}'.");

        private static bool HasCapture(MatchResult<CSharpToken, CSharpTokenKind> match, string name) =>
            match.Captures.TryGetValue(name, out var tokens) && tokens.Count > 0;

        // ── names / attributes / modifiers ───────────────────────────────────

        private static string FoldName(MatchResult<CSharpToken, CSharpTokenKind> match) => match.PatternName switch {
            "simple" => Capture(match, "name"),
            "qualified" => Capture(match, "head") + "." + FoldName(match.Children[0]),
            _ => throw new InvalidOperationException($"Cannot fold name '{match.PatternName}'."),
        };

        private AttributeNode FoldAttribute(MatchResult<CSharpToken, CSharpTokenKind> match) {
            var name = FoldName(Child(match, "name"));
            var arguments = MaybeChild(match, "args") is { } args
                ? FoldArgList(args).Cast<Poly.AbstractSyntax.Nodes.Expression>().ToArray()
                : [];
            return new AttributeNode(name, arguments);
        }

        private IReadOnlyList<AttributeNode> FoldAttributes(MatchResult<CSharpToken, CSharpTokenKind> match) =>
            [.. Children(match, "attribute").Select(FoldAttribute)];

        private sealed record AppliedModifier(string Kind, CSharpToken Token);

        private sealed record ModifierSet(
            AccessModifier? Access,
            bool Static,
            bool Const,
            bool Readonly,
            bool Volatile,
            bool Override,
            bool Async,
            bool Sealed,
            bool Required,
            IReadOnlyList<AppliedModifier> Applied) {
            public static readonly ModifierSet Empty =
                new(null, false, false, false, false, false, false, false, false, []);
        }

        private ModifierSet FoldModifiers(MatchResult<CSharpToken, CSharpTokenKind>? match) {
            if (match is null)
                return ModifierSet.Empty;
            AccessModifier? access = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var applied = new List<AppliedModifier>();
            foreach (var modifier in match.Children) {
                var kind = modifier.PatternName;
                var token = modifier.Tokens.Count > 0 ? modifier.Tokens[0] : Current;
                if (kind is "public" or "private" or "protected" or "internal") {
                    if (access is not null)
                        throw GrammarError.Error(
                            "Compound or duplicate access modifiers are not supported by the exported C# subset.",
                            token.Line, token.Col);
                }
                if (!seen.Add(kind))
                    throw GrammarError.Error($"Duplicate modifier '{kind}'.", token.Line, token.Col);
                applied.Add(new AppliedModifier(kind, token));
                access = kind switch {
                    "public" => AccessModifier.Public,
                    "private" => AccessModifier.Private,
                    "protected" => AccessModifier.Protected,
                    "internal" => AccessModifier.Internal,
                    _ => access,
                };
            }
            return new ModifierSet(
                access,
                seen.Contains("static"),
                seen.Contains("const"),
                seen.Contains("readonly"),
                seen.Contains("volatile"),
                seen.Contains("override"),
                seen.Contains("async"),
                seen.Contains("sealed"),
                seen.Contains("required"),
                applied);
        }

        private static void ValidateModifiers(ModifierSet modifiers, string subject, params string[] allowed) {
            foreach (var modifier in modifiers.Applied) {
                if (!allowed.Contains(modifier.Kind, StringComparer.Ordinal))
                    throw GrammarError.Error(
                        $"Modifier '{modifier.Kind}' is not valid on a {subject} (CS0106).",
                        modifier.Token.Line, modifier.Token.Col);
            }
        }

        private static void RefuseModifierCombination(
            ModifierSet modifiers, bool invalid, string kind, string message) {
            if (!invalid)
                return;
            var token = modifiers.Applied.FirstOrDefault(m => m.Kind == kind)?.Token;
            if (token is not { } found)
                throw GrammarError.Error(message);
            throw GrammarError.Error(message, found.Line, found.Col);
        }

        private static readonly string[] AccessModifierKinds =
            ["public", "private", "protected", "internal"];

        // ── type declarations ────────────────────────────────────────────────

        private TypeDefinitionNode FoldTypeDecl(MatchResult<CSharpToken, CSharpTokenKind> match) {
            var attributes = MaybeChild(match, "attributes") is { } attrs ? FoldAttributes(attrs) : [];
            var modifiers = FoldModifiers(MaybeChild(match, "modifiers"));
            var name = Capture(match, "name");
            var genericParameters = MaybeChild(match, "generic-params") is { } generics ? FoldGenericParams(generics) : null;
            var primaryParameters = MaybeChild(match, "params") is { } primary ? FoldParams(primary) : null;
            var (baseType, interfaces) = FoldLineage(MaybeChild(match, "lineage"));
            var body = MaybeChild(match, "type-body");
            var isInterface = match.PatternName == "interface";
            var isEnum = match.PatternName == "enum";
            if (isInterface && modifiers.Sealed) {
                var sealedToken = modifiers.Applied.First(m => m.Kind == "sealed").Token;
                throw GrammarError.Error("interface cannot be sealed (CS0106).", sealedToken.Line, sealedToken.Col);
            }
            if (isEnum)
                ValidateModifiers(modifiers, "enum declaration", [.. AccessModifierKinds]);
            else if (isInterface)
                ValidateModifiers(modifiers, "interface declaration", [.. AccessModifierKinds]);
            else if (match.PatternName is "record-struct" or "record-struct-semi") {
                ValidateModifiers(modifiers, "record struct declaration", [.. AccessModifierKinds, "readonly"]);
                if (!modifiers.Readonly) {
                    var recordToken = match.Tokens.FirstOrDefault(token =>
                        token.Kind == CSharpTokenKind.Identifier && string.Equals(token.Text, "record", StringComparison.Ordinal));
                    if (recordToken.Kind == CSharpTokenKind.Identifier)
                        throw GrammarError.Error(
                            "mutable record struct is not supported; only a readonly record struct is part of the exported C# subset.",
                            recordToken.Line, recordToken.Col);
                    throw Error("mutable record struct is not supported; only a readonly record struct is part of the exported C# subset.");
                }
            }
            else if (match.PatternName == "struct") {
                ValidateModifiers(modifiers, "struct declaration", [.. AccessModifierKinds, "readonly"]);
                if (!modifiers.Readonly) {
                    var structToken = match.Tokens.FirstOrDefault(token => token.Kind == CSharpTokenKind.KwStruct);
                    if (structToken.Kind == CSharpTokenKind.KwStruct)
                        throw GrammarError.Error(
                            "mutable struct is not supported; only a readonly struct is part of the exported C# subset.",
                            structToken.Line, structToken.Col);
                    throw Error("mutable struct is not supported; only a readonly struct is part of the exported C# subset.");
                }
            }
            else
                ValidateModifiers(modifiers, "type declaration", [.. AccessModifierKinds, "static", "sealed"]);
            if (isInterface && body is not null) {
                foreach (var member in Children(body, "member")) {
                    if (member.PatternName == "extension") {
                        var token = FirstTokenNamed(member, "extension");
                        throw GrammarError.Error(
                            "extension blocks are only allowed in top-level, non-generic static classes (CS9283).",
                            token.Line, token.Col);
                    }
                    if (member.PatternName == "indexer") {
                        var token = FirstTokenNamed(member, "this");
                        throw GrammarError.Error(
                            "indexers are only supported as extension indexers inside extension blocks.",
                            token.Line, token.Col);
                    }
                    if (member.PatternName is "operator" or "conversion-implicit" or "conversion-explicit") {
                        var token = FirstTokenNamed(member, "operator");
                        throw GrammarError.Error(
                            "operator declarations are only supported inside extension blocks.",
                            token.Line, token.Col);
                    }
                    if (member.PatternName is "field" or "ctor") {
                        var token = member.Tokens.Count > 0 ? member.Tokens[0] : Current;
                        throw GrammarError.Error(
                            $"Interface {member.PatternName}s are not supported by the exported C# subset (CS0525).",
                            token.Line, token.Col);
                    }
                }
            }
            var access = modifiers.Access ?? AccessModifier.Internal;

            var typeDef = match.PatternName switch {
                "enum" => new TypeDefinitionNode(name,
                    Fields: FoldEnumFields(Child(match, "enum-body")),
                    Form: TypeDeclarationForm.Enum,
                    AccessModifier: access),
                "interface" => new TypeDefinitionNode(name,
                    Properties: FoldProperties(body, isInterface: true),
                    Methods: FoldMethods(body, isInterface: true),
                    BaseType: baseType,
                    Interfaces: interfaces,
                    GenericParameters: genericParameters,
                    Form: TypeDeclarationForm.Interface,
                    AccessModifier: access),
                "record-semi" or "record" => BuildRecordOrClassBody(body, name, baseType, interfaces, genericParameters, primaryParameters, TypeDeclarationForm.Record, Semantics: TypeDefinitionSemantics.ImmutableValue, modifiers),
                "record-struct" or "record-struct-semi" => BuildRecordOrClassBody(
                    body, name, baseType, interfaces, genericParameters, primaryParameters,
                    TypeDeclarationForm.Record, Semantics: TypeDefinitionSemantics.ImmutableValue, modifiers,
                    immutableStruct: true) with { IsRecordStruct = true },
                "struct" => BuildRecordOrClassBody(body, name, baseType, interfaces, genericParameters, null, TypeDeclarationForm.Struct, Semantics: TypeDefinitionSemantics.ImmutableValue, modifiers),
                "class" => BuildRecordOrClassBody(body, name, baseType, interfaces, genericParameters, null, TypeDeclarationForm.Class, Semantics: null, modifiers),
                _ => throw new InvalidOperationException($"Cannot fold type-decl '{match.PatternName}'."),
            };
            return typeDef with { Attributes = attributes };
        }

        private TypeDefinitionNode BuildRecordOrClassBody(
            MatchResult<CSharpToken, CSharpTokenKind>? body, string name,
            Node? baseType, IReadOnlyList<Node>? interfaces, IReadOnlyList<Parameter>? genericParameters,
            IReadOnlyList<Parameter>? primaryParameters, TypeDeclarationForm form,
            TypeDefinitionSemantics? Semantics, ModifierSet modifiers, bool immutableStruct = false) {
            var isReadonlyStruct = form == TypeDeclarationForm.Struct || immutableStruct;
            var fields = new List<FieldDefinitionNode>();
            var constructors = new List<ConstructorDefinitionNode>();
            var properties = new List<PropertyDefinitionNode>();
            var methods = new List<MethodDefinitionNode>();
            var extensions = new List<ExtensionBlockNode>();
            var nestedTypes = new List<TypeDefinitionNode>();
            var order = new List<Node>();
            var memberMatches = body is null ? [] : Children(body, "member").ToList();
            var blankLineBetween = memberMatches.Count > 1;
            for (var i = 1; i < memberMatches.Count && blankLineBetween; i++) {
                var previousLine = memberMatches[i - 1].Tokens.LastOrDefault().Line;
                var currentLine = memberMatches[i].Tokens.FirstOrDefault().Line;
                if (previousLine == 0 || currentLine == 0 || currentLine <= previousLine + 1)
                    blankLineBetween = false;
            }
            if (body is not null) {
                foreach (var member in memberMatches) {
                    switch (member.PatternName) {
                        case "field": {
                                var folded = FoldField(member);
                                if (isReadonlyStruct
                                    && !folded.IsStatic && !folded.IsConst && !folded.IsReadOnly) {
                                    var token = member.Tokens.Count > 0 ? member.Tokens[0] : Current;
                                    throw GrammarError.Error(
                                        "a field of a readonly struct must be readonly.", token.Line, token.Col);
                                }
                                fields.Add(folded);
                                order.Add(folded);
                                break;
                            }
                        case "ctor": {
                                var folded = FoldConstructor(member, name);
                                constructors.Add(folded);
                                order.Add(folded);
                                break;
                            }
                        case "property": {
                                var folded = FoldProperty(member);
                                if (isReadonlyStruct && !folded.IsStatic && folded.Setter is not null) {
                                    var token = member.Tokens.FirstOrDefault(candidate =>
                                        candidate.Kind == CSharpTokenKind.Identifier && string.Equals(candidate.Text, "set", StringComparison.Ordinal));
                                    if (token.Kind != CSharpTokenKind.Identifier && member.Tokens.Count > 0)
                                        token = member.Tokens[0];
                                    throw GrammarError.Error(
                                        "a property of a readonly struct must be read-only; setters are not supported.",
                                        token.Line, token.Col);
                                }
                                properties.Add(folded);
                                order.Add(folded);
                                break;
                            }
                        case "indexer": {
                                var token = FirstTokenNamed(member, "this");
                                throw GrammarError.Error(
                                    "indexers are only supported as extension indexers inside extension blocks.",
                                    token.Line, token.Col);
                            }
                        case "operator" or "conversion-implicit" or "conversion-explicit": {
                                var token = FirstTokenNamed(member, "operator");
                                throw GrammarError.Error(
                                    "operator declarations are only supported inside extension blocks.",
                                    token.Line, token.Col);
                            }
                        case "extension": {
                                var extensionToken = FirstTokenNamed(member, "extension");
                                var validPlacement = form == TypeDeclarationForm.Class
                                    && modifiers.Static
                                    && (genericParameters is null || genericParameters.Count == 0);
                                if (!validPlacement)
                                    throw GrammarError.Error(
                                        "extension blocks are only allowed in top-level, non-generic static classes (CS9283).",
                                        extensionToken.Line, extensionToken.Col);
                                var folded = FoldExtensionBlock(member);
                                extensions.Add(folded);
                                order.Add(folded);
                                break;
                            }
                        case "method" or "method-explicit" or "method-explicit-qualified": {
                                var allowExtensionThis = form == TypeDeclarationForm.Class
                                    && modifiers.Static
                                    && (genericParameters is null || genericParameters.Count == 0);
                                var folded = FoldMethod(member, allowExtensionThis: allowExtensionThis);
                                if (form == TypeDeclarationForm.Record
                                    && !modifiers.Sealed
                                    && !folded.IsOverride
                                    && string.Equals(folded.Name, "PrintMembers", StringComparison.Ordinal)
                                    && folded.Parameters?.Count == 1) {
                                    var token = member.Tokens.Count > 0 ? member.Tokens[0] : Current;
                                    throw GrammarError.Error(
                                        "record member 'PrintMembers' must be virtual in a non-sealed record (C# CS8872).",
                                        token.Line, token.Col);
                                }
                                methods.Add(folded);
                                order.Add(folded);
                                break;
                            }
                        case "nested-record": {
                                var nestedModifiers = FoldModifiers(MaybeChild(member, "modifiers"));
                                ValidateModifiers(nestedModifiers, "nested record", [.. AccessModifierKinds, "sealed", "static"]);
                                var nested = new TypeDefinitionNode(
                                    Capture(member, "name"),
                                    Constructors: [],
                                    Properties: [],
                                    Methods: [],
                                    Fields: [],
                                    BaseType: MaybeChild(member, "lineage") is { } nestedLineage ? FoldLineage(nestedLineage).BaseType : null,
                                    Interfaces: MaybeChild(member, "lineage") is { } nestedInterfaces ? FoldLineage(nestedInterfaces).Interfaces : null,
                                    GenericParameters: MaybeChild(member, "generic-params") is { } nestedGenerics ? FoldGenericParams(nestedGenerics) : null,
                                    PrimaryConstructorParameters: MaybeChild(member, "params") is { } nestedParams ? FoldParams(nestedParams) : null,
                                    Form: TypeDeclarationForm.Record,
                                    Semantics: TypeDefinitionSemantics.ImmutableValue,
                                    AccessModifier: nestedModifiers.Access ?? AccessModifier.Private) {
                                    IsSealed = nestedModifiers.Sealed,
                                    IsStatic = nestedModifiers.Static,
                                };
                                if (MaybeChild(member, "attributes") is { } nestedAttrs)
                                    nested = nested with { Attributes = FoldAttributes(nestedAttrs) };
                                nestedTypes.Add(nested);
                                order.Add(nested);
                                break;
                            }
                    }
                }
            }
            return new TypeDefinitionNode(name,
                Constructors: constructors,
                Properties: properties,
                Methods: methods,
                Fields: fields,
                BaseType: baseType,
                Interfaces: interfaces,
                GenericParameters: genericParameters,
                PrimaryConstructorParameters: primaryParameters,
                Form: form,
                Semantics: Semantics,
                AccessModifier: modifiers.Access ?? AccessModifier.Internal) {
                IsSealed = modifiers.Sealed,
                IsStatic = modifiers.Static,
                NestedTypes = nestedTypes.Count > 0 ? nestedTypes : null,
                Extensions = extensions.Count > 0 ? extensions : null,
                DeclarationOrder = order.Count > 0 ? order : null,
                BlankLineBetweenMembers = blankLineBetween,
            };
        }

        private static CSharpToken FirstTokenNamed(MatchResult<CSharpToken, CSharpTokenKind> match, string text) {
            foreach (var token in match.Tokens) {
                if (string.Equals(token.Text, text, StringComparison.Ordinal))
                    return token;
            }
            return match.Tokens.Count > 0 ? match.Tokens[0] : default;
        }

        private IReadOnlyList<Parameter> FoldLambdaParams(MatchResult<CSharpToken, CSharpTokenKind>? list) {
            if (list is null)
                return [];
            var parameters = new List<Parameter> { FoldLambdaParam(list.Children[0]) };
            foreach (var tail in list.Children.Skip(1))
                parameters.Add(FoldLambdaParam(tail.Children[0]));
            return parameters;
        }

        private Parameter FoldLambdaParam(MatchResult<CSharpToken, CSharpTokenKind> match) {
            var type = MaybeChild(match, "type") is { } typeMatch ? FoldType(typeMatch) : null;
            var defaultValue = MaybeChild(match, "param-default") is { } def ? FoldExpr(def.Children[0]) : null;
            return new Parameter(Capture(match, "name"), type, defaultValue);
        }

        private static IReadOnlyList<Parameter> FoldGenericParams(MatchResult<CSharpToken, CSharpTokenKind> match) {
            var list = Child(match, "generic-param-list");
            var first = Child(list, "generic-param");
            var parameters = new List<Parameter> { new(Capture(first, "name")) };
            foreach (var tail in Children(list, "generic-param-tail"))
                parameters.Add(new Parameter(Capture(Child(tail, "generic-param"), "name")));
            return parameters;
        }

        private static (Node? BaseType, IReadOnlyList<Node>? Interfaces) FoldLineage(
            MatchResult<CSharpToken, CSharpTokenKind>? match) {
            if (match is null)
                return (null, null);
            var first = FoldType(match.Children[0]);
            var rest = match.Children.Skip(1).Select(tail => FoldType(tail.Children[0])).ToArray();
            return (first, rest.Length == 0 ? null : rest);
        }

        private static IReadOnlyList<FieldDefinitionNode> FoldEnumFields(MatchResult<CSharpToken, CSharpTokenKind> match) {
            var fields = new List<FieldDefinitionNode>();
            foreach (var member in MaybeChild(match, "enum-members")?.Children ?? []) {
                var target = string.Equals(member.RuleName, "enum-member", StringComparison.Ordinal)
                    ? member
                    : member.Children[0];
                fields.Add(new FieldDefinitionNode(
                    Capture(target, "name"),
                    TypeReference.To(typeof(int)),
                    new Constant(FoldEnumValue(target)) {
                        Location = LocationOfToken(CapturedToken(target, "value")),
                    },
                    IsStatic: true,
                    IsConst: true));
            }
            return fields;
        }

        /// <summary>An enum member's value: the number literal, negated when a minus precedes it. A negated
        /// value that fits <c>int</c> is an <c>int</c> (<c>-2147483648</c> folds as the long 2147483648).</summary>
        private static object FoldEnumValue(MatchResult<CSharpToken, CSharpTokenKind> member) {
            var token = CapturedToken(member, "value");
            var negative = member.Tokens.Any(t => t.Kind == CSharpTokenKind.Minus);
            // A plain decimal literal folds signed, so the range check sees the negated value
            // (-9223372036854775808 is a long; its digits alone overflow).
            var signed = negative && token.Text.All(c => char.IsAsciiDigit(c) || c == '_');
            var value = TryFoldNumber(signed ? "-" + token.Text : token.Text) switch {
                FoldedNumber folded => folded.Value,
                NumberOutOfRange => throw GrammarError.Error(
                    $"Enum value '{token.Text}' is outside the range of long", token.Line, token.Col),
            };
            if (value is float or double or decimal)
                throw GrammarError.Error($"Enum value '{token.Text}' is not an integer", token.Line, token.Col);
            if (value is ulong big && big > long.MaxValue)
                throw GrammarError.Error($"Enum value '{token.Text}' is outside the range of long", token.Line, token.Col);
            if (!negative || signed)
                return value;
            var negated = -Convert.ToInt64(value, CultureInfo.InvariantCulture);
            return negated >= int.MinValue ? (object)(int)negated : negated;
        }

        // ── members ──────────────────────────────────────────────────────────

        private IReadOnlyList<PropertyDefinitionNode> FoldProperties(
            MatchResult<CSharpToken, CSharpTokenKind>? body, bool isInterface = false) =>
            body is null ? [] : [.. Children(body, "member").Where(m => m.PatternName == "property").Select(m => FoldProperty(m, isInterface))];

        private IReadOnlyList<MethodDefinitionNode> FoldMethods(
            MatchResult<CSharpToken, CSharpTokenKind>? body, bool isInterface = false) =>
            body is null ? [] : [.. Children(body, "member").Where(m => m.PatternName == "method").Select(m => FoldMethod(m, isInterface))];

        private FieldDefinitionNode FoldField(MatchResult<CSharpToken, CSharpTokenKind> match) {
            var modifiers = FoldModifiers(MaybeChild(match, "modifiers"));
            ValidateModifiers(modifiers, "field", [.. AccessModifierKinds, "static", "const", "readonly", "volatile"]);
            RefuseModifierCombination(modifiers, modifiers.Const && (modifiers.Static || modifiers.Readonly || modifiers.Volatile),
                "const", "The 'const' modifier cannot be combined with 'static', 'readonly' or 'volatile' (CS0106).");
            RefuseModifierCombination(modifiers, modifiers.Readonly && modifiers.Volatile,
                "volatile", "The 'volatile' modifier cannot be combined with 'readonly' (CS0677).");
            var field = new FieldDefinitionNode(
                Capture(match, "name"),
                FoldType(Child(match, "type")),
                MaybeChild(match, "field-init") is { } init ? FoldExpr(init.Children[0]) : null,
                IsStatic: modifiers.Static || modifiers.Const,
                IsReadOnly: modifiers.Readonly,
                IsVolatile: modifiers.Volatile,
                IsConst: modifiers.Const,
                AccessModifier: modifiers.Access ?? AccessModifier.Private);
            return MaybeChild(match, "attributes") is { } attrs
                ? field with { Attributes = FoldAttributes(attrs) }
                : field;
        }

        private PropertyDefinitionNode FoldProperty(
            MatchResult<CSharpToken, CSharpTokenKind> match, bool isInterface = false, bool extensionBlock = false) {
            var modifiers = FoldModifiers(MaybeChild(match, "modifiers"));
            if (extensionBlock)
                ValidateModifiers(modifiers, "extension property", [.. AccessModifierKinds, "static"]);
            else
                ValidateModifiers(modifiers, "property",
                    isInterface ? [.. AccessModifierKinds, "static", "sealed"] : [.. AccessModifierKinds, "static", "required"]);
            var propertyBody = Child(match, "property-body");
            var isExpressionBodied = propertyBody.PatternName == "arrow";
            FoldAccessors(propertyBody, out var getter, out var setter, out var sawInit);
            var initializer = MaybeChild(match, "property-init") is { } init
                ? new PropertyInitializerDefinitionNode(FoldExpr(init.Children[0]))
                : sawInit ? new PropertyInitializerDefinitionNode() : null;
            var property = new PropertyDefinitionNode(
                Capture(match, "name"),
                FoldType(Child(match, "type")),
                Getter: getter,
                Setter: setter,
                Initializer: initializer,
                IsStatic: modifiers.Static,
                IsVolatile: modifiers.Volatile,
                IsReadOnly: modifiers.Readonly,
                IsConst: modifiers.Const,
                AccessModifier: modifiers.Access ?? (isInterface ? AccessModifier.Public : AccessModifier.Private)) {
                IsSealed = modifiers.Sealed,
                IsRequired = modifiers.Required,
                IsExpressionBodied = isExpressionBodied,
            };
            if (extensionBlock && (property.Getter is { Body: null } || property.Setter is { Body: null })) {
                var nameToken = CapturedToken(match, "name");
                throw GrammarError.Error(
                    "An extension property accessor must have a body (CS9282).",
                    nameToken.Line, nameToken.Col);
            }
            return MaybeChild(match, "attributes") is { } attrs
                ? property with { Attributes = FoldAttributes(attrs) }
                : property;
        }

        private PropertyDefinitionNode FoldIndexer(MatchResult<CSharpToken, CSharpTokenKind> match) {
            var modifiers = FoldModifiers(MaybeChild(match, "modifiers"));
            ValidateModifiers(modifiers, "indexer", [.. AccessModifierKinds]);
            var propertyBody = Child(match, "property-body");
            var isExpressionBodied = propertyBody.PatternName == "arrow";
            FoldAccessors(propertyBody, out var getter, out var setter, out var sawInit);
            var thisToken = FirstTokenNamed(match, "this");
            if (sawInit)
                throw GrammarError.Error("Indexers cannot have initializers.", thisToken.Line, thisToken.Col);
            if (getter is { Body: null } || setter is { Body: null })
                throw GrammarError.Error("An indexer accessor must have a body (CS0501).", thisToken.Line, thisToken.Col);
            var indexParams = Child(match, "index-params");
            IReadOnlyList<Parameter> parameters = MaybeChild(indexParams, "param-list") is { } list
                ? FoldParamList(list)
                : [];
            if (parameters.Count == 0)
                throw GrammarError.Error(
                    "An indexer must declare at least one parameter.",
                    thisToken.Line, thisToken.Col);
            var property = new PropertyDefinitionNode(
                "this",
                FoldType(Child(match, "type")),
                Getter: getter,
                Setter: setter,
                IsStatic: false,
                IsVolatile: false,
                IsReadOnly: false,
                IsConst: false,
                IndexParameters: parameters,
                AccessModifier: modifiers.Access ?? AccessModifier.Private) {
                IsExpressionBodied = isExpressionBodied,
            };
            return MaybeChild(match, "attributes") is { } attrs
                ? property with { Attributes = FoldAttributes(attrs) }
                : property;
        }

        private void FoldAccessors(
            MatchResult<CSharpToken, CSharpTokenKind> propertyBody,
            out PropertyGetterDefinitionNode? getter,
            out PropertySetterDefinitionNode? setter,
            out bool sawInit) {
            getter = null;
            setter = null;
            sawInit = false;
            if (propertyBody.PatternName == "arrow") {
                getter = new PropertyGetterDefinitionNode(FoldExpr(propertyBody.Children[0]));
                return;
            }
            foreach (var accessor in Children(propertyBody, "accessor")) {
                switch (accessor.PatternName) {
                    case "get-semi":
                        getter = new PropertyGetterDefinitionNode();
                        break;
                    case "get-arrow":
                        getter = new PropertyGetterDefinitionNode(FoldExpr(accessor.Children[0]));
                        break;
                    case "set-semi":
                        setter = new PropertySetterDefinitionNode();
                        break;
                    case "set-arrow":
                        setter = new PropertySetterDefinitionNode(null, FoldExpr(accessor.Children[0]));
                        break;
                    case "init-semi":
                        sawInit = true;
                        break;
                    case "set-mod-semi":
                        setter = new PropertySetterDefinitionNode(null, null, FoldAccessorModifier(accessor));
                        break;
                    case "set-mod-arrow":
                        setter = new PropertySetterDefinitionNode(null, FoldExpr(accessor.Children[1]), FoldAccessorModifier(accessor));
                        break;
                    default:
                        throw new InvalidOperationException($"Cannot fold accessor '{accessor.PatternName}'.");
                }
            }
        }

        private static AccessModifier FoldAccessorModifier(MatchResult<CSharpToken, CSharpTokenKind> accessor) {
            var modifier = accessor.Children[0];
            switch (modifier.PatternName) {
                case "public": return AccessModifier.Public;
                case "private": return AccessModifier.Private;
                case "protected": return AccessModifier.Protected;
                case "internal": return AccessModifier.Internal;
                default:
                    var token = modifier.Tokens.Count > 0 ? modifier.Tokens[0] : accessor.Tokens[0];
                    throw GrammarError.Error(
                        $"Accessor modifier '{modifier.PatternName}' is not supported by the exported C# subset.",
                        token.Line, token.Col);
            }
        }

        private MethodDefinitionNode FoldMethod(
            MatchResult<CSharpToken, CSharpTokenKind> match, bool isInterface = false, bool isLocalFunction = false,
            bool allowExtensionThis = false, bool extensionBlock = false) {
            var modifiers = FoldModifiers(MaybeChild(match, "modifiers"));
            if (isLocalFunction)
                ValidateModifiers(modifiers, "local function", "static", "async");
            else if (isInterface)
                ValidateModifiers(modifiers, "interface method", [.. AccessModifierKinds, "static", "async"]);
            else if (extensionBlock)
                ValidateModifiers(modifiers, "extension method", [.. AccessModifierKinds, "static", "async"]);
            else
                ValidateModifiers(modifiers, "method", [.. AccessModifierKinds, "static", "override", "async", "sealed"]);
            RefuseModifierCombination(modifiers, modifiers.Override && modifiers.Static,
                "override", "A method cannot be both 'static' and 'override' (CS0112).");
            var methodBody = FoldMethodBody(match);
            var explicitInterface = match.PatternName switch {
                "method-explicit" => Capture(match, "interface"),
                "method-explicit-qualified" => $"{Capture(match, "namespaceRoot")}.{Capture(match, "namespaceTail")}.{Capture(match, "interface")}",
                _ => null,
            };
            var method = new MethodDefinitionNode(
                Capture(match, "name"),
                FoldType(Child(match, "type")),
                MaybeChild(match, "params") is { } parameters
                    ? FoldParams(parameters, allowThis: allowExtensionThis && modifiers.Static && !isLocalFunction && !isInterface)
                    : null,
                methodBody,
                IsStatic: modifiers.Static,
                IsAsync: modifiers.Async,
                IsOverride: modifiers.Override,
                GenericParameters: MaybeChild(match, "generic-params") is { } generics ? FoldGenericParams(generics) : null,
                AccessModifier: explicitInterface is not null
                    ? AccessModifier.Private
                    : isLocalFunction
                        ? modifiers.Access ?? AccessModifier.Public
                        : modifiers.Access ?? (isInterface ? AccessModifier.Public : AccessModifier.Private)) {
                ExplicitInterface = explicitInterface,
                // The C# surface has no operator declaration form yet; a static op_* member is how C# encodes one.
                Operator = modifiers.Static ? ClrSpecialNames.OperatorKindOf(Capture(match, "name")) : null,
                // Likewise a conversion: a static op_Implicit/op_Explicit member until the surface reads `implicit operator`.
                Conversion = modifiers.Static ? ClrSpecialNames.ConversionKindOf(Capture(match, "name")) : null,
                IsSealed = modifiers.Sealed
            };
            return MaybeChild(match, "attributes") is { } attrs
                ? method with { Attributes = FoldAttributes(attrs) }
                : method;
        }

        private MethodDefinitionNode FoldOperator(MatchResult<CSharpToken, CSharpTokenKind> match) {
            var modifiers = FoldModifiers(MaybeChild(match, "modifiers"));
            ValidateModifiers(modifiers, "operator", [.. AccessModifierKinds, "static"]);
            if (!modifiers.Static) {
                var token = FirstTokenNamed(match, "operator");
                if (match.PatternName is "conversion-implicit" or "conversion-explicit")
                    token = match.PatternName == "conversion-implicit"
                        ? FirstTokenNamed(match, "implicit")
                        : FirstTokenNamed(match, "explicit");
                throw GrammarError.Error(
                    "An operator declaration must be static (CS0215).", token.Line, token.Col);
            }
            var returnType = FoldType(Child(match, "type"));
            var parameters = MaybeChild(match, "params") is { } parameterMatch ? FoldParams(parameterMatch) : [];
            OperatorKind? op = null;
            ConversionOperatorKind? conversion = null;
            string name;
            if (match.PatternName is "conversion-implicit" or "conversion-explicit") {
                conversion = match.PatternName == "conversion-implicit"
                    ? ConversionOperatorKind.Implicit
                    : ConversionOperatorKind.Explicit;
                name = ClrSpecialNames.ConversionName(conversion.Value);
                if (parameters.Count != 1) {
                    var token = FirstTokenNamed(match, "operator");
                    throw GrammarError.Error(
                        "A conversion operator takes exactly one parameter.", token.Line, token.Col);
                }
            }
            else {
                var symbol = Child(match, "operator-symbol");
                op = OperatorKindFor(symbol, parameters.Count, match);
                var expected = OperatorShape.ArityOf(op.Value);
                if (parameters.Count != expected) {
                    var token = FirstTokenNamed(match, "operator");
                    throw GrammarError.Error(
                        $"Operator '{symbol.PatternName}' takes {expected} operand(s), but {parameters.Count} parameter(s) were given.",
                        token.Line, token.Col);
                }
                name = ClrSpecialNames.OperatorName(op.Value)
                    ?? throw GrammarError.Error($"Operator '{symbol.PatternName}' is not supported.",
                        FirstTokenNamed(match, "operator").Line, FirstTokenNamed(match, "operator").Col);
            }
            var method = new MethodDefinitionNode(
                name,
                returnType,
                parameters,
                FoldMethodBody(match),
                IsStatic: true,
                AccessModifier: modifiers.Access ?? AccessModifier.Private) {
                Operator = op,
                Conversion = conversion,
            };
            return MaybeChild(match, "attributes") is { } attrs
                ? method with { Attributes = FoldAttributes(attrs) }
                : method;
        }

        private static OperatorKind OperatorKindFor(
            MatchResult<CSharpToken, CSharpTokenKind> symbol, int parameterCount, MatchResult<CSharpToken, CSharpTokenKind> match) {
            var kind = symbol.PatternName switch {
                "plus" => parameterCount == 1 ? OperatorKind.UnaryPlus : OperatorKind.Add,
                "minus" => parameterCount == 1 ? OperatorKind.UnaryMinus : OperatorKind.Subtract,
                "star" => OperatorKind.Multiply,
                "slash" => OperatorKind.Divide,
                "percent" => OperatorKind.Modulo,
                "eqeq" => OperatorKind.Equal,
                "noteq" => OperatorKind.NotEqual,
                "lt" => OperatorKind.LessThan,
                "lteq" => OperatorKind.LessThanOrEqual,
                "gt" => OperatorKind.GreaterThan,
                "gteq" => OperatorKind.GreaterThanOrEqual,
                "amp" => OperatorKind.BitwiseAnd,
                "pipe" => OperatorKind.BitwiseOr,
                "caret" => OperatorKind.BitwiseXor,
                "bang" => OperatorKind.Not,
                "tilde" => OperatorKind.BitwiseNot,
                "shift-left" => OperatorKind.ShiftLeft,
                "shift-right" => OperatorKind.ShiftRight,
                _ => throw GrammarError.Error(
                    $"Operator symbol '{symbol.PatternName}' is not supported by the exported C# subset.",
                    FirstTokenNamed(match, "operator").Line, FirstTokenNamed(match, "operator").Col),
            };
            return kind;
        }

        private Node? FoldMethodBody(MatchResult<CSharpToken, CSharpTokenKind> match) {
            var body = MaybeChild(match, "method-body");
            return body?.PatternName switch {
                "block" => FoldStatement(body.Children[0]),
                "arrow" => new Block(Located(new Return(FoldExpr(body.Children[0])), body.Children[0])),
                "semi" => null,
                _ => throw new InvalidOperationException($"Cannot fold method body '{body?.PatternName}'."),
            };
        }

        private ExtensionBlockNode FoldExtensionBlock(MatchResult<CSharpToken, CSharpTokenKind> match) {
            var receiverMatch = Child(match, "extension-receiver");
            var receiverType = FoldType(Child(receiverMatch, "type"));
            var receiverName = receiverMatch.PatternName == "named" ? Capture(receiverMatch, "name") : null;
            var genericParameters = MaybeChild(match, "generic-params") is { } generics
                ? FoldGenericParams(generics)
                : null;
            var genericNames = genericParameters?.Select(static parameter => parameter.Name).ToHashSet(StringComparer.Ordinal)
                ?? [];
            var body = Child(match, "extension-body");
            var members = Children(body, "member").ToList();
            var methods = new List<MethodDefinitionNode>();
            var properties = new List<PropertyDefinitionNode>();
            var order = new List<Node>();
            foreach (var member in members) {
                var token = member.Tokens.Count > 0 ? member.Tokens[0] : Current;
                switch (member.PatternName) {
                    case "method": {
                            var folded = FoldMethod(member, extensionBlock: true);
                            if (!folded.IsStatic && receiverName is null)
                                throw GrammarError.Error(
                                    "Cannot declare instance members in an extension block with an unnamed receiver parameter (CS9303).",
                                    token.Line, token.Col);
                            if (folded.GenericParameters is { Count: > 0 }) {
                                foreach (var generic in folded.GenericParameters) {
                                    if (genericNames.Contains(generic.Name))
                                        throw GrammarError.Error(
                                            $"Type parameter '{generic.Name}' is already declared by the extension block (CS9289).",
                                            token.Line, token.Col);
                                }
                            }
                            if (receiverName is not null && folded.Parameters is not null) {
                                foreach (var parameter in folded.Parameters) {
                                    if (string.Equals(parameter.Name, receiverName, StringComparison.Ordinal))
                                        throw GrammarError.Error(
                                            $"Parameter '{parameter.Name}' cannot have the same name as the extension receiver parameter (CS9290).",
                                            token.Line, token.Col);
                                }
                            }
                            methods.Add(folded);
                            order.Add(folded);
                            break;
                        }
                    case "operator" or "conversion-implicit" or "conversion-explicit": {
                            var folded = FoldOperator(member);
                            if (!ExtensionOperatorInvolvesReceiver(folded, receiverType))
                                throw GrammarError.Error(
                                    "An extension operator must involve the extended type (CS9319).",
                                    token.Line, token.Col);
                            methods.Add(folded);
                            order.Add(folded);
                            break;
                        }
                    case "property": {
                            var folded = FoldProperty(member, extensionBlock: true);
                            if (!folded.IsStatic && receiverName is null)
                                throw GrammarError.Error(
                                    "Cannot declare instance members in an extension block with an unnamed receiver parameter (CS9303).",
                                    token.Line, token.Col);
                            properties.Add(folded);
                            order.Add(folded);
                            break;
                        }
                    case "indexer": {
                            if (receiverName is null)
                                throw GrammarError.Error(
                                    "An extension indexer requires an extension block with a named receiver parameter (CS9303).",
                                    token.Line, token.Col);
                            var folded = FoldIndexer(member);
                            if (folded.IndexParameters is not null) {
                                foreach (var parameter in folded.IndexParameters) {
                                    if (string.Equals(parameter.Name, receiverName, StringComparison.Ordinal))
                                        throw GrammarError.Error(
                                            $"Parameter '{parameter.Name}' cannot have the same name as the extension receiver parameter (CS9290).",
                                            token.Line, token.Col);
                                }
                            }
                            properties.Add(folded);
                            order.Add(folded);
                            break;
                        }
                    default:
                        throw GrammarError.Error(
                            "Extension blocks may only declare methods, properties, indexers, conversions and operators.",
                            token.Line, token.Col);
                }
            }
            var blankLineBetween = members.Count > 1;
            for (var i = 1; i < members.Count && blankLineBetween; i++) {
                var previousLine = members[i - 1].Tokens.LastOrDefault().Line;
                var currentLine = members[i].Tokens.FirstOrDefault().Line;
                if (previousLine == 0 || currentLine == 0 || currentLine <= previousLine + 1)
                    blankLineBetween = false;
            }
            var extension = new ExtensionBlockNode(
                receiverType,
                receiverName,
                genericParameters,
                methods,
                properties) {
                DeclarationOrder = order.Count > 0 ? order : null,
                BlankLineBetweenMembers = blankLineBetween,
            };
            return MaybeChild(match, "attributes") is { } attrs
                ? extension with { Attributes = FoldAttributes(attrs) }
                : extension;
        }

        private static bool ExtensionOperatorInvolvesReceiver(MethodDefinitionNode method, Node receiverType) {
            if (method.Parameters is not null && method.Parameters.Any(parameter =>
                    parameter.TypeReference is not null && SameTypeSyntax(parameter.TypeReference, receiverType)))
                return true;
            return method.Conversion is not null && SameTypeSyntax(method.ReturnType, receiverType);
        }

        private static bool SameTypeSyntax(Node left, Node right) => (left, right) switch {
            (TypeReference a, TypeReference b) => string.Equals(a.TypeName, b.TypeName, StringComparison.Ordinal),
            (NamedTypeReference a, NamedTypeReference b) =>
                string.Equals(a.FullName, b.FullName, StringComparison.Ordinal)
                && (a.TypeArguments is null && b.TypeArguments is null
                    || a.TypeArguments is not null && b.TypeArguments is not null
                        && a.TypeArguments.Count == b.TypeArguments.Count
                        && a.TypeArguments.Zip(b.TypeArguments).All(pair => SameTypeSyntax(pair.First, pair.Second))),
            (OptionalTypeReference a, OptionalTypeReference b) => SameTypeSyntax(a.InnerType, b.InnerType),
            (CollectionTypeReference a, CollectionTypeReference b) =>
                a.Kind == b.Kind && SameTypeSyntax(a.ElementType, b.ElementType),
            (MapTypeReference a, MapTypeReference b) =>
                SameTypeSyntax(a.KeyType, b.KeyType) && SameTypeSyntax(a.ValueType, b.ValueType),
            _ => false,
        };

        private ConstructorDefinitionNode FoldConstructor(
            MatchResult<CSharpToken, CSharpTokenKind> match, string typeName) {
            var modifiers = FoldModifiers(MaybeChild(match, "modifiers"));
            ValidateModifiers(modifiers, "constructor", [.. AccessModifierKinds]);
            var nameToken = CapturedToken(match, "name");
            if (!string.Equals(nameToken.Text, typeName, StringComparison.Ordinal))
                throw GrammarError.Error(
                    $"Constructor name '{nameToken.Text}' does not match its enclosing type '{typeName}' (CS1520).",
                    nameToken.Line, nameToken.Col);
            var body = MaybeChild(match, "ctor-body");
            Node? ctorBody = body?.PatternName switch {
                "block" => FoldStatement(body.Children[0]),
                "empty" => null,
                _ => throw new InvalidOperationException($"Cannot fold constructor body '{body?.PatternName}'."),
            };
            var ctor = new ConstructorDefinitionNode(
                MaybeChild(match, "params") is { } parameters ? FoldParams(parameters) : null,
                ctorBody,
                AccessModifier: modifiers.Access ?? AccessModifier.Private);
            if (MaybeChild(match, "ctor-base") is { } baseMatch) {
                ctor = ctor with {
                    BaseConstructorInvocation = new BaseConstructorInvocationNode(
                        [.. FoldArgList(baseMatch.Children[0]).Cast<Poly.AbstractSyntax.Nodes.Expression>()]),
                };
            }
            return ctor;
        }

        // ── parameters and arguments ─────────────────────────────────────────

        private IReadOnlyList<Parameter> FoldParams(MatchResult<CSharpToken, CSharpTokenKind> match, bool allowThis = false) {
            if (match.Children.Count == 0)
                return [];
            return FoldParamList(match.Children[0], allowThis);
        }

        private IReadOnlyList<Parameter> FoldParamList(MatchResult<CSharpToken, CSharpTokenKind> list, bool allowThis = false) {
            var parameters = new List<Parameter> { FoldParam(list.Children[0], allowThis) };
            foreach (var tail in list.Children.Skip(1))
                parameters.Add(FoldParam(tail.Children[0], allowThis: false));
            return parameters;
        }

        private Parameter FoldParam(MatchResult<CSharpToken, CSharpTokenKind> match, bool allowThis = false) {
            var type = MaybeChild(match, "type") is { } typeMatch ? FoldType(typeMatch) : null;
            var defaultValue = MaybeChild(match, "param-default") is { } def ? FoldExpr(def.Children[0]) : null;
            var attributes = MaybeChild(match, "attributes") is { } attrs ? FoldAttributes(attrs) : [];
            switch (match.PatternName) {
                case "param-ref":
                    throw ModifierRefusal(match, "ref", "parameters");
                case "param-in":
                    throw ModifierRefusal(match, "in", "parameters");
                case "param-ref-readonly":
                    throw ModifierRefusal(match, "ref readonly", "parameters");
                case "param-scoped":
                    throw ModifierRefusal(match, "scoped", "parameters");
                case "param-this" when !allowThis:
                    throw ModifierRefusal(match, "this", "parameters on a non-extension method");
            }
            return new Parameter(Capture(match, "name"), type, defaultValue) {
                Modifier = match.PatternName switch {
                    "param-out" => ParameterModifier.Out,
                    "param-params" => ParameterModifier.Params,
                    "param-this" => ParameterModifier.This,
                    _ => ParameterModifier.None,
                },
                Attributes = attributes,
            };
        }

        private static FormatException ModifierRefusal(
            MatchResult<CSharpToken, CSharpTokenKind> match, string modifier, string subject) {
            CSharpToken? token = null;
            foreach (var candidate in match.Tokens) {
                if (string.Equals(candidate.Text, modifier.Split(' ')[0], StringComparison.Ordinal)) {
                    token = candidate;
                    break;
                }
            }
            if (token is not { } found)
                return GrammarError.Error($"'{modifier}' {subject} are not supported by the exported C# subset.");
            return GrammarError.Error(
                $"'{modifier}' {subject} are not supported by the exported C# subset.",
                found.Line, found.Col);
        }

        private IReadOnlyList<Node> FoldArgList(MatchResult<CSharpToken, CSharpTokenKind> match) {
            // Accepts the 'args' wrapper (parenthesised) or an 'arg-list' match.
            var list = string.Equals(match.RuleName, "args", StringComparison.Ordinal)
                ? match.Children.FirstOrDefault()
                : match;
            if (list is null)
                return [];
            var arguments = new List<Node> { FoldExpr(list.Children[0]) };
            foreach (var tail in list.Children.Skip(1))
                arguments.Add(FoldExpr(tail.Children[0]));
            return arguments;
        }

        private static IReadOnlyList<Node> FoldTypeArgs(MatchResult<CSharpToken, CSharpTokenKind> match) =>
            [.. FoldTypeList(match.Children[0])];

        private static IReadOnlyList<Node> FoldTypeList(MatchResult<CSharpToken, CSharpTokenKind> list) {
            var types = new List<Node> { FoldType(list.Children[0]) };
            foreach (var tail in list.Children.Skip(1))
                types.Add(FoldType(tail.Children[0]));
            return types;
        }

        // ── types ────────────────────────────────────────────────────────────

        private static Node FoldType(MatchResult<CSharpToken, CSharpTokenKind> match) {
            var type = FoldTypeCore(match.Children[0]);
            foreach (var suffix in match.Children.Skip(1)) {
                type = suffix.PatternName switch {
                    "optional" => new OptionalTypeReference(type),
                    "array" => new CollectionTypeReference(type, CollectionKind.Array),
                    _ => throw new InvalidOperationException($"Cannot fold type suffix '{suffix.PatternName}'."),
                };
            }
            return type;
        }

        private static Node FoldTypeCore(MatchResult<CSharpToken, CSharpTokenKind> match) {
            switch (match.PatternName) {
                case "void":
                    return new TypeReference("void");
                case "bool": return Primitive(typeof(bool));
                case "byte": return Primitive(typeof(byte));
                case "sbyte": return Primitive(typeof(sbyte));
                case "short": return Primitive(typeof(short));
                case "ushort": return Primitive(typeof(ushort));
                case "int": return Primitive(typeof(int));
                case "uint": return Primitive(typeof(uint));
                case "long": return Primitive(typeof(long));
                case "ulong": return Primitive(typeof(ulong));
                case "float": return Primitive(typeof(float));
                case "double": return Primitive(typeof(double));
                case "decimal": return Primitive(typeof(decimal));
                case "char": return Primitive(typeof(char));
                case "string": return Primitive(typeof(string));
                case "object": return Primitive(typeof(object));
                case "named": {
                        var name = FoldName(match.Children[0]);
                        var argsMatch = MaybeChild(match, "type-args");
                        if (argsMatch is null)
                            return new TypeReference(name);
                        var arguments = FoldTypeList(Child(argsMatch, "type-list"));
                        return name switch {
                            "List" when arguments.Count == 1 => new CollectionTypeReference(arguments[0], CollectionKind.List),
                            "ISet" when arguments.Count == 1 => new CollectionTypeReference(arguments[0], CollectionKind.Set),
                            "Dictionary" when arguments.Count == 2 => new MapTypeReference(arguments[0], arguments[1]),
                            _ => new NamedTypeReference(name, TypeArguments: arguments),
                        };
                    }
                default:
                    throw new InvalidOperationException($"Cannot fold type core '{match.PatternName}'.");
            }
        }

        private static Node Primitive(Type type) => TypeReference.To(type);

        // ── statements ───────────────────────────────────────────────────────

        private Node FoldStatement(MatchResult<CSharpToken, CSharpTokenKind> match) =>
            Located(FoldStatementCore(match), match);

        /// <summary>The statement with the span of the match's tokens. A binding node
        /// (<see cref="Variable"/>, <see cref="Parameter"/>) is its own identity, so it is never copied.</summary>
        private static Node Located(Node statement, MatchResult<CSharpToken, CSharpTokenKind> match) =>
            LocatedNode(statement, LocationOf(match));

        private static SourceLocation? LocationOf(MatchResult<CSharpToken, CSharpTokenKind> match) =>
            match.Tokens.Count == 0
                ? null
                : SpanOf(match.Tokens[0], match.Tokens[^1]);

        private static SourceLocation SpanOf(CSharpToken first, CSharpToken last) =>
            new(first.Line, first.Col, last.EndLine, last.EndCol);

        private static Node LocatedNode(Node node, SourceLocation? location) =>
            location is not { } at || node.Location is not null || node is Variable or Parameter
                ? node
                : node with { Location = at };

        private static SourceLocation? LocationOfToken(CSharpToken token) =>
            token.Line > 0 ? SpanOf(token, token) : null;

        private Node FoldStatementCore(MatchResult<CSharpToken, CSharpTokenKind> match) {
            switch (match.PatternName) {
                case "block":
                    return FoldBlock(match.RuleName == "statement" ? Child(match, "block") : match);
                case "if": {
                        var condition = FoldExpr(match.Children[0]);
                        var thenBranch = FoldStatement(match.Children[1]);
                        var elseMatch = MaybeChild(match, "else");
                        var elseBranch = elseMatch is null ? null : FoldStatement(elseMatch.Children[0]);
                        return new IfStatement(condition, thenBranch, elseBranch);
                    }
                case "while":
                    return new WhileLoop(FoldExpr(match.Children[0]), FoldStatement(match.Children[1]));
                case "do":
                    return new DoWhileLoop(FoldStatement(match.Children[0]), FoldExpr(match.Children[1]));
                case "for": {
                        var (init, declared) = MaybeChild(match, "for-init") is { } i
                            ? FoldForInit(i)
                            : (null, null);
                        var condition = MaybeChild(match, "for-cond") is { } c ? FoldExpr(c.Children[0]) : null;
                        var increment = MaybeChild(match, "for-incr") is { } inc ? FoldExpr(inc.Children[0]) : null;
                        var body = FoldStatement(MaybeChild(match, "statement") ?? throw Error("Expected for statement body."));
                        return new ForLoop(init, condition, increment, body, DeclaredVariables: declared);
                    }
                case "foreach": {
                        var loopVariable = new Variable(Capture(match, "name")) {
                            Location = LocationOfToken(CapturedToken(match, "name")),
                        };
                        var collection = FoldExpr(match.Children[1]);
                        var body = FoldStatement(match.Children[2]);
                        var decl = match.Children[0];
                        var declaredType = decl.PatternName == "typed" ? FoldType(decl.Children[0]) : null;
                        return new ForEachLoop(loopVariable, collection, body, DeclaredType: declaredType);
                    }
                case "switch": {
                        var value = FoldExpr(match.Children[0]);
                        var cases = new List<SwitchCase>();
                        Node? defaultCase = null;
                        foreach (var caseMatch in Children(match, "switch-case")) {
                            // A trailing `break` is the terminator a Poly case has by construction:
                            // it is syntax, not a node, so it is consumed and dropped here.
                            if (caseMatch.PatternName is "default" or "default-break") {
                                defaultCase = FoldStatement(caseMatch.Children[0]);
                                continue;
                            }
                            var label = Child(caseMatch, "switch-label");
                            var (pattern, guard) = FoldSwitchLabel(label);
                            cases.Add(new SwitchCase(pattern, FoldStatement(Child(caseMatch, "statement")), guard));
                        }
                        return new SwitchStatement(value, cases, defaultCase);
                    }
                case "try": {
                        var tryBlock = FoldStatement(match.Children[0]);
                        var catches = new List<CatchClause>();
                        foreach (var catchMatch in Children(match, "catch")) {
                            var decl = MaybeChild(catchMatch, "catch-decl");
                            Node? exceptionType = decl is null ? null : FoldType(decl.Children[0]);
                            var variableName = decl is not null && HasCapture(decl, "name") ? Capture(decl, "name") : null;
                            var filterMatch = MaybeChild(catchMatch, "catch-filter");
                            var filter = filterMatch is null ? null : FoldExpr(Child(filterMatch, "expr"));
                            var body = FoldStatement(catchMatch.Children[^1]);
                            catches.Add(new CatchClause(exceptionType, variableName, body) { Filter = filter });
                        }
                        var finallyMatch = MaybeChild(match, "finally");
                        var finallyBlock = finallyMatch is null ? null : FoldStatement(finallyMatch.Children[0]);
                        return new TryCatchFinally(tryBlock, catches.Count == 0 ? null : catches, finallyBlock);
                    }
                case "using": {
                        var resource = FoldUsingResource(Child(match, "using-resource"));
                        var body = FoldStatement(match.Children[^1]);
                        return new UsingStatement(resource, body);
                    }
                case "local-function":
                    return FoldMethod(Child(match, "local-function"), isLocalFunction: true);
                case "return":
                    return new Return(match.Children.Count > 0 && match.Children[0].RuleName == "expr"
                        ? FoldExpr(match.Children[0])
                        : null);
                case "throw":
                    return new ThrowStatement(FoldExpr(match.Children[0]));
                case "throw-bare":
                    return new ThrowStatement(new Constant(null)) { IsRethrow = true };
                case "break":
                    return new BreakStatement();
                case "continue":
                    return new ContinueStatement();
                case "yield-return":
                    return new YieldStatement(FoldExpr(match.Children[0]));
                case "yield-break":
                    return new YieldStatement();
                case "goto":
                    return new GotoStatement(Capture(match, "target"));
                case "label":
                    return new LabelDeclaration(Capture(match, "label"), FoldStatement(match.Children[0]));
                case "var-decl" or "typed-decl" or "const-decl" or "typed-decl-bare": {
                        var (variable, value) = match.PatternName == "typed-decl-bare"
                            ? FoldBareDeclaration(match)
                            : FoldDeclaration(match);
                        return new Assignment(variable, value);
                    }
                case "expr-stmt":
                    return FoldExpr(match.Children[0]);
                case "empty":
                    throw Error("Empty statements are not part of the exported subset.");
                default:
                    throw new InvalidOperationException($"Cannot fold statement '{match.PatternName}'.");
            }
        }

        /// <summary>
        /// A local declaration folds to an assignment to a fresh <see cref="Variable"/>.
        /// <c>var x = e;</c> infers from <c>e</c>; <c>T x = e;</c> and <c>const T x = e;</c>
        /// carry the declared type on the <see cref="Variable"/> and keep the initializer
        /// as written, so shared analysis checks the declaration conversion as implicit
        /// (<c>double x = 1;</c> divides as double). The caller keeps the returned variable
        /// so the block declares the same instance.
        /// </summary>
        private (Variable Variable, Node Value) FoldDeclaration(
            MatchResult<CSharpToken, CSharpTokenKind> statement) {
            var isTyped = statement.PatternName is "typed-decl" or "const-decl";
            var variable = new Variable(Capture(statement, "name")) {
                IsConst = statement.PatternName == "const-decl",
                DeclaredType = isTyped ? FoldType(statement.Children[0]) : null,
                Location = LocationOfToken(CapturedToken(statement, "name")),
            };
            // var-decl children = [expr]; typed-decl / const-decl children = [type, expr].
            return (variable, FoldExpr(statement.Children[^1]));
        }

        /// <summary>
        /// A bare declaration (<c>int x;</c>) folds to an assignment of the declared
        /// type's default, so the variable carries its declared type and the writer emits
        /// <c>var x = default(int);</c>. C# requires an assignment before use; this
        /// normalization gives the local the type's default value instead — the declared
        /// type is what the form has to carry, and the writer/reader cycle is stable.
        /// </summary>
        private (Variable Variable, Node Value) FoldBareDeclaration(
            MatchResult<CSharpToken, CSharpTokenKind> statement) {
            var declaredType = FoldType(statement.Children[0]);
            return (new Variable(Capture(statement, "name")) {
                DeclaredType = declaredType,
                Location = LocationOfToken(CapturedToken(statement, "name")),
            }, new Default(declaredType) { Location = LocationOf(statement) });
        }

        /// <summary>
        /// Folds a for-loop initializer. A <c>var</c> or typed declaration declares a
        /// loop-local variable (<c>for (var i = 0; …)</c>): the declaration assignment is
        /// the initializer and the freshly minted variable is returned so the loop owns
        /// its scope. A plain expression is an assignment to a variable declared in an
        /// enclosing scope and declares nothing.
        /// </summary>
        private (Node Init, IReadOnlyList<Variable>? Declared) FoldForInit(
            MatchResult<CSharpToken, CSharpTokenKind> match) {
            if (match.PatternName == "init")
                return (FoldExpr(match.Children[0]), null);
            var variable = new Variable(Capture(match, "name")) {
                DeclaredType = match.PatternName == "typed-decl" ? FoldType(match.Children[0]) : null,
                Location = LocationOfToken(CapturedToken(match, "name")),
            };
            // var-decl children = [expr]; typed-decl children = [type, expr].
            var value = FoldExpr(match.Children[^1]);
            return (Located(new Assignment(variable, value), match), [variable]);
        }

        private Block FoldBlock(MatchResult<CSharpToken, CSharpTokenKind> match) {
            var nodes = new List<Node>();
            var variables = new List<Node>();
            var outVariables = new List<Node>();
            _outScopes.Push(outVariables);
            try {
                var statements = Children(match, "statement").ToList();
                var closing = match.Tokens.Count > 0 ? match.Tokens[^1] : (CSharpToken?)null;
                FoldBlockStatements(statements, 0, nodes, variables, closing);
                variables.AddRange(outVariables);
            }
            finally {
                _outScopes.Pop();
            }
            return new Block(nodes, variables) { Location = LocationOf(match) };
        }

        /// <summary>Folds statements from <paramref name="start"/> into one block. A
        /// <c>using var</c> declaration owns every statement that follows it in the same C#
        /// block, so those statements fold into the declaration's body block at the same
        /// lexical level and the loop stops.</summary>
        private void FoldBlockStatements(
            IReadOnlyList<MatchResult<CSharpToken, CSharpTokenKind>> statements,
            int start,
            List<Node> nodes,
            List<Node> variables,
            CSharpToken? closing) {
            for (var index = start; index < statements.Count; index++) {
                var statement = statements[index];
                // Comments belong to the statement that follows them, in the block that holds it.
                EmitCommentsBefore(nodes, statement.Tokens[0]);
                if (statement.PatternName is "var-decl" or "typed-decl" or "const-decl" or "typed-decl-bare") {
                    var (variable, value) = statement.PatternName == "typed-decl-bare"
                        ? FoldBareDeclaration(statement)
                        : FoldDeclaration(statement);
                    variables.Add(variable);
                    nodes.Add(Located(new Assignment(variable, value), statement));
                    continue;
                }
                if (statement.PatternName == "using-decl") {
                    var variable = new Variable(Capture(statement, "name")) {
                        Location = LocationOfToken(CapturedToken(statement, "name")),
                    };
                    var value = FoldExpr(statement.Children[0]);
                    var resource = Located(new Assignment(variable, value), statement);
                    var bodyNodes = new List<Node>();
                    var bodyVariables = new List<Node>();
                    var bodyOutVariables = new List<Node>();
                    _outScopes.Push(bodyOutVariables);
                    try {
                        FoldBlockStatements(statements, index + 1, bodyNodes, bodyVariables, closing);
                        bodyVariables.AddRange(bodyOutVariables);
                    }
                    finally {
                        _outScopes.Pop();
                    }
                    nodes.Add(new UsingStatement(resource, new Block(bodyNodes, bodyVariables), IsDeclaration: true) {
                        Location = LocationOf(statement),
                    });
                    return;
                }
                nodes.Add(FoldStatement(statement));
            }
            // A comment after the last statement belongs to this block, before its close brace.
            if (closing is { } closingToken)
                EmitCommentsBefore(nodes, closingToken);
        }

        /// <summary>
        /// Appends every not-yet-attached comment that starts before <paramref name="next"/>. The
        /// cursor is global and folding walks source order, so a nested block takes the comments
        /// inside it and the enclosing block keeps the ones before the statement that opened it.
        /// </summary>
        private void EmitCommentsBefore(List<Node> nodes, CSharpToken next) {
            while (_nextComment < _comments.Count) {
                var comment = _comments[_nextComment];
                if (comment.Line > next.Line
                    || (comment.Line == next.Line && comment.Col >= next.Col))
                    return;
                // The reader is the producer a Comment exists for (RS0030 bans it everywhere else).
#pragma warning disable RS0030
                nodes.Add(new Comment(comment.Text, comment.IsBlock));
#pragma warning restore RS0030
                _nextComment++;
            }
        }

        /// <summary>True for the compound assignments that apply C#'s explicit assignment conversion
        /// (§12.21.4); null-coalescing assignment keeps the plain assignment conversion.</summary>
        private static bool IsCompoundOperator(string pattern) =>
            pattern is "compound-add" or "compound-sub" or "compound-mul" or "compound-div"
                or "compound-mod" or "compound-and" or "compound-or" or "compound-xor"
                or "compound-shift-left" or "compound-shift-right";

        /// <summary>The binary node a compound assignment desugars into.</summary>
        private static Node CompoundOperator(string pattern, Node target, Node value) => pattern switch {
            "compound-add" => new Add(target, value),
            "compound-sub" => new Subtract(target, value),
            "compound-mul" => new Multiply(target, value),
            "compound-div" => new Divide(target, value),
            "compound-mod" => new Modulo(target, value),
            "compound-and" => new BitwiseAnd(target, value),
            "compound-or" => new BitwiseOr(target, value),
            "compound-xor" => new BitwiseXor(target, value),
            "compound-coalesce" => new Coalesce(target, value),
            "compound-shift-left" => new ShiftLeft(target, value),
            _ => throw new InvalidOperationException($"Unknown compound assignment '{pattern}'."),
        };

        /// <summary>
        /// True when a compound assignment may be desugared to
        /// <c>target = target op value</c>. The desugar repeats the target, so the
        /// target's receiver and index expressions must be re-evaluable without
        /// observable difference — see <see cref="IsPureExpression"/>. The member or
        /// index access itself is fine: both forms read it once and assign once.
        /// </summary>
        private static bool IsPureAssignmentTarget(Node target) => target switch {
            Variable or ThisReference => true,
            Member member => IsPureExpression(member.Value),
            IndexAccess index => IsPureExpression(index.Value) && index.Arguments.All(IsPureExpression),
            _ => false,
        };

        /// <summary>
        /// True when evaluating <paramref name="expression"/> twice cannot be observed:
        /// literals, variables, <c>this</c>, and operators over those. Member/index
        /// reads are excluded because a getter or indexer may have side effects, and
        /// invocations, allocations, assignments, and awaits are excluded outright.
        /// </summary>
        private static bool IsPureExpression(Node expression) {
            switch (expression) {
                case Member or IndexAccess or Invoke or New or NewArray or Await or Assignment or SuspendNode:
                    return false;
            }
            foreach (var child in expression.Children) {
                if (!IsPureExpression(child))
                    return false;
            }
            return true;
        }

        private Node FoldUsingResource(MatchResult<CSharpToken, CSharpTokenKind> match) =>
            match.PatternName == "declare"
                ? LocatedNode(new Assignment(
                    new Variable(Capture(match, "name")) { Location = LocationOfToken(CapturedToken(match, "name")) },
                    FoldExpr(match.Children[0])), LocationOf(match))
                : FoldExpr(match.Children[0]);

        // ── expressions ──────────────────────────────────────────────────────

        private Node FoldExpr(MatchResult<CSharpToken, CSharpTokenKind> match) =>
            LocatedNode(FoldExprCore(match), LocationOf(match));

        private Node FoldExprCore(MatchResult<CSharpToken, CSharpTokenKind> match) {
            switch (match.RuleName) {
                case "expr":
                    return FoldExpr(match.Children[0]);
                case "expr-assignment": {
                        var destination = FoldExpr(match.Children[0]);
                        var tail = MaybeChild(match, "assign-tail");
                        if (tail is null)
                            return destination;
                        if (tail.PatternName is "tail")
                            return new Assignment(destination, FoldExpr(tail.Children[0]));
                        // A compound assignment desugars to `target = target op value`, which
                        // evaluates the target twice. Only fold it when the target cannot run
                        // side effects; otherwise fail closed rather than change meaning.
                        if (!IsPureAssignmentTarget(destination))
                            throw Error(
                                "Compound assignment on a target that cannot be re-evaluated safely is not part of the exported subset.");
                        return new Assignment(
                            destination,
                            CompoundOperator(tail.PatternName, destination, FoldExpr(tail.Children[0]))) {
                            IsCompound = IsCompoundOperator(tail.PatternName),
                        };
                    }
                case "expr-conditional" or "guard-conditional": {
                        // A `throw` in expression position; the operand is a full
                        // expression (C# `throw_expression : 'throw' expression`).
                        if (match.PatternName == "throw")
                            return new ThrowExpression((Poly.AbstractSyntax.Nodes.Expression)FoldExpr(match.Children[0]));
                        var condition = FoldExpr(match.Children[0]);
                        var tail = MaybeChild(match, "cond-tail");
                        return tail is null
                            ? condition
                            : new Conditional(condition, FoldExpr(tail.Children[0]), FoldExpr(tail.Children[1]));
                    }
                case "guard-expr" or "guard-coalesce" or "guard-or" or "guard-and" or "guard-bitor"
                    or "guard-bitxor" or "guard-bitand" or "guard-equality" or "guard-additive"
                    or "guard-multiplicative":
                    return FoldLeftAssoc(match);
                case "expr-coalesce" or "expr-or" or "expr-and" or "expr-bitor" or "expr-bitxor"
                    or "expr-bitand" or "expr-equality":
                    return FoldLeftAssoc(match);
                case "expr-relational" or "guard-relational":
                    return match.PatternName is "type-is" or "type-is-null" or "type-is-not-null"
                        or "type-as" or "is-pattern"
                        ? FoldTypeTest(match) : FoldLeftAssoc(match);
                case "expr-shift" or "guard-shift": {
                        var acc = FoldExpr(match.Children[0]);
                        foreach (var tail in match.Children.Skip(1)) {
                            var right = FoldExpr(tail.Children[0]);
                            acc = LocatedNode(tail.PatternName == "right"
                                ? new ShiftRight(acc, right)
                                : new ShiftLeft(acc, right), SpanOf(match.Tokens[0], tail.Tokens[^1]));
                        }
                        return acc;
                    }
                case "expr-additive" or "expr-multiplicative":
                    return FoldLeftAssoc(match);
                case "expr-unary" or "guard-unary":
                    return FoldUnary(match);
                case "expr-postfix" or "guard-postfix":
                    return FoldPostfix(match);
                case "expr-primary" or "guard-primary":
                    return FoldPrimary(match);
                default:
                    throw new InvalidOperationException($"Cannot fold expression rule '{match.RuleName}'.");
            }
        }

        private Node FoldTypeTest(MatchResult<CSharpToken, CSharpTokenKind> match) {
            var operand = FoldExpr(match.Children[0]);
            if (match.PatternName == "is-pattern")
                return LocatedNode(new IsPattern(operand, FoldPattern(Child(match, "pattern"))), LocationOf(match));
            if (match.PatternName == "type-is-null")
                return new Equal(operand, new Constant(null)) { Location = LocationOf(match) };
            if (match.PatternName == "type-is-not-null")
                return new NotEqual(operand, new Constant(null)) { Location = LocationOf(match) };
            var type = FoldType(Child(match, "type"));
            if (match.PatternName == "type-as")
                return new TypeAs(operand, type);
            var variable = HasCapture(match, "var") ? Capture(match, "var") : null;
            if (variable == "_")
                variable = null;
            if (variable is null && type is TypeReference { TypeName: "_" })
                return LocatedNode(new IsPattern(operand, new DiscardPattern()), LocationOf(match));
            return new TypeIs(operand, type) { VariableName = variable };
        }

        private Node FoldLeftAssoc(MatchResult<CSharpToken, CSharpTokenKind> match) {
            var acc = FoldExpr(match.Children[0]);
            for (var i = 1; i < match.Children.Count; i++) {
                var right = FoldExpr(match.Children[i]);
                acc = LocatedNode(match.Operators[i - 1].Kind switch {
                    CSharpTokenKind.QuestionQuestion => new Coalesce(acc, right),
                    CSharpTokenKind.PipePipe => new Or(acc, right),
                    CSharpTokenKind.AmpAmp => new And(acc, right),
                    CSharpTokenKind.Pipe => new BitwiseOr(acc, right),
                    CSharpTokenKind.Caret => new BitwiseXor(acc, right),
                    CSharpTokenKind.Amp => new BitwiseAnd(acc, right),
                    CSharpTokenKind.EqEq => new Equal(acc, right),
                    CSharpTokenKind.NotEq => new NotEqual(acc, right),
                    CSharpTokenKind.Lt => new LessThan(acc, right),
                    CSharpTokenKind.LtEq => new LessThanOrEqual(acc, right),
                    CSharpTokenKind.Gt => new GreaterThan(acc, right),
                    CSharpTokenKind.GtEq => new GreaterThanOrEqual(acc, right),
                    CSharpTokenKind.Plus => new Add(acc, right),
                    CSharpTokenKind.Minus => new Subtract(acc, right),
                    CSharpTokenKind.Star => new Multiply(acc, right),
                    CSharpTokenKind.Slash => new Divide(acc, right),
                    CSharpTokenKind.Percent => new Modulo(acc, right),
                    var op => throw Error($"Cannot fold binary operator '{op}'."),
                }, SpanOf(match.Tokens[0], match.Children[i].Tokens[^1]));
            }
            return acc;
        }

        private Node FoldUnary(MatchResult<CSharpToken, CSharpTokenKind> match) {
            if (match.PatternName == "postfix")
                return FoldExpr(match.Children[0]);
            // C# §6.4.5.3: a unary minus directly before the decimal integer literal
            // 2147483648 or 9223372036854775808 makes int.MinValue / long.MinValue,
            // rather than the positive literal's uint/long type negated afterwards.
            if (match.PatternName == "unary-minus"
                && DirectDecimalIntegerLiteral(match.Children[0]) is { } literal
                && literal.Text.Replace("_", "", StringComparison.Ordinal) is "2147483648" or "9223372036854775808") {
                var digits = literal.Text.Replace("_", "", StringComparison.Ordinal);
                if (digits == "2147483648")
                    return new Constant(int.MinValue);
                return new Constant(long.MinValue);
            }
            var operand = FoldExpr(match.Children[0]);
            return match.PatternName switch {
                "unary-minus" => new UnaryMinus(operand),
                "not" => new Not(operand),
                "bitwise-not" => new BitwiseNot(operand),
                "await" => new Await(operand),
                _ => throw new InvalidOperationException($"Cannot fold unary '{match.PatternName}'."),
            };
        }

        /// <summary>The number token when the unary operand is directly a decimal integer
        /// literal (no parentheses, postfix operator or suffix), else null.</summary>
        private static CSharpToken? DirectDecimalIntegerLiteral(MatchResult<CSharpToken, CSharpTokenKind> operand) {
            if (operand.PatternName != "postfix"
                || operand.Children.Count != 1
                || operand.Children[0] is not { PatternName: "postfix", Children.Count: 1 } postfix
                || postfix.Children[0] is not { PatternName: "number" } primary)
                return null;
            var token = CapturedToken(primary, "value");
            var body = token.Text.Replace("_", "", StringComparison.Ordinal);
            return body.Length > 0 && body.All(char.IsAsciiDigit) ? token : null;
        }

        private Node FoldPostfix(MatchResult<CSharpToken, CSharpTokenKind> match) {
            var acc = FoldExpr(match.Children[0]);
            var tails = match.Children.Skip(1).ToArray();
            return FoldPostfixTails(acc, match.Tokens[0], tails, 0);
        }

        /// <summary>Folds the postfix tails from <paramref name="index"/> onto
        /// <paramref name="acc"/>. A <c>?.</c> tail short-circuits the rest of the
        /// chain, so the remaining tails fold inside the non-null branch of a
        /// <see cref="Conditional"/> rather than being applied to the (possibly
        /// null) receiver. Each step spans from <paramref name="head"/>, the chain's first token, to the
        /// end of its own tail; a parenthesized receiver's own location leaves its parentheses out.</summary>
        private Node FoldPostfixTails(
            Node acc,
            CSharpToken head,
            IReadOnlyList<MatchResult<CSharpToken, CSharpTokenKind>> tails,
            int index) {
            if (index >= tails.Count)
                return acc;
            var tail = tails[index];
            if (acc is Variable { IsOut: true } && tail.Tokens.Count > 0)
                throw GrammarError.Error(
                    "An out argument must be a local variable or parameter; fields and array elements are not supported.",
                    tail.Tokens[0].Line, tail.Tokens[0].Col);
            var anchor = SpanOf(head, tail.Tokens[^1]);
            switch (tail.PatternName) {
                case "member":
                    return FoldPostfixTails(
                        LocatedNode(QualifiedConstant(acc, Capture(tail, "name")), anchor), head, tails, index + 1);
                case "invoke":
                    return FoldPostfixTails(
                        LocatedNode(new Invoke(ChainNameof(acc), [.. FoldArgList(tail.Children[0])]), anchor),
                        head, tails, index + 1);
                case "generic-invoke":
                    return FoldPostfixTails(
                        LocatedNode(new Invoke(ChainNameof(acc), [.. FoldArgList(tail.Children[1])]) {
                            TypeArguments = FoldTypeArgs(tail.Children[0]),
                        }, anchor), head, tails, index + 1);
                case "index":
                    return FoldPostfixTails(
                        LocatedNode(new IndexAccess(acc, tail.Children.Count > 0 ? [.. FoldArgList(tail.Children[0])] : []), anchor),
                        head, tails, index + 1);
                case "forgiving":
                    return FoldPostfixTails(LocatedNode(new NullForgiving(acc), anchor), head, tails, index + 1);
                case "increment":
                    return FoldPostfixTails(
                        LocatedNode(new Assignment(acc, new Poly.AbstractSyntax.Nodes.Add(
                            ClonePostfixTarget(acc), new Constant(1L))), anchor), head, tails, index + 1);
                case "conditional-member":
                    return FoldConditionalMember(acc, head, tails, index, tail);
                case "conditional-index":
                    return FoldConditionalIndex(acc, head, tails, index, tail);
                case "with": {
                        if (index + 1 < tails.Count) {
                            var next = tails[index + 1];
                            var token = next.Tokens.Count > 0 ? next.Tokens[0] : Current;
                            throw GrammarError.Error(
                                "A 'with' expression must be parenthesized before a postfix operator.",
                                token.Line, token.Col);
                        }
                        return FoldPostfixTails(
                            LocatedNode(new WithExpression(acc, FoldWithAssignments(MaybeChild(tail, "with-list"))), anchor),
                            head, tails, index + 1);
                    }
                case "switch": {
                        var arms = FoldSwitchArms(MaybeChild(tail, "switch-arms"));
                        return FoldPostfixTails(
                            LocatedNode(new Poly.AbstractSyntax.Nodes.SwitchExpression(acc, arms), anchor),
                            head, tails, index + 1);
                    }
                default:
                    throw new InvalidOperationException($"Cannot fold postfix '{tail.PatternName}'.");
            }
        }

        private static Node ClonePostfixTarget(Node node) => node switch {
            Variable variable => variable with { },
            Parameter parameter => parameter with { },
            Member member => member with { Value = ClonePostfixTarget(member.Value) },
            IndexAccess index => index with { Value = ClonePostfixTarget(index.Value) },
            _ => node,
        };

        private IReadOnlyList<WithMemberAssignment> FoldWithAssignments(
            MatchResult<CSharpToken, CSharpTokenKind>? list) {
            if (list is null)
                return [];
            var assignments = new List<WithMemberAssignment>();
            foreach (var child in list.Children) {
                var assignment = string.Equals(child.RuleName, "with-assignment", StringComparison.Ordinal)
                    ? child
                    : child.Children[0];
                assignments.Add(new WithMemberAssignment(
                    Capture(assignment, "name"),
                    FoldExpr(assignment.Children[0])));
            }
            return assignments;
        }

        private IReadOnlyList<AnonymousObjectMember> FoldAnonymousMembers(
            MatchResult<CSharpToken, CSharpTokenKind> list) {
            var members = new List<AnonymousObjectMember>();
            foreach (var child in list.Children) {
                var member = string.Equals(child.RuleName, "anonymous-member", StringComparison.Ordinal)
                    ? child
                    : child.Children[0];
                members.Add(new AnonymousObjectMember(
                    Capture(member, "name"),
                    FoldExpr(member.Children[0])));
            }
            return members;
        }

        private IReadOnlyList<CollectionElement> FoldCollectionElements(
            MatchResult<CSharpToken, CSharpTokenKind>? list) {
            if (list is null)
                return [];
            var elements = new List<CollectionElement>();
            foreach (var child in list.Children) {
                var element = string.Equals(child.RuleName, "collection-element", StringComparison.Ordinal)
                    ? child
                    : child.Children[0];
                elements.Add(new CollectionElement(
                    FoldExpr(element.Children[^1]),
                    IsSpread: element.PatternName == "spread"));
            }
            return elements;
        }

        private static Node ChainNameof(Node acc) =>
            acc is Variable { Name: "nameof" } ? new TypeReference("nameof") : acc;

        /// <summary>
        /// A value with no C# literal prints in a qualified form — <c>long.MinValue</c>,
        /// <c>double.NaN</c> — so exactly those spellings fold back to the constant they name.
        /// <c>NodeFacts</c> claims <c>Writer</c> for <see cref="Constant"/> on the printed text
        /// re-reading as the same kind, and the digits-plus-suffix spelling of
        /// <c>long.MinValue</c> does not re-read at all. Every other <c>type.Member</c> stays a
        /// member access.
        /// </summary>
        private static Node QualifiedConstant(Node receiver, string member) {
            if (receiver is not TypeDefinitionReference { TypeDefinition: var definition } || !definition.TryGetRuntimeType(out var type))
                return new Member(receiver, member);
            object? value = member switch {
                "MinValue" when type == typeof(long) => long.MinValue,
                "NaN" when type == typeof(double) => double.NaN,
                "PositiveInfinity" when type == typeof(double) => double.PositiveInfinity,
                "NegativeInfinity" when type == typeof(double) => double.NegativeInfinity,
                "NaN" when type == typeof(float) => float.NaN,
                "PositiveInfinity" when type == typeof(float) => float.PositiveInfinity,
                "NegativeInfinity" when type == typeof(float) => float.NegativeInfinity,
                _ => null,
            };
            return value is null ? new Member(receiver, member) : new Constant(value);
        }

        /// <summary>Folds <c>recv?.member</c> onto the single conditional-chain fold in
        /// <see cref="FoldConditionalChain"/>.</summary>
        private Node FoldConditionalMember(
            Node acc,
            CSharpToken head,
            IReadOnlyList<MatchResult<CSharpToken, CSharpTokenKind>> tails,
            int index,
            MatchResult<CSharpToken, CSharpTokenKind> tail) =>
            FoldConditionalChain(acc, head, tails, index, tail, new Member(acc, Capture(tail, "name")), "?.");

        /// <summary>Folds <c>recv?[index]</c> onto the single conditional-chain fold in
        /// <see cref="FoldConditionalChain"/>.</summary>
        private Node FoldConditionalIndex(
            Node acc,
            CSharpToken head,
            IReadOnlyList<MatchResult<CSharpToken, CSharpTokenKind>> tails,
            int index,
            MatchResult<CSharpToken, CSharpTokenKind> tail) =>
            FoldConditionalChain(
                acc, head, tails, index, tail,
                new IndexAccess(acc, tail.Children.Count > 0 ? [.. FoldArgList(tail.Children[0])] : []),
                "?[");

        /// <summary>Folds <c>recv?.member</c> (and <c>recv?[index]</c>) — and every tail
        /// that follows it — to <c>recv == null ? null : recv.member…</c>. The member (or
        /// element) is read only when the receiver is non-null, and the whole remainder
        /// of the chain is skipped when it is null, as in C# (so <c>a?.b.c</c>,
        /// <c>a?.b[c]</c> and <c>a?.M(args)</c> propagate the null). The desugaring
        /// re-evaluates the receiver, so it is sound only when the receiver has no side
        /// effects; an impure receiver fails closed rather than folding to a wrong
        /// shape.</summary>
        private Node FoldConditionalChain(
            Node acc,
            CSharpToken head,
            IReadOnlyList<MatchResult<CSharpToken, CSharpTokenKind>> tails,
            int index,
            MatchResult<CSharpToken, CSharpTokenKind> tail,
            Node access,
            string form) {
            if (!IsSideEffectFreeReceiver(acc))
                throw GrammarError.Error(
                    $"Conditional access ('{form}') requires a side-effect-free receiver in the exported subset.",
                    tail.Tokens[0].Line, tail.Tokens[0].Col);
            var locatedAccess = LocatedNode(access, SpanOf(head, tail.Tokens[^1]));
            // The nodes the desugaring adds stand for the whole chain.
            var anchor = SpanOf(head, tails[^1].Tokens[^1]);
            var inner = FoldPostfixTails(locatedAccess, head, tails, index + 1);
            var comparedNull = LocatedNode(new Constant(null), anchor);
            var resultNull = LocatedNode(new Constant(null), anchor);
            // `recv != null ? member : null` rather than `recv == null ? null : member`:
            // the analysis classifies a Conditional from its *true* branch, so the null
            // constant must be the false branch or the result types (and root-extracts)
            // as the null branch instead of the member.
            return LocatedNode(new Conditional(
                LocatedNode(new Not(LocatedNode(new Equal(acc, comparedNull), anchor)), anchor),
                inner,
                resultNull), anchor);
        }

        /// <summary>True when evaluating <paramref name="node"/> twice cannot change
        /// observable behaviour — the condition under which re-evaluating a
        /// conditional-access receiver is sound. Mirrors the classification in
        /// <c>Poly.Interpretation.Analysis.Semantics.SideEffectAnalyzer</c>: member
        /// reads, arithmetic, comparisons and their operand shapes are pure;
        /// assignments, calls, indexers, allocations, control flow and suspension
        /// are not.</summary>
        private static bool IsSideEffectFreeReceiver(Node node) => node switch {
            Assignment or Invoke or IndexAccess or New or NewArray or TargetTypedNew
                or CollectionExpression or SwitchExpression or SuspendNode or Return or Await
                or WhileLoop or DoWhileLoop or ForLoop or ForEachLoop
                or IfStatement or SwitchStatement or ThrowStatement
                or TryCatchFinally or UsingStatement
                or BreakStatement or ContinueStatement or GotoStatement or LabelDeclaration or YieldStatement => false,
            _ => node.Children.All(IsSideEffectFreeReceiver),
        };

        private (Node Pattern, Node? Guard) FoldSwitchLabel(MatchResult<CSharpToken, CSharpTokenKind> label) {
            Node pattern;
            if (label.PatternName == "expr") {
                var expression = FoldExpr(Child(label, "expr"));
                pattern = expression is Variable { Name: "_", IsOut: false }
                    ? LocatedNode(new DiscardPattern(), LocationOf(label))
                    : expression;
            }
            else {
                pattern = FoldPattern(Child(label, "pattern"));
            }
            var guard = MaybeChild(label, "switch-when") is { } when
                ? FoldExpr(Child(when, "guard-expr"))
                : null;
            return (pattern, guard);
        }

        private IReadOnlyList<SwitchExpressionArm> FoldSwitchArms(
            MatchResult<CSharpToken, CSharpTokenKind>? armsMatch) {
            if (armsMatch is null)
                return [];
            var arms = new List<SwitchExpressionArm>();
            if (armsMatch.Children.Count == 0)
                return arms;
            arms.Add(FoldSwitchArm(armsMatch.Children[0]));
            foreach (var tail in armsMatch.Children.Skip(1))
                arms.Add(FoldSwitchArm(Child(tail, "switch-arm")));
            return arms;
        }

        private SwitchExpressionArm FoldSwitchArm(MatchResult<CSharpToken, CSharpTokenKind> arm) {
            var pattern = FoldPattern(Child(arm, "pattern"));
            var guard = MaybeChild(arm, "switch-when") is { } when
                ? FoldExpr(Child(when, "guard-expr"))
                : null;
            var value = FoldExpr(Child(arm, "expr"));
            return new SwitchExpressionArm(pattern, guard, value);
        }

        private Pattern FoldPattern(MatchResult<CSharpToken, CSharpTokenKind> match) {
            Pattern result = match.RuleName switch {
                "pattern" => FoldPattern(Child(match, "pattern-or")),
                "pattern-or" => FoldLogicalChain(match, "pattern-or-tail", LogicalPatternKind.Or),
                "pattern-and" => FoldLogicalChain(match, "pattern-and-tail", LogicalPatternKind.And),
                "pattern-not" => match.PatternName == "not"
                    ? new LogicalPattern(LogicalPatternKind.Not, FoldPattern(Child(match, "pattern-not")))
                    : FoldPattern(Child(match, "pattern-primary")),
                "pattern-primary" => FoldPatternPrimary(match),
                _ => throw new InvalidOperationException($"Cannot fold pattern rule '{match.RuleName}'.")
            };
            return (Pattern)LocatedNode(result, LocationOf(match));
        }

        private Pattern FoldLogicalChain(
            MatchResult<CSharpToken, CSharpTokenKind> match, string tailRule, LogicalPatternKind kind) {
            var left = FoldPattern(match.Children[0]);
            foreach (var tail in match.Children.Skip(1)) {
                if (!string.Equals(tail.RuleName, tailRule, StringComparison.Ordinal))
                    continue;
                var right = FoldPattern(tail.Children[0]);
                left = new LogicalPattern(kind, left, right);
            }
            return left;
        }

        private Pattern FoldPatternPrimary(MatchResult<CSharpToken, CSharpTokenKind> match) {
            switch (match.PatternName) {
                case "parenthesized":
                    return FoldPattern(Child(match, "pattern"));
                case "discard":
                    return new DiscardPattern();
                case "var": {
                        var name = Capture(match, "name");
                        return name == "_" ? new DiscardPattern() : new VarPattern(name);
                    }
                case "relational-lt":
                    return new RelationalPattern(RelationalPatternOperator.LessThan, FoldExpr(Child(match, "expr-shift")));
                case "relational-le":
                    return new RelationalPattern(RelationalPatternOperator.LessThanOrEqual, FoldExpr(Child(match, "expr-shift")));
                case "relational-gt":
                    return new RelationalPattern(RelationalPatternOperator.GreaterThan, FoldExpr(Child(match, "expr-shift")));
                case "relational-ge":
                    return new RelationalPattern(RelationalPatternOperator.GreaterThanOrEqual, FoldExpr(Child(match, "expr-shift")));
                case "list": {
                        var items = MaybeChild(match, "list-pattern-items");
                        if (items is null)
                            return new ListPattern([]);
                        var elements = new List<Pattern> { FoldListItem(items.Children[0]) };
                        foreach (var tail in items.Children.Skip(1))
                            elements.Add(FoldListItem(Child(tail, "list-pattern-item")));
                        return new ListPattern(elements);
                    }
                case "property":
                    return new PropertyPattern(null, null, FoldPropertyClause(Child(match, "property-clause")));
                case "property-var":
                    return new PropertyPattern(null, PatternName(match), FoldPropertyClause(Child(match, "property-clause")));
                case "type-property":
                    return new PropertyPattern(FoldType(Child(match, "type")), null, FoldPropertyClause(Child(match, "property-clause")));
                case "type-property-var":
                    return new PropertyPattern(FoldType(Child(match, "type")), PatternName(match), FoldPropertyClause(Child(match, "property-clause")));
                case "type-decl":
                    return new TypePattern(FoldType(Child(match, "type")), PatternName(match));
                case "type-only":
                    return new TypePattern(FoldType(Child(match, "type")));
                case "constant":
                    return new ConstantPattern(FoldPatternConstant(Child(match, "pattern-constant")));
                default:
                    throw new InvalidOperationException($"Cannot fold pattern-primary '{match.PatternName}'.");
            }
        }

        private Node FoldPatternConstant(MatchResult<CSharpToken, CSharpTokenKind> constant) {
            switch (constant.PatternName) {
                case "number": {
                        var token = CapturedToken(constant, "value");
                        return new Constant(TryFoldNumber(token.Text) switch {
                            FoldedNumber folded => folded.Value,
                            NumberOutOfRange => throw GrammarError.Error(
                                $"Numeric literal '{token.Text}' is outside the supported range or malformed.",
                                token.Line, token.Col),
                        });
                    }
                case "string":
                    return new Constant(Capture(constant, "value"));
                case "char": {
                        var value = Capture(constant, "value");
                        if (value.Length != 1) {
                            var token = CapturedToken(constant, "value");
                            throw GrammarError.Error("Char literal must contain exactly one UTF-16 code unit.", token.Line, token.Col);
                        }
                        return new Constant(value[0]);
                    }
                case "true":
                    return new Constant(true);
                case "false":
                    return new Constant(false);
                case "null":
                    return new Constant(null);
                case "negative": {
                        var token = CapturedToken(constant, "value");
                        var digits = token.Text.Replace("_", "", StringComparison.Ordinal);
                        if (digits == "2147483648")
                            return new Constant(int.MinValue);
                        if (digits == "9223372036854775808")
                            return new Constant(long.MinValue);
                        var value = TryFoldNumber(token.Text) switch {
                            FoldedNumber folded => folded.Value,
                            NumberOutOfRange => throw GrammarError.Error(
                                $"Numeric literal '-{token.Text}' is outside the supported range or malformed.",
                                token.Line, token.Col),
                        };
                        return LocatedNode(new UnaryMinus(new Constant(value)), LocationOf(constant));
                    }
                case "qualified": {
                        var full = Capture(constant, "head") + "." + FoldName(Child(constant, "name"));
                        var parts = full.Split('.', StringSplitOptions.RemoveEmptyEntries);
                        Node expression = new Variable(parts[0]);
                        for (var i = 1; i < parts.Length; i++)
                            expression = new Member(expression, parts[i]);
                        return LocationOf(constant) is { } location ? LocatedNode(expression, location) : expression;
                    }
                default:
                    throw new InvalidOperationException($"Cannot fold pattern constant '{constant.PatternName}'.");
            }
        }

        private static string? PatternName(MatchResult<CSharpToken, CSharpTokenKind> match) {
            if (!HasCapture(match, "name"))
                return null;
            var name = Capture(match, "name");
            return name == "_" ? null : name;
        }

        private Pattern FoldListItem(MatchResult<CSharpToken, CSharpTokenKind> item) {
            switch (item.PatternName) {
                case "slice":
                    return (Pattern)LocatedNode(new SlicePattern(null), LocationOf(item));
                case "element":
                    return FoldPattern(Child(item, "pattern"));
                case "slice-var": {
                        var inner = FoldPattern(Child(item, "pattern"));
                        if (inner is VarPattern varPattern)
                            return (Pattern)LocatedNode(new SlicePattern(varPattern.VariableName), LocationOf(item));
                        if (inner is DiscardPattern)
                            return (Pattern)LocatedNode(new SlicePattern(null), LocationOf(item));
                        var token = item.Tokens.Count > 0 ? item.Tokens[0] : Current;
                        throw GrammarError.Error(
                            "A slice pattern only supports '..' or '.. var name' in the exported C# subset.",
                            token.Line, token.Col);
                    }
                default:
                    throw new InvalidOperationException($"Cannot fold list pattern item '{item.PatternName}'.");
            }
        }

        private IReadOnlyList<PatternProperty> FoldPropertyClause(MatchResult<CSharpToken, CSharpTokenKind> clause) {
            var list = MaybeChild(clause, "property-list");
            if (list is null)
                return [];
            var properties = new List<PatternProperty> { FoldPropertyPattern(list.Children[0]) };
            foreach (var tail in list.Children.Skip(1))
                properties.Add(FoldPropertyPattern(Child(tail, "property-pattern")));
            return properties;
        }

        private PatternProperty FoldPropertyPattern(MatchResult<CSharpToken, CSharpTokenKind> property) =>
            new(FoldName(Child(property, "name")), FoldPattern(Child(property, "pattern")));

        private Node FoldPrimary(MatchResult<CSharpToken, CSharpTokenKind> match) {
            switch (match.PatternName) {
                case "number": {
                        var token = CapturedToken(match, "value");
                        return new Constant(TryFoldNumber(token.Text) switch {
                            FoldedNumber folded => folded.Value,
                            NumberOutOfRange => throw GrammarError.Error(
                                $"Numeric literal '{token.Text}' is outside the supported range or malformed.",
                                token.Line, token.Col),
                        });
                    }
                case "string":
                    return new Constant(Capture(match, "value"));
                case "interpolated":
                    return FoldInterpolatedString(CapturedToken(match, "value"));
                case "char": {
                        var value = Capture(match, "value");
                        if (value.Length != 1) {
                            var token = CapturedToken(match, "value");
                            throw GrammarError.Error("Char literal must contain exactly one UTF-16 code unit.", token.Line, token.Col);
                        }
                        return new Constant(value[0]);
                    }
                case "true":
                    return new Constant(true);
                case "false":
                    return new Constant(false);
                case "null":
                    return new Constant(null);
                case "ident": {
                        var token = CapturedToken(match, "name");
                        if (!token.AtPrefixed && CSharpGrammar.IsContextualKeyword(token.Text))
                            throw GrammarError.Error(
                                $"Contextual keyword '{token.Text}' is not an expression identifier here.",
                                token.Line, token.Col);
                        return new Variable(token.Text) { Location = LocationOf(match) };
                    }
                case "this":
                    return new ThisReference();
                case "base":
                    return new BaseConstructorInvocationNode([]);
                case "parenthesized":
                    return FoldExpr(match.Children[0]);
                case "cast":
                    return new TypeCast(FoldExpr(match.Children[1]), FoldType(match.Children[0]));
                case "typeof":
                    // The operand is a type, so it folds as one: a bare spelling would lose the keyword and the
                    // writer would escape `decimal` as an identifier. The tree states the platform's definition.
                    return new TypeOf(FoldType(match.Children[0]));
                case "default-typed":
                    return new Default(FoldType(match.Children[0]));
                case "default-bare":
                    return new Default();
                case "new-target":
                    return new TargetTypedNew([.. FoldArgList(match.Children[0])]);
                case "collection":
                    return new CollectionExpression(FoldCollectionElements(
                        MaybeChild(match, "collection-list")));
                case "new":
                    return new New(FoldType(match.Children[0]), [.. FoldArgList(match.Children[1])]);
                case "new-array":
                    return new NewArray(FoldType(match.Children[0]), FoldExpr(match.Children[1]));
                case "checked-invoke": {
                        var arguments = FoldArgList(match.Children[0]);
                        if (arguments.Count == 1 && arguments[0] is TypeCast cast)
                            return new TypeCast(cast.Operand, cast.TargetTypeReference, isChecked: true);
                        var token = match.Tokens.Count > 0 ? match.Tokens[0] : Current;
                        throw GrammarError.Error(
                            "Only a cast inside checked(...) is supported by the exported C# subset.",
                            token.Line, token.Col);
                    }
                case "unchecked-invoke": {
                        var arguments = FoldArgList(match.Children[0]);
                        if (arguments.Count == 1 && arguments[0] is TypeCast cast)
                            return new TypeCast(cast.Operand, cast.TargetTypeReference, isChecked: false);
                        if (arguments.Count == 1)
                            return arguments[0];
                        var token = match.Tokens.Count > 0 ? match.Tokens[0] : Current;
                        throw GrammarError.Error(
                            "An unchecked expression takes exactly one argument.",
                            token.Line, token.Col);
                    }
                case "anonymous-object":
                    return new AnonymousObjectCreation(FoldAnonymousMembers(match.Children[0]));
                case "lambda-ident": {
                        var parameter = new Parameter(Capture(match, "param"));
                        var body = FoldExpr(match.Children[^1]);
                        return new Lambda([parameter], body);
                    }
                case "lambda-parens":
                    return new Lambda(FoldLambdaParams(MaybeChild(match, "lambda-param-list")), FoldExpr(match.Children[^1]));
                case "lambda-block-ident": {
                        var parameter = new Parameter(Capture(match, "param"));
                        return new Lambda([parameter], FoldBlock(Child(match, "block")));
                    }
                case "lambda-block-parens":
                    return new Lambda(FoldLambdaParams(MaybeChild(match, "lambda-param-list")), FoldBlock(Child(match, "block")));
                case "generic-name": {
                        var name = Capture(match, "name");
                        var arguments = FoldTypeArgs(Child(match, "type-args"));
                        return new NamedTypeReference(name, TypeArguments: arguments);
                    }
                case "out-var": {
                        var variable = new Variable(Capture(match, "name")) {
                            IsOut = true,
                            OutVar = true,
                            Location = LocationOf(match),
                        };
                        if (_outScopes.Count == 0)
                            throw Error("An 'out var' declaration is only supported inside a block in the exported subset.");
                        _outScopes.Peek().Add(variable);
                        return variable;
                    }
                case "out-ident":
                    return new Variable(Capture(match, "name")) { IsOut = true, Location = LocationOf(match) };
                case "out-typed": {
                        var variable = new Variable(Capture(match, "name")) {
                            IsOut = true,
                            OutVar = false,
                            OutType = FoldType(match.Children[0]),
                            Location = LocationOf(match),
                        };
                        if (_outScopes.Count == 0)
                            throw Error("An 'out' declaration is only supported inside a block in the exported subset.");
                        _outScopes.Peek().Add(variable);
                        return variable;
                    }
                case "arg-ref":
                    throw ModifierRefusal(match, "ref", "arguments");
                case "arg-in":
                    throw ModifierRefusal(match, "in", "arguments");
                case "arg-ref-readonly":
                    throw ModifierRefusal(match, "ref readonly", "arguments");
                case "arg-scoped":
                    throw ModifierRefusal(match, "scoped", "arguments");
                case "type-keyword":
                    return FoldTypeCore(match.Children[0]);
                default:
                    throw new InvalidOperationException($"Cannot fold primary '{match.PatternName}'.");
            }
        }

        /// <summary>
        /// Folds <c>$"…"</c> from its raw token body into literal segments and
        /// expression holes. <c>{{</c>/<c>}}</c> are literal braces; every hole
        /// expression is parsed with the same <c>expr</c> rule the rest of the
        /// reader uses, so a hole is a real expression node. Anything the hole
        /// parser cannot consume whole — format specifiers (<c>{x:N2}</c>),
        /// alignment (<c>{x,10}</c>), tuples — fails closed with a positioned error
        /// instead of folding to a wrong shape.
        /// </summary>
        private Node FoldInterpolatedString(CSharpToken token) {
            var raw = token.Text;
            var literals = new List<string>();
            var holes = new List<Poly.AbstractSyntax.Nodes.Expression>();
            var literal = new StringBuilder();
            var i = 0;
            while (i < raw.Length) {
                var ch = raw[i];
                if (ch == '{') {
                    if (i + 1 < raw.Length && raw[i + 1] == '{') {
                        literal.Append('{');
                        i += 2;
                        continue;
                    }
                    literals.Add(literal.ToString());
                    literal.Clear();
                    var holeStart = i + 1;
                    var holeEnd = FindInterpolationHoleEnd(raw, holeStart);
                    if (holeEnd < 0)
                        throw GrammarError.Error("Unterminated interpolation hole.", token.Line, token.Col);
                    holes.Add(ReadInterpolationHole(raw[holeStart..holeEnd], token, holeStart));
                    i = holeEnd + 1;
                    continue;
                }
                if (ch == '}') {
                    if (i + 1 < raw.Length && raw[i + 1] == '}') {
                        literal.Append('}');
                        i += 2;
                        continue;
                    }
                    throw GrammarError.Error(
                        "Unmatched '}' in interpolated string; a literal brace is written '}}'.",
                        token.Line, token.Col);
                }
                if (ch == '\\') {
                    var position = CSharpTokenizer.PositionAt(raw, i, token.Line, token.Col + 2);
                    var escaped = CSharpTokenizer.DecodeEscapeAt(raw, i, position.Line, position.Column);
                    literal.Append(escaped.Value);
                    i = escaped.Next;
                    continue;
                }
                literal.Append(ch);
                i++;
            }
            literals.Add(literal.ToString());
            return new InterpolatedString(literals, holes);
        }

        /// <summary>Index of the <c>}</c> that closes a hole opened at
        /// <paramref name="start"/>, or -1. The plain exported form does not admit
        /// quotes inside a hole, so one returns -1 and the read fails closed rather
        /// than folding a string expression outside the subset. A char literal can
        /// (the writer prints holes verbatim), so it is skipped whole — otherwise a
        /// <c>'}'</c> inside it would end the hole early and break write→read.</summary>
        private static int FindInterpolationHoleEnd(string raw, int start) {
            var depth = 1;
            for (var i = start; i < raw.Length; i++) {
                var ch = raw[i];
                if (ch == '"' || (ch == '@' && i + 1 < raw.Length && raw[i + 1] == '"'))
                    return -1;
                if (ch == '\'') {
                    i++;
                    while (i < raw.Length && raw[i] != '\'') {
                        if (raw[i] == '\\')
                            i++;
                        i++;
                    }
                    continue;
                }
                if (ch == '{') depth++;
                else if (ch == '}' && --depth == 0) return i;
            }
            return -1;
        }

        private Poly.AbstractSyntax.Nodes.Expression ReadInterpolationHole(string holeText, CSharpToken token, int offsetInRaw) {
            var hole = CSharpTokenizer.PositionAt(token.Text, offsetInRaw, token.Line, token.Col + 2);
            if (holeText.Trim().Length == 0)
                throw GrammarError.Error("Empty interpolation hole '{}'.", hole.Line, hole.Column);
            var sub = new Parser(holeText, hole.Line, hole.Column);
            var folded = sub.FoldExpr(sub.Take("expr", "interpolation hole expression"));
            if (sub.Current.Kind != CSharpTokenKind.EndOfFile)
                throw GrammarError.Error(
                    $"Unsupported interpolation hole '{{{holeText}}}'; format specifiers and alignment are not part of the exported subset.",
                    sub.Current.Line, sub.Current.Col);
            return folded as Poly.AbstractSyntax.Nodes.Expression
                ?? throw GrammarError.Error(
                    $"Interpolation hole '{{{holeText}}}' is not a value expression.", hole.Line, hole.Column);
        }

        private union NumberFoldResult(FoldedNumber, NumberOutOfRange);

        private sealed record FoldedNumber(object Value);

        private sealed record NumberOutOfRange;

        /// <summary>The literal's value, or a case saying its spelling is out of the range of the type it denotes (an
        /// overflow the caller reports as a positioned error).</summary>
        private static NumberFoldResult TryFoldNumber(string text) {
            try {
                return new FoldedNumber(FoldNumber(text));
            }
            // LOCAL: the literal fold reports an out-of-range or malformed spelling by throwing; this entry turns it into a result.
            catch (Exception ex) when (ex is OverflowException or FormatException) {
                return new NumberOutOfRange();
            }
        }

        private static object FoldNumber(string text) {
            var clean = text.Replace("_", "", StringComparison.Ordinal);
            // A hex/binary literal never has a `.` or an exponent, and its `E`/`D`/`F`
            // letters are digits — so the radix path must run before the float checks.
            if (clean.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                || clean.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
                return FoldRadixNumber(clean[2..], clean[1] is 'x' or 'X' ? 16 : 2);
            if (clean.EndsWith('f') || clean.EndsWith('F')) {
                var value = float.Parse(clean[..^1], NumberStyles.Float, CultureInfo.InvariantCulture);
                if (float.IsInfinity(value))
                    throw new OverflowException();
                return value;
            }
            if (clean.EndsWith('m') || clean.EndsWith('M'))
                return decimal.Parse(clean[..^1], NumberStyles.Float, CultureInfo.InvariantCulture);
            if (clean.EndsWith('d') || clean.EndsWith('D')) {
                var value = double.Parse(clean[..^1], NumberStyles.Float, CultureInfo.InvariantCulture);
                if (double.IsInfinity(value))
                    throw new OverflowException();
                return value;
            }
            if (clean.EndsWith("UL", StringComparison.OrdinalIgnoreCase) || clean.EndsWith("LU", StringComparison.OrdinalIgnoreCase))
                return ulong.Parse(clean[..^2], NumberStyles.Integer, CultureInfo.InvariantCulture);
            if (clean.EndsWith('l') || clean.EndsWith('L')) {
                // C# §6.4.5.3: the L suffix picks long when the value fits, otherwise ulong.
                var magnitude = ulong.Parse(clean[..^1], NumberStyles.Integer, CultureInfo.InvariantCulture);
                if (magnitude <= long.MaxValue)
                    return (long)magnitude;
                return magnitude;
            }
            if (clean.EndsWith('u') || clean.EndsWith('U')) {
                // C# §6.4.5.3: the U suffix picks uint when the value fits, otherwise ulong.
                var magnitude = ulong.Parse(clean[..^1], NumberStyles.Integer, CultureInfo.InvariantCulture);
                if (magnitude <= uint.MaxValue)
                    return (uint)magnitude;
                return magnitude;
            }
            if (clean.Contains('.') || clean.Contains('e') || clean.Contains('E')) {
                var value = double.Parse(clean, NumberStyles.Float, CultureInfo.InvariantCulture);
                if (double.IsInfinity(value))
                    throw new OverflowException();
                return value;
            }
            // An unsuffixed integer literal takes the first type that holds it (C# §6.4.5.3):
            // int, uint, long, ulong — the same ladder as the radix path.
            if (int.TryParse(clean, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intValue))
                return intValue;
            if (clean.StartsWith('-')) {
                if (long.TryParse(clean, NumberStyles.Integer, CultureInfo.InvariantCulture, out var negativeValue))
                    return negativeValue;
                throw new OverflowException();
            }
            if (ulong.TryParse(clean, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unsignedValue))
                return SmallestIntegerType(unsignedValue);
            throw new OverflowException();
        }

        /// <summary>The first type in C#'s unsuffixed integer ladder that holds a non-negative magnitude:
        /// int, uint, long, ulong.</summary>
        private static object SmallestIntegerType(ulong value) =>
            value <= int.MaxValue ? (int)value
                : value <= uint.MaxValue ? (uint)value
                : value <= long.MaxValue ? (long)value
                : value;

        /// <summary>
        /// Folds the digits and suffix of a <c>0x</c>/<c>0b</c> literal. The tokenizer
        /// has already accepted the digit run, so a malformed value here is a
        /// conversion throw, never a silently wrong constant. Unsuffixed literals take
        /// the smallest C# integer type that holds them, so <c>0xFF</c> stays <c>int</c>.
        /// </summary>
        private static object FoldRadixNumber(string body, int radix) {
            var suffix = "";
            if (body.EndsWith("UL", StringComparison.OrdinalIgnoreCase)
                || body.EndsWith("LU", StringComparison.OrdinalIgnoreCase)) {
                suffix = "ul";
                body = body[..^2];
            }
            else if (body.EndsWith('u') || body.EndsWith('U')) {
                suffix = "u";
                body = body[..^1];
            }
            else if (body.EndsWith('l') || body.EndsWith('L')) {
                suffix = "l";
                body = body[..^1];
            }
            var value = Convert.ToUInt64(body, radix);
            return suffix switch {
                "ul" => value,
                "u" => value <= uint.MaxValue ? (object)(uint)value : value,
                "l" => value <= long.MaxValue ? (object)(long)value : value,
                _ => SmallestIntegerType(value),
            };
        }
    }
}