using System.Diagnostics;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Introspection;

namespace Poly.Interpretation.Analysis.Semantics;

/// <summary>Records structured metadata for every implicit and explicit conversion an analysis
/// accepts, using the one conversion rule table for the verdict. The standard pipeline runs it after
/// compatibility checking so the recorded sites include rewrites and target-typed expressions.</summary>
internal sealed class ConversionMetadataAnalyzer : INodeAnalyzer {
    public const string Id = "ConversionMetadata";
    public string PassName => Id;

    public void Analyze(AnalysisContext context, Node node) {
        Visit(context, node, node.Location, returnTarget: null, yieldTarget: null, ranges: new RangeEnvironment());
        ConversionRecorder.Publish(context);
    }

    private static void Visit(
        AnalysisContext context,
        Node? node,
        SourceLocation? span,
        ITypeDefinition? returnTarget,
        ITypeDefinition? yieldTarget,
        RangeEnvironment? ranges = null) {
        if (node is null)
            return;
        ranges ??= new RangeEnvironment();
        ExecutionStack.Ensure();
        span = node.Location ?? span;
        if (context.GetMetadata<WrittenVariableMetadata>(node) is not null) {
            var written = new HashSet<string>(StringComparer.Ordinal);
            CollectVariableNames(node, written);
            foreach (var name in written)
                ranges.Forget(name);
        }
        switch (node) {
            case IArgumentConversionNode argumentNode: {
                    foreach (var argument in argumentNode.Arguments)
                        Visit(context, argument, span, returnTarget, yieldTarget, ranges);
                    if (context.GetResolvedMember((Node)argumentNode) is ITypeConstructor constructor) {
                        var parameters = constructor.Parameters?.Select(static p => p.ParameterTypeDefinition).ToArray() ?? [];
                        var expanded = context.GetMetadata<ParamsExpansionMetadata>((Node)argumentNode)?.Expanded == true;
                        RecordArguments(context, (Node)argumentNode, argumentNode.Arguments, parameters, expanded, span);
                    }
                    return;
                }
            case IImplicitConversionNode conversionNode: {
                    Visit(context, conversionNode.Value, span, returnTarget, yieldTarget, ranges);
                    var source = conversionNode.SourceType is { } sourceType
                        ? TypeOf(context, sourceType)
                        : TypeOf(context, conversionNode.Value);
                    var target = TypeOf(context, conversionNode.TargetType);
                    Record(context, (Node)conversionNode, source, target, isImplicit: true, conversionNode.Value, span);
                    return;
                }
            case TypeCast cast: {
                    var source = TypeOf(context, cast.Operand);
                    var target = TypeOf(context, cast.TargetTypeReference) ?? TypeOf(context, cast);
                    Visit(context, cast.Operand, span, returnTarget, yieldTarget, ranges);
                    var isImplicit = context.GetMetadata<InsertedImplicitCastMetadata>(cast) is not null;
                    var explicitDecision = !isImplicit && source is not null && target is not null
                        ? ExplicitCastAnalysis.Analyze(context, cast, source, target, ranges)
                        : ExplicitCastDecision.NotApplicable;
                    Record(context, cast, source, target,
                        isImplicit: isImplicit,
                        cast.Operand, span, preOperandNode: cast.Operand, explicitDecision: explicitDecision);
                    return;
                }
            case Assignment assignment: {
                    Visit(context, assignment.Value, span, returnTarget, yieldTarget, ranges);
                    Visit(context, assignment.Destination, span, returnTarget, yieldTarget, ranges);
                    var target = AssignmentTargetType(context, assignment.Destination);
                    var source = TypeOf(context, assignment.Value);
                    if (assignment.IsCompound) {
                        var kind = CompoundAssignmentConversion.Classify(assignment, context, context.TypeSystem);
                        if (kind is CompoundConversionKind.Implicit or CompoundConversionKind.Explicit) {
                            // A compound assignment's result conversion is applied by the language, never written,
                            // even when §12.21.4 applies the explicit-result rule.
                            var rangePreserving = kind is CompoundConversionKind.Explicit
                                && CompoundAssignmentConversion.PreservesResultRange(assignment, context, context.TypeSystem);
                            Record(context, assignment, source, target, isImplicit: true,
                                assignment.Value, span, allowExplicitPair: kind is CompoundConversionKind.Explicit,
                                rangePreserving: rangePreserving);
                        }
                        else if (assignment.Destination is not Member && source is not null && target is not null) {
                            var implicitPair = ConversionRules.Classify(context.TypeSystem, source, target, explicitAllowed: false).Exists;
                            if (implicitPair)
                                Record(context, assignment, source, target, isImplicit: true, assignment.Value, span);
                            else if (ConversionRules.Classify(context.TypeSystem, source, target, explicitAllowed: true).Exists)
                                Record(context, assignment, source, target, isImplicit: true, null, span, allowExplicitPair: true);
                        }
                    }
                    else {
                        Record(context, assignment, source, target, isImplicit: true,
                            assignment.Value, span);
                    }
                    if (assignment.Destination is Variable destination
                        && context.TypeSystem.Rule<ITypeShapeRules>() is { } assignmentShapes) {
                        ranges.InvalidatePredicatesReading(destination.Name);
                        ranges.Set(destination.Name,
                            ExplicitCastAnalysis.RangeOf(context, assignment.Value, ranges, assignmentShapes));
                        if (ExplicitCastAnalysis.IsPredicateExpression(context.GetEffectiveNode(assignment.Value)))
                            ranges.SetPredicate(destination.Name, assignment.Value);
                        else
                            ranges.RemovePredicate(destination.Name);
                    }
                    return;
                }
            case Return ret: {
                    Visit(context, ret.Value, span, returnTarget, yieldTarget, ranges);
                    var target = context.GetMetadata<TypeAndMemberResolver.ReturnSlotMetadata>(ret)?.Type ?? returnTarget;
                    Record(context, ret, TypeOf(context, ret.Value), target, isImplicit: true,
                        ret.Value, span);
                    return;
                }
            case Invoke invoke: {
                    Visit(context, invoke.Delegate, span, returnTarget, yieldTarget, ranges);
                    foreach (var typeArgument in invoke.TypeArguments)
                        Visit(context, typeArgument, span, returnTarget, yieldTarget, ranges);
                    foreach (var argument in invoke.Arguments)
                        Visit(context, argument, span, returnTarget, yieldTarget, ranges);
                    RecordReceiverBoxing(context, invoke.Delegate, context.GetResolvedMember(invoke), span);
                    var parameters = InvokeParameterTypes(context, invoke);
                    var expanded = context.GetMetadata<ParamsExpansionMetadata>(invoke)?.Expanded == true;
                    RecordArguments(context, invoke, invoke.Arguments, parameters, expanded, span);
                    return;
                }
            case New created: {
                    Visit(context, created.Type, span, returnTarget, yieldTarget, ranges);
                    foreach (var argument in created.Arguments)
                        Visit(context, argument, span, returnTarget, yieldTarget, ranges);
                    if (context.GetResolvedMember(created) is ITypeConstructor constructor) {
                        var parameters = constructor.Parameters?.Select(static p => p.ParameterTypeDefinition).ToArray() ?? [];
                        var expanded = context.GetMetadata<ParamsExpansionMetadata>(created)?.Expanded == true;
                        RecordArguments(context, created, created.Arguments, parameters, expanded, span);
                    }
                    return;
                }
            case TargetTypedNew targetTypedNew: {
                    foreach (var argument in targetTypedNew.Arguments)
                        Visit(context, argument, span, returnTarget, yieldTarget, ranges);
                    if (context.GetResolvedMember(targetTypedNew) is ITypeConstructor constructor) {
                        var parameters = constructor.Parameters?.Select(static p => p.ParameterTypeDefinition).ToArray() ?? [];
                        var expanded = context.GetMetadata<ParamsExpansionMetadata>(targetTypedNew)?.Expanded == true;
                        RecordArguments(context, targetTypedNew, targetTypedNew.Arguments, parameters, expanded, span);
                    }
                    return;
                }
            case CollectionExpression collectionExpression: {
                    foreach (var element in collectionExpression.Elements)
                        Visit(context, element.Value, element.Value.Location ?? span, returnTarget, yieldTarget, ranges);
                    var target = TypeOf(context, collectionExpression);
                    var elementType = target is null ? null : context.TypeSystem.ElementType(target);
                    if (elementType is not null) {
                        foreach (var element in collectionExpression.Elements) {
                            var source = element.IsSpread
                                ? (TypeOf(context, element.Value) is { } spreadType
                                    ? context.TypeSystem.ElementType(spreadType) ?? spreadType
                                    : null)
                                : TypeOf(context, element.Value);
                            Record(context, element.Value, source, elementType, isImplicit: true,
                                element.Value, element.Value.Location ?? span);
                        }
                    }
                    return;
                }
            case BaseConstructorInvocationNode baseInvocation: {
                    foreach (var argument in baseInvocation.Arguments)
                        Visit(context, argument, span, returnTarget, yieldTarget, ranges);
                    if (context.GetResolvedMember(baseInvocation) is ITypeConstructor constructor) {
                        var parameters = constructor.Parameters?.Select(static p => p.ParameterTypeDefinition).ToArray() ?? [];
                        var expanded = context.GetMetadata<ParamsExpansionMetadata>(baseInvocation)?.Expanded == true;
                        RecordArguments(context, baseInvocation, baseInvocation.Arguments, parameters, expanded, span);
                    }
                    return;
                }
            case IndexAccess indexAccess: {
                    Visit(context, indexAccess.Value, span, returnTarget, yieldTarget, ranges);
                    foreach (var argument in indexAccess.Arguments)
                        Visit(context, argument, span, returnTarget, yieldTarget, ranges);
                    var parameters = IndexParameterTypes(context, indexAccess);
                    for (var i = 0; i < indexAccess.Arguments.Length && i < parameters.Length; i++)
                        Record(context, indexAccess.Arguments[i], TypeOf(context, indexAccess.Arguments[i]),
                            parameters[i], isImplicit: true,
                            indexAccess.Arguments[i], span);
                    return;
                }
            case WithExpression withExpression: {
                    Visit(context, withExpression.Target, span, returnTarget, yieldTarget, ranges);
                    var members = context.GetMetadata<WithExpressionMembersMetadata>(withExpression)?.Members;
                    foreach (var assignment in withExpression.Assignments) {
                        Visit(context, assignment.Value, span, returnTarget, yieldTarget, ranges);
                        if (members is not null && members.TryGetValue(assignment.Name, out var member))
                            Record(context, assignment.Value, TypeOf(context, assignment.Value),
                                member.MemberTypeDefinition, isImplicit: true,
                                assignment.Value, span);
                    }
                    return;
                }
            case Conditional conditional: {
                    Visit(context, conditional.Condition, span, returnTarget, yieldTarget, ranges);
                    var trueRanges = ranges.Clone();
                    var falseRanges = ranges.Clone();
                    if (context.TypeSystem.Rule<ITypeShapeRules>() is { } conditionalShapes) {
                        ExplicitCastAnalysis.ApplyAssumptions(context, conditional.Condition, true, trueRanges, conditionalShapes);
                        ExplicitCastAnalysis.ApplyAssumptions(context, conditional.Condition, false, falseRanges, conditionalShapes);
                    }
                    Visit(context, conditional.IfTrue, span, returnTarget, yieldTarget, trueRanges);
                    Visit(context, conditional.IfFalse, span, returnTarget, yieldTarget, falseRanges);
                    trueRanges.UnionWith(falseRanges);
                    ranges.Apply(trueRanges);
                    var target = TypeOf(context, conditional);
                    Record(context, conditional.IfTrue, TypeOf(context, conditional.IfTrue), target,
                        isImplicit: true, conditional.IfTrue, span);
                    Record(context, conditional.IfFalse, TypeOf(context, conditional.IfFalse), target,
                        isImplicit: true, conditional.IfFalse, span);
                    return;
                }
            case IfStatement ifStatement: {
                    Visit(context, ifStatement.Condition, span, returnTarget, yieldTarget, ranges);
                    var thenRanges = ranges.Clone();
                    var elseRanges = ranges.Clone();
                    if (context.TypeSystem.Rule<ITypeShapeRules>() is { } ifShapes) {
                        ExplicitCastAnalysis.ApplyAssumptions(context, ifStatement.Condition, true, thenRanges, ifShapes);
                        ExplicitCastAnalysis.ApplyAssumptions(context, ifStatement.Condition, false, elseRanges, ifShapes);
                    }
                    Visit(context, ifStatement.ThenBranch, span, returnTarget, yieldTarget, thenRanges);
                    var thenTerminates = Terminates(ifStatement.ThenBranch);
                    if (ifStatement.ElseBranch is not null) {
                        Visit(context, ifStatement.ElseBranch, span, returnTarget, yieldTarget, elseRanges);
                        var elseTerminates = Terminates(ifStatement.ElseBranch);
                        if (thenTerminates && !elseTerminates)
                            ranges.Apply(elseRanges);
                        else if (!thenTerminates && elseTerminates)
                            ranges.Apply(thenRanges);
                        else if (!thenTerminates && !elseTerminates) {
                            thenRanges.UnionWith(elseRanges);
                            ranges.Apply(thenRanges);
                        }
                    }
                    else if (thenTerminates) {
                        ranges.Apply(elseRanges);
                    }
                    else {
                        // Without a terminating then branch the guarded range holds only inside it.
                        elseRanges.UnionWith(thenRanges);
                        ranges.Apply(elseRanges);
                    }
                    return;
                }
            case Coalesce coalesce: {
                    Visit(context, coalesce.LeftHandValue, span, returnTarget, yieldTarget, ranges);
                    Visit(context, coalesce.RightHandValue, span, returnTarget, yieldTarget, ranges);
                    var target = TypeOf(context, coalesce) ?? TypeOf(context, coalesce.LeftHandValue);
                    var leftType = TypeOf(context, coalesce.LeftHandValue);
                    var leftSource = leftType is null ? null : context.TypeSystem.NullableOf(leftType) ?? leftType;
                    if (leftSource is not null && target is not null)
                        Record(context, coalesce.LeftHandValue, leftSource, target, isImplicit: true,
                            coalesce.LeftHandValue, span);
                    Record(context, coalesce.RightHandValue, TypeOf(context, coalesce.RightHandValue),
                        target, isImplicit: true, coalesce.RightHandValue, span);
                    return;
                }
            case ForEachLoop loop: {
                    Visit(context, loop.Collection, span, returnTarget, yieldTarget, ranges);
                    Visit(context, loop.DeclaredType, span, returnTarget, yieldTarget, ranges);
                    var loopWrites = CollectWrittenNames(context, loop.Body);
                    loopWrites.Add(loop.LoopVariable.Name);
                    var loopRanges = ranges.Clone();
                    ForgetNames(loopRanges, loopWrites);
                    Visit(context, loop.Body, span, returnTarget, yieldTarget, loopRanges);
                    ranges.Clear();
                    var collectionType = TypeOf(context, loop.Collection);
                    if (collectionType is not null && collectionType.FullName.EndsWith("[]", StringComparison.Ordinal)
                        && context.TypeSystem.Resolve("System.Collections.IEnumerable") is { } enumerable)
                        Record(context, loop.Collection, collectionType, enumerable, isImplicit: true, null,
                            loop.Collection.Location ?? span);
                    if (loop.DeclaredType is not null) {
                        var element = context.GetMetadata<ForEachElementTypeMetadata>(loop)?.ElementType
                            ?? (collectionType is not null ? context.TypeSystem.ElementType(collectionType) : null);
                        var declared = TypeOf(context, loop.DeclaredType);
                        Record(context, loop, element, declared, isImplicit: true, null, span, allowExplicitPair: true);
                    }
                    return;
                }
            case YieldStatement yieldStatement: {
                    Visit(context, yieldStatement.Value, span, returnTarget, yieldTarget, ranges);
                    Record(context, yieldStatement, TypeOf(context, yieldStatement.Value), yieldTarget,
                        isImplicit: true, yieldStatement.Value, span);
                    return;
                }
            case SwitchStatement switchStatement: {
                    Visit(context, switchStatement.Value, span, returnTarget, yieldTarget, ranges);
                    var target = TypeOf(context, switchStatement);
                    var afterSwitch = ranges.Clone();
                    foreach (var item in switchStatement.Cases) {
                        var caseRanges = ranges.Clone();
                        Visit(context, item.Pattern, span, returnTarget, yieldTarget, caseRanges);
                        if (item.Guard is not null)
                            Visit(context, item.Guard, span, returnTarget, yieldTarget, caseRanges);
                        Visit(context, item.Body, span, returnTarget, yieldTarget, caseRanges);
                        Record(context, item.Body, TypeOf(context, item.Body), target, isImplicit: true,
                            item.Body, span);
                        afterSwitch.UnionWith(caseRanges);
                    }
                    if (switchStatement.DefaultCase is not null) {
                        var defaultRanges = ranges.Clone();
                        Visit(context, switchStatement.DefaultCase, span, returnTarget, yieldTarget, defaultRanges);
                        Record(context, switchStatement.DefaultCase, TypeOf(context, switchStatement.DefaultCase),
                            target, isImplicit: true, switchStatement.DefaultCase, span);
                        afterSwitch.UnionWith(defaultRanges);
                    }
                    ranges.Apply(afterSwitch);
                    return;
                }
            case SwitchExpression switchExpression: {
                    Visit(context, switchExpression.Subject, span, returnTarget, yieldTarget, ranges);
                    var target = TypeOf(context, switchExpression);
                    RangeEnvironment? afterSwitch = null;
                    foreach (var arm in switchExpression.Arms) {
                        var armRanges = ranges.Clone();
                        Visit(context, arm.Pattern, span, returnTarget, yieldTarget, armRanges);
                        if (arm.Guard is not null)
                            Visit(context, arm.Guard, span, returnTarget, yieldTarget, armRanges);
                        Visit(context, arm.Value, span, returnTarget, yieldTarget, armRanges);
                        Record(context, arm.Value, TypeOf(context, arm.Value), target, isImplicit: true,
                            arm.Value, span);
                        if (afterSwitch is null)
                            afterSwitch = armRanges;
                        else
                            afterSwitch.UnionWith(armRanges);
                    }
                    if (afterSwitch is not null)
                        ranges.Apply(afterSwitch);
                    return;
                }
            case ConstantPattern or RelationalPattern: {
                    var value = node is ConstantPattern cp ? cp.Value : ((RelationalPattern)node).Value;
                    Visit(context, value, span, returnTarget, yieldTarget, ranges);
                    if (value is not IImplicitConversionNode
                        && context.GetMetadata<PatternSubjectMetadata>(node)?.SubjectType is { } subjectType
                        && TypeOf(context, value) is { } sourceType) {
                        Record(context, value, sourceType, subjectType, isImplicit: true,
                            value, span);
                    }
                    return;
                }
            case MethodDefinitionNode method: {
                    var declared = TypeOf(context, method.ReturnType);
                    foreach (var parameter in method.Parameters ?? [])
                        VisitParameter(context, parameter, span, returnTarget, yieldTarget, ranges);
                    if (method.Body is not null) {
                        var yieldElement = method.IsAsync || declared is null
                            ? null : context.TypeSystem.ElementType(declared);
                        var bodyReturn = method.IsAsync
                            ? (declared is null ? null : context.TypeSystem.ElementType(declared))
                            : declared;
                        Visit(context, method.Body, span, bodyReturn, yieldElement);
                    }
                    return;
                }
            case PropertyDefinitionNode property: {
                    var target = TypeOf(context, property.MemberType);
                    foreach (var parameter in property.IndexParameters ?? [])
                        VisitParameter(context, parameter, span, returnTarget, yieldTarget, ranges);
                    if (property.Initializer?.Value is { } initializer) {
                        Visit(context, initializer, span, target, yieldTarget, ranges);
                        Record(context, property, TypeOf(context, initializer), target, isImplicit: true,
                            initializer, span);
                    }
                    if (property.Getter?.Body is { } getterBody) {
                        Visit(context, getterBody, span, target, yieldTarget, ranges);
                        if (getterBody is not (Block or Return))
                            Record(context, property, TypeOf(context, getterBody), target, isImplicit: true,
                                getterBody, span);
                    }
                    if (property.Setter?.Body is { } setterBody)
                        Visit(context, setterBody, span, returnTarget, yieldTarget, ranges);
                    return;
                }
            case FieldDefinitionNode field: {
                    var target = TypeOf(context, field.FieldType);
                    if (field.DefaultValue is { } defaultValue) {
                        Visit(context, defaultValue, span, target, yieldTarget, ranges);
                        Record(context, field, TypeOf(context, defaultValue), target, isImplicit: true,
                            defaultValue, span);
                    }
                    return;
                }
            case Parameter parameter:
                VisitParameter(context, parameter, span, returnTarget, yieldTarget, ranges);
                return;
            case Lambda lambda: {
                    var captured = CollectWrittenNames(context, lambda);
                    ForgetNames(ranges, captured);
                    var lambdaRanges = ranges.Clone();
                    foreach (var parameter in lambda.Parameters)
                        VisitParameter(context, parameter, span, returnTarget, yieldTarget, lambdaRanges);
                    var lambdaReturn = LambdaReturnType(context, lambda);
                    Visit(context, lambda.Body, span, lambdaReturn, yieldTarget, lambdaRanges);
                    if (lambda.Body is not (Block or Return))
                        Record(context, lambda.Body, TypeOf(context, lambda.Body), lambdaReturn, isImplicit: true,
                            lambda.Body, lambda.Body.Location ?? span);
                    return;
                }
            case TypeAs typeAs: {
                    Visit(context, typeAs.Operand, span, returnTarget, yieldTarget, ranges);
                    Visit(context, typeAs.TargetTypeReference, span, returnTarget, yieldTarget, ranges);
                    Record(context, typeAs, TypeOf(context, typeAs.Operand),
                        TypeOf(context, typeAs.TargetTypeReference), isImplicit: false,
                        typeAs.Operand, span);
                    return;
                }
            case Add or Subtract or Multiply or Divide or Modulo
                or BitwiseAnd or BitwiseOr or BitwiseXor or ShiftLeft or ShiftRight
                or Equal or NotEqual or LessThan or LessThanOrEqual or GreaterThan or GreaterThanOrEqual:
                VisitBinaryOperator(context, node, span, returnTarget, yieldTarget, ranges);
                return;
            case And or Or:
                VisitLogicalOperator(context, node, span, returnTarget, yieldTarget, ranges);
                return;
            case UnaryMinus or BitwiseNot:
                VisitUnaryOperator(context, node, span, returnTarget, yieldTarget, ranges);
                return;
            case Block block: {
                    var blockRanges = ranges.Clone();
                    foreach (var child in block.Nodes)
                        Visit(context, child, span, returnTarget, yieldTarget, blockRanges);
                    ranges.Apply(blockRanges, onlyExisting: true);
                    return;
                }
            case Member member:
                Visit(context, member.Value, span, returnTarget, yieldTarget, ranges);
                RecordReceiverBoxing(context, member, context.GetResolvedMember(member), span);
                return;
            case NullForgiving forgiving:
                Visit(context, forgiving.Operand, span, returnTarget, yieldTarget, ranges);
                return;
            case TryCatchFinally tryCatch: {
                    var tryWrites = CollectWrittenNames(context, tryCatch.TryBlock);
                    var tryRanges = ranges.Clone();
                    Visit(context, tryCatch.TryBlock, span, returnTarget, yieldTarget, tryRanges);
                    ForgetNames(tryRanges, tryWrites);
                    var afterTry = tryRanges.Clone();
                    foreach (var clause in tryCatch.CatchClauses ?? []) {
                        var catchRanges = ranges.Clone();
                        ForgetNames(catchRanges, tryWrites);
                        Visit(context, clause.ExceptionType, span, returnTarget, yieldTarget, catchRanges);
                        Visit(context, clause.Filter, span, returnTarget, yieldTarget, catchRanges);
                        foreach (var other in clause.AlsoCatches ?? [])
                            Visit(context, other, span, returnTarget, yieldTarget, catchRanges);
                        Visit(context, clause.Body, span, returnTarget, yieldTarget, catchRanges);
                        ForgetNames(catchRanges, tryWrites);
                        afterTry.UnionWith(catchRanges);
                    }
                    if (tryCatch.FinallyBlock is not null) {
                        var finallyRanges = afterTry.Clone();
                        Visit(context, tryCatch.FinallyBlock, span, returnTarget, yieldTarget, finallyRanges);
                        afterTry = finallyRanges;
                    }
                    ranges.Apply(afterTry);
                    return;
                }
            case ForLoop loop: {
                    var loopRanges = ranges.Clone();
                    Visit(context, loop.Initializer, span, returnTarget, yieldTarget, loopRanges);
                    var loopWrites = new HashSet<string>(StringComparer.Ordinal);
                    loopWrites.UnionWith(CollectWrittenNames(context, loop.Condition));
                    loopWrites.UnionWith(CollectWrittenNames(context, loop.Body));
                    loopWrites.UnionWith(CollectWrittenNames(context, loop.Increment));
                    ForgetNames(loopRanges, loopWrites);
                    Visit(context, loop.Condition, span, returnTarget, yieldTarget, loopRanges);
                    Visit(context, loop.Body, span, returnTarget, yieldTarget, loopRanges);
                    Visit(context, loop.Increment, span, returnTarget, yieldTarget, loopRanges);
                    ranges.Clear();
                    return;
                }
            case WhileLoop loop: {
                    var loopRanges = ranges.Clone();
                    var loopWrites = CollectWrittenNames(context, loop.Condition);
                    loopWrites.UnionWith(CollectWrittenNames(context, loop.Body));
                    ForgetNames(loopRanges, loopWrites);
                    Visit(context, loop.Condition, span, returnTarget, yieldTarget, loopRanges);
                    Visit(context, loop.Body, span, returnTarget, yieldTarget, loopRanges);
                    ranges.Clear();
                    return;
                }
            case DoWhileLoop loop: {
                    var loopRanges = ranges.Clone();
                    var loopWrites = CollectWrittenNames(context, loop.Condition);
                    loopWrites.UnionWith(CollectWrittenNames(context, loop.Body));
                    ForgetNames(loopRanges, loopWrites);
                    Visit(context, loop.Body, span, returnTarget, yieldTarget, loopRanges);
                    Visit(context, loop.Condition, span, returnTarget, yieldTarget, loopRanges);
                    ranges.Clear();
                    return;
                }
            default:
                foreach (var child in node.Children)
                    Visit(context, child, span, returnTarget, yieldTarget, ranges);
                return;
        }
    }

    private static void VisitParameter(
        AnalysisContext context,
        Parameter parameter,
        SourceLocation? span,
        ITypeDefinition? returnTarget,
        ITypeDefinition? yieldTarget,
        RangeEnvironment? ranges = null) {
        if (parameter.DefaultValue is not { } defaultValue)
            return;
        Visit(context, defaultValue, span, returnTarget, yieldTarget, ranges);
        var target = TypeOf(context, parameter)
            ?? TypeOf(context, context.GetMetadata<ParameterBindingMetadata>(parameter)?.Declaration);
        Record(context, parameter, TypeOf(context, defaultValue), target, isImplicit: true,
            defaultValue, span);
    }

    private static void RecordArguments(
        AnalysisContext context,
        Node call,
        IReadOnlyList<Node> arguments,
        IReadOnlyList<ITypeDefinition> parameters,
        bool expanded,
        SourceLocation? span) {
        ITypeDefinition? paramsElement = null;
        var paramsExpanded = false;
        if (parameters.Count > 0)
            paramsElement = context.TypeSystem.ElementType(parameters[^1]);
        if (paramsElement is not null) {
            if (expanded) {
                paramsExpanded = true;
            }
            else if (arguments.Count > parameters.Count) {
                paramsExpanded = true;
            }
            else if (arguments.Count == parameters.Count) {
                var lastArgument = TypeOf(context, arguments[^1]);
                paramsExpanded = lastArgument is not null
                    && !ConversionRules.Classify(context.TypeSystem, lastArgument, parameters[^1], explicitAllowed: true).Exists;
            }
        }
        for (var i = 0; i < arguments.Count; i++) {
            ITypeDefinition? target;
            if (paramsExpanded && i >= parameters.Count - 1)
                target = paramsElement;
            else
                target = i < parameters.Count ? parameters[i] : null;
            Record(context, arguments[i], TypeOf(context, arguments[i]), target, isImplicit: true,
                arguments[i], span);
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
        ITypeDefinition? yieldTarget,
        RangeEnvironment? ranges = null) {
        var chain = new Stack<Node>();
        var current = node;
        while (BinaryParts(current) is not null) {
            chain.Push(current);
            current = LeftOf(current);
        }
        Visit(context, current, span, returnTarget, yieldTarget, ranges);
        while (chain.TryPop(out var operation)) {
            var (kind, left, right) = BinaryParts(operation)!.Value;
            if (operation is Multiply)
                ReportArithmeticOverflow(context, operation, ranges);
            Visit(context, right, span, returnTarget, yieldTarget, ranges);
            var leftType = TypeOf(context, left);
            var rightType = TypeOf(context, right);
            if (leftType is null || rightType is null)
                continue;
            var leftUnderlying = context.TypeSystem.NullableOf(leftType) ?? leftType;
            var rightUnderlying = context.TypeSystem.NullableOf(rightType) ?? rightType;
            var resolution = context.TypeSystem.Operator(kind, leftType, rightType);
            var liftedResolution = resolution is not null;
            resolution ??= context.TypeSystem.Operator(kind, leftUnderlying, rightUnderlying);
            if (resolution is null)
                continue;
            var parameters = resolution.Parameters.Select(static p => p.ParameterTypeDefinition).ToArray();
            if (parameters.Length != 2)
                continue;
            var lifted = context.TypeSystem.NullableOf(leftType) is not null || context.TypeSystem.NullableOf(rightType) is not null;
            RecordOperatorOperand(context, left, leftType, parameters[0], lifted && !liftedResolution, span);
            RecordOperatorOperand(context, right, rightType, parameters[1], lifted && !liftedResolution, span);
        }
    }

    private static Node LeftOf(Node node) => node switch {
        Add add => add.LeftHandValue,
        Subtract subtract => subtract.LeftHandValue,
        Multiply multiply => multiply.LeftHandValue,
        Divide divide => divide.LeftHandValue,
        Modulo modulo => modulo.LeftHandValue,
        BitwiseAnd and => and.LeftHandValue,
        BitwiseOr or => or.LeftHandValue,
        BitwiseXor xor => xor.LeftHandValue,
        ShiftLeft left => left.LeftHandValue,
        ShiftRight right => right.LeftHandValue,
        Equal equal => equal.LeftHandValue,
        NotEqual notEqual => notEqual.LeftHandValue,
        LessThan less => less.LeftHandValue,
        LessThanOrEqual lessOrEqual => lessOrEqual.LeftHandValue,
        GreaterThan greater => greater.LeftHandValue,
        GreaterThanOrEqual greaterOrEqual => greaterOrEqual.LeftHandValue,
        _ => node,
    };

    private static (OperatorKind Kind, Node Left, Node Right)? BinaryParts(Node node) => node switch {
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
        _ => null,
    };

    private static void VisitLogicalOperator(
        AnalysisContext context,
        Node node,
        SourceLocation? span,
        ITypeDefinition? returnTarget,
        ITypeDefinition? yieldTarget,
        RangeEnvironment? ranges = null) {
        var chain = new Stack<Node>();
        var current = node;
        while (current is And or Or) {
            chain.Push(current);
            current = current is And and ? and.LeftHandValue : ((Or)current).LeftHandValue;
        }
        Visit(context, current, span, returnTarget, yieldTarget, ranges);
        while (chain.TryPop(out var operation)) {
            var right = operation is And and ? and.RightHandValue : ((Or)operation).RightHandValue;
            Visit(context, right, span, returnTarget, yieldTarget, ranges);
        }
    }

    private static void VisitUnaryOperator(
        AnalysisContext context,
        Node node,
        SourceLocation? span,
        ITypeDefinition? returnTarget,
        ITypeDefinition? yieldTarget,
        RangeEnvironment? ranges = null) {
        var (kind, operand) = node switch {
            UnaryMinus n => (OperatorKind.UnaryMinus, n.Operand),
            BitwiseNot n => (OperatorKind.BitwiseNot, n.Operand),
            _ => throw new UnreachableException(),
        };
        Visit(context, operand, span, returnTarget, yieldTarget, ranges);
        var operandType = TypeOf(context, operand);
        if (operandType is null)
            return;
        var underlying = context.TypeSystem.NullableOf(operandType) ?? operandType;
        var resolution = context.TypeSystem.Operator(kind, operandType, null);
        var liftedResolution = resolution is not null;
        resolution ??= context.TypeSystem.Operator(kind, underlying, null);
        var parameter = resolution?.Parameters.FirstOrDefault()?.ParameterTypeDefinition;
        if (parameter is not null)
            RecordOperatorOperand(context, operand, operandType, parameter,
                context.TypeSystem.NullableOf(operandType) is not null && !liftedResolution, span);
    }

    private static void RecordOperatorOperand(
        AnalysisContext context,
        Node? operand,
        ITypeDefinition? source,
        ITypeDefinition parameter,
        bool lifted,
        SourceLocation? span) {
        if (operand is null || source is null)
            return;
        var target = lifted ? context.TypeSystem.NullableOf(parameter) ?? parameter : parameter;
        Record(context, operand, source, target, isImplicit: true, operand, span);
    }

    private static void RecordReceiverBoxing(
        AnalysisContext context, Node receiverOwner, ITypeMember? member, SourceLocation? span) {
        if (member is null || receiverOwner is not Member memberNode)
            return;
        var receiver = memberNode.Value;
        var source = TypeOf(context, receiver);
        var target = member.DeclaringTypeDefinition;
        if (source is null || target is null || ReferenceEquals(source, target))
            return;
        var sourceShapes = context.TypeSystem.Rule<ITypeShapeRules>();
        if (sourceShapes is null || !sourceShapes.HasValueSemantics(source))
            return;
        if (sourceShapes.HasValueSemantics(target))
            return;
        if (target.BaseType is null && target.FullName != "System.Object")
            return;
        if (target.FullName == "System.ValueType")
            return;
        Record(context, receiver, source, target, isImplicit: true, receiver, receiver.Location ?? span);
    }

    /// <summary>Reports unchecked 64-bit integral arithmetic whose operand ranges can exceed the result type.
    /// Checked arithmetic is a guarded failure and constants are the compiler's own check, so neither reports.</summary>
    private static void ReportArithmeticOverflow(
        AnalysisContext context, Node node, RangeEnvironment? ranges) {
        if (context.GetMetadata<CheckedArithmeticMetadata>(node) is not null)
            return;
        if (ExplicitCastAnalysis.ConstantValueOf(context, node) is not null)
            return;
        if (context.TypeSystem.Rule<ITypeShapeRules>() is not { } shapes)
            return;
        var type = TypeOf(context, node);
        if (type is null || shapes.ShapeOf(context.TypeSystem.NullableOf(type) ?? type) is not { } shape
            || shape is not (PrimitiveShape.Int64 or PrimitiveShape.UInt64 or PrimitiveShape.NativeInt or PrimitiveShape.NativeUInt))
            return;
        var resultRange = ExplicitCastAnalysis.RangeOf(context, node, ranges, shapes);
        if (ExplicitCastAnalysis.ShapeRange(shape, asSource: false) is not { } bounds
            || resultRange.Fits(bounds.Min, bounds.Max))
            return;
        context.ReportDiagnostic(node, DiagnosticSeverity.Hint,
            $"unchecked multiplication may overflow '{type.FullName}'",
            "CNV0003");
    }

    private static void Record(
        AnalysisContext context,
        Node site,
        ITypeDefinition? source,
        ITypeDefinition? target,
        bool isImplicit,
        Node? constantSource,
        SourceLocation? span,
        bool allowExplicitPair = false,
        Node? preOperandNode = null,
        ExplicitCastDecision explicitDecision = default,
        bool rangePreserving = false) {
        if (isImplicit && source is not null && target is not null && !allowExplicitPair
            && !ConversionRules.Classify(context.TypeSystem, source, target, explicitAllowed: false).Exists
            && ConversionRules.Classify(context.TypeSystem, source, target, explicitAllowed: true).Exists)
            allowExplicitPair = true;
        ConversionRecorder.Record(context, site, source, target, isImplicit, constantSource, span,
            allowExplicitPair, preOperandNode, explicitDecision, rangePreserving);
    }

    internal static HashSet<string> CollectWrittenNames(AnalysisContext context, Node? node) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (node is null)
            return names;
        void Walk(Node current) {
            if (context.GetMetadata<WrittenVariableMetadata>(current) is not null)
                CollectVariableNames(current, names);
            if (current is Assignment assignment && assignment.Destination is Variable destination)
                names.Add(destination.Name);
            foreach (var child in current.Children)
                Walk(child);
        }
        Walk(node);
        return names;
    }

    private static void CollectVariableNames(Node node, HashSet<string> names) {
        if (node is Variable variable)
            names.Add(variable.Name);
        foreach (var child in node.Children)
            CollectVariableNames(child, names);
    }

    private static void ForgetNames(RangeEnvironment ranges, IEnumerable<string> names) {
        foreach (var name in names)
            ranges.Forget(name);
    }

    private static bool Terminates(Node node) => node switch {
        Return or ThrowStatement or BreakStatement or ContinueStatement or GotoStatement => true,
        Block block => block.Nodes.Count > 0 && Terminates(block.Nodes[^1]),
        IfStatement { ElseBranch: { } otherwise } ifStatement =>
            Terminates(ifStatement.ThenBranch) && Terminates(otherwise),
        _ => false,
    };

    private static ITypeDefinition? TypeOf(AnalysisContext context, Node? node) {
        if (node is null)
            return null;
        return context.GetResolvedType(node)
            ?? context.GetResolvedType(context.GetEffectiveNode(node));
    }
}
