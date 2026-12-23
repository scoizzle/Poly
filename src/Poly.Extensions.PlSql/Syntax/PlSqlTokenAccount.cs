using System.Collections.Frozen;

using Poly.Extensions.Ingestion;

namespace Poly.Extensions.PlSql.Syntax;

/// <summary>
/// The account of a document's tokens: each is held by a form in the tree, is part of the structure of one, or is in the span
/// of one ledger entry. The reader checks it for every document.
/// </summary>
internal static class PlSqlTokenAccount {
    // Words of the forms that are identifiers to the tokenizer. A form need not repeat them.
    private static readonly FrozenSet<string> FormWords = FrozenSet.Create(StringComparer.Ordinal,
        "ACCESSIBLE", "ARRAY", "BODY", "BULK", "BYTE", "CAST", "CHAR", "COLLECT", "COMMIT", "CONSTANT", "CONTINUE", "DATE",
        "DETERMINISTIC", "EDITIONABLE", "ESCAPE", "EXECUTE", "EXIT", "FALSE", "IMMEDIATE", "INTERVAL", "LOCAL", "NOCOPY",
        "NONEDITIONABLE", "OPEN", "OUT", "PACKAGE", "PRAGMA", "RAISE", "RANGE", "RECORD", "REF", "REPLACE", "RETURN", "RETURNING",
        "ROLLBACK", "ROWTYPE", "SAVEPOINT", "TIME", "TIMESTAMP", "TRUE", "USING", "VARRAY", "VARYING", "WORK", "ZONE");

    /// <summary>Words of the SQL forms, which no other form can hold.</summary>
    private static readonly FrozenSet<string> SqlWords = FrozenSet.Create(StringComparer.Ordinal,
        "BLOCK", "CLOSE", "CROSS", "CURRENT", "DELETE", "EXCEPTIONS", "EXISTS", "FIRST", "FORALL", "FULL", "INDICES", "INNER", "JOIN", "LAST", "LEFT", "LIMIT",
        "LOCKED", "NULLS", "OUTER", "PARTITION", "RIGHT", "ROW", "SAMPLE", "SAVE", "SET", "SKIP", "SOME", "SUBPARTITION", "USING", "WAIT");

    private static readonly FrozenSet<string> StructureWords = FrozenSet.Create(StringComparer.Ordinal,
        "EDITIONABLE", "ELSIF", "LOOP", "NONEDITIONABLE", "REPLACE", "REVERSE", "WHILE");

    /// <summary>The forms directly inside a form, in source order.</summary>
    public static List<PlSqlSyntax> ChildrenOf(PlSqlSyntax form) {
        var children = new List<PlSqlSyntax>();
        var isOrdered = true;
        foreach (var child in PartsOf(form)) {
            if (child is null)
                continue;
            isOrdered &= children.Count == 0 || children[^1].Range.Start <= child.Range.Start;
            children.Add(child);
        }
        return isOrdered ? children : [.. children.OrderBy(static child => child.Range.Start).ThenBy(static child => child.Range.End)];
    }

    private static PlSqlSyntax?[] PartsOf(PlSqlSyntax form) => form switch {
        PlSqlName => [],
        PlSqlQualifiedName name => [.. name.Parts],
        PlSqlPackage package => [package.Name, .. package.Properties, package.Body],
        PlSqlStandaloneSubprogram standalone => [standalone.Subprogram],
        PlSqlAnonymousBlock anonymous => [.. anonymous.Labels, anonymous.Block],
        PlSqlUnreadUnit => [],
        PlSqlBody body => [.. body.Declarations, .. body.Statements, .. body.Handlers],
        PlSqlHandler handler => [.. handler.Exceptions, .. handler.Statements],
        PlSqlVariable variable => [variable.Name, variable.Type, variable.Initializer],
        PlSqlSubtype subtype => [subtype.Name, subtype.Type],
        PlSqlRecordType record => [record.Name, .. record.Fields],
        PlSqlField field => [field.Name, field.Type, field.Initializer],
        PlSqlCollectionType collection => [collection.Name, collection.Limit, collection.Element, collection.IndexType],
        PlSqlRefCursorType cursor => [cursor.Name, cursor.ReturnType],
        PlSqlException exception => [exception.Name],
        PlSqlCursor cursor => [cursor.Name, .. cursor.Parameters, cursor.ReturnType, cursor.Query],
        PlSqlPragma pragma => [pragma.Name],
        PlSqlSubprogram subprogram => [subprogram.Header, subprogram.Body],
        PlSqlUnreadDeclaration unread => [unread.Name],
        PlSqlSubprogramHeader header => [header.Name, .. header.Parameters, header.ReturnType, .. header.Properties],
        PlSqlHeaderProperty property => [property.Keyword],
        PlSqlParameter parameter => [parameter.Name, parameter.Type, parameter.Default],
        PlSqlNamedType type => [type.Name, type.Constraint],
        PlSqlTwoWordType type => [type.First, type.Second],
        PlSqlZonedTimestampType type => [type.Precision],
        PlSqlIntervalType type => [type.From, type.To],
        PlSqlAnchoredType type => [type.Anchor],
        PlSqlSizeConstraint size => [size.Size, size.Scale],
        PlSqlRangeConstraint range => [range.Low, range.High],
        PlSqlIntervalField field => [field.Name, .. field.Precisions],
        PlSqlAssignment assignment => [assignment.Target, assignment.Value],
        PlSqlCall call => [call.Callee],
        PlSqlNullStatement => [],
        PlSqlReturn result => [result.Value],
        PlSqlRaise raise => [raise.Exception],
        PlSqlGoto jump => [jump.Label],
        PlSqlLabel label => [label.Name],
        PlSqlExit exit => [exit.Label, exit.Condition],
        PlSqlTransactionControl control => [control.Savepoint],
        PlSqlPragmaStatement pragma => [pragma.Pragma],
        PlSqlIf test => [.. test.Branches, .. test.Else],
        PlSqlCaseStatement choice => [choice.Selector, .. choice.Branches, .. choice.Else],
        PlSqlBranch branch => [branch.Condition, .. branch.Statements],
        PlSqlLoop loop => [.. loop.Statements],
        PlSqlWhile loop => [loop.Condition, .. loop.Statements],
        PlSqlNumericFor loop => [loop.Index, loop.Low, loop.High, .. loop.Statements],
        PlSqlCursorFor loop => [loop.Record, loop.Source, .. loop.Statements],
        PlSqlBlock block => [block.Body],
        PlSqlSqlStatement statement => [statement.Sql],
        PlSqlSelectInto statement => [statement.Query],
        PlSqlInsert insert => [insert.Table, .. insert.Columns, .. insert.Values ?? [], insert.Record, insert.Query, insert.Returning],
        PlSqlUpdate update => [update.Table, .. update.Assignments, update.Record, update.Where, update.CurrentOf, update.Returning],
        PlSqlDelete delete => [delete.Table, delete.Where, delete.CurrentOf, delete.Returning],
        PlSqlReturning returning => [.. returning.Values, returning.Into],
        PlSqlSetClause set => [.. set.Columns, set.Value],
        PlSqlQuery query => [.. query.Items, query.Into, .. query.From, query.Where, .. query.GroupBy, query.Having, .. query.OrderBy, query.ForUpdate],
        PlSqlSelectItem item => [item.Value, item.Qualifier, item.Alias],
        PlSqlTableTree tree => [tree.First, .. tree.Joins],
        PlSqlTable table => [table.Name, table.Partition, table.Sample, table.Alias],
        PlSqlJoin join => [join.Table, join.On, .. join.Using],
        PlSqlForUpdate lockRows => [.. lockRows.Columns, lockRows.Wait],
        PlSqlForAll all => [all.Index, all.Collection, all.Low, all.High, all.Statement],
        PlSqlOpen open => [open.Cursor],
        PlSqlOpenFor open => [open.Cursor, open.Query],
        PlSqlFetch fetch => [fetch.Cursor, fetch.Into, fetch.Limit],
        PlSqlClose close => [close.Cursor],
        PlSqlExecuteImmediate execute => [execute.Text, execute.Into, .. execute.Using, execute.ReturningInto],
        PlSqlIntoClause into => [.. into.Targets],
        PlSqlOpenDynamic open => [open.Cursor, open.Text, .. open.Using],
        PlSqlUsingArgument argument => [argument.Value],
        PlSqlUnreadStatement => [],
        PlSqlSqlForm => [],
        PlSqlCursorReference reference => [reference.Cursor],
        PlSqlNameExpression name => [name.Name],
        PlSqlBindExpression => [],
        PlSqlMemberAccess access => [access.Target, access.Name],
        PlSqlAttributeAccess access => [access.Target, access.Name],
        PlSqlCallOrIndex call => [call.Target, .. call.Arguments],
        PlSqlArgument argument => [argument.Name, argument.Value],
        PlSqlNumberLiteral or PlSqlStringLiteral or PlSqlBooleanLiteral or PlSqlNullLiteral or PlSqlDatetimeLiteral => [],
        PlSqlIntervalLiteral interval => [interval.From, interval.To],
        PlSqlUnary unary => [unary.Operand],
        PlSqlBinary binary => [binary.Left, binary.Right],
        PlSqlIsNull test => [test.Operand],
        PlSqlLike test => [test.Operand, test.Pattern, test.Escape],
        PlSqlBetween test => [test.Operand, test.Low, test.High],
        PlSqlInList test => [test.Operand, .. test.Items],
        PlSqlCaseExpression choice => [choice.Selector, .. choice.Arms, choice.Else],
        PlSqlCaseArm arm => [arm.When, arm.Then],
        PlSqlCast cast => [cast.Operand, cast.Type],
        PlSqlSubquery subquery => [subquery.Query],
        PlSqlExists exists => [exists.Query],
        PlSqlQueryComparison test => [.. test.Operands, test.Query],
        PlSqlOuterJoinOperand outer => [outer.Operand],
        PlSqlDefaultValue or PlSqlUnreadExpression => [],
    };

    /// <summary>What is wrong with the account, one text for each error.</summary>
    public static IEnumerable<string> ErrorsOf(PlSqlDocument document) => LedgerErrors(document).Concat(HolderErrors(document));

    /// <summary>A token is in one entry's span when the reader gave it to the ledger, and otherwise in none.</summary>
    private static IEnumerable<string> LedgerErrors(PlSqlDocument document) {
        var entries = document.Entries.Select(static entry => entry.Span).OfType<SourceSpan>().Where(static span => StartOf(span) != EndOf(span)).ToList();
        for (var i = 1; i < entries.Count; i++) {
            if (StartOf(entries[i]).CompareTo(EndOf(entries[i - 1])) < 0)
                yield return $"the entries at {entries[i - 1]} and {entries[i]} overlap";
        }
        var at = 0;
        for (var i = 0; i < document.Uses.Length; i++) {
            var span = document.SpanOf(new(i, i + 1));
            while (at < entries.Count && EndOf(entries[at]).CompareTo(StartOf(span)) <= 0)
                at++;
            var isInside = at < entries.Count && StartOf(entries[at]).CompareTo(StartOf(span)) <= 0 && EndOf(entries[at]).CompareTo(EndOf(span)) >= 0;
            if (isInside != (document.Uses[i] == PlSqlTokenUse.Ledger))
                yield return $"token {i} '{document.Tokens[i].Text}' is {document.Uses[i]} and {(isInside ? "in an" : "in no")} entry";
        }
    }

    private static (int Line, int Column) StartOf(SourceSpan span) => (span.Line, span.Column);

    private static (int Line, int Column) EndOf(SourceSpan span) => (span.EndLine, span.EndColumn);

    /// <summary>The innermost form around a token holds it, and forms do not overlap.</summary>
    private static IEnumerable<string> HolderErrors(PlSqlDocument document) {
        var holders = new PlSqlSyntax?[document.Uses.Length];
        // An expression can be thousands of operands deep, so this does not recurse.
        var pending = new Stack<PlSqlSyntax>(document.Units);
        while (pending.TryPop(out var form)) {
            var previous = form.Range.Start;
            foreach (var child in ChildrenOf(form)) {
                if (child.Range.Start < previous || child.Range.End > form.Range.End) {
                    yield return $"{child.GetType().Name} {child.Range} overlaps a sibling or leaves {form.GetType().Name} {form.Range}";
                    yield break;
                }
                Array.Fill(holders, form, previous, child.Range.Start - previous);
                previous = child.Range.End;
                pending.Push(child);
            }
            Array.Fill(holders, form, previous, form.Range.End - previous);
        }
        for (var i = 0; i < holders.Length; i++) {
            if (!IsAccounted(document, i, holders[i]))
                yield return $"token {i} '{document.Tokens[i].Text}' is {document.Uses[i]} but {holders[i]?.GetType().Name ?? "no form"} does not hold it";
        }
    }

    private static bool IsAccounted(PlSqlDocument document, int index, PlSqlSyntax? holder) {
        var token = document.Tokens[index];
        return document.Uses[index] switch {
            PlSqlTokenUse.Form => holder is not null && IsHeld(token, holder),
            PlSqlTokenUse.Structure => token.Kind switch {
                PlSqlTokenKind.UnitEnd => true,
                PlSqlTokenKind.Identifier or PlSqlTokenKind.QuotedIdentifier => holder is not null
                    && (StructureWords.Contains(token.Folded()) || IsNameOfEnd(document, index)),
                PlSqlTokenKind.Number or PlSqlTokenKind.String or PlSqlTokenKind.Bind => false,
                _ => holder is not null,
            },
            PlSqlTokenUse.Ledger => true,
            _ => false,
        };
    }

    private static bool IsNameOfEnd(PlSqlDocument document, int index) =>
        (index > 0 && document.Tokens[index - 1].Kind == PlSqlTokenKind.End) || (index > 1 && document.Tokens[index - 2].Kind == PlSqlTokenKind.End);

    private static bool IsHeld(PlSqlToken token, PlSqlSyntax holder) {
        if (holder is PlSqlPragma or PlSqlHeaderProperty)
            return true;
        return token.Kind switch {
            PlSqlTokenKind.Identifier or PlSqlTokenKind.QuotedIdentifier => holder is PlSqlName name ? name.Folded == token.Folded()
                : FormWords.Contains(token.Folded()) || (IsSqlForm(holder) && SqlWords.Contains(token.Folded()))
                    || (holder is PlSqlBinary { Operator: PlSqlBinaryOperator.Modulo } && token.IsWord("MOD")),
            PlSqlTokenKind.Number => holder is PlSqlNumberLiteral number && token.Text.SequenceEqual(number.Text),
            PlSqlTokenKind.String => holder is PlSqlStringLiteral or PlSqlDatetimeLiteral or PlSqlIntervalLiteral,
            PlSqlTokenKind.Bind => holder is PlSqlBindExpression bind && bind.Name == token.Folded(),
            PlSqlTokenKind.Unknown or PlSqlTokenKind.Unterminated or PlSqlTokenKind.Substitution => false,
            _ => holder is not (PlSqlNameExpression or PlSqlNumberLiteral or PlSqlUnreadUnit or PlSqlUnreadExpression or PlSqlUnreadStatement or PlSqlUnreadDeclaration),
        };
    }

    private static bool IsSqlForm(PlSqlSyntax form) => form is PlSqlInsert or PlSqlUpdate or PlSqlDelete or PlSqlQuery or PlSqlTable or PlSqlJoin or PlSqlForUpdate
        or PlSqlForAll or PlSqlFetch or PlSqlClose or PlSqlExists or PlSqlQueryComparison;
}
