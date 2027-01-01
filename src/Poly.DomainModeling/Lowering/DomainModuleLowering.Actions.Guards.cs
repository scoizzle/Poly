using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;
using ValueType = Poly.DomainModeling.Ontology.ValueType;
using Syntactic = Poly.AbstractSyntax.Nodes;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Lowering;

// Action guards: stage gates, require-policy predicates, and path-prefix presence checks.
public sealed partial class DomainModuleLowering {
    /// <summary>
    /// Stage policies hold for every action that runs in that stage. A stage-scoped
    /// body checks that stage. An entity-level body checks each stage only while
    /// <c>CurrentStage</c> is that stage. <c>require not Name</c> suppresses the gate.
    /// </summary>
    private static void EmitStagePolicyGuards(
        Action action, Entity entity, string? policyStageName, string? stageEnumTypeName,
        List<Node> nodes, Node resultType, Func<FailureLowering.Spec, Node> failureReturn,
        Domain domain, INodeMetadataProvider analysis, Func<Policy, LoweredExpression?>? inlinePolicy = null) =>
        nodes.AddRange(StagePolicyGuards(action, entity, policyStageName, stageEnumTypeName,
            subject: new ThisReference(), messageSuffix: null, resultType: resultType, failureReturn,
            domain, analysis, inlinePolicy));

    /// <summary>
    /// The stage <c>require</c> checks for one context, ready to prepend (an action's gate), to insert
    /// before an action's final return (the post-check, #518/#577: a stage requirement is an INVARIANT,
    /// so the body must keep it true, not only meet it on entry), or to insert after <c>Create</c>'s
    /// initial values and entry (#576). <paramref name="subject"/> owns the policies: <c>this</c> for an
    /// action, the created local for <c>Create</c>. <paramref name="messageSuffix"/> tells a refusing check
    /// apart from its caller's. A stage-scoped context checks its stage unconditionally; an entity-level
    /// one checks while <c>CurrentStage</c> is that stage, so an action or entry that transitioned away
    /// is judged by the stage it landed in.
    /// </summary>
    private static List<Node> StagePolicyGuards(
        Action? action, Entity entity, string? policyStageName, string? stageEnumTypeName,
        Node subject, Func<Stage, string>? messageSuffix, Node resultType, Func<FailureLowering.Spec, Node> failureReturn,
        Domain domain, INodeMetadataProvider analysis, Func<Policy, LoweredExpression?>? inlinePolicy = null,
        string? actionNameOverride = null) {
        var name = action?.Name ?? actionNameOverride ?? "Create";
        var checks = new List<Node>();
        bool Emitted(Policy policy) {
            // #545: the action's own `require P` already emitted this gate above, so the entry copy is dead;
            // only the gate (no message suffix) is suppressed, while the post-check is the invariant.
            if (action is not null
                && ActionEntryPlanFacts.IsStagePolicySuppressed(action, policy, entry: messageSuffix is null))
                return false;
            return true;
        }
        void EmitPolicies(IEnumerable<Policy> policies, Stage stage, List<Node> into) {
            var emitted = policies.Where(Emitted).ToList();
            if (emitted.Count == 0)
                return;
            if (action is not null) {
                // Required navigation reads in a stage policy are guarded only while that stage is
                // active (or in the stage-scoped body after its stage gate), never at action entry.
                var guarded = new HashSet<string>(StringComparer.Ordinal);
                var names = new HashSet<string>(StringComparer.Ordinal);
                var visitedPolicies = new HashSet<string>(StringComparer.Ordinal);
                foreach (var policy in emitted) {
                    CollectRequiredNavigationNamesFromPolicy(
                        policy, action, entity, analysis, names, visitedPolicies);
                }
                EmitRequiredNavigationGuardsForNames(
                    names, action, entity, into, guarded, failureReturn, domain.Name);
            }
            foreach (var policy in emitted) {
                if (TryQualifiedPolicy(policy.Expression, out var qualified, out var qualifiedNegated)) {
                    into.Add(QualifiedPolicyGuardBlock(
                        qualified, qualifiedNegated,
                        $"{entity.Name}.{name}",
                        $"'{name}' blocked by policy '{qualified.EntityName}.{qualified.PolicyName}'." + (messageSuffix?.Invoke(stage) ?? ""),
                        resultType, failureReturn, domain, analysis,
                        action: action, entity: entity, use: policy));
                    continue;
                }
                var negated = PolicyNegation.TryGetNegated(policy.Name, out var realName);
                if (!negated)
                    realName = policy.Name;
                var policyDefinition = entity.Policies.FirstOrDefault(p =>
                    string.Equals(p.Name, realName, StringComparison.Ordinal)) ?? policy;
                into.Add(PolicyGuardBlock(
                    subject, realName, negated,
                    $"{entity.Name}.{name}",
                    $"'{name}' blocked by policy '{realName}'." + (messageSuffix?.Invoke(stage) ?? ""),
                    resultType, failureReturn,
                    IsInfalliblePolicy(entity, policyDefinition, domain, analysis),
                    inlinePolicy?.Invoke(policyDefinition), domain.Name,
                    usesActor: ActorExpressionFacts.UsesActor(policyDefinition.Expression, analysis),
                    authored: code => AuthoredMessageFor(policy, policyDefinition, code, domain,
                        action is null
                            ? EntityMessageArgumentLowering(entity, domain, analysis, subject)
                            : ActionMessageArgumentLowering(action, entity, domain, analysis, new LocalNames(), resultType,
                                realName, subject))));
            }
        }

        if (policyStageName is not null) {
            var stage = entity.Stages.FirstOrDefault(s =>
                string.Equals(s.Name, policyStageName, StringComparison.Ordinal));
            if (stage is null)
                return checks;
            EmitPolicies(stage.Policies, stage, checks);
            return checks;
        }

        if (stageEnumTypeName is null)
            return checks;
        foreach (var stage in entity.Stages) {
            if (stage.Policies.Count == 0)
                continue;
            var stageChecks = new List<Node>();
            EmitPolicies(stage.Policies, stage, stageChecks);
            if (stageChecks.Count == 0)
                continue;
            checks.Add(new IfStatement(
                new Equal(
                    new Member(subject, "CurrentStage"),
                    new Member(new NamedTypeReference(stageEnumTypeName), stage.Name)),
                new Block(stageChecks)));
        }
        return checks;
    }

    private static IEnumerable<Policy> RelevantStagePolicies(Entity entity, string? stageName, string? stageEnumTypeName) {
        if (stageName is not null) {
            var stage = entity.Stages.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, stageName, StringComparison.Ordinal));
            return stage?.Policies ?? [];
        }
        return stageEnumTypeName is null ? [] : entity.Stages.SelectMany(stage => stage.Policies);
    }

    private static bool TryQualifiedPolicy(
        DomainExpression expression, out QualifiedPolicyReference qualified, out bool negated) {
        if (expression is QualifiedPolicyReference direct) {
            qualified = direct;
            negated = false;
            return true;
        }
        if (expression is Poly.DomainModeling.Ontology.Not { Operand: QualifiedPolicyReference inner }) {
            qualified = inner;
            negated = true;
            return true;
        }
        qualified = null!;
        negated = false;
        return false;
    }

    /// <summary>
    /// A qualified actor policy guard (<c>require Employee.Warehouse</c> / <c>require not</c>, #1504
    /// slice 5). A principal-only policy reads the host principal and calls the generated static
    /// evaluator; a resource-based policy first resolves the actor (missing or ambiguous is
    /// <see cref="FailureKind.Unauthenticated"/>) and evaluates the actor's own policy method.
    /// A denied authenticated principal is <see cref="FailureKind.Forbidden"/> with the qualified
    /// policy as guard and its model-derived code.
    /// </summary>
    private static Node QualifiedPolicyGuardBlock(
        QualifiedPolicyReference qualified,
        bool negated,
        string elementPath,
        string refusalMessage,
        Node resultType,
        Func<FailureLowering.Spec, Node> failureReturn,
        Domain domain,
        INodeMetadataProvider analysis,
        Poly.DomainModeling.Ontology.Action? action,
        Entity entity,
        LocalNames? names = null,
        Policy? use = null,
        Node? actionResultType = null) {
        var actorEntity = domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, qualified.EntityName, StringComparison.Ordinal))
            ?? throw new InvalidOperationException(
                $"Qualified policy '{qualified.EntityName}.{qualified.PolicyName}' names unknown entity '{qualified.EntityName}'.");
        var policy = actorEntity.Policies.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, qualified.PolicyName, StringComparison.Ordinal))
            ?? throw new InvalidOperationException(
                $"Actor '{actorEntity.Name}' has no policy '{qualified.PolicyName}'.");
        var classification = analysis.GetMetadata<ActorAuthorizationMetadata>(domain)?.Policies
            .FirstOrDefault(candidate => string.Equals(candidate.EntityName, actorEntity.Name, StringComparison.Ordinal)
                && string.Equals(candidate.PolicyName, policy.Name, StringComparison.Ordinal))
            ?? throw new InvalidOperationException(
                $"Actor policy '{actorEntity.Name}.{policy.Name}' has no authorization classification.");
        var guardLabel = $"{qualified.EntityName}.{qualified.PolicyName}";
        var code = FailureCodes.Element(domain.Name, elementPath, guardLabel);
        var body = new List<Node>();
        var variables = new List<Node>();

        Node Unauthenticated(string message) => failureReturn(new FailureLowering.Spec(
            FailureKind.Unauthenticated, new Constant(message), elementPath, guardLabel, Code: code));
        // #1982: the require's own tail renders in the action's scope; otherwise the actor policy's own tail
        // renders over the resolved actor, which only a resource-based policy has.
        FailureLowering.AuthoredMessage? Authored() {
            if (use?.Message is not null && action is not null)
                return AuthoredMessageFor(use, null, code, domain,
                    ActionMessageArgumentLowering(action, entity, domain, analysis, names ?? new LocalNames(),
                        actionResultType ?? resultType, guardLabel, new ThisReference()));
            if (policy.Message is not null && classification.Kind != ActorPolicyKind.PrincipalOnly)
                return AuthoredMessageFor(policy, null, code, domain,
                    EntityMessageArgumentLowering(actorEntity, domain, analysis,
                        new Parameter(ActorRuntimeNames.ActorParameter(actorEntity.Name))));
            return null;
        }
        Node Failure() {
            var authored = Authored();
            return WithAuthoredStatements(failureReturn(new FailureLowering.Spec(
                FailureKind.Forbidden, new Constant(refusalMessage), elementPath, guardLabel, Code: code, Authored: authored)),
                authored);
        }

        body.Add(new IfStatement(
            new Equal(new Parameter(ActorRuntimeNames.PrincipalParameter), new Constant(null)),
            new Block([Unauthenticated($"'{guardLabel}' requires an authenticated principal.")])));

        if (classification.Kind == ActorPolicyKind.PrincipalOnly) {
            var evaluator = classification.PrincipalEvaluatorMethodName
                ?? throw new InvalidOperationException($"Principal-only actor policy '{guardLabel}' has no evaluator method.");
            Node predicate = new Invoke(
                new Member(new NamedTypeReference(actorEntity.Name), evaluator),
                new Parameter(ActorRuntimeNames.PrincipalParameter));
            body.Add(new IfStatement(
                negated ? predicate : new Syntactic.Not(predicate),
                new Block([Failure()])));
            return new Block(body, variables);
        }

        var actorParameter = new Parameter(ActorRuntimeNames.ActorParameter(actorEntity.Name));
        body.Add(new IfStatement(
            new Equal(actorParameter, new Constant(null)),
            new Block([Unauthenticated($"'{guardLabel}' requires a resolvable '{actorEntity.Name}' actor for the current principal.")])));
        if (IsInfalliblePolicy(actorEntity, policy, domain, analysis)) {
            Node predicate = new Invoke(new Member(actorParameter, policy.Name));
            body.Add(new IfStatement(
                negated ? predicate : new Syntactic.Not(predicate),
                new Block([Failure()])));
            return new Block(body, variables);
        }
        var result = (names ?? new LocalNames()).Next("policyResult");
        variables.Add(result);
        body.Add(new Assignment(result, new Invoke(new Member(actorParameter, PolicyResultMethodName(policy.Name)))));
        body.Add(new IfStatement(new Syntactic.Not(new Member(result, "IsSuccess")),
            new Block([FailureLowering.PropagateWithPath(resultType, result, elementPath)])));
        Node failedViolation = negated ? new Member(result, "Value") : new Syntactic.Not(new Member(result, "Value"));
        body.Add(new IfStatement(failedViolation, new Block([Failure()])));
        return new Block(body, variables);
    }

    /// <summary>
    /// One named-policy guard (#1549): evaluate the result-typed policy method, stop with
    /// <c>FailureKind.Arithmetic</c> and the policy name as Guard when the predicate cannot be evaluated
    /// (so <c>require not P</c> fails closed too), then refuse with <c>FailureKind.Policy</c> when the
    /// predicate is false (or true for a negated guard). The local is scoped to this block.
    /// </summary>
    private static Node PolicyGuardBlock(
        Node subject, string policyName, bool negated, string elementPath, string refusalMessage,
        Node resultType, Func<FailureLowering.Spec, Node> failureReturn, bool infallible,
        LoweredExpression? inlined = null, string? domainName = null, bool usesActor = false,
        Func<string, FailureLowering.AuthoredMessage?>? authored = null) {
        var code = FailureCodes.Element(domainName, elementPath, policyName);
        var message = authored?.Invoke(code);
        var policyFailure = WithAuthoredStatements(failureReturn(new FailureLowering.Spec(
            usesActor ? FailureKind.Forbidden : FailureKind.Policy,
            new Constant(refusalMessage), elementPath, policyName,
            Code: code, Authored: message)), message);
        var body = new List<Node>();
        if (inlined is not null) {
            // The policy reads an aggregate fact: its predicate inline, with the fact parameter in place of the
            // loaded-collection read. A fallible policy's statements return the failure its result method would
            // propagate here (FailureKind.Arithmetic, the policy as Guard, this guard's element path).
            body.AddRange(inlined.Statements);
            Node predicate = inlined.Value;
            Node violation = negated ? predicate : new Syntactic.Not(predicate);
            body.Add(new IfStatement(violation, new Block([policyFailure])));
            return new Block(body, [.. inlined.Variables]);
        }
        if (infallible) {
            Node predicate = new Invoke(new Member(subject, policyName));
            Node violation = negated ? predicate : new Syntactic.Not(predicate);
            body.Add(new IfStatement(violation, new Block([policyFailure])));
            return new Block(body);
        }
        var result = new Variable("policyResult");
        Node failedViolation = negated ? new Member(result, "Value") : new Syntactic.Not(new Member(result, "Value"));
        body.Add(new Assignment(result, new Invoke(new Member(subject, PolicyResultMethodName(policyName)))));
        body.Add(new IfStatement(new Syntactic.Not(new Member(result, "IsSuccess")),
            new Block([FailureLowering.PropagateWithPath(resultType, result, elementPath)])));
        body.Add(new IfStatement(failedViolation, new Block([policyFailure])));
        return new Block(body, [result]);
    }

    private static void AddArgumentValidationCall(
        List<Node> nodes, List<Node> locals, LocalNames names, Entity entity, Action action,
        Node actionResultType, ActionArgumentValidationPlan plan,
        Domain domain, INodeMetadataProvider analysis) {
        var failure = names.Next("validationFailure");
        locals.Add(failure);
        var validationParameters = ArgumentValidationParameterNames(entity, action, plan, domain, analysis)
            .ToHashSet(StringComparer.Ordinal);
        var arguments = action.Parameters
            .Where(parameter => validationParameters.Contains(parameter.Name))
            .Select(parameter => (Node)new Parameter(parameter.Name)).ToList();
        if (plan.SeparateClientGuards) {
            arguments.Add(new Constant(true));
            arguments.Add(new Constant(true));
        }
        nodes.Add(new Assignment(failure, new Invoke(
            new Member(new NamedTypeReference(entity.Name), ActionArgumentValidation.MethodName(action.Name)),
            [.. arguments])));
        nodes.Add(new IfStatement(
            new NotEqual(failure, new Constant(null)),
            new Block([new Return(new Invoke(new Member(actionResultType, "Failure"), failure))])));
    }

    /// <summary>
    /// Builds a method body with require gate guard clauses prepended before the effects.
    /// Always references entity-level policy methods (<c>bool PolicyName()</c>), not synthetic
    /// action-scoped policy copies. For <c>require not PolicyName</c> (which the parser encodes
    /// as a synthetic <c>not_PolicyName</c> policy on the action), we strip the prefix and
    /// invert the condition so the generated code calls the real entity-level method.
    ///
    /// All guards return <c>DomainResult.Failure(DomainFailure.&lt;Kind&gt;(...))</c> (void) or
    /// <c>DomainResult&lt;T&gt;.Failure(DomainFailure.&lt;Kind&gt;(...))</c> (typed) instead of throwing
    /// or returning default — enabling clean pattern matching at call sites.
    ///
    /// Generated patterns:
    ///   Stage-scoped:          <c>return DomainResult.Failure(DomainFailure.Stage("'CheckOut' requires stage 'Active' on entity 'Patron'.", "Patron.CheckOut", "Active"));</c>
    ///   <c>require AtLimit</c>     → <c>return DomainResult.Failure(DomainFailure.Policy("'Act' blocked by policy 'AtLimit'.", "Entity.Act", "AtLimit"));</c>
    ///   <c>require not AtLimit</c> → the same call: Guard is the real policy name, never <c>not_AtLimit</c>.
    ///
    /// Returns a <see cref="Block"/> with at least an empty body — never null —
    /// so the C# generator emits <c>{ }</c> rather than an invalid semicolon.
    /// </summary>
    private sealed record ActionBodyParts(
        List<Node> GuardNodes, List<Node> GuardLocals, Block EffectsBody);

    private static Block BuildActionBodyWithGuards(
        Action action, Entity entity, Node? effectsBody,
        Domain domain, string? sourceStageName, string? stageEnumTypeName,
        bool isVoid, INodeMetadataProvider analysis, string? policyStageName = null,
        Node? methodResultType = null, LocalNames? names = null,
        QuantifierHelperSink? quantifierHelpers = null,
        IReadOnlySet<string>? valuePayloadGuardFields = null,
        ActionArgumentValidationPlan? argumentValidation = null,
        IReadOnlyDictionary<DomainExpression, Node>? aggregateFacts = null) {
        var parts = BuildActionBodyParts(action, entity, effectsBody, domain, sourceStageName, stageEnumTypeName,
            isVoid, analysis, policyStageName, methodResultType, names, quantifierHelpers,
            valuePayloadGuardFields, argumentValidation, aggregateFacts);
        return new Block(
            [.. parts.GuardNodes, .. parts.EffectsBody.Nodes],
            [.. parts.GuardLocals, .. parts.EffectsBody.Variables]);
    }

    private static ActionBodyParts BuildActionBodyParts(
        Action action, Entity entity, Node? effectsBody,
        Domain domain, string? sourceStageName, string? stageEnumTypeName,
        bool isVoid, INodeMetadataProvider analysis, string? policyStageName = null,
        Node? methodResultType = null, LocalNames? names = null,
        QuantifierHelperSink? quantifierHelpers = null,
        IReadOnlySet<string>? valuePayloadGuardFields = null,
        ActionArgumentValidationPlan? argumentValidation = null,
        IReadOnlyDictionary<DomainExpression, Node>? aggregateFacts = null) {
        var methodNames = names ?? new LocalNames();

        // Build the DomainResult type reference for failure/success returns. A stage
        // branch that yields no value inside a typed merged method still returns the
        // method's DomainResult<T>.
        Node actionResultType;
        Node resultTypeRef;
        if (methodResultType is not null) {
            actionResultType = methodResultType;
            resultTypeRef = methodResultType;
        }
        else if (isVoid) {
            actionResultType = new NamedTypeReference("DomainResult");
            resultTypeRef = new NamedTypeReference("DomainResult");
        }
        else {
            resultTypeRef = MapDomainTypeRef(action.Result!.Members[0].Type, domain, analysis);
            actionResultType = new NamedTypeReference("DomainResult",
                TypeArguments: [resultTypeRef]);
        }

        // Helper: return DomainResult[<T>].Failure(DomainFailure.<Kind>(...))
        Node FailureReturn(FailureLowering.Spec spec) => FailureLowering.Return(actionResultType, spec);

        // A named policy that reads an aggregate fact is checked inline (ActionAggregateFacts).
        LoweredExpression? InlinePolicy(Policy definition) =>
            aggregateFacts is not null
            && ReadsAggregateFact(definition.Expression, aggregateFacts, analysis)
                ? LowerPolicyInline(
                    InlineGuardContext(action, entity, domain, analysis, methodNames, actionResultType,
                        definition.Name, quantifierHelpers, aggregateFacts),
                    entity, definition)
                : null;

        // Collect all nodes: require guards first, then effects
        var guardNodes = new List<Node>();
        var guardLocals = new List<Node>();
        var guardedRequiredNavigations = new HashSet<string>(StringComparer.Ordinal);

        // A value-type payload is checked where it enters the action (#612/#571): the same
        // ConstraintCheckWriter checks a create runs, so both hosts refuse the same members.
        if (argumentValidation is null) {
            guardNodes.AddRange(ValuePayloadGuardWriter.Guards(entity, action, domain, analysis, actionResultType, valuePayloadGuardFields));

            // A required reference parameter is guarded where it enters the action too, so passing null
            // returns a Required DomainFailure instead of dereferencing null in a guard or effect.
            var actionPath = $"{entity.Name}.{action.Name}";
            var entryPlan = analysis.RequireActionEntryPlan(action);
            foreach (var parameter in action.Parameters) {
                if (!entryPlan.RequiredReferenceParameterNames.Contains(parameter.Name, StringComparer.Ordinal))
                    continue;
                guardNodes.Add(new IfStatement(
                    new Equal(new Parameter(parameter.Name), new Constant(null)),
                    new Block([FailureReturn(new FailureLowering.Spec(
                        FailureKind.Required,
                        new Constant($"'{parameter.Name}' is required."),
                        actionPath,
                        Code: FailureCodes.Element(domain.Name, actionPath,
                            $"{parameter.Name}.{FailureKind.Required}")))])));
            }
        }
        else {
            AddArgumentValidationCall(guardNodes, guardLocals, methodNames, entity, action, actionResultType, argumentValidation, domain, analysis);
        }

        // Loop-guard backstop shares NoteAutomaticStage with the simulator.
        if (EffectHelpers.HasAutomaticTransitions(entity))
            guardNodes.Add(new Invoke(new Member(new ThisReference(), "ClearAutomaticStageChain")));

        // Emit stage guard for stage-scoped actions.
        // Returns DomainResult[<T>].Failure(DomainFailure.Stage("'CheckOut' requires stage 'Active' on entity 'Patron'.", "Patron.CheckOut", "Active"))
        if (sourceStageName is not null && stageEnumTypeName is not null) {
            guardNodes.Add(new IfStatement(
                new NotEqual(
                    new Member(new ThisReference(), "CurrentStage"),
                    new Member(
                        new NamedTypeReference(stageEnumTypeName),
                        sourceStageName)),
                new Block([
                    FailureReturn(new FailureLowering.Spec(
                        FailureKind.Stage,
                        new Constant($"'{action.Name}' requires stage '{sourceStageName}' on entity '{entity.Name}'."),
                        $"{entity.Name}.{action.Name}", sourceStageName,
                        Code: FailureCodes.Element(domain.Name, $"{entity.Name}.{action.Name}", $"Stage.{sourceStageName}")))
                ])));
        }

        // Emit require guard clauses. Named entity policies are predicates, not
        // always-on invariants — they gate an action only when the action `require`s
        // them (FieldService AtCapacity must not block ClockIn / GoOffDuty).
        // A policy that reads an unlinked optional hop is false (#936), so the refusal
        // is Policy: the policy body is absence-safe, and no pre-guard answers Required
        // for a read that has a documented absent value.
        var establishedNullGuards = new HashSet<string>(StringComparer.Ordinal);
        var entryPlanForGuards = analysis.RequireActionEntryPlan(action);
        var skippedPolicyGuards = new HashSet<Policy>(ReferenceEqualityComparer.Instance);
        foreach (var satisfied in entryPlanForGuards.SatisfiedEntryGuards)
            if (satisfied.Policy is not null)
                skippedPolicyGuards.Add(satisfied.Policy);
        if (argumentValidation is not null) {
            var leadingCount = entryPlanForGuards.ActionPolicyGuards.Count > 0
                ? entryPlanForGuards.Validation(argumentValidation.HasStageGate).LeadingClientPolicyCount
                : 0;
            foreach (var leading in entryPlanForGuards.ActionPolicyGuards.Take(leadingCount))
                if (leading.Policy is not null)
                    skippedPolicyGuards.Add(leading.Policy);
        }
        foreach (var policy in action.Policies.Where(policy => !skippedPolicyGuards.Contains(policy))) {
            EmitRequiredNavigationGuardsForPolicy(
                policy, action, entity, analysis, guardNodes, guardedRequiredNavigations, FailureReturn, aggregateFacts, domain.Name);
            if (TryQualifiedPolicy(policy.Expression, out var qualified, out var qualifiedNegated)) {
                guardNodes.Add(QualifiedPolicyGuardBlock(
                    qualified, qualifiedNegated,
                    $"{entity.Name}.{action.Name}",
                    $"'{action.Name}' blocked by policy '{qualified.EntityName}.{qualified.PolicyName}'.",
                    actionResultType, FailureReturn, domain, analysis,
                    action: action, entity: entity, names: methodNames, use: policy));
                continue;
            }
            if (policy.IsInlineGuard) {
                var guardText = InlineGuardLabel(policy, analysis);
                var guardCodeId = policy.HasAuthoredName ? policy.Name : null;
                var lowered = LowerInlineGuard(
                    policy.Expression, action, entity, domain, analysis, methodNames, actionResultType, guardText,
                    quantifierHelpers, aggregateFacts, guardCodeId);
                lowered = SimplifyEstablishedNullGuards(lowered, establishedNullGuards);
                if (lowered.Value is Constant { Value: true })
                    continue;
                guardNodes.AddRange(lowered.Statements);
                guardLocals.AddRange(lowered.Variables);
                var inlineUsesActor = ActorExpressionFacts.UsesActor(policy.Expression, analysis);
                var guardFaultKind = inlineUsesActor ? FailureKind.Forbidden : FailureKind.Policy;
                var guardCode = FailureCodes.Element(domain.Name, $"{entity.Name}.{action.Name}",
                    guardCodeId ?? FailureCodes.Kind(guardFaultKind));
                var guardMessage = AuthoredMessageFor(policy, null, guardCode, domain,
                    ActionMessageArgumentLowering(action, entity, domain, analysis, methodNames, actionResultType, guardText,
                        new ThisReference()));
                var guardFailure = WithAuthoredStatements(FailureReturn(new FailureLowering.Spec(
                    guardFaultKind,
                    new Constant($"'{action.Name}' blocked by guard '{guardText}'."),
                    $"{entity.Name}.{action.Name}", guardText,
                    Code: guardCode, Authored: guardMessage)), guardMessage);
                if (lowered.Value is Constant { Value: false }) {
                    guardNodes.Add(guardFailure);
                    return new ActionBodyParts(guardNodes, guardLocals, new Block([], []));
                }
                guardNodes.Add(new IfStatement(
                    new Syntactic.Not(lowered.Value),
                    new Block([guardFailure])));
                continue;
            }
            var negated = PolicyNegation.TryGetNegated(policy.Name, out var realName);
            if (!negated)
                realName = policy.Name;
            var policyDefinition = entity.Policies.FirstOrDefault(p =>
                string.Equals(p.Name, realName, StringComparison.Ordinal)) ?? policy;
            guardNodes.Add(PolicyGuardBlock(
                new ThisReference(), realName, negated,
                $"{entity.Name}.{action.Name}",
                $"'{action.Name}' blocked by policy '{realName}'.",
                actionResultType, FailureReturn,
                IsInfalliblePolicy(entity, policyDefinition, domain, analysis),
                InlinePolicy(policyDefinition), domain.Name,
                usesActor: ActorExpressionFacts.UsesActor(policyDefinition.Expression, analysis),
                authored: code => AuthoredMessageFor(policy, policyDefinition, code, domain,
                    ActionMessageArgumentLowering(action, entity, domain, analysis, methodNames, actionResultType, realName,
                        new ThisReference()))));
        }

        EmitStagePolicyGuards(action, entity, policyStageName, stageEnumTypeName, guardNodes, actionResultType, FailureReturn, domain, analysis,
            InlinePolicy);

        // Wave 4: a require the earlier requires made vacuous, which the effects can falsify, is enforced on the
        // post-state. A straight-line body checks it here, with the effects substituted (a pre-state expression),
        // so the refusal comes before any write; any other body re-checks it after its effects (below).
        var postconditions = analysis.GetMetadata<ActionPostconditionMetadata>(action)?.Postconditions ?? [];
        foreach (var postcondition in postconditions) {
            if (entryPlanForGuards.IsSatisfiedEntryGuard(postcondition.Require))
                continue;
            if (postcondition.Hoisted is not { } hoisted)
                continue;
            EmitRequiredNavigationGuardsForPolicy(
                postcondition.Require, action, entity, analysis, guardNodes, guardedRequiredNavigations, FailureReturn, aggregateFacts, domain.Name);
            var guardName = PostconditionGuardName(postcondition.Require, analysis);
            var guardCodeId = PostconditionGuardCodeId(postcondition.Require);
            var lowered = LowerInlineGuard(
                hoisted, action, entity, domain, analysis, methodNames, actionResultType, guardName, quantifierHelpers,
                aggregateFacts, guardCodeId);
            if (lowered.Value is Constant { Value: true })
                continue;
            guardNodes.AddRange(lowered.Statements);
            guardLocals.AddRange(lowered.Variables);
            var failure = PostconditionFailureReturn(postcondition.Require, action, entity, guardName, domain, guardCodeId,
                ActorExpressionFacts.UsesActor(postcondition.Require.Expression, analysis), analysis, methodNames,
                actionResultType, FailureReturn);
            if (lowered.Value is Constant { Value: false }) {
                guardNodes.Add(failure);
                return new ActionBodyParts(guardNodes, guardLocals, new Block([], []));
            }
            guardNodes.Add(new IfStatement(new Syntactic.Not(lowered.Value), new Block([failure])));
        }

        // Append the effects body
        var nodes = new List<Node>();
        var locals = new List<Node>();
        if (effectsBody is Block block) {
            nodes.AddRange(block.Nodes);
            locals.AddRange(block.Variables);
        }
        else if (effectsBody is not null) {
            nodes.Add(effectsBody);
        }

        if (isVoid) {
            // Void actions end with return DomainResult.Success(); — but not when the
            // body already ended in a throw (quantified-invoke fail-loud), which would
            // make the return unreachable (CS0162).
            if (nodes.Count == 0 || nodes[^1] is not ThrowStatement) {
                nodes.Add(new Return(
                    methodResultType is null
                        ? new Invoke(new Member(new NamedTypeReference("DomainResult"), "Success"))
                        : new Invoke(
                            new Member(methodResultType, "Success"),
                            new NullForgiving(new Default()))));
            }
        }
        else {
            // Non-void actions: wrap the last effect node in DomainResult<T>.Success(value).
            // If the last effect produces a value (Assignment, Invoke, New, etc.),
            // wrap it: return DomainResult<T>.Success(expr).
            // If the last effect is already a Return, leave it.
            // If there are no effects (body was empty), emit a structural error.
            if (nodes.Count > 0) {
                if (!TryWrapReturningNodes(nodes, locals, actionResultType, action.Name)) {
                    // Non-returnable last node — structural error (still throw)
                    nodes.Add(new ThrowStatement(
                        new New(
                            new NamedTypeReference("NotSupportedException"),
                            new Constant(
                                $"Action '{action.Name}' has return type but its last effect " +
                                $"does not produce a value. Use an 'assign' statement as the " +
                                $"final effect, or remove the -> return type declaration."))));
                }
            }
            else {
                // Empty action body with declared return type — structural error
                nodes.Add(new ThrowStatement(
                    new New(
                        new NamedTypeReference("NotSupportedException"),
                        new Constant(
                            $"Action '{action.Name}' has return type but has no effects."))));
            }
        }

        // #576/#577/#518: a stage `require` is an invariant, so the same checks run again after the
        // effects: an action that stayed in its stage may not falsify its requirement (the failure
        // rolls the body back). They go before the final return — the success path only — and are
        // stage-guarded, so an action that transitioned away is judged by the stage it landed in.
        // A body that ends in its own return or a throw cannot reach them, so nothing is inserted.
        if (nodes.Count > 0 && nodes[^1] is Return) {
            var postChecks = new List<Node>();
            foreach (var postcondition in postconditions) {
                if (entryPlanForGuards.IsSatisfiedEntryGuard(postcondition.Require))
                    continue;
                if (postcondition.Hoisted is not null)
                    continue;
                var require = postcondition.Require;
                var guardName = PostconditionGuardName(require, analysis);
                var guardCodeId = PostconditionGuardCodeId(require);
                var failure = PostconditionFailureReturn(require, action, entity, guardName, domain, guardCodeId,
                    ActorExpressionFacts.UsesActor(postcondition.Require.Expression, analysis), analysis, methodNames,
                    actionResultType, FailureReturn);
                if (require.IsInlineGuard) {
                    var lowered = LowerInlineGuard(
                        require.Expression, action, entity, domain, analysis, methodNames, actionResultType, guardName,
                        quantifierHelpers, aggregateFacts, guardCodeId);
                    if (lowered.Value is Constant { Value: true })
                        continue;
                    postChecks.AddRange(lowered.Statements);
                    locals.AddRange(lowered.Variables);
                    postChecks.Add(new IfStatement(new Syntactic.Not(lowered.Value), new Block([failure])));
                    continue;
                }
                var negated = PolicyNegation.TryGetNegated(require.Name, out var realName);
                if (!negated)
                    realName = require.Name;
                var policyDefinition = entity.Policies.FirstOrDefault(p =>
                    string.Equals(p.Name, realName, StringComparison.Ordinal)) ?? require;
                postChecks.Add(PolicyGuardBlock(
                    new ThisReference(), realName, negated, $"{entity.Name}.{action.Name}",
                    PostconditionMessage(action, realName), actionResultType, FailureReturn,
                    IsInfalliblePolicy(entity, policyDefinition, domain, analysis),
                    InlinePolicy(policyDefinition), domain.Name,
                    usesActor: ActorExpressionFacts.UsesActor(policyDefinition.Expression, analysis),
                    authored: code => AuthoredMessageFor(require, policyDefinition, code, domain,
                        ActionMessageArgumentLowering(action, entity, domain, analysis, methodNames, actionResultType, realName,
                            new ThisReference()))));
            }
            nodes.InsertRange(nodes.Count - 1, postChecks);
            var postStageName = stageEnumTypeName is null
                ? policyStageName ?? sourceStageName ?? entity.InitialStage?.Name
                : null;
            nodes.InsertRange(nodes.Count - 1, StagePolicyGuards(
                action, entity, postStageName, stageEnumTypeName, subject: new ThisReference(),
                messageSuffix: stage => $" It would leave stage '{stage.Name}' invalid.",
                resultType: actionResultType, failureReturn: FailureReturn, domain, analysis, InlinePolicy));
        }

        // Block is a sequence; an empty action body is an empty block.
        return new ActionBodyParts(guardNodes, guardLocals, new Block(nodes, locals));
    }

    /// <summary>The guard name a post-condition refusal reports: the real policy name (never the <c>not_P</c>
    /// marker), or an inline guard's source text.</summary>
    private static string PostconditionGuardName(Policy require, INodeMetadataProvider analysis) {
        if (require.IsInlineGuard)
            return InlineGuardLabel(require, analysis);
        return PolicyNegation.TryGetNegated(require.Name, out var realName) ? realName : require.Name;
    }

    private static string? PostconditionGuardCodeId(Policy require) =>
        require.IsInlineGuard
            ? (require.HasAuthoredName ? require.Name : null)
            : (PolicyNegation.TryGetNegated(require.Name, out var realName) ? realName : require.Name);

    /// <summary>An inline guard's display label: its authored name when named, else its printed expression.</summary>
    internal static string InlineGuardLabel(Policy policy, INodeMetadataProvider analysis) =>
        policy.HasAuthoredName
            ? policy.Name
            : StructuralExpressionPrinter.PrintGuardExpression(policy.Expression, analysis);

    private static string PostconditionMessage(Action action, string guardName) =>
        $"'{action.Name}' blocked by policy '{guardName}'. Its effects would leave it false.";

    /// <summary>A postcondition's refusal with the require's authored message (#1982), if any.</summary>
    private static Node PostconditionFailureReturn(
        Policy require, Action action, Entity entity, string guardName, Domain domain, string? guardCodeId,
        bool usesActor, INodeMetadataProvider analysis, LocalNames names, Node actionResultType,
        Func<FailureLowering.Spec, Node> failureReturn) {
        var spec = PostconditionFailure(action, entity, guardName, domain.Name, guardCodeId, usesActor);
        var definition = require.IsInlineGuard
            ? null
            : entity.Policies.FirstOrDefault(candidate => string.Equals(candidate.Name,
                PolicyNegation.TryGetNegated(require.Name, out var realName) ? realName : require.Name,
                StringComparison.Ordinal));
        var authored = AuthoredMessageFor(require, definition, spec.Code!, domain,
            ActionMessageArgumentLowering(action, entity, domain, analysis, names, actionResultType, guardName,
                new ThisReference()));
        return WithAuthoredStatements(failureReturn(spec with { Authored = authored }), authored);
    }

    private static FailureLowering.Spec PostconditionFailure(
        Action action, Entity entity, string guardName, string? domainName = null, string? guardCodeId = null,
        bool usesActor = false) =>
        new(usesActor ? FailureKind.Forbidden : FailureKind.Policy,
            new Constant(PostconditionMessage(action, guardName)),
            $"{entity.Name}.{action.Name}", guardName,
            Code: FailureCodes.Element(domainName, $"{entity.Name}.{action.Name}",
                guardCodeId ?? FailureCodes.Kind(usesActor ? FailureKind.Forbidden : FailureKind.Policy)));

    /// <summary>The last node that can produce the action's return value; trailing <c>collection.Add</c> calls are void
    /// bookkeeping emitted after a create and are skipped so Success wraps the entity, not the Add call.</summary>
    private static int LastValueIndex(List<Node> nodes) {
        var lastIdx = nodes.Count - 1;
        while (lastIdx >= 0
               && nodes[lastIdx] is Syntactic.Invoke {
                   Delegate: Syntactic.Member { MemberName: "Add" }
               }) {
            lastIdx--;
        }
        return lastIdx;
    }

    /// <summary>
    /// Wraps a returning action's produced value in <c>DomainResult&lt;T&gt;.Success(...)</c>. A final
    /// <c>if / else</c> (including nested <c>else if</c>) wraps every branch's produced value, so each
    /// path returns the created entity; analysis has already refused a missing branch or a branch that
    /// does not produce the declared type (DMEFF010). Returns false when the last node does not produce
    /// a value, so the caller keeps the existing structural throw.
    /// </summary>
    private static bool TryWrapReturningNodes(
        List<Node> nodes, List<Node> variables, Node actionResultType, string actionName) {
        var lastIdx = LastValueIndex(nodes);
        if (lastIdx < 0)
            return false;
        var last = nodes[lastIdx];
        if (last is Return)
            return true;
        if (last is IfStatement or Block) {
            if (!TryWrapReturningNode(last, actionResultType, actionName, out var wrapped))
                return false;
            nodes[lastIdx] = wrapped;
            return true;
        }
        if (last is Syntactic.Assignment assignment) {
            // `var created = Fine.Create(...).Value` is already T.
            // A cast would print `(Fine)created` over a typed Value.
            if (assignment.Destination is Variable destination
                && variables.Any(variable => variable is Variable declared
                    && string.Equals(declared.Name, destination.Name, StringComparison.Ordinal))
                && !nodes.Take(lastIdx).Any(node => ReferencesVariable(node, destination.Name))) {
                variables.RemoveAll(variable => variable is Variable declared
                    && string.Equals(declared.Name, destination.Name, StringComparison.Ordinal));
                if (actionResultType is NamedTypeReference { TypeArguments.Count: > 0 }
                    && assignment.Value is Syntactic.Member { MemberName: "Value", Value: Variable source }
                    && IsCreateResultVariable(nodes, lastIdx, source)) {
                    nodes[lastIdx] = new Return(source);
                    return true;
                }
                nodes[lastIdx] = new Return(new Invoke(
                    new Member(actionResultType, "Success"), [assignment.Value]));
                return true;
            }
            nodes.Add(new Return(new Invoke(new Member(actionResultType, "Success"), [assignment.Destination])));
            return true;
        }
        if (last is Syntactic.Invoke
            or Syntactic.Member or Syntactic.Constant
            or Syntactic.New or Syntactic.UnaryMinus
            or Syntactic.Not or Syntactic.Add or Syntactic.Subtract
            or Syntactic.Multiply or Syntactic.Divide or Syntactic.Modulo) {
            nodes[lastIdx] = new Return(new Invoke(new Member(actionResultType, "Success"), [last]));
            return true;
        }
        return false;
    }

    /// <summary>True when <paramref name="source"/> was assigned a create call's DomainResult before
    /// <paramref name="lastIdx"/>: after its failure guard, that result can be returned directly.</summary>
    private static bool IsCreateResultVariable(
        IReadOnlyList<Node> nodes, int lastIdx, Variable source) {
        for (var i = 0; i < lastIdx; i++) {
            if (nodes[i] is Syntactic.Assignment assignment
                && assignment.Destination is Variable destination
                && string.Equals(destination.Name, source.Name, StringComparison.Ordinal)
                && assignment.Value is Syntactic.Invoke {
                    Delegate: Syntactic.Member { MemberName: var name }
                }
                && name.StartsWith("Create", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool TryWrapReturningNode(Node node, Node actionResultType, string actionName, out Node wrapped) {
        switch (node) {
            case Block block: {
                var inner = block.Nodes.ToList();
                var innerVariables = block.Variables.ToList();
                if (!TryWrapReturningNodes(inner, innerVariables, actionResultType, actionName)) {
                    wrapped = node;
                    return false;
                }
                wrapped = new Block(inner, innerVariables);
                return true;
            }
            case IfStatement ifs: {
                if (ifs.ElseBranch is null) {
                    wrapped = node;
                    return false;
                }
                if (!TryWrapReturningNode(ifs.ThenBranch, actionResultType, actionName, out var then)
                    || !TryWrapReturningNode(ifs.ElseBranch, actionResultType, actionName, out var otherwise)) {
                    wrapped = node;
                    return false;
                }
                wrapped = ifs with { ThenBranch = then, ElseBranch = otherwise };
                return true;
            }
            default:
                wrapped = node;
                return false;
        }
    }

    /// <summary>Drops a hop's <c>!= null</c> conjunct when an earlier guard already returned on that hop being
    /// absent, and records the hops this guard establishes (no CA1508 dead null checks across guards, #1591).</summary>
    private static LoweredExpression SimplifyEstablishedNullGuards(
        LoweredExpression lowered, HashSet<string> established) {
        if (lowered.Statements.Count > 0)
            return lowered;
        var conjuncts = new List<Node>();
        void Collect(Node node) {
            if (node is Syntactic.And and) {
                Collect(and.LeftHandValue);
                Collect(and.RightHandValue);
            }
            else {
                conjuncts.Add(node);
            }
        }
        Collect(lowered.Value);
        var kept = new List<Node>(conjuncts.Count);
        var added = new List<string>();
        var changed = false;
        foreach (var conjunct in conjuncts) {
            if (TryNullGuardMember(conjunct, out var member)) {
                var key = DomainExpressionLoweringPass.ExpressionKey(member);
                if (established.Contains(key)) {
                    changed = true;
                    continue;
                }
                added.Add(key);
            }
            kept.Add(conjunct);
        }
        if (added.Count > 0)
            established.UnionWith(added);
        if (!changed)
            return lowered;
        if (kept.Count == 0)
            return lowered with { Value = new Constant(true) };
        var rebuilt = kept[0];
        for (var i = 1; i < kept.Count; i++)
            rebuilt = new Syntactic.And(rebuilt, kept[i]);
        return lowered with { Value = rebuilt };
    }

    private static bool TryNullGuardMember(Node node, out Node member) {
        switch (node) {
            case NotEqual { RightHandValue: Constant { Value: null }, LeftHandValue: var left }:
                member = left;
                return true;
            case NotEqual { LeftHandValue: Constant { Value: null }, RightHandValue: var right }:
                member = right;
                return true;
            default:
                member = null!;
                return false;
        }
    }

    /// <summary>
    /// Lowers an inline action guard in the action's parameter scope: a name that is an action parameter becomes
    /// the generated method parameter, and an enum-typed parameter contributes its enum to the map the comparison
    /// arm uses to qualify the other side's member name. The same shared tree runs on the VM and prints to C#.
    /// </summary>
    private static LoweredExpression LowerInlineGuard(
        DomainExpression expression, Action action, Entity entity, Domain domain, INodeMetadataProvider analysis,
        LocalNames names, Node actionResultType, string guardText,
        QuantifierHelperSink? quantifierHelpers = null,
        IReadOnlyDictionary<DomainExpression, Node>? aggregateFacts = null,
        string? guardCodeId = null) {
        var context = InlineGuardContext(action, entity, domain, analysis, names, actionResultType, guardText,
            quantifierHelpers, aggregateFacts, guardCodeId);
        return new DomainExpressionLoweringPass(context).LowerCondition(expression, new ThisReference());
    }

    /// <summary>The action-parameter scope an inline guard lowers in (<see cref="LowerInlineGuard"/>).</summary>
    private static LoweringContext InlineGuardContext(
        Action action, Entity entity, Domain domain, INodeMetadataProvider analysis,
        LocalNames names, Node actionResultType, string guardText,
        QuantifierHelperSink? quantifierHelpers, IReadOnlyDictionary<DomainExpression, Node>? aggregateFacts,
        string? guardCodeId = null) {
        var enumProps = GetEnumPropertyNames(entity, domain, analysis);
        IReadOnlyDictionary<string, Node>? parameterNodes = action.Parameters.Count > 0
            ? action.Parameters.ToDictionary(
                p => p.Name, p => (Node)new Parameter(p.Name), StringComparer.Ordinal)
            : null;
        var context = new LoweringContext(
            new ThisReference(),
            analysis,
            domain,
            Parameters: parameterNodes,
            ActionParameterNames: new HashSet<string>(
                action.Parameters.Select(p => p.Name), StringComparer.Ordinal),
            EnumPropertyNames: enumProps,
            ActionName: action.Name,
            NavigationNameResolver: EffectLoweringPass.BuildNavigationNameResolver(entity, domain, analysis),
            IsCollectionNavigation: EffectLoweringPass.BuildIsCollectionNavigation(entity, domain, analysis),
            PropertyTypeResolver: EffectLoweringPass.BuildPropertyTypeResolver(entity, domain, analysis),
            ActionResultType: actionResultType,
            SourceEntityName: entity.Name,
            Names: names) {
            ActionEnumParameterNames = GetEnumParameterNames(action, domain, analysis),
            ActionEntityName = entity.Name,
            ParameterEntityTypes = ActionParameterEntityTypes(action, domain),
            ActiveGuard = guardText,
            ActiveGuardCodeId = guardCodeId,
            ActionPath = $"{entity.Name}.{action.Name}",
            QuantifierHelpers = quantifierHelpers,
            AggregateFacts = aggregateFacts
        };
        return context;
    }

    /// <summary>
    /// True when <paramref name="expression"/> reads one of <paramref name="facts"/>, directly or through a named
    /// policy it references.
    /// </summary>
    internal static bool ReadsAggregateFact(
        DomainExpression expression, IReadOnlyDictionary<DomainExpression, Node> facts, INodeMetadataProvider analysis,
        HashSet<Policy>? visiting = null) {
        if (facts.ContainsKey(expression))
            return true;
        if (expression is PropertyAccess property
            && analysis.GetMetadata<PolicyReferenceMetadata>(property) is { } reference) {
            visiting ??= new HashSet<Policy>(Poly.Interpretation.ReferenceEqualityComparer.Instance);
            if (!visiting.Add(reference.Policy))
                return false;
            try {
                return ReadsAggregateFact(reference.Policy.Expression, facts, analysis, visiting);
            }
            finally {
                visiting.Remove(reference.Policy);
            }
        }
        foreach (var child in expression.Children.OfType<DomainExpression>()) {
            if (ReadsAggregateFact(child, facts, analysis, visiting))
                return true;
        }
        return false;
    }

    /// <summary>
    /// <paramref name="policy"/>'s predicate lowered inline in its own scope: the entity's members, never the
    /// action's parameters (a named policy never reads them), with <paramref name="context"/>'s aggregate facts and
    /// local names. A fallible policy fails as its result method propagated through <paramref name="context"/> would
    /// (#1549): <c>FailureKind.Arithmetic</c> with the policy as Guard, at the enclosing guard's element path (the
    /// path <c>WithPath</c> gives the propagated error) or, outside a guard, at the policy's own path.
    /// </summary>
    internal static LoweredExpression LowerPolicyInline(LoweringContext context, Entity owner, Policy policy) {
        var inlined = new HashSet<string>(context.InlinedPolicies ?? new HashSet<string>(), StringComparer.Ordinal) {
            policy.Name,
        };
        var policyPath = $"{owner.Name}.{policy.Name}";
        if (context.ActionResultType is null && !IsInfalliblePolicy(owner, policy, context.Domain, context.Analysis))
            throw new InvalidOperationException(
                $"Policy '{policyPath}' can fail and is inlined where no result can carry its failure.");
        var scoped = context with {
            Parameters = null,
            ActionParameterNames = null,
            SourceEntityName = owner.Name,
        };
        scoped = scoped with {
            ActionEnumParameterNames = null,
            ParameterEntityTypes = null,
            ParameterGuards = null,
            InlinedPolicies = inlined,
            ActiveGuard = policy.Name,
            ActiveFailureCodePath = policyPath,
            ActionPath = context.ActiveGuard is not null ? context.ActionPath ?? policyPath : policyPath,
        };
        return new DomainExpressionLoweringPass(scoped).LowerCondition(policy.Expression, new ThisReference());
    }

    private static bool IsValuePayloadType(Domain domain, string typeName) =>
        domain.Types.OfType<ValueType>().Any(type =>
            string.Equals(type.Name, typeName, StringComparison.Ordinal))
        || domain.ImportedContracts.SelectMany(contract => contract.Types).Any(type =>
            string.Equals(type.Name, typeName, StringComparison.Ordinal))
        || domain.ImportedContracts.SelectMany(contract => contract.EntityKeys).Any(key =>
            string.Equals(key.ReferenceTypeName, typeName, StringComparison.Ordinal));

    internal static bool NeedsRequiredReferenceEntryGuard(
        Property parameter, Domain domain, INodeMetadataProvider analysis) =>
        ActionEntryPlanFacts.NeedsRequiredReferenceEntryGuard(parameter, domain, analysis);

    internal static Relationship? RequiredToOneNavigation(Entity entity, string relationshipName) =>
        entity.Navigations.FirstOrDefault(navigation =>
            string.Equals(navigation.Name, relationshipName, StringComparison.Ordinal)
            && navigation.IsRequiredToOne());

    internal static Node RequiredNavigationGuardNode(
        string actionName, Entity entity, Relationship navigation,
        Func<FailureLowering.Spec, Node> failureReturn, string? domainName = null) {
        var path = $"{entity.Name}.{navigation.Name}";
        return new IfStatement(
            new Equal(new Member(new ThisReference(), ToPascalCase(navigation.Name)), new Constant(null!)),
            new Block([failureReturn(new FailureLowering.Spec(
                FailureKind.Required,
                new Constant($"'{actionName}' requires a linked '{navigation.Name}' on entity '{entity.Name}'."),
                path,
                Code: FailureCodes.At(domainName, path, FailureKind.Required)))]));
    }

    private static void EmitRequiredNavigationGuardsForPolicy(
        Policy policy, Action action, Entity entity, INodeMetadataProvider analysis,
        List<Node> nodes, HashSet<string> guarded,
        Func<FailureLowering.Spec, Node> failureReturn,
        IReadOnlyDictionary<DomainExpression, Node>? aggregateFacts = null,
        string? domainName = null) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var visitedPolicies = new HashSet<string>(StringComparer.Ordinal);
        CollectRequiredNavigationNamesFromPolicy(
            policy, action, entity, analysis, names, visitedPolicies, aggregateFacts);
        EmitRequiredNavigationGuardsForNames(
            names, action, entity, nodes, guarded, failureReturn, domainName);
    }

    private static void EmitRequiredNavigationGuardsForNames(
        IEnumerable<string> names, Action action, Entity entity, List<Node> nodes,
        HashSet<string> guarded, Func<FailureLowering.Spec, Node> failureReturn, string? domainName = null) {
        foreach (var name in names) {
            if (guarded.Contains(name))
                continue;
            var navigation = RequiredToOneNavigation(entity, name);
            if (navigation is null)
                continue;
            guarded.Add(name);
            nodes.Add(RequiredNavigationGuardNode(action.Name, entity, navigation, failureReturn, domainName));
        }
    }

    private static void CollectRequiredNavigationNamesFromPolicy(
        Policy policy, Action action, Entity entity, INodeMetadataProvider analysis,
        HashSet<string> names, HashSet<string> visitedPolicies,
        IReadOnlyDictionary<DomainExpression, Node>? aggregateFacts = null) {
        var parameterNames = action.Parameters.Count > 0
            ? action.Parameters.Select(parameter => parameter.Name).ToHashSet(StringComparer.Ordinal)
            : null;
        if (policy.IsInlineGuard) {
            CollectRequiredNavigationNames(
                policy.Expression, parameterNames, entity, analysis, names, visitedPolicies, aggregateFacts);
            return;
        }
        var negated = PolicyNegation.TryGetNegated(policy.Name, out var realName);
        var name = negated ? realName : policy.Name;
        var definition = entity.Policies.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, name, StringComparison.Ordinal))
            ?? entity.Stages.SelectMany(stage => stage.Policies).FirstOrDefault(candidate =>
                string.Equals(candidate.Name, name, StringComparison.Ordinal))
            ?? policy;
        CollectRequiredNavigationNames(
            definition.Expression, null, entity, analysis, names, visitedPolicies, aggregateFacts);
    }

    /// <summary>Required navigations the action's unconditional policy guards check before its effects
    /// body runs. Stage policies of a stage-scoped action are unconditional after the stage gate; stage
    /// policies of an entity-level action run only in their own stage, so effects guard those themselves.</summary>
    private static HashSet<string> CollectHoistedRequiredNavigationNames(
        Action action, Entity entity, string? policyStageName,
        INodeMetadataProvider analysis) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var visitedPolicies = new HashSet<string>(StringComparer.Ordinal);
        foreach (var policy in action.Policies) {
            CollectRequiredNavigationNamesFromPolicy(
                policy, action, entity, analysis, names, visitedPolicies);
        }
        if (policyStageName is not null) {
            var stage = entity.Stages.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, policyStageName, StringComparison.Ordinal));
            foreach (var policy in stage?.Policies ?? []) {
                if (PolicyGuardFacts.SuppressesStageGate(action, policy))
                    continue;
                if (action.Policies.Any(candidate =>
                        string.Equals(candidate.Name, policy.Name, StringComparison.Ordinal)))
                    continue;
                CollectRequiredNavigationNamesFromPolicy(
                    policy, action, entity, analysis, names, visitedPolicies);
            }
        }
        return names;
    }

    internal static void CollectRequiredNavigationNames(
        DomainExpression expression, IReadOnlySet<string>? parameterNames, Entity entity,
        INodeMetadataProvider analysis, HashSet<string> names, HashSet<string> visitedPolicies,
        IReadOnlyDictionary<DomainExpression, Node>? aggregateFacts = null) {
        if (aggregateFacts is not null && aggregateFacts.ContainsKey(expression))
            return;
        switch (expression) {
            case RelationshipNavigation navigation: {
                var metadata = analysis.GetMetadata<PathRootMetadata>(navigation);
                var parameterRoot = metadata?.ParameterName is not null
                    || (metadata is null && parameterNames?.Contains(navigation.RelationshipName) == true);
                if (!parameterRoot && RequiredToOneNavigation(entity, navigation.RelationshipName) is not null)
                    names.Add(navigation.RelationshipName);
                return;
            }
            case PropertyAccess property: {
                if (analysis.GetMetadata<PolicyReferenceMetadata>(property) is { } reference
                    && string.Equals(reference.Owner.Name, entity.Name, StringComparison.Ordinal)) {
                    var key = $"{reference.Owner.Name}.{reference.Policy.Name}";
                    if (visitedPolicies.Add(key)) {
                        CollectRequiredNavigationNames(
                            reference.Policy.Expression, null, entity, analysis, names, visitedPolicies,
                            aggregateFacts);
                    }
                }
                return;
            }
            case AnyExpr or AllExpr or NoneExpr or CountExpr or SumExpr:
                // A quantifier body reads the target entity's scope, not this entity's navigations.
                return;
            default:
                foreach (var child in expression.Children.OfType<DomainExpression>()) {
                    CollectRequiredNavigationNames(
                        child, parameterNames, entity, analysis, names, visitedPolicies, aggregateFacts);
                }
                return;
        }
    }
}
