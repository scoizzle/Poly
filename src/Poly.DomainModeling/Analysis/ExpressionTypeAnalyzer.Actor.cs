using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Meaning;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;

namespace Poly.DomainModeling.Analysis;

// The reserved actor expression root (#1504 D3/D4): actor type inference, member reads and comparisons.
internal sealed partial class ExpressionTypeAnalyzer {
    private static IReadOnlyList<Entity> ActorEntities(AnalysisContext context) =>
        context.GetTypeLookup()?.Domain.Types.OfType<Entity>()
            .Where(static entity => entity.Actor is not null)
            .ToList() ?? [];

    private static bool IsActorEntityName(AnalysisContext context, string? name) =>
        name is not null && EntityNamed(context, name)?.Actor is not null;

    /// <summary>Inside an actor entity's own policy body, <c>actor</c> is that actor entity (#1504 slice 5).</summary>
    private static string? PreferredActorEntity(Dictionary<string, string>? props) =>
        props is EntityScope { Entity.Actor: not null } scope ? scope.Entity.Name : null;

    private static bool UseActorRoot(DomainExpression expression) => expression switch {
        ActorReference => true,
        MemberAccess member => UseActorRoot(member.Target),
        _ => false,
    };

    /// <summary>
    /// Resolves the actor entity type for <paramref name="node"/>'s actor root from its explicit
    /// member (or comparison context), or the unique actor type when the context does not decide.
    /// Ambiguous or missing context is a positioned analysis error.
    /// </summary>
    private static string? ResolveActorEntity(
        AnalysisContext context, DomainExpression node, string? preferredActor, bool reportErrors, string? usage) {
        if (preferredActor is not null && IsActorEntityName(context, preferredActor))
            return preferredActor;
        var actors = ActorEntities(context);
        if (actors.Count == 1)
            return actors[0].Name;
        if (reportErrors)
            ReportActorError(context, node, actors.Count == 0
                ? $"'actor' cannot be used: the domain declares no actor type ({usage})."
                : $"'actor' type is ambiguous between actors {string.Join(", ", actors.Select(a => a.Name))} ({usage}); add an explicit typed context or reference a unique actor member.");
        return null;
    }

    private static void ReportActorError(AnalysisContext context, Node node, string message) {
        if (context.Diagnostics.Any(diagnostic =>
                diagnostic.Severity == DiagnosticSeverity.Error && ReferenceEquals(diagnostic.Node, node)))
            return;
        context.ReportError(node, message, DomainModelDiagnosticCodes.SemanticReferenceResolution);
    }

    private static IReadOnlyList<Entity> ActorsDeclaringMember(AnalysisContext context, string memberName) =>
        [.. ActorEntities(context).Where(actor =>
            actor.Properties.Any(property => string.Equals(property.Name, memberName, StringComparison.Ordinal))
            || actor.Navigations.Any(navigation => string.Equals(navigation.Name, memberName, StringComparison.Ordinal)))];

    /// <summary>
    /// Resolves an <c>actor.&lt;Member&gt;</c> chain, stamping <see cref="ActorMemberMetadata"/> on each
    /// member node for lowering, and returns its expression type.
    /// </summary>
    private bool TryHandleActorMemberAccess(
        AnalysisContext context,
        MemberAccess member,
        Dictionary<string, string>? props,
        Dictionary<string, string>? parameters,
        Dictionary<string, EnumType> enumTypes,
        bool reportErrors,
        out ExprType type) {
        type = ExprType.Unresolved;
        if (!UseActorRoot(member))
            return false;
        var preferredActor = PreferredActorEntity(props);

        // Build the member chain from the actor root outwards.
        var chain = new List<MemberAccess>();
        DomainExpression cursor = member;
        while (cursor is MemberAccess step) {
            chain.Add(step);
            cursor = step.Target;
        }
        chain.Reverse();

        if (context.GetMetadata<ActorMemberMetadata>(member) is { } cached) {
            type = CachedActorMemberType(context, cached, enumTypes);
            return true;
        }

        Entity? currentEntity = null;
        ActorMemberKind? firstKind = null;
        string? actorEntityName = null;
        var currentCanBeNull = false;
        for (var i = 0; i < chain.Count; i++) {
            var step = chain[i];
            var memberName = step.MemberName;
            if (i == 0) {
                if (string.Equals(memberName, "Id", StringComparison.Ordinal)) {
                    context.SetMetadata(step, new ActorMemberMetadata(null, null, ActorMemberKind.PrincipalId, memberName, RequiresResolvedActor: false));
                    type = TextFamily;
                    return true;
                }
                var actors = ActorsDeclaringMember(context, memberName);
                if (preferredActor is not null)
                    actors = [.. actors.Where(actor => string.Equals(actor.Name, preferredActor, StringComparison.Ordinal))];
                if (actors.Count == 0) {
                    if (reportErrors)
                        context.ReportError(step,
                            $"No actor type declares member '{memberName}'.",
                            DomainModelDiagnosticCodes.SemanticReferenceResolution);
                    return true;
                }
                if (actors.Count > 1) {
                    if (reportErrors)
                        context.ReportError(step,
                            $"Actor member '{memberName}' is ambiguous between actors {string.Join(", ", actors.Select(a => a.Name))}.",
                            DomainModelDiagnosticCodes.SemanticReferenceResolution);
                    return true;
                }
                var actor = actors[0];
                actorEntityName = actor.Name;
                var property = actor.Properties.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, memberName, StringComparison.Ordinal));
                if (property is not null) {
                    var isClaim = actor.Actor!.ClaimProperties.Contains(memberName, StringComparer.Ordinal);
                    firstKind = isClaim ? ActorMemberKind.Claim : ActorMemberKind.ActorProperty;
                    var propertyType = ResolveName(context, property.Type.TypeName, enumTypes);
                    type = isClaim
                        ? propertyType.AsOptional(true)
                        : propertyType.AsOptional(!EntityStructureAnalyzer.IsRequired(property));
                }
                else {
                    var navigation = actor.Navigations.First(candidate =>
                        string.Equals(candidate.Name, memberName, StringComparison.Ordinal));
                    firstKind = ActorMemberKind.ActorNavigation;
                    currentCanBeNull = !navigation.IsRequiredToOne();
                    currentEntity = EntityNamed(context, navigation.Target.TypeName);
                    type = currentEntity is null
                        ? ExprType.Unresolved
                        : ResolveName(context, currentEntity.Name, enumTypes).AsOptional(true);
                }
                context.SetMetadata(step, new ActorMemberMetadata(
                    actorEntityName,
                    actor.Name,
                    firstKind.Value,
                    memberName,
                    RequiresResolvedActor: firstKind.Value != ActorMemberKind.Claim,
                    TargetCanBeNull: firstKind.Value == ActorMemberKind.ActorNavigation && currentCanBeNull));
                if (i == chain.Count - 1)
                    return true;
                if (currentEntity is null) {
                    if (reportErrors)
                        context.ReportError(chain[i + 1],
                            $"Cannot read member '{chain[i + 1].MemberName}' from '{memberName}': it is not a navigation.",
                            DomainModelDiagnosticCodes.SemanticReferenceResolution);
                    return true;
                }
                continue;
            }

            if (currentEntity is null) {
                if (reportErrors)
                    context.ReportError(step,
                        $"Cannot read member '{memberName}' through actor member '{chain[i - 1].MemberName}'.",
                        DomainModelDiagnosticCodes.SemanticReferenceResolution);
                return true;
            }
            var relatedProperty = currentEntity.Properties.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, memberName, StringComparison.Ordinal));
            if (relatedProperty is not null) {
                context.SetMetadata(step, new ActorMemberMetadata(
                    actorEntityName, currentEntity.Name, ActorMemberKind.RelatedProperty, memberName,
                    RequiresResolvedActor: true, TargetCanBeNull: currentCanBeNull));
                type = ResolveName(context, relatedProperty.Type.TypeName, enumTypes)
                    .AsOptional(!EntityStructureAnalyzer.IsRequired(relatedProperty));
                return true;
            }
            var relatedNav = currentEntity.Navigations.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, memberName, StringComparison.Ordinal));
            if (relatedNav is not null) {
                context.SetMetadata(step, new ActorMemberMetadata(
                    actorEntityName, currentEntity.Name, ActorMemberKind.RelatedNavigation, memberName,
                    RequiresResolvedActor: true, TargetCanBeNull: currentCanBeNull));
                currentCanBeNull = currentCanBeNull || !relatedNav.IsRequiredToOne();
                currentEntity = EntityNamed(context, relatedNav.Target.TypeName);
                type = currentEntity is null
                    ? ExprType.Unresolved
                    : ResolveName(context, currentEntity.Name, enumTypes).AsOptional(true);
                continue;
            }
            if (reportErrors)
                context.ReportError(step,
                    $"'{memberName}' is not a member of entity '{currentEntity.Name}'.",
                    DomainModelDiagnosticCodes.SemanticReferenceResolution);
            return true;
        }
        return true;
    }

    private static ExprType CachedActorMemberType(
        AnalysisContext context, ActorMemberMetadata metadata, Dictionary<string, EnumType> enumTypes) {
        switch (metadata.Kind) {
            case ActorMemberKind.PrincipalId:
                return TextFamily;
            case ActorMemberKind.Claim:
            case ActorMemberKind.ActorProperty:
            case ActorMemberKind.RelatedProperty: {
                var entity = EntityNamed(context, metadata.TargetEntityName ?? metadata.ActorEntityName);
                if (entity is null) return ExprType.Unresolved;
                var property = entity.Properties.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, metadata.MemberName, StringComparison.Ordinal));
                if (property is null) return ExprType.Unresolved;
                var resolved = ResolveName(context, property.Type.TypeName, enumTypes);
                return metadata.Kind == ActorMemberKind.Claim
                    ? resolved.AsOptional(true)
                    : resolved.AsOptional(!EntityStructureAnalyzer.IsRequired(property));
            }
            case ActorMemberKind.ActorNavigation:
            case ActorMemberKind.RelatedNavigation: {
                var entity = EntityNamed(context, metadata.TargetEntityName ?? metadata.ActorEntityName);
                var navigation = entity?.Navigations.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, metadata.MemberName, StringComparison.Ordinal));
                return navigation is null
                    ? ExprType.Unresolved
                    : ResolveName(context, navigation.Target.TypeName, enumTypes).AsOptional(true);
            }
            default:
                return ExprType.Unresolved;
        }
    }

    /// <summary>
    /// Stamps own key/claim property reads inside an actor entity's policy bodies (#1504 slice 5)
    /// so lowering reads them with the actor member semantics: key is the principal subject id,
    /// a claim reads principal claims first and falls back to the stored row when the actor is stored.
    /// </summary>
    private static void StampActorSelfProperties(
        AnalysisContext context, Entity entity, ActorStorageMode storage, DomainExpression expression) {
        if (expression is PropertyAccess property) {
            if (context.GetMetadata<ActorSelfPropertyMetadata>(property) is not null
                || context.GetMetadata<PolicyReferenceMetadata>(property) is not null)
                return;
            var own = entity.Properties.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, property.Name, StringComparison.Ordinal));
            if (own is null)
                return;
            var isKey = string.Equals(own.Name, entity.Actor!.PrincipalKeyProperty, StringComparison.Ordinal);
            var isClaim = entity.Actor.ClaimProperties.Contains(own.Name, StringComparer.Ordinal);
            if (!isKey && !isClaim)
                return;
            context.SetMetadata(property, new ActorSelfPropertyMetadata(
                entity.Name, own.Name, isKey, isClaim, storage == ActorStorageMode.PrincipalOnly));
            return;
        }
        foreach (var child in expression.Children.OfType<DomainExpression>())
            StampActorSelfProperties(context, entity, storage, child);
    }

    /// <summary>Resolves the actor type of a bare <c>actor</c> comparison operand from the other operand or the unique actor.</summary>
    private string? ResolveActorComparisonOperand(
        AnalysisContext context,
        DomainExpression operand,
        DomainExpression other,
        Dictionary<string, string>? otherProps,
        Dictionary<string, string>? parameters,
        Dictionary<string, EnumType> enumTypes,
        bool reportErrors) {
        if (operand is not ActorReference actor)
            return null;
        var otherType = other is ActorReference
            ? ExprType.Unresolved
            : InferType(context, other, otherProps, parameters, enumTypes);
        var preferred = IsActorEntityName(context, otherType.DomainName) ? otherType.DomainName : null;
        var resolved = ResolveActorEntity(context, actor, preferred, reportErrors, "comparison");
        if (resolved is not null && context.GetMetadata<ActorReferenceMetadata>(actor) is null)
            context.SetMetadata(actor, new ActorReferenceMetadata(resolved));
        return resolved;
    }

    /// <summary>Stamps a bare <see cref="ActorReference"/> resolved from context or the unique actor.</summary>
    private static string? EnsureActorReference(
        AnalysisContext context, ActorReference actor, string? preferred, bool reportErrors) {
        if (context.GetMetadata<ActorReferenceMetadata>(actor) is { } cached)
            return cached.ActorEntityName;
        var resolved = ResolveActorEntity(context, actor, preferred, reportErrors, "expression");
        if (resolved is not null)
            context.SetMetadata(actor, new ActorReferenceMetadata(resolved));
        return resolved;
    }

    private static bool IsActorOperandType(AnalysisContext context, ExprType type) =>
        IsActorEntityName(context, type.DomainName);
}
