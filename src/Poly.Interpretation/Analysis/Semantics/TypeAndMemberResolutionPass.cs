using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.Interpretation.Analysis.ConstantFolding;

namespace Poly.Interpretation.Analysis.Semantics;

using Poly.AbstractSyntax.Nodes;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;
using Poly.Interpretation.Vm.Abi;

/// <summary>Resolves both types and member references for all AST nodes.
/// Merged from the former separate TypeResolver + MemberResolver passes
/// to avoid duplicate tree walks — both call the same resolvers for
/// Invoke, New, Member, and IndexAccess nodes.</summary>
internal sealed class TypeAndMemberResolver : INodeAnalyzer {
    public const string Id = "TypeAndMember";
    public string PassName => Id;

    private sealed class EnclosingTypeStack : IAnalysisMetadata {
        public Stack<AstTypeDefinition> Types { get; } = new();
    }

    private static AstTypeDefinition? CurrentEnclosing(AnalysisContext context) =>
        context.GetMetadata<EnclosingTypeStack>(default) is { Types.Count: > 0 } stack
            ? stack.Types.Peek()
            : null;

    public void Analyze(AnalysisContext context, Node node) {
        if (node is TypeDefinitionNode typeDefinition
            && context.GetMetadata<TypeDefinitionMetadata>(typeDefinition)?.TypeDefinition is AstTypeDefinition definition) {
            var stack = context.GetMetadata<EnclosingTypeStack>(default);
            if (stack is null) {
                stack = new EnclosingTypeStack();
                context.SetMetadata(default, stack);
            }
            stack.Types.Push(definition);
            try {
                TypeDefinitionNodeAnalyzer.ValidateInterfaceImplementation(context, typeDefinition, definition);
                AnalyzeNode(context, node);
            }
            finally {
                stack.Types.Pop();
            }
            return;
        }
        AnalyzeNode(context, node);
    }

    internal sealed record ReturnSlotMetadata(ITypeDefinition Type, bool Typed = false) : IAnalysisMetadata;

    private static ITypeDefinition? DeclaredReturnType(AnalysisContext context, MethodDefinitionNode method) {
        var declared = ResolveNodeType(context, method.ReturnType);
        return method.IsAsync && declared is not null && AwaitPattern.TryBind(declared) is { } awaitable
            ? context.TypeSystem.ClrDefinitionOf(awaitable.GetResult.ReturnType) : declared;
    }

    private static void MarkReturnSlots(
        AnalysisContext context, Node? node, ITypeDefinition target, bool expressionRoot = false) {
        while (node is NullForgiving { Operand: { } operand }) node = operand;
        if (node is null or Lambda) return;
        if (node is Conditional cond && expressionRoot) {
            context.SetMetadata(cond, new ReturnSlotMetadata(target));
            foreach (var arm in new[] { cond.IfTrue, cond.IfFalse })
                MarkReturnSlots(context, arm, target, expressionRoot: true);
        }
        else if (node is Return ret) {
            if (ret.Value is not null)
                context.SetMetadata(ret, new ReturnSlotMetadata(target));
            MarkReturnSlots(context, ret.Value, target, expressionRoot: true);
        }
        else if (node is not Conditional)
            foreach (var child in node.Children) MarkReturnSlots(context, child, target);
    }

    private void AnalyzeNode(AnalysisContext context, Node node) {
        if (node is MethodDefinitionNode method && DeclaredReturnType(context, method) is { } methodReturn)
            MarkReturnSlots(context, method.Body, methodReturn);
        else if (node is PropertyDefinitionNode property && ResolveNodeType(context, property.MemberType) is { } propertyReturn)
            MarkReturnSlots(context, property.Getter?.Body, propertyReturn, expressionRoot: true);
        if (node is TryCatchFinally tcf) {
            AnalyzeTryCatchFinally(context, tcf);
            return;
        }
        if (node is ForLoop loop)
            ApplyForLoopStoredLambdas(context, loop);
        if (node is Lambda declaring)
            MarkLambdaParameters(context, declaring);
        if (node is Assignment { Destination: Member member } assignment
            && MemberTypeForAssignmentTarget(context, member) is { } assignmentTarget)
            MarkReturnSlots(context, assignment.Value, assignmentTarget, expressionRoot: true);

        var resolvedType = ResolveNodeType(context, node);

        if (resolvedType != null) {
            context.SetResolvedType(node, resolvedType!);
        }
        if (node is TypeIs typeIs
            && context.GetMetadata<TypeIsPatternMetadata>(typeIs) is { } pattern
            && ResolveNodeType(context, typeIs.TargetTypeReference) is { } patternType) {
            context.SetResolvedType(pattern.Declaration, patternType);
        }
        if (node is NamedTypeReference generic
            && AstTypeReferenceResolver.DeclaredWithAnotherArity(generic, context.Layer, context.TypeSystem) is { } declared) {
            context.ReportError(generic,
                $"'{declared.Name}' is declared with {declared.GenericParameters.Count()} type parameter(s) and cannot be used with {generic.TypeArguments!.Count} type argument(s)");
        }

        this.AnalyzeChildren(context, node);

        // A const local's use in a coalesce needs its constant before the folding pass
        // stamps it; evaluate the declared initializer through the one folding evaluator.
        if (node is Assignment { Destination: Variable { IsConst: true } variable } constantAssignment)
            StampConstLocal(context, variable, constantAssignment.Value);

        // A block's or lambda's yield can only be typed once its children are: the
        // declaration a tail reads may be assigned inside a nested loop/block. The
        // pre-order pass above resolves structure; this settles the yield.
        if (node is Block block && ResolveYieldType(context, block) is { } blockType)
            context.SetResolvedType(block, blockType);
        else if (node is Lambda lambda && ResolveLambdaType(context, lambda) is { } lambdaType)
            context.SetResolvedType(lambda, lambdaType);
    }

    /// <summary>Early constant metadata for a single-write <c>const</c> local. Resolution
    /// asks for the constant of a coalesce right operand before the folding pass runs;
    /// the declared initializer is evaluated through the same folding evaluator, so the
    /// one constant row still decides every conversion.</summary>
    private static void StampConstLocal(
        AnalysisContext context, Variable variable, Node initializer, ITypeDefinition? resolvedType = null) {
        if (!variable.IsConst
            || context.GetMetadata<ConstantValueMetadata>(variable) is not null
            || context.GetMetadata<VariableAnalysisMetadata>(variable) is not { } variableMeta
            || !variableMeta.VariableDeclarationScope.ContainsKey(variable)
            || !variableMeta.AssignmentCount.TryGetValue(variable, out var writes)
            || writes != 1)
            return;
        if (resolvedType is not null)
            context.SetResolvedType(initializer, resolvedType);
        if (ConstantFoldingPass.EvaluateConstant(context, initializer) is { } constantValue)
            context.SetMetadata(variable, new ConstantValueMetadata(constantValue));
    }

    /// <summary>Stamp the catch variable's synthetic declaration from the resolved
    /// exception type before the body is analyzed; uses project through the binding.</summary>
    private void AnalyzeTryCatchFinally(AnalysisContext context, TryCatchFinally tcf) {
        Analyze(context, tcf.TryBlock);
        if (tcf.CatchClauses is not null) {
            foreach (var clause in tcf.CatchClauses) {
                ITypeDefinition? exType = null;
                if (clause.ExceptionType is not null) {
                    Analyze(context, clause.ExceptionType);
                    exType = context.GetResolvedType(clause.ExceptionType);
                }
                exType ??= context.TypeSystem.ClrDefinitionOf(typeof(Exception));
                if (exType is not null
                    && context.GetMetadata<CatchBindingMetadata>(clause.Body) is { } binding)
                    context.SetResolvedType(binding.Declaration, exType);
                Analyze(context, clause.Body);
            }
        }
        if (tcf.FinallyBlock is not null)
            Analyze(context, tcf.FinallyBlock);
        var tryType = context.GetResolvedType(tcf.TryBlock);
        if (tryType is not null)
            context.SetResolvedType(tcf, tryType);
    }

    /// <summary>A use's type is its declaration's type, found through the binding.
    /// The analyzer stamps the use from this result.</summary>
    private static ITypeDefinition? ResolveVariableType(AnalysisContext context, Variable variable) {
        if (context.GetResolvedType(variable) is { } existing)
            return existing;
        var binding = StoredLambdaBinding.BindingOf(context, variable);
        return ReferenceEquals(binding, variable) ? null : ResolveNodeType(context, binding);
    }

    /// <summary>Attach a stored lambda's shape to its declaring binding and decide
    /// whether the AST at that binding is the lambda itself. Only a single
    /// unconditional syntactic lambda assignment is quotable; a nested, conditional,
    /// produced, or copied closure keeps the shape for the delegate adapter but is
    /// marked unquotable.</summary>
    private static void ApplyStoredLambdaBinding(
        AnalysisContext context, Node declaringScope, Variable declaration) {
        var (assignments, singleLambda, direct, singleValueIsLambda) =
            CountStoredLambdaAssignments(context, declaringScope, declaration);
        if (singleLambda is null) {
            context.Metadata.Remove<StoredLambdaMetadata>(declaration);
            return;
        }
        context.SetMetadata(declaration, new StoredLambdaMetadata(singleLambda));
        if (assignments != 1 || !direct || !singleValueIsLambda)
            context.SetMetadata(declaration, new UnquotableStoredLambdaMetadata());
    }

    /// <summary>A lambda assigned through a typed delegate declaration is wrapped in the declared
    /// type's cast; the binding still holds that lambda.</summary>
    private static Lambda? LambdaValueOf(AnalysisContext context, Node value, ITypeDefinition? targetType) =>
        StoredLambdaBinding.Unwrap(context, value, targetType) as Lambda;

    /// <summary>Count the writes that reach <paramref name="declaration"/> across its
    /// declaring scope. <c>Direct</c> is true only for a statement of that scope (a
    /// for-init write counts as direct for the variable the loop declares);
    /// <c>SingleValueIsLambda</c> is true only when the value is syntactically a lambda,
    /// so a produced or copied closure is never quoted.</summary>
    private static (int Assignments, Lambda? SingleLambda, bool Direct, bool SingleValueIsLambda)
        CountStoredLambdaAssignments(
            AnalysisContext context, Node declaringScope, Variable declaration) {
        int assignments = 0;
        Lambda? singleLambda = null;
        bool direct = false;
        bool singleValueIsLambda = false;

        void Visit(Node node, bool isDirectStatement) {
            if (node is ForLoop loop) {
                bool declares = loop.DeclaredVariables?.Contains(declaration) == true;
                foreach (var child in loop.Children) {
                    Visit(child, isDirectStatement && declares
                        && ReferenceEquals(child, loop.Initializer));
                }
                return;
            }
            if (node is Assignment assignment
                && assignment.Destination is Variable destination
                && ReferenceEquals(StoredLambdaBinding.BindingOf(context, destination), declaration)) {
                assignments++;
                direct |= isDirectStatement;
                var declarationType = context.GetResolvedType(declaration)
                    ?? TypeAndMemberResolver.ResolveNodeType(context, declaration);
                if (LambdaValueOf(context, assignment.Value, declarationType) is { } assigned) {
                    singleLambda = assigned;
                    singleValueIsLambda = true;
                }
                else {
                    if (StoredLambdaBinding.TryGet(context, assignment.Value, out var produced)
                        && produced is not null)
                        singleLambda = produced.Lambda;
                    singleValueIsLambda = false;
                }
            }
            foreach (var child in node.Children) {
                Visit(child, false);
            }
        }

        if (declaringScope is Block block) {
            foreach (var statement in block.Nodes) {
                if (statement is not null)
                    Visit(statement, true);
            }
        }
        else if (declaringScope is ForLoop forLoop) {
            // Only the initializer is a single unconditional write; the condition and
            // increment run repeatedly, so a lambda written there is not quotable.
            if (forLoop.Initializer is { } initializer)
                Visit(initializer, true);
            if (forLoop.Condition is { } condition)
                Visit(condition, false);
            if (forLoop.Body is { } body)
                Visit(body, false);
            if (forLoop.Increment is { } increment)
                Visit(increment, false);
        }
        else {
            Visit(declaringScope, true);
        }
        return (assignments, singleLambda, direct, singleValueIsLambda);
    }

    /// <summary>A for-init declaration is not a block variable, so its stored lambda's
    /// shape and quotability are attached from its own initializer write.</summary>
    private static void ApplyForLoopStoredLambdas(AnalysisContext context, ForLoop loop) {
        if (loop.DeclaredVariables is not { } declared)
            return;
        foreach (var declaration in declared) {
            if (loop.Initializer is Assignment initializer
                && ReferenceEquals(initializer.Destination, declaration))
                ResolveNodeType(context, initializer.Value);
            ApplyStoredLambdaBinding(context, loop, declaration);
        }
    }

    /// <summary>
    /// The type of a node. An operator node the provider defines no operator for gets none, and neither does a parent that
    /// reads it.
    /// </summary>
    internal static ITypeDefinition? ResolveNodeType(AnalysisContext context, Node node) {
        // A node may have been rewritten to a type reference (a dotted CLR type name folded
        // as a member chain); resolve through the replacement, as the emitter does.
        if (context.GetNodeReplacement(node) is { } replaced && replaced != node)
            return ResolveNodeType(context, replaced);
        return node switch {
            Constant c => context.TypeSystem.ClrDefinitionOf(c.Value?.GetType() ?? typeof(object)),
            InterpolatedString => context.TypeSystem.ClrDefinitionOf(typeof(string)),
            ThisReference @this => ResolveThisReferenceType(context, @this),
            Parameter p => ResolveParameterType(context, p),
            Variable v => ResolveVariableType(context, v),
            Add add => ResolveOperatorResultType(context, OperatorKind.Add, add.LeftHandValue, add.RightHandValue),
            Subtract sub => ResolveOperatorResultType(context, OperatorKind.Subtract, sub.LeftHandValue, sub.RightHandValue),
            Multiply mul => ResolveOperatorResultType(context, OperatorKind.Multiply, mul.LeftHandValue, mul.RightHandValue),
            Divide div => ResolveOperatorResultType(context, OperatorKind.Divide, div.LeftHandValue, div.RightHandValue),
            Modulo mod => ResolveOperatorResultType(context, OperatorKind.Modulo, mod.LeftHandValue, mod.RightHandValue),
            UnaryMinus minus => ResolveUnaryResultType(context, OperatorKind.UnaryMinus, minus.Operand),
            And => context.TypeSystem.ClrDefinitionOf(typeof(bool)),
            Or => context.TypeSystem.ClrDefinitionOf(typeof(bool)),
            Not => context.TypeSystem.ClrDefinitionOf(typeof(bool)),
            Equal => context.TypeSystem.ClrDefinitionOf(typeof(bool)),
            NotEqual => context.TypeSystem.ClrDefinitionOf(typeof(bool)),
            LessThan => context.TypeSystem.ClrDefinitionOf(typeof(bool)),
            LessThanOrEqual => context.TypeSystem.ClrDefinitionOf(typeof(bool)),
            GreaterThan => context.TypeSystem.ClrDefinitionOf(typeof(bool)),
            GreaterThanOrEqual => context.TypeSystem.ClrDefinitionOf(typeof(bool)),
            Member memberAccess => ResolveMemberAccessType(context, memberAccess),
            Invoke methodInv => ResolveMethodInvocationType(context, methodInv),
            New @new => ResolveConstructorInvocationType(context, @new),
            WithExpression withExpression => ResolveWithExpressionType(context, withExpression),
            NewArray newArr => ResolveNewArrayType(context, newArr),
            IndexAccess indexAccess => ResolveIndexAccessType(context, indexAccess),
            TypeDefinitionReference typeDefRef => typeDefRef.TypeDefinition,
            BaseConstructorInvocationNode baseInvocation => ResolveBaseConstructorInvocation(context, baseInvocation),
            NamedTypeReference named => ResolveNamedReference(context, named),
            CollectionTypeReference collection => ResolveCollectionReference(context, collection),
            OptionalTypeReference optional => ResolveOptionalType(context, optional),
            TypeReference typeRef => context.TypeSystem.Resolve(typeRef.TypeName),
            TypeCast cast => ResolveCastType(context, cast),
            Default d => d.TargetType is null ? null : ResolveNodeType(context, d.TargetType),
            TypeIs => context.TypeSystem.ClrDefinitionOf(typeof(bool)),
            TypeAs asType => ResolveAsType(context, asType.TargetTypeReference),
            Conditional cond => ResolveConditionalType(context, cond),
            Coalesce coal => ResolveCoalesceType(context, coal),
            Block block => ResolveBlockType(context, block),
            Assignment assign => ResolveAssignmentType(context, assign),
            ForEachLoop foreachLoop => ResolveForEachLoopType(context, foreachLoop),
            Lambda lambda => ResolveLambdaType(context, lambda),
            NullForgiving nf => ResolveNodeType(context, nf.Operand),
            IfStatement => null,
            BitwiseAnd ba => ResolveOperatorResultType(context, OperatorKind.BitwiseAnd, ba.LeftHandValue, ba.RightHandValue),
            BitwiseOr bor => ResolveOperatorResultType(context, OperatorKind.BitwiseOr, bor.LeftHandValue, bor.RightHandValue),
            BitwiseXor bx => ResolveOperatorResultType(context, OperatorKind.BitwiseXor, bx.LeftHandValue, bx.RightHandValue),
            ShiftLeft sl => ResolveOperatorResultType(context, OperatorKind.ShiftLeft, sl.LeftHandValue, sl.RightHandValue),
            ShiftRight sr => ResolveOperatorResultType(context, OperatorKind.ShiftRight, sr.LeftHandValue, sr.RightHandValue),
            BitwiseNot bn => ResolveUnaryResultType(context, OperatorKind.BitwiseNot, bn.Operand),
            PopCount => context.TypeSystem.ClrDefinitionOf(typeof(int)),
            UsingStatement => null,
            TryCatchFinally tcf => ResolveNodeType(context, tcf.TryBlock),
            SwitchStatement swt => ResolveSwitchType(context, swt),
            Await aw => ResolveAwaitType(context, aw),
            Return r => r.Value is null ? null : ResolveNodeType(context, r.Value),
            _ => null
        };
    }

    /// <summary>Erase a CLR generic's Syntax-declared type arguments to <c>object</c>,
    /// deciding from the syntax type reference (never from runtime type matching).</summary>
    private static ITypeDefinition? EraseSyntaxType(
        AnalysisContext context, Node? syntaxType, ITypeDefinition? definition) {
        if (definition is null || syntaxType is null)
            return definition;
        try {
            return syntaxType switch {
                NamedTypeReference { TypeArguments: { Count: > 0 } arguments } =>
                    ClrGenericErasure.Erase(definition, arguments, argument => ResolveNodeType(context, argument)),
                OptionalTypeReference optional => EraseSyntaxType(context, optional.InnerType, definition),
                _ => definition
            };
        }
        catch (ArgumentException) {
            return definition;
        }
    }

    private static ITypeDefinition? ResolveCollectionReference(AnalysisContext context, CollectionTypeReference collection) {
        var element = ResolveNodeType(context, collection.ElementType);
        if (element is null)
            return null;
        try {
            return AstTypeReferenceResolver.TryResolve(collection, context.Layer, context.TypeSystem, CurrentEnclosing(context));
        }
        catch (InvalidOperationException) {
            return null;
        }
    }

    private static ITypeDefinition? ResolveNamedReference(AnalysisContext context, NamedTypeReference named) {
        ITypeDefinition? resolved;
        try {
            resolved = AstTypeReferenceResolver.TryResolve(named, context.Layer, context.TypeSystem, CurrentEnclosing(context));
            if (resolved is not null && named.TypeArguments is { Count: > 0 } arguments) {
                resolved = ClrGenericErasure.Erase(
                    resolved, arguments, argument => ResolveNodeType(context, argument));
            }
        }
        catch (ArgumentException ex) {
            context.ReportError(named,
                $"generic type argument of '{named}' is not valid: {ex.Message}");
            return null;
        }
        return resolved;
    }

    private static ITypeDefinition? ResolveAsType(AnalysisContext context, Node targetTypeReference) {
        var targetType = ResolveNodeType(context, targetTypeReference);
        if (targetType is null) {
            return null;
        }

        var runtimeType = targetType.GetRuntimeType();
        if (runtimeType is null || !runtimeType.IsValueType || Nullable.GetUnderlyingType(runtimeType) is not null) {
            return targetType;
        }

        var nullableType = typeof(Nullable<>).MakeGenericType(runtimeType);
        return context.TypeSystem.ClrDefinitionOf(nullableType) ?? targetType;
    }

    /// <summary>The type of an <c>await</c> is the awaiter's <c>GetResult()</c>.
    /// A non-awaitable operand, including one whose awaiter has no <c>IsCompleted</c>
    /// and no completion method, resolves to null.</summary>
    private static ITypeDefinition? ResolveAwaitType(AnalysisContext context, Await await) {
        var operandType = ResolveNodeType(context, await.Operand);
        if (operandType is null)
            return null;

        var binding = AwaitPattern.TryBind(operandType);
        if (binding is null)
            return null;

        var result = binding.GetResult.ReturnType;
        if (result == typeof(void))
            return context.TypeSystem.ClrDefinitionOf(typeof(void));
        return context.TypeSystem.ClrDefinitionOf(result);
    }

    private static ITypeDefinition? ResolveForEachLoopType(
        AnalysisContext context,
        ForEachLoop foreachLoop) {
        var collectionType = ResolveNodeType(context, foreachLoop.Collection);
        ITypeDefinition? elementType = null;
        if (foreachLoop.Collection is Member member
            && context.GetResolvedMember(member) is AstPropertyDefinition astProp) {
            elementType = astProp.TryGetCollectionElementType();
        }
        elementType ??= collectionType is null ? null : context.TypeSystem.ElementType(collectionType);

        // Publish the element type so the compatibility check and the emitter agree on it.
        context.SetMetadata(foreachLoop, new ForEachElementTypeMetadata(elementType));

        // A declared loop type wins over the element type (`foreach (double d in ints)`).
        ITypeDefinition? declaredType = null;
        if (foreachLoop.DeclaredType is not null) {
            declaredType = ResolveNodeType(context, foreachLoop.DeclaredType);
            if (declaredType is null)
                return context.TypeSystem.ClrDefinitionOf(typeof(void));
            context.SetResolvedType(foreachLoop.DeclaredType, declaredType);
        }

        var loopType = declaredType ?? elementType;
        if (loopType != null)
            context.SetResolvedType(foreachLoop.LoopVariable, loopType);

        return context.TypeSystem.ClrDefinitionOf(typeof(void));
    }

    private static ITypeDefinition? ResolveThisReferenceType(AnalysisContext context, ThisReference thisReference) =>
        context.GetResolvedType(thisReference);

    /// <summary>A cast's resolved type is its target; its operand is resolved first so a constant target
    /// evaluation reads the operand's member/cast resolution metadata in the same pre-order visit.</summary>
    private static ITypeDefinition? ResolveCastType(AnalysisContext context, TypeCast cast) {
        ResolveNodeType(context, cast.Operand);
        return ResolveNodeType(context, cast.TargetTypeReference);
    }

    /// <summary>
    /// The result type of an arithmetic, bitwise or shift operator is the type provider's operator for the operands with
    /// their nullable unwrapped; a nullable operand lifts a value-type result to <c>Nullable&lt;R&gt;</c>. A pair the
    /// provider defines no operator for has no type: the pass invents none. The lifting stays here until T-06 states it in
    /// the provider. A non-negative signed constant beside a <c>ulong</c> or <c>nuint</c> is judged by T-18's shared
    /// <see cref="ConstantOperandRule"/> (T-26 removes it), and enum bitwise by <see cref="EnumBitwiseRule"/> (T-29).
    /// </summary>
    private static ITypeDefinition? ResolveOperatorResultType(
        AnalysisContext context, OperatorKind kind, Node left, Node right) {
        return LiftedOperatorResult(context, kind, left, right, ResolveNodeType(context, left), ResolveNodeType(context, right));
    }

    /// <summary>The result type of a unary minus or complement: the provider's operator for the operand, lifted as above.</summary>
    private static ITypeDefinition? ResolveUnaryResultType(AnalysisContext context, OperatorKind kind, Node operand) {
        if (ResolveNodeType(context, operand) is not { } operandType)
            return null;
        var underlying = PeelNullable(context, operandType);
        var result = context.TypeSystem.Operator(kind, underlying, null)?.ResultTypeDefinition ?? EnumBitwiseRule.Of(kind, underlying, null);
        return result is null ? null : Lift(context, result, IsNullableType(operandType));
    }

    /// <summary>The operator's result for two already-resolved operand types; callers resolve each operand once, since
    /// a deep chain must not re-resolve its subtree per parent.</summary>
    private static ITypeDefinition? LiftedOperatorResult(
        AnalysisContext context, OperatorKind kind, Node left, Node right,
        ITypeDefinition? leftType, ITypeDefinition? rightType) {
        if (leftType == null || rightType == null)
            return null;

        bool lift = IsNullableType(leftType) || IsNullableType(rightType);
        var leftUnderlying = PeelNullable(context, leftType);
        var rightUnderlying = PeelNullable(context, rightType);

        ITypeDefinition? result;
        if (ConstantOperandRule.Applies(kind, context.GetEffectiveNode(left), leftType.GetRuntimeType(),
                context.GetEffectiveNode(right), rightType.GetRuntimeType())) {
            var native = leftUnderlying.GetRuntimeType() == typeof(nuint) || rightUnderlying.GetRuntimeType() == typeof(nuint)
                || context.GetEffectiveNode(left) is Constant { Value: nuint } || context.GetEffectiveNode(right) is Constant { Value: nuint };
            result = context.TypeSystem.ClrDefinitionOf(native ? typeof(nuint) : typeof(ulong));
        }
        else if (DateOffsetRule.Applies(context.TypeSystem, kind, leftType, rightType))
            result = leftUnderlying;
        else if (ConstantNumericPromotion.Applies(kind)
            && ConstantNumericPromotion.TryUnsignedResult(
                context.TypeSystem,
                leftUnderlying, ConstantPromotionValue(context, left),
                rightUnderlying, ConstantPromotionValue(context, right),
                out var unsignedType))
            result = unsignedType;
        else
            result = context.TypeSystem.Operator(kind, leftUnderlying, rightUnderlying)?.ResultTypeDefinition ?? EnumBitwiseRule.Of(kind, leftUnderlying, rightUnderlying);
        return result is null ? null : Lift(context, result, lift);
    }

    private static object? ConstantPromotionValue(AnalysisContext context, Node node) =>
        ConstantFoldingPass.EvaluateConstant(context, node);

    private static ITypeDefinition Lift(AnalysisContext context, ITypeDefinition result, bool lift) {
        if (!lift || result.GetRuntimeType() is not { IsValueType: true } runtime
            || Nullable.GetUnderlyingType(runtime) is not null)
            return result;
        return context.TypeSystem.ClrDefinitionOf(typeof(Nullable<>).MakeGenericType(runtime))
            ?? result;
    }

    private static bool IsNullableType(ITypeDefinition type) =>
        type.GetRuntimeType() is { } runtime && Nullable.GetUnderlyingType(runtime) is not null;

    private static ITypeDefinition PeelNullable(AnalysisContext context, ITypeDefinition type) {
        if (type.GetRuntimeType() is not { } runtime
            || Nullable.GetUnderlyingType(runtime) is not { } underlying)
            return type;
        return context.TypeSystem.ClrDefinitionOf(underlying) ?? type;
    }

    /// <summary>A value-type optional is <c>Nullable&lt;T&gt;</c>. A reference optional
    /// stays the reference: null is already its absent value.</summary>
    private static ITypeDefinition? ResolveOptionalType(
        AnalysisContext context, OptionalTypeReference optional) {
        var inner = ResolveNodeType(context, optional.InnerType);
        if (inner?.GetRuntimeType() is not { IsValueType: true } runtime
            || Nullable.GetUnderlyingType(runtime) is not null)
            return inner;
        return context.TypeSystem.ClrDefinitionOf(typeof(Nullable<>).MakeGenericType(runtime));
    }

    private static ITypeDefinition? ResolveMemberAccessType(
        AnalysisContext context,
        Member memberAccess) {
        var isBaseAccess = memberAccess.Value is BaseConstructorInvocationNode;
        var instanceType = ResolveNodeType(context, memberAccess.Value);
        if (instanceType == null) {
            // A dotted CLR type name (`System.String`, `System.Threading.Tasks.Task`) is
            // folded as a member chain over an identifier. Resolve the dotted name; on a
            // CLR type hit, rewrite this node to the type so the access above it is a
            // static member access.
            // A bound root wins even when its projected type is null (an untyped
            // parameter): do not steal the name for a CLR type. Only an unbound
            // spine is a type name.
            if (DottedTypeNames.TryGetSpine(memberAccess, out _, out var rootVariable)
                && context.GetMetadata<VariableAnalysisMetadata>(rootVariable) is { } bindingMetadata
                && (bindingMetadata.VariableReferences.ContainsKey(rootVariable)
                    || bindingMetadata.ParameterReferences.ContainsKey(rootVariable)))
                return null;
            if (DottedTypeNames.TryResolveType(context, memberAccess, out var clr)) {
                // Rewrite this member node to the type; the access above it becomes a
                // static member access (the emitter follows the replacement).
                var typeRef = new TypeDefinitionReference(clr);
                context.SetNodeReplacement(memberAccess, typeRef);
                context.SetResolvedType(memberAccess, clr);
                return clr;
            }
            return null;
        }

        // A constructor is a member (#998 T11) named after its type, but member access never reaches one.
        ITypeMember? member;
        if (isBaseAccess) {
            member = FindBaseMember(instanceType, memberAccess.MemberName);
            if (member is null) {
                var objectType = ObjectDefinition(context);
                member = objectType?.Members.WithName(memberAccess.MemberName)
                    .FirstOrDefault(static m => m is not ITypeConstructor);
                if (member is not null && objectType is not null)
                    instanceType = objectType;
            }
        }
        else {
            member = instanceType.Members.WithName(memberAccess.MemberName)
                .FirstOrDefault(static m => m is not ITypeConstructor);
        }
        if (member is null)
            context.ReportError(memberAccess, $"Type '{instanceType.Name}' does not contain a member named '{memberAccess.MemberName}'.");
        else
            context.SetResolvedMember(memberAccess, member);
        if (member?.MemberTypeDefinition is not { } memberType)
            return null;
        var syntaxType = member switch {
            AstFieldDefinition field => field.Definition.FieldType,
            AstPropertyDefinition property => property.Definition.MemberType,
            AstMethodDefinition method => method.DefinitionNode.ReturnType,
            _ => null
        };
        return EraseSyntaxType(context, syntaxType, memberType);
    }

    private static ITypeDefinition? ResolveMethodInvocationType(
        AnalysisContext context,
        Invoke invoke) {
        // Resolve the target type through the method reference so the semantic
        // resolver can look it up by name when FindMatchingMethodOverloads is called.
        if (invoke.Delegate is Member memberAccess) {
            var targetType = ResolveNodeType(context, memberAccess.Value);
            if (targetType != null) {
                context.SetResolvedType(memberAccess.Value, targetType);
            }
        }
        else if (invoke.Delegate is Lambda lambda) {
            BindLambdaArguments(context, lambda, invoke.Arguments);
            NoteProducedLambda(context, invoke, lambda.Body);
            return ResolveNodeType(context, lambda.Body);
        }
        else if (invoke.Delegate is Variable or Parameter) {
            if (StoredLambdaBinding.TryGet(context, invoke.Delegate, out var stored)
                && stored is not null) {
                BindLambdaArguments(context, stored.Lambda, invoke.Arguments);
                NoteProducedLambda(context, invoke, stored.Lambda.Body);
                return ResolveNodeType(context, stored.Lambda.Body);
            }
            var calleeType = ResolveNodeType(context, invoke.Delegate);
            if (calleeType is not null)
                return calleeType;
        }

        foreach (var argument in invoke.Arguments) {
            var argumentType = ResolveNodeType(context, argument);
            if (argumentType != null) {
                context.SetResolvedType(argument, argumentType);
            }
        }

        var method = MethodInvocationSemanticResolver.ResolveMethod(context, invoke);
        if (method is not null) {
            context.SetResolvedMember(invoke, method);
            if (method.DeclaringTypeDefinition is AstCollectionTypeDefinition { Kind: CollectionKind.Set }) {
                foreach (var argument in invoke.Arguments) {
                    var argumentType = ResolveNodeType(context, argument);
                    if (RecordFlowAnalysis.IsRecordFlowType(argumentType, context))
                        context.ReportError(argument,
                            $"a record-typed value cannot cross into a HashSet on the VM ({method.Name}).");
                }
            }
            var parameters = method.Parameters.ToArray();
            for (var i = 0; i < invoke.Arguments.Length && i < parameters.Length; i++) {
                if (MethodInvocationSemanticResolver.IsOutParameter(method, i)
                    && invoke.Arguments[i] is Variable outVariable
                    && context.GetResolvedType(outVariable) is null) {
                    context.SetResolvedType(outVariable, parameters[i].ParameterTypeDefinition);
                }
            }
        }
        if (method is null)
            return null;
        return EraseSyntaxType(
            context,
            method is AstMethodDefinition astMethod ? astMethod.DefinitionNode.ReturnType : null,
            method.MemberTypeDefinition);
    }

    private static ITypeDefinition? ResolveWithExpressionType(
        AnalysisContext context, WithExpression withExpression) {
        var targetType = ResolveNodeType(context, withExpression.Target);
        if (targetType is null)
            return null;
        context.SetResolvedType(withExpression.Target, targetType);
        if (targetType is not AstTypeDefinition { Form: TypeDeclarationForm.Record } recordType) {
            context.ReportError(withExpression,
                "'with' expression requires a record type.");
            return targetType;
        }
        var members = new Dictionary<string, ITypeMember>(StringComparer.Ordinal);
        foreach (var assignment in withExpression.Assignments) {
            var valueType = ResolveNodeType(context, assignment.Value);
            if (valueType is not null)
                context.SetResolvedType(assignment.Value, valueType);
            ITypeMember? member = recordType.Properties.OfType<AstPropertyDefinition>()
                .FirstOrDefault(p => !p.IsStatic && string.Equals(p.Name, assignment.Name, StringComparison.Ordinal));
            if (member is null)
                member = recordType.Fields.FirstOrDefault(f => !f.IsStatic && string.Equals(f.Name, assignment.Name, StringComparison.Ordinal));
            if (member is null) {
                context.ReportError(withExpression,
                    $"record '{recordType.Name}' has no initializable member named '{assignment.Name}'.");
                continue;
            }
            var writable = member switch {
                AstPropertyDefinition property => property.AccessModifier == AccessModifier.Public
                    && (property.Definition.Setter?.Body is null)
                    && (property.Definition.Setter is not null || property.Definition.Initializer is not null),
                AstFieldDefinition field => field.AccessModifier == AccessModifier.Public
                    && !field.Definition.IsReadOnly && !field.Definition.IsConst,
                _ => false,
            };
            if (!writable) {
                context.ReportError(withExpression,
                    $"member '{recordType.Name}.{assignment.Name}' cannot be set in a 'with' expression.");
                continue;
            }
            if (valueType is not null) {
                var destination = member.MemberTypeDefinition;
                if (assignment.Value is Constant { Value: null }) {
                    if (!SyntaxTypeCompatibilityAnalyzer.AcceptsNull(destination))
                        context.ReportError(withExpression,
                            $"cannot assign 'null' to '{member.Name}' in a 'with' expression.");
                }
                else if (!context.TypeSystem.IsSame(destination, valueType)
                    && !context.TypeSystem.IsAssignableWithoutConversion(destination, valueType)
                    && context.TypeSystem.Conversion(valueType, destination) is not { Kind: ConversionOperatorKind.Implicit }) {
                    context.ReportError(withExpression,
                        $"cannot assign '{valueType.Name}' to '{member.Name}' in a 'with' expression.");
                }
            }
            members[assignment.Name] = member;
        }
        context.SetMetadata(withExpression, new WithExpressionMembersMetadata(members));
        return targetType;
    }

    private static ITypeDefinition? ResolveConstructorInvocationType(
        AnalysisContext context,
        New @new) {
        var targetType = ResolveNodeType(context, @new.Type);
        if (targetType != null) {
            context.SetResolvedType(@new.Type, targetType);
        }

        foreach (var argument in @new.Arguments) {
            var argumentType = ResolveNodeType(context, argument);
            if (argumentType != null) {
                context.SetResolvedType(argument, argumentType);
            }
        }

        var constructor = ConstructorInvocationSemanticResolver.ResolveConstructor(context, @new);
        if (constructor is not null) {
            context.SetResolvedMember(@new, constructor);
            if (constructor is AstConstructorDefinition astConstructor
                && astConstructor.Definition.Parameters is { } syntaxParameters) {
                var parameters = astConstructor.Parameters.ToArray();
                for (var i = 0; i < @new.Arguments.Length && i < syntaxParameters.Count && i < parameters.Length; i++) {
                    if (syntaxParameters[i].Modifier == ParameterModifier.Out
                        && @new.Arguments[i] is Variable { IsOut: true } outVariable
                        && context.GetResolvedType(outVariable) is null)
                        context.SetResolvedType(outVariable, parameters[i].ParameterTypeDefinition);
                }
            }
        }
        return constructor?.MemberTypeDefinition ?? targetType;
    }

    private static ITypeDefinition? ResolveBaseConstructorInvocation(
        AnalysisContext context, BaseConstructorInvocationNode baseInvocation) {
        var baseType = ResolveBaseType(context);
        foreach (var argument in baseInvocation.Arguments) {
            var argumentType = ResolveNodeType(context, argument);
            if (argumentType is not null)
                context.SetResolvedType(argument, argumentType);
        }
        var constructor = ConstructorInvocationSemanticResolver.ResolveConstructor(
            context, baseType, baseInvocation.Arguments, baseInvocation);
        if (constructor is not null)
            context.SetResolvedMember(baseInvocation, constructor);
        return baseType;
    }

    private static ITypeDefinition? ResolveNewArrayType(AnalysisContext context, NewArray newArr) {
        var elemType = ResolveNodeType(context, newArr.ElementType);
        var lengthType = ResolveNodeType(context, newArr.Length);
        if (elemType is Introspection.CommonLanguageRuntime.ClrTypeDefinition elemClr)
            return context.TypeSystem.ClrDefinitionOf(elemClr.RuntimeType.MakeArrayType());
        if (elemType is not null && elemType is not Introspection.CommonLanguageRuntime.ClrTypeDefinition)
            return AstTypeReferenceResolver.TryResolve(
                new CollectionTypeReference(newArr.ElementType, CollectionKind.Array),
                context.Layer, context.TypeSystem, CurrentEnclosing(context));
        if (elemType?.FullName is { } fn)
            return context.TypeSystem.Resolve(fn + "[]");
        return null;
    }

    private static ITypeDefinition? ResolveIndexAccessType(
        AnalysisContext context,
        IndexAccess indexAccess) {
        var instanceType = ResolveNodeType(context, indexAccess.Value);
        if (instanceType == null)
            return null;

        var argumentTypes = indexAccess.Arguments
            .Select(argument => ResolveNodeType(context, argument))
            .ToArray();

        // Also store the resolved indexer member (merged from MemberResolver)
        if (argumentTypes.All(static type => type is not null)) {
            var matchedIndexer = instanceType.FindMatchingIndexers(argumentTypes!, context.TypeSystem).FirstOrDefault();
            if (matchedIndexer is not null)
                context.SetResolvedMember(indexAccess, matchedIndexer);
            // An array's synthetic indexer takes Int32, but C# accepts any integral
            // index; fall back to the target's element type when no indexer signature matches.
            return instanceType.GetElementType(context.TypeSystem, argumentTypes!) ?? context.TypeSystem.ElementType(instanceType);
        }

        var fallbackIndexer = instanceType.Properties
            .FirstOrDefault(static property => property.Parameters is { } parameters && parameters.Any());
        if (fallbackIndexer is not null)
            context.SetResolvedMember(indexAccess, fallbackIndexer);
        return context.TypeSystem.ElementType(instanceType);
    }

    /// <summary>
    /// An assignment from <c>Method</c> whose declared return type is
    /// <c>DomainResult&lt;T&gt;</c> remembers <c>T</c> on the result variable.
    /// </summary>
    private static void NoteDomainResultValue(AnalysisContext context, Assignment assignment) {
        if (assignment.Destination is not Variable variable)
            return;
        if (assignment.Value is not Invoke invoke)
            return;
        if (context.GetResolvedMember(invoke) is not AstMethodDefinition method)
            return;
        if (method.DefinitionNode.ReturnType is not NamedTypeReference {
            TypeName: "DomainResult",
            TypeArguments: [var typeArgument]
        })
            return;
        var closed = ResolveNodeType(context, typeArgument);
        if (closed is not null)
            context.SetMetadata(variable, new DomainResultValueMetadata(closed));
    }

    /// <summary>
    /// <c>result.Value</c> after a <c>DomainResult&lt;T&gt;</c> call is <c>T</c>,
    /// so members of <c>T</c> resolve. The CLR property stays <c>object</c>.
    /// </summary>
    private static ITypeDefinition? DomainResultValueType(AnalysisContext context, Node value) {
        if (value is not Member { MemberName: "Value", Value: Variable result })
            return null;
        return context.GetMetadata<DomainResultValueMetadata>(result)?.Type;
    }

    /// <summary>The declared type a member assignment writes into, without reporting an error for a
    /// missing member (the member's own traversal does that). Used to target-type the assigned
    /// conditional expression.</summary>
    private static ITypeDefinition? MemberTypeForAssignmentTarget(AnalysisContext context, Member member) {
        var instanceType = context.GetResolvedType(member.Value) ?? ResolveNodeType(context, member.Value);
        if (instanceType is null)
            return null;
        var resolved = instanceType.Members.WithName(member.MemberName)
            .FirstOrDefault(static candidate => candidate is not ITypeConstructor);
        if (resolved?.MemberTypeDefinition is not { } memberType)
            return null;
        var syntaxType = resolved switch {
            AstFieldDefinition field => field.Definition.FieldType,
            AstPropertyDefinition property => property.Definition.MemberType,
            AstMethodDefinition method => method.DefinitionNode.ReturnType,
            _ => null
        };
        return EraseSyntaxType(context, syntaxType, memberType);
    }

    private static ITypeDefinition? ResolveAssignmentType(
        AnalysisContext context,
        Assignment assignment) {
        var valueType = ResolveNodeType(context, assignment.Value);
        NoteDomainResultValue(context, assignment);
        valueType = DomainResultValueType(context, assignment.Value) ?? valueType;

        if (assignment.Destination is Variable variable) {
            // A write to a bound local takes the declaration's type; the use projects
            // through the binding. Only the declaration's own initializer stamps the
            // declared shape.
            // The declaration's type is its initializer's type. A later write to the
            // same binding projects through the resolved declaration; it must not
            // overwrite the declared shape with the value it happens to store.
            if (valueType != null && ReferenceEquals(StoredLambdaBinding.BindingOf(context, variable), variable)
                && context.GetResolvedType(variable) is null)
                context.SetResolvedType(variable, valueType);
            // The shape and its quotability live on the binding, never on this write's
            // destination node. A closure produced or copied by the value keeps the
            // shape for the delegate adapter but is not the AST at this position.
            var binding = StoredLambdaBinding.BindingOf(context, variable);
            var declarationType = context.GetResolvedType(variable)
                ?? TypeAndMemberResolver.ResolveNodeType(context, variable);
            if (LambdaValueOf(context, assignment.Value, declarationType) is { } assignedLambda) {
                context.SetMetadata(binding, new StoredLambdaMetadata(assignedLambda));
            }
            else if (StoredLambdaBinding.TryGet(context, assignment.Value, out var produced)
                && produced is not null) {
                context.SetMetadata(binding, produced);
                context.SetMetadata(binding, new UnquotableStoredLambdaMetadata());
            }
            else if (context.GetMetadata<UnquotableStoredLambdaMetadata>(binding) is null) {
                context.Metadata.Remove<StoredLambdaMetadata>(binding);
            }
        }

        return valueType;
    }

    private static ITypeDefinition? ResolveBlockType(
        AnalysisContext context,
        Block block) {
        // Direct indexed access over block.Nodes and Variables (per AggregateChildren/direct precedent from SideEffect for position-dependent/wide fanout like blocks; avoids LINQ allocs/enumerators).
        var nodes = block.Nodes;
        int n = nodes.Count;
        foreach (var variable in block.Variables) {
            if (variable is not Variable v) continue;
            ITypeDefinition? resolved = null;
            Node? initializer = null;
            for (int i = 0; i < n; i++) {
                if (nodes[i] is Assignment a && ReferenceEquals(a.Destination, v)) {
                    resolved = ResolveNodeType(context, a.Value);
                    NoteDomainResultValue(context, a);
                    resolved = DomainResultValueType(context, a.Value) ?? resolved;
                    initializer = a.Value;
                    break;
                }
            }
            if (resolved != null)
                context.SetResolvedType(v, resolved);
            if (initializer is not null)
                StampConstLocal(context, v, initializer, resolved);
            // A stored lambda's shape and its quotability both live on the
            // declaration; each use projects through the binding.
            ApplyStoredLambdaBinding(context, block, v);
        }

        if (n == 0) return null;
        return ResolveYieldType(context, block);
    }

    private static ITypeDefinition? ResolveYieldType(AnalysisContext context, Node body) {
        if (body is not Block block)
            return ResolveNodeType(context, body);
        if (block.Nodes.Count == 0)
            return null;
        // A dominating valued return is what the emitter leaves, even when a later
        // non-void tail is unreachable. Prefer the unconditional return itself over
        // the first return found in preorder (an earlier if-branch).
        var dominantReturn = DominatingReturnValue(context, block);
        if (dominantReturn is not null)
            return ResolveNodeType(context, dominantReturn);
        var fromReturn = FindValuedReturnType(context, block);
        var last = block.Nodes[^1];
        if (last is Variable tail && context.GetResolvedType(tail) is null) {
            var declaration = DeclarationOf(context, tail);
            if (context.GetResolvedType(declaration) is null
                && FindAssignmentType(context, block, declaration) is { } tailType) {
                context.SetResolvedType(declaration, tailType);
                context.SetResolvedType(tail, tailType);
            }
        }
        var lastType = ResolveNodeType(context, last);
        if (lastType is not null && !IsVoidYieldNode(last))
            return lastType;
        if (fromReturn is not null)
            return fromReturn;
        // A statement tail yields nothing; the block is a statement, not a value.
        return IsVoidYieldNode(last)
            ? context.TypeSystem.ClrDefinitionOf(typeof(void))
            : lastType;
    }

    /// <summary>A block tail that reads a variable declared outside the block takes
    /// its type from the first assignment in the block, including one inside a
    /// nested statement. That assignment is a child, analyzed after the block's
    /// yield under the pre-order pass, so resolve it here or the yield is unresolved.
    /// Nested lambda bodies are a different scope and are not searched.</summary>
    private static ITypeDefinition? FindAssignmentType(
        AnalysisContext context, Node? node, Variable declaration) {
        if (node is null or Lambda)
            return null;
        if (node is Assignment { Destination: Variable destination } assignment
            && ReferenceEquals(DeclarationOf(context, destination), declaration)) {
            var valueType = ResolveNodeType(context, assignment.Value);
            if (valueType is not null && valueType.GetRuntimeType() != typeof(void))
                return valueType;
        }
        foreach (var child in node.Children) {
            if (FindAssignmentType(context, child, declaration) is { } found)
                return found;
        }
        return null;
    }

    /// <summary>The declaration a variable node binds to; a declaration binds to
    /// itself.</summary>
    private static Variable DeclarationOf(AnalysisContext context, Variable variable) {
        if (context.GetMetadata<VariableAnalysisMetadata>(variable) is { } metadata
            && metadata.VariableReferences.TryGetValue(variable, out var declaration)
            && declaration is not null)
            return declaration;
        return variable;
    }

    /// <summary>The value of the return that always yields from this block: an
    /// unconditional valued return, or a return inside an <c>if (true)</c> branch.
    /// Null when no return dominates.</summary>
    private static Node? DominatingReturnValue(AnalysisContext context, Node? node) {
        switch (node) {
            case null:
                return null;
            case Return { Value: { } value }:
                return value;
            case Block block:
                foreach (var statement in block.Nodes) {
                    if (DominatingReturnValue(context, statement) is { } fromStatement)
                        return fromStatement;
                }
                return null;
            case TryCatchFinally { TryBlock: { } tryBlock }:
                return DominatingReturnValue(context, tryBlock);
            case IfStatement ifStatement:
                return DominatingReturnValue(context, ifStatement);
            default:
                return null;
        }
    }

    /// <summary>The return that always yields from an <c>if</c>: <c>if (true)</c> yields
    /// its then-branch, and a two-armed <c>if</c> yields only when both arms do.</summary>
    private static Node? DominatingReturnValue(AnalysisContext context, IfStatement ifStatement) {
        if (ifStatement.Condition is Constant { Value: true })
            return DominatingReturnValue(context, ifStatement.ThenBranch);
        if (ifStatement.Condition is Constant { Value: false })
            return DominatingReturnValue(context, ifStatement.ElseBranch);
        if (ifStatement.ElseBranch is null)
            return null;
        var then = DominatingReturnValue(context, ifStatement.ThenBranch);
        var otherwise = DominatingReturnValue(context, ifStatement.ElseBranch);
        if (then is null || otherwise is null)
            return null;
        // Both arms yield; only one value type can describe the block, so the arms
        // must agree. Differing arms have no single type.
        var thenType = ResolveNodeType(context, then)?.GetRuntimeType();
        var elseType = ResolveNodeType(context, otherwise)?.GetRuntimeType();
        return Equals(thenType, elseType) ? then : null;
    }

    /// <summary>#805: a switch's value is its arms', so its type is the arms' common type (decimal
    /// over long, long over int), lifted when any arm is nullable. The old answer — the first case
    /// body's type — left a default of another shape stored as a raw word and read as the first
    /// arm's type. Arms with no common type keep the first one; a statement switch that merely
    /// discards mixed bodies is legal, and its value is never read.</summary>
    private static ITypeDefinition? ResolveSwitchType(AnalysisContext context, SwitchStatement swt) {
        var arms = new List<ITypeDefinition>();
        foreach (var c in swt.Cases)
            if (ResolveNodeType(context, c.Body) is { } body)
                arms.Add(body);
        if (swt.DefaultCase is not null && ResolveNodeType(context, swt.DefaultCase) is { } fallback)
            arms.Add(fallback);
        if (arms.Count == 0)
            return null;
        bool lift = arms.Any(IsNullableType);
        var peeled = arms.Select(arm => PeelNullable(context, arm)).ToList();
        var common = peeled.GetCommonType(context.TypeSystem);
        return common is null ? arms[0] : Lift(context, common, lift);
    }

    /// <summary>A coalesce's type for a nullable left operand <c>A</c> (C# §12.15): a right
    /// operand that converts implicitly to <c>A0</c> yields <c>A0</c>; a nullable right operand
    /// that converts implicitly to <c>A</c> yields <c>A</c>; otherwise the right operand's own type.</summary>
    private static ITypeDefinition? ResolveCoalesceType(AnalysisContext context, Coalesce coal) {
        var right = ResolveNodeType(context, coal.RightHandValue);
        var left = ResolveNodeType(context, coal.LeftHandValue);
        if (right is null || left is null || !IsNullableType(left))
            return right ?? left;
        var underlying = PeelNullable(context, left);
        if (IsNullableType(right))
            return ConvertsImplicitlyTo(context, right, left)
                || ConvertsImplicitlyTo(context, PeelNullable(context, right), underlying)
                ? left
                : right;
        var constant = ConstantFoldingPass.EvaluateConstant(context, coal.RightHandValue);
        if (ConvertsImplicitlyTo(context, right, underlying, constant))
            return underlying;
        if (ConvertsImplicitlyTo(context, underlying, right))
            return right;
        return right;
    }

    private static bool ConvertsImplicitlyTo(
        AnalysisContext context, ITypeDefinition source, ITypeDefinition destination, object? constant = null) =>
        ConversionRules.Classify(context.TypeSystem, source, destination, explicitAllowed: false, constant).Exists;

    private static bool SoundReturnArm(
        AnalysisContext context, Node? arm, ITypeDefinition? type, ITypeDefinition target) {
        if (arm is null) return false;
        if (arm is Constant { Value: null } or TypeCast { Operand: Constant { Value: null } })
            return SyntaxTypeCompatibilityAnalyzer.AcceptsNull(target);
        return type is not null
            && (TypeDefinitionExtensions.IsSameType(type, target)
                || ConvertsImplicitlyTo(context, type,
                    IsNullableType(target) ? PeelNullable(context, target) : target,
                    ConversionRules.ConstantValueOf(context, arm)));
    }

    private static ITypeDefinition? ResolveConditionalType(AnalysisContext context, Conditional cond) {
        var ifTrue = ResolveNodeType(context, cond.IfTrue);
        var ifFalse = ResolveNodeType(context, cond.IfFalse);
        if (context.GetMetadata<ReturnSlotMetadata>(cond) is { } slot
            && (slot.Typed || (SoundReturnArm(context, cond.IfTrue, ifTrue, slot.Type)
                && SoundReturnArm(context, cond.IfFalse, ifFalse, slot.Type)))) {
            context.SetMetadata(cond, slot with { Typed = true });
            return slot.Type;
        }
        var other = cond.IfTrue is Constant { Value: null } ? ifFalse
            : cond.IfFalse is Constant { Value: null } ? ifTrue : null;
        if (other is not null && SyntaxTypeCompatibilityAnalyzer.AcceptsNull(other)) {
            if (cond.IfTrue is Constant { Value: null }) ifTrue = other; else ifFalse = other;
            context.SetMetadata(cond, new ReturnSlotMetadata(other, Typed: true));
            return other;
        }
        // #803: C# lifts the conditional when one arm is T? and the other converts to T,
        // and the conditional's type is then T?. The tree does not state the lift, so
        // analysis names it here; without this the root was the non-nullable arm's type
        // and a null arm read back as a bare word.
        if (ifTrue is not null && ifFalse is not null && (IsNullableType(ifTrue) || IsNullableType(ifFalse))) {
            var truePeeled = PeelNullable(context, ifTrue);
            var falsePeeled = PeelNullable(context, ifFalse);
            var objectType = ObjectDefinition(context);
            var universalObject = objectType is not null
                && (TypeDefinitionExtensions.IsSameType(truePeeled, objectType)
                    || TypeDefinitionExtensions.IsSameType(falsePeeled, objectType));
            if (!universalObject
                && new[] { truePeeled, falsePeeled }.GetCommonType(context.TypeSystem) is { } common)
                return Lift(context, common, lift: true);
        }
        if (LiftedConditional(context, ifTrue, ifFalse) is { } lifted)
            return lifted;
        if (ifTrue is not null && ifTrue.GetRuntimeType() != typeof(void))
            return ifTrue;
        return ifFalse ?? ifTrue;
    }

    /// <summary>The nullable arm of a conditional whose other arm converts to its underlying
    /// type: the conditional's own type. Null when neither arm lifts the other.</summary>
    private static ITypeDefinition? LiftedConditional(
        AnalysisContext context, ITypeDefinition? first, ITypeDefinition? second) =>
        NullableArmOfConditional(context, first, second)
        ?? NullableArmOfConditional(context, second, first);

    private static ITypeDefinition? NullableArmOfConditional(
        AnalysisContext context, ITypeDefinition? nullableArm, ITypeDefinition? other) {
        if (nullableArm is null || other is null || !IsNullableType(nullableArm) || IsNullableType(other))
            return null;
        var underlying = PeelNullable(context, nullableArm);
        var converts = context.TypeSystem.IsAssignableWithoutConversion(underlying, other)
            || context.TypeSystem.Conversion(other, underlying) is { Kind: ConversionOperatorKind.Implicit };
        return converts ? nullableArm : null;
    }

    private static bool IsVoidYieldNode(Node node) =>
        node is Comment or IfStatement or WhileLoop or DoWhileLoop or ForLoop or ForEachLoop
            or UsingStatement or BreakStatement or ContinueStatement or GotoStatement
            or ThrowStatement or YieldStatement
        || node is Return { Value: null };

    private static ITypeDefinition? FindValuedReturnType(AnalysisContext context, Node node) {
        if (node is Lambda)
            return null;
        if (node is IfStatement ifStmt && ifStmt.Condition is Constant { Value: false })
            return ifStmt.ElseBranch is null ? null : FindValuedReturnType(context, ifStmt.ElseBranch);
        if (node is IfStatement ifTrue && ifTrue.Condition is Constant { Value: true })
            return FindValuedReturnType(context, ifTrue.ThenBranch);
        if (node is Return { Value: not null } ret)
            return ResolveNodeType(context, ret.Value);
        foreach (var child in node.Children) {
            var found = FindValuedReturnType(context, child);
            if (found is not null)
                return found;
        }
        return null;
    }

    /// <summary>A <see cref="Lambda"/> produces a closure, not the body result.
    /// Tag it as <c>Func&lt;…&gt;</c> / <c>Action&lt;…&gt;</c> from parameter types
    /// plus the body's yield type (what <c>Invoke</c> of that value returns).</summary>
    private static ITypeDefinition? ResolveLambdaType(AnalysisContext context, Lambda lambda) {
        MarkLambdaParameters(context, lambda);
        var paramClr = new Type[lambda.Parameters.Count];
        for (int i = 0; i < paramClr.Length; i++) {
            paramClr[i] = RuntimeTypeOf(context, lambda.Parameters[i]) ?? typeof(object);
        }
        var yieldType = ResolveYieldType(context, lambda.Body);
        var yieldClr = yieldType?.GetRuntimeType();
        return ClrDelegateTypes.TryOf(paramClr, yieldClr) switch {
            ClrDelegateType found => context.TypeSystem.ClrDefinitionOf(found.Value),
            ClrDelegateTypeUnavailable => ObjectDefinition(context),
        };
    }

    private static ITypeDefinition? ObjectDefinition(AnalysisContext context) =>
        context.TypeSystem.ClrDefinitionOf(typeof(object));

    private static ITypeDefinition? ResolveBaseType(AnalysisContext context) {
        var baseType = CurrentEnclosing(context)?.BaseType;
        return baseType is AstTypeDefinition { Form: TypeDeclarationForm.Record or TypeDeclarationForm.Class or TypeDeclarationForm.Struct }
            ? baseType
            : ObjectDefinition(context);
    }

    private static ITypeMember? FindBaseMember(ITypeDefinition? baseType, string name) {
        if (baseType is AstTypeDefinition ast) {
            for (var current = ast; current is not null; current = current.BaseType as AstTypeDefinition) {
                if (current.Form is not (TypeDeclarationForm.Record or TypeDeclarationForm.Class or TypeDeclarationForm.Struct))
                    break;
                var member = current.Members.WithName(name)
                    .FirstOrDefault(candidate => candidate is not ITypeConstructor
                        && candidate.DeclaringTypeDefinition is AstTypeDefinition declaring
                        && ReferenceEquals(declaring.Syntax, current.Syntax));
                if (member is not null)
                    return member;
            }
            return null;
        }
        return baseType?.Members.WithName(name).FirstOrDefault(static member => member is not ITypeConstructor);
    }

    private static Type? RuntimeTypeOf(AnalysisContext context, Node node) =>
        ResolveNodeType(context, node)?.GetRuntimeType()
        ?? context.GetResolvedType(node)?.GetRuntimeType();

    private static ITypeDefinition? ResolveParameterType(AnalysisContext context, Parameter parameter) {
        if (parameter.TypeReference is not null) {
            return ResolveNodeType(context, parameter.TypeReference);
        }

        // A use in a body carries no type reference; the bind pass linked it to the
        // declaration that does.
        var declaration = context.GetMetadata<ParameterBindingMetadata>(parameter)?.Declaration ?? parameter;
        if (declaration.TypeReference is { } declared)
            return ResolveNodeType(context, declared);

        // An untyped parameter is `object`: it compiles as object (AstParameterDefinition) and its frame slot holds a
        // handle. A lambda's untyped parameter is the exception: its type is the delegate's, settled where it converts.
        return context.GetMetadata<LambdaParameterMetadata>(declaration) is null
            ? context.TypeSystem.ClrDefinitionOf(typeof(object))
            : null;
    }

    /// <summary>Marks the parameters a lambda declares before any route resolves its body (the pass's own visit, a
    /// delegate position, an inline or stored invoke), so an untyped one is left to its delegate rather than <c>object</c>.</summary>
    private static void MarkLambdaParameters(AnalysisContext context, Lambda lambda) {
        foreach (var parameter in lambda.Parameters)
            context.SetMetadata(parameter, LambdaParameterMetadata.Instance);
    }

    /// <summary>Marks a parameter a lambda declares, so an untyped one is left to its delegate rather than <c>object</c>.</summary>
    private sealed record LambdaParameterMetadata : IAnalysisMetadata {
        public static readonly LambdaParameterMetadata Instance = new();
    }

    private static void BindLambdaArguments(
        AnalysisContext context, Lambda lambda, IReadOnlyList<Node> arguments) {
        MarkLambdaParameters(context, lambda);
        int n = Math.Min(lambda.Parameters.Count, arguments.Count);
        for (int i = 0; i < n; i++) {
            var arg = arguments[i];
            var param = lambda.Parameters[i];
            if (arg is Lambda argLambda)
                context.SetMetadata(param, new StoredLambdaMetadata(argLambda));
            else if (StoredLambdaBinding.TryGet(context, arg, out var produced)
                && produced is not null)
                context.SetMetadata(param, produced);
        }
    }

    private static void NoteProducedLambda(AnalysisContext context, Node invoke, Node body) {
        var value = YieldNode(context, body);
        if (value is Lambda lambda)
            context.SetMetadata(invoke, new StoredLambdaMetadata(lambda));
        else if (StoredLambdaBinding.TryGet(context, value, out var produced)
            && produced is not null)
            context.SetMetadata(invoke, produced);
    }

    internal static Node YieldNode(AnalysisContext context, Node body) {
        if (body is not Block block || block.Nodes.Count == 0)
            return body;
        // A dominating valued return is the node the emitter yields.
        if (DominatingReturnValue(context, block) is { } dominating)
            return dominating;
        var last = block.Nodes[^1];
        if (!IsVoidYieldNode(last))
            return last;
        var fromReturn = FindReturnValueNode(block);
        return fromReturn ?? last;
    }

    private static Node? FindReturnValueNode(Node node) {
        if (node is Lambda)
            return null;
        if (node is IfStatement ifStmt && ifStmt.Condition is Constant { Value: false })
            return ifStmt.ElseBranch is null ? null : FindReturnValueNode(ifStmt.ElseBranch);
        if (node is IfStatement ifTrue && ifTrue.Condition is Constant { Value: true })
            return FindReturnValueNode(ifTrue.ThenBranch);
        if (node is Return { Value: not null } ret)
            return ret.Value;
        foreach (var child in node.Children) {
            var found = FindReturnValueNode(child);
            if (found is not null)
                return found;
        }
        return null;
    }
}

/// <summary>The node holds or produces a stored <see cref="Lambda"/> (a delegate object).
/// Invoke uses the lambda body type; the binding itself is a reference.</summary>
internal sealed record StoredLambdaMetadata(Lambda Lambda) : IAnalysisMetadata;

/// <summary>Marks a binding whose lambda is reassigned or conditionally assigned. The
/// closure handle is still the value at a use, so delegate wrapping is sound, but the
/// AST is not that value, so an <c>Expression&lt;D&gt;</c> quote must fail closed.</summary>
internal sealed record UnquotableStoredLambdaMetadata : IAnalysisMetadata;

/// <summary>The one rule for reading a stored lambda off a node: metadata lives on the
/// binding the bind pass linked a use to, never on the use itself. A parameter binding
/// is never quotable — it has no write history to prove the AST is its value.</summary>
internal static class StoredLambdaBinding {
    /// <summary>True for delegate types the runtime adapter can invoke.</summary>
    public static bool IsDelegateType(ITypeDefinition? definition) =>
        definition is not null
        && definition.Methods.Any(static method => string.Equals(method.Name, "Invoke", StringComparison.Ordinal))
        && definition.BaseType?.BaseType?.Name == "Delegate";

    /// <summary>Peel only null-forgiving and casts to the same delegate type as the
    /// binding or outer cast; a cast to object, Delegate or any other type stops.</summary>
    public static Node Unwrap(AnalysisContext context, Node value, ITypeDefinition? targetType) =>
        UnwrapCore(value, targetType, node => context.GetResolvedType(node) ?? TypeAndMemberResolver.ResolveNodeType(context, node));

    /// <summary>Peel null-forgiving and same-delegate-type casts through analysis metadata.</summary>
    public static Node Unwrap(INodeMetadataProvider provider, Node value, ITypeDefinition? targetType) =>
        UnwrapCore(value, targetType, node => provider.GetResolvedType(node));

    private static Node UnwrapCore(
        Node value, ITypeDefinition? targetType, Func<Node, ITypeDefinition?> typeOf) {
        var required = targetType;
        while (true) {
            if (value is NullForgiving { Operand: { } operand }) {
                value = operand;
                continue;
            }
            if (value is TypeCast { Operand: { } castOperand } cast) {
                var castType = typeOf(cast) ?? typeOf(cast.TargetTypeReference);
                if (castType is null || !IsDelegateType(castType))
                    return value;
                if (required is null)
                    required = castType;
                else if (!TypeDefinitionExtensions.IsSameType(required, castType))
                    return value;
                value = castOperand;
                continue;
            }
            return value;
        }
    }

    /// <summary>The declaration a node is bound to: a use projects through the bind
    /// pass; a declaration, parameter, or any other node is its own binding. A cast is
    /// transparent only when its target and operand resolve to the same delegate type.</summary>
    public static Node BindingOf(AnalysisContext context, Node node) =>
        BindingOfCore(context, node, value => context.GetResolvedType(value) ?? TypeAndMemberResolver.ResolveNodeType(context, value));

    /// <summary>The declaration a node is bound to through stored analysis metadata.</summary>
    public static Node BindingOf(INodeMetadataProvider provider, Node node) =>
        BindingOfCore(provider, node, value => provider.GetResolvedType(value));

    private static Node BindingOfCore(
        INodeMetadataProvider provider, Node node, Func<Node, ITypeDefinition?> typeOf) {
        while (true) {
            if (node is NullForgiving { Operand: { } operand }) {
                node = operand;
                continue;
            }
            if (node is TypeCast { Operand: { } castOperand } cast) {
                var targetType = typeOf(cast) ?? typeOf(cast.TargetTypeReference);
                var operandType = typeOf(castOperand);
                if (targetType is not null && operandType is not null
                    && IsDelegateType(targetType) && IsDelegateType(operandType)
                    && TypeDefinitionExtensions.IsSameType(targetType, operandType)) {
                    node = castOperand;
                    continue;
                }
                return cast;
            }
            break;
        }
        if (node is not Variable use)
            return node;
        if (provider.GetMetadata<VariableAnalysisMetadata>(use) is not { } metadata)
            return use;
        if (metadata.VariableReferences.TryGetValue(use, out var declaration)
            && declaration is not null
            && !ReferenceEquals(declaration, use))
            return declaration;
        if (metadata.ParameterReferences.TryGetValue(use, out var parameter))
            return parameter;
        return use;
    }

    /// <summary>True when the node holds a stored module lambda. Quotable only when the
    /// binding is a local declaration whose AST really is that lambda.</summary>
    public static bool TryGet(
        AnalysisContext context, Node node, out StoredLambdaMetadata? stored) {
        var binding = BindingOf(context, node);
        stored = context.GetMetadata<StoredLambdaMetadata>(binding);
        return stored is not null;
    }

    /// <summary>True when the metadata node holds a stored module lambda.</summary>
    public static bool TryGet(
        INodeMetadataProvider provider, Node node, out StoredLambdaMetadata? stored) {
        var binding = BindingOf(provider, node);
        stored = provider.GetMetadata<StoredLambdaMetadata>(binding);
        return stored is not null;
    }

    /// <summary>True when the node's stored lambda is the AST value at that position,
    /// so an <c>Expression&lt;D&gt;</c> can quote it. Only a local declaration qualifies:
    /// a parameter has no write history, and a produced closure is a call result.</summary>
    public static bool IsQuotable(INodeMetadataProvider provider, Node node) {
        var binding = BindingOf(provider, node);
        return binding is Variable
            && provider.GetMetadata<StoredLambdaMetadata>(binding) is not null
            && provider.GetMetadata<UnquotableStoredLambdaMetadata>(binding) is null;
    }
}

/// <summary>
/// <c>DomainResult&lt;T&gt;</c> declared on an AST method. On the wrapped provider stack
/// closing that name erases to <c>DomainResult&lt;object&gt;</c>, whose <c>Value</c> is
/// object. The variable that received the call still carries <c>T</c>.
/// </summary>
internal sealed record DomainResultValueMetadata(ITypeDefinition Type) : IAnalysisMetadata;

/// <summary>The record members each clause of a <see cref="WithExpression"/> sets.</summary>
internal sealed record WithExpressionMembersMetadata(IReadOnlyDictionary<string, ITypeMember> Members) : IAnalysisMetadata;

public static class TypeResolutionMetadataExtensions {
    private sealed record TypeResolutionMetadata : IAnalysisMetadata {
        public ITypeDefinition? ResolvedTypeDefinition { get; set; }
    };

    extension(AnalyzerBuilder builder) {
        public AnalyzerBuilder UseTypeAndMemberResolver() {
            builder.AddAnalyzer(new TypeAndMemberResolver());
            return builder;
        }
    }

    extension(AnalysisContext context) {
        public void SetResolvedType(Node node, ITypeDefinition type) {
            var metadata = context.GetOrAddMetadata(node, static () => new TypeResolutionMetadata());
            metadata.ResolvedTypeDefinition = type;
        }
    }

    extension(INodeMetadataProvider typedMetadataProvider) {
        public ITypeDefinition? GetResolvedType(Node node) {
            return typedMetadataProvider.GetMetadata<TypeResolutionMetadata>(node)?.ResolvedTypeDefinition;
        }
    }
}

// ── Shared resolvers (used by TypeAndMemberResolver) ──

/// <summary>Whether analysis resolved an invoke through a <c>params</c> parameter's expanded form.</summary>
internal sealed record ParamsExpansionMetadata(bool Expanded) : IAnalysisMetadata;

internal static class MethodInvocationSemanticResolver {
    public static ITypeMethod? ResolveMethod(AnalysisContext context, Invoke methodInv) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(methodInv);

        if (methodInv.Delegate is not Member memberAccess)
            return null;

        var targetType = context.GetResolvedType(memberAccess.Value);
        if (targetType == null)
            return null;

        var argumentTypes = new ITypeDefinition?[methodInv.Arguments.Length];
        var hasUnresolved = false;
        for (var i = 0; i < methodInv.Arguments.Length; i++) {
            var argumentType = context.GetResolvedType(methodInv.Arguments[i]);
            if (argumentType == null) {
                hasUnresolved = true;
                continue;
            }
            argumentTypes[i] = argumentType;
        }

        if (hasUnresolved) {
            var outApplicable = targetType.Methods.WithName(memberAccess.MemberName)
                .Where(candidate => OutAwareArgumentsFit(context, candidate, methodInv, argumentTypes));
            return MostDerivedApplicableMethods(outApplicable, context.TypeSystem).FirstOrDefault();
        }

        var completeArgumentTypes = new ITypeDefinition[argumentTypes.Length];
        for (var i = 0; i < argumentTypes.Length; i++)
            completeArgumentTypes[i] = argumentTypes[i]!;
        List<ITypeMethod> matches;
        bool paramsExpansion = false;
        var hasParamsOverload = targetType.Methods.WithName(memberAccess.MemberName)
            .Any(method => IsAstParamsMethod(method, out _));
        if (!hasParamsOverload) {
            // Non-params calls keep the existing target-type-system resolver, over the
            // applicable methods from the most derived declaring type first (§12.8.10.2).
            var applicable = new List<ITypeMethod>();
            foreach (var method in targetType.Methods.WithName(memberAccess.MemberName)) {
                if (TryBuildNormalMethodCandidate(context, method, methodInv, argumentTypes, out _))
                    applicable.Add(method);
            }
            var mostDerived = MostDerivedApplicableMethods(applicable, context.TypeSystem);
            var comparable = new List<CallCandidate>();
            foreach (var method in mostDerived) {
                if (TryBuildNormalMethodCandidate(context, method, methodInv, argumentTypes, out var candidate)
                    && LegacyParameterScore(context, candidate, methodInv.Arguments, argumentTypes) is not null)
                    comparable.Add(candidate);
            }
            var narrowed = PreferNumericBetterConversionTargets(context, argumentTypes, comparable);
            matches = SelectNormalMatches(context, methodInv.Arguments, argumentTypes, narrowed);
        }
        else {
            var candidatesByMethod = new List<(ITypeMethod Method, List<CallCandidate> Candidates)>();
            foreach (var method in targetType.Methods.WithName(memberAccess.MemberName)) {
                var forms = new List<CallCandidate>();
                if (method is AstMethodDefinition astMethod)
                    forms.AddRange(CSharpMethodCandidates(context, astMethod, methodInv, argumentTypes));
                else if (TryBuildNormalMethodCandidate(context, method, methodInv, argumentTypes, out var normal))
                    forms.Add(normal);
                if (forms.Count > 0)
                    candidatesByMethod.Add((method, forms));
            }
            var mostDerived = MostDerivedApplicableMethods(
                candidatesByMethod.Select(static item => item.Method), context.TypeSystem);
            var csharpCandidates = new List<CallCandidate>();
            foreach (var (method, forms) in candidatesByMethod) {
                if (!mostDerived.Any(surviving => ReferenceEquals(surviving, method)))
                    continue;
                foreach (var candidate in forms) {
                    if (!csharpCandidates.Any(existing =>
                        ReferenceEquals(existing.Method, candidate.Method) && existing.Expanded == candidate.Expanded))
                        csharpCandidates.Add(candidate);
                }
            }
            var winners = BestCSharpCandidates(context, methodInv, argumentTypes, csharpCandidates);
            if (winners.Count == 1) {
                matches = [winners[0].Method];
                paramsExpansion = winners[0].Expanded;
            }
            else if (winners.Count > 1) {
                if (context.GetMetadata<AmbiguousCallMarker>(methodInv) is null) {
                    context.SetMetadata(methodInv, AmbiguousCallMarker.Instance);
                    context.ReportError(methodInv,
                        $"the call to '{memberAccess.MemberName}' is ambiguous between {winners.Count} overloads (C# CS0121).",
                        "CS0121");
                }
                return null;
            }
            else {
                matches = [];
            }
        }

        // A lambda argument's natural type is its Func/Action shape, not the
        // delegate or Expression<D> the parameter declares. Ordinary matching may
        // find nothing, or may bind the lambda to a wider non-delegate parameter
        // (object). The bridge's rule wins whenever the ordinary winner cannot take
        // the lambda as a delegate whose parameter list agrees.
        bool hasLambdaArgument = methodInv.Arguments.Any(argument =>
            argument is Lambda || StoredLambdaBinding.TryGet(context, argument, out _));
        if (hasLambdaArgument
            && (matches.Count == 0
                || !LambdaArgumentsAreDelegates(context, matches[0], methodInv.Arguments))) {
            var bridged = FindLambdaDelegateOverloads(
                context, targetType, memberAccess.MemberName, methodInv.Arguments).ToList();
            if (bridged.Count > 0)
                matches = bridged;
        }
        // A type-name receiver (`Person.Create(name)`) binds the static factory.
        // An instance host job of the same arity stays for `this.Create(...)`.
        // When no static overload matches, the instance method remains so the
        // VM still rejects an instance call on a type name.
        if (matches.Count > 1 && IsTypeName(context.GetNodeReplacement(memberAccess.Value) ?? memberAccess.Value)) {
            var staticMatch = matches.FirstOrDefault(static method => method.IsStatic);
            if (staticMatch is not null)
                return Selected(staticMatch);
        }
        if (matches.Any(method => !HasByRefLikeParameter(method))) {
            matches = matches.Where(method => !HasByRefLikeParameter(method)).ToList();
        }
        else if ((matches.Count == 0 || matches.All(HasByRefLikeParameter))
            && memberAccess.MemberName == "Concat"
            && string.Equals(targetType.FullName, "System.String", StringComparison.Ordinal)) {
            if (FindParamsOverload(targetType, memberAccess.MemberName, completeArgumentTypes, context.TypeSystem) is { } paramsOverload)
                matches = [paramsOverload];
        }
        return Selected(winnersMethod());

        ITypeMethod? winnersMethod() => matches.FirstOrDefault();

        ITypeMethod? Selected(ITypeMethod? method) {
            if (method is not null && paramsExpansion)
                context.SetMetadata(methodInv, new ParamsExpansionMetadata(true));
            return method;
        }
    }

    /// <summary>C# method invocation (§12.8.10.2): the applicable candidate methods from
    /// the most derived declaring types win; base-declared candidates are removed whenever an
    /// applicable candidate is declared in a more derived type. An <c>override</c> is attributed
    /// to the base declaration it overrides, not to the type that writes it.</summary>
    private static List<ITypeMethod> MostDerivedApplicableMethods(
        IEnumerable<ITypeMethod> applicable, ITypeSystem system) {
        var list = applicable.ToList();
        if (list.Count <= 1)
            return list;
        var declaring = new ITypeDefinition[list.Count];
        for (var i = 0; i < list.Count; i++)
            declaring[i] = EffectiveDeclaringType(list[i], system);
        var hasClassDeclaringType = declaring.Any(type => !IsInterfaceType(type) && !IsObjectType(type));
        var keep = new bool[list.Count];
        for (var i = 0; i < list.Count; i++) {
            var survives = true;
            for (var j = 0; j < list.Count && survives; j++) {
                if (i == j)
                    continue;
                if (IsStrictDerivedFrom(declaring[j], declaring[i], system))
                    survives = false;
            }
            if (survives && hasClassDeclaringType && IsInterfaceType(declaring[i]))
                survives = false;
            keep[i] = survives;
        }
        var result = new List<ITypeMethod>(list.Count);
        for (var i = 0; i < list.Count; i++) {
            if (keep[i])
                result.Add(list[i]);
        }
        return result;
    }

    private static ITypeDefinition EffectiveDeclaringType(ITypeMethod method, ITypeSystem system) {
        if (method is AstMethodDefinition { DefinitionNode.IsOverride: true } astOverride) {
            // Each step moves strictly up the base chain, and analysis rejects circular
            // inheritance before this pass, so the walk ends without a depth bound.
            var current = astOverride;
            while (true) {
                if (!current.DefinitionNode.IsOverride)
                    return current.DeclaringTypeDefinition;
                // The overridden declaration may sit any number of levels up: a class between
                // them need not redeclare it.
                ITypeMethod? overridden = null;
                for (var baseType = BaseTypeOf(current.DeclaringTypeDefinition, system);
                     baseType is not null && overridden is null;
                     baseType = BaseTypeOf(baseType, system))
                    overridden = FindDeclaredMethod(baseType, current, system);
                if (overridden is null)
                    return current.DeclaringTypeDefinition;
                if (overridden is AstMethodDefinition nextOverride) {
                    current = nextOverride;
                    continue;
                }
                return overridden.DeclaringTypeDefinition;
            }
        }
        if (method is ClrMethod clrMethod) {
            var baseDefinition = clrMethod.MethodInfo.GetBaseDefinition();
            if (baseDefinition != clrMethod.MethodInfo
                && baseDefinition.DeclaringType is { } declaringType
                && system.ClrDefinitionOf(declaringType) is { } definition)
                return definition;
        }
        return method.DeclaringTypeDefinition;
    }

    private static ITypeDefinition? BaseTypeOf(ITypeDefinition type, ITypeSystem system) {
        if (type.BaseType is { } declaredBase)
            return declaredBase;
        if (type is AstTypeDefinition)
            return system.Bind("object") ?? system.Resolve("System.Object");
        return null;
    }

    private static ITypeMethod? FindDeclaredMethod(
        ITypeDefinition baseType, AstMethodDefinition method, ITypeSystem system) {
        var parameters = method.Parameters.ToArray();
        foreach (var candidate in baseType.Methods) {
            if (candidate.IsStatic
                || !string.Equals(candidate.Name, method.Name, StringComparison.Ordinal)
                || !TypeDefinitionExtensions.IsSameType(candidate.DeclaringTypeDefinition, baseType))
                continue;
            var candidateParameters = candidate.Parameters.ToArray();
            if (candidateParameters.Length != parameters.Length)
                continue;
            var matches = true;
            for (var i = 0; i < parameters.Length; i++) {
                if (!TypeDefinitionExtensions.IsSameType(
                        candidateParameters[i].ParameterTypeDefinition, parameters[i].ParameterTypeDefinition)) {
                    matches = false;
                    break;
                }
            }
            if (matches)
                return candidate;
        }
        return null;
    }

    private static bool IsStrictDerivedFrom(
        ITypeDefinition candidateDerived, ITypeDefinition candidateBase, ITypeSystem system) {
        if (TypeDefinitionExtensions.IsSameType(candidateDerived, candidateBase))
            return false;
        for (var current = BaseTypeOf(candidateDerived, system); current is not null; current = BaseTypeOf(current, system)) {
            if (TypeDefinitionExtensions.IsSameType(current, candidateBase))
                return true;
        }
        foreach (var implemented in candidateDerived.Interfaces) {
            if (TypeDefinitionExtensions.IsSameType(implemented, candidateBase)
                || IsStrictDerivedFrom(implemented, candidateBase, system))
                return true;
        }
        return false;
    }

    private static bool IsInterfaceType(ITypeDefinition type) =>
        type is AstTypeDefinition { Form: TypeDeclarationForm.Interface };

    private static bool IsObjectType(ITypeDefinition type) =>
        string.Equals(type.FullName, "System.Object", StringComparison.Ordinal);

    private sealed record CallCandidate(
        ITypeMethod Method, bool Expanded, ITypeDefinition[] ArgumentParameterTypes,
        bool IsGeneric, int DeclaredParameterCount, bool UsesDefaultArguments);
    private sealed record AmbiguousCallMarker : IAnalysisMetadata {
        public static readonly AmbiguousCallMarker Instance = new();
    }

    private static bool IsAstParamsMethod(ITypeMethod method, out IReadOnlyList<Parameter> parameters) {
        if (method is AstMethodDefinition ast && ast.DefinitionNode.Parameters is { Count: > 0 } list
            && list[^1].Modifier == ParameterModifier.Params) {
            parameters = list;
            return true;
        }
        parameters = [];
        return false;
    }

    /// <summary>C#'s implicit applicability: identity, implicit numeric, nullable,
    /// reference, boxing and user-defined conversions.</summary>
    internal static bool HasImplicitConversion(AnalysisContext context, ITypeDefinition source, ITypeDefinition destination) {
        if (TypeDefinitionExtensions.IsSameType(source, destination))
            return true;
        if (destination.IsAssignableFrom(source, context.TypeSystem))
            return true;
        return TypeDefinitionExtensions.ConversionInto(destination, source, context.TypeSystem)
            is { Kind: ConversionOperatorKind.Implicit };
    }

    internal static bool IsApplicableArgument(
        AnalysisContext context, Node argument, ITypeDefinition parameterType, ITypeDefinition? argumentType) {
        if (argument is Constant { Value: null })
            return SyntaxTypeCompatibilityAnalyzer.AcceptsNull(parameterType);
        if (argumentType is null)
            return false;
        return HasImplicitConversion(context, argumentType, parameterType)
            || ConversionRules.Classify(context.TypeSystem, argumentType, parameterType, explicitAllowed: false,
                ConversionRules.ConstantValueOf(context, argument)).Exists;
    }

    /// <summary>C#'s better conversion target (§12.6.4): T1 is better than T2 when an
    /// implicit conversion T1 → T2 exists but not T2 → T1.</summary>
    internal static int BetterConversionTarget(
        AnalysisContext context, ITypeDefinition first, ITypeDefinition second) {
        if (TypeDefinitionExtensions.IsSameType(first, second))
            return 0;
        var firstToSecond = HasImplicitConversion(context, first, second);
        var secondToFirst = HasImplicitConversion(context, second, first);
        if (firstToSecond && !secondToFirst)
            return 1;
        if (secondToFirst && !firstToSecond)
            return -1;
        return 0;
    }

    /// <summary>C#'s better conversion target (§12.6.4.7) for numeric targets only: an
    /// implicit conversion T1 → T2 (through <see cref="ConversionRules"/>) makes T1 better,
    /// and between a signed and an unsigned integral target the signed one wins when its
    /// width does not exceed the unsigned one's (long over ulong, int over uint).</summary>
    private static int CompareNumericBetterConversionTarget(
        AnalysisContext context, ITypeDefinition first, ITypeDefinition second) {
        var system = context.TypeSystem;
        if (system.NullableOf(first) is not null || system.NullableOf(second) is not null)
            return 0;
        if (system.Rule<ITypeShapeRules>() is not { } shapes)
            return 0;
        var firstShape = shapes.ShapeOf(first);
        var secondShape = shapes.ShapeOf(second);
        if (!IsNumericTargetShape(firstShape) || !IsNumericTargetShape(secondShape))
            return 0;
        var firstToSecond = ConversionRules.Classify(system, first, second, explicitAllowed: false).Exists;
        var secondToFirst = ConversionRules.Classify(system, second, first, explicitAllowed: false).Exists;
        if (firstToSecond && !secondToFirst)
            return 1;
        if (secondToFirst && !firstToSecond)
            return -1;
        if (!firstToSecond && !secondToFirst) {
            if (IsSignedIntegralShape(firstShape) && IsUnsignedIntegralShape(secondShape)
                && IntegralWidth(firstShape) <= IntegralWidth(secondShape))
                return 1;
            if (IsUnsignedIntegralShape(firstShape) && IsSignedIntegralShape(secondShape)
                && IntegralWidth(secondShape) <= IntegralWidth(firstShape))
                return -1;
        }
        return 0;
    }

    private static bool IsNumericTargetShape(PrimitiveShape? shape) => shape is
        PrimitiveShape.Character or PrimitiveShape.SByte or PrimitiveShape.Byte
        or PrimitiveShape.Int16 or PrimitiveShape.UInt16 or PrimitiveShape.Int32 or PrimitiveShape.UInt32
        or PrimitiveShape.Int64 or PrimitiveShape.UInt64 or PrimitiveShape.NativeInt or PrimitiveShape.NativeUInt
        or PrimitiveShape.Float32 or PrimitiveShape.Float64 or PrimitiveShape.Decimal;

    private static bool IsSignedIntegralShape(PrimitiveShape? shape) =>
        shape is PrimitiveShape.SByte or PrimitiveShape.Int16 or PrimitiveShape.Int32 or PrimitiveShape.Int64;

    private static bool IsUnsignedIntegralShape(PrimitiveShape? shape) =>
        shape is PrimitiveShape.Byte or PrimitiveShape.UInt16 or PrimitiveShape.UInt32 or PrimitiveShape.UInt64;

    private static int IntegralWidth(PrimitiveShape? shape) => shape switch {
        PrimitiveShape.SByte or PrimitiveShape.Byte => 1,
        PrimitiveShape.Int16 or PrimitiveShape.UInt16 or PrimitiveShape.Character => 2,
        PrimitiveShape.Int32 or PrimitiveShape.UInt32 => 4,
        PrimitiveShape.Int64 or PrimitiveShape.UInt64 => 8,
        _ => 0,
    };

    /// <summary>Drops a candidate when another applicable candidate's numeric parameter
    /// targets are better by §12.6.4.7 for every differing argument and equal for the rest.</summary>
    private static List<CallCandidate> PreferNumericBetterConversionTargets(
        AnalysisContext context, ITypeDefinition?[] argumentTypes, List<CallCandidate> candidates) {
        if (candidates.Count <= 1)
            return candidates;
        var kept = new List<CallCandidate>(candidates.Count);
        foreach (var candidate in candidates) {
            var dominated = false;
            foreach (var other in candidates) {
                if (ReferenceEquals(other, candidate))
                    continue;
                if (NumericCandidateBetter(context, argumentTypes, other, candidate)) {
                    dominated = true;
                    break;
                }
            }
            if (!dominated)
                kept.Add(candidate);
        }
        return kept.Count == 0 ? candidates : kept;
    }

    private static bool NumericCandidateBetter(
        AnalysisContext context, ITypeDefinition?[] argumentTypes,
        CallCandidate first, CallCandidate second) {
        var firstTypes = first.ArgumentParameterTypes;
        var secondTypes = second.ArgumentParameterTypes;
        if (firstTypes.Length != secondTypes.Length)
            return false;
        var better = false;
        for (var i = 0; i < firstTypes.Length; i++) {
            var firstType = firstTypes[i];
            var secondType = secondTypes[i];
            if (TypeDefinitionExtensions.IsSameType(firstType, secondType))
                continue;
            if (!IsNumericTargetType(context, firstType) || !IsNumericTargetType(context, secondType))
                return false;
            var comparison = 0;
            if (argumentTypes[i] is { } argumentType) {
                var firstExact = TypeDefinitionExtensions.IsSameType(firstType, argumentType);
                var secondExact = TypeDefinitionExtensions.IsSameType(secondType, argumentType);
                if (firstExact != secondExact)
                    comparison = firstExact ? 1 : -1;
            }
            if (comparison == 0)
                comparison = CompareNumericBetterConversionTarget(context, firstType, secondType);
            if (comparison <= 0)
                return false;
            better = true;
        }
        return better;
    }

    private static bool IsNumericTargetType(AnalysisContext context, ITypeDefinition type) =>
        context.TypeSystem.NullableOf(type) is null
        && context.TypeSystem.Rule<ITypeShapeRules>()?.ShapeOf(type) is { } shape
        && IsNumericTargetShape(shape);

    /// <summary>The existing tier score (0 exact, 1 assignable or declared implicit, 2 a
    /// conversion with no method or a constant conversion) over the surviving candidates.</summary>
    private static List<ITypeMethod> SelectNormalMatches(
        AnalysisContext context, IReadOnlyList<Node> arguments, ITypeDefinition?[] argumentTypes,
        List<CallCandidate> candidates) {
        if (candidates.Count == 0)
            return [];
        var bestScore = int.MaxValue;
        var best = new List<ITypeMethod>();
        foreach (var candidate in candidates) {
            if (LegacyParameterScore(context, candidate, arguments, argumentTypes) is not { } score)
                continue;
            if (score < bestScore) {
                bestScore = score;
                best = [candidate.Method];
            }
            else if (score == bestScore) {
                best.Add(candidate.Method);
            }
        }
        return best;
    }

    private static int? LegacyParameterScore(
        AnalysisContext context, CallCandidate candidate, IReadOnlyList<Node> arguments,
        ITypeDefinition?[] argumentTypes) {
        var system = context.TypeSystem;
        var score = 0;
        for (var i = 0; i < candidate.ArgumentParameterTypes.Length && i < arguments.Count; i++) {
            var parameter = candidate.ArgumentParameterTypes[i];
            var argumentType = argumentTypes[i];
            if (argumentType is null)
                return null;
            if (TypeDefinitionExtensions.IsSameType(parameter, argumentType))
                continue;
            if (parameter.IsAssignableFrom(argumentType, system)) {
                score++;
                continue;
            }
            if (TypeDefinitionExtensions.ConversionInto(parameter, argumentType, system) is { Kind: ConversionOperatorKind.Implicit }) {
                score += 2;
                continue;
            }
            // The tier score keeps the old applicability: a constant-only conversion (int constant
            // into uint/byte) does not score here, module methods included (#1290); the numeric
            // better-target rule ranks the candidates that survive this score.
            return null;
        }
        return score;
    }

    private static int CompareArgumentConversion(
        AnalysisContext context, Node argument, ITypeDefinition? argumentType,
        ITypeDefinition first, ITypeDefinition second) {
        if (TypeDefinitionExtensions.IsSameType(first, second))
            return 0;
        var nullLiteral = argument is Constant { Value: null };
        var exactFirst = !nullLiteral && argumentType is not null
            && TypeDefinitionExtensions.IsSameType(first, argumentType);
        var exactSecond = !nullLiteral && argumentType is not null
            && TypeDefinitionExtensions.IsSameType(second, argumentType);
        if (exactFirst != exactSecond)
            return exactFirst ? 1 : -1;
        return BetterConversionTarget(context, first, second);
    }

    /// <summary>C# better function member (§12.6.4.3): better conversions per argument,
    /// then the tie-breakers in order: non-generic, normal form, no default-argument use,
    /// more declared parameters when both expanded without defaults, more specific parameter types.</summary>
    internal static bool IsBetterFunctionMember(
        AnalysisContext context, IReadOnlyList<Node> arguments, ITypeDefinition?[] argumentTypes,
        ITypeDefinition[] firstParameters, bool firstExpanded, bool firstGeneric, int firstDeclaredCount,
        bool firstUsesDefaultArguments,
        ITypeDefinition[] secondParameters, bool secondExpanded, bool secondGeneric, int secondDeclaredCount,
        bool secondUsesDefaultArguments) {
        var firstBetter = false;
        var secondBetter = false;
        for (var i = 0; i < arguments.Count; i++) {
            var comparison = CompareArgumentConversion(
                context, arguments[i], argumentTypes[i], firstParameters[i], secondParameters[i]);
            if (comparison > 0)
                firstBetter = true;
            else if (comparison < 0)
                secondBetter = true;
        }
        if (firstBetter && !secondBetter)
            return true;
        if (secondBetter && !firstBetter)
            return false;
        if (firstBetter && secondBetter)
            return false;

        // No argument conversion favors either member: C# tie-breakers.
        if (firstGeneric != secondGeneric)
            return !firstGeneric;
        if (firstExpanded != secondExpanded)
            return !firstExpanded;
        if (firstUsesDefaultArguments != secondUsesDefaultArguments)
            return !firstUsesDefaultArguments;
        if (firstExpanded && secondExpanded && !firstUsesDefaultArguments && !secondUsesDefaultArguments
            && firstDeclaredCount != secondDeclaredCount)
            return firstDeclaredCount > secondDeclaredCount;
        var firstMoreSpecific = true;
        var secondMoreSpecific = true;
        for (var i = 0; i < arguments.Count; i++) {
            firstMoreSpecific &= HasImplicitConversion(context, firstParameters[i], secondParameters[i]);
            secondMoreSpecific &= HasImplicitConversion(context, secondParameters[i], firstParameters[i]);
        }
        if (firstMoreSpecific && !secondMoreSpecific)
            return true;
        if (secondMoreSpecific && !firstMoreSpecific)
            return false;
        return false;
    }

    private static bool IsGenericMethod(ITypeMethod method) => method switch {
        AstMethodDefinition ast => ast.DefinitionNode.GenericParameters is { Count: > 0 },
        ClrMethod clr => clr.MethodInfo.IsGenericMethod,
        _ => false,
    };

    private static bool TryBuildNormalMethodCandidate(
        AnalysisContext context, ITypeMethod method, Invoke invoke, ITypeDefinition?[] argumentTypes,
        out CallCandidate candidate) {
        candidate = null!;
        var parameters = method.Parameters.ToArray();
        if (invoke.Arguments.Length > parameters.Length)
            return false;
        for (var i = invoke.Arguments.Length; i < parameters.Length; i++)
            if (!parameters[i].IsOptional)
                return false;
        var parameterTypes = new ITypeDefinition[invoke.Arguments.Length];
        for (var i = 0; i < invoke.Arguments.Length; i++) {
            if (!OutShapeMatchesAt(method, invoke, i))
                return false;
            var parameterType = parameters[i].ParameterTypeDefinition;
            if (!IsApplicableArgument(context, invoke.Arguments[i], parameterType, argumentTypes[i]))
                return false;
            parameterTypes[i] = parameterType;
        }
        candidate = new CallCandidate(method, Expanded: false, parameterTypes, IsGenericMethod(method),
            parameters.Length, UsesDefaultArguments: invoke.Arguments.Length < parameters.Length);
        return true;
    }

    private static IEnumerable<CallCandidate> CSharpMethodCandidates(
        AnalysisContext context, AstMethodDefinition method, Invoke invoke, ITypeDefinition?[] argumentTypes) {
        if (TryBuildNormalMethodCandidate(context, method, invoke, argumentTypes, out var normal))
            yield return normal;
        if (!IsAstParamsMethod(method, out _))
            yield break;
        var parameters = method.Parameters.ToArray();
        if (parameters.Length == 0)
            yield break;
        var elementDefinition = context.TypeSystem.ElementType(parameters[^1].ParameterTypeDefinition);
        if (elementDefinition is null)
            yield break;
        var fixedCount = parameters.Length - 1;
        var parameterTypes = new ITypeDefinition[invoke.Arguments.Length];
        var fits = true;
        for (var i = 0; i < invoke.Arguments.Length && i < fixedCount; i++) {
            if (!OutShapeMatchesAt(method, invoke, i)) {
                fits = false;
                break;
            }
            var parameterType = parameters[i].ParameterTypeDefinition;
            if (!IsApplicableArgument(context, invoke.Arguments[i], parameterType, argumentTypes[i])) {
                fits = false;
                break;
            }
            parameterTypes[i] = parameterType;
        }
        if (fits) {
            for (var i = invoke.Arguments.Length; i < fixedCount; i++) {
                if (!parameters[i].IsOptional) {
                    fits = false;
                    break;
                }
            }
        }
        if (fits) {
            for (var i = fixedCount; i < invoke.Arguments.Length; i++) {
                if (invoke.Arguments[i] is Variable { IsOut: true }
                    || !IsApplicableArgument(context, invoke.Arguments[i], elementDefinition, argumentTypes[i])) {
                    fits = false;
                    break;
                }
                parameterTypes[i] = elementDefinition;
            }
        }
        if (fits)
            yield return new CallCandidate(method, Expanded: true, parameterTypes,
                IsGenericMethod(method), parameters.Length, UsesDefaultArguments: invoke.Arguments.Length < fixedCount);
    }

    private static List<CallCandidate> BestCSharpCandidates(
        AnalysisContext context, Invoke invoke, ITypeDefinition?[] argumentTypes, List<CallCandidate> candidates) {
        return candidates
            .Where(candidate => !candidates.Any(other =>
                !ReferenceEquals(other, candidate)
                && IsBetterFunctionMember(
                    context, invoke.Arguments, argumentTypes,
                    other.ArgumentParameterTypes, other.Expanded, other.IsGeneric, other.DeclaredParameterCount,
                    other.UsesDefaultArguments,
                    candidate.ArgumentParameterTypes, candidate.Expanded, candidate.IsGeneric, candidate.DeclaredParameterCount,
                    candidate.UsesDefaultArguments)))
            .ToList();
    }

    private static bool OutShapeMatchesAt(ITypeMethod method, Invoke invoke, int index) {
        bool expectsOut = IsOutParameter(method, index);
        bool argumentIsOut = invoke.Arguments[index] is Variable { IsOut: true };
        return expectsOut == argumentIsOut;
    }

    private static bool HasByRefLikeParameter(ITypeMethod method) =>
        method.Parameters.Any(parameter =>
            parameter.ParameterTypeDefinition.FullName.StartsWith("System.ReadOnlySpan", StringComparison.Ordinal)
            || parameter.ParameterTypeDefinition.FullName.StartsWith("System.Span", StringComparison.Ordinal));

    /// <summary>A params-array overload the fixed-arity scorer does not expand; the VM
    /// packs a single params call itself. Used when no non-ref-struct overload matches.</summary>
    private static ITypeMethod? FindParamsOverload(
        ITypeDefinition targetType, string name, ITypeDefinition[] argumentTypes, ITypeSystem typeSystem) {
        if (argumentTypes.Length < 1)
            return null;
        foreach (var method in targetType.Methods.WithName(name).OfType<ClrMethod>()) {
            var reflectionParameters = method.MethodInfo.GetParameters();
            if (reflectionParameters.Length == 0)
                continue;
            var lastReflection = reflectionParameters[^1];
            if (!lastReflection.ParameterType.IsArray)
                continue;
            if (!lastReflection.GetCustomAttributes(false).Any(attribute =>
                    string.Equals(attribute.GetType().FullName, "System.ParamArrayAttribute", StringComparison.Ordinal)))
                continue;
            var fixedCount = reflectionParameters.Length - 1;
            if (argumentTypes.Length < fixedCount)
                continue;
            var elementReflection = lastReflection.ParameterType.GetElementType();
            var elementDefinition = elementReflection is null ? null : typeSystem.ClrDefinitionOf(elementReflection);
            if (elementDefinition is null)
                continue;
            var parameters = method.Parameters.ToArray();
            var applicable = true;
            for (int i = 0; i < argumentTypes.Length; i++) {
                var parameter = i < fixedCount
                    ? parameters[i].ParameterTypeDefinition
                    : elementDefinition;
                if (!ParameterAccepts(parameter, argumentTypes[i], typeSystem)) {
                    applicable = false;
                    break;
                }
            }
            if (applicable)
                return method;
        }
        return null;
    }

    private static bool ParameterAccepts(ITypeDefinition parameter, ITypeDefinition argument, ITypeSystem system) =>
        TypeDefinitionExtensions.IsSameType(parameter, argument)
        || parameter.IsAssignableFrom(argument, system)
        || TypeDefinitionExtensions.ConversionInto(parameter, argument, system) is { Kind: ConversionOperatorKind.Implicit };

    private static bool OutAwareArgumentsFit(
        AnalysisContext context, ITypeMethod candidate, Invoke invoke, ITypeDefinition?[] argumentTypes) {
        var parameters = candidate.Parameters.ToArray();
        if (invoke.Arguments.Length > parameters.Length)
            return false;
        for (var i = invoke.Arguments.Length; i < parameters.Length; i++)
            if (!parameters[i].IsOptional)
                return false;
        for (var i = 0; i < invoke.Arguments.Length; i++) {
            bool expectsOut = IsOutParameter(candidate, i);
            bool argumentIsOut = invoke.Arguments[i] is Variable { IsOut: true };
            if (expectsOut != argumentIsOut)
                return false;
            var argType = argumentTypes[i];
            if (argType is null) {
                if (!expectsOut)
                    return false;
                continue;
            }
            if (!parameters[i].ParameterTypeDefinition.IsAssignableFrom(argType, context.TypeSystem)
                && !context.TypeSystem.IsSame(parameters[i].ParameterTypeDefinition, argType))
                return false;
        }
        return true;
    }

    private static bool OutShapeMatches(ITypeMethod candidate, Invoke invoke) {
        var parameters = candidate.Parameters.ToArray();
        for (var i = 0; i < invoke.Arguments.Length; i++) {
            bool expectsOut = i < parameters.Length && IsOutParameter(candidate, i);
            bool argumentIsOut = invoke.Arguments[i] is Variable { IsOut: true };
            if (expectsOut != argumentIsOut)
                return false;
        }
        return true;
    }

    public static bool IsOutParameter(ITypeMethod method, int index) => method switch {
        AstMethodDefinition ast => ast.DefinitionNode.Parameters is { } ps
            && index < ps.Count && ps[index].Modifier == ParameterModifier.Out,
        AstSynthesizedRecordMethod synth => synth.Kind == AstSynthesizedRecordMemberKind.Deconstruct
            && index < synth.Parameters.Count(),
        _ => false,
    };

    private static bool IsTypeName(Node node) => node is
        NamedTypeReference or TypeReference;

    /// <summary>True when every lambda-shaped argument of <paramref name="method"/> is
    /// accepted by its parameter as a delegate or <c>Expression&lt;D&gt;</c>.</summary>
    private static bool LambdaArgumentsAreDelegates(
        AnalysisContext context, ITypeMethod method, IReadOnlyList<Node> arguments) {
        var parameters = method.Parameters?.ToArray() ?? [];
        for (int i = 0; i < arguments.Count && i < parameters.Length; i++) {
            var shape = arguments[i] as Lambda
                ?? (StoredLambdaBinding.TryGet(context, arguments[i], out var stored)
                    ? stored!.Lambda
                    : null);
            if (shape is null)
                continue;
            if (!AcceptsLambdaArgument(context, shape, parameters[i].ParameterTypeDefinition))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Best-scoring overload when one or more arguments are lambdas bound to a
    /// delegate or <c>Expression&lt;D&gt;</c> parameter. Parameter count and
    /// parameter types must agree; the return type is checked by the emitter so a
    /// value body against a void delegate fails with the bridge's own diagnostic.
    /// </summary>
    private static IEnumerable<ITypeMethod> FindLambdaDelegateOverloads(
        AnalysisContext context,
        ITypeDefinition targetType,
        string name,
        IReadOnlyList<Node> arguments) {
        var applicable = new List<(ITypeMethod Candidate, int Score)>();
        foreach (var candidate in targetType.Methods.WithName(name)) {
            if (LambdaOverloadScore(context, candidate, arguments) is { } score)
                applicable.Add((candidate, score));
        }
        var mostDerived = MostDerivedApplicableMethods(
            applicable.Select(static item => item.Candidate), context.TypeSystem);
        int? bestScore = null;
        var best = new List<ITypeMethod>();
        foreach (var (candidate, score) in applicable) {
            if (!mostDerived.Any(surviving => ReferenceEquals(surviving, candidate)))
                continue;
            if (bestScore is null || score < bestScore) {
                bestScore = score;
                best = [candidate];
            }
            else if (score == bestScore) {
                best.Add(candidate);
            }
        }
        return best;
    }

    private static int? LambdaOverloadScore(
        AnalysisContext context, ITypeMethod candidate, IReadOnlyList<Node> arguments) {
        var parameters = candidate.Parameters?.ToArray() ?? [];
        if (arguments.Count > parameters.Length)
            return null;
        for (int i = arguments.Count; i < parameters.Length; i++) {
            if (!parameters[i].IsOptional)
                return null;
        }

        var score = 0;
        for (int i = 0; i < arguments.Count; i++) {
            var argument = arguments[i];
            var parameterType = parameters[i].ParameterTypeDefinition;
            var shape = argument as Lambda
                ?? (StoredLambdaBinding.TryGet(context, argument, out var argumentStored)
                    ? argumentStored!.Lambda
                    : null);
            if (shape is not null) {
                // A lambda's Func/Action type is not its meaning: only a delegate or
                // Expression<D> parameter receives it, never a wider object parameter.
                if (!AcceptsLambdaArgument(context, shape, parameterType))
                    return null;
                score += 2;
                continue;
            }
            var argumentType = context.GetResolvedType(argument);
            if (argumentType is not null
                && (ReferenceEquals(parameterType, argumentType)
                    || parameterType.IsAssignableFrom(argumentType, context.TypeSystem))) {
                if (!ReferenceEquals(parameterType, argumentType))
                    score++;
                continue;
            }
            else
                return null;
        }
        return score;
    }

    /// <summary>
    /// True when <paramref name="parameterType"/> is a delegate <c>D</c> or
    /// <c>Expression&lt;D&gt;</c> whose Invoke parameter list matches the lambda's
    /// declared parameter list. Untyped lambda parameters take the delegate's types.
    /// </summary>
    internal static bool AcceptsLambdaArgument(
        AnalysisContext context, Lambda lambda, ITypeDefinition parameterType) {
        var parameterClr = parameterType.GetRuntimeType();
        if (parameterClr is null)
            return false;
        if (!DelegateShape.TryGet(parameterClr, out var delegateType, out _))
            return false;
        var invoke = delegateType.GetMethod(nameof(Action.Invoke));
        if (invoke is null)
            return false;
        var delegateParameters = invoke.GetParameters();
        if (delegateParameters.Length != lambda.Parameters.Count)
            return false;
        for (int i = 0; i < delegateParameters.Length; i++) {
            var declared = DeclaredParameterType(context, lambda.Parameters[i]);
            if (declared is not null && declared != delegateParameters[i].ParameterType)
                return false;
        }
        return true;
    }

    private static Type? DeclaredParameterType(AnalysisContext context, Parameter parameter) =>
        ClrTypeResolution.Resolve(
            parameter.TypeReference, parameter,
            // A lambda's own parameter is not in the module the type pass walks, so the table has no entry for its
            // type reference: resolve that reference through the provider instead of reading the shape as absent.
            node => context.GetResolvedType(node)
                ?? (ReferenceEquals(node, parameter.TypeReference)
                    ? AstTypeReferenceResolver.TryResolve(node, context.Layer, context.TypeSystem)
                    : null));
}

internal static class ConstructorInvocationSemanticResolver {
    private sealed record ConstructorCandidate(
        ITypeConstructor Constructor, bool Expanded, ITypeDefinition[] ArgumentParameterTypes,
        int DeclaredParameterCount, bool UsesDefaultArguments);
    private sealed record AmbiguousConstructorMarker : IAnalysisMetadata {
        public static readonly AmbiguousConstructorMarker Instance = new();
    }

    public static ITypeConstructor? ResolveConstructor(AnalysisContext context, New @new) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(@new);
        var targetType = context.GetResolvedType(@new.Type);
        var constructor = ResolveConstructorCore(context, targetType, @new.Arguments, @new, out var expanded);
        if (constructor is not null)
            context.SetMetadata(@new, new ParamsExpansionMetadata(expanded));
        return constructor;
    }

    public static ITypeConstructor? ResolveConstructor(
        AnalysisContext context, ITypeDefinition? targetType, IReadOnlyList<Node> arguments, Node? at = null) =>
        ResolveConstructorCore(context, targetType, arguments, at, out _);

    private static ITypeConstructor? ResolveConstructorCore(
        AnalysisContext context, ITypeDefinition? targetType, IReadOnlyList<Node> arguments,
        Node? at, out bool paramsExpanded) {
        paramsExpanded = false;
        if (targetType == null)
            return null;

        var argumentTypes = new ITypeDefinition?[arguments.Count];
        for (var i = 0; i < arguments.Count; i++) {
            if (arguments[i] is Constant { Value: null }) {
                argumentTypes[i] = null;
                continue;
            }
            argumentTypes[i] = context.GetResolvedType(arguments[i]);
        }

        var baseline = ResolveNormalConstructor(context, targetType, arguments, argumentTypes);
        var hasParamsConstructor = targetType.Constructors.OfType<AstConstructorDefinition>()
            .Any(constructor => constructor.Definition.Parameters is { Count: > 0 } syntax
                && syntax[^1].Modifier == ParameterModifier.Params);
        if (!hasParamsConstructor)
            return baseline;

        var candidates = new List<ConstructorCandidate>();
        foreach (var constructor in targetType.Constructors.OfType<AstConstructorDefinition>()) {
            foreach (var item in CSharpConstructorCandidates(context, constructor, arguments, argumentTypes)) {
                if (!candidates.Any(existing =>
                    ReferenceEquals(existing.Constructor, constructor) && existing.Expanded == item.Expanded))
                    candidates.Add(item);
            }
        }
        if (baseline is not null && baseline is not AstConstructorDefinition
            && TryBuildNormalConstructorCandidate(context, baseline, arguments, argumentTypes, out var normal)
            && !candidates.Any(existing => ReferenceEquals(existing.Constructor, baseline) && !existing.Expanded)) {
            candidates.Add(normal);
        }

        var winners = candidates
            .Where(candidate => !candidates.Any(other =>
                !ReferenceEquals(other, candidate)
                && MethodInvocationSemanticResolver.IsBetterFunctionMember(
                    context, arguments, argumentTypes,
                    other.ArgumentParameterTypes, other.Expanded, false, other.DeclaredParameterCount,
                    other.UsesDefaultArguments,
                    candidate.ArgumentParameterTypes, candidate.Expanded, false, candidate.DeclaredParameterCount,
                    candidate.UsesDefaultArguments)))
            .ToList();
        if (winners.Count == 1) {
            paramsExpanded = winners[0].Expanded;
            return winners[0].Constructor;
        }
        if (winners.Count > 1 && at is not null) {
            if (context.GetMetadata<AmbiguousConstructorMarker>(at) is null) {
                context.SetMetadata(at, AmbiguousConstructorMarker.Instance);
                context.ReportError(at,
                    $"the constructor call on '{targetType.Name}' is ambiguous between {winners.Count} overloads (C# CS0121).",
                    "CS0121");
            }
            return null;
        }
        return null;
    }

    private static ITypeConstructor? ResolveNormalConstructor(
        AnalysisContext context, ITypeDefinition targetType, IReadOnlyList<Node> arguments, ITypeDefinition?[] argumentTypes) {
        var incomplete = argumentTypes.Any(type => type is null);
        if (!incomplete) {
            var complete = new ITypeDefinition[argumentTypes.Length];
            for (var i = 0; i < argumentTypes.Length; i++)
                complete[i] = argumentTypes[i]!;
            return targetType.FindMatchingConstructors(complete, context.TypeSystem).FirstOrDefault();
        }
        return MatchIncompleteConstructor(context.TypeSystem, targetType, arguments, argumentTypes);
    }

    private static bool IsConstructorOutParameter(ITypeConstructor constructor, int index) =>
        constructor is AstConstructorDefinition ast
        && ast.Definition.Parameters is { } syntax
        && index < syntax.Count
        && syntax[index].Modifier == ParameterModifier.Out;

    private static bool TryBuildNormalConstructorCandidate(
        AnalysisContext context, ITypeConstructor constructor, IReadOnlyList<Node> arguments,
        ITypeDefinition?[] argumentTypes, out ConstructorCandidate candidate) {
        candidate = null!;
        var parameters = constructor.Parameters?.ToArray() ?? [];
        if (arguments.Count > parameters.Length)
            return false;
        for (var i = arguments.Count; i < parameters.Length; i++)
            if (!parameters[i].IsOptional)
                return false;
        var parameterTypes = new ITypeDefinition[arguments.Count];
        for (var i = 0; i < arguments.Count; i++) {
            if (IsConstructorOutParameter(constructor, i) != (arguments[i] is Variable { IsOut: true }))
                return false;
            var parameterType = parameters[i].ParameterTypeDefinition;
            if (!MethodInvocationSemanticResolver.IsApplicableArgument(
                    context, arguments[i], parameterType, argumentTypes[i]))
                return false;
            parameterTypes[i] = parameterType;
        }
        candidate = new ConstructorCandidate(constructor, Expanded: false, parameterTypes, parameters.Length,
            UsesDefaultArguments: arguments.Count < parameters.Length);
        return true;
    }

    private static IEnumerable<ConstructorCandidate> CSharpConstructorCandidates(
        AnalysisContext context, AstConstructorDefinition constructor,
        IReadOnlyList<Node> arguments, ITypeDefinition?[] argumentTypes) {
        if (TryBuildNormalConstructorCandidate(context, constructor, arguments, argumentTypes, out var normal))
            yield return normal;
        var syntaxParameters = constructor.Definition.Parameters;
        if (syntaxParameters is not { Count: > 0 }
            || syntaxParameters[^1].Modifier != ParameterModifier.Params)
            yield break;
        var parameters = constructor.Parameters.ToArray();
        if (parameters.Length != syntaxParameters.Count)
            yield break;
        var elementDefinition = context.TypeSystem.ElementType(parameters[^1].ParameterTypeDefinition);
        if (elementDefinition is null)
            yield break;
        var fixedCount = parameters.Length - 1;
        var parameterTypes = new ITypeDefinition[arguments.Count];
        var fits = true;
        for (var i = 0; i < arguments.Count && i < fixedCount; i++) {
            if ((syntaxParameters[i].Modifier == ParameterModifier.Out) != (arguments[i] is Variable { IsOut: true })) {
                fits = false;
                break;
            }
            var parameterType = parameters[i].ParameterTypeDefinition;
            if (!MethodInvocationSemanticResolver.IsApplicableArgument(
                    context, arguments[i], parameterType, argumentTypes[i])) {
                fits = false;
                break;
            }
            parameterTypes[i] = parameterType;
        }
        if (fits) {
            for (var i = arguments.Count; i < fixedCount; i++) {
                if (!parameters[i].IsOptional) {
                    fits = false;
                    break;
                }
            }
        }
        if (fits) {
            for (var i = fixedCount; i < arguments.Count; i++) {
                if (arguments[i] is Variable { IsOut: true }
                    || !MethodInvocationSemanticResolver.IsApplicableArgument(
                        context, arguments[i], elementDefinition, argumentTypes[i])) {
                    fits = false;
                    break;
                }
                parameterTypes[i] = elementDefinition;
            }
        }
        if (fits)
            yield return new ConstructorCandidate(constructor, Expanded: true, parameterTypes, parameters.Length,
                UsesDefaultArguments: arguments.Count < fixedCount);
    }

    /// <summary>
    /// Member invoke already treats a null argument type as incomplete and skips the error.
    /// Constructors still have to bind: an exact-arity ctor whose known args are assignable,
    /// and whose null literals fit a reference or <c>Nullable&lt;T&gt;</c> parameter.
    /// </summary>
    private static ITypeConstructor? MatchIncompleteConstructor(
        ITypeSystem system, ITypeDefinition targetType, IReadOnlyList<Node> arguments, ITypeDefinition?[] argumentTypes) {
        ITypeConstructor? best = null;
        var bestScore = int.MaxValue;
        var ties = 0;
        foreach (var constructor in targetType.Constructors) {
            if (!TryScoreConstructor(system, constructor, arguments, argumentTypes, out var score))
                continue;
            if (score < bestScore) {
                bestScore = score;
                best = constructor;
                ties = 1;
            }
            else if (score == bestScore) {
                ties++;
            }
        }

        return ties == 1 ? best : null;
    }

    private static bool TryScoreConstructor(
        ITypeSystem system, ITypeConstructor constructor, IReadOnlyList<Node> arguments,
        ITypeDefinition?[] argumentTypes, out int score) {
        score = 0;
        var parameters = constructor.Parameters?.ToArray() ?? [];
        if (!SyntaxTypeCompatibilityAnalyzer.CallFits(parameters, argumentTypes.Length))
            return false;

        if (parameters.Length != argumentTypes.Length)
            score++;

        for (var i = 0; i < argumentTypes.Length; i++) {
            var paramType = parameters[i].ParameterTypeDefinition;
            if (arguments[i] is Constant { Value: null }) {
                if (!SyntaxTypeCompatibilityAnalyzer.AcceptsNull(paramType))
                    return false;
                score++;
                continue;
            }

            var argType = argumentTypes[i];
            // A non-literal argument with no resolved type is incomplete, same as
            // a member invoke. It does not reject the constructor and it does not
            // change the score. Two constructors that both accept the known args
            // still tie and bind nothing.
            if (argType is null)
                continue;
            if (paramType == argType)
                continue;
            if (paramType.IsAssignableFrom(argType, system)) {
                score++;
                continue;
            }

            return false;
        }

        return true;
    }
}

// ── Member resolution metadata (populated by TypeAndMemberResolver) ──

public static class MemberResolutionMetadataExtensions {
    private sealed class MemberResolutionMetadata : IAnalysisMetadata {
        public ITypeMember? ResolvedMember { get; set; }
    };

    extension(AnalysisContext context) {
        public void SetResolvedMember(Node node, ITypeMember member) {
            ArgumentNullException.ThrowIfNull(member);

            var metadata = context.GetOrAddMetadata(node, static () => new MemberResolutionMetadata());
            metadata.ResolvedMember = member;

            context.SetResolvedType(node, member.MemberTypeDefinition);
        }
    }

    extension(INodeMetadataProvider typedMetadataProvider) {
        public ITypeMember? GetResolvedMember(Node node) {
            return typedMetadataProvider.GetMetadata<MemberResolutionMetadata>(node)?.ResolvedMember;
        }
    }
}

/// <summary>The collection element type resolved for a <see cref="ForEachLoop"/>, published
/// so the compatibility check and the emitter use one derivation.</summary>
internal sealed record ForEachElementTypeMetadata(ITypeDefinition? ElementType) : IAnalysisMetadata;