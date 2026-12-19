namespace Poly.AbstractSyntax.Nodes;

/// <summary>
/// The modifier written before a parameter or argument.
/// <para>The supported subset implements <see cref="None"/>, <see cref="Out"/> and <see cref="Params"/>.
/// The remaining values are read so the reader and the VM can refuse them with a positioned error
/// rather than folding them silently.</para>
/// </summary>
public enum ParameterModifier {
    None,
    Out,
    Params,
    Ref,
    In,
    RefReadonly,
    Scoped,
    This,
}
