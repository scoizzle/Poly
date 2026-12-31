using System.Collections.Immutable;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql.Syntax;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>Cursors and cursor variables, and FORALL.</summary>
internal sealed partial class PlSqlLowering {
    /// <summary>The query that defines a cursor. It is lowered once, on its own: whatever needs its row first may be inside another statement.</summary>
    private PlSqlLoweredQuery QueryOf(PlSqlCursorSymbol cursor) {
        if (cursor.Query is { } known)
            return known;
        if (cursor.Cursor.Query is not PlSqlQuery query)
            return cursor.Query = new([], PlSqlUnresolved.Type, [], [], []);
        var scope = new PlSqlScope(cursor.Scope.Document, cursor.Cursor.Range, cursor.Name, cursor.Scope.Member, cursor.Scope);
        foreach (var formal in cursor.Formals)
            scope.Add(formal.Variable);
        // The row it states does not need the query.
        var stated = cursor.Cursor.ReturnType is null ? null : RowTypeOf(cursor);
        return cursor.Query = LowerRows(query, scope, $"{cursor.Name}%ROWTYPE", stated);
    }

    /// <param name="query">The query.</param>
    /// <param name="scope">The PL/SQL scope it is in.</param>
    /// <param name="name">What its row type is called.</param>
    /// <param name="stated">The row type that a RETURN states; null when the query decides it.</param>
    private PlSqlLoweredQuery LowerRows(PlSqlQuery query, PlSqlScope scope, string name, ITypeDefinition? stated) {
        ITypeDefinition row = PlSqlUnresolved.Type;
        IReadOnlyList<bool> neverNull = [];
        IReadOnlyList<ValueNullability> nullabilities = [];
        IReadOnlyList<ValueNullabilityOrigin> origins = [];
        var nodes = In(null, () => Following(() => LowerQuery(query, scope, ReportTables([.. TablesOf(query)], scope), values => {
            if (values.IsAll) {
                neverNull = [.. values.Known.Select(static value => value.IsNeverNull)];
                nullabilities = [.. values.Known.Select(NullabilityOfOperand)];
                origins = [.. values.Known.Select(static value => value.NullabilityOrigin)];
                if (stated is null)
                    row = new PlSqlRecord(name, FieldsOf(values, scope), isRowType: true);
            }
            return stated is null ? NodesOf(values.Known) : StoreRow(stated, values, name, scope, new(query.Items[0].Range.Start, query.Items[^1].Range.End));
        })));
        return new(nodes, stated ?? row, neverNull, nullabilities, origins);
    }

    /// <summary>A field for each value. Two of one name leave neither with a name that means it.</summary>
    private List<PlSqlRecordField> FieldsOf(SelectedValues values, PlSqlScope scope) => [
        .. values.Known.Select((value, i) => new PlSqlRecordField(
            values.Names![i] is { } name && values.Names.Count(other => other == name) == 1 ? name : null,
            value.Type switch {
                OracleType type => type.OrNull,
                { } type => type,
                null => Refuse(scope, value.Range, "type of a selected NULL"),
            })),
    ];

    /// <summary>
    /// What a query selects to the row that the cursor's RETURN states. "The columns of this row must match the columns of the row that
    /// select_statement returns": a type of the same family with other limits does, and a value may then not fit; one of another family does not.
    /// </summary>
    private List<Node> StoreRow(ITypeDefinition stated, SelectedValues values, string name, PlSqlScope scope, TokenRange range) {
        if (stated is not PlSqlRecord { Fields: var fields })
            return [.. NodesOf(values.Known)];
        var row = Add(new(new Variable(name), stated, scope, range) { IsTarget = true });
        if (values.IsAll ? values.Known.Count != fields.Count : values.Known.Count > fields.Count) {
            Report(scope, range, PlSqlReason.ValueCount);
            return [row.Node, .. NodesOf(values.Known)];
        }
        var nodes = new List<Node> { row.Node };
        foreach (var (value, field) in values.Known.Zip(fields)) {
            if (value.Type is OracleType from && field.Type is OracleType to && !IsOneFamily(from, to)) {
                Report(scope, value.Range, PlSqlReason.NoConversion("column of another type than the cursor returns"));
                nodes.Add(value.Node);
            }
            else
                nodes.AddRange(Assign(PartOf(row, field, value.Range), value, PlSqlSites.SqlInto));
        }
        return nodes;
    }

    /// <summary>What stands for a cursor in OPEN, FETCH, CLOSE and FOR.</summary>
    /// <param name="Node">What must be under the root.</param>
    /// <param name="Symbol">The cursor when it is a declared one.</param>
    /// <param name="Variable">The cursor variable when it is one.</param>
    private readonly record struct CursorUse(Node Node, PlSqlCursorSymbol? Symbol, PlSqlCursorType? Variable);

    private PlSqlCursorSymbol? FindDeclaredCursor(PlSqlExpression expression, PlSqlScope scope) {
        if (NamePartsOf(expression) is not { } parts)
            return null;
        var reference = FindInScopes(parts, scope);
        if (reference is { Symbols: [], IsHidden: false })
            reference = FindOutside(parts, scope);
        if (reference.Symbols is not [PlSqlCursorSymbol symbol] || reference.Parts != parts.Count)
            return null;
        MarkVisited(expression);
        return symbol;
    }

    /// <summary>The cursor or cursor variable an expression names. What is neither is one entry, unless one explains the expression already.</summary>
    private CursorUse FindCursor(PlSqlExpression expression, PlSqlScope scope) {
        if (FindDeclaredCursor(expression, scope) is { } symbol)
            return new(new Block(), symbol, null);
        var value = Lower(expression, scope);
        if (value.Type is not (PlSqlCursorType or PlSqlUnresolved))
            Report(scope, value.Range, PlSqlReason.NoConversion("value that is no cursor"));
        return new(value.Node, null, value.Type as PlSqlCursorType);
    }

    /// <summary><c>cursor</c> or <c>cursor(arguments)</c>, which converts them as a call does. A cursor variable is opened with a query.</summary>
    private CursorUse LowerOpen(PlSqlExpression expression, PlSqlScope scope) {
        var call = expression as PlSqlCallOrIndex;
        if (FindDeclaredCursor(call?.Target ?? expression, scope) is not { } cursor) {
            var use = FindCursor(expression, scope);
            if (use.Variable is not null)
                Report(scope, expression.Range, PlSqlReason.NoConversion("cursor variable in place of a cursor"));
            return use;
        }
        _visited.Add(expression);
        var actuals = call is null ? [] : ActualsOf(call, scope);
        var filled = Fill([.. cursor.Formals.Select(static formal => formal.Variable.Name)], actuals);
        if (filled is null || filled.Index().Any(at => at.Item < 0 && !HasDefault(cursor, at.Index))) {
            Report(scope, (call?.Target ?? expression).Range, PlSqlReason.OverloadUndecided);
            return new(new Block(NodesOf(actuals)), cursor, null);
        }
        return new(LowerCall(cursor.Name, cursor.Formals, filled, ValuesOf(actuals), OracleDefinition.NoValue, scope, expression.Range).Node, cursor, null);
    }

    private static bool HasDefault(PlSqlCursorSymbol cursor, int parameter) =>
        cursor.Formals[parameter].Variable.Initializer is not null || cursor.Definition?.Formals[parameter].Variable.Initializer is not null;

    private Block LowerOpenFor(PlSqlOpenFor open, PlSqlScope scope) {
        var target = Lower(open.Cursor, scope);
        if (target.Type is not (PlSqlCursorType or PlSqlUnresolved))
            Report(scope, target.Range, PlSqlReason.NoConversion("value that is no cursor"));
        var row = (target.Type as PlSqlCursorType)?.Row;
        return new([target.Node, .. LowerRows(open.Query, scope, "row", row ?? PlSqlUnresolved.Type).Nodes]);
    }

    private Block LowerFetch(PlSqlFetch fetch, PlSqlScope scope) {
        var cursor = FindCursor(fetch.Cursor, scope);
        var row = cursor.Symbol is { } symbol ? RowTypeOf(symbol) : cursor.Variable?.Row;
        if (cursor.Variable is { Row: null })
            Report(scope, fetch.Range, PlSqlReason.Unresolved("row of a cursor variable without a return type"));
        var nodes = new List<Node> { cursor.Node };
        if (row is PlSqlRecord { Fields: var fields }) {
            // The nullability that the row type does not say.
            var query = cursor.Symbol is { Cursor.ReturnType: null } declared ? QueryOf(declared.Definition ?? declared) : null;
            var targets = fetch.Into.Targets;
            nodes.AddRange(StoreInto(fetch.Into, new([.. fields.Select((field, i) => Add(new(
                new Member(new Variable("fetched"), field.Name ?? "expression"), field.Type, scope, targets[targets.Length == 1 ? 0 : Math.Min(i, targets.Length - 1)].Range) {
                IsNeverNull = i < (query?.NeverNull.Count ?? 0) && query!.NeverNull[i], IsExplainedElsewhere = field.Type is PlSqlUnresolved,
                Nullability = i < (query?.Nullabilities.Count ?? 0) ? query!.Nullabilities[i]
                    : field.Type is OracleType { NotNull: true } ? ValueNullability.NotNull : ValueNullability.Unknown,
                NullabilityOrigin = i < (query?.Origins.Count ?? 0) ? query!.Origins[i] : ValueNullabilityOrigin.Value,
            }))], IsAll: true), scope));
        }
        else
            nodes.AddRange(fetch.Into.Targets.Select(target => Lower(target, scope).Node));
        if (fetch.Limit is { } limit)
            nodes.Add(ToInteger(IntegerNamed("limit"), Lower(limit, scope)));
        return new(nodes);
    }

    private Variable IntegerNamed(string name) {
        var variable = new Variable(name);
        _types.Add((variable, Integer));
        return variable;
    }

    /// <summary>The record is a row of the cursor or the query, and only the body sees it.</summary>
    private Block LowerCursorFor(PlSqlCursorFor loop, PlSqlScope outer, ImmutableArray<string> labels) {
        var (nodes, row) = loop.Source switch {
            PlSqlQuery query => LowerRows(query, outer, $"{loop.Record.Folded}%ROWTYPE", stated: null) is var lowered ? (lowered.Nodes, lowered.Row) : default,
            PlSqlCursorReference reference => OfCursor(reference.Cursor),
            PlSqlSqlForm => ([], PlSqlUnresolved.Type),
        };
        var scope = new PlSqlScope(outer.Document, loop.Range, name: null, outer.Member, outer) { Labels = labels };
        scope.Add(new PlSqlVariableSymbol(loop.Record.Folded, scope, loop.Source.Range.End, type: null) { LazyType = new() { Value = row } });
        return new([.. nodes, new WhileLoop(new Constant(true), LowerStatements(loop.Statements, scope), labels.LastOrDefault())]);

        (IReadOnlyList<Node>, ITypeDefinition) OfCursor(PlSqlExpression cursor) {
            // "You cannot use a cursor variable in a cursor FOR LOOP statement", which LowerOpen says.
            var use = LowerOpen(cursor, outer);
            return ([use.Node], use.Symbol is { } symbol ? RowTypeOf(symbol) : PlSqlUnresolved.Type);
        }
    }

    /// <summary>The index is a PLS_INTEGER whatever gives its values, and only the repeated statement sees it.</summary>
    private Block LowerForAll(PlSqlForAll all, PlSqlScope outer) {
        var nodes = new List<Node>();
        if (all.Collection is { } expression) {
            var collection = Lower(expression, outer);
            nodes.Add(collection.Node);
            // "If collection is an associative array, it must be indexed by PLS_INTEGER"; VALUES OF takes "a collection of PLS_INTEGER elements".
            var isValid = collection.Type is PlSqlCollection { Index: not OracleCharacterType } type
                && (all.Kind is not PlSqlForAllKind.ValuesOf || type.Element is PlSqlUnresolved || type.Element is OracleType element && OracleNumerics.RankOf(element) is OracleNumerics.Integer);
            if (!isValid && !collection.IsUnresolved)
                Report(outer, collection.Range, PlSqlReason.NoConversion("FORALL over what does not give integers"));
        }
        if (all.Low is { } low)
            nodes.Add(ToInteger(IntegerNamed("first"), Lower(low, outer)));
        if (all.High is { } high)
            nodes.Add(ToInteger(IntegerNamed("last"), Lower(high, outer)));
        var scope = new PlSqlScope(outer.Document, all.Range, name: null, outer.Member, outer);
        scope.Add(LoopIndex(all.Index.Folded, scope, all.Statement.Range.Start));
        nodes.Add(LowerStatement(all.Statement, scope, labels: []));
        return new(nodes);
    }
}
