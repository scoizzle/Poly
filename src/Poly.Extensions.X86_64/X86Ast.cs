using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.X86_64;

/// <summary>The internal analysis-only tree root. It is never public and never compiled or executed.</summary>
internal sealed record X86ModuleNode(IReadOnlyList<X86FunctionNode> Functions) : ExtensionNode {
    public override IEnumerable<Node> Children => Functions;
    public override string ToString() => $"x86_64 module ({Functions.Count} functions)";
}

internal sealed record X86FunctionNode(string Name, Block Body) : ExtensionNode {
    public override IEnumerable<Node> Children => [Body];
    public override string ToString() => $"function {Name}";
}

internal sealed record X86ValueNode(string Text) : ExtensionNode {
    public override string ToString() => Text;
}

/// <summary>Stamps the resolved widths the lowering found, so the shared conversion pass derives the facts.</summary>
internal sealed class X86Binder(IReadOnlyList<(Node Node, ITypeDefinition Type)> types) : INodeAnalyzer {
    public const string Id = "X86Binder";
    public string PassName => Id;

    public void Analyze(AnalysisContext context, Node node) {
        foreach (var (typed, type) in types)
            context.SetResolvedType(typed, type);
    }
}
