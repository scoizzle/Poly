using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Interpretation.Analysis;

/// <summary>What the scope pass found in one tree. Published once, after the walk.</summary>
internal sealed record VariableAnalysisMetadata(
    IReadOnlyDictionary<Block, IReadOnlySet<Variable>> BlockScopes,
    IReadOnlyDictionary<Variable, Variable?> VariableReferences,
    IReadOnlyDictionary<Variable, Parameter> ParameterReferences,
    IReadOnlyDictionary<Block, ScopeVertex> ScopeVertices,
    IReadOnlyDictionary<Variable, Node> VariableDeclarationScope,
    IReadOnlyDictionary<Variable, int> AssignmentCount,
    IReadOnlySet<Variable> EscapedVariables,
    IReadOnlySet<Variable> CapturedVariables,
    IReadOnlySet<Parameter> CapturedParameters
) : IAnalysisMetadata;

/// <summary>What the scope pass accumulates while it walks. Local to one <see cref="ScopeValidator"/> run:
/// the published <see cref="VariableAnalysisMetadata"/> is the only way out.</summary>
internal sealed class VariableAnalysisBuilder {
    // Every Node carries a stable NodeId that participates in record
    // equality, so these maps already distinguish a shadowed declaration
    // from its outer namesake. Key by the node's identity (Id), not by
    // name, and not by instance reference.
    public Dictionary<Block, HashSet<Variable>> BlockScopes { get; } = [];
    public Dictionary<Variable, Variable?> VariableReferences { get; } = [];
    public Dictionary<Variable, Parameter> ParameterReferences { get; } = [];
    public Dictionary<Block, ScopeVertex> ScopeVertices { get; } = [];
    public Dictionary<Variable, Node> VariableDeclarationScope { get; } = [];
    public Dictionary<Variable, int> AssignmentCount { get; } = [];
    public HashSet<Variable> EscapedVariables { get; } = [];
    public HashSet<Variable> CapturedVariables { get; } = new(ReferenceEqualityComparer.Instance);
    public HashSet<Parameter> CapturedParameters { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The nodes that carry the published metadata: the roots and every bound variable.</summary>
    public List<Node> Carriers { get; } = [];

    public VariableAnalysisMetadata Build() => new(
        BlockScopes.ToDictionary(static scope => scope.Key, static scope => (IReadOnlySet<Variable>)scope.Value),
        VariableReferences, ParameterReferences, ScopeVertices, VariableDeclarationScope, AssignmentCount,
        EscapedVariables, CapturedVariables, CapturedParameters);
}

/// <summary>Links a catch clause body to the synthetic declaration the bind pass
/// created for its variable, so the type pass can stamp the exception type.</summary>
internal sealed record CatchBindingMetadata(Variable Declaration) : IAnalysisMetadata;

/// <summary>Links a TypeIs declaration pattern to the synthetic variable that carries
/// the matched operand inside the guarded branch.</summary>
internal sealed record TypeIsPatternMetadata(Variable Declaration) : IAnalysisMetadata;

/// <summary>A <see cref="Parameter"/> use that is a different instance from the
/// parameter in scope. The emitter follows this edge; it does not scan names.</summary>
public sealed record ParameterBindingMetadata(Parameter Declaration) : IAnalysisMetadata;

/// <summary>One free binding of a <see cref="Lambda"/>, in tree-walk order.</summary>
internal readonly record struct LambdaCaptureBinding(Variable? Variable, Parameter? Parameter);

/// <summary>Free variables/parameters of a <see cref="Lambda"/>, in walk order.
/// Emit uses this so stored closures and function-table bodies agree.</summary>
internal sealed record LambdaCaptureMetadata(
    IReadOnlyList<LambdaCaptureBinding> Bindings
) : IAnalysisMetadata;

internal sealed record ScopeVertex(Block Block, ScopeVertex? Parent, IReadOnlySet<Variable> Declared);

/// <summary>Per-analysis mutable state threaded through recursive calls.</summary>
internal sealed record ScopeState(
    VariableAnalysisBuilder Meta,
    List<Block> ScopeStack,
    // Names in scope, innermost last. Values are Variable declarations or
    // Parameter declarations — a parameter name registered for a lambda or method
    // body shadows an outer variable of the same name.
    Dictionary<string, Stack<Node>> VariablesByName
,
    // The type declarations enclosing the node, innermost last: a member of one is a name in scope, never a type name.
    List<TypeDefinitionNode> EnclosingTypes,
    // Pattern declarations registered in the current success region: the condition of an if, a switch
    // case/arm, or the left side of a logical and. Unregistered when the region ends.
    Stack<List<Variable>> PatternScopes
);

internal sealed class ScopeValidator : INodeAnalyzer {
    public const string Id = "VariableScope";
    public string PassName => Id;
    public void Analyze(AnalysisContext context, Node node) {
        var state = new ScopeState(
            Meta: new(),
            ScopeStack: [],
            VariablesByName: [],
            EnclosingTypes: [],
            PatternScopes: new()
        );
        // The root node carries the metadata so any consumer (e.g. lowering)
        // can find it via analysis.GetMetadata<>(rootNode) or FindAnyVariable.
        state.Meta.Carriers.Add(node);
        // A compilation unit's top-level statements are also compiled as their own
        // root (a block), so it must carry the same metadata as the unit.
        if (node is CompilationUnitNode { TopLevelStatements: { } topLevel })
            foreach (var statement in topLevel)
                if (statement is Block topLevelBlock)
                    state.Meta.Carriers.Add(topLevelBlock);

        AnalyzeNode(context, state, node);
        LambdaCaptureCollector.Attach(context, node, state.Meta);
        var published = state.Meta.Build();
        foreach (var carrier in state.Meta.Carriers)
            context.SetMetadata(carrier, published);
    }

    /// <summary>Analyze child nodes using the current state, NOT creating fresh
    /// per-child state as <c>this.AnalyzeChildren</c> would.</summary>
    private void AnalyzeChildrenWithState(AnalysisContext context, ScopeState state, Node node) {
        foreach (var child in node.Children) {
            AnalyzeNode(context, state, child);
        }
    }

    private void AnalyzeNode(AnalysisContext context, ScopeState state, Node node) {
        // A member chain rewritten to a type reference is a type name, not a value: its
        // identifier spine is not a local, so it must not be validated as one.
        if (context.GetNodeReplacement(node) is TypeReference or NamedTypeReference)
            return;

        switch (node) {
            case Block block:
                AnalyzeBlock(context, state, block);
                break;

            case ForEachLoop forEachLoop:
                AnalyzeForEachLoop(context, state, forEachLoop);
                break;

            case ForLoop forLoop:
                AnalyzeForLoop(context, state, forLoop);
                break;

            case TryCatchFinally tcf:
                AnalyzeTryCatchFinally(context, state, tcf);
                break;

            case IfStatement ifStatement:
                AnalyzePatternIf(context, state, ifStatement);
                break;

            case WhileLoop whileLoop:
                AnalyzePatternWhile(context, state, whileLoop);
                break;

            case DoWhileLoop doWhile:
                AnalyzePatternDoWhile(context, state, doWhile);
                break;

            case SwitchStatement switchStatement:
                AnalyzePatternSwitchStatement(context, state, switchStatement);
                break;

            case SwitchExpression switchExpression:
                AnalyzePatternSwitchExpression(context, state, switchExpression);
                break;

            case Conditional conditional:
                AnalyzePatternConditional(context, state, conditional);
                break;

            case And and:
                AnalyzePatternAnd(context, state, and);
                break;

            case Or or:
                AnalyzePatternOr(context, state, or);
                break;

            case IsPattern isPattern:
                AnalyzePatternExpression(context, state, isPattern);
                break;

            case TypeIs typeIs:
                AnalyzeTypeIsPattern(context, state, typeIs);
                break;

            case Lambda lambda:
                AnalyzeLambda(context, state, lambda);
                break;

            case TypeDefinitionNode type:
                state.EnclosingTypes.Add(type);
                AnalyzeChildrenWithState(context, state, node);
                state.EnclosingTypes.RemoveAt(state.EnclosingTypes.Count - 1);
                break;

            case MethodDefinitionNode method:
                AnalyzeMethodDefinition(context, state, method);
                break;

            case ConstructorDefinitionNode constructor:
                AnalyzeConstructorDefinition(context, state, constructor);
                break;

            case Variable variable:
                ValidateVariableReference(context, state, variable);
                AnalyzeChildrenWithState(context, state, node);
                break;

            case Parameter parameter:
                if (InnermostParameter(state, parameter.Name) is { } declaration
                    && !ReferenceEquals(declaration, parameter))
                    context.SetMetadata(parameter, new ParameterBindingMetadata(declaration));
                AnalyzeChildrenWithState(context, state, node);
                break;

            case Member member:
                // A dotted CLR type name (`System.String`) is folded as a member chain
                // over an identifier. Rewrite it here, where the scope is known, so a
                // declared local named `System` wins over the type name.
                if (TryRewriteDottedTypeName(context, state, member))
                    return;
                TryBindTypeReceiver(context, state, member);
                AnalyzeChildrenWithState(context, state, node);
                break;

            case Assignment assignment when assignment.Destination is Variable v:
                AnalyzeChildrenWithState(context, state, node);
                if (state.VariablesByName.TryGetValue(v.Name, out var countStack)
                    && countStack.Count > 0
                    && countStack.Peek() is Variable decl) {
                    state.Meta.AssignmentCount.TryGetValue(decl, out var count);
                    state.Meta.AssignmentCount[decl] = count + 1;
                    // The declared type is projected by the type pass through the
                    // binding; this pass only records the write count.
                }
                break;

            case Invoke invoke:
                if (invoke.Delegate is TypeReference { TypeName: "nameof" })
                    return; // the argument is a name, not an expression
                if (invoke.Delegate is not Lambda)
                    MarkSubtreeEscaped(state, invoke.Arguments);
                AnalyzeChildrenWithState(context, state, node);
                break;

            case Return r:
                MarkSubtreeEscaped(state, r.Value);
                AnalyzeChildrenWithState(context, state, node);
                break;

            default:
                AnalyzeChildrenWithState(context, state, node);
                break;
        }
    }

    private void AnalyzePatternIf(AnalysisContext context, ScopeState state, IfStatement ifStatement) {
        state.PatternScopes.Push(new List<Variable>());
        try {
            AnalyzeNode(context, state, ifStatement.Condition);
            AnalyzeNode(context, state, ifStatement.ThenBranch);
        }
        finally {
            PopPatternScope(state);
        }
        if (ifStatement.ElseBranch is not null)
            AnalyzeNode(context, state, ifStatement.ElseBranch);
    }

    private void AnalyzePatternWhile(AnalysisContext context, ScopeState state, WhileLoop whileLoop) {
        state.PatternScopes.Push(new List<Variable>());
        try {
            AnalyzeNode(context, state, whileLoop.Condition);
            AnalyzeNode(context, state, whileLoop.Body);
        }
        finally {
            PopPatternScope(state);
        }
    }

    private void AnalyzePatternDoWhile(AnalysisContext context, ScopeState state, DoWhileLoop doWhile) {
        AnalyzeNode(context, state, doWhile.Body);
        state.PatternScopes.Push(new List<Variable>());
        try {
            AnalyzeNode(context, state, doWhile.Condition);
        }
        finally {
            PopPatternScope(state);
        }
    }

    private void AnalyzePatternSwitchStatement(AnalysisContext context, ScopeState state, SwitchStatement switchStatement) {
        AnalyzeNode(context, state, switchStatement.Value);
        foreach (var c in switchStatement.Cases) {
            state.PatternScopes.Push(new List<Variable>());
            try {
                PreparePatternDeclarations(context, c.Pattern);
                RegisterPatternDeclarations(context, state, c.Pattern, c.Pattern);
                AnalyzeNode(context, state, c.Pattern);
                if (c.Guard is not null)
                    AnalyzeNode(context, state, c.Guard);
                AnalyzeNode(context, state, c.Body);
            }
            finally {
                PopPatternScope(state);
            }
        }
        if (switchStatement.DefaultCase is not null)
            AnalyzeNode(context, state, switchStatement.DefaultCase);
    }

    private void AnalyzePatternSwitchExpression(AnalysisContext context, ScopeState state, SwitchExpression switchExpression) {
        AnalyzeNode(context, state, switchExpression.Subject);
        foreach (var arm in switchExpression.Arms) {
            state.PatternScopes.Push(new List<Variable>());
            try {
                PreparePatternDeclarations(context, arm.Pattern);
                RegisterPatternDeclarations(context, state, arm.Pattern, arm.Pattern);
                AnalyzeNode(context, state, arm.Pattern);
                if (arm.Guard is not null)
                    AnalyzeNode(context, state, arm.Guard);
                AnalyzeNode(context, state, arm.Value);
            }
            finally {
                PopPatternScope(state);
            }
        }
    }

    private void AnalyzePatternConditional(AnalysisContext context, ScopeState state, Conditional conditional) {
        state.PatternScopes.Push(new List<Variable>());
        try {
            AnalyzeNode(context, state, conditional.Condition);
            AnalyzeNode(context, state, conditional.IfTrue);
        }
        finally {
            PopPatternScope(state);
        }
        AnalyzeNode(context, state, conditional.IfFalse);
    }

    private void AnalyzePatternAnd(AnalysisContext context, ScopeState state, And and) {
        var own = state.PatternScopes.Count == 0;
        if (own)
            state.PatternScopes.Push(new List<Variable>());
        try {
            AnalyzeNode(context, state, and.LeftHandValue);
            AnalyzeNode(context, state, and.RightHandValue);
        }
        finally {
            if (own)
                PopPatternScope(state);
        }
    }

    private void AnalyzePatternOr(AnalysisContext context, ScopeState state, Or or) {
        var own = state.PatternScopes.Count == 0;
        if (own)
            state.PatternScopes.Push(new List<Variable>());
        try {
            AnalyzeNode(context, state, or.LeftHandValue);
            AnalyzeNode(context, state, or.RightHandValue);
        }
        finally {
            if (own)
                PopPatternScope(state);
        }
    }

    private void AnalyzePatternExpression(AnalysisContext context, ScopeState state, IsPattern isPattern) {
        AnalyzeNode(context, state, isPattern.Operand);
        var own = state.PatternScopes.Count == 0;
        if (own)
            state.PatternScopes.Push(new List<Variable>());
        try {
            PreparePatternDeclarations(context, isPattern.Pattern);
            RegisterPatternDeclarations(context, state, isPattern.Pattern, isPattern);
            AnalyzeNode(context, state, isPattern.Pattern);
        }
        finally {
            if (own)
                PopPatternScope(state);
        }
    }

    private void AnalyzeTypeIsPattern(AnalysisContext context, ScopeState state, TypeIs typeIs) {
        var own = state.PatternScopes.Count == 0;
        if (typeIs.VariableName is { Length: > 0 } && typeIs.VariableName != "_" && own)
            state.PatternScopes.Push(new List<Variable>());
        try {
            PrepareTypeIsDeclaration(context, typeIs);
            if (state.PatternScopes.Count > 0 && PatternDeclarations.DeclarationOf(context, typeIs) is { } declaration)
                RegisterPatternDeclaration(context, state, declaration, typeIs);
            AnalyzeNode(context, state, typeIs.Operand);
            AnalyzeNode(context, state, typeIs.TargetTypeReference);
        }
        finally {
            if (own && state.PatternScopes.Count > 0)
                PopPatternScope(state);
        }
    }

    private void PrepareTypeIsDeclaration(AnalysisContext context, TypeIs typeIs) {
        if (typeIs.VariableName is not { Length: > 0 } name || name == "_")
            return;
        if (PatternDeclarations.DeclarationOf(context, typeIs) is not null)
            return;
        var declaration = new Variable(name) { Location = typeIs.Location };
        context.SetMetadata(typeIs, new TypeIsPatternMetadata(declaration));
    }

    private List<Variable> PreparePatternDeclarations(AnalysisContext context, Node pattern) {
        var created = new List<Variable>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Visit(Node node) {
            if (node is Pattern or TypeIs) {
                var name = node switch {
                    TypePattern typePattern => typePattern.VariableName is "_" ? null : typePattern.VariableName,
                    VarPattern varPattern => varPattern.VariableName == "_" ? null : varPattern.VariableName,
                    PropertyPattern propertyPattern => propertyPattern.VariableName is "_" ? null : propertyPattern.VariableName,
                    SlicePattern slicePattern => slicePattern.VariableName is "_" ? null : slicePattern.VariableName,
                    TypeIs typeIs when typeIs.VariableName is { Length: > 0 } and not "_" => typeIs.VariableName,
                    _ => null,
                };
                var isPatternNode = node is not TypeIs;
                if (name is { Length: > 0 } && (isPatternNode || node is TypeIs)) {
                    if (PatternDeclarations.DeclarationOf(context, node) is null) {
                        if (!names.Add(name))
                            context.ReportError(node, $"A pattern cannot declare the variable '{name}' more than once.");
                        var declaration = new Variable(name) { Location = node.Location };
                        if (node is TypeIs)
                            context.SetMetadata(node, new TypeIsPatternMetadata(declaration));
                        else
                            context.SetMetadata(node, new PatternDeclarationMetadata(declaration));
                        created.Add(declaration);
                    }
                }
                foreach (var child in node.Children) {
                    if (child is Pattern or TypeIs)
                        Visit(child);
                    else if (child is not null && child is not (Pattern or TypeIs) && ContainsPatternChild(child))
                        Visit(child);
                }
                return;
            }
        }
        Visit(pattern);
        return created;
    }

    private static bool ContainsPatternChild(Node node) =>
        node.Children.Any(static child => child is Pattern or TypeIs);

    private void RegisterPatternDeclarations(
        AnalysisContext context, ScopeState state, Node root, Node declarationScope) {
        foreach (var node in PatternDepthFirst(root)) {
            if (node is not (Pattern or TypeIs))
                continue;
            if (PatternDeclarations.DeclarationOf(context, node) is not { } declaration)
                continue;
            RegisterPatternDeclaration(context, state, declaration, declarationScope);
        }
    }

    private static IEnumerable<Node> PatternDepthFirst(Node node) {
        yield return node;
        foreach (var child in node.Children) {
            if (child is null)
                continue;
            if (child is Pattern or TypeIs) {
                foreach (var inner in PatternDepthFirst(child))
                    yield return inner;
            }
        }
    }

    private void RegisterPatternDeclaration(
        AnalysisContext context, ScopeState state, Variable declaration, Node declarationScope) {
        if (state.VariablesByName.TryGetValue(declaration.Name, out var stack) && stack.Contains(declaration))
            return;
        RegisterScopedVariable(context, state, declaration);
        state.Meta.VariableDeclarationScope[declaration] =
            state.ScopeStack.Count > 0 ? state.ScopeStack[^1] : declarationScope;
        if (state.PatternScopes.Count > 0)
            state.PatternScopes.Peek().Add(declaration);
    }

    private static void PopPatternScope(ScopeState state) {
        var declarations = state.PatternScopes.Pop();
        for (var i = declarations.Count - 1; i >= 0; i--)
            UnregisterVariable(state, declarations[i].Name);
    }

    private void AnalyzeTryCatchFinally(AnalysisContext context, ScopeState state, TryCatchFinally tcf) {
        AnalyzeNode(context, state, tcf.TryBlock);
        if (tcf.CatchClauses is not null) {
            foreach (var clause in tcf.CatchClauses) {
                if (clause.ExceptionType is not null)
                    AnalyzeNode(context, state, clause.ExceptionType);
                if (clause.AlsoCatches is not null) {
                    foreach (var also in clause.AlsoCatches)
                        AnalyzeNode(context, state, also);
                }
                Variable? catchVar = null;
                if (!string.IsNullOrEmpty(clause.VariableName)) {
                    catchVar = new Variable(clause.VariableName);
                    RegisterScopedVariable(context, state, catchVar);
                    state.Meta.VariableDeclarationScope[catchVar] =
                        state.ScopeStack.Count > 0 ? state.ScopeStack[^1] : tcf;
                    // Link the synthetic declaration to the clause body so the type
                    // pass can stamp it with the resolved exception type. The clause
                    // itself is not a Node.
                    context.SetMetadata(clause.Body, new CatchBindingMetadata(catchVar));
                }
                if (clause.Filter is not null)
                    AnalyzeNode(context, state, clause.Filter);
                AnalyzeNode(context, state, clause.Body);
                if (catchVar is not null)
                    UnregisterVariable(state, catchVar.Name);
            }
        }
        if (tcf.FinallyBlock is not null)
            AnalyzeNode(context, state, tcf.FinallyBlock);
    }

    /// <summary>Register a method's value parameters before its body. Return type,
    /// attributes, parameter declarations/defaults, and generic parameters are walked
    /// first, outside the parameter scope.</summary>
    private void AnalyzeMethodDefinition(
        AnalysisContext context, ScopeState state, MethodDefinitionNode method) {
        AnalyzeNode(context, state, method.ReturnType);
        foreach (var attribute in method.Attributes)
            AnalyzeNode(context, state, attribute);
        if (method.Parameters is { } parameters) {
            foreach (var parameter in parameters)
                AnalyzeNode(context, state, parameter);
        }
        if (method.GenericParameters is { } genericParameters) {
            foreach (var generic in genericParameters)
                AnalyzeNode(context, state, generic);
        }

        if (method.Parameters is { } valueParameters) {
            foreach (var parameter in valueParameters)
                RegisterScopedParameter(state, parameter);
        }
        if (method.Body is { } body)
            AnalyzeNode(context, state, body);
        if (method.Parameters is { } declared) {
            foreach (var parameter in declared)
                UnregisterVariable(state, parameter.Name);
        }
    }

    /// <summary>Register a constructor's value parameters before its body and
    /// initializer; parameter declarations/defaults are walked outside the scope.</summary>
    private void AnalyzeConstructorDefinition(
        AnalysisContext context, ScopeState state, ConstructorDefinitionNode constructor) {
        if (constructor.Parameters is { } parameters) {
            foreach (var parameter in parameters)
                AnalyzeNode(context, state, parameter);
        }

        if (constructor.Parameters is { } valueParameters) {
            foreach (var parameter in valueParameters)
                RegisterScopedParameter(state, parameter);
        }
        if (constructor.Body is { } body)
            AnalyzeNode(context, state, body);
        if (constructor.BaseConstructorInvocation is { } baseInvocation)
            AnalyzeNode(context, state, baseInvocation);
        if (constructor.BaseCall is { } baseCall) {
            foreach (var argument in baseCall)
                AnalyzeNode(context, state, argument);
        }
        if (constructor.Parameters is { } declared) {
            foreach (var parameter in declared)
                UnregisterVariable(state, parameter.Name);
        }
    }

    /// <summary>Register the lambda's parameters before its body so a body
    /// <see cref="Variable"/> of the same name resolves to the parameter (and
    /// shadows an outer variable rather than silently reading it).</summary>
    private void AnalyzeLambda(AnalysisContext context, ScopeState state, Lambda lambda) {
        foreach (var parameter in lambda.Parameters)
            RegisterScopedParameter(state, parameter);
        AnalyzeNode(context, state, lambda.Body);
        foreach (var parameter in lambda.Parameters)
            UnregisterVariable(state, parameter.Name);
    }

    private void AnalyzeForEachLoop(AnalysisContext context, ScopeState state, ForEachLoop forEachLoop) {
        AnalyzeNode(context, state, forEachLoop.Collection);
        MarkSubtreeEscaped(state, forEachLoop.Collection);
        RegisterScopedVariable(context, state, forEachLoop.LoopVariable);
        state.Meta.VariableDeclarationScope[forEachLoop.LoopVariable] =
            state.ScopeStack.Count > 0 ? state.ScopeStack[^1] : forEachLoop;
        AnalyzeNode(context, state, forEachLoop.Body);
        UnregisterVariable(state, forEachLoop.LoopVariable.Name);
    }

    /// <summary>A for-loop initializer declaration (<c>for (var i = 0; …)</c>) declares its
    /// variables for the condition, increment, and body; register them before the loop is
    /// walked, or the initializer's own destination and every later use would be undeclared.
    /// The loop's variables go out of scope when the loop ends.</summary>
    private void AnalyzeForLoop(AnalysisContext context, ScopeState state, ForLoop forLoop) {
        var declared = forLoop.DeclaredVariables;
        if (declared is { Count: > 0 }) {
            foreach (var v in declared) {
                RegisterScopedVariable(context, state, v);
                state.Meta.VariableDeclarationScope[v] =
                    state.ScopeStack.Count > 0 ? state.ScopeStack[^1] : forLoop;
            }
        }
        AnalyzeChildrenWithState(context, state, forLoop);
        if (declared is { Count: > 0 }) {
            foreach (var v in declared)
                UnregisterVariable(state, v.Name);
        }
    }

    private void AnalyzeBlock(AnalysisContext context, ScopeState state, Block block) {
        state.ScopeStack.Add(block);

        var parent = state.ScopeStack.Count > 1
            ? state.Meta.ScopeVertices.GetValueOrDefault(state.ScopeStack[^2])
            : null;
        var vars = block.Variables;
        for (int i = 0; i < vars.Count; i++) {
            if (vars[i] is Variable v) RegisterVariable(context, state, v, block);
        }

        state.Meta.ScopeVertices[block] = new ScopeVertex(block, parent,
            state.Meta.BlockScopes.GetValueOrDefault(block) ?? []);

        AnalyzeChildrenWithState(context, state, block);

        for (int i = 0; i < vars.Count; i++) {
            if (vars[i] is Variable v) UnregisterVariable(state, v.Name);
        }

        state.ScopeStack.RemoveAt(state.ScopeStack.Count - 1);
    }

    private void RegisterVariable(AnalysisContext context, ScopeState state, Variable variable, Block scope) {
        RegisterScopedVariable(context, state, variable);

        state.Meta.Carriers.Add(variable);
        if (!state.Meta.BlockScopes.TryGetValue(scope, out var scopeVars)) {
            scopeVars = [];
            state.Meta.BlockScopes[scope] = scopeVars;
        }

        scopeVars.Add(variable);
        state.Meta.VariableDeclarationScope[variable] = scope;
    }

    private static void RegisterScopedVariable(AnalysisContext context, ScopeState state, Variable variable) {
        if (!state.VariablesByName.TryGetValue(variable.Name, out var stack)) {
            stack = new Stack<Node>();
            state.VariablesByName[variable.Name] = stack;
        }
        if (stack.Count > 0) {
            // A local cannot shadow a parameter: the emitter resolves parameter
            // uses by name, so such a local could never be read or written (and C#
            // forbids it). Fail closed rather than mis-bind.
            if (stack.Peek() is Parameter)
                context.ReportError(variable,
                    $"Variable '{variable.Name}' cannot shadow a parameter of the same name.");
            else
                context.ReportWarning(variable, $"Variable '{variable.Name}' shadows outer scope variable");
        }
        stack.Push(variable);
    }

    private static void UnregisterVariable(ScopeState state, string name) {
        if (state.VariablesByName.TryGetValue(name, out var stack) && stack.Count > 0)
            stack.Pop();
    }

    /// <summary>Rewrite a pure identifier spine that spells a CLR type, unless its
    /// root is a declared name in scope (a local `System` shadows the type). Returns
    /// true when the node was replaced; the caller must not descend then.</summary>
    private static bool TryRewriteDottedTypeName(
        AnalysisContext context, ScopeState state, Member member) {
        if (context.GetNodeReplacement(member) is not null)
            return false;
        if (!DottedTypeNames.TryGetSpine(member, out var dotted, out var root))
            return false;
        // UnregisterVariable only pops; a name that has left scope keeps an empty
        // stack in the map. Only a live declaration wins over the type name.
        if (state.VariablesByName.TryGetValue(root.Name, out var rootStack) && rootStack.Count > 0)
            return false;
        if (!DottedTypeNames.TryResolveType(context, member, out var clr))
            return false;
        context.SetNodeReplacement(member, new TypeDefinitionReference(clr));
        context.SetResolvedType(member, clr);
        return true;
    }

    /// <summary>Binds a member's receiver that is a short CLR type name (<c>Math</c> in <c>Math.Abs(x)</c>) through the
    /// analysis' scope (#998: a unit's usings and its language's implicit ones), unless a declaration live at this site
    /// or a member in scope in an enclosing type (<see cref="HasMemberInScope"/>) has that name. The receiver is replaced
    /// by the type, so the use check below sees a type name, not a local. A name several imports declare is reported as
    /// ambiguous, never bound.</summary>
    private static void TryBindTypeReceiver(AnalysisContext context, ScopeState state, Member member) {
        if (member.Value is not Variable receiver || context.GetNodeReplacement(receiver) is not null)
            return;
        if (state.VariablesByName.TryGetValue(receiver.Name, out var stack) && stack.Count > 0)
            return;
        if (state.EnclosingTypes.Any(type => HasMemberInScope(context, type, receiver.Name)))
            return;
        var definition = context.TypeSystem.Resolve(receiver.Name);
        if (definition is null
            && context.GetState<UnitTypeScope>()?.Candidates(receiver.Name) is { Count: > 1 } candidates) {
            context.ReportError(receiver, UnitTypeScopeAnalyzer.AmbiguityMessage(receiver.Name, candidates));
            context.SetNodeReplacement(receiver, new NamedTypeReference(receiver.Name));
            return;
        }
        if (definition is not Poly.Introspection.CommonLanguageRuntime.ClrTypeDefinition clr)
            return;
        context.SetNodeReplacement(receiver, new TypeDefinitionReference(clr));
        context.SetResolvedType(receiver, clr);
    }

    /// <summary>True when <paramref name="name"/> is a member in scope inside <paramref name="type"/>: one it declares,
    /// or one a base type does. Bases are walked by declaration, so a base cycle ends at its first repeat, and a host
    /// (CLR) base answers for its own chain. A base that does not resolve is reported where it is declared and ends the
    /// walk. Conservative where C# is not: a base member the type cannot access still counts, so its name is refused as a
    /// type receiver rather than bound.</summary>
    private static bool HasMemberInScope(AnalysisContext context, TypeDefinitionNode type, string name) {
        var seen = new HashSet<TypeDefinitionNode>(ReferenceEqualityComparer.Instance);
        for (var current = type; seen.Add(current);) {
            if (DeclaresMember(current, name))
                return true;
            if (current.BaseType is null)
                return false;
            switch (AstTypeReferenceResolver.TryResolve(current.BaseType, context.Layer, context.TypeSystem)) {
                case AstTypeDefinition declared:
                    current = declared.Syntax;
                    break;
                case { } host:
                    return host.Members.Any(member => member.Name == name);
                default:
                    return false;
            }
        }
        return false;
    }

    private static bool DeclaresMember(TypeDefinitionNode type, string name) =>
        (type.Fields?.Any(field => field.Name == name) ?? false)
        || (type.Properties?.Any(property => property.Name == name) ?? false)
        || (type.Methods?.Any(method => method.Name == name) ?? false)
        || (type.PrimaryConstructorParameters?.Any(parameter => parameter.Name == name) ?? false);

    private static void RegisterScopedParameter(ScopeState state, Parameter parameter) {
        if (!state.VariablesByName.TryGetValue(parameter.Name, out var stack)) {
            stack = new Stack<Node>();
            state.VariablesByName[parameter.Name] = stack;
        }
        stack.Push(parameter);
    }

    /// <summary>The innermost parameter of <paramref name="name"/>. A variable pushed
    /// above it does not hide the parameter from a <see cref="Parameter"/> use.</summary>
    private static Parameter? InnermostParameter(ScopeState state, string name) {
        if (!state.VariablesByName.TryGetValue(name, out var stack))
            return null;
        foreach (var binding in stack) {
            if (binding is Parameter parameter)
                return parameter;
        }
        return null;
    }

    private void ValidateVariableReference(AnalysisContext context, ScopeState state, Variable variable) {
        // A node rewritten to a type reference (e.g. a member chain that spelled a dotted
        // CLR type name) is a type name, not a local reference.
        if (context.GetNodeReplacement(variable) is TypeReference or NamedTypeReference)
            return;
        if (variable.IsOut && variable.Name == "_")
            return; // out discard: no binding is declared or read

        if (state.VariablesByName.TryGetValue(variable.Name, out var stack) && stack.Count > 0) {
            // The declaration edge is the only type source for a use; the type pass
            // projects through it. The use carries the metadata either way.
            state.Meta.Carriers.Add(variable);
            if (stack.Peek() is Variable declaration)
                state.Meta.VariableReferences[variable] = declaration;
            else if (stack.Peek() is Parameter parameter)
                state.Meta.ParameterReferences[variable] = parameter;
        }
        else {
            context.ReportError(variable, $"Variable '{variable.Name}' is not declared in this scope", "CS0103");
        }
    }

    private static void MarkSubtreeEscaped(ScopeState state, Node? node) {
        if (node is Variable v) {
            MarkVariableEscaped(state, v);
            return;
        }
        if (node is not null) {
            foreach (var child in node.Children) {
                MarkSubtreeEscaped(state, child);
            }
        }
    }

    private static void MarkSubtreeEscaped(ScopeState state, IReadOnlyList<Node?> nodes) {
        for (int i = 0; i < nodes.Count; i++) {
            if (nodes[i] is not null)
                MarkSubtreeEscaped(state, nodes[i]);
        }
    }

    private static void MarkVariableEscaped(ScopeState state, Variable v) {
        if (state.VariablesByName.TryGetValue(v.Name, out var stack)
            && stack.Count > 0
            && stack.Peek() is Variable decl) {
            state.Meta.EscapedVariables.Add(decl);
        }
    }
}

public static class VariableAnalysisExtensions {
    extension(AnalyzerBuilder builder) {
        public AnalyzerBuilder UseVariableScopeValidator() {
            builder.AddAnalyzer(new ScopeValidator());
            return builder;
        }
    }
}