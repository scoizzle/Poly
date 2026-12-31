namespace Poly.Extensions.Dsl;

/// <summary>
/// Token kinds for the product Poly DSL scanner (<see cref="DslTokenReader"/>).
/// </summary>
public enum DslTokenKind {
    EndOfFile,
    Identifier,
    Number,
    StringLiteral,
    Colon,
    Comma,
    Dot,
    LParen,
    RParen,
    LBrace,
    RBrace,
    LBracket,
    RBracket,
    Arrow,          // ->
    Gt,             // >
    Gte,            // >=
    Lt,             // <
    Lte,            // <=
    Eq,             // ==
    Neq,            // !=
    SingleEq,       // =
    Plus,           // +
    Minus,          // -
    Star,           // *
    Slash,          // /
    Percent,        // %
    Is,
    Not,
    And,
    Or,
    Assign,
    To,
    Transition,
    When,
    Require,
    If,
    Else,
    Domain,
    Uses,
    Entity,
    Stage,
    Action,
    Policy,
    True,
    False,
    Null,
    Text,
    NumberType,
    BooleanType,
    Optional,
    Unique,
    Range,
    Length,
    Pattern,
    Enum,
    Equals,
    Equality,
    Relationship,
    From,
    Link,
    Unlink,
    One,
    Many,
    Owned,
    Create,
    In,
    Invoke,
    For,
    Entry,
    Exit,
    As,
    Public,
    Internal,
}