namespace Poly.AbstractSyntax;

/// <summary>
/// An analysis-only extension expression whose arguments convert to the parameters of the member resolved for the node
/// (a constructor invocation whose arguments have no existing Poly node form).
/// </summary>
public interface IArgumentConversionNode {
    IReadOnlyList<Node> Arguments { get; }
}
