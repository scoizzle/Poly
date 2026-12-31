namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>
/// Cheap iterative pre-scan of a document's delimiter nesting before Roslyn lexes or parses it.
/// Roslyn's lexer recurses per nested delimiter inside interpolation holes; a pathological file can
/// overflow the stack before any post-parse depth check runs. Counting raw opens is conservative:
/// language constructs inside strings/comments only make the bound fire earlier, never miss a deep
/// code path, and the fallback identifier scan remains a superset.
/// </summary>
internal static class RoslynNesting {
    // Roslyn parses 2000 nested delimiters safely on a 1.5 MB stack; 2048 leaves headroom
    // below the crash point while still allowing the existing 512-post-parse depth ledger to keep its tree.
    internal const int MaxDepth = 2048;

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
