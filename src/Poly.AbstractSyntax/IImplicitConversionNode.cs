namespace Poly.AbstractSyntax;

/// <summary>
/// An analysis-only extension expression that states one implicit conversion: <see cref="Value"/> is the operand,
/// optionally its source type is stated separately (<see cref="SourceType"/>, e.g. a spread's element type), and
/// <see cref="TargetType"/> is a node whose resolved type is the conversion's destination.
/// </summary>
public interface IImplicitConversionNode {
    Node Value { get; }
    Node? SourceType { get; }
    Node TargetType { get; }
}
