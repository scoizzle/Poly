using System.Collections.Immutable;

using Poly.Extensions.Ingestion;

namespace Poly.Extensions.PlSql.Syntax;

/// <summary>Why the reader left something out: the entry's kind, construct and stable code.</summary>
internal readonly record struct PlSqlReason(CoverageEntryKind Kind, string Code, string Construct) {
    public static PlSqlReason NotUnderstood(string construct) => new(CoverageEntryKind.ConstructNotWalked, "PLSQL0101", construct);
    public static PlSqlReason HeaderNotUnderstood { get; } = new(CoverageEntryKind.MemberNotUnderstood, "PLSQL0102", "subprogram header");
    public static PlSqlReason ExternalSubprogram { get; } = new(CoverageEntryKind.MemberNotUnderstood, "PLSQL0102", "external call specification");
    public static PlSqlReason SqlPlusCommand { get; } = new(CoverageEntryKind.ConstructNotWalked, "PLSQL0103", "SQL*Plus command");
    public static PlSqlReason SubstitutionVariable { get; } = new(CoverageEntryKind.ConstructNotWalked, "PLSQL0103", "substitution variable");
    public static PlSqlReason ConditionalCompilation { get; } = new(CoverageEntryKind.ConstructNotWalked, "PLSQL0103", "conditional compilation");
    public static PlSqlReason WrappedSource { get; } = new(CoverageEntryKind.DocumentNotRead, "PLSQL0104", "wrapped source");
    public static PlSqlReason NothingToRead { get; } = new(CoverageEntryKind.DocumentNotRead, "PLSQL0104", "document without a unit");
    public static PlSqlReason InvalidEncoding { get; } = new(CoverageEntryKind.DocumentNotRead, "PLSQL0104", "document that is not UTF-8");
    public static PlSqlReason NestingLimit { get; } = new(CoverageEntryKind.ConstructNotWalked, "PLSQL0105", "nesting limit");
    public static PlSqlReason UnitOutsideScope(string construct) => new(CoverageEntryKind.Excluded, "PLSQL0106", construct);
    public static PlSqlReason MissingBody { get; } = new(CoverageEntryKind.MemberNotUnderstood, "PLSQL0110", "subprogram without a body");

    /// <summary>A name that nothing read here declares, or a declared type Poly does not model.</summary>
    public static PlSqlReason Unresolved(string construct) => new(CoverageEntryKind.ReferenceUnresolved, "PLSQL0301", construct);
    public static PlSqlReason OverloadUndecided { get; } = new(CoverageEntryKind.ConstructNotWalked, "PLSQL0302", "call without one matching signature");
    /// <summary>A row whose values are not one for each target.</summary>
    public static PlSqlReason ValueCount { get; } = new(CoverageEntryKind.ConstructNotWalked, "PLSQL0302", "values that do not match their targets");
    public static PlSqlReason MayBeColumn { get; } = new(CoverageEntryKind.ReferenceUnresolved, "PLSQL0303", "name that may be a column");
    public static PlSqlReason NoConversion(string construct) => new(CoverageEntryKind.ConstructNotWalked, "PLSQL0304", construct);
    /// <summary>Oracle's documentation contradicts itself (<see cref="OracleContested"/>).</summary>
    public static PlSqlReason ContestedConversion(string construct) => new(CoverageEntryKind.ConstructNotWalked, "PLSQL0305", construct);
    /// <summary>The binder gave an expression no type and no entry says why: a defect here, never a silent gap.</summary>
    public static PlSqlReason Untyped { get; } = new(CoverageEntryKind.ConstructNotWalked, "PLSQL0901", "expression without a type");

    /// <summary>
    /// The SQL that is never read, with the code of its entry: the table that says it. A statement or query that holds one of these is
    /// an entry as a whole; dynamic SQL, an analytic function and a remote name are entries of their own inside what is read. A form
    /// is known by the tokens it starts with, and the first in this order names the entry.
    /// </summary>
    public static ImmutableArray<(string Code, string Construct, string[] Starts)> UnreadSql { get; } = [
        ("PLSQL0201", "dynamic SQL", []),
        ("PLSQL0202", "MERGE", []),
        ("PLSQL0203", "analytic function", []),
        ("PLSQL0204", "remote object", []),
        ("PLSQL0204", "WITH", ["( WITH"]),
        ("PLSQL0204", "set operator", ["UNION", "INTERSECT", "MINUS", "EXCEPT ("]),
        ("PLSQL0204", "cursor expression", ["CURSOR ("]),
        ("PLSQL0204", "inline view", ["FROM (", "JOIN (", "LATERAL (", "APPLY (", "INTO ( SELECT", "UPDATE ("]),
        ("PLSQL0204", "table function", ["TABLE (", "THE ("]),
        ("PLSQL0204", "hierarchical query", ["CONNECT BY", "START WITH"]),
        ("PLSQL0204", "PIVOT", ["PIVOT (", "PIVOT XML", "UNPIVOT (", "UNPIVOT INCLUDE", "UNPIVOT EXCLUDE"]),
        ("PLSQL0204", "MODEL", ["MODEL DIMENSION", "MODEL PARTITION", "MODEL MAIN", "MODEL REFERENCE", "MODEL RETURN", "MODEL IGNORE", "MODEL KEEP", "MODEL UNIQUE"]),
        ("PLSQL0204", "row pattern", ["MATCH_RECOGNIZE ("]),
        ("PLSQL0204", "grouping sets", ["ROLLUP (", "CUBE (", "GROUPING SETS"]),
        ("PLSQL0204", "row limit", ["FETCH FIRST", "FETCH NEXT"]),
        ("PLSQL0204", "flashback query", ["AS OF", "VERSIONS BETWEEN"]),
        ("PLSQL0204", "NATURAL JOIN", ["NATURAL JOIN", "NATURAL INNER", "NATURAL LEFT", "NATURAL RIGHT", "NATURAL FULL"]),
        ("PLSQL0204", "multitable INSERT", ["INSERT ALL", "INSERT FIRST"]),
        ("PLSQL0204", "error logging", ["LOG ERRORS"]),
    ];

    public static PlSqlReason DynamicSql { get; } = OfSql("dynamic SQL");
    public static PlSqlReason AnalyticFunction { get; } = OfSql("analytic function");
    public static PlSqlReason RemoteObject { get; } = OfSql("remote object");

    private static PlSqlReason OfSql(string construct) =>
        new(CoverageEntryKind.ConstructNotWalked, UnreadSql.First(row => row.Construct == construct).Code, construct);

    /// <summary>Names the form that keeps SQL from being read, or says that the statement as it stands matches none.</summary>
    /// <param name="skipped">The text of the entry.</param>
    /// <param name="keyword">What the statement is; null for a subquery.</param>
    public static PlSqlReason OfSql(ReadOnlySpan<PlSqlToken> skipped, PlSqlSqlKeyword? keyword) {
        if (keyword is PlSqlSqlKeyword.Merge)
            return OfSql("MERGE");
        if (keyword is PlSqlSqlKeyword.With)
            return OfSql("WITH");
        foreach (var (code, construct, starts) in UnreadSql) {
            foreach (var start in starts) {
                if (Holds(skipped, start.Split(' ')))
                    return new(CoverageEntryKind.ConstructNotWalked, code, construct);
            }
        }
        return new(CoverageEntryKind.ConstructNotWalked, "PLSQL0204", keyword is { } statement ? NameOf(statement) : "subquery");

        static bool Holds(ReadOnlySpan<PlSqlToken> tokens, string[] words) {
            for (var i = 0; i + words.Length <= tokens.Length; i++) {
                var at = 0;
                while (at < words.Length && tokens[i + at].Text.Equals(words[at], StringComparison.OrdinalIgnoreCase))
                    at++;
                if (at == words.Length)
                    return true;
            }
            return false;
        }
    }

    private static string NameOf(PlSqlSqlKeyword keyword) => keyword switch {
        PlSqlSqlKeyword.Select => "SELECT",
        PlSqlSqlKeyword.With => "WITH",
        PlSqlSqlKeyword.Insert => "INSERT",
        PlSqlSqlKeyword.Update => "UPDATE",
        PlSqlSqlKeyword.Delete => "DELETE",
        PlSqlSqlKeyword.Merge => "MERGE",
        PlSqlSqlKeyword.Open => "OPEN",
        PlSqlSqlKeyword.Fetch => "FETCH",
        PlSqlSqlKeyword.Close => "CLOSE",
        PlSqlSqlKeyword.ForAll => "FORALL",
        PlSqlSqlKeyword.CursorName => "cursor FOR loop",
    };

    /// <summary>Names what made <paramref name="skipped"/> unreadable, or says it is a <paramref name="construct"/>.</summary>
    public static PlSqlReason Of(ReadOnlySpan<PlSqlToken> skipped, string construct) {
        PlSqlReason? found = null;
        for (var i = 0; i < skipped.Length; i++) {
            var token = skipped[i];
            var next = i + 1 < skipped.Length ? skipped[i + 1] : default;
            switch (token.Kind) {
                case PlSqlTokenKind.Unterminated: return NotUnderstood("unterminated literal, name or comment");
                case PlSqlTokenKind.Substitution: return SubstitutionVariable;
                case PlSqlTokenKind.DirectiveIf or PlSqlTokenKind.DirectiveError or PlSqlTokenKind.DirectiveEnd or PlSqlTokenKind.Directive:
                    return ConditionalCompilation;
                case PlSqlTokenKind.At: found ??= NotUnderstood("remote call"); break;
                case PlSqlTokenKind.Identifier when token.IsWord("MULTISET"): found ??= NotUnderstood("MULTISET"); break;
                case PlSqlTokenKind.Identifier when token.IsWord("MEMBER") && next.Kind == PlSqlTokenKind.Of: found ??= NotUnderstood("MEMBER OF"); break;
                case PlSqlTokenKind.Identifier when token.IsWord("TREAT") && next.Kind == PlSqlTokenKind.LeftParen: found ??= NotUnderstood("TREAT"); break;
                case PlSqlTokenKind.Identifier when i == 0 && token.IsWord("PIPE") && next.Kind != default && next.IsWord("ROW"):
                    found ??= NotUnderstood("PIPE ROW");
                    break;
                case PlSqlTokenKind.Is when next.Kind != default && next.IsWord("OBJECT"): found ??= NotUnderstood("object type"); break;
            }
        }
        return found ?? NotUnderstood(construct);
    }
}
