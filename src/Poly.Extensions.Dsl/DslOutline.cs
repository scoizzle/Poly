using System.Buffers;

using Poly.Grammar;

namespace Poly.Extensions.Dsl;

/// <summary>The document outline, or the tokenizer's positioned failure.</summary>
public union OutlineResult(DslOutline, ParseFailure);

/// <summary>
/// One member of a .poly document located by source span. Offsets are into the document text
/// the outline was built from; <see cref="EndOffset"/> is exclusive.
/// </summary>
public sealed record OutlineNode(
    string Kind,
    string Name,
    string Path,
    int StartOffset,
    int EndOffset,
    int StartLine,
    int EndLine,
    string Indent,
    bool Addressable,
    int OpenBrace,
    int CloseBrace,
    IReadOnlyList<OutlineNode> Children) {
    /// <summary>Set when this member shares a source line with a sibling, so a span edit would touch the neighbour.</summary>
    public int SharedLine { get; init; }
}

/// <summary>Why a <c>dsl</c> fragment cannot stand in for exactly one member.</summary>
internal enum SnippetFaultKind { Empty, UnexpectedClose, Unclosed, Multiple, BadToken }

/// <summary>Where a fragment fails, positioned relative to the fragment (1-based).</summary>
internal sealed record SnippetFault(SnippetFaultKind Kind, int Line, int Col, string? Detail = null);

/// <summary>How many declarations a fragment holds, and the fault that makes it unusable.</summary>
internal sealed record SnippetShape(int Declarations, SnippetFault? Fault);

/// <summary>
/// Token-driven outline of a .poly document: where each top-level declaration, entity member
/// and stage action starts and ends. It reads the tokenizer's source spans, so comments and
/// formatting stay exactly as the author wrote them. Containers are the document, entities and
/// stages; action, policy, enum, value and contract bodies are opaque.
/// </summary>
public sealed class DslOutline {
    private DslOutline(IReadOnlyList<OutlineNode> roots, IReadOnlyList<OutlineNode> declarations) {
        Roots = roots;
        Declarations = declarations;
    }

    public IReadOnlyList<OutlineNode> Roots { get; }

    /// <summary>
    /// Top-level declarations that are not edit-addressable members: a <c>function</c>, which has no block and
    /// is not a path target. Each node spans its <c>function</c> keyword, so a finding on the declaration has a
    /// position. They are not in <see cref="Roots"/>, so the edit surface and its sampler are unchanged.
    /// </summary>
    public IReadOnlyList<OutlineNode> Declarations { get; }

    public static DslOutline Build(string text) =>
        TryBuild(text) switch {
            DslOutline outline => outline,
            ParseFailure failure => throw failure.Error,
        };

    /// <summary>
    /// The failure-returning form of <see cref="Build"/>: the tokenizer's positioned error
    /// when the document does not lex, instead of throwing it past this entry.
    /// </summary>
    public static OutlineResult TryBuild(string text) {
        ArgumentNullException.ThrowIfNull(text);
        return DslTokenReader.TryReadAll(text) switch {
            TokenReadFailure failure => new ParseFailure(failure.Error),
            TokenList { Tokens: var tokens } => BuildOutline(text, tokens),
        };
    }

    private static OutlineResult BuildOutline(string text, List<DslToken> tokens) {
        _ = DropEndOfStream(tokens);
        using var builder = new Builder(text, tokens);
        var roots = builder.BuildDocument();
        return new DslOutline(roots, builder.Declarations);
    }

    /// <summary>The outline builder reads real tokens only; the reader's end-of-stream marker is not one.</summary>
    private static List<DslToken> DropEndOfStream(List<DslToken> tokens) {
        if (tokens.Count > 0 && tokens[^1].Kind == DslTokenKind.EndOfFile)
            tokens.RemoveAt(tokens.Count - 1);
        return tokens;
    }

    /// <summary>
    /// Finds the node for a domain element path (<c>Domain/Entity/Member…</c>). The outline spells
    /// paths with dots and the domain with slashes, so this walks by name segment and never
    /// compares the two spellings. Returns null when not even the first segment after the domain
    /// name is found.
    /// </summary>
    public OutlineNode? Locate(string domainPath) {
        ArgumentNullException.ThrowIfNull(domainPath);
        var segments = domainPath.Split('/');
        IReadOnlyList<OutlineNode> level = Roots;
        OutlineNode? found = null;
        foreach (var segment in segments.Skip(1)) {
            var next = level.FirstOrDefault(n =>
                string.Equals(n.Name, segment, StringComparison.Ordinal)
                && n.Kind is not ("domain" or "uses"));
            if (next is null) {
                // A top-level declaration the edit outline does not address (a `function`): its keyword still gives
                // a finding on it a position. Only tried for the first segment after the domain.
                if (found is null && Declarations.FirstOrDefault(n => string.Equals(n.Name, segment, StringComparison.Ordinal)) is { } declaration)
                    return declaration;
                break;
            }
            found = next;
            level = next.Children;
        }
        return found;
    }

    /// <summary>
    /// Checks that an edit fragment is exactly one balanced declaration. A member fragment must
    /// start at a member (or, with <paramref name="topLevel"/>, at a top-level declaration); the
    /// returned positions are relative to the fragment, so they are never document lines.
    /// </summary>
    internal static SnippetShape Inspect(string fragment, bool topLevel) {
        return DslTokenReader.TryReadAll(fragment) switch {
            TokenReadFailure failure =>
                new SnippetShape(0, new SnippetFault(SnippetFaultKind.BadToken, 0, 0, failure.Error.Message)),
            TokenList { Tokens: var tokens } => Inspect(fragment, DropEndOfStream(tokens), topLevel),
        };

        static SnippetShape Inspect(string fragment, List<DslToken> tokens, bool topLevel) {
            using var builder = new Builder(fragment, tokens);
            return builder.InspectFragment(topLevel);
        }
    }

    /// <summary>Every node, depth first.</summary>
    public IEnumerable<OutlineNode> All() {
        var stack = new Stack<OutlineNode>(Roots.Reverse());
        while (stack.Count > 0) {
            var node = stack.Pop();
            yield return node;
            foreach (var child in node.Children.Reverse())
                stack.Push(child);
        }
    }

    /// <summary>
    /// Finds an addressable member by dotted path. Null with an error code and message when the
    /// path does not exist, names a member that cannot be targeted, or shares its line.
    /// </summary>
    public OutlineNode? Find(string path, out string? errorCode, out string? error) {
        errorCode = null;
        error = null;
        var node = All().FirstOrDefault(n => string.Equals(n.Path, path, StringComparison.Ordinal));
        if (node is null) {
            errorCode = "EDIT_PATH_NOT_FOUND";
            error = $"No member '{path}'." + NearMisses(path);
            return null;
        }

        if (!node.Addressable) {
            errorCode = "EDIT_NOT_ADDRESSABLE";
            error = $"'{path}' cannot be edited by path.";
            return null;
        }

        if (node.SharedLine > 0) {
            errorCode = "EDIT_NOT_ADDRESSABLE";
            error = $"'{path}' shares line {node.SharedLine} with another member; put each member on its own line first.";
            return null;
        }

        return node;
    }

    public OutlineNode? FindContainer(string path) =>
        All().FirstOrDefault(n => string.Equals(n.Path, path, StringComparison.Ordinal) && n.OpenBrace >= 0);

    public string NearMisses(string path) {
        var wanted = path.Split('.')[^1];
        var near = All()
            .Where(n => n.Addressable && n.Path.Length > 0
                && (n.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase)
                    || n.Path.Contains(wanted, StringComparison.OrdinalIgnoreCase)
                    || wanted.Contains(n.Name, StringComparison.OrdinalIgnoreCase)))
            .Select(n => n.Path)
            .Take(5)
            .ToList();
        if (near.Count == 0)
            near = All().Where(n => n.Addressable).Select(n => n.Path).Take(8).ToList();
        return near.Count == 0 ? "" : $" Did you mean: {string.Join(", ", near)}?";
    }

    private sealed class Builder(string text, List<DslToken> tokens) : IDisposable {
        private static readonly HashSet<string> TopKinds = ["entity", "enum", "value", "contract", "view", "port", "seed"];

        private readonly int[] _match = MatchBraces(tokens);

        public void Dispose() => ArrayPool<int>.Shared.Return(_match);

        /// <summary>Top-level declarations outside the edit surface; <see cref="BuildDocument"/> records them here.</summary>
        public List<OutlineNode> Declarations { get; } = [];

        public IReadOnlyList<OutlineNode> BuildDocument() {
            var nodes = new List<OutlineNode>();
            var i = 0;
            while (i < tokens.Count) {
                var t = tokens[i];
                if (t.Kind == DslTokenKind.Domain && i + 1 < tokens.Count) {
                    nodes.Add(Make("domain", Label(tokens[i + 1]), "$domain", i, i + 1, false, -1, -1, []));
                    i += 2;
                    continue;
                }

                if (t.Kind == DslTokenKind.Uses
                    && DslSyntaxTree.TryReadUse(tokens, i, out var usesId, out _, out var usesEnd)) {
                    // The span covers the version tokens too, so a whole-line edit of a versioned
                    // uses line leaves no ` v1` remnant behind.
                    nodes.Add(Make("uses", usesId, "uses:" + usesId, i, usesEnd - 1, true, -1, -1, []));
                    i = usesEnd;
                    continue;
                }

                if (t.Kind == DslTokenKind.Public && i + 2 < tokens.Count
                    && (tokens[i + 1].Kind == DslTokenKind.Entity
                        || tokens[i + 1].Kind == DslTokenKind.Enum
                        || DslGrammar.IsValueWord(tokens[i + 1])
                        || (tokens[i + 1].Kind == DslTokenKind.Identifier && (tokens[i + 1].TextEquals("view") || tokens[i + 1].TextEquals("port") || tokens[i + 1].TextEquals("seed"))))) {
                    i = MarkedTop(i, nodes);
                    continue;
                }

                if (IsNameColon(i)) {
                    i = TopLevel(i, nodes);
                    continue;
                }

                if (TryTopLevelStart(i, out var topKind, out _) && topKind == "function" && i + 1 < tokens.Count) {
                    // A function has an expression body, not a block, so it is no edit target; its keyword is
                    // recorded instead. The scan continues after the parameter list, whose `name: Type` pairs
                    // would otherwise read as top-level declarations.
                    Declarations.Add(Make("function", Label(tokens[i + 1]), Label(tokens[i + 1]), i, i, false, -1, -1, []));
                    i = AfterParameterList(i + 1);
                    continue;
                }

                i++;
            }

            MarkSharedLines(nodes);
            return nodes;
        }

        /// <summary>
        /// The token after the parameter list of the function named at <paramref name="name"/>, or the name itself
        /// when the list is missing or never closed, so a broken signature hides none of what follows it.
        /// </summary>
        private int AfterParameterList(int name) {
            if (name + 1 >= tokens.Count || tokens[name + 1].Kind != DslTokenKind.LParen)
                return name;
            var close = tokens.FindIndex(name + 2, t => t.Kind == DslTokenKind.RParen);
            return close < 0 ? name : close + 1;
        }

        /// <summary>
        /// One balanced declaration, with positions relative to the fragment. The fault with the
        /// earliest offset wins, so a stray <c>'}'</c> is reported before a later second
        /// declaration, and a fragment that starts inside a block is empty rather than a member.
        /// </summary>
        public SnippetShape InspectFragment(bool topLevel) {
            var unmatchedClose = -1;
            var open = new Stack<int>();
            for (var k = 0; k < tokens.Count; k++) {
                if (tokens[k].Kind == DslTokenKind.LBrace)
                    open.Push(k);
                else if (tokens[k].Kind == DslTokenKind.RBrace) {
                    if (open.Count == 0) {
                        unmatchedClose = k;
                        break;
                    }
                    open.Pop();
                }
            }

            var starts = ScanDeclarations(topLevel);
            var faults = new List<(int Offset, SnippetFault Fault)>();
            if (unmatchedClose >= 0)
                faults.Add((tokens[unmatchedClose].Start, Fault(SnippetFaultKind.UnexpectedClose, unmatchedClose)));
            if (open.Count > 0) {
                var unclosed = open.Min();
                faults.Add((tokens[unclosed].Start, Fault(SnippetFaultKind.Unclosed, unclosed)));
            }
            if (starts.Count > 1)
                faults.Add((tokens[starts[1]].Start, Fault(SnippetFaultKind.Multiple, starts[1])));

            if (faults.Count > 0)
                return new SnippetShape(starts.Count, faults.MinBy(f => f.Offset).Fault);

            if (starts.Count == 0 || starts[0] != 0)
                return new SnippetShape(starts.Count, new SnippetFault(SnippetFaultKind.Empty, 0, 0));

            return new SnippetShape(starts.Count, null);

            SnippetFault Fault(SnippetFaultKind kind, int index) =>
                new(kind, tokens[index].Line, tokens[index].Col);
        }

        /// <summary>
        /// The token index of each declaration start. A header <c>require</c>/<c>when</c> extends
        /// the declaration it follows (as in <see cref="Members"/>), and a matched brace block is
        /// skipped wholesale so a body never counts as a second declaration.
        /// </summary>
        private List<int> ScanDeclarations(bool topLevel) {
            var starts = new List<int>();
            int? currentStart = null;
            var currentKind = "";
            var blockSeen = false;
            var paren = 0;
            var i = 0;
            while (i < tokens.Count) {
                var t = tokens[i];

                // Inside a parameter list nothing can start a declaration: `(book: Book)` is
                // not a member, and its colon would otherwise read as one.
                if (t.Kind == DslTokenKind.LParen) {
                    paren++;
                    i++;
                    continue;
                }

                if (t.Kind == DslTokenKind.RParen) {
                    if (paren > 0) paren--;
                    i++;
                    continue;
                }

                if (paren > 0) {
                    i++;
                    continue;
                }

                if (t.Kind == DslTokenKind.LBrace && _match[i] >= 0) {
                    blockSeen = true;
                    i = _match[i] + 1;
                    continue;
                }

                var inHeader = currentStart is not null
                    && currentKind is "action" or "policy" or "stage" && !blockSeen;

                string kind;
                int skip;
                var start = topLevel
                    ? TryTopLevelStart(i, out kind, out skip)
                    : TryMemberStart(i, currentKind, inHeader, out kind, out _, out skip);

                if (start) {
                    starts.Add(i);
                    currentStart = i;
                    currentKind = kind;
                    blockSeen = false;
                    paren = 0;
                    i += skip;
                    continue;
                }

                i++;
            }

            return starts;
        }

        private bool TryTopLevelStart(int i, out string kind, out int skip) {
            kind = "";
            skip = 0;
            var t = tokens[i];
            if (t.Kind == DslTokenKind.Domain && i + 1 < tokens.Count) {
                kind = "domain";
                skip = 2;
                return true;
            }

            if (t.Kind == DslTokenKind.Uses
                && DslSyntaxTree.TryReadUse(tokens, i, out _, out _, out var usesEnd)) {
                kind = "uses";
                skip = usesEnd - i;
                return true;
            }

            if (t.Kind == DslTokenKind.Public && i + 2 < tokens.Count
                && (tokens[i + 1].Kind == DslTokenKind.Entity
                    || tokens[i + 1].Kind == DslTokenKind.Enum
                    || DslGrammar.IsValueWord(tokens[i + 1])
                    || (tokens[i + 1].Kind == DslTokenKind.Identifier && (tokens[i + 1].TextEquals("view") || tokens[i + 1].TextEquals("port") || tokens[i + 1].TextEquals("seed"))))) {
                kind = tokens[i + 1].Kind == DslTokenKind.Entity ? "entity"
                    : tokens[i + 1].Kind == DslTokenKind.Enum ? "enum"
                    : tokens[i + 1].Kind == DslTokenKind.Identifier && tokens[i + 1].TextEquals("port") ? "port"
                    : tokens[i + 1].Kind == DslTokenKind.Identifier && tokens[i + 1].TextEquals("seed") ? "seed"
                    : tokens[i + 1].Kind == DslTokenKind.Identifier ? "view"
                    : "value";
                skip = 3;
                return true;
            }

            // A top-level `function` declaration starts with the word and is not the legacy
            // `function: entity` name form (mirrors DomainResolver.IsFunctionDeclarationStart).
            if (t.Kind == DslTokenKind.Identifier
                && t.TextEquals("function")
                && !(i + 1 < tokens.Count && tokens[i + 1].Kind == DslTokenKind.Colon)) {
                kind = "function";
                skip = 2;
                return true;
            }

            if (IsNameColon(i)) {
                kind = "member";
                skip = 2;
                return true;
            }

            return false;
        }

        /// <summary>A node label: an identifier's name; any other token (number, string, punctuation) by its source slice, never decoded as a word.</summary>
        private static string Label(DslToken token) =>
            token.Kind == DslTokenKind.Identifier ? token.Name() : token.Span.ToString();

        private int TopLevel(int start, List<OutlineNode> nodes) {
            // TopLevel starts at IsNameColon, so the name is an identifier; the kind word is unchecked.
            var name = tokens[start].Name();
#pragma warning disable POLYTOK002 // reviewed unchecked-kind read (G-13c)
            var word = start + 2 < tokens.Count ? DslTokenText.Word(tokens[start + 2]) : "";
#pragma warning restore POLYTOK002
            var kind = TopKinds.Contains(word) ? word : "unknown";
            var end = start + 1;
            var open = -1;
            var close = -1;
            var j = start + 2;
            var paren = 0;
            for (; j < tokens.Count; j++) {
                var t = tokens[j];
                if (t.Kind == DslTokenKind.LParen) paren++;
                else if (t.Kind == DslTokenKind.RParen) paren--;
                else if (paren == 0 && t.Kind == DslTokenKind.LBrace) {
                    open = j;
                    close = _match[j] >= 0 ? _match[j] : tokens.Count - 1;
                    end = close;
                    j = close + 1;
                    break;
                }
                else if (paren == 0 && EndsHeader(j))
                    break;
                end = j;
            }

            var children = open >= 0 && kind is "entity" ? Members(open, close, name) : [];
            nodes.Add(Make(kind, name, name, start, end, true, open, close, children));
            return j;
        }

        /// <summary>
        /// Whether the token starts the next declaration. <c>function</c> is also a legal name inside a header (a
        /// contract's source, a bound action), so it counts only as <c>function Name(</c>.
        /// </summary>
        private bool EndsHeader(int i) =>
            TryTopLevelStart(i, out var kind, out _)
            && (kind != "function"
                || (i + 2 < tokens.Count
                    && tokens[i + 1].Kind == DslTokenKind.Identifier
                    && tokens[i + 2].Kind == DslTokenKind.LParen));

        private int MarkedTop(int start, List<OutlineNode> nodes) {
            var kind = tokens[start + 1].Kind == DslTokenKind.Enum ? "enum" : tokens[start + 1].Name();
            var name = Label(tokens[start + 2]);
            var end = start + 2;
            var open = -1;
            var close = -1;
            var j = start + 3;
            var paren = 0;
            for (; j < tokens.Count; j++) {
                var t = tokens[j];
                if (t.Kind == DslTokenKind.LParen) paren++;
                else if (t.Kind == DslTokenKind.RParen) paren--;
                else if (paren == 0 && t.Kind == DslTokenKind.LBrace) {
                    open = j;
                    close = _match[j] >= 0 ? _match[j] : tokens.Count - 1;
                    end = close;
                    j = close + 1;
                    break;
                }
                else if (paren == 0 && (IsNameColon(j) || tokens[j].Kind == DslTokenKind.Public))
                    break;
                end = j;
            }

            var children = open >= 0 && kind == "entity" ? Members(open, close, name) : [];
            nodes.Add(Make(kind, name, name, start, end, true, open, close, children));
            return j;
        }

        private List<OutlineNode> Members(int open, int close, string parentPath) {
            var members = new List<OutlineNode>();
            int? currentStart = null;
            var currentKind = "";
            var currentName = "";
            var currentEnd = 0;
            var currentOpen = -1;
            var currentClose = -1;
            var currentBlockSeen = false;
            var paren = 0;

            void Flush() {
                if (currentStart is not { } s)
                    return;
                var named = currentKind is not "unnamed";
                var path = $"{parentPath}.{currentName}";
                var children = currentKind == "stage" && currentOpen >= 0
                    ? Members(currentOpen, currentClose, path)
                    : [];
                members.Add(Make(currentKind, currentName, path, s, currentEnd, named, currentOpen, currentClose, children));
                currentStart = null;
                currentOpen = -1;
                currentClose = -1;
                currentBlockSeen = false;
            }

            var i = open + 1;
            while (i < close) {
                var t = tokens[i];
                if (t.Kind == DslTokenKind.LParen) { paren++; Extend(i); i++; continue; }
                if (t.Kind == DslTokenKind.RParen) { paren--; Extend(i); i++; continue; }
                if (paren > 0) { Extend(i); i++; continue; }

                if (t.Kind == DslTokenKind.LBrace) {
                    var m = _match[i] >= 0 ? _match[i] : close;
                    if (currentStart is not null && !currentBlockSeen) {
                        currentBlockSeen = true;
                        currentOpen = i;
                        currentClose = m;
                    }
                    currentEnd = Math.Max(currentEnd, m);
                    i = m + 1;
                    continue;
                }

                if (TryMemberStart(i, currentKind, currentStart is not null && currentKind is "action" or "policy" or "stage" && !currentBlockSeen,
                        out var kind, out var name, out var skip)) {
                    Flush();
                    currentStart = i;
                    currentKind = kind;
                    currentName = name;
                    currentEnd = i + skip - 1;
                    currentBlockSeen = false;
                    i += skip;
                    continue;
                }

                Extend(i);
                i++;
            }

            Flush();
            return members;

            void Extend(int idx) {
                if (currentStart is not null)
                    currentEnd = Math.Max(currentEnd, idx);
            }
        }

        private bool TryMemberStart(int i, string currentKind, bool inHeader, out string kind, out string name, out int skip) {
            kind = "";
            name = "";
            skip = 0;
            var t = tokens[i];

            if (!inHeader && t.Kind is DslTokenKind.When or DslTokenKind.Require or DslTokenKind.Entry or DslTokenKind.Exit) {
                kind = "unnamed";
                name = t.Name();
                skip = 1;
                return true;
            }

            if (t.Kind == DslTokenKind.Public && i + 2 < tokens.Count && tokens[i + 1].Kind == DslTokenKind.Action) {
                kind = "action";
                name = Label(tokens[i + 2]);
                skip = 3;
                return true;
            }

            var isPrimitiveName = t.Kind is DslTokenKind.Text or DslTokenKind.NumberType or DslTokenKind.BooleanType;
            if ((t.Kind == DslTokenKind.Identifier || isPrimitiveName)
                && i + 1 < tokens.Count && tokens[i + 1].Kind == DslTokenKind.Colon) {
                name = t.Name();
                skip = 2;
                var third = i + 2 < tokens.Count ? tokens[i + 2] : default;
                kind = third.Kind switch {
                    DslTokenKind.Stage => "stage",
                    DslTokenKind.Action or DslTokenKind.When or DslTokenKind.Require or DslTokenKind.LBrace => "action",
                    DslTokenKind.Policy => "policy",
                    DslTokenKind.Many or DslTokenKind.One or DslTokenKind.Owned => "navigation",
                    _ => "property",
                };
                return true;
            }

            if (t.Kind == DslTokenKind.Identifier && i + 1 < tokens.Count && tokens[i + 1].Kind == DslTokenKind.LParen
                && !LooksLikeAnnotationCall(i)) {
                var depth = 0;
                for (var j = i + 1; j < tokens.Count; j++) {
                    if (tokens[j].Kind == DslTokenKind.LParen) depth++;
                    else if (tokens[j].Kind == DslTokenKind.RParen && --depth == 0) {
                        if (j + 1 < tokens.Count && tokens[j + 1].Kind == DslTokenKind.Colon) {
                            kind = "action";
                            name = t.Name();
                            skip = 1;
                            return true;
                        }
                        break;
                    }
                }
            }

            return false;
        }

        private bool LooksLikeAnnotationCall(int i) {
            if (i + 2 >= tokens.Count)
                return true;
            return tokens[i + 2].Kind is DslTokenKind.StringLiteral or DslTokenKind.Number
                or DslTokenKind.True or DslTokenKind.False or DslTokenKind.Null or DslTokenKind.RParen;
        }

        private bool IsNameColon(int i) =>
            tokens[i].Kind == DslTokenKind.Identifier
            && i + 1 < tokens.Count && tokens[i + 1].Kind == DslTokenKind.Colon;

        private static readonly string[] SpaceIndents = BuildIndents(' ');
        private static readonly string[] TabIndents = BuildIndents('\t');

        private static string[] BuildIndents(char ch) {
            var indents = new string[17];
            for (var i = 0; i < indents.Length; i++)
                indents[i] = new string(ch, i);
            return indents;
        }

        private OutlineNode Make(
            string kind, string name, string path, int firstToken, int lastToken,
            bool addressable, int open, int close, IReadOnlyList<OutlineNode> children) {
            var first = tokens[firstToken];
            var last = tokens[Math.Min(lastToken, tokens.Count - 1)];
            var end = last.Start + last.Length;
            var lineEnd = last.Line;
            for (var k = last.Start; k < end; k++)
                if (text[k] == '\n') lineEnd++;
            var lineStart = first.Start;
            while (lineStart > 0 && text[lineStart - 1] is not ('\n' or '\r'))
                lineStart--;
            var indentEnd = lineStart;
            var allSpaces = true;
            var allTabs = true;
            while (indentEnd < text.Length && text[indentEnd] is ' ' or '\t') {
                if (text[indentEnd] == ' ')
                    allTabs = false;
                else
                    allSpaces = false;
                indentEnd++;
            }
            var indentLength = indentEnd - lineStart;
            var indent = indentLength < SpaceIndents.Length
                ? allSpaces ? SpaceIndents[indentLength] : allTabs ? TabIndents[indentLength] : text[lineStart..indentEnd]
                : text[lineStart..indentEnd];
            return new OutlineNode(
                kind, name, path, first.Start, end, first.Line, lineEnd,
                indent, addressable,
                open >= 0 ? tokens[open].Start : -1,
                close >= 0 ? tokens[close].Start : -1,
                children);
        }

        private static void MarkLines(List<OutlineNode> siblings) {
            for (var i = 0; i < siblings.Count; i++) {
                var node = siblings[i];
                if (node.Children is List<OutlineNode> children)
                    MarkLines(children);
                var shared = 0;
                if (i > 0 && siblings[i - 1].EndLine == node.StartLine)
                    shared = node.StartLine;
                else if (i + 1 < siblings.Count && siblings[i + 1].StartLine == node.EndLine)
                    shared = node.EndLine;
                if (shared != 0)
                    siblings[i] = node with { SharedLine = shared };
            }
        }

        private void MarkSharedLines(List<OutlineNode> nodes) => MarkLines(nodes);

        private static int[] MatchBraces(List<DslToken> tokens) {
            var match = ArrayPool<int>.Shared.Rent(Math.Max(1, tokens.Count));
            Array.Fill(match, -1, 0, tokens.Count);
            // While scanning, an open brace's slot links to the open brace below it, so the
            // brace stack needs no container of its own.
            var top = -1;
            for (var i = 0; i < tokens.Count; i++) {
                if (tokens[i].Kind == DslTokenKind.LBrace) {
                    match[i] = top;
                    top = i;
                }
                else if (tokens[i].Kind == DslTokenKind.RBrace && top >= 0) {
                    var open = top;
                    top = match[open];
                    match[open] = i;
                    match[i] = open;
                }
            }
            // Unclosed opens still hold their link; they match nothing.
            for (var open = top; open >= 0;) {
                var below = match[open];
                match[open] = -1;
                open = below;
            }
            return match;
        }
    }
}