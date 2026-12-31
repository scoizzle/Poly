using Poly.Grammar;

namespace Poly.Extensions.Dsl;

/// <summary>A document's parsed syntax tree, or the positioned error that stopped it.</summary>
public union ParseResult(DslSyntaxTree, ParseFailure);

/// <summary>A parse/resolve failure: the positioned grammar error the throwing form would raise.</summary>
public sealed record ParseFailure(FormatException Error);

/// <summary>
/// The parse stage's output: the domain name, the leading <c>uses</c> ids and their
/// optional surface pins, and every token of the document. Reads no session or library
/// table, so a caller loads the listed libraries before <see cref="DomainResolver"/> reads
/// their meaning.
/// </summary>
public sealed record DslSyntaxTree(string Name, IReadOnlyList<string> Uses, IReadOnlyList<DslToken> Tokens) {
    /// <summary>
    /// Surface version pin for each entry of <see cref="Uses"/>, index-aligned; <c>null</c>
    /// when the line wrote none. A pin is the contiguous same-line token run after the id,
    /// so <c>2024-11-20</c>, <c>v1</c> and <c>1.2.3</c> each read as one value.
    /// </summary>
    public IReadOnlyList<string?> UsesVersions { get; init; } = [];

    /// <summary>Index of the first token after the header's <c>uses</c> lines.</summary>
    public int HeaderEnd { get; init; } = 2;

    /// <summary>
    /// Tokenizes <paramref name="text"/> once and reads <c>domain &lt;Name&gt;</c>
    /// plus the leading <c>uses &lt;id&gt; [version]*</c>. Throws on a duplicate id.
    /// </summary>
    public static DslSyntaxTree Parse(string text) =>
        TryParse(text) switch {
            DslSyntaxTree tree => tree,
            ParseFailure failure => throw failure.Error,
        };

    /// <summary>
    /// The failure-returning form of <see cref="Parse"/>: the positioned error, instead of throwing it, when
    /// the text does not tokenize or the header lists an extension twice.
    /// </summary>
    public static ParseResult TryParse(string text) {
        ArgumentNullException.ThrowIfNull(text);
        return DslTokenReader.TryReadAll(text) switch {
            TokenReadFailure readFailure => new ParseFailure(readFailure.Error),
            TokenList { Tokens: var tokens } => TryParseTokens(tokens),
        };
    }

    /// <summary>Reads a header from tokens the caller already scanned once.</summary>
    internal static ParseResult TryParseTokens(IReadOnlyList<DslToken> tokens) {
        tokens = DslNameTokens.Normalize(tokens);
        return TryReadHeader(tokens) switch {
            HeaderFailure failure => new ParseFailure(failure.Error),
            HeaderRead header => (ParseResult)new DslSyntaxTree(header.Name, header.Uses, tokens) {
                UsesVersions = header.Versions,
                HeaderEnd = header.HeaderEnd,
            },
        };
    }

    /// <summary>
    /// Tolerant header read for a duplicate <c>uses</c> id over already-scanned tokens: the compiler
    /// reports the duplicate at the second id (DSL0003) instead of stopping the header parse. Returns
    /// null when the tokens do not carry a duplicate <c>uses</c> id (the original failure stands).
    /// </summary>
    internal static DslSyntaxTree? TryReadDuplicateHeader(IReadOnlyList<DslToken> tokens) {
        tokens = DslNameTokens.Normalize(tokens);
        if (tokens.Count < 2 || tokens[0].Kind != DslTokenKind.Domain || tokens[1].Kind != DslTokenKind.Identifier)
            return null;
        var uses = new List<string>();
        var versions = new List<string?>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var duplicate = false;
        var i = 2;
        while (TryReadUse(tokens, i, out var id, out var version, out var next)) {
            if (!seen.Add(id))
                duplicate = true;
            uses.Add(id);
            versions.Add(version);
            i = next;
        }
        if (!duplicate)
            return null;
        return new DslSyntaxTree(tokens[1].Name(), uses, tokens) {
            UsesVersions = versions,
            HeaderEnd = i,
        };
    }

    /// <summary>
    /// Reads one <c>uses</c> line starting at <paramref name="usesIndex"/>. Returns false
    /// when that token is not a <c>uses</c> followed by an identifier. <paramref name="nextIndex"/>
    /// is the first token after the line (the id when the shape is not a use).
    /// </summary>
    public static bool TryReadUse(
        IReadOnlyList<DslToken> tokens, int usesIndex, out string id, out string? version, out int nextIndex) {
        ArgumentNullException.ThrowIfNull(tokens);
        id = "";
        version = null;
        nextIndex = usesIndex;
        if (usesIndex < 0 || usesIndex + 1 >= tokens.Count || tokens[usesIndex].Kind != DslTokenKind.Uses)
            return false;

        var idToken = tokens[usesIndex + 1];
        if (idToken.Kind != DslTokenKind.Identifier)
            return false;

        id = idToken.Name();
        var i = usesIndex + 2;
        nextIndex = i;
        if (i >= tokens.Count || tokens[i].Line != idToken.Line || !IsVersionToken(tokens[i].Kind))
            return true;

        var text = new StringBuilder(VersionPiece(tokens[i]));
        var end = tokens[i].Start + tokens[i].Length;
        i++;
        while (i < tokens.Count
            && tokens[i].Line == idToken.Line
            && tokens[i].Start == end
            && IsVersionToken(tokens[i].Kind)) {
            text.Append(VersionPiece(tokens[i]));
            end = tokens[i].Start + tokens[i].Length;
            i++;
        }
        version = text.ToString();
        nextIndex = i;
        return true;
    }

    // A quoted piece reads as its decoded value (uses http "v1" pins v1), any other piece as its source text.
    private static string VersionPiece(DslToken token) =>
        token.Kind == DslTokenKind.StringLiteral ? token.Unescape() : token.Span.ToString();

    private static bool IsVersionToken(DslTokenKind kind) => kind is
        DslTokenKind.Identifier or DslTokenKind.Number or DslTokenKind.StringLiteral
        or DslTokenKind.Minus or DslTokenKind.Dot;

    private union HeaderReadResult(HeaderRead, HeaderFailure);

    private sealed record HeaderRead(
        string Name, IReadOnlyList<string> Uses, IReadOnlyList<string?> Versions, int HeaderEnd);

    private sealed record HeaderFailure(FormatException Error);

    private static HeaderReadResult TryReadHeader(IReadOnlyList<DslToken> tokens) {
        var useList = new List<string>();
        var versionList = new List<string?>();
        if (tokens.Count < 2 || tokens[0].Kind != DslTokenKind.Domain || tokens[1].Kind != DslTokenKind.Identifier)
            return new HeaderRead("", useList, versionList, 2);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var i = 2;
        while (TryReadUse(tokens, i, out var id, out var version, out var next)) {
            if (!seen.Add(id)) {
                var at = tokens[i + 1];
                return new HeaderFailure(GrammarError.Error($"Domain lists extension '{id}' more than once.", at.Line, at.Col));
            }
            useList.Add(id);
            versionList.Add(version);
            i = next;
        }
        return new HeaderRead(tokens[1].Name(), useList, versionList, i);
    }
}