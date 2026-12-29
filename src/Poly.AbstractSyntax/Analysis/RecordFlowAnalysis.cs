using Poly.AbstractSyntax.Nodes;
using Poly.Introspection;

namespace Poly.AbstractSyntax.Analysis;

/// <summary>
/// Per-analysis record-flow facts: whether a type is a record, a collection of records,
/// or a base/interface implemented by a record. The interface set is computed once from
/// the analysis' type sources, on first use.
/// </summary>
public sealed class RecordFlowAnalysis : IAnalysisMetadata {
    private readonly ITypeSystem _system;
    private readonly Lazy<IReadOnlySet<ITypeDefinition>> _recordInterfaces;

    private RecordFlowAnalysis(ITypeSystem system) {
        _system = system;
        _recordInterfaces = new(RecordImplementedInterfaces);
    }

    internal static RecordFlowAnalysis For(AnalysisContext context) {
        var existing = context.GetModuleMetadata<RecordFlowAnalysis>();
        if (existing is not null)
            return existing;
        var created = new RecordFlowAnalysis(context.TypeSystem);
        context.SetModuleMetadata(created);
        return created;
    }

    public static bool IsRecordFlowType(ITypeDefinition? type, AnalysisContext context) =>
        For(context).Matches(type);

    public static bool IsRecordFlowType(ITypeDefinition? type, AnalysisResult analysis) {
        var facts = analysis.GetModuleMetadata<RecordFlowAnalysis>()
            ?? new RecordFlowAnalysis(analysis.TypeSystem);
        return facts.Matches(type);
    }

    private bool Matches(ITypeDefinition? type) {
        if (type is AstCollectionTypeDefinition collection)
            return Matches(collection.ElementType);
        if (type is not AstTypeDefinition ast)
            return false;
        if (ast.Form == TypeDeclarationForm.Record && !ast.Syntax.IsRecordStruct)
            return true;
        if (ast.Form is not (TypeDeclarationForm.Interface or TypeDeclarationForm.Class))
            return false;
        foreach (var implemented in _recordInterfaces.Value)
            if (TypeDefinitionExtensions.IsSameType(implemented, ast))
                return true;
        return false;
    }

    private HashSet<ITypeDefinition> RecordImplementedInterfaces() {
        var interfaces = new HashSet<ITypeDefinition>();
        foreach (var source in _system.Sources) {
            if (source is not ITypeDefinitionNodeProvider provider)
                continue;
            foreach (var node in provider.GetTypeDefinitionNodes()) {
                if (provider.GetTypeDefinition(node) is not AstTypeDefinition declared
                    || declared.Form != TypeDeclarationForm.Record
                    || declared.Syntax.IsRecordStruct)
                    continue;
                CollectImplementedInterfaces(declared, interfaces,
                    new HashSet<AstTypeDefinition>(ReferenceEqualityComparer.Instance));
            }
        }
        return interfaces;
    }

    private static void CollectImplementedInterfaces(
        AstTypeDefinition type, HashSet<ITypeDefinition> sink, HashSet<AstTypeDefinition> visited) {
        if (!visited.Add(type))
            return;
        if (type.BaseType is AstTypeDefinition baseType) {
            if (baseType.Form == TypeDeclarationForm.Interface)
                CollectInterfaceHierarchy(baseType, sink, visited);
            else
                CollectImplementedInterfaces(baseType, sink, visited);
        }
        foreach (var implemented in type.Interfaces) {
            if (implemented is AstTypeDefinition { Form: TypeDeclarationForm.Interface } iface)
                CollectInterfaceHierarchy(iface, sink, visited);
        }
    }

    private static void CollectInterfaceHierarchy(
        AstTypeDefinition iface, HashSet<ITypeDefinition> sink, HashSet<AstTypeDefinition> visited) {
        if (!visited.Add(iface))
            return;
        sink.Add(iface);
        if (iface.BaseType is AstTypeDefinition { Form: TypeDeclarationForm.Interface } baseInterface)
            CollectInterfaceHierarchy(baseInterface, sink, visited);
        foreach (var parent in iface.Interfaces) {
            if (parent is AstTypeDefinition { Form: TypeDeclarationForm.Interface } parentInterface)
                CollectInterfaceHierarchy(parentInterface, sink, visited);
        }
    }
}