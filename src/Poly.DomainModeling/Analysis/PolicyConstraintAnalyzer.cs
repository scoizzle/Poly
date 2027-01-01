using Poly.DomainModeling.Ontology;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology.Contract;

using ValueType = Poly.DomainModeling.Ontology.ValueType;
using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Validate pack: policy expression reference integrity (property, owned, quantifier, cardinality).
/// Writes no analysis facts — <see cref="RequiredPropertiesMetadata"/> is published by
/// <see cref="RequiredPropertiesPass"/>.
/// </summary>
internal sealed class PolicyConstraintAnalyzer : INodeAnalyzer {
    public const string Id = "DomainPolicyConstraint";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [typeof(DirectRelationshipMetadata), typeof(DomainCatalogMetadata), typeof(DomainTypeLookupMetadata), typeof(RelationshipLookupMetadata)];
    public IReadOnlyList<Type> Produces => [];
    // Lint-only: reads DomainTypeLookupMetadata; publishes no bags others read.
    public void Analyze(AnalysisContext context, Node node) {

        if (node is Domain domain) {
            ValidatePolicyReferenceCycles(context, domain);
        }
        if (node is Entity entity) {
            AnalyzeEntity(context, entity);
        }

        this.AnalyzeChildren(context, node);
    }

    private static void AnalyzeEntity(AnalysisContext context, Entity entity) {
        var lookup = context.GetTypeLookup();
        var entityPropMap = BuildPropertyMap(entity, context);

        // #483: a `require P` copy holds P's expression object, so one tree is reachable by two
        // paths and would be validated — and reported — twice. Identity is the object, and the set
        // lives for this entity's walk only: the session re-runs this analyzer on every analysis.
        var visited = new HashSet<Node>(ReferenceEqualityComparer.Instance);

        foreach (var policy in entity.Policies) {
            ValidatePolicyPropertyReferences(context, lookup, policy.Expression, entity, entityPropMap, visited);
            ValidateMessageArguments(context, lookup, policy, entity, entityPropMap, visited, null);
        }

        foreach (var stage in entity.Stages) {
            foreach (var policy in stage.Policies) {
                ValidatePolicyPropertyReferences(context, lookup, policy.Expression, entity, entityPropMap, visited);
                ValidateMessageArguments(context, lookup, policy, entity, entityPropMap, visited, null);
            ValidateMessageArguments(context, lookup, policy, entity, entityPropMap, visited, null);
            }
        }

        foreach (var action in entity.Actions) {
            var parameters = BuildParameterMap(action);
            foreach (var policy in action.Policies) {
                ValidatePolicyPropertyReferences(context, lookup, policy.Expression, entity, entityPropMap, visited,
                    policy.IsInlineGuard ? parameters : null, policy.IsInlineGuard);
                ValidateMessageArguments(context, lookup, policy, entity, entityPropMap, visited, parameters);
            }
        }
        foreach (var stage in entity.Stages) {
            foreach (var action in stage.Actions) {
                var parameters = BuildParameterMap(action);
                foreach (var policy in action.Policies) {
                    ValidatePolicyPropertyReferences(context, lookup, policy.Expression, entity, entityPropMap, visited,
                        policy.IsInlineGuard ? parameters : null, policy.IsInlineGuard);
                    ValidateMessageArguments(context, lookup, policy, entity, entityPropMap, visited, parameters);
                }
            }
        }
    }

    // An authored message's placeholders (#1982) read the guard's scope: a guard on an action also sees its parameters.
    private static void ValidateMessageArguments(
        AnalysisContext context, DomainTypeLookupMetadata? lookup, Policy policy, Entity entity,
        Dictionary<string, Property> entityPropMap, HashSet<Node> visited, Dictionary<string, Property>? parameters) {
        foreach (var argument in policy.Message?.Arguments ?? [])
            ValidatePolicyPropertyReferences(context, lookup, argument.Value, entity, entityPropMap, visited,
                parameters, inlineGuard: parameters is not null);
    }

    private static Dictionary<string, Property>? BuildParameterMap(Action action) =>
        action.Parameters.Count == 0
            ? null
            : action.Parameters
                .GroupBy(p => p.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    private static void ValidatePolicyPropertyReferences(
        AnalysisContext context,
        DomainTypeLookupMetadata? lookup,
        DomainExpression expr,
        Entity entity,
        Dictionary<string, Property> entityPropMap,
        HashSet<Node> visited,
        Dictionary<string, Property>? parameterMap = null,
        bool inlineGuard = false) {

        if (!visited.Add(expr)) return;

        // Walk the expression tree and report errors for any PropertyAccess
        // that references a property not found on the entity, and for any
        // OwnedAccess whose name doesn't match a known ValueType.
        // Other expression types are skipped:
        //   - RelationshipNavigation: references properties on a related entity
        //   - ParameterAccess: external parameters, not entity properties
        //   - AnyExpr/AllExpr/NoneExpr/CountExpr: Q3′ collection quantifiers,
        //     validated against target entity separately
        switch (expr) {
            case PropertyAccess pa:
                // A named policy on the entity is a Boolean expression reference (the structural pass owns
                // a property/policy name collision). A named policy wins over a same-named action parameter,
                // matching the rule a named `require` already follows.
                if (HasEntityPolicy(entity, pa.Name))
                    return;
                var hasParameter = parameterMap?.ContainsKey(pa.Name) == true;
                var hasEntityMember = entityPropMap.ContainsKey(pa.Name)
                    || entity.Navigations.Any(n => string.Equals(n.Name, pa.Name, StringComparison.Ordinal));
                if (inlineGuard && hasParameter && hasEntityMember) {
                    context.ReportError(
                        expr,
                        $"Guard references '{pa.Name}', which is both an action parameter and a member of " +
                        $"entity '{entity.Name}'. Rename the parameter or the entity member.",
                        DomainModelDiagnosticCodes.AmbiguousGuardName);
                    return;
                }
                if (inlineGuard && hasParameter) return;
                if (!entityPropMap.ContainsKey(pa.Name)) {
                    // Q1''''''.1: Before reporting error, check if the name matches a
                    // relationship (N1 nav). `Rel exists` produces Exists(PropertyAccess(relName))
                    // where relName is a relationship, not an entity property.
                    if (lookup is not null
                        && !IsRelationshipOnEntity(context, lookup.Domain, pa.Name, entity, out var bagAvailable)
                        && bagAvailable) {
                        context.ReportError(
                            expr,
                            $"Policy references property '{pa.Name}' which does not exist on entity '{entity.Name}'.",
                            DomainModelDiagnosticCodes.SemanticReferenceResolution);
                    }
                }
                return;
            case OwnedAccess oa:
                // Validate OwnedName against known ValueTypes (if lookup is available).
                // Do NOT recurse into children — inner expressions reference
                // properties on the owned type, not this entity.
                ValidateOwnedAccessName(context, lookup, oa, entity);
                return;
            case RelationshipNavigation rn:
                // Validate that the relationship is not a 'many' cardinality
                // from the source entity's perspective. Path-prefix on a 'many'
                // relationship is invalid (use Collection quantifiers instead).
                ValidateRelationshipCardinality(context, lookup, rn, entity, entity, parameterMap, inlineGuard);
                return;
            case MemberAccess ma:
                if (TryValidateCrossDomainMemberAccess(context, lookup, ma, entity, entityPropMap, parameterMap))
                    return;
                break;
            case ParameterAccess:
                // Parameter references are not entity properties — skip.
                return;
            case AnyExpr a:
                ValidateQuantifierExpression(context, lookup, a.RelationshipName, a.Body, entity, parameterMap, inlineGuard);
                return;
            case AllExpr a:
                ValidateQuantifierExpression(context, lookup, a.RelationshipName, a.Body, entity, parameterMap, inlineGuard);
                return;
            case NoneExpr n:
                ValidateQuantifierExpression(context, lookup, n.RelationshipName, n.Body, entity, parameterMap, inlineGuard);
                return;
            case CountExpr c when c.Body is not null:
                ValidateQuantifierExpression(context, lookup, c.RelationshipName, c.Body, entity, parameterMap, inlineGuard);
                return;
            case CountExpr:
                // Bare count Rel (no body) — just validate relationship existence.
                ValidateQuantifierRelationship(context, lookup, expr, entity);
                return;
            case SumExpr s:
                ValidateSumExpression(context, lookup, s, entity);
                return;
            case Comparison cmp:
                // `Outcome == Pending` / `Outcome is Pending`: the bare name is an
                // enum member, not a property of the entity.
                ValidateComparisonOperand(context, lookup, cmp.Left, cmp.Right, entity, entityPropMap, visited,
                    parameterMap, inlineGuard);
                ValidateComparisonOperand(context, lookup, cmp.Right, cmp.Left, entity, entityPropMap, visited,
                    parameterMap, inlineGuard);
                return;
        }

        // Recurse into children for composite expressions (And, Or, Not, Comparison, etc.)
        foreach (var child in expr.Children.OfType<DomainExpression>()) {
            ValidatePolicyPropertyReferences(context, lookup, child, entity, entityPropMap, visited,
                parameterMap, inlineGuard);
        }
    }

    /// <summary>
    /// Validates a collection quantified expression body property references against the
    /// target entity. Rejects unknown relationship, non-collection cardinality,
    /// reverse-side, and unknown body properties.
    /// </summary>
    private static void ValidateQuantifierExpression(
        AnalysisContext context,
        DomainTypeLookupMetadata? lookup,
        string relationshipName,
        DomainExpression body,
        Entity entity,
        Dictionary<string, Property>? parameterMap = null,
        bool inlineGuard = false) {
        var (targetEntity, _) = ValidateQuantifierRelationship(context, lookup, body, entity, relationshipName);
        if (targetEntity is null) return;

        // Build property map for target entity and validate body references
        var targetPropMap = BuildPropertyMap(targetEntity, context);
        ValidateRelatedPropertyAccess(context, body, targetEntity, targetPropMap, targetEntity,
            new HashSet<Node>(ReferenceEqualityComparer.Instance), parameterMap, inlineGuard);
    }

    /// <summary>
    /// Validates a bare sum: relationship existence via the quantifier rules, then a
    /// numeric property named by the sum on the target entity.
    /// </summary>
    private static void ValidateSumExpression(
        AnalysisContext context,
        DomainTypeLookupMetadata? lookup,
        SumExpr sum,
        Entity entity) {
        var (targetEntity, _) = ValidateQuantifierRelationship(
            context, lookup, sum, entity, sum.RelationshipName);
        if (targetEntity is null) return;

        if (context.GetMetadata<CheckedSumMetadata>(sum) is null)
            CheckSumProperty(context, sum, targetEntity);
    }

    /// <summary>Marker: this <c>sum</c>'s property was checked in this run (#846; set first by the expression analyzer).</summary>
    private sealed class CheckedSumMetadata : IAnalysisMetadata { }

    /// <summary>
    /// The shared <c>sum</c> property check (#846, A11): an unknown or non-numeric property on the relationship's target
    /// is DMSEM005 in every position (assign, comparison, create, policy). The first caller in a run reports and marks
    /// the node, so a policy the expression analyzer already walked is not reported twice. Relationship shape errors
    /// stay the policy path's.
    /// </summary>
    internal static void CheckSumProperty(AnalysisContext context, SumExpr sum, Entity targetEntity) {
        if (context.GetMetadata<CheckedSumMetadata>(sum) is not null) return;
        context.SetMetadata(sum, new CheckedSumMetadata());
        var sumDomain = context.GetTypeLookup()?.Domain;
        Property? property = null;
        if (sumDomain is not null && DirectRelationshipFacts.TryGetProperty(sumDomain, targetEntity, sum.PropertyName, context, out var found))
            property = found;
        if (property is null) {
            context.ReportError(sum,
                $"Sum references property '{sum.PropertyName}' which does not exist " +
                $"on entity '{targetEntity.Name}'.",
                DomainModelDiagnosticCodes.SemanticReferenceResolution);
            return;
        }

        // Numeric by kind, through the type model (fork A: a declared alias of a numeric primitive is numeric).
        if (context.GetTypeLookup()?.Domain is not { } domain) return;
        var model = DomainTypeModel.Of(context, domain);
        if (!model.SumResult(model.OfProperty(property)).IsResolved) {
            context.ReportError(sum,
                $"Sum property '{sum.PropertyName}' on entity '{targetEntity.Name}' has type " +
                $"'{property.Type.TypeName}', which is not numeric.",
                DomainModelDiagnosticCodes.SemanticReferenceResolution);
        }
    }

    /// <summary>
    /// Validates that a quantifier relationship exists, is OneToMany from the source,
    /// and is read from its source side. A self-relationship is read like any other collection: the instance's own
    /// members, one level (#482). Returns the target entity or null on error.
    /// </summary>
    private static (Entity? TargetEntity, Relationship? Relationship) ValidateQuantifierRelationship(
        AnalysisContext context,
        DomainTypeLookupMetadata? lookup,
        DomainExpression expr,
        Entity entity,
        string? relationshipName = null) {
        if (lookup is null) return (null, null);
        var domain = lookup.Domain;

        // Resolve relationship
        var resolvedRelName = relationshipName
            ?? (expr is AnyExpr a ? a.RelationshipName
                : expr is AllExpr a2 ? a2.RelationshipName
                : expr is NoneExpr n ? n.RelationshipName
                : expr is CountExpr c ? c.RelationshipName
                : null);
        if (resolvedRelName is null) return (null, null);

        // amu-w1-2: catalog/RLM name resolve (no domain.Relationships scan).
        var relLookup = ResolveRelationshipLookup(context, lookup.Domain);
        if (relLookup is null) return (null, null); // bag unavailable — skip
        var relationship = relLookup.TryGetRelationship(entity.Name, resolvedRelName, out var rel) ? rel : null;

        if (relationship is null) {
            context.ReportError(expr,
                $"Quantifier references relationship '{resolvedRelName}' which does not exist " +
                $"on entity '{entity.Name}'.",
                DomainModelDiagnosticCodes.SemanticReferenceResolution);
            return (null, null);
        }

        if (DirectRelationshipFacts.IsCrossDomain(domain, relationship)) {
            context.ReportError(expr,
                $"Quantifier '{resolvedRelName}' reads cross-domain direct relationship '{entity.Name}.{resolvedRelName}' to imported entity '{relationship.Target.TypeName}'. Cross-domain entities are read-only references: invoke or read the public member directly instead (e.g. 'invoke {resolvedRelName}.Action', '{resolvedRelName}.Field', '{resolvedRelName}.Policy').",
                DomainModelDiagnosticCodes.ImportedEntityReadOnlyReference);
            return (null, null);
        }

        // Source-side only
        if (!string.Equals(relationship.Source.TypeName, entity.Name, StringComparison.Ordinal)) {
            context.ReportError(expr,
                $"Quantifier relationship '{resolvedRelName}' may only be used from source entity " +
                $"'{relationship.Source.TypeName}' (caller is '{entity.Name}').",
                DomainModelDiagnosticCodes.SemanticReferenceResolution);
            return (null, null);
        }

        // Must be OneToMany for quantifiers (path-prefix uses OneToOne, covered by DMREL001)
        if (relationship.Cardinality is not RelationshipCardinality.OneToMany) {
            context.ReportError(expr,
                $"Quantifier '{resolvedRelName}' requires a OneToMany relationship from '{entity.Name}', " +
                $"but the cardinality is {relationship.Cardinality}. Use path-prefix for OneToOne reads.",
                DomainModelDiagnosticCodes.SemanticReferenceResolution);
            return (null, null);
        }

        // A self-relationship is a collection of this entity's own type on the instance (#482): the loop below reads
        // the instance's own members, exactly as it reads any other target's, so there is nothing to reject.

        // Resolve target entity
        if (!lookup.Types.TryGetValue(relationship.Target.TypeName, out var targetType)
            || targetType is not Entity targetEntity) {
            context.ReportError(expr,
                $"Target entity type '{relationship.Target.TypeName}' for quantifier '{resolvedRelName}' not found.",
                DomainModelDiagnosticCodes.SemanticReferenceResolution);
            return (null, null);
        }

        return (targetEntity, relationship);
    }

    /// <summary>
    /// Validates that a RelationshipNavigation in a policy expression does not
    /// reference a 'many' cardinality relationship, that the relationship name
    /// is known to the entity, and that body property references are valid
    /// against the target entity type.
    /// </summary>
    private static void ValidateRelationshipCardinality(
        AnalysisContext context,
        DomainTypeLookupMetadata? lookup,
        RelationshipNavigation rn,
        Entity entity,
        Entity outerScope,
        Dictionary<string, Property>? parameterMap = null,
        bool inlineGuard = false,
        bool allowParameterRoot = true) {
        if (lookup is null) return;

        var domain = lookup.Domain;

        // An entity-typed action parameter is a path-prefix root when the shared resolution metadata
        // stamped it (a related entity's own navigation wins a name collision): `callerDoc Id` reads
        // the parameter's entity, not a relationship of the entity in the current scope (#1527).
        if (allowParameterRoot && parameterMap?.ContainsKey(rn.RelationshipName) == true
            && TryResolveParameterPathRoot(context, lookup, rn, parameterMap, out var parameterTarget)) {
            if (parameterTarget is not null)
                ValidatePathBody(context, lookup, rn, parameterTarget, outerScope, parameterMap, inlineGuard);
            return;
        }

        // Cross-domain direct access: a relationship or <Entity>Ref parameter rooted read of
        // one public field or entity policy on the imported entity surface.
        var parameterTypes = parameterMap is null
            ? null
            : parameterMap.ToDictionary(pair => pair.Key, pair => pair.Value.Type.TypeName, StringComparer.Ordinal);
        var crossStatus = CrossDomainAccess.ResolveRoot(
            domain, entity, parameterTypes, rn.RelationshipName, out var crossTarget, out var crossError);
        if (crossStatus is CrossDomainRootStatus.Resolved or CrossDomainRootStatus.UnsupportedImportedTarget) {
            if (crossStatus == CrossDomainRootStatus.UnsupportedImportedTarget) {
                ReportCrossDomainErrorOnce(context, rn, crossError!);
                return;
            }
            ValidateCrossDomainPathRead(context, lookup, rn, crossTarget);
            return;
        }

        // amu-w1-2: catalog/RLM name resolve (no domain.Relationships scans).
        var relLookup = ResolveRelationshipLookup(context, lookup.Domain);
        if (relLookup is null) return; // bag unavailable — skip

        // Find the relationship from the source entity's perspective
        var relationship = relLookup.TryGetRelationship(entity.Name, rn.RelationshipName, out var fromSource)
            ? fromSource
            : null;

        // Q1'''''.3: Report error for unknown relationship name
        if (relationship is null) {
            // Check if relationship exists but from the target side (wrong direction)
            var reverseRel = relLookup.FindByNameAcrossSources(rn.RelationshipName).FirstOrDefault();
            if (reverseRel is not null) {
                context.ReportError(rn,
                    $"Relationship '{rn.RelationshipName}' exists but the source is " +
                    $"'{reverseRel.Source.TypeName}', not '{entity.Name}'. " +
                    "Path-prefix expressions must be on the source entity of the relationship.",
                    DomainModelDiagnosticCodes.SemanticReferenceResolution);
            }
            else {
                Property? valueProp = null;
                if (lookup is not null
                    && DirectRelationshipFacts.TryGetProperty(lookup.Domain, entity, rn.RelationshipName, context, out var foundValue))
                    valueProp = foundValue;
                if (valueProp is not null
                    && lookup is not null
                    && lookup.Types.TryGetValue(valueProp.Type.TypeName, out var resolved)
                    && resolved is ValueType valueType) {
                    context.ReportError(rn,
                        $"'{rn.RelationshipName}' is a {valueType.Name} value and has no readable sub-field here.",
                        DomainModelDiagnosticCodes.SemanticReferenceResolution);
                }
                else {
                    context.ReportError(rn,
                        $"Relationship name '{rn.RelationshipName}' is not defined on entity " +
                        $"'{entity.Name}'. Declare a navigation property (e.g. '{rn.RelationshipName}: TargetEntity') " +
                        "on this entity first.",
                        DomainModelDiagnosticCodes.SemanticReferenceResolution);
                }
            }
            return;
        }

        if (DirectRelationshipFacts.IsCrossDomain(domain, relationship)) {
            context.ReportError(rn,
                $"Path-prefix '{entity.Name}.{rn.RelationshipName}' reads cross-domain direct relationship to imported entity '{relationship.Target.TypeName}'. Cross-domain entities are read-only references: read the public field or policy directly instead (e.g. '{rn.RelationshipName}.Field' or '{rn.RelationshipName}.Policy').",
                DomainModelDiagnosticCodes.ImportedEntityReadOnlyReference);
            return;
        }

        // Check for 'many' cardinality from the source side
        if (relationship.Cardinality is RelationshipCardinality.OneToMany
            or RelationshipCardinality.ManyToMany) {
            context.ReportError(
                rn,
                $"Path-prefix expression '{rn.RelationshipName}' references relationship with " +
                $"cardinality {relationship.Cardinality} from entity '{entity.Name}'. " +
                "Bare path-prefix on a 'many' relationship is invalid. Use a collection " +
                "quantifier instead (e.g. 'any Rel where ...').",
                DomainModelDiagnosticCodes.RelationshipNavigationCardinality);
            return;
        }

        // Q1'''''.4 + P2: Validate body against target; recurse nested path-prefix hops.
        ValidateRelatedBodyProperties(context, lookup, rn, relationship, outerScope, parameterMap, inlineGuard);
    }

    /// <summary>
    /// Resolves a path-prefix root named by an in-scope action parameter. The shared analysis metadata
    /// (<see cref="PathRootMetadata"/>) is authoritative when stamped; a parameter map with an entity-typed
    /// parameter is the fallback for a programmatic walk with no stamp.
    /// </summary>
    private static bool TryResolveParameterPathRoot(
        AnalysisContext context,
        DomainTypeLookupMetadata lookup,
        RelationshipNavigation rn,
        Dictionary<string, Property> parameterMap,
        out Entity? targetEntity) {
        targetEntity = null;
        var meta = context.GetMetadata<PathRootMetadata>(rn);
        if (meta is not null && !string.Equals(meta.ParameterName, rn.RelationshipName, StringComparison.Ordinal))
            return false;
        if (meta?.ParameterName == rn.RelationshipName) {
            if (meta.TargetEntityName is { } metaType
                && lookup.Types.TryGetValue(metaType, out var resolvedMeta)
                && resolvedMeta is Entity metaEntity)
                targetEntity = metaEntity;
            return true;
        }
        if (parameterMap.TryGetValue(rn.RelationshipName, out var parameter)
            && lookup.Types.TryGetValue(parameter.Type.TypeName, out var resolved)
            && resolved is Entity entity) {
            targetEntity = entity;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Validates the body of one path step against the entity the step reaches: a parameter root or a
    /// relationship hop. Nested <see cref="RelationshipNavigation"/> hops are validated as path-prefix
    /// from the reached entity (P2 multi-hop); a parameter root is only allowed at the root.
    /// </summary>
    private static void ValidatePathBody(
        AnalysisContext context,
        DomainTypeLookupMetadata lookup,
        RelationshipNavigation rn,
        Entity targetEntity,
        Entity outerScope,
        Dictionary<string, Property>? parameterMap = null,
        bool inlineGuard = false) {
        if (rn.TargetProperty is RelationshipNavigation nested) {
            ValidateRelationshipCardinality(context, lookup, nested, targetEntity, outerScope, parameterMap, inlineGuard,
                allowParameterRoot: false);
            return;
        }
        var targetPropMap = BuildPropertyMap(targetEntity, context);
        ValidateRelatedPropertyAccess(context, rn.TargetProperty, targetEntity, targetPropMap, outerScope,
            new HashSet<Node>(ReferenceEqualityComparer.Instance), parameterMap, inlineGuard);
    }

    /// <summary>
    /// Validates that the TargetProperty of a RelationshipNavigation references
    /// valid properties on the target entity type. Nested
    /// <see cref="RelationshipNavigation"/> hops are validated as path-prefix
    /// from the target entity (P2 multi-hop).
    /// </summary>
    private static void ValidateRelatedBodyProperties(
        AnalysisContext context,
        DomainTypeLookupMetadata lookup,
        RelationshipNavigation rn,
        Relationship relationship,
        Entity outerScope,
        Dictionary<string, Property>? parameterMap = null,
        bool inlineGuard = false) {
        // Resolve target entity
        if (!lookup.Types.TryGetValue(relationship.Target.TypeName, out var targetType)
            || targetType is not Entity targetEntity)
            return;

        ValidatePathBody(context, lookup, rn, targetEntity, outerScope, parameterMap, inlineGuard);
    }

    /// <summary>
    /// Recursively validates PropertyAccess nodes in the body expression against
    /// the target entity's property map. A comparison's left operand belongs to the
    /// related entity, while its right operand resolves in <paramref name="outerScope"/>.
    /// </summary>
    private static void ValidateRelatedPropertyAccess(
        AnalysisContext context,
        DomainExpression expr,
        Entity targetEntity,
        Dictionary<string, Property> targetPropMap,
        Entity outerScope,
        HashSet<Node> visited,
        Dictionary<string, Property>? parameterMap = null,
        bool inlineGuard = false) {
        switch (expr) {
            case PropertyAccess pa:
                // A named policy on the related entity resolves like a predicate property on it.
                if (HasEntityPolicy(targetEntity, pa.Name))
                    return;
                var hasParameter = parameterMap?.ContainsKey(pa.Name) == true;
                var hasTargetProperty = targetPropMap.ContainsKey(pa.Name);
                if (inlineGuard && hasParameter && hasTargetProperty) {
                    context.ReportError(expr,
                        $"Guard references '{pa.Name}', which is both an action parameter and a property of " +
                        $"entity '{targetEntity.Name}'. Rename the parameter or the property.",
                        DomainModelDiagnosticCodes.AmbiguousGuardName);
                    return;
                }
                if (inlineGuard && hasParameter) return;
                if (!hasTargetProperty) {
                    context.ReportError(expr,
                        $"Path-prefix body references property '{pa.Name}' which does not exist " +
                        $"on target entity '{targetEntity.Name}'.",
                        DomainModelDiagnosticCodes.SemanticReferenceResolution);
                }
                return;
            case RelationshipNavigation rn:
                ValidateRelationshipCardinality(
                    context, context.GetTypeLookup(), rn, targetEntity, outerScope, parameterMap, inlineGuard);
                return;
            case ParameterAccess:
                return;
            case Comparison cmp:
                var lookup = context.GetTypeLookup();
                ValidateRelatedPropertyAccess(
                    context, cmp.Left, targetEntity, targetPropMap, outerScope, visited, parameterMap, inlineGuard);
                ValidatePathComparisonRightOperand(
                    context, lookup, cmp.Right, cmp.Left, targetEntity, targetPropMap, outerScope, visited,
                    parameterMap, inlineGuard);
                return;
        }

        // Recurse into children
        foreach (var child in expr.Children.OfType<DomainExpression>())
            ValidateRelatedPropertyAccess(
                context, child, targetEntity, targetPropMap, outerScope, visited, parameterMap, inlineGuard);
    }

    private static void ValidatePathComparisonRightOperand(
        AnalysisContext context,
        DomainTypeLookupMetadata? lookup,
        DomainExpression side,
        DomainExpression other,
        Entity targetEntity,
        Dictionary<string, Property> targetPropMap,
        Entity outerScope,
        HashSet<Node> visited,
        Dictionary<string, Property>? parameterMap = null,
        bool inlineGuard = false) {
        if (lookup is null) return;
        var outerMap = BuildPropertyMap(outerScope, context);
        // Caller preference: the enclosing scope resolves an unqualified name it declares
        // (`document revision == baseRevision`, `entitlementRef tenant Id == Id`); a name only the
        // related entity declares resolves in its scope (`document revision == Title`).
        if (CallerDeclaresScope(
                side, outerScope, outerMap, parameterMap)) {
            ValidatePolicyPropertyReferences(
                context, lookup, side, outerScope, outerMap, visited, parameterMap, inlineGuard);
            return;
        }
        if (ReferencesTargetScope(context, lookup, side, targetEntity, targetPropMap)) {
            ValidateRelatedPropertyAccess(
                context, side, targetEntity, targetPropMap, targetEntity, visited, parameterMap, inlineGuard);
            return;
        }
        // `Status is Open`: a bare name that is not a property on the target entity and is
        // a member of the target property's enum is a value, not a property read.
        if (side is PropertyAccess pa
            && !targetPropMap.ContainsKey(pa.Name)
            && IsEnumMemberReference(lookup, other, targetPropMap, parameterMap, pa.Name))
            return;
        ValidatePolicyPropertyReferences(
            context, lookup, side, outerScope, outerMap, visited, parameterMap, inlineGuard);
    }

    private static bool CallerDeclaresScope(
        DomainExpression expr,
        Entity outerScope,
        Dictionary<string, Property> outerMap,
        Dictionary<string, Property>? parameterMap) {
        switch (expr) {
            case PropertyAccess pa:
                return parameterMap?.ContainsKey(pa.Name) == true
                    || outerMap.ContainsKey(pa.Name)
                    || HasEntityPolicy(outerScope, pa.Name);
            case RelationshipNavigation rn:
                return parameterMap?.ContainsKey(rn.RelationshipName) == true;
            case Literal:
                return false;
            default:
                return expr.Children.OfType<DomainExpression>()
                    .Any(child => CallerDeclaresScope(child, outerScope, outerMap, parameterMap));
        }
    }

    private static bool ReferencesTargetScope(
        AnalysisContext context,
        DomainTypeLookupMetadata lookup,
        DomainExpression expr,
        Entity targetEntity,
        Dictionary<string, Property> targetPropMap) {
        switch (expr) {
            case PropertyAccess pa:
                return targetPropMap.ContainsKey(pa.Name) || HasEntityPolicy(targetEntity, pa.Name);
            case RelationshipNavigation rn:
                return IsRelationshipOnEntity(context, lookup.Domain, rn.RelationshipName, targetEntity, out _);
            case Literal:
                return false;
            default:
                return expr.Children.OfType<DomainExpression>()
                    .Any(child => ReferencesTargetScope(context, lookup, child, targetEntity, targetPropMap));
        }
    }

    /// <summary>
    /// Returns true if <paramref name="name"/> is a relationship (N1 nav) on <paramref name="entity"/>,
    /// meaning the entity is the source of a relationship with that name.
    /// amu-w1-2: catalog/RLM name resolve (no <c>domain.Relationships.Any</c> scan).
    /// Returns false with <paramref name="bagAvailable"/> false when neither the catalog
    /// nor RLM bag is available — caller must skip the error, not false-positive.
    /// </summary>
    private static bool IsRelationshipOnEntity(
        AnalysisContext context, Domain domain, string name, Entity entity, out bool bagAvailable) {
        var relLookup = ResolveRelationshipLookup(context, domain);
        if (relLookup is null) {
            bagAvailable = false;
            return false;
        }
        bagAvailable = true;
        return relLookup.TryGetRelationship(entity.Name, name, out _);
    }

    /// <summary>
    /// Catalog relationship lookup.
    /// </summary>
    private static RelationshipLookupMetadata? ResolveRelationshipLookup(AnalysisContext context, Domain domain) =>
        context.GetRelationshipLookup(domain) ?? context.GetRelationshipLookup();

    private static void ValidateComparisonOperand(
        AnalysisContext context,
        DomainTypeLookupMetadata? lookup,
        DomainExpression side,
        DomainExpression other,
        Entity entity,
        Dictionary<string, Property> entityPropMap,
        HashSet<Node> visited,
        Dictionary<string, Property>? parameterMap = null,
        bool inlineGuard = false) {
        if (side is PropertyAccess pa
            && !entityPropMap.ContainsKey(pa.Name)
            && IsEnumMemberReference(lookup, other, entityPropMap, parameterMap, pa.Name))
            return;
        ValidatePolicyPropertyReferences(context, lookup, side, entity, entityPropMap, visited,
            parameterMap, inlineGuard);
    }

    private static bool IsEnumMemberReference(
        DomainTypeLookupMetadata? lookup,
        DomainExpression enumSide,
        Dictionary<string, Property> entityPropMap,
        Dictionary<string, Property>? parameterMap,
        string memberName) {
        if (lookup is null || enumSide is not PropertyAccess prop)
            return false;
        Property? property = null;
        if (!entityPropMap.TryGetValue(prop.Name, out property)
            && (parameterMap is null || !parameterMap.TryGetValue(prop.Name, out property)))
            return false;
        if (!lookup.Types.TryGetValue(property.Type.TypeName, out var type) || type is not EnumType enumType)
            return false;
        return enumType.MemberNames.Contains(memberName, StringComparer.Ordinal);
    }

    private static void ValidateOwnedAccessName(
        AnalysisContext context,
        DomainTypeLookupMetadata? lookup,
        OwnedAccess owned,
        Entity entity) {

        if (lookup is null) return;

        // OwnedAccess references a ValueType by name. If no such type exists,
        // the policy is referencing a value type that hasn't been defined.
        if (!lookup.Types.TryGetValue(owned.OwnedName, out var resolved) || resolved is not ValueType) {
            // Only report an error if the name isn't already known as an entity property
            // (backward compatibility — entity properties may shadow value-type names).
            if (!DirectRelationshipFacts.TryGetProperty(lookup.Domain, entity, owned.OwnedName, context, out _)) {
                context.ReportError(
                    owned,
                    $"Policy references value type '{owned.OwnedName}' which does not exist in the domain. " +
                    $"Define a value type with that name, or check for typos.",
                    DomainModelDiagnosticCodes.SemanticReferenceResolution);
            }
        }
    }

    private static bool HasEntityPolicy(Entity entity, string name) =>
        entity.Policies.Any(p => string.Equals(p.Name, name, StringComparison.Ordinal));

    /// <summary>
    /// Refuses recursive/cyclic named-policy references fail-closed (direct, through another policy, or
    /// across a to-one path): the policy graph must be acyclic even where a linked chain could terminate.
    /// Each cycle is reported once per cycle at the reference node that closes it.
    /// </summary>
    private static void ValidatePolicyReferenceCycles(AnalysisContext context, Domain domain) {
        var entities = domain.Types.OfType<Entity>().ToList();
        var byName = entities
            .GroupBy(e => e.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        var definitions = new Dictionary<(string Entity, string Policy), Policy>();
        foreach (var entity in entities)
            foreach (var policy in entity.Policies)
                definitions.TryAdd((entity.Name, policy.Name), policy);

        var edges = new Dictionary<(string Entity, string Policy), List<(Node At, (string Entity, string Policy) Target)>>();
        foreach (var (key, policy) in definitions) {
            var outgoing = new List<(Node At, (string Entity, string Policy) Target)>();
            CollectPolicyEdges(context, domain, policy.Expression, byName[key.Entity], byName, outgoing,
                new HashSet<Node>(ReferenceEqualityComparer.Instance));
            edges[key] = outgoing;
        }

        var state = new Dictionary<(string Entity, string Policy), int>();
        var reported = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        void Visit((string Entity, string Policy) key) {
            state[key] = 1;
            if (edges.TryGetValue(key, out var outgoing)) {
                foreach (var (at, target) in outgoing) {
                    if (!definitions.ContainsKey(target)) continue;
                    var targetState = state.GetValueOrDefault(target);
                    if (targetState == 1) {
                        if (reported.Add(at)) {
                            context.ReportError(
                                at,
                                $"Policy '{key.Entity}.{key.Policy}' references policy '{target.Entity}.{target.Policy}', " +
                                "which reaches it again; policies cannot form a reference cycle.",
                                DomainModelDiagnosticCodes.PolicyReferenceCycle);
                        }
                    }
                    else if (targetState == 0) {
                        Visit(target);
                    }
                }
            }
            state[key] = 2;
        }
        foreach (var key in definitions.Keys)
            if (!state.ContainsKey(key))
                Visit(key);
    }

    private static void CollectPolicyEdges(
        AnalysisContext context,
        Domain domain,
        DomainExpression expr,
        Entity current,
        IReadOnlyDictionary<string, Entity> entities,
        List<(Node At, (string Entity, string Policy) Target)> edges,
        HashSet<Node> visited) {
        if (!visited.Add(expr)) return;
        switch (expr) {
            case PropertyAccess pa:
                if (!DirectRelationshipFacts.TryGetProperty(domain, current, pa.Name, context, out _)
                    && current.Policies.FirstOrDefault(p => string.Equals(p.Name, pa.Name, StringComparison.Ordinal)) is { } policy)
                    edges.Add((pa, (current.Name, policy.Name)));
                return;
            case RelationshipNavigation rn:
                if (current.Navigations.FirstOrDefault(n =>
                        string.Equals(n.Name, rn.RelationshipName, StringComparison.Ordinal)) is { } navigation
                    && entities.TryGetValue(navigation.Target.TypeName, out var target))
                    CollectPolicyEdges(context, domain, rn.TargetProperty, target, entities, edges, visited);
                return;
            case OwnedAccess:
            case ParameterAccess:
                return;
            case AnyExpr any:
                CollectQuantifierEdges(context, domain, any.RelationshipName, any.Body, current, entities, edges, visited);
                return;
            case AllExpr all:
                CollectQuantifierEdges(context, domain, all.RelationshipName, all.Body, current, entities, edges, visited);
                return;
            case NoneExpr none:
                CollectQuantifierEdges(context, domain, none.RelationshipName, none.Body, current, entities, edges, visited);
                return;
            case CountExpr count:
                if (count.Body is not null)
                    CollectQuantifierEdges(context, domain, count.RelationshipName, count.Body, current, entities, edges, visited);
                return;
            case SumExpr:
            case Literal:
                return;
            default:
                foreach (var child in expr.Children.OfType<DomainExpression>())
                    CollectPolicyEdges(context, domain, child, current, entities, edges, visited);
                return;
        }
    }

    private static void CollectQuantifierEdges(
        AnalysisContext context,
        Domain domain,
        string relationshipName,
        DomainExpression body,
        Entity current,
        IReadOnlyDictionary<string, Entity> entities,
        List<(Node At, (string Entity, string Policy) Target)> edges,
        HashSet<Node> visited) {
        if (current.Navigations.FirstOrDefault(n =>
                string.Equals(n.Name, relationshipName, StringComparison.Ordinal)) is { } navigation
            && entities.TryGetValue(navigation.Target.TypeName, out var target))
            CollectPolicyEdges(context, domain, body, target, entities, edges, visited);
    }

    private static string? PolicyMemberRootName(DomainExpression expression) => expression switch {
        PropertyAccess property => property.Name,
        ParameterAccess parameter => parameter.Name,
        MemberAccess member => PolicyMemberRootName(member.Target),
        _ => null,
    };

    private static bool TryValidateCrossDomainMemberAccess(
        AnalysisContext context,
        DomainTypeLookupMetadata? lookup,
        MemberAccess member,
        Entity entity,
        Dictionary<string, Property> entityPropMap,
        Dictionary<string, Property>? parameterMap) {
        if (lookup is null) return false;
        var rootName = PolicyMemberRootName(member);
        if (rootName is null || entityPropMap.ContainsKey(rootName))
            return false;
        var direct = member.Target is PropertyAccess or ParameterAccess;
        if (!direct && member.Target is not MemberAccess)
            return false;
        var parameterTypes = parameterMap is null
            ? null
            : parameterMap.ToDictionary(pair => pair.Key, pair => pair.Value.Type.TypeName, StringComparer.Ordinal);
        var status = CrossDomainAccess.ResolveRoot(
            lookup.Domain, entity, parameterTypes, rootName, out var target, out var error);
        if (status is not (CrossDomainRootStatus.Resolved or CrossDomainRootStatus.UnsupportedImportedTarget))
            return false;
        if (status == CrossDomainRootStatus.UnsupportedImportedTarget) {
            ReportCrossDomainErrorOnce(context, member, error!);
            return true;
        }
        if (!direct) {
            ReportCrossDomainErrorOnce(context, member,
                "Cross-domain access supports only one direct field or policy read; nested member access is not supported. Use a single 'rel.Field' or 'rel.Policy' read or invoke an action.");
            return true;
        }
        if (!CrossDomainAccess.TryResolveMemberRead(target, member.MemberName, out var field, out var policy, out var readError)) {
            ReportCrossDomainErrorOnce(context, member, readError!);
            return true;
        }
        StampCrossDomainRead(context, lookup.Domain, member, target, field, policy);
        return true;
    }

    private static void ValidateCrossDomainPathRead(
        AnalysisContext context,
        DomainTypeLookupMetadata lookup,
        RelationshipNavigation navigation,
        CrossDomainAccessTarget target) {
        if (navigation.TargetProperty is not PropertyAccess leaf) {
            ReportCrossDomainErrorOnce(context, navigation,
                $"Cross-domain access '{navigation.RelationshipName}' supports only one direct field or policy read; nested hops are not supported. Use 'rel.Field' or 'rel.Policy'.");
            return;
        }
        if (!CrossDomainAccess.TryResolveMemberRead(target, leaf.Name, out var field, out var policy, out var error)) {
            ReportCrossDomainErrorOnce(context, navigation, error!);
            return;
        }
        StampCrossDomainRead(context, lookup.Domain, navigation, target, field, policy);
    }

    private static void StampCrossDomainRead(
        AnalysisContext context,
        Domain domain,
        Node node,
        CrossDomainAccessTarget target,
        ContractEntityField? field,
        string? policy) {
        context.SetMetadata(node, new CrossDomainMemberReadMetadata(target, field, policy));
        var model = DomainTypeModel.Of(context, domain);
        var type = field is not null ? model.Resolve(field.TypeName) : model.Resolve("Boolean");
        if (type.IsResolved)
            context.SetMetadata(node, new TypedExpressionMetadata(type));
    }

    private static void ReportCrossDomainErrorOnce(AnalysisContext context, Node node, string message) {
        if (context.Diagnostics.Any(diagnostic =>
                diagnostic.Severity == DiagnosticSeverity.Error && ReferenceEquals(diagnostic.Node, node)))
            return;
        context.ReportError(node, message, DomainModelDiagnosticCodes.CrossDomainAccess);
    }

    private static Dictionary<string, Property> BuildPropertyMap(Entity entity, AnalysisContext context) {
        var map = new Dictionary<string, Property>(StringComparer.Ordinal);
        var domain = context.GetTypeLookup()?.Domain;
        var properties = domain is not null
            ? DirectRelationshipFacts.GetProperties(domain, entity, context)
            : entity.Properties;

        foreach (var prop in properties) {
            map[prop.Name] = prop;
        }

        return map;
    }
}