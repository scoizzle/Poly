using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// #1644: a DateTime stored by a domain assignment or create factory is normalized to its UTC
/// instant at the boundary, the same rule the comparison lowering and the EF column converter use.
/// A Local value becomes its universal instant; an Unspecified value is the UTC clock with its
/// Kind fixed; a Utc value is unchanged. The normalization lives in the module tree, so the
/// interpreter, the printed C#, and a reloaded EF row observe the same instant.
/// </summary>
internal static class DateTimeNormalization {
    internal static bool IsDateTimeType(string? typeName) => typeName is "DateTime" or "Timestamp";

    internal static Node ToUtc(Node value) =>
        new Invoke(
            new Member(new TypeReference("Poly.Runtime.DateTimeInstant"), "ToUtc"),
            value);
}
