using System.Text;

namespace Poly.Tests.TestHelpers;

/// <summary>
/// Lexical scanner for C# test scans: removes comments and string literals so only real code
/// references remain. Code inside <c>{...}</c> interpolation holes of regular, verbatim and raw
/// interpolated strings is preserved and scanned; escaped <c>{{</c>/<c>}}</c> stay literal.
/// </summary>
public static class CSharpSourceScanner {
    /// <summary>
    /// Removes comments and non-interpolated string/char literals so only real code references
    /// remain. Code inside <c>{...}</c> interpolation holes of regular, verbatim and raw
    /// interpolated strings is preserved and scanned; escaped <c>{{</c>/<c>}}</c> stay literal.
    /// </summary>
    public static string StripCommentsAndStrings(string text) {
        var output = new StringBuilder(text.Length);
        var at = 0;
        ScanCode(text, ref at, output, stopAtCloseBrace: false, closeBraces: 1);
        return output.ToString();
    }

    /// <summary>
    /// Removes comments while preserving string literals, for scans that look for text inside
    /// string constants.
    /// </summary>
    public static string StripCommentsPreservingStrings(string text) {
        var output = new StringBuilder(text.Length);
        var at = 0;
        while (at < text.Length) {
            var current = text[at];
            if (current == '/' && at + 1 < text.Length && text[at + 1] == '/') {
                while (at < text.Length && text[at] != '\n') at++;
                output.Append('\n');
                continue;
            }
            if (current == '/' && at + 1 < text.Length && text[at + 1] == '*') {
                at += 2;
                while (at + 1 < text.Length && !(text[at] == '*' && text[at + 1] == '/')) at++;
                at = Math.Min(text.Length, at + 2);
                output.Append(' ');
                continue;
            }
            if (current == '"' || current == '@' || current == '$') {
                var start = at;
                var scratch = new StringBuilder();
                var probe = at;
                if (TryReadString(text, ref probe, scratch)) {
                    at = probe;
                    output.Append(text, start, at - start);
                    continue;
                }
            }
            if (current == '\'') {
                output.Append(current);
                at++;
                while (at < text.Length && text[at] != '\'') {
                    if (text[at] == '\\') { output.Append(text[at]); at++; }
                    if (at < text.Length) { output.Append(text[at]); at++; }
                }
                if (at < text.Length) { output.Append(text[at]); at++; }
                continue;
            }
            output.Append(current);
            at++;
        }
        return output.ToString();
    }

    private static void ScanCode(string text, ref int at, StringBuilder output, bool stopAtCloseBrace, int closeBraces) {
        var braceDepth = 0;
        while (at < text.Length) {
            var current = text[at];
            if (current == '/' && at + 1 < text.Length && text[at + 1] == '/') {
                while (at < text.Length && text[at] != '\n') at++;
                output.Append('\n');
                continue;
            }
            if (current == '/' && at + 1 < text.Length && text[at + 1] == '*') {
                at += 2;
                while (at + 1 < text.Length && !(text[at] == '*' && text[at + 1] == '/')) at++;
                at = Math.Min(text.Length, at + 2);
                output.Append(' ');
                continue;
            }
            if (TryReadString(text, ref at, output))
                continue;
            if (current == '\'') {
                at++;
                while (at < text.Length && text[at] != '\'') {
                    if (text[at] == '\\') at++;
                    at++;
                }
                if (at < text.Length) at++;
                output.Append("''");
                continue;
            }
            if (stopAtCloseBrace) {
                if (current == '{') {
                    braceDepth++;
                    output.Append(current);
                    at++;
                    continue;
                }
                if (current == '}' && braceDepth == 0) {
                    if (CountRun(text, at, '}') >= closeBraces) {
                        at += closeBraces;
                        return;
                    }
                    output.Append(current);
                    at++;
                    continue;
                }
                if (current == '}' && braceDepth > 0) {
                    braceDepth--;
                    output.Append(current);
                    at++;
                    continue;
                }
            }
            output.Append(current);
            at++;
        }
    }

    private static bool TryReadString(string text, ref int at, StringBuilder output) {
        var i = at;
        var dollars = 0;
        var verbatim = false;
        if (text[i] == '@') {
            verbatim = true;
            i++;
            while (i < text.Length && text[i] == '$') { dollars++; i++; }
        } else {
            while (i < text.Length && text[i] == '$') { dollars++; i++; }
            if (dollars > 0 && i < text.Length && text[i] == '@') { verbatim = true; i++; }
        }
        if (i >= text.Length || text[i] != '"')
            return false;

        var quoteStart = i;
        var quoteRun = 0;
        while (i < text.Length && text[i] == '"') { quoteRun++; i++; }
        if (!verbatim && quoteRun >= 3) {
            if (dollars == 0) {
                var delimiter = new string('"', quoteRun);
                var close = text.IndexOf(delimiter, i, StringComparison.Ordinal);
                at = close < 0 ? text.Length : close + quoteRun;
                output.Append("\"\"");
                return true;
            }
            at = i;
            ScanRawInterpolatedContent(text, ref at, output, quoteRun, dollars);
            return true;
        }

        at = quoteStart + 1;
        if (dollars > 0) {
            ScanInterpolatedContent(text, ref at, output, verbatim);
            return true;
        }
        if (verbatim)
            ScanVerbatimString(text, ref at);
        else
            ScanRegularString(text, ref at);
        output.Append("\"\"");
        return true;
    }

    private static void ScanRegularString(string text, ref int at) {
        while (at < text.Length) {
            if (text[at] == '\\') { at += 2; continue; }
            if (text[at] == '"') { at++; return; }
            if (text[at] == '\n') return;
            at++;
        }
    }

    private static void ScanVerbatimString(string text, ref int at) {
        while (at < text.Length) {
            if (text[at] == '"') {
                if (at + 1 < text.Length && text[at + 1] == '"') { at += 2; continue; }
                at++;
                return;
            }
            at++;
        }
    }

    private static void ScanInterpolatedContent(string text, ref int at, StringBuilder output, bool verbatim) {
        while (at < text.Length) {
            var current = text[at];
            if (current == '{') {
                if (at + 1 < text.Length && text[at + 1] == '{') { at += 2; continue; }
                at++;
                output.Append(' ');
                ScanCode(text, ref at, output, stopAtCloseBrace: true, closeBraces: 1);
                output.Append(' ');
                continue;
            }
            if (current == '}') {
                if (at + 1 < text.Length && text[at + 1] == '}') { at += 2; continue; }
                at++;
                continue;
            }
            if (!verbatim && current == '\\') { at += 2; continue; }
            if (verbatim && current == '"' && at + 1 < text.Length && text[at + 1] == '"') { at += 2; continue; }
            if (current == '"') { at++; return; }
            if (!verbatim && current == '\n') return;
            at++;
        }
    }

    private static void ScanRawInterpolatedContent(string text, ref int at, StringBuilder output, int quoteRun, int dollars) {
        while (at < text.Length) {
            if (text[at] == '"') {
                var run = CountRun(text, at, '"');
                if (run >= quoteRun) {
                    at += quoteRun;
                    return;
                }
                at += run;
                continue;
            }
            if (text[at] == '{') {
                var run = CountRun(text, at, '{');
                if (run == dollars) {
                    at += run;
                    output.Append(' ');
                    ScanCode(text, ref at, output, stopAtCloseBrace: true, closeBraces: dollars);
                    output.Append(' ');
                    continue;
                }
                at += run;
                continue;
            }
            at++;
        }
    }

    private static int CountRun(string text, int at, char value) {
        var length = 0;
        while (at + length < text.Length && text[at + length] == value) length++;
        return length;
    }
}
