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
        var guardedRequiredNavigations = new HashSet<string>(StringComparer.Ordinal);

        // A value-type payload is checked where it enters the action (#612/#571): the same
        // ConstraintCheckWriter checks a create runs, so both hosts refuse the same members.
        nodes.AddRange(ValuePayloadGuardWriter.Guards(entity, action, domain, analysis, actionResultType));

        // A required reference parameter is guarded where it enters the action too, so passing null
        // returns a Required DomainFailure instead of dereferencing null in a guard or effect.
        var actionPath = $"{entity.Name}.{action.Name}";
        foreach (var parameter in action.Parameters) {
            if (!NeedsRequiredReferenceEntryGuard(parameter, domain, analysis))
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

        // Emit stage guard for stage-scoped actions.
        // Returns DomainResult[<T>].Failure(DomainFailure.Stage("'CheckOut' requires stage 'Active' on entity 'Patron'.", "Patron.CheckOut", "Active"))
        if (sourceStageName is not null && stageEnumTypeName is not null) {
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

        // Emit require guard clauses. Named entity policies are predicates, not
        // always-on invariants — they gate an action only when the action `require`s
        // them (FieldService AtCapacity must not block ClockIn / GoOffDuty).
        // A policy that reads an unlinked optional hop is false (#936), so the refusal
        // is Policy: the policy body is absence-safe, and no pre-guard answers Required
        // for a read that has a documented absent value.
        var establishedNullGuards = new HashSet<string>(StringComparer.Ordinal);
        foreach (var policy in action.Policies) {
            EmitRequiredNavigationGuardsForPolicy(
                policy, action, entity, analysis, nodes, guardedRequiredNavigations, FailureReturn);
            if (policy.IsInlineGuard) {
                var guardText = StructuralExpressionPrinter.PrintExpression(policy.Expression);
                var lowered = LowerInlineGuard(
                    policy.Expression, action, entity, domain, analysis, methodNames, actionResultType, guardText,
                    quantifierHelpers);
                lowered = SimplifyEstablishedNullGuards(lowered, establishedNullGuards);
                if (lowered.Value is Constant { Value: true })
                    continue;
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

        foreach (var stagePolicy in StagePoliciesEmittedByAction(action, entity, policyStageName, stageEnumTypeName)) {
            EmitRequiredNavigationGuardsForPolicy(
                stagePolicy, action, entity, analysis, nodes, guardedRequiredNavigations, FailureReturn);
        }
        EmitStagePolicyGuards(action, entity, policyStageName, stageEnumTypeName, nodes, actionResultType, FailureReturn, domain, analysis);

        // Required navigations read only by the effects body are guarded before its first read.
        var effectNavigationNames = new HashSet<string>(StringComparer.Ordinal);
        CollectRequiredNavigationNamesFromEffects(
            action.Effects, action, entity, analysis, effectNavigationNames,
            new HashSet<string>(StringComparer.Ordinal));
        EmitRequiredNavigationGuardsForNames(
            effectNavigationNames, action, entity, nodes, guardedRequiredNavigations, FailureReturn);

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
        return new Block(nodes, locals);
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
            string.Equals(type.Name, typeName, StringComparison.Ordinal))
        || domain.ImportedContracts.SelectMany(contract => contract.EntityKeys).Any(key =>
            string.Equals(key.ReferenceTypeName, typeName, StringComparison.Ordinal));

    internal static bool NeedsRequiredReferenceEntryGuard(
        Property parameter, Domain domain, INodeMetadataProvider analysis) =>
        EntityStructureAnalyzer.IsRequired(parameter)
        && !IsValuePayloadType(domain, parameter.Type.TypeName)
        && !TryResolveEnumType(domain, analysis, parameter.Type.TypeName, out _)
        && !RuntimeAnalysisCache.IsNonNullableValueType(domain, parameter.Type.TypeName);

    private static Relationship? RequiredToOneNavigation(Entity entity, string relationshipName) =>
        entity.Navigations.FirstOrDefault(navigation =>
            string.Equals(navigation.Name, relationshipName, StringComparison.Ordinal)
            && navigation.IsRequiredToOne());

    private static void EmitRequiredNavigationGuardsForPolicy(
        Policy policy, Action action, Entity entity, INodeMetadataProvider analysis,
        List<Node> nodes, HashSet<string> guarded,
        Func<FailureLowering.Spec, Node> failureReturn) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var visitedPolicies = new HashSet<string>(StringComparer.Ordinal);
        CollectRequiredNavigationNamesFromPolicy(
            policy, action, entity, analysis, names, visitedPolicies);
        EmitRequiredNavigationGuardsForNames(
            names, action, entity, nodes, guarded, failureReturn);
    }

    private static void EmitRequiredNavigationGuardsForNames(
        IEnumerable<string> names, Action action, Entity entity, List<Node> nodes,
        HashSet<string> guarded, Func<FailureLowering.Spec, Node> failureReturn) {
        foreach (var name in names) {
            if (guarded.Contains(name))
                continue;
            var navigation = RequiredToOneNavigation(entity, name);
            if (navigation is null)
                continue;
            guarded.Add(name);
            nodes.Add(new IfStatement(
                new Equal(new Member(new ThisReference(), ToPascalCase(navigation.Name)), new Constant(null!)),
                new Block([failureReturn(new FailureLowering.Spec(
                    FailureKind.Required,
                    new Constant($"'{action.Name}' requires a linked '{navigation.Name}' on entity '{entity.Name}'."),
                    $"{entity.Name}.{navigation.Name}"))])));
        }
    }

    private static void CollectRequiredNavigationNamesFromPolicy(
        Policy policy, Action action, Entity entity, INodeMetadataProvider analysis,
        HashSet<string> names, HashSet<string> visitedPolicies) {
        if (policy.IsInlineGuard) {
            CollectRequiredNavigationNames(
                policy.Expression, action, entity, analysis, names, visitedPolicies);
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
            definition.Expression, null, entity, analysis, names, visitedPolicies);
    }

    private static IEnumerable<Policy> StagePoliciesEmittedByAction(
        Action action, Entity entity, string? policyStageName, string? stageEnumTypeName) {
        IEnumerable<Policy> policies;
        if (policyStageName is not null) {
            var stage = entity.Stages.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, policyStageName, StringComparison.Ordinal));
            policies = stage?.Policies ?? [];
        }
        else if (stageEnumTypeName is not null) {
            policies = entity.Stages.SelectMany(stage => stage.Policies);
        }
        else {
            return [];
        }
        var result = new List<Policy>();
        foreach (var policy in policies) {
            if (PolicyGuardFacts.SuppressesStageGate(action, policy))
                continue;
            if (action.Policies.Any(candidate =>
                    string.Equals(candidate.Name, policy.Name, StringComparison.Ordinal)))
                continue;
            result.Add(policy);
        }
        return result;
    }

    private static HashSet<string> CollectHoistedRequiredNavigationNames(
        Action action, Entity entity, string? policyStageName, string? stageEnumTypeName,
        INodeMetadataProvider analysis) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var visitedPolicies = new HashSet<string>(StringComparer.Ordinal);
        foreach (var policy in action.Policies) {
            CollectRequiredNavigationNamesFromPolicy(
                policy, action, entity, analysis, names, visitedPolicies);
        }
        foreach (var policy in StagePoliciesEmittedByAction(action, entity, policyStageName, stageEnumTypeName)) {
            CollectRequiredNavigationNamesFromPolicy(
                policy, action, entity, analysis, names, visitedPolicies);
        }
        CollectRequiredNavigationNamesFromEffects(
            action.Effects, action, entity, analysis, names, visitedPolicies);
        // Only navigations guarded before the effects body may suppress the invoke-site guard.
        return names;
    }

    private static void CollectRequiredNavigationNamesFromEffects(
        IEnumerable<Effect> effects, Action action, Entity entity,
        INodeMetadataProvider analysis, HashSet<string> names, HashSet<string> visitedPolicies) {
        void Walk(IEnumerable<Effect> walkEffects) {
            foreach (var effect in walkEffects) {
                switch (effect) {
                    case AssignEffect assign:
                        CollectRequiredNavigationNames(
                            assign.Target, action, entity, analysis, names, visitedPolicies);
                        CollectRequiredNavigationNames(
                            assign.Value, action, entity, analysis, names, visitedPolicies);
                        break;
                    case ConditionalEffect conditional:
                        CollectRequiredNavigationNames(
                            conditional.Condition, action, entity, analysis, names, visitedPolicies);
                        Walk(conditional.ThenEffects);
                        if (conditional.ElseEffects is { Count: > 0 } elseEffects)
                            Walk(elseEffects);
                        break;
                    case CompositeEffect composite:
                        Walk(composite.Effects);
                        break;
                    case ForEachEffect loop:
                        if (loop.Where is not null) {
                            CollectRequiredNavigationNames(
                                loop.Where, action, entity, analysis, names, visitedPolicies);
                        }
                        Walk(loop.Body);
                        break;
                    case CreateEntityInstance create:
                        foreach (var binding in create.Initializers) {
                            CollectRequiredNavigationNames(
                                binding.Expression, action, entity, analysis, names, visitedPolicies);
                        }
                        break;
                    case CreateEntityInRelationshipEffect createIn:
                        foreach (var binding in createIn.Initializers) {
                            CollectRequiredNavigationNames(
                                binding.Expression, action, entity, analysis, names, visitedPolicies);
                        }
                        break;
                    case InvokeActionEffect invoke:
                        foreach (var binding in invoke.ParameterBindings) {
                            CollectRequiredNavigationNames(
                                binding.Expression, action, entity, analysis, names, visitedPolicies);
                        }
                        break;
                    case ForEachInvokeEffect invokeEach:
                        foreach (var binding in invokeEach.ParameterBindings) {
                            CollectRequiredNavigationNames(
                                binding.Expression, action, entity, analysis, names, visitedPolicies);
                        }
                        break;
                    case LinkEffect link:
                        CollectRequiredNavigationNames(
                            link.Target, action, entity, analysis, names, visitedPolicies);
                        break;
                    case UnlinkEffect unlink:
                        CollectRequiredNavigationNames(
                            unlink.Target, action, entity, analysis, names, visitedPolicies);
                        break;
                }
            }
        }
        Walk(effects);
    }

    private static void CollectRequiredNavigationNames(
        DomainExpression expression, Action? action, Entity entity,
        INodeMetadataProvider analysis, HashSet<string> names, HashSet<string> visitedPolicies) {
        switch (expression) {
            case RelationshipNavigation navigation: {
                var metadata = analysis.GetMetadata<PathRootMetadata>(navigation);
                var parameterRoot = metadata?.ParameterName is not null
                    || (metadata is null && action?.Parameters.Any(parameter =>
                        string.Equals(parameter.Name, navigation.RelationshipName, StringComparison.Ordinal)) == true);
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
                            reference.Policy.Expression, null, entity, analysis, names, visitedPolicies);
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
                        child, action, entity, analysis, names, visitedPolicies);
                }
                return;
        }
    }
}
