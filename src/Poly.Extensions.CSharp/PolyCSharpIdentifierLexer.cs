namespace Poly.Extensions.CSharp;

/// <summary>Identifier lexer backed by Poly's own C# tokenizer.</summary>
public sealed class PolyCSharpIdentifierLexer : ICSharpIdentifierLexer {
    private const int MaxNestingDepth = 1000;

    public IReadOnlySet<string> LexIdentifiers(string text, out bool complete, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(text);
        if (ExceedsNestingLimit(text)) {
            complete = false;
            var fallback = new HashSet<string>(StringComparer.Ordinal);
            AddRawIdentifiers(text, fallback);
            return fallback;
        }
        complete = true;
        var names = new HashSet<string>(StringComparer.Ordinal);
        AddIdentifiers(text, names, cancellationToken);
        return names;
    }

    /// <summary>
    /// Same conservative delimiter pre-scan and fallback as the Roslyn lexer: a document whose raw
    /// delimiter nesting exceeds the stack-safe bound is scanned for whole-file identifier words
    /// instead of recursively descending through interpolation holes.
    /// </summary>
    private static bool ExceedsNestingLimit(string text) {
        var paren = 0;
        var bracket = 0;
        var brace = 0;
        foreach (var current in text) {
            switch (current) {
                case '(':
                    paren++;
                    break;
                case ')':
                    if (paren > 0)
                        paren--;
                    break;
                case '[':
                    bracket++;
                    break;
                case ']':
                    if (bracket > 0)
                        bracket--;
                    break;
                case '{':
                    brace++;
                    break;
                case '}':
                    if (brace > 0)
                        brace--;
                    break;
            }
            if (paren + bracket + brace > MaxNestingDepth)
                return true;
        }
        return false;
    }

    private static void AddRawIdentifiers(string text, HashSet<string> names) {
        var index = 0;
        while (index < text.Length) {
            var current = text[index];
            if (IsIdentifierStart(current) || (current == '@' && index + 1 < text.Length && IsIdentifierStart(text[index + 1]))) {
                if (current == '@')
                    index++;
                var start = index;
                if (index < text.Length && IsIdentifierStart(text[index])) {
                    index++;
                    while (index < text.Length && IsIdentifierPart(text[index]))
                        index++;
                    names.Add(text[start..index]);
                }
                continue;
            }
            index++;
        }
    }

    private static bool IsIdentifierStart(char value) => char.IsLetter(value) || value == '_';

    private static bool IsIdentifierPart(char value) => char.IsLetterOrDigit(value) || value == '_';

    private static void AddIdentifiers(string text, HashSet<string> names, CancellationToken cancellationToken) {
        var tokenizer = new CSharpTokenizer(text, tolerant: true);
        while (true) {
            cancellationToken.ThrowIfCancellationRequested();
            var token = tokenizer.Peek(0);
            if (token.Kind == CSharpTokenKind.EndOfFile)
                break;
            if (token.Kind == CSharpTokenKind.Identifier) {
                names.Add(token.Text);
            }
            else if (token.Kind is CSharpTokenKind.InterpolatedStringLiteral
                or CSharpTokenKind.VerbatimInterpolatedStringLiteral
                or CSharpTokenKind.RawInterpolatedStringLiteral) {
                foreach (var hole in InterpolationHoles(token, cancellationToken))
                    AddExpressionIdentifiers(hole, names, cancellationToken);
            }
            tokenizer.Consume(1);
        }
        foreach (var (start, end) in tokenizer.DisabledTextRanges) {
            if (end > start)
                AddIdentifiers(text[start..end], names, cancellationToken);
        }
    }

    /// <summary>
    /// Lexes one interpolation hole as an expression. Roslyn parses a hole expression, which makes
    /// contextual words used as pattern/await/lambda/with/query keywords keyword tokens there
    /// rather than identifiers; the top-level lexer keeps them as identifiers. A small token-role
    /// pass follows the grammar's lexical contexts so the hole's identifier set matches.
    /// </summary>
    private static void AddExpressionIdentifiers(string text, HashSet<string> names, CancellationToken cancellationToken) {
        var tokens = new List<CSharpToken>();
        var tokenizer = new CSharpTokenizer(text, tolerant: true);
        while (true) {
            cancellationToken.ThrowIfCancellationRequested();
            var token = tokenizer.Peek(0);
            if (token.Kind == CSharpTokenKind.EndOfFile)
                break;
            tokens.Add(token);
            tokenizer.Consume(1);
        }
        var depth = 0;
        var queryActive = false;
        var queryDepth = 0;
        for (var i = 0; i < tokens.Count; i++) {
            cancellationToken.ThrowIfCancellationRequested();
            var token = tokens[i];
            if (token.Kind is CSharpTokenKind.RParen or CSharpTokenKind.RBracket or CSharpTokenKind.RBrace) {
                if (depth > 0)
                    depth--;
                if (queryActive && depth < queryDepth)
                    queryActive = false;
            }
            if (token.Kind is CSharpTokenKind.InterpolatedStringLiteral
                or CSharpTokenKind.VerbatimInterpolatedStringLiteral
                or CSharpTokenKind.RawInterpolatedStringLiteral) {
                foreach (var hole in InterpolationHoles(token, cancellationToken))
                    AddExpressionIdentifiers(hole, names, cancellationToken);
            }
            else if (token.Kind == CSharpTokenKind.Identifier) {
                if (IsQueryStart(tokens, i)) {
                    queryActive = true;
                    queryDepth = depth;
                }
                if (!IsExpressionKeywordRole(tokens, i, queryActive))
                    names.Add(token.Text);
            }
            if (token.Kind is CSharpTokenKind.LParen or CSharpTokenKind.LBracket or CSharpTokenKind.LBrace)
                depth++;
        }
    }

    private static bool IsQueryStart(List<CSharpToken> tokens, int index) =>
        index + 2 < tokens.Count
        && tokens[index].Text == "from"
        && tokens[index + 1].Kind == CSharpTokenKind.Identifier
        && tokens[index + 2].Kind == CSharpTokenKind.KwIn;

    private static bool IsExpressionKeywordRole(List<CSharpToken> tokens, int index, bool queryActive) {
        var text = tokens[index].Text;
        if (queryActive && text is "from" or "where" or "select" or "let" or "join" or "on" or "equals"
            or "into" or "orderby" or "group" or "by" or "ascending" or "descending")
            return true;
        if (text is "or" or "and" or "not" or "var")
            return InPattern(tokens, index);
        if (text == "when")
            return HasPatternArrowAhead(tokens, index);
        if (text == "await")
            return StartsOperand(tokens, index + 1) && !IsBinaryOperatorBefore(tokens, index);
        if (text == "async")
            return IsAsyncLambda(tokens, index);
        if (text == "with")
            return index > 0 && index + 1 < tokens.Count && tokens[index + 1].Kind == CSharpTokenKind.LBrace
                && EndsOperand(tokens[index - 1]);
        if (text == "_")
            return IsDiscardPattern(tokens, index);
        return false;
    }

    private static bool InPattern(List<CSharpToken> tokens, int index) {
        for (var j = index - 1; j >= 0; j--) {
            var token = tokens[j];
            if (token.Kind == CSharpTokenKind.KwIs)
                return true;
            if (token.Kind is CSharpTokenKind.Semicolon or CSharpTokenKind.Assign or CSharpTokenKind.Arrow
                or CSharpTokenKind.Comma or CSharpTokenKind.Dot or CSharpTokenKind.QuestionDot
                or CSharpTokenKind.Question or CSharpTokenKind.KwSwitch
                or CSharpTokenKind.AmpAmp or CSharpTokenKind.PipePipe or CSharpTokenKind.QuestionQuestion
                or CSharpTokenKind.EqEq or CSharpTokenKind.NotEq
                || (token.Kind == CSharpTokenKind.Identifier && token.Text == "when"))
                break;
        }
        return IsPatternCombinator(tokens[index].Text) && HasPatternArrowAhead(tokens, index);
    }

    private static bool HasPatternArrowAhead(List<CSharpToken> tokens, int index) {
        for (var j = index + 1; j < tokens.Count; j++) {
            var token = tokens[j];
            if (token.Kind == CSharpTokenKind.Arrow)
                return true;
            if (token.Kind is CSharpTokenKind.Comma or CSharpTokenKind.RBrace or CSharpTokenKind.Semicolon or CSharpTokenKind.RParen)
                return false;
        }
        return false;
    }

    private static bool IsPatternCombinator(string text) => text is "or" or "and" or "not";

    private static bool IsDiscardPattern(List<CSharpToken> tokens, int index) {
        if (index + 1 >= tokens.Count || tokens[index + 1].Kind != CSharpTokenKind.Arrow)
            return false;
        var openings = new Stack<int>();
        for (var i = 0; i < index; i++) {
            var kind = tokens[i].Kind;
            if (kind is CSharpTokenKind.LParen or CSharpTokenKind.LBracket or CSharpTokenKind.LBrace) {
                openings.Push(i);
            }
            else if (kind is (CSharpTokenKind.RParen or CSharpTokenKind.RBracket or CSharpTokenKind.RBrace) && openings.Count > 0) {
                openings.Pop();
            }
        }
        if (openings.Count == 0)
            return false;
        var open = openings.Peek();
        return tokens[open].Kind == CSharpTokenKind.LBrace && open > 0 && tokens[open - 1].Kind == CSharpTokenKind.KwSwitch;
    }

    private static bool IsAsyncLambda(List<CSharpToken> tokens, int index) {
        var next = index + 1;
        if (next >= tokens.Count)
            return false;
        if (tokens[next].Kind == CSharpTokenKind.Identifier) {
            next++;
        }
        else if (tokens[next].Kind == CSharpTokenKind.LParen) {
            var depth = 0;
            while (next < tokens.Count) {
                if (tokens[next].Kind == CSharpTokenKind.LParen) depth++;
                else if (tokens[next].Kind == CSharpTokenKind.RParen && --depth == 0) { next++; break; }
                next++;
            }
        }
        else {
            return false;
        }
        return next < tokens.Count && tokens[next].Kind == CSharpTokenKind.Arrow;
    }

    private static bool StartsOperand(List<CSharpToken> tokens, int index) {
        if (index >= tokens.Count)
            return false;
        return tokens[index].Kind is CSharpTokenKind.Identifier or CSharpTokenKind.NumberLiteral
            or CSharpTokenKind.StringLiteral or CSharpTokenKind.CharLiteral
            or CSharpTokenKind.InterpolatedStringLiteral or CSharpTokenKind.VerbatimInterpolatedStringLiteral
            or CSharpTokenKind.RawInterpolatedStringLiteral
            or CSharpTokenKind.KwNew or CSharpTokenKind.KwThis or CSharpTokenKind.KwBase
            or CSharpTokenKind.KwTrue or CSharpTokenKind.KwFalse or CSharpTokenKind.KwNull
            or CSharpTokenKind.KwTypeof or CSharpTokenKind.KwDefault;
    }

    private static bool EndsOperand(CSharpToken token) => token.Kind is
        CSharpTokenKind.Identifier or CSharpTokenKind.NumberLiteral or CSharpTokenKind.StringLiteral
        or CSharpTokenKind.CharLiteral or CSharpTokenKind.InterpolatedStringLiteral
        or CSharpTokenKind.VerbatimInterpolatedStringLiteral or CSharpTokenKind.RawInterpolatedStringLiteral
        or CSharpTokenKind.RParen or CSharpTokenKind.RBracket or CSharpTokenKind.KwThis or CSharpTokenKind.KwBase
        or CSharpTokenKind.KwTrue or CSharpTokenKind.KwFalse or CSharpTokenKind.KwNull;

    private static bool IsBinaryOperatorBefore(List<CSharpToken> tokens, int index) =>
        index > 0 && tokens[index - 1].Kind is CSharpTokenKind.NumberLiteral or CSharpTokenKind.StringLiteral
            or CSharpTokenKind.CharLiteral or CSharpTokenKind.RParen or CSharpTokenKind.RBracket
            or CSharpTokenKind.KwTrue or CSharpTokenKind.KwFalse or CSharpTokenKind.KwNull;

    private static IEnumerable<string> InterpolationHoles(CSharpToken token, CancellationToken cancellationToken) {
        if (token.Kind == CSharpTokenKind.RawInterpolatedStringLiteral)
            return RawInterpolationHoles(token.Text, cancellationToken);
        return BodyInterpolationHoles(token.Text, verbatim: token.Kind == CSharpTokenKind.VerbatimInterpolatedStringLiteral, cancellationToken);
    }

    /// <summary>Holes in a plain or verbatim interpolated literal body (text between the outer quotes).</summary>
    private static IEnumerable<string> BodyInterpolationHoles(string body, bool verbatim, CancellationToken cancellationToken) {
        var index = 0;
        while (index < body.Length) {
            cancellationToken.ThrowIfCancellationRequested();
            var current = body[index];
            if (!verbatim && current == '\\') {
                index += 2;
                continue;
            }
            if (current == '{') {
                if (index + 1 < body.Length && body[index + 1] == '{') {
                    index += 2;
                    continue;
                }
                index++;
                if (TryReadHole(body, ref index, closingBraces: 1, out var hole, cancellationToken))
                    yield return hole;
                continue;
            }
            if (current == '}' && index + 1 < body.Length && body[index + 1] == '}') {
                index += 2;
                continue;
            }
            index++;
        }
    }

    /// <summary>Holes in a raw interpolated literal's full source spelling (<c>$$"""…"""</c>).</summary>
    private static IEnumerable<string> RawInterpolationHoles(string spelling, CancellationToken cancellationToken) {
        var index = 0;
        var dollars = 0;
        while (index < spelling.Length && spelling[index] == '$') {
            dollars++;
            index++;
        }
        if (index >= spelling.Length || spelling[index] != '"') yield break;
        var quotes = 0;
        while (index < spelling.Length && spelling[index] == '"') {
            quotes++;
            index++;
        }
        if (quotes < 3 || dollars == 0) yield break;
        while (index < spelling.Length) {
            cancellationToken.ThrowIfCancellationRequested();
            var current = spelling[index];
            if (current == '"') {
                var run = 0;
                while (index + run < spelling.Length && spelling[index + run] == '"') run++;
                index += run;
                if (run >= quotes) yield break;
                continue;
            }
            if (current == '{') {
                var run = 0;
                while (index + run < spelling.Length && spelling[index + run] == '{') run++;
                index += run;
                if (run >= dollars && TryReadHole(spelling, ref index, dollars, out var hole, cancellationToken))
                    yield return hole;
                continue;
            }
            index++;
        }
    }

    private static bool TryReadHole(string text, ref int index, int closingBraces, out string hole, CancellationToken cancellationToken) {
        var start = index;
        var depth = 0;
        var expressionEnd = -1;
        while (index < text.Length) {
            cancellationToken.ThrowIfCancellationRequested();
            var current = text[index];
            if (current == '/' && index + 1 < text.Length && text[index + 1] == '/') {
                index += 2;
                while (index < text.Length && text[index] != '\n') index++;
                continue;
            }
            if (current == '/' && index + 1 < text.Length && text[index + 1] == '*') {
                index += 2;
                while (index + 1 < text.Length && !(text[index] == '*' && text[index + 1] == '/')) index++;
                index = Math.Min(text.Length, index + 2);
                continue;
            }
            if (current == '\'') {
                SkipCharLiteral(text, ref index);
                continue;
            }
            if (current == '"' || current == '$' || (current == '@' && index + 1 < text.Length && (text[index + 1] == '"' || text[index + 1] == '$'))) {
                SkipStringLiteral(text, ref index);
                continue;
            }
            if (current is '(' or '[' or '{') {
                depth++;
                index++;
                continue;
            }
            if (current is ')' or ']') {
                if (depth > 0) depth--;
                index++;
                continue;
            }
            if (current == '}') {
                if (depth > 0) {
                    depth--;
                    index++;
                    continue;
                }
                var run = 0;
                while (index + run < text.Length && text[index + run] == '}') run++;
                if (run >= closingBraces) {
                    var end = expressionEnd >= 0 ? expressionEnd : index;
                    hole = text[start..end];
                    index += closingBraces;
                    return true;
                }
                index += run;
                continue;
            }
            if (depth == 0 && current == ':') {
                if (index + 1 < text.Length && text[index + 1] == ':') {
                    index += 2;
                    continue;
                }
                if (expressionEnd < 0)
                    expressionEnd = index;
                // Format text is literal until the hole's closing brace run.
                index++;
                while (index < text.Length) {
                    if (text[index] == '}') {
                        var run = 0;
                        while (index + run < text.Length && text[index + run] == '}') run++;
                        if (run >= closingBraces) {
                            hole = text[start..expressionEnd];
                            index += closingBraces;
                            return true;
                        }
                        index += run;
                        continue;
                    }
                    index++;
                }
            }
            index++;
        }
        hole = "";
        return false;
    }

    private static void SkipCharLiteral(string text, ref int index) {
        index++;
        while (index < text.Length) {
            if (text[index] == '\\' && index + 1 < text.Length) {
                index += 2;
                continue;
            }
            var current = text[index++];
            if (current is '\'' or '\n') return;
        }
    }

    private static void SkipStringLiteral(string text, ref int index) {
        var verbatim = false;
        var dollars = 0;
        if (text[index] == '@') {
            index++;
            if (index < text.Length && text[index] == '$') {
                index++;
                dollars = 1;
            }
            verbatim = true;
        }
        else if (text[index] == '$') {
            while (index < text.Length && text[index] == '$') { dollars++; index++; }
            if (index < text.Length && text[index] == '@') { verbatim = true; index++; }
        }
        if (index >= text.Length || text[index] != '"') return;
        var quotes = 0;
        while (index + quotes < text.Length && text[index + quotes] == '"') quotes++;
        if (!verbatim && quotes >= 3) {
            index += quotes;
            while (index < text.Length) {
                if (text[index] == '"') {
                    var run = 0;
                    while (index + run < text.Length && text[index + run] == '"') run++;
                    index += run;
                    if (run >= quotes) return;
                    continue;
                }
                if (dollars > 0 && text[index] == '{') {
                    var run = 0;
                    while (index + run < text.Length && text[index + run] == '{') run++;
                    index += run;
                    if (run >= dollars) {
                        if (TryReadHole(text, ref index, dollars, out _, CancellationToken.None)) continue;
                    }
                    continue;
                }
                index++;
            }
            return;
        }
        index++; // opening quote
        if (dollars > 0) {
            SkipInterpolatedBody(text, ref index, verbatim, dollars);
            return;
        }
        if (verbatim) {
            while (index < text.Length) {
                if (text[index] == '"') {
                    if (index + 1 < text.Length && text[index + 1] == '"') {
                        index += 2;
                        continue;
                    }
                    index++;
                    return;
                }
                index++;
            }
            return;
        }
        while (index < text.Length) {
            var current = text[index];
            if (current == '\\' && index + 1 < text.Length) {
                index += 2;
                continue;
            }
            index++;
            if (current is '"' or '\n') return;
        }
    }

    private static void SkipInterpolatedBody(string text, ref int index, bool verbatim, int dollars) {
        while (index < text.Length) {
            var current = text[index];
            if (current == '"') {
                if (verbatim && index + 1 < text.Length && text[index + 1] == '"') {
                    index += 2;
                    continue;
                }
                index++;
                return;
            }
            if (!verbatim && current == '\\' && index + 1 < text.Length) {
                index += 2;
                continue;
            }
            if (current == '{') {
                if (index + 1 < text.Length && text[index + 1] == '{' && dollars == 1) {
                    index += 2;
                    continue;
                }
                index++;
                TryReadHole(text, ref index, dollars, out _, CancellationToken.None);
                continue;
            }
            if (current == '}' && index + 1 < text.Length && text[index + 1] == '}' && dollars == 1) {
                index += 2;
                continue;
            }
            index++;
        }
    }
}