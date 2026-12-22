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
    public static PlSqlReason DynamicSql { get; } = new(CoverageEntryKind.ConstructNotWalked, "PLSQL0201", "dynamic SQL");

    public static PlSqlReason AnalyticFunction { get; } = new(CoverageEntryKind.ConstructNotWalked, "PLSQL0203", "analytic function");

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
    /// SQL that is an entry as a whole: a cursor's query, OPEN, FETCH, CLOSE, FORALL, and a statement with a form that this
    /// reader has no rows for. INTERIM RULE: P13c reads the cursor forms, FORALL, and the parts of <see cref="Subquery"/>,
    /// <see cref="BulkCollect"/> and <see cref="Returning"/>. For good stay WITH, set operators, inline views, hierarchical queries,
    /// PIVOT, MODEL and MERGE.
    /// </summary>
    public static PlSqlReason UnparsedSql(PlSqlSqlKeyword keyword) => keyword switch {
        PlSqlSqlKeyword.Merge => new(CoverageEntryKind.ConstructNotWalked, "PLSQL0202", "MERGE"),
        PlSqlSqlKeyword.Select => Sql("SELECT"),
        PlSqlSqlKeyword.With => Sql("WITH"),
        PlSqlSqlKeyword.Insert => Sql("INSERT"),
        PlSqlSqlKeyword.Update => Sql("UPDATE"),
        PlSqlSqlKeyword.Delete => Sql("DELETE"),
        PlSqlSqlKeyword.Open => Sql("OPEN"),
        PlSqlSqlKeyword.Fetch => Sql("FETCH"),
        PlSqlSqlKeyword.Close => Sql("CLOSE"),
        PlSqlSqlKeyword.ForAll => Sql("FORALL"),
        PlSqlSqlKeyword.CursorName => Sql("cursor FOR loop"),
    };

    // Parts of a statement that is read around them.
    public static PlSqlReason Subquery { get; } = Sql("subquery");
    public static PlSqlReason BulkCollect { get; } = Sql("BULK COLLECT");
    public static PlSqlReason Returning { get; } = Sql("RETURNING");
    public static PlSqlReason RemoteObject { get; } = Sql("remote object");

    private static PlSqlReason Sql(string construct) => new(CoverageEntryKind.ConstructNotWalked, "PLSQL0204", construct);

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
