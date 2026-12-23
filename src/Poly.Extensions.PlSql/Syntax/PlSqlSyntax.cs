using System.Collections.Immutable;

namespace Poly.Extensions.PlSql.Syntax;

/// <summary>Token indexes <c>[Start, End)</c> of one document. The exact source span is <see cref="PlSqlDocument.SpanOf"/>.</summary>
internal readonly record struct TokenRange(int Start, int End) {
    public int Length => End - Start;
}

/// <summary>A name as written and as Oracle looks it up: upper case, or the exact text between double quotes.</summary>
internal sealed record PlSqlName(TokenRange Range, string Written, string Folded) : PlSqlSyntax(Range);

/// <summary>
/// What the reader understood of a document, for the binder to lower to Poly nodes. It is not a program: nothing executes
/// it or generates from it, and it never leaves the module (docs/decisions/2026-12-22-plsql-tree-is-analysis-only.md).
/// An <c>Unread</c> form stands where a ledger entry covers the source; a name that its text holds may mean what the
/// unread form declared, so such a name cannot be resolved outwards past it.
/// </summary>
internal closed record PlSqlSyntax(TokenRange Range);

/// <summary><c>a.b.c</c> where the grammar allows only a name.</summary>
internal sealed record PlSqlQualifiedName(TokenRange Range, ImmutableArray<PlSqlName> Parts) : PlSqlSyntax(Range) {
    public string Folded => string.Join('.', Parts.Select(static part => part.Folded));
}

// Units.

internal closed record PlSqlUnit(TokenRange Range) : PlSqlSyntax(Range);

/// <summary>A package specification or body. <paramref name="Name"/> is null when the header does not state one.</summary>
internal sealed record PlSqlPackage(TokenRange Range, PlSqlQualifiedName? Name, bool IsBody, ImmutableArray<PlSqlHeaderProperty> Properties, PlSqlBody Body) : PlSqlUnit(Range);

internal sealed record PlSqlStandaloneSubprogram(TokenRange Range, PlSqlSubprogram Subprogram) : PlSqlUnit(Range);

/// <summary>A block outside any unit, with the labels before it.</summary>
internal sealed record PlSqlAnonymousBlock(TokenRange Range, PlSqlBlock Block, ImmutableArray<PlSqlLabel> Labels) : PlSqlUnit(Range);

internal sealed record PlSqlUnreadUnit(TokenRange Range) : PlSqlUnit(Range);

/// <summary>The declarations, statements and exception handlers of a package, a subprogram or a block.</summary>
internal sealed record PlSqlBody(
    TokenRange Range,
    ImmutableArray<PlSqlDeclaration> Declarations,
    ImmutableArray<PlSqlStatement> Statements,
    ImmutableArray<PlSqlHandler> Handlers) : PlSqlSyntax(Range);

/// <summary><c>WHEN a OR b THEN</c>; no names when the ledger covers them.</summary>
internal sealed record PlSqlHandler(TokenRange Range, ImmutableArray<PlSqlQualifiedName> Exceptions, ImmutableArray<PlSqlStatement> Statements)
    : PlSqlSyntax(Range);

// Declarations.

internal closed record PlSqlDeclaration(TokenRange Range) : PlSqlSyntax(Range);

internal sealed record PlSqlVariable(
    TokenRange Range, PlSqlName Name, bool IsConstant, PlSqlTypeReference Type, bool IsNotNull, PlSqlExpression? Initializer) : PlSqlDeclaration(Range);

internal sealed record PlSqlSubtype(TokenRange Range, PlSqlName Name, PlSqlTypeReference Type, bool IsNotNull) : PlSqlDeclaration(Range);

internal sealed record PlSqlRecordType(TokenRange Range, PlSqlName Name, ImmutableArray<PlSqlField> Fields) : PlSqlDeclaration(Range);

internal sealed record PlSqlField(
    TokenRange Range, PlSqlName Name, PlSqlTypeReference Type, bool IsNotNull, PlSqlExpression? Initializer) : PlSqlSyntax(Range);

/// <summary>A nested table; an associative array when it has an <paramref name="IndexType"/>; a varray when it has a <paramref name="Limit"/>.</summary>
internal sealed record PlSqlCollectionType(
    TokenRange Range, PlSqlName Name, PlSqlTypeReference Element, bool IsNotNull, PlSqlTypeReference? IndexType, PlSqlExpression? Limit)
    : PlSqlDeclaration(Range);

internal sealed record PlSqlRefCursorType(TokenRange Range, PlSqlName Name, PlSqlTypeReference? ReturnType) : PlSqlDeclaration(Range);

internal sealed record PlSqlException(TokenRange Range, PlSqlName Name) : PlSqlDeclaration(Range);

/// <summary>A cursor; <paramref name="Query"/> is null when it is only declared.</summary>
internal sealed record PlSqlCursor(
    TokenRange Range, PlSqlName Name, ImmutableArray<PlSqlParameter> Parameters, PlSqlTypeReference? ReturnType, PlSqlRowSource? Query)
    : PlSqlDeclaration(Range);

/// <summary>A pragma; its arguments convert nothing, so they stay tokens.</summary>
internal sealed record PlSqlPragma(TokenRange Range, PlSqlName Name) : PlSqlDeclaration(Range);

/// <summary>
/// A procedure or function. <paramref name="Body"/> is null for a declaration without one: a specification's member or a
/// forward declaration.
/// </summary>
internal sealed record PlSqlSubprogram(TokenRange Range, PlSqlSubprogramHeader Header, PlSqlBody? Body) : PlSqlDeclaration(Range);

/// <summary>
/// A subprogram's header. When <paramref name="IsRead"/> is false the ledger covers it: its parameters are unknown, not
/// absent. A function has a <paramref name="ReturnType"/>. <paramref name="Properties"/> have no meaning here.
/// </summary>
internal sealed record PlSqlSubprogramHeader(
    TokenRange Range, bool IsFunction, PlSqlQualifiedName? Name, ImmutableArray<PlSqlParameter> Parameters,
    PlSqlTypeReference? ReturnType, ImmutableArray<PlSqlHeaderProperty> Properties, bool IsRead) : PlSqlSyntax(Range);

internal sealed record PlSqlHeaderProperty(TokenRange Range, PlSqlName Keyword) : PlSqlSyntax(Range);

internal enum PlSqlParameterMode { In, Out, InOut }

internal sealed record PlSqlParameter(
    TokenRange Range, PlSqlName Name, PlSqlParameterMode Mode, bool IsNoCopy, PlSqlTypeReference Type, PlSqlExpression? Default) : PlSqlSyntax(Range);

/// <summary>A declaration the ledger covers, with the name it declares when that could be told.</summary>
internal sealed record PlSqlUnreadDeclaration(TokenRange Range, PlSqlName? Name) : PlSqlDeclaration(Range);

// Declared types, as written.

internal closed record PlSqlTypeReference(TokenRange Range) : PlSqlSyntax(Range);

internal sealed record PlSqlNamedType(TokenRange Range, PlSqlQualifiedName Name, PlSqlTypeConstraint? Constraint) : PlSqlTypeReference(Range);

/// <summary><c>DOUBLE PRECISION</c> or <c>LONG RAW</c>.</summary>
internal sealed record PlSqlTwoWordType(TokenRange Range, PlSqlName First, PlSqlName Second) : PlSqlTypeReference(Range);

/// <summary><c>TIMESTAMP WITH [LOCAL] TIME ZONE</c>; without a zone it is a <see cref="PlSqlNamedType"/>.</summary>
internal sealed record PlSqlZonedTimestampType(TokenRange Range, PlSqlExpression? Precision, bool IsLocal) : PlSqlTypeReference(Range);

internal sealed record PlSqlIntervalType(TokenRange Range, PlSqlIntervalField From, PlSqlIntervalField To) : PlSqlTypeReference(Range);

/// <summary><c>name%TYPE</c> or <c>name%ROWTYPE</c>.</summary>
internal sealed record PlSqlAnchoredType(TokenRange Range, PlSqlQualifiedName Anchor, bool IsRowType) : PlSqlTypeReference(Range);

internal closed record PlSqlTypeConstraint(TokenRange Range) : PlSqlSyntax(Range);

internal enum PlSqlLengthUnit { Unstated, Byte, Char }

/// <summary><c>(p)</c>, <c>(p, s)</c> or <c>(n CHAR)</c>; <paramref name="Size"/> is null for <c>*</c>.</summary>
internal sealed record PlSqlSizeConstraint(TokenRange Range, PlSqlExpression? Size, PlSqlLengthUnit Unit, PlSqlExpression? Scale) : PlSqlTypeConstraint(Range);

/// <summary><c>RANGE low..high</c>.</summary>
internal sealed record PlSqlRangeConstraint(TokenRange Range, PlSqlExpression Low, PlSqlExpression High) : PlSqlTypeConstraint(Range);

/// <summary>A field of an interval type or literal: <c>DAY(3)</c>, <c>SECOND(2, 6)</c>.</summary>
internal sealed record PlSqlIntervalField(TokenRange Range, PlSqlName Name, ImmutableArray<PlSqlExpression> Precisions) : PlSqlSyntax(Range);

// Statements. A range includes the closing semicolon.

internal closed record PlSqlStatement(TokenRange Range) : PlSqlSyntax(Range);

internal sealed record PlSqlAssignment(TokenRange Range, PlSqlExpression Target, PlSqlExpression Value) : PlSqlStatement(Range);

internal sealed record PlSqlCall(TokenRange Range, PlSqlExpression Callee) : PlSqlStatement(Range);

internal sealed record PlSqlNullStatement(TokenRange Range) : PlSqlStatement(Range);

internal sealed record PlSqlReturn(TokenRange Range, PlSqlExpression? Value) : PlSqlStatement(Range);

internal sealed record PlSqlRaise(TokenRange Range, PlSqlQualifiedName? Exception) : PlSqlStatement(Range);

internal sealed record PlSqlGoto(TokenRange Range, PlSqlName Label) : PlSqlStatement(Range);

/// <summary><c>&lt;&lt;name&gt;&gt;</c>; it labels the statement after it.</summary>
internal sealed record PlSqlLabel(TokenRange Range, PlSqlName Name) : PlSqlStatement(Range);

/// <summary><c>EXIT</c>, or <c>CONTINUE</c> when <paramref name="IsContinue"/>.</summary>
internal sealed record PlSqlExit(TokenRange Range, bool IsContinue, PlSqlName? Label, PlSqlExpression? Condition) : PlSqlStatement(Range);

internal enum PlSqlTransactionAction { Commit, Rollback, Savepoint }

internal sealed record PlSqlTransactionControl(TokenRange Range, PlSqlTransactionAction Action, PlSqlName? Savepoint) : PlSqlStatement(Range);

internal sealed record PlSqlPragmaStatement(TokenRange Range, PlSqlPragma Pragma) : PlSqlStatement(Range);

internal sealed record PlSqlIf(TokenRange Range, ImmutableArray<PlSqlBranch> Branches, ImmutableArray<PlSqlStatement> Else) : PlSqlStatement(Range);

/// <summary>A CASE statement; <paramref name="Selector"/> is null for a searched one.</summary>
internal sealed record PlSqlCaseStatement(
    TokenRange Range, PlSqlExpression? Selector, ImmutableArray<PlSqlBranch> Branches, ImmutableArray<PlSqlStatement> Else) : PlSqlStatement(Range);

/// <summary>A guarded body: IF, ELSIF or WHEN, the condition or compared value, and the statements.</summary>
internal sealed record PlSqlBranch(TokenRange Range, PlSqlExpression Condition, ImmutableArray<PlSqlStatement> Statements) : PlSqlSyntax(Range);

internal sealed record PlSqlLoop(TokenRange Range, ImmutableArray<PlSqlStatement> Statements) : PlSqlStatement(Range);

internal sealed record PlSqlWhile(TokenRange Range, PlSqlExpression Condition, ImmutableArray<PlSqlStatement> Statements) : PlSqlStatement(Range);

/// <summary>
/// An integer FOR loop. When its head was not read, <paramref name="High"/> is null and <paramref name="Low"/> is the unread
/// range; <paramref name="Index"/> is null when even the index name was not. <c>REVERSE -1..n</c> and <c>REVERSE (a)..n</c>
/// are read as reversed unless this unit declares a REVERSE around the loop; one declared in another unit is not seen.
/// </summary>
internal sealed record PlSqlNumericFor(
    TokenRange Range, PlSqlName? Index, bool IsReverse, PlSqlExpression Low, PlSqlExpression? High, ImmutableArray<PlSqlStatement> Statements)
    : PlSqlStatement(Range);

/// <summary>A FOR loop over the rows of a cursor or a query.</summary>
internal sealed record PlSqlCursorFor(TokenRange Range, PlSqlName Record, PlSqlRowSource Source, ImmutableArray<PlSqlStatement> Statements)
    : PlSqlStatement(Range);

internal sealed record PlSqlBlock(TokenRange Range, PlSqlBody Body) : PlSqlStatement(Range);

internal sealed record PlSqlSqlStatement(TokenRange Range, PlSqlSqlForm Sql) : PlSqlStatement(Range);

internal enum PlSqlForAllKind { Range, IndicesOf, ValuesOf }

/// <summary><c>FORALL i IN low..high</c>, <c>INDICES OF collection [BETWEEN low AND high]</c> or <c>VALUES OF collection</c>, and the
/// statement it repeats.</summary>
internal sealed record PlSqlForAll(
    TokenRange Range, PlSqlName Index, PlSqlForAllKind Kind, PlSqlExpression? Collection, PlSqlExpression? Low, PlSqlExpression? High, PlSqlStatement Statement)
    : PlSqlStatement(Range);

/// <summary><c>OPEN cursor</c> or <c>OPEN cursor(arguments)</c>.</summary>
internal sealed record PlSqlOpen(TokenRange Range, PlSqlExpression Cursor) : PlSqlStatement(Range);

/// <summary><c>OPEN cursor FOR SELECT …</c>.</summary>
internal sealed record PlSqlOpenFor(TokenRange Range, PlSqlExpression Cursor, PlSqlQuery Query) : PlSqlStatement(Range);

internal sealed record PlSqlFetch(TokenRange Range, PlSqlExpression Cursor, PlSqlIntoClause Into, PlSqlExpression? Limit) : PlSqlStatement(Range);

internal sealed record PlSqlClose(TokenRange Range, PlSqlExpression Cursor) : PlSqlStatement(Range);

/// <summary>EXECUTE IMMEDIATE. The ledger covers what the text does; the expressions that build it and its binds are read.</summary>
internal sealed record PlSqlExecuteImmediate(
    TokenRange Range, PlSqlExpression Text, PlSqlIntoClause? Into, ImmutableArray<PlSqlUsingArgument> Using, PlSqlIntoClause? ReturningInto)
    : PlSqlStatement(Range);

/// <summary><c>[BULK COLLECT] INTO a, b</c>.</summary>
internal sealed record PlSqlIntoClause(TokenRange Range, bool IsBulkCollect, ImmutableArray<PlSqlExpression> Targets) : PlSqlSyntax(Range);

/// <summary><c>OPEN cursor FOR text USING …</c>.</summary>
internal sealed record PlSqlOpenDynamic(TokenRange Range, PlSqlExpression Cursor, PlSqlExpression Text, ImmutableArray<PlSqlUsingArgument> Using)
    : PlSqlStatement(Range);

internal sealed record PlSqlUsingArgument(TokenRange Range, PlSqlParameterMode Mode, PlSqlExpression Value) : PlSqlSyntax(Range);

internal sealed record PlSqlUnreadStatement(TokenRange Range) : PlSqlStatement(Range);

// SQL.

internal enum PlSqlSqlKeyword { Select, With, Insert, Update, Delete, Merge, Open, Fetch, Close, ForAll, CursorName }

/// <summary>What gives a cursor or a FOR loop its rows.</summary>
internal closed record PlSqlRowSource(TokenRange Range) : PlSqlSyntax(Range);

/// <summary>
/// SQL that the ledger covers: its tokens, without the semicolon or the parentheses around them, and what it
/// starts with (<see cref="PlSqlSqlKeyword.CursorName"/> for what a FOR loop has in place of a query or a cursor).
/// </summary>
internal sealed record PlSqlSqlForm(TokenRange Range, PlSqlSqlKeyword Keyword) : PlSqlRowSource(Range);

/// <summary><c>cursor</c> or <c>cursor(arguments)</c> where a FOR loop takes its rows from.</summary>
internal sealed record PlSqlCursorReference(TokenRange Range, PlSqlExpression Cursor) : PlSqlRowSource(Range);

internal sealed record PlSqlSelectInto(TokenRange Range, PlSqlQuery Query) : PlSqlStatement(Range);

/// <summary>INSERT. One of <paramref name="Values"/> (null without a list), <paramref name="Record"/> and
/// <paramref name="Query"/> is what it inserts.</summary>
internal sealed record PlSqlInsert(
    TokenRange Range, PlSqlTable Table, ImmutableArray<PlSqlQualifiedName> Columns, ImmutableArray<PlSqlExpression>? Values, PlSqlExpression? Record, PlSqlQuery? Query,
    PlSqlReturning? Returning)
    : PlSqlStatement(Range);

/// <summary>UPDATE. <paramref name="Record"/> is the one of <c>SET ROW = record</c>, which has no other assignment.</summary>
internal sealed record PlSqlUpdate(
    TokenRange Range, PlSqlTable Table, ImmutableArray<PlSqlSetClause> Assignments, PlSqlExpression? Record, PlSqlExpression? Where, PlSqlQualifiedName? CurrentOf,
    PlSqlReturning? Returning) : PlSqlStatement(Range);

internal sealed record PlSqlDelete(TokenRange Range, PlSqlTable Table, PlSqlExpression? Where, PlSqlQualifiedName? CurrentOf, PlSqlReturning? Returning)
    : PlSqlStatement(Range);

/// <summary><c>RETURNING a, b INTO …</c>: what the changed rows hold.</summary>
internal sealed record PlSqlReturning(TokenRange Range, ImmutableArray<PlSqlExpression> Values, PlSqlIntoClause Into) : PlSqlSyntax(Range);

/// <summary><c>column = value</c>, or <c>(a, b) = (SELECT …)</c>.</summary>
internal sealed record PlSqlSetClause(TokenRange Range, ImmutableArray<PlSqlQualifiedName> Columns, PlSqlExpression Value) : PlSqlSyntax(Range);

/// <summary>A SELECT over tables. Only a SELECT INTO statement has an <paramref name="Into"/>.</summary>
internal sealed record PlSqlQuery(
    TokenRange Range, ImmutableArray<PlSqlSelectItem> Items, PlSqlIntoClause? Into, ImmutableArray<PlSqlTableTree> From, PlSqlExpression? Where,
    ImmutableArray<PlSqlExpression> GroupBy, PlSqlExpression? Having, ImmutableArray<PlSqlExpression> OrderBy, PlSqlForUpdate? ForUpdate) : PlSqlRowSource(Range);

/// <summary>An expression; or every column, of the table <paramref name="Qualifier"/> names if there is one.</summary>
internal sealed record PlSqlSelectItem(TokenRange Range, PlSqlExpression? Value, PlSqlQualifiedName? Qualifier, PlSqlName? Alias) : PlSqlSyntax(Range);

/// <summary>A table and what is joined to it, in order. The tables between the commas of a FROM are one each.</summary>
internal sealed record PlSqlTableTree(TokenRange Range, PlSqlTable First, ImmutableArray<PlSqlJoin> Joins) : PlSqlSyntax(Range);

/// <summary>A table a statement names. Neither a partition nor a sample changes what its columns are. The ledger covers the name of a
/// remote one.</summary>
internal sealed record PlSqlTable(TokenRange Range, PlSqlQualifiedName Name, bool IsRemote, PlSqlName? Partition, PlSqlExpression? Sample, PlSqlName? Alias)
    : PlSqlSyntax(Range);

internal enum PlSqlJoinKind { Inner, Cross, Left, Right, Full }

internal sealed record PlSqlJoin(TokenRange Range, PlSqlJoinKind Kind, PlSqlTable Table, PlSqlExpression? On, ImmutableArray<PlSqlName> Using) : PlSqlSyntax(Range);

/// <summary>It converts nothing, so its columns are only names.</summary>
internal sealed record PlSqlForUpdate(TokenRange Range, ImmutableArray<PlSqlQualifiedName> Columns, PlSqlExpression? Wait) : PlSqlSyntax(Range);

// Expressions. Parentheses leave no form; they are inside the range of the expression around them and outside the range of
// the one between them. A chain such as a || b || c is nested to the left without a limit, so walk it with a loop.

internal closed record PlSqlExpression(TokenRange Range) : PlSqlSyntax(Range);

internal sealed record PlSqlNameExpression(TokenRange Range, PlSqlName Name) : PlSqlExpression(Range);

/// <summary><c>:name</c>.</summary>
internal sealed record PlSqlBindExpression(TokenRange Range, string Name) : PlSqlExpression(Range);

/// <summary><c>target.name</c>.</summary>
internal sealed record PlSqlMemberAccess(TokenRange Range, PlSqlExpression Target, PlSqlName Name) : PlSqlExpression(Range);

/// <summary><c>target%name</c>, such as <c>cur%FOUND</c>.</summary>
internal sealed record PlSqlAttributeAccess(TokenRange Range, PlSqlExpression Target, PlSqlName Name) : PlSqlExpression(Range);

/// <summary><c>target(arguments)</c>: a call, a collection index or a type conversion. Only the binder can tell.</summary>
internal sealed record PlSqlCallOrIndex(TokenRange Range, PlSqlExpression Target, ImmutableArray<PlSqlArgument> Arguments) : PlSqlExpression(Range);

internal sealed record PlSqlArgument(TokenRange Range, PlSqlName? Name, PlSqlExpression Value) : PlSqlSyntax(Range);

internal sealed record PlSqlNumberLiteral(TokenRange Range, string Text) : PlSqlExpression(Range);

internal sealed record PlSqlStringLiteral(TokenRange Range, string Value, bool IsNational) : PlSqlExpression(Range);

internal sealed record PlSqlBooleanLiteral(TokenRange Range, bool Value) : PlSqlExpression(Range);

internal sealed record PlSqlNullLiteral(TokenRange Range) : PlSqlExpression(Range);

/// <summary><c>DATE '…'</c>, or <c>TIMESTAMP '…'</c> when <paramref name="IsTimestamp"/>.</summary>
internal sealed record PlSqlDatetimeLiteral(TokenRange Range, bool IsTimestamp, string Value) : PlSqlExpression(Range);

internal sealed record PlSqlIntervalLiteral(TokenRange Range, string Value, PlSqlIntervalField From, PlSqlIntervalField? To) : PlSqlExpression(Range);

internal enum PlSqlUnaryOperator { Not, Plus, Minus }

internal sealed record PlSqlUnary(TokenRange Range, PlSqlUnaryOperator Operator, PlSqlExpression Operand) : PlSqlExpression(Range);

internal enum PlSqlBinaryOperator {
    Or, And, Equal, NotEqual, Less, LessOrEqual, Greater, GreaterOrEqual, Add, Subtract, Concatenate, Multiply, Divide, Modulo, Power,
}

internal sealed record PlSqlBinary(TokenRange Range, PlSqlBinaryOperator Operator, PlSqlExpression Left, PlSqlExpression Right) : PlSqlExpression(Range);

internal sealed record PlSqlIsNull(TokenRange Range, PlSqlExpression Operand, bool IsNegated) : PlSqlExpression(Range);

internal sealed record PlSqlLike(TokenRange Range, PlSqlExpression Operand, PlSqlExpression Pattern, PlSqlExpression? Escape, bool IsNegated)
    : PlSqlExpression(Range);

internal sealed record PlSqlBetween(TokenRange Range, PlSqlExpression Operand, PlSqlExpression Low, PlSqlExpression High, bool IsNegated)
    : PlSqlExpression(Range);

internal sealed record PlSqlInList(TokenRange Range, PlSqlExpression Operand, ImmutableArray<PlSqlExpression> Items, bool IsNegated)
    : PlSqlExpression(Range);

/// <summary>A CASE expression; <paramref name="Selector"/> is null for a searched one.</summary>
internal sealed record PlSqlCaseExpression(
    TokenRange Range, PlSqlExpression? Selector, ImmutableArray<PlSqlCaseArm> Arms, PlSqlExpression? Else) : PlSqlExpression(Range);

internal sealed record PlSqlCaseArm(TokenRange Range, PlSqlExpression When, PlSqlExpression Then) : PlSqlSyntax(Range);

internal sealed record PlSqlCast(TokenRange Range, PlSqlExpression Operand, PlSqlTypeReference Type) : PlSqlExpression(Range);

/// <summary><c>(SELECT …)</c> in SQL; the range includes the parentheses.</summary>
internal sealed record PlSqlSubquery(TokenRange Range, PlSqlQuery Query) : PlSqlExpression(Range);

/// <summary><c>EXISTS (SELECT …)</c>; <paramref name="Query"/> is a <see cref="PlSqlSubquery"/> or unread.</summary>
internal sealed record PlSqlExists(TokenRange Range, PlSqlExpression Query) : PlSqlExpression(Range);

/// <summary>
/// Values compared with those of each row of a query: <c>a IN (SELECT …)</c>, which is an <c>=</c>, <c>a &gt; ANY (SELECT …)</c>,
/// <c>(a, b) = (SELECT …)</c>. <paramref name="Query"/> is a <see cref="PlSqlSubquery"/> or unread.
/// </summary>
internal sealed record PlSqlQueryComparison(
    TokenRange Range, ImmutableArray<PlSqlExpression> Operands, PlSqlBinaryOperator Operator, PlSqlExpression Query, bool IsNegated) : PlSqlExpression(Range);

/// <summary><c>operand(+)</c>: its table may have no row there.</summary>
internal sealed record PlSqlOuterJoinOperand(TokenRange Range, PlSqlExpression Operand) : PlSqlExpression(Range);

/// <summary>DEFAULT as the value of a column.</summary>
internal sealed record PlSqlDefaultValue(TokenRange Range) : PlSqlExpression(Range);

/// <summary>An expression the ledger covers.</summary>
internal sealed record PlSqlUnreadExpression(TokenRange Range) : PlSqlExpression(Range);
