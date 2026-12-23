using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;
using Poly.Interpretation.Vm.Abi;

namespace Poly.Interpretation.Analysis.Semantics;

internal sealed partial class TypeAndMemberResolver {
    /// <summary>An expected type at a consumer slot: its resolved definition when analysis can
    /// state it, and the declaration's type syntax when the owner is generic and only the closed
    /// call site can resolve it.</summary>
    private readonly record struct ExpectedType(ITypeDefinition? Type, Node? Syntax) {
        public bool IsSet => Type is not null || Syntax is not null;
    }

    /// <summary>A conditional whose type came from its target/null-arm typing rather than a
    /// common type of its arms; folding a null branch away would lose that type.</summary>
    internal sealed record TargetTypedConditionalMetadata : IAnalysisMetadata {
        public static readonly TargetTypedConditionalMetadata Instance = new();
    }

    internal static bool IsUnresolvedTargetTypedDefault(Node? node) {
        while (node is NullForgiving { Operand: { } operand })
            node = operand;
        return node is Default { TargetType: null };
    }

    /// <summary>The backward expected-type pass for contextual defaults and target-typed
    /// conditionals. It runs once after the pre-order resolution walk, when every declared type,
    /// member binding and return slot is known.</summary>
    private static void ApplyExpectedTypes(AnalysisContext context, Node root) {
        VisitExpected(context, root, default, default, default, null);
    }

    /// <summary>The one decision point for a child's expected type in its parent slot.</summary>
    private static ExpectedType ExpectedTypeOf(
        AnalysisContext context,
        Node parent,
        Node child,
        ExpectedType parentExpected,
        ExpectedType returnExpected,
        ExpectedType yieldExpected,
        AstTypeDefinition? enclosing) {
        switch (parent) {
            case TypeCast cast when ReferenceEquals(child, cast.Operand):
                return ExpectedFromTypeSyntax(context, cast.TargetTypeReference, enclosing);
            case Assignment assignment when ReferenceEquals(child, assignment.Value):
                return AssignmentTargetExpectation(context, assignment, enclosing);
            case Return:
                return returnExpected;
            case YieldStatement:
                return yieldExpected;
            case Parameter parameter when ReferenceEquals(child, parameter.DefaultValue):
                return ParameterExpectation(context, parameter, enclosing);
            case NewArray newArray when ReferenceEquals(child, newArray.Length):
                return NamedExpected(context, "System.Int32");
            case IfStatement ifStatement when ReferenceEquals(child, ifStatement.Condition):
                return NamedExpected(context, "System.Boolean");
            case WhileLoop whileLoop when ReferenceEquals(child, whileLoop.Condition):
                return NamedExpected(context, "System.Boolean");
            case DoWhileLoop doWhileLoop when ReferenceEquals(child, doWhileLoop.Condition):
                return NamedExpected(context, "System.Boolean");
            case ForLoop forLoop when ReferenceEquals(child, forLoop.Condition):
                return NamedExpected(context, "System.Boolean");
            case Conditional conditional when ReferenceEquals(child, conditional.Condition):
                return NamedExpected(context, "System.Boolean");
            case Not:
                return NamedExpected(context, "System.Boolean");
            case And:
                return NamedExpected(context, "System.Boolean");
            case Or:
                return NamedExpected(context, "System.Boolean");
            case Equal equal:
                return ReferenceEquals(child, equal.LeftHandValue)
                    ? ExpectedFromNode(context, equal.RightHandValue)
                    : ReferenceEquals(child, equal.RightHandValue)
                        ? ExpectedFromNode(context, equal.LeftHandValue)
                        : default;
            case NotEqual notEqual:
                return ReferenceEquals(child, notEqual.LeftHandValue)
                    ? ExpectedFromNode(context, notEqual.RightHandValue)
                    : ReferenceEquals(child, notEqual.RightHandValue)
                        ? ExpectedFromNode(context, notEqual.LeftHandValue)
                        : default;
            case Invoke invoke:
                return InvokeExpectedTypeOf(context, invoke, child, returnExpected, yieldExpected, enclosing);
            case New created:
                return NewExpectedTypeOf(context, created, child, returnExpected, yieldExpected, enclosing);
            case BaseConstructorInvocationNode baseInvocation:
                return BaseConstructorExpectedTypeOf(context, baseInvocation, child, returnExpected, yieldExpected, enclosing);
            case IndexAccess indexAccess:
                return IndexAccessExpectedTypeOf(context, indexAccess, child, returnExpected, yieldExpected, enclosing);
            case WithExpression withExpression:
                return WithExpectedTypeOf(context, withExpression, child, returnExpected, yieldExpected, enclosing);
            case ThrowStatement or ThrowExpression:
                return NamedExpected(context, "System.Exception");
            case PropertyDefinitionNode property when ReferenceEquals(child, property.Initializer):
                return ExpectedFromTypeSyntax(context, property.MemberType, enclosing);
            case FieldDefinitionNode field when ReferenceEquals(child, field.DefaultValue):
                return ExpectedFromTypeSyntax(context, field.FieldType, enclosing);
            case PropertyInitializerDefinitionNode initializer when ReferenceEquals(child, initializer.Value):
                return parentExpected;
            default:
                return default;
        }
    }

    private static void VisitExpected(
        AnalysisContext context,
        Node node,
        ExpectedType expected,
        ExpectedType returnExpected,
        ExpectedType yieldExpected,
        AstTypeDefinition? enclosing) {
        ExecutionStack.Ensure();
        switch (node) {
            case TypeDefinitionNode typeDefinition: {
                    var nested = context.GetMetadata<TypeDefinitionMetadata>(typeDefinition)?.TypeDefinition as AstTypeDefinition
                        ?? enclosing;
                    VisitChildren(context, node, expected, returnExpected, yieldExpected, nested);
                    return;
                }
            case MethodDefinitionNode method: {
                    var methodReturn = MethodReturnExpectation(context, method, enclosing);
                    var element = YieldExpectation(context, method.ReturnType, KnownType(context, method.ReturnType), enclosing);
                    foreach (var child in method.Children) {
                        if (ReferenceEquals(child, method.Body))
                            VisitExpected(context, child, methodReturn, methodReturn, element, enclosing);
                        else if (ReferenceEquals(child, method.ReturnType))
                            continue;
                        else if (child is Parameter parameter)
                            VisitParameter(context, parameter, returnExpected, yieldExpected, enclosing);
                        else
                            VisitExpected(context, child, ExpectedTypeOf(context, method, child, expected, methodReturn, element, enclosing),
                                methodReturn, element, enclosing);
                    }
                    return;
                }
            case PropertyDefinitionNode property: {
                    var propertyExpected = ExpectedFromTypeSyntax(context, property.MemberType, enclosing);
                    if (property.Initializer?.Value is { } initializerValue)
                        VisitExpected(context, initializerValue, propertyExpected, returnExpected, yieldExpected, enclosing);
                    if (property.Getter?.Body is { } getterBody)
                        VisitExpected(context, getterBody, propertyExpected, propertyExpected, yieldExpected, enclosing);
                    if (property.Setter?.Body is { } setterBody)
                        VisitExpected(context, setterBody, default, returnExpected, yieldExpected, enclosing);
                    foreach (var parameter in property.IndexParameters ?? [])
                        VisitParameter(context, parameter, returnExpected, yieldExpected, enclosing);
                    return;
                }
            case FieldDefinitionNode field: {
                    var fieldExpected = ExpectedFromTypeSyntax(context, field.FieldType, enclosing);
                    if (field.DefaultValue is { } defaultValue)
                        VisitExpected(context, defaultValue, fieldExpected, returnExpected, yieldExpected, enclosing);
                    return;
                }
            case Lambda lambda: {
                    var lambdaReturn = LambdaReturnExpectation(context, expected, lambda, enclosing);
                    foreach (var parameter in lambda.Parameters)
                        VisitParameter(context, parameter, returnExpected, yieldExpected, enclosing);
                    VisitExpected(context, lambda.Body, lambdaReturn, lambdaReturn, expected, enclosing);
                    RepairLambda(context, lambda);
                    return;
                }
            case Parameter parameter:
                VisitParameter(context, parameter, returnExpected, yieldExpected, enclosing);
                return;
            case NullForgiving forgiving: {
                    VisitExpected(context, forgiving.Operand, expected, returnExpected, yieldExpected, enclosing);
                    var inner = KnownType(context, forgiving.Operand);
                    if (inner is not null)
                        context.SetResolvedType(forgiving, inner);
                    return;
                }
            case TargetTypedNew targetTypedNew:
                VisitTargetTypedNew(context, targetTypedNew, expected, returnExpected, yieldExpected, enclosing);
                return;
            case CollectionExpression collectionExpression:
                VisitCollectionExpression(context, collectionExpression, expected, returnExpected, yieldExpected, enclosing);
                return;
            case SwitchExpression switchExpression:
                VisitSwitchExpression(context, switchExpression, expected, returnExpected, yieldExpected, enclosing);
                return;
            case Default defaultLiteral:
                if (defaultLiteral.TargetType is null)
                    StampDefault(context, defaultLiteral, expected, enclosing);
                return;
            case Conditional conditional:
                VisitConditional(context, conditional, expected, returnExpected, yieldExpected, enclosing);
                return;
            case Coalesce coalesce:
                VisitCoalesce(context, coalesce, returnExpected, yieldExpected, enclosing);
                return;
            case Equal equal:
                VisitTypedComparison(context, equal.LeftHandValue, equal.RightHandValue, returnExpected, yieldExpected, enclosing);
                return;
            case NotEqual notEqual:
                VisitTypedComparison(context, notEqual.LeftHandValue, notEqual.RightHandValue, returnExpected, yieldExpected, enclosing);
                return;
            case Assignment assignment: {
                    var target = AssignmentTargetExpectation(context, assignment, enclosing);
                    VisitExpected(context, assignment.Value, target, returnExpected, yieldExpected, enclosing);
                    VisitExpected(context, assignment.Destination, default, returnExpected, yieldExpected, enclosing);
                    var valueType = KnownType(context, assignment.Value);
                    if (valueType is not null)
                        context.SetResolvedType(assignment, valueType);
                    return;
                }
            case Return ret: {
                    if (ret.Value is not null) {
                        VisitExpected(context, ret.Value, returnExpected, returnExpected, yieldExpected, enclosing);
                        var valueType = KnownType(context, ret.Value);
                        if (valueType is not null)
                            context.SetResolvedType(ret, valueType);
                    }
                    return;
                }
            case YieldStatement yield:
                if (yield.Value is not null)
                    VisitExpected(context, yield.Value, yieldExpected, returnExpected, yieldExpected, enclosing);
                return;
            case Invoke invoke: {
                    VisitInvoke(context, invoke, expected, returnExpected, yieldExpected, enclosing);
                    return;
                }
            case IndexAccess indexAccess: {
                    VisitExpected(context, indexAccess.Value, default, returnExpected, yieldExpected, enclosing);
                    var argumentExpectations = IndexArgumentExpectations(context, indexAccess, enclosing);
                    for (var i = 0; i < indexAccess.Arguments.Length; i++)
                        VisitExpected(context, indexAccess.Arguments[i],
                            i < argumentExpectations.Length ? argumentExpectations[i] : default,
                            returnExpected, yieldExpected, enclosing);
                    var resolved = KnownType(context, indexAccess);
                    if (resolved is not null)
                        context.SetResolvedType(indexAccess, resolved);
                    return;
                }
            case Block block: {
                    for (var i = 0; i < block.Nodes.Count; i++) {
                        var child = block.Nodes[i];
                        var childExpected = i == block.Nodes.Count - 1 && expected.IsSet && child is not Statement
                            ? expected
                            : ExpectedTypeOf(context, block, child, expected, returnExpected, yieldExpected, enclosing);
                        VisitExpected(context, child, childExpected, returnExpected, yieldExpected, enclosing);
                    }
                    if (KnownType(context, block) is null && KnownBlockType(context, block) is { } yieldType)
                        context.SetResolvedType(block, yieldType);
                    return;
                }
            case SwitchStatement switchStatement: {
                    foreach (var item in switchStatement.Cases) {
                        VisitExpected(context, item.Pattern, default, returnExpected, yieldExpected, enclosing);
                        if (item.Guard is not null)
                            VisitExpected(context, item.Guard, NamedExpected(context, "System.Boolean"), returnExpected, yieldExpected, enclosing);
                        VisitExpected(context, item.Body, default, returnExpected, yieldExpected, enclosing);
                    }
                    if (switchStatement.Value is not null)
                        VisitExpected(context, switchStatement.Value, default, returnExpected, yieldExpected, enclosing);
                    if (switchStatement.DefaultCase is not null)
                        VisitExpected(context, switchStatement.DefaultCase, default, returnExpected, yieldExpected, enclosing);
                    var switchType = KnownType(context, switchStatement);
                    if (switchType is not null)
                        context.SetResolvedType(switchStatement, switchType);
                    return;
                }
            case TryCatchFinally tryCatch:
                VisitChildren(context, node, expected, returnExpected, yieldExpected, enclosing);
                return;
            case WithExpression withExpression: {
                    VisitExpected(context, withExpression.Target, default, returnExpected, yieldExpected, enclosing);
                    var assignments = WithAssignmentExpectations(context, withExpression, enclosing);
                    for (var i = 0; i < withExpression.Assignments.Count; i++)
                        VisitExpected(context, withExpression.Assignments[i].Value,
                            i < assignments.Length ? assignments[i] : default,
                            returnExpected, yieldExpected, enclosing);
                    return;
                }
            case New created: {
                    VisitChildren(context, node, default, returnExpected, yieldExpected, enclosing);
                    return;
                }
            case BaseConstructorInvocationNode baseInvocation: {
                    VisitChildren(context, node, default, returnExpected, yieldExpected, enclosing);
                    return;
                }
            case ThrowStatement throwStatement:
                VisitExpected(context, throwStatement.Exception, NamedExpected(context, "System.Exception"),
                    returnExpected, yieldExpected, enclosing);
                return;
            case ThrowExpression throwExpression:
                VisitExpected(context, throwExpression.Value, NamedExpected(context, "System.Exception"),
                    returnExpected, yieldExpected, enclosing);
                return;
            case Member member:
                VisitExpected(context, member.Value, default, returnExpected, yieldExpected, enclosing);
                return;
            default:
                VisitChildren(context, node, expected, returnExpected, yieldExpected, enclosing);
                return;
        }
    }

    private static void VisitChildren(
        AnalysisContext context,
        Node node,
        ExpectedType expected,
        ExpectedType returnExpected,
        ExpectedType yieldExpected,
        AstTypeDefinition? enclosing) {
        foreach (var child in node.Children) {
            var childExpected = ExpectedTypeOf(context, node, child, expected, returnExpected, yieldExpected, enclosing);
            VisitExpected(context, child, childExpected, returnExpected, yieldExpected, enclosing);
        }
    }

    private static void VisitParameter(
        AnalysisContext context,
        Parameter parameter,
        ExpectedType returnExpected,
        ExpectedType yieldExpected,
        AstTypeDefinition? enclosing) {
        if (parameter.DefaultValue is { } defaultValue)
            VisitExpected(context, defaultValue, ParameterExpectation(context, parameter, enclosing),
                returnExpected, yieldExpected, enclosing);
    }

    private static void VisitInvoke(
        AnalysisContext context,
        Invoke invoke,
        ExpectedType expected,
        ExpectedType returnExpected,
        ExpectedType yieldExpected,
        AstTypeDefinition? enclosing) {
        if (invoke.Delegate is Lambda inlineLambda) {
            var lambdaReturn = LambdaReturnExpectation(context, expected, inlineLambda, enclosing);
            foreach (var parameter in inlineLambda.Parameters)
                VisitParameter(context, parameter, returnExpected, yieldExpected, enclosing);
            VisitExpected(context, inlineLambda.Body, lambdaReturn, lambdaReturn, default, enclosing);
            RepairLambda(context, inlineLambda);
        }
        else {
            VisitExpected(context, invoke.Delegate, default, returnExpected, yieldExpected, enclosing);
        }
        var parameters = InvokeParameterExpectations(context, invoke, enclosing);
        for (var i = 0; i < invoke.Arguments.Length; i++)
            VisitExpected(context, invoke.Arguments[i],
                i < parameters.Length ? parameters[i] : default,
                returnExpected, yieldExpected, enclosing);
        var resolved = KnownType(context, invoke)
            ?? (invoke.Delegate is Lambda invokeLambda ? KnownType(context, invokeLambda.Body) : null);
        if (resolved is not null)
            context.SetResolvedType(invoke, resolved);
    }

    private static ExpectedType InvokeExpectedTypeOf(
        AnalysisContext context,
        Invoke invoke,
        Node child,
        ExpectedType returnExpected,
        ExpectedType yieldExpected,
        AstTypeDefinition? enclosing) {
        var parameters = InvokeParameterExpectations(context, invoke, enclosing);
        for (var i = 0; i < invoke.Arguments.Length; i++)
            if (ReferenceEquals(child, invoke.Arguments[i]))
                return i < parameters.Length ? parameters[i] : default;
        return default;
    }

    private static ExpectedType[] InvokeParameterExpectations(
        AnalysisContext context, Invoke invoke, AstTypeDefinition? enclosing) {
        IReadOnlyList<Node> arguments = invoke.Arguments;
        if (invoke.Delegate is Lambda lambda)
            return LambdaParameterExpectations(context, lambda, arguments.Count, enclosing);
        if (invoke.Delegate is Variable or Parameter
            && StoredLambdaBinding.TryGet(context, invoke.Delegate, out var stored) && stored is not null)
            return LambdaParameterExpectations(context, stored.Lambda, arguments.Count, enclosing);
        var method = context.GetResolvedMember(invoke) as ITypeMethod;
        if (method is null)
            return [];
        var parameters = method.Parameters.ToArray();
        var expanded = context.GetMetadata<ParamsExpansionMetadata>(invoke)?.Expanded == true;
        var result = new ExpectedType[arguments.Count];
        for (var i = 0; i < result.Length; i++) {
            if (expanded && parameters.Length > 0 && i >= parameters.Length - 1) {
                var element = context.TypeSystem.ElementType(parameters[^1].ParameterTypeDefinition);
                result[i] = element is null ? default : new ExpectedType(element, null);
                continue;
            }
            if (i >= parameters.Length)
                continue;
            result[i] = ParameterExpectation(context, method, parameters[i], i, enclosing);
        }
        return result;
    }

    private static ExpectedType[] LambdaParameterExpectations(
        AnalysisContext context, Lambda lambda, int count, AstTypeDefinition? enclosing) {
        var result = new ExpectedType[count];
        for (var i = 0; i < count && i < lambda.Parameters.Count; i++)
            result[i] = ParameterExpectation(context, lambda.Parameters[i], enclosing);
        return result;
    }

    private static ExpectedType[] IndexArgumentExpectations(
        AnalysisContext context, IndexAccess indexAccess, AstTypeDefinition? enclosing) {
        if (context.GetResolvedMember(indexAccess) is ITypeProperty property) {
            var parameters = property.Parameters.ToArray();
            var result = new ExpectedType[indexAccess.Arguments.Length];
            for (var i = 0; i < result.Length; i++) {
                if (i < parameters.Length)
                    result[i] = new ExpectedType(parameters[i].ParameterTypeDefinition, ParameterSyntax(property, i));
                else
                    result[i] = NamedExpected(context, "System.Int32");
            }
            return result;
        }
        var fallback = new ExpectedType[indexAccess.Arguments.Length];
        var indexType = NamedExpected(context, "System.Int32");
        for (var i = 0; i < fallback.Length; i++)
            fallback[i] = indexType;
        return fallback;
    }

    private static Node? ParameterSyntax(ITypeProperty property, int index) {
        if (property is AstPropertyDefinition ast
            && ast.Definition.IndexParameters is { } parameters
            && index < parameters.Count)
            return parameters[index].TypeReference;
        return null;
    }

    private static ExpectedType IndexAccessExpectedTypeOf(
        AnalysisContext context,
        IndexAccess indexAccess,
        Node child,
        ExpectedType returnExpected,
        ExpectedType yieldExpected,
        AstTypeDefinition? enclosing) {
        var expectations = IndexArgumentExpectations(context, indexAccess, enclosing);
        for (var i = 0; i < indexAccess.Arguments.Length; i++)
            if (ReferenceEquals(child, indexAccess.Arguments[i]))
                return i < expectations.Length ? expectations[i] : default;
        return default;
    }

    private static ExpectedType WithExpectedTypeOf(
        AnalysisContext context,
        WithExpression withExpression,
        Node child,
        ExpectedType returnExpected,
        ExpectedType yieldExpected,
        AstTypeDefinition? enclosing) {
        var expectations = WithAssignmentExpectations(context, withExpression, enclosing);
        for (var i = 0; i < withExpression.Assignments.Count; i++)
            if (ReferenceEquals(child, withExpression.Assignments[i].Value))
                return i < expectations.Length ? expectations[i] : default;
        return default;
    }

    private static ExpectedType[] WithAssignmentExpectations(
        AnalysisContext context, WithExpression withExpression, AstTypeDefinition? enclosing) {
        var members = context.GetMetadata<WithExpressionMembersMetadata>(withExpression)?.Members;
        var result = new ExpectedType[withExpression.Assignments.Count];
        if (members is null)
            return result;
        for (var i = 0; i < result.Length; i++) {
            if (members.TryGetValue(withExpression.Assignments[i].Name, out var member))
                result[i] = MemberExpectation(member);
        }
        return result;
    }

    private static ExpectedType NewExpectedTypeOf(
        AnalysisContext context,
        New created,
        Node child,
        ExpectedType returnExpected,
        ExpectedType yieldExpected,
        AstTypeDefinition? enclosing) {
        if (context.GetResolvedMember(created) is not ITypeConstructor constructor)
            return default;
        var parameters = constructor.Parameters?.ToArray() ?? [];
        for (var i = 0; i < created.Arguments.Length; i++)
            if (ReferenceEquals(child, created.Arguments[i]) && i < parameters.Length)
                return ParameterExpectation(context, constructor, parameters[i], i, enclosing);
        return default;
    }

    private static ExpectedType BaseConstructorExpectedTypeOf(
        AnalysisContext context,
        BaseConstructorInvocationNode baseInvocation,
        Node child,
        ExpectedType returnExpected,
        ExpectedType yieldExpected,
        AstTypeDefinition? enclosing) {
        if (context.GetResolvedMember(baseInvocation) is not ITypeConstructor constructor)
            return default;
        var parameters = constructor.Parameters?.ToArray() ?? [];
        for (var i = 0; i < baseInvocation.Arguments.Count; i++)
            if (ReferenceEquals(child, baseInvocation.Arguments[i]) && i < parameters.Length)
                return ParameterExpectation(context, constructor, parameters[i], i, enclosing);
        return default;
    }

    private static void VisitTypedComparison(
        AnalysisContext context,
        Node left,
        Node right,
        ExpectedType returnExpected,
        ExpectedType yieldExpected,
        AstTypeDefinition? enclosing) {
        var leftPre = KnownType(context, left);
        var rightPre = KnownType(context, right);
        var leftExpected = IsTypelessArm(left) && rightPre is not null
            ? new ExpectedType(rightPre, null)
            : default;
        var rightExpected = IsTypelessArm(right) && leftPre is not null
            ? new ExpectedType(leftPre, null)
            : default;
        VisitExpected(context, left, leftExpected, returnExpected, yieldExpected, enclosing);
        VisitExpected(context, right, rightExpected, returnExpected, yieldExpected, enclosing);
    }


    /// <summary>The target type an expected-type slot supplies, from its resolved definition or
    /// its declaration syntax when a generic owner left only the syntax.</summary>
    private static ITypeDefinition? ExpectedTargetType(
        AnalysisContext context, ExpectedType expected, AstTypeDefinition? enclosing) {
        if (expected.Type is not null)
            return expected.Type;
        if (expected.Syntax is not null)
            return KnownType(context, expected.Syntax)
                ?? ResolveNodeType(context, expected.Syntax)
                ?? ExpectedFromTypeSyntax(context, expected.Syntax, enclosing).Type;
        return null;
    }

    private static bool IsUsableTargetType(ITypeDefinition? type) =>
        type is not null && !string.Equals(type.FullName, "System.Void", StringComparison.Ordinal);

    private static void VisitTargetTypedNew(
        AnalysisContext context,
        TargetTypedNew targetTypedNew,
        ExpectedType expected,
        ExpectedType returnExpected,
        ExpectedType yieldExpected,
        AstTypeDefinition? enclosing) {
        var targetType = ExpectedTargetType(context, expected, enclosing);
        if (!IsUsableTargetType(targetType)) {
            context.ReportError(targetTypedNew,
                "a target-typed 'new()' requires an expected target type.");
            foreach (var argument in targetTypedNew.Arguments)
                VisitExpected(context, argument, default, returnExpected, yieldExpected, enclosing);
            return;
        }
        context.SetResolvedType(targetTypedNew, targetType!);
        var constructor = ConstructorInvocationSemanticResolver.ResolveConstructorForNode(
            context, targetType, targetTypedNew.Arguments, targetTypedNew);
        if (constructor is not null)
            context.SetResolvedMember(targetTypedNew, constructor);
        var parameters = constructor?.Parameters?.ToArray() ?? [];
        for (var i = 0; i < targetTypedNew.Arguments.Length; i++) {
            var argumentExpectation = constructor is not null && i < parameters.Length
                ? ParameterExpectation(context, constructor, parameters[i], i, enclosing)
                : default;
            VisitExpected(context, targetTypedNew.Arguments[i], argumentExpectation,
                returnExpected, yieldExpected, enclosing);
        }
    }

    private static void VisitCollectionExpression(
        AnalysisContext context,
        CollectionExpression collectionExpression,
        ExpectedType expected,
        ExpectedType returnExpected,
        ExpectedType yieldExpected,
        AstTypeDefinition? enclosing) {
        var targetType = ExpectedTargetType(context, expected, enclosing);
        if (!IsUsableTargetType(targetType)) {
            context.ReportError(collectionExpression,
                "a collection expression requires an expected collection target type.");
            foreach (var element in collectionExpression.Elements)
                VisitExpected(context, element.Value, default, returnExpected, yieldExpected, enclosing);
            return;
        }
        context.SetResolvedType(collectionExpression, targetType!);
        var elementType = context.TypeSystem.ElementType(targetType!);
        if (elementType is null) {
            context.ReportError(collectionExpression,
                $"collection expression target type '{targetType!.Name}' has no element type.");
            foreach (var element in collectionExpression.Elements)
                VisitExpected(context, element.Value, default, returnExpected, yieldExpected, enclosing);
            return;
        }
        var elementExpectation = new ExpectedType(elementType, null);
        foreach (var element in collectionExpression.Elements) {
            VisitExpected(context, element.Value,
                element.IsSpread ? default : elementExpectation,
                returnExpected, yieldExpected, enclosing);
        }
    }

    private static void VisitSwitchExpression(
        AnalysisContext context,
        SwitchExpression switchExpression,
        ExpectedType expected,
        ExpectedType returnExpected,
        ExpectedType yieldExpected,
        AstTypeDefinition? enclosing) {
        VisitExpected(context, switchExpression.Subject, default, returnExpected, yieldExpected, enclosing);
        var targetType = ExpectedTargetType(context, expected, enclosing);
        if (!IsUsableTargetType(targetType))
            targetType = NaturalSwitchExpressionType(context, switchExpression);
        var armExpectation = targetType is null ? default : new ExpectedType(targetType, null);
        foreach (var arm in switchExpression.Arms) {
            VisitExpected(context, arm.Pattern, default, returnExpected, yieldExpected, enclosing);
            if (arm.Guard is not null)
                VisitExpected(context, arm.Guard, NamedExpected(context, "System.Boolean"),
                    returnExpected, yieldExpected, enclosing);
            VisitExpected(context, arm.Value, armExpectation, returnExpected, yieldExpected, enclosing);
        }
        if (targetType is null)
            targetType = NaturalSwitchExpressionType(context, switchExpression);
        if (targetType is not null)
            context.SetResolvedType(switchExpression, targetType);
        if (!IsExhaustiveSwitchExpression(switchExpression))
            context.ReportError(switchExpression,
                "switch expression is not exhaustive: add a discard arm '_' (or both boolean arms).");
    }

    private static ITypeDefinition? NaturalSwitchExpressionType(
        AnalysisContext context, SwitchExpression switchExpression) {
        var arms = new List<ITypeDefinition>();
        foreach (var arm in switchExpression.Arms) {
            if (KnownType(context, arm.Value) is { } armType)
                arms.Add(armType);
        }
        if (arms.Count == 0)
            return null;
        var lift = arms.Any(IsNullableType);
        var peeled = arms.Select(arm => PeelNullable(context, arm)).ToList();
        var common = peeled.GetCommonType(context.TypeSystem);
        var resolved = common is null ? arms[0] : Lift(context, common, lift);
        if (lift && common is not null)
            return Lift(context, common, lift: true);
        return resolved;
    }

    private static bool IsExhaustiveSwitchExpression(SwitchExpression switchExpression) {
        if (switchExpression.Arms.Count == 0)
            return false;
        if (switchExpression.Arms.Any(static arm => arm.Pattern is DiscardPattern or VarPattern))
            return true;
        var constants = switchExpression.Arms
            .Where(static arm => arm.Guard is null && arm.Pattern is ConstantPattern)
            .Select(static arm => ((ConstantPattern)arm.Pattern).Value is Constant { Value: var value } ? value : null)
            .ToArray();
        return constants.Length == switchExpression.Arms.Count
            && constants.Contains(true) && constants.Contains(false)
            && constants.All(static value => value is bool);
    }

    private static void VisitCoalesce(
        AnalysisContext context,
        Coalesce coalesce,
        ExpectedType returnExpected,
        ExpectedType yieldExpected,
        AstTypeDefinition? enclosing) {
        var rightPre = KnownType(context, coalesce.RightHandValue);
        var leftTypeless = IsTypelessArm(coalesce.LeftHandValue);
        var leftExpected = leftTypeless && rightPre is not null
            ? new ExpectedType(rightPre, null)
            : default;
        VisitExpected(context, coalesce.LeftHandValue, leftExpected, returnExpected, yieldExpected, enclosing);
        var leftType = KnownType(context, coalesce.LeftHandValue);
        ExpectedType rightExpected = default;
        if (IsTypelessArm(coalesce.RightHandValue) && leftType is not null) {
            var expected = IsNullableType(leftType) ? PeelNullable(context, leftType) : leftType;
            rightExpected = new ExpectedType(expected, null);
        }
        VisitExpected(context, coalesce.RightHandValue, rightExpected, returnExpected, yieldExpected, enclosing);
        var resolved = ResolveCoalesceType(context, coalesce);
        if (resolved is not null)
            context.SetResolvedType(coalesce, resolved);
    }

    private static void VisitConditional(
        AnalysisContext context,
        Conditional conditional,
        ExpectedType expected,
        ExpectedType returnExpected,
        ExpectedType yieldExpected,
        AstTypeDefinition? enclosing) {
        VisitExpected(context, conditional.Condition, NamedExpected(context, "System.Boolean"),
            returnExpected, yieldExpected, enclosing);
        var ifTrue = KnownType(context, conditional.IfTrue);
        var ifFalse = KnownType(context, conditional.IfFalse);
        var trueArm = Unwrap(conditional.IfTrue);
        var falseArm = Unwrap(conditional.IfFalse);
        var trueTypeless = IsTypelessArm(trueArm);
        var falseTypeless = IsTypelessArm(falseArm);
        ExpectedType trueExpected = default;
        ExpectedType falseExpected = default;
        ITypeDefinition? targetType = null;
        var targeted = false;

        if (trueTypeless && falseTypeless) {
            if (TryTargetConditional(context, conditional, expected, enclosing, out targetType)) {
                trueExpected = expected;
                falseExpected = expected;
                targeted = true;
            }
        }
        else if (trueTypeless) {
            if (conditional.IfFalse is Conditional
                && TryTargetConditional(context, conditional, expected, enclosing, out targetType)) {
                trueExpected = expected;
                falseExpected = expected;
                targeted = true;
            }
            else if (trueArm is Default { TargetType: null } && ifFalse is not null) {
                trueExpected = new ExpectedType(ifFalse, null);
            }
            else if (trueArm is Constant { Value: null } && ifFalse is not null
                && SyntaxTypeCompatibilityAnalyzer.AcceptsNull(context.TypeSystem, ifFalse)) {
                targetType = ifFalse;
            }
            else if (TryTargetConditional(context, conditional, expected, enclosing, out targetType)) {
                trueExpected = expected;
                falseExpected = expected;
                targeted = true;
            }
        }
        else if (falseTypeless) {
            if (conditional.IfTrue is Conditional
                && TryTargetConditional(context, conditional, expected, enclosing, out targetType)) {
                trueExpected = expected;
                falseExpected = expected;
                targeted = true;
            }
            else if (falseArm is Default { TargetType: null } && ifTrue is not null) {
                falseExpected = new ExpectedType(ifTrue, null);
            }
            else if (falseArm is Constant { Value: null } && ifTrue is not null
                && SyntaxTypeCompatibilityAnalyzer.AcceptsNull(context.TypeSystem, ifTrue)) {
                targetType = ifTrue;
            }
            else if (TryTargetConditional(context, conditional, expected, enclosing, out targetType)) {
                trueExpected = expected;
                falseExpected = expected;
                targeted = true;
            }
        }
        else if (TryTargetConditional(context, conditional, expected, enclosing, out targetType)) {
            trueExpected = expected;
            falseExpected = expected;
            targeted = true;
        }

        VisitExpected(context, conditional.IfTrue, trueExpected, returnExpected, yieldExpected, enclosing);
        VisitExpected(context, conditional.IfFalse, falseExpected, returnExpected, yieldExpected, enclosing);

        ITypeDefinition? resolved = null;
        if (targeted) {
            resolved = targetType;
            if (resolved is null && expected.Type is not null)
                resolved = expected.Type;
        }
        else if (targetType is not null) {
            resolved = targetType;
        }
        else {
            resolved = ResolveNaturalConditionalType(context, conditional);
        }
        if (resolved is not null)
            context.SetResolvedType(conditional, resolved);
        if (targeted || targetType is not null)
            context.SetMetadata(conditional, TargetTypedConditionalMetadata.Instance);
    }

    private static bool TryTargetConditional(
        AnalysisContext context,
        Conditional conditional,
        ExpectedType expected,
        AstTypeDefinition? enclosing,
        out ITypeDefinition? type) {
        type = null;
        if (!expected.IsSet)
            return false;
        if (expected.Type is not null && string.Equals(expected.Type.FullName, "System.Void", StringComparison.Ordinal))
            return false;
        if (!TargetSoundForArm(context, conditional.IfTrue, expected)
            || !TargetSoundForArm(context, conditional.IfFalse, expected))
            return false;
        type = expected.Type;
        return true;
    }

    private static bool TargetSoundForArm(AnalysisContext context, Node arm, ExpectedType target) {
        var unwrapped = Unwrap(arm);
        if (unwrapped is Default { TargetType: null } or TargetTypedNew or CollectionExpression or SwitchExpression)
            return true;
        if (unwrapped is Conditional nested)
            return TargetSoundForArm(context, nested.IfTrue, target)
                && TargetSoundForArm(context, nested.IfFalse, target);
        if (unwrapped is Constant { Value: null })
            return target.Type is not null && SyntaxTypeCompatibilityAnalyzer.AcceptsNull(context.TypeSystem, target.Type);
        if (target.Type is null)
            return false;
        var source = KnownType(context, arm);
        return source is not null && SoundConditionalArm(context, arm, source, target.Type);
    }

    private static bool SoundConditionalArm(
        AnalysisContext context, Node arm, ITypeDefinition source, ITypeDefinition target) {
        if (TypeDefinitionExtensions.IsSameType(source, target))
            return true;
        var destination = IsNullableType(target) ? PeelNullable(context, target) : target;
        return ConvertsImplicitlyTo(context, source, destination, ConversionRules.ConstantValueOf(context, arm));
    }

    private static ITypeDefinition? ResolveNaturalConditionalType(AnalysisContext context, Conditional cond) {
        var ifTrue = KnownType(context, cond.IfTrue);
        var ifFalse = KnownType(context, cond.IfFalse);
        if (IsTypelessArm(cond.IfTrue) && IsTypelessArm(cond.IfFalse))
            return null;
        if (IsTypelessArm(cond.IfFalse) && cond.IfFalse is Constant { Value: null }) {
            return ifTrue is not null && SyntaxTypeCompatibilityAnalyzer.AcceptsNull(context.TypeSystem, ifTrue) ? ifTrue : null;
        }
        if (IsTypelessArm(cond.IfTrue) && cond.IfTrue is Constant { Value: null }) {
            return ifFalse is not null && SyntaxTypeCompatibilityAnalyzer.AcceptsNull(context.TypeSystem, ifFalse) ? ifFalse : null;
        }
        if (IsTypelessArm(cond.IfTrue))
            return ifFalse;
        if (IsTypelessArm(cond.IfFalse))
            return ifTrue;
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
        if (ifTrue is not null && !string.Equals(ifTrue.FullName, "System.Void", StringComparison.Ordinal))
            return ifTrue;
        return ifFalse ?? ifTrue;
    }

    private static Node Unwrap(Node node) {
        while (node is NullForgiving { Operand: { } operand })
            node = operand;
        return node;
    }

    private static bool IsTypelessArm(Node node) =>
        Unwrap(node) is Default { TargetType: null } or Constant { Value: null }
            or TargetTypedNew or CollectionExpression or SwitchExpression;

    private static void StampDefault(
        AnalysisContext context, Default defaultLiteral, ExpectedType expected, AstTypeDefinition? enclosing) {
        if (!expected.IsSet)
            return;
        var useSyntax = expected.Syntax is not null
            && enclosing is not null
            && AbiEmitter.OwnerGenericParameterOf(expected.Syntax, enclosing, context.TypeSystem).IsErased;
        if (useSyntax) {
            var ownerReplacement = new Default(expected.Syntax) { Location = defaultLiteral.Location };
            context.SetNodeReplacement(defaultLiteral, ownerReplacement);
            return;
        }
        if (expected.Type is null)
            return;
        var typeReference = new TypeDefinitionReference(expected.Type);
        var replacement = new Default(typeReference) { Location = defaultLiteral.Location };
        context.SetResolvedType(typeReference, expected.Type);
        context.SetResolvedType(replacement, expected.Type);
        context.SetResolvedType(defaultLiteral, expected.Type);
        context.SetNodeReplacement(defaultLiteral, replacement);
    }

    private static void RepairLambda(AnalysisContext context, Lambda lambda) {
        if (KnownType(context, lambda.Body) is null)
            return;
        var current = KnownType(context, lambda);
        if (current is not null
            && !string.Equals(current.FullName, "System.Object", StringComparison.Ordinal)
            && !string.Equals(current.FullName, "System.Action", StringComparison.Ordinal))
            return;
        var resolved = ResolveLambdaType(context, lambda);
        if (resolved is not null)
            context.SetResolvedType(lambda, resolved);
    }

    private static ITypeDefinition? KnownBlockType(AnalysisContext context, Block block) {
        if (DominatingReturnValue(context, block) is { } dominant && KnownType(context, dominant) is { } dominantType)
            return dominantType;
        foreach (var node in block.Nodes)
            if (KnownTypeFromReturn(context, node) is { } fromReturn)
                return fromReturn;
        return null;
    }

    private static ITypeDefinition? KnownTypeFromReturn(AnalysisContext context, Node node) {
        if (node is Lambda)
            return null;
        if (node is Return { Value: { } value } && KnownType(context, value) is { } type)
            return type;
        foreach (var child in node.Children)
            if (KnownTypeFromReturn(context, child) is { } found)
                return found;
        return null;
    }

    private static ITypeDefinition? KnownType(AnalysisContext context, Node node) {
        if (context.GetNodeReplacement(node) is { } replacement && !ReferenceEquals(replacement, node)
            && context.GetResolvedType(replacement) is { } replacementType)
            return replacementType;
        return context.GetResolvedType(node);
    }

    private static ExpectedType ExpectedFromTypeSyntax(
        AnalysisContext context, Node? syntax, AstTypeDefinition? enclosing) {
        if (syntax is null)
            return default;
        var type = KnownType(context, syntax) ?? ResolveNodeType(context, syntax);
        return new ExpectedType(type, syntax);
    }

    private static ExpectedType ExpectedFromNode(AnalysisContext context, Node node) =>
        new(KnownType(context, node), null);

    private static ExpectedType NamedExpected(AnalysisContext context, string fullName) =>
        new(context.TypeSystem.Resolve(fullName), null);

    private static ExpectedType ParameterExpectation(
        AnalysisContext context, Parameter parameter, AstTypeDefinition? enclosing) {
        if (parameter.TypeReference is not null)
            return ExpectedFromTypeSyntax(context, parameter.TypeReference, enclosing);
        var declaration = context.GetMetadata<ParameterBindingMetadata>(parameter)?.Declaration ?? parameter;
        if (declaration.TypeReference is not null)
            return ExpectedFromTypeSyntax(context, declaration.TypeReference, enclosing);
        var type = ResolveParameterType(context, declaration);
        return type is null ? default : new ExpectedType(type, null);
    }

    private static ExpectedType ParameterExpectation(
        AnalysisContext context,
        ITypeMember owner,
        IParameter parameter,
        int index,
        AstTypeDefinition? enclosing) {
        Node? syntax = owner switch {
            AstMethodDefinition ast when ast.DefinitionNode.Parameters is { } parameters && index < parameters.Count
                => parameters[index].TypeReference,
            AstConstructorDefinition constructor when constructor.Definition.Parameters is { } parameters && index < parameters.Count
                => parameters[index].TypeReference,
            _ => null,
        };
        return new ExpectedType(parameter.ParameterTypeDefinition, syntax);
    }

    private static ExpectedType MemberExpectation(ITypeMember member) => member switch {
        AstFieldDefinition field => new ExpectedType(field.MemberTypeDefinition, field.Definition.FieldType),
        AstPropertyDefinition property => new ExpectedType(property.MemberTypeDefinition, property.Definition.MemberType),
        _ => new ExpectedType(member.MemberTypeDefinition, null),
    };

    private static ExpectedType AssignmentTargetExpectation(
        AnalysisContext context, Assignment assignment, AstTypeDefinition? enclosing) {
        switch (assignment.Destination) {
            case Variable variable: {
                    var binding = StoredLambdaBinding.BindingOf(context, variable);
                    if (ReferenceEquals(binding, variable)) {
                        return variable.DeclaredType is { } declared
                            ? ExpectedFromTypeSyntax(context, declared, enclosing)
                            : default;
                    }
                    var type = ResolveNodeType(context, variable);
                    if (type is null)
                        return default;
                    Node? syntax = variable.OutType
                        ?? (binding is Variable { DeclaredType: { } bindingDeclared } ? bindingDeclared : null);
                    return new ExpectedType(type, syntax);
                }
            case Parameter parameter:
                return ParameterExpectation(context, parameter, enclosing);
            case Member member:
                if (context.GetResolvedMember(member) is { } resolvedMember)
                    return MemberExpectation(resolvedMember);
                var memberType = MemberTypeForAssignmentTarget(context, member);
                return memberType is null ? default : new ExpectedType(memberType, null);
            case IndexAccess indexAccess: {
                    var type = ResolveNodeType(context, indexAccess);
                    return type is null ? default : new ExpectedType(type, null);
                }
            default:
                return default;
        }
    }

    private static ExpectedType MethodReturnExpectation(
        AnalysisContext context, MethodDefinitionNode method, AstTypeDefinition? enclosing) {
        var declared = ResolveNodeType(context, method.ReturnType);
        if (method.IsAsync && declared is not null && AwaitPattern.TryBind(declared) is { } awaitable) {
            var resultType = context.TypeSystem.ClrDefinitionOf(awaitable.GetResult.ReturnType);
            var resultSyntax = AsyncResultSyntax(method.ReturnType);
            return new ExpectedType(resultType, resultSyntax);
        }
        return new ExpectedType(declared, method.ReturnType);
    }

    private static Node? AsyncResultSyntax(Node returnSyntax) => returnSyntax switch {
        NamedTypeReference { TypeArguments: [var argument] } => argument,
        OptionalTypeReference optional => AsyncResultSyntax(optional.InnerType),
        _ => null,
    };

    private static ExpectedType LambdaReturnExpectation(
        AnalysisContext context, ExpectedType expected, Lambda lambda, AstTypeDefinition? enclosing) {
        if (expected.IsSet) {
            if (expected.Type is not null) {
                var invoke = expected.Type.Methods.WithName("Invoke").FirstOrDefault(static method => !method.IsStatic);
                if (invoke?.MemberTypeDefinition is { } returnType
                    && !string.Equals(returnType.FullName, "System.Void", StringComparison.Ordinal)) {
                    Node? syntax = null;
                    if (expected.Syntax is NamedTypeReference { TypeArguments: { Count: > 0 } arguments })
                        syntax = arguments[^1];
                    return new ExpectedType(returnType, syntax);
                }
            }
            return ExpectedFromTypeSyntax(context, expected.Syntax, enclosing);
        }
        var resolved = ResolveNodeType(context, lambda);
        if (resolved is not null) {
            var invoke = resolved.Methods.WithName("Invoke").FirstOrDefault(static method => !method.IsStatic);
            if (invoke?.MemberTypeDefinition is { } returnType)
                return new ExpectedType(returnType, null);
        }
        return default;
    }

    private static ExpectedType YieldExpectation(
        AnalysisContext context, Node? returnSyntax, ITypeDefinition? declaredReturn, AstTypeDefinition? enclosing) {
        if (returnSyntax is CollectionTypeReference collection)
            return ExpectedFromTypeSyntax(context, collection.ElementType, enclosing);
        if (returnSyntax is NamedTypeReference { TypeArguments: [var element] })
            return ExpectedFromTypeSyntax(context, element, enclosing);
        if (declaredReturn is not null && context.TypeSystem.ElementType(declaredReturn) is { } elementType)
            return new ExpectedType(elementType, null);
        return default;
    }
}
