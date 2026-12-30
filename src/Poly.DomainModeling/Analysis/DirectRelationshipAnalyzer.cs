using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Derives the stored key property for every cross-domain direct relationship and publishes
/// <see cref="DirectRelationshipMetadata"/> on every entity (possibly empty) for later passes.
/// Validates the relationship shape and refuses an explicit property carrying the derived name:
/// there is one way to declare the relationship, and Poly derives its key property.
/// </summary>
internal sealed class DirectRelationshipAnalyzer : INodeAnalyzer {
    public const string Id = "DomainDirectRelationshipAnalyzer";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [];
    public IReadOnlyList<Type> Produces => [typeof(DirectRelationshipMetadata)];

    public void Analyze(AnalysisContext context, Node node) {
        if (node is Domain domain) {
            AnalyzeDomain(context, domain);
            return;
        }
        this.AnalyzeChildren(context, node);
    }

    private static void AnalyzeDomain(AnalysisContext context, Domain domain) {
        foreach (var entity in domain.Types.OfType<Entity>()) {
            var derived = new List<DerivedRelationshipKey>();
            foreach (var navigation in entity.Navigations) {
                if (!DirectRelationshipFacts.TryResolveTarget(domain, navigation, out _, out _))
                    continue;
                if (navigation.SourceOwnsTarget
                    || navigation.Cardinality is not (RelationshipCardinality.OneToOne or RelationshipCardinality.ManyToOne)) {
                    context.ReportError(
                        navigation,
                        $"Relationship '{entity.Name}.{navigation.Name}' targets imported entity '{navigation.Target.TypeName}'. Cross-domain entities are read-only references: declare a singular, non-owned direct relationship.",
                        DomainModelDiagnosticCodes.ImportedEntityReadOnlyReference);
                    continue;
                }
                if (!DirectRelationshipFacts.TryValidateShape(
                        domain, navigation, out var contract, out var key, out var keyField, out var error)) {
                    context.ReportError(
                        navigation,
                        error!,
                        DomainModelDiagnosticCodes.ContractEventReceiverBinding);
                    continue;
                }
                var derivedName = DirectRelationshipFacts.DerivedPropertyName(navigation, keyField);
                var declared = entity.Properties.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, derivedName, StringComparison.Ordinal));
                if (declared is not null) {
                    context.ReportError(
                        declared,
                        $"Entity '{entity.Name}' property '{declared.Name}' conflicts with direct relationship '{navigation.Name}': the relationship derives key property '{derivedName}' from producer key '{key.Entity}.{keyField.Name}'. Remove the explicit companion property; the relationship derives it.",
                        DomainModelDiagnosticCodes.ContractEventReceiverBinding);
                    continue;
                }
                var property = DirectRelationshipFacts.DerivedProperty(navigation, keyField);
                derived.Add(new DerivedRelationshipKey(navigation, property, contract, key, keyField));
            }
            context.SetMetadata(entity, new DirectRelationshipMetadata(derived));
        }
    }
}
