using System.Collections.Immutable;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql.Syntax;
using Poly.Interpretation.Analysis.Semantics;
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
        EmitVariableContract(variable);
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

    private Block LowerVariable(PlSqlVariableSymbol variable) {
        EmitVariableContract(variable);
        return Initialize(variable.Name, TypeOf(variable), variable.Initializer, variable.Scope);
    }

    /// <summary>Resolved even when nothing uses it, so that a type it cannot have is in the ledger.</summary>
    private Block? LowerType(PlSqlTypeSymbol type) {
        TypeOf(type);
        if (type.Declaration is PlSqlCollectionType { Limit: { } limit and not PlSqlUnreadExpression }) {
            // "size_limit must be an integer literal in the range from 1 through 2147483647."
            if (limit is PlSqlNumberLiteral { Text: var text } && text.All(char.IsAsciiDigit) && PlSqlLiterals.NumberOf(text) is { IsInteger: true, Mantissa.IsZero: false })
                MarkVisited(limit);
            else
                Report(type.Scope, limit.Range, PlSqlReason.NotUnderstood("varray limit"));
        }
        return null;
    }

    private Block LowerFields(PlSqlRecordType record, PlSqlTypeSymbol symbol) {
        var fields = (TypeOf(symbol) as PlSqlRecord)?.Fields;
        var nodes = new List<Node>();
        for (var i = 0; i < record.Fields.Length; i++) {
            var field = record.Fields[i];
            EmitRecordFieldContract(symbol, field);
            nodes.Add(Initialize(field.Name.Folded, fields is null ? PlSqlUnresolved.Type : fields[i].Type, field.Initializer, symbol.Scope));
        }
        return new(nodes);
    }

    private Block LowerCursor(PlSqlCursorSymbol cursor) {
        RowTypeOf(cursor);
        return new([
            .. cursor.Formals.Select((formal, i) =>
                Initialize(formal.Variable.Name, TypeOf(formal.Variable), FirstDefault(formal, cursor.Forward?.Formals[i]), formal.Variable.Scope)),
            .. cursor.Cursor.Query is null ? [] : QueryOf(cursor).Nodes,
        ]);
    }

    /// <summary>A parameter's default. A definition repeats its declaration's, which has reported it.</summary>
    private PlSqlExpression? FirstDefault(PlSqlFormal formal, PlSqlFormal? earlier) {
        if (earlier?.Variable.Initializer is null)
            return formal.Variable.Initializer;
        if (formal.Variable.Initializer is { } repeated)
            MarkVisited(repeated);
        return null;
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
        var oracleParameters = new List<OracleParameter>();
        foreach (var (i, formal) in (symbol?.Formals ?? []).Index()) {
            EmitParameterContract(formal.Variable.Scope, member, formal.Variable);
            var type = TypeOf(formal.Variable);
            oracleParameters.Add(new OracleParameter(i, formal.Variable.Name, type));
            var initializer = FirstDefault(formal, earlier?.Formals[i]);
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
            scope.AddUnread(subprogram.Header.Range);
        var returned = symbol is null ? subprogram.Header.IsFunction ? PlSqlUnresolved.Type : null : ReturnTypeOf(symbol);
        if (symbol is not null && subprogram.Header.ReturnType is PlSqlAnchoredType { IsRowType: false } returnAnchor)
            EmitReturnContract(symbol.Scope, member, returnAnchor);
        Block? body = null;
        if (subprogram.Body is { } code) {
            var outerReturn = _returned;
            _returned = returned;
            Populate(scope, code.Declarations);
            body = new([LowerDeclarations(code.Declarations, scope), LowerCode(code, scope)]);
            _returned = outerReturn;
        }
        var method = new MethodDefinitionNode(member ?? "subprogram", TypeNode(returned ?? OracleDefinition.NoValue),
            parameters, body, IsStatic: true);
        var callable = CallableOf(subprogram);
        if (callable is not null)
            _members.Add((method, new OracleRoutine(callable.QualifiedName, OracleDefinition.Source,
                oracleParameters, returned ?? OracleDefinition.NoValue, callable)));
        _methods.Add(method);
        return null;
    }

    private PlSqlRoutineSymbol? EarlierDeclarationOf(PlSqlRoutineSymbol routine) {
        if (!routine.Formals.Any(static formal => formal.Variable.Initializer is not null))
            return null;
        // Every declaration of the name that a body or a forward declaration's scope holds, the specification's first.
        foreach (var other in routine.Scope.Find(routine.Name, routine.Scope, routine.VisibleFrom).OfType<PlSqlRoutineSymbol>()) {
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
        if (body.Handlers.IsEmpty)
            return statements;
        var catches = new List<CatchClause>();
        foreach (var handler in body.Handlers) {
            Node? exceptionType = null;
            List<Node>? alsoCatches = null;
            if (handler.Exceptions is [var only] && only.Folded == "OTHERS") {
                exceptionType = null;
            }
            else if (handler.Exceptions.IsEmpty) {
                // The ledger covers the names: no handler kind is invented from what was not read.
                exceptionType = new TypeReference(PlSqlUnresolved.Type.Name) { Location = LocationOf(scope.Document, handler.Range) };
                _types.Add((exceptionType, PlSqlUnresolved.Type));
            }
            else {
                var types = handler.Exceptions.Select(name => ExceptionTypeNode(name, scope)).ToArray();
                exceptionType = types[0];
                if (types.Length > 1)
                    alsoCatches = [.. types.Skip(1)];
            }
            var handlerBody = LowerStatements(handler.Statements, scope);
            var range = handler.Statements.IsEmpty
                ? handler.Range
                : new TokenRange(handler.Statements[0].Range.Start, handler.Statements[^1].Range.End);
            handlerBody = handlerBody with { Location = LocationOf(scope.Document, range) };
            _failureSites[handlerBody.Id] = new("handler", scope.Document.SpanOf(range), scope.Member);
            catches.Add(new CatchClause(exceptionType, null, handlerBody) { AlsoCatches = alsoCatches });
        }
        return new TryCatchFinally(statements, catches) { Location = LocationOf(scope.Document, body.Range) };
    }

    private Node ExceptionTypeNode(PlSqlQualifiedName name, PlSqlScope scope) {
        var folded = name.Folded;
        var reference = FindInScopes(name.Parts, scope);
        if (reference is { Symbols: [], IsHidden: false })
            reference = FindOutside(name.Parts, scope);
        PlSqlExceptionDefinition definition;
        if (reference.Symbols is [PlSqlExceptionSymbol symbol]) {
            if (name.Parts.Length == 1)
                folded = symbol.Name;
            if (!_exceptionSymbols.TryGetValue(symbol, out definition!))
                _exceptionSymbols.Add(symbol, definition = new(folded));
        }
        else if (!_exceptionNames.TryGetValue(folded, out definition!)) {
            _exceptionNames.Add(folded, definition = new(folded));
        }
        var node = new TypeReference(definition.Name) { Location = LocationOf(scope.Document, name.Range) };
        _types.Add((node, definition));
        return node;
    }

    private static SourceLocation LocationOf(PlSqlDocument document, TokenRange range) {
        var span = document.SpanOf(range);
        return new SourceLocation(span.Line, span.Column, span.EndLine, span.EndColumn);
    }

    private Node LowerRaise(PlSqlRaise raise, PlSqlScope scope) {
        var location = LocationOf(scope.Document, raise.Range);
        var thrown = raise.Exception is { } name
            ? new Constant(name.Folded) { Location = LocationOf(scope.Document, name.Range) }
            : new Constant(null);
        var node = new ThrowStatement(thrown) {
            IsRethrow = raise.Exception is null,
            Location = location,
        };
        _failureSites[node.Id] = new("raise", scope.Document.SpanOf(raise.Range), scope.Member);
        return node;
    }

    private Node LowerNullStatement(PlSqlNullStatement statement, PlSqlScope scope) {
        var node = new Block { Location = LocationOf(scope.Document, statement.Range) };
        _failureSites[node.Id] = new("null", scope.Document.SpanOf(statement.Range), scope.Member);
        return node;
    }

    private Node LowerTransactionControl(PlSqlTransactionControl control, PlSqlScope scope) {
        var action = control.Action switch {
            PlSqlTransactionAction.Commit => OracleTransactionAction.Commit,
            PlSqlTransactionAction.Rollback when control.Savepoint is not null => OracleTransactionAction.RollbackToSavepoint,
            PlSqlTransactionAction.Rollback => OracleTransactionAction.Rollback,
            PlSqlTransactionAction.Savepoint => OracleTransactionAction.Savepoint,
            _ => throw new UnreachableException(),
        };
        var location = LocationOf(scope.Document, control.Range);
        Node[] arguments = action is OracleTransactionAction.RollbackToSavepoint or OracleTransactionAction.Savepoint
            ? [new Constant(control.Savepoint!.Folded) { Location = LocationOf(scope.Document, control.Savepoint.Range) }]
            : [];
        var target = new TypeReference("PLSQL") { Location = location };
        _types.Add((target, OracleDefinition.Standard));
        var member = new Member(target, action.ToString()) { Location = location };
        var invoke = new Invoke(member, arguments) { Location = location };
        _members.Add((invoke, new OracleTransactionMember(action)));
        _failureSites[invoke.Id] = new("transaction", scope.Document.SpanOf(control.Range), scope.Member);
        return invoke;
    }

    private Block LowerStatements(ImmutableArray<PlSqlStatement> statements, PlSqlScope scope) {
        var nodes = new List<Node>();
        var labels = ImmutableArray<string>.Empty;
        foreach (var statement in statements) {
            nodes.AddRange(Following(() => LowerStatement(statement, scope, labels)));
            labels = statement is PlSqlLabel label ? labels.Add(label.Name.Folded) : [];
        }
        return new(nodes);
    }

    private Block LowerBlock(PlSqlBlock block, PlSqlScope outer, ImmutableArray<string> labels) {
        var scope = new PlSqlScope(outer.Document, block.Range, name: null, outer.Member, outer) { Labels = labels };
        Populate(scope, block.Body.Declarations);
        return new(LowerDeclarations(block.Body.Declarations, scope), LowerCode(block.Body, scope));
    }

    private Node LowerStatement(PlSqlStatement statement, PlSqlScope scope, ImmutableArray<string> labels) => statement switch {
        PlSqlAssignment assignment => LowerAssignment(assignment, scope),
        PlSqlCall call => Lower(call.Callee, scope).Node,
        PlSqlReturn { Value: null } => new Return(),
        PlSqlReturn { Value: { } value } => LowerReturn(value, scope),
        PlSqlGoto jump => new GotoStatement(jump.Label.Folded),
        PlSqlExit { Condition: { } condition } exit => new IfStatement(LowerCondition(condition, scope), Exit(exit)),
        PlSqlExit exit => Exit(exit),
        // Side by side: an ELSIF inside the ELSE before it would nest as deep as the source has branches.
        PlSqlIf choice => new Block([
            .. choice.Branches.Select(branch => new IfStatement(
                MarkPredicate(LowerCondition(branch.Condition, scope), PredicateContextKind.Branch), LowerStatements(branch.Statements, scope))),
            LowerStatements(choice.Else, scope),
        ]),
        PlSqlCaseStatement choice => LowerCaseStatement(choice, scope),
        PlSqlLoop loop => new WhileLoop(new Constant(true), LowerStatements(loop.Statements, scope), labels.LastOrDefault()),
        PlSqlWhile loop => new WhileLoop(LowerCondition(loop.Condition, scope), LowerStatements(loop.Statements, scope), labels.LastOrDefault()),
        PlSqlNumericFor loop => LowerNumericFor(loop, scope, labels),
        PlSqlCursorFor loop => LowerCursorFor(loop, scope, labels),
        PlSqlBlock block => LowerBlock(block, scope, labels),
        PlSqlExecuteImmediate execute => LowerExecute(execute, scope),
        PlSqlForAll all => LowerForAll(all, scope),
        PlSqlOpen open => LowerOpen(open.Cursor, scope).Node,
        PlSqlOpenFor open => LowerOpenFor(open, scope),
        PlSqlFetch fetch => LowerFetch(fetch, scope),
        PlSqlClose close => FindCursor(close.Cursor, scope).Node,
        PlSqlOpenDynamic open => Walk([open.Cursor, open.Text, .. open.Using.Select(static argument => argument.Value)], scope),
        PlSqlSelectInto select => LowerSelectInto(select, scope),
        PlSqlInsert insert => LowerInsert(insert, scope),
        PlSqlUpdate update => LowerUpdate(update, scope),
        PlSqlDelete delete => LowerDelete(delete, scope),
        PlSqlNullStatement empty => LowerNullStatement(empty, scope),
        PlSqlRaise raise => LowerRaise(raise, scope),
        PlSqlTransactionControl control => LowerTransactionControl(control, scope),
        // An exception is not a value, and a raise passes none.
        PlSqlLabel or PlSqlPragmaStatement or PlSqlSqlStatement or PlSqlUnreadStatement => new Block(),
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
    private Block LowerNumericFor(PlSqlNumericFor loop, PlSqlScope outer, ImmutableArray<string> labels) {
        var scope = new PlSqlScope(outer.Document, loop.Range, name: null, outer.Member, outer) { Labels = labels };
        var low = AmbiguousReverse(loop, outer) is { } start ? RefuseLow(start) : Lower(loop.Low, outer);
        var high = loop.High is null ? null : Lower(loop.High, outer);
        if (loop.Index is { } index)
            scope.Add(LoopIndex(index.Folded, scope, (loop.High ?? loop.Low).Range.End));
        else
            scope.AddUnreadLoopHead(loop.Low.Range);
        var (first, last) = (new Variable(loop.Index?.Folded ?? "index"), new Variable("last"));
        _types.AddRange([(first, Integer), (last, Integer)]);
        var begin = ToInteger(first, low);
        var nodes = new List<Node>();
        if (high is not null)
            nodes.Add(ToInteger(last, high));
        nodes.Add(new ForLoop(begin, new LessThanOrEqual(first, last), Increment: null, LowerStatements(loop.Statements, scope), labels.LastOrDefault()));
        return new(nodes);

        PlSqlOperand RefuseLow(int reverse) {
            var range = new TokenRange(reverse, loop.Low.Range.End);
            Report(outer, range, PlSqlReason.NotUnderstood("FOR bounds"));
            return Unresolved(outer, range, new Constant(null));
        }
    }

    private Assignment ToInteger(Variable target, PlSqlOperand value) {
        var assignment = new Assignment(target, value.Node);
        Convert(value, Integer, ConversionSites.Operand, assignment);
        return assignment;
    }

    /// <summary>Where <c>REVERSE -1..n</c> or <c>REVERSE (a)..n</c> starts when something named REVERSE is or may be in scope, so that it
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
        return found.IsHidden || found.Symbols.Any(static symbol => symbol is PlSqlVariableSymbol or PlSqlRoutineSymbol) ? at : null;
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
        TransferNullability(target, value);
        if (!IsRowAssignment(target.Type!, value)) {
            var assignment = new Assignment(target.Node, value.Node);
            Convert(value, target.Type!, site, assignment);
            return [assignment];
        }
        var nodes = new List<Node>();
        foreach (var (to, from) in ((PlSqlRecord)target.Type!).Fields.Zip(((PlSqlRecord)value.Type!).Fields)) {
            var part = PartOf(value, from, value.Range);
            var assignment = new Assignment(PartOf(target, to, value.Range).Node, part.Node);
            Convert(part, to.Type, site, assignment);
            nodes.Add(assignment);
        }
        return nodes;
    }

    private PlSqlOperand PartOf(PlSqlOperand record, PlSqlRecordField field, TokenRange range) => Add(new(new Member(record.Node, field.Name ?? "expression"), field.Type, record.Scope, range) {
        IsTarget = record.IsTarget, IsExplainedElsewhere = field.Type is PlSqlUnresolved, Depth = DepthOver(record),
    });
}
