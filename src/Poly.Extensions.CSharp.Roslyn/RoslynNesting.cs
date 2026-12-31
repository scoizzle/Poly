namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>
/// Cheap iterative pre-scan of a document's delimiter nesting before Roslyn lexes or parses it.
/// Roslyn's lexer recurses per nested delimiter inside interpolation holes; a pathological file can
/// overflow the stack before any post-parse depth check runs. Counting raw opens is conservative:
/// language constructs inside strings/comments only make the bound fire earlier, never miss a deep
/// code path, and the fallback identifier scan remains a superset.
/// </summary>
internal static class RoslynNesting {
    // Nested interpolation holes recurse more deeply per raw brace than ordinary delimiters: 1000
    // nested delimiters/holes scan safely on a default-stack worker thread, while 1500 nested holes
    // overflow. 1000 leaves headroom below that crash point and above the 512 post-parse depth ledger.
    internal const int MaxDepth = 1000;

    internal static bool ExceedsLimit(string text) {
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
            if (paren + bracket + brace > MaxDepth)
                return true;
        }
        return false;
    }
}