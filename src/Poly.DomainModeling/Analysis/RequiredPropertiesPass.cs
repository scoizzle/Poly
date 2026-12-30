using Poly.DomainModeling.Ontology;

using And = Poly.DomainModeling.Ontology.And;
using Not = Poly.DomainModeling.Ontology.Not;
using Or = Poly.DomainModeling.Ontology.Or;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.DomainModeling.Ontology.Constraints;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Fact emitter: publishes <see cref="RequiredPropertiesMetadata"/> on entities and
/// stages from policy Exists targets and properties required by default.
/// Stage metadata is published from the entity visit (the only path with the property
/// map needed to resolve Exists targets to Property objects).
/// Diagnostics for policy expressions live in <see cref="PolicyConstraintAnalyzer"/>.
/// </summary>
internal sealed class RequiredPropertiesPass : INodeAnalyzer {
    public const string Id = "DomainRequiredProperties";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [typeof(DirectRelationshipMetadata), typeof(DomainCatalogMetadata)];
    public IReadOnlyList<Type> Produces => [typeof(RequiredPropertiesMetadata)];

    public void Analyze(AnalysisContext context, Node node) {

        if (node is Entity entity)
            PublishEntity(context, entity);

        this.AnalyzeChildren(context, node);
    }

    private static void PublishEntity(AnalysisContext context, Entity entity) {
        var requiredByPolicy = new List<Property>();
        var domain = context.GetTypeLookup()?.Domain;
        var entityPropMap = BuildPropertyMap(entity, context, domain);

        foreach (var policy in entity.Policies) {
            CollectRequiredFromExpression(policy.Expression, entityPropMap, requiredByPolicy);
        }

        var required = EntityStructureAnalyzer.ComputeRequiredPropertyNames(entity, domain, context);
        var entryAssigned = EntityStructureAnalyzer.ComputeEntryAssignedPropertyNames(entity);
        var effectiveProperties = domain is not null
            ? DirectRelationshipFacts.GetProperties(domain, entity, context)
            : entity.Properties;
        foreach (var property in effectiveProperties) {
            if (!required.Contains(property.Name)) continue;
            if (entryAssigned.Contains(property.Name)) continue;
            if (property.Constraints.OfType<DefaultValueConstraint>().Any()) continue;
            if (property.Constraints.OfType<PrefixedConstraint>().Any()) continue;
            if (!requiredByPolicy.Contains(property))
                requiredByPolicy.Add(property);
        }

        if (requiredByPolicy.Count > 0) {
            context.SetMetadata(entity, new RequiredPropertiesMetadata(requiredByPolicy));
        }

        // Stage-scoped required metadata — computed here (the entity visit has the
        // property map). The standalone Stage visit below cannot resolve property
        // names without it, so this is the only path that actually publishes.
        foreach (var stage in entity.Stages) {
            var stageRequired = new List<Property>();
            foreach (var policy in stage.Policies) {
                CollectRequiredFromExpression(policy.Expression, entityPropMap, stageRequired);
            }
            if (stageRequired.Count > 0) {
                context.SetMetadata(stage, new RequiredPropertiesMetadata(stageRequired));
            }
        }
    }

    private static void CollectRequiredFromExpression(
        DomainExpression expr,
        Dictionary<string, Property>? entityPropMap,
        List<Property> required) {

        switch (expr) {
            case Exists exists:
                CollectPropertyFromTarget(exists.Target, entityPropMap, required);
                break;
            case NotExists:
                break;
            case And and:
                CollectRequiredFromExpression(and.Left, entityPropMap, required);
                CollectRequiredFromExpression(and.Right, entityPropMap, required);
                return;
            case Or or:
                CollectRequiredFromExpression(or.Left, entityPropMap, required);
                CollectRequiredFromExpression(or.Right, entityPropMap, required);
                return;
            case Not not:
                CollectRequiredFromExpression(not.Operand, entityPropMap, required);
                return;
        }
    }

    private static void CollectPropertyFromTarget(
        DomainExpression target,
        Dictionary<string, Property>? entityPropMap,
        List<Property> required) {

        if (entityPropMap is null)
            return;

        switch (target) {
            case OwnedAccess owned:
                if (entityPropMap.TryGetValue(owned.OwnedName, out var ownedProp)
                    && !required.Contains(ownedProp)) {
                    required.Add(ownedProp);
                }
                break;
            case PropertyAccess propAccess:
                if (entityPropMap.TryGetValue(propAccess.Name, out var prop)
                    && !required.Contains(prop)) {
                    required.Add(prop);
                }
                break;
        }
    }

    private static Dictionary<string, Property> BuildPropertyMap(
        Entity entity, AnalysisContext context, Domain? domain) {
        var map = new Dictionary<string, Property>(StringComparer.Ordinal);
        var properties = domain is not null
            ? DirectRelationshipFacts.GetProperties(domain, entity, context)
            : entity.Properties;
        foreach (var prop in properties) {
            map[prop.Name] = prop;
        }
        return map;
    }
}

public sealed record RequiredPropertiesMetadata(IReadOnlyList<Property> RequiredProperties) : IAnalysisMetadata;