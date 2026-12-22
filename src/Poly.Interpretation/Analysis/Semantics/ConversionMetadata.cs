using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.Introspection;

namespace Poly.Interpretation.Analysis.Semantics;

/// <summary>The closed classification of one conversion between two type definitions.</summary>
public enum ConversionKind {
    None,
    Identity,
    ReferenceOrBoxing,
    ExplicitReference,
    NullableLift,
    NullableUnwrap,
    NullableLifted,
    Numeric,
    NativeInteger,
    EnumNumeric,
    Declared,
}

/// <summary>One implicit or explicit conversion at an analysis site: source and target type,
/// the one rule table's classification, whether the site was implicit or explicit, and the
/// node/span that states it.</summary>
public sealed record ConversionMetadata(
    Node Node,
    ITypeDefinition SourceType,
    ITypeDefinition TargetType,
    ConversionKind Kind,
    bool IsImplicit,
    SourceLocation? Span = null,
    ITypeMethod? Method = null,
    ConversionKind InnerKind = ConversionKind.None,
    object? Constant = null) : IAnalysisMetadata {
    /// <summary>True for an explicit cast site, false for an implicit conversion site.</summary>
    public bool IsExplicit => !IsImplicit;
}

/// <summary>The conversion catalog for one analyzed tree, in traversal order.</summary>
public sealed record ConversionCatalogMetadata(IReadOnlyList<ConversionMetadata> Conversions) : IAnalysisMetadata;

/// <summary>Marks a <see cref="Poly.AbstractSyntax.Nodes.TypeCast"/> inserted by analysis to
/// state an implicit conversion; source casts never carry it.</summary>
internal sealed record InsertedImplicitCastMetadata : IAnalysisMetadata {
    public static readonly InsertedImplicitCastMetadata Instance = new();
}

internal sealed class ConversionCatalogState : IAnalysisMetadata {
    public List<ConversionMetadata> Conversions { get; } = [];
    public HashSet<(NodeId Node, bool Implicit, ConversionKind Kind, string Source, string Target)> Seen { get; } = [];
}

/// <summary>Public queries over recorded conversion metadata.</summary>
public static class ConversionMetadataExtensions {
    extension(INodeMetadataProvider provider) {
        /// <summary>The first conversion metadata recorded for <paramref name="node"/> or its effective
        /// replacement, when one was recorded there. A node can carry more than one conversion (for
        /// example a conditional arm used as a call argument); <see cref="GetConversions"/> lists every
        /// recorded conversion.</summary>
        public ConversionMetadata? GetConversionMetadata(Node node) =>
            provider.GetMetadata<ConversionMetadata>(node)
            ?? provider.GetMetadata<ConversionMetadata>(provider.GetEffectiveNode(node));

        /// <summary>Every conversion recorded for the analyzed tree, in traversal order.</summary>
        public IReadOnlyList<ConversionMetadata> GetConversions() =>
            provider.GetMetadata<ConversionCatalogMetadata>(null)?.Conversions ?? [];

        /// <summary>Every implicit conversion recorded for the analyzed tree.</summary>
        public IReadOnlyList<ConversionMetadata> FindImplicitConversions() =>
            [.. provider.GetConversions().Where(static conversion => conversion.IsImplicit)];

        /// <summary>Every explicit conversion recorded for the analyzed tree.</summary>
        public IReadOnlyList<ConversionMetadata> FindExplicitConversions() =>
            [.. provider.GetConversions().Where(static conversion => conversion.IsExplicit)];
    }
}

internal static class ConversionRecorder {
    public static void Record(
        AnalysisContext context,
        Node node,
        ITypeDefinition? sourceType,
        ITypeDefinition? targetType,
        bool isImplicit,
        Node? constantSource = null,
        SourceLocation? span = null) {
        if (sourceType is null || targetType is null)
            return;
        if (isImplicit && context.TypeSystem.IsSame(sourceType, targetType))
            return;
        var constant = constantSource is null ? null : ConversionRules.ConstantValueOf(context, constantSource);
        var classification = ConversionRules.Classify(
            context.TypeSystem, sourceType, targetType, explicitAllowed: !isImplicit, constant);
        if (!classification.Exists
            || (isImplicit && classification.Kind is ConversionKind.Identity))
            return;
        var state = context.GetMetadata<ConversionCatalogState>(null);
        if (state is null) {
            state = new ConversionCatalogState();
            context.SetMetadata(null, state);
        }
        var key = (node.Id, isImplicit, classification.Kind, sourceType.FullName, targetType.FullName);
        if (!state.Seen.Add(key))
            return;
        var metadata = new ConversionMetadata(
            node, sourceType, targetType, classification.Kind, isImplicit,
            span ?? node.Location, classification.Method, classification.Inner, constant);
        state.Conversions.Add(metadata);
        if (context.GetMetadata<ConversionMetadata>(node) is null)
            context.SetMetadata(node, metadata);
        var effective = context.GetEffectiveNode(node);
        if (!ReferenceEquals(effective, node) && context.GetMetadata<ConversionMetadata>(effective) is null)
            context.SetMetadata(effective, metadata);
    }

    public static void Publish(AnalysisContext context) {
        var state = context.GetMetadata<ConversionCatalogState>(null);
        context.SetMetadata(null, new ConversionCatalogMetadata(
            state is null ? [] : [.. state.Conversions]));
    }
}
