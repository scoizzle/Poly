using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;
using Divide = Poly.DomainModeling.Ontology.Divide;
using Modulo = Poly.DomainModeling.Ontology.Modulo;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// #502: numeric division and modulo by zero fail closed. A literal zero divisor is an error
/// (<see cref="DomainModelDiagnosticCodes.DivisionByZero"/>); a divisor whose interval can include
/// zero is a warning under the same code. Declared constraints and the action/stage guards,
/// branch conditions and match arm conditions refine an environment (<see cref="EffectInvariantAnalyzer.Refine"/>)
/// and a small set of proven-nonzero names, so a range(1, 10) property, `if Q != 0`, or a
/// `require Q > 0` guard suppresses the warning. One walk per action context and one report per
/// expression node keep warnings from repeating across stage contexts.
/// </summary>
internal sealed class NumericDivisionAnalyzer : INodeAnalyzer {
    public const string Id = "DomainNumericDivision";
    public string PassName => Id;

    public void Analyze(AnalysisContext context, Node node) {
        if (node is Domain domain) {
            var model = context.GetMetadata<DomainTypeModelMetadata>(domain)?.Model
                ?? throw new InvalidOperationException(
                    $"The {Id} pass reads {nameof(DomainTypeModelMetadata)} on domain '{domain.Name}', which the " +
                    $"{ExpressionTypeAnalyzer.Id} pass stamps; it is absent, so that pass did not run before this one.");
            new Run(context, domain, model).WalkDomain();
            return;
        }
        this.AnalyzeChildren(context, node);
    }

    private sealed class Run(AnalysisContext context, Domain domain, DomainTypeModel model) {
        private readonly HashSet<Node> _reportedErrors = new(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        private readonly HashSet<Node> _reportedWarnings = new(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        private readonly Dictionary<Entity, EffectInvariantAnalyzer.GuardAxes> _axes = new(ReferenceEqualityComparer.Instance);

        public void WalkDomain() {
            foreach (var entity in domain.Types.OfType<Entity>()) {
                var declared = DeclaredEnv(entity);
                var axes = AxesOf(entity);

                foreach (var prop in DirectRelationshipFacts.GetProperties(domain, entity, context))
                    foreach (var dv in prop.Constraints.OfType<DefaultValueConstraint>())
                        WalkExpression(dv.Expression, entity, null, declared, null, []);

                foreach (var policy in entity.Policies)
                    WalkExpression(policy.Expression, entity, null, declared, null, []);

                if (entity.Stages.Count == 0) {
                    foreach (var action in entity.Actions)
                        WalkAction(entity, action, null, declared, axes);
                }
                else {
                    // An entity-level action is valid in every stage, so a stage policy's guard can
                    // prove its divisor nonzero in one context; one report per node dedupes the rest.
                    foreach (var action in entity.Actions)
                        foreach (var stage in entity.Stages)
                            WalkAction(entity, action, stage, declared, axes);
                }
                foreach (var stage in entity.Stages) {
                    foreach (var policy in stage.Policies)
                        WalkExpression(policy.Expression, entity, null, declared, null, []);
                    foreach (var action in stage.Actions)
                        WalkAction(entity, action, stage, declared, axes);
                    WalkEffects(stage.OnEntryEffects, entity, null, declared, null, []);
                    WalkEffects(stage.OnExitEffects, entity, null, declared, null, []);
                    foreach (var sub in stage.Subscriptions)
                        WalkEffects(sub.Effects, entity, null, declared, null, []);
                }
                foreach (var sub in entity.Subscriptions)
                    WalkEffects(sub.Effects, entity, null, declared, null, []);
            }

            foreach (var function in domain.Functions) {
                var env = new Dictionary<string, AbstractValue>(StringComparer.Ordinal);
                foreach (var parameter in function.Parameters)
                    env[parameter.Name] = AbstractValue.From(parameter.Constraints);
                WalkExpression(function.Body, NoEntity, null, env, env, []);
            }
        }

        private static readonly Entity NoEntity = new("__None",
            Properties: [], Actions: [], Policies: [], Stages: []);

        private void WalkAction(Entity entity, Action action, Stage? stage,
            IReadOnlyDictionary<string, AbstractValue> declared, EffectInvariantAnalyzer.GuardAxes axes) {
            var env = new Dictionary<string, AbstractValue>(declared, StringComparer.Ordinal);
            var paramEnv = new Dictionary<string, AbstractValue>(StringComparer.Ordinal);
            foreach (var parameter in action.Parameters) {
                var value = AbstractValue.From(parameter.Constraints);
                paramEnv[parameter.Name] = value;
                env[parameter.Name] = value;
            }
            var nonzero = new HashSet<string>(StringComparer.Ordinal);
            foreach (var guard in PolicyGuardFacts.Guards(action, stage)) {
                PolicyGuardFacts.Refine(env, guard, entity, args: null, instantiate: null, axes, domain: domain);
                if (!guard.Negated)
                    ApplyFacts(nonzero, guard.Policy.Expression, true);
            }
            foreach (var policy in action.Policies)
                WalkExpression(policy.Expression, entity, action, env, paramEnv, nonzero);
            WalkEffects(action.Effects, entity, action, env, paramEnv, nonzero);
        }

        private void WalkEffects(IReadOnlyList<Effect> effects, Entity entity, Action? action,
            Dictionary<string, AbstractValue> env, IReadOnlyDictionary<string, AbstractValue>? paramEnv,
            HashSet<string> nonzero) {
            foreach (var effect in effects) {
                switch (effect) {
                    case AssignEffect assign:
                        WalkExpression(assign.Value, entity, action, env, paramEnv, nonzero);
                        if (assign.Target is PropertyAccess target) {
                            var valueNonzero = ProvenNonzero(assign.Value, entity, action, env, paramEnv, nonzero);
                            var prop = DirectRelationshipFacts.TryGetProperty(domain, entity, target.Name, context, out var found)
                                ? found
                                : null;
                            if (prop is not null) {
                                var value = EffectInvariantAnalyzer.Eval(
                                    assign.Value, entity, action, env, paramEnv, domain: domain);
                                env[target.Name] = AbstractValue.From(prop.Constraints).Merge(value);
                            }
                            if (valueNonzero) nonzero.Add(target.Name);
                            else nonzero.Remove(target.Name);
                        }
                        break;
                    case ConditionalEffect cond:
                        WalkExpression(cond.Condition, entity, action, env, paramEnv, nonzero); {
                            var thenEnv = CloneEnv(env);
                            var thenFacts = new HashSet<string>(nonzero, StringComparer.Ordinal);
                            EffectInvariantAnalyzer.Refine(thenEnv, cond.Condition, AxesOf(entity), domain: domain);
                            ApplyFacts(thenFacts, cond.Condition, true);
                            WalkEffects(cond.ThenEffects, entity, action, thenEnv, paramEnv, thenFacts);
                        }
                        if (cond.ElseEffects is not null) {
                            var elseEnv = CloneEnv(env);
                            var elseFacts = new HashSet<string>(nonzero, StringComparer.Ordinal);
                            EffectInvariantAnalyzer.RefineNegated(elseEnv, cond.Condition, AxesOf(entity), domain: domain);
                            ApplyFacts(elseFacts, cond.Condition, false);
                            WalkEffects(cond.ElseEffects, entity, action, elseEnv, paramEnv, elseFacts);
                        }
                        ResetAssigned(entity, env, nonzero, AssignedNames(cond.ThenEffects));
                        if (cond.ElseEffects is not null)
                            ResetAssigned(entity, env, nonzero, AssignedNames(cond.ElseEffects));
                        break;
                    case CompositeEffect composite:
                        WalkEffects(composite.Effects, entity, action, env, paramEnv, nonzero);
                        break;
                    case CreateEntityInstance create:
                        foreach (var init in create.Initializers)
                            WalkExpression(init.Expression, entity, action, env, paramEnv, nonzero);
                        break;
                    case CreateEntityInRelationshipEffect createIn:
                        foreach (var init in createIn.Initializers)
                            WalkExpression(init.Expression, entity, action, env, paramEnv, nonzero);
                        break;
                    case InvokeActionEffect invoke:
                        foreach (var binding in invoke.ParameterBindings)
                            WalkExpression(binding.Expression, entity, action, env, paramEnv, nonzero);
                        break;
                    case ForEachEffect loop:
                        if (loop.Where is not null)
                            WalkExpression(loop.Where, entity, action, env, paramEnv, nonzero); {
                            var bodyEnv = CloneEnv(env);
                            var bodyFacts = new HashSet<string>(nonzero, StringComparer.Ordinal);
                            if (loop.Where is not null) {
                                EffectInvariantAnalyzer.Refine(bodyEnv, loop.Where, AxesOf(entity), domain: domain);
                                ApplyFacts(bodyFacts, loop.Where, true);
                            }
                            WalkEffects(loop.Body, entity, action, bodyEnv, paramEnv, bodyFacts);
                        }
                        ResetAssigned(entity, env, nonzero, AssignedNames(loop.Body));
                        break;
                    case ForEachInvokeEffect fanOut:
                        foreach (var binding in fanOut.ParameterBindings)
                            WalkExpression(binding.Expression, entity, action, env, paramEnv, nonzero);
                        break;
                }
            }
        }

        private void ResetAssigned(Entity entity, Dictionary<string, AbstractValue> env,
            HashSet<string> nonzero, IReadOnlySet<string> assigned) {
            foreach (var name in assigned) {
                var prop = DirectRelationshipFacts.TryGetProperty(domain, entity, name, context, out var found)
                    ? found
                    : null;
                if (prop is not null)
                    env[name] = AbstractValue.From(prop.Constraints);
                nonzero.Remove(name);
            }
        }

        private static HashSet<string> AssignedNames(IEnumerable<Effect> effects) {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var effect in effects) {
                switch (effect) {
                    case AssignEffect { Target: PropertyAccess target }:
                        names.Add(target.Name);
                        break;
                    case CompositeEffect composite:
                        names.UnionWith(AssignedNames(composite.Effects));
                        break;
                    case ConditionalEffect conditional:
                        names.UnionWith(AssignedNames(conditional.ThenEffects));
                        if (conditional.ElseEffects is not null)
                            names.UnionWith(AssignedNames(conditional.ElseEffects));
                        break;
                    case ForEachEffect loop:
                        names.UnionWith(AssignedNames(loop.Body));
                        break;
                }
            }
            return names;
        }

        private void WalkExpression(DomainExpression expr, Entity entity, Action? action,
            IReadOnlyDictionary<string, AbstractValue> env,
            IReadOnlyDictionary<string, AbstractValue>? paramEnv,
            HashSet<string> nonzero) {
            switch (expr) {
                case Divide divide:
                    CheckDivision(divide, divide.Right, "division", entity, action, env, paramEnv, nonzero);
                    WalkExpression(divide.Left, entity, action, env, paramEnv, nonzero);
                    WalkExpression(divide.Right, entity, action, env, paramEnv, nonzero);
                    return;
                case Modulo modulo:
                    CheckDivision(modulo, modulo.Right, "modulo", entity, action, env, paramEnv, nonzero);
                    WalkExpression(modulo.Left, entity, action, env, paramEnv, nonzero);
                    WalkExpression(modulo.Right, entity, action, env, paramEnv, nonzero);
                    return;
                case MatchExpr match: {
                        var currentEnv = CloneEnv(env);
                        var currentFacts = new HashSet<string>(nonzero, StringComparer.Ordinal);
                        foreach (var arm in match.Arms) {
                            WalkExpression(arm.Condition, entity, action, currentEnv, paramEnv, currentFacts);
                            var armEnv = CloneEnv(currentEnv);
                            var armFacts = new HashSet<string>(currentFacts, StringComparer.Ordinal);
                            EffectInvariantAnalyzer.Refine(armEnv, arm.Condition, AxesOf(entity), domain: domain);
                            ApplyFacts(armFacts, arm.Condition, true);
                            WalkExpression(arm.Value, entity, action, armEnv, paramEnv, armFacts);
                            EffectInvariantAnalyzer.RefineNegated(currentEnv, arm.Condition, AxesOf(entity), domain: domain);
                            ApplyFacts(currentFacts, arm.Condition, false);
                        }
                        WalkExpression(match.Else, entity, action, currentEnv, paramEnv, currentFacts);
                        return;
                    }
                case And conjunction: {
                        WalkExpression(conjunction.Left, entity, action, env, paramEnv, nonzero);
                        var rightEnv = CloneEnv(env);
                        var rightFacts = new HashSet<string>(nonzero, StringComparer.Ordinal);
                        EffectInvariantAnalyzer.Refine(rightEnv, conjunction.Left, AxesOf(entity), domain: domain);
                        ApplyFacts(rightFacts, conjunction.Left, true);
                        WalkExpression(conjunction.Right, entity, action, rightEnv, paramEnv, rightFacts);
                        return;
                    }
                case Or disjunction: {
                        WalkExpression(disjunction.Left, entity, action, env, paramEnv, nonzero);
                        var rightEnv = CloneEnv(env);
                        var rightFacts = new HashSet<string>(nonzero, StringComparer.Ordinal);
                        EffectInvariantAnalyzer.RefineNegated(rightEnv, disjunction.Left, AxesOf(entity), domain: domain);
                        ApplyFacts(rightFacts, disjunction.Left, false);
                        WalkExpression(disjunction.Right, entity, action, rightEnv, paramEnv, rightFacts);
                        return;
                    }
                case AnyExpr any:
                    WalkQuantifierBody(any.RelationshipName, any.Body, entity, action, paramEnv);
                    return;
                case AllExpr all:
                    WalkQuantifierBody(all.RelationshipName, all.Body, entity, action, paramEnv);
                    return;
                case NoneExpr none:
                    WalkQuantifierBody(none.RelationshipName, none.Body, entity, action, paramEnv);
                    return;
                case CountExpr count:
                    if (count.Body is not null)
                        WalkQuantifierBody(count.RelationshipName, count.Body, entity, action, paramEnv);
                    return;
                case FunctionCall call:
                    foreach (var argument in call.Arguments)
                        WalkExpression(argument, entity, action, env, paramEnv, nonzero);
                    return;
                default:
                    foreach (var child in expr.Children.OfType<DomainExpression>())
                        WalkExpression(child, entity, action, env, paramEnv, nonzero);
                    return;
            }
        }

        private void WalkQuantifierBody(string relationshipName, DomainExpression body, Entity entity,
            Action? action, IReadOnlyDictionary<string, AbstractValue>? paramEnv) {
            var targetName = entity.Navigations.FirstOrDefault(n =>
                string.Equals(n.Name, relationshipName, StringComparison.Ordinal))?.Target.TypeName;
            var target = targetName is null ? null : domain.Types.OfType<Entity>()
                .FirstOrDefault(e => string.Equals(e.Name, targetName, StringComparison.Ordinal));
            var env = target is null ? new Dictionary<string, AbstractValue>(StringComparer.Ordinal) : DeclaredEnv(target);
            WalkExpression(body, target ?? entity, action, env, paramEnv: null, []);
        }

        private void CheckDivision(DomainExpression node, DomainExpression divisor, string operation,
            Entity entity, Action? action,
            IReadOnlyDictionary<string, AbstractValue> env,
            IReadOnlyDictionary<string, AbstractValue>? paramEnv,
            HashSet<string> nonzero) {
            var binary = context.GetMetadata<TypedExpressionMetadata>(node)?.Binary;
            if (binary is null || binary.Kind is not (NumericKind.Integer64 or NumericKind.Decimal))
                return;
            if (IsLiteralZero(divisor)) {
                if (_reportedErrors.Add(node))
                    context.ReportError(node,
                        $"{operation} by a literal zero divisor is undefined.",
                        DomainModelDiagnosticCodes.DivisionByZero);
                return;
            }
            if (ProvenNonzero(divisor, entity, action, env, paramEnv, nonzero))
                return;
            if (_reportedWarnings.Add(node))
                context.ReportWarning(node,
                    $"{operation} divisor may be zero; prove it nonzero with a range or guard.",
                    DomainModelDiagnosticCodes.DivisionByZero);
        }

        private bool ProvenNonzero(DomainExpression divisor, Entity entity, Action? action,
            IReadOnlyDictionary<string, AbstractValue> env,
            IReadOnlyDictionary<string, AbstractValue>? paramEnv,
            HashSet<string> nonzero) {
            switch (divisor) {
                case Literal literal when ExactNumber.TryFrom(literal.Value) is { } exact:
                    return exact.ToDecimal() != 0m;
                case Negate negate:
                    return ProvenNonzero(negate.Operand, entity, action, env, paramEnv, nonzero);
                case PropertyAccess property:
                    if (nonzero.Contains(property.Name)) return true;
                    break;
                case ParameterAccess parameter:
                    if (nonzero.Contains(parameter.Name)) return true;
                    break;
            }
            var range = EffectInvariantAnalyzer.Eval(divisor, entity, action, env, paramEnv, domain: domain).NumericRange;
            return range is { Min: > 0m } or { Max: < 0m };
        }

        private static bool IsLiteralZero(DomainExpression expr) => expr switch {
            Literal literal => ExactNumber.TryFrom(literal.Value) is { } exact && exact.ToDecimal() == 0m,
            Negate negate => IsLiteralZero(negate.Operand),
            _ => false,
        };

        private Dictionary<string, AbstractValue> DeclaredEnv(Entity entity) {
            var env = new Dictionary<string, AbstractValue>(StringComparer.Ordinal);
            foreach (var prop in DirectRelationshipFacts.GetProperties(domain, entity, context))
                env[prop.Name] = AbstractValue.From(prop.Constraints);
            return env;
        }

        private static Dictionary<string, AbstractValue> CloneEnv(IReadOnlyDictionary<string, AbstractValue> env) =>
            new(env, StringComparer.Ordinal);

        private EffectInvariantAnalyzer.GuardAxes AxesOf(Entity entity) {
            if (_axes.TryGetValue(entity, out var axes)) return axes;
            var effective = DirectRelationshipFacts.GetProperties(domain, entity, context);
            axes = new EffectInvariantAnalyzer.GuardAxes(
                effective.Where(p => model.KindOf(model.OfProperty(p)) == NumericKind.Integer64)
                    .Select(p => p.Name).ToHashSet(StringComparer.Ordinal),
                effective.Where(p => !EntityStructureAnalyzer.IsRequired(p))
                    .Select(p => p.Name).ToHashSet(StringComparer.Ordinal));
            _axes[entity] = axes;
            return axes;
        }

        /// <summary>Adds the nonzero names a condition implies when it has truth <paramref name="truth"/>.</summary>
        private static void ApplyFacts(HashSet<string> facts, DomainExpression condition, bool truth) {
            switch (condition) {
                case Not not:
                    ApplyFacts(facts, not.Operand, !truth);
                    return;
                case And both when truth:
                    ApplyFacts(facts, both.Left, true);
                    ApplyFacts(facts, both.Right, true);
                    return;
                case Or either when !truth:
                    ApplyFacts(facts, either.Left, false);
                    ApplyFacts(facts, either.Right, false);
                    return;
                case And conjunction: {
                        var left = new HashSet<string>(StringComparer.Ordinal);
                        var right = new HashSet<string>(StringComparer.Ordinal);
                        ApplyFacts(left, conjunction.Left, false);
                        ApplyFacts(right, conjunction.Right, false);
                        left.IntersectWith(right);
                        facts.UnionWith(left);
                        return;
                    }
                case Or disjunction: {
                        var left = new HashSet<string>(StringComparer.Ordinal);
                        var right = new HashSet<string>(StringComparer.Ordinal);
                        ApplyFacts(left, disjunction.Left, true);
                        ApplyFacts(right, disjunction.Right, true);
                        left.IntersectWith(right);
                        facts.UnionWith(left);
                        return;
                    }
                case Comparison comparison:
                    ApplyComparisonFacts(facts, comparison, truth);
                    return;
            }
        }

        private static void ApplyComparisonFacts(HashSet<string> facts, Comparison comparison, bool truth) {
            var kind = truth ? comparison.Kind : Complement(comparison.Kind);
            string? name = null;
            decimal value = 0;
            if (NameOf(comparison.Left) is { } left && ExactNumber.TryFrom(LiteralOf(comparison.Right)) is { } lv) {
                name = left;
                value = lv.ToDecimal();
            }
            else if (NameOf(comparison.Right) is { } right && ExactNumber.TryFrom(LiteralOf(comparison.Left)) is { } rv) {
                name = right;
                value = rv.ToDecimal();
                kind = Flip(kind);
            }
            if (name is null) return;
            switch (kind) {
                case ComparisonKind.Equal:
                    if (value == 0m) facts.Remove(name);
                    else facts.Add(name);
                    break;
                case ComparisonKind.NotEqual:
                    if (value == 0m) facts.Add(name);
                    break;
                case ComparisonKind.LessThan:
                    if (value <= 0m) facts.Add(name);
                    break;
                case ComparisonKind.LessThanOrEqual:
                    if (value < 0m) facts.Add(name);
                    break;
                case ComparisonKind.GreaterThan:
                    if (value >= 0m) facts.Add(name);
                    break;
                case ComparisonKind.GreaterThanOrEqual:
                    if (value > 0m) facts.Add(name);
                    break;
            }
        }

        private static object? LiteralOf(DomainExpression expr) => expr is Literal { Value: { } value } ? value : null;

        private static string? NameOf(DomainExpression expr) => expr switch {
            PropertyAccess property => property.Name,
            ParameterAccess parameter => parameter.Name,
            _ => null,
        };

        private static ComparisonKind Complement(ComparisonKind kind) => kind switch {
            ComparisonKind.LessThan => ComparisonKind.GreaterThanOrEqual,
            ComparisonKind.LessThanOrEqual => ComparisonKind.GreaterThan,
            ComparisonKind.GreaterThan => ComparisonKind.LessThanOrEqual,
            ComparisonKind.GreaterThanOrEqual => ComparisonKind.LessThan,
            ComparisonKind.Equal => ComparisonKind.NotEqual,
            ComparisonKind.NotEqual => ComparisonKind.Equal,
            _ => kind,
        };

        private static ComparisonKind Flip(ComparisonKind kind) => kind switch {
            ComparisonKind.LessThan => ComparisonKind.GreaterThan,
            ComparisonKind.LessThanOrEqual => ComparisonKind.GreaterThanOrEqual,
            ComparisonKind.GreaterThan => ComparisonKind.LessThan,
            ComparisonKind.GreaterThanOrEqual => ComparisonKind.LessThanOrEqual,
            _ => kind,
        };
    }
}