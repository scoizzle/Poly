using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Interpretation.Analysis.Nullability;

/// <summary>
/// The shared reference null-state flow pass over <see cref="Poly.AbstractSyntax"/>: it walks the
/// tree once, tracks a closed <see cref="NullState"/> for each local and parameter binding, refines
/// it through guards, branches, loops and coalesce, and publishes <see cref="NullStateMetadata"/> on
/// nodes plus <see cref="NullFlowPointMetadata"/> after statements. Language facts (reference vs
/// value, declared annotation) come only from <see cref="INullabilityRules"/> on the analysis' type
/// system; the pass itself names no C# rule. Ordinary calls and member reads are conservative.
/// </summary>
public sealed class NullFlowAnalysisPass : INodeAnalyzer {
    public const string Id = "NullFlow";
    public string PassName => Id;

    public void Analyze(AnalysisContext context, Node node) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(node);
        new Walker(context).Run(node);
    }

    private sealed class Walker(AnalysisContext context) {
        private const int MaxLoopIterations = 256;
        private readonly AnalysisContext _context = context;
        private readonly INullabilityRules? _rules = context.TypeSystem.Rule<INullabilityRules>();
        private readonly Stack<JumpCollector> _breaks = new();
        private readonly Stack<JumpCollector> _continues = new();

        public void Run(Node root) {
            var env = new FlowEnv();
            switch (root) {
                case CompilationUnitNode unit:
                    foreach (var type in unit.Types)
                        WalkType(type);
                    if (unit.TopLevelStatements is { } statements) {
                        foreach (var statement in statements) {
                            var outcome = WalkNode(statement, env);
                            if (!outcome.Continues)
                                break;
                            env = outcome.Env;
                        }
                    }
                    break;
                case TypeDefinitionNode type:
                    WalkType(type);
                    break;
                default:
                    WalkNode(root, env);
                    break;
            }
        }

        // ── declarations and type containers ─────────────────────────────

        private void WalkType(TypeDefinitionNode type) {
            foreach (var field in type.Fields ?? [])
                WalkField(field);
            foreach (var constructor in type.Constructors ?? [])
                WalkConstructor(constructor);
            foreach (var property in type.Properties ?? [])
                WalkProperty(property);
            foreach (var method in type.Methods ?? [])
                WalkMethod(method);
        }

        private void WalkField(FieldDefinitionNode field) {
            if (field.DefaultValue is { } value) {
                var env = new FlowEnv();
                EvalNode(value, env);
            }
        }

        private void WalkConstructor(ConstructorDefinitionNode constructor) {
            var env = new FlowEnv();
            foreach (var parameter in constructor.Parameters ?? [])
                InitializeParameter(parameter, env);
            if (constructor.Body is { } body)
                WalkNode(body, env);
        }

        private void WalkProperty(PropertyDefinitionNode property) {
            if (property.Getter?.Body is { } getterBody) {
                var env = new FlowEnv();
                WalkNode(getterBody, env);
            }
            if (property.Setter is { } setter) {
                var env = new FlowEnv();
                if (setter.ValueParameter is { } valueParameter)
                    InitializeParameter(valueParameter, env);
                if (setter.Body is { } setterBody)
                    WalkNode(setterBody, env);
            }
            if (property.Initializer?.Value is { } initializer) {
                var env = new FlowEnv();
                EvalNode(initializer, env);
            }
        }

        private void WalkMethod(MethodDefinitionNode method) {
            var env = new FlowEnv();
            foreach (var parameter in method.Parameters ?? [])
                InitializeParameter(parameter, env);
            if (method.Body is { } body)
                WalkNode(body, env);
        }

        private void InitializeParameter(Parameter parameter, FlowEnv env) {
            var type = _context.GetResolvedType(parameter)
                ?? (parameter.TypeReference is { } reference ? _context.GetResolvedType(reference) : null);
            var state = DeclaredState(type, IsAnnotated(parameter.TypeReference));
            env.Set(parameter, state);
            Stamp(parameter, state);
        }

        private void InitializeLocal(Variable variable, FlowEnv env) {
            var type = _context.GetResolvedType(variable)
                ?? (variable.DeclaredType is { } declared ? _context.GetResolvedType(declared) : null);
            var state = DeclaredState(type, IsAnnotated(variable.DeclaredType));
            env.Set(variable, state);
            Stamp(variable, state);
        }

        private static bool IsAnnotated(Node? typeReference) => typeReference is OptionalTypeReference;

        private NullState DeclaredState(ITypeDefinition? type, bool annotated) {
            if (type is null || _rules is null)
                return NullState.Unknown;
            return NullStates.Normalize(_rules.DeclaredNullState(type, annotated));
        }

        /// <summary>A value of a type where the expression itself proves nothing: reference reads/calls
        /// are conservative (<see cref="NullState.MaybeNull"/>), non-nullable value types are not null,
        /// nullable value types may be null.</summary>
        private NullState ConservativeTypeState(Node node) {
            var type = _context.GetResolvedType(node);
            if (type is null || _rules is null)
                return NullState.Unknown;
            if (_rules.IsReferenceType(type))
                return NullState.MaybeNull;
            return DeclaredState(type, annotated: false);
        }

        // ── statements and control flow ───────────────────────────────────

        private FlowOutcome WalkNode(Node node, FlowEnv env) {
            switch (node) {
                case Block block:
                    return WalkBlock(block, env);
                case IfStatement ifStatement:
                    return WalkIf(ifStatement, env);
                case WhileLoop whileLoop:
                    return WalkWhile(whileLoop, env);
                case DoWhileLoop doWhileLoop:
                    return WalkDoWhile(doWhileLoop, env);
                case ForLoop forLoop:
                    return WalkFor(forLoop, env);
                case ForEachLoop forEachLoop:
                    return WalkForEach(forEachLoop, env);
                case SwitchStatement switchStatement:
                    return WalkSwitch(switchStatement, env);
                case TryCatchFinally tryCatch:
                    return WalkTry(tryCatch, env);
                case UsingStatement usingStatement:
                    return WalkUsing(usingStatement, env);
                case Return returnStatement:
                    return WalkReturn(returnStatement, env);
                case ThrowStatement throwStatement:
                    return WalkThrow(throwStatement, env);
                case BreakStatement breakStatement:
                    return WalkBreak(breakStatement, env);
                case ContinueStatement continueStatement:
                    return WalkContinue(continueStatement, env);
                case LabelDeclaration label:
                    return WalkNode(label.Statement, env);
                case GotoStatement:
                    return new FlowOutcome(env, true);
                case YieldStatement yield:
                    if (yield.Value is { } value)
                        EvalNode(value, env);
                    return new FlowOutcome(env, true);
                case TypeDefinitionNode type:
                    WalkType(type);
                    return new FlowOutcome(env, true);
                case CompilationUnitNode unit: {
                        foreach (var type in unit.Types)
                            WalkType(type);
                        if (unit.TopLevelStatements is { } statements) {
                            foreach (var statement in statements) {
                                var outcome = WalkNode(statement, env);
                                if (!outcome.Continues)
                                    return outcome;
                                env = outcome.Env;
                            }
                        }
                        return new FlowOutcome(env, true);
                    }
                case MethodDefinitionNode method:
                    WalkMethod(method);
                    return new FlowOutcome(env, true);
                case ConstructorDefinitionNode constructor:
                    WalkConstructor(constructor);
                    return new FlowOutcome(env, true);
                case PropertyDefinitionNode property:
                    WalkProperty(property);
                    return new FlowOutcome(env, true);
                case FieldDefinitionNode field:
                    WalkField(field);
                    return new FlowOutcome(env, true);
                case Poly.AbstractSyntax.Nodes.Expression expression:
                    EvalNode(expression, env);
                    return new FlowOutcome(env, true);
                default: {
                        foreach (var child in node.Children) {
                            var outcome = WalkNode(child, env);
                            if (!outcome.Continues)
                                return outcome;
                            env = outcome.Env;
                        }
                        StampPoint(node, env);
                        return new FlowOutcome(env, true);
                    }
            }
        }

        private FlowOutcome WalkBlock(Block block, FlowEnv env) {
            foreach (var declaration in block.Variables) {
                if (declaration is Variable variable)
                    InitializeLocal(variable, env);
                else if (declaration is Parameter parameter)
                    InitializeParameter(parameter, env);
            }
            foreach (var statement in block.Nodes) {
                var outcome = WalkNode(statement, env);
                if (!outcome.Continues) {
                    StampPoint(block, outcome.Env);
                    return outcome;
                }
                env = outcome.Env;
            }
            StampPoint(block, env);
            return new FlowOutcome(env, true);
        }

        private FlowOutcome WalkIf(IfStatement statement, FlowEnv env) {
            EvalNode(statement.Condition, env);
            var trueEnv = env.Clone();
            Refine(statement.Condition, true, trueEnv);
            var falseEnv = env.Clone();
            Refine(statement.Condition, false, falseEnv);
            var thenOutcome = WalkNode(statement.ThenBranch, trueEnv);
            var elseOutcome = statement.ElseBranch is null
                ? new FlowOutcome(falseEnv, true)
                : WalkNode(statement.ElseBranch, falseEnv);
            var result = Merge(thenOutcome, elseOutcome);
            StampPoint(statement, result.Env);
            return result;
        }

        private FlowOutcome WalkWhile(WhileLoop loop, FlowEnv env) {
            var entry = env.Clone();
            var header = env.Clone();
            FlowEnv? exit = null;
            var iteration = 0;
            while (true) {
                var (nextHeader, exitEnv) = WhileIteration(loop, header, entry);
                if (SameStates(header, nextHeader)) {
                    exit = exitEnv;
                    break;
                }
                header = nextHeader;
                if (++iteration >= MaxLoopIterations) {
                    header = header.AllUnknown();
                    var final = WhileIteration(loop, header, entry);
                    exit = final.Exit;
                    break;
                }
            }
            if (exit is not null) {
                env.CopyFrom(exit);
                StampPoint(loop, env);
                return new FlowOutcome(env, true);
            }
            StampPoint(loop, header);
            return new FlowOutcome(header, false);
        }

        private (FlowEnv NextHeader, FlowEnv Exit) WhileIteration(WhileLoop loop, FlowEnv header, FlowEnv entry) {
            var conditionEnv = header.Clone();
            EvalNode(loop.Condition, conditionEnv);
            var trueEnv = conditionEnv.Clone();
            Refine(loop.Condition, true, trueEnv);
            var falseEnv = conditionEnv.Clone();
            Refine(loop.Condition, false, falseEnv);

            var (breaks, continues) = PushJumpCollectors();
            FlowOutcome body;
            try {
                body = WalkNode(loop.Body, trueEnv);
            }
            finally {
                PopJumpCollectors();
            }
            var back = JoinPaths(
            [
                .. (body.Continues ? [body.Env] : Array.Empty<FlowEnv>()),
                .. continues.States,
            ]);
            var nextHeader = back is null ? entry.Clone() : FlowEnv.Join(entry, back);
            var exit = JoinPaths([falseEnv, .. breaks.States]) ?? falseEnv.Clone();
            return (nextHeader, exit);
        }

        private FlowOutcome WalkDoWhile(DoWhileLoop loop, FlowEnv env) {
            var entry = env.Clone();
            var header = env.Clone();
            FlowEnv? exit = null;
            var iteration = 0;
            while (true) {
                var (nextHeader, exitEnv) = DoWhileIteration(loop, header, entry);
                exit = exitEnv;
                if (SameStates(header, nextHeader)) {
                    break;
                }
                header = nextHeader;
                if (++iteration >= MaxLoopIterations) {
                    header = header.AllUnknown();
                    exit = DoWhileIteration(loop, header, entry).Exit;
                    break;
                }
            }
            if (exit is not null) {
                env.CopyFrom(exit);
                StampPoint(loop, env);
                return new FlowOutcome(env, true);
            }
            StampPoint(loop, header);
            return new FlowOutcome(header, false);
        }

        private (FlowEnv NextHeader, FlowEnv? Exit) DoWhileIteration(DoWhileLoop loop, FlowEnv header, FlowEnv entry) {
            var (breaks, continues) = PushJumpCollectors();
            FlowOutcome body;
            try {
                body = WalkNode(loop.Body, header.Clone());
            }
            finally {
                PopJumpCollectors();
            }
            var afterBody = JoinPaths(
            [
                .. (body.Continues ? [body.Env] : Array.Empty<FlowEnv>()),
                .. continues.States,
            ]);
            if (afterBody is null) {
                var onlyBreak = JoinPaths(breaks.States);
                return (entry.Clone(), onlyBreak);
            }
            var conditionEnv = afterBody.Clone();
            EvalNode(loop.Condition, conditionEnv);
            var trueEnv = conditionEnv.Clone();
            Refine(loop.Condition, true, trueEnv);
            var falseEnv = conditionEnv.Clone();
            Refine(loop.Condition, false, falseEnv);
            var nextHeader = FlowEnv.Join(entry, trueEnv);
            var exit = JoinPaths([falseEnv, .. breaks.States]);
            return (nextHeader, exit);
        }

        private FlowOutcome WalkFor(ForLoop loop, FlowEnv env) {
            var loopEnv = env.Clone();
            foreach (var declared in loop.DeclaredVariables ?? [])
                InitializeLocal(declared, loopEnv);
            if (loop.Initializer is { } initializer) {
                var initOutcome = WalkNode(initializer, loopEnv);
                if (!initOutcome.Continues) {
                    StampPoint(loop, initOutcome.Env);
                    return initOutcome;
                }
                loopEnv = initOutcome.Env;
            }
            var entry = loopEnv.Clone();
            var header = loopEnv.Clone();
            FlowEnv? exit = null;
            var iteration = 0;
            while (true) {
                var (nextHeader, exitEnv) = ForIteration(loop, header, entry);
                exit = exitEnv;
                if (SameStates(header, nextHeader))
                    break;
                header = nextHeader;
                if (++iteration >= MaxLoopIterations) {
                    header = header.AllUnknown();
                    exit = ForIteration(loop, header, entry).Exit;
                    break;
                }
            }
            if (exit is not null) {
                env.CopyFrom(exit);
                StampPoint(loop, env);
                return new FlowOutcome(env, true);
            }
            StampPoint(loop, header);
            return new FlowOutcome(header, false);
        }

        private (FlowEnv NextHeader, FlowEnv? Exit) ForIteration(ForLoop loop, FlowEnv header, FlowEnv entry) {
            var conditionEnv = header.Clone();
            FlowEnv trueEnv;
            FlowEnv? falseEnv;
            if (loop.Condition is { } condition) {
                EvalNode(condition, conditionEnv);
                trueEnv = conditionEnv.Clone();
                Refine(condition, true, trueEnv);
                falseEnv = conditionEnv.Clone();
                Refine(condition, false, falseEnv);
            }
            else {
                trueEnv = conditionEnv;
                falseEnv = null;
            }
            var (breaks, continues) = PushJumpCollectors();
            FlowOutcome body;
            try {
                body = WalkNode(loop.Body, trueEnv);
            }
            finally {
                PopJumpCollectors();
            }
            var afterBody = JoinPaths(
            [
                .. (body.Continues ? [body.Env] : Array.Empty<FlowEnv>()),
                .. continues.States,
            ]);
            FlowEnv? back = null;
            if (afterBody is not null) {
                back = afterBody;
                if (loop.Increment is { } increment)
                    EvalNode(increment, back);
            }
            var nextHeader = back is null ? entry.Clone() : FlowEnv.Join(entry, back);
            var exits = new List<FlowEnv>();
            if (falseEnv is not null)
                exits.Add(falseEnv);
            exits.AddRange(breaks.States);
            return (nextHeader, JoinPaths(exits));
        }

        private FlowOutcome WalkForEach(ForEachLoop loop, FlowEnv env) {
            EvalNode(loop.Collection, env);
            var entry = env.Clone();
            var header = env.Clone();
            FlowEnv exit = env.Clone();
            var iteration = 0;
            while (true) {
                var (nextHeader, exitEnv) = ForEachIteration(loop, header, entry);
                exit = exitEnv;
                if (SameStates(header, nextHeader))
                    break;
                header = nextHeader;
                if (++iteration >= MaxLoopIterations) {
                    header = header.AllUnknown();
                    exit = ForEachIteration(loop, header, entry).Exit;
                    break;
                }
            }
            env.CopyFrom(exit);
            StampPoint(loop, env);
            return new FlowOutcome(env, true);
        }

        private (FlowEnv NextHeader, FlowEnv Exit) ForEachIteration(ForEachLoop loop, FlowEnv header, FlowEnv entry) {
            var bodyEnv = header.Clone();
            InitializeLocal(loop.LoopVariable, bodyEnv);
            var (breaks, continues) = PushJumpCollectors();
            FlowOutcome body;
            try {
                body = WalkNode(loop.Body, bodyEnv);
            }
            finally {
                PopJumpCollectors();
            }
            var back = JoinPaths(
            [
                .. (body.Continues ? [body.Env] : Array.Empty<FlowEnv>()),
                .. continues.States,
            ]);
            var nextHeader = back is null ? entry.Clone() : FlowEnv.Join(entry, back);
            var exit = JoinPaths([nextHeader, .. breaks.States]) ?? nextHeader;
            return (nextHeader, exit);
        }

        private FlowOutcome WalkSwitch(SwitchStatement statement, FlowEnv env) {
            EvalNode(statement.Value, env);
            var outcomes = new List<FlowOutcome>();
            var (breaks, _) = PushJumpCollectors();
            try {
                foreach (var switchCase in statement.Cases) {
                    EvalNode(switchCase.Pattern, env);
                    var caseEnv = env.Clone();
                    RefineSwitchCase(statement.Value, switchCase.Pattern, caseEnv);
                    var outcome = WalkNode(switchCase.Body, caseEnv);
                    outcomes.Add(outcome);
                }
                if (statement.DefaultCase is { } defaultCase) {
                    var defaultEnv = env.Clone();
                    RefineSwitchDefault(statement, defaultEnv);
                    outcomes.Add(WalkNode(defaultCase, defaultEnv));
                }
                else {
                    var noMatchEnv = env.Clone();
                    RefineSwitchNoMatch(statement, noMatchEnv);
                    outcomes.Add(new FlowOutcome(noMatchEnv, true));
                }
            }
            finally {
                PopJumpCollectors();
            }
            foreach (var breakEnv in breaks.States)
                outcomes.Add(new FlowOutcome(breakEnv, true));
            var continuing = JoinPaths(
            [
                .. outcomes.Where(static outcome => outcome.Continues).Select(static outcome => outcome.Env),
            ]);
            if (continuing is null) {
                var resultEnv = env.Clone();
                StampPoint(statement, resultEnv);
                return new FlowOutcome(resultEnv, false);
            }
            env.CopyFrom(continuing);
            StampPoint(statement, env);
            return new FlowOutcome(env, true);
        }

        private void RefineSwitchCase(Node value, Node pattern, FlowEnv env) {
            if (BindingOf(value) is not { } binding)
                return;
            switch (pattern) {
                case Constant { Value: null }:
                    env.Set(binding, NullState.MaybeNull);
                    break;
                case Constant:
                    env.Set(binding, NullState.NotNull);
                    break;
            }
        }

        private void RefineSwitchDefault(SwitchStatement statement, FlowEnv env) {
            if (AllCasesAreNull(statement) && BindingOf(statement.Value) is { } binding)
                env.Set(binding, NullState.NotNull);
        }

        private void RefineSwitchNoMatch(SwitchStatement statement, FlowEnv env) {
            if (AllCasesAreNull(statement) && BindingOf(statement.Value) is { } binding)
                env.Set(binding, NullState.NotNull);
        }

        private static bool AllCasesAreNull(SwitchStatement statement) =>
            statement.Cases.Count > 0 && statement.Cases.All(static c => c.Pattern is Constant { Value: null });

        private FlowOutcome WalkTry(TryCatchFinally tryCatch, FlowEnv env) {
            var entry = env.Clone();
            var tryOutcome = WalkNode(tryCatch.TryBlock, env.Clone());
            // A catch can be entered anywhere in the try: keep entry facts, but never trust a
            // binding the try may have mutated with its entry fact.
            var catchBase = JoinPaths([entry, tryOutcome.Env]) ?? entry.Clone();
            if (tryCatch.CatchClauses is not null) {
                foreach (var clause in tryCatch.CatchClauses) {
                    var catchEnv = catchBase.Clone();
                    var body = clause.Body;
                    var binding = _context.GetMetadata<CatchBindingMetadata>(body);
                    if (binding is not null) {
                        InitializeLocal(binding.Declaration, catchEnv);
                        catchEnv.Set(binding.Declaration, NullState.MaybeNull);
                    }
                    if (clause.Filter is not null)
                        EvalNode(clause.Filter, catchEnv);
                    var catchOutcome = WalkNode(body, catchEnv);
                    if (tryOutcome.Continues && catchOutcome.Continues)
                        tryOutcome = new FlowOutcome(FlowEnv.Join(tryOutcome.Env, catchOutcome.Env), true);
                    else if (!tryOutcome.Continues && catchOutcome.Continues)
                        tryOutcome = catchOutcome;
                    else if (tryOutcome.Continues && !catchOutcome.Continues)
                        tryOutcome = new FlowOutcome(FlowEnv.Join(tryOutcome.Env, catchOutcome.Env), true);
                }
            }
            if (tryCatch.FinallyBlock is { } finallyBlock) {
                var finallyBase = tryOutcome.Continues ? tryOutcome.Env.Clone() : entry.Clone();
                var finallyOutcome = WalkNode(finallyBlock, finallyBase);
                if (!tryOutcome.Continues)
                    return new FlowOutcome(finallyOutcome.Env, false);
                if (!finallyOutcome.Continues)
                    return finallyOutcome;
                tryOutcome = new FlowOutcome(finallyOutcome.Env, true);
            }
            StampPoint(tryCatch, tryOutcome.Env);
            return tryOutcome;
        }

        private FlowOutcome WalkUsing(UsingStatement statement, FlowEnv env) {
            var resource = WalkNode(statement.Resource, env);
            if (!resource.Continues)
                return resource;
            var body = WalkNode(statement.Body, resource.Env);
            env.CopyFrom(body.Env);
            StampPoint(statement, env);
            return body;
        }

        private FlowOutcome WalkReturn(Return statement, FlowEnv env) {
            NullState state = NullState.NotNull;
            if (statement.Value is { } value)
                state = EvalNode(value, env);
            Stamp(statement, state);
            StampPoint(statement, env);
            return new FlowOutcome(env, false);
        }

        private FlowOutcome WalkThrow(ThrowStatement statement, FlowEnv env) {
            EvalNode(statement.Exception, env);
            Stamp(statement, NullState.NotNull);
            StampPoint(statement, env);
            return new FlowOutcome(env, false);
        }

        private FlowOutcome WalkBreak(BreakStatement statement, FlowEnv env) {
            if (_breaks.Count > 0)
                _breaks.Peek().States.Add(env.Clone());
            StampPoint(statement, env);
            return new FlowOutcome(env, false);
        }

        private FlowOutcome WalkContinue(ContinueStatement statement, FlowEnv env) {
            if (_continues.Count > 0)
                _continues.Peek().States.Add(env.Clone());
            StampPoint(statement, env);
            return new FlowOutcome(env, false);
        }

        private (JumpCollector Breaks, JumpCollector Continues) PushJumpCollectors() {
            var breaks = new JumpCollector();
            var continues = new JumpCollector();
            _breaks.Push(breaks);
            _continues.Push(continues);
            return (breaks, continues);
        }

        private void PopJumpCollectors() {
            _breaks.Pop();
            _continues.Pop();
        }

        private static FlowOutcome Merge(FlowOutcome first, FlowOutcome second) {
            if (first.Continues && second.Continues)
                return new FlowOutcome(FlowEnv.Join(first.Env, second.Env), true);
            if (first.Continues)
                return first;
            if (second.Continues)
                return second;
            return new FlowOutcome(FlowEnv.Join(first.Env, second.Env), false);
        }

        private static FlowEnv? JoinPaths(IReadOnlyList<FlowEnv> states) {
            FlowEnv? joined = null;
            foreach (var state in states)
                joined = joined is null ? state.Clone() : FlowEnv.Join(joined, state);
            return joined;
        }

        private static bool SameStates(FlowEnv left, FlowEnv right) {
            foreach (var (key, value) in left.Entries) {
                if (right.Get(key) != value)
                    return false;
            }
            foreach (var (key, value) in right.Entries) {
                if (left.Get(key) != value)
                    return false;
            }
            return true;
        }

        // ── expressions ───────────────────────────────────────────────────

        private NullState EvalNode(Node node, FlowEnv env) {
            if (!ReferenceEquals(_context.GetEffectiveNode(node), node))
                return EvalNode(_context.GetEffectiveNode(node), env);

            NullState state;
            switch (node) {
                case Constant { Value: null }:
                    state = NullState.MaybeNull;
                    break;
                case Constant:
                    state = NullState.NotNull;
                    break;
                case Default:
                    state = DefaultState(node);
                    break;
                case Variable variable: {
                        var binding = StoredLambdaBinding.BindingOf(_context, variable);
                        state = env.Get(binding);
                        Stamp(variable, state);
                        return state;
                    }
                case Parameter parameter:
                    state = env.Get(parameter);
                    break;
                case NullForgiving forgiving: {
                        EvalNode(forgiving.Operand, env);
                        if (BindingOf(forgiving.Operand) is { } binding)
                            env.Set(binding, NullState.NotNull);
                        state = NullState.NotNull;
                        break;
                    }
                case Coalesce coalesce:
                    state = EvalCoalesce(coalesce, env);
                    break;
                case Assignment assignment:
                    state = EvalAssignment(assignment, env);
                    break;
                case Conditional conditional:
                    state = EvalConditional(conditional, env);
                    break;
                case And and:
                    state = EvalAnd(and, env);
                    break;
                case Or or:
                    state = EvalOr(or, env);
                    break;
                case Not negation:
                    EvalNode(negation.Value, env);
                    state = NullState.NotNull;
                    break;
                case Equal equal:
                    EvalNode(equal.LeftHandValue, env);
                    EvalNode(equal.RightHandValue, env);
                    state = NullState.NotNull;
                    break;
                case NotEqual notEqual:
                    EvalNode(notEqual.LeftHandValue, env);
                    EvalNode(notEqual.RightHandValue, env);
                    state = NullState.NotNull;
                    break;
                case TypeIs typeIs:
                    EvalNode(typeIs.Operand, env);
                    state = NullState.NotNull;
                    break;
                case TypeAs typeAs:
                    EvalNode(typeAs.Operand, env);
                    state = NullState.MaybeNull;
                    break;
                case ThrowExpression throwExpression:
                    EvalNode(throwExpression.Value, env);
                    state = NullState.NotNull;
                    break;
                case New @new:
                    foreach (var argument in @new.Arguments)
                        EvalNode(argument, env);
                    state = NullState.NotNull;
                    break;
                case NewArray array:
                    foreach (var child in array.Children)
                        EvalNode(child, env);
                    state = NullState.NotNull;
                    break;
                case InterpolatedString interpolated:
                    foreach (var child in interpolated.Children)
                        EvalNode(child, env);
                    state = NullState.NotNull;
                    break;
                case TypeOf typeOf:
                    EvalNode(typeOf.Type, env);
                    state = NullState.NotNull;
                    break;
                case Lambda lambda:
                    state = EvalLambda(lambda, env);
                    break;
                case Member member:
                    EvalNode(member.Value, env);
                    state = ConservativeTypeState(member);
                    break;
                case Invoke invoke:
                    EvalNode(invoke.Delegate, env);
                    foreach (var argument in invoke.Arguments)
                        EvalNode(argument, env);
                    foreach (var typeArgument in invoke.TypeArguments)
                        EvalNode(typeArgument, env);
                    state = ConservativeTypeState(invoke);
                    break;
                case IndexAccess index:
                    EvalNode(index.Value, env);
                    foreach (var argument in index.Arguments)
                        EvalNode(argument, env);
                    state = ConservativeTypeState(index);
                    break;
                case TypeCast cast:
                    EvalNode(cast.Operand, env);
                    state = CastState(cast);
                    break;
                case Await await:
                    EvalNode(await.Operand, env);
                    state = ConservativeTypeState(await);
                    break;
                case Block block: {
                        var outcome = WalkBlock(block, env);
                        state = block.Nodes.Count > 0
                            && _context.GetMetadata<NullStateMetadata>(block.Nodes[^1]) is { } last
                            ? last.State
                            : outcome.Continues ? NullState.Unknown : NullState.NotNull;
                        break;
                    }
                case BinaryOperation binary:
                    EvalNode(binary.LeftHandValue, env);
                    EvalNode(binary.RightHandValue, env);
                    state = ConservativeTypeState(binary);
                    break;
                default:
                    foreach (var child in node.Children)
                        EvalNode(child, env);
                    state = ConservativeTypeState(node);
                    break;
            }
            Stamp(node, state);
            return state;
        }

        private NullState EvalLambda(Lambda lambda, FlowEnv env) {
            var lambdaEnv = new FlowEnv();
            foreach (var (key, _) in env.Entries)
                lambdaEnv.Set(key, NullState.Unknown);
            foreach (var parameter in lambda.Parameters)
                InitializeParameter(parameter, lambdaEnv);
            if (lambda.Body is Block block)
                WalkBlock(block, lambdaEnv);
            else
                EvalNode(lambda.Body, lambdaEnv);
            return NullState.NotNull;
        }

        private NullState EvalCoalesce(Coalesce coalesce, FlowEnv env) {
            var leftState = EvalNode(coalesce.LeftHandValue, env);
            var rightEnv = env.Clone();
            var rightState = EvalNode(coalesce.RightHandValue, rightEnv);
            // The right operand runs only when the left is null; merge any writes it can make
            // with the path that skips it.
            env.CopyFrom(FlowEnv.Join(env, rightEnv));
            if (leftState == NullState.NotNull || rightState == NullState.NotNull)
                return NullState.NotNull;
            if (NullStates.Normalize(leftState) == NullState.MaybeNull
                || NullStates.Normalize(rightState) == NullState.MaybeNull)
                return NullState.MaybeNull;
            return NullState.Unknown;
        }

        private NullState EvalAssignment(Assignment assignment, FlowEnv env) {
            NullState valueState;
            if (assignment.IsCompound && assignment.Value is BinaryOperation binary) {
                // The reader duplicates the target as the left operand of the desugared operator.
                EvalNode(binary.LeftHandValue, env);
                EvalNode(binary.RightHandValue, env);
                valueState = ConservativeTypeState(binary);
            }
            else {
                valueState = EvalNode(assignment.Value, env);
            }
            if (BindingOf(assignment.Destination) is { } binding) {
                env.Set(binding, valueState);
                Stamp(assignment.Destination, valueState);
            }
            else {
                EvalNode(assignment.Destination, env);
            }
            Stamp(assignment, valueState);
            return valueState;
        }

        private NullState EvalConditional(Conditional conditional, FlowEnv env) {
            EvalNode(conditional.Condition, env);
            var trueEnv = env.Clone();
            Refine(conditional.Condition, true, trueEnv);
            var falseEnv = env.Clone();
            Refine(conditional.Condition, false, falseEnv);
            var trueState = EvalNode(conditional.IfTrue, trueEnv);
            var falseState = EvalNode(conditional.IfFalse, falseEnv);
            env.CopyFrom(FlowEnv.Join(trueEnv, falseEnv));
            return NullStates.Join(trueState, falseState);
        }

        private NullState EvalAnd(And and, FlowEnv env) {
            EvalNode(and.LeftHandValue, env);
            var rightEnv = env.Clone();
            Refine(and.LeftHandValue, true, rightEnv);
            EvalNode(and.RightHandValue, rightEnv);
            env.CopyFrom(FlowEnv.Join(env, rightEnv));
            return NullState.NotNull;
        }

        private NullState EvalOr(Or or, FlowEnv env) {
            EvalNode(or.LeftHandValue, env);
            var rightEnv = env.Clone();
            Refine(or.LeftHandValue, false, rightEnv);
            EvalNode(or.RightHandValue, rightEnv);
            env.CopyFrom(FlowEnv.Join(env, rightEnv));
            return NullState.NotNull;
        }

        private NullState DefaultState(Node node) {
            var type = _context.GetResolvedType(node);
            if (type is null && node is Default { TargetType: { } target })
                type = _context.GetResolvedType(target);
            if (type is null || _rules is null)
                return NullState.Unknown;
            if (_rules.IsReferenceType(type))
                return NullState.MaybeNull;
            return DeclaredState(type, annotated: false);
        }

        private NullState CastState(TypeCast cast) {
            var type = _context.GetResolvedType(cast.TargetTypeReference) ?? _context.GetResolvedType(cast);
            if (type is null || _rules is null)
                return NullState.Unknown;
            if (_rules.IsReferenceType(type))
                return NullState.MaybeNull;
            return DeclaredState(type, annotated: false);
        }

        // ── guards and refinement ─────────────────────────────────────────

        private void Refine(Node condition, bool truth, FlowEnv env) {
            switch (condition) {
                case Not negation:
                    Refine(negation.Value, !truth, env);
                    break;
                case And conjunction when truth:
                    Refine(conjunction.LeftHandValue, true, env);
                    Refine(conjunction.RightHandValue, true, env);
                    break;
                case Or disjunction when !truth:
                    Refine(disjunction.LeftHandValue, false, env);
                    Refine(disjunction.RightHandValue, false, env);
                    break;
                case Equal equality when IsNullLiteral(equality.LeftHandValue) || IsNullLiteral(equality.RightHandValue):
                    RefineNullEquality(equality.LeftHandValue, equality.RightHandValue, isNotEqual: false, truth, env);
                    break;
                case NotEqual inequality when IsNullLiteral(inequality.LeftHandValue) || IsNullLiteral(inequality.RightHandValue):
                    RefineNullEquality(inequality.LeftHandValue, inequality.RightHandValue, isNotEqual: true, truth, env);
                    break;
                case TypeIs typeTest when truth:
                    if (BindingOf(typeTest.Operand) is { } typeBinding)
                        env.Set(typeBinding, NullState.NotNull);
                    if (_context.GetMetadata<TypeIsPatternMetadata>(typeTest) is { } pattern)
                        env.Set(pattern.Declaration, NullState.NotNull);
                    break;
                case NullForgiving forgiving when truth:
                    if (BindingOf(forgiving.Operand) is { } forgivingBinding)
                        env.Set(forgivingBinding, NullState.NotNull);
                    break;
            }
        }

        private void RefineNullEquality(Node left, Node right, bool isNotEqual, bool truth, FlowEnv env) {
            var candidate = IsNullLiteral(right) ? left : right;
            if (BindingOf(candidate) is not { } binding)
                return;
            var notNull = isNotEqual == truth;
            env.Set(binding, notNull ? NullState.NotNull : NullState.MaybeNull);
        }

        private bool IsNullLiteral(Node node) => _context.GetEffectiveNode(node) is Constant { Value: null };

        private Node? BindingOf(Node node) {
            var effective = _context.GetEffectiveNode(node);
            if (effective is not (Variable or Parameter))
                return null;
            var binding = StoredLambdaBinding.BindingOf(_context, node);
            return binding is Variable or Parameter ? binding : null;
        }

        // ── metadata publication ──────────────────────────────────────────

        private void Stamp(Node node, NullState state) =>
            _context.SetMetadata(node, new NullStateMetadata(NullStates.Normalize(state)));

        private void StampPoint(Node node, FlowEnv env) =>
            _context.SetMetadata(node, new NullFlowPointMetadata(env.Snapshot()));
    }

    private sealed record FlowOutcome(FlowEnv Env, bool Continues);

    private sealed class JumpCollector {
        public List<FlowEnv> States { get; } = [];
    }

    private sealed class FlowEnv {
        private readonly Dictionary<Node, NullState> _states = new(ReferenceEqualityComparer.Instance);

        public IEnumerable<KeyValuePair<Node, NullState>> Entries => _states;

        public FlowEnv Clone() {
            var copy = new FlowEnv();
            foreach (var (key, value) in _states)
                copy._states[key] = value;
            return copy;
        }

        public NullState Get(Node binding) =>
            _states.TryGetValue(binding, out var state) ? state : NullState.Unknown;

        public void Set(Node binding, NullState state) {
            ArgumentNullException.ThrowIfNull(binding);
            _states[binding] = NullStates.Normalize(state);
        }

        public void CopyFrom(FlowEnv other) {
            ArgumentNullException.ThrowIfNull(other);
            _states.Clear();
            foreach (var (key, value) in other._states)
                _states[key] = value;
        }

        public FlowEnv AllUnknown() {
            var copy = Clone();
            foreach (var key in copy._states.Keys.ToArray())
                copy._states[key] = NullState.Unknown;
            return copy;
        }

        public IReadOnlyDictionary<NodeId, NullState> Snapshot() {
            var snapshot = new Dictionary<NodeId, NullState>(_states.Count);
            foreach (var (key, value) in _states)
                snapshot[key.Id] = value;
            return snapshot;
        }

        public static FlowEnv Join(FlowEnv first, FlowEnv second) {
            ArgumentNullException.ThrowIfNull(first);
            ArgumentNullException.ThrowIfNull(second);
            var joined = new FlowEnv();
            foreach (var (key, left) in first._states) {
                joined._states[key] = NullStates.Join(left, second.Get(key));
            }
            foreach (var (key, right) in second._states) {
                if (!joined._states.ContainsKey(key))
                    joined._states[key] = NullStates.Join(first.Get(key), right);
            }
            return joined;
        }
    }
}

public static class NullFlowAnalysisExtensions {
    extension(AnalyzerBuilder builder) {
        /// <summary>Registers the shared reference null-state flow pass.</summary>
        public AnalyzerBuilder UseNullFlowAnalysis() {
            builder.AddAnalyzer(new NullFlowAnalysisPass());
            return builder;
        }
    }

    extension(INodeMetadataProvider provider) {
        /// <summary>The flow pass's null state for <paramref name="node"/>, or <see cref="NullState.Unknown"/>
        /// when no fact was published (default-safe).</summary>
        public NullState GetNullState(Node node) {
            ArgumentNullException.ThrowIfNull(provider);
            ArgumentNullException.ThrowIfNull(node);
            return NullStates.Normalize(
                provider.GetMetadata<NullStateMetadata>(node)?.State ?? NullState.Unknown);
        }

        /// <summary>The state of the declaration <paramref name="binding"/> after the statement or branch
        /// <paramref name="point"/>, or <see cref="NullState.Unknown"/> when not published.</summary>
        public NullState GetNullStateAfter(Node point, Node binding) {
            ArgumentNullException.ThrowIfNull(provider);
            ArgumentNullException.ThrowIfNull(point);
            ArgumentNullException.ThrowIfNull(binding);
            if (provider.GetMetadata<NullFlowPointMetadata>(point) is { } metadata
                && metadata.States.TryGetValue(binding.Id, out var state))
                return NullStates.Normalize(state);
            return NullState.Unknown;
        }
    }
}
