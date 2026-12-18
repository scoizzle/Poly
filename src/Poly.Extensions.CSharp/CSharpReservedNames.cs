using Poly.DomainModeling.Analysis;

namespace Poly.Extensions.CSharp;

/// <summary>
/// The reserved names the C# writer causes: the imports its header prints (<c>using Poly.Runtime;</c>,
/// <c>using System;</c>) and the <c>System</c> namespace its generated member bodies call from expression
/// position (<c>System.Convert</c>, <c>Regex</c>).
/// </summary>
internal sealed class CSharpReservedNames : IReservedNameProvider {
    public static CSharpReservedNames Instance { get; } = new();

    private static readonly ReservedNameRule[] Fixed = [
        new("Poly", ReservedSurface.Namespace,
            "shadows the Poly.Runtime namespace the generated C# imports"),
        new("System", ReservedSurface.Namespace,
            "shadows the System namespace the generated C# imports"),
        new("System", ReservedSurface.Reference,
            "shadows the System namespace the generated member bodies call"),
    ];

    public IReadOnlyList<ReservedNameRule> Rows => Fixed;
}
