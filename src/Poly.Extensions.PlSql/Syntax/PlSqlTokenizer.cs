using System.Collections.Immutable;

using Poly.Grammar;

namespace Poly.Extensions.PlSql.Syntax;

/// <summary>
/// Splits a document into tokens. It never fails: what it cannot read is an <see cref="PlSqlTokenKind.Unknown"/> or
/// <see cref="PlSqlTokenKind.Unterminated"/> token, which no form accepts, so the reader ledgers it. Comments are skipped.
/// The last token is <see cref="PlSqlTokenKind.EndOfInput"/>.
/// </summary>
internal sealed class PlSqlTokenizer {
    /// <summary>
    /// Where the scanner is between units. SQL*Plus commands exist only at <see cref="Top"/>, and their text
    /// (<c>PROMPT don't</c>) would open a literal anywhere else.
    /// </summary>
    private enum UnitState { Top, Create, PlSql, Sql }

    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> SqlPlusCommands = new HashSet<string>([
        "SET", "PROMPT", "PRO", "SHOW", "SHO", "SPOOL", "SPO", "WHENEVER", "DEFINE", "DEF", "UNDEFINE", "UNDEF", "ACCEPT", "ACC",
        "COLUMN", "COL", "TTITLE", "TTI", "BTITLE", "BTI", "EXIT", "QUIT", "CONNECT", "CONN", "DISCONNECT", "DISC", "EXECUTE", "EXEC",
        "VARIABLE", "VAR", "PRINT", "PRI", "PAUSE", "PAU", "HOST", "HO", "START", "STA", "DESCRIBE", "DESC", "CLEAR", "CL",
        "TIMING", "TIMI", "BREAK", "BRE", "COMPUTE", "COMP",
    ], StringComparer.OrdinalIgnoreCase).GetAlternateLookup<ReadOnlySpan<char>>();

    private readonly SourceText _source;
    private readonly ImmutableArray<PlSqlToken>.Builder _tokens = ImmutableArray.CreateBuilder<PlSqlToken>();
    private UnitState _state = UnitState.Top;
    private int _pos;

    private PlSqlTokenizer(SourceText source) => _source = source;

    public static ImmutableArray<PlSqlToken> Tokenize(SourceText source) {
        ArgumentNullException.ThrowIfNull(source);
        return new PlSqlTokenizer(source).Run();
    }

    private ReadOnlySpan<char> Text => _source.Text.Span;

    private char At(int index) => (uint)index < (uint)_source.Length ? Text[index] : '\0';

    private ImmutableArray<PlSqlToken> Run() {
        if (At(0) == '\uFEFF')
            _pos = 1;
        while (true) {
            while (_pos < _source.Length && char.IsWhiteSpace(Text[_pos]))
                _pos++;
            if (_pos >= _source.Length)
                break;
            if (At(_pos) == '-' && At(_pos + 1) == '-') {
                _pos = LineEnd(_pos);
                continue;
            }
            if (At(_pos) == '/' && At(_pos + 1) == '*') {
                var close = Text[(_pos + 2)..].IndexOf("*/", StringComparison.Ordinal);
                if (close < 0)
                    Add(PlSqlTokenKind.Unterminated, _source.Length);
                else
                    _pos += close + 4;
                continue;
            }
            if (_state == UnitState.Top && StartsLine(_pos) && TrySqlPlusLine())
                continue;
            Scan();
        }
        Add(PlSqlTokenKind.EndOfInput, _source.Length);
        return _tokens.ToImmutable();
    }

    private void Add(PlSqlTokenKind kind, int end) {
        _tokens.Add(new PlSqlToken(kind, _pos, end - _pos, _tokens.Count, _source));
        _pos = end;
    }

    private int LineEnd(int from) {
        var length = Text[from..].IndexOf('\n');
        return length < 0 ? _source.Length : from + length;
    }

    private bool StartsLine(int at) {
        while (--at >= 0 && Text[at] != '\n') {
            if (!char.IsWhiteSpace(Text[at]) && Text[at] != '\uFEFF')
                return false;
        }
        return true;
    }

    private bool TrySqlPlusLine() {
        var end = WordEnd(_pos);
        var word = Text[_pos..end];
        if (word.Equals("REM", StringComparison.OrdinalIgnoreCase) || word.Equals("REMARK", StringComparison.OrdinalIgnoreCase)) {
            _pos = LineEnd(_pos);
            return true;
        }
        if (Text[_pos] is not ('@' or '!') && !SqlPlusCommands.Contains(word))
            return false;
        // A command goes on after a line that ends with a hyphen.
        end = LineEnd(_pos);
        while (end < _source.Length && Text[_pos..end].TrimEnd() is [.., '-'])
            end = LineEnd(end + 1);
        Add(PlSqlTokenKind.SqlPlusLine, _pos + Text[_pos..end].TrimEnd().Length);
        return true;
    }

    private int WordEnd(int from) {
        while (IsWordPart(At(from)))
            from++;
        return from;
    }

    private static bool IsWordPart(char ch) => char.IsLetterOrDigit(ch) || ch is '_' or '$' or '#';

    private void Scan() {
        var ch = Text[_pos];
        if (ch == '/' && IsUnitEnd(_pos)) {
            _state = UnitState.Top;
            Add(PlSqlTokenKind.UnitEnd, _pos + 1);
            return;
        }
        if (char.IsLetter(ch) && TryPrefixedString())
            return;
        if (char.IsLetter(ch)) {
            ScanWord();
            return;
        }
        if (_state == UnitState.Top)
            _state = ch == '<' && At(_pos + 1) == '<' ? UnitState.PlSql : UnitState.Sql;
        if (ch == ';' && _state != UnitState.PlSql)
            _state = UnitState.Top;
        if (char.IsAsciiDigit(ch) || (ch == '.' && char.IsAsciiDigit(At(_pos + 1)))) {
            Add(PlSqlTokenKind.Number, NumberEnd());
            return;
        }
        switch (ch) {
            case '\'': AddString(_pos); return;
            case '"':
                var close = Text[(_pos + 1)..].IndexOf('"');
                // "" names nothing.
                if (close == 0)
                    Add(PlSqlTokenKind.Unknown, _pos + 2);
                else
                    Add(close < 0 ? PlSqlTokenKind.Unterminated : PlSqlTokenKind.QuotedIdentifier, close < 0 ? _source.Length : _pos + close + 2);
                return;
            case ':' when IsWordPart(At(_pos + 1)): Add(PlSqlTokenKind.Bind, WordEnd(_pos + 1)); return;
            case '&' when IsWordPart(At(_pos + 1)) || (At(_pos + 1) == '&' && IsWordPart(At(_pos + 2))):
                var end = WordEnd(_pos + (At(_pos + 1) == '&' ? 2 : 1));
                Add(PlSqlTokenKind.Substitution, At(end) == '.' ? end + 1 : end);
                return;
            case '$' when IsWordPart(At(_pos + 1)): ScanDirective(); return;
        }
        var (kind, length) = (ch, At(_pos + 1)) switch {
            (':', '=') => (PlSqlTokenKind.Assign, 2),
            ('=', '>') => (PlSqlTokenKind.Arrow, 2),
            ('.', '.') => (PlSqlTokenKind.DotDot, 2),
            ('*', '*') => (PlSqlTokenKind.Power, 2),
            ('|', '|') => (PlSqlTokenKind.Concat, 2),
            ('<', '<') => (PlSqlTokenKind.LabelOpen, 2),
            ('>', '>') => (PlSqlTokenKind.LabelClose, 2),
            ('<', '>') or ('!', '=') or ('^', '=') or ('~', '=') => (PlSqlTokenKind.NotEqual, 2),
            ('<', '=') => (PlSqlTokenKind.LessOrEqual, 2),
            ('>', '=') => (PlSqlTokenKind.GreaterOrEqual, 2),
            ('=', _) => (PlSqlTokenKind.Equal, 1),
            ('<', _) => (PlSqlTokenKind.Less, 1),
            ('>', _) => (PlSqlTokenKind.Greater, 1),
            ('%', _) => (PlSqlTokenKind.Percent, 1),
            ('@', _) => (PlSqlTokenKind.At, 1),
            ('+', _) => (PlSqlTokenKind.Plus, 1),
            ('-', _) => (PlSqlTokenKind.Minus, 1),
            ('*', _) => (PlSqlTokenKind.Star, 1),
            ('/', _) => (PlSqlTokenKind.Slash, 1),
            ('(', _) => (PlSqlTokenKind.LeftParen, 1),
            (')', _) => (PlSqlTokenKind.RightParen, 1),
            (',', _) => (PlSqlTokenKind.Comma, 1),
            (';', _) => (PlSqlTokenKind.Semicolon, 1),
            ('.', _) => (PlSqlTokenKind.Dot, 1),
            _ => (PlSqlTokenKind.Unknown, 1),
        };
        Add(kind, _pos + length);
    }

    private bool IsUnitEnd(int at) => StartsLine(at) && Text[(at + 1)..LineEnd(at)].IsWhiteSpace();

    private void ScanWord() {
        var end = WordEnd(_pos);
        var word = Text[_pos..end];
        var kind = PlSqlToken.KindOfWord(word);
        var isJava = false;
        if (_state == UnitState.Top)
            _state = kind switch {
                PlSqlTokenKind.Create => UnitState.Create,
                PlSqlTokenKind.Declare or PlSqlTokenKind.Begin => UnitState.PlSql,
                _ => UnitState.Sql,
            };
        else if (_state == UnitState.Create) {
            isJava = word.Equals("JAVA", StringComparison.OrdinalIgnoreCase);
            if (kind is not PlSqlTokenKind.Or && !IsAny(word, "REPLACE", "EDITIONABLE", "NONEDITIONABLE", "AND", "RESOLVE", "COMPILE", "NOFORCE"))
                _state = kind is PlSqlTokenKind.Procedure or PlSqlTokenKind.Function or PlSqlTokenKind.Type || isJava
                    || IsAny(word, "PACKAGE", "TRIGGER", "LIBRARY") ? UnitState.PlSql : UnitState.Sql;
        }
        Add(kind, end);
        // Every wrapped body starts with this line.
        if (isJava || (word.Equals("WRAPPED", StringComparison.OrdinalIgnoreCase)
            && Text[end..].TrimStart().StartsWith("a000000", StringComparison.Ordinal)))
            AddForeignText();
    }

    private static bool IsAny(ReadOnlySpan<char> word, params ReadOnlySpan<string> words) {
        foreach (var candidate in words) {
            if (word.Equals(candidate, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void AddForeignText() {
        var end = _pos;
        for (var line = LineEnd(_pos); ; line = LineEnd(line + 1)) {
            end = line;
            if (line >= _source.Length)
                break;
            var slash = line + 1;
            while (At(slash) is ' ' or '\t')
                slash++;
            if (At(slash) == '/' && IsUnitEnd(slash))
                break;
        }
        while (_pos < end && char.IsWhiteSpace(Text[_pos]))
            _pos++;
        var length = Text[_pos..end].TrimEnd().Length;
        if (length > 0)
            Add(PlSqlTokenKind.ForeignText, _pos + length);
    }

    private void ScanDirective() {
        var end = WordEnd(_pos + 1);
        var word = Text[_pos..end];
        Add(IsAny(word, "$IF") ? PlSqlTokenKind.DirectiveIf
            : IsAny(word, "$ERROR") ? PlSqlTokenKind.DirectiveError
            : IsAny(word, "$END") ? PlSqlTokenKind.DirectiveEnd
            : PlSqlTokenKind.Directive, end);
    }

    /// <summary><c>N'…'</c>, <c>q'[…]'</c> and <c>Nq'[…]'</c>.</summary>
    private bool TryPrefixedString() {
        var at = _pos;
        if (At(at) is 'n' or 'N')
            at++;
        if (At(at) is 'q' or 'Q' && At(at + 1) == '\'' && at + 2 < _source.Length && !char.IsWhiteSpace(At(at + 2))) {
            EnterText();
            var close = Text[(at + 3)..].IndexOf([ClosingDelimiter(At(at + 2)), '\''], StringComparison.Ordinal);
            Add(close < 0 ? PlSqlTokenKind.Unterminated : PlSqlTokenKind.String, close < 0 ? _source.Length : at + close + 5);
            return true;
        }
        if (at == _pos || At(at) != '\'')
            return false;
        EnterText();
        AddString(at);
        return true;

        void EnterText() => _state = _state == UnitState.Top ? UnitState.Sql : _state;
    }

    private static char ClosingDelimiter(char open) => open switch { '[' => ']', '{' => '}', '(' => ')', '<' => '>', _ => open };

    private void AddString(int quote) {
        for (var at = quote + 1; ; at += 2) {
            var next = at <= _source.Length ? Text[at..].IndexOf('\'') : -1;
            if (next < 0) {
                Add(PlSqlTokenKind.Unterminated, _source.Length);
                return;
            }
            at += next;
            if (At(at + 1) != '\'') {
                Add(PlSqlTokenKind.String, at + 1);
                return;
            }
        }
    }

    private int NumberEnd() {
        var at = Digits(_pos);
        // 1..10 is a range, not "1." and ".10".
        if (At(at) == '.' && At(at + 1) != '.')
            at = Digits(at + 1);
        if (At(at) is 'e' or 'E') {
            var exponent = At(at + 1) is '+' or '-' ? at + 2 : at + 1;
            if (char.IsAsciiDigit(At(exponent)))
                at = Digits(exponent);
        }
        if (At(at) is 'f' or 'F' or 'd' or 'D' && !IsWordPart(At(at + 1)))
            at++;
        return at;
    }

    private int Digits(int at) {
        while (char.IsAsciiDigit(At(at)))
            at++;
        return at;
    }

    /// <summary>The characters a string token stands for.</summary>
    public static string Decode(PlSqlToken token) {
        var text = token.Text;
        if (token.Kind != PlSqlTokenKind.String)
            throw new InvalidOperationException($"A {token.Kind} token is not a string.");
        if (text[0] is 'n' or 'N')
            text = text[1..];
        return text[0] == '\'' ? text[1..^1].ToString().Replace("''", "'", StringComparison.Ordinal) : text[3..^2].ToString();
    }
}
