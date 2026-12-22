namespace Poly.Extensions.PlSql.Syntax;

/// <summary>
/// A PL/SQL token's kind. Only the words Oracle reserves have their own kind (from <see cref="All"/> on, each named after
/// its word); every other word, LOOP and RETURN included, is an <see cref="Identifier"/>, because Oracle allows it as a name.
/// </summary>
internal enum PlSqlTokenKind {
    EndOfInput,
    Identifier,
    QuotedIdentifier,
    Number,
    String,
    /// <summary><c>:name</c>.</summary>
    Bind,
    /// <summary><c>&amp;name</c>: SQL*Plus puts any text here before Oracle sees the source.</summary>
    Substitution,
    /// <summary><c>$IF</c>, which runs to its <see cref="DirectiveEnd"/>.</summary>
    DirectiveIf,
    /// <summary><c>$ERROR</c>, which runs to its <see cref="DirectiveEnd"/>.</summary>
    DirectiveError,
    DirectiveEnd,
    /// <summary><c>$THEN</c>, <c>$ELSIF</c>, <c>$ELSE</c> or an inquiry such as <c>$$PLSQL_UNIT</c>.</summary>
    Directive,
    /// <summary>A SQL*Plus command between units: its whole line, because its text follows no PL/SQL rule.</summary>
    SqlPlusLine,
    /// <summary>Text of another language (a wrapped body, Java source), up to the unit's end.</summary>
    ForeignText,
    /// <summary>A <c>/</c> alone on its line.</summary>
    UnitEnd,
    /// <summary>A literal, quoted name or comment without an end; it runs to the end of the input.</summary>
    Unterminated,
    Unknown,

    // Only the matcher sees these, and only in a SQL statement: PlSqlReader gives them to tokens that it found by their
    // surroundings, because the table cannot look behind or balance what it does not know.
    /// <summary>The <c>(</c> of a subquery that the table reads.</summary>
    QueryMark,
    /// <summary>The first token of a subquery that it does not.</summary>
    UnreadQuery,
    /// <summary>The first token of an expression the table has no row for, such as an analytic function.</summary>
    UnreadExpression,
    /// <summary>Every other token of the two before.</summary>
    UnreadRest,
    /// <summary>The RETURNING or RETURN of a clause, which is no alias.</summary>
    ReturningMark,
    /// <summary>The BULK of BULK COLLECT after a select list, which is no alias either.</summary>
    BulkMark,
    /// <summary>The <c>@</c> of a remote object.</summary>
    RemoteMark,
    /// <summary>The <c>(</c> of <c>(+)</c>.</summary>
    OuterJoinMark,
    /// <summary>The <c>*</c> of <c>COUNT(*)</c>.</summary>
    AllRowsMark,
    /// <summary>The DISTINCT, UNIQUE or ALL that starts an aggregate's argument.</summary>
    QuantifierMark,

    Assign, Arrow, DotDot, Power, Concat, LabelOpen, LabelClose,
    Equal, NotEqual, Less, LessOrEqual, Greater, GreaterOrEqual,
    Percent, At, Plus, Minus, Star, Slash, LeftParen, RightParen, Comma, Semicolon, Dot,

    // Oracle Database 19c PL/SQL Language Reference, table D-1.
    All, Alter, And, Any, As, Asc, At_, Begin, Between, By, Case, Check, Cluster, Clusters, Colauth, Columns, Compress,
    Connect, Crash, Create, Cursor, Declare, Default, Desc, Distinct, Drop, Else, End, Exception, Exclusive, Fetch, For,
    From, Function, Goto, Grant, Group, Having, Identified, If, In, Index, Indexes, Insert, Intersect, Into, Is, Like,
    Lock, Minus_, Mode, Nocompress, Not, Nowait, Null, Of, On, Option, Or, Order, Overlaps, Procedure, Public, Resource,
    Revoke, Select, Share, Size, Sql, Start, Subtype, Tabauth, Table, Then, To, Type, Union, Unique, Update, Values, View,
    Views, When, Where, With,
}
