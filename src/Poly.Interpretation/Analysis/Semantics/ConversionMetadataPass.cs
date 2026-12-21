using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Introspection;

namespace Poly.Interpretation.Analysis.Semantics;

/// <summary>Records structured metadata for every implicit and explicit conversion an analysis
/// accepts, using the one conversion rule table for the verdict. Runs after compatibility
/// checking so the recorded sites include rewrites and target-typed expressions.</summary>
internal sealed class ConversionMetadataAnalyzer : INodeAnalyzer {
    public const string Id = "ConversionMetadata";
    public string PassName => Id;

    public void Analyze(AnalysisContext context, Node node) {
        Visit(context, node, node.Location, returnTarget: null, yieldTarget: null);
        ConversionRecorder.Publish(context);
    }

    private static void Visit(
        AnalysisContext context,
        Node? node,
        SourceLocation? span,
        ITypeDefinition? returnTarget,
        ITypeDefinition? yieldTarget,
        bool declarationCast = false) {
        if (node is null)
            return;
        ExecutionStack.Ensure();
        span = node.Location ?? span;
        switch (node) {
            case TypeCast cast: {
                    var source = TypeOf(context, cast.Operand);
                    var target = TypeOf(context, cast.TargetTypeReference) ?? TypeOf(context, cast);
                    Visit(context, cast.Operand, span, returnTarget, yieldTarget);
                    Record(context, cast, source, target, isImplicit: declarationCast,
                        ConstantValueOf(context, cast.Operand), span);
                    return;
                }
            case Assignment assignment: {
                    var declaration = assignment.Destination is Variable variable
                        && ReferenceEquals(StoredLambdaBinding.BindingOf(context, variable), variable);
                    if (declaration && assignment.Value is TypeCast declarationValue) {
                        Visit(context, declarationValue, span, returnTarget, yieldTarget, declarationCast: true);
                        Visit(context, assignment.Destination, span, returnTarget, yieldTarget);
                        return;
                    }
                    Visit(context, assignment.Value, span, returnTarget, yieldTarget);
                    Visit(context, assignment.Destination, span, returnTarget, yieldTarget);
                    var target = AssignmentTargetType(context, assignment.Destination);
                    var source = TypeOf(context, assignment.Value);
                    if (assignment.IsCompound) {
                        var kind = CompoundAssignmentConversion.Classify(assignment, context, context.TypeSystem);
                        if (kind is CompoundConversionKind.Implicit or CompoundConversionKind.Explicit) {
                            Record(context, assignment, source, target, isImplicit: kind is CompoundConversionKind.Implicit,
                                ConstantValueOf(context, assignment.Value), span);
                        }
                    }
                    else if (!declaration) {
                        Record(context, assignment, source, target, isImplicit: true,
                            ConstantValueOf(context, assignment.Value), span);
                    }
                    else {
                        Record(context, assignment, source, target, isImplicit: true,
                            ConstantValueOf(context, assignment.Value), span);
                    }
                    return;
                }
            case Return ret: {
                    Visit(context, ret.Value, span, returnTarget, yieldTarget);
                    var target = context.GetMetadata<TypeAndMemberResolver.ReturnSlotMetadata>(ret)?.Type ?? returnTarget;
                    Record(context, ret, TypeOf(context, ret.Value), target, isImplicit: true,
                        ConstantValueOf(context, ret.Value), span);
                    return;
                }
            case Invoke invoke: {
                    Visit(context, invoke.Delegate, span, returnTarget, yieldTarget);
                    foreach (var typeArgument in invoke.TypeArguments)
                        Visit(context, typeArgument, span, returnTarget, yieldTarget);
                    foreach (var argument in invoke.Arguments)
                        Visit(context, argument, span, returnTarget, yieldTarget);
                    var parameters = InvokeParameterTypes(context, invoke);
                    var expanded = context.GetMetadata<ParamsExpansionMetadata>(invoke)?.Expanded == true;
                    RecordArguments(context, invoke, invoke.Arguments, parameters, expanded, span);
                    return;
                }
            case New created: {
                    Visit(context, created.Type, span, returnTarget, yieldTarget);
                    foreach (var argument in created.Arguments)
                        Visit(context, argument, span, returnTarget, yieldTarget);
                    if (context.GetResolvedMember(created) is ITypeConstructor constructor) {
                        var parameters = constructor.Parameters?.Select(static p => p.ParameterTypeDefinition).ToArray() ?? [];
                        var expanded = context.GetMetadata<ParamsExpansionMetadata>(created)?.Expanded == true;
                        RecordArguments(context, created, created.Arguments, parameters, expanded, span);
                    }
                    return;
                }
            case BaseConstructorInvocationNode baseInvocation: {
                    foreach (var argument in baseInvocation.Arguments)
                        Visit(context, argument, span, returnTarget, yieldTarget);
                    if (context.GetResolvedMember(baseInvocation) is ITypeConstructor constructor) {
                        var parameters = constructor.Parameters?.Select(static p => p.ParameterTypeDefinition).ToArray() ?? [];
                        var expanded = context.GetMetadata<ParamsExpansionMetadata>(baseInvocation)?.Expanded == true;
                        RecordArguments(context, baseInvocation, baseInvocation.Arguments, parameters, expanded, span);
                    }
                    return;
                }
            case IndexAccess indexAccess: {
                    Visit(context, indexAccess.Value, span, returnTarget, yieldTarget);
                    foreach (var argument in indexAccess.Arguments)
                        Visit(context, argument, span, returnTarget, yieldTarget);
                    var parameters = IndexParameterTypes(context, indexAccess);
                    for (var i = 0; i < indexAccess.Arguments.Length && i < parameters.Length; i++)
                        Record(context, indexAccess.Arguments[i], TypeOf(context, indexAccess.Arguments[i]),
                            parameters[i], isImplicit: true,
                            ConstantValueOf(context, indexAccess.Arguments[i]), span);
                    return;
                }
            case WithExpression withExpression: {
                    Visit(context, withExpression.Target, span, returnTarget, yieldTarget);
                    var members = context.GetMetadata<WithExpressionMembersMetadata>(withExpression)?.Members;
                    foreach (var assignment in withExpression.Assignments) {
                        Visit(context, assignment.Value, span, returnTarget, yieldTarget);
                        if (members is not null && members.TryGetValue(assignment.Name, out var member))
                            Record(context, assignment.Value, TypeOf(context, assignment.Value),
                                member.MemberTypeDefinition, isImplicit: true,
                                ConstantValueOf(context, assignment.Value), span);
                    }
                    return;
                }
            case Conditional conditional: {
                    Visit(context, conditional.Condition, span, returnTarget, yieldTarget);
                    Visit(context, conditional.IfTrue, span, returnTarget, yieldTarget);
                    Visit(context, conditional.IfFalse, span, returnTarget, yieldTarget);
                    var target = TypeOf(context, conditional);
                    Record(context, conditional.IfTrue, TypeOf(context, conditional.IfTrue), target,
                        isImplicit: true, ConstantValueOf(context, conditional.IfTrue), span);
                    Record(context, conditional.IfFalse, TypeOf(context, conditional.IfFalse), target,
                        isImplicit: true, ConstantValueOf(context, conditional.IfFalse), span);
                    return;
                }
            case Coalesce coalesce: {
                    Visit(context, coalesce.LeftHandValue, span, returnTarget, yieldTarget);
                    Visit(context, coalesce.RightHandValue, span, returnTarget, yieldTarget);
                    var target = TypeOf(context, coalesce) ?? TypeOf(context, coalesce.LeftHandValue);
                    Record(context, coalesce.RightHandValue, TypeOf(context, coalesce.RightHandValue),
                        target, isImplicit: true, ConstantValueOf(context, coalesce.RightHandValue), span);
                    return;
                }
            case ForEachLoop loop: {
                    Visit(context, loop.Collection, span, returnTarget, yieldTarget);
                    Visit(context, loop.DeclaredType, span, returnTarget, yieldTarget);
                    Visit(context, loop.Body, span, returnTarget, yieldTarget);
                    if (loop.DeclaredType is not null) {
                        var element = context.GetMetadata<ForEachElementTypeMetadata>(loop)?.ElementType;
                        var declared = TypeOf(context, loop.DeclaredType);
                        Record(context, loop, element, declared, isImplicit: true, null, span);
                    }
                    return;
                }
            case YieldStatement yieldStatement: {
                    Visit(context, yieldStatement.Value, span, returnTarget, yieldTarget);
                    Record(context, yieldStatement, TypeOf(context, yieldStatement.Value), yieldTarget,
                        isImplicit: true, ConstantValueOf(context, yieldStatement.Value), span);
                    return;
                }
            case SwitchStatement switchStatement: {
                    Visit(context, switchStatement.Value, span, returnTarget, yieldTarget);
                    var target = TypeOf(context, switchStatement);
                    foreach (var item in switchStatement.Cases) {
                        Visit(context, item.Pattern, span, returnTarget, yieldTarget);
                        Visit(context, item.Body, span, returnTarget, yieldTarget);
                        Record(context, item.Body, TypeOf(context, item.Body), target, isImplicit: true,
                            ConstantValueOf(context, item.Body), span);
                    }
                    if (switchStatement.DefaultCase is not null) {
                        Visit(context, switchStatement.DefaultCase, span, returnTarget, yieldTarget);
                        Record(context, switchStatement.DefaultCase, TypeOf(context, switchStatement.DefaultCase),
                            target, isImplicit: true, ConstantValueOf(context, switchStatement.DefaultCase), span);
                    }
                    return;
                }
            case MethodDefinitionNode method: {
                    var declared = TypeOf(context, method.ReturnType);
                    foreach (var parameter in method.Parameters ?? [])
                        VisitParameter(context, parameter, span, returnTarget, yieldTarget);
                    if (method.Body is not null) {
                        var yieldElement = method.IsAsync || declared is null
                            ? null : context.TypeSystem.ElementType(declared);
                        Visit(context, method.Body, span, method.IsAsync ? null : declared, yieldElement);
                    }
                    return;
                }
            case PropertyDefinitionNode property: {
                    var target = TypeOf(context, property.MemberType);
                    foreach (var parameter in property.IndexParameters ?? [])
                        VisitParameter(context, parameter, span, returnTarget, yieldTarget);
                    if (property.Initializer?.Value is { } initializer) {
                        Visit(context, initializer, span, target, yieldTarget);
                        Record(context, property, TypeOf(context, initializer), target, isImplicit: true,
                            ConstantValueOf(context, initializer), span);
                    }
                    if (property.Getter?.Body is { } getterBody) {
                        Visit(context, getterBody, span, target, yieldTarget);
                        if (getterBody is not (Block or Return))
                            Record(context, property, TypeOf(context, getterBody), target, isImplicit: true,
                                ConstantValueOf(context, getterBody), span);
                    }
                    if (property.Setter?.Body is { } setterBody)
                        Visit(context, setterBody, span, returnTarget, yieldTarget);
                    return;
                }
            case FieldDefinitionNode field: {
                    var target = TypeOf(context, field.FieldType);
                    if (field.DefaultValue is { } defaultValue) {
                        Visit(context, defaultValue, span, target, yieldTarget);
                        Record(context, field, TypeOf(context, defaultValue), target, isImplicit: true,
                            ConstantValueOf(context, defaultValue), span);
                    }
                    return;
                }
            case Parameter parameter:
                VisitParameter(context, parameter, span, returnTarget, yieldTarget);
                return;
            case Lambda lambda: {
                    foreach (var parameter in lambda.Parameters)
                        VisitParameter(context, parameter, span, returnTarget, yieldTarget);
                    var lambdaReturn = LambdaReturnType(context, lambda);
                    Visit(context, lambda.Body, span, lambdaReturn, yieldTarget);
                    if (lambda.Body is not (Block or Return))
                        Record(context, lambda, TypeOf(context, lambda.Body), lambdaReturn, isImplicit: true,
                            ConstantValueOf(context, lambda.Body), span);
                    return;
                }
            case TypeAs typeAs: {
                    Visit(context, typeAs.Operand, span, returnTarget, yieldTarget);
                    Visit(context, typeAs.TargetTypeReference, span, returnTarget, yieldTarget);
                    Record(context, typeAs, TypeOf(context, typeAs.Operand),
                        TypeOf(context, typeAs.TargetTypeReference), isImplicit: false,
                        ConstantValueOf(context, typeAs.Operand), span);
                    return;
                }
            case Add or Subtract or Multiply or Divide or Modulo
                or BitwiseAnd or BitwiseOr or BitwiseXor or ShiftLeft or ShiftRight
                or Equal or NotEqual or LessThan or LessThanOrEqual or GreaterThan or GreaterThanOrEqual:
                VisitBinaryOperator(context, node, span, returnTarget, yieldTarget);
                return;
            case UnaryMinus or BitwiseNot:
                VisitUnaryOperator(context, node, span, returnTarget, yieldTarget);
                return;
            case Block block:
                foreach (var child in block.Nodes)
                    Visit(context, child, span, returnTarget, yieldTarget);
                return;
            case Member member:
                Visit(context, member.Value, span, returnTarget, yieldTarget);
                return;
            case NullForgiving forgiving:
                Visit(context, forgiving.Operand, span, returnTarget, yieldTarget);
                return;
            case TryCatchFinally tryCatch:
                Visit(context, tryCatch.TryBlock, span, returnTarget, yieldTarget);
                foreach (var clause in tryCatch.CatchClauses ?? []) {
                    Visit(context, clause.ExceptionType, span, returnTarget, yieldTarget);
                    Visit(context, clause.Body, span, returnTarget, yieldTarget);
                }
                Visit(context, tryCatch.FinallyBlock, span, returnTarget, yieldTarget);
                return;
            case ForLoop loop:
                Visit(context, loop.Initializer, span, returnTarget, yieldTarget);
                Visit(context, loop.Condition, span, returnTarget, yieldTarget);
                Visit(context, loop.Body, span, returnTarget, yieldTarget);
                Visit(context, loop.Increment, span, returnTarget, yieldTarget);
                return;
            default:
                foreach (var child in node.Children)
                    Visit(context, child, span, returnTarget, yieldTarget);
                return;
        }
    }

    private static void VisitParameter(
        AnalysisContext context,
        Parameter parameter,
        SourceLocation? span,
        ITypeDefinition? returnTarget,
        ITypeDefinition? yieldTarget) {
        if (parameter.DefaultValue is not { } defaultValue)
            return;
        Visit(context, defaultValue, span, returnTarget, yieldTarget);
        var target = TypeOf(context, parameter)
            ?? TypeOf(context, context.GetMetadata<ParameterBindingMetadata>(parameter)?.Declaration);
        Record(context, parameter, TypeOf(context, defaultValue), target, isImplicit: true,
            ConstantValueOf(context, defaultValue), span);
    }

    private static void RecordArguments(
        AnalysisContext context,
        Node call,
        IReadOnlyList<Node> arguments,
        IReadOnlyList<ITypeDefinition> parameters,
        bool expanded,
        SourceLocation? span) {
        for (var i = 0; i < arguments.Count; i++) {
            ITypeDefinition? target;
            if (expanded && parameters.Count > 0 && i >= parameters.Count - 1)
                target = context.TypeSystem.ElementType(parameters[^1]);
            else
                target = i < parameters.Count ? parameters[i] : null;
            Record(context, arguments[i], TypeOf(context, arguments[i]), target, isImplicit: true,
                ConstantValueOf(context, arguments[i]), span);
        }
    }

    private static ITypeDefinition[] InvokeParameterTypes(AnalysisContext context, Invoke invoke) {
        IReadOnlyList<Parameter>? lambdaParameters = invoke.Delegate switch {
            Lambda direct => direct.Parameters,
            Variable or Parameter when StoredLambdaBinding.TryGet(context, invoke.Delegate, out var stored)
                && stored is not null => stored.Lambda.Parameters,
            _ => null,
        };
        if (lambdaParameters is not null)
            return [.. lambdaParameters.Select(parameter => TypeOf(context, parameter)).OfType<ITypeDefinition>()];
        return context.GetResolvedMember(invoke) is ITypeMethod method
            ? [.. method.Parameters.Select(static p => p.ParameterTypeDefinition)]
            : [];
    }

    private static ITypeDefinition[] IndexParameterTypes(AnalysisContext context, IndexAccess indexAccess) {
        if (context.GetResolvedMember(indexAccess) is ITypeProperty property)
            return [.. property.Parameters.Select(static p => p.ParameterTypeDefinition)];
        var intType = context.TypeSystem.Resolve("System.Int32");
        return intType is null ? [] : Enumerable.Repeat(intType, indexAccess.Arguments.Length).ToArray();
    }

    private static ITypeDefinition? AssignmentTargetType(AnalysisContext context, Node destination) => destination switch {
        Variable variable => TypeOf(context, variable),
        Parameter parameter => TypeOf(context, parameter),
        Member member => context.GetResolvedMember(member)?.MemberTypeDefinition ?? TypeOf(context, member),
        IndexAccess indexAccess => TypeOf(context, indexAccess),
        _ => null,
    };

    private static ITypeDefinition? LambdaReturnType(AnalysisContext context, Lambda lambda) {
        if (TypeOf(context, lambda) is not { } delegateType)
            return null;
        var invoke = delegateType.Methods.FirstOrDefault(static method => method.Name == "Invoke" && !method.IsStatic);
        var returnType = invoke?.MemberTypeDefinition;
        return returnType is not null && returnType.FullName != "System.Void" ? returnType : null;
    }

    private static void VisitBinaryOperator(
        AnalysisContext context,
        Node node,
        SourceLocation? span,
        ITypeDefinition? returnTarget,
        ITypeDefinition? yieldTarget) {
        var (kind, left, right) = node switch {
            Add n => (OperatorKind.Add, n.LeftHandValue, n.RightHandValue),
            Subtract n => (OperatorKind.Subtract, n.LeftHandValue, n.RightHandValue),
            Multiply n => (OperatorKind.Multiply, n.LeftHandValue, n.RightHandValue),
            Divide n => (OperatorKind.Divide, n.LeftHandValue, n.RightHandValue),
            Modulo n => (OperatorKind.Modulo, n.LeftHandValue, n.RightHandValue),
            BitwiseAnd n => (OperatorKind.BitwiseAnd, n.LeftHandValue, n.RightHandValue),
            BitwiseOr n => (OperatorKind.BitwiseOr, n.LeftHandValue, n.RightHandValue),
            BitwiseXor n => (OperatorKind.BitwiseXor, n.LeftHandValue, n.RightHandValue),
            ShiftLeft n => (OperatorKind.ShiftLeft, n.LeftHandValue, n.RightHandValue),
            ShiftRight n => (OperatorKind.ShiftRight, n.LeftHandValue, n.RightHandValue),
            Equal n => (OperatorKind.Equal, n.LeftHandValue, n.RightHandValue),
            NotEqual n => (OperatorKind.NotEqual, n.LeftHandValue, n.RightHandValue),
            LessThan n => (OperatorKind.LessThan, n.LeftHandValue, n.RightHandValue),
            LessThanOrEqual n => (OperatorKind.LessThanOrEqual, n.LeftHandValue, n.RightHandValue),
            GreaterThan n => (OperatorKind.GreaterThan, n.LeftHandValue, n.RightHandValue),
            GreaterThanOrEqual n => (OperatorKind.GreaterThanOrEqual, n.LeftHandValue, n.RightHandValue),
            _ => (OperatorKind.Add, null, null),
        };
        Visit(context, left, span, returnTarget, yieldTarget);
        Visit(context, right, span, returnTarget, yieldTarget);
        var leftType = TypeOf(context, left);
        var rightType = TypeOf(context, right);
        if (leftType is null || rightType is null)
            return;
        var leftUnderlying = context.TypeSystem.NullableOf(leftType) ?? leftType;
        var rightUnderlying = context.TypeSystem.NullableOf(rightType) ?? rightType;
        var resolution = context.TypeSystem.Operator(kind, leftUnderlying, rightUnderlying);
        if (resolution is null)
            return;
        var parameters = resolution.Parameters.Select(static p => p.ParameterTypeDefinition).ToArray();
        if (parameters.Length != 2)
            return;
        RecordOperatorOperand(context, left, leftType, parameters[0], span);
        RecordOperatorOperand(context, right, rightType, parameters[1], span);
    }

    private static void VisitUnaryOperator(
        AnalysisContext context,
        Node node,
        SourceLocation? span,
        ITypeDefinition? returnTarget,
        ITypeDefinition? yieldTarget) {
        var (kind, operand) = node switch {
            UnaryMinus n => (OperatorKind.UnaryMinus, n.Operand),
            BitwiseNot n => (OperatorKind.BitwiseNot, n.Operand),
            _ => (OperatorKind.UnaryMinus, (Node?)null),
        };
        Visit(context, operand, span, returnTarget, yieldTarget);
        var operandType = TypeOf(context, operand);
        if (operandType is null)
            return;
        var underlying = context.TypeSystem.NullableOf(operandType) ?? operandType;
        var resolution = context.TypeSystem.Operator(kind, underlying, null);
        var parameter = resolution?.Parameters.FirstOrDefault()?.ParameterTypeDefinition;
        if (parameter is not null)
            RecordOperatorOperand(context, operand, operandType, parameter, span);
    }

    private static void RecordOperatorOperand(
        AnalysisContext context,
        Node? operand,
        ITypeDefinition? source,
        ITypeDefinition parameter,
        SourceLocation? span) {
        if (operand is null || source is null)
            return;
        var target = context.TypeSystem.NullableOf(source) is not null
            ? context.TypeSystem.NullableOf(parameter) ?? parameter
            : parameter;
        Record(context, operand, source, target, isImplicit: true, ConstantValueOf(context, operand), span);
    }

    private static void Record(
        AnalysisContext context,
        Node site,
        ITypeDefinition? source,
        ITypeDefinition? target,
        bool isImplicit,
        object? constant,
        SourceLocation? span) =>
        ConversionRecorder.Record(context, site, source, target, isImplicit, constant, span);

    private static ITypeDefinition? TypeOf(AnalysisContext context, Node? node) {
        if (node is null)
            return null;
        return context.GetResolvedType(node)
            ?? context.GetResolvedType(context.GetEffectiveNode(node));
    }

    private static object? ConstantValueOf(AnalysisContext context, Node? node) =>
        node is null ? null : ConversionRules.ConstantValueOf(context, node);
}
