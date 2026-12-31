using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Ingestion;
using Poly.Introspection;

namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>A construct the internal C# lowering did not map to a Poly node. The front end copies every gap into the
/// public coverage ledger, so a skipped construct or conversion is never silently missing.</summary>
internal sealed record RoslynGap(string Construct, string Code, string? Document, SourceSpan? Span, string? Member);

/// <summary>A C# construct with no existing Poly.AbstractSyntax node form. It is only a ledger marker in the internal
/// tree; the shared conversion pass does not treat it as executable meaning.</summary>
internal sealed record RoslynUnsupportedNode(
    string Construct, string Role, IReadOnlyList<Node> Operands) : ExtensionNode {
    public override IEnumerable<Node> Children => Operands;
    public override string ToString() => $"<unsupported {Role}: {Construct}>";
}

/// <summary>A C# construct handled by the lowering that has no existing Poly node form; its lowered operands stay
/// children so the shared analysis pass still sees every conversion inside it.</summary>
internal sealed record RoslynExpressionFormNode(
    string Form, IReadOnlyList<Node> Operands) : ExtensionNode {
    public override IEnumerable<Node> Children => Operands;
    public override string ToString() => $"<{Form}>";
}

/// <summary>A C# expression whose optional operand evaluates only after the required one, such as null-conditional
/// access; the shared failure-path flow treats the optional operand as reachable on only some paths.</summary>
internal sealed record RoslynOptionalExpressionNode(
    string Form, Node Required, Node Optional) : ExtensionNode, IOptionalEvaluationNode {
    public override IEnumerable<Node> Children => [Required, Optional];
    public override string ToString() => $"<{Form}>";
}

/// <summary>One implicit conversion site the lowering states explicitly, using the shared conversion rules to
/// classify it. The target (and optionally the source, for a spread's element type) is a node carrying the resolved
/// type; the operand stays a child so conversions inside it are still seen.</summary>
internal sealed record RoslynConversionFormNode(
    string Form, Node Value, Node? SourceType, Node TargetType) : ExtensionNode, IImplicitConversionNode {
    public override IEnumerable<Node> Children => [Value];
    public override string ToString() => $"<conversion:{Form}>";
}

/// <summary>A constructor initializer (<c>: this(...)</c> or <c>: base(...)</c>) with lowered argument nodes. The
/// resolved constructor supplies the parameter types to the shared conversion pass.</summary>
internal sealed record RoslynConstructorInitializerNode(
    string Kind, IReadOnlyList<Node> Arguments) : ExtensionNode, IArgumentConversionNode {
    public override IEnumerable<Node> Children => Arguments;
    public override string ToString() => $"<constructor-initializer {Kind}>";
}

internal sealed class RoslynLoweredDocument {
    public required string Document { get; init; }
    public required CompilationUnitNode Root { get; init; }
    public required IReadOnlyList<(Node Node, ITypeDefinition Type)> Types { get; init; }
    public required IReadOnlyList<(Node Node, ITypeMember Member)> Members { get; init; }
    public required IReadOnlyList<(Node Node, object? Value)> Constants { get; init; }
    public required IReadOnlyDictionary<(NodeId Node, bool IsImplicit), ConversionSite> Sites { get; init; }
    public required IReadOnlyList<Node> CheckedArithmetic { get; init; }
    public required IReadOnlyList<Node> WrittenVariables { get; init; }
    public required IReadOnlyList<RoslynGap> Gaps { get; init; }
}

/// <summary>
/// Lowers one Roslyn syntax/semantic document into Poly's existing <see cref="Node"/> tree. The tree is internal and
/// analysis-only: it carries source locations, resolved Roslyn types and members, and explicit gaps for constructs that
/// have no Poly node form yet.
/// </summary>
internal sealed partial class RoslynLowering {
    private readonly string _document;
    private readonly SyntaxTree _tree;
    private readonly SemanticModel _model;
    private readonly CSharpCompilation _compilation;
    private readonly RoslynTypeSystem _types;
    private readonly CancellationToken _cancellationToken;
    private readonly List<(Node Node, ITypeDefinition Type)> _typeFacts = [];
    private readonly Dictionary<NodeId, ITypeSymbol> _stampedTypes = [];
    private readonly List<(Node Node, ITypeMember Member)> _memberFacts = [];
    private readonly List<(Node Node, object? Value)> _constantFacts = [];
    private readonly Dictionary<(NodeId Node, bool IsImplicit), ConversionSite> _sites = [];
    private readonly List<RoslynGap> _gaps = [];
    private readonly List<Node> _extraNodes = [];
    private readonly List<Node> _checkedArithmetic = [];
    private readonly List<Node> _writtenVariables = [];
    private readonly HashSet<(string? Member, string Construct, string Code, int Start, int End)> _gapKeys = [];
    private string? _currentMember;
    private Node? _conditionalReceiver;
    private ITypeSymbol? _localFunctionReturnType;
    private bool _inLocalFunction;
    private Dictionary<string, ITypeSymbol> _queryVariables = new(StringComparer.Ordinal);

    public RoslynLowering(
        string document, SyntaxTree tree, SemanticModel model, CSharpCompilation compilation, RoslynTypeSystem types,
        CancellationToken cancellationToken) {
        _document = document;
        _tree = tree;
        _model = model;
        _compilation = compilation;
        _types = types;
        _cancellationToken = cancellationToken;
    }

    public RoslynLoweredDocument Lower() {
        _cancellationToken.ThrowIfCancellationRequested();
        var root = (CompilationUnitSyntax)_tree.GetRoot(_cancellationToken);
        LowerAttributes(root.AttributeLists);
        var usings = new List<string>();
        foreach (var directive in root.Usings)
            usings.Add(directive.Name?.ToString() ?? directive.ToString());
        var types = new List<TypeDefinitionNode>();
        var statements = new List<Node>();
        var firstNamespace = default(string);
        foreach (var member in root.Members)
            LowerTopLevel(member, null, types, statements, ref firstNamespace);
        if (_extraNodes.Count > 0)
            statements.AddRange(_extraNodes);
        var unit = new CompilationUnitNode(usings, firstNamespace, types, statements.Count > 0 ? statements : null);
        var located = Stamp(unit, root, ConversionSites.Operand);
        return new RoslynLoweredDocument {
            Document = _document,
            Root = (CompilationUnitNode)located,
            Types = _typeFacts,
            Members = _memberFacts,
            Constants = _constantFacts,
            Sites = _sites,
            CheckedArithmetic = _checkedArithmetic,
            WrittenVariables = _writtenVariables,
            Gaps = _gaps,
        };
    }

    private void LowerTopLevel(
        MemberDeclarationSyntax member, string? @namespace, List<TypeDefinitionNode> types, List<Node> statements,
        ref string? firstNamespace) {
        _cancellationToken.ThrowIfCancellationRequested();
        switch (member) {
            case BaseNamespaceDeclarationSyntax ns: {
                    var name = @namespace is null ? ns.Name.ToString() : $"{@namespace}.{ns.Name}";
                    firstNamespace ??= name;
                    foreach (var nested in ns.Members)
                        LowerTopLevel(nested, name, types, statements, ref firstNamespace);
                    return;
                }
            case TypeDeclarationSyntax declaration: {
                    firstNamespace ??= @namespace;
                    LowerTypeDeclaration(declaration, @namespace, types);
                    return;
                }
            case GlobalStatementSyntax global: {
                    var previous = _currentMember;
                    _currentMember = CSharpSpelling.MemberOf(global, _model);
                    try {
                        statements.Add(LowerStatement(global.Statement));
                    }
                    finally {
                        _currentMember = previous;
                    }
                    return;
                }
            case EnumDeclarationSyntax @enum:
                LowerEnumDeclaration(@enum, @namespace, types);
                return;
            case BaseTypeDeclarationSyntax other:
                Gap(other, other.Kind().ToString(), "type-declaration");
                return;
            default:
                Gap(member, member.Kind().ToString(), "top-level-member");
                return;
        }
    }

    private void LowerTypeDeclaration(
        TypeDeclarationSyntax declaration, string? @namespace, List<TypeDefinitionNode> types) {
        var symbol = _model.GetDeclaredSymbol(declaration, _cancellationToken) as INamedTypeSymbol;
        if (symbol is null) {
            Gap(declaration, "unbound-type");
            return;
        }
        LowerAttributes(declaration.AttributeLists);
        if (declaration.TypeParameterList is { } typeParameters) {
            var outer = CSharpSpelling.MemberOf(declaration, _model);
            foreach (var parameter in typeParameters.Parameters) {
                var previous = _currentMember;
                _currentMember = outer;
                try {
                    LowerAttributes(parameter.AttributeLists);
                }
                finally {
                    _currentMember = previous;
                }
            }
        }
        var fields = new List<FieldDefinitionNode>();
        var methods = new List<MethodDefinitionNode>();
        var properties = new List<PropertyDefinitionNode>();
        var constructors = new List<ConstructorDefinitionNode>();
        foreach (var member in declaration.Members) {
            _cancellationToken.ThrowIfCancellationRequested();
            switch (member) {
                case MethodDeclarationSyntax method:
                    if (LowerMethod(method) is { } loweredMethod)
                        methods.Add(loweredMethod);
                    break;
                case FieldDeclarationSyntax field:
                    fields.AddRange(LowerFields(field));
                    break;
                case ConstructorDeclarationSyntax constructorDeclaration:
                    if (LowerConstructor(constructorDeclaration) is { } constructor)
                        constructors.Add(constructor);
                    break;
                case PropertyDeclarationSyntax property:
                    if (LowerProperty(property) is { } loweredProperty)
                        properties.Add(loweredProperty);
                    break;
                case IndexerDeclarationSyntax indexer:
                    if (LowerIndexer(indexer) is { } loweredIndexer)
                        properties.Add(loweredIndexer);
                    break;
                case OperatorDeclarationSyntax @operator:
                    if (LowerFunctionDeclaration(@operator, @namespace, types) is { } loweredOperator)
                        methods.Add(loweredOperator);
                    break;
                case ConversionOperatorDeclarationSyntax conversionOperator:
                    if (LowerFunctionDeclaration(conversionOperator, @namespace, types) is { } loweredConversion)
                        methods.Add(loweredConversion);
                    break;
                case DestructorDeclarationSyntax destructor:
                    if (LowerFunctionDeclaration(destructor, @namespace, types) is { } loweredDestructor)
                        methods.Add(loweredDestructor);
                    break;
                case EventDeclarationSyntax @event:
                    LowerEvent(@event, methods);
                    break;
                case EventFieldDeclarationSyntax eventField:
                    LowerEventField(eventField);
                    break;
                case DelegateDeclarationSyntax @delegate:
                    LowerDelegate(@delegate, methods);
                    break;
                case EnumDeclarationSyntax @enum:
                    LowerEnumDeclaration(@enum, @namespace, types);
                    break;
                case TypeDeclarationSyntax nested:
                    LowerTypeDeclaration(nested, @namespace, types);
                    break;
                default:
                    Gap(member, member.Kind().ToString());
                    break;
            }
        }
        var form = declaration switch {
            StructDeclarationSyntax => TypeDeclarationForm.Struct,
            InterfaceDeclarationSyntax => TypeDeclarationForm.Interface,
            RecordDeclarationSyntax => TypeDeclarationForm.Record,
            _ => TypeDeclarationForm.Class,
        };
        Node? baseType = null;
        if (symbol.BaseType is { SpecialType: not SpecialType.System_Object } baseSymbol && baseSymbol.TypeKind is not TypeKind.Error)
            baseType = LowerTypeFromSymbol(baseSymbol, declaration, "operand");
        var interfaces = symbol.AllInterfaces
            .Where(static item => item.TypeKind is not TypeKind.Error)
            .Select(item => LowerTypeFromSymbol(item, declaration, "operand"))
            .ToArray();
        if (declaration.BaseList is { } baseList) {
            foreach (var primaryBase in baseList.Types.OfType<PrimaryConstructorBaseTypeSyntax>()) {
                var previous = _currentMember;
                _currentMember = CSharpSpelling.MemberOf(primaryBase, _model);
                try {
                    var targetConstructor = _model.GetSymbolInfo(primaryBase, _cancellationToken).Symbol as IMethodSymbol;
                    if (!TryLowerArguments(primaryBase.ArgumentList.Arguments, targetConstructor, [], out var arguments)) {
                        _extraNodes.Add(Unsupported(primaryBase, "arguments", [.. arguments]));
                        continue;
                    }
                    _extraNodes.Add(Stamp(new RoslynConstructorInitializerNode(primaryBase.Kind().ToString(), [.. arguments]),
                        primaryBase, ConversionSites.Argument,
                        resolvedMember: targetConstructor is null ? null : new RoslynConstructor(targetConstructor, _types)));
                }
                finally {
                    _currentMember = previous;
                }
            }
        }
        var modifiers = declaration.Modifiers;
        var access = RoslynMethod.AccessModifierOf(symbol);
        var primaryParameters = declaration.ParameterList is { } parameterList
            ? parameterList.Parameters.Select(parameter => LowerParameter(parameter)).ToArray()
            : null;
        var node = new TypeDefinitionNode(
            declaration.Identifier.ValueText,
            @namespace ?? (symbol.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : null),
            constructors.Count > 0 ? constructors : null,
            Properties: properties.Count > 0 ? properties : null,
            Methods: methods.Count > 0 ? methods : null,
            Fields: fields.Count > 0 ? fields : null,
            BaseType: baseType,
            Interfaces: interfaces.Length > 0 ? interfaces : null,
            GenericParameters: declaration.TypeParameterList is { } declaredTypeParameters
                ? [.. declaredTypeParameters.Parameters.Select(parameter => new Parameter(parameter.Identifier.ValueText))]
                : null,
            PrimaryConstructorParameters: primaryParameters is { Length: > 0 } ? primaryParameters : null,
            Form: form,
            AccessModifier: access) {
            IsStatic = modifiers.Any(SyntaxKind.StaticKeyword),
            IsSealed = modifiers.Any(SyntaxKind.SealedKeyword),
        };
        types.Add((TypeDefinitionNode)Stamp(node, declaration, ConversionSites.Operand, type: symbol));
    }

    private IEnumerable<FieldDefinitionNode> LowerFields(FieldDeclarationSyntax declaration) {
        var modifiers = declaration.Modifiers;
        var isConst = modifiers.Any(SyntaxKind.ConstKeyword);
        var isStatic = modifiers.Any(SyntaxKind.StaticKeyword);
        var isReadOnly = modifiers.Any(SyntaxKind.ReadOnlyKeyword);
        var isVolatile = modifiers.Any(SyntaxKind.VolatileKeyword);
        LowerAttributes(declaration.AttributeLists);
        foreach (var variable in declaration.Declaration.Variables) {
            _cancellationToken.ThrowIfCancellationRequested();
            var previous = _currentMember;
            _currentMember = CSharpSpelling.MemberOf(variable, _model);
            try {
                var symbol = _model.GetDeclaredSymbol(variable, _cancellationToken) as IFieldSymbol;
                var type = _model.GetTypeInfo(declaration.Declaration.Type, _cancellationToken).Type ?? symbol?.Type;
                var typeNode = LowerType(declaration.Declaration.Type, type);
                var initializer = variable.Initializer is { } init ? LowerExpression(init.Value, ConversionSites.Initializer) : null;
                var field = new FieldDefinitionNode(
                    variable.Identifier.ValueText, typeNode, initializer, isStatic, isReadOnly, isVolatile, isConst,
                    RoslynMethod.AccessModifierOf(symbol)) {
                    Attributes = [],
                };
                yield return (FieldDefinitionNode)Stamp(
                    field, variable, initializer is null ? ConversionSites.Operand : ConversionSites.Initializer, type: symbol?.Type,
                    conversionSyntax: variable.Initializer?.Value);
            }
            finally {
                _currentMember = previous;
            }
        }
    }

    private PropertyDefinitionNode? LowerProperty(PropertyDeclarationSyntax declaration) {
        var symbol = _model.GetDeclaredSymbol(declaration, _cancellationToken) as IPropertySymbol;
        if (symbol is null) {
            Gap(declaration, "unbound-property");
            return null;
        }
        var previous = _currentMember;
        _currentMember = CSharpSpelling.MemberOf(declaration, _model);
        try {
            LowerAttributes(declaration.AttributeLists);
            var type = LowerType(declaration.Type, symbol.Type);
            var initializerValue = declaration.Initializer is { } init
                ? LowerExpression(init.Value, ConversionSites.Initializer)
                : null;
            var initializer = initializerValue is null ? null : new PropertyInitializerDefinitionNode(initializerValue);
            PropertyGetterDefinitionNode? getter = null;
            PropertySetterDefinitionNode? setter = null;
            if (declaration.ExpressionBody is { } expressionBody)
                getter = new PropertyGetterDefinitionNode(ExpressionReturn(expressionBody.Expression, symbol.Type));
            foreach (var accessor in declaration.AccessorList?.Accessors ?? []) {
                if (accessor.IsKind(SyntaxKind.GetAccessorDeclaration))
                    getter = new PropertyGetterDefinitionNode(AccessorBody(accessor, symbol.Type));
                else if (accessor.IsKind(SyntaxKind.SetAccessorDeclaration) || accessor.IsKind(SyntaxKind.InitAccessorDeclaration))
                    setter = new PropertySetterDefinitionNode(LowerValueParameter(accessor, symbol.Type), AccessorBody(accessor, symbol.Type));
            }
            var property = new PropertyDefinitionNode(
                declaration.Identifier.ValueText, type, Getter: getter, Setter: setter, Initializer: initializer,
                IsStatic: declaration.Modifiers.Any(SyntaxKind.StaticKeyword),
                IsVolatile: declaration.Modifiers.Any(SyntaxKind.VolatileKeyword),
                AccessModifier: RoslynMethod.AccessModifierOf(symbol));
            return (PropertyDefinitionNode)Stamp(
                property, declaration, initializerValue is null ? ConversionSites.Operand : ConversionSites.Initializer,
                type: symbol.Type, resolvedMember: new RoslynProperty(symbol, _types),
                conversionSyntax: declaration.Initializer?.Value);
        }
        finally {
            _currentMember = previous;
        }
    }

    private PropertyDefinitionNode? LowerIndexer(IndexerDeclarationSyntax declaration) {
        var symbol = _model.GetDeclaredSymbol(declaration, _cancellationToken) as IPropertySymbol;
        if (symbol is null) {
            Gap(declaration, "unbound-indexer");
            return null;
        }
        var previous = _currentMember;
        _currentMember = CSharpSpelling.MemberOf(declaration, _model);
        try {
            LowerAttributes(declaration.AttributeLists);
            var type = LowerType(declaration.Type, symbol.Type);
            var parameters = declaration.ParameterList.Parameters.Select(parameter => LowerParameter(parameter)).ToArray();
            PropertyGetterDefinitionNode? getter = null;
            PropertySetterDefinitionNode? setter = null;
            if (declaration.ExpressionBody is { } expressionBody)
                getter = new PropertyGetterDefinitionNode(ExpressionReturn(expressionBody.Expression, symbol.Type));
            foreach (var accessor in declaration.AccessorList?.Accessors ?? []) {
                if (accessor.IsKind(SyntaxKind.GetAccessorDeclaration))
                    getter = new PropertyGetterDefinitionNode(AccessorBody(accessor, symbol.Type));
                else if (accessor.IsKind(SyntaxKind.SetAccessorDeclaration) || accessor.IsKind(SyntaxKind.InitAccessorDeclaration))
                    setter = new PropertySetterDefinitionNode(LowerValueParameter(accessor, symbol.Type), AccessorBody(accessor, symbol.Type));
            }
            var property = new PropertyDefinitionNode(
                symbol.Name, type, Getter: getter, Setter: setter, IndexParameters: parameters,
                IsStatic: declaration.Modifiers.Any(SyntaxKind.StaticKeyword),
                AccessModifier: RoslynMethod.AccessModifierOf(symbol));
            return (PropertyDefinitionNode)Stamp(property, declaration, ConversionSites.Operand, type: symbol.Type);
        }
        finally {
            _currentMember = previous;
        }
    }

    private Node ExpressionReturn(ExpressionSyntax expression, ITypeSymbol? returnType) {
        var value = LowerExpression(expression, ConversionSites.Return);
        var ret = new Return(value);
        return Stamp(ret, expression, ConversionSites.Return, type: returnType, conversionSyntax: expression);
    }

    private Node? AccessorBody(AccessorDeclarationSyntax accessor, ITypeSymbol? returnType) {
        if (accessor.Body is { } block)
            return LowerBlock(block);
        if (accessor.ExpressionBody is { } expressionBody)
            return accessor.IsKind(SyntaxKind.GetAccessorDeclaration)
                ? ExpressionReturn(expressionBody.Expression, returnType)
                : LowerExpression(expressionBody.Expression, ConversionSites.Operand);
        return null;
    }

    private Parameter LowerValueParameter(AccessorDeclarationSyntax accessor, ITypeSymbol type) {
        var typeNode = LowerTypeFromSymbol(type, accessor, ConversionSites.Operand);
        return (Parameter)Stamp(new Parameter("value", typeNode), accessor, ConversionSites.Operand, type: type);
    }

    private MethodDefinitionNode? LowerMethod(MethodDeclarationSyntax declaration) {
        var symbol = _model.GetDeclaredSymbol(declaration, _cancellationToken) as IMethodSymbol;
        if (symbol is null) {
            Gap(declaration, "unbound-method");
            return null;
        }
        var previous = _currentMember;
        _currentMember = CSharpSpelling.MemberOf(declaration, _model);
        try {
            LowerAttributes(declaration.AttributeLists);
            var returnType = LowerType(declaration.ReturnType, symbol.ReturnType);
            var parameters = declaration.ParameterList.Parameters
                .Select(parameter => LowerParameter(parameter))
                .ToArray();
            Node? body = null;
            if (declaration.Body is { } block)
                body = LowerBlock(block);
            else if (declaration.ExpressionBody is { } expressionBody) {
                var valueSyntax = expressionBody.Expression;
                var value = LowerExpression(valueSyntax, ConversionSites.Return);
                var ret = new Return(value);
                body = Stamp(ret, valueSyntax, ConversionSites.Return, type: symbol.ReturnType, conversionSyntax: valueSyntax);
            }
            else if (declaration.Modifiers.Any(SyntaxKind.PartialKeyword) || declaration.Modifiers.Any(SyntaxKind.AbstractKeyword)
                || declaration.Modifiers.Any(SyntaxKind.ExternKeyword) || symbol.IsAbstract || symbol.IsExtern
                || symbol.ContainingType.TypeKind is TypeKind.Interface) {
                // A declaration without a body has nothing to lower; the syntax form itself is represented.
            }
            else {
                Gap(declaration, "method-without-body");
            }
            var method = new MethodDefinitionNode(
                declaration.Identifier.ValueText,
                returnType,
                parameters,
                body,
                IsStatic: declaration.Modifiers.Any(SyntaxKind.StaticKeyword),
                IsAsync: declaration.Modifiers.Any(SyntaxKind.AsyncKeyword),
                IsOverride: declaration.Modifiers.Any(SyntaxKind.OverrideKeyword),
                GenericParameters: declaration.TypeParameterList is { } typeParameters
                    ? [.. typeParameters.Parameters.Select(parameter => new Parameter(parameter.Identifier.ValueText))]
                    : null,
                AccessModifier: RoslynMethod.AccessModifierOf(symbol));
            return (MethodDefinitionNode)Stamp(method, declaration, ConversionSites.Operand, type: symbol.ReturnType,
                resolvedMember: new RoslynMethod(symbol, _types));
        }
        finally {
            _currentMember = previous;
        }
    }

    private ConstructorDefinitionNode? LowerConstructor(ConstructorDeclarationSyntax declaration) {
        var symbol = _model.GetDeclaredSymbol(declaration, _cancellationToken) as IMethodSymbol;
        if (symbol is null) {
            Gap(declaration, "unbound-constructor");
            return null;
        }
        var previous = _currentMember;
        _currentMember = CSharpSpelling.MemberOf(declaration, _model);
        try {
            LowerAttributes(declaration.AttributeLists);
            var parameters = declaration.ParameterList.Parameters.Select(parameter => LowerParameter(parameter)).ToArray();
            Node? body = null;
            if (declaration.Body is { } block)
                body = LowerBlock(block);
            else if (declaration.ExpressionBody is { } expressionBody)
                body = LowerExpression(expressionBody.Expression, ConversionSites.Operand);
            else if (!symbol.IsExtern && !symbol.IsAbstract)
                Gap(declaration, "constructor-without-body");
            var children = new List<Node>();
            if (declaration.Initializer is { } initializerSyntax) {
                var targetConstructor = _model.GetSymbolInfo(initializerSyntax, _cancellationToken).Symbol as IMethodSymbol;
                if (!TryLowerArguments(initializerSyntax.ArgumentList.Arguments, targetConstructor, [], out var arguments)) {
                    children.Add(Unsupported(initializerSyntax, "arguments", [.. arguments]));
                }
                else {
                    children.Add(Stamp(new RoslynConstructorInitializerNode(initializerSyntax.Kind().ToString(), [.. arguments]),
                        initializerSyntax, ConversionSites.Argument,
                        resolvedMember: targetConstructor is null ? null : new RoslynConstructor(targetConstructor, _types)));
                }
            }
            if (body is not null)
                children.Add(body);
            var constructor = new ConstructorDefinitionNode(
                parameters, children.Count > 0 ? new RoslynExpressionFormNode("ConstructorBody", children) : null,
                AccessModifier: RoslynMethod.AccessModifierOf(symbol));
            return (ConstructorDefinitionNode)Stamp(constructor, declaration, ConversionSites.Operand,
                resolvedMember: new RoslynConstructor(symbol, _types));
        }
        finally {
            _currentMember = previous;
        }
    }

    private Parameter LowerParameter(ParameterSyntax syntax) {
        LowerAttributes(syntax.AttributeLists);
        var symbol = _model.GetDeclaredSymbol(syntax, _cancellationToken) as IParameterSymbol;
        var type = symbol?.Type ?? (syntax.Type is { } parameterType ? _model.GetTypeInfo(parameterType, _cancellationToken).Type : null);
        var typeNode = syntax.Type is not null ? LowerType(syntax.Type, type) : null;
        var defaultValue = syntax.Default is { } @default
            ? LowerExpression(@default.Value, ConversionSites.Initializer)
            : null;
        var parameter = new Parameter(syntax.Identifier.ValueText, typeNode, defaultValue);
        return (Parameter)Stamp(
            parameter, syntax, defaultValue is null ? ConversionSites.Operand : ConversionSites.Initializer,
            type: symbol?.Type, conversionSyntax: syntax.Default?.Value);
    }

    private Node LowerBlock(BlockSyntax block) {
        var lowered = LowerStatements(block.Statements);
        return Stamp(lowered, block, ConversionSites.Operand);
    }

    private Block LowerStatements(IReadOnlyList<StatementSyntax> statements) {
        var variables = new List<Node>();
        var nodes = new List<Node>();
        foreach (var statement in statements) {
            _cancellationToken.ThrowIfCancellationRequested();
            if (statement is LocalDeclarationStatementSyntax local) {
                var isConst = local.Modifiers.Any(SyntaxKind.ConstKeyword);
                foreach (var variable in local.Declaration.Variables) {
                    var symbol = _model.GetDeclaredSymbol(variable, _cancellationToken) as ILocalSymbol;
                    var declaredType = local.Declaration.Type is IdentifierNameSyntax { Identifier.ValueText: "var" }
                        ? null : LowerType(local.Declaration.Type, symbol?.Type);
                    var variableNode = (Variable)Stamp(
                        new Variable(variable.Identifier.ValueText) { IsConst = isConst, DeclaredType = declaredType },
                        variable, ConversionSites.Operand, type: symbol?.Type);
                    variables.Add(variableNode);
                    if (variable.Initializer is { } initializer) {
                        var value = WrapNaturalDelegate(
                            LowerExpression(initializer.Value, ConversionSites.Initializer), initializer.Value, symbol?.Type);
                        var assignment = new Assignment(variableNode, value);
                        nodes.Add(Stamp(
                            assignment, initializer, ConversionSites.Initializer, type: symbol?.Type,
                            conversionSyntax: initializer.Value));
                    }
                }
                continue;
            }
            nodes.Add(LowerStatement(statement));
        }
        return new Block(nodes, variables);
    }

    private Node LowerStatement(StatementSyntax statement) {
        _cancellationToken.ThrowIfCancellationRequested();
        ExecutionStack.Ensure();
        switch (statement) {
            case BlockSyntax block:
                return LowerBlock(block);
            case LocalDeclarationStatementSyntax local:
                return LowerLocalDeclaration(local);
            case ExpressionStatementSyntax expression:
                return LowerExpression(expression.Expression, ConversionSites.Operand);
            case ReturnStatementSyntax ret: {
                    var valueSyntax = ret.Expression;
                    var value = valueSyntax is null ? null : LowerExpression(valueSyntax, ConversionSites.Return);
                    if (_inLocalFunction) {
                        if (value is not null && valueSyntax is not null)
                            value = WrapConversion(value, null, _localFunctionReturnType, valueSyntax, ConversionSites.Return);
                        return Stamp(new RoslynExpressionFormNode("LocalReturn", value is null ? [] : [value]), ret, ConversionSites.Return);
                    }
                    var node = new Return(value);
                    return Stamp(node, ret, ConversionSites.Return, conversionSyntax: valueSyntax);
                }
            case IfStatementSyntax conditional: {
                    var condition = LowerExpression(conditional.Condition, ConversionSites.Operand);
                    var then = LowerStatement(conditional.Statement);
                    var otherwise = conditional.Else is { } @else ? LowerStatement(@else.Statement) : null;
                    var node = new IfStatement(condition, then, otherwise);
                    return Stamp(node, conditional, ConversionSites.Operand);
                }
            case WhileStatementSyntax loop: {
                    var condition = LowerExpression(loop.Condition, ConversionSites.Operand);
                    var body = LowerStatement(loop.Statement);
                    return Stamp(new WhileLoop(condition, body), loop, ConversionSites.Operand);
                }
            case ForStatementSyntax loop: {
                    var declared = new List<Variable>();
                    Node? initializer = null;
                    if (loop.Declaration is { } declaration) {
                        var declaredNodes = new List<Node>();
                        foreach (var variable in declaration.Variables) {
                            var symbol = _model.GetDeclaredSymbol(variable, _cancellationToken) as ILocalSymbol;
                            var declaredType = declaration.Type is IdentifierNameSyntax { Identifier.ValueText: "var" }
                                ? null : LowerType(declaration.Type, symbol?.Type);
                            var variableNode = (Variable)Stamp(
                                new Variable(variable.Identifier.ValueText) { DeclaredType = declaredType },
                                variable, ConversionSites.Operand, type: symbol?.Type);
                            declared.Add(variableNode);
                            if (variable.Initializer is { } init) {
                                var value = LowerExpression(init.Value, ConversionSites.Initializer);
                                declaredNodes.Add(Stamp(
                                    new Assignment(variableNode, value), init, ConversionSites.Initializer, type: symbol?.Type,
                                    conversionSyntax: init.Value));
                            }
                        }
                        initializer = declaredNodes.Count switch {
                            0 => null,
                            1 => declaredNodes[0],
                            _ => Stamp(new Block(declaredNodes), declaration, ConversionSites.Operand),
                        };
                    }
                    else if (loop.Initializers.Count > 0) {
                        var initializers = loop.Initializers.Select(item => LowerExpression(item, ConversionSites.Operand)).ToArray();
                        initializer = initializers.Length == 1 ? initializers[0] : Stamp(new Block(initializers), loop, ConversionSites.Operand);
                    }
                    var condition = loop.Condition is { } c ? LowerExpression(c, ConversionSites.Operand) : null;
                    var increment = loop.Incrementors.Count > 0
                        ? loop.Incrementors.Count == 1
                            ? LowerExpression(loop.Incrementors[0], ConversionSites.Operand)
                            : Stamp(new Block(loop.Incrementors.Select(item => LowerExpression(item, ConversionSites.Operand))), loop, ConversionSites.Operand)
                        : null;
                    var body = LowerStatement(loop.Statement);
                    var node = new ForLoop(initializer, condition, increment, body,
                        DeclaredVariables: declared.Count > 0 ? declared : null);
                    return Stamp(node, loop, ConversionSites.Operand);
                }
            case ForEachStatementSyntax loop: {
                    var collection = LowerExpression(loop.Expression, ConversionSites.ForEach);
                    var symbol = _model.GetDeclaredSymbol(loop, _cancellationToken) as ILocalSymbol;
                    var loopVariable = (Variable)Stamp(
                        new Variable(loop.Identifier.ValueText), loop, ConversionSites.Operand, type: symbol?.Type);
                    Node? declaredType = loop.Type is IdentifierNameSyntax { Identifier.ValueText: "var" }
                        ? null : LowerType(loop.Type, symbol?.Type);
                    var body = LowerStatement(loop.Statement);
                    return Stamp(new ForEachLoop(loopVariable, collection, body, DeclaredType: declaredType), loop,
                        ConversionSites.ForEach, conversionSyntax: loop.Type);
                }
            case ForEachVariableStatementSyntax loop:
                return LowerForEachVariableStatement(loop);
            case CommonForEachStatementSyntax loop:
                return Unsupported(statement, "statement",
                    LowerExpression(loop.Expression, ConversionSites.Operand), LowerStatement(loop.Statement));
            case TryStatementSyntax @try: {
                    var tryBlock = LowerBlock(@try.Block);
                    var catches = @try.Catches.Select(clause => {
                        Node? exceptionType = clause.Declaration is { } declaration
                            ? LowerType(declaration.Type, _model.GetTypeInfo(declaration.Type, _cancellationToken).Type)
                            : null;
                        var body = LowerBlock(clause.Block);
                        Node? filter = clause.Filter?.FilterExpression is { } condition
                            ? LowerExpression(condition, ConversionSites.Operand)
                            : null;
                        return new CatchClause(exceptionType, clause.Declaration?.Identifier.ValueText, body) {
                            Filter = filter,
                        };
                    }).ToArray();
                    var finallyBlock = @try.Finally is { } @finally ? LowerBlock(@finally.Block) : null;
                    return Stamp(new TryCatchFinally(tryBlock, catches.Length > 0 ? catches : null, finallyBlock), @try, ConversionSites.Operand);
                }
            case UsingStatementSyntax @using: {
                    var resource = @using.Declaration is { } declaration
                        ? (Node)Stamp(LowerDeclaration(declaration), declaration, ConversionSites.Operand)
                        : LowerExpression(@using.Expression!, ConversionSites.Operand);
                    var body = LowerStatement(@using.Statement);
                    return Stamp(new UsingStatement(resource, body), @using, ConversionSites.Operand);
                }
            case SwitchStatementSyntax @switch:
                return LowerSwitchStatement(@switch);
            case DoStatementSyntax @do: {
                    var body = LowerStatement(@do.Statement);
                    var condition = LowerExpression(@do.Condition, ConversionSites.Operand);
                    return Stamp(new DoWhileLoop(body, condition), @do, ConversionSites.Operand);
                }
            case BreakStatementSyntax:
                return Stamp(new BreakStatement(), statement, ConversionSites.Operand);
            case ContinueStatementSyntax:
                return Stamp(new ContinueStatement(), statement, ConversionSites.Operand);
            case GotoStatementSyntax @goto:
                return Stamp(new GotoStatement(@goto.Expression?.ToString() ?? "case"), @goto, ConversionSites.Operand);
            case LabeledStatementSyntax labeled: {
                    var body = LowerStatement(labeled.Statement);
                    return Stamp(new LabelDeclaration(labeled.Identifier.ValueText, body), labeled, ConversionSites.Operand);
                }
            case YieldStatementSyntax yield: {
                    var value = yield.IsKind(SyntaxKind.YieldReturnStatement) && yield.Expression is { } expression
                        ? LowerExpression(expression, ConversionSites.Operand)
                        : null;
                    return Stamp(new YieldStatement(value), yield, ConversionSites.Return,
                        conversionSyntax: yield.Expression ?? (SyntaxNode)yield);
                }
            case CheckedStatementSyntax checkedBlock:
                return LowerBlock(checkedBlock.Block);
            case UnsafeStatementSyntax unsafeBlock:
                return LowerBlock(unsafeBlock.Block);
            case ThrowStatementSyntax @throw: {
                    Node exception = new Constant(null);
                    Node? operand = null;
                    if (@throw.Expression is { } e)
                        (exception, operand) = LowerThrowOperand(e);
                    return Stamp(new ThrowStatement(exception) {
                            IsRethrow = @throw.Expression is null,
                            Operand = operand,
                        }, @throw, ConversionSites.Operand);
                }
            case LockStatementSyntax lockStatement: {
                    var lockExpression = LowerExpression(lockStatement.Expression, ConversionSites.Operand);
                    var lockBody = LowerStatement(lockStatement.Statement);
                    if (lockBody is not Block)
                        lockBody = Stamp(new Block([lockBody]), lockStatement.Statement, ConversionSites.Operand);
                    return Stamp(new RoslynExpressionFormNode(lockStatement.Kind().ToString(), [
                        lockExpression,
                        lockBody,
                    ]), lockStatement, ConversionSites.Operand);
                }
            case EmptyStatementSyntax:
                return Stamp(new Block([]), statement, ConversionSites.Operand);
            case LocalFunctionStatementSyntax localFunction:
                return LowerLocalFunction(localFunction);
            default:
                return Unsupported(statement, "statement", LowerNestedChildren(statement));
        }
    }

    private Node LowerSwitchStatement(SwitchStatementSyntax statement) {
        var value = LowerExpression(statement.Expression, ConversionSites.Operand);
        var subjectType = _model.GetTypeInfo(statement.Expression, _cancellationToken).Type
            ?? _model.GetTypeInfo(statement.Expression, _cancellationToken).ConvertedType;
        var cases = new List<SwitchCase>();
        Node? defaultCase = null;
        foreach (var section in statement.Sections) {
            var body = section.Statements.Count == 1
                ? LowerStatement(section.Statements[0])
                : (Node)Stamp(LowerStatements(section.Statements), section, ConversionSites.Operand);
            foreach (var label in section.Labels) {
                if (label is DefaultSwitchLabelSyntax) {
                    defaultCase = body;
                    continue;
                }
                Node pattern = label switch {
                    CaseSwitchLabelSyntax constant => WrapConversion(
                        LowerExpression(constant.Value, ConversionSites.Operand), null, subjectType,
                        constant.Value, ConversionSites.Operand),
                    CasePatternSwitchLabelSyntax patternLabel => LowerPattern(patternLabel.Pattern, subjectType, ConversionSites.Operand),
                    _ => Unsupported(label, "pattern"),
                };
                Node? guard = label is CasePatternSwitchLabelSyntax { WhenClause: { } when }
                    ? LowerExpression(when.Condition, ConversionSites.Operand)
                    : null;
                cases.Add(new SwitchCase(pattern, body, guard));
            }
        }
        return Stamp(new SwitchStatement(value, cases, defaultCase), statement, ConversionSites.Operand);
    }

    private Node[] LowerNestedChildren(SyntaxNode syntax) {
        var nodes = new List<Node>();
        foreach (var child in syntax.ChildNodes()) {
            switch (child) {
                case StatementSyntax statement:
                    nodes.Add(LowerStatement(statement));
                    break;
                case ExpressionSyntax expression:
                    nodes.Add(LowerExpression(expression, ConversionSites.Operand));
                    break;
                default:
                    nodes.AddRange(LowerNestedChildren(child));
                    break;
            }
        }
        return [.. nodes];
    }

    private (Node Wrapped, Node Operand) LowerThrowOperand(ExpressionSyntax expression) {
        var value = LowerExpression(expression, ConversionSites.Operand);
        var exceptionType = _compilation.GetTypeByMetadataName("System.Exception")!;
        var destination = (Variable)Stamp(
            new Variable("__throw"), expression, ConversionSites.Operand, type: exceptionType);
        var assignment = new Assignment(destination, value);
        return (Stamp(assignment, expression, ConversionSites.Operand, conversionSyntax: expression), value);
    }

    private Block LowerDeclaration(VariableDeclarationSyntax declaration, bool isConst = false) {
        var variables = new List<Node>();
        var nodes = new List<Node>();
        foreach (var variable in declaration.Variables) {
            var symbol = _model.GetDeclaredSymbol(variable, _cancellationToken) as ILocalSymbol;
            var declaredType = declaration.Type is IdentifierNameSyntax { Identifier.ValueText: "var" }
                ? null : LowerType(declaration.Type, symbol?.Type);
            var variableNode = (Variable)Stamp(
                new Variable(variable.Identifier.ValueText) { IsConst = isConst, DeclaredType = declaredType },
                variable, ConversionSites.Operand, type: symbol?.Type);
            variables.Add(variableNode);
            if (variable.Initializer is { } initializer) {
                var value = WrapNaturalDelegate(
                    LowerExpression(initializer.Value, ConversionSites.Initializer), initializer.Value, symbol?.Type);
                nodes.Add(Stamp(
                    new Assignment(variableNode, value), initializer, ConversionSites.Initializer, type: symbol?.Type,
                    conversionSyntax: initializer.Value));
            }
        }
        return new Block(nodes, variables);
    }

    private Node LowerLocalDeclaration(LocalDeclarationStatementSyntax local) {
        var isConst = local.Modifiers.Any(SyntaxKind.ConstKeyword);
        return Stamp(LowerDeclaration(local.Declaration, isConst), local, ConversionSites.Operand);
    }

    private Node LowerExpression(ExpressionSyntax expression, string site) {
        var node = LowerExpressionCore(expression, site);
        var constant = _model.GetConstantValue(expression, _cancellationToken);
        if (constant.HasValue)
            _constantFacts.Add((node, constant.Value));
        return node;
    }

    private Node LowerExpressionCore(ExpressionSyntax expression, string site) {
        _cancellationToken.ThrowIfCancellationRequested();
        ExecutionStack.Ensure();
        switch (expression) {
            case ParenthesizedExpressionSyntax parenthesized:
                return LowerExpression(parenthesized.Expression, site);
            case LiteralExpressionSyntax literal:
                return LowerLiteral(literal, site);
            case DefaultExpressionSyntax @default: {
                    var type = _model.GetTypeInfo(@default, _cancellationToken).Type;
                    var target = LowerType(@default.Type, type);
                    return Stamp(new Default(target), @default, site, type: type);
                }
            case IdentifierNameSyntax identifier:
                return LowerIdentifier(identifier, site);
            case ThisExpressionSyntax:
                return Stamp(new ThisReference(), expression, site,
                    type: _model.GetTypeInfo(expression, _cancellationToken).Type);
            case MemberAccessExpressionSyntax access:
                return LowerMemberAccess(access, site);
            case InvocationExpressionSyntax invocation:
                return LowerInvocation(invocation, site);
            case BinaryExpressionSyntax binary:
                return LowerBinary(binary, site);
            case PrefixUnaryExpressionSyntax prefix:
                return LowerPrefix(prefix, site);
            case PostfixUnaryExpressionSyntax postfix:
                return LowerPostfix(postfix, site);
            case CastExpressionSyntax cast:
                return LowerCast(cast, site);
            case ConditionalExpressionSyntax conditional:
                return LowerConditional(conditional, site);
            case AssignmentExpressionSyntax assignment:
                return LowerAssignment(assignment, site);
            case ObjectCreationExpressionSyntax creation:
                return LowerObjectCreation(creation, site);
            case ImplicitObjectCreationExpressionSyntax implicitCreation:
                return LowerImplicitObjectCreation(implicitCreation, site);
            case ThrowExpressionSyntax @throw: {
                    var (value, operand) = LowerThrowOperand(@throw.Expression);
                    if (value is Expression wrapped)
                        return Stamp(new ThrowExpression(wrapped) { Operand = operand }, @throw, site,
                            typeDefinition: _types.Form(RoslynFormKind.Throw));
                    return Unsupported(@throw, "expression", value);
                }
            case ElementAccessExpressionSyntax access:
                return LowerElementAccess(access, site);
            case RangeExpressionSyntax range: {
                    var left = range.LeftOperand is { } l
                        ? WrapConversion(LowerExpression(l, ConversionSites.Operand), null,
                            _model.GetTypeInfo(l, _cancellationToken).ConvertedType, l, ConversionSites.Operand)
                        : Stamp(new RoslynExpressionFormNode("Omitted", []), range, ConversionSites.Operand);
                    var right = range.RightOperand is { } r
                        ? WrapConversion(LowerExpression(r, ConversionSites.Operand), null,
                            _model.GetTypeInfo(r, _cancellationToken).ConvertedType, r, ConversionSites.Operand)
                        : Stamp(new RoslynExpressionFormNode("Omitted", []), range, ConversionSites.Operand);
                    return Stamp(new RoslynExpressionFormNode(range.Kind().ToString(), [left, right]),
                        range, site, type: _model.GetTypeInfo(range, _cancellationToken).Type);
                }
            case AwaitExpressionSyntax awaitExpression:
                return Stamp(new Await(LowerExpression(awaitExpression.Expression, ConversionSites.Operand)),
                    awaitExpression, site, type: _model.GetTypeInfo(awaitExpression, _cancellationToken).Type);
            case CollectionExpressionSyntax collection:
                return LowerCollectionExpression(collection, site);
            case TypeOfExpressionSyntax typeOf: {
                    var type = LowerType(typeOf.Type, _model.GetTypeInfo(typeOf, _cancellationToken).Type);
                    return Stamp(new TypeOf(type), typeOf, site,
                        type: _model.GetTypeInfo(typeOf, _cancellationToken).Type);
                }
            case InterpolatedStringExpressionSyntax interpolated:
                return LowerInterpolatedString(interpolated, site);
            case SimpleLambdaExpressionSyntax simpleLambda:
                return LowerLambda(simpleLambda, site);
            case ParenthesizedLambdaExpressionSyntax parenthesizedLambda:
                return LowerLambda(parenthesizedLambda, site);
            case AnonymousMethodExpressionSyntax anonymousMethod:
                return LowerLambda(anonymousMethod, site);
            case SwitchExpressionSyntax switchExpression:
                return LowerSwitchExpression(switchExpression, site);
            case IsPatternExpressionSyntax isPattern:
                return LowerIsPattern(isPattern, site);
            case ConditionalAccessExpressionSyntax conditionalAccess:
                return LowerConditionalAccess(conditionalAccess, site);
            case TupleExpressionSyntax tuple:
                return LowerTuple(tuple, site);
            case StackAllocArrayCreationExpressionSyntax stackAlloc:
                return LowerStackAlloc(stackAlloc, site);
            case ImplicitStackAllocArrayCreationExpressionSyntax implicitStackAlloc:
                return LowerStackAlloc(implicitStackAlloc, site);
            case ArrayCreationExpressionSyntax arrayCreation:
                return LowerArrayCreation(arrayCreation, site);
            case ImplicitArrayCreationExpressionSyntax implicitArray:
                return LowerArrayCreation(implicitArray, site);
            case MemberBindingExpressionSyntax memberBinding:
                return LowerConditionalMember(memberBinding, site);
            case ElementBindingExpressionSyntax elementBinding:
                return LowerConditionalElement(elementBinding, site);
            case DeclarationExpressionSyntax declaration:
                return LowerDeclarationExpression(declaration, site);
            case CheckedExpressionSyntax checkedExpression:
                return LowerExpression(checkedExpression.Expression, site);
            case TypeSyntax typeSyntax:
                return LowerType(typeSyntax, _model.GetTypeInfo(typeSyntax, _cancellationToken).Type);
            case WithExpressionSyntax withExpression:
                return LowerWithExpression(withExpression, site);
            case QueryExpressionSyntax query:
                return LowerQueryExpression(query, site);
            case AnonymousObjectCreationExpressionSyntax:
                return Unsupported(expression, "expression");
            default:
                return Unsupported(expression, "expression");
        }
    }


    private Node LowerLiteral(LiteralExpressionSyntax literal, string site) {
        if (literal.IsKind(SyntaxKind.NullLiteralExpression))
            return Stamp(new Constant(null), literal, site, typeDefinition: _types.Form(RoslynFormKind.Null));
        if (literal.IsKind(SyntaxKind.DefaultLiteralExpression))
            return Stamp(new Default(), literal, site, typeDefinition: _types.Form(RoslynFormKind.Default));
        var constant = _model.GetConstantValue(literal, _cancellationToken);
        if (constant.HasValue)
            return Stamp(new Constant(constant.Value), literal, site,
                type: _model.GetTypeInfo(literal, _cancellationToken).Type);
        return Unsupported(literal, "literal");
    }

    private Node LowerPostfix(PostfixUnaryExpressionSyntax postfix, string site) {
        var operand = LowerExpression(postfix.Operand, ConversionSites.Operand);
        if (postfix.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression) {
            var type = _model.GetTypeInfo(postfix, _cancellationToken).Type;
            _writtenVariables.Add(operand);
            return Stamp(new RoslynExpressionFormNode(postfix.Kind().ToString(), [operand]), postfix, site, type: type);
        }
        if (postfix.IsKind(SyntaxKind.SuppressNullableWarningExpression)) {
            var type = _model.GetTypeInfo(postfix, _cancellationToken).Type;
            if (postfix.Operand is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression })
                return Stamp(new NullForgiving(operand), postfix, site, typeDefinition: _types.Form(RoslynFormKind.Null),
                    conversionSyntax: postfix.Operand);
            return Stamp(new NullForgiving(operand), postfix, site,
                type: type ?? _model.GetTypeInfo(postfix.Operand, _cancellationToken).Type, conversionSyntax: postfix.Operand);
        }
        return Unsupported(postfix, "expression", operand);
    }

    private Node LowerIdentifier(IdentifierNameSyntax identifier, string site) {
        var info = _model.GetSymbolInfo(identifier, _cancellationToken);
        var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
        var type = _model.GetTypeInfo(identifier, _cancellationToken).Type;
        if (_queryVariables.TryGetValue(identifier.Identifier.ValueText, out var rangeType)
            && symbol is not (ILocalSymbol or IParameterSymbol or IFieldSymbol or IPropertySymbol
                or IMethodSymbol or ITypeSymbol or INamespaceSymbol))
            return Stamp(new Variable(identifier.Identifier.ValueText), identifier, site, type: rangeType);
        switch (symbol) {
            case ILocalSymbol local when local.IsConst && local.HasConstantValue && local.ConstantValue is not null:
                return Stamp(new Constant(local.ConstantValue), identifier, site, type: type ?? local.Type);
            case ILocalSymbol local:
                return Stamp(new Variable(local.Name), identifier, site, type: type ?? local.Type);
            case IParameterSymbol parameter:
                return Stamp(new Variable(parameter.Name), identifier, site, type: parameter.Type);
            case IFieldSymbol field: {
                    var receiver = field.IsStatic
                        ? (Node)Stamp(new TypeReference(SpellType(field.ContainingType)), identifier, ConversionSites.Operand)
                        : new ThisReference();
                    return Stamp(new Member(receiver, field.Name), identifier, site, type: field.Type,
                        resolvedMember: new RoslynField(field, _types));
                }
            case IPropertySymbol property: {
                    var receiver = property.IsStatic
                        ? (Node)Stamp(new TypeReference(SpellType(property.ContainingType)), identifier, ConversionSites.Operand)
                        : new ThisReference();
                    return Stamp(new Member(receiver, property.Name), identifier, site, type: property.Type,
                        resolvedMember: new RoslynProperty(property, _types));
                }
            case IMethodSymbol method: {
                    var receiver = method.IsStatic
                        ? (Node)Stamp(new TypeReference(SpellType(method.ContainingType)), identifier, ConversionSites.Operand)
                        : new ThisReference();
                    return Stamp(new Member(receiver, method.Name), identifier, site,
                        resolvedMember: new RoslynMethod(method, _types),
                        typeDefinition: _types.Form(RoslynFormKind.MethodGroup));
                }
            case ITypeSymbol typeSymbol:
                return Stamp(TypeNodeFor(typeSymbol), identifier, site, type: typeSymbol);
            case INamespaceSymbol:
                return Stamp(new TypeReference(identifier.Identifier.ValueText), identifier, site);
            default:
                if (type is not null)
                    return Stamp(new Variable(identifier.Identifier.ValueText), identifier, site, type: type);
                return Unsupported(identifier, "identifier");
        }
    }

    private Node LowerMemberAccess(MemberAccessExpressionSyntax access, string site) {
        var receiver = LowerExpression(access.Expression, ConversionSites.Operand);
        var type = _model.GetTypeInfo(access, _cancellationToken).Type;
        var symbol = _model.GetSymbolInfo(access, _cancellationToken).Symbol;
        ITypeMember? resolved = symbol switch {
            IFieldSymbol field => new RoslynField(field, _types),
            IPropertySymbol property => new RoslynProperty(property, _types),
            _ => null,
        };
        var member = new Member(receiver, access.Name.Identifier.ValueText);
        if (symbol is IMethodSymbol method)
            return Stamp(member, access, site, resolvedMember: new RoslynMethod(method, _types),
                typeDefinition: _types.Form(RoslynFormKind.MethodGroup));
        return Stamp(member, access, site, type: type, resolvedMember: resolved);
    }

    private Node LowerInvocation(InvocationExpressionSyntax invocation, string site) {
        var symbol = _model.GetSymbolInfo(invocation, _cancellationToken).Symbol as IMethodSymbol;
        var reducedFrom = symbol?.ReducedFrom;
        var method = reducedFrom is not null && symbol is not null
            ? (symbol.IsGenericMethod ? reducedFrom.Construct([.. symbol.TypeArguments]) : reducedFrom)
            : symbol;
        var isExtension = reducedFrom is not null;
        Node target;
        var receiverArguments = new List<Node>();
        var constant = _model.GetConstantValue(invocation, _cancellationToken);
        if (symbol is null && constant.HasValue)
            return Stamp(new Constant(constant.Value), invocation, site, type: _model.GetTypeInfo(invocation, _cancellationToken).Type);
        if (method is not null && isExtension && invocation.Expression is MemberAccessExpressionSyntax extensionAccess) {
            receiverArguments.Add(LowerExpression(extensionAccess.Expression, ConversionSites.Argument));
            target = Stamp(new Member(new TypeReference(SpellType(method.ContainingType)), method.Name),
                invocation.Expression, ConversionSites.Operand, resolvedMember: new RoslynMethod(method, _types));
        }
        else if (symbol is not null) {
            Node receiver;
            if (invocation.Expression is MemberAccessExpressionSyntax access)
                receiver = LowerExpression(access.Expression, ConversionSites.Operand);
            else if (invocation.Expression is MemberBindingExpressionSyntax)
                receiver = _conditionalReceiver ?? Unsupported(invocation.Expression, "conditional-receiver");
            else if (symbol.IsStatic)
                receiver = Stamp(new TypeReference(SpellType(symbol.ContainingType)), invocation.Expression, ConversionSites.Operand);
            else if (_model.GetSymbolInfo(invocation.Expression, _cancellationToken).Symbol is IMethodSymbol)
                receiver = new ThisReference();
            else
                receiver = LowerExpression(invocation.Expression, ConversionSites.Operand);
            target = Stamp(new Member(receiver, symbol.Name), invocation.Expression, ConversionSites.Operand,
                resolvedMember: new RoslynMethod(symbol, _types));
        }
        else {
            target = Unsupported(invocation.Expression, "invocation-target");
        }
        if (!TryLowerArguments(invocation.ArgumentList.Arguments, symbol, receiverArguments, out var arguments)) {
            var operands = new List<Node> { target };
            operands.AddRange(receiverArguments);
            operands.AddRange(arguments);
            return Unsupported(invocation, "arguments", [.. operands]);
        }
        var returnType = _model.GetTypeInfo(invocation, _cancellationToken).Type ?? symbol?.ReturnType;
        var explicitTypeArguments = invocation.Expression is GenericNameSyntax genericName
            ? genericName.TypeArgumentList.Arguments
                .Select(argument => LowerType(argument, _model.GetTypeInfo(argument, _cancellationToken).Type))
                .ToArray()
            : [];
        var invoke = new Invoke(target, [.. arguments]) {
            TypeArguments = explicitTypeArguments,
        };
        ITypeMember? resolved = method is null ? null : new RoslynMethod(method, _types);
        return Stamp(invoke, invocation, site, type: returnType, resolvedMember: resolved);
    }

    private static string SpellType(INamedTypeSymbol? type) =>
        type?.ToDisplayString(CSharpSpelling.Type) ?? "";

    private ITypeSymbol? StampedTypeOf(Node node) =>
        _stampedTypes.TryGetValue(node.Id, out var type) ? type : null;

    private void RetypeNode(Node node, ITypeSymbol type) {
        _typeFacts.Add((node, _types.Define(type)!));
        _stampedTypes[node.Id] = type;
    }

    private ITypeSymbol ArrayIndexOperandType(ExpressionSyntax expression) {
        var info = _model.GetTypeInfo(expression, _cancellationToken);
        return info.ConvertedType ?? info.Type ?? _compilation.GetSpecialType(SpecialType.System_Int32);
    }

    private IReadOnlyList<ITypeSymbol> ArrayIndexOperandTypes(SeparatedSyntaxList<ArgumentSyntax> arguments) =>
        [.. arguments.Select(argument => ArrayIndexOperandType(argument.Expression))];

    private Node LowerElementAccess(ElementAccessExpressionSyntax access, string site) {
        var value = LowerExpression(access.Expression, ConversionSites.Operand);
        var symbol = _model.GetSymbolInfo(access, _cancellationToken).Symbol;
        var indexer = symbol as IPropertySymbol;
        var parameters = IndexerParameters(indexer);
        if (!TryLowerArguments(access.ArgumentList.Arguments, parameters, [], out var arguments)) {
            var operands = new List<Node> { value };
            operands.AddRange(arguments);
            return Unsupported(access, "arguments", [.. operands]);
        }
        var type = _model.GetTypeInfo(access, _cancellationToken).Type;
        // C# array element access takes any index convertible to int, uint, long or ulong; the compiler's
        // converted type states that wider operand type, so no narrowing conversion is invented.
        ITypeMember? resolved = indexer is not null
            ? new RoslynProperty(indexer, _types)
            : _model.GetTypeInfo(access.Expression, _cancellationToken).Type is IArrayTypeSymbol array
                ? new RoslynArrayIndexer(array, ArrayIndexOperandTypes(access.ArgumentList.Arguments),
                    _model.GetTypeInfo(access, _cancellationToken).Type ?? array.ElementType, _types)
                : null;
        return Stamp(new IndexAccess(value, [.. arguments]), access, site, type: type, resolvedMember: resolved);
    }

    private static IReadOnlyList<IParameterSymbol>? IndexerParameters(IPropertySymbol? indexer) =>
        indexer is null ? null : indexer.Parameters;

    private Node LowerBinary(BinaryExpressionSyntax binary, string site) {
        switch (binary.Kind()) {
            case SyntaxKind.CoalesceExpression: {
                    var left = LowerExpression(binary.Left, site);
                    var right = LowerExpression(binary.Right, site);
                    var type = _model.GetTypeInfo(binary, _cancellationToken).Type;
                    return Stamp(new Coalesce(left, right), binary, site, type: type);
                }
            case SyntaxKind.AsExpression: {
                    var left = LowerExpression(binary.Left, ConversionSites.Cast);
                    var targetSymbol = _model.GetTypeInfo(binary.Right, _cancellationToken).Type
                        ?? _model.GetSymbolInfo(binary.Right, _cancellationToken).Symbol as ITypeSymbol;
                    var targetTypeSyntax = (TypeSyntax)binary.Right;
                    var target = LowerType(targetTypeSyntax, targetSymbol);
                    return Stamp(new TypeAs(left, target), binary, ConversionSites.Cast, type: targetSymbol);
                }
            case SyntaxKind.IsExpression: {
                    var left = LowerExpression(binary.Left, ConversionSites.Operand);
                    var targetSymbol = _model.GetTypeInfo(binary.Right, _cancellationToken).Type
                        ?? _model.GetSymbolInfo(binary.Right, _cancellationToken).Symbol as ITypeSymbol;
                    var targetTypeSyntax = (TypeSyntax)binary.Right;
                    var target = LowerType(targetTypeSyntax, targetSymbol);
                    return Stamp(new TypeIs(left, target), binary, ConversionSites.Operand,
                        type: _compilation.GetSpecialType(SpecialType.System_Boolean));
                }
        }
        var chain = new Stack<BinaryExpressionSyntax>();
        ExpressionSyntax leftmost = binary;
        while (leftmost is BinaryExpressionSyntax candidate && IsSimpleBinary(candidate.Kind())) {
            chain.Push(candidate);
            leftmost = candidate.Left;
        }
        var built = LowerExpression(leftmost, ConversionSites.Operand);
        while (chain.TryPop(out var operation)) {
            var rightOperand = LowerExpression(operation.Right, ConversionSites.Operand);
            var kind = TryCreateBinary(operation.Kind(), built, rightOperand);
            if (kind is null)
                return Unsupported(operation, "binary-operator", built, rightOperand);
            var type = _model.GetTypeInfo(operation, _cancellationToken).Type;
            // An enum bitwise expression's type is the enum, even where the enum member initializer's
            // constant context makes Roslyn report the promoted integer type.
            if ((operation.Kind() is SyntaxKind.BitwiseAndExpression or SyntaxKind.BitwiseOrExpression
                or SyntaxKind.ExclusiveOrExpression)
                && StampedTypeOf(built) is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType
                && StampedTypeOf(rightOperand) is INamedTypeSymbol { TypeKind: TypeKind.Enum } rightEnum
                && SymbolEqualityComparer.Default.Equals(enumType, rightEnum))
                type = enumType;
            var nodeSite = chain.Count == 0 ? site : ConversionSites.Operand;
            built = Stamp(kind, operation, nodeSite, type: type);
        }
        return built;
    }

    private static bool IsSimpleBinary(SyntaxKind kind) => kind is
        SyntaxKind.AddExpression or SyntaxKind.SubtractExpression or SyntaxKind.MultiplyExpression
        or SyntaxKind.DivideExpression or SyntaxKind.ModuloExpression or SyntaxKind.BitwiseAndExpression
        or SyntaxKind.BitwiseOrExpression or SyntaxKind.ExclusiveOrExpression or SyntaxKind.LeftShiftExpression
        or SyntaxKind.RightShiftExpression or SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression
        or SyntaxKind.LessThanExpression or SyntaxKind.LessThanOrEqualExpression or SyntaxKind.GreaterThanExpression
        or SyntaxKind.GreaterThanOrEqualExpression or SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression;

    private static Node? TryCreateBinary(SyntaxKind kind, Node left, Node right) => kind switch {
        SyntaxKind.AddExpression => new Add(left, right),
        SyntaxKind.SubtractExpression => new Subtract(left, right),
        SyntaxKind.MultiplyExpression => new Multiply(left, right),
        SyntaxKind.DivideExpression => new Divide(left, right),
        SyntaxKind.ModuloExpression => new Modulo(left, right),
        SyntaxKind.BitwiseAndExpression => new BitwiseAnd(left, right),
        SyntaxKind.BitwiseOrExpression => new BitwiseOr(left, right),
        SyntaxKind.ExclusiveOrExpression => new BitwiseXor(left, right),
        SyntaxKind.LeftShiftExpression => new ShiftLeft(left, right),
        SyntaxKind.RightShiftExpression => new ShiftRight(left, right),
        SyntaxKind.EqualsExpression => new Equal(left, right),
        SyntaxKind.NotEqualsExpression => new NotEqual(left, right),
        SyntaxKind.LessThanExpression => new LessThan(left, right),
        SyntaxKind.LessThanOrEqualExpression => new LessThanOrEqual(left, right),
        SyntaxKind.GreaterThanExpression => new GreaterThan(left, right),
        SyntaxKind.GreaterThanOrEqualExpression => new GreaterThanOrEqual(left, right),
        SyntaxKind.LogicalAndExpression => new And(left, right),
        SyntaxKind.LogicalOrExpression => new Or(left, right),
        _ => null,
    };

    private Node LowerPrefix(PrefixUnaryExpressionSyntax prefix, string site) {
        var operand = LowerExpression(prefix.Operand, ConversionSites.Operand);
        var type = _model.GetTypeInfo(prefix, _cancellationToken).Type;
        if (prefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression)
            _writtenVariables.Add(operand);
        if (prefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression
            or SyntaxKind.PointerIndirectionExpression)
            return Stamp(new RoslynExpressionFormNode(prefix.Kind().ToString(), [operand]), prefix, site, type: type);
        if (prefix.Kind() is SyntaxKind.IndexExpression)
            return Stamp(new RoslynExpressionFormNode(prefix.Kind().ToString(), [operand]), prefix, site, type: type);
        Node? node = prefix.Kind() switch {
            SyntaxKind.UnaryMinusExpression => new UnaryMinus(operand),
            SyntaxKind.BitwiseNotExpression => new BitwiseNot(operand),
            SyntaxKind.LogicalNotExpression => new Not(operand),
            SyntaxKind.UnaryPlusExpression => operand,
            SyntaxKind.AddressOfExpression => Stamp(new RoslynExpressionFormNode("AddressOf", [operand]), prefix, site,
                typeDefinition: _types.Form(RoslynFormKind.MethodGroup)),
            _ => null,
        };
        if (node is null)
            return Unsupported(prefix, "unary-operator", operand);
        return Stamp(node, prefix, site, type: type);
    }

    private Node LowerCast(CastExpressionSyntax cast, string site) {
        var targetType = _model.GetTypeInfo(cast.Type, _cancellationToken).Type;
        var target = LowerType(cast.Type, targetType);
        var operand = LowerExpression(cast.Expression, ConversionSites.Cast);
        var isChecked = IsCheckedContext(cast);
        var node = new TypeCast(operand, target, isChecked);
        var type = _model.GetTypeInfo(cast, _cancellationToken).Type ?? targetType;
        return Stamp(node, cast, ConversionSites.Cast, type: type, conversionSyntax: cast);
    }

    /// <summary>Whether the nearest enclosing checked/unchecked construct checks this conversion. A project-wide
    /// checked context is below the syntax tree, so the tree's nearest construct wins.</summary>
    private bool IsCheckedContext(SyntaxNode node) {
        for (var current = node.Parent; current is not null; current = current.Parent) {
            if (current.IsKind(SyntaxKind.CheckedExpression) || current.IsKind(SyntaxKind.CheckedStatement))
                return true;
            if (current.IsKind(SyntaxKind.UncheckedExpression) || current.IsKind(SyntaxKind.UncheckedStatement))
                return false;
        }
        return _compilation.Options.CheckOverflow;
    }

    private Node LowerConditional(ConditionalExpressionSyntax conditional, string site) {
        var condition = LowerExpression(conditional.Condition, ConversionSites.Operand);
        var ifTrue = LowerExpression(conditional.WhenTrue, site);
        var ifFalse = LowerExpression(conditional.WhenFalse, site);
        var info = _model.GetTypeInfo(conditional, _cancellationToken);
        var type = info.Type ?? info.ConvertedType;
        var inner = Stamp(new Conditional(condition, ifTrue, ifFalse), conditional, site,
            type: info.Type ?? type);
        if (info.Type is null) {
            return Stamp(new RoslynExpressionFormNode("ConditionalExpression", [inner]), conditional, site,
                typeDefinition: _types.Form(RoslynFormKind.Conditional));
        }
        return inner;
    }

    private bool IsDiscardTarget(ExpressionSyntax target) =>
        target is IdentifierNameSyntax { Identifier.ValueText: "_" }
        && _model.GetSymbolInfo(target, _cancellationToken).Symbol is null;

    private Node LowerAssignment(AssignmentExpressionSyntax assignment, string site) {
        if (assignment.Left is TupleExpressionSyntax || assignment.Left is DeclarationExpressionSyntax)
            return LowerDeconstructionAssignment(assignment, site);
        if (assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)) {
            var destination = IsDiscardTarget(assignment.Left)
                ? Stamp(new Variable("_"), assignment.Left, ConversionSites.Operand)
                : LowerExpression(assignment.Left, ConversionSites.Operand);
            var value = LowerExpression(assignment.Right, ConversionSites.Assignment);
            var type = _model.GetTypeInfo(assignment.Left, _cancellationToken).Type;
            value = WrapNaturalDelegate(value, assignment.Right, type);
            var node = new Assignment(destination, value);
            return Stamp(node, assignment, ConversionSites.Assignment, type: type, conversionSyntax: assignment.Right);
        }
        var targetType = _model.GetTypeInfo(assignment.Left, _cancellationToken).Type;
        if (assignment.Kind() is SyntaxKind.AddAssignmentExpression or SyntaxKind.SubtractAssignmentExpression
            && targetType is INamedTypeSymbol { TypeKind: TypeKind.Delegate }) {
            var combineTarget = LowerExpression(assignment.Left, ConversionSites.Operand);
            var combineValue = LowerExpression(assignment.Right, ConversionSites.Assignment);
            var wrappedValue = WrapConversion(combineValue, null, targetType, assignment.Right, ConversionSites.Assignment);
            return Stamp(new RoslynExpressionFormNode("DelegateCombine", [combineTarget, wrappedValue]),
                assignment, ConversionSites.Assignment, type: targetType);
        }
        var destinationNode = LowerExpression(assignment.Left, ConversionSites.Operand);
        Node valueNode = LowerExpression(assignment.Right, ConversionSites.Operand);
        if (assignment.IsKind(SyntaxKind.CoalesceAssignmentExpression)) {
            var rightType = _model.GetTypeInfo(assignment.Right, _cancellationToken).Type;
            if (targetType is not null) {
                var underlying = targetType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
                    ? nullable.TypeArguments[0] : targetType;
                if (rightType is null || rightType is not INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }) {
                    var targetNode = TypeSymbolNode(underlying, assignment.Right);
                    valueNode = Stamp(new RoslynConversionFormNode("CoalesceAssignment", valueNode, null, targetNode),
                        assignment.Right, ConversionSites.Assignment, type: underlying);
                }
            }
            var assigned = new Assignment(destinationNode, valueNode);
            return Stamp(assigned, assignment, ConversionSites.Assignment, type: targetType, conversionSyntax: assignment.Right);
        }
        var binary = CompoundOperator(assignment.Kind(), destinationNode, valueNode);
        if (binary is null)
            return Unsupported(assignment, "compound-assignment", destinationNode, valueNode);
        var operatorKind = CompoundOperatorKind(assignment.Kind());
        var leftType = _model.GetTypeInfo(assignment.Left, _cancellationToken).Type;
        var rightOperandType = _model.GetTypeInfo(assignment.Right, _cancellationToken).Type;
        ITypeSymbol? resultType = null;
        if (leftType?.TypeKind is TypeKind.Dynamic)
            resultType = leftType;
        else if (rightOperandType?.TypeKind is TypeKind.Dynamic)
            resultType = rightOperandType;
        if (resultType is null && leftType is not null && rightOperandType is not null && operatorKind is { } kind) {
            var leftDef = _types.Define(leftType);
            // C#'s predefined binary operators bind an integral constant to the unsigned destination when its
            // implicit constant-expression conversion applies (uint |= 0x20, ulong *= 656), not through the
            // variable-variable promotion to long. Ask the operator table with the converted operand type.
            var rightType = ConstantConvertedOperandType(leftType, rightOperandType,
                _model.GetConstantValue(assignment.Right, _cancellationToken));
            var rightDef = _types.Define(rightType);
            if (leftDef is not null && rightDef is not null && _types.Operator(kind, leftDef, rightDef) is { } resolution
                && resolution.ResultTypeDefinition is RoslynTypeDefinition declaredResult)
                resultType = declaredResult.Symbol;
        }
        if (resultType is not null && ((leftType is not null && IsNullable(leftType)) || (rightOperandType is not null && IsNullable(rightOperandType)))
            && resultType.IsValueType && resultType is not INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T })
            resultType = _compilation.GetSpecialType(SpecialType.System_Nullable_T).Construct(resultType);
        resultType ??= targetType;
        var stampedBinary = Stamp(binary, assignment, ConversionSites.Operand, type: resultType);
        var compound = new Assignment(destinationNode, stampedBinary) { IsCompound = true };
        return Stamp(compound, assignment, ConversionSites.Assignment, type: targetType, conversionSyntax: assignment);
    }

    private static ITypeSymbol ConstantConvertedOperandType(
        ITypeSymbol leftType, ITypeSymbol rightType, Optional<object?> constant) {
        if (!constant.HasValue || constant.Value is null)
            return rightType;
        if (leftType.SpecialType is not (SpecialType.System_UInt32 or SpecialType.System_UInt64))
            return rightType;
        if (rightType.SpecialType is not (SpecialType.System_Int32 or SpecialType.System_Int64))
            return rightType;
        if (!TryNonNegativeIntegral(constant.Value, out var magnitude))
            return rightType;
        if (leftType.SpecialType == SpecialType.System_UInt32
            && (rightType.SpecialType != SpecialType.System_Int32 || magnitude > uint.MaxValue))
            return rightType;
        if (leftType.SpecialType == SpecialType.System_UInt64 && magnitude > ulong.MaxValue)
            return rightType;
        return leftType;
    }

    private static bool TryNonNegativeIntegral(object value, out ulong magnitude) {
        switch (value) {
            case int integer when integer >= 0:
                magnitude = (ulong)integer;
                return true;
            case long integer when integer >= 0:
                magnitude = (ulong)integer;
                return true;
            default:
                magnitude = 0;
                return false;
        }
    }

    private static OperatorKind? CompoundOperatorKind(SyntaxKind kind) => kind switch {
        SyntaxKind.AddAssignmentExpression => OperatorKind.Add,
        SyntaxKind.SubtractAssignmentExpression => OperatorKind.Subtract,
        SyntaxKind.MultiplyAssignmentExpression => OperatorKind.Multiply,
        SyntaxKind.DivideAssignmentExpression => OperatorKind.Divide,
        SyntaxKind.ModuloAssignmentExpression => OperatorKind.Modulo,
        SyntaxKind.AndAssignmentExpression => OperatorKind.BitwiseAnd,
        SyntaxKind.OrAssignmentExpression => OperatorKind.BitwiseOr,
        SyntaxKind.ExclusiveOrAssignmentExpression => OperatorKind.BitwiseXor,
        SyntaxKind.LeftShiftAssignmentExpression => OperatorKind.ShiftLeft,
        SyntaxKind.RightShiftAssignmentExpression => OperatorKind.ShiftRight,
        _ => null,
    };

    private static bool IsNullable(ITypeSymbol type) =>
        type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };

    private static Node? CompoundOperator(SyntaxKind kind, Node left, Node right) => kind switch {
        SyntaxKind.AddAssignmentExpression => new Add(left, right),
        SyntaxKind.SubtractAssignmentExpression => new Subtract(left, right),
        SyntaxKind.MultiplyAssignmentExpression => new Multiply(left, right),
        SyntaxKind.DivideAssignmentExpression => new Divide(left, right),
        SyntaxKind.ModuloAssignmentExpression => new Modulo(left, right),
        SyntaxKind.ExclusiveOrAssignmentExpression => new BitwiseXor(left, right),
        SyntaxKind.LeftShiftAssignmentExpression => new ShiftLeft(left, right),
        SyntaxKind.RightShiftAssignmentExpression => new ShiftRight(left, right),
        SyntaxKind.AndAssignmentExpression => new BitwiseAnd(left, right),
        SyntaxKind.OrAssignmentExpression => new BitwiseOr(left, right),
        _ => null,
    };

    private Node LowerObjectCreation(ObjectCreationExpressionSyntax creation, string site) {
        var type = _model.GetTypeInfo(creation, _cancellationToken).Type;
        var typeNode = LowerType(creation.Type, type);
        var constructor = _model.GetSymbolInfo(creation, _cancellationToken).Symbol as IMethodSymbol
            ?? (_model.GetOperation(creation, _cancellationToken) as IObjectCreationOperation)?.Constructor;
        if (!TryLowerArguments(creation.ArgumentList?.Arguments ?? [], constructor, [], out var arguments))
            return Unsupported(creation, "arguments", [.. arguments]);
        var created = new New(typeNode, [.. arguments]);
        ITypeMember? resolved = constructor is null ? null : new RoslynConstructor(constructor, _types);
        var newNode = Stamp(created, creation, site, type: type, resolvedMember: resolved);
        return creation.Initializer is { } initializer
            ? LowerObjectCreationInitializer(newNode, initializer, type, creation, site)
            : newNode;
    }

    private Node LowerImplicitObjectCreation(ImplicitObjectCreationExpressionSyntax creation, string site) {
        var type = _model.GetTypeInfo(creation, _cancellationToken).Type
            ?? _model.GetTypeInfo(creation, _cancellationToken).ConvertedType;
        var typeNode = type is null ? new TypeReference("unknown") : LowerTypeFromSymbol(type, creation, ConversionSites.Operand);
        var constructor = _model.GetSymbolInfo(creation, _cancellationToken).Symbol as IMethodSymbol
            ?? (_model.GetOperation(creation, _cancellationToken) as IObjectCreationOperation)?.Constructor;
        if (!TryLowerArguments(creation.ArgumentList.Arguments, constructor, [], out var arguments))
            return Unsupported(creation, "arguments", [.. arguments]);
        var created = new TargetTypedNew([.. arguments]);
        ITypeMember? resolved = constructor is null ? null : new RoslynConstructor(constructor, _types);
        var newNode = Stamp(created, creation, site, resolvedMember: resolved, typeDefinition: _types.Form(RoslynFormKind.TargetTypedNew));
        return creation.Initializer is { } initializer
            ? LowerObjectCreationInitializer(newNode, initializer, type, creation, site)
            : newNode;
    }

    private Node LowerTypeFromSymbol(ITypeSymbol symbol, SyntaxNode anchor, string site) {
        var node = TypeNodeFor(symbol);
        return Stamp(node, anchor, site, type: symbol);
    }

    private Node LowerType(TypeSyntax syntax, ITypeSymbol? fallback) {
        var type = _model.GetTypeInfo(syntax, _cancellationToken).Type ?? fallback;
        if (type is null && _model.GetSymbolInfo(syntax, _cancellationToken).Symbol is ITypeSymbol named)
            type = named;
        Node node = type is null ? new TypeReference(syntax.ToString()) : TypeNodeFor(type);
        return Stamp(node, syntax, ConversionSites.Operand, type: type);
    }

    private static Node TypeNodeFor(ITypeSymbol symbol) {
        if (symbol is IArrayTypeSymbol array)
            return new CollectionTypeReference(TypeNodeFor(array.ElementType), CollectionKind.Array);
        if (symbol is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            return new OptionalTypeReference(TypeNodeFor(nullable.TypeArguments[0]));
        if (symbol is INamedTypeSymbol named && named.TypeArguments.Length > 0) {
            var @namespace = named.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : null;
            return new NamedTypeReference(named.Name, @namespace, [.. named.TypeArguments.Select(TypeNodeFor)]);
        }
        return new TypeReference(symbol.ToDisplayString(CSharpSpelling.Type));
    }

    /// <summary>
    /// Lowers an argument list and places each argument at its parameter's position. A named argument whose parameter
    /// can be resolved is matched to it, and an omitted optional parameter before a named argument is represented by a
    /// typed default placeholder, so the shared pass reads the right target type for every argument. A call whose named
    /// argument cannot be matched is refused rather than lowered positionally. Ref and out arguments keep their
    /// lowered value at the parameter position; their modifier semantics are not part of conversion analysis.
    /// </summary>
    private bool TryLowerArguments(
        IReadOnlyList<ArgumentSyntax> syntaxArguments,
        IMethodSymbol? method,
        IReadOnlyList<Node> prefix,
        out List<Node> arguments) =>
        TryLowerArguments(syntaxArguments, method?.Parameters, prefix, out arguments);

    private bool TryLowerArguments(
        IReadOnlyList<ArgumentSyntax> syntaxArguments,
        IReadOnlyList<IParameterSymbol>? parameters,
        IReadOnlyList<Node> prefix,
        out List<Node> arguments) {
        var lowered = new List<Node>(syntaxArguments.Count);
        var hasNamed = false;
        foreach (var argument in syntaxArguments) {
            if (argument.NameColon is not null)
                hasNamed = true;
            var loweredArgument = LowerExpression(argument.Expression, ConversionSites.Argument);
            lowered.Add(loweredArgument);
            if (argument.RefKindKeyword.IsKind(SyntaxKind.RefKeyword)
                || argument.RefKindKeyword.IsKind(SyntaxKind.OutKeyword))
                _writtenVariables.Add(loweredArgument);
        }
        if (!hasNamed) {
            arguments = [.. prefix, .. lowered];
            return true;
        }
        if (parameters is null) {
            var named = syntaxArguments.First(static argument => argument.NameColon is not null);
            Gap(named, "argument-name");
            arguments = lowered;
            return false;
        }
        var slots = new List<Node>?[parameters.Count];
        var paramsIndex = parameters.Count > 0 && parameters[^1].IsParams ? parameters.Count - 1 : -1;
        var paramsDirect = false;
        for (var i = 0; i < syntaxArguments.Count; i++) {
            var argument = syntaxArguments[i];
            int parameterIndex;
            if (argument.NameColon is { } nameColon) {
                var name = nameColon.Name.Identifier.ValueText;
                parameterIndex = -1;
                for (var j = 0; j < parameters.Count; j++) {
                    if (string.Equals(parameters[j].Name, name, StringComparison.Ordinal)) {
                        parameterIndex = j;
                        break;
                    }
                }
                if (parameterIndex < 0) {
                    Gap(argument, "argument-name");
                    arguments = lowered;
                    return false;
                }
                if (slots[parameterIndex] is not null) {
                    Gap(argument, "argument-name");
                    arguments = lowered;
                    return false;
                }
                slots[parameterIndex] = [lowered[i]];
                if (parameterIndex == paramsIndex)
                    paramsDirect = true;
                continue;
            }
            parameterIndex = i;
            if (parameterIndex >= parameters.Count) {
                if (paramsIndex < 0) {
                    Gap(argument, "argument-name");
                    arguments = lowered;
                    return false;
                }
                parameterIndex = paramsIndex;
            }
            if (parameterIndex != paramsIndex) {
                if (slots[parameterIndex] is not null) {
                    Gap(argument, "argument-name");
                    arguments = lowered;
                    return false;
                }
                slots[parameterIndex] = [lowered[i]];
            }
            else {
                if (paramsDirect) {
                    Gap(argument, "argument-name");
                    arguments = lowered;
                    return false;
                }
                (slots[parameterIndex] ??= []).Add(lowered[i]);
            }
        }
        var last = Array.FindLastIndex(slots, static slot => slot is not null);
        var anchor = syntaxArguments.Count > 0 ? syntaxArguments[0] : null;
        var flattened = new List<Node>();
        for (var i = 0; i <= last; i++) {
            if (slots[i] is { } slot)
                flattened.AddRange(slot);
            else if (anchor is not null)
                flattened.Add(OmittedArgument(anchor, parameters[i]));
        }
        arguments = [.. prefix, .. flattened];
        return true;
    }

    private Node OmittedArgument(SyntaxNode anchor, IParameterSymbol parameter) {
        if (parameter.Type is { TypeKind: not TypeKind.Enum } type
            && parameter.HasExplicitDefaultValue && parameter.ExplicitDefaultValue is { } value
            && value is bool or char or string or sbyte or byte or short or ushort or int or uint or long or ulong
                or float or double or decimal) {
            return Stamp(new Constant(value), anchor, ConversionSites.Argument, type: type);
        }
        return Stamp(new Default(), anchor, ConversionSites.Argument, type: parameter.Type);
    }

    private Node Unsupported(SyntaxNode syntax, string role, params Node[] operands) {
        Gap(syntax, $"{syntax.Kind()}:{role}", "not-lowered");
        var node = new RoslynUnsupportedNode(syntax.Kind().ToString(), role, operands);
        return Stamp(node, syntax, ConversionSites.Operand);
    }

    private void Gap(SyntaxNode syntax, string construct, string code = "not-lowered") {
        var member = _currentMember;
        if (member is null)
            member = CSharpSpelling.MemberOf(syntax, _model);
        var span = syntax.Span;
        if (!_gapKeys.Add((member, construct, code, span.Start, span.End)))
            return;
        _gaps.Add(new RoslynGap(construct, code, _document,
            RoslynSourceSpan.Of(_document, syntax.GetLocation()), member));
    }

    private T Stamp<T>(
        T node, SyntaxNode syntax, string site, ITypeSymbol? type = null, ITypeMember? resolvedMember = null,
        SyntaxNode? conversionSyntax = null, ITypeDefinition? typeDefinition = null) where T : Node {
        var location = LocationOf(syntax);
        var stamped = node.Location is null ? node with { Location = location } : node;
        var conversionSpan = RoslynSourceSpan.Of(
            _document, ConversionSyntax(conversionSyntax ?? syntax).GetLocation());
        var member = _currentMember ?? CSharpSpelling.MemberOf(syntax, _model);
        if (typeDefinition is not null)
            _typeFacts.Add((stamped, typeDefinition));
        else if (type is not null && _types.Define(type) is { } definition)
            _typeFacts.Add((stamped, definition));
        if (type is not null)
            _stampedTypes[stamped.Id] = type;
        if (stamped is Add or Subtract or Multiply or UnaryMinus or Divide or Modulo or ShiftLeft
            && IsCheckedContext(syntax))
            _checkedArithmetic.Add(stamped);
        if (resolvedMember is not null)
            _memberFacts.Add((stamped, resolvedMember));
        var reported = new ConversionSite(site, conversionSpan, member);
        _sites[(stamped.Id, true)] = reported;
        _sites[(stamped.Id, false)] = reported;
        return stamped;
    }

    private static SyntaxNode ConversionSyntax(SyntaxNode syntax) => syntax is PostfixUnaryExpressionSyntax
        { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } postfix
            ? ConversionSyntax(postfix.Operand)
            : syntax;

    private static SourceLocation LocationOf(SyntaxNode syntax) {
        var span = syntax.GetLocation().GetLineSpan();
        return new SourceLocation(
            span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1,
            span.EndLinePosition.Line + 1, span.EndLinePosition.Character + 1);
    }
}
