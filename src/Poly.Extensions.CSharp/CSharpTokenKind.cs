namespace Poly.Extensions.CSharp;

/// <summary>
/// Token kinds for the C# language surface. Keywords are individual kinds (the
/// language has a fixed keyword set); identifiers and literals are value kinds.
/// Nothing here is domain-specific — the table describes the C# subset the
/// exporter prints and reads back.
///
/// Shift operators are <em>not</em> kinds: the tokenizer emits single
/// <see cref="CSharpTokenKind.Lt"/> / <see cref="CSharpTokenKind.Gt"/> tokens so
/// nested type arguments (<c>Dictionary&lt;string, List&lt;Book&gt;&gt;</c>) close cleanly,
/// and the grammar's shift rules match the adjacent pair.
/// </summary>
public enum CSharpTokenKind {
    EndOfFile,

    // Value-bearing kinds.
    Identifier,
    NumberLiteral,
    StringLiteral,
    CharLiteral,
    /// <summary>A plain interpolated string <c>$"…"</c>. Its text is the raw body
    /// between the quotes (escapes and <c>{…}</c> holes undecoded); the reader
    /// splits it into literals and holes.</summary>
    InterpolatedStringLiteral,

    // Declaration nouns.
    KwUsing,
    KwNamespace,
    KwClass,
    KwRecord,
    KwInterface,
    KwEnum,

    // Modifiers.
    KwPublic,
    KwPrivate,
    KwProtected,
    KwInternal,
    KwStatic,
    KwConst,
    KwReadonly,
    KwVolatile,
    KwOverride,
    KwAsync,

    // Statement / expression keywords.
    KwAwait,
    KwNew,
    KwThis,
    KwBase,
    KwReturn,
    KwThrow,
    KwIf,
    KwElse,
    KwWhile,
    KwDo,
    KwFor,
    KwForeach,
    KwIn,
    KwSwitch,
    KwCase,
    KwDefault,
    KwTry,
    KwCatch,
    KwFinally,
    KwGoto,
    KwBreak,
    KwContinue,
    KwYield,
    KwGet,
    KwSet,
    KwInit,
    KwVar,
    KwVoid,
    KwTypeof,
    KwIs,
    KwAs,
    KwNull,
    KwTrue,
    KwFalse,

    // Primitive type keywords.
    KwBool,
    KwByte,
    KwSbyte,
    KwShort,
    KwUshort,
    KwInt,
    KwUint,
    KwLong,
    KwUlong,
    KwFloat,
    KwDouble,
    KwDecimal,
    KwChar,
    KwString,
    KwObject,

    // Delimiters / separators.
    LBrace,
    RBrace,
    LParen,
    RParen,
    LBracket,
    RBracket,
    Semicolon,
    Comma,
    Dot,
    Colon,
    Question,

    // Operators.
    Assign,
    PlusAssign,
    MinusAssign,
    StarAssign,
    SlashAssign,
    PercentAssign,
    AmpAssign,
    PipeAssign,
    CaretAssign,
    QuestionQuestionAssign,
    LtLtAssign,
    Arrow,
    Plus,
    Minus,
    Star,
    Slash,
    Percent,
    Amp,
    AmpAmp,
    Pipe,
    PipePipe,
    Caret,
    Tilde,
    Bang,
    EqEq,
    NotEq,
    Lt,
    LtEq,
    Gt,
    GtEq,
    QuestionQuestion,
    QuestionDot,

    // Slice 16b additions (appended so earlier numeric values stay stable).
    KwSealed,
    KwOut,
    KwStruct,

    // Collection expression spread `..`.
    DotDot,

    // Postfix increment/decrement operator.
    PlusPlus,

    // C# 11 required member modifier.
    KwRequired,

    // Null-conditional element access `?[` (adjacent tokens), distinct from a
    // conditional expression whose true branch starts with a collection `? [`.
    QuestionLBracket,

    // Reserved keywords outside the exported subset, kept distinct so the
    // tokenizer matches Roslyn's identifier set.
    KwAbstract,
    KwChecked,
    KwDelegate,
    KwEvent,
    KwExplicit,
    KwExtern,
    KwFixed,
    KwImplicit,
    KwLock,
    KwOperator,
    KwParams,
    KwRef,
    KwSizeof,
    KwStackalloc,
    KwUnchecked,
    KwUnsafe,
    KwVirtual,

    // Interpolated string forms outside the exported read/write subset, scanned
    // whole so the identifier lexer sees their holes without mis-reading quotes
    // or rejecting the form.
    VerbatimInterpolatedStringLiteral,
    RawInterpolatedStringLiteral,
}