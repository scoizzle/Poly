using System.Collections.Immutable;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql.Schema;
using Poly.Extensions.PlSql.Syntax;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>
/// SQL statements as loops over the rows of their tables: a condition is an IF in the loop, and what the statement selects or
/// stores is an assignment. The rows come from a call that has no type, because nothing runs these nodes.
/// </summary>
internal sealed partial class PlSqlLowering {
    /// <summary>Null outside SQL, and where a SQL statement takes a PL/SQL variable: after INTO, and the record it stores.</summary>
    private PlSqlStatementScope? _sql;

    /// <summary>What a table's definition says of DUAL, which every database has.</summary>
    private static readonly SchemaTable Dual = new("SYS", "DUAL", [new("DUMMY", new OracleCharacterType(OracleCharacterKind.Varchar2, 1, OracleLengthSemantics.Byte), Nullable: true, 1)]);

    private T In<T>(PlSqlStatementScope? sql, Func<T> lower) {
        var outer = _sql;
        _sql = sql;
        var result = lower();
        _sql = outer;
        return result;
    }

    private T InPredicate<T>(PlSqlStatementScope sql, Func<T> lower) {
        sql.IsPredicate = true;
        var result = In(sql, lower);
        sql.IsPredicate = false;
        return result;
    }

    // Statements.

    private Node LowerSelectInto(PlSqlSelectInto select, PlSqlScope scope) => LowerQuery(select.Query, scope, ReportTables([.. TablesOf(select.Query)], scope),
        values => StoreInto(select.Query.Into!, values, scope));

    /// <summary>A row's values to what stands after INTO: one target each, or the fields of one record. After BULK COLLECT a target is an
    /// element of its collection.</summary>
    private List<Node> StoreInto(PlSqlIntoClause into, SelectedValues values, PlSqlScope scope) {
        PlSqlOperand[] targets = [.. into.Targets.Select(target => In(null, () => Lower(target, scope)))];
        foreach (var target in targets) {
            if (target is { IsTarget: false, IsUnresolved: false })
                Report(scope, target.Range, PlSqlReason.NoConversion("assignment to what is not a variable"));
        }
        if (into.IsBulkCollect)
            targets = [.. targets.Select(target => ElementOf(target, scope))];
        // It may be a record.
        if (targets is [{ IsUnresolved: true }])
            return [.. NodesOf(targets), .. NodesOf(values.Known)];
        if (targets is [{ Type: PlSqlRecord record } row])
            return Pair([.. record.Fields.Select(field => (Func<PlSqlOperand>)(() => PartOf(row, field, into.Range)))], values, PlSqlSites.SqlInto, scope, into.Range, targets);
        return Pair([.. targets.Select(static target => (Func<PlSqlOperand>)(() => target))], values, PlSqlSites.SqlInto, scope, into.Range, targets);
    }

    /// <summary>The element that BULK COLLECT fills. "collection cannot be the name of an associative array that is indexed by a string."</summary>
    private PlSqlOperand ElementOf(PlSqlOperand target, PlSqlScope scope) {
        if (target.Type is not PlSqlCollection { Index: not OracleCharacterType } collection) {
            if (!target.IsUnresolved)
                Report(scope, target.Range, PlSqlReason.NoConversion("BULK COLLECT into what is no collection indexed by integers"));
            return Unresolved(scope, target.Range, new IndexAccess(target.Node, [new Constant(null)]), target);
        }
        var index = new Variable("row");
        if (collection.Index is not PlSqlUnresolved)
            _types.Add((index, collection.Index));
        var element = new IndexAccess(target.Node, [index]);
        _members.Add((element, collection.Item));
        return Add(new(element, collection.Element, scope, target.Range) {
            IsTarget = true, IsExplainedElsewhere = collection.Element is PlSqlUnresolved, Depth = DepthOver(target),
        });
    }

    private List<Node> LowerReturning(PlSqlReturning? returning, PlSqlStatementScope sql, PlSqlScope scope) => returning is null ? []
        : StoreInto(returning.Into, new([.. returning.Values.Select(value => In(sql, () => Lower(value, scope)))], IsAll: true), scope);

    private Node LowerInsert(PlSqlInsert insert, PlSqlScope scope) {
        var tables = ReportTables([insert.Table, .. insert.Query is null ? [] : TablesOf(insert.Query)], scope);
        var target = tables[insert.Table];
        var written = insert.Columns.Select(column => ColumnTarget(column, target, scope)).ToList();
        // Without a list it is every column; which those are is in the ledger when the table is.
        var columns = written.Count > 0 ? [.. written.Select(static column => (Func<PlSqlOperand>)(() => column))]
            : target.Definition?.Row.Select(column => (Func<PlSqlOperand>)(() => ColumnTarget(column, target, scope, insert.Table.Name.Range))).ToList();
        List<Node> Returned() => LowerReturning(insert.Returning, new([target]), scope);
        if (insert.Record is { } record)
            return new Block([.. StoreRecord(record, target, PlSqlSites.SqlInsertValue, scope), .. Returned()]);
        if (insert.Query is { } query)
            return LowerQuery(query, scope, tables, values => Store(values, new(query.Items[0].Range.Start, query.Items[^1].Range.End)));
        // "column not allowed here": the names in VALUES mean no column of the table.
        var list = insert.Values!.Value;
        PlSqlOperand[] operands = In(PlSqlStatementScope.WithoutTables, () => list.Select(value => Lower(value, scope)).ToArray());
        return new Block([.. Store(new(operands, IsAll: true), new(list[0].Range.Start, list[^1].Range.End)), .. Returned()]);

        IEnumerable<Node> Store(SelectedValues values, TokenRange range) => columns is null ? NodesOf(values.Known)
            : Pair(columns, values, PlSqlSites.SqlInsertValue, scope, range, written);
    }

    private Node LowerUpdate(PlSqlUpdate update, PlSqlScope scope) {
        var tables = ReportTables([update.Table], scope);
        var target = tables[update.Table];
        var sql = new PlSqlStatementScope([target]);
        var nodes = new List<Node>();
        if (update.Record is { } record)
            nodes.AddRange(StoreRecord(record, target, PlSqlSites.SqlSet, scope));
        foreach (var assignment in update.Assignments) {
            var columns = assignment.Columns.Select(column => ColumnTarget(column, target, scope)).ToList();
            if (columns is [var column])
                nodes.AddRange(Assign(column, In(sql, () => Lower(assignment.Value, scope)), PlSqlSites.SqlSet));
            // It gives one value for each column of a list.
            else if (assignment.Value is PlSqlSubquery subquery)
                nodes.AddRange(Pair([.. columns.Select(static column => (Func<PlSqlOperand>)(() => column))],
                    In(sql, () => LowerValues(subquery, scope)), PlSqlSites.SqlSet, scope, subquery.Range, columns));
            else
                nodes.AddRange([.. NodesOf(columns), In(sql, () => Lower(assignment.Value, scope)).Node]);
        }
        return LowerRows(update.Table, sql, update.Where, [.. nodes, .. LowerReturning(update.Returning, sql, scope)], scope);
    }

    private Node LowerDelete(PlSqlDelete delete, PlSqlScope scope) {
        var sql = new PlSqlStatementScope([ReportTables([delete.Table], scope)[delete.Table]]);
        return LowerRows(delete.Table, sql, delete.Where, LowerReturning(delete.Returning, sql, scope), scope);
    }

    private Node LowerRows(PlSqlTable table, PlSqlStatementScope sql, PlSqlExpression? where, List<Node> nodes, PlSqlScope scope) {
        MarkVisited(table);
        Node? whereCondition = where is null ? null : MarkPredicate(InPredicate(sql, () => LowerCondition(where, scope)), PredicateContextKind.SqlFilter);
        return LoopOver(sql, whereCondition is null ? [] : [whereCondition], nodes);
    }

    /// <summary>A record's fields to the columns of a table, in order.</summary>
    private List<Node> StoreRecord(PlSqlExpression expression, PlSqlStatementTable target, string site, PlSqlScope scope) {
        var record = In(null, () => Lower(expression, scope));
        if (record.Type is not PlSqlRecord { Fields: var fields }) {
            if (!record.IsUnresolved)
                Report(scope, record.Range, PlSqlReason.NoConversion("row that is not a record"));
            return [record.Node];
        }
        if (target.Definition is not { } table)
            return [record.Node];
        var columns = table.Row.ToList();
        if (columns.Count != fields.Count) {
            Report(scope, record.Range, PlSqlReason.ValueCount);
            return [record.Node];
        }
        return [.. columns.Zip(fields).SelectMany(pair => Assign(ColumnTarget(pair.First, target, scope, record.Range), PartOf(record, pair.Second, record.Range), site))];
    }

    // Queries.

    /// <summary>The values a query selects, in order. When a table's columns are not known, only those before the first of its.</summary>
    /// <param name="Known">The values.</param>
    /// <param name="IsAll">Whether there are no others.</param>
    /// <param name="Names">What a cursor's row calls each of a query's values, or null for one it gives no name.</param>
    private readonly record struct SelectedValues(IReadOnlyList<PlSqlOperand> Known, bool IsAll, IReadOnlyList<string?>? Names = null, Node? WhereCondition = null);

    /// <summary>An item's alias, or the name of the column that it is. In parentheses a column is an expression.</summary>
    private static string? NameOf(PlSqlSelectItem item, PlSqlOperand value) => item.Alias is { } alias ? alias.Folded
        : item.Value!.Range.Start == item.Range.Start && (value.ColumnName is not null || value.IsUnresolved) && NamePartsOf(item.Value) is { } parts ? parts[^1].Folded : null;

    private static IEnumerable<PlSqlTable> TablesOf(PlSqlQuery query) =>
        query.From.SelectMany(static tree => tree.Joins.Select(static join => join.Table).Prepend(tree.First));

    /// <param name="query">The query.</param>
    /// <param name="scope">The PL/SQL scope of the statement.</param>
    /// <param name="tables">The statement's tables.</param>
    /// <param name="use">What becomes of the values of a row.</param>
    /// <param name="isExistence">Nothing takes the values, so <c>*</c> stands for none.</param>
    private Node LowerQuery(
        PlSqlQuery query, PlSqlScope scope, IReadOnlyDictionary<PlSqlTable, PlSqlStatementTable> tables, Func<SelectedValues, IEnumerable<Node>> use, bool isExistence = false) {
        var sql = new PlSqlStatementScope([.. TablesOf(query).Select(table => tables[table])]) { Outer = _sql };
        foreach (var tree in query.From)
            MarkOuterTables(tree, tables);
        foreach (var condition in query.From.SelectMany(static tree => tree.Joins).Select(static join => join.On).Append(query.Where))
            MarkOuterTables(condition, sql);

        var conditions = new List<Node>();
        foreach (var tree in query.From)
            LowerJoins(tree, tables, sql, conditions, scope);
        sql.Visible = sql.Tables;
        Node? whereCondition = null;
        if (query.Where is { } where) {
            whereCondition = InPredicate(sql, () => LowerCondition(where, scope));
            // A NOT EXISTS / EXISTS search is the NULL-safe alternative; its inner predicates are existence checks.
            MarkPredicate(whereCondition, isExistence ? PredicateContextKind.SqlExistence : PredicateContextKind.SqlFilter);
            conditions.Add(whereCondition);
        }

        var values = new List<PlSqlOperand>();
        var aliases = new List<(string, PlSqlOperand)>();
        var names = new List<string?>();
        var isAll = true;
        // What follows columns of an unknown number has no known place.
        var unplaced = new List<PlSqlOperand>();
        foreach (var item in query.Items) {
            if (item.Value is null) {
                if (isExistence && item.Qualifier is null)
                    continue;
                if (ColumnsOf(item, sql, scope) is { } columns) {
                    (isAll ? values : unplaced).AddRange(columns);
                    names.AddRange(columns.Select(static column => column.ColumnName));
                }
                else
                    isAll = false;
                continue;
            }
            var value = In(sql, () => Lower(item.Value, scope));
            (isAll ? values : unplaced).Add(value);
            names.Add(NameOf(item, value));
            if (item.Alias is { } alias)
                aliases.Add((alias.Folded, value));
        }
        var nodes = new List<Node>(query.GroupBy.Select(group => In(sql, () => Lower(group, scope)).Node));
        if (query.Having is { } having)
            nodes.Add(new IfStatement(InPredicate(sql, () => LowerCondition(having, scope)), new Block()));
        nodes.AddRange(use(new(values, isAll, names, whereCondition)));
        nodes.AddRange(NodesOf(unplaced));
        sql.Aliases = aliases;
        foreach (var order in query.OrderBy) {
            // On its own a column's alias is that column of the result, whatever else has the name.
            if (order is PlSqlNameExpression { Name.Folded: var name } && aliases.Count(alias => alias.Item1 == name) == 1)
                MarkVisited(order);
            else
                nodes.Add(In(sql, () => Lower(order, scope)).Node);
        }
        if (query.ForUpdate is { } lockRows)
            MarkVisited(lockRows);
        return LoopOver(sql, conditions, nodes);
    }

    /// <summary>A loop for each table, an IF for each condition, and in them the rest. The passes recurse, so past the depth an
    /// expression can have they stand side by side.</summary>
    private static Node LoopOver(PlSqlStatementScope sql, IReadOnlyList<Node> conditions, List<Node> nodes) {
        Node body = new Block([.. conditions.Skip(MaxDepth).Select(static condition => new IfStatement(condition, new Block())),
            .. sql.Tables.Skip(MaxDepth).Select(static table => Loop(table, new Block())), .. nodes]);
        foreach (var condition in conditions.Take(MaxDepth).Reverse())
            body = new IfStatement(condition, body);
        foreach (var table in sql.Tables.Take(MaxDepth).Reverse())
            body = Loop(table, body);
        return body;

        static ForEachLoop Loop(PlSqlStatementTable table, Node body) => new(new Variable(table.Qualifier), new Invoke(new Member(new Variable("SQL"), "ROWS")), body);
    }

    /// <summary>Values to targets, one each; one entry and no conversion when their numbers differ.</summary>
    /// <param name="targets">The targets, each lowered when it takes its value.</param>
    /// <param name="values">The values.</param>
    /// <param name="site">What the conversions are called.</param>
    /// <param name="scope">The statement's scope.</param>
    /// <param name="range">Where the entry stands.</param>
    /// <param name="lowered">Targets that are lowered already, and so must be under the root whatever becomes of them.</param>
    private List<Node> Pair(
        IReadOnlyList<Func<PlSqlOperand>> targets, SelectedValues values, string site, PlSqlScope scope, TokenRange range, IReadOnlyList<PlSqlOperand> lowered) {
        var isMismatch = values.IsAll ? values.Known.Count != targets.Count : values.Known.Count > targets.Count;
        if (isMismatch) {
            Report(scope, range, PlSqlReason.ValueCount);
            return [.. NodesOf(lowered), .. NodesOf(values.Known)];
        }
        // The others are in the tree through their assignments.
        var nodes = new List<Node>(NodesOf(lowered.Skip(values.Known.Count)));
        for (var i = 0; i < values.Known.Count; i++)
            nodes.AddRange(Assign(targets[i](), values.Known[i], site));
        return nodes;
    }

    private static IEnumerable<Node> NodesOf(IEnumerable<PlSqlOperand> operands) => operands.Select(static operand => operand.Node);

    /// <summary>The columns <c>*</c> or <c>t.*</c> stands for; null when they are not known, which is in the ledger.</summary>
    private List<PlSqlOperand>? ColumnsOf(PlSqlSelectItem item, PlSqlStatementScope sql, PlSqlScope scope) {
        var tables = sql.Tables;
        if (item.Qualifier is { } qualifier) {
            // Only the table's name stands before the star, so a part stands in for the column.
            PlSqlName[] parts = [.. qualifier.Parts, qualifier.Parts[^1]];
            tables = [.. tables.Where(table => table.Qualifies(parts) == qualifier.Parts.Length)];
            if (tables.Count != 1) {
                Report(scope, qualifier.Range, PlSqlReason.Unresolved("table"));
                return null;
            }
        }
        else if (sql.Merged.Count > 0) {
            // The merged columns come first, in an order that several joins make hard to tell.
            Report(scope, item.Range, PlSqlReason.NotUnderstood("* over JOIN … USING"));
            return null;
        }
        if (tables.Any(static table => table.Definition is null))
            return null;
        return [.. tables.SelectMany(table => table.Definition!.Row.Select(column => ColumnOf(column, table, scope, item.Range, item.Range, sql.InJoinOn)))];
    }

    // Tables and joins.

    /// <summary>What each table of a statement is. One that no schema file defines is one entry, however often it is named.</summary>
    private Dictionary<PlSqlTable, PlSqlStatementTable> ReportTables(IReadOnlyList<PlSqlTable> tables, PlSqlScope scope) {
        var found = new Dictionary<PlSqlTable, PlSqlStatementTable>(ReferenceEqualityComparer.Instance);
        foreach (var table in tables) {
            MarkVisited(table);
            var definition = table.IsRemote ? null : DefinitionOf(table.Name);
            // The reader has an entry for a remote one.
            if (definition is null && !table.IsRemote && _unresolvedTables.Add(table.Name.Folded))
                Report(scope, table.Name.Range, PlSqlReason.Unresolved("table"));
            found.Add(table, new(table.Name, table.Alias, definition));
        }
        return found;
    }

    private SchemaTable? SysDual => _schema.Names("SYS", "DUAL") ? _schema.Find("SYS", "DUAL") : Dual;

    private SchemaTable? DefinitionOf(PlSqlQualifiedName name) => name.Parts switch {
        // Every schema sees SYS's by a public synonym, so the only DUAL of another owner is not the one meant.
        [{ Folded: "DUAL" }] when !_schema.Names(null, "DUAL") => SysDual,
        [{ Folded: "SYS" }, { Folded: "DUAL" }] => SysDual,
        [var table] => _schema.Find(null, table.Folded),
        [var owner, var table] => _schema.Find(owner.Folded, table.Folded),
        _ => null,
    };

    private static void MarkOuterTables(PlSqlTableTree tree, IReadOnlyDictionary<PlSqlTable, PlSqlStatementTable> tables) {
        var before = new List<PlSqlStatementTable> { tables[tree.First] };
        foreach (var join in tree.Joins) {
            var joined = tables[join.Table];
            joined.IsOuter = join.Kind is PlSqlJoinKind.Left or PlSqlJoinKind.Full;
            if (join.Kind is PlSqlJoinKind.Right or PlSqlJoinKind.Full)
                before.ForEach(static table => table.IsOuter = true);
            before.Add(joined);
        }
    }

    /// <summary>The tables whose columns have a <c>(+)</c>. A name that no known table has is a column of one that was not found.</summary>
    private static void MarkOuterTables(PlSqlExpression? condition, PlSqlStatementScope sql) {
        var pending = new Stack<PlSqlSyntax>(condition is null ? [] : [condition]);
        while (pending.TryPop(out var form)) {
            // A subquery marks its own tables.
            if (form is PlSqlQuery)
                continue;
            foreach (var child in PlSqlTokenAccount.ChildrenOf(form))
                pending.Push(child);
            if (form is not PlSqlOuterJoinOperand { Operand: var operand } || NamePartsOf(operand) is not { } parts)
                continue;
            var marked = sql.Tables.Where(table => parts.Count > 1 ? table.Qualifies(parts) > 0 : table.Definition?.Find(parts[0].Folded) is not null).ToList();
            foreach (var table in marked.Count > 0 || parts.Count > 1 ? marked : sql.Tables.Where(static table => table.Definition is null))
                table.IsOuter = true;
        }
    }

    private void LowerJoins(
        PlSqlTableTree tree, IReadOnlyDictionary<PlSqlTable, PlSqlStatementTable> tables, PlSqlStatementScope sql, List<Node> conditions, PlSqlScope scope) {
        List<PlSqlStatementTable> joined = [tables[tree.First]];
        foreach (var join in tree.Joins) {
            var added = tables[join.Table];
            foreach (var name in join.Using)
                conditions.Add(LowerUsing(name, joined, added, sql, scope));
            joined = [.. joined, added];
            sql.Visible = joined;
            if (join.On is { } on) {
                sql.InJoinOn = true;
                try {
                    conditions.Add(MarkPredicate(InPredicate(sql, () => LowerCondition(on, scope)), PredicateContextKind.SqlFilter));
                }
                finally {
                    sql.InJoinOn = false;
                }
            }
        }
    }

    /// <summary><c>USING (name)</c> compares the column of each side, and makes one column of them.</summary>
    private Node LowerUsing(PlSqlName name, List<PlSqlStatementTable> joined, PlSqlStatementTable added, PlSqlStatementScope sql, PlSqlScope scope) {
        var earlier = sql.Merged.Find(merged => merged.Name == name.Folded && merged.Tables.Any(joined.Contains));
        var isKnown = added.Definition is not null && (earlier is not null || joined.TrueForAll(static table => table.Definition is not null));
        var left = earlier?.Tables.Take(1).ToList() ?? joined.FindAll(table => table.Definition?.Find(name.Folded) is not null);
        PlSqlStatementTable[] sources = [.. earlier?.Tables ?? left, added];
        sql.Merged.RemoveAll(merged => ReferenceEquals(merged, earlier));
        if (!isKnown || left is not [var one] || one.Definition?.Find(name.Folded) is not { } first || added.Definition!.Find(name.Folded) is not { } second) {
            if (isKnown)
                Report(scope, name.Range, PlSqlReason.Unresolved("column"));
            sql.Merged.Add(new(name.Folded, PlSqlUnresolved.Type, IsNeverNull: false, sources) { IsReported = isKnown });
            return Unresolved(isKnown).Node;
        }
        var (from, to) = (ColumnOf(first, one, scope, name.Range, name.Range, sql.InJoinOn), ColumnOf(second, added, scope, name.Range, name.Range, sql.InJoinOn));
        var isSame = !from.IsUnresolved && OracleTypeSystem.Shared.IsSame(from.Type!, to.Type!) && earlier?.Type is not PlSqlUnresolved;
        // Which side a column of two types comes from depends on the row. It is the side that has a value, so one that always has is enough.
        var isNeverNull = earlier is { IsNeverNull: true } || from.IsNeverNull || to.IsNeverNull;
        sql.Merged.Add(new(name.Folded, isSame ? from.Type! : PlSqlUnresolved.Type, isSame && isNeverNull, sources));
        return InPredicate(sql, () => Compare(OperatorKind.Equal, from, to, scope, name.Range)).Node;

        PlSqlOperand Unresolved(bool isReported) =>
            Add(new(new Variable(name.Folded), PlSqlUnresolved.Type, scope, name.Range) { IsExplainedElsewhere = !isReported });
    }

    // Columns.

    private static Member MemberOf(PlSqlStatementTable table, string column) => new(new Variable(table.Qualifier), column);

    /// <summary>A column's value. <paramref name="reported"/> is where an entry says that its type is not known.</summary>
    private PlSqlOperand ColumnOf(SchemaColumn column, PlSqlStatementTable table, PlSqlScope scope, TokenRange range, TokenRange reported, bool inJoinOn = false) {
        if (column.Type is null)
            Report(scope, reported, PlSqlReason.Unresolved("column type"));
        var nullability = table.IsOuter && !inJoinOn && !_inOuterJoinOperand
            ? ValueNullability.Nullable
            : column.Nullable switch {
                true => ValueNullability.Nullable,
                false => ValueNullability.NotNull,
                null => ValueNullability.Unknown,
            };
        return Add(new(MemberOf(table, column.Name), (ITypeDefinition?)column.Type ?? PlSqlUnresolved.Type, scope, range) {
            IsColumn = true, ColumnName = column.Name, IsNeverNull = nullability == ValueNullability.NotNull,
            Nullability = nullability, NullabilityOrigin = ValueNullabilityOrigin.Column,
        });
    }

    /// <summary>
    /// A column that takes a value. Its type does not say NOT NULL: storing NULL there is an error of the statement, and as
    /// everywhere no conversion.
    /// </summary>
    private PlSqlOperand ColumnTarget(SchemaColumn column, PlSqlStatementTable table, PlSqlScope scope, TokenRange range) {
        if (column.Type is null)
            Report(scope, range, PlSqlReason.Unresolved("column type"));
        var nullability = column.Nullable switch {
            true => ValueNullability.Nullable,
            false => ValueNullability.NotNull,
            null => ValueNullability.Unknown,
        };
        return Add(new(MemberOf(table, column.Name), (ITypeDefinition?)column.Type ?? PlSqlUnresolved.Type, scope, range) {
            IsTarget = true, Nullability = nullability, NullabilityOrigin = ValueNullabilityOrigin.Column,
        });
    }

    /// <summary>A column named in SET or a column list. Only the target table can have it.</summary>
    private PlSqlOperand ColumnTarget(PlSqlQualifiedName name, PlSqlStatementTable table, PlSqlScope scope) {
        var isOfTable = name.Parts.Length == 1 || table.Qualifies(name.Parts) == name.Parts.Length - 1;
        if (isOfTable && table.Definition?.Find(name.Parts[^1].Folded) is { } column)
            return ColumnTarget(column, table, scope, name.Range);
        var isExplained = isOfTable && table.Definition is null;
        if (!isExplained)
            Report(scope, name.Range, PlSqlReason.Unresolved("column"));
        return Add(new(MemberOf(table, name.Parts[^1].Folded), PlSqlUnresolved.Type, scope, name.Range) { IsTarget = true, IsExplainedElsewhere = isExplained });
    }

    // Names.

    private static bool IsUnquoted(PlSqlName name, string word) => name.Folded == word && name.Written[0] != '"';

    /// <summary>
    /// What a name in SQL means there: a column of the tables of the innermost query that has it, or something only SQL has. Null when it is a name for
    /// PL/SQL. It takes the parts it used from <paramref name="suffixes"/>.
    /// </summary>
    private PlSqlOperand? LowerSqlName(PlSqlStatementScope sql, List<PlSqlName> parts, Stack<PlSqlExpression> suffixes, PlSqlScope scope) {
        if (parts.Count > 1) {
            for (var level = sql; level is not null; level = level.Outer) {
                if (LowerQualifiedColumn(level, parts, suffixes, scope) is { } qualified)
                    return qualified;
            }
            return LowerSequence(parts, suffixes, scope);
        }
        var name = parts[0];
        if (suffixes.TryPeek(out var next)) {
            // SQL looks for its own functions first, and which it finds depends on more than the name.
            if (next is PlSqlCallOrIndex && OracleRoutineRules.ContextOf(name.Folded) is OracleRoutineContext.Anywhere or OracleRoutineContext.Sql && IsDeclared(parts, scope)) {
                Report(scope, name.Range, PlSqlReason.OverloadUndecided);
                return LowerUnknown(suffixes, scope, name.Range);
            }
            // A call or an attribute is no column.
            return null;
        }
        if (LowerReserved(sql, name, scope) is { } reserved)
            return reserved;
        for (var level = sql; level is not null; level = level.Outer) {
            if (LowerColumn(level, parts, scope, isInner: !ReferenceEquals(level, sql)) is { } found)
                return found;
        }
        return null;
    }

    /// <summary>Whether a query around <paramref name="sql"/> gives the name a meaning.</summary>
    private static bool IsOfOuterQuery(PlSqlStatementScope sql, string name) {
        for (var level = sql.Outer; level is not null; level = level.Outer) {
            if (level.Tables.Any(table => table.Definition?.Find(name) is not null) || level.Aliases.Any(alias => alias.Name == name))
                return true;
        }
        return false;
    }

    /// <summary>The column of one query's tables that a bare name means; null when they do not have it and the search goes on.</summary>
    /// <param name="sql">The query.</param>
    /// <param name="parts">The name.</param>
    /// <param name="scope">The PL/SQL scope.</param>
    /// <param name="isInner">Whether the name stands in a query inside this one.</param>
    private PlSqlOperand? LowerColumn(PlSqlStatementScope sql, List<PlSqlName> parts, PlSqlScope scope, bool isInner) {
        var name = parts[0];
        var named = sql.Visible.Where(table => table.Definition?.Find(name.Folded) is not null).ToList();
        var merged = sql.Merged.Find(column => column.Name == name.Folded && column.Tables.Any(sql.Visible.Contains));
        var aliased = sql.Aliases.Where(alias => alias.Name == name.Folded).Select(static alias => alias.Value).ToList();
        if (aliased.Count > 0) {
            if (isInner) {
                // Oracle does not say whether a subquery sees the aliases around it.
                Report(scope, name.Range, PlSqlReason.Unresolved("name with two meanings"));
                return LowerUnknown(new(), scope, name.Range);
            }
            // In an expression it may be a column of the table that was not found.
            if (sql.HasUnresolvedTable)
                return LowerUnknown(new(), scope, name.Range, isExplainedElsewhere: true);
            PlSqlOperand[] meanings = [.. aliased, .. merged is null ? named.Select(table => ColumnOf(table.Definition!.Find(name.Folded)!, table, scope, name.Range, name.Range, sql.InJoinOn)) : []];
            // An alias of the column of its name changes nothing.
            if (meanings.Skip(1).All(other => !other.IsUnresolved && !other.IsNull && !meanings[0].IsUnresolved && !meanings[0].IsNull
                    && OracleTypeSystem.Shared.IsSame(other.Type!, meanings[0].Type!)))
                return Discard(meanings.Skip(aliased.Count), new(new Variable(name.Folded), meanings[0].Type, scope, name.Range) {
                    IsNull = meanings[0].IsNull, IsNeverNull = Array.TrueForAll(meanings, static meaning => meaning.IsNeverNull), IsExplainedElsewhere = meanings[0].IsUnresolved,
                });
            Report(scope, name.Range, PlSqlReason.Unresolved("name with two meanings"));
            return Discard(meanings.Skip(aliased.Count), new(new Variable(name.Folded), PlSqlUnresolved.Type, scope, name.Range));
        }
        if (sql.HasUnresolvedTable && (IsOfOuterQuery(sql, name.Folded) || IsDeclared(parts, scope))) {
            Report(scope, name.Range, PlSqlReason.MayBeColumn);
            return LowerUnknown(new(), scope, name.Range);
        }
        if (merged is not null && named.TrueForAll(merged.Tables.Contains)) {
            var isKnown = merged.Type is not PlSqlUnresolved || (!merged.IsReported && merged.Tables.All(static table => table.Definition is not null));
            if (merged.Type is PlSqlUnresolved && isKnown)
                Report(scope, name.Range, PlSqlReason.Unresolved("column of two types"));
            return Add(new(MemberOf(merged.Tables[0], name.Folded), merged.Type, scope, name.Range) {
                IsColumn = true, ColumnName = name.Folded, IsNeverNull = merged.IsNeverNull, IsExplainedElsewhere = !isKnown,
                Nullability = merged.IsNeverNull ? ValueNullability.NotNull : ValueNullability.Unknown,
                NullabilityOrigin = ValueNullabilityOrigin.Column,
            });
        }
        if (named.Count > 1) {
            Report(scope, name.Range, PlSqlReason.Unresolved("column of several tables"));
            return LowerUnknown(new(), scope, name.Range);
        }
        if (named is [var only])
            return ColumnOf(only.Definition!.Find(name.Folded)!, only, scope, name.Range, name.Range, sql.InJoinOn);
        // The entry of the table that was not found covers it, unless it is a function such as SYSTIMESTAMP.
        return sql.HasUnresolvedTable && OracleRoutineRules.FindNiladic(name.Folded) is null ? LowerUnknown(new(), scope, name.Range, isExplainedElsewhere: true) : null;

        // The other meanings were looked at only for their types.
        PlSqlOperand Discard(IEnumerable<PlSqlOperand> others, PlSqlOperand chosen) {
            _following.AddRange(NodesOf(others));
            return Add(chosen);
        }
    }

    /// <summary>Whether PL/SQL declares the name, or may in text that was not read.</summary>
    private bool IsDeclared(IReadOnlyList<PlSqlName> parts, PlSqlScope scope) =>
        FindInScopes(parts, scope) is { IsHidden: true } or { Symbols.Count: > 0 } || FindOutside(parts, scope).Symbols.Count > 0;

    private PlSqlOperand? LowerQualifiedColumn(PlSqlStatementScope sql, List<PlSqlName> parts, Stack<PlSqlExpression> suffixes, PlSqlScope scope) {
        var tables = sql.Visible.Where(table => table.Qualifies(parts) > 0).ToList();
        if (tables.Count == 0)
            return null;
        var used = tables[0].Qualifies(parts);
        Take(suffixes, used);
        var range = RangeOf(parts, used + 1);
        if (tables is not [var table]) {
            Report(scope, RangeOf(parts, used), PlSqlReason.Unresolved("table named twice"));
            return LowerUnknown(suffixes, scope, range);
        }
        var name = parts[used];
        if (IsUnquoted(name, "ROWID")) {
            var isNullExtended = table.IsOuter && !sql.InJoinOn && !_inOuterJoinOperand;
            return Add(new(MemberOf(table, name.Folded), RowId, scope, range) {
                ColumnName = name.Folded, IsNeverNull = !isNullExtended,
                Nullability = isNullExtended ? ValueNullability.Nullable : ValueNullability.NotNull,
                NullabilityOrigin = ValueNullabilityOrigin.Column,
            });
        }
        if (table.Definition is null)
            return LowerUnknown(suffixes, scope, range, isExplainedElsewhere: true);
        if (table.Definition.Find(name.Folded) is { } column)
            return ColumnOf(column, table, scope, range, name.Range, sql.InJoinOn);
        Report(scope, name.Range, PlSqlReason.Unresolved("column"));
        return LowerUnknown(suffixes, scope, range);
    }

    private static OracleType RowId { get; } = new OracleSimpleType(OracleSimpleKind.RowId);

    /// <summary>A word that SQL reserves, so that no column or variable has it for a name there.</summary>
    private PlSqlOperand? LowerReserved(PlSqlStatementScope sql, PlSqlName name, PlSqlScope scope) {
        if (IsUnquoted(name, "SYSDATE") || IsUnquoted(name, "USER"))
            return CallPredefined(name.Folded, [], scope, name.Range, ConversionSites.Argument);
        if (!IsUnquoted(name, "ROWNUM") && !IsUnquoted(name, "LEVEL") && !IsUnquoted(name, "ROWID"))
            return null;
        // One row number for the statement, but a ROWID for each table.
        if (sql.Visible.Count == 0 || (name.Folded == "ROWID" && sql.Visible.Count > 1)) {
            Report(scope, name.Range, PlSqlReason.Unresolved("pseudo-column without its table"));
            return LowerUnknown(new(), scope, name.Range);
        }
        return name.Folded == "ROWID"
            ? Add(new(MemberOf(sql.Visible[0], name.Folded), RowId, scope, name.Range) {
                ColumnName = name.Folded, IsNeverNull = !(sql.Visible[0].IsOuter && !sql.InJoinOn && !_inOuterJoinOperand),
                Nullability = sql.Visible[0].IsOuter && !sql.InJoinOn && !_inOuterJoinOperand ? ValueNullability.Nullable : ValueNullability.NotNull,
                NullabilityOrigin = ValueNullabilityOrigin.Column,
            })
            : Add(new(new Variable(name.Folded), Number, scope, name.Range) {
                ColumnName = name.Folded, IsNeverNull = true,
                Nullability = ValueNullability.NotNull, NullabilityOrigin = ValueNullabilityOrigin.Value,
            });
    }

    /// <summary><c>sequence.NEXTVAL</c>, where nothing PL/SQL declares has the sequence's name.</summary>
    private PlSqlOperand? LowerSequence(List<PlSqlName> parts, Stack<PlSqlExpression> suffixes, PlSqlScope scope) {
        if (parts.Count > 3 || !(IsUnquoted(parts[^1], "NEXTVAL") || IsUnquoted(parts[^1], "CURRVAL")) || IsDeclared([parts[0]], scope) || IsDeclared(parts, scope)
            || FindInScopes([parts[0]], scope).IsHidden || _packages.Exists(package => package.Name == parts[0].Folded))
            return null;
        for (var at = scope; at is not null; at = at.Parent) {
            if (at.IsNamed(parts[0].Folded))
                return null;
        }
        Take(suffixes, parts.Count - 1);
        return Add(new(new Member(new Variable(parts[^2].Folded), parts[^1].Folded), Number, scope, RangeOf(parts, parts.Count)) {
            ColumnName = parts[^1].Folded, IsNeverNull = true,
            Nullability = ValueNullability.NotNull, NullabilityOrigin = ValueNullabilityOrigin.Value,
        });
    }

    /// <summary>What a converted operand of a comparison or an operator is called.</summary>
    private string OperandSite(PlSqlOperand operand) => _sql is not { IsPredicate: true } ? ConversionSites.Operand
        : operand.IsColumn ? PlSqlSites.SqlPredicateColumn : PlSqlSites.SqlPredicateValue;

    // Subqueries.

    /// <summary>What a subquery selects. Its loop follows the statement: only the values matter to what is around it.</summary>
    private SelectedValues LowerValues(PlSqlSubquery subquery, PlSqlScope scope, bool isExistence = false) {
        _visited.Add(subquery);
        SelectedValues selected = default;
        _following.Add(LowerQuery(subquery.Query, scope, ReportTables([.. TablesOf(subquery.Query)], scope), values => {
            selected = values;
            return NodesOf(values.Known);
        }, isExistence));
        return selected;
    }

    /// <summary>The value of <c>(SELECT …)</c>: its one item, or NULL when it has no row.</summary>
    private PlSqlOperand LowerSubquery(PlSqlSubquery subquery, PlSqlScope scope) {
        var values = LowerValues(subquery, scope);
        var value = new Variable("subquery");
        if (values is { IsAll: true, Known: [var item] }) {
            return Add(new(value, item.Type is OracleType type ? type.OrNull : item.Type, scope, subquery.Range) {
                IsNull = item.IsNull, Literal = item.Literal, Results = item.Results, Joins = [item, .. item.Joins], IsExplainedElsewhere = item.IsUnresolved,
                Nullability = ValueNullability.Nullable, NullabilityOrigin = ValueNullabilityOrigin.Value,
            });
        }
        // How many columns a table has that was not found is in its entry.
        var isMismatch = values.IsAll || values.Known.Count > 1;
        if (isMismatch)
            Report(scope, subquery.Range, PlSqlReason.ValueCount);
        return Add(new(value, PlSqlUnresolved.Type, scope, subquery.Range) { IsExplainedElsewhere = !isMismatch });
    }

    private PlSqlOperand LowerExists(PlSqlExists exists, PlSqlScope scope) {
        if (exists.Query is PlSqlSubquery subquery)
            LowerValues(subquery, scope, isExistence: true);
        else
            _following.Add(Lower(exists.Query, scope).Node);
        return Add(new(Predefined("EXISTS"), Boolean, scope, exists.Range) { IsNeverNull = true });
    }

    /// <summary>Each operand is compared with the item in its place.</summary>
    private PlSqlOperand LowerQueryComparison(PlSqlQueryComparison comparison, PlSqlScope scope) {
        PlSqlOperand[] operands = [.. comparison.Operands.Select(operand => Lower(operand, scope))];
        PlSqlOperand[] parts;
        var hasSelected = false;
        SelectedValues selected = default;
        if (comparison.Query is not PlSqlSubquery subquery)
            parts = [.. operands, Lower(comparison.Query, scope)];
        else if (LowerValues(subquery, scope) is var values && (values.IsAll ? values.Known.Count != operands.Length : values.Known.Count > operands.Length)) {
            selected = values;
            hasSelected = true;
            Report(scope, subquery.Range, PlSqlReason.ValueCount);
            parts = operands;
        }
        else {
            selected = values;
            hasSelected = true;
            parts = [
                .. values.Known.Select((item, i) =>
                    Combine(comparison.Operator, operands[i], item, scope, operands.Length == 1 ? comparison.Range : item.Range)),
                .. operands.Skip(values.Known.Count),
            ];
        }
        if (comparison.Operator is not PlSqlBinaryOperator.Equal)
            return Negated(Add(new(Predefined("ANY", [.. NodesOf(parts)]), Boolean, scope, comparison.Range) { Depth = DepthOver(parts) }), comparison.IsNegated);
        var items = hasSelected ? selected.Known : [];
        var membershipNode = new MembershipTestNode(
            [.. operands.Select(static operand => operand.Node)],
            [.. items.Select(static item => item.Node)],
            Predefined("ANY", [.. NodesOf(parts)]),
            isSubquery: true,
            hasSelected ? selected.WhereCondition : null) {
            Location = LocationOf(scope.Document, comparison.Range),
        };
        MarkFailureSite(membershipNode, comparison.Range, scope, "membership");
        return Negated(Add(new(membershipNode, Boolean, scope, comparison.Range) { Depth = DepthOver(parts) }), comparison.IsNegated);
    }
}
