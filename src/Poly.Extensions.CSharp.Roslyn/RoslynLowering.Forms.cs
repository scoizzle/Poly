using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Ingestion;
using Poly.Introspection;

namespace Poly.Extensions.CSharp.Roslyn;

internal sealed partial class RoslynLowering {
    private Node TypeSymbolNode(ITypeSymbol type, SyntaxNode anchor) {
        var node = TypeNodeFor(type);
        return Stamp(node, anchor, ConversionSites.Operand, type: type);
    }

    private Node WrapConversion(
        Node value, ITypeSymbol? sourceType, ITypeSymbol? targetType, SyntaxNode syntax, string site,
        SyntaxNode? conversionSyntax = null) {
        if (targetType is null)
            return value;
        var targetNode = TypeSymbolNode(targetType, syntax);
        var sourceNode = sourceType is null ? null : TypeSymbolNode(sourceType, syntax);
        var wrapper = new RoslynConversionFormNode("Implicit", value, sourceNode, targetNode);
        return Stamp(wrapper, syntax, site, type: targetType, conversionSyntax: conversionSyntax ?? syntax);
    }

    private Node LowerCollectionExpression(CollectionExpressionSyntax collection, string site) {
        var info = _model.GetTypeInfo(collection, _cancellationToken);
        var targetType = info.ConvertedType ?? info.Type;
        var elementTarget = targetType is null ? null : CollectionElementType(collection, targetType);
        var elements = new List<CollectionElement>();
        foreach (var element in collection.Elements) {
            switch (element) {
                case ExpressionElementSyntax expression: {
                        var value = LowerExpression(expression.Expression, ConversionSites.Initializer);
                        if (elementTarget is null)
                            Gap(expression, "collection-element-type", "unresolved-element-type");
                        elements.Add(new CollectionElement(
                            WrapConversion(value, null, elementTarget, expression.Expression, ConversionSites.Initializer)));
                        break;
                    }
                case SpreadElementSyntax spread: {
                        var spreadType = _model.GetTypeInfo(spread.Expression, _cancellationToken).Type;
                        var sourceElement = spreadType is null ? null : ElementTypeOf(spreadType);
                        var value = LowerExpression(spread.Expression, ConversionSites.Operand);
                        if (elementTarget is null) {
                            elements.Add(new CollectionElement(value, IsSpread: true));
                            break;
                        }
                        var targetNode = TypeSymbolNode(elementTarget, spread);
                        var sourceNode = sourceElement is null ? null : TypeSymbolNode(sourceElement, spread);
                        var wrapper = new RoslynConversionFormNode("Spread", value, sourceNode, targetNode);
                        elements.Add(new CollectionElement(
                            Stamp(wrapper, spread, ConversionSites.Initializer, type: elementTarget), IsSpread: true));
                        break;
                    }
                default:
                    elements.Add(new CollectionElement(Stamp(new RoslynUnsupportedNode(
                        element.Kind().ToString(), "collection-element", LowerNestedChildren(element)),
                        element, ConversionSites.Initializer)));
                    break;
            }
        }
        var node = new CollectionExpression(elements);
        return Stamp(node, collection, site, typeDefinition: _types.Form(RoslynFormKind.CollectionExpression));
    }

    private ITypeSymbol? CollectionElementType(SyntaxNode site, ITypeSymbol targetType) {
        if (targetType is IArrayTypeSymbol array)
            return array.ElementType;
        if (targetType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            return nullable.TypeArguments[0];
        if (targetType is INamedTypeSymbol named) {
            for (var type = named; type is not null; type = type.BaseType) {
                var add = type.GetMembers("Add").OfType<IMethodSymbol>()
                    .FirstOrDefault(static method => !method.IsStatic && !method.IsGenericMethod
                        && method.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal
                        && method.Parameters.Length == 1);
                if (add is not null)
                    return add.Parameters[0].Type;
            }
            var reduced = _model.LookupSymbols(site.SpanStart, named, "Add", includeReducedExtensionMethods: true)
                .OfType<IMethodSymbol>()
                .Where(static method => !method.IsGenericMethod && method.Parameters.Length == 1
                    && method.ReducedFrom is not null)
                .Select(static method => method.Parameters[0].Type)
                .FirstOrDefault();
            if (reduced is not null)
                return reduced;
        }
        return ElementTypeOf(targetType);
    }

    private static ITypeSymbol? ElementTypeOf(ITypeSymbol symbol) {
        if (symbol is IArrayTypeSymbol array)
            return array.ElementType;
        if (symbol is INamedTypeSymbol named) {
            if (named.OriginalDefinition.SpecialType is SpecialType.System_Collections_Generic_IEnumerable_T
                or SpecialType.System_Collections_Generic_IEnumerator_T)
                return named.TypeArguments[0];
            foreach (var candidate in named.AllInterfaces) {
                if (candidate.OriginalDefinition.SpecialType is SpecialType.System_Collections_Generic_IEnumerable_T
                    or SpecialType.System_Collections_Generic_IEnumerator_T)
                    return candidate.TypeArguments[0];
            }
            foreach (var method in named.GetMembers("GetEnumerator").OfType<IMethodSymbol>()) {
                if (method.ReturnType is INamedTypeSymbol enumerator) {
                    var current = enumerator.GetMembers("Current").OfType<IPropertySymbol>().FirstOrDefault();
                    if (current is not null)
                        return current.Type;
                }
            }
        }
        return null;
    }

    private Node LowerInterpolatedString(InterpolatedStringExpressionSyntax interpolated, string site) {
        var info = _model.GetTypeInfo(interpolated, _cancellationToken);
        var converted = info.ConvertedType ?? info.Type;
        var holes = new List<Node>();
        foreach (var content in interpolated.Contents) {
            if (content is InterpolationSyntax hole)
                holes.Add(LowerExpression(hole.Expression, ConversionSites.Operand));
        }
        var node = new RoslynExpressionFormNode(interpolated.Kind().ToString(), holes);
        if (converted is not null && converted.GetAttributes().Any(static attribute =>
                attribute.AttributeClass is { Name: "InterpolatedStringHandlerAttribute" }))
            return Stamp(node, interpolated, site, typeDefinition: _types.Form(RoslynFormKind.InterpolatedStringHandler));
        if (converted is not null && converted.SpecialType is not SpecialType.System_String)
            return Stamp(node, interpolated, site, typeDefinition: _types.Form(RoslynFormKind.InterpolatedString));
        return Stamp(node, interpolated, site, type: converted ?? info.Type);
    }

    private Node LowerLambda(ExpressionSyntax lambdaSyntax, string site) {
        ParameterSyntax[] parameterSyntaxes;
        BlockSyntax? block = null;
        ExpressionSyntax? expressionBody = null;
        CSharpSyntaxNode bodySyntax;
        SyntaxList<AttributeListSyntax> attributes;
        bool isAsync;
        switch (lambdaSyntax) {
            case SimpleLambdaExpressionSyntax simple:
                parameterSyntaxes = [simple.Parameter];
                block = simple.Block;
                expressionBody = simple.ExpressionBody;
                bodySyntax = simple.Body;
                attributes = simple.AttributeLists;
                isAsync = simple.AsyncKeyword.IsKind(SyntaxKind.AsyncKeyword);
                break;
            case ParenthesizedLambdaExpressionSyntax parenthesized:
                parameterSyntaxes = [.. parenthesized.ParameterList.Parameters];
                block = parenthesized.Block;
                expressionBody = parenthesized.ExpressionBody;
                bodySyntax = parenthesized.Body;
                attributes = parenthesized.AttributeLists;
                isAsync = parenthesized.AsyncKeyword.IsKind(SyntaxKind.AsyncKeyword);
                break;
            case AnonymousMethodExpressionSyntax anonymous:
                parameterSyntaxes = [.. anonymous.ParameterList?.Parameters ?? []];
                block = anonymous.Block;
                bodySyntax = anonymous.Block;
                attributes = default;
                isAsync = anonymous.AsyncKeyword.IsKind(SyntaxKind.AsyncKeyword);
                break;
            default:
                return Unsupported(lambdaSyntax, "lambda");
        }
        LowerAttributes(attributes);
        var parameters = parameterSyntaxes.Select(LowerParameter).ToArray();
        var body = block is not null
            ? LowerBlock(block)
            : expressionBody is not null ? LowerExpression(expressionBody, ConversionSites.Return) : Unsupported(bodySyntax, "lambda-body");
        var info = _model.GetTypeInfo(lambdaSyntax, _cancellationToken);
        var delegateType = info.ConvertedType ?? info.Type;
        var inner = Stamp(new Lambda(parameters, body) { IsAsync = isAsync }, lambdaSyntax, site, type: delegateType);
        var outer = new RoslynExpressionFormNode(lambdaSyntax.Kind().ToString(), [inner]);
        return Stamp(outer, lambdaSyntax, site, typeDefinition: _types.Form(RoslynFormKind.Lambda));
    }

    private Node LowerSwitchExpression(SwitchExpressionSyntax switchExpression, string site) {
        var info = _model.GetTypeInfo(switchExpression, _cancellationToken);
        // A switch expression whose natural type implicitly converts to the converted type has the natural type at this
        // site; its consumer applies the conversion. Otherwise the switch is target-typed (§12.10): each arm converts
        // to the target type and the switch expression itself has that target type.
        var targetTyped = info.Type is not null && info.ConvertedType is not null
            && !HasImplicitConversion(info.Type, info.ConvertedType);
        var targetType = targetTyped ? info.ConvertedType : info.Type ?? info.ConvertedType;
        var nodeType = info.Type is null ? null : targetType;
        var governingType = _model.GetTypeInfo(switchExpression.GoverningExpression, _cancellationToken).Type;
        var subject = LowerExpression(switchExpression.GoverningExpression, ConversionSites.Operand);
        var arms = new List<SwitchExpressionArm>();
        foreach (var arm in switchExpression.Arms) {
            var pattern = LowerPattern(arm.Pattern, governingType, ConversionSites.Operand);
            var guard = arm.WhenClause is { } when
                ? LowerExpression(when.Condition, ConversionSites.Operand)
                : null;
            var value = LowerExpression(arm.Expression, site);
            var sourceType = _model.GetTypeInfo(arm.Expression, _cancellationToken).Type;
            arms.Add(new SwitchExpressionArm(
                pattern, guard, WrapConversion(value, null, targetType ?? sourceType, arm.Expression, site)));
        }
        var node = new SwitchExpression(subject, arms);
        if (nodeType is not null)
            return Stamp(node, switchExpression, site, type: nodeType);
        return Stamp(node, switchExpression, site, typeDefinition: _types.Form(RoslynFormKind.Switch));
    }

    private bool HasImplicitConversion(ITypeSymbol source, ITypeSymbol target) {
        if (SymbolEqualityComparer.Default.Equals(source, target))
            return true;
        try {
            return _compilation.ClassifyConversion(source, target).IsImplicit;
        }
        catch (ArgumentException) {
            return false;
        }
    }

    private Node LowerIsPattern(IsPatternExpressionSyntax isPattern, string site) {
        var subjectType = _model.GetTypeInfo(isPattern.Expression, _cancellationToken).Type
            ?? _model.GetTypeInfo(isPattern.Expression, _cancellationToken).ConvertedType;
        var subject = LowerExpression(isPattern.Expression, ConversionSites.Operand);
        var pattern = LowerPattern(isPattern.Pattern, subjectType, site);
        var node = new IsPattern(subject, pattern);
        return Stamp(node, isPattern, site, type: _compilation.GetSpecialType(SpecialType.System_Boolean));
    }

    private Pattern LowerPattern(PatternSyntax pattern, ITypeSymbol? subjectType, string site) => pattern switch {
        ConstantPatternSyntax constant => Stamp(
            new ConstantPattern(ConstantPatternValue(constant, subjectType)), constant, ConversionSites.Operand),
        RelationalPatternSyntax relational => Stamp(
            new RelationalPattern(RelationalOperator(relational), WrapConversion(
                LowerExpression(relational.Expression, ConversionSites.Operand), null, subjectType,
                relational.Expression, ConversionSites.Operand)),
            relational, ConversionSites.Operand),
        UnaryPatternSyntax unary when unary.IsKind(SyntaxKind.NotPattern) => Stamp(
            new LogicalPattern(LogicalPatternKind.Not, LowerPattern(unary.Pattern, subjectType, site)),
            unary, ConversionSites.Operand),
        UnaryPatternSyntax unary => UnsupportedPattern(unary, subjectType, site),
        ParenthesizedPatternSyntax parenthesized => LowerPattern(parenthesized.Pattern, subjectType, site),
        BinaryPatternSyntax binary => Stamp(
            new LogicalPattern(
                binary.IsKind(SyntaxKind.AndPattern) ? LogicalPatternKind.And : LogicalPatternKind.Or,
                LowerPattern(binary.Left, subjectType, site),
                LowerPattern(binary.Right, subjectType, site)),
            binary, ConversionSites.Operand),
        DiscardPatternSyntax discard => Stamp(new DiscardPattern(), discard, ConversionSites.Operand),
        TypePatternSyntax typePattern => Stamp(
            new TypePattern(LowerType(typePattern.Type, _model.GetTypeInfo(typePattern.Type, _cancellationToken).Type)),
            typePattern, ConversionSites.Operand),
        DeclarationPatternSyntax declaration => Stamp(
            new TypePattern(
                LowerType(declaration.Type, _model.GetTypeInfo(declaration.Type, _cancellationToken).Type),
                DesignationName(declaration.Designation, declaration)),
            declaration, ConversionSites.Operand),
        VarPatternSyntax varPattern => Stamp(
            DesignationName(varPattern.Designation, varPattern) is { Length: > 0 } name
                ? (Pattern)new VarPattern(name)
                : new DiscardPattern(),
            varPattern, ConversionSites.Operand),
        RecursivePatternSyntax recursive => LowerRecursivePattern(recursive, subjectType, site),
        ListPatternSyntax list => Stamp(
            new ListPattern([.. list.Patterns.Select(item => LowerPattern(item, subjectType, site))]),
            list, ConversionSites.Operand),
        SlicePatternSyntax slice => Stamp(
            LowerSlicePattern(slice, subjectType, site), slice, ConversionSites.Operand),
        _ => UnsupportedPattern(pattern, subjectType, site),
    };

    private Pattern UnsupportedPattern(PatternSyntax pattern, ITypeSymbol? subjectType, string site) {
        Gap(pattern, $"{pattern.Kind()}:pattern");
        return Stamp(new DiscardPattern(), pattern, ConversionSites.Operand);
    }

    private static RelationalPatternOperator RelationalOperator(RelationalPatternSyntax relational) =>
        relational.OperatorToken.Kind() switch {
            SyntaxKind.LessThanToken => RelationalPatternOperator.LessThan,
            SyntaxKind.LessThanEqualsToken => RelationalPatternOperator.LessThanOrEqual,
            SyntaxKind.GreaterThanToken => RelationalPatternOperator.GreaterThan,
            SyntaxKind.GreaterThanEqualsToken => RelationalPatternOperator.GreaterThanOrEqual,
            _ => throw new InvalidOperationException($"Unknown relational pattern operator '{relational.OperatorToken.Kind()}'."),
        };

    private string? DesignationName(VariableDesignationSyntax? designation, SyntaxNode at) {
        switch (designation) {
            case null:
                return null;
            case SingleVariableDesignationSyntax single:
                return single.Identifier.ValueText;
            case DiscardDesignationSyntax:
                return null;
            default:
                Gap(at, "pattern-designation");
                return null;
        }
    }

    private Pattern LowerSlicePattern(SlicePatternSyntax slice, ITypeSymbol? subjectType, string site) {
        if (slice.Pattern is null)
            return new SlicePattern(null);
        var inner = LowerPattern(slice.Pattern, subjectType, site);
        return inner switch {
            VarPattern varPattern => new SlicePattern(varPattern.VariableName),
            DiscardPattern => new SlicePattern(null),
            _ => UnsupportedSlicePattern(slice, inner),
        };
    }

    private Pattern UnsupportedSlicePattern(SlicePatternSyntax slice, Pattern inner) {
        Gap(slice, "slice-pattern-inner");
        return new SlicePattern(null);
    }

    private ConstantPattern ConstantPatternValue(ConstantPatternSyntax constant, ITypeSymbol? subjectType) {
        var value = LowerExpression(constant.Expression, ConversionSites.Operand);
        if (constant.Expression is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression })
            return new ConstantPattern(WrapConversion(value, null, subjectType, constant.Expression, ConversionSites.Operand));
        if (subjectType is { IsReferenceType: true })
            return new ConstantPattern(value);
        return new ConstantPattern(WrapConversion(value, null, subjectType, constant.Expression, ConversionSites.Operand));
    }

    private Pattern LowerRecursivePattern(RecursivePatternSyntax recursive, ITypeSymbol? subjectType, string site) {
        if (recursive.PositionalPatternClause is { Subpatterns.Count: > 0 })
            Gap(recursive, "recursive-pattern-positional");
        var typeNode = recursive.Type is { } type
            ? LowerType(type, _model.GetTypeInfo(type, _cancellationToken).Type)
            : null;
        var properties = new List<PatternProperty>();
        foreach (var property in recursive.PropertyPatternClause?.Subpatterns ?? []) {
            ExpressionSyntax? nameExpression = property.ExpressionColon?.Expression;
            ITypeSymbol? propertyType = null;
            var name = nameExpression?.ToString();
            if (nameExpression is not null) {
                var symbol = _model.GetSymbolInfo(nameExpression, _cancellationToken).Symbol;
                propertyType = symbol switch {
                    IPropertySymbol propertySymbol => propertySymbol.Type,
                    IFieldSymbol fieldSymbol => fieldSymbol.Type,
                    _ => _model.GetTypeInfo(nameExpression, _cancellationToken).Type,
                };
            }
            if (property.Pattern is not null && name is { Length: > 0 })
                properties.Add(new PatternProperty(name, LowerPattern(property.Pattern, propertyType, site)));
        }
        var variableName = DesignationName(recursive.Designation, recursive);
        return Stamp(new PropertyPattern(typeNode, variableName, properties), recursive, ConversionSites.Operand);
    }

    private Node LowerConditionalAccess(ConditionalAccessExpressionSyntax access, string site) {
        var receiver = LowerExpression(access.Expression, ConversionSites.Operand);
        var receiverType = _model.GetTypeInfo(access.Expression, _cancellationToken).Type
            ?? _model.GetTypeInfo(access.Expression, _cancellationToken).ConvertedType;
        var placeholder = (Variable)Stamp(new Variable("__conditional"), access.Expression, ConversionSites.Operand, type: receiverType);
        var previous = _conditionalReceiver;
        _conditionalReceiver = placeholder;
        Node whenNotNull;
        try {
            whenNotNull = LowerExpression(access.WhenNotNull, site);
        }
        finally {
            _conditionalReceiver = previous;
        }
        var type = _model.GetTypeInfo(access, _cancellationToken).Type
            ?? _model.GetTypeInfo(access, _cancellationToken).ConvertedType;
        var node = new RoslynOptionalExpressionNode(access.Kind().ToString(), receiver, whenNotNull);
        return Stamp(node, access, site, type: type);
    }

    private Node LowerConditionalMember(MemberBindingExpressionSyntax memberBinding, string site) {
        var receiver = _conditionalReceiver ?? Unsupported(memberBinding, "conditional-receiver");
        var type = _model.GetTypeInfo(memberBinding, _cancellationToken).Type;
        var symbol = _model.GetSymbolInfo(memberBinding, _cancellationToken).Symbol;
        ITypeMember? resolved = symbol switch {
            IFieldSymbol field => new RoslynField(field, _types),
            IPropertySymbol property => new RoslynProperty(property, _types),
            IMethodSymbol method => new RoslynMethod(method, _types),
            _ => null,
        };
        var typeDefinition = symbol is IMethodSymbol ? _types.Form(RoslynFormKind.MethodGroup) : null;
        return Stamp(new Member(receiver, memberBinding.Name.Identifier.ValueText), memberBinding, site,
            type: typeDefinition is null ? type : null, resolvedMember: resolved, typeDefinition: typeDefinition);
    }

    private Node LowerConditionalElement(ElementBindingExpressionSyntax elementBinding, string site) {
        var receiver = _conditionalReceiver ?? Unsupported(elementBinding, "conditional-receiver");
        var symbol = _model.GetSymbolInfo(elementBinding, _cancellationToken).Symbol;
        var indexer = symbol as IPropertySymbol;
        if (!TryLowerArguments(elementBinding.ArgumentList.Arguments, IndexerParameters(indexer), [], out var arguments)) {
            var operands = new List<Node> { receiver };
            operands.AddRange(arguments);
            return Unsupported(elementBinding, "arguments", [.. operands]);
        }
        var type = _model.GetTypeInfo(elementBinding, _cancellationToken).Type;
        ITypeMember? resolved = indexer is not null
            ? new RoslynProperty(indexer, _types)
            : StampedTypeOf(receiver) is IArrayTypeSymbol array
                ? new RoslynArrayIndexer(array, ArrayIndexOperandTypes(elementBinding.ArgumentList.Arguments),
                    type ?? array.ElementType, _types)
                : null;
        return Stamp(new IndexAccess(receiver, [.. arguments]), elementBinding, site, type: type, resolvedMember: resolved);
    }

    private Node LowerTuple(TupleExpressionSyntax tuple, string site) {
        var info = _model.GetTypeInfo(tuple, _cancellationToken);
        var natural = info.Type;
        var converted = info.ConvertedType ?? natural;
        var convertedTuple = converted is INamedTypeSymbol { IsTupleType: true } convertedTupleSymbol ? convertedTupleSymbol : null;
        var naturalTuple = natural is INamedTypeSymbol { IsTupleType: true } naturalTupleSymbol ? naturalTupleSymbol : null;
        var operands = new List<Node>();
        for (var i = 0; i < tuple.Arguments.Count; i++) {
            var expression = tuple.Arguments[i].Expression;
            var value = LowerExpression(expression, site);
            var target = convertedTuple is not null && i < convertedTuple.TupleElements.Length
                ? convertedTuple.TupleElements[i].Type : null;
            operands.Add(WrapConversion(value, null, target, expression, site));
        }
        var outerConversion = naturalTuple is not null && convertedTuple is not null
            && !SymbolEqualityComparer.Default.Equals(natural, converted)
            && naturalTuple.TupleElements.Length == convertedTuple.TupleElements.Length
            && convertedTuple.TupleElements.Any(static element =>
                !element.IsImplicitlyDeclared && !string.IsNullOrEmpty(element.Name))
            && naturalTuple.TupleElements.Zip(convertedTuple.TupleElements).Any(static pair =>
                !SymbolEqualityComparer.Default.Equals(pair.First.Type, pair.Second.Type));
        var node = new RoslynExpressionFormNode(tuple.Kind().ToString(), operands);
        return Stamp(node, tuple, site, type: outerConversion ? natural : converted);
    }

    private Node LowerArrayCreation(ExpressionSyntax creation, string site) {
        var info = _model.GetTypeInfo(creation, _cancellationToken);
        var type = info.Type ?? info.ConvertedType;
        var operands = new List<Node>();
        if (creation is ArrayCreationExpressionSyntax explicitCreation) {
            foreach (var rank in explicitCreation.Type.RankSpecifiers) {
                foreach (var size in rank.Sizes) {
                    if (size is OmittedArraySizeExpressionSyntax)
                        continue;
                    var value = LowerExpression(size, ConversionSites.Initializer);
                    operands.Add(WrapConversion(value, null, ArrayIndexOperandType(size),
                        size, ConversionSites.Initializer));
                }
            }
            if (explicitCreation.Initializer is { } initializer)
                AddArrayInitializer(initializer, type, operands);
        }
        else if (creation is ImplicitArrayCreationExpressionSyntax implicitCreation) {
            AddArrayInitializer(implicitCreation.Initializer, type, operands);
        }
        var node = new RoslynExpressionFormNode(creation.Kind().ToString(), operands);
        return Stamp(node, creation, site, type: type);
    }

    private void AddArrayInitializer(InitializerExpressionSyntax initializer, ITypeSymbol? arrayType, List<Node> operands) {
        var elementType = arrayType is IArrayTypeSymbol array ? array.ElementType : null;
        foreach (var expression in initializer.Expressions) {
            if (expression is InitializerExpressionSyntax nested) {
                AddArrayInitializer(nested, elementType, operands);
                continue;
            }
            var value = LowerExpression(expression, ConversionSites.Initializer);
            operands.Add(WrapConversion(value, null, elementType, expression, ConversionSites.Initializer));
        }
    }

    private Node LowerStackAlloc(ExpressionSyntax stackAlloc, string site) {
        var info = _model.GetTypeInfo(stackAlloc, _cancellationToken);
        var type = info.Type ?? info.ConvertedType;
        SyntaxNode? elementSyntax = null;
        ExpressionSyntax? sizeExpression = null;
        InitializerExpressionSyntax? initializer = null;
        if (stackAlloc is StackAllocArrayCreationExpressionSyntax explicitStack) {
            elementSyntax = explicitStack.Type;
            if (explicitStack.Type is ArrayTypeSyntax arraySyntax) {
                elementSyntax = arraySyntax.ElementType;
                sizeExpression = arraySyntax.RankSpecifiers.FirstOrDefault()?.Sizes.FirstOrDefault(
                    static size => size is not OmittedArraySizeExpressionSyntax);
            }
            initializer = explicitStack.Initializer;
        }
        else if (stackAlloc is ImplicitStackAllocArrayCreationExpressionSyntax implicitStack) {
            initializer = implicitStack.Initializer;
        }
        var elementType = elementSyntax is not null
            ? _model.GetTypeInfo(elementSyntax, _cancellationToken).Type
            : type is IArrayTypeSymbol arr ? arr.ElementType : type is null ? null : ElementTypeOf(type);
        if (elementType is IArrayTypeSymbol nestedElement)
            elementType = nestedElement.ElementType;
        var operands = new List<Node>();
        if (sizeExpression is { } size) {
            var value = LowerExpression(size, ConversionSites.Operand);
            operands.Add(WrapConversion(value, null, _compilation.GetSpecialType(SpecialType.System_Int32),
                size, ConversionSites.Operand));
        }
        if (initializer is { } init) {
            var arraySymbol = elementType is null ? null : _compilation.CreateArrayTypeSymbol(elementType);
            AddArrayInitializer(init, arraySymbol, operands);
        }
        var node = new RoslynExpressionFormNode(stackAlloc.Kind().ToString(), operands);
        var stamped = Stamp(node, stackAlloc, site, typeDefinition: _types.Form(RoslynFormKind.StackAlloc));
        if (elementType is not null
            && _compilation.GetTypeByMetadataName("System.Span`1") is { } spanDefinition) {
            var spanType = spanDefinition.Construct(elementType);
            var targetNode = TypeSymbolNode(spanType, stackAlloc);
            var wrapper = new RoslynConversionFormNode("StackAllocToSpan", stamped, null, targetNode);
            var convertedType = info.ConvertedType ?? info.Type ?? spanType;
            return Stamp(wrapper, stackAlloc, site, type: convertedType);
        }
        return stamped;
    }

    private Node LowerDeclarationExpression(DeclarationExpressionSyntax declaration, string site) {
        var type = _model.GetTypeInfo(declaration, _cancellationToken).Type;
        switch (declaration.Designation) {
            case SingleVariableDesignationSyntax single: {
                    var symbol = _model.GetDeclaredSymbol(single, _cancellationToken) as ILocalSymbol;
                    return Stamp(new Variable(single.Identifier.ValueText) { OutVar = true }, single, site, type: symbol?.Type ?? type);
                }
            case DiscardDesignationSyntax discard:
                return Stamp(new RoslynExpressionFormNode(discard.Kind().ToString(), []), discard, site, type: type);
            case ParenthesizedVariableDesignationSyntax parenthesized: {
                    var variables = parenthesized.Variables.Select(variable => (Node)(variable switch {
                        SingleVariableDesignationSyntax single => Stamp(new Variable(single.Identifier.ValueText), single, site,
                            type: (_model.GetDeclaredSymbol(single, _cancellationToken) as ILocalSymbol)?.Type),
                        _ => Stamp(new RoslynExpressionFormNode(variable.Kind().ToString(), []), variable, site),
                    })).ToList();
                    return Stamp(new RoslynExpressionFormNode(declaration.Kind().ToString(), variables), declaration, site, type: type);
                }
            default:
                return Unsupported(declaration, "declaration-expression");
        }
    }

    private Node LowerDeconstructionAssignment(AssignmentExpressionSyntax assignment, string site) {
        var targets = new List<(Node Node, ITypeSymbol? Type, SyntaxNode Syntax)>();
        CollectDeconstructionTargets(assignment.Left, targets, ConversionSites.Operand);
        var rightType = _model.GetTypeInfo(assignment.Right, _cancellationToken).Type;
        var operands = new List<Node>();
        if (assignment.Right is TupleExpressionSyntax) {
            operands.Add(LowerExpression(assignment.Right, ConversionSites.Assignment));
        }
        else {
            var right = LowerExpression(assignment.Right, ConversionSites.Assignment);
            operands.Add(right);
            List<ITypeSymbol?> sourceTypes;
            if (rightType is INamedTypeSymbol { IsTupleType: true } tuple)
                sourceTypes = FlattenTupleTypes(tuple);
            else {
                var info = _model.GetDeconstructionInfo(assignment);
                sourceTypes = SourceTypesOf(info, rightType);
            }
            for (var i = 0; i < targets.Count; i++) {
                var source = i < sourceTypes.Count ? sourceTypes[i] : null;
                if (source is null || targets[i].Type is null)
                    continue;
                var targetNode = TypeSymbolNode(targets[i].Type!, targets[i].Syntax);
                var sourceNode = TypeSymbolNode(source, targets[i].Syntax);
                var dummy = Stamp(new RoslynExpressionFormNode("Noop", []), targets[i].Syntax, ConversionSites.Operand);
                operands.Add(Stamp(new RoslynConversionFormNode("Deconstruction", dummy, sourceNode, targetNode),
                    targets[i].Syntax, ConversionSites.Assignment, type: targets[i].Type));
            }
        }
        foreach (var (node, _, _) in targets) {
            operands.Add(node);
            if (node is Variable)
                _writtenVariables.Add(node);
        }
        var result = new RoslynExpressionFormNode(assignment.Kind().ToString(), operands);
        var type = _model.GetTypeInfo(assignment, _cancellationToken).Type;
        return Stamp(result, assignment, site, type: type);
    }

    private void CollectDeconstructionTargets(
        ExpressionSyntax syntax, List<(Node Node, ITypeSymbol? Type, SyntaxNode Syntax)> targets, string site) {
        switch (syntax) {
            case TupleExpressionSyntax tuple:
                foreach (var argument in tuple.Arguments)
                    CollectDeconstructionTargets(argument.Expression, targets, site);
                return;
            case DeclarationExpressionSyntax { Designation: ParenthesizedVariableDesignationSyntax designation }:
                foreach (var variable in designation.Variables) {
                    if (variable is SingleVariableDesignationSyntax single) {
                        var symbol = _model.GetDeclaredSymbol(single, _cancellationToken) as ILocalSymbol;
                        var node = (Node)Stamp(new Variable(single.Identifier.ValueText) { OutVar = true }, single, site, type: symbol?.Type);
                        targets.Add((node, symbol?.Type, single));
                    }
                }
                return;
            case DeclarationExpressionSyntax { Designation: SingleVariableDesignationSyntax single }:
                var singleSymbol = _model.GetDeclaredSymbol(single, _cancellationToken) as ILocalSymbol;
                targets.Add(((Node)Stamp(new Variable(single.Identifier.ValueText) { OutVar = true }, syntax, site, type: singleSymbol?.Type),
                    singleSymbol?.Type, syntax));
                return;
            default:
                var expressionType = _model.GetTypeInfo(syntax, _cancellationToken).Type;
                targets.Add((LowerExpression(syntax, site), expressionType, syntax));
                return;
        }
    }

    private static List<ITypeSymbol?> FlattenTupleTypes(INamedTypeSymbol tuple) {
        var result = new List<ITypeSymbol?>();
        foreach (var element in tuple.TupleElements) {
            if (element.Type is INamedTypeSymbol { IsTupleType: true } nested)
                result.AddRange(FlattenTupleTypes(nested));
            else
                result.Add(element.Type);
        }
        return result;
    }

    private static List<ITypeSymbol?> SourceTypesOf(Microsoft.CodeAnalysis.CSharp.DeconstructionInfo info, ITypeSymbol? source) {
        if (info.Conversion is not null)
            return [source];
        var nested = info.Nested;
        ITypeSymbol?[] sources;
        if (info.Method is { } method && method.Parameters.Length >= nested.Length)
            sources = [.. method.Parameters.Skip(method.Parameters.Length - nested.Length).Select(static parameter => (ITypeSymbol?)parameter.Type)];
        else if (source is INamedTypeSymbol { IsTupleType: true } tuple)
            sources = [.. tuple.TupleElements.Select(static element => (ITypeSymbol?)element.Type)];
        else
            sources = [];
        var result = new List<ITypeSymbol?>();
        for (var i = 0; i < nested.Length; i++)
            result.AddRange(SourceTypesOf(nested[i], i < sources.Length ? sources[i] : null));
        return result;
    }

    private Node LowerForEachVariableStatement(ForEachVariableStatementSyntax loop) {
        var info = _model.GetForEachStatementInfo(loop);
        var collection = LowerExpression(loop.Expression, ConversionSites.ForEach);
        var collectionType = _model.GetTypeInfo(loop.Expression, _cancellationToken).Type;
        if (collectionType is IArrayTypeSymbol
            && _compilation.GetTypeByMetadataName("System.Collections.IEnumerable") is { } enumerableSymbol) {
            var wrapper = new RoslynConversionFormNode("ForEachCollection", collection,
                TypeSymbolNode(collectionType, loop.Expression), TypeSymbolNode(enumerableSymbol, loop.Expression));
            collection = Stamp(wrapper, loop.Expression, ConversionSites.ForEach, type: collectionType);
        }
        var targets = new List<(Node Node, ITypeSymbol? Type, SyntaxNode Syntax)>();
        CollectDeconstructionTargets(loop.Variable, targets, ConversionSites.ForEach);
        var sourceTypes = info.ElementType is INamedTypeSymbol { IsTupleType: true } tuple
            ? FlattenTupleTypes(tuple)
            : SourceTypesOf(_model.GetDeconstructionInfo(loop), info.ElementType);
        var operands = new List<Node> { collection };
        for (var i = 0; i < targets.Count; i++) {
            var source = i < sourceTypes.Count ? sourceTypes[i] : null;
            if (source is null || targets[i].Type is null)
                continue;
            var targetNode = TypeSymbolNode(targets[i].Type!, targets[i].Syntax);
            var sourceNode = TypeSymbolNode(source, targets[i].Syntax);
            var dummy = Stamp(new RoslynExpressionFormNode("Noop", []), targets[i].Syntax, ConversionSites.Operand);
            operands.Add(Stamp(new RoslynConversionFormNode("DeconstructionForEach", dummy, sourceNode, targetNode),
                targets[i].Syntax, ConversionSites.ForEach, type: targets[i].Type));
        }
        foreach (var (node, _, _) in targets) {
            operands.Add(node);
            if (node is Variable)
                _writtenVariables.Add(node);
        }
        var loopBody = LowerStatement(loop.Statement);
        if (loopBody is not Block)
            loopBody = Stamp(new Block([loopBody]), loop.Statement, ConversionSites.Operand);
        operands.Add(loopBody);
        var result = new RoslynExpressionFormNode(loop.Kind().ToString(), operands);
        return Stamp(result, loop, ConversionSites.ForEach, type: info.ElementType);
    }

    private Node LowerObjectCreationInitializer(
        Node creationNode, InitializerExpressionSyntax initializer, ITypeSymbol? createdType, SyntaxNode creationSyntax, string site) {
        var operands = new List<Node> { creationNode };
        AddInitializerNodes(initializer, createdType, operands);
        var node = new RoslynExpressionFormNode("ObjectCreationWithInitializer", operands);
        return Stamp(node, creationSyntax, site, type: createdType);
    }

    private void AddInitializerNodes(InitializerExpressionSyntax initializer, ITypeSymbol? targetType, List<Node> operands) {
        if (initializer.IsKind(SyntaxKind.ArrayInitializerExpression)) {
            AddArrayInitializer(initializer, targetType, operands);
            return;
        }
        var elementTarget = targetType is null ? null : CollectionElementType(initializer, targetType);
        foreach (var expression in initializer.Expressions) {
            if (expression is AssignmentExpressionSyntax assignment) {
                var symbol = _model.GetSymbolInfo(assignment.Left, _cancellationToken).Symbol;
                var memberType = symbol switch {
                    IPropertySymbol property => property.Type,
                    IFieldSymbol field => field.Type,
                    _ => _model.GetTypeInfo(assignment.Left, _cancellationToken).Type,
                };
                switch (assignment.Left) {
                    case ImplicitElementAccessSyntax implicitElement:
                        AddInitializerIndex(implicitElement, implicitElement.ArgumentList, symbol as IPropertySymbol, memberType,
                            targetType, operands);
                        break;
                    case ElementAccessExpressionSyntax elementAccess:
                        AddInitializerIndex(elementAccess, elementAccess.ArgumentList, symbol as IPropertySymbol, memberType,
                            targetType, operands);
                        break;
                }
                if (assignment.Right is InitializerExpressionSyntax nested) {
                    AddInitializerNodes(nested, memberType, operands);
                    continue;
                }
                var value = LowerExpression(assignment.Right, ConversionSites.Initializer);
                operands.Add(WrapConversion(value, null, memberType, assignment.Right, ConversionSites.Initializer));
            }
            else if (expression is InitializerExpressionSyntax nested) {
                AddInitializerNodes(nested, elementTarget, operands);
            }
            else {
                var value = LowerExpression(expression, ConversionSites.Initializer);
                operands.Add(WrapConversion(value, null, elementTarget, expression, ConversionSites.Initializer));
            }
        }
    }

    private void AddInitializerIndex(
        ExpressionSyntax left, BracketedArgumentListSyntax argumentList, IPropertySymbol? indexer, ITypeSymbol? memberType,
        ITypeSymbol? targetType, List<Node> operands) {
        if (!TryLowerArguments(argumentList.Arguments, IndexerParameters(indexer), [], out var arguments)) {
            operands.Add(Unsupported(left, "arguments", [.. arguments]));
            return;
        }
        if (indexer is null && argumentList.Arguments.Count > 0) {
            operands.Add(Unsupported(left, "indexer-initializer", [.. arguments]));
            return;
        }
        var receiver = Stamp(new ThisReference(), left, ConversionSites.Operand, type: targetType);
        var indexAccess = new IndexAccess(receiver, [.. arguments]);
        ITypeMember? resolved = indexer is null ? null : new RoslynProperty(indexer, _types);
        operands.Add(Stamp(indexAccess, left, ConversionSites.Argument, type: memberType, resolvedMember: resolved));
    }

    private void LowerAttributes(SyntaxList<AttributeListSyntax> lists) {
        foreach (var list in lists) {
            foreach (var attribute in list.Attributes) {
                var previous = _currentMember;
                _currentMember = CSharpSpelling.MemberOf(attribute, _model) ?? previous;
                try {
                    LowerAttribute(attribute);
                }
                finally {
                    _currentMember = previous;
                }
            }
        }
    }

    private void LowerAttribute(AttributeSyntax attribute) {
        var constructor = _model.GetSymbolInfo(attribute, _cancellationToken).Symbol as IMethodSymbol;
        var children = new List<Node>();
        var positional = 0;
        foreach (var argument in attribute.ArgumentList?.Arguments ?? []) {
            ITypeSymbol? target = null;
            if (argument.NameEquals is { } nameEquals) {
                var memberSymbol = _model.GetSymbolInfo(nameEquals.Name, _cancellationToken).Symbol;
                target = memberSymbol switch {
                    IPropertySymbol property => property.Type,
                    IFieldSymbol field => field.Type,
                    _ => null,
                };
            }
            else {
                if (argument.NameColon is { } nameColon && constructor is not null)
                    target = constructor.Parameters.FirstOrDefault(parameter => parameter.Name == nameColon.Name.Identifier.ValueText)?.Type;
                else if (constructor is not null && positional < constructor.Parameters.Length)
                    target = constructor.Parameters[positional].Type;
                positional++;
            }
            var value = LowerExpression(argument.Expression, ConversionSites.Argument);
            children.Add(WrapConversion(value, null, target, argument.Expression, ConversionSites.Argument));
        }
        var node = new RoslynExpressionFormNode(attribute.Kind().ToString(), children);
        _extraNodes.Add(Stamp(node, attribute, ConversionSites.Argument));
    }

    private MethodDefinitionNode? LowerFunctionDeclaration(MemberDeclarationSyntax declaration, string? @namespace, List<TypeDefinitionNode> types) {
        var symbol = _model.GetDeclaredSymbol(declaration, _cancellationToken) as IMethodSymbol;
        if (symbol is null) {
            Gap(declaration, "unbound-function");
            return null;
        }
        var previous = _currentMember;
        _currentMember = CSharpSpelling.MemberOf(declaration, _model);
        try {
            LowerAttributes(declaration.AttributeLists);
            var returnType = Stamp(TypeNodeFor(symbol.ReturnType), declaration, ConversionSites.Operand, type: symbol.ReturnType);
            var parameters = declaration switch {
                OperatorDeclarationSyntax @operator => @operator.ParameterList.Parameters.Select(LowerParameter).ToArray(),
                ConversionOperatorDeclarationSyntax conversion => conversion.ParameterList.Parameters.Select(LowerParameter).ToArray(),
                _ => [],
            };
            Node? body = null;
            if (declaration is BaseMethodDeclarationSyntax baseMethod) {
                if (baseMethod.Body is { } block)
                    body = LowerBlock(block);
                else if (baseMethod.ExpressionBody is { } arrow) {
                    var value = LowerExpression(arrow.Expression, ConversionSites.Return);
                    var ret = new Return(value);
                    body = Stamp(ret, arrow.Expression, ConversionSites.Return, type: symbol.ReturnType,
                        conversionSyntax: arrow.Expression);
                }
            }
            var method = new MethodDefinitionNode(symbol.Name, returnType, parameters, body,
                IsStatic: symbol.IsStatic, AccessModifier: RoslynMethod.AccessModifierOf(symbol));
            return (MethodDefinitionNode)Stamp(method, declaration, ConversionSites.Operand, type: symbol.ReturnType,
                resolvedMember: new RoslynMethod(symbol, _types));
        }
        finally {
            _currentMember = previous;
        }
    }

    private void LowerEvent(EventDeclarationSyntax declaration, List<MethodDefinitionNode> methods) {
        var previous = _currentMember;
        _currentMember = CSharpSpelling.MemberOf(declaration, _model);
        try {
            LowerAttributes(declaration.AttributeLists);
            foreach (var accessor in declaration.AccessorList?.Accessors ?? []) {
                var accessorMember = CSharpSpelling.MemberOf(accessor, _model);
                var accessorPrevious = _currentMember;
                _currentMember = accessorMember;
                try {
                    var body = accessor.Body is { } block ? LowerBlock(block)
                        : accessor.ExpressionBody is { } arrow ? LowerExpression(arrow.Expression, ConversionSites.Operand)
                        : null;
                    if (body is null)
                        continue;
                    var voidType = Stamp(TypeNodeFor(_compilation.GetSpecialType(SpecialType.System_Void)), declaration,
                        ConversionSites.Operand, type: _compilation.GetSpecialType(SpecialType.System_Void));
                    var method = new MethodDefinitionNode(accessor.Keyword.ValueText, voidType, [], body);
                    methods.Add((MethodDefinitionNode)Stamp(method, accessor, ConversionSites.Operand));
                }
                finally {
                    _currentMember = accessorPrevious;
                }
            }
        }
        finally {
            _currentMember = previous;
        }
    }

    private void LowerEventField(EventFieldDeclarationSyntax declaration) {
        LowerAttributes(declaration.AttributeLists);
        foreach (var variable in declaration.Declaration.Variables) {
            if (variable.Initializer is { } initializer) {
                var previous = _currentMember;
                _currentMember = CSharpSpelling.MemberOf(variable, _model);
                try {
                    var type = _model.GetTypeInfo(declaration.Declaration.Type, _cancellationToken).Type;
                    var value = LowerExpression(initializer.Value, ConversionSites.Initializer);
                    var wrapped = WrapConversion(value, null, type, initializer.Value, ConversionSites.Initializer);
                    _extraNodes.Add(wrapped);
                }
                finally {
                    _currentMember = previous;
                }
            }
        }
    }

    private void LowerDelegate(DelegateDeclarationSyntax declaration, List<MethodDefinitionNode> methods) {
        var symbol = _model.GetDeclaredSymbol(declaration, _cancellationToken) as INamedTypeSymbol;
        var previous = _currentMember;
        _currentMember = CSharpSpelling.MemberOf(declaration, _model);
        try {
            LowerAttributes(declaration.AttributeLists);
            var returnTypeSymbol = symbol?.DelegateInvokeMethod?.ReturnType ?? _compilation.GetSpecialType(SpecialType.System_Void);
            var returnType = Stamp(TypeNodeFor(returnTypeSymbol), declaration, ConversionSites.Operand, type: returnTypeSymbol);
            var parameters = declaration.ParameterList.Parameters.Select(LowerParameter).ToArray();
            var method = new MethodDefinitionNode(declaration.Identifier.ValueText, returnType, parameters, Body: null);
            methods.Add((MethodDefinitionNode)Stamp(method, declaration, ConversionSites.Operand));
        }
        finally {
            _currentMember = previous;
        }
    }

    private void LowerEnumDeclaration(EnumDeclarationSyntax declaration, string? @namespace, List<TypeDefinitionNode> types) {
        var symbol = _model.GetDeclaredSymbol(declaration, _cancellationToken) as INamedTypeSymbol;
        if (symbol is null) {
            Gap(declaration, "unbound-enum");
            return;
        }
        var previous = _currentMember;
        _currentMember = CSharpSpelling.MemberOf(declaration, _model);
        try {
            LowerAttributes(declaration.AttributeLists);
            var underlying = symbol.EnumUnderlyingType ?? _compilation.GetSpecialType(SpecialType.System_Int32);
            var fields = new List<FieldDefinitionNode>();
            foreach (var member in declaration.Members) {
                var memberPrevious = _currentMember;
                _currentMember = CSharpSpelling.MemberOf(member, _model);
                try {
                    LowerAttributes(member.AttributeLists);
                    Node? value = member.EqualsValue is { } equals
                        ? LowerExpression(equals.Value, ConversionSites.Initializer) : null;
                    // An enum member initializer is a constant converted to the underlying integer type; the
                    // compiler's enum type does not carry that conversion into ordinary C# contexts.
                    if (value is not null && StampedTypeOf(value) is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType
                        && enumType.EnumUnderlyingType is { } enumUnderlying)
                        RetypeNode(value, enumUnderlying);
                    var fieldType = Stamp(TypeNodeFor(underlying), member, ConversionSites.Operand, type: underlying);
                    var field = new FieldDefinitionNode(member.Identifier.ValueText, fieldType, value,
                        IsStatic: true, IsConst: true, AccessModifier: AccessModifier.Public);
                    fields.Add((FieldDefinitionNode)Stamp(field, member, ConversionSites.Initializer,
                        type: underlying, conversionSyntax: member.EqualsValue?.Value));
                }
                finally {
                    _currentMember = memberPrevious;
                }
            }
            var enumNode = new TypeDefinitionNode(
                symbol.Name,
                @namespace ?? (symbol.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : null),
                Fields: fields,
                Form: TypeDeclarationForm.Enum,
                AccessModifier: RoslynMethod.AccessModifierOf(symbol));
            types.Add((TypeDefinitionNode)Stamp(enumNode, declaration, ConversionSites.Operand, type: symbol));
        }
        finally {
            _currentMember = previous;
        }
    }

    private Node LowerLocalFunction(LocalFunctionStatementSyntax local) {
        var symbol = _model.GetDeclaredSymbol(local, _cancellationToken) as IMethodSymbol;
        var previous = _currentMember;
        _currentMember = CSharpSpelling.MemberOf(local, _model);
        try {
            LowerAttributes(local.AttributeLists);
            var parameters = local.ParameterList?.Parameters.Select(LowerParameter).ToArray() ?? [];
            var (previousReturn, previousIn) = (_localFunctionReturnType, _inLocalFunction);
            _localFunctionReturnType = symbol?.ReturnType;
            _inLocalFunction = true;
            Node? body = null;
            try {
                if (local.ExpressionBody is { } arrow) {
                    var value = LowerExpression(arrow.Expression, ConversionSites.Return);
                    body = WrapConversion(value, null, symbol?.ReturnType, arrow.Expression, ConversionSites.Return);
                }
                else if (local.Body is { } block) {
                    body = LowerBlock(block);
                }
                else {
                    Gap(local, "local-function-without-body");
                }
            }
            finally {
                _localFunctionReturnType = previousReturn;
                _inLocalFunction = previousIn;
            }
            var lambda = new Lambda(parameters, body ?? new Block([])) {
                IsAsync = local.Modifiers.Any(SyntaxKind.AsyncKeyword),
                IsLocalFunction = true,
            };
            return Stamp(lambda, local, ConversionSites.Operand, type: symbol?.ReturnType);
        }
        finally {
            _currentMember = previous;
        }
    }

    private Node LowerWithExpression(WithExpressionSyntax withExpression, string site) {
        var target = LowerExpression(withExpression.Expression, ConversionSites.Operand);
        var assignments = new List<WithMemberAssignment>();
        foreach (var initializer in withExpression.Initializer.Expressions) {
            if (initializer is not AssignmentExpressionSyntax assignment)
                continue;
            var name = assignment.Left switch {
                IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
                MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
                _ => assignment.Left.ToString(),
            };
            var value = LowerExpression(assignment.Right, ConversionSites.Initializer);
            assignments.Add(new WithMemberAssignment(name, value));
        }
        var type = _model.GetTypeInfo(withExpression, _cancellationToken).Type;
        var node = new WithExpression(target, assignments);
        return Stamp(node, withExpression, site, type: type);
    }

    private Node LowerQueryExpression(QueryExpressionSyntax query, string site) {
        var previousVariables = _queryVariables;
        _queryVariables = new Dictionary<string, ITypeSymbol>(StringComparer.Ordinal);
        try {
            var operands = new List<Node>();
            AddQueryFrom(query.FromClause, operands);
            AddQueryBody(query.Body, operands);
            var type = _model.GetTypeInfo(query, _cancellationToken).Type;
            return Stamp(new RoslynExpressionFormNode(query.Kind().ToString(), operands), query, site, type: type);
        }
        finally {
            _queryVariables = previousVariables;
        }
    }

    private void AddQueryFrom(FromClauseSyntax from, List<Node> operands) {
        var source = LowerExpression(from.Expression, ConversionSites.Operand);
        var sourceType = _model.GetTypeInfo(from.Expression, _cancellationToken).Type;
        var converted = _model.GetTypeInfo(from.Expression, _cancellationToken).ConvertedType;
        var targetType = converted;
        if (sourceType is not null && (targetType is null || SymbolEqualityComparer.Default.Equals(targetType, sourceType))) {
            if (ElementTypeOf(sourceType) is { } element
                && _compilation.GetTypeByMetadataName("System.Collections.Generic.IEnumerable`1") is { } enumerable)
                targetType = enumerable.Construct(element);
        }
        targetType ??= sourceType;
        if (targetType is not null && ElementTypeOf(targetType) is { } rangeType)
            _queryVariables[from.Identifier.ValueText] = rangeType;
        if (sourceType is not null && targetType is not null) {
            var wrapper = Stamp(new RoslynConversionFormNode("QueryFrom", source,
                TypeSymbolNode(sourceType, from), TypeSymbolNode(targetType, from)),
                from, ConversionSites.Operand, type: targetType);
            operands.Add(wrapper);
        }
        else {
            operands.Add(source);
        }
    }

    private void AddQueryBody(QueryBodySyntax body, List<Node> operands) {
        foreach (var clause in body.Clauses) {
            switch (clause) {
                case FromClauseSyntax from:
                    AddQueryFrom(from, operands);
                    break;
                case WhereClauseSyntax where: {
                        var condition = LowerExpression(where.Condition, ConversionSites.Operand);
                        var range = _queryVariables.Values.LastOrDefault();
                        var target = range is null ? null
                            : MakeDelegateType(_compilation.GetSpecialType(SpecialType.System_Boolean), range);
                        operands.Add(WrapQueryLambda(condition, where.Condition, target));
                        break;
                    }
                case LetClauseSyntax let:
                    operands.Add(LowerExpression(let.Expression, ConversionSites.Operand));
                    break;
                case JoinClauseSyntax join:
                    operands.Add(LowerExpression(join.InExpression, ConversionSites.Operand));
                    operands.Add(LowerExpression(join.LeftExpression, ConversionSites.Operand));
                    operands.Add(LowerExpression(join.RightExpression, ConversionSites.Operand));
                    break;
                case OrderByClauseSyntax orderBy:
                    foreach (var ordering in orderBy.Orderings)
                        operands.Add(LowerExpression(ordering.Expression, ConversionSites.Operand));
                    break;
                default:
                    operands.AddRange(LowerNestedChildren(clause));
                    break;
            }
        }
        switch (body.SelectOrGroup) {
            case SelectClauseSyntax select: {
                    var value = LowerExpression(select.Expression, ConversionSites.Operand);
                    var range = _queryVariables.Values.LastOrDefault();
                    var result = _model.GetTypeInfo(select.Expression, _cancellationToken).Type;
                    var target = range is null || result is null ? null : MakeDelegateType(result, range);
                    operands.Add(WrapQueryLambda(value, select.Expression, target));
                    break;
                }
            case GroupClauseSyntax group:
                operands.Add(LowerExpression(group.GroupExpression, ConversionSites.Operand));
                operands.Add(LowerExpression(group.ByExpression, ConversionSites.Operand));
                break;
        }
        if (body.Continuation is { } continuation)
            AddQueryBody(continuation.Body, operands);
    }

    private Node WrapQueryLambda(Node value, SyntaxNode syntax, ITypeSymbol? target) {
        if (target is null)
            return value;
        var sourceNode = Stamp(new TypeReference("lambda"), syntax, ConversionSites.Operand,
            typeDefinition: _types.Form(RoslynFormKind.Lambda));
        var targetNode = TypeSymbolNode(target, syntax);
        return Stamp(new RoslynConversionFormNode("QueryLambda", value, sourceNode, targetNode),
            syntax, ConversionSites.Operand, type: target);
    }

    private ITypeSymbol? MakeDelegateType(ITypeSymbol returnType, params ITypeSymbol[] parameters) {
        var isAction = returnType.SpecialType is SpecialType.System_Void;
        ITypeSymbol? definition;
        if (isAction) {
            if (parameters.Length == 0)
                definition = _compilation.GetTypeByMetadataName("System.Action");
            else if (parameters.Length <= 16)
                definition = _compilation.GetTypeByMetadataName("System.Action`" + parameters.Length);
            else
                definition = null;
        }
        else if (parameters.Length + 1 <= 17)
            definition = _compilation.GetTypeByMetadataName("System.Func`" + (parameters.Length + 1));
        else
            definition = null;
        if (definition is not INamedTypeSymbol { TypeParameters.Length: > 0 } generic)
            return definition;
        return generic.Construct(isAction ? [.. parameters] : [.. parameters, returnType]);
    }

    private ITypeSymbol? NaturalDelegateType(IMethodSymbol method) {
        var parameters = method.Parameters.Select(static parameter => (ITypeSymbol)parameter.Type).ToArray();
        var isAction = method.ReturnsVoid;
        ITypeSymbol? definition;
        if (isAction) {
            if (parameters.Length == 0)
                definition = _compilation.GetTypeByMetadataName("System.Action");
            else if (parameters.Length <= 16) {
                var name = "System.Action`" + parameters.Length;
                definition = _compilation.GetTypeByMetadataName(name);
            }
            else {
                definition = null;
            }
        }
        else {
            if (parameters.Length + 1 <= 17) {
                var name = "System.Func`" + (parameters.Length + 1);
                definition = _compilation.GetTypeByMetadataName(name);
            }
            else {
                definition = null;
            }
        }
        return definition is INamedTypeSymbol { TypeParameters.Length: > 0 } generic
            ? generic.Construct([.. parameters, method.ReturnType])
            : definition;
    }

    private Node WrapNaturalDelegate(Node value, ExpressionSyntax valueSyntax, ITypeSymbol? targetType) {
        if (targetType is not { Name: "Delegate", ContainingNamespace: { } ns }
            || ns.ToDisplayString() != "System")
            return value;
        var info = _model.GetSymbolInfo(valueSyntax, _cancellationToken);
        var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
        if (symbol is not IMethodSymbol method || NaturalDelegateType(method) is not { } natural)
            return value;
        var naturalNode = TypeSymbolNode(natural, valueSyntax);
        return Stamp(new RoslynConversionFormNode("MethodGroupNatural", value, null, naturalNode),
            valueSyntax, ConversionSites.Assignment, type: natural);
    }
}