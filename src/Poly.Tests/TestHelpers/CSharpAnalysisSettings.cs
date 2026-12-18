using Poly.AbstractSyntax.Analysis;
using Poly.Extensions.CSharp;
using Poly.Introspection;

namespace Poly.Tests.TestHelpers;

/// <summary>Analysis settings with C#'s type system supplied explicitly for test pipelines.</summary>
public static class CSharpAnalysisSettings {
    public static AnalysisSettings Settings { get; } =
        AnalysisSettings.Default.With<ITypeSystem>(CSharpTypeSystem.Shared);
}
