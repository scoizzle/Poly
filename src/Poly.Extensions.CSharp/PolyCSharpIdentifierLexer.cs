namespace Poly.Extensions.CSharp;

/// <summary>Identifier lexer backed by Poly's own C# tokenizer.</summary>
public sealed class PolyCSharpIdentifierLexer : ICSharpIdentifierLexer {
    public IReadOnlySet<string> LexIdentifiers(string text, out bool complete, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(text);
        complete = true;
        var names = new HashSet<string>(StringComparer.Ordinal);
        AddIdentifiers(text, names, cancellationToken);
        return names;
    }

    private static void AddIdentifiers(string text, HashSet<string> names, CancellationToken cancellationToken) {
        var tokenizer = new CSharpTokenizer(text);
        while (true) {
            cancellationToken.ThrowIfCancellationRequested();
            var token = tokenizer.Peek(0);
            if (token.Kind == CSharpTokenKind.EndOfFile)
                break;
            if (token.Kind == CSharpTokenKind.Identifier) {
                names.Add(token.Text);
            }
            else if (token.Kind == CSharpTokenKind.InterpolatedStringLiteral) {
                foreach (var hole in InterpolationHoles(token.Text, cancellationToken))
                    AddIdentifiers(hole, names, cancellationToken);
            }
            tokenizer.Consume(1);
        }
    }

    private static IEnumerable<string> InterpolationHoles(string body, CancellationToken cancellationToken) {
        var index = 0;
        while (index < body.Length) {
            cancellationToken.ThrowIfCancellationRequested();
            var current = body[index];
            if (current == '\\') {
                index += 2;
                continue;
            }
            if (current == '{') {
                if (index + 1 < body.Length && body[index + 1] == '{') {
                    index += 2;
                    continue;
                }
                var start = ++index;
                var depth = 1;
                while (index < body.Length && depth > 0) {
                    current = body[index];
                    if (current == '"' || (current == '@' && index + 1 < body.Length && body[index + 1] == '"')) {
                        index = SkipString(body, index);
                        continue;
                    }
                    if (current == '\'') {
                        index++;
                        while (index < body.Length) {
                            if (body[index] == '\\') {
                                index += 2;
                                continue;
                            }
                            if (body[index] == '\'') {
                                index++;
                                break;
                            }
                            index++;
                        }
                        continue;
                    }
                    if (current == '{') {
                        depth++;
                    }
                    else if (current == '}') {
                        depth--;
                        if (depth == 0) {
                            yield return body[start..index];
                            index++;
                            break;
                        }
                    }
                    index++;
                }
                continue;
            }
            if (current == '}' && index + 1 < body.Length && body[index + 1] == '}') {
                index += 2;
                continue;
            }
            index++;
        }
    }

    private static int SkipString(string text, int index) {
        var verbatim = false;
        if (text[index] == '@') {
            verbatim = true;
            index++;
        }
        if (index >= text.Length || text[index] != '"')
            return index;
        var quotes = 0;
        while (index < text.Length && text[index] == '"') {
            quotes++;
            index++;
        }
        if (quotes >= 3) {
            while (index < text.Length) {
                if (text[index] == '"') {
                    var run = 0;
                    while (index + run < text.Length && text[index + run] == '"')
                        run++;
                    if (run >= quotes)
                        return index + quotes;
                    index += run;
                    continue;
                }
                index++;
            }
            return index;
        }
        while (index < text.Length) {
            var current = text[index];
            if (verbatim && current == '"') {
                if (index + 1 < text.Length && text[index + 1] == '"') {
                    index += 2;
                    continue;
                }
                return index + 1;
            }
            if (!verbatim && current == '\\') {
                index += 2;
                continue;
            }
            if (!verbatim && current == '"')
                return index + 1;
            index++;
        }
        return index;
    }
}
