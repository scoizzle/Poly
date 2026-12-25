using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;

namespace Poly.Interpretation.Contracts;

/// <summary>One field extracted from a tree node by the shared contract-field pass.</summary>
public sealed record ContractFieldMetadata(
    Node Node,
    string? Document,
    ContractField Field,
    bool Supported,
    string? GapCode = null) : IAnalysisMetadata {
    public Node Node { get; } = ContractValidation.RequiredRef(Node, nameof(Node));
    public string? Document { get; } = ContractValidation.Optional(Document, nameof(Document));
    public ContractField Field { get; } = ContractValidation.RequiredRef(Field, nameof(Field));
    public bool Supported { get; } = Supported;
    public string? GapCode { get; } = ContractValidation.Optional(GapCode, nameof(GapCode));
}

/// <summary>Every contract field catalogued by the shared pass for one analyzed tree.</summary>
public sealed record ContractFieldCatalogMetadata(IReadOnlyList<ContractFieldMetadata> Fields) : IAnalysisMetadata {
    public IReadOnlyList<ContractFieldMetadata> Fields { get; } = CopyRequired(Fields, nameof(Fields));

    private static IReadOnlyList<T> CopyRequired<T>(IReadOnlyList<T>? items, string name) where T : class {
        ArgumentNullException.ThrowIfNull(items, name);
        var copy = new T[items.Count];
        for (var i = 0; i < items.Count; i++)
            copy[i] = items[i] ?? throw new ArgumentException("List must not contain null items.", name);
        return copy;
    }
}

/// <summary>The language verdicts the shared contract-field pass asks its type system.</summary>
public interface IContractFieldRules : ITypeSystemRule {
    string Language { get; }

    ContractFieldMetadata? Field(AnalysisContext context, Node node);
}

/// <summary>Walks the lowered tree once and publishes declared contract fields as shared metadata.</summary>
internal sealed class ContractFieldAnalyzer : INodeAnalyzer {
    public const string Id = "ContractField";

    public string PassName => Id;

    public void Analyze(AnalysisContext context, Node node) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(node);
        var rules = context.TypeSystem.Rule<IContractFieldRules>();
        if (rules is null) {
            context.SetModuleMetadata(new ContractFieldCatalogMetadata([]));
            return;
        }

        var fields = new List<ContractFieldMetadata>();
        Visit(context, node, rules, fields);
        context.SetModuleMetadata(new ContractFieldCatalogMetadata(fields));
    }

    private static void Visit(
        AnalysisContext context,
        Node node,
        IContractFieldRules rules,
        List<ContractFieldMetadata> fields) {
        ExecutionStack.Ensure();
        var metadata = rules.Field(context, node);
        if (metadata is not null) {
            if (context.GetMetadata<ContractFieldMetadata>(node) is null)
                context.SetMetadata(node, metadata);
            fields.Add(metadata);
        }
        foreach (var child in node.Children)
            Visit(context, child, rules, fields);
    }
}

/// <summary>Public registration and queries for the shared contract-field pass.</summary>
public static class ContractFieldAnalysisExtensions {
    extension(AnalyzerBuilder builder) {
        /// <summary>Records declared contract fields over the resolved shared tree. Register it after
        /// the binders that stamp resolved types and members.</summary>
        public AnalyzerBuilder UseContractFieldAnalysis() {
            builder.AddAnalyzer(new ContractFieldAnalyzer());
            return builder;
        }
    }

    extension(INodeMetadataProvider provider) {
        /// <summary>The contract field recorded for <paramref name="node"/> or its effective replacement,
        /// when one was recorded there.</summary>
        public ContractFieldMetadata? GetContractFieldMetadata(Node node) =>
            provider.GetMetadata<ContractFieldMetadata>(node)
            ?? provider.GetMetadata<ContractFieldMetadata>(provider.GetEffectiveNode(node));

        /// <summary>Every contract field catalogued for the analyzed tree, in traversal order.</summary>
        public IReadOnlyList<ContractFieldMetadata> GetContractFields() =>
            provider.GetModuleMetadata<ContractFieldCatalogMetadata>()?.Fields ?? [];
    }
}
