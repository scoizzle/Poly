// EffectAnalyzer partial: assign and write validation.
using Poly.DomainModeling.Ontology;

using Action = Poly.DomainModeling.Ontology.Action;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;

namespace Poly.DomainModeling.Analysis;

internal sealed partial class EffectAnalyzer {
    internal static void ReportCrossEntityMutation(
        AnalysisContext context, Node node, Entity owner, string relationshipName) {
        context.ReportError(
            node,
            $"Assign targets state reached through relationship '{relationshipName}', which belongs to another entity. " +
            $"Only '{owner.Name}' and its own actions, entry, exit and when blocks may assign its state; " +
            $"cross-entity access is read-only. Invoke an action on the other entity instead " +
            $"(e.g. 'invoke {relationshipName}.SomeAction'); in an exit block, move that work into an action — " +
            $"an exit block rejects 'invoke', 'create' and 'for … invoke' (DMEFF018).",
            DomainModelDiagnosticCodes.EffectCrossEntityMutation);
    }

    private static void ReportPeerBinderMutation(AnalysisContext context, Node node, string peerBinding) =>
        context.ReportError(
            node,
            $"Assign target starts with peer binder '{peerBinding}', the other entity in this when handler. " +
            "Peer fields are read-only here: use them only on the right-hand side (values, conditions, initializers). " +
            "Change the peer in its own actions or when blocks.",
            DomainModelDiagnosticCodes.EffectCrossEntityMutation);

    private static void ValidateAssign(
        AnalysisContext context, AssignEffect ae, Action? action, Entity entity, Domain domain, string? peerBinding) {
        // Only the owning entity's named behavior mutates its state. Entry, exit and
        // when blocks count as named behavior. Any other entity changes through
        // `invoke`; create-in, link and unlink are separate effects owned by the relationship.
        // In a when handler the path can instead start with the peer binder, which cannot be invoked.
        if (ae.Target is RelationshipNavigation nav) {
            if (string.Equals(nav.RelationshipName, peerBinding, StringComparison.Ordinal))
                ReportPeerBinderMutation(context, ae, nav.RelationshipName);
            else
                ReportCrossEntityMutation(context, ae, entity, nav.RelationshipName);
            return;
        }

        // The parser writes only a bare property here. Any other shape comes from a model
        // built through the API (an owned field, a parameter, a computed value) and cannot be
        // printed back as the same DSL, so it is an error rather than skipped.
        if (ae.Target is not PropertyAccess propAccess) {
            context.ReportError(
                ae,
                $"Assign target is not a property of entity '{entity.Name}'. " +
                "An assign writes one of the entity's own properties by name: 'assign <Property> to <value>'.",
                DomainModelDiagnosticCodes.EffectBinding);
            return;
        }

        var targetProp = DirectRelationshipFacts.TryGetProperty(domain, entity, propAccess.Name, context, out var foundTarget)
            ? foundTarget
            : null;

        if (targetProp is null) {
            var navigation = entity.Navigations.FirstOrDefault(n =>
                string.Equals(n.Name, propAccess.Name, StringComparison.Ordinal));
            if (navigation is not null) {
                ValidateActorNavigationStamp(context, ae, navigation, entity, domain, propAccess.Name);
                return;
            }
            context.ReportError(
                ae,
                $"Assign effect targets property '{propAccess.Name}' which does not exist on entity '{entity.Name}'.",
                DomainModelDiagnosticCodes.EffectBinding);
            return;
        }

        if (entity.Actor is { } actorMetadata
            && actorMetadata.ClaimProperties.Contains(targetProp.Name, StringComparer.Ordinal)) {
            context.ReportError(
                ae,
                $"Assign effect targets claim property '{targetProp.Name}' on actor '{entity.Name}': claim properties mirror the " +
                "host principal and are read-only to domain effects.",
                DomainModelDiagnosticCodes.ActorClaimReadOnly);
            return;
        }

        if (IsActorIdStamp(ae.Value))
            WarnScalarActorStamp(context, ae, entity, domain);

        if (targetProp.Constraints.Any(static c => c is PrefixedConstraint)) {
            context.ReportError(
                ae,
                $"Assign effect targets generated property '{targetProp.Name}': 'prefixed(...)' mints the value at create and it cannot be reassigned.",
                DomainModelDiagnosticCodes.EffectBinding);
            return;
        }

        if (targetProp.Constraints.Count == 0) return;

        // Every assign to a constrained property gets exactly ONE verdict, recorded once by
        // WriteRecorder (Q4): a literal, a bare parameter and every other value each reach it
        // through their own arm; the arms differ in how they decide, not in what they record.
        if (ae.Value is Literal lit) {
            ValidateLiteralAgainstConstraints(context, ae, lit.Value, targetProp, domain);
            return;
        }

        if (ae.Value is ParameterAccess pa && action is not null
            && action.Parameters.FirstOrDefault(p => string.Equals(p.Name, pa.Name, StringComparison.Ordinal))
                is { } sourceParam) {
            // Inline guards on an action parameter narrow its abstract value in the postcondition; let
            // the shared write-verification path judge a guarded parameter against the target.
            if (action.Policies.Any(p => p.IsInlineGuard && ExpressionMentions(p.Expression, sourceParam.Name))) {
                ValidateAssignedValue(context, domain, ae, entity, action, targetProp);
                return;
            }
            var tally = new WriteTally();
            ValidateParameterConstraintCompatibility(context, ae, sourceParam, targetProp, ref tally);

            // Also check DownstreamConstraintsMetadata if ConstraintPropagationAnalyzer has run
            var downstreamMeta = context.GetMetadata<DownstreamConstraintsMetadata>(sourceParam);
            if (downstreamMeta is not null) {
                ValidateDownstreamConstraints(context, ae, downstreamMeta.Constraints, targetProp, sourceParam, ref tally);
            }
            tally.Record(context, domain, ae, targetProp.Name);
            return;
        }

        // Any other value: the flow value is decided against every write-relevant constraint.
        ValidateAssignedValue(context, domain, ae, entity, action, targetProp);
    }

    /// <summary>
    /// #1504 D5: <c>assign Reviewer to actor</c> is legal only for a to-one, non-owned navigation
    /// whose target is an actor entity, with the bare <c>actor</c> expression as the value. The
    /// actor type comes from the navigation target, so a bare actor is unambiguous here.
    /// </summary>
    private static void ValidateActorNavigationStamp(
        AnalysisContext context, AssignEffect ae, Relationship navigation, Entity entity, Domain domain, string name) {
        if (navigation.Cardinality is not (RelationshipCardinality.OneToOne or RelationshipCardinality.ManyToOne)) {
            context.ReportError(
                ae,
                $"Assign effect targets '{name}', a collection navigation on entity '{entity.Name}': " +
                "only a to-one non-collection navigation to an actor entity may be stamped with an actor.",
                DomainModelDiagnosticCodes.EffectBinding);
            return;
        }
        if (navigation.SourceOwnsTarget) {
            context.ReportError(
                ae,
                $"Assign effect targets owned navigation '{name}' on entity '{entity.Name}': an owned part is written only by " +
                $"'create in {name}'; its owner is fixed.",
                DomainModelDiagnosticCodes.EffectBinding);
            return;
        }
        var target = domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, navigation.Target.TypeName, StringComparison.Ordinal));
        if (target?.Actor is null) {
            context.ReportError(
                ae,
                $"Assign effect targets '{name}', which is a relationship/navigation on entity '{entity.Name}', " +
                "not a scalar property. A navigation cannot be assigned directly; only a navigation to an actor entity " +
                $"may be stamped with 'assign {name} to actor'.",
                DomainModelDiagnosticCodes.EffectBinding);
            return;
        }
        if (ae.Value is not ActorReference actorReference) {
            context.ReportError(
                ae,
                $"Assign effect targets actor navigation '{name}' on entity '{entity.Name}': only the bare actor expression " +
                $"'assign {name} to actor' is supported; other right-hand sides are not actor references.",
                DomainModelDiagnosticCodes.EffectBinding);
            return;
        }
        if (context.GetMetadata<ActorReferenceMetadata>(actorReference) is null)
            context.SetMetadata(actorReference, new ActorReferenceMetadata(target.Name));
    }

    private static bool IsActorIdStamp(DomainExpression value) =>
        value is MemberAccess { MemberName: "Id", Target: ActorReference };

    /// <summary>
    /// #1504 D5: a scalar actor stamp stays supported but warns, naming the actor-navigation
    /// fix-it when the entity has one (or a generic navigation suggestion otherwise).
    /// </summary>
    private static void WarnScalarActorStamp(
        AnalysisContext context, AssignEffect ae, Entity entity, Domain domain) {
        var actorNavigations = entity.Navigations
            .Where(nav => nav.Cardinality is RelationshipCardinality.OneToOne or RelationshipCardinality.ManyToOne
                && !nav.SourceOwnsTarget
                && domain.Types.OfType<Entity>().Any(target =>
                    string.Equals(target.Name, nav.Target.TypeName, StringComparison.Ordinal)
                    && target.Actor is not null))
            .Select(nav => nav.Name)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var suggestion = actorNavigations.Count switch {
            1 => $"prefer 'assign {actorNavigations[0]} to actor'",
            > 1 => $"prefer a navigation stamp such as 'assign {actorNavigations[0]} to actor'",
            _ => "declare a to-one navigation to the actor entity and use 'assign <Navigation> to actor'",
        };
        context.ReportWarning(
            ae,
            $"Scalar actor stamp '{propName(ae)}' copies actor.Id; {suggestion} so the reference is a typed foreign key.",
            DomainModelDiagnosticCodes.ActorScalarStamp);

        static string propName(AssignEffect assign) =>
            assign.Target is PropertyAccess property ? property.Name : "<property>";
    }

    private static void ValidateLiteralAgainstConstraints(
        AnalysisContext context, Node errorNode, object? literalValue, Property targetProp, Domain domain) {
        var tally = new WriteTally();
        foreach (var constraint in targetProp.Constraints) {
            // `null` into an optional property is its absence, which every constraint admits (T-06).
            var verdict = literalValue is null && !EntityStructureAnalyzer.IsRequired(targetProp)
                ? ConstraintVerdict.Satisfied
                : ConstraintValidation.Evaluate(constraint, literalValue);
            if (verdict == ConstraintVerdict.Undecided) {
                ConstraintValidation.ReportUndecided(
                    context, errorNode, constraint, $"on property '{targetProp.Name}'");
                tally.Add(WriteVerdict.Unverified(UnverifiedReason.NonFlowCheckedKind, DomainModelDiagnosticCodes.ConstraintUndecided), constraint);
                continue;
            }
            tally.Add(verdict == ConstraintVerdict.Violated ? WriteVerdict.Violated : WriteVerdict.Satisfied, constraint);
            if (verdict == ConstraintVerdict.Violated) {
                var display = FormatValueForMessage(literalValue);
                context.ReportError(
                    errorNode,
                    $"Assigned value '{display}' violates constraint {ConstraintValidation.Describe(constraint)} " +
                    $"on property '{targetProp.Name}'.",
                    DomainModelDiagnosticCodes.EffectConstraintViolation);
            }
        }
        tally.Record(context, domain, errorNode, targetProp.Name);
    }

    private static void ValidateParameterConstraintCompatibility(
        AnalysisContext context, Node errorNode, Property sourceParam, Property targetProp, ref WriteTally tally) {
        // Check that the parameter's constraints don't allow values the property prohibits.
        // For each property constraint, check if any value allowed by the parameter would violate it.
        // We use a simple subsumption check: the parameter's range/length must be within the property's.
        foreach (var propConstraint in targetProp.Constraints) {
            // Find the matching constraint on the parameter (same type)
            var paramConstraint = sourceParam.Constraints
                .FirstOrDefault(c => c.GetType() == propConstraint.GetType());
            if (paramConstraint is null) {
                // Parameter has no constraint of this type — parameter could carry any value,
                // including ones that violate the property constraint.
                context.ReportWarning(
                    errorNode,
                    $"Parameter '{sourceParam.Name}' has no {ConstraintValidation.Describe(propConstraint)} constraint, " +
                    $"but flows to property '{targetProp.Name}' which requires " +
                    $"{ConstraintValidation.Describe(propConstraint)}. The parameter may carry values " +
                    $"that violate the property constraint.",
                    DomainModelDiagnosticCodes.EffectConstraintViolation);
                if (ConstraintValidation.IsWriteRelevant(propConstraint))
                    tally.Add(
                        WriteVerdict.Unverified(
                            UnverifiedReason.UnknownBound, DomainModelDiagnosticCodes.EffectConstraintViolation),
                        propConstraint);
                continue;
            }

            // Check parameter constraint does not exceed property constraint bounds
            if (!IsConstraintSubsumed(paramConstraint, propConstraint)) {
                context.ReportWarning(
                    errorNode,
                    $"Parameter '{sourceParam.Name}' has {ConstraintValidation.Describe(paramConstraint)} " +
                    $"which allows values outside property '{targetProp.Name}' constraint " +
                    $"{ConstraintValidation.Describe(propConstraint)}.",
                    DomainModelDiagnosticCodes.EffectConstraintViolation);
                if (ConstraintValidation.IsWriteRelevant(propConstraint))
                    tally.Add(
                        WriteVerdict.Unverified(
                            UnverifiedReason.PossibleViolation, DomainModelDiagnosticCodes.EffectConstraintViolation),
                        propConstraint);
            }
            else if (ConstraintValidation.IsWriteRelevant(propConstraint)) {
                tally.Add(WriteVerdict.Satisfied, propConstraint);
            }
        }
    }

    private static void ValidateDownstreamConstraints(
        AnalysisContext context, Node errorNode,
        IReadOnlyList<Constraint> downstreamConstraints, Property targetProp, Property sourceParam, ref WriteTally tally) {
        foreach (var dc in downstreamConstraints) {
            // Check if downstream constraint is compatible with target property constraints
            var matchingPropConstraint = targetProp.Constraints
                .FirstOrDefault(c => c.GetType() == dc.GetType());
            if (matchingPropConstraint is null) continue;

            if (!IsConstraintSubsumed(dc, matchingPropConstraint)) {
                context.ReportWarning(
                    errorNode,
                    $"Effect-chain constraint {ConstraintValidation.Describe(dc)} from parameter " +
                    $"'{sourceParam.Name}' exceeds property '{targetProp.Name}' constraint " +
                    $"{ConstraintValidation.Describe(matchingPropConstraint)}.",
                    DomainModelDiagnosticCodes.EffectConstraintViolation);
                if (ConstraintValidation.IsWriteRelevant(matchingPropConstraint))
                    tally.Add(
                        WriteVerdict.Unverified(
                            UnverifiedReason.PossibleViolation, DomainModelDiagnosticCodes.EffectConstraintViolation),
                        matchingPropConstraint);
            }
        }
    }

    private static bool ExpressionMentions(DomainExpression expression, string name) =>
        expression switch {
            PropertyAccess property => string.Equals(property.Name, name, StringComparison.Ordinal),
            ParameterAccess parameter => string.Equals(parameter.Name, name, StringComparison.Ordinal),
            _ => expression.Children.OfType<DomainExpression>().Any(child => ExpressionMentions(child, name)),
        };

    private static string FormatValueForMessage(object? value) => value switch {
        null => "<null>",
        string s => $"\"{s}\"",
        _ => value.ToString() ?? "?"
    };
}