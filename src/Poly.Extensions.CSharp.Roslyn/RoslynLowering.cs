using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Ingestion;
using Poly.Introspection;

namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>A construct the internal C# lowering did not map to a Poly node. Kept outside the public coverage ledger so
/// the front end's published facts and coverage stay as they were while the gap is stated for reviewers and tests.</summary>
internal sealed record RoslynGap(string Construct, string Code, string? Document, SourceSpan? Span, string? Member);


/// <summary>A C# construct with no existing Poly.AbstractSyntax node form. It is only a ledger marker in the internal
/// tree; the shared conversion pass does not treat it as executable meaning.</summary>
internal sealed record RoslynUnsupportedNode(
    string Construct, string Role, IReadOnlyList<Node> Operands) : ExtensionNode {
    public override IEnumerable<Node> Children => Operands;
    public override string ToString() => $"<unsupported {Role}: {Construct}>";
}

internal sealed class RoslynLoweredDocument {
    public required string Document { get; init; }
    public required CompilationUnitNode Root { get; init; }
    public required IReadOnlyList<(Node Node, ITypeDefinition Type)> Types { get; init; }
    public required IReadOnlyList<(Node Node, ITypeMember Member)> Members { get; init; }
    public required IReadOnlyDictionary<(NodeId Node, bool IsImplicit), ConversionSite> Sites { get; init; }
    public required IReadOnlyList<RoslynGap> Gaps { get; init; }
}

/// <summary>
/// Lowers one Roslyn syntax/semantic document into Poly's existing <see cref="Node"/> tree. The tree is internal and
/// analysis-only: it carries source locations, resolved Roslyn types and members, and explicit gaps for constructs that
/// have no Poly node form yet.
/// </summary>
internal sealed class RoslynLowering {
    private readonly string _document;
    private readonly SyntaxTree _tree;
    private readonly SemanticModel _model;
    private readonly CSharpCompilation _compilation;
    private readonly RoslynTypeSystem _types;
    private readonly CancellationToken _cancellationToken;
    private readonly List<(Node Node, ITypeDefinition Type)> _typeFacts = [];
    private readonly List<(Node Node, ITypeMember Member)> _memberFacts = [];
    private readonly Dictionary<(NodeId Node, bool IsImplicit), ConversionSite> _sites = [];
    private readonly List<RoslynGap> _gaps = [];
    private readonly HashSet<(string? Member, string Construct, string Code)> _gapKeys = [];
    private string? _currentMember;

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
        if (root.AttributeLists.Count > 0)
            Gap(root.AttributeLists[0], "AttributeList");
        var usings = new List<string>();
        foreach (var directive in root.Usings)
            usings.Add(directive.Name?.ToString() ?? directive.ToString());
        var types = new List<TypeDefinitionNode>();
        var statements = new List<Node>();
        var firstNamespace = default(string);
        foreach (var member in root.Members)
            LowerTopLevel(member, null, types, statements, ref firstNamespace);
        var unit = new CompilationUnitNode(usings, firstNamespace, types, statements.Count > 0 ? statements : null);
        var located = Stamp(unit, root, ConversionSites.Operand);
        return new RoslynLoweredDocument {
            Document = _document,
            Root = (CompilationUnitNode)located,
            Types = _typeFacts,
            Members = _memberFacts,
            Sites = _sites,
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
                    if (LowerTypeDeclaration(declaration, @namespace) is { } lowered)
                        types.Add(lowered);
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
            case BaseTypeDeclarationSyntax other:
                Gap(other, "type-declaration");
                return;
            default:
                Gap(member, "top-level-member");
                return;
        }
    }

    private TypeDefinitionNode? LowerTypeDeclaration(TypeDeclarationSyntax declaration, string? @namespace) {
        var symbol = _model.GetDeclaredSymbol(declaration, _cancellationToken) as INamedTypeSymbol;
        if (symbol is null) {
            Gap(declaration, "unbound-type");
            return null;
        }
        if (declaration.AttributeLists.Count > 0)
            Gap(declaration.AttributeLists[0], "AttributeList");
        if (declaration.TypeParameterList is not null)
            Gap(declaration.TypeParameterList, "TypeParameterList");
        if (declaration is RecordDeclarationSyntax { ParameterList: { } primaryParameters })
            Gap(primaryParameters, "PrimaryConstructorParameters");
        var fields = new List<FieldDefinitionNode>();
        var methods = new List<MethodDefinitionNode>();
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
                case ConstructorDeclarationSyntax:
                    // Lowered into the type's constructor collection below.
                    break;
                default:
                    Gap(member, member.Kind().ToString());
                    break;
            }
        }
        // Constructors are collected separately so the type node carries them in its own slot.
        var constructors = new List<ConstructorDefinitionNode>();
        foreach (var member in declaration.Members.OfType<ConstructorDeclarationSyntax>()) {
            if (LowerConstructor(member) is { } constructor)
                constructors.Add(constructor);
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
        var modifiers = declaration.Modifiers;
        var access = RoslynMethod.AccessModifierOf(symbol);
        var node = new TypeDefinitionNode(
            declaration.Identifier.ValueText,
            @namespace ?? (symbol.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : null),
            constructors.Count > 0 ? constructors : null,
            Methods: methods.Count > 0 ? methods : null,
            Fields: fields.Count > 0 ? fields : null,
            BaseType: baseType,
            Interfaces: interfaces.Length > 0 ? interfaces : null,
            PrimaryConstructorParameters: null,
            Form: form,
            AccessModifier: access) {
            IsStatic = modifiers.Any(SyntaxKind.StaticKeyword),
            IsSealed = modifiers.Any(SyntaxKind.SealedKeyword),
        };
        return (TypeDefinitionNode)Stamp(node, declaration, ConversionSites.Operand, type: symbol);
    }

    private IEnumerable<FieldDefinitionNode> LowerFields(FieldDeclarationSyntax declaration) {
        if (declaration.AttributeLists.Count > 0)
            Gap(declaration.AttributeLists[0], "AttributeList");
        var modifiers = declaration.Modifiers;
        var isConst = modifiers.Any(SyntaxKind.ConstKeyword);
        var isStatic = modifiers.Any(SyntaxKind.StaticKeyword);
        var isReadOnly = modifiers.Any(SyntaxKind.ReadOnlyKeyword);
        var isVolatile = modifiers.Any(SyntaxKind.VolatileKeyword);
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

    private MethodDefinitionNode? LowerMethod(MethodDeclarationSyntax declaration) {
        var symbol = _model.GetDeclaredSymbol(declaration, _cancellationToken) as IMethodSymbol;
        if (symbol is null) {
            Gap(declaration, "unbound-method");
            return null;
        }
        var previous = _currentMember;
        _currentMember = CSharpSpelling.MemberOf(declaration, _model);
        try {
            if (declaration.AttributeLists.Count > 0)
                Gap(declaration.AttributeLists[0], "AttributeList");
            if (declaration.TypeParameterList is not null)
                Gap(declaration.TypeParameterList, "TypeParameterList");
            if (declaration.ConstraintClauses.Count > 0)
                Gap(declaration.ConstraintClauses[0], "TypeParameterConstraints");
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
                || declaration.Modifiers.Any(SyntaxKind.ExternKeyword)) {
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
                AccessModifier: RoslynMethod.AccessModifierOf(symbol));
            return (MethodDefinitionNode)Stamp(method, declaration, ConversionSites.Operand, type: symbol.ReturnType);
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
            if (declaration.Initializer is not null) {
                Gap(declaration.Initializer, "constructor-initializer");
            }
            var parameters = declaration.ParameterList.Parameters.Select(parameter => LowerParameter(parameter)).ToArray();
            Node? body = null;
            if (declaration.Body is { } block)
                body = LowerBlock(block);
            else
                Gap(declaration, "constructor-without-body");
            var constructor = new ConstructorDefinitionNode(
                parameters, body, AccessModifier: RoslynMethod.AccessModifierOf(symbol));
            return (ConstructorDefinitionNode)Stamp(constructor, declaration, ConversionSites.Operand);
        }
        finally {
            _currentMember = previous;
        }
    }

    private Parameter LowerParameter(ParameterSyntax syntax) {
        var symbol = _model.GetDeclaredSymbol(syntax, _cancellationToken) as IParameterSymbol;
        if (syntax.AttributeLists.Count > 0)
            Gap(syntax.AttributeLists[0], "AttributeList");
        if (syntax.Modifiers.Count > 0)
            Gap(syntax, "ParameterModifier");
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
        var variables = new List<Node>();
        var nodes = new List<Node>();
        foreach (var statement in block.Statements) {
            _cancellationToken.ThrowIfCancellationRequested();
            if (statement is LocalDeclarationStatementSyntax local) {
                var isConst = local.Modifiers.Any(SyntaxKind.ConstKeyword);
                foreach (var variable in local.Declaration.Variables) {
                    var symbol = _model.GetDeclaredSymbol(variable, _cancellationToken) as ILocalSymbol;
                    var variableNode = (Variable)Stamp(
                        new Variable(variable.Identifier.ValueText) { IsConst = isConst },
                        variable, ConversionSites.Operand, type: symbol?.Type);
                    variables.Add(variableNode);
                    if (variable.Initializer is { } initializer) {
                        var value = LowerExpression(initializer.Value, ConversionSites.Initializer);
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
        var lowered = new Block(nodes, variables);
        return Stamp(lowered, block, ConversionSites.Operand);
    }

    private Node LowerStatement(StatementSyntax statement) {
        _cancellationToken.ThrowIfCancellationRequested();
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
                            var variableNode = (Variable)Stamp(
                                new Variable(variable.Identifier.ValueText),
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
            case ThrowStatementSyntax @throw: {
                    var expression = @throw.Expression is { } e ? LowerExpression(e, ConversionSites.Operand) : new Constant(null);
                    return Stamp(new ThrowStatement(expression), @throw, ConversionSites.Operand);
                }
            case EmptyStatementSyntax:
                return Stamp(new Block([]), statement, ConversionSites.Operand);
            default:
                return Unsupported(statement, "statement");
        }
    }

    private Node LowerLocalDeclaration(LocalDeclarationStatementSyntax local) {
        var nodes = new List<Node>();
        var variables = new List<Node>();
        var isConst = local.Modifiers.Any(SyntaxKind.ConstKeyword);
        foreach (var variable in local.Declaration.Variables) {
            var symbol = _model.GetDeclaredSymbol(variable, _cancellationToken) as ILocalSymbol;
            var variableNode = (Variable)Stamp(
                new Variable(variable.Identifier.ValueText) { IsConst = isConst },
                variable, ConversionSites.Operand, type: symbol?.Type);
            variables.Add(variableNode);
            if (variable.Initializer is { } initializer) {
                var value = LowerExpression(initializer.Value, ConversionSites.Initializer);
                nodes.Add(Stamp(
                    new Assignment(variableNode, value), initializer, ConversionSites.Initializer, type: symbol?.Type,
                    conversionSyntax: initializer.Value));
            }
        }
        return Stamp(new Block(nodes, variables), local, ConversionSites.Operand);
    }

    private Node LowerExpression(ExpressionSyntax expression, string site) {
        _cancellationToken.ThrowIfCancellationRequested();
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
                return Unsupported(postfix, "expression");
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
                    var value = LowerExpression(@throw.Expression, ConversionSites.Operand);
                    if (value is Expression operand)
                        return Stamp(new ThrowExpression(operand), @throw, site);
                    return Unsupported(@throw, "expression", value);
                }
            case ElementAccessExpressionSyntax or ArrayCreationExpressionSyntax or ImplicitArrayCreationExpressionSyntax
                or AnonymousObjectCreationExpressionSyntax or QueryExpressionSyntax or LambdaExpressionSyntax
                or SimpleLambdaExpressionSyntax or ParenthesizedLambdaExpressionSyntax or SwitchExpressionSyntax
                or InterpolatedStringExpressionSyntax or IsPatternExpressionSyntax
                or StackAllocArrayCreationExpressionSyntax or ImplicitStackAllocArrayCreationExpressionSyntax:
                return Unsupported(expression, "expression");
            default:
                return Unsupported(expression, "expression");
        }
    }

    private Node LowerLiteral(LiteralExpressionSyntax literal, string site) {
        var constant = _model.GetConstantValue(literal, _cancellationToken);
        if (constant.HasValue)
            return Stamp(new Constant(constant.Value), literal, site,
                type: _model.GetTypeInfo(literal, _cancellationToken).Type);
        return Unsupported(literal, "literal");
    }

    private Node LowerIdentifier(IdentifierNameSyntax identifier, string site) {
        var info = _model.GetSymbolInfo(identifier, _cancellationToken);
        var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
        var type = _model.GetTypeInfo(identifier, _cancellationToken).Type;
        switch (symbol) {
            case ILocalSymbol local:
                return Stamp(new Variable(local.Name), identifier, site,
                    type: _model.GetTypeInfo(identifier, _cancellationToken).Type ?? local.Type);
            case IParameterSymbol parameter:
                return Stamp(new Parameter(parameter.Name, LowerTypeFromSymbol(parameter.Type, identifier, site)), identifier, site,
                    type: parameter.Type);
            case IFieldSymbol field:
                return Stamp(new Member(new ThisReference(), field.Name), identifier, site, type: field.Type);
            case IPropertySymbol property:
                return Stamp(new Member(new ThisReference(), property.Name), identifier, site, type: property.Type);
            default:
                if (type is not null)
                    return Stamp(new Variable(identifier.Identifier.ValueText), identifier, site, type: type);
                return Unsupported(identifier, "identifier");
        }
    }

    private Node LowerMemberAccess(MemberAccessExpressionSyntax access, string site) {
        var receiver = LowerExpression(access.Expression, ConversionSites.Operand);
        var type = _model.GetTypeInfo(access, _cancellationToken).Type;
        var member = new Member(receiver, access.Name.Identifier.ValueText);
        return Stamp(member, access, site, type: type);
    }

    private Node LowerInvocation(InvocationExpressionSyntax invocation, string site) {
        if (invocation.Expression is GenericNameSyntax
            || invocation.Expression is MemberAccessExpressionSyntax { Name: GenericNameSyntax })
            Gap(invocation, "GenericInvocation");
        var symbol = _model.GetSymbolInfo(invocation, _cancellationToken).Symbol as IMethodSymbol;
        Node target;
        if (symbol is not null) {
            var receiver = symbol.IsStatic
                ? (Node)Stamp(new TypeReference(SpellContainingType(symbol)), invocation.Expression, ConversionSites.Operand)
                : new ThisReference();
            if (invocation.Expression is MemberAccessExpressionSyntax access)
                receiver = LowerExpression(access.Expression, ConversionSites.Operand);
            target = Stamp(new Member(receiver, symbol.Name), invocation.Expression, ConversionSites.Operand);
        }
        else {
            target = Unsupported(invocation.Expression, "invocation-target");
        }
        var arguments = new List<Node>();
        foreach (var argument in invocation.ArgumentList.Arguments) {
            if (argument.NameColon is not null || argument.RefKindKeyword.IsKind(SyntaxKind.RefKeyword)
                || argument.RefKindKeyword.IsKind(SyntaxKind.OutKeyword)) {
                Gap(argument, "argument-modifier");
            }
            arguments.Add(LowerExpression(argument.Expression, ConversionSites.Argument));
        }
        var returnType = _model.GetTypeInfo(invocation, _cancellationToken).Type ?? symbol?.ReturnType;
        var invoke = new Invoke(target, [.. arguments]) {
            TypeArguments = [],
        };
        ITypeMember? resolved = symbol is null ? null : new RoslynMethod(symbol, _types);
        return Stamp(invoke, invocation, site, type: returnType, resolvedMember: resolved);
    }

    private string SpellContainingType(IMethodSymbol symbol) =>
        symbol.ContainingType.ToDisplayString(CSharpSpelling.Type);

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
                    var targetSymbol = _model.GetTypeInfo(binary.Right, _cancellationToken).Type;
                    var target = LowerType((TypeSyntax)binary.Right, targetSymbol);
                    return Stamp(new TypeAs(left, target), binary, ConversionSites.Cast, type: targetSymbol);
                }
            case SyntaxKind.IsExpression: {
                    var left = LowerExpression(binary.Left, ConversionSites.Operand);
                    var targetSymbol = _model.GetTypeInfo(binary.Right, _cancellationToken).Type;
                    var target = LowerType((TypeSyntax)binary.Right, targetSymbol);
                    return Stamp(new TypeIs(left, target), binary, ConversionSites.Operand,
                        type: _compilation.GetSpecialType(SpecialType.System_Boolean));
                }
        }
        var leftOperand = LowerExpression(binary.Left, ConversionSites.Operand);
        var rightOperand = LowerExpression(binary.Right, ConversionSites.Operand);
        var operandType = _model.GetTypeInfo(binary, _cancellationToken).Type;
        Node? node = binary.Kind() switch {
            SyntaxKind.AddExpression => new Add(leftOperand, rightOperand),
            SyntaxKind.SubtractExpression => new Subtract(leftOperand, rightOperand),
            SyntaxKind.MultiplyExpression => new Multiply(leftOperand, rightOperand),
            SyntaxKind.DivideExpression => new Divide(leftOperand, rightOperand),
            SyntaxKind.ModuloExpression => new Modulo(leftOperand, rightOperand),
            SyntaxKind.BitwiseAndExpression => new BitwiseAnd(leftOperand, rightOperand),
            SyntaxKind.BitwiseOrExpression => new BitwiseOr(leftOperand, rightOperand),
            SyntaxKind.ExclusiveOrExpression => new BitwiseXor(leftOperand, rightOperand),
            SyntaxKind.LeftShiftExpression => new ShiftLeft(leftOperand, rightOperand),
            SyntaxKind.RightShiftExpression => new ShiftRight(leftOperand, rightOperand),
            SyntaxKind.EqualsExpression => new Equal(leftOperand, rightOperand),
            SyntaxKind.NotEqualsExpression => new NotEqual(leftOperand, rightOperand),
            SyntaxKind.LessThanExpression => new LessThan(leftOperand, rightOperand),
            SyntaxKind.LessThanOrEqualExpression => new LessThanOrEqual(leftOperand, rightOperand),
            SyntaxKind.GreaterThanExpression => new GreaterThan(leftOperand, rightOperand),
            SyntaxKind.GreaterThanOrEqualExpression => new GreaterThanOrEqual(leftOperand, rightOperand),
            SyntaxKind.LogicalAndExpression => new And(leftOperand, rightOperand),
            SyntaxKind.LogicalOrExpression => new Or(leftOperand, rightOperand),
            _ => null,
        };
        if (node is null)
            return Unsupported(binary, "binary-operator", leftOperand, rightOperand);
        return Stamp(node, binary, site, type: operandType);
    }

    private Node LowerPrefix(PrefixUnaryExpressionSyntax prefix, string site) {
        var operand = LowerExpression(prefix.Operand, ConversionSites.Operand);
        var type = _model.GetTypeInfo(prefix, _cancellationToken).Type;
        Node? node = prefix.Kind() switch {
            SyntaxKind.UnaryMinusExpression => new UnaryMinus(operand),
            SyntaxKind.BitwiseNotExpression => new BitwiseNot(operand),
            SyntaxKind.LogicalNotExpression => new Not(operand),
            SyntaxKind.UnaryPlusExpression => operand,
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
        var isChecked = cast.Parent is CheckedExpressionSyntax;
        var node = new TypeCast(operand, target, isChecked);
        var type = _model.GetTypeInfo(cast, _cancellationToken).Type ?? targetType;
        return Stamp(node, cast, ConversionSites.Cast, type: type, conversionSyntax: cast);
    }

    private Node LowerConditional(ConditionalExpressionSyntax conditional, string site) {
        var condition = LowerExpression(conditional.Condition, ConversionSites.Operand);
        var ifTrue = LowerExpression(conditional.WhenTrue, site);
        var ifFalse = LowerExpression(conditional.WhenFalse, site);
        var type = _model.GetTypeInfo(conditional, _cancellationToken).Type
            ?? _model.GetTypeInfo(conditional, _cancellationToken).ConvertedType;
        return Stamp(new Conditional(condition, ifTrue, ifFalse), conditional, site, type: type);
    }

    private Node LowerAssignment(AssignmentExpressionSyntax assignment, string site) {
        if (!assignment.IsKind(SyntaxKind.SimpleAssignmentExpression))
            return Unsupported(assignment, "compound-assignment",
                LowerExpression(assignment.Left, ConversionSites.Operand),
                LowerExpression(assignment.Right, ConversionSites.Operand));
        var destination = LowerExpression(assignment.Left, ConversionSites.Operand);
        var value = LowerExpression(assignment.Right, ConversionSites.Assignment);
        var type = _model.GetTypeInfo(assignment.Left, _cancellationToken).Type;
        var node = new Assignment(destination, value);
        return Stamp(node, assignment, ConversionSites.Assignment, type: type, conversionSyntax: assignment.Right);
    }

    private Node LowerObjectCreation(ObjectCreationExpressionSyntax creation, string site) {
        if (creation.Initializer is { } initializer)
            Gap(initializer, "ObjectOrCollectionInitializer");
        var type = _model.GetTypeInfo(creation, _cancellationToken).Type;
        var typeNode = LowerType(creation.Type, type);
        var arguments = new List<Node>();
        foreach (var argument in creation.ArgumentList?.Arguments ?? []) {
            if (argument.NameColon is not null || argument.RefKindKeyword.IsKind(SyntaxKind.RefKeyword)
                || argument.RefKindKeyword.IsKind(SyntaxKind.OutKeyword)) {
                Gap(argument, "argument-modifier");
            }
            arguments.Add(LowerExpression(argument.Expression, ConversionSites.Argument));
        }
        var constructor = _model.GetSymbolInfo(creation, _cancellationToken).Symbol as IMethodSymbol;
        var created = new New(typeNode, [.. arguments]);
        ITypeMember? resolved = constructor is null ? null : new RoslynConstructor(constructor, _types);
        return Stamp(created, creation, site, type: type, resolvedMember: resolved);
    }

    private Node LowerImplicitObjectCreation(ImplicitObjectCreationExpressionSyntax creation, string site) {
        if (creation.Initializer is { } initializer)
            Gap(initializer, "ObjectOrCollectionInitializer");
        var type = _model.GetTypeInfo(creation, _cancellationToken).Type
            ?? _model.GetTypeInfo(creation, _cancellationToken).ConvertedType;
        var typeNode = type is null ? new TypeReference("unknown") : LowerTypeFromSymbol(type, creation, ConversionSites.Operand);
        var arguments = new List<Node>();
        foreach (var argument in creation.ArgumentList.Arguments) {
            if (argument.NameColon is not null || argument.RefKindKeyword.IsKind(SyntaxKind.RefKeyword)
                || argument.RefKindKeyword.IsKind(SyntaxKind.OutKeyword)) {
                Gap(argument, "argument-modifier");
            }
            arguments.Add(LowerExpression(argument.Expression, ConversionSites.Argument));
        }
        var constructor = _model.GetSymbolInfo(creation, _cancellationToken).Symbol as IMethodSymbol;
        var created = new New(typeNode, [.. arguments]);
        ITypeMember? resolved = constructor is null ? null : new RoslynConstructor(constructor, _types);
        return Stamp(created, creation, site, type: type, resolvedMember: resolved);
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

    private Node Unsupported(SyntaxNode syntax, string role, params Node[] operands) {
        Gap(syntax, $"{syntax.Kind()}:{role}", "not-lowered");
        var node = new RoslynUnsupportedNode(syntax.Kind().ToString(), role, operands);
        return Stamp(node, syntax, ConversionSites.Operand);
    }

    private void Gap(SyntaxNode syntax, string construct, string code = "not-lowered") {
        var member = _currentMember;
        if (member is null)
            member = CSharpSpelling.MemberOf(syntax, _model);
        if (!_gapKeys.Add((member, construct, code)))
            return;
        _gaps.Add(new RoslynGap(construct, code, _document,
            ConversionWalker.SpanOf(_document, syntax.GetLocation()), member));
    }

    private T Stamp<T>(
        T node, SyntaxNode syntax, string site, ITypeSymbol? type = null, ITypeMember? resolvedMember = null,
        SyntaxNode? conversionSyntax = null) where T : Node {
        var location = LocationOf(syntax);
        var stamped = node.Location is null ? node with { Location = location } : node;
        var conversionSpan = ConversionWalker.SpanOf(
            _document, (conversionSyntax ?? syntax).GetLocation());
        var member = _currentMember ?? CSharpSpelling.MemberOf(syntax, _model);
        if (type is not null && _types.Define(type) is { } definition)
            _typeFacts.Add((stamped, definition));
        if (resolvedMember is not null)
            _memberFacts.Add((stamped, resolvedMember));
        var reported = new ConversionSite(site, conversionSpan, member);
        _sites[(stamped.Id, true)] = reported;
        _sites[(stamped.Id, false)] = reported;
        return stamped;
    }

    private static SourceLocation LocationOf(SyntaxNode syntax) {
        var span = syntax.GetLocation().GetLineSpan();
        return new SourceLocation(
            span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1,
            span.EndLinePosition.Line + 1, span.EndLinePosition.Character + 1);
    }
}
