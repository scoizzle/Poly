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
        Domain domain, INodeMetadataProvider analysis) =>
        nodes.AddRange(StagePolicyGuards(action, entity, policyStageName, stageEnumTypeName,
            subject: new ThisReference(), messageSuffix: null, resultType: resultType, failureReturn,
            domain, analysis));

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
        Domain domain, INodeMetadataProvider analysis) {
        var name = action?.Name ?? "Create";
        var checks = new List<Node>();
        void EmitOne(Policy policy, Stage stage, List<Node> into) {
            if (action is not null && PolicyGuardFacts.SuppressesStageGate(action, policy))
                return;
            // #545: the action's own `require P` already emitted this gate above, so the stage copy is dead
            // (the first guard returned). Same-name `not_P` and `P` are different checks and both stay. Only the
            // gate (no message suffix): the re-check after the body (#518/#577) is the invariant, not a duplicate.
            if (messageSuffix is null && action is not null
                && action.Policies.Any(p => string.Equals(p.Name, policy.Name, StringComparison.Ordinal)))
                return;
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
                IsInfalliblePolicy(entity, policyDefinition, domain, analysis)));
        }

        if (policyStageName is not null) {
            var stage = entity.Stages.FirstOrDefault(s =>
                string.Equals(s.Name, policyStageName, StringComparison.Ordinal));
            if (stage is null)
                return checks;
            foreach (var policy in stage.Policies)
                EmitOne(policy, stage, checks);
            return checks;
        }

        if (stageEnumTypeName is null)
            return checks;
        foreach (var stage in entity.Stages) {
            if (stage.Policies.Count == 0)
                continue;
            var stageChecks = new List<Node>();
            foreach (var policy in stage.Policies)
                EmitOne(policy, stage, stageChecks);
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

    /// <summary>
    /// One named-policy guard (#1549): evaluate the result-typed policy method, stop with
    /// <c>FailureKind.Arithmetic</c> and the policy name as Guard when the predicate cannot be evaluated
    /// (so <c>require not P</c> fails closed too), then refuse with <c>FailureKind.Policy</c> when the
    /// predicate is false (or true for a negated guard). The local is scoped to this block.
    /// </summary>
    private static Node PolicyGuardBlock(
        Node subject, string policyName, bool negated, string elementPath, string refusalMessage,
        Node resultType, Func<FailureLowering.Spec, Node> failureReturn, bool infallible) {
        var policyFailure = failureReturn(new FailureLowering.Spec(
            FailureKind.Policy, new Constant(refusalMessage), elementPath, policyName));
        var body = new List<Node>();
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
    private static Block BuildActionBodyWithGuards(
        Action action, Entity entity, Node? effectsBody,
        Domain domain, string? sourceStageName, string? stageEnumTypeName,
        bool isVoid, INodeMetadataProvider analysis, string? policyStageName = null,
        Node? methodResultType = null, LocalNames? names = null,
        QuantifierHelperSink? quantifierHelpers = null, bool hasOuterVersion = false) {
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

        // Collect all nodes: require guards first, then effects
        var nodes = new List<Node>();
        var locals = new List<Node>();

        // A value-type payload is checked where it enters the action (#612/#571): the same
        // ConstraintCheckWriter checks a create runs, so both hosts refuse the same members.
        nodes.AddRange(ValuePayloadGuardWriter.Guards(entity, action, domain, analysis, actionResultType));

        // A required reference parameter is guarded where it enters the action too, so passing null
        // returns a Required DomainFailure instead of dereferencing null in a guard or effect.
        var actionPath = $"{entity.Name}.{action.Name}";
        foreach (var parameter in action.Parameters) {
            if (!NeedsRequiredReferenceEntryGuard(action, parameter, domain, analysis))
                continue;
            nodes.Add(new IfStatement(
                new Equal(new Parameter(parameter.Name), new Constant(null)),
                new Block([FailureReturn(new FailureLowering.Spec(
                    FailureKind.Required,
                    new Constant($"'{parameter.Name}' is required."),
                    actionPath))])));
        }

        // Loop-guard backstop shares NoteAutomaticStage with the simulator.
        if (EffectHelpers.HasAutomaticTransitions(entity))
            nodes.Add(new Invoke(new Member(new ThisReference(), "ClearAutomaticStageChain")));

        // #1597: a guard or effect condition that reads mutable state (a property some effect
        // assigns, or a collection) registers the receiver's version. Pure append-only actions
        // whose guards read only construction inputs keep no dependency and write no token.
        var dependencyFacts = ConcurrencyDependencyFacts.For(domain);
        var relevantStagePolicies = RelevantStagePolicies(entity, policyStageName ?? sourceStageName, stageEnumTypeName);
        var readsMutable = dependencyFacts.ActionReadsMutableState(entity, action)
            || dependencyFacts.PoliciesReadMutableState(entity, relevantStagePolicies);

        // Emit stage guard for stage-scoped actions.
        // Returns DomainResult[<T>].Failure(DomainFailure.Stage("'CheckOut' requires stage 'Active' on entity 'Patron'.", "Patron.CheckOut", "Active"))
        if (sourceStageName is not null && stageEnumTypeName is not null) {
            // The stage gate reads CurrentStage: a concurrent transition must collide with the action (#1590).
            nodes.Add(ActionScopeCall("RequireVersion", new ThisReference()));
            nodes.Add(new IfStatement(
                new NotEqual(
                    new Member(new ThisReference(), "CurrentStage"),
                    new Member(
                        new NamedTypeReference(stageEnumTypeName),
                        sourceStageName)),
                new Block([
                    FailureReturn(new FailureLowering.Spec(
                        FailureKind.Stage,
                        new Constant($"'{action.Name}' requires stage '{sourceStageName}' on entity '{entity.Name}'."),
                        $"{entity.Name}.{action.Name}", sourceStageName))
                ])));
        }
        else if (readsMutable && !hasOuterVersion) {
            nodes.Add(ActionScopeCall("RequireVersion", new ThisReference()));
        }

        var actionParameterNames = action.Parameters
            .Select(parameter => parameter.Name)
            .ToHashSet(StringComparer.Ordinal);
        var actionParameterEntityTypes = action.Parameters
            .Where(parameter => domain.Types.OfType<Entity>().Any(candidate =>
                string.Equals(candidate.Name, parameter.Type.TypeName, StringComparison.Ordinal)))
            .ToDictionary(
                parameter => parameter.Name,
                parameter => (EntityName: parameter.Type.TypeName,
                    Required: Poly.DomainModeling.Analysis.EntityStructureAnalyzer.IsRequired(parameter)),
                StringComparer.Ordinal);
        foreach (var condition in dependencyFacts.ActionEffectConditions(action))
            nodes.AddRange(dependencyFacts.CrossEntityVersionStatements(
                entity, condition, actionParameterNames, actionParameterEntityTypes));

        // Emit require guard clauses. Named entity policies are predicates, not
        // always-on invariants — they gate an action only when the action `require`s
        // them (FieldService AtCapacity must not block ClockIn / GoOffDuty).
        // A policy that reads an unlinked optional hop is false (#936), so the refusal
        // is Policy: the policy body is absence-safe, and no pre-guard answers Required
        // for a read that has a documented absent value.
        var establishedNullGuards = new HashSet<string>(StringComparer.Ordinal);
        foreach (var policy in action.Policies) {
            if (policy.IsInlineGuard) {
                var guardText = StructuralExpressionPrinter.PrintExpression(policy.Expression);
                var lowered = LowerInlineGuard(
                    policy.Expression, action, entity, domain, analysis, methodNames, actionResultType, guardText,
                    quantifierHelpers);
                lowered = SimplifyEstablishedNullGuards(lowered, establishedNullGuards);
                if (lowered.Value is Constant { Value: true })
                    continue;
                nodes.AddRange(ConcurrencyDependencyFacts.For(domain).CrossEntityVersionStatements(
                    entity, policy.Expression,
                    actionParameterNames,
                    actionParameterEntityTypes));
                nodes.AddRange(lowered.Statements);
                locals.AddRange(lowered.Variables);
                var guardFailure = FailureReturn(new FailureLowering.Spec(
                    FailureKind.Policy,
                    new Constant($"'{action.Name}' blocked by guard '{guardText}'."),
                    $"{entity.Name}.{action.Name}", guardText));
                if (lowered.Value is Constant { Value: false }) {
                    nodes.Add(guardFailure);
                    return new Block(nodes, locals);
                }
                nodes.Add(new IfStatement(
                    new Syntactic.Not(lowered.Value),
                    new Block([guardFailure])));
                continue;
            }
            var negated = PolicyNegation.TryGetNegated(policy.Name, out var realName);
            if (!negated)
                realName = policy.Name;
            var policyDefinition = entity.Policies.FirstOrDefault(p =>
                string.Equals(p.Name, realName, StringComparison.Ordinal)) ?? policy;
            nodes.Add(PolicyGuardBlock(
                new ThisReference(), realName, negated,
                $"{entity.Name}.{action.Name}",
                $"'{action.Name}' blocked by policy '{realName}'.",
                actionResultType, FailureReturn,
                IsInfalliblePolicy(entity, policyDefinition, domain, analysis)));
        }

        EmitStagePolicyGuards(action, entity, policyStageName, stageEnumTypeName, nodes, actionResultType, FailureReturn, domain, analysis);

        // Append the effects body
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
                if (!TryWrapReturningNodes(nodes, actionResultType, action.Name)) {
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
            var postStageName = stageEnumTypeName is null
                ? policyStageName ?? sourceStageName ?? entity.InitialStage?.Name
                : null;
            nodes.InsertRange(nodes.Count - 1, StagePolicyGuards(
                action, entity, postStageName, stageEnumTypeName, subject: new ThisReference(),
                messageSuffix: stage => $" It would leave stage '{stage.Name}' invalid.",
                resultType: actionResultType, failureReturn: FailureReturn, domain, analysis));
        }

        // Block is a sequence; an empty action body is an empty block.
        return new Block(DeduplicateVersionCalls(nodes), locals);
    }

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
    private static bool TryWrapReturningNodes(List<Node> nodes, Node actionResultType, string actionName) {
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

    private static bool TryWrapReturningNode(Node node, Node actionResultType, string actionName, out Node wrapped) {
        switch (node) {
            case Block block: {
                var inner = block.Nodes.ToList();
                if (!TryWrapReturningNodes(inner, actionResultType, actionName)) {
                    wrapped = node;
                    return false;
                }
                wrapped = new Block(inner, block.Variables);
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
        QuantifierHelperSink? quantifierHelpers = null) {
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
            PropertyTypeResolver: EffectLoweringPass.BuildPropertyTypeResolver(entity),
            ActionResultType: actionResultType,
            SourceEntityName: entity.Name,
            Names: names) {
            ActionEnumParameterNames = GetEnumParameterNames(action, domain, analysis),
            ActionEntityName = entity.Name,
            ParameterEntityTypes = ActionParameterEntityTypes(action, domain),
            ActiveGuard = guardText,
            ActionPath = $"{entity.Name}.{action.Name}",
            QuantifierHelpers = quantifierHelpers
        };
        return new DomainExpressionLoweringPass(context).LowerCondition(expression, new ThisReference());
    }

    private static bool IsValuePayloadType(Domain domain, string typeName) =>
        domain.Types.OfType<ValueType>().Any(type =>
            string.Equals(type.Name, typeName, StringComparison.Ordinal))
        || domain.ImportedContracts.SelectMany(contract => contract.Types).Any(type =>
            string.Equals(type.Name, typeName, StringComparison.Ordinal));

    internal static bool NeedsRequiredReferenceEntryGuard(
        Action action, Property parameter, Domain domain, INodeMetadataProvider analysis) =>
        EntityStructureAnalyzer.IsRequired(parameter)
        && !IsValuePayloadType(domain, parameter.Type.TypeName)
        && !TryResolveEnumType(domain, analysis, parameter.Type.TypeName, out _)
        && !RuntimeAnalysisCache.IsNonNullableValueType(domain, parameter.Type.TypeName)
        && RequiredReferenceParameterNeedsEntryGuard(action, parameter.Name);

    private static bool RequiredReferenceParameterNeedsEntryGuard(Action action, string name) {
        if (action.Policies.Any(policy => DomainExpressionReferences(policy.Expression, name)))
            return true;
        return EffectsNeedEntryGuard(action.Effects, name);
    }

    private static bool EffectsNeedEntryGuard(IEnumerable<Effect> effects, string name) {
        foreach (var effect in effects) {
            switch (effect) {
                case AssignEffect assign when ExpressionNeedsEntryGuard(assign.Value, name):
                    return true;
                case ConditionalEffect conditional:
                    if (DomainExpressionReferences(conditional.Condition, name)
                        || EffectsNeedEntryGuard(conditional.ThenEffects, name)
                        || (conditional.ElseEffects is { Count: > 0 } elseEffects
                            && EffectsNeedEntryGuard(elseEffects, name)))
                        return true;
                    break;
                case CompositeEffect composite:
                    if (EffectsNeedEntryGuard(composite.Effects, name))
                        return true;
                    break;
                case ForEachEffect loop:
                    if ((loop.Where is not null && DomainExpressionReferences(loop.Where, name))
                        || EffectsNeedEntryGuard(loop.Body, name))
                        return true;
                    break;
                case CreateEntityInstance create:
                    if (create.Initializers.Any(binding => ExpressionNeedsEntryGuard(binding.Expression, name)))
                        return true;
                    break;
                case CreateEntityInRelationshipEffect createIn:
                    if (createIn.Initializers.Any(binding => ExpressionNeedsEntryGuard(binding.Expression, name)))
                        return true;
                    break;
                case InvokeActionEffect invoke:
                    if (invoke.ParameterBindings.Any(binding => ExpressionNeedsEntryGuard(binding.Expression, name)))
                        return true;
                    break;
            }
        }
        return false;
    }

    private static bool ExpressionNeedsEntryGuard(DomainExpression expression, string name) {
        if (!DomainExpressionReferences(expression, name))
            return false;
        if (expression is Poly.DomainModeling.Ontology.ParameterAccess { Name: var parameterName }
            && string.Equals(parameterName, name, StringComparison.Ordinal))
            return false;
        if (expression is Poly.DomainModeling.Ontology.PropertyAccess { Name: var propertyName }
            && string.Equals(propertyName, name, StringComparison.Ordinal))
            return false;
        return true;
    }

    private static bool DomainExpressionReferences(DomainExpression expression, string name) {
        if (expression is Poly.DomainModeling.Ontology.ParameterAccess { Name: var parameterName }
            && string.Equals(parameterName, name, StringComparison.Ordinal))
            return true;
        if (expression is Poly.DomainModeling.Ontology.PropertyAccess { Name: var propertyName }
            && string.Equals(propertyName, name, StringComparison.Ordinal))
            return true;
        if (expression is Poly.DomainModeling.Ontology.RelationshipNavigation navigation
            && string.Equals(navigation.RelationshipName, name, StringComparison.Ordinal))
            return true;
        if (expression is Poly.DomainModeling.Ontology.AnyExpr any
            && string.Equals(any.RelationshipName, name, StringComparison.Ordinal))
            return true;
        if (expression is Poly.DomainModeling.Ontology.AllExpr all
            && string.Equals(all.RelationshipName, name, StringComparison.Ordinal))
            return true;
        if (expression is Poly.DomainModeling.Ontology.NoneExpr none
            && string.Equals(none.RelationshipName, name, StringComparison.Ordinal))
            return true;
        if (expression is Poly.DomainModeling.Ontology.CountExpr count
            && string.Equals(count.RelationshipName, name, StringComparison.Ordinal))
            return true;
        if (expression is Poly.DomainModeling.Ontology.SumExpr sum
            && string.Equals(sum.RelationshipName, name, StringComparison.Ordinal))
            return true;
        foreach (var child in expression.Children) {
            if (child is DomainExpression nested && DomainExpressionReferences(nested, name))
                return true;
        }
        return false;
    }
}