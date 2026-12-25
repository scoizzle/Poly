using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.PlSql;

/// <summary>
/// PL/SQL's NULL literal is typeless and has no conversion fact at a site in the shared table: its front end omits
/// NULL facts, so the rule states that plainly rather than borrowing C#'s nullable/reference rule.
/// </summary>
internal sealed class OracleNullLiteralConversionRule : INullLiteralConversionRules {
    public static OracleNullLiteralConversionRule Instance { get; } = new();

    public ConversionKind? NullLiteralConversion(ITypeDefinition target) => null;

    public bool IsNullLiteral(ITypeDefinition definition) => false;
}
