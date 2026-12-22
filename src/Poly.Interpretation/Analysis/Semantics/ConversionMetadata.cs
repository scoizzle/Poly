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
    /// <summary>A conversion the platform applies itself, naming no method, where at least one side is not numeric.</summary>
    BuiltIn,
}

/// <summary>What a conversion between two types can do to a value. A trait is a fact about the conversion the language
/// defines, not about one value: a lossy pair stays lossy when the converted constant happens to be exact.</summary>
[Flags]
public enum ConversionTraits {
    None = 0,
    /// <summary>Some source values lose information (precision, range or a fraction).</summary>
    Lossy = 1 << 0,
    /// <summary>Some source values make the conversion fail at run time.</summary>
    MayFail = 1 << 1,
    /// <summary>The result depends on the environment it runs in (a session's date format or decimal separator).</summary>
    EnvironmentDependent = 1 << 2,
    /// <summary>The site is inside source the front end read with errors, so the classification is not certain.</summary>
    UnsoundRegion = 1 << 3,
}

/// <summary>One implicit or explicit conversion at an analysis site: source and target type,
/// the one rule table's classification, whether the site was implicit or explicit, and the
/// node/span that states it. <paramref name="Category"/> and <paramref name="Traits"/> are the answer of the
/// type system's <see cref="IConversionCategoryRule"/>; a system without that rule leaves no category, which means
/// uncategorized, not safe.</summary>
public sealed record ConversionMetadata(
    Node Node,
    ITypeDefinition SourceType,
    ITypeDefinition TargetType,
    ConversionKind Kind,
    bool IsImplicit,
    SourceLocation? Span = null,
    ITypeMethod? Method = null,
    ConversionKind InnerKind = ConversionKind.None,
    object? Constant = null,
    string? Category = null,
    ConversionTraits Traits = ConversionTraits.None) : IAnalysisMetadata {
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

internal sealed class ConversionCatalogState {
    public List<ConversionMetadata> Conversions { get; } = [];
    public HashSet<(NodeId Node, bool Implicit, ConversionKind Kind, string Source, string Target)> Seen { get; } = [];
}

/// <summary>Public queries over recorded conversion metadata.</summary>
public static class ConversionMetadataExtensions {
    extension(AnalyzerBuilder builder) {
        /// <summary>Records every conversion between types already resolved: register it after the passes that resolve
        /// types and members. It reads those facts and the type system, so a front end that stamps its own types needs
        /// no other pass.</summary>
        public AnalyzerBuilder UseConversionMetadata() {
            builder.AddAnalyzer(new ConversionMetadataAnalyzer());
            return builder;
        }
    }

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
            provider.GetModuleMetadata<ConversionCatalogMetadata>()?.Conversions ?? [];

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
        var state = context.GetOrAddState(static () => new ConversionCatalogState());
        var key = (node.Id, isImplicit, classification.Kind, sourceType.FullName, targetType.FullName);
        if (!state.Seen.Add(key))
            return;
        var metadata = new ConversionMetadata(
            node, sourceType, targetType, classification.Kind, isImplicit,
            span ?? node.Location, classification.Method, classification.Inner, constant);
        if (context.TypeSystem.Rule<IConversionCategoryRule>() is { } categories) {
            var (category, traits) = categories.Categorize(metadata, context.TypeSystem);
            metadata = metadata with { Category = category, Traits = traits };
        }
        state.Conversions.Add(metadata);
        if (context.GetMetadata<ConversionMetadata>(node) is null)
            context.SetMetadata(node, metadata);
        var effective = context.GetEffectiveNode(node);
        if (!ReferenceEquals(effective, node) && context.GetMetadata<ConversionMetadata>(effective) is null)
            context.SetMetadata(effective, metadata);
    }

    public static void Publish(AnalysisContext context) {
        var state = context.GetState<ConversionCatalogState>();
        context.SetModuleMetadata(new ConversionCatalogMetadata(
            state is null ? [] : [.. state.Conversions]));
    }
}