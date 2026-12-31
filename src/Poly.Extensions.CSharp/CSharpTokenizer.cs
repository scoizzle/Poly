using Poly.AbstractSyntax;
using Poly.Grammar;

namespace Poly.Extensions.CSharp;

/// <summary>
/// C# scanner for the exported subset, on the buffered reader base. The base
/// owns buffering and the committed position (Peek/Consume); this type owns the
/// physical decoding seam: whitespace, comments, preprocessor lines, strings,
/// numbers, and the keyword map. Positions are tracked here, on the language side.
///
/// Strings and chars are decoded to their runtime value (<c>\n</c> becomes a
/// newline inside the token text); the writer encodes from the value, so
/// read/write round-trips through the value, not the spelling.
/// </summary>
public sealed class CSharpTokenizer : BufferedTokenReader<CSharpToken, CSharpTokenKind> {
    private readonly string _text;
    private readonly bool _tolerant;
    private readonly List<CSharpComment> _comments = [];
    private readonly List<(int Start, int End)> _disabledText = [];
    private readonly List<PreprocessorFrame> _preprocessor = [];
    private int _pos;
    private int _line = 1;
    private int _col = 1;

    private sealed class PreprocessorFrame {
        public bool ParentActive;
        public bool BranchTaken;
        public bool Active;
    }

    public CSharpTokenizer(string text) : this(text ?? throw new ArgumentNullException(nameof(text)), tolerant: false) {
    }

    internal CSharpTokenizer(string text, bool tolerant) {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _tolerant = tolerant;
    }

    /// <summary>Scans text cut from a larger source, whose first character is at line/col there.</summary>
    internal CSharpTokenizer(string text, int line, int col) : this(text) => (_line, _col) = (line, col);

    /// <summary>Comments seen so far, in source order. Complete after <see cref="Prime"/>.</summary>
    public IReadOnlyList<CSharpComment> Comments => _comments;

    /// <summary>Disabled <c>#if</c> regions skipped from the live token stream; complete after scanning to EOF.</summary>
    internal IReadOnlyList<(int Start, int End)> DisabledTextRanges => _disabledText;

    private bool IsActive => _preprocessor.Count == 0 || _preprocessor[^1].Active;

    /// <summary>
    /// Scans the whole text once so every comment is recorded before the reader folds anything.
    /// The scanner already skips trivia; this only forces it to reach the end.
    /// </summary>
    public void Prime() {
        for (var offset = 0; !EndOfStream(Peek(offset).Kind); offset++) { }
    }

    public override bool EndOfStream(CSharpTokenKind kind) => kind == CSharpTokenKind.EndOfFile;

    protected override CSharpToken ScanNextToken() {
        // The token text is the decoded value, so only the scan position gives the source end.
        var token = ScanToken();
        return token with { EndLine = _line, EndCol = _col };
    }

    private CSharpToken ScanToken() {
        SkipTrivia();

        if (_pos >= _text.Length)
            return Make(CSharpTokenKind.EndOfFile, "");

        var ch = PeekChar();

        if (ch == '.' && PeekChar(1) == '.') return Two(CSharpTokenKind.DotDot);

        if (ch is '{' or '}' or '(' or ')' or '[' or ']' or ';' or ',' or '.' or ':') {
            var (line, col) = (_line, _col);
            AdvanceChar();
            return Make(ch switch {
                '{' => CSharpTokenKind.LBrace,
                '}' => CSharpTokenKind.RBrace,
                '(' => CSharpTokenKind.LParen,
                ')' => CSharpTokenKind.RParen,
                '[' => CSharpTokenKind.LBracket,
                ']' => CSharpTokenKind.RBracket,
                ';' => CSharpTokenKind.Semicolon,
                ',' => CSharpTokenKind.Comma,
                '.' => CSharpTokenKind.Dot,
                _ => CSharpTokenKind.Colon,
            }, ch.ToString(), line, col);
        }

        switch (ch) {
            case '"': return PeekChar(1) == '"' && PeekChar(2) == '"' ? ScanRawString() : ScanString();
            case '\'': return ScanChar();
            case '$': return ScanInterpolatedString();
            case '@' when PeekChar(1) == '$' && PeekChar(2) == '"': return ScanInterpolatedString();
        }

        // Multi-character operators, longest first.
        if (ch == '?' && PeekChar(1) == '?' && PeekChar(2) == '=') return Three(CSharpTokenKind.QuestionQuestionAssign);
        if (ch == '<' && PeekChar(1) == '<' && PeekChar(2) == '=') return Three(CSharpTokenKind.LtLtAssign);
        if (ch == '=' && PeekChar(1) == '>') return Two(CSharpTokenKind.Arrow);
        if (ch == '=' && PeekChar(1) == '=') return Two(CSharpTokenKind.EqEq);
        if (ch == '!' && PeekChar(1) == '=') return Two(CSharpTokenKind.NotEq);
        if (ch == '<' && PeekChar(1) == '=') return Two(CSharpTokenKind.LtEq);
        if (ch == '>' && PeekChar(1) == '=') return Two(CSharpTokenKind.GtEq);
        if (ch == '&' && PeekChar(1) == '&') return Two(CSharpTokenKind.AmpAmp);
        if (ch == '|' && PeekChar(1) == '|') return Two(CSharpTokenKind.PipePipe);
        if (ch == '?' && PeekChar(1) == '?') return Two(CSharpTokenKind.QuestionQuestion);
        if (ch == '?' && PeekChar(1) == '.') return Two(CSharpTokenKind.QuestionDot);
        if (ch == '?' && PeekChar(1) == '[' && PeekChar(2) != ']') return Two(CSharpTokenKind.QuestionLBracket);
        if (ch == '+' && PeekChar(1) == '+') return Two(CSharpTokenKind.PlusPlus);
        if (ch == '+' && PeekChar(1) == '=') return Two(CSharpTokenKind.PlusAssign);
        if (ch == '-' && PeekChar(1) == '=') return Two(CSharpTokenKind.MinusAssign);
        if (ch == '*' && PeekChar(1) == '=') return Two(CSharpTokenKind.StarAssign);
        if (ch == '/' && PeekChar(1) == '=') return Two(CSharpTokenKind.SlashAssign);
        if (ch == '%' && PeekChar(1) == '=') return Two(CSharpTokenKind.PercentAssign);
        if (ch == '&' && PeekChar(1) == '=') return Two(CSharpTokenKind.AmpAssign);
        if (ch == '|' && PeekChar(1) == '=') return Two(CSharpTokenKind.PipeAssign);
        if (ch == '^' && PeekChar(1) == '=') return Two(CSharpTokenKind.CaretAssign);

        switch (ch) {
            case '=': return One(CSharpTokenKind.Assign);
            case '+': return One(CSharpTokenKind.Plus);
            case '-': return One(CSharpTokenKind.Minus);
            case '*': return One(CSharpTokenKind.Star);
            case '/': return One(CSharpTokenKind.Slash);
            case '%': return One(CSharpTokenKind.Percent);
            case '&': return One(CSharpTokenKind.Amp);
            case '|': return One(CSharpTokenKind.Pipe);
            case '^': return One(CSharpTokenKind.Caret);
            case '~': return One(CSharpTokenKind.Tilde);
            case '!': return One(CSharpTokenKind.Bang);
            case '<': return One(CSharpTokenKind.Lt);
            case '>': return One(CSharpTokenKind.Gt);
            case '?': return One(CSharpTokenKind.Question);
        }

        if (char.IsDigit(ch))
            return ScanNumber();

        if (ch == '@' && PeekChar(1) == '"')
            return ScanVerbatimString();

        if (ch == '@' && IsWordStart(PeekChar(1)))
            return ScanWord(atPrefixed: true);

        if (IsWordStart(ch))
            return ScanWord(atPrefixed: false);

        throw GrammarError.Error($"Unexpected character '{ch}' in C# source", _line, _col);
    }

    private CSharpToken Make(CSharpTokenKind kind, string text) => new(kind, text, _line, _col);

    /// <summary>A token that started at <paramref name="line"/>:<paramref name="col"/>, before its characters were consumed.</summary>
    private static CSharpToken Make(CSharpTokenKind kind, string text, int line, int col) => new(kind, text, line, col);

    private CSharpToken One(CSharpTokenKind kind) {
        var (line, col) = (_line, _col);
        var text = PeekChar().ToString();
        AdvanceChar();
        return Make(kind, text, line, col);
    }

    private CSharpToken Two(CSharpTokenKind kind) {
        var (line, col) = (_line, _col);
        var text = PeekChar().ToString() + PeekChar(1);
        AdvanceChar();
        AdvanceChar();
        return Make(kind, text, line, col);
    }

    private CSharpToken Three(CSharpTokenKind kind) {
        var (line, col) = (_line, _col);
        var text = PeekChar().ToString() + PeekChar(1) + PeekChar(2);
        AdvanceChar();
        AdvanceChar();
        AdvanceChar();
        return Make(kind, text, line, col);
    }

    private void SkipTrivia() {
        while (_pos < _text.Length) {
            if (!IsActive) {
                SkipDisabledRegion();
                if (_pos < _text.Length && AtDirectiveLineStart())
                    HandleDirective();
                continue;
            }
            var ch = PeekChar();
            if (ch is ' ' or '\t' or '\r' or '\n') { AdvanceChar(); continue; }
            if (ch == '/' && PeekChar(1) == '/') {
                var line = _line;
                var col = _col;
                AdvanceChar();
                AdvanceChar();
                var start = _pos;
                while (_pos < _text.Length && PeekChar() != '\n') AdvanceChar();
                _comments.Add(new CSharpComment(_text[start.._pos].Trim(), IsBlock: false, line, col));
                continue;
            }
            if (ch == '/' && PeekChar(1) == '*') {
                var line = _line;
                var col = _col;
                AdvanceChar();
                AdvanceChar();
                var start = _pos;
                while (_pos < _text.Length && !(PeekChar() == '*' && PeekChar(1) == '/')) AdvanceChar();
                var body = _text[start.._pos];
                if (_pos < _text.Length) { AdvanceChar(); AdvanceChar(); }
                _comments.Add(new CSharpComment(body.Trim(), IsBlock: true, line, col));
                continue;
            }
            if (ch == '#') {
                HandleDirective();
                continue;
            }
            break;
        }
    }

    private bool AtDirectiveLineStart() {
        var offset = 0;
        while (PeekChar(offset) is ' ' or '\t') offset++;
        return PeekChar(offset) == '#';
    }

    private void SkipDisabledRegion() {
        var start = _pos;
        while (_pos < _text.Length && !AtDirectiveLineStart()) {
            while (_pos < _text.Length && PeekChar() != '\n') AdvanceChar();
            if (_pos < _text.Length) AdvanceChar();
        }
        if (_pos > start)
            _disabledText.Add((start, _pos));
    }

    private void HandleDirective() {
        AdvanceChar(); // '#'
        while (PeekChar() is ' ' or '\t') AdvanceChar();
        var nameStart = _pos;
        while (_pos < _text.Length && IsWordPart(PeekChar())) AdvanceChar();
        var name = _text[nameStart.._pos];
        var restStart = _pos;
        while (_pos < _text.Length && PeekChar() != '\n') AdvanceChar();
        var rest = _text[restStart.._pos].Trim();
        if (_pos < _text.Length) AdvanceChar(); // newline

        switch (name) {
            case "if": {
                    var condition = EvaluateCondition(rest);
                    var parentActive = IsActive;
                    _preprocessor.Add(new PreprocessorFrame {
                        ParentActive = parentActive,
                        BranchTaken = condition,
                        Active = parentActive && condition,
                    });
                    break;
                }
            case "elif": {
                    if (_preprocessor.Count == 0)
                        break;
                    var frame = _preprocessor[^1];
                    var condition = !frame.BranchTaken && EvaluateCondition(rest);
                    frame.Active = frame.ParentActive && !frame.BranchTaken && condition;
                    frame.BranchTaken |= condition;
                    break;
                }
            case "else": {
                    if (_preprocessor.Count == 0)
                        break;
                    var frame = _preprocessor[^1];
                    frame.Active = frame.ParentActive && !frame.BranchTaken;
                    frame.BranchTaken = true;
                    break;
                }
            case "endif":
                if (_preprocessor.Count > 0)
                    _preprocessor.RemoveAt(_preprocessor.Count - 1);
                break;
        }
    }

    private static bool EvaluateCondition(string expression) {
        var index = 0;
        return ParseOr(expression, ref index);
    }

    private static bool ParseOr(string text, ref int index) {
        var value = ParseAnd(text, ref index);
        while (true) {
            SkipSpaces(text, ref index);
            if (index + 1 < text.Length && text[index] == '|' && text[index + 1] == '|') {
                index += 2;
                var right = ParseAnd(text, ref index);
                value |= right;
                continue;
            }
            return value;
        }
    }

    private static bool ParseAnd(string text, ref int index) {
        var value = ParseEquality(text, ref index);
        while (true) {
            SkipSpaces(text, ref index);
            if (index + 1 < text.Length && text[index] == '&' && text[index + 1] == '&') {
                index += 2;
                var right = ParseEquality(text, ref index);
                value &= right;
                continue;
            }
            return value;
        }
    }

    private static bool ParseEquality(string text, ref int index) {
        var value = ParseUnary(text, ref index);
        while (true) {
            SkipSpaces(text, ref index);
            if (index + 1 < text.Length && ((text[index] == '=' && text[index + 1] == '=') || (text[index] == '!' && text[index + 1] == '='))) {
                var equal = text[index] == '=';
                index += 2;
                var right = ParseUnary(text, ref index);
                value = equal ? value == right : value != right;
                continue;
            }
            return value;
        }
    }

    private static bool ParseUnary(string text, ref int index) {
        SkipSpaces(text, ref index);
        if (index < text.Length && text[index] == '!') {
            index++;
            return !ParseUnary(text, ref index);
        }
        if (index < text.Length && text[index] == '(') {
            index++;
            var value = ParseOr(text, ref index);
            SkipSpaces(text, ref index);
            if (index < text.Length && text[index] == ')')
                index++;
            return value;
        }
        var start = index;
        while (index < text.Length && (char.IsLetterOrDigit(text[index]) || text[index] == '_'))
            index++;
        var word = text[start..index];
        return word is "true" or "TRUE";
    }

    private static void SkipSpaces(string text, ref int index) {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
            index++;
    }

    private CSharpToken ScanString() {
        var startLine = _line;
        var startCol = _col;
        AdvanceChar(); // opening quote
        var raw = ScanStringBody();
        if (_pos >= _text.Length || PeekChar() is '\r' or '\n') {
            if (_tolerant)
                return new CSharpToken(CSharpTokenKind.StringLiteral, raw, startLine, startCol);
            throw GrammarError.Error("Unterminated string literal.", startLine, startCol);
        }
        AdvanceChar(); // closing quote
        ConsumeUtf8Suffix();
        return new CSharpToken(CSharpTokenKind.StringLiteral,
            DecodeStringBody(raw, startLine, startCol + 1), startLine, startCol);
    }

    /// <summary>
    /// Scans a verbatim string <c>@"…"</c>. Verbatim content decodes no escapes —
    /// a backslash is literal — and <c>""</c> is a single quote. The token text is
    /// the runtime value, matching the ordinary string path, so the writer's
    /// ordinary escaping prints it back.
    /// </summary>
    private CSharpToken ScanVerbatimString() {
        var startLine = _line;
        var startCol = _col;
        AdvanceChar(); // '@'
        AdvanceChar(); // opening quote
        var sb = new StringBuilder();
        var closed = false;
        while (_pos < _text.Length) {
            if (PeekChar() == '"') {
                if (PeekChar(1) == '"') {
                    sb.Append('"');
                    AdvanceChar();
                    AdvanceChar();
                    continue;
                }
                AdvanceChar(); // closing quote
                closed = true;
                break;
            }
            sb.Append(PeekChar());
            AdvanceChar();
        }
        if (!closed) {
            if (_tolerant)
                return new CSharpToken(CSharpTokenKind.StringLiteral, sb.ToString(), startLine, startCol);
            throw GrammarError.Error("Unterminated verbatim string literal.", startLine, startCol);
        }
        ConsumeUtf8Suffix();
        return new CSharpToken(CSharpTokenKind.StringLiteral, sb.ToString(), startLine, startCol);
    }

    /// <summary>
    /// Scans a raw string literal (<c>"""…"""</c>, three or more quotes). Raw
    /// content is verbatim — no escapes — and a shorter run of quotes is literal
    /// text. A multi-line raw string strips the indentation set by the closing
    /// quotes from every content line, as C# does; a line that carries neither
    /// that indentation nor only whitespace fails closed with a positioned error
    /// rather than folding to a wrong value.
    /// </summary>
    private CSharpToken ScanRawString() {
        var startLine = _line;
        var startCol = _col;
        var delimiters = 0;
        while (PeekChar(delimiters) == '"') delimiters++;
        for (var i = 0; i < delimiters; i++) AdvanceChar();

        // The opening quotes end their line (only whitespace after them) exactly
        // when the literal is the multi-line form.
        var afterOpen = 0;
        while (PeekChar(afterOpen) is ' ' or '\t') afterOpen++;
        if (PeekChar(afterOpen) is '\r' or '\n')
            return ScanRawMultiline(delimiters, startLine, startCol);

        return ScanRawSingleLine(delimiters, startLine, startCol);
    }

    private CSharpToken ScanRawSingleLine(int delimiters, int startLine, int startCol) {
        var start = _pos;
        var end = -1;
        for (var i = start; i < _text.Length;) {
            if (_text[i] is '\r' or '\n')
                throw GrammarError.Error("Unterminated raw string literal.", startLine, startCol);
            if (_text[i] != '"') { i++; continue; }
            var run = 0;
            while (i + run < _text.Length && _text[i + run] == '"') run++;
            if (run >= delimiters) {
                if (run != delimiters)
                    throw GrammarError.Error(
                        "Raw string literal does not start with enough quotes to hold this many consecutive quotes.",
                        startLine, startCol);
                end = i;
                break;
            }
            i += run;
        }
        if (end < 0)
            throw GrammarError.Error("Unterminated raw string literal.", startLine, startCol);

        var content = _text[start..end];
        while (_pos < end + delimiters) AdvanceChar();
        ConsumeUtf8Suffix();
        return new CSharpToken(CSharpTokenKind.StringLiteral, content, startLine, startCol);
    }

    private CSharpToken ScanRawMultiline(int delimiters, int startLine, int startCol) {
        // Consume the trailing whitespace and the newline that ends the opening line.
        while (PeekChar() is ' ' or '\t') AdvanceChar();
        if (PeekChar() == '\r') AdvanceChar();
        if (PeekChar() != '\n')
            throw GrammarError.Error(
                "Raw string literal opening quotes must be the last non-whitespace on their line.",
                startLine, startCol);
        AdvanceChar(); // newline
        var contentStart = _pos;

        // The closing delimiter is the first run of at least `delimiters` quotes;
        // raw content cannot hold that many consecutive quotes.
        var q = -1;
        var run = 0;
        for (var i = _pos; i < _text.Length;) {
            if (_text[i] != '"') { i++; continue; }
            run = 0;
            while (i + run < _text.Length && _text[i + run] == '"') run++;
            if (run >= delimiters) { q = i; break; }
            i += run;
        }
        if (q < 0)
            throw GrammarError.Error("Unterminated raw string literal.", startLine, startCol);
        if (run != delimiters)
            throw GrammarError.Error(
                "Raw string literal does not start with enough quotes to hold this many consecutive quotes.",
                startLine, startCol);

        // The closing quotes start their line; the whitespace before them is the
        // indentation stripped from every content line.
        var nl = _text.LastIndexOf('\n', q - 1);
        if (nl < 0)
            throw GrammarError.Error(
                "Raw string literal closing quotes must start their own line.", startLine, startCol);
        var indentation = _text[(nl + 1)..q];
        if (!IsRawIndent(indentation))
            throw GrammarError.Error(
                "Raw string literal closing quotes must be the first non-whitespace on their line.",
                startLine, startCol);

        var contentEnd = nl;
        if (contentEnd > contentStart && _text[contentEnd - 1] == '\r') contentEnd--;
        var content = contentEnd > contentStart ? _text[contentStart..contentEnd] : "";
        var value = StripRawIndent(content, indentation, startLine + 1);

        var closeEnd = q + delimiters;
        while (_pos < closeEnd) AdvanceChar();
        ConsumeUtf8Suffix();
        return new CSharpToken(CSharpTokenKind.StringLiteral, value, startLine, startCol);
    }

    /// <summary>
    /// Removes the closing quotes' indentation from each content line. A
    /// whitespace-only line loses as much of that indentation as it carries (C#
    /// allows a blank line to be shorter); a content line that does not start
    /// with the exact indentation fails closed.
    /// </summary>
    private static string StripRawIndent(string content, string indentation, int firstContentLine) {
        if (indentation.Length == 0)
            return content;
        var sb = new StringBuilder(content.Length);
        var lineStart = 0;
        var line = firstContentLine;
        while (true) {
            var nl = content.IndexOf('\n', lineStart);
            var lineEnd = nl < 0 ? content.Length : nl;
            var raw = content[lineStart..lineEnd];
            var hasCr = raw.EndsWith('\r');
            var body = hasCr ? raw[..^1] : raw;
            if (body.All(ch => ch is ' ' or '\t')) {
                var strip = 0;
                while (strip < indentation.Length && strip < body.Length && body[strip] == indentation[strip])
                    strip++;
                sb.Append(body[strip..]);
            }
            else if (body.StartsWith(indentation, StringComparison.Ordinal)) {
                sb.Append(body[indentation.Length..]);
            }
            else {
                throw GrammarError.Error(
                    "Raw string literal line does not start with the same whitespace as the closing quotes.",
                    line, 1);
            }
            if (hasCr) sb.Append('\r');
            if (nl < 0) break;
            sb.Append('\n');
            lineStart = nl + 1;
            line++;
        }
        return sb.ToString();
    }

    private static bool IsRawIndent(string text) => text.All(ch => ch is ' ' or '\t');

    /// <summary>
    /// Scans the raw body of a <c>"…"</c> literal: everything up to the next
    /// unescaped quote. Escapes are captured as written (a <c>\"</c> must not end
    /// the literal); decoding is <see cref="DecodeStringBody"/>'s job, so the
    /// interpolated reader can split <c>{…}</c> before decoding the literals.
    /// </summary>
    private string ScanStringBody() {
        var start = _pos;
        while (_pos < _text.Length) {
            var ch = PeekChar();
            if (ch is '"' or '\r' or '\n') break;
            // Skip an escape as a unit so an escaped quote is not the terminator.
            // \uXXXX / \xXXXX are still captured whole because the scanner only
            // advances past '\' and the following character.
            if (ch == '\\' && _pos + 1 < _text.Length && PeekChar(1) is not ('\r' or '\n')) {
                AdvanceChar();
                AdvanceChar();
                continue;
            }
            AdvanceChar();
        }
        return _text[start.._pos];
    }

    /// <summary>
    /// Decodes the C# escapes the exported subset accepts inside a string body.
    /// Shared by ordinary strings, interpolated literals and char literals so
    /// their semantics do not drift. <paramref name="line"/> and <paramref name="col"/>
    /// locate <c>raw[0]</c> in the source.
    /// </summary>
    internal static string DecodeStringBody(string raw, int line, int col) {
        var sb = new StringBuilder();
        var curLine = line;
        var curCol = col;
        for (var i = 0; i < raw.Length;) {
            var ch = raw[i];
            if (ch != '\\') {
                sb.Append(ch);
                AdvancePosition(ch, ref curLine, ref curCol);
                i++;
                continue;
            }
            var escaped = DecodeEscapeAt(raw, i, curLine, curCol);
            sb.Append(escaped.Value);
            for (var k = i; k < escaped.Next; k++)
                AdvancePosition(raw[k], ref curLine, ref curCol);
            i = escaped.Next;
        }
        return sb.ToString();
    }

    /// <summary>Source position of <c>text[offset]</c> when <c>text[0]</c> starts at line/col.</summary>
    internal static SourceLocation PositionAt(string text, int offset, int line, int col) {
        var curLine = line;
        var curCol = col;
        for (var i = 0; i < offset && i < text.Length; i++)
            AdvancePosition(text[i], ref curLine, ref curCol);
        return new SourceLocation(curLine, curCol);
    }

    private static void AdvancePosition(char ch, ref int line, ref int col) {
        if (ch == '\n') { line++; col = 1; }
        else { col++; }
    }

    /// <summary>
    /// The one escape decoder for string, interpolated and char literals. Parses the
    /// escape beginning at <paramref name="index"/> (the backslash) and returns its
    /// decoded value and the index after it; a malformed or unknown escape fails
    /// closed with a positioned error rather than folding to a wrong character.
    /// </summary>
    internal static (string Value, int Next) DecodeEscapeAt(string text, int index, int line, int col) {
        if (index >= text.Length || text[index] != '\\')
            throw new InvalidOperationException("Escape decoding must start at a backslash.");
        var i = index + 1;
        if (i >= text.Length)
            throw GrammarError.Error("Unterminated escape sequence.", line, col);
        var esc = text[i++];
        switch (esc) {
            case 'n': return ("\n", i);
            case 'r': return ("\r", i);
            case 't': return ("\t", i);
            case '0': return ("\0", i);
            case 'a': return ("\a", i);
            case 'b': return ("\b", i);
            case 'f': return ("\f", i);
            case 'v': return ("\v", i);
            case '\\': return ("\\", i);
            case '\'': return ("'", i);
            case '"': return ("\"", i);
            case 'u': {
                    var value = ReadHexExactly(text, ref i, 4, line, col, "\\u");
                    return (((char)value).ToString(), i);
                }
            case 'U': {
                    var value = ReadHexExactly(text, ref i, 8, line, col, "\\U");
                    if (value > 0x10FFFF || (value >= 0xD800 && value <= 0xDFFF))
                        throw GrammarError.Error($"Escape '\\U{value:X8}' is not a valid Unicode scalar value.", line, col);
                    return (char.ConvertFromUtf32(value), i);
                }
            case 'x': {
                    var digits = 0;
                    var value = 0;
                    while (digits < 4 && i < text.Length && Uri.IsHexDigit(text[i])) {
                        value = value * 16 + HexValue(text[i]);
                        i++;
                        digits++;
                    }
                    if (digits == 0)
                        throw GrammarError.Error("Escape '\\x' requires one to four hexadecimal digits.", line, col);
                    return (((char)value).ToString(), i);
                }
            default:
                throw GrammarError.Error($"Unknown escape sequence '\\{esc}'.", line, col);
        }
    }

    private static int ReadHexExactly(string text, ref int index, int digits, int line, int col, string form) {
        if (index + digits > text.Length)
            throw GrammarError.Error($"Escape '{form}' requires exactly {digits} hexadecimal digits.", line, col);
        var value = 0;
        for (var k = 0; k < digits; k++) {
            var ch = text[index + k];
            if (!Uri.IsHexDigit(ch))
                throw GrammarError.Error($"Escape '{form}' requires exactly {digits} hexadecimal digits.", line, col);
            value = value * 16 + HexValue(ch);
        }
        index += digits;
        return value;
    }

    private static int HexValue(char ch) => ch switch {
        >= '0' and <= '9' => ch - '0',
        >= 'a' and <= 'f' => ch - 'a' + 10,
        _ => ch - 'A' + 10,
    };

    /// <summary>
    /// Scans an interpolated string literal in any C# form: plain <c>$"…"</c>,
    /// verbatim <c>$@"…"</c>/<c>@$"…"</c>, or raw <c>$$"""…"""</c>. Holes are
    /// scanned as C# code so quotes, comments, chars and nested literals inside a
    /// hole never terminate the outer literal. The plain form keeps its raw body
    /// between the quotes as the token text (the reader splits it into literals
    /// and holes); the forms outside the reader subset carry their full source
    /// spelling so the identifier lexer can recover their hole ranges.
    /// </summary>
    private CSharpToken ScanInterpolatedString() {
        var startLine = _line;
        var startCol = _col;
        var startPos = _pos;
        var dollars = 0;
        var verbatim = false;
        if (PeekChar() == '@') {
            AdvanceChar(); // '@'
            verbatim = true;
            if (PeekChar() != '$' || PeekChar(1) != '"')
                throw GrammarError.Error("Interpolated strings require '$' followed by a quote.", _line, _col);
            AdvanceChar(); // '$'
            dollars = 1;
        }
        else {
            while (PeekChar(dollars) == '$') dollars++;
            for (var i = 0; i < dollars; i++) AdvanceChar();
            if (PeekChar() == '@') {
                AdvanceChar();
                verbatim = true;
            }
        }
        if (PeekChar() != '"')
            throw GrammarError.Error(
                "Interpolated strings support only $\"...\", $@\"...\", @$\"...\" and raw interpolated forms.", _line, _col);

        var quotes = 0;
        while (PeekChar(quotes) == '"') quotes++;
        if (!verbatim && quotes >= 3)
            return ScanRawInterpolated(startPos, dollars, quotes, startLine, startCol);
        if (verbatim && dollars != 1)
            throw GrammarError.Error("Verbatim interpolated strings take a single '$'.", startLine, startCol);

        AdvanceChar(); // opening quote
        var bodyStart = _pos;
        var closed = false;
        while (_pos < _text.Length) {
            var ch = PeekChar();
            if (ch == '"') {
                if (verbatim && PeekChar(1) == '"') {
                    AdvanceChar();
                    AdvanceChar();
                    continue;
                }
                closed = true;
                break;
            }
            if (!verbatim && ch is '\r' or '\n') {
                if (_tolerant)
                    return new CSharpToken(CSharpTokenKind.InterpolatedStringLiteral,
                        _text[bodyStart.._pos], startLine, startCol);
                throw GrammarError.Error("Unterminated interpolated string.", startLine, startCol);
            }
            if (!verbatim && ch == '\\' && _pos + 1 < _text.Length) {
                AdvanceChar();
                AdvanceChar();
                continue;
            }
            if (ch == '{') {
                if (PeekChar(1) == '{' && dollars == 1) {
                    AdvanceChar();
                    AdvanceChar();
                    continue;
                }
                AdvanceChar();
                ScanInterpolationHole(dollars);
                continue;
            }
            if (ch == '}' && PeekChar(1) == '}' && dollars == 1) {
                AdvanceChar();
                AdvanceChar();
                continue;
            }
            AdvanceChar();
        }
        if (!closed) {
            if (_tolerant) {
                var kind = verbatim ? CSharpTokenKind.VerbatimInterpolatedStringLiteral : CSharpTokenKind.InterpolatedStringLiteral;
                return new CSharpToken(kind, verbatim ? _text[bodyStart.._pos] : _text[bodyStart.._pos], startLine, startCol);
            }
            throw GrammarError.Error("Unterminated interpolated string.", startLine, startCol);
        }
        var bodyEnd = _pos;
        AdvanceChar(); // closing quote
        if (verbatim)
            return new CSharpToken(CSharpTokenKind.VerbatimInterpolatedStringLiteral,
                _text[bodyStart..bodyEnd], startLine, startCol);
        return new CSharpToken(CSharpTokenKind.InterpolatedStringLiteral,
            _text[bodyStart..bodyEnd], startLine, startCol);
    }

    private CSharpToken ScanRawInterpolated(int startPos, int dollars, int quotes, int startLine, int startCol) {
        for (var i = 0; i < quotes; i++) AdvanceChar(); // opening quotes
        var closed = false;
        while (_pos < _text.Length) {
            var ch = PeekChar();
            if (ch == '"') {
                var run = 0;
                while (PeekChar(run) == '"') run++;
                for (var i = 0; i < run; i++) AdvanceChar();
                if (run >= quotes) {
                    closed = true;
                    break;
                }
                continue;
            }
            if (ch == '{') {
                var run = 0;
                while (PeekChar(run) == '{') run++;
                for (var i = 0; i < run; i++) AdvanceChar();
                if (run >= dollars)
                    ScanInterpolationHole(dollars);
                continue;
            }
            AdvanceChar();
        }
        if (!closed) {
            if (_tolerant)
                return new CSharpToken(CSharpTokenKind.RawInterpolatedStringLiteral, _text[startPos.._pos], startLine, startCol);
            throw GrammarError.Error("Unterminated raw interpolated string.", startLine, startCol);
        }
        return new CSharpToken(CSharpTokenKind.RawInterpolatedStringLiteral,
            _text[startPos.._pos], startLine, startCol);
    }

    /// <summary>
    /// Advances past the body of one interpolation hole, up to and including its
    /// closing brace run. Nested braces, comments, chars and every string literal
    /// form are skipped as units so a delimiter inside them does not close the hole.
    /// </summary>
    private void ScanInterpolationHole(int closingBraces) {
        var depth = 0;
        while (_pos < _text.Length) {
            var ch = PeekChar();
            if (ch == '/' && PeekChar(1) == '/') {
                AdvanceChar();
                AdvanceChar();
                while (_pos < _text.Length && PeekChar() != '\n') AdvanceChar();
                continue;
            }
            if (ch == '/' && PeekChar(1) == '*') {
                AdvanceChar();
                AdvanceChar();
                while (_pos < _text.Length && !(PeekChar() == '*' && PeekChar(1) == '/')) AdvanceChar();
                if (_pos < _text.Length) { AdvanceChar(); AdvanceChar(); }
                continue;
            }
            if (ch == '\'') {
                SkipCharLiteral();
                continue;
            }
            if (ch == '"' || ch == '$' || (ch == '@' && (PeekChar(1) == '"' || PeekChar(1) == '$'))) {
                SkipStringLiteral();
                continue;
            }
            if (ch == '{') {
                depth++;
                AdvanceChar();
                continue;
            }
            if (ch == '}') {
                if (depth > 0) {
                    depth--;
                    AdvanceChar();
                    continue;
                }
                var run = 0;
                while (PeekChar(run) == '}') run++;
                if (run >= closingBraces) {
                    for (var i = 0; i < closingBraces; i++) AdvanceChar();
                    return;
                }
                for (var i = 0; i < run; i++) AdvanceChar();
                continue;
            }
            AdvanceChar();
        }
        throw GrammarError.Error("Unterminated interpolation hole.", _line, _col);
    }

    private void SkipCharLiteral() {
        AdvanceChar(); // opening quote
        while (_pos < _text.Length) {
            var ch = PeekChar();
            if (ch == '\\' && _pos + 1 < _text.Length) {
                AdvanceChar();
                AdvanceChar();
                continue;
            }
            AdvanceChar();
            if (ch == '\'') return;
            if (ch == '\n') return;
        }
    }

    private void SkipStringLiteral() {
        var verbatim = false;
        var dollars = 0;
        if (PeekChar() == '@') {
            AdvanceChar();
            if (PeekChar() == '$') {
                AdvanceChar();
                dollars = 1;
            }
            verbatim = true;
        }
        else if (PeekChar() == '$') {
            while (PeekChar() == '$') { AdvanceChar(); dollars++; }
            if (PeekChar() == '@') { AdvanceChar(); verbatim = true; }
        }
        if (PeekChar() != '"') return;
        var quotes = 0;
        while (PeekChar(quotes) == '"') quotes++;
        if (!verbatim && quotes >= 3) {
            if (dollars > 0) {
                ScanRawInterpolatedFromCurrent(dollars, quotes);
                return;
            }
            SkipRawStringLiteral(quotes);
            return;
        }
        AdvanceChar(); // opening quote
        if (dollars > 0) {
            SkipInterpolatedBody(verbatim, dollars);
            return;
        }
        if (verbatim) {
            while (_pos < _text.Length) {
                if (PeekChar() == '"') {
                    if (PeekChar(1) == '"') {
                        AdvanceChar();
                        AdvanceChar();
                        continue;
                    }
                    AdvanceChar();
                    return;
                }
                AdvanceChar();
            }
            return;
        }
        while (_pos < _text.Length) {
            var ch = PeekChar();
            if (ch == '\\' && _pos + 1 < _text.Length) {
                AdvanceChar();
                AdvanceChar();
                continue;
            }
            AdvanceChar();
            if (ch == '"') return;
            if (ch == '\n') return;
        }
    }

    private void SkipInterpolatedBody(bool verbatim, int dollars) {
        while (_pos < _text.Length) {
            var ch = PeekChar();
            if (ch == '"') {
                if (verbatim && PeekChar(1) == '"') {
                    AdvanceChar();
                    AdvanceChar();
                    continue;
                }
                AdvanceChar();
                return;
            }
            if (!verbatim && ch == '\\' && _pos + 1 < _text.Length) {
                AdvanceChar();
                AdvanceChar();
                continue;
            }
            if (ch == '{') {
                if (PeekChar(1) == '{' && dollars == 1) {
                    AdvanceChar();
                    AdvanceChar();
                    continue;
                }
                AdvanceChar();
                ScanInterpolationHole(dollars);
                continue;
            }
            if (ch == '}' && PeekChar(1) == '}' && dollars == 1) {
                AdvanceChar();
                AdvanceChar();
                continue;
            }
            AdvanceChar();
        }
    }

    private void SkipRawStringLiteral(int quotes) {
        for (var i = 0; i < quotes; i++) AdvanceChar();
        while (_pos < _text.Length) {
            if (PeekChar() != '"') { AdvanceChar(); continue; }
            var run = 0;
            while (PeekChar(run) == '"') run++;
            for (var i = 0; i < run; i++) AdvanceChar();
            if (run >= quotes) return;
        }
    }

    private void ScanRawInterpolatedFromCurrent(int dollars, int quotes) {
        for (var i = 0; i < quotes; i++) AdvanceChar();
        while (_pos < _text.Length) {
            var ch = PeekChar();
            if (ch == '"') {
                var run = 0;
                while (PeekChar(run) == '"') run++;
                for (var i = 0; i < run; i++) AdvanceChar();
                if (run >= quotes) return;
                continue;
            }
            if (ch == '{') {
                var run = 0;
                while (PeekChar(run) == '{') run++;
                for (var i = 0; i < run; i++) AdvanceChar();
                if (run >= dollars)
                    ScanInterpolationHole(dollars);
                continue;
            }
            AdvanceChar();
        }
    }

    private void ConsumeUtf8Suffix() {
        if (PeekChar() == 'u' && PeekChar(1) == '8' && !IsWordPart(PeekChar(2))) {
            AdvanceChar();
            AdvanceChar();
        }
    }

    private CSharpToken ScanChar() {
        var startLine = _line;
        var startCol = _col;
        AdvanceChar(); // opening quote
        if (_pos >= _text.Length) {
            if (_tolerant)
                return new CSharpToken(CSharpTokenKind.CharLiteral, "", startLine, startCol);
            throw GrammarError.Error("Unterminated char literal.", startLine, startCol);
        }
        if (PeekChar() == '\'') {
            if (_tolerant) {
                AdvanceChar();
                return new CSharpToken(CSharpTokenKind.CharLiteral, "", startLine, startCol);
            }
            throw GrammarError.Error("Empty char literal.", startLine, startCol);
        }
        if (PeekChar() is '\r' or '\n') {
            if (_tolerant)
                return new CSharpToken(CSharpTokenKind.CharLiteral, "", startLine, startCol);
            throw GrammarError.Error("Unterminated char literal.", startLine, startCol);
        }

        string value;
        if (PeekChar() == '\\') {
            var escaped = DecodeEscapeAt(_text, _pos, _line, _col);
            value = escaped.Value;
            while (_pos < escaped.Next) AdvanceChar();
        }
        else {
            value = PeekChar().ToString();
            AdvanceChar();
            if (char.IsHighSurrogate(value[0]) && _pos < _text.Length && char.IsLowSurrogate(PeekChar())) {
                // A surrogate pair is two UTF-16 code units; a char holds exactly one.
                value += PeekChar();
                AdvanceChar();
            }
        }

        if (_pos >= _text.Length || PeekChar() != '\'') {
            if (_tolerant)
                return new CSharpToken(CSharpTokenKind.CharLiteral, value, startLine, startCol);
            throw GrammarError.Error(
                _pos >= _text.Length ? "Unterminated char literal." : "Char literal must contain exactly one character.",
                _line, _col);
        }
        AdvanceChar(); // closing quote
        if (value.Length != 1) {
            if (_tolerant)
                return new CSharpToken(CSharpTokenKind.CharLiteral, value, startLine, startCol);
            throw GrammarError.Error("Char literal must contain exactly one UTF-16 code unit.", startLine, startCol);
        }
        return new CSharpToken(CSharpTokenKind.CharLiteral, value, startLine, startCol);
    }

    private CSharpToken ScanNumber() {
        var startLine = _line;
        var startCol = _col;
        var sb = new StringBuilder();

        // Prefixed integer literals: `0x`/`0X` (hex) and `0b`/`0B` (binary). The
        // prefix belongs to the number, so `0x1F` must not scan as `0` + identifier.
        if (PeekChar() == '0' && PeekChar(1) is 'x' or 'X' or 'b' or 'B') {
            var radix = PeekChar(1) is 'x' or 'X' ? 16 : 2;
            sb.Append(PeekChar());
            AdvanceChar();
            sb.Append(PeekChar());
            AdvanceChar();
            var digits = 0;
            while (_pos < _text.Length && (IsDigitInRadix(PeekChar(), radix) || PeekChar() == '_')) {
                if (PeekChar() != '_') digits++;
                sb.Append(PeekChar());
                AdvanceChar();
            }
            if (digits == 0)
                throw GrammarError.Error(
                    radix == 16
                        ? "Hexadecimal literal '0x' has no digits."
                        : "Binary literal '0b' has no digits.",
                    startLine, startCol);
            // f/F/d/D and m/M are hex digits, so only the integer suffixes apply here.
            var radixSuffixLine = _line;
            var radixSuffixCol = _col;
            var radixSuffixStart = sb.Length;
            while (_pos < _text.Length && PeekChar() is 'u' or 'U' or 'l' or 'L' or 'f' or 'F' or 'd' or 'D' or 'm' or 'M') {
                sb.Append(PeekChar());
                AdvanceChar();
            }
            ValidateIntegerSuffix(sb.ToString(radixSuffixStart, sb.Length - radixSuffixStart), radixSuffixLine, radixSuffixCol);
            return new CSharpToken(CSharpTokenKind.NumberLiteral, sb.ToString(), startLine, startCol);
        }

        while (_pos < _text.Length && (char.IsDigit(PeekChar()) || PeekChar() == '_')) {
            sb.Append(PeekChar());
            AdvanceChar();
        }
        var isReal = false;
        if (_pos + 1 < _text.Length && PeekChar() == '.' && char.IsDigit(PeekChar(1))) {
            isReal = true;
            sb.Append('.');
            AdvanceChar();
            while (_pos < _text.Length && (char.IsDigit(PeekChar()) || PeekChar() == '_')) {
                sb.Append(PeekChar());
                AdvanceChar();
            }
        }
        if (_pos < _text.Length && (PeekChar() is 'e' or 'E')
            && (char.IsDigit(PeekChar(1)) || ((PeekChar(1) is '+' or '-') && char.IsDigit(PeekChar(2))))) {
            isReal = true;
            sb.Append(PeekChar());
            AdvanceChar();
            if (PeekChar() is '+' or '-') { sb.Append(PeekChar()); AdvanceChar(); }
            while (_pos < _text.Length && (char.IsDigit(PeekChar()) || PeekChar() == '_')) {
                sb.Append(PeekChar());
                AdvanceChar();
            }
        }
        // Numeric suffixes (L, U, UL, f, d, m): validate the whole run so an invalid
        // combination fails closed here with a position rather than in the folder.
        var suffixLine = _line;
        var suffixCol = _col;
        var suffixStart = sb.Length;
        while (_pos < _text.Length && PeekChar() is 'f' or 'F' or 'd' or 'D' or 'm' or 'M' or 'u' or 'U' or 'l' or 'L') {
            sb.Append(PeekChar());
            AdvanceChar();
        }
        var suffix = sb.ToString(suffixStart, sb.Length - suffixStart);
        if (isReal)
            ValidateRealSuffix(suffix, suffixLine, suffixCol);
        else
            ValidateNumericSuffix(suffix, suffixLine, suffixCol);
        return new CSharpToken(CSharpTokenKind.NumberLiteral, sb.ToString(), startLine, startCol);
    }

    private static void ValidateIntegerSuffix(string suffix, int line, int col) {
        if (IsIntegerSuffix(suffix))
            return;
        throw GrammarError.Error($"Invalid integer literal suffix '{suffix}'.", line, col);
    }

    private static void ValidateRealSuffix(string suffix, int line, int col) {
        if (suffix.Length == 0 || (suffix.Length == 1 && suffix[0] is 'f' or 'F' or 'd' or 'D' or 'm' or 'M'))
            return;
        throw GrammarError.Error($"Invalid real literal suffix '{suffix}'.", line, col);
    }

    private static void ValidateNumericSuffix(string suffix, int line, int col) {
        if (IsIntegerSuffix(suffix)
            || (suffix.Length == 1 && suffix[0] is 'f' or 'F' or 'd' or 'D' or 'm' or 'M'))
            return;
        throw GrammarError.Error($"Invalid numeric literal suffix '{suffix}'.", line, col);
    }

    private static bool IsIntegerSuffix(string suffix) {
        if (suffix.Length == 0)
            return true;
        if (suffix.Length == 1)
            return suffix[0] is 'u' or 'U' or 'l' or 'L';
        if (suffix.Length == 2) {
            var first = char.ToLowerInvariant(suffix[0]);
            var second = char.ToLowerInvariant(suffix[1]);
            return (first == 'u' && second == 'l') || (first == 'l' && second == 'u');
        }
        return false;
    }

    private CSharpToken ScanWord(bool atPrefixed) {
        var startLine = _line;
        var startCol = _col;
        if (atPrefixed) AdvanceChar(); // '@'
        var start = _pos;
        while (_pos < _text.Length && IsWordPart(PeekChar()))
            AdvanceChar();
        var word = _text[start.._pos];
        return new CSharpToken(WordToKind(word, atPrefixed), word, startLine, startCol) { AtPrefixed = atPrefixed };
    }

    private static bool IsDigitInRadix(char ch, int radix) => radix switch {
        16 => char.IsAsciiHexDigit(ch),
        2 => ch is '0' or '1',
        _ => char.IsAsciiDigit(ch),
    };

    private static bool IsWordStart(char ch) => char.IsLetter(ch) || ch == '_';

    private static bool IsWordPart(char ch) => char.IsLetterOrDigit(ch) || ch == '_';

    /// <summary>
    /// Keyword map for the exported subset. An <c>@</c>-prefixed word is always
    /// an identifier (its text is the name without the prefix, matching the
    /// writer's keyword escaping).
    /// </summary>
    private static CSharpTokenKind WordToKind(string word, bool atPrefixed) {
        if (atPrefixed) return CSharpTokenKind.Identifier;
        return word switch {
            "using" => CSharpTokenKind.KwUsing,
            "namespace" => CSharpTokenKind.KwNamespace,
            "class" => CSharpTokenKind.KwClass,
            "interface" => CSharpTokenKind.KwInterface,
            "enum" => CSharpTokenKind.KwEnum,
            "public" => CSharpTokenKind.KwPublic,
            "private" => CSharpTokenKind.KwPrivate,
            "protected" => CSharpTokenKind.KwProtected,
            "internal" => CSharpTokenKind.KwInternal,
            "static" => CSharpTokenKind.KwStatic,
            "const" => CSharpTokenKind.KwConst,
            "readonly" => CSharpTokenKind.KwReadonly,
            "volatile" => CSharpTokenKind.KwVolatile,
            "override" => CSharpTokenKind.KwOverride,
            "sealed" => CSharpTokenKind.KwSealed,
            "out" => CSharpTokenKind.KwOut,
            "struct" => CSharpTokenKind.KwStruct,
            "new" => CSharpTokenKind.KwNew,
            "this" => CSharpTokenKind.KwThis,
            "base" => CSharpTokenKind.KwBase,
            "return" => CSharpTokenKind.KwReturn,
            "throw" => CSharpTokenKind.KwThrow,
            "if" => CSharpTokenKind.KwIf,
            "else" => CSharpTokenKind.KwElse,
            "while" => CSharpTokenKind.KwWhile,
            "do" => CSharpTokenKind.KwDo,
            "for" => CSharpTokenKind.KwFor,
            "foreach" => CSharpTokenKind.KwForeach,
            "in" => CSharpTokenKind.KwIn,
            "switch" => CSharpTokenKind.KwSwitch,
            "case" => CSharpTokenKind.KwCase,
            "default" => CSharpTokenKind.KwDefault,
            "try" => CSharpTokenKind.KwTry,
            "catch" => CSharpTokenKind.KwCatch,
            "finally" => CSharpTokenKind.KwFinally,
            "goto" => CSharpTokenKind.KwGoto,
            "break" => CSharpTokenKind.KwBreak,
            "continue" => CSharpTokenKind.KwContinue,
            "void" => CSharpTokenKind.KwVoid,
            "typeof" => CSharpTokenKind.KwTypeof,
            "is" => CSharpTokenKind.KwIs,
            "as" => CSharpTokenKind.KwAs,
            "null" => CSharpTokenKind.KwNull,
            "true" => CSharpTokenKind.KwTrue,
            "false" => CSharpTokenKind.KwFalse,
            "bool" => CSharpTokenKind.KwBool,
            "byte" => CSharpTokenKind.KwByte,
            "sbyte" => CSharpTokenKind.KwSbyte,
            "short" => CSharpTokenKind.KwShort,
            "ushort" => CSharpTokenKind.KwUshort,
            "int" => CSharpTokenKind.KwInt,
            "uint" => CSharpTokenKind.KwUint,
            "long" => CSharpTokenKind.KwLong,
            "ulong" => CSharpTokenKind.KwUlong,
            "float" => CSharpTokenKind.KwFloat,
            "double" => CSharpTokenKind.KwDouble,
            "decimal" => CSharpTokenKind.KwDecimal,
            "char" => CSharpTokenKind.KwChar,
            "string" => CSharpTokenKind.KwString,
            "object" => CSharpTokenKind.KwObject,
            "abstract" => CSharpTokenKind.KwAbstract,
            "checked" => CSharpTokenKind.KwChecked,
            "delegate" => CSharpTokenKind.KwDelegate,
            "event" => CSharpTokenKind.KwEvent,
            "explicit" => CSharpTokenKind.KwExplicit,
            "extern" => CSharpTokenKind.KwExtern,
            "fixed" => CSharpTokenKind.KwFixed,
            "implicit" => CSharpTokenKind.KwImplicit,
            "lock" => CSharpTokenKind.KwLock,
            "operator" => CSharpTokenKind.KwOperator,
            "params" => CSharpTokenKind.KwParams,
            "ref" => CSharpTokenKind.KwRef,
            "sizeof" => CSharpTokenKind.KwSizeof,
            "stackalloc" => CSharpTokenKind.KwStackalloc,
            "unchecked" => CSharpTokenKind.KwUnchecked,
            "unsafe" => CSharpTokenKind.KwUnsafe,
            "virtual" => CSharpTokenKind.KwVirtual,
            _ => CSharpTokenKind.Identifier,
        };
    }

    private char PeekChar(int ahead = 0) => _pos + ahead < _text.Length ? _text[_pos + ahead] : '\0';

    private void AdvanceChar() {
        if (_pos >= _text.Length) return;
        var ch = _text[_pos];
        _pos++;
        if (ch == '\n') { _line++; _col = 1; }
        else { _col++; }
    }
}