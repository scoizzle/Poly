using System.Collections.Immutable;

using Poly.Grammar;

using Match = Poly.Grammar.MatchResult<Poly.Extensions.PlSql.Syntax.PlSqlToken, Poly.Extensions.PlSql.Syntax.PlSqlTokenKind>;

namespace Poly.Extensions.PlSql.Syntax;

/// <summary>Builds the syntax forms from matches of <see cref="PlSqlGrammar"/>. A row it does not know is a defect, so it throws.</summary>
internal static partial class PlSqlFold {
    public static TokenRange RangeOf(Match match) => new(match.Tokens[0].Index, match.Tokens[^1].Index + 1);

    private static UnreachableException Unknown(Match match) => new($"No fold for the row '{match.RuleName}/{match.PatternName}'.");

    private static Match? Find(Match match, string rule) {
        foreach (var child in match.Children) {
            if (child.RuleName == rule)
                return child;
        }
        return null;
    }

    private static Match Child(Match match, string rule) => Find(match, rule) ?? throw Unknown(match);

    private static T? Optional<T>(Match match, string rule, Func<Match, T> fold) where T : class =>
        Find(match, rule) is { } child ? fold(child) : null;

    /// <summary>A first item and its separated followers, each follower wrapped in a row of its own.</summary>
    private static ImmutableArray<T> List<T>(Match match, string first, string next, Func<Match, T> fold) =>
        [.. match.Children.Where(child => child.RuleName == first).Select(fold),
            .. match.Children.Where(child => child.RuleName == next).Select(child => fold(Child(child, first)))];

    private static bool HasWord(Match match, int index, string word) => index < match.Consumed && match.Tokens[index].IsWord(word);

    // Names.

    public static PlSqlName Name(PlSqlToken token) => new(new(token.Index, token.Index + 1), token.Text.ToString(), token.Folded());

    private static PlSqlName Name(Match match) => Name(match.Captures["name"][0]);

    private static PlSqlName NameIn(Match match) => Name(Find(match, "name") ?? Child(match, "any-name"));

    public static PlSqlQualifiedName QualifiedName(Match match) =>
        new(RangeOf(match), [NameIn(match), .. match.Children.Where(static child => child.RuleName == "name-part").Select(Name)]);

    // Expressions.

    private static PlSqlExpression ExpressionIn(Match match) => Expression(Child(match, "expression"));

    public static PlSqlExpression Expression(Match match) => match.RuleName switch {
        "expression" or "conjunction" or "sum" => Chain(match),
        "product" => Product(match),
        "negation" when match.PatternName == "not" => new PlSqlUnary(RangeOf(match), PlSqlUnaryOperator.Not, Expression(match.Children[0])),
        "negation" => Expression(match.Children[0]),
        "comparison" => Comparison(match),
        "signed" or "exponent-value" => Signed(match),
        "primary" => Primary(match),
        "designator" => Designator(match),
        _ => throw Unknown(match),
    };

    private static PlSqlExpression Chain(Match match) {
        var left = Expression(match.Children[0]);
        for (var i = 1; i < match.Children.Count; i++) {
            var range = new TokenRange(match.Tokens[0].Index, RangeOf(match.Children[i]).End);
            left = new PlSqlBinary(range, OperatorOf(match.Operators[i - 1].Kind), left, Expression(match.Children[i]));
        }
        return left;
    }

    private static PlSqlExpression Product(Match match) {
        var left = Expression(match.Children[0]);
        foreach (var factor in match.Children.Skip(1)) {
            left = new PlSqlBinary(new(match.Tokens[0].Index, RangeOf(factor).End), factor.PatternName switch {
                "multiply" => PlSqlBinaryOperator.Multiply,
                "divide" => PlSqlBinaryOperator.Divide,
                "modulo" => PlSqlBinaryOperator.Modulo,
                _ => throw Unknown(factor),
            }, left, Expression(factor.Children[0]));
        }
        return left;
    }

    private static PlSqlBinaryOperator OperatorOf(PlSqlTokenKind kind) => kind switch {
        PlSqlTokenKind.Or => PlSqlBinaryOperator.Or,
        PlSqlTokenKind.And => PlSqlBinaryOperator.And,
        PlSqlTokenKind.Equal => PlSqlBinaryOperator.Equal,
        PlSqlTokenKind.NotEqual => PlSqlBinaryOperator.NotEqual,
        PlSqlTokenKind.Less => PlSqlBinaryOperator.Less,
        PlSqlTokenKind.LessOrEqual => PlSqlBinaryOperator.LessOrEqual,
        PlSqlTokenKind.Greater => PlSqlBinaryOperator.Greater,
        PlSqlTokenKind.GreaterOrEqual => PlSqlBinaryOperator.GreaterOrEqual,
        PlSqlTokenKind.Plus => PlSqlBinaryOperator.Add,
        PlSqlTokenKind.Minus => PlSqlBinaryOperator.Subtract,
        PlSqlTokenKind.Concat => PlSqlBinaryOperator.Concatenate,
        _ => throw new UnreachableException($"{kind} is not a binary operator."),
    };

    private static PlSqlExpression Signed(Match match) {
        switch (match.PatternName) {
            case "plus": return new PlSqlUnary(RangeOf(match), PlSqlUnaryOperator.Plus, Expression(match.Children[0]));
            case "minus": return new PlSqlUnary(RangeOf(match), PlSqlUnaryOperator.Minus, Expression(match.Children[0]));
            case "value": return Expression(match.Children[0]);
            case "power":
                var left = Expression(match.Children[0]);
                foreach (var exponent in match.Children.Skip(1))
                    left = new PlSqlBinary(new(match.Tokens[0].Index, RangeOf(exponent).End), PlSqlBinaryOperator.Power, left, Expression(exponent.Children[0]));
                return left;
            default: throw Unknown(match);
        }
    }

    private static PlSqlExpression Comparison(Match match) {
        if (match.PatternName is "in-query" or "row-in-query" or "quantified-query" or "row-query") {
            var first = match.Children[0];
            return new PlSqlQueryComparison(RangeOf(match), first.RuleName == "sum" ? [Expression(first)] : ExpressionList(first),
                Find(match, "relation-operator") is { } relation ? OperatorOf(relation.Tokens[0].Kind) : PlSqlBinaryOperator.Equal,
                Subquery(Child(match, "subquery")), match.Tokens[first.Consumed].Kind == PlSqlTokenKind.Not);
        }
        var operand = Expression(match.Children[0]);
        if (match.PatternName == "value")
            return operand;
        var range = RangeOf(match);
        var after = match.Children[0].Consumed;
        var isNegated = match.Tokens[after].Kind == PlSqlTokenKind.Not;
        return match.PatternName switch {
            "relation" => new PlSqlBinary(range, OperatorOf(match.Tokens[after].Kind), operand, Expression(match.Children[2])),
            "is-null" => new PlSqlIsNull(range, operand, match.Tokens[after + 1].Kind == PlSqlTokenKind.Not),
            "like" => new PlSqlLike(range, operand, Expression(match.Children[1]),
                Optional(match, "escape", static escape => Expression(escape.Children[0])), isNegated),
            "between" => new PlSqlBetween(range, operand, Expression(match.Children[1]), Expression(match.Children[2]), isNegated),
            "in" => new PlSqlInList(range, operand, ExpressionList(match.Children[1]), isNegated),
            _ => throw Unknown(match),
        };
    }

    private static ImmutableArray<PlSqlExpression> ExpressionList(Match match) => List(match, "expression", "next-expression", Expression);

    private static PlSqlExpression Primary(Match match) {
        var range = RangeOf(match);
        return match.PatternName switch {
            "number" => new PlSqlNumberLiteral(range, match.Tokens[0].Text.ToString()),
            "string" => new PlSqlStringLiteral(range, PlSqlTokenizer.Decode(match.Tokens[0]), match.Tokens[0].Text[0] is 'n' or 'N'),
            "null" => new PlSqlNullLiteral(range),
            "true" => new PlSqlBooleanLiteral(range, true),
            "false" => new PlSqlBooleanLiteral(range, false),
            "date" => new PlSqlDatetimeLiteral(range, IsTimestamp: false, PlSqlTokenizer.Decode(match.Tokens[1])),
            "timestamp" => new PlSqlDatetimeLiteral(range, IsTimestamp: true, PlSqlTokenizer.Decode(match.Tokens[1])),
            "interval" => new PlSqlIntervalLiteral(range, PlSqlTokenizer.Decode(match.Tokens[1]), IntervalField(match.Children[0]),
                Optional(match, "to-interval-field", static to => IntervalField(to.Children[0]))),
            "parentheses" => ExpressionIn(match),
            "searched-case" or "simple-case" => new PlSqlCaseExpression(range, Optional(match, "expression", Expression),
                [.. match.Children.Where(static child => child.RuleName == "case-arm").Select(static arm =>
                    new PlSqlCaseArm(RangeOf(arm), Expression(arm.Children[0]), Expression(arm.Children[1])))],
                Optional(match, "case-else", ExpressionIn)),
            "cast" => new PlSqlCast(range, ExpressionIn(match), Type(Child(match, "type"))),
            "designator" => Designator(match.Children[0]),
            "outer-join" => new PlSqlOuterJoinOperand(range, Designator(match.Children[0])),
            "unread" => Unread(match.Children[0]),
            "subquery" => Subquery(match.Children[0]),
            "exists" => new PlSqlExists(range, Subquery(match.Children[0])),
            _ => throw Unknown(match),
        };
    }

    private static PlSqlIntervalField IntervalField(Match match) =>
        new(RangeOf(match), Name(match), Find(match, "expression-list") is { } list ? ExpressionList(list) : []);

    private static PlSqlExpression Designator(Match match) {
        var head = match.Tokens[0];
        var start = head.Index;
        PlSqlExpression target = match.PatternName == "remote" ? Unread(match.Children[0]) : head.Kind == PlSqlTokenKind.Bind
            ? new PlSqlBindExpression(new(start, start + 1), head.Folded())
            : new PlSqlNameExpression(new(start, start + 1), Name(head));
        foreach (var suffix in match.Children.Where(static child => child.RuleName == "suffix")) {
            var range = new TokenRange(start, RangeOf(suffix).End);
            target = suffix.PatternName switch {
                "member" => new PlSqlMemberAccess(range, target, Name(suffix)),
                "attribute" => new PlSqlAttributeAccess(range, target, Name(suffix)),
                "no-arguments" or "all-rows" => new PlSqlCallOrIndex(range, target, []),
                "arguments" or "quantified" => new PlSqlCallOrIndex(range, target, List(suffix, "argument", "next-argument", Argument)),
                _ => throw Unknown(suffix),
            };
        }
        return target;
    }

    private static PlSqlArgument Argument(Match match) => new(RangeOf(match), Optional(match, "any-name", Name), ExpressionIn(match));

    // Types.

    private static PlSqlTypeReference TypeIn(Match match) => Type(Child(match, "type"));

    public static PlSqlTypeReference Type(Match match) {
        var range = RangeOf(match);
        return match.PatternName switch {
            "named" => new PlSqlNamedType(range, QualifiedName(match.Children[0]), Optional(match, "type-constraint", Constraint)),
            "type-anchor" => new PlSqlAnchoredType(range, QualifiedName(match.Children[0]), IsRowType: false),
            "row-anchor" => new PlSqlAnchoredType(range, QualifiedName(match.Children[0]), IsRowType: true),
            "double-precision" or "long-raw" => new PlSqlTwoWordType(range, Name(match.Tokens[0]), Name(match.Tokens[1])),
            "zoned-timestamp" => new PlSqlZonedTimestampType(range,
                Optional(match, "expression-list", static list => ExpressionList(list)[0]), HasWord(match, match.Consumed - 3, "LOCAL")),
            "interval" => new PlSqlIntervalType(range, IntervalField(match.Children[0]), IntervalField(match.Children[1].Children[0])),
            _ => throw Unknown(match),
        };
    }

    private static PlSqlTypeConstraint Constraint(Match match) {
        if (match.PatternName == "range")
            return new PlSqlRangeConstraint(RangeOf(match), Expression(match.Children[0]), Expression(match.Children[1]));
        var size = Child(match, "size");
        return new PlSqlSizeConstraint(RangeOf(match), Optional(size, "expression", Expression),
            size.PatternName switch {
                "any" or "size" => PlSqlLengthUnit.Unstated,
                "bytes" => PlSqlLengthUnit.Byte,
                "characters" => PlSqlLengthUnit.Char,
                _ => throw Unknown(size),
            },
            Optional(match, "next-expression", ExpressionIn));
    }

    // Headers.

    public static PlSqlSubprogramHeader SubprogramHeader(Match match) =>
        new(RangeOf(match), match.PatternName == "function", QualifiedName(Child(match, "qualified-name")), ParametersIn(match), ReturnTypeIn(match),
            HeaderProperties(match), IsRead: true);

    public static ImmutableArray<PlSqlHeaderProperty> HeaderProperties(Match match) =>
        [.. match.Children.Where(static child => child.RuleName == "header-property").Select(static property =>
            new PlSqlHeaderProperty(RangeOf(property), Name(property.Tokens[0])))];

    private static ImmutableArray<PlSqlParameter> ParametersIn(Match match) =>
        Find(match, "parameters") is { } parameters ? List(parameters, "parameter", "next-parameter", Parameter) : [];

    private static PlSqlTypeReference? ReturnTypeIn(Match match) => Optional(match, "return-type", TypeIn);

    private static PlSqlParameter Parameter(Match match) =>
        new(RangeOf(match), NameIn(match),
            match.PatternName switch {
                "in" => PlSqlParameterMode.In,
                "out" => PlSqlParameterMode.Out,
                "in-out" => PlSqlParameterMode.InOut,
                _ => throw Unknown(match),
            },
            HasWord(match, match.PatternName switch { "out" => 2, "in-out" => 3, _ => match.Consumed }, "NOCOPY"),
            TypeIn(match), InitializerIn(match));

    private static PlSqlExpression? InitializerIn(Match match) => Optional(match, "initializer", ExpressionIn);

    public static PlSqlCursor Cursor(TokenRange range, Match head, PlSqlRowSource? query) =>
        new(range, NameIn(head), ParametersIn(head), ReturnTypeIn(head), query);

    // Declarations.

    public static PlSqlDeclaration Declaration(Match match) {
        var range = RangeOf(match);
        var isNotNull = Find(match, "not-null") is not null;
        return match.PatternName switch {
            "variable" or "constant" => new PlSqlVariable(range, NameIn(match), match.PatternName == "constant", TypeIn(match), isNotNull, InitializerIn(match)),
            "exception" => new PlSqlException(range, NameIn(match)),
            "subtype" => new PlSqlSubtype(range, NameIn(match), TypeIn(match), isNotNull),
            "record" => new PlSqlRecordType(range, NameIn(match), List(match, "field", "next-field", static field =>
                new PlSqlField(RangeOf(field), NameIn(field), TypeIn(field), Find(field, "not-null") is not null, InitializerIn(field)))),
            "table" => new PlSqlCollectionType(range, NameIn(match), TypeIn(match), isNotNull, Optional(match, "index-by", TypeIn), Limit: null),
            "varray" => new PlSqlCollectionType(range, NameIn(match), TypeIn(match), isNotNull, IndexType: null, ExpressionIn(match)),
            "ref-cursor" => new PlSqlRefCursorType(range, NameIn(match), ReturnTypeIn(match)),
            "pragma" or "known-pragma" => Pragma(match.Children[0]) with { Range = range },
            _ => throw Unknown(match),
        };
    }

    private static PlSqlPragma Pragma(Match match) => new(RangeOf(match), Name(match.Children[0]));

    // Statements.

    public static PlSqlStatement Statement(Match match) {
        var range = RangeOf(match);
        return match.PatternName switch {
            "assignment" => new PlSqlAssignment(range, Expression(match.Children[0]), Expression(match.Children[1])),
            "call" => new PlSqlCall(range, Expression(match.Children[0])),
            "null" => new PlSqlNullStatement(range),
            "return" => new PlSqlReturn(range, Optional(match, "expression", Expression)),
            "raise" => new PlSqlRaise(range, Optional(match, "qualified-name", QualifiedName)),
            "exit" or "continue" => new PlSqlExit(range, match.PatternName == "continue", Optional(match, "name", Name), Optional(match, "when", ExpressionIn)),
            "goto" => new PlSqlGoto(range, NameIn(match)),
            "label" => new PlSqlLabel(range, NameIn(match)),
            "commit" => new PlSqlTransactionControl(range, PlSqlTransactionAction.Commit, Savepoint: null),
            "rollback" => new PlSqlTransactionControl(range, PlSqlTransactionAction.Rollback, Optional(match, "to-savepoint", NameIn)),
            "savepoint" => new PlSqlTransactionControl(range, PlSqlTransactionAction.Savepoint, NameIn(match)),
            "pragma" => new PlSqlPragmaStatement(range, Pragma(match.Children[0])),
            _ => throw Unknown(match),
        };
    }

    public static (PlSqlExpression Low, PlSqlExpression High) Bounds(Match match) => (Expression(match.Children[0]), Expression(match.Children[1]));

    public static ImmutableArray<PlSqlQualifiedName> ExceptionNames(Match match) => List(match, "qualified-name", "or-exception-name", QualifiedName);

    public static PlSqlExecuteImmediate ExecuteImmediate(Match match) =>
        new(RangeOf(match), ExpressionIn(match), Optional(match, "into", Into), UsingIn(match),
            Optional(match, "returning-into", static returning => Into(returning.Children[0])));

    public static PlSqlOpenDynamic OpenDynamic(Match match) =>
        new(RangeOf(match), Expression(Child(match, "designator")), ExpressionIn(match), UsingIn(match));

    private static PlSqlIntoClause Into(Match match) =>
        new(RangeOf(match), match.PatternName == "bulk", List(match, "designator", "next-designator", Expression));

    private static ImmutableArray<PlSqlUsingArgument> UsingIn(Match match) =>
        Find(match, "using") is { } list ? List(list, "using-argument", "next-using-argument", static argument =>
            new PlSqlUsingArgument(RangeOf(argument), argument.PatternName switch {
                "in" => PlSqlParameterMode.In,
                "out" => PlSqlParameterMode.Out,
                "in-out" => PlSqlParameterMode.InOut,
                _ => throw Unknown(argument),
            }, ExpressionIn(argument))) : [];
}
