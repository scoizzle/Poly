using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.Interpretation;

using AccessModifier = Poly.Introspection.AccessModifier;
using Action = Poly.DomainModeling.Ontology.Action;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Lowering;

// Actions: action method dispatch, bodies, and expression/effect body lowering.
public sealed partial class DomainModuleLowering {
    // ── Action method builder ───────────────────────────────────

    private static void AddActionMethods(Entity entity, List<MethodDefinitionNode> methods,
        string? stageEnumTypeName,
        IReadOnlySet<string>? postTransitionNotifyStages,
        IReadOnlySet<string>? previousStageNotifyStages,
        Domain domain, INodeMetadataProvider analysis,
        ContractSplicePlan? splice = null,
        LoweringProvenance? provenance = null,
        IReadOnlyList<ContractEventHook>? contractEventHooks = null,
        QuantifierHelperSink? quantifierHelpers = null,
        IReadOnlyList<SubscriptionInfo>? targetSubs = null,
        ActionRollbackCatalog? rollbackCatalog = null) {
        var variants = new List<(Action Action, string? SourceStage)>();
        foreach (var action in entity.Actions)
            variants.Add((action, null));
        foreach (var stage in entity.Stages)
            foreach (var action in stage.Actions)
                variants.Add((action, stage.Name));

        foreach (var group in variants.GroupBy(v => v.Action.Name, StringComparer.Ordinal)) {
            var items = group.ToList();
            var subscriberPlan = DomainAccess.WorkspaceDomainApi(domain)
                ? InternalEventFacts.SubscriberPlanForAction(domain, entity, group.Key, [.. items.Select(v => v.Action)])
                : null;
            var carriedFields = subscriberPlan is null ? null : InternalEventFacts.CarriedPayloadFieldNames(subscriberPlan);
            var internalVariantName = subscriberPlan is { IsStateless: false }
                ? InternalEventFacts.EntityActionMethodName(group.Key)
                : null;
            if (items.Count == 1) {
                var (action, source) = items[0];
                AddActionMethod(entity, action, methods, stageEnumTypeName,
                    postTransitionNotifyStages, previousStageNotifyStages,
                    source, domain, analysis, splice, provenance: provenance,
                    contractEventHooks: contractEventHooks, quantifierHelpers: quantifierHelpers,
                    targetSubs: targetSubs, rollbackCatalog: rollbackCatalog,
                    statelessHelperGuardFields: carriedFields);
                if (internalVariantName is not null) {
                    AddActionMethod(entity, action, methods, stageEnumTypeName,
                        postTransitionNotifyStages, previousStageNotifyStages,
                        source, domain, analysis, splice, provenance: provenance,
                        contractEventHooks: contractEventHooks, quantifierHelpers: quantifierHelpers,
                        targetSubs: targetSubs, rollbackCatalog: rollbackCatalog,
                        payloadGuardFields: carriedFields,
                        methodNameOverride: internalVariantName,
                        internalEventVariant: true);
                }
                continue;
            }

            AddStageDispatchedActionMethod(entity, items, methods, stageEnumTypeName,
                postTransitionNotifyStages, previousStageNotifyStages, domain, analysis, splice, provenance,
                contractEventHooks, quantifierHelpers, targetSubs, rollbackCatalog);
            if (internalVariantName is not null) {
                AddStageDispatchedActionMethod(entity, items, methods, stageEnumTypeName,
                    postTransitionNotifyStages, previousStageNotifyStages, domain, analysis, splice, provenance,
                    contractEventHooks, quantifierHelpers, targetSubs, rollbackCatalog,
                    payloadGuardFields: carriedFields,
                    methodNameOverride: internalVariantName,
                    internalEventVariant: true);
            }
        }
    }

    private static AccessModifier ActionGroupAccess(
        Domain domain, IReadOnlyList<(Action Action, string? SourceStage)> variants) =>
        variants.Any(v => DomainAccess.ForAction(domain, v.Action) == AccessModifier.Public)
            ? AccessModifier.Public
            : AccessModifier.Internal;

    private static void AddActionMethod(Entity entity, Action action,
        List<MethodDefinitionNode> methods, string? stageEnumTypeName,
        IReadOnlySet<string>? postTransitionNotifyStages,
        IReadOnlySet<string>? previousStageNotifyStages,
        string? sourceStageName, Domain domain,
        INodeMetadataProvider analysis, ContractSplicePlan? splice = null,
        AccessModifier? access = null, LoweringProvenance? provenance = null,
        IReadOnlyList<ContractEventHook>? contractEventHooks = null,
        QuantifierHelperSink? quantifierHelpers = null,
        IReadOnlyList<SubscriptionInfo>? targetSubs = null,
        ActionRollbackCatalog? rollbackCatalog = null,
        IReadOnlySet<string>? payloadGuardFields = null,
        IReadOnlySet<string>? statelessHelperGuardFields = null,
        string? methodNameOverride = null,
        bool internalEventVariant = false) {
        var isVoid = action.Result is not { Members.Count: > 0 };
        var hooks = contractEventHooks is null
            ? []
            : HooksForAction(contractEventHooks, action);
        ActionRollbackPlan? rollback = null;
        if (ActionRequiresStateRollback(entity, action, hooks.Count > 0, domain, analysis)) {
            var plan = BuildActionRollbackPlan(entity, [action], domain, analysis,
                rollbackCatalog ?? BuildActionRollbackCatalog(domain, analysis));
            if (PlanHasRollbackWork(plan))
                rollback = plan;
        }
        Block body;
        if (rollback is not null) {
            var split = BuildSplitActionBody(entity, action, stageEnumTypeName,
                postTransitionNotifyStages, previousStageNotifyStages,
                loweringSourceStage: sourceStageName, guardSourceStage: sourceStageName,
                domain, analysis, isVoid, splice, quantifierHelpers,
                valuePayloadGuardFields: payloadGuardFields);
            body = split.EffectsBody;
            rollback = rollback with { Guards = split.GuardNodes, GuardLocals = split.GuardLocals };
        }
        else {
            body = BuildFullActionBody(entity, action, stageEnumTypeName,
                postTransitionNotifyStages, previousStageNotifyStages,
                loweringSourceStage: sourceStageName, guardSourceStage: sourceStageName,
                domain, analysis, isVoid, splice: splice, quantifierHelpers: quantifierHelpers,
                valuePayloadGuardFields: payloadGuardFields);
        }
        var actionPath = LoweringSourceLocations.Path(domain, action);
        var actionLocation = LoweringSourceLocations.ForAction(action);
        var methodName = methodNameOverride ?? action.Name;
        provenance?.AddMethod(entity.Name, methodName, actionPath, actionLocation);
        provenance?.AddMethod(entity.Name, ActionBodyPrefix + methodName, actionPath, actionLocation);
        provenance?.AnchorSubtree(body, actionPath, actionLocation);
        if (rollback is { Guards.Count: > 0 })
            provenance?.AnchorNodes(rollback.Guards, actionPath, actionLocation);

        // All actions return DomainResult (void) or DomainResult<T> (typed).
        // This lets callers pattern-match on IsSuccess without exceptions.
        Node returnType;
        if (isVoid) {
            returnType = new NamedTypeReference("DomainResult");
        }
        else {
            var innerType = MapDomainTypeRef(action.Result.Members[0].Type, domain, analysis);
            returnType = new NamedTypeReference("DomainResult",
                TypeArguments: [innerType]);
        }

        var mappedParameters = action.Parameters
            .Select(p => new Parameter(p.Name, MapDomainTypeRef(p.Type, domain, analysis)))
            .ToList();
        if (!internalEventVariant && DomainAccess.WorkspaceDomainApi(domain)
            && StatelessActionFacts.IsStateless(domain, entity, action)) {
            // Receiver-independent payload validation: emit the same body as a static invoker beside
            // the unchanged instance method, so the Host event bridge can run it with no target row.
            // The instance method stays the key-addressed action/VM entry and keeps its inline guards.
            // The static invoker is the internal-event entry, so it guards only carried payload fields.
            var helperName = StatelessActionFacts.EntityMethodName(action.Name);
            var helperBody = body;
            if (statelessHelperGuardFields is not null && rollback is null) {
                helperBody = BuildFullActionBody(entity, action, stageEnumTypeName,
                    postTransitionNotifyStages, previousStageNotifyStages,
                    loweringSourceStage: sourceStageName, guardSourceStage: sourceStageName,
                    domain, analysis, isVoid, splice: splice, quantifierHelpers: quantifierHelpers,
                    valuePayloadGuardFields: statelessHelperGuardFields);
            }
            AddScopedActionMethods(methods, helperName, returnType, mappedParameters, helperBody,
                AccessModifier.Internal,
                staticReceiver: new NamedTypeReference(entity.Name),
                requireScope: false);
            provenance?.AddMethod(entity.Name, helperName, actionPath, actionLocation);
        }
        var dispatch = BuildContractEventDispatch(
            domain, entity, action, hooks, mappedParameters, new ThisReference(), returnType,
            stageEnumTypeName, $"{entity.Name}.{action.Name}", methods,
            trackVersion: hooks.Count > 0);
        AddScopedActionMethods(methods, methodName, returnType,
            mappedParameters,
            body,
            internalEventVariant
                ? AccessModifier.Internal
                : DomainAccess.Demote(
                    access ?? DomainAccess.ForAction(domain, action), domain,
                    [.. action.Parameters.Select(p => MapDomainTypeRef(p.Type, domain, analysis)), returnType]),
            prologue: dispatch.Prologue,
            success: dispatch.Success,
            extraLocals: dispatch.Locals,
            requireScope: !IsReadOnlyAction(action) || dispatch.Success.Count > 0,
            rollback: rollback);
    }

    internal const string ActionBodyPrefix = "__BodyOf";

    /// <summary>
    /// Collects every <see cref="Parameter"/> node the lowered body (or its wrapper prologue/success
    /// effects) references, so the body method declares only the parameters it actually uses and the
    /// public wrapper documents any authored parameter its body leaves unused.
    /// </summary>
    private static void CollectParameterNames(Node node, HashSet<string> into) {
        if (node is Parameter parameter)
            into.Add(parameter.Name);
        foreach (var child in node.Children) {
            if (child is not null)
                CollectParameterNames(child, into);
        }
    }

    /// <summary>
    /// Emits one action method. The authored action body is a plain POCO method when no
    /// contract-event dispatch wraps it; a contract event dispatch keeps the internal body
    /// helper so prologue/success effects run only around a successful domain transition.
    /// </summary>
    private static void AddScopedActionMethods(List<MethodDefinitionNode> methods, string name,
        Node returnType, List<Parameter> parameters, Block body, AccessModifier access,
        Node? staticReceiver = null,
        IReadOnlyList<Node>? prologue = null,
        IReadOnlyList<Node>? success = null,
        IReadOnlyList<Node>? extraLocals = null,
        bool requireScope = true,
        ActionRollbackPlan? rollback = null) {
        _ = requireScope;
        var isStatic = staticReceiver is not null;
        var hasPrologue = prologue is { Count: > 0 };
        var hasSuccess = success is { Count: > 0 };
        var hasExtraLocals = extraLocals is { Count: > 0 };
        var hasWrapper = hasPrologue || hasSuccess || hasExtraLocals || rollback is not null;
        var bodyParameterNames = new HashSet<string>(StringComparer.Ordinal);
        CollectParameterNames(body, bodyParameterNames);
        var usedParameterNames = new HashSet<string>(bodyParameterNames, StringComparer.Ordinal);
        foreach (var extra in prologue ?? [])
            CollectParameterNames(extra, usedParameterNames);
        foreach (var extra in success ?? [])
            CollectParameterNames(extra, usedParameterNames);
        if (rollback is not null) {
            foreach (var node in rollback.Guards)
                CollectParameterNames(node, usedParameterNames);
            foreach (var node in rollback.Capture)
                CollectParameterNames(node, usedParameterNames);
            foreach (var node in rollback.Restore)
                CollectParameterNames(node, usedParameterNames);
        }
        var unusedWrapperParameters = parameters
            .Where(p => !usedParameterNames.Contains(p.Name))
            .Select(p => p.Name)
            .ToList();
        IReadOnlyList<AttributeNode> wrapperAttributes = unusedWrapperParameters.Count == 0
            ? []
            : new AttributeNode[] {
                new(
                    $"System.Diagnostics.CodeAnalysis.SuppressMessage(\"Style\", \"IDE0060:Remove unused parameter\", Justification = \"Public DSL action signature preserves authored parameter(s): {string.Join(", ", unusedWrapperParameters)}.\")",
                    [])
            };
        if (!hasWrapper) {
            methods.Add(new MethodDefinitionNode(
                name,
                returnType,
                Parameters: parameters,
                Body: body,
                IsStatic: isStatic,
                AccessModifier: access) {
                Attributes = wrapperAttributes,
            });
            return;
        }

        var bodyName = ActionBodyPrefix + name;
        var bodyParameters = parameters.Where(p => bodyParameterNames.Contains(p.Name)).ToList();
        var result = new Variable("__result");
        var call = new Invoke(new Member(staticReceiver ?? new ThisReference(), bodyName), [.. bodyParameters]);
        var tryNodes = new List<Node>();
        if (prologue is { Count: > 0 })
            tryNodes.AddRange(prologue);
        tryNodes.Add(new Assignment(result, call));
        tryNodes.Add(new IfStatement(
            new Poly.AbstractSyntax.Nodes.Not(new Member(result, "IsSuccess")),
            new Block([new Return(result)])));
        if (success is { Count: > 0 })
            tryNodes.AddRange(success);
        var tryLocals = new List<Node> { result };
        if (extraLocals is { Count: > 0 })
            tryLocals.AddRange(extraLocals);
        if (rollback is not null) {
            if (rollback.Guards.Count > 0 && rollback.Guards[^1] is Return) {
                // An unconditional guard failure closes the wrapper; anything after it would be unreachable.
                methods.Add(new MethodDefinitionNode(
                    name,
                    returnType,
                    Parameters: parameters,
                    Body: new Block([.. rollback.Guards], rollback.GuardLocals),
                    IsStatic: isStatic,
                    AccessModifier: access) {
                    Attributes = wrapperAttributes,
                });
            }
            else {
                var succeeded = new Variable("__succeeded");
                tryNodes.Add(new Assignment(succeeded, new Constant(true)));
                tryNodes.Add(new Return(result));
                var wrapperNodes = new List<Node>();
                // Validation runs before any snapshot: a guard-rejected call allocates nothing and restores nothing.
                wrapperNodes.AddRange(rollback.Guards);
                wrapperNodes.AddRange(rollback.Capture);
                wrapperNodes.Add(new Assignment(succeeded, new Constant(false)));
                wrapperNodes.Add(new TryCatchFinally(
                    new Block(tryNodes, tryLocals),
                    FinallyBlock: new Block([
                        new IfStatement(
                            new Poly.AbstractSyntax.Nodes.Not(succeeded),
                            new Block([.. rollback.Restore]))
                    ])));
                var wrapperLocals = new List<Node>();
                wrapperLocals.AddRange(rollback.GuardLocals);
                wrapperLocals.AddRange(rollback.Locals);
                wrapperLocals.Add(succeeded);
                methods.Add(new MethodDefinitionNode(
                    name,
                    returnType,
                    Parameters: parameters,
                    Body: new Block(wrapperNodes, wrapperLocals),
                    IsStatic: isStatic,
                    AccessModifier: access) {
                    Attributes = wrapperAttributes,
                });
            }
        }
        else {
            tryNodes.Add(new Return(result));
            methods.Add(new MethodDefinitionNode(
                name,
                returnType,
                Parameters: parameters,
                Body: new Block(tryNodes, tryLocals),
                IsStatic: isStatic,
                AccessModifier: access) {
                Attributes = wrapperAttributes,
            });
        }
        methods.Add(new MethodDefinitionNode(
            bodyName,
            returnType,
            Parameters: bodyParameters
                .Select(p => new Parameter(p.Name, p.TypeReference))
                .ToList(),
            Body: body,
            IsStatic: isStatic,
            AccessModifier: isStatic ? AccessModifier.Internal : AccessModifier.Private));
    }

    private static Block BuildFullActionBody(Entity entity, Action action,
        string? stageEnumTypeName,
        IReadOnlySet<string>? postTransitionNotifyStages,
        IReadOnlySet<string>? previousStageNotifyStages,
        string? loweringSourceStage, string? guardSourceStage, Domain domain,
        INodeMetadataProvider analysis, bool isVoid, LocalNames? names = null,
        ContractSplicePlan? splice = null, Node? methodResultType = null,
        QuantifierHelperSink? quantifierHelpers = null,
        IReadOnlySet<string>? valuePayloadGuardFields = null) {
        var paramNames = new HashSet<string>(
            action.Parameters.Select(p => p.Name), StringComparer.Ordinal);
        // One local-name source for the guards and the effects body when a guard is present: both lower into
        // the same method block. Actions without inline guards keep their existing lowering and splice names.
        var methodNames = names ?? (action.Policies.Any(p => p.IsInlineGuard) ? new LocalNames() : null);
        var hoistedRequiredNavigations = CollectHoistedRequiredNavigationNames(
            action, entity, loweringSourceStage, analysis);
        var effectsBody = LowerActionToMethodBody(entity, action, paramNames, stageEnumTypeName,
            postTransitionNotifyStages, previousStageNotifyStages,
            loweringSourceStage, domain, analysis, isVoid, methodNames, methodResultType,
            hoistedRequiredNavigations);
        effectsBody = SpliceContractBody(domain, entity, action, effectsBody, isVoid, analysis, splice, names);
        return BuildActionBodyWithGuards(action, entity, effectsBody, domain,
            guardSourceStage, stageEnumTypeName, isVoid, analysis, loweringSourceStage, methodResultType,
            methodNames, quantifierHelpers, valuePayloadGuardFields);
    }

    private sealed record SplitActionBody(
        List<Node> GuardNodes, List<Node> GuardLocals, Block EffectsBody);

    /// <summary>
    /// Lowers an action wrapper's validation and effects into two separate blocks so the wrapper can run all
    /// guards before capturing rollback state: a guard-rejected call allocates no snapshot. The effects block
    /// carries the post-mutation stage guards and the success/failure return wrapping, so it runs inside the
    /// rollback try. This mirrors <see cref="BuildActionBodyWithGuards"/> without the inline guard prefix.
    /// </summary>
    private static SplitActionBody BuildSplitActionBody(
        Entity entity, Action action, string? stageEnumTypeName,
        IReadOnlySet<string>? postTransitionNotifyStages,
        IReadOnlySet<string>? previousStageNotifyStages,
        string? loweringSourceStage, string? guardSourceStage, Domain domain,
        INodeMetadataProvider analysis, bool isVoid, ContractSplicePlan? splice,
        QuantifierHelperSink? quantifierHelpers, Node? methodResultType = null,
        LocalNames? guardNames = null, LocalNames? effectNames = null,
        IReadOnlySet<string>? valuePayloadGuardFields = null) {
        guardNames ??= new LocalNames();
        effectNames ??= new LocalNames();
        Node actionResultType;
        if (methodResultType is not null) {
            actionResultType = methodResultType;
        }
        else if (isVoid) {
            actionResultType = new NamedTypeReference("DomainResult");
        }
        else {
            actionResultType = new NamedTypeReference("DomainResult",
                TypeArguments: [MapDomainTypeRef(action.Result!.Members[0].Type, domain, analysis)]);
        }
        Node FailureReturn(FailureLowering.Spec spec) => FailureLowering.Return(actionResultType, spec);

        var hoistedRequiredNavigations = CollectHoistedRequiredNavigationNames(
            action, entity, loweringSourceStage, analysis);
        var guardNodes = new List<Node>();
        var guardLocals = new List<Node>();
        var guardedRequiredNavigations = new HashSet<string>(StringComparer.Ordinal);
        guardNodes.AddRange(ValuePayloadGuardWriter.Guards(entity, action, domain, analysis, actionResultType, valuePayloadGuardFields));

        var actionPath = $"{entity.Name}.{action.Name}";
        foreach (var parameter in action.Parameters) {
            if (!NeedsRequiredReferenceEntryGuard(parameter, domain, analysis))
                continue;
            guardNodes.Add(new IfStatement(
                new Equal(new Parameter(parameter.Name), new Constant(null)),
                new Block([FailureReturn(new FailureLowering.Spec(
                    FailureKind.Required,
                    new Constant($"'{parameter.Name}' is required."),
                    actionPath))])));
        }

        if (EffectHelpers.HasAutomaticTransitions(entity))
            guardNodes.Add(new Invoke(new Member(new ThisReference(), "ClearAutomaticStageChain")));

        if (guardSourceStage is not null && stageEnumTypeName is not null) {
            guardNodes.Add(new IfStatement(
                new NotEqual(
                    new Member(new ThisReference(), "CurrentStage"),
                    new Member(new NamedTypeReference(stageEnumTypeName), guardSourceStage)),
                new Block([FailureReturn(new FailureLowering.Spec(
                    FailureKind.Stage,
                    new Constant($"'{action.Name}' requires stage '{guardSourceStage}' on entity '{entity.Name}'."),
                    actionPath, guardSourceStage))])));
        }

        var establishedNullGuards = new HashSet<string>(StringComparer.Ordinal);
        var alwaysFails = false;
        foreach (var policy in action.Policies) {
            EmitRequiredNavigationGuardsForPolicy(
                policy, action, entity, analysis, guardNodes, guardedRequiredNavigations, FailureReturn);
            if (policy.IsInlineGuard) {
                var guardText = StructuralExpressionPrinter.PrintExpression(policy.Expression);
                var lowered = LowerInlineGuard(
                    policy.Expression, action, entity, domain, analysis, guardNames, actionResultType, guardText,
                    quantifierHelpers);
                lowered = SimplifyEstablishedNullGuards(lowered, establishedNullGuards);
                if (lowered.Value is Constant { Value: true })
                    continue;
                guardNodes.AddRange(lowered.Statements);
                guardLocals.AddRange(lowered.Variables);
                var guardFailure = FailureReturn(new FailureLowering.Spec(
                    FailureKind.Policy,
                    new Constant($"'{action.Name}' blocked by guard '{guardText}'."),
                    actionPath, guardText));
                if (lowered.Value is Constant { Value: false }) {
                    guardNodes.Add(guardFailure);
                    alwaysFails = true;
                    break;
                }
                guardNodes.Add(new IfStatement(
                    new Poly.AbstractSyntax.Nodes.Not(lowered.Value),
                    new Block([guardFailure])));
                continue;
            }
            var negated = PolicyNegation.TryGetNegated(policy.Name, out var realName);
            if (!negated)
                realName = policy.Name;
            var policyDefinition = entity.Policies.FirstOrDefault(p =>
                string.Equals(p.Name, realName, StringComparison.Ordinal)) ?? policy;
            guardNodes.Add(PolicyGuardBlock(
                new ThisReference(), realName, negated, actionPath,
                $"'{action.Name}' blocked by policy '{realName}'.",
                actionResultType, FailureReturn,
                IsInfalliblePolicy(entity, policyDefinition, domain, analysis)));
        }

        if (!alwaysFails) {
            EmitStagePolicyGuards(action, entity, loweringSourceStage, stageEnumTypeName, guardNodes,
                actionResultType, FailureReturn, domain, analysis);
        }

        var paramNames = new HashSet<string>(
            action.Parameters.Select(p => p.Name), StringComparer.Ordinal);
        var effectsBody = LowerActionToMethodBody(entity, action, paramNames, stageEnumTypeName,
            postTransitionNotifyStages, previousStageNotifyStages,
            loweringSourceStage, domain, analysis, isVoid, effectNames, methodResultType,
            hoistedRequiredNavigations);
        effectsBody = SpliceContractBody(domain, entity, action, effectsBody, isVoid, analysis, splice, effectNames);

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
            if (nodes.Count == 0 || nodes[^1] is not ThrowStatement) {
                nodes.Add(new Return(
                    methodResultType is null
                        ? new Invoke(new Member(new NamedTypeReference("DomainResult"), "Success"))
                        : new Invoke(
                            new Member(methodResultType, "Success"),
                            new NullForgiving(new Default()))));
            }
        }
        else if (nodes.Count > 0) {
            if (!TryWrapReturningNodes(nodes, actionResultType, action.Name)) {
                nodes.Add(new ThrowStatement(new New(
                    new NamedTypeReference("NotSupportedException"),
                    new Constant(
                        $"Action '{action.Name}' has return type but its last effect " +
                        "does not produce a value. Use an 'assign' statement as the " +
                        "final effect, or remove the '->' return type declaration."))));
            }
        }
        else {
            nodes.Add(new ThrowStatement(new New(
                new NamedTypeReference("NotSupportedException"),
                new Constant($"Action '{action.Name}' has return type but has no effects."))));
        }

        if (nodes.Count > 0 && nodes[^1] is Return) {
            var postStageName = stageEnumTypeName is null
                ? loweringSourceStage ?? guardSourceStage ?? entity.InitialStage?.Name
                : null;
            nodes.InsertRange(nodes.Count - 1, StagePolicyGuards(
                action, entity, postStageName, stageEnumTypeName, subject: new ThisReference(),
                messageSuffix: stage => $" It would leave stage '{stage.Name}' invalid.",
                resultType: actionResultType, failureReturn: FailureReturn, domain, analysis));
        }

        return new SplitActionBody(guardNodes, guardLocals, new Block(nodes, locals));
    }

    private static void AddStageDispatchedActionMethod(Entity entity,
        List<(Action Action, string? SourceStage)> variants,
        List<MethodDefinitionNode> methods, string? stageEnumTypeName,
        IReadOnlySet<string>? postTransitionNotifyStages,
        IReadOnlySet<string>? previousStageNotifyStages,
        Domain domain, INodeMetadataProvider analysis,
        ContractSplicePlan? splice = null,
        LoweringProvenance? provenance = null,
        IReadOnlyList<ContractEventHook>? contractEventHooks = null,
        QuantifierHelperSink? quantifierHelpers = null,
        IReadOnlyList<SubscriptionInfo>? targetSubs = null,
        ActionRollbackCatalog? rollbackCatalog = null,
        IReadOnlySet<string>? payloadGuardFields = null,
        string? methodNameOverride = null,
        bool internalEventVariant = false) {
        var representative = variants[0].Action;
        var paramSignature = DomainAnalysis.ParameterSignature(representative);
        foreach (var (action, _) in variants) {
            if (!string.Equals(
                    DomainAnalysis.ParameterSignature(action), paramSignature, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"Action '{action.Name}' on entity '{entity.Name}' has incompatible parameter lists across stages.");
        }

        // Stage copies of one name are distinct actions and may declare different results.
        // The merged method returns the typed slot when any copy yields a value; a void
        // copy then succeeds with no value. Typed copies must agree on the type.
        static bool IsVoidAction(Action a) => a.Result is not { Members.Count: > 0 };
        var typedVariants = variants.Where(v => !IsVoidAction(v.Action)).ToList();
        var typedRepresentative = typedVariants.Count > 0 ? typedVariants[0].Action : null;
        if (typedRepresentative is not null) {
            var typeName = typedRepresentative.Result!.Members[0].Type.TypeName;
            foreach (var (action, _) in typedVariants) {
                if (!string.Equals(action.Result!.Members[0].Type.TypeName, typeName, StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"Action '{action.Name}' on entity '{entity.Name}' returns different types across stages.");
            }
        }
        var isVoid = typedRepresentative is null;
        Node actionResultType = isVoid
            ? new NamedTypeReference("DomainResult")
            : new NamedTypeReference("DomainResult",
                TypeArguments: [MapDomainTypeRef(typedRepresentative!.Result!.Members[0].Type, domain, analysis)]);
        // Null when the branch's own result already matches the method's.
        Node? ResultOverride(Action a) => !isVoid && IsVoidAction(a) ? actionResultType : null;

        Action? entityLevel = null;
        foreach (var (action, sourceStage) in variants) {
            if (sourceStage is null)
                entityLevel = action;
        }
        var hooks = contractEventHooks is null
            ? []
            : HooksForAction(contractEventHooks, representative.Name, [.. variants.Select(variant => variant.Action)]);
        var hasActionHooks = hooks.Count > 0;
        ActionRollbackPlan? rollback = null;
        if (variants.Any(variant => ActionRequiresStateRollback(entity, variant.Action, hasActionHooks, domain, analysis))) {
            var plan = BuildActionRollbackPlan(entity, [.. variants.Select(variant => variant.Action)], domain, analysis,
                rollbackCatalog ?? BuildActionRollbackCatalog(domain, analysis));
            if (PlanHasRollbackWork(plan))
                rollback = plan;
        }

        // One method holds every stage branch and the entity-level tail, so their
        // locals come from one name source and cannot collide.
        var nodes = new List<Node>();
        var locals = new List<Node>();

        // An implicit single stage has no enum and no guard. Mirror the multi-stage
        // empty-copy rule: an empty stage copy falls back to the entity-level body,
        // but a non-empty stage copy wins.
        if (stageEnumTypeName is null) {
            var stageAction = variants.FirstOrDefault(v => v.SourceStage is not null).Action;
            var chosen = stageAction is not null
                && (stageAction.Effects.Count > 0 || stageAction.Policies.Count > 0)
                ? stageAction
                : entityLevel ?? stageAction ?? variants[0].Action;
            AddActionMethod(entity, chosen, methods,
                stageEnumTypeName, postTransitionNotifyStages, previousStageNotifyStages,
                sourceStageName: null, domain, analysis, splice,
                access: ActionGroupAccess(domain, variants), provenance: provenance,
                contractEventHooks: contractEventHooks, quantifierHelpers: quantifierHelpers,
                targetSubs: targetSubs, payloadGuardFields: payloadGuardFields,
                methodNameOverride: methodNameOverride, internalEventVariant: internalEventVariant);
            return;
        }

        // G10: group stage copies by identical DSL fragment. Apply the empty-copy
        // substitution first (an empty/policy-free stage copy uses the entity body),
        // then key on the fragment: effects + require + source-stage policies +
        // OnExit effects + parameter names. Identical fragments share one body
        // guarded by a stage-set equality; a singleton keeps a single-stage if.
        var groups = new List<(string Key, Action Action, List<string> Stages)>();
        var groupIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (action, sourceStage) in variants) {
            if (sourceStage is null)
                continue;

            if (stageEnumTypeName is null)
                throw new InvalidOperationException(
                    $"Action '{action.Name}' is stage-scoped on '{entity.Name}' but no stage enum was emitted.");

            // SA empty stage-copy (no effects/policies) → entity body. Same as TryResolveAction.
            var branchAction = action.Effects.Count == 0
                && action.Policies.Count == 0
                && entityLevel is not null
                ? entityLevel
                : action;
            var source = entity.Stages.FirstOrDefault(s =>
                string.Equals(s.Name, sourceStage, StringComparison.Ordinal));
            var key = StructuralExpressionPrinter.PrintActionFragmentKey(branchAction, source);
            if (groupIndex.TryGetValue(key, out var idx)) {
                groups[idx].Stages.Add(sourceStage);
            }
            else {
                groupIndex[key] = groups.Count;
                groups.Add((key, branchAction, [sourceStage]));
            }
        }

        if (rollback is null) {
            var names = new LocalNames();
            foreach (var group in groups) {
                var branchBody = BuildFullActionBody(entity, group.Action, stageEnumTypeName,
                    postTransitionNotifyStages, previousStageNotifyStages,
                    loweringSourceStage: group.Stages[0], guardSourceStage: null,
                    domain, analysis, IsVoidAction(group.Action), names, splice, ResultOverride(group.Action),
                    quantifierHelpers, valuePayloadGuardFields: payloadGuardFields);
                provenance?.AnchorSubtree(
                    branchBody,
                    LoweringSourceLocations.Path(domain, group.Action),
                    LoweringSourceLocations.ForAction(group.Action));
                nodes.Add(new IfStatement(
                    InWatchedStages(
                        new Member(new ThisReference(), "CurrentStage"),
                        stageEnumTypeName!,
                        group.Stages),
                    branchBody));
            }

            if (entityLevel is not null) {
                var tail = BuildFullActionBody(entity, entityLevel, stageEnumTypeName,
                    postTransitionNotifyStages, previousStageNotifyStages,
                    loweringSourceStage: null, guardSourceStage: null,
                    domain, analysis, IsVoidAction(entityLevel), names, splice, ResultOverride(entityLevel),
                    quantifierHelpers, valuePayloadGuardFields: payloadGuardFields);
                provenance?.AnchorNodes(
                    tail.Nodes,
                    LoweringSourceLocations.Path(domain, entityLevel),
                    LoweringSourceLocations.ForAction(entityLevel));
                nodes.AddRange(tail.Nodes);
                locals.AddRange(tail.Variables);
            }
            else {
                nodes.Add(FailureLowering.Return(actionResultType, new FailureLowering.Spec(
                    FailureKind.Stage,
                    new Constant($"'{representative.Name}' is not valid for the current stage on entity '{entity.Name}'."),
                    $"{entity.Name}.{representative.Name}")));
            }
        }
        else {
            var guardNames = new LocalNames();
            var effectNames = new LocalNames();
            var branchSplits = new List<(Action Action, List<string> Stages, SplitActionBody Body)>();
            foreach (var group in groups) {
                var split = BuildSplitActionBody(entity, group.Action, stageEnumTypeName,
                    postTransitionNotifyStages, previousStageNotifyStages,
                    loweringSourceStage: group.Stages[0], guardSourceStage: null,
                    domain, analysis, IsVoidAction(group.Action), splice, quantifierHelpers,
                    ResultOverride(group.Action), guardNames, effectNames, payloadGuardFields);
                provenance?.AnchorSubtree(
                    split.EffectsBody,
                    LoweringSourceLocations.Path(domain, group.Action),
                    LoweringSourceLocations.ForAction(group.Action));
                branchSplits.Add((group.Action, group.Stages, split));
            }
            SplitActionBody? tailSplit = null;
            if (entityLevel is not null) {
                tailSplit = BuildSplitActionBody(entity, entityLevel, stageEnumTypeName,
                    postTransitionNotifyStages, previousStageNotifyStages,
                    loweringSourceStage: null, guardSourceStage: null,
                    domain, analysis, IsVoidAction(entityLevel), splice, quantifierHelpers,
                    ResultOverride(entityLevel), guardNames, effectNames, payloadGuardFields);
                provenance?.AnchorSubtree(
                    tailSplit.EffectsBody,
                    LoweringSourceLocations.Path(domain, entityLevel),
                    LoweringSourceLocations.ForAction(entityLevel));
            }

            var guardNodes = new List<Node>();
            var guardLocals = new List<Node>();
            var groupGuardNodes = new List<Node>();
            foreach (var (_, stages, split) in branchSplits) {
                var condition = InWatchedStages(
                    new Member(new ThisReference(), "CurrentStage"),
                    stageEnumTypeName!,
                    stages);
                groupGuardNodes.Add(new IfStatement(condition, new Block(split.GuardNodes)));
                guardLocals.AddRange(split.GuardLocals);
                nodes.Add(new IfStatement(condition, split.EffectsBody));
            }
            var allStages = branchSplits.SelectMany(branch => branch.Stages).ToList();
            if (tailSplit is not null) {
                guardNodes.Add(new IfStatement(
                    InWatchedStages(new Member(new ThisReference(), "CurrentStage"), stageEnumTypeName!, allStages),
                    new Block(groupGuardNodes),
                    new Block(tailSplit.GuardNodes)));
                guardLocals.AddRange(tailSplit.GuardLocals);
                nodes.AddRange(tailSplit.EffectsBody.Nodes);
                locals.AddRange(tailSplit.EffectsBody.Variables);
            }
            else {
                guardNodes.Add(new IfStatement(
                    InWatchedStages(new Member(new ThisReference(), "CurrentStage"), stageEnumTypeName!, allStages),
                    new Block(groupGuardNodes),
                    new Block([FailureLowering.Return(actionResultType, new FailureLowering.Spec(
                        FailureKind.Stage,
                        new Constant($"'{representative.Name}' is not valid for the current stage on entity '{entity.Name}'."),
                        $"{entity.Name}.{representative.Name}"))])));
                nodes.Add(FailureLowering.Return(actionResultType, new FailureLowering.Spec(
                    FailureKind.Stage,
                    new Constant($"'{representative.Name}' is not valid for the current stage on entity '{entity.Name}'."),
                    $"{entity.Name}.{representative.Name}")));
            }
            rollback = rollback with { Guards = guardNodes, GuardLocals = guardLocals };
        }

        Node returnType = isVoid
            ? new NamedTypeReference("DomainResult")
            : actionResultType;

        var mappedParameters = representative.Parameters
            .Select(p => new Parameter(p.Name, MapDomainTypeRef(p.Type, domain, analysis)))
            .ToList();
        var dispatch = BuildContractEventDispatch(
            domain, entity, representative, hooks, mappedParameters, new ThisReference(), returnType,
            stageEnumTypeName, $"{entity.Name}.{representative.Name}", methods,
            trackVersion: hasActionHooks);
        var methodName = methodNameOverride ?? representative.Name;
        AddScopedActionMethods(methods, methodName, returnType,
            mappedParameters,
            new Block(nodes, locals),
            internalEventVariant
                ? AccessModifier.Internal
                : DomainAccess.Demote(
                    ActionGroupAccess(domain, variants), domain,
                    [.. representative.Parameters.Select(p => MapDomainTypeRef(p.Type, domain, analysis)), returnType]),
            prologue: dispatch.Prologue.Count == 0 ? null : dispatch.Prologue,
            success: dispatch.Success.Count == 0 ? null : dispatch.Success,
            extraLocals: dispatch.Locals.Count == 0 ? null : dispatch.Locals,
            requireScope: !variants.All(variant => IsReadOnlyAction(variant.Action))
                || dispatch.Success.Count > 0,
            rollback: rollback);
        var representativePath = LoweringSourceLocations.Path(domain, representative);
        var representativeLocation = LoweringSourceLocations.ForAction(representative);
        provenance?.AddMethod(entity.Name, methodName, representativePath, representativeLocation);
        provenance?.AddMethod(entity.Name, ActionBodyPrefix + methodName, representativePath, representativeLocation);
    }

    // ── Lowering helpers ────────────────────────────────────────

    internal static Node? LowerActionToMethodBody(
        Entity entity, Action action,
        HashSet<string>? paramNames, string? stageEnumTypeName,
        IReadOnlySet<string>? postTransitionNotifyStages,
        IReadOnlySet<string>? previousStageNotifyStages,
        string? sourceStageName, Domain domain,
        INodeMetadataProvider analysis, bool isVoid = true, LocalNames? names = null,
        Node? methodResultType = null,
        IReadOnlySet<string>? hoistedRequiredNavigations = null) {
        if (action.Effects.Count == 0) return null;
        Node actionResultType = methodResultType ?? (isVoid
            ? new NamedTypeReference("DomainResult")
            : new NamedTypeReference("DomainResult",
                TypeArguments: [MapDomainTypeRef(action.Result.Members[0].Type, domain, analysis)]));
        var context = CreateActionLoweringContext(
            entity, action, domain, analysis, actionResultType, paramNames,
            stageEnumTypeName, postTransitionNotifyStages, previousStageNotifyStages,
            sourceStageName, names, hoistedRequiredNavigations);
        var effectPass = new EffectLoweringPass(entity, context);
        return effectPass.LowerActionBody(action.Effects);
    }

    internal static LoweringContext CreateActionLoweringContext(
        Entity entity, Action action, Domain domain, INodeMetadataProvider analysis,
        Node actionResultType, HashSet<string>? actionParameterNames, string? stageEnumTypeName,
        IReadOnlySet<string>? postTransitionNotifyStages,
        IReadOnlySet<string>? previousStageNotifyStages,
        string? sourceStageName, LocalNames? names,
        IReadOnlySet<string>? hoistedRequiredNavigations) {
        var enumProps = GetEnumPropertyNames(entity, domain, analysis);
        var esm = analysis.GetStructure(entity);
        var lifecycleStages = esm?.LifecyclePropertyName is { } lifecycleProperty
            ? LifecycleStagesAssignedBy(action.Effects, lifecycleProperty)
            : null;
        var parameterGuards = ParameterGuardFactsExtractor.FromAction(action, domain);
        var entryGuarded = action.Parameters
            .Where(parameter => NeedsRequiredReferenceEntryGuard(parameter, domain, analysis))
            .Select(parameter => parameter.Name)
            .ToList();
        if (entryGuarded.Count > 0) {
            var merged = parameterGuards is null
                ? new Dictionary<string, ParameterGuardFacts>(StringComparer.Ordinal)
                : new Dictionary<string, ParameterGuardFacts>(parameterGuards, StringComparer.Ordinal);
            foreach (var name in entryGuarded) {
                var current = merged.GetValueOrDefault(name) ?? new ParameterGuardFacts();
                merged[name] = current with { NonNull = true };
            }
            parameterGuards = merged;
        }
        return new LoweringContext(
            new ThisReference(),
            analysis,
            domain,
            ActionParameterNames: actionParameterNames,
            StageEnumTypeName: stageEnumTypeName,
            PostTransitionNotifyStages: postTransitionNotifyStages,
            PreviousStageNotifyStages: previousStageNotifyStages,
            SourceStageName: sourceStageName,
            EnumPropertyNames: enumProps,
            LifecyclePropertyName: esm?.LifecyclePropertyName,
            LifecycleEnumTypeName: esm?.LifecycleEnumTypeName,
            ActionName: action.Name,
            ActionResultType: actionResultType,
            Names: names) {
            ActionEnumParameterNames = GetEnumParameterNames(action, domain, analysis),
            ActionEntityName = entity.Name,
            ParameterEntityTypes = ActionParameterEntityTypes(action, domain),
            ActionPath = $"{entity.Name}.{action.Name}",
            LifecycleAssignedStages = lifecycleStages,
            ParameterGuards = parameterGuards,
            HoistedRequiredNavigations = hoistedRequiredNavigations
        };
    }

    /// <summary>Entity type name for each action parameter whose declared type is an entity.</summary>
    private static IReadOnlyDictionary<string, string>? ActionParameterEntityTypes(Action action, Domain domain) {
        if (action.Parameters.Count == 0) return null;
        var entityNames = domain.Types.OfType<Entity>().Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parameter in action.Parameters)
            if (entityNames.Contains(parameter.Type.TypeName))
                map[parameter.Name] = parameter.Type.TypeName;
        return map.Count > 0 ? map : null;
    }

    /// <summary>
    /// Policy method body: quantifier loops (if any) sit immediately before <c>return</c> of the value.
    /// </summary>
    private static IReadOnlySet<string>? LifecycleStagesAssignedBy(
        IReadOnlyList<Poly.DomainModeling.Ontology.Effect> effects, string lifecycleProperty) {
        HashSet<string>? stages = null;
        foreach (var effect in effects) {
            if (effect is not Poly.DomainModeling.Ontology.Effects.AssignEffect assign
                || assign.Target is not PropertyAccess target
                || !string.Equals(target.Name, lifecycleProperty, StringComparison.Ordinal))
                continue;
            var stage = assign.Value switch {
                PropertyAccess member => member.Name,
                Literal { Value: string text } => text,
                _ => null,
            };
            if (stage is not null)
                (stages ??= new HashSet<string>(StringComparer.Ordinal)).Add(stage);
        }
        return stages;
    }

    internal static Node? LowerExpressionToMethodBody(
        DomainExpression expr, Entity entity, Domain domain,
        INodeMetadataProvider analysis,
        QuantifierHelperSink? quantifierHelpers = null, string? policyName = null) {
        var enumProps = GetEnumPropertyNames(entity, domain, analysis);
        var context = new LoweringContext(
            new ThisReference(),
            analysis,
            domain,
            EnumPropertyNames: enumProps,
            NavigationNameResolver: EffectLoweringPass.BuildNavigationNameResolver(entity, domain, analysis),
            IsCollectionNavigation: EffectLoweringPass.BuildIsCollectionNavigation(entity, domain, analysis),
            PropertyTypeResolver: EffectLoweringPass.BuildPropertyTypeResolver(entity),
            SourceEntityName: entity.Name) {
            BoolPredicateFailsClosed = true,
            QuantifierHelpers = quantifierHelpers,
            ActionPath = policyName is null ? null : $"{entity.Name}.{policyName}",
            ActiveGuard = policyName,
        };
        var pass = new DomainExpressionLoweringPass(context);
        var lowered = pass.LowerCondition(expr, new ThisReference());
        var body = lowered.Before(new Return(lowered.Value));
        var block = body as Block ?? new Block([body]);
        return block;
    }

    /// <summary>The internal <c>DomainResult&lt;bool&gt;</c> policy body (#1549): arithmetic failures and
    /// failures of nested policy references return a typed <c>FailureKind.Arithmetic</c> error instead of
    /// collapsing to <c>false</c>, so guards (including <c>require not P</c>) can fail closed.</summary>
    internal static Block LowerPolicyResultToMethodBody(
        DomainExpression expr, Entity entity, Domain domain,
        INodeMetadataProvider analysis, string policyName,
        QuantifierHelperSink? quantifierHelpers = null) {
        var enumProps = GetEnumPropertyNames(entity, domain, analysis);
        var resultType = BoolResultType();
        var context = new LoweringContext(
            new ThisReference(),
            analysis,
            domain,
            EnumPropertyNames: enumProps,
            ActionName: policyName,
            NavigationNameResolver: EffectLoweringPass.BuildNavigationNameResolver(entity, domain, analysis),
            IsCollectionNavigation: EffectLoweringPass.BuildIsCollectionNavigation(entity, domain, analysis),
            PropertyTypeResolver: EffectLoweringPass.BuildPropertyTypeResolver(entity),
            ActionResultType: resultType,
            SourceEntityName: entity.Name) {
            ActiveGuard = policyName,
            ActionPath = $"{entity.Name}.{policyName}",
            QuantifierHelpers = quantifierHelpers
        };
        var pass = new DomainExpressionLoweringPass(context);
        var lowered = pass.LowerCondition(expr, new ThisReference());
        var success = new Invoke(new Member(resultType, "Success"), lowered.Value);
        var body = lowered.Before(new Return(success));
        var block = body as Block ?? new Block([body]);
        return block;
    }
}