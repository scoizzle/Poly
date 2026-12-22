using System.Collections.Frozen;
using System.Collections.Immutable;

using Poly.Extensions.PlSql.Binding;
using Poly.Extensions.PlSql.Syntax;
using Poly.Grammar;

namespace Poly.Extensions.PlSql.Schema;

/// <summary>The type of a table's column, read by the grammar's own type rule from DDL and from a DATA_TYPE alike.</summary>
internal static class SchemaColumnTypes {
    /// <summary>More than any column type needs. The matcher recurses, and sees no more than this.</summary>
    private const int MaxTokens = 16;

    /// <summary>The names SQL predefines. The other names PL/SQL knows are no column types, so in SQL each is a user's type.</summary>
    private static readonly FrozenSet<string> Names = new[] {
        "VARCHAR2", "VARCHAR", "CHAR", "CHARACTER", "NVARCHAR2", "NCHAR", "CLOB", "NCLOB", "BLOB", "LONG", "RAW", "ROWID", "UROWID",
        "NUMBER", "DECIMAL", "DEC", "NUMERIC", "INTEGER", "INT", "SMALLINT", "FLOAT", "REAL", "BINARY_FLOAT", "BINARY_DOUBLE", "DATE", "TIMESTAMP",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>The longest type that starts at a token, or null when none does.</summary>
    public static PlSqlTypeReference? Read(ImmutableArray<PlSqlToken> tokens, int start, int end) {
        var window = new PlSqlTokenWindow(tokens);
        window.Set(start, Math.Min(end, start + MaxTokens));
        return new Matcher<PlSqlToken, PlSqlTokenKind>(PlSqlGrammar.Rules, window).TryMatch("type") is { } match ? PlSqlFold.Type(match) : null;
    }

    /// <summary>The type of a whole text, or null when it is none.</summary>
    public static PlSqlTypeReference? Read(string text) {
        var tokens = PlSqlTokenizer.Tokenize(new SourceText(text));
        return Read(tokens, 0, tokens.Length - 1) is { } reference && reference.Range.End == tokens.Length - 1 ? reference : null;
    }

    /// <summary>What the reference is for a column; null for a type Poly does not model and for one Oracle refuses there.</summary>
    /// <param name="unstated">What a length without a unit counts.</param>
    public static OracleType? Resolve(PlSqlTypeReference reference, OracleLengthSemantics session, OracleLengthSemantics unstated) {
        var types = new PlSqlPredefinedTypes(session, IntegerOf, unstated);
        return reference switch {
            PlSqlNamedType { Name.Parts: [{ Folded: var word }] } named when Names.Contains(word) && PlSqlPredefinedTypes.Named(word) is { } type =>
                named.Constraint is { } constraint ? types.Constrained(type, word, constraint)
                    : PlSqlPredefinedTypes.WithoutConstraint(type, word) switch {
                        OracleCharacterType { Length: null } or OracleRawType { Length: null } => null,
                        var whole => whole as OracleType,
                    },
            PlSqlNamedType => null,
            PlSqlTwoWordType { First.Folded: "DOUBLE" } => OracleNumerics.Number,
            PlSqlTwoWordType => null,
            PlSqlZonedTimestampType zoned => types.Of(zoned),
            PlSqlIntervalType interval => types.Of(interval),
            PlSqlAnchoredType => null,
        };
    }

    private static long? IntegerOf(PlSqlExpression expression) => expression switch {
        PlSqlNumberLiteral literal => PlSqlLiterals.NumberOf(literal.Text) is { } value && PlSqlLiterals.IsInteger(value) ? (long)value : null,
        PlSqlUnary { Operator: PlSqlUnaryOperator.Minus, Operand: PlSqlNumberLiteral literal } => -IntegerOf(literal),
        _ => null,
    };
}
