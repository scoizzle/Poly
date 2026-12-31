using System.Collections.Immutable;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql.Syntax;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>Values and operators.</summary>
internal sealed partial class PlSqlLowering {
    private PlSqlOperand Unresolved(PlSqlScope scope, TokenRange range, Node node, params ReadOnlySpan<PlSqlOperand> parts) =>
        Add(new(node, PlSqlUnresolved.Type, scope, range) { IsExplainedElsewhere = IsExplainedBy(parts), Depth = DepthOver(parts) });

    private PlSqlOperand Lower(PlSqlExpression expression, PlSqlScope scope) {
        _visited.Add(expression);
        return expression switch {
            PlSqlNameExpression or PlSqlBindExpression or PlSqlMemberAccess or PlSqlAttributeAccess or PlSqlCallOrIndex => LowerDesignator(expression, scope),
            PlSqlNumberLiteral number => LowerNumber(number.Text, isNegative: false, scope, number.Range),
            PlSqlStringLiteral text => text.Value.Length == 0
                // An empty string is NULL.
                ? Add(new(new Constant(null), null, scope, text.Range) { IsNull = true })
                : Add(new(new Constant(text.Value), PlSqlLiterals.TypeOf(text.Value, text.IsNational, _session), scope, text.Range) { Literal = text.Value, IsNeverNull = true }),
            PlSqlBooleanLiteral boolean => Add(new(new Constant(boolean.Value), Boolean, scope, boolean.Range) { IsNeverNull = true }),
            PlSqlNullLiteral => Add(new(new Constant(null), null, scope, expression.Range) { IsNull = true }),
            PlSqlDatetimeLiteral datetime => Add(new(new Constant(datetime.Value), PlSqlLiterals.TypeOf(datetime), scope, datetime.Range) { IsNeverNull = true }),
            PlSqlIntervalLiteral interval => LowerInterval(interval, scope),
            PlSqlUnary unary => LowerUnary(unary, scope),
            PlSqlBinary binary => LowerBinary(binary, scope),
            PlSqlIsNull isNull => LowerIsNull(isNull, scope),
            PlSqlLike like => Negated(CallPredefined("LIKE", like.Escape is null
                ? [Lower(like.Operand, scope), Lower(like.Pattern, scope)]
                : [Lower(like.Operand, scope), Lower(like.Pattern, scope), Lower(like.Escape, scope)], scope, like.Range, ConversionSites.Operand), like.IsNegated),
            PlSqlBetween between => LowerBetween(between, scope),
            PlSqlInList list => LowerInList(list, scope),
            PlSqlCaseExpression choice => LowerCase(choice, scope),
            PlSqlCast cast => LowerCast(cast, scope),
            PlSqlSubquery subquery => LowerSubquery(subquery, scope),
            PlSqlExists exists => LowerExists(exists, scope),
            PlSqlQueryComparison comparison => LowerQueryComparison(comparison, scope),
            PlSqlOuterJoinOperand outer => LowerOuterJoinOperand(outer, scope),
            // The column's own default is of the column's type.
            PlSqlDefaultValue => Add(new(new Constant(null), null, scope, expression.Range) { IsNull = true }),
            PlSqlUnreadExpression => Unresolved(scope, expression.Range, new Constant(null)),
        };
    }

    private PlSqlOperand LowerOuterJoinOperand(PlSqlOuterJoinOperand outer, PlSqlScope scope) {
        var saved = _inOuterJoinOperand;
        _inOuterJoinOperand = true;
        try {
            return Lower(outer.Operand, scope);
        }
        finally {
            _inOuterJoinOperand = saved;
        }
    }

    private PlSqlOperand LowerNumber(string text, bool isNegative, PlSqlScope scope, TokenRange range) {
        OracleType? binary = text[^1] switch {
            'f' or 'F' => OracleNumerics.OfRank(OracleNumerics.BinaryFloat),
            'd' or 'D' => OracleNumerics.OfRank(OracleNumerics.BinaryDouble),
            _ => null,
        };
        var value = binary is null ? PlSqlLiterals.NumberOf(text) : null;
        value = isNegative ? -value : value;
        return Add(new(new Constant(value?.ToDecimal() ?? (object)(isNegative ? "-" + text : text)), binary ?? (_sql is null ? PlSqlLiterals.TypeOf(value) : Number), scope, range) {
            Literal = value, IsNeverNull = true,
        });
    }

    private PlSqlOperand LowerInterval(PlSqlIntervalLiteral interval, PlSqlScope scope) {
        MarkVisited(interval);
        var precisions = new List<int>();
        foreach (var field in interval.To is { } to ? new[] { interval.From, to } : [interval.From]) {
            foreach (var stated in field.Precisions) {
                if (Predefined(scope).Precision(stated, 0) is not { } precision) {
                    Report(scope, field.Range, PlSqlReason.Unresolved("type constraint"));
                    return Unresolved(scope, interval.Range, new Constant(interval.Value));
                }
                precisions.Add(precision);
            }
        }
        var leading = interval.From.Precisions.IsEmpty ? 2 : precisions[0];
        var fraction = precisions.Count > (interval.From.Precisions.IsEmpty ? 0 : 1) ? precisions[^1] : 6;
        return Add(new(new Constant(interval.Value), PlSqlLiterals.IntervalType(interval.From.Name.Folded, leading, fraction), scope, interval.Range) { IsNeverNull = true });
    }

    private PlSqlOperand LowerUnary(PlSqlUnary unary, PlSqlScope scope) {
        if (unary is { Operator: PlSqlUnaryOperator.Minus, Operand: PlSqlNumberLiteral number }) {
            _visited.Add(number);
            return LowerNumber(number.Text, isNegative: true, scope, unary.Range);
        }
        var operand = Lower(unary.Operand, scope);
        if (unary.Operator is PlSqlUnaryOperator.Not) {
            CheckCondition(operand);
            var negated = Add(new(new Not(operand.Node), Boolean, scope, unary.Range) { IsNeverNull = operand.IsNeverNull, Depth = DepthOver(operand) });
            MarkFailureSite(negated.Node, unary.Range, scope, "not");
            return negated;
        }
        var isMinus = unary.Operator is PlSqlUnaryOperator.Minus;
        if (operand.IsNull)
            return Add(new(new UnaryMinus(operand.Node), null, scope, unary.Range) { IsNull = true, Depth = DepthOver(operand) });
        var kind = isMinus ? OperatorKind.UnaryMinus : OperatorKind.UnaryPlus;
        var found = OperandType(operand) is { } type ? Stated(OracleOperators.Find(kind, type, null), scope, unary.Range, "operator") : null;
        // The pass reads UnaryMinus as an operator and has no unary plus, so that one is a routine.
        Node node = isMinus ? new UnaryMinus(operand.Node) : Predefined("+", operand.Node);
        if (found is null)
            return Unresolved(scope, unary.Range, node, operand);
        IReadOnlyList<OracleParameter> parameters = [.. found.Parameters.Cast<OracleParameter>()];
        if (!isMinus)
            _members.Add((node, new OracleRoutine("+", OracleDefinition.Standard, parameters, found.ResultTypeDefinition)));
        Convert(operand, parameters[0].ParameterTypeDefinition, OperandSite(operand), operand.Node);
        return Add(new(node, found.ResultTypeDefinition, scope, unary.Range) { IsNeverNull = operand.IsNeverNull, Depth = DepthOver(operand) });
    }

    /// <summary>A chain such as <c>a || b || c</c> is nested to the left without a limit.</summary>
    private PlSqlOperand LowerBinary(PlSqlBinary binary, PlSqlScope scope) {
        var chain = new Stack<PlSqlBinary>();
        PlSqlExpression first = binary;
        while (first is PlSqlBinary next) {
            _visited.Add(next);
            chain.Push(next);
            first = next.Left;
        }
        var left = Lower(first, scope);
        while (chain.TryPop(out var link))
            left = Combine(link.Operator, left, Lower(link.Right, scope), scope, link.Range);
        return left;
    }

    private PlSqlOperand Combine(PlSqlBinaryOperator binary, PlSqlOperand left, PlSqlOperand right, PlSqlScope scope, TokenRange range) => binary switch {
        PlSqlBinaryOperator.Or => Junction(new Or(left.Node, right.Node), left, right, scope, range),
        PlSqlBinaryOperator.And => Junction(new And(left.Node, right.Node), left, right, scope, range),
        PlSqlBinaryOperator.Equal => Compare(OperatorKind.Equal, left, right, scope, range),
        PlSqlBinaryOperator.NotEqual => Compare(OperatorKind.NotEqual, left, right, scope, range),
        PlSqlBinaryOperator.Less => Compare(OperatorKind.LessThan, left, right, scope, range),
        PlSqlBinaryOperator.LessOrEqual => Compare(OperatorKind.LessThanOrEqual, left, right, scope, range),
        PlSqlBinaryOperator.Greater => Compare(OperatorKind.GreaterThan, left, right, scope, range),
        PlSqlBinaryOperator.GreaterOrEqual => Compare(OperatorKind.GreaterThanOrEqual, left, right, scope, range),
        PlSqlBinaryOperator.Add => Calculate(OperatorKind.Add, new Add(left.Node, right.Node), left, right, scope, range),
        PlSqlBinaryOperator.Subtract => Calculate(OperatorKind.Subtract, new Subtract(left.Node, right.Node), left, right, scope, range),
        PlSqlBinaryOperator.Multiply => Calculate(OperatorKind.Multiply, new Multiply(left.Node, right.Node), left, right, scope, range),
        PlSqlBinaryOperator.Divide => Calculate(OperatorKind.Divide, new Divide(left.Node, right.Node), left, right, scope, range),
        PlSqlBinaryOperator.Modulo => Remainder(left, right, scope, range),
        PlSqlBinaryOperator.Concatenate => CallPredefined(OracleRoutineRules.Concatenation, [left, right], scope, range, ConversionSites.Operand),
        PlSqlBinaryOperator.Power => CallPredefined(OracleRoutineRules.Exponentiation, [left, right], scope, range, ConversionSites.Operand),
    };

    /// <summary>Oracle compiles <c>a MOD b</c> as the function MOD, though the 19c reference lists no such operator. So nothing says whether
    /// a declaration of that name changes it, and then it is not decided.</summary>
    private PlSqlOperand Remainder(PlSqlOperand left, PlSqlOperand right, PlSqlScope scope, TokenRange range) {
        if (FindInScopes([new(range, "MOD", "MOD")], scope) is { Symbols: [], IsHidden: false })
            return CallPredefined("MOD", [left, right], scope, range, ConversionSites.Operand);
        Report(scope, range, PlSqlReason.OverloadUndecided);
        return Unresolved(scope, range, new Modulo(left.Node, right.Node), left, right);
    }

    private PlSqlOperand Junction(Node node, PlSqlOperand left, PlSqlOperand right, PlSqlScope scope, TokenRange range) {
        CheckCondition(left);
        CheckCondition(right);
        return Add(new(node, Boolean, scope, range) { IsNeverNull = left.IsNeverNull && right.IsNeverNull, Depth = DepthOver(left, right) });
    }

    private PlSqlOperand Negated(PlSqlOperand operand, bool isNegated) {
        if (!isNegated)
            return operand;
        var negated = Add(new(new Not(operand.Node), operand.Type, operand.Scope, operand.Range) {
            IsNeverNull = operand.IsNeverNull, IsExplainedElsewhere = operand.IsExplainedElsewhere, Depth = DepthOver(operand),
        });
        MarkFailureSite(negated.Node, operand.Range, operand.Scope, "not");
        return negated;
    }

    private PlSqlOperand Compare(OperatorKind kind, PlSqlOperand left, PlSqlOperand right, PlSqlScope scope, TokenRange range) {
        Node node = kind switch {
            OperatorKind.Equal => new Equal(left.Node, right.Node),
            OperatorKind.NotEqual => new NotEqual(left.Node, right.Node),
            OperatorKind.LessThan => new LessThan(left.Node, right.Node),
            OperatorKind.LessThanOrEqual => new LessThanOrEqual(left.Node, right.Node),
            OperatorKind.GreaterThan => new GreaterThan(left.Node, right.Node),
            OperatorKind.GreaterThanOrEqual => new GreaterThanOrEqual(left.Node, right.Node),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };
        // Whatever its operands are, a comparison is a condition.
        var result = Add(new(node, Boolean, scope, range) { IsNeverNull = left.IsNeverNull && right.IsNeverNull, Depth = DepthOver(left, right) });
        MarkFailureSite(result.Node, range, scope, "comparison");
        if (left.Type is PlSqlCollection first && ReferenceEquals(first, right.Type) && kind is OperatorKind.Equal or OperatorKind.NotEqual)
            return result;
        ConvertOperands(kind, left, right, scope, range);
        return result;
    }

    private PlSqlOperand Calculate(OperatorKind kind, Node node, PlSqlOperand left, PlSqlOperand right, PlSqlScope scope, TokenRange range) {
        if (left.IsNull && right.IsNull)
            return Add(new(node, null, scope, range) { IsNull = true, Depth = DepthOver(left, right) });
        return ConvertOperands(kind, left, right, scope, range) is { } found
            ? Add(new(node, found.ResultTypeDefinition, scope, range) { IsNeverNull = left.IsNeverNull && right.IsNeverNull, Depth = DepthOver(left, right) })
            : Unresolved(scope, range, node, left, right);
    }

    /// <summary>The operator for the operands, each of which becomes what it converts to; null when there is none, which is
    /// in the ledger.</summary>
    private ITypeOperator? ConvertOperands(OperatorKind kind, PlSqlOperand left, PlSqlOperand right, PlSqlScope scope, TokenRange range) {
        if (left.IsNull && right.IsNull)
            return null;
        SettleLiterals(kind, left, right);
        var (first, second) = (OperandType(left), OperandType(right));
        if (left.IsNull && !left.IsShared)
            left.Type = first = Beside(second);
        if (right.IsNull && !right.IsShared)
            right.Type = second = Beside(first);
        // A shared NULL takes no type: it stands beside several operands.
        if ((first is null && !left.IsNull) || (second is null && !right.IsNull)
            || (first ?? Beside(second)) is not { } one || (second ?? Beside(first)) is not { } other)
            return null;
        if (Stated(OracleOperators.Find(kind, one, other), scope, range, kind is OperatorKind.Add or OperatorKind.Subtract or OperatorKind.Multiply or OperatorKind.Divide
            ? "operator" : "comparison") is not { } found)
            return null;
        OracleParameter[] parameters = [.. found.Parameters.Cast<OracleParameter>()];
        Convert(left, parameters[0].ParameterTypeDefinition, OperandSite(left), left.Node);
        Convert(right, parameters[1].ParameterTypeDefinition, OperandSite(right), right.Node);
        return found;

        // NULL is of the other operand's type, but added to a date it is a number.
        OracleType? Beside(OracleType? type) => type is null || kind is not (OperatorKind.Add or OperatorKind.Subtract or OperatorKind.Multiply or OperatorKind.Divide)
            || (OracleContested.IsInterval(type) && kind is OperatorKind.Add or OperatorKind.Subtract)
            || (OracleNumerics.RankOf(type) is OracleNumerics.Integer && kind is not OperatorKind.Divide) ? type?.OrNull : Number;
    }

    /// <summary>A whole number is a PLS_INTEGER beside one, and a NUMBER anywhere else. Division has no integers, and neither has SQL.</summary>
    private void SettleLiterals(OperatorKind kind, PlSqlOperand left, PlSqlOperand right) {
        var isWhole = kind is not OperatorKind.Divide && IsWhole(left) && IsWhole(right);
        foreach (var operand in new[] { left, right }) {
            if (operand is { Literal: PlSqlNumber, IsShared: false })
                operand.Type = isWhole ? Integer : Number;
        }
    }

    private bool IsWhole(PlSqlOperand operand) => operand.Literal is PlSqlNumber value ? _sql is null && value.IsInteger
        : operand.Type is OracleType type && OracleNumerics.RankOf(type) is OracleNumerics.Integer;

    /// <summary>An operand's scalar type; null when it has none, with an entry when it is not a scalar.</summary>
    private OracleType? OperandType(PlSqlOperand operand) {
        if (operand.Type is OracleType type)
            return type;
        if (operand is { IsNull: false, IsUnresolved: false })
            Report(operand.Scope, operand.Range, PlSqlReason.NoConversion("operand that is not a scalar"));
        return null;
    }

    /// <summary>What Oracle documents, or null: with an entry, unless an operand without a type already has one.</summary>
    private T? Stated<T>(OracleRuling<T> ruling, PlSqlScope scope, TokenRange range, string construct) where T : class {
        return ruling switch {
            OracleStated<T> stated => stated.Value,
            OracleUnstated<T> => Refused(PlSqlReason.NoConversion(construct)),
            OracleDisputed<T> => Refused(PlSqlReason.ContestedConversion(construct)),
            OracleUndecided<T> => null,
        };

        T? Refused(PlSqlReason reason) {
            Report(scope, range, reason);
            return null;
        }
    }

    private PlSqlOperand LowerIsNull(PlSqlIsNull isNull, PlSqlScope scope) {
        var operand = Lower(isNull.Operand, scope);
        return Negated(Add(new(Predefined("IS NULL", operand.Node), Boolean, scope, isNull.Range) { IsNeverNull = true, Depth = DepthOver(operand) }), isNull.IsNegated);
    }

    private PlSqlOperand LowerBetween(PlSqlBetween between, PlSqlScope scope) {
        var (operand, low, high) = (Lower(between.Operand, scope), Lower(between.Low, scope), Lower(between.High, scope));
        Share(operand, [low, high]);
        var above = Compare(OperatorKind.GreaterThanOrEqual, operand, low, scope, between.Range);
        var below = Compare(OperatorKind.LessThanOrEqual, operand, high, scope, between.Range);
        return Negated(Junction(new And(above.Node, below.Node), above, below, scope, between.Range), between.IsNegated);
    }

    private PlSqlOperand LowerInList(PlSqlInList list, PlSqlScope scope) {
        var operand = Lower(list.Operand, scope);
        PlSqlOperand[] items = [.. list.Items.Select(item => Lower(item, scope))];
        Share(operand, items);
        PlSqlOperand[] level = [.. items.Select(item => Compare(OperatorKind.Equal, operand, item, scope, item.Range))];
        // Pairs of pairs, so that a list of thousands is a dozen levels deep.
        while (level.Length > 1)
            level = [.. level.Chunk(2).Select(pair => pair is [var left, var right] ? Junction(new Or(left.Node, right.Node), left, right, scope, list.Range) : pair[0])];
        var membershipNode = new MembershipTestNode(
            [operand.Node], [.. items.Select(static item => item.Node)], level[0].Node, isSubquery: false) {
            Location = LocationOf(scope.Document, list.Range),
        };
        MarkFailureSite(membershipNode, list.Range, scope, "membership");
        return Negated(Add(new(membershipNode, Boolean, scope, list.Range) {
            IsNeverNull = level[0].IsNeverNull, Depth = level[0].Depth,
        }), list.IsNegated);
    }

    /// <summary>One node that several values are compared with. Its type is decided here, not by each of them.</summary>
    private void Share(PlSqlOperand operand, IReadOnlyList<PlSqlOperand> others) {
        if (operand.Literal is PlSqlNumber)
            operand.Type = IsWhole(operand) && others.All(IsWhole) ? Integer : Number;
        operand.IsShared = true;
    }

    private PlSqlOperand LowerCase(PlSqlCaseExpression choice, PlSqlScope scope) {
        var selector = choice.Selector is null ? null : Lower(choice.Selector, scope);
        var conditions = new List<PlSqlOperand>();
        var values = new List<PlSqlOperand>();
        PlSqlOperand[] whens = [.. choice.Arms.Select(arm => Lower(arm.When, scope))];
        if (selector is not null)
            Share(selector, whens);
        foreach (var (arm, when) in choice.Arms.Zip(whens)) {
            conditions.Add(ConditionOf(selector, when, scope));
            values.Add(Lower(arm.Then, scope));
        }
        var otherwise = choice.Else is null ? null : Lower(choice.Else, scope);
        if (otherwise is not null)
            values.Add(otherwise);

        // A CASE among the results gives its own results, so that a literal in it is still judged by its value.
        PlSqlOperand[] leaves = [.. values.SelectMany(static value => value.Results.IsEmpty ? [value] : value.Results.AsEnumerable())];
        var type = ResultType(leaves, scope, choice.Range);
        var isNull = values.TrueForAll(static value => value.IsNull);
        var isNeverNull = otherwise is not null && values.TrueForAll(static value => value.IsNeverNull);
        if (type is OracleType)
            values.ForEach(value => Convert(value, type, ConversionSites.Operand, value.Node));

        var joins = new List<PlSqlOperand>();
        foreach (var value in values)
            joins.AddRange(value.Results.IsEmpty ? Array.Empty<PlSqlOperand>() : [value, .. value.Joins]);
        var result = otherwise ?? new PlSqlOperand(new Constant(null), null, scope, choice.Range) { IsNull = true };
        for (var i = choice.Arms.Length - 1; i >= 0; i--) {
            var node = new Conditional(conditions[i].Node, values[i].Node, result.Node);
            result = Add(new(node, type, scope, choice.Range) {
                IsNull = isNull, IsNeverNull = isNeverNull, IsExplainedElsewhere = type is PlSqlUnresolved && IsExplainedBy([.. leaves]),
                Depth = DepthOver(conditions[i], values[i], result), Results = [.. leaves], Joins = [.. joins],
            });
            joins.AddRange([result, .. result.Joins.Except(joins)]);
        }
        return result;
    }

    private PlSqlOperand ConditionOf(PlSqlOperand? selector, PlSqlOperand when, PlSqlScope scope) {
        if (selector is not null)
            return Compare(OperatorKind.Equal, selector, when, scope, when.Range);
        CheckCondition(when);
        return when;
    }

    /// <summary>The type of a CASE; null when every result is NULL.</summary>
    private ITypeDefinition? ResultType(PlSqlOperand[] results, PlSqlScope scope, TokenRange range) {
        var typed = results.Where(static result => !result.IsNull).ToList();
        if (typed.Count == 0)
            return null;
        if (typed.Exists(static result => result.IsUnresolved))
            return PlSqlUnresolved.Type;
        if (typed.TrueForAll(result => OracleTypeSystem.Shared.IsSame(result.Type!, typed[0].Type!)))
            return typed[0].Type is not OracleType same ? typed[0].Type : typed.Exists(static result => result.Literal is not null) ? Merge() : same.OrNull;
        return typed.TrueForAll(static result => result.Type is OracleType) ? Merge() : NoType();

        ITypeDefinition Merge() => Stated(OracleRoutineRules.CaseResult([.. results.Select(ArgumentOf)]), scope, range, "CASE results") is { } found
            ? SessionSpelling(found) : PlSqlUnresolved.Type;

        ITypeDefinition NoType() {
            Report(scope, range, PlSqlReason.NoConversion("CASE results"));
            return PlSqlUnresolved.Type;
        }
    }

    private static OracleArgument ArgumentOf(PlSqlOperand operand) => operand switch {
        { IsNull: true } => OracleArgument.Null,
        { Type: OracleType type } => OracleArgument.Of(type, operand.Literal is PlSqlNumber number ? number.ToDecimal() : operand.Literal),
        _ => OracleArgument.Unresolved,
    };

    private PlSqlOperand LowerCast(PlSqlCast cast, PlSqlScope scope) {
        var operand = Lower(cast.Operand, scope);
        var target = Resolve(cast.Type, scope);
        if (operand.Literal is PlSqlNumber)
            operand.Type = IsWhole(operand) && target is OracleType integer && OracleNumerics.IntegerRange(integer) is not null ? Integer : Number;
        var node = new TypeCast(operand.Node, TypeNode(target));
        // The cast is written, so a literal is not judged by its value: it stays what it is until it converts.
        _sites[(node.Id, false)] = new(ConversionSites.Cast, scope.Document.SpanOf(operand.Range), scope.Member);
        return target is PlSqlUnresolved
            ? Unresolved(scope, cast.Range, node, operand)
            : Add(new(node, target, scope, cast.Range) { IsNeverNull = HoldsText(operand), Depth = DepthOver(operand) });
    }

    /// <summary>Never NULL, and not a LOB that can be empty, which is NULL when it becomes a text.</summary>
    private static bool HoldsText(PlSqlOperand operand) =>
        operand.IsNeverNull && operand.Type is not OracleSimpleType { Kind: OracleSimpleKind.Clob or OracleSimpleKind.NClob };

    // Where a value meets a type.

    private void CheckCondition(PlSqlOperand operand) {
        if (!operand.IsShared)
            Adapt(operand, Boolean);
        if (operand is { IsNull: false, Type: not null and not PlSqlUnresolved })
            _sites[(operand.Node.Id, true)] = new(PlSqlConversionAnalyzer.ConditionSite, operand.Scope.Document.SpanOf(operand.Range), operand.Scope.Member);
    }

    /// <summary>A value becomes a value of <paramref name="target"/>. <paramref name="at"/> is the node the shared pass
    /// records the conversion on.</summary>
    private void Convert(PlSqlOperand operand, ITypeDefinition target, string site, Node at) {
        SetSite(at, operand, site);
        if (!operand.IsShared)
            Adapt(operand, target);
    }

    /// <summary>
    /// A literal has the type its target gives it when its value fits, which is no conversion, and its own type otherwise.
    /// An expression that is never NULL says so where the target refuses NULL.
    /// </summary>
    private void Adapt(PlSqlOperand operand, ITypeDefinition target) {
        if (operand.IsNull || target is not OracleType to)
            return;
        if (!operand.Results.IsEmpty)
            AdaptResults(operand, to);
        else if (operand.Literal is PlSqlNumber value)
            operand.Type = OracleNumerics.Is(to) ? OfLiteral(PlSqlLiterals.TypeFor(value, to)) : Number;
        else if (operand.Literal is string && !OracleTypeSystem.Shared.IsAssignableWithoutConversion(to, operand.Type!) && Fits(operand, to))
            operand.Type = OfLiteral(to);
        if (operand is { IsNeverNull: true, Type: OracleType { NotNull: false } unsure } && to.NotNull
            && OracleTypeSystem.Shared.ConversionChangesWithNotNull(unsure, to))
            Retype(operand, unsure with { NotNull = true });

        // A subquery that selects a literal gives NULL when it has no row.
        OracleType OfLiteral(OracleType type) => operand.IsNeverNull ? type : type.OrNull;
    }

    private static void Retype(PlSqlOperand operand, OracleType type) {
        operand.Type = type;
        foreach (var join in operand.Joins)
            join.Type = type;
    }

    private void AdaptResults(PlSqlOperand operand, OracleType to) {
        if (operand.Type is not OracleType from || OracleTypeSystem.Shared.IsAssignableWithoutConversion(to, from) || (to.NotNull && !operand.IsNeverNull)
            || !operand.Results.All(result => result.IsNull || Fits(result, to)))
            return;
        foreach (var result in operand.Results.Where(static result => !result.IsNull))
            result.Type = to;
        Retype(operand, to);
    }

    /// <summary>Whether it is a literal whose value the type holds.</summary>
    private bool Fits(PlSqlOperand operand, OracleType type) => operand.Literal switch {
        PlSqlNumber value => OracleNumerics.Is(type) && PlSqlLiterals.Fits(value, type),
        string value => type is OracleCharacterType text && operand.Type is OracleCharacterType own && text.IsNational == own.IsNational
            && PlSqlLiterals.Fits(value, text, _session),
        _ => false,
    };
}
