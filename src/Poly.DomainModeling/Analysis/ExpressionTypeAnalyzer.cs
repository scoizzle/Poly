using Poly.DomainModeling.Ontology;

using Action = Poly.DomainModeling.Ontology.Action;
using Add = Poly.DomainModeling.Ontology.Add;
using And = Poly.DomainModeling.Ontology.And;
using Divide = Poly.DomainModeling.Ontology.Divide;
using Modulo = Poly.DomainModeling.Ontology.Modulo;
using Multiply = Poly.DomainModeling.Ontology.Multiply;
using Not = Poly.DomainModeling.Ontology.Not;
using OperatorKind = Poly.Introspection.OperatorKind;
using Or = Poly.DomainModeling.Ontology.Or;
using Subtract = Poly.DomainModeling.Ontology.Subtract;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology.Effects;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Contract;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Validate pack: expression type compatibility. The DSL previously had no type check
/// in parse or analysis — wrong-typed comparisons/assigns/arithmetic/defaults passed
/// analysis, the export then compile-failed (CSxxxx), and the runtime silently coerced
/// garbage (string → the constant 2, `Name + 5` dropping the operand, `assign Name to
/// true` storing the bag). This pass rejects the class at authoring time.
///
/// Checks, at the DSL-type-category level (Text/Number/Boolean/Date/Enum/Guid):
///  - comparison operands are compatible (and string literals against enum-typed
///    properties are valid members);
///  - arithmetic operands are numeric, or a date + a number (AddDays lowering);
///  - <c>not</c> operates on a Boolean;
///  - assign RHS is compatible with the target property;
///  - <c>default(...)</c> is compatible with the property type.
/// </summary>
internal sealed partial class ExpressionTypeAnalyzer : INodeAnalyzer {
    public const string Id = "DomainExpressionType";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [typeof(DirectRelationshipMetadata), typeof(DomainCatalogMetadata), typeof(DomainTypeLookupMetadata), typeof(RelationshipLookupMetadata)];
    public IReadOnlyList<Type> Produces => [typeof(DomainTypeModelMetadata), typeof(TypedExpressionMetadata), typeof(GuardComparisonMetadata), typeof(PolicyReferenceMetadata), typeof(CrossDomainMemberReadMetadata), typeof(MatchTypingMetadata), typeof(MatchTargetMetadata), typeof(PathRootMetadata), typeof(AssignedMemberConversionMetadata), typeof(ContractCallMetadata), typeof(ContractBoundaryMetadata), typeof(UntypedSitesMetadata)];

    private readonly ExpressionMeaning _meaning;
    private readonly ExpressionFormRegistry _forms;

    public ExpressionTypeAnalyzer(
        ExpressionMeaning? meaning = null,
        ExpressionFormRegistry? forms = null) {
        _meaning = meaning ?? ExpressionMeaning.Empty;
        _forms = forms ?? new ExpressionFormRegistry();
    }

    private DomainExpression RewriteLibraryIdent(DomainExpression expr) =>
        expr is PropertyAccess pa && _forms.TryRewriteIdent(pa.Name, out var claimed)
            ? claimed
            : expr;

    /// <summary>Marker: this call was already checked in this analysis run (#483).</summary>
    private sealed class CheckedCallMetadata : IAnalysisMetadata { }

    /// <summary>
    /// True the first time a call node is checked in this run: a <c>require</c> copy shares its
    /// policy's expression object, so the tree walk reaches one call node twice. The fact sits on
    /// the node in the run's own metadata store (<see cref="ContractCallResolver"/>'s idiom) — per
    /// analysis, never a static table or a field on the reused pass instance.
    /// </summary>
    private static bool FirstVisitOfCall(AnalysisContext context, FunctionCall call) {
        if (context.GetMetadata<CheckedCallMetadata>(call) is not null) return false;
        context.SetMetadata(call, new CheckedCallMetadata());
        return true;
    }

    public void Analyze(AnalysisContext context, Node node) {

        if (node is Domain domain) {
            context.SetMetadata(domain, new DomainTypeModelMetadata(
                new DomainTypeModel(domain, RuntimeAnalysisCache.Session(domain).TypeMaps, context.TypeSystem)));
            AnalyzeObservedFlows(context, domain);
            FunctionAnalysis.CheckDeclarations(context, domain);
            AnalyzeFunctionBodies(context, domain);
        }
        if (node is FunctionCall call && FirstVisitOfCall(context, call))
            FunctionAnalysis.CheckCall(context, call);
        if (node is Property property)
            FunctionAnalysis.CheckProperty(context, property);
        if (node is Entity entity)
            AnalyzeEntity(context, entity);

        this.AnalyzeChildren(context, node);
    }

    /// <summary>
    /// Each resolvable <see cref="ObservedFlow"/> is checked as an assign of the source property
    /// to the target (<see cref="CheckCompatible"/>). A mismatch is DMSEM003 on the target
    /// property; a matching allowance makes it a warning. Unresolvable paths are reported by
    /// <see cref="EffectAnalyzer"/>.
    /// </summary>
    private void AnalyzeObservedFlows(AnalysisContext context, Domain domain) {
        var flows = RuntimeAnalysisCache.Session(domain).ObservedFlows;
        if (flows.Count == 0)
            return;
        var enumTypes = ResolveEnums(context);
        foreach (var flow in flows) {
            var source = ObservedFlowChecks.Resolve(domain, flow.SourcePath, context);
            var target = ObservedFlowChecks.Resolve(domain, flow.TargetPath, context);
            if (source is null || target is null)
                continue;
            var props = DirectRelationshipFacts.GetProperties(domain, source.Value.Entity, context)
                .ToDictionary(p => p.Name, p => p.Type.TypeName, StringComparer.Ordinal);
            CheckCompatible(
                context, new PropertyAccess(source.Value.Property.Name), target.Value.Property.Type.TypeName,
                !EntityStructureAnalyzer.IsRequired(target.Value.Property), enumTypes, $"observed flow '{flow.SourcePath}' -> '{flow.TargetPath}'", props, parameters: null,
                report: message => context.ReportDiagnostic(
                    target.Value.Property,
                    ObservedFlowChecks.SeverityFor(
                        context, domain, target.Value.Property, DomainModelDiagnosticCodes.SemanticTypeCompatibility),
                    message,
                    DomainModelDiagnosticCodes.SemanticTypeCompatibility));
        }
    }

    /// <summary>
    /// Each function body is walked with its parameters as the scope and its type must be
    /// assignable to the declared return type (DMFUN006). A body or return type the analyzer
    /// cannot type is recorded for DMSEM006 (T-05b).
    /// </summary>
    private void AnalyzeFunctionBodies(AnalysisContext context, Domain domain) {
        var enumTypes = ResolveEnums(context);
        var noProps = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var function in domain.Functions) {
            var parameters = function.Parameters
                .GroupBy(p => p.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Type.TypeName, StringComparer.Ordinal);
            WalkExpression(context, function.Body, noProps, parameters, enumTypes);
            var returnName = function.ReturnType.TypeName;
            var returnType = ResolveName(context, returnName, enumTypes);
            var bodyType = InferLiteralAware(context, function.Body, returnName, enumTypes, noProps, parameters);
            if (!IsTyped(returnType)) {
                RequireTypedTarget(context, function, returnName);
                continue;
            }
            if (!IsTyped(bodyType)) {
                RequireTyped(context, function.Body, bodyType, function, noProps, parameters, enumTypes);
                continue;
            }
            // A function's return type is never optional: a `null` body or arm is refused (#606).
            if (AssignMismatch(function.Body, bodyType, returnType) is { } mismatch)
                context.ReportError(ReferenceEquals(mismatch.Where, function.Body) ? function : mismatch.Where,
                    $"Function '{function.Name}' body is '{Describe(mismatch.Source)}' but it is declared to return '{returnName}'.",
                    DomainModelDiagnosticCodes.FunctionReturnType);
            else
                WarnIntegerDivisionIntoDecimal(context, function.Body, returnType, noProps, parameters, enumTypes);
        }
    }

    // ── Entry points per entity ────────────────────────────────

    private void AnalyzeEntity(AnalysisContext context, Entity entity) {
        var enumTypes = ResolveEnums(context);
        var props = new EntityScope(entity, context);

        // default(...) on properties
        var effectiveProperties = EffectiveProperties(context, entity);
        foreach (var prop in effectiveProperties) {
            foreach (var dv in prop.Constraints.OfType<DefaultValueConstraint>()) {
                CheckDefault(context, dv.Expression, prop.Type.TypeName, !EntityStructureAnalyzer.IsRequired(prop), enumTypes, consumer: prop);
            }
        }

        // policies (entity, stage, action)
        // #483: a `require P` copy holds P's expression object, so one tree is walked twice and
        // would report twice. The set is per entity walk (the session re-runs this pass) and keyed
        // on the parameter scope, because an action's parameters change what a name infers to.
        var walked = new WalkedExpressions();
        foreach (var policy in entity.Policies)
            WalkPolicy(context, policy, props, null, enumTypes, walked);
        foreach (var stage in entity.Stages) {
            foreach (var policy in stage.Policies)
                WalkPolicy(context, policy, props, null, enumTypes, walked);
        }
        foreach (var action in entity.Actions)
            foreach (var policy in action.Policies)
                WalkPolicy(context, policy, props, ParamsOf(action), enumTypes, walked);
        foreach (var stage in entity.Stages)
            foreach (var action in stage.Actions)
                foreach (var policy in action.Policies)
                    WalkPolicy(context, policy, props, ParamsOf(action), enumTypes, walked);

        // effects (actions, entry/exit, subscriptions)
        foreach (var action in entity.Actions)
            CheckEffectTree(context, action.Effects, entity.Name, props, ParamsOf(action), enumTypes);
        foreach (var stage in entity.Stages) {
            foreach (var action in stage.Actions)
                CheckEffectTree(context, action.Effects, entity.Name, props, ParamsOf(action), enumTypes);
            CheckEffectTree(context, stage.OnEntryEffects, entity.Name, props, null, enumTypes);
            CheckEffectTree(context, stage.OnExitEffects, entity.Name, props, null, enumTypes);
            foreach (var sub in stage.Subscriptions)
                CheckEffectTree(context, sub.Effects, entity.Name, PeerScope(context, entity.Name, props, sub), null, enumTypes);
        }
        foreach (var sub in entity.Subscriptions)
            CheckEffectTree(context, sub.Effects, entity.Name, PeerScope(context, entity.Name, props, sub), null, enumTypes);
    }

    /// <summary>
    /// A policy body is walked, and its root is a condition: an optional Boolean there is stamped for lowering
    /// (<see cref="StampOptionalBoolean"/>). Every <c>require</c> copy shares the policy's expression, so it is one root.
    /// </summary>
    private void WalkPolicy(
        AnalysisContext context, Policy policy, Dictionary<string, string> props, Dictionary<string, string>? parameters,
        Dictionary<string, EnumType> enumTypes, WalkedExpressions walked) {
        // An authored message's placeholders (#1982) read the guard's own scope.
        foreach (var argument in policy.Message?.Arguments ?? []) {
            if (walked.Contains(argument.Value, parameters, props)) continue;
            WalkExpression(context, argument.Value, props, parameters, enumTypes, walked);
            // Stamped so FailureMessageAnalyzer can check the placeholder renders (scalar, format fits its type).
            var argumentType = InferType(context, argument.Value, props, parameters, enumTypes);
            if (argumentType.IsResolved && context.GetMetadata<TypedExpressionMetadata>(argument.Value) is null)
                context.SetMetadata(argument.Value, new TypedExpressionMetadata(argumentType));
        }
        if (walked.Contains(policy.Expression, parameters, props)) return;
        WalkExpression(context, policy.Expression, props, parameters, enumTypes, walked);
        var type = InferType(context, policy.Expression, props, parameters, enumTypes);
        if (IsTyped(type) && Family(type) is not TypeFamily.Boolean)
            Report(context, policy.Expression, policy.IsInlineGuard
                ? $"action require guard must be Boolean (got '{Describe(type)}')"
                : $"policy '{policy.Name}' body must be Boolean (got '{Describe(type)}')");
        StampOptionalBoolean(context, policy.Expression, type);
    }

    /// <summary>A subscription's effects read its peer binder (<c>when Rel Stage as o</c>) as the relationship's target.</summary>
    private static Dictionary<string, string> PeerScope(
        AnalysisContext context, string entityName, Dictionary<string, string> props, StageSubscription subscription) {
        if (subscription.PeerBinding is not { Length: > 0 } binder)
            return props;
        var targetTypeName = ResolveRelationshipTargetTypeName(context, entityName, subscription.RelationshipName);
        var domain = context.GetTypeLookup()?.Domain;
        var owner = domain?.Types.OfType<Entity>().FirstOrDefault(entity =>
            string.Equals(entity.Name, entityName, StringComparison.Ordinal));
        if (domain is not null && owner is not null
            && owner.Navigations.FirstOrDefault(navigation =>
                string.Equals(navigation.Name, subscription.RelationshipName, StringComparison.Ordinal)) is { } relationship
            && DirectRelationshipFacts.TryResolveTarget(domain, relationship, out var contract, out var key)) {
            var surface = contract.EntitySurfaces.FirstOrDefault(candidate =>
                string.Equals(candidate.Entity, key.Entity, StringComparison.Ordinal));
            if (surface is not null) {
                string? derivedName = null;
                if (DirectRelationshipFacts.TryResolveDerivedKey(domain, relationship, context, out var derived))
                    derivedName = derived.Property.Name;
                var target = new CrossDomainAccessTarget(
                    key.Entity,
                    contract,
                    key,
                    surface,
                    CrossDomainAccessSourceKind.Relationship,
                    relationship.Name,
                    derivedName,
                    null,
                    key.KeyFields);
                return WithBinder(props, binder, targetTypeName ?? key.Entity, target);
            }
        }
        return WithBinder(props, binder, targetTypeName);
    }

    private static Dictionary<string, string>? ParamsOf(Action action) =>
        action.Parameters.Count > 0
            ? action.Parameters.ToDictionary(p => p.Name, p => p.Type.TypeName, StringComparer.Ordinal)
            : null;

    /// <summary>
    /// Policy expressions already walked for this entity, per parameter scope (#483). A
    /// <c>require</c> copy shares its policy's expression object, so one tree is reachable by two
    /// paths; the scope is part of the key because an action's parameters can change how a name
    /// infers, and a finding is deduped only when the context is the same.
    /// </summary>
    private sealed class WalkedExpressions {
        private readonly Dictionary<string, HashSet<Node>> _byScope = new(StringComparer.Ordinal);

        public bool Contains(
            DomainExpression expr, Dictionary<string, string>? parameters, Dictionary<string, string> props) =>
            _byScope.TryGetValue(ScopeOf(expr, parameters, props), out var seen) && seen.Contains(expr);

        public bool TryEnter(
            DomainExpression expr, Dictionary<string, string>? parameters, Dictionary<string, string> props) {
            var scope = ScopeOf(expr, parameters, props);
            if (!_byScope.TryGetValue(scope, out var seen))
                _byScope[scope] = seen = new HashSet<Node>(ReferenceEqualityComparer.Instance);
            return seen.Add(expr);
        }

        /// <summary>
        /// The parameters this expression reads, minus the entity's own properties. A parameter the
        /// policy never names cannot change what it infers, so it must not open a second scope; a
        /// name the entity declares stays a property whatever the action calls its parameter.
        /// </summary>
        private static string ScopeOf(
            DomainExpression expr, Dictionary<string, string>? parameters, Dictionary<string, string> props) {
            if (parameters is null || parameters.Count == 0) return "";
            return string.Join('\u001f', NamesRead(expr)
                .Where(name => parameters.ContainsKey(name) && !props.ContainsKey(name))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .Select(name => $"{name}:{parameters[name]}"));
        }

        /// <summary>Every name read through a property or parameter access, call arguments included.</summary>
        private static IEnumerable<string> NamesRead(DomainExpression expr) {
            if (expr is PropertyAccess or ParameterAccess) yield return NameOf(expr);
            foreach (var child in expr.Children.OfType<DomainExpression>())
                foreach (var name in NamesRead(child))
                    yield return name;
        }

        private static string NameOf(DomainExpression expr) => expr switch {
            PropertyAccess property => property.Name,
            ParameterAccess parameter => parameter.Name,
            _ => "",
        };
    }

    private static Dictionary<string, EnumType> ResolveEnums(AnalysisContext context) {
        var lookup = context.GetTypeLookup();
        if (lookup is null) return new(StringComparer.Ordinal);
        return new Dictionary<string, EnumType>(DomainEnums.ByName(lookup.Domain), StringComparer.Ordinal);
    }

    // ── Effects ─────────────────────────────────────────────────

    private void CheckEffectTree(
        AnalysisContext context,
        IEnumerable<Effect> effects,
        string callerEntityName,
        Dictionary<string, string> props,
        Dictionary<string, string>? parameters,
        Dictionary<string, EnumType> enumTypes) {
        foreach (var effect in effects)
            CheckEffect(context, effect, callerEntityName, props, parameters, enumTypes);
    }

    private void CheckEffect(
        AnalysisContext context,
        Effect effect,
        string callerEntityName,
        Dictionary<string, string> props,
        Dictionary<string, string>? parameters,
        Dictionary<string, EnumType> enumTypes) {
        switch (effect) {
            case AssignEffect assign:
                if (assign.Target is PropertyAccess target) {
                    // A navigation stamp `assign Reviewer to actor` types the bare actor from the
                    // navigation's actor target (#1504 D5), before the walk checks the RHS.
                    var navTarget = EntityNamed(context, callerEntityName)?.Navigations
                        .FirstOrDefault(nav => string.Equals(nav.Name, target.Name, StringComparison.Ordinal));
                    if (navTarget is not null) {
                        if (assign.Value is ActorReference actorRef
                            && EntityNamed(context, navTarget.Target.TypeName)?.Actor is not null
                            && context.GetMetadata<ActorReferenceMetadata>(actorRef) is null)
                            context.SetMetadata(actorRef, new ActorReferenceMetadata(navTarget.Target.TypeName));
                        WalkExpression(context, assign.Value, props, parameters, enumTypes);
                        break;
                    }
                    var targetType = ResolvePropertyType(target.Name, props, parameters);
                    if (targetType is not null) {
                        StampSite(context, assign.Value, CheckSite.Assign, targetType);
                        CheckCompatible(context, assign.Value, targetType, IsOptionalProperty(target.Name, props), enumTypes,
                            $"assign to property '{target.Name}'", props, parameters, consumer: assign);
                    }
                }
                WalkExpression(context, assign.Value, props, parameters, enumTypes);
                _meaning.TryAdviseAssignConversion(context, assign,
                    new ExpressionTypeCheckScope(props, parameters, enumTypes));
                break;
            case ConditionalEffect cond:
                WalkExpression(context, cond.Condition, props, parameters, enumTypes);
                CheckIfConditionEnumParameterText(context, cond.Condition, props, parameters, enumTypes);
                var condType = InferType(context, cond.Condition, props, parameters, enumTypes);
                if (!IsTyped(condType))
                    RequireTyped(context, cond.Condition, condType, cond, props, parameters, enumTypes);
                else if (Family(condType) is not TypeFamily.Boolean)
                    Report(context, cond.Condition,
                        $"if-condition must be Boolean (got '{Describe(condType)}')");
                StampOptionalBoolean(context, cond.Condition, condType);
                CheckEffectTree(context, cond.ThenEffects, callerEntityName, props, parameters, enumTypes);
                if (cond.ElseEffects is { } elseEffects)
                    CheckEffectTree(context, elseEffects, callerEntityName, props, parameters, enumTypes);
                break;
            case CompositeEffect composite:
                CheckEffectTree(context, composite.Effects, callerEntityName, props, parameters, enumTypes);
                break;
            case CreateEntityInstance create:
                CheckCreateInitializers(context, callerEntityName, create.Type.TypeName, create.Initializers,
                    props, parameters, enumTypes);
                break;
            case CreateEntityInRelationshipEffect createIn:
                CheckCreateInitializers(context, callerEntityName,
                    ResolveRelationshipTargetTypeName(context, callerEntityName, createIn.RelationshipName),
                    createIn.Initializers, props, parameters, enumTypes);
                break;
            case InvokeActionEffect invoke:
                CheckInvokeArgumentTypes(context, callerEntityName, invoke.TargetRelationship,
                    binderName: null, invoke.ActionName, invoke.ParameterBindings, props, parameters, enumTypes,
                    invokeEffect: invoke);
                break;
            case ForEachEffect fe:
                // The body is checked in the caller's scope. The `where` clause is
                // binder-typed against the iterated relationship's target entity (#455 F4):
                // a non-Boolean `where` lowers but cannot compile.
                var iterated = ResolveRelationshipTargetTypeName(context, callerEntityName, fe.RelationshipName);
                var loopScope = WithBinder(props, fe.BinderName, iterated);
                if (fe.Where is { } where) {
                    WalkExpression(context, where, loopScope, parameters, enumTypes);
                    var whereType = InferType(context, where, loopScope, parameters, enumTypes);
                    if (!IsTyped(whereType))
                        RequireTyped(context, where, whereType, fe, loopScope, parameters, enumTypes);
                    else if (Family(whereType) is not TypeFamily.Boolean)
                        Report(context, where,
                            $"'for' where condition must be Boolean (got '{Describe(whereType)}')");
                    StampOptionalBoolean(context, where, whereType);
                }
                CheckEffectTree(context, fe.Body, callerEntityName, loopScope, parameters, enumTypes);
                break;
            case ForEachInvokeEffect efe:
                CheckInvokeArgumentTypes(context, callerEntityName, efe.RelationshipName,
                    binderName: efe.BinderName, efe.ActionName, efe.ParameterBindings, props, parameters, enumTypes);
                break;
        }
    }

    /// <summary>
    /// Type-checks invoke / for-fan-out argument bindings against the callee action's
    /// declared parameter types (discovery round5 F7): a Text expression bound to a
    /// Number parameter (invoke line.Mark(amount: line Status)) previously passed
    /// analysis and broke the export at compile (CS1503). Mirrors assign-RHS checking.
    /// </summary>
    private void CheckInvokeArgumentTypes(
        AnalysisContext context,
        string callerEntityName,
        string? relationshipName,
        string? binderName,
        string actionName,
        IReadOnlyList<PropertyBinding> bindings,
        Dictionary<string, string> callerProps,
        Dictionary<string, string>? parameters,
        Dictionary<string, EnumType> enumTypes,
        InvokeActionEffect? invokeEffect = null) {
        if (bindings.Count == 0) return;
        var calleeParams = ResolveActionParameterTypes(
            context, callerEntityName, relationshipName, actionName, parameters, invokeEffect);
        if (calleeParams is null) return; // unresolvable callee — other passes report shape errors
        // A binder-rooted argument (for lines as line invoke line.Mark(amount: line Qty + 1)) reads the binder as
        // the iterated relationship's target entity.
        var scope = binderName is null
            ? callerProps
            : WithBinder(callerProps, binderName, ResolveRelationshipTargetTypeName(context, callerEntityName, relationshipName!));
        foreach (var binding in bindings) {
            if (calleeParams.TryGetValue(binding.PropertyName, out var paramType)) {
                var inferred = InferLiteralAware(context, binding.Expression, paramType, enumTypes, scope, parameters);
                var target = ResolveName(context, paramType, enumTypes);
                if (!IsTyped(target))
                    RequireTypedTarget(context, binding, paramType);
                else if (!IsTyped(inferred))
                    RequireTyped(context, binding.Expression, inferred, binding, scope, parameters, enumTypes);
                // A parameter is never optional: a `null` argument or arm is refused (#606).
                else if (AssignMismatch(binding.Expression, inferred, target) is { } mismatch) {
                    Report(context, mismatch.Where,
                        $"type mismatch in argument '{binding.PropertyName}' of invoke '{actionName}': " +
                        $"cannot assign '{Describe(mismatch.Source)}' to '{paramType}'");
                }
                else
                    WarnIntegerDivisionIntoDecimal(context, binding.Expression, target, scope, parameters, enumTypes);
            }
            WalkExpression(context, binding.Expression, scope, parameters, enumTypes);
        }
    }

    private static string? ResolveCalleeEntityName(
        AnalysisContext context, string callerEntityName, string? relationshipName) {
        if (relationshipName is null) return callerEntityName;
        return ResolveRelationshipTargetTypeName(context, callerEntityName, relationshipName);
    }

    /// <summary>
    /// Resolves the callee action's parameter name → type map. Self-invoke
    /// (relationshipName null) targets the caller entity; cross-entity invoke resolves
    /// the relationship's target entity. Stage-scoped actions are included.
    /// </summary>
    private static Dictionary<string, string>? ResolveActionParameterTypes(
        AnalysisContext context,
        string callerEntityName,
        string? relationshipName,
        string actionName,
        Dictionary<string, string>? parameters,
        InvokeActionEffect? invokeEffect = null) {
        var lookup = context.GetTypeLookup();
        if (lookup?.Domain is not { } domain) return null;

        if (invokeEffect is not null
            && context.GetMetadata<CrossDomainInvokeMetadata>(invokeEffect) is { } crossDomain) {
            return crossDomain.Action.Parameters.Count > 0
                ? crossDomain.Action.Parameters.ToDictionary(p => p.Name, p => p.TypeName, StringComparer.Ordinal)
                : null;
        }

        if (relationshipName is not null) {
            var caller = domain.Types.OfType<Entity>().FirstOrDefault(entity =>
                string.Equals(entity.Name, callerEntityName, StringComparison.Ordinal));
            if (caller is not null
                && CrossDomainAccess.ResolveRoot(domain, caller, parameters, relationshipName,
                    out var target, out _) == CrossDomainRootStatus.Resolved
                && CrossDomainAccess.TryResolvePublicAction(target, actionName, out var crossAction, out _)) {
                return crossAction.Parameters.Count > 0
                    ? crossAction.Parameters.ToDictionary(p => p.Name, p => p.TypeName, StringComparer.Ordinal)
                    : null;
            }
        }

        var calleeEntityName = ResolveCalleeEntityName(context, callerEntityName, relationshipName);
        if (calleeEntityName is null) return null;

        var calleeEntity = domain.Types.OfType<Entity>()
            .FirstOrDefault(e => string.Equals(e.Name, calleeEntityName, StringComparison.Ordinal));
        if (calleeEntity is null) return null;
        var action = calleeEntity.Actions.FirstOrDefault(a => string.Equals(a.Name, actionName, StringComparison.Ordinal))
            ?? calleeEntity.Stages.SelectMany(s => s.Actions)
                .FirstOrDefault(a => string.Equals(a.Name, actionName, StringComparison.Ordinal));
        if (action is null || action.Parameters.Count == 0) return null;
        return action.Parameters.ToDictionary(p => p.Name, p => p.Type.TypeName, StringComparer.Ordinal);
    }

    /// <summary>
    /// Type-checks <c>create</c>/<c>create in</c> initializers against the TARGET
    /// entity's property types (discovery round5 F4): a non-member enum literal
    /// (create in bins { Status: "Bogus" }) previously passed analysis and broke the
    /// export at compile (CS1503). Mirrors the assign-RHS compatibility check.
    /// </summary>
    private void CheckCreateInitializers(
        AnalysisContext context,
        string callerEntityName,
        string? targetEntityTypeName,
        IReadOnlyList<PropertyBinding> initializers,
        Dictionary<string, string> callerProps,
        Dictionary<string, string>? parameters,
        Dictionary<string, EnumType> enumTypes) {
        if (targetEntityTypeName is null) {
            foreach (var init in initializers) {
                CheckCreateInitializerNames(context, callerEntityName, init.Expression, null, callerProps, parameters, enumTypes);
                WalkExpression(context, init.Expression, callerProps, parameters, enumTypes);
            }
            return;
        }
        var targetProps = ResolveEntityProps(context, targetEntityTypeName);
        foreach (var init in initializers) {
            string? targetType = null;
            if (targetProps is not null
                && targetProps.TryGetValue(init.PropertyName, out var resolvedTarget)) {
                targetType = resolvedTarget;
                StampSite(context, init.Expression, CheckSite.Assign, targetType);
                CheckCompatible(context, init.Expression, targetType, IsOptionalProperty(init.PropertyName, targetProps), enumTypes,
                    $"create initializer for property '{init.PropertyName}'", callerProps, parameters, consumer: init);
            }
            CheckCreateInitializerNames(context, callerEntityName, init.Expression, targetType, callerProps, parameters, enumTypes);
            WalkExpression(context, init.Expression, callerProps, parameters, enumTypes);
        }
    }

    /// <summary>
    /// A bare name in a create initializer binds to the action owner. If the same name is also an
    /// action parameter, the reference is ambiguous: fail closed at the name instead of silently
    /// picking one meaning.
    /// </summary>
    private static void CheckCreateInitializerNames(
        AnalysisContext context,
        string callerEntityName,
        DomainExpression expression,
        string? targetType,
        Dictionary<string, string> callerProps,
        Dictionary<string, string>? parameters,
        Dictionary<string, EnumType> enumTypes) {
        // A quantifier body's bare names bind to the quantified element (the relationship target),
        // not to the action owner or its parameters, so the owner/parameter ambiguity rule does not apply.
        if (expression is AnyExpr or AllExpr or NoneExpr or CountExpr)
            return;
        if (expression is PropertyAccess property
            && context.GetMetadata<PolicyReferenceMetadata>(property) is null) {
            var name = property.Name;
            var owner = context.GetTypeLookup()?.Types.TryGetValue(callerEntityName, out var callerType) == true
                ? callerType as Entity
                : null;
            var hasOwnerMember = callerProps.ContainsKey(name)
                || owner?.Navigations.Any(navigation => string.Equals(navigation.Name, name, StringComparison.Ordinal)) == true;
            var hasParameter = parameters?.ContainsKey(name) == true;
            if (hasOwnerMember && hasParameter) {
                context.ReportError(
                    property,
                    $"Create initializer value '{name}' is ambiguous: it is both an action parameter and a member of " +
                    $"entity '{callerEntityName}'. Rename the parameter or the member.",
                    DomainModelDiagnosticCodes.AmbiguousGuardName);
                return;
            }
        }
        foreach (var child in expression.Children.OfType<DomainExpression>())
            CheckCreateInitializerNames(context, callerEntityName, child, targetType, callerProps, parameters, enumTypes);
    }

    private static string? ResolveRelationshipTargetTypeName(
        AnalysisContext context, string callerEntityName, string relationshipName) {
        var lookup = context.GetRelationshipLookup();
        return lookup is not null
            && lookup.TryGetRelationship(callerEntityName, relationshipName, out var relationship)
            ? relationship.Target.TypeName
            : null;
    }

    private static Dictionary<string, string>? ResolveEntityProps(AnalysisContext context, string entityTypeName) {
        // Catalog lookup (name → type) — no linear domain.Types scan (round5 F7).
        var lookup = context.GetTypeLookup();
        if (lookup is null || !lookup.Types.TryGetValue(entityTypeName, out var type) || type is not Entity entity)
            return null;
        return new EntityScope(entity, context);
    }

    private static IReadOnlyList<Property> EffectiveProperties(AnalysisContext context, Entity entity) {
        if (context.GetTypeLookup()?.Domain is { } domain)
            return DirectRelationshipFacts.GetProperties(domain, entity, context);
        return entity.Properties;
    }

    // ── Cross-domain direct member access ──────────────────────

    private static string? MemberAccessRootName(DomainExpression expression) => expression switch {
        PropertyAccess property => property.Name,
        ParameterAccess parameter => parameter.Name,
        MemberAccess member => MemberAccessRootName(member.Target),
        _ => null,
    };

    private static bool IsLocalScopeShadow(
        Dictionary<string, string>? props, Dictionary<string, string>? parameters, string rootName) {
        if (props is EntityScope scope && scope.Binders.ContainsKey(rootName))
            return true;
        return props?.ContainsKey(rootName) == true && parameters?.ContainsKey(rootName) != true;
    }

    private static CrossDomainRootStatus ResolveCrossDomainRoot(
        AnalysisContext context,
        Dictionary<string, string>? props,
        Dictionary<string, string>? parameters,
        string rootName,
        out CrossDomainAccessTarget? target,
        out string? error) {
        target = null;
        error = null;
        if (context.GetTypeLookup()?.Domain is not { } domain || props is not EntityScope scope)
            return CrossDomainRootStatus.NotCrossDomain;
        if (scope.CrossDomainBinders.TryGetValue(rootName, out var binderTarget)) {
            if (binderTarget.Surface is null) {
                error = $"Imported entity '{binderTarget.Entity}' from contract '{binderTarget.Contract.Name}' exports no direct-call surface; cannot read '{rootName}'.";
                return CrossDomainRootStatus.UnsupportedImportedTarget;
            }
            target = binderTarget;
            return CrossDomainRootStatus.Resolved;
        }
        if (IsLocalScopeShadow(props, parameters, rootName))
            return CrossDomainRootStatus.NotCrossDomain;
        var status = CrossDomainAccess.ResolveRoot(domain, scope.Entity, parameters, rootName, out var resolved, out error);
        if (status is CrossDomainRootStatus.Resolved or CrossDomainRootStatus.UnsupportedImportedTarget)
            target = resolved;
        return status;
    }

    private static CrossDomainRootStatus ResolveCrossDomainMemberAccessRoot(
        AnalysisContext context,
        MemberAccess member,
        Dictionary<string, string>? props,
        Dictionary<string, string>? parameters,
        out CrossDomainAccessTarget? target,
        out bool direct,
        out string? error) {
        target = null;
        direct = false;
        error = null;
        var rootName = MemberAccessRootName(member);
        if (rootName is null)
            return CrossDomainRootStatus.NotCrossDomain;
        direct = member.Target is PropertyAccess or ParameterAccess;
        return ResolveCrossDomainRoot(context, props, parameters, rootName, out target, out error);
    }

    private bool TryHandleCrossDomainMemberAccess(
        AnalysisContext context,
        MemberAccess member,
        Dictionary<string, string>? props,
        Dictionary<string, string>? parameters,
        Dictionary<string, EnumType> enumTypes,
        bool reportErrors,
        out ExprType type) {
        type = ExprType.Unresolved;
        var status = ResolveCrossDomainMemberAccessRoot(
            context, member, props, parameters, out var target, out var direct, out var error);
        if (status is not (CrossDomainRootStatus.Resolved or CrossDomainRootStatus.UnsupportedImportedTarget))
            return false;
        if (status == CrossDomainRootStatus.UnsupportedImportedTarget) {
            if (reportErrors) ReportCrossDomainOnce(context, member, error!);
            return true;
        }
        if (!direct) {
            if (reportErrors)
                ReportCrossDomainOnce(context, member,
                    "Cross-domain access supports only one direct field or policy read; nested member access is not supported. Use a single 'rel.Field' or 'rel.Policy' read or invoke an action.");
            return true;
        }
        if (!CrossDomainAccess.TryResolveMemberRead(target!, member.MemberName, out var field, out var policy, out var readError)) {
            if (reportErrors) ReportCrossDomainOnce(context, member, readError!);
            return true;
        }
        type = CompleteCrossDomainMemberRead(context, member, target!, field, policy, enumTypes);
        return true;
    }

    private static CrossDomainRootStatus ResolveCrossDomainNavigationRoot(
        AnalysisContext context,
        RelationshipNavigation navigation,
        Dictionary<string, string>? props,
        Dictionary<string, string>? parameters,
        out CrossDomainAccessTarget? target,
        out string? error) =>
        ResolveCrossDomainRoot(context, props, parameters, navigation.RelationshipName, out target, out error);

    private bool TryHandleCrossDomainNavigation(
        AnalysisContext context,
        RelationshipNavigation navigation,
        Dictionary<string, string>? props,
        Dictionary<string, string>? parameters,
        Dictionary<string, EnumType> enumTypes,
        bool reportErrors,
        out ExprType type) {
        type = ExprType.Unresolved;
        var status = ResolveCrossDomainNavigationRoot(
            context, navigation, props, parameters, out var target, out var error);
        if (status is not (CrossDomainRootStatus.Resolved or CrossDomainRootStatus.UnsupportedImportedTarget))
            return false;
        if (status == CrossDomainRootStatus.UnsupportedImportedTarget) {
            if (reportErrors) ReportCrossDomainOnce(context, navigation, error!);
            return true;
        }
        if (navigation.TargetProperty is not PropertyAccess leaf) {
            if (reportErrors)
                ReportCrossDomainOnce(context, navigation,
                    $"Cross-domain access '{navigation.RelationshipName}' supports only one direct field or policy read; nested hops are not supported. Use 'rel.Field' or 'rel.Policy'.");
            return true;
        }
        if (!CrossDomainAccess.TryResolveMemberRead(target!, leaf.Name, out var field, out var policy, out var readError)) {
            if (reportErrors) ReportCrossDomainOnce(context, navigation, readError!);
            return true;
        }
        type = CompleteCrossDomainMemberRead(context, navigation, target!, field, policy, enumTypes);
        return true;
    }

    private static ExprType CompleteCrossDomainMemberRead(
        AnalysisContext context,
        Node node,
        CrossDomainAccessTarget target,
        ContractEntityField? field,
        string? policy,
        Dictionary<string, EnumType> enumTypes) {
        var type = field is not null
            ? ResolveName(context, field.TypeName, enumTypes)
            : BooleanFamily;
        context.SetMetadata(node, new CrossDomainMemberReadMetadata(target, field, policy));
        if (type.IsResolved)
            context.SetMetadata(node, new TypedExpressionMetadata(type));
        return type;
    }

    private static void ReportCrossDomainOnce(AnalysisContext context, Node node, string message) {
        if (context.Diagnostics.Any(diagnostic =>
                diagnostic.Severity == DiagnosticSeverity.Error && ReferenceEquals(diagnostic.Node, node)))
            return;
        context.ReportError(node, message, DomainModelDiagnosticCodes.CrossDomainAccess);
    }

    // ── Expressions ─────────────────────────────────────────────

    private void WalkExpression(
        AnalysisContext context,
        DomainExpression expr,
        Dictionary<string, string> props,
        Dictionary<string, string>? parameters,
        Dictionary<string, EnumType> enumTypes,
        WalkedExpressions? walked = null) {
        if (walked is not null && !walked.TryEnter(expr, parameters, props)) return;
        switch (expr) {
            case PropertyAccess pa:
                StampPolicyReference(context, pa, props);
                _meaning.Checks.TryCheck(context, expr, CheckScope(context, expr, props, parameters, enumTypes));
                return;
            case QualifiedPolicyReference:
                return;
            case ActorReference actor:
                EnsureActorReference(context, actor, preferred: PreferredActorEntity(props), reportErrors: true);
                return;
            case ActorHasRole:
                return;
            case MemberAccess ma: {
                if (UseActorRoot(ma)) {
                    TryHandleActorMemberAccess(context, ma, props, parameters, enumTypes, reportErrors: true, out _);
                    return;
                }
                if (TryHandleCrossDomainMemberAccess(
                        context, ma, props, parameters, enumTypes, reportErrors: true, out _))
                    return;
                var targetType = InferType(context, ma.Target, props, parameters, enumTypes);
                if (FindValueType(context, targetType.DomainName) is { } valueType
                    && !valueType.Properties.Any(candidate =>
                        string.Equals(candidate.Name, ma.MemberName, StringComparison.Ordinal)))
                    context.ReportError(ma,
                        $"'{ma.MemberName}' is not a member of value type '{valueType.Name}'.",
                        DomainModelDiagnosticCodes.SemanticReferenceResolution);
                WalkExpression(context, ma.Target, props, parameters, enumTypes, walked);
                return;
            }
            case Comparison cmp:
                CheckComparison(context, cmp, props, parameters, enumTypes);
                return; // operands already checked
            case Add add:
                StampBinary(context, add, OperatorKind.Add, add.Left, add.Right, props, parameters, enumTypes);
                CheckArithmetic(context, add, add.Left, add.Right, props, parameters, enumTypes, allowTextConcat: true);
                return;
            case Subtract sub:
                if (sub.Left is PropertyAccess && sub.Right is PropertyAccess) {
                    var leftType = InferType(context, sub.Left, props, parameters, enumTypes);
                    var rightType = InferType(context, sub.Right, props, parameters, enumTypes);
                    // Same-family date minus date is a difference, not arithmetic; mixed families stay errors.
                    // The exemption is the two-property shape lowering rewrites to `left.Subtract(right)`
                    // (TemporalLowering.DateAddDaysLowering); any other date difference lowers to a raw subtraction
                    // the VM refuses, so a typed date operand of another shape meets the arithmetic rule (T-05a
                    // review F1, GateParity). Removing row: T-10b decides a date difference on the operands' types in
                    // analysis and lowering together.
                    if (IsDate(leftType) && IsDate(rightType)
                        && !MixedDateGranularity(leftType, rightType)) {
                        CheckDateDifferenceOperands(context, sub, leftType, rightType, props, parameters);
                        WalkExpression(context, sub.Left, props, parameters, enumTypes, walked);
                        WalkExpression(context, sub.Right, props, parameters, enumTypes, walked);
                        return;
                    }
                }
                // Any other same-granularity date difference: say what is supported, naming what was written (T-10b).
                var subtrahendLeft = InferType(context, sub.Left, props, parameters, enumTypes);
                var subtrahendRight = InferType(context, sub.Right, props, parameters, enumTypes);
                if (IsDate(subtrahendLeft) && IsDate(subtrahendRight) && !MixedDateGranularity(subtrahendLeft, subtrahendRight)) {
                    Report(context, sub, "a date difference is supported only between two properties of the same entity " +
                        $"(got '{PrintedText(context, sub.Left)}' - '{PrintedText(context, sub.Right)}')");
                    WalkExpression(context, sub.Left, props, parameters, enumTypes, walked);
                    WalkExpression(context, sub.Right, props, parameters, enumTypes, walked);
                    return;
                }
                StampBinary(context, sub, OperatorKind.Subtract, sub.Left, sub.Right, props, parameters, enumTypes);
                CheckArithmetic(context, sub, sub.Left, sub.Right, props, parameters, enumTypes);
                return;
            case Multiply mul:
                StampBinary(context, mul, OperatorKind.Multiply, mul.Left, mul.Right, props, parameters, enumTypes);
                CheckNumericArithmetic(context, mul, mul.Left, mul.Right, props, parameters, enumTypes);
                return;
            case Divide div:
                StampBinary(context, div, OperatorKind.Divide, div.Left, div.Right, props, parameters, enumTypes);
                CheckNumericArithmetic(context, div, div.Left, div.Right, props, parameters, enumTypes);
                return;
            case Negate negate:
                CheckNegate(context, negate, props, parameters, enumTypes);
                StampNegate(context, negate, props, parameters, enumTypes);
                WalkExpression(context, negate.Operand, props, parameters, enumTypes, walked);
                return;
            case Modulo mod:
                StampBinary(context, mod, OperatorKind.Modulo, mod.Left, mod.Right, props, parameters, enumTypes);
                CheckNumericArithmetic(context, mod, mod.Left, mod.Right, props, parameters, enumTypes);
                return;
            case Not not:
                var operand = InferType(context, not.Operand, props, parameters, enumTypes);
                if (!IsTyped(operand))
                    RequireTyped(context, not.Operand, operand, not, props, parameters, enumTypes);
                else if (Family(operand) is not TypeFamily.Boolean)
                    Report(context, expr, $"'not' requires a Boolean operand (got '{Describe(operand)}')");
                StampOptionalBoolean(context, not.Operand, operand);
                WalkExpression(context, not.Operand, props, parameters, enumTypes, walked);
                return;
            case And and:
                CheckBooleanOperands(context, and, and.Left, and.Right, props, parameters, enumTypes, walked);
                return;
            case Or or:
                CheckBooleanOperands(context, or, or.Left, or.Right, props, parameters, enumTypes, walked);
                return;
            case MatchExpr match:
                CheckMatch(context, match, props, parameters, enumTypes);
                return;
            case FunctionCall call:
                CheckCallArguments(context, call, props, parameters, enumTypes);
                return;
            case RelationshipNavigation navigation:
                if (TryHandleCrossDomainNavigation(
                        context, navigation, props, parameters, enumTypes, reportErrors: true, out _))
                    return;
                RejectEndpointCallsInBody(context, expr);
                CheckNavigationCondition(context, navigation, props, parameters, enumTypes);
                return;
            case Exists or NotExists:
                // target-scoped (related-entity properties / store-aware) — no local type check,
                // but an imported endpoint call in the body is still unlowerable (#426).
                RejectEndpointCallsInBody(context, expr);
                if (ExistsTargetsPolicy(context, expr, props, parameters))
                    Report(context, expr,
                        "an 'exists' test cannot target a named policy; a policy is a Boolean expression, not a value with presence");
                return;
            case AnyExpr or AllExpr or NoneExpr or CountExpr:
                RejectEndpointCallsInBody(context, expr);
                CheckQuantifierBody(context, expr, props, parameters, enumTypes);
                return;
            case SumExpr sum:
                // #846: the sum's property is checked in every position, once (the policy pass skips a marked node).
                if (QuantifiedEntity(context, sum, props) is { } summed)
                    PolicyConstraintAnalyzer.CheckSumProperty(context, sum, summed);
                return;
            default:
                foreach (var child in expr.Children.OfType<DomainExpression>())
                    WalkExpression(context, child, props, parameters, enumTypes, walked);
                _meaning.Checks.TryCheck(context, expr, CheckScope(context, expr, props, parameters, enumTypes));
                return;
        }
    }

    /// <summary>An expression as the product spelling it, for a message that names what the user wrote.</summary>
    private static bool ExistsTargetsPolicy(
        AnalysisContext context, DomainExpression expr, Dictionary<string, string>? props, Dictionary<string, string>? parameters) {
        var target = expr switch {
            Exists exists => exists.Target,
            NotExists notExists => notExists.Target,
            _ => null,
        };
        return target switch {
            PropertyAccess property => context.GetMetadata<PolicyReferenceMetadata>(property) is not null
                || (props is EntityScope scope && !scope.ContainsKey(property.Name)
                    && scope.TryGetPolicy(property.Name, out _)),
            RelationshipNavigation navigation => PathLeafPolicy(context, navigation, props, parameters, out _) is not null,
            _ => false,
        };
    }

    /// <summary>
    /// Prints one expression as the product spells it. False when no neutral spelling exists (a library
    /// form): the report still names the node's type, but callers comparing two expressions must not
    /// mistake two fallback type names for identical source.
    /// </summary>
    private static bool TryPrintedText(AnalysisContext context, DomainExpression expr, out string text) {
        var allowTemporal = true;
        if (context.GetTypeLookup()?.Domain is { } domain)
            allowTemporal = RuntimeAnalysisCache.Session(domain).ExpressionForms.TemporalVocabularyLoaded;
        try {
            text = StructuralExpressionPrinter.PrintExpression(expr, allowTemporal);
            return true;
        }
        // BOUNDARY: a library form with no neutral spelling names its type instead of failing the report.
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) {
            text = expr.GetType().Name;
            return false;
        }
    }

    private static string PrintedText(AnalysisContext context, DomainExpression expr) {
        _ = TryPrintedText(context, expr, out var text);
        return text;
    }

    private void CheckBooleanOperands(
        AnalysisContext context, DomainExpression node, DomainExpression left, DomainExpression right,
        Dictionary<string, string> props, Dictionary<string, string>? parameters,
        Dictionary<string, EnumType> enumTypes, WalkedExpressions? walked = null) {
        var leftType = InferType(context, left, props, parameters, enumTypes);
        var rightType = InferType(context, right, props, parameters, enumTypes);
        if (!IsTyped(leftType))
            RequireTyped(context, left, leftType, node, props, parameters, enumTypes);
        if (!IsTyped(rightType))
            RequireTyped(context, right, rightType, node, props, parameters, enumTypes);
        if (IsTyped(leftType) && IsTyped(rightType)
            && (Family(leftType) is not TypeFamily.Boolean || Family(rightType) is not TypeFamily.Boolean))
            Report(context, left,
                $"'and'/'or' requires Boolean operands (got '{Describe(leftType)}' and '{Describe(rightType)}')");
        StampOptionalBoolean(context, left, leftType);
        StampOptionalBoolean(context, right, rightType);
        WalkExpression(context, left, props, parameters, enumTypes, walked);
        WalkExpression(context, right, props, parameters, enumTypes, walked);
    }

    /// <summary>
    /// An optional Boolean in a condition position (an <c>and</c>/<c>or</c>/<c>not</c> operand, an <c>if</c>, a
    /// <c>for … where</c>, a <c>match</c> arm condition, a quantifier body, a policy root) means <c>X == true</c>: absent
    /// is false (T-06, #862). The operand left of <c>== true</c>/<c>== false</c> is stamped too, so lowering keeps that
    /// comparison lifted instead of folding it to the bare operand. The stamp is the operand's
    /// <see cref="TypedExpressionMetadata"/> with <see cref="ExprType.Optional"/> set; lowering reads it
    /// (<c>DomainExpressionLoweringPass.RouteCondition</c>), and these are the only positions that set it.
    /// </summary>
    /// <summary>
    /// Unary minus (<c>-x</c>): the operand is a Number or a Decimal (one family; a Decimal keeps its own type
    /// through the platform's operator). Anything else is refused, naming the type it wrote — a duration included,
    /// because Duration arithmetic is #550's. An operand the analyzer cannot type is DMSEM006's.
    /// </summary>
    private void CheckNegate(
        AnalysisContext context, Negate negate,
        Dictionary<string, string> props, Dictionary<string, string>? parameters, Dictionary<string, EnumType> enumTypes) {
        var operand = InferType(context, negate.Operand, props, parameters, enumTypes);
        if (!IsTyped(operand))
            RequireTyped(context, negate.Operand, operand, negate, props, parameters, enumTypes);
        else if (Family(operand) is not TypeFamily.Number)
            Report(context, negate, $"unary '-' requires a Number or Decimal operand (got '{Describe(operand)}')");
    }

    /// <summary>Stamp the inferred unary-minus result on the node (#624): lowering reads its numeric kind to
    /// guard domain Number negation overflow. An untyped operand stamps nothing and the consumer reports it.</summary>
    private void StampNegate(
        AnalysisContext context, Negate negate,
        Dictionary<string, string> props, Dictionary<string, string>? parameters, Dictionary<string, EnumType> enumTypes) {
        if (context.GetMetadata<TypedExpressionMetadata>(negate) is not null) return;
        var result = InferType(context, negate, props, parameters, enumTypes);
        if (result.IsResolved)
            context.SetMetadata(negate, new TypedExpressionMetadata(result));
    }

    private static void StampOptionalBoolean(AnalysisContext context, DomainExpression expr, ExprType type) {
        if (!type.Optional || Family(type) is not TypeFamily.Boolean) return;
        var stamped = context.GetMetadata<TypedExpressionMetadata>(expr);
        context.SetMetadata(expr, stamped is null
            ? new TypedExpressionMetadata(type)
            : stamped with { Type = stamped.Type.AsOptional() });
    }

    private void CheckCompatible(
        AnalysisContext context,
        DomainExpression value,
        string targetTypeName,
        bool targetOptional,
        Dictionary<string, EnumType> enumTypes,
        string what,
        Dictionary<string, string>? props = null,
        Dictionary<string, string>? parameters = null,
        Action<string>? report = null,
        Node? consumer = null) {
        void Report(AnalysisContext ctx, Node where, string message) {
            if (report is null)
                ExpressionTypeAnalyzer.Report(ctx, where, message);
            else
                report(message);
        }

        value = RewriteLibraryIdent(value);
        if (_meaning.TryClaimAssign(context, value, targetTypeName,
                new ExpressionTypeCheckScope(
                    props ?? new Dictionary<string, string>(StringComparer.Ordinal),
                    parameters, enumTypes, targetTypeName)))
            return;
        // A5: the Guid keyword is typed Guid; the default check owns which targets take it (Guid and Text).
        if (value is PropertyAccess { Name: "Guid" } kw && ResolvePropertyType("Guid", props, parameters) is null) {
            CheckDefault(context, kw, targetTypeName, targetOptional, enumTypes);
            return;
        }

        if (value is Literal { Value: decimal } fractional && IsIntegralTypeName(targetTypeName)) {
            Report(context, value, FractionalLiteralMessage(fractional, targetTypeName));
            return;
        }
        var inferred = InferLiteralAware(context, value, targetTypeName, enumTypes, props, parameters);
        var target = ResolveName(context, targetTypeName, enumTypes).AsOptional(targetOptional);
        StampMatchTarget(context, value, target);
        // Unresolved bare identifier (`assign CheckIn to now`, `assign Name to Bogus` →
        // `this.Bogus`). Enum targets keep the member diagnostic.
        if (!IsTyped(inferred)
            && value is PropertyAccess { Name: var bare }
            && ResolvePropertyType(bare, props, parameters) is null) {
            if (Family(target) is TypeFamily.Enum)
                Report(context, value, $"'{bare}' is not a member of enum '{targetTypeName}'");
            else
                context.ReportError(value, $"'{bare}' is not a property, parameter, or enum member", DomainModelDiagnosticCodes.SemanticReferenceResolution);
            return;
        }
        if (!IsTyped(target)) {
            if (consumer is not null) RequireTypedTarget(context, consumer, targetTypeName);
            return;
        }
        if (!IsTyped(inferred)) {
            if (consumer is not null) RequireTyped(context, value, inferred, consumer, props, parameters, enumTypes);
            return;
        }
        // enum member validity for the RHS
        if (Family(target) is TypeFamily.Enum && value is Literal { Value: string s })
            CheckEnumMember(context, value, targetTypeName, s, enumTypes);
        if (AssignMismatch(value, inferred, target) is { } mismatch)
            Report(context, mismatch.Where,
                $"type mismatch in {what}: cannot assign '{Describe(mismatch.Source)}' to '{targetTypeName}'");
        else if (!target.Optional
                 && AbsentMatchOperand(context, value, props ?? new Dictionary<string, string>(StringComparer.Ordinal), parameters, enumTypes) is { } absent)
            Report(context, absent,
                $"arithmetic over a 'match' that may be absent (an arm is null or optional) cannot be stored in a required target ({what})"
                + absent.Location.Suffix());
        else
            WarnIntegerDivisionIntoDecimal(context, value, target, props ?? new Dictionary<string, string>(StringComparer.Ordinal), parameters, enumTypes);
    }

    /// <summary>
    /// The first operand, down the <c>+ - * / %</c> or unary-minus spine of <paramref name="value"/>, that is a
    /// <c>match</c> that may be absent (T-09a). Over an optional target the sum is absent when it is, on every host;
    /// into a required target the C# compiler rejects a <c>long?</c> (CS0266) and the VM and <c>poly</c> refuse it,
    /// so analysis refuses it at the match.
    /// </summary>
    private MatchExpr? AbsentMatchOperand(
        AnalysisContext context, DomainExpression value,
        Dictionary<string, string> props, Dictionary<string, string>? parameters, Dictionary<string, EnumType> enumTypes) {
        value = RewriteLibraryIdent(value);
        if (value is Negate negate) {
            var operand = RewriteLibraryIdent(negate.Operand);
            if (operand is MatchExpr negated && InferType(context, negated, props, parameters, enumTypes).Optional)
                return negated;
            return AbsentMatchOperand(context, operand, props, parameters, enumTypes);
        }
        if (value is not (Add or Subtract or Multiply or Divide or Modulo)) return null;
        foreach (var child in value.Children.OfType<DomainExpression>()) {
            var operand = RewriteLibraryIdent(child);
            if (operand is MatchExpr match && InferType(context, match, props, parameters, enumTypes).Optional)
                return match;
            if (AbsentMatchOperand(context, operand, props, parameters, enumTypes) is { } inner)
                return inner;
        }
        return null;
    }

    /// <summary>
    /// DMNUM001 (T-07a, #657): an integral division inside a value stored into a Decimal truncates before it widens
    /// (<c>assign D to 7 / 2</c> stores 3, <c>7 / 2 + 1</c> stores 4). The walk follows the arithmetic spine and the arm
    /// values of a <c>match</c>.
    /// </summary>
    private void WarnIntegerDivisionIntoDecimal(
        AnalysisContext context, DomainExpression expr, ExprType target,
        Dictionary<string, string> props, Dictionary<string, string>? parameters, Dictionary<string, EnumType> enumTypes) {
        if (ModelOf(context) is { } model && model.KindOf(target) is NumericKind.Decimal)
            WarnIntegerDivisions(context, expr, model, props, parameters, enumTypes);
    }

    private void WarnIntegerDivisions(
        AnalysisContext context, DomainExpression expr, DomainTypeModel model,
        Dictionary<string, string> props, Dictionary<string, string>? parameters, Dictionary<string, EnumType> enumTypes) {
        // A match is stored arm by arm (each arm is converted to the match's type): the spine continues into every arm
        // value, never into a condition, which is not stored.
        if (expr is MatchExpr match) {
            foreach (var value in match.Arms.Select(a => a.Value).Append(match.Else))
                WarnIntegerDivisions(context, value, model, props, parameters, enumTypes);
            return;
        }
        if (expr is not (Add or Subtract or Multiply or Divide or Modulo or Negate))
            return;
        if (expr is Divide divide
            && model.KindOf(InferType(context, divide.Left, props, parameters, enumTypes)) is NumericKind.Integer64
            && model.KindOf(InferType(context, divide.Right, props, parameters, enumTypes)) is NumericKind.Integer64)
            context.ReportWarning(divide,
                $"integer division '{PrintedText(context, divide)}' is stored into a Decimal: the quotient is truncated first; " +
                "divide by a Decimal property or a literal with a fraction (a literal with a zero fraction, like 7.0, is a whole number)",
                DomainModelDiagnosticCodes.NumericIntegerDivisionIntoDecimal);
        foreach (var operand in expr.Children.OfType<DomainExpression>())
            WarnIntegerDivisions(context, operand, model, props, parameters, enumTypes);
    }

    /// <summary>
    /// Where an assignment of <paramref name="value"/> (typed <paramref name="inferred"/>) into <paramref name="target"/>
    /// is refused, with the source type the message names; null when it is accepted. A <c>match</c> with a <c>null</c>
    /// arm into a required target is refused at that arm (#606), read from the syntax rather than from the match's
    /// optionality: an optional value copied into a required target is DMEFF014's, not this rule's.
    /// </summary>
    private static (DomainExpression Where, ExprType Source)? AssignMismatch(
        DomainExpression value, ExprType inferred, ExprType target) =>
        !target.Optional && NullArm(value) is { } arm ? (arm, ExprType.NullLiteral)
        : Compatible(inferred, target, assigning: true) ? null
        : (value, inferred);

    private static MatchExpr? FirstMatch(DomainExpression expr) =>
        expr as MatchExpr ?? expr.Children.OfType<DomainExpression>().Select(FirstMatch).FirstOrDefault(found => found is not null);

    private void CheckDefault(
        AnalysisContext context,
        DomainExpression expr,
        string propTypeName,
        bool optional,
        Dictionary<string, EnumType> enumTypes,
        Node? consumer = null) {
        expr = RewriteLibraryIdent(expr);
        if (_meaning.Checks.TryCheck(context, expr,
                new ExpressionTypeCheckScope(
                    new Dictionary<string, string>(StringComparer.Ordinal),
                    null, enumTypes, propTypeName)))
            return;

        var target = ResolveName(context, propTypeName, enumTypes).AsOptional(optional);
        if (!IsTyped(target)) {
            if (consumer is not null) RequireTypedTarget(context, consumer, propTypeName);
            return;
        }

        switch (expr) {
            case Literal { Value: string s } when Family(target) is TypeFamily.Enum:
                CheckEnumMember(context, expr, propTypeName, s, enumTypes);
                return;
            case Literal { Value: decimal } fractional when IsIntegralTypeName(propTypeName):
                Report(context, expr, FractionalLiteralMessage(fractional, propTypeName));
                return;
            case Literal lit:
                var inferred = InferType(context, expr, null, null, enumTypes);
                if (!Compatible(inferred, target, assigning: true))
                    Report(context, expr,
                        $"default value of type '{Describe(inferred)}' is not compatible with property type '{propTypeName}'");
                return;
            case PropertyAccess pa:
                if (pa.Name is "Guid") {
                    if (Family(target) is not TypeFamily.Guid
                        && Family(target) is not TypeFamily.Text)
                        Report(context, expr,
                            $"default(Guid) is not compatible with property type '{propTypeName}' (use a Uuid/Guid or Text property)");
                    return;
                }
                if (Family(target) is TypeFamily.Enum) {
                    // C4e (b): Level: Sev default(Nope) — bare identifier must be a member of the enum.
                    CheckEnumMember(context, expr, propTypeName, pa.Name, enumTypes);
                    return;
                }
                Report(context, expr,
                    $"default({pa.Name}) on property '{propTypeName}' is not an enum member of that property's type");
                return;
            default:
                // Any other default is a consumer like every other (T-05b C2): walked, typed, and checked against the
                // property's type. A default has no entity scope: it is evaluated before the instance exists.
                var noProps = new Dictionary<string, string>(StringComparer.Ordinal);
                // The C# exporter writes a default as a constant optional parameter and silently drops any other form, so a
                // `match` here runs on the simulator and fails to compile as printed C# (T-09a, found with the position matrix).
                if (FirstMatch(expr) is { } defaultMatch)
                    Report(context, defaultMatch,
                        "a 'match' is not supported in default(...): the generated C# cannot print it as a parameter default"
                        + defaultMatch.Location.Suffix()
                        + "; assign the match in an action instead");
                StampMatchTarget(context, expr, target);
                WalkExpression(context, expr, noProps, null, enumTypes);
                var value = InferLiteralAware(context, expr, propTypeName, enumTypes, noProps);
                if (!IsTyped(value)) {
                    if (consumer is not null) RequireTyped(context, expr, value, consumer, noProps, null, enumTypes);
                    return;
                }
                if (AssignMismatch(expr, value, target) is { } mismatch)
                    Report(context, mismatch.Where,
                        $"default value of type '{Describe(mismatch.Source)}' is not compatible with property type '{propTypeName}'");
                else
                    WarnIntegerDivisionIntoDecimal(context, expr, target, noProps, null, enumTypes);
                return;
        }
    }

    private static void CheckEnumMember(
        AnalysisContext context,
        Node where,
        string enumTypeName,
        string member,
        Dictionary<string, EnumType> enumTypes) {
        if (!enumTypes.TryGetValue(enumTypeName, out var enumType)
            || enumType.MemberNames.Contains(member, StringComparer.Ordinal))
            return;
        Report(context, where, $"'{member}' is not a member of enum '{enumTypeName}'");
    }
}