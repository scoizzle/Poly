using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Meaning;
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
        LoweringProvenance? provenance = null,
        QuantifierHelperSink? quantifierHelpers = null,
        IReadOnlyList<SubscriptionInfo>? targetSubs = null,
        IReadOnlyList<SubscriptionHook>? subscriptionHooks = null,
        List<TypeDefinitionNode>? types = null,
        ActionRollbackCatalog? rollbackCatalog = null) {
        var variants = new List<(Action Action, string? SourceStage)>();
        foreach (var action in entity.Actions)
            variants.Add((action, null));
        foreach (var stage in entity.Stages)
            foreach (var action in stage.Actions)
                variants.Add((action, stage.Name));

        foreach (var group in variants.GroupBy(v => v.Action.Name, StringComparer.Ordinal)) {
            var items = group.ToList();
            if (items.Count == 1) {
                var (action, source) = items[0];
                AddActionMethod(entity, action, methods, stageEnumTypeName,
                    postTransitionNotifyStages, previousStageNotifyStages,
                    source, domain, analysis, provenance: provenance,
                    quantifierHelpers: quantifierHelpers,
                    targetSubs: targetSubs,
                    subscriptionHooks: subscriptionHooks,
                    validateArguments: true,
                    types: types,
                    rollbackCatalog: rollbackCatalog);
                continue;
            }

            AddStageDispatchedActionMethod(entity, items, methods, stageEnumTypeName,
                postTransitionNotifyStages, previousStageNotifyStages, domain, analysis, provenance,
                quantifierHelpers, targetSubs, subscriptionHooks: subscriptionHooks, types: types,
                rollbackCatalog: rollbackCatalog);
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
        INodeMetadataProvider analysis,
        AccessModifier? access = null, LoweringProvenance? provenance = null,
        QuantifierHelperSink? quantifierHelpers = null,
        IReadOnlyList<SubscriptionInfo>? targetSubs = null,
        bool validateArguments = false,
        IReadOnlyList<SubscriptionHook>? subscriptionHooks = null,
        List<TypeDefinitionNode>? types = null,
        ActionRollbackCatalog? rollbackCatalog = null) {
        var isVoid = action.Result is not { Members.Count: > 0 } || IsViewReturn(domain, action);
        var subHooks = subscriptionHooks is null
            ? []
            : SubscriptionHooksForAction(subscriptionHooks, [action]);
        var entryPlan = analysis.RequireActionEntryPlan(action);
        var validationPlan = validateArguments
            ? ActionArgumentValidationPlan.From(entryPlan.Validation(
                sourceStageName is not null && stageEnumTypeName is not null),
                sourceStageName is not null && stageEnumTypeName is not null)
            : null;
        if (validationPlan is { HasPrimaryMethod: false })
            validationPlan = null;
        var actionResultType = isVoid
            ? (Node)new NamedTypeReference("DomainResult")
            : new NamedTypeReference("DomainResult",
                TypeArguments: [MapDomainTypeRef(action.Result.Members[0].Type, domain, analysis)]);
        if (validationPlan is not null)
            methods.AddRange(BuildArgumentValidationMethods(
                entity, action, validationPlan, actionResultType, domain, analysis));
        // The primary action method of a uniquely defined action may lower its body into a facts method that takes
        // the aggregates its guards and conditions read as parameters (ActionAggregateFacts).
        var factCandidates = validateArguments
            ? entryPlan.AggregateCandidates
            : [];
        var factParameters = factCandidates.Count == 0
            ? null
            : factCandidates
                .SelectMany(fact => fact.Occurrences.Select(occurrence => (Occurrence: occurrence, fact.ParameterName)))
                .ToDictionary<(DomainExpression Occurrence, string ParameterName), DomainExpression, Node>(
                    pair => pair.Occurrence,
                    pair => new Member(new Variable("facts"), DomainTypeMapping.ToPascalCase(pair.ParameterName)),
                    Poly.Interpretation.ReferenceEqualityComparer.Instance);
        var rollbackPlan = ActionRequiresStateRollback(entity, action, subHooks.Count > 0, analysis)
            ? BuildActionRollbackPlan(entity, [action], domain, analysis,
                rollbackCatalog ?? BuildActionRollbackCatalog(domain, analysis))
            : null;
        if (rollbackPlan is { Locals.Count: 0 })
            rollbackPlan = null;
        ActionBodyParts? splitBody = null;
        Block body;
        if (rollbackPlan is not null && factParameters is null) {
            splitBody = BuildActionBodyPartsForAction(entity, action, stageEnumTypeName,
                postTransitionNotifyStages, previousStageNotifyStages,
                loweringSourceStage: sourceStageName, guardSourceStage: sourceStageName,
                domain, analysis, isVoid, quantifierHelpers: quantifierHelpers,
                argumentValidation: validationPlan,
                aggregateFacts: null);
            body = splitBody.EffectsBody;
        }
        else {
            body = BuildFullActionBody(entity, action, stageEnumTypeName,
                postTransitionNotifyStages, previousStageNotifyStages,
                loweringSourceStage: sourceStageName, guardSourceStage: sourceStageName,
                domain, analysis, isVoid, quantifierHelpers: quantifierHelpers,
                argumentValidation: validationPlan,
                aggregateFacts: factParameters);
        }
        var realizedFacts = new List<ActionAggregateFact>();
        if (factParameters is not null) {
            var readFacts = new HashSet<string>(StringComparer.Ordinal);
            void CollectFactReads(Node node) {
                if (node is Member { Value: Variable { Name: "facts" } } member)
                    readFacts.Add(member.MemberName);
                foreach (var child in node.Children) {
                    if (child is not null)
                        CollectFactReads(child);
                }
            }
            CollectFactReads(body);
            realizedFacts.AddRange(factCandidates.Where(fact =>
                readFacts.Contains(DomainTypeMapping.ToPascalCase(fact.ParameterName))));
        }
        if (rollbackPlan is not null && realizedFacts.Count == 0 && splitBody is null) {
            splitBody = BuildActionBodyPartsForAction(entity, action, stageEnumTypeName,
                postTransitionNotifyStages, previousStageNotifyStages,
                loweringSourceStage: sourceStageName, guardSourceStage: sourceStageName,
                domain, analysis, isVoid, quantifierHelpers: quantifierHelpers,
                argumentValidation: validationPlan,
                aggregateFacts: factParameters);
            body = splitBody.EffectsBody;
        }
        if (rollbackPlan is not null && splitBody is not null)
            rollbackPlan = rollbackPlan with { Guards = splitBody.GuardNodes, GuardLocals = splitBody.GuardLocals };
        var actionPath = LoweringSourceLocations.Path(domain, action);
        var actionLocation = LoweringSourceLocations.ForAction(action);
        var methodName = action.Name;
        provenance?.AddMethod(entity.Name, methodName, actionPath, actionLocation);
        provenance?.AddMethod(entity.Name, ActionBodyPrefix + methodName, actionPath, actionLocation);
        provenance?.AnchorSubtree(body, actionPath, actionLocation);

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
        var dispatch = BuildSubscriptionDispatch(
            domain, entity, action, subHooks, new ThisReference(), returnType,
            stageEnumTypeName, $"{entity.Name}.{action.Name}", analysis, methods);
        if (realizedFacts.Count > 0) {
            var factsMethodName = ActionAggregateFacts.MethodName(methodName);
            provenance?.AddMethod(entity.Name, factsMethodName, actionPath, actionLocation);
            var factsTypeName = entity.Name + DomainTypeMapping.ToPascalCase(methodName) + "Facts";
            _ = BuildActionFactsType(factsTypeName, realizedFacts, types);
            var handlerParameters = subHooks
                .Select(hook => new Parameter(
                    SubscriptionHookFacts.HandlerParameterName(hook),
                    new OptionalTypeReference(new NamedTypeReference(SubscriptionHookFacts.InterfaceName(hook)))))
                .DistinctBy(parameter => parameter.Name)
                .ToList();
            var wrapper = BuildAggregateFactsCall(entity, action, domain, analysis, returnType, quantifierHelpers,
                body, realizedFacts, factsTypeName, factsMethodName, handlerParameters, out var factsMethodParameters);
            provenance?.AnchorSubtree(wrapper, actionPath, actionLocation);
            AddScopedActionMethods(methods, methodName, returnType, mappedParameters, wrapper,
                DomainAccess.Demote(
                    access ?? DomainAccess.ForAction(domain, action), domain,
                    [.. action.Parameters.Select(p => MapDomainTypeRef(p.Type, domain, analysis)), returnType, .. ActorSeamTypes(body)]),
                rollback: rollbackPlan);
            AddScopedActionMethods(methods, factsMethodName, returnType, factsMethodParameters, body,
                AccessModifier.Internal,
                prologue: dispatch.Prologue,
                success: dispatch.Success,
                extraLocals: dispatch.Locals);
            return;
        }
        AddScopedActionMethods(methods, methodName, returnType,
            mappedParameters,
            body,
            DomainAccess.Demote(
                access ?? DomainAccess.ForAction(domain, action), domain,
                [.. action.Parameters.Select(p => MapDomainTypeRef(p.Type, domain, analysis)), returnType, .. ActorSeamTypes(body)]),
            prologue: dispatch.Prologue,
            success: dispatch.Success,
            extraLocals: dispatch.Locals,
            rollback: rollbackPlan);
    }

    internal const string ActionBodyPrefix = "__BodyOf";

    /// <summary>The actor entity types named by the contributed <c>__actor_</c> seam parameters in a lowered body.</summary>
    private static IEnumerable<Node> ActorSeamTypes(Node body) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Walk(Node node) {
            if (node is Parameter parameter && ActorRuntimeNames.TryActorEntity(parameter.Name, out var actor))
                names.Add(actor);
            foreach (var child in node.Children)
                Walk(child);
        }
        Walk(body);
        return names.Select(name => (Node)new NamedTypeReference(name));
    }

    /// <summary>
    /// The action method of an action with a facts method (<see cref="ActionAggregateFacts"/>): it computes each
    /// realized aggregate over the loaded collections and calls the facts method, which holds the whole body.
    /// <paramref name="factsMethodParameters"/> is the facts method's parameter list: the authored parameters its
    /// body reads, in declaration order, then the aggregates in plan order.
    /// </summary>
    /// <summary>
    /// The per-action facts record emitted for <paramref name="actionName"/>: one positional
    /// <c>readonly record struct</c> whose primary-constructor parameters are the fact properties.
    /// </summary>
    private static TypeDefinitionNode BuildActionFactsType(
        string typeName, IReadOnlyList<ActionAggregateFact> facts, List<TypeDefinitionNode>? types) {
        var parameters = new List<Parameter>();
        foreach (var fact in facts)
            parameters.Add(new Parameter(DomainTypeMapping.ToPascalCase(fact.ParameterName), AggregateFactType(fact)));
        var definition = new TypeDefinitionNode(
            typeName,
            PrimaryConstructorParameters: parameters,
            Form: TypeDeclarationForm.Record,
            AccessModifier: AccessModifier.Internal) {
            IsRecordStruct = true,
        };
        types?.Add(definition);
        return definition;
    }

    private static Block BuildAggregateFactsCall(
        Entity entity, Action action, Domain domain, INodeMetadataProvider analysis, Node returnType,
        QuantifierHelperSink? quantifierHelpers, Block factsBody, IReadOnlyList<ActionAggregateFact> facts,
        string factsTypeName, string factsMethodName, IReadOnlyList<Parameter> runtimeParameters,
        out List<Parameter> factsMethodParameters) {
        var read = new HashSet<string>(StringComparer.Ordinal);
        CollectParameterNames(factsBody, read);
        factsMethodParameters = action.Parameters
            .Where(parameter => read.Contains(parameter.Name))
            .Select(parameter => new Parameter(parameter.Name, MapDomainTypeRef(parameter.Type, domain, analysis)))
            .ToList();
        var arguments = factsMethodParameters.Select(parameter => (Node)new Parameter(parameter.Name)).ToList();
        foreach (var runtimeParameter in runtimeParameters) {
            factsMethodParameters.Add(runtimeParameter);
            arguments.Add(new Parameter(runtimeParameter.Name));
        }
        var factsParameter = new Parameter("facts", new NamedTypeReference(factsTypeName));
        factsMethodParameters.Add(factsParameter);
        var context = InlineGuardContext(action, entity, domain, analysis, new LocalNames(), returnType, action.Name,
            quantifierHelpers, aggregateFacts: null);
        var pass = new DomainExpressionLoweringPass(context);
        var nodes = new List<Node>();
        var locals = new List<Node>();
        var factValues = new List<Node>();
        foreach (var fact in facts) {
            var lowered = pass.LowerExpression(fact.Expression, new ThisReference());
            nodes.AddRange(lowered.Statements);
            locals.AddRange(lowered.Variables);
            factValues.Add(lowered.Value);
        }
        arguments.Add(new New(new NamedTypeReference(factsTypeName), [.. factValues]));
        nodes.Add(new Return(new Invoke(new Member(new ThisReference(), factsMethodName), [.. arguments])));
        return new Block(nodes, locals);
    }

    private static Node AggregateFactType(ActionAggregateFact fact) => fact switch {
        { Kind: ActionAggregateFactKind.Count, Expression: CountExpr { Body: null } } => TypeReference.To(typeof(int)),
        { Kind: ActionAggregateFactKind.Count or ActionAggregateFactKind.Sum } => TypeReference.To(typeof(long)),
        _ => TypeReference.To(typeof(bool)),
    };

    /// <summary>
    /// Collects every <see cref="Parameter"/> node the lowered body (or its wrapper prologue/success
    /// effects) references, so the body method declares only the parameters it actually uses and the
    /// public wrapper documents any authored parameter its body leaves unused.
    /// </summary>
    /// <summary>True when <paramref name="node"/> reads a member through a variable with this name.</summary>
    private static bool ContainsMemberOnNamedVariable(Node node, string name) {
        if (node is Member { Value: Variable variable } && string.Equals(variable.Name, name, StringComparison.Ordinal))
            return true;
        foreach (var child in node.Children) {
            if (child is not null && ContainsMemberOnNamedVariable(child, name))
                return true;
        }
        return false;
    }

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
        ActionRollbackPlan? rollback = null) {
        var isStatic = staticReceiver is not null;
        var hasPrologue = prologue is { Count: > 0 };
        var hasSuccess = success is { Count: > 0 };
        var hasExtraLocals = extraLocals is { Count: > 0 };
        var hasWrapper = hasPrologue || hasSuccess || hasExtraLocals || rollback is not null;
        var bodyParameterNames = new HashSet<string>(StringComparer.Ordinal);
        CollectParameterNames(body, bodyParameterNames);
        foreach (var parameter in parameters) {
            if (ContainsMemberOnNamedVariable(body, parameter.Name))
                bodyParameterNames.Add(parameter.Name);
        }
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
        Node? methodResultType = null,
        QuantifierHelperSink? quantifierHelpers = null,
        IReadOnlySet<string>? valuePayloadGuardFields = null,
        ActionArgumentValidationPlan? argumentValidation = null,
        IReadOnlyDictionary<DomainExpression, Node>? aggregateFacts = null) {
        var parts = BuildActionBodyPartsForAction(entity, action, stageEnumTypeName,
            postTransitionNotifyStages, previousStageNotifyStages,
            loweringSourceStage, guardSourceStage, domain, analysis, isVoid, names, methodResultType,
            quantifierHelpers, valuePayloadGuardFields, argumentValidation, aggregateFacts);
        return new Block(
            [.. parts.GuardNodes, .. parts.EffectsBody.Nodes],
            [.. parts.GuardLocals, .. parts.EffectsBody.Variables]);
    }

    private static ActionBodyParts BuildActionBodyPartsForAction(Entity entity, Action action,
        string? stageEnumTypeName,
        IReadOnlySet<string>? postTransitionNotifyStages,
        IReadOnlySet<string>? previousStageNotifyStages,
        string? loweringSourceStage, string? guardSourceStage, Domain domain,
        INodeMetadataProvider analysis, bool isVoid, LocalNames? names = null,
        Node? methodResultType = null,
        QuantifierHelperSink? quantifierHelpers = null,
        IReadOnlySet<string>? valuePayloadGuardFields = null,
        ActionArgumentValidationPlan? argumentValidation = null,
        IReadOnlyDictionary<DomainExpression, Node>? aggregateFacts = null) {
        var paramNames = new HashSet<string>(
            action.Parameters.Select(p => p.Name), StringComparer.Ordinal);
        // One local-name source for the guards and the effects body when a guard is present: both lower into
        // the same method block. Actions without inline guards keep their existing lowering and splice names.
        var methodNames = names ?? (action.Policies.Any(p => p.IsInlineGuard)
            || analysis.GetMetadata<ActionPostconditionMetadata>(action) is not null ? new LocalNames() : null);
        var hoistedRequiredNavigations = CollectHoistedRequiredNavigationNames(
            action, entity, loweringSourceStage, analysis);
        var effectsBody = LowerActionToMethodBody(entity, action, paramNames, stageEnumTypeName,
            postTransitionNotifyStages, previousStageNotifyStages,
            loweringSourceStage, domain, analysis, isVoid, methodNames, methodResultType,
            hoistedRequiredNavigations, aggregateFacts);
        return BuildActionBodyParts(action, entity, effectsBody, domain,
            guardSourceStage, stageEnumTypeName, isVoid, analysis, loweringSourceStage, methodResultType,
            methodNames, quantifierHelpers, valuePayloadGuardFields, argumentValidation, aggregateFacts);
    }

    private static void AddStageDispatchedActionMethod(Entity entity,
        List<(Action Action, string? SourceStage)> variants,
        List<MethodDefinitionNode> methods, string? stageEnumTypeName,
        IReadOnlySet<string>? postTransitionNotifyStages,
        IReadOnlySet<string>? previousStageNotifyStages,
        Domain domain, INodeMetadataProvider analysis,
        LoweringProvenance? provenance = null,
        QuantifierHelperSink? quantifierHelpers = null,
        IReadOnlyList<SubscriptionInfo>? targetSubs = null,
        IReadOnlyList<SubscriptionHook>? subscriptionHooks = null,
        List<TypeDefinitionNode>? types = null,
        ActionRollbackCatalog? rollbackCatalog = null) {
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
        bool IsVoidAction(Action a) => a.Result is not { Members.Count: > 0 } || IsViewReturn(domain, a);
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
        var subHooks = subscriptionHooks is null
            ? []
            : SubscriptionHooksForAction(subscriptionHooks, [.. variants.Select(variant => variant.Action)]);
        var rollback = variants.Any(variant =>
                ActionRequiresStateRollback(entity, variant.Action, subHooks.Count > 0, analysis))
            ? BuildActionRollbackPlan(entity, [.. variants.Select(variant => variant.Action)], domain, analysis,
                rollbackCatalog ?? BuildActionRollbackCatalog(domain, analysis))
            : null;
        if (rollback is { Locals.Count: 0 })
            rollback = null;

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
                sourceStageName: null, domain, analysis,
                access: ActionGroupAccess(domain, variants), provenance: provenance,
                quantifierHelpers: quantifierHelpers,
                targetSubs: targetSubs, subscriptionHooks: subscriptionHooks,
                validateArguments: true,
                types: types,
                rollbackCatalog: rollbackCatalog);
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
                    domain, analysis, IsVoidAction(group.Action), names, ResultOverride(group.Action),
                    quantifierHelpers);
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
                    domain, analysis, IsVoidAction(entityLevel), names, ResultOverride(entityLevel),
                    quantifierHelpers);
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
                    $"{entity.Name}.{representative.Name}",
                    Code: FailureCodes.At(domain.Name, $"{entity.Name}.{representative.Name}", FailureKind.Stage))));
            }
        }
        else {
            var guardNames = new LocalNames();
            var effectNames = new LocalNames();
            var branchSplits = new List<(Action Action, List<string> Stages, ActionBodyParts Parts)>();
            foreach (var group in groups) {
                var parts = BuildActionBodyPartsForAction(entity, group.Action, stageEnumTypeName,
                    postTransitionNotifyStages, previousStageNotifyStages,
                    loweringSourceStage: group.Stages[0], guardSourceStage: null,
                    domain, analysis, IsVoidAction(group.Action), guardNames, ResultOverride(group.Action),
                    quantifierHelpers);
                provenance?.AnchorSubtree(
                    parts.EffectsBody,
                    LoweringSourceLocations.Path(domain, group.Action),
                    LoweringSourceLocations.ForAction(group.Action));
                branchSplits.Add((group.Action, group.Stages, parts));
            }
            ActionBodyParts? tailParts = null;
            if (entityLevel is not null) {
                tailParts = BuildActionBodyPartsForAction(entity, entityLevel, stageEnumTypeName,
                    postTransitionNotifyStages, previousStageNotifyStages,
                    loweringSourceStage: null, guardSourceStage: null,
                    domain, analysis, IsVoidAction(entityLevel), guardNames, ResultOverride(entityLevel),
                    quantifierHelpers);
                provenance?.AnchorSubtree(
                    tailParts.EffectsBody,
                    LoweringSourceLocations.Path(domain, entityLevel),
                    LoweringSourceLocations.ForAction(entityLevel));
            }

            var guardNodes = new List<Node>();
            var guardLocals = new List<Node>();
            var groupGuards = new List<Node>();
            foreach (var (_, stages, parts) in branchSplits) {
                var condition = InWatchedStages(
                    new Member(new ThisReference(), "CurrentStage"),
                    stageEnumTypeName!,
                    stages);
                groupGuards.Add(new IfStatement(condition, new Block(parts.GuardNodes)));
                guardLocals.AddRange(parts.GuardLocals);
                nodes.Add(new IfStatement(condition, parts.EffectsBody));
            }
            var allStages = branchSplits.SelectMany(branch => branch.Stages).ToList();
            if (tailParts is not null) {
                guardNodes.Add(new IfStatement(
                    InWatchedStages(new Member(new ThisReference(), "CurrentStage"), stageEnumTypeName!, allStages),
                    new Block(groupGuards),
                    new Block(tailParts.GuardNodes)));
                guardLocals.AddRange(tailParts.GuardLocals);
                nodes.AddRange(tailParts.EffectsBody.Nodes);
                locals.AddRange(tailParts.EffectsBody.Variables);
            }
            else {
                var stageFailure = FailureLowering.Return(actionResultType, new FailureLowering.Spec(
                    FailureKind.Stage,
                    new Constant($"'{representative.Name}' is not valid for the current stage on entity '{entity.Name}'."),
                    $"{entity.Name}.{representative.Name}",
                    Code: FailureCodes.At(domain.Name, $"{entity.Name}.{representative.Name}", FailureKind.Stage)));
                guardNodes.Add(new IfStatement(
                    InWatchedStages(new Member(new ThisReference(), "CurrentStage"), stageEnumTypeName!, allStages),
                    new Block(groupGuards),
                    new Block([stageFailure])));
                nodes.Add(stageFailure);
            }
            rollback = rollback with { Guards = guardNodes, GuardLocals = guardLocals };
        }

        Node returnType = isVoid
            ? new NamedTypeReference("DomainResult")
            : actionResultType;

        var mappedParameters = representative.Parameters
            .Select(p => new Parameter(p.Name, MapDomainTypeRef(p.Type, domain, analysis)))
            .ToList();
        var dispatch = BuildSubscriptionDispatch(
            domain, entity, representative, subHooks, new ThisReference(), returnType,
            stageEnumTypeName, $"{entity.Name}.{representative.Name}", analysis, methods);
        var methodName = representative.Name;
        AddScopedActionMethods(methods, methodName, returnType,
            mappedParameters,
            new Block(nodes, locals),
            DomainAccess.Demote(
                ActionGroupAccess(domain, variants), domain,
                [.. representative.Parameters.Select(p => MapDomainTypeRef(p.Type, domain, analysis)), returnType]),
            prologue: dispatch.Prologue.Count == 0 ? null : dispatch.Prologue,
            success: dispatch.Success.Count == 0 ? null : dispatch.Success,
            extraLocals: dispatch.Locals.Count == 0 ? null : dispatch.Locals,
            rollback: rollback);
        var representativePath = LoweringSourceLocations.Path(domain, representative);
        var representativeLocation = LoweringSourceLocations.ForAction(representative);
        provenance?.AddMethod(entity.Name, methodName, representativePath, representativeLocation);
        provenance?.AddMethod(entity.Name, ActionBodyPrefix + methodName, representativePath, representativeLocation);
    }

    // ── Lowering helpers ────────────────────────────────────────

    /// <summary>True when the action's declared result is a named view; the HTTP host projects the response view.</summary>
    internal static bool IsViewReturn(Domain domain, Action action) =>
        action.Result.Members.Count > 0
        && domain.Views.Any(view => string.Equals(view.Name, action.Result.Members[0].Type.TypeName, StringComparison.Ordinal));

    internal static Node? LowerActionToMethodBody(
        Entity entity, Action action,
        HashSet<string>? paramNames, string? stageEnumTypeName,
        IReadOnlySet<string>? postTransitionNotifyStages,
        IReadOnlySet<string>? previousStageNotifyStages,
        string? sourceStageName, Domain domain,
        INodeMetadataProvider analysis, bool isVoid = true, LocalNames? names = null,
        Node? methodResultType = null,
        IReadOnlySet<string>? hoistedRequiredNavigations = null,
        IReadOnlyDictionary<DomainExpression, Node>? aggregateFacts = null) {
        if (action.Effects.Count == 0) return null;
        Node actionResultType = methodResultType ?? (isVoid
            ? new NamedTypeReference("DomainResult")
            : new NamedTypeReference("DomainResult",
                TypeArguments: [MapDomainTypeRef(action.Result.Members[0].Type, domain, analysis)]));
        var context = CreateActionLoweringContext(
            entity, action, domain, analysis, actionResultType, paramNames,
            stageEnumTypeName, postTransitionNotifyStages, previousStageNotifyStages,
            sourceStageName, names, hoistedRequiredNavigations);
        if (aggregateFacts is not null)
            context = context with { AggregateFacts = aggregateFacts };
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
        var entryGuarded = analysis.RequireActionEntryPlan(action).RequiredReferenceParameterNames;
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
            PropertyTypeResolver: EffectLoweringPass.BuildPropertyTypeResolver(entity, domain, analysis),
            SourceEntityName: entity.Name) {
            BoolPredicateFailsClosed = true,
            QuantifierHelpers = quantifierHelpers,
            ActionPath = policyName is null ? null : $"{entity.Name}.{policyName}",
            ActiveGuard = policyName,
            ActiveFailureCodePath = policyName is null ? null : $"{entity.Name}.{policyName}",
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
            PropertyTypeResolver: EffectLoweringPass.BuildPropertyTypeResolver(entity, domain, analysis),
            ActionResultType: resultType,
            SourceEntityName: entity.Name) {
            ActiveGuard = policyName,
            ActiveFailureCodePath = $"{entity.Name}.{policyName}",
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