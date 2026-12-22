namespace Poly.AbstractSyntax.Analysis;

/// <summary>
/// Marker interface for metadata an analysis publishes, on a node or for the whole tree.
/// A value is immutable once published: the <see cref="AnalysisResult"/> shares it with the context.
/// What a pass accumulates while it walks is state (<see cref="AnalysisContext.GetOrAddState{TState}"/>).
/// </summary>
public interface IAnalysisMetadata {
}