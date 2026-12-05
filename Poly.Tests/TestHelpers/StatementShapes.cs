using System.Text.RegularExpressions;

using Poly.DomainModeling.Language;

namespace Poly.Tests.TestHelpers;

/// <summary>
/// The statement-nesting documents and their offsets, shared by <c>StatementLimitsTests</c>,
/// <c>RecursivePassDepthTests</c> and the integration suite's cross-door depth test.
/// </summary>
public static partial class StatementShapes {
    /// <summary>
    /// A document whose one action nests statements <paramref name="depth"/> deep. <c>nestif</c>: that many nested
    /// <c>if</c> blocks. <c>elseif</c>: one <c>if</c> and <paramref name="depth"/> - 1 <c>else if</c> rungs.
    /// <c>forif</c>: one <c>for</c> holding <paramref name="depth"/> - 1 nested <c>if</c> blocks. <c>combined</c>:
    /// <c>nestif</c> whose innermost condition is 256 nested <c>not</c>s (the expression limit under the statement limit).
    /// </summary>
    public static string Document(string shape, int depth) {
        const string head = "domain D\nL: entity { N: Text }\nE: entity {\n  Flag: Boolean\n  Note: Text\n  Lines: many L\n";
        return shape switch {
            "nestif" => head + "  Go: action {\n    " + Ifs(depth) + "assign Note to \"x\"\n" + Closes(depth) + "\n  }\n}\n",
            "elseif" => head + "  Go: action {\n    if (Flag) { assign Note to \"x\" }"
                + string.Concat(Enumerable.Repeat(" else if (Flag) { assign Note to \"x\" }", depth - 1)) + "\n  }\n}\n",
            "forif" => head + "  Go: action {\n    for l in Lines { " + Ifs(depth - 1) + "assign Note to \"x\"\n"
                + Closes(depth - 1) + "}\n  }\n}\n",
            "combined" => head + "  Go: action {\n    " + Ifs(depth - 1) + "if (" + Nots(DslLimits.MaxExpressionDepth)
                + ") { assign Note to \"x\" }\n" + Closes(depth - 1) + "\n  }\n}\n",
            _ => throw new InvalidOperationException(shape),
        };

        static string Ifs(int n) => string.Concat(Enumerable.Repeat("if (Flag) { ", n));
        static string Closes(int n) => string.Concat(Enumerable.Repeat("} ", n));
    }

    /// <summary><paramref name="levels"/> nested <c>not</c>s over a Boolean property.</summary>
    public static string Nots(int levels) => string.Concat(Enumerable.Repeat("not ", levels)) + "Flag";

    [GeneratedRegex(@"\b(if|for) ")]
    private static partial Regex StatementHead();

    /// <summary>The zero-based offset of the <paramref name="ordinal"/>th (1-based) <c>if</c> or <c>for</c> head in document order.</summary>
    public static int HeadOffset(string document, int ordinal) => StatementHead().Matches(document)[ordinal - 1].Index;

    /// <summary>The 1-based line and column of a zero-based offset.</summary>
    public static (int Line, int Column) Position(string document, int offset) {
        var lineStart = document.LastIndexOf('\n', Math.Max(0, offset - 1)) + 1;
        return (document.AsSpan(0, offset).Count('\n') + 1, offset - lineStart + 1);
    }
}