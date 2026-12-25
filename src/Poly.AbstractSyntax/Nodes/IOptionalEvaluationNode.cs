namespace Poly.AbstractSyntax;

/// <summary>A node whose optional part evaluates only when the required part takes one path
/// (for example a null-conditional receiver and its when-not-null expression).</summary>
public interface IOptionalEvaluationNode {
    Node Required { get; }
    Node Optional { get; }
}
