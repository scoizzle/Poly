using System.Collections.Immutable;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql.Syntax;
using Poly.Introspection;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>Packages, subprograms, declarations and statements.</summary>
internal sealed partial class PlSqlLowering {
    private TypeDefinitionNode LowerPackage(PlSqlPackageUnits units, PlSqlPackageScopes scopes) {
        _methods = [];
        var fields = new List<FieldDefinitionNode>();
        var initialization = new List<Node>();
        foreach (var (package, scope) in new[] { (units.Specification, scopes.Specification), (units.Body, scopes.Body) }) {
            if (package is null || scope is null)
                continue;
            foreach (var declaration in package.Body.Declarations) {
                if (_declared.GetValueOrDefault(declaration) is PlSqlVariableSymbol variable)
                    initialization.AddRange(Following(() => { fields.Add(LowerField(variable)); return null; }));
                else
                    initialization.AddRange(Following(() => LowerDeclaration(declaration, scope)));
            }
            initialization.Add(LowerCode(package.Body, scope));
        }
        _methods.Add(new("initialization", TypeNode(OracleDefinition.NoValue), Body: new Block(initialization), IsStatic: true));
        return new(scopes.Name.Length > 0 ? scopes.Name : "package", scopes.Schema, Methods: _methods, Fields: fields) { IsStatic = true };
    }

    private FieldDefinitionNode LowerField(PlSqlVariableSymbol variable) {
        var type = TypeOf(variable);
        var initial = variable.Initializer is null ? null : Lower(variable.Initializer, variable.Scope);
        if (initial is not null && IsRowAssignment(type, initial))
            _following.AddRange(Assign(Add(new(new Variable(variable.Name), type, variable.Scope, initial.Range)), initial, ConversionSites.Initializer));
        var field = new FieldDefinitionNode(variable.Name, TypeNode(type), initial?.Node, IsStatic: true, IsReadOnly: variable.IsConstant);
        if (initial is not null && !IsRowAssignment(type, initial))
            Convert(initial, type, ConversionSites.Initializer, field);
        return field;
    }

    private Block LowerDeclarations(ImmutableArray<PlSqlDeclaration> declarations, PlSqlScope scope) =>
        new(declarations.SelectMany(declaration => Following(() => LowerDeclaration(declaration, scope))));

    private Block? LowerDeclaration(PlSqlDeclaration declaration, PlSqlScope scope) => declaration switch {
        PlSqlVariable => LowerVariable((PlSqlVariableSymbol)_declared[declaration]),
        PlSqlRecordType record => LowerFields(record, (PlSqlTypeSymbol)_declared[declaration]),
        PlSqlSubtype or PlSqlCollectionType or PlSqlRefCursorType => LowerType((PlSqlTypeSymbol)_declared[declaration]),
        PlSqlCursor => LowerCursor((PlSqlCursorSymbol)_declared[declaration]),
        PlSqlSubprogram subprogram => LowerSubprogram(subprogram, scope),
        PlSqlException or PlSqlPragma or PlSqlUnreadDeclaration => null,
    };

    private Block LowerVariable(PlSqlVariableSymbol variable) => Initialize(variable.Name, TypeOf(variable), variable.Initializer, variable.Scope);

    /// <summary>Resolved even when nothing uses it, so that a type it cannot have is in the ledger.</summary>
    private Block? LowerType(PlSqlTypeSymbol type) {
        TypeOf(type);
        return null;
    }

    private Block LowerFields(PlSqlRecordType record, PlSqlTypeSymbol symbol) {
        var fields = (TypeOf(symbol) as PlSqlRecord)?.Fields;
        return new(record.Fields.Select((field, i) => Initialize(field.Name.Folded, fields is null ? PlSqlUnresolved.Type : fields[i].Type, field.Initializer, symbol.Scope)));
    }

    private Block LowerCursor(PlSqlCursorSymbol cursor) {
        RowTypeOf(cursor);
        return new(cursor.Formals.Select(formal => LowerVariable(formal.Variable)));
    }

    private Block Initialize(string name, ITypeDefinition type, PlSqlExpression? initializer, PlSqlScope scope) {
        if (initializer is null)
            return new();
        var value = Lower(initializer, scope);
        return new(Assign(Add(new(new Variable(name), type, scope, value.Range) { IsExplainedElsewhere = type is PlSqlUnresolved }), value, ConversionSites.Initializer));
    }

    /// <summary>A subprogram is a method of the unit around it, whatever it is nested in.</summary>
    private Block? LowerSubprogram(PlSqlSubprogram subprogram, PlSqlScope outer) {
        var symbol = _declared.GetValueOrDefault(subprogram) as PlSqlRoutineSymbol;
        var name = symbol?.Name;
        var member = subprogram.Header.Name is { } written ? outer.Member is null ? written.Folded : $"{outer.Member}.{written.Folded}" : outer.Member;
        var scope = new PlSqlScope(outer.Document, subprogram.Range, name, member, outer);
        var earlier = symbol is null ? null : EarlierDeclarationOf(symbol);
        // Its header's types and defaults are found outside it, and belong to it.
        var header = new PlSqlScope(outer.Document, new(subprogram.Range.Start, subprogram.Range.Start), name: null, member, outer);
        var parameters = new List<Parameter>();
        foreach (var (i, formal) in (symbol?.Formals ?? []).Index()) {
            var type = TypeOf(formal.Variable);
            // A default is repeated with the body; the first declaration has reported it.
            var initializer = earlier?.Formals[i].Variable.Initializer is null ? formal.Variable.Initializer : null;
            var value = initializer is null ? null : Lower(initializer, header);
            var parameter = new Parameter(formal.Variable.Name, TypeNode(type), value?.Node);
            if (type is not PlSqlUnresolved)
                _types.Add((parameter, type));
            if (value is not null)
                Convert(value, type, ConversionSites.Initializer, parameter);
            parameters.Add(parameter);
            scope.Add(formal.Variable);
        }
        if (!subprogram.Header.IsRead)
            scope.AddUnread(subprogram.Range.Start);
        var returned = symbol is null ? subprogram.Header.IsFunction ? PlSqlUnresolved.Type : null : ReturnTypeOf(symbol);
        Block? body = null;
        if (subprogram.Body is { } code) {
            var outerReturn = _returned;
            _returned = returned;
            Populate(scope, code.Declarations);
            body = new([LowerDeclarations(code.Declarations, scope), LowerCode(code, scope)]);
            _returned = outerReturn;
        }
        _methods.Add(new(member ?? "subprogram", TypeNode(returned ?? OracleDefinition.NoValue), parameters, body, IsStatic: true));
        return null;
    }

    private PlSqlRoutineSymbol? EarlierDeclarationOf(PlSqlRoutineSymbol routine) {
        if (!routine.Formals.Any(static formal => formal.Variable.Initializer is not null))
            return null;
        // Every declaration of the name that a body or a forward declaration's scope holds, the specification's first.
        foreach (var other in routine.Scope.Find(routine.Name, routine.Scope, routine.Subprogram.Range.Start).OfType<PlSqlRoutineSymbol>()) {
            if (ReferenceEquals(other, routine))
                return null;
            if (HasSameSignature(other, routine))
                return other;
        }
        return null;
    }

    /// <summary>The statements and exception handlers of a body whose declarations are lowered.</summary>
    private Node LowerCode(PlSqlBody body, PlSqlScope scope) {
        var statements = LowerStatements(body.Statements, scope);
        return body.Handlers.IsEmpty ? statements : new TryCatchFinally(statements,
            [.. body.Handlers.Select(handler => new CatchClause(null, null, LowerStatements(handler.Statements, scope)))]);
    }

    private Block LowerStatements(ImmutableArray<PlSqlStatement> statements, PlSqlScope scope) {
        var nodes = new List<Node>();
        string? label = null;
        foreach (var statement in statements) {
            nodes.AddRange(Following(() => LowerStatement(statement, scope, label)));
            label = statement is PlSqlLabel named ? named.Name.Folded : null;
        }
        return new(nodes);
    }

    private Block LowerBlock(PlSqlBlock block, PlSqlScope outer, string? label) {
        var scope = new PlSqlScope(outer.Document, block.Range, label, outer.Member, outer);
        Populate(scope, block.Body.Declarations);
        return new(LowerDeclarations(block.Body.Declarations, scope), LowerCode(block.Body, scope));
    }

    private Node LowerStatement(PlSqlStatement statement, PlSqlScope scope, string? label) => statement switch {
        PlSqlAssignment assignment => LowerAssignment(assignment, scope),
        PlSqlCall call => Lower(call.Callee, scope).Node,
        PlSqlReturn { Value: null } => new Return(),
        PlSqlReturn { Value: { } value } => LowerReturn(value, scope),
        PlSqlGoto jump => new GotoStatement(jump.Label.Folded),
        PlSqlExit { Condition: { } condition } exit => new IfStatement(LowerCondition(condition, scope), Exit(exit)),
        PlSqlExit exit => Exit(exit),
        // Side by side: an ELSIF inside the ELSE before it would nest as deep as the source has branches.
        PlSqlIf choice => new Block([
            .. choice.Branches.Select(branch => new IfStatement(LowerCondition(branch.Condition, scope), LowerStatements(branch.Statements, scope))),
            LowerStatements(choice.Else, scope),
        ]),
        PlSqlCaseStatement choice => LowerCaseStatement(choice, scope),
        PlSqlLoop loop => new WhileLoop(new Constant(true), LowerStatements(loop.Statements, scope), label),
        PlSqlWhile loop => new WhileLoop(LowerCondition(loop.Condition, scope), LowerStatements(loop.Statements, scope), label),
        PlSqlNumericFor loop => LowerNumericFor(loop, scope, label),
        PlSqlCursorFor loop => LowerCursorFor(loop, scope, label),
        PlSqlBlock block => LowerBlock(block, scope, label),
        PlSqlExecuteImmediate execute => LowerExecute(execute, scope),
        PlSqlForAllDynamic all => LowerForAll(all, scope),
        PlSqlOpenDynamic open => Walk([open.Cursor, open.Text, .. open.Using.Select(static argument => argument.Value)], scope),
        // An exception is not a value, and a raise passes none.
        PlSqlNullStatement or PlSqlRaise or PlSqlLabel or PlSqlTransactionControl or PlSqlPragmaStatement or PlSqlSqlStatement or PlSqlUnreadStatement => new Block(),
    };

    private static Node Exit(PlSqlExit exit) => exit.IsContinue ? new ContinueStatement(exit.Label?.Folded) : new BreakStatement(exit.Label?.Folded);

    private Block LowerAssignment(PlSqlAssignment assignment, PlSqlScope scope) {
        var target = Lower(assignment.Target, scope);
        var value = Lower(assignment.Value, scope);
        if (target.IsTarget || target.IsUnresolved)
            return new(Assign(target, value, ConversionSites.Assignment));
        Report(scope, target.Range, PlSqlReason.NoConversion("assignment to what is not a variable"));
        return new(target.Node, value.Node);
    }

    private Return LowerReturn(PlSqlExpression returned, PlSqlScope scope) {
        var value = Lower(returned, scope);
        var node = new Return(value.Node);
        if (_returned is null)
            Report(scope, value.Range, PlSqlReason.NoConversion("value returned from a procedure"));
        else
            Convert(value, _returned, ConversionSites.Return, node);
        return node;
    }

    /// <summary>The query is in the ledger, and with it the record's type.</summary>
    private WhileLoop LowerCursorFor(PlSqlCursorFor loop, PlSqlScope outer, string? label) {
        var scope = new PlSqlScope(outer.Document, loop.Range, label, outer.Member, outer);
        scope.Add(new PlSqlVariableSymbol(loop.Record.Folded, scope, loop.Source.Range.End, type: null) { LazyType = new() { Value = PlSqlUnresolved.Type } });
        return new(new Constant(true), LowerStatements(loop.Statements, scope), label);
    }

    private Block LowerForAll(PlSqlForAllDynamic all, PlSqlScope outer) {
        var scope = new PlSqlScope(outer.Document, all.Range, name: null, outer.Member, outer);
        scope.Add(LoopIndex(outer.Document.Tokens[all.Bounds.Range.Start + 1].Folded(), scope, all.Bounds.Range.End));
        return LowerExecute(all.Execute, scope);
    }

    private Node LowerCondition(PlSqlExpression condition, PlSqlScope scope) {
        var operand = Lower(condition, scope);
        CheckCondition(operand);
        return operand.Node;
    }

    private Block LowerCaseStatement(PlSqlCaseStatement choice, PlSqlScope scope) {
        var selector = choice.Selector is null ? null : Lower(choice.Selector, scope);
        PlSqlOperand[] whens = [.. choice.Branches.Select(branch => Lower(branch.Condition, scope))];
        if (selector is not null)
            Share(selector, whens);
        return new([
            .. choice.Branches.Select((branch, i) => new IfStatement(ConditionOf(selector, whens[i], scope).Node, LowerStatements(branch.Statements, scope))),
            LowerStatements(choice.Else, scope),
        ]);
    }

    private static PlSqlVariableSymbol LoopIndex(string name, PlSqlScope scope, int visibleFrom) =>
        new(name, scope, visibleFrom, type: null) { LazyType = new() { Value = Integer }, IsConstant = true, IsNeverNull = true };

    /// <summary>"The bounds are converted to PLS_INTEGER", and the index is one.</summary>
    private Block LowerNumericFor(PlSqlNumericFor loop, PlSqlScope outer, string? label) {
        var scope = new PlSqlScope(outer.Document, loop.Range, label, outer.Member, outer);
        var low = AmbiguousReverse(loop, outer) is { } start ? RefuseLow(start) : Lower(loop.Low, outer);
        var high = loop.High is null ? null : Lower(loop.High, outer);
        if (loop.Index is { } index)
            scope.Add(LoopIndex(index.Folded, scope, (loop.High ?? loop.Low).Range.End));
        else
            scope.AddUnread(loop.Low.Range.Start);
        var (first, last) = (new Variable(loop.Index?.Folded ?? "index"), new Variable("last"));
        _types.AddRange([(first, Integer), (last, Integer)]);
        var begin = new Assignment(first, low.Node);
        Convert(low, Integer, ConversionSites.Operand, begin);
        var nodes = new List<Node>();
        if (high is not null) {
            var end = new Assignment(last, high.Node);
            Convert(high, Integer, ConversionSites.Operand, end);
            nodes.Add(end);
        }
        nodes.Add(new ForLoop(begin, new LessThanOrEqual(first, last), Increment: null, LowerStatements(loop.Statements, scope), label));
        return new(nodes);

        PlSqlOperand RefuseLow(int reverse) {
            var range = new TokenRange(reverse, loop.Low.Range.End);
            Report(outer, range, PlSqlReason.NotUnderstood("FOR bounds"));
            return Unresolved(outer, range, new Constant(null));
        }
    }

    /// <summary>Where <c>REVERSE -1..n</c> or <c>REVERSE (a)..n</c> starts when something named REVERSE is in scope, so that it
    /// can also be a subtraction or a call. The reader saw only its own unit, and read the keyword.</summary>
    private int? AmbiguousReverse(PlSqlNumericFor loop, PlSqlScope scope) {
        // FOR index IN REVERSE
        var at = loop.Range.Start + 3;
        if (!loop.IsReverse || scope.Document.Tokens[at + 1].Kind is not (PlSqlTokenKind.Plus or PlSqlTokenKind.Minus or PlSqlTokenKind.LeftParen))
            return null;
        PlSqlName[] name = [PlSqlFold.Name(scope.Document.Tokens[at])];
        var found = FindInScopes(name, scope);
        if (found is { Symbols: [], IsHidden: false })
            found = FindOutside(name, scope);
        return found.Symbols.Any(static symbol => symbol is PlSqlVariableSymbol or PlSqlRoutineSymbol) ? at : null;
    }

    /// <summary>Dynamic SQL is in the ledger as a whole. The expressions around it are read, but what they convert to is not
    /// known: that is in the text.</summary>
    private Block LowerExecute(PlSqlExecuteImmediate execute, PlSqlScope scope) => Walk([
        execute.Text, .. execute.Into?.Targets ?? [], .. execute.Using.Select(static argument => argument.Value), .. execute.ReturningInto?.Targets ?? [],
    ], scope);

    private Block Walk(IEnumerable<PlSqlExpression> expressions, PlSqlScope scope) => new(expressions.Select(expression => Lower(expression, scope).Node));

    // Assignment.

    private static bool IsRowAssignment(ITypeDefinition target, PlSqlOperand value) =>
        value.Type is PlSqlRecord { IsRowType: true } row && target is PlSqlRecord record && !ReferenceEquals(row, record) && row.Fields.Count == record.Fields.Count;

    /// <summary>The value to the target. A %ROWTYPE value goes to another record field by field; every other record, and every
    /// collection, only to its own type.</summary>
    private List<Node> Assign(PlSqlOperand target, PlSqlOperand value, string site) {
        if (!IsRowAssignment(target.Type!, value)) {
            var assignment = new Assignment(target.Node, value.Node);
            Convert(value, target.Type!, site, assignment);
            return [assignment];
        }
        var nodes = new List<Node>();
        foreach (var (to, from) in ((PlSqlRecord)target.Type!).Fields.Zip(((PlSqlRecord)value.Type!).Fields)) {
            var part = Part(value, from);
            var assignment = new Assignment(Part(target, to).Node, part.Node);
            Convert(part, to.Type, site, assignment);
            nodes.Add(assignment);
        }
        return nodes;

        PlSqlOperand Part(PlSqlOperand record, PlSqlRecordField field) => Add(new(new Member(record.Node, field.Name), field.Type, record.Scope, value.Range) {
            IsExplainedElsewhere = field.Type is PlSqlUnresolved, Depth = DepthOver(record),
        });
    }
}
