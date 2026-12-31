using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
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
/// uncategorized, not safe. <paramref name="RangePreserving"/> is true when the language guarantees this site's
/// converted values cannot lose information even though the type pair can (a compound assignment's result conversion
/// whose operator result range fits the target).</summary>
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
    ConversionTraits Traits = ConversionTraits.None,
    bool RangePreserving = false) : IAnalysisMetadata {
    /// <summary>True for an explicit cast site, false for an implicit conversion site.</summary>
    public bool IsExplicit => !IsImplicit;

    /// <summary>True when an explicit numeric cast was proven value-preserving at this site, so no lossy
    /// finding is reported for it even though the type pair is classified lossy.</summary>
    public bool ExplicitCastSuppressed { get; init; }
}

/// <summary>The conversion catalog for one analyzed tree, in traversal order.</summary>
public sealed record ConversionCatalogMetadata(IReadOnlyList<ConversionMetadata> Conversions) : IAnalysisMetadata;

/// <summary>Marks a <see cref="Poly.AbstractSyntax.Nodes.TypeCast"/> inserted by analysis to
/// state an implicit conversion; source casts never carry it.</summary>
internal sealed record InsertedImplicitCastMetadata : IAnalysisMetadata {
    public static readonly InsertedImplicitCastMetadata Instance = new();
}

/// <summary>Marks an integral arithmetic node the source checks for overflow (inside a checked expression or
/// statement, or a project compiled with overflow checks). The arithmetic is a guarded failure, not silent loss.</summary>
public sealed class CheckedArithmeticMetadata : IAnalysisMetadata {
    private CheckedArithmeticMetadata() { }
    public static readonly CheckedArithmeticMetadata Instance = new();
}

/// <summary>Marks a lowered node whose evaluation writes a local or parameter (an increment/decrement,
/// a ref/out argument or a deconstruction target), so range facts about that variable are forgotten.</summary>
public sealed class WrittenVariableMetadata : IAnalysisMetadata {
    private WrittenVariableMetadata() { }
    public static readonly WrittenVariableMetadata Instance = new();
}

internal sealed class ConversionCatalogState {
    public List<ConversionMetadata> Conversions { get; } = [];
    public HashSet<(NodeId Node, bool Implicit, ConversionKind Kind, string Source, string Target)> Seen { get; } = [];
    public HashSet<NodeId> ReportedExplicitCasts { get; } = [];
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
    public const string ConversionDiagnosticCode = "CNV0001";
    public const string ExplicitCastDiagnosticCode = "CNV0002";

    public static void Record(
        AnalysisContext context,
        Node node,
        ITypeDefinition? sourceType,
        ITypeDefinition? targetType,
        bool isImplicit,
        Node? constantSource = null,
        SourceLocation? span = null,
        bool allowExplicitPair = false,
        Node? preOperandNode = null,
        ExplicitCastDecision explicitDecision = default,
        bool rangePreserving = false) {
        if (targetType is null)
            return;
        // A platform may already state its own null form (e.g. the Roslyn lowerer's null form); keep it.
        // Otherwise a bare null literal has no type of its own, so the shared null type names the conversion source.
        if (constantSource is not null && context.GetEffectiveNode(constantSource) is Constant { Value: null }
            && !IsNullForm(context.TypeSystem, sourceType))
            sourceType = NullLiteralTypeDefinition.For(context.TypeSystem);
        else if (sourceType is null)
            return;
        if (isImplicit && context.TypeSystem.IsSame(sourceType, targetType))
            return;
        var constant = constantSource is null ? null
            : constantSource is TypeCast
                ? ConstantFolding.ConstantFoldingPass.EvaluateConstant(context, constantSource)
                : ConversionRules.ConstantValueOf(context, constantSource);
        if (DecomposeDeclared(context, node, sourceType, targetType, isImplicit, constantSource, constant, span, preOperandNode))
            return;
        if (DecomposeConstantNullableCast(context, node, sourceType, targetType, isImplicit, constant, span))
            return;
        RecordCore(context, node, sourceType, targetType, isImplicit, constant, span, allowExplicitPair,
            explicitDecision: explicitDecision, rangePreserving: rangePreserving);
    }

    /// <summary>A written cast of a constant to a nullable type can be two conversions: the constant converts to the
    /// nullable type's underlying type, and that value lifts to the nullable target. The system's constant-conversion
    /// and nullable rules decide whether both steps exist; identity needs no inner step. An out-of-range constant gets
    /// only the cast to the nullable target; an unsupported constant conversion still states both steps.</summary>
    private static bool DecomposeConstantNullableCast(
        AnalysisContext context,
        Node node,
        ITypeDefinition sourceType,
        ITypeDefinition targetType,
        bool isImplicit,
        object? constant,
        SourceLocation? span) {
        if (isImplicit || node is not TypeCast || constant is null)
            return false;
        var system = context.TypeSystem;
        if (system.NullableOf(targetType) is not { } underlying || system.IsSame(sourceType, underlying))
            return false;
        var innerImplicit = ConversionRules.Classify(system, sourceType, underlying, explicitAllowed: false, constant);
        var inner = innerImplicit.Exists
            ? innerImplicit
            : ConversionRules.Classify(system, sourceType, underlying, explicitAllowed: true, constant);
        if (!inner.Exists || inner.Kind is ConversionKind.Identity or ConversionKind.NullableLift)
            return false;
        if (!innerImplicit.Exists
            && ConstantFolding.ConstantFoldingPass.ConvertConstant(context, underlying, constant).Outcome
                is ConstantFolding.ConstantConversionOutcome.OutOfRange)
            return false;
        var outer = ConversionRules.Classify(system, underlying, targetType, explicitAllowed: true);
        if (outer.Kind is not ConversionKind.NullableLift)
            return false;
        RecordCore(context, node, sourceType, underlying, isImplicit: true, constant, span,
            allowExplicitPair: !innerImplicit.Exists);
        RecordCore(context, node, underlying, targetType, isImplicit: false, constant: null, span, allowExplicitPair: false);
        return true;
    }

    private static bool DecomposeDeclared(
        AnalysisContext context,
        Node node,
        ITypeDefinition sourceType,
        ITypeDefinition targetType,
        bool isImplicit,
        Node? constantSource,
        object? constant,
        SourceLocation? span,
        Node? preOperandNode) {
        if (constantSource is null && constant is null)
            constant = ConversionRules.ConstantValueOf(context, constantSource);
        var classification = ConversionRules.Classify(
            context.TypeSystem, sourceType, targetType, explicitAllowed: true, constant);
        if (classification.Kind is not ConversionKind.Declared || classification.Method is not { } method
            || method.Parameters.ToArray() is not [var parameter])
            return false;
        var system = context.TypeSystem;
        var parameterType = parameter.ParameterTypeDefinition;
        var resultType = method.MemberTypeDefinition;
        if (system.NullableOf(sourceType) is not null || system.NullableOf(targetType) is not null
            || system.NullableOf(parameterType) is not null || system.NullableOf(resultType) is not null)
            return false;
        var parts = new List<(ITypeDefinition Source, ITypeDefinition Target, bool Implicit, bool AllowExplicit, object? Constant, Node Node)>();
        var source = sourceType;
        if (!system.IsSame(sourceType, parameterType)) {
            var pre = ConversionRules.Classify(system, sourceType, parameterType, explicitAllowed: true, constant);
            if (!pre.Exists || pre.Kind is ConversionKind.Declared or ConversionKind.Identity)
                return false;
            parts.Add((sourceType, parameterType, true, true, (object?)constant, preOperandNode ?? node));
            source = parameterType;
        }
        var result = resultType;
        if (!system.IsSame(source, result)) {
            var op = ConversionRules.Classify(system, source, result, explicitAllowed: true, constant: null);
            if (!op.Exists)
                return false;
            var opKind = system.Conversion(source, result)?.Kind;
            var opImplicit = opKind is not ConversionOperatorKind.Explicit && op.Kind is not ConversionKind.ExplicitReference;
            parts.Add((source, result, opImplicit, !opImplicit, null, node));
        }
        else {
            var op = ConversionRules.Classify(system, source, result, explicitAllowed: true, constant: null);
            if (!op.Exists)
                return false;
        }
        if (!system.IsSame(result, targetType)) {
            var postExplicit = ConversionRules.Classify(system, result, targetType, explicitAllowed: false, constant: null);
            var postAny = ConversionRules.Classify(system, result, targetType, explicitAllowed: true, constant: null);
            if (!postAny.Exists)
                return false;
            var postImplicit = postExplicit.Exists;
            parts.Add((result, targetType, postImplicit, true, null, node));
        }
        if (parts.Count == 0) {
            var opKind = system.Conversion(sourceType, targetType)?.Kind;
            var opImplicit = opKind is not ConversionOperatorKind.Explicit;
            RecordCore(context, node, sourceType, targetType, opImplicit, constant, span, !opImplicit);
            return true;
        }
        foreach (var part in parts)
            RecordCore(context, part.Node, part.Source, part.Target, part.Implicit, part.Constant,
                part.Node.Location ?? span, part.AllowExplicit);
        return true;
    }

    private static void RecordCore(
        AnalysisContext context,
        Node node,
        ITypeDefinition sourceType,
        ITypeDefinition targetType,
        bool isImplicit,
        object? constant,
        SourceLocation? span,
        bool allowExplicitPair,
        ExplicitCastDecision explicitDecision = default,
        bool rangePreserving = false) {
        var classification = ConversionRules.Classify(
            context.TypeSystem, sourceType, targetType, explicitAllowed: !isImplicit || allowExplicitPair, constant);
        if (!classification.Exists
            || (isImplicit && classification.Kind is ConversionKind.Identity))
            return;
        var state = context.GetOrAddState(static () => new ConversionCatalogState());
        var key = (node.Id, isImplicit, classification.Kind, sourceType.FullName, targetType.FullName);
        if (!state.Seen.Add(key))
            return;
        var metadata = new ConversionMetadata(
            node, sourceType, targetType, classification.Kind, isImplicit,
            span ?? node.Location, classification.Method, classification.Inner, constant,
            RangePreserving: rangePreserving) {
            ExplicitCastSuppressed = explicitDecision.SuppressedByRange,
        };
        var categories = context.TypeSystem.Rule<IConversionCategoryRule>();
        if (categories is not null) {
            var (category, traits) = categories.Categorize(metadata, context.TypeSystem);
            metadata = metadata with { Category = category, Traits = traits };
        }
        if (metadata.IsImplicit && (metadata.Traits.HasFlag(ConversionTraits.Lossy)
            || categories?.IsCrossFamilyConversion(metadata) == true)) {
            var reasons = new List<string>();
            if (metadata.Traits.HasFlag(ConversionTraits.Lossy))
                reasons.Add("lossy");
            if (categories?.IsCrossFamilyConversion(metadata) == true)
                reasons.Add("cross-family");
            context.ReportDiagnostic(node, DiagnosticSeverity.Information,
                $"implicit conversion from '{sourceType.FullName}' to '{targetType.FullName}' is {string.Join(" and ", reasons)}"
                + (metadata.Category is null ? "" : $" ({metadata.Category})"),
                ConversionDiagnosticCode);
        }
        else if (!metadata.IsImplicit && explicitDecision.Issues is not ExplicitCastIssues.None
            && node is TypeCast && state.ReportedExplicitCasts.Add(node.Id)) {
            var reasons = new List<string>();
            if (explicitDecision.Issues.HasFlag(ExplicitCastIssues.Truncation))
                reasons.Add("truncates toward zero");
            if (explicitDecision.Issues.HasFlag(ExplicitCastIssues.OutOfRange))
                reasons.Add("can be out of range");
            if (explicitDecision.Issues.HasFlag(ExplicitCastIssues.Overflow))
                reasons.Add("may overflow");
            if (explicitDecision.Issues.HasFlag(ExplicitCastIssues.Precision))
                reasons.Add("can lose precision");
            context.ReportDiagnostic(node, DiagnosticSeverity.Hint,
                $"explicit cast from '{sourceType.FullName}' to '{targetType.FullName}' is lossy: {string.Join(", ", reasons)}"
                + (metadata.Category is null ? "" : $" ({metadata.Category})"),
                ExplicitCastDiagnosticCode);
        }
        state.Conversions.Add(metadata);
        if (context.GetMetadata<ConversionMetadata>(node) is null)
            context.SetMetadata(node, metadata);
        var effective = context.GetEffectiveNode(node);
        if (!ReferenceEquals(effective, node) && context.GetMetadata<ConversionMetadata>(effective) is null)
            context.SetMetadata(effective, metadata);
    }

    private static bool IsNullForm(ITypeSystem system, ITypeDefinition? definition) =>
        definition is not null && system.Rule<INullLiteralConversionRules>()?.IsNullLiteral(definition) == true;

    public static void Publish(AnalysisContext context) {
        var state = context.GetState<ConversionCatalogState>();
        context.SetModuleMetadata(new ConversionCatalogMetadata(
            state is null ? [] : [.. state.Conversions]));
    }
}