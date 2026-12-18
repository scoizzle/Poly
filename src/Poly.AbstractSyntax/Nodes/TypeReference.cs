namespace Poly.AbstractSyntax.Nodes;

[DebuggerDisplay("{TypeName}")]
public record TypeReference(string TypeName) : Node {
    public override string ToString() => TypeName;

};