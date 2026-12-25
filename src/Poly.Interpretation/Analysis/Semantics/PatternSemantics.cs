using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Introspection;

namespace Poly.Interpretation.Analysis.Semantics;

/// <summary>
/// The language's pattern-matching rules: which type tests can match, which constants and relational
/// operators a subject accepts, and which subjects a list pattern applies to. Shared pattern analysis
/// asks this rule; a language system that does not implement it fails closed on pattern forms that need it.
/// </summary>
public interface IPatternRules : ITypeSystemRule {
    /// <summary>True when a value statically of <paramref name="subject"/> can match <paramref name="target"/> at run time.</summary>
    bool TypePatternCanMatch(ITypeSystem system, ITypeDefinition subject, ITypeDefinition target);

    /// <summary>True when the constant value/type can be tested against the subject by a constant pattern.</summary>
    bool ConstantPatternCompatible(
        ITypeSystem system, ITypeDefinition subject, ITypeDefinition constantType, object? constant);

    /// <summary>True when the subject and value types admit a relational pattern with <paramref name="kind"/>.</summary>
    bool RelationalPatternSupported(
        ITypeSystem system, OperatorKind kind, ITypeDefinition subject, ITypeDefinition value, object? constant);

    /// <summary>The element type a list pattern tests against, or null when the subject is not list-pattern compatible.</summary>
    ITypeDefinition? ListElementType(ITypeSystem system, ITypeDefinition subject);
}

/// <summary>The synthetic binding a declaration pattern creates.</summary>
internal sealed record PatternDeclarationMetadata(Variable Declaration) : IAnalysisMetadata;

/// <summary>The subject type a pattern node was resolved against.</summary>
internal sealed record PatternSubjectMetadata(ITypeDefinition SubjectType) : IAnalysisMetadata;

/// <summary>One resolved property path a property pattern matches.</summary>
internal sealed record ResolvedPatternProperty(string Name, IReadOnlyList<ITypeMember> Members, ITypeDefinition MemberType);

/// <summary>The resolved member paths of a property pattern, in source order.</summary>
internal sealed record PropertyPatternMetadata(IReadOnlyList<ResolvedPatternProperty> Properties) : IAnalysisMetadata;

/// <summary>The element type a list pattern resolves against.</summary>
internal sealed record ListPatternMetadata(ITypeDefinition ElementType) : IAnalysisMetadata;

/// <summary>The declaration variable of a pattern node, whether carried on a pattern or on legacy TypeIs.</summary>
internal static class PatternDeclarations {
    public static Variable? DeclarationOf(INodeMetadataProvider? metadata, Node node) {
        if (metadata is null)
            return null;
        return metadata.GetMetadata<PatternDeclarationMetadata>(node)?.Declaration
            ?? metadata.GetMetadata<TypeIsPatternMetadata>(node)?.Declaration;
    }

    public static IEnumerable<Variable> All(INodeMetadataProvider? metadata, Node node) {
        if (metadata is null)
            yield break;
        if (DeclarationOf(metadata, node) is { } direct)
            yield return direct;
        foreach (var child in node.Children) {
            if (child is not null)
                foreach (var variable in All(metadata, child))
                    yield return variable;
        }
    }
}
