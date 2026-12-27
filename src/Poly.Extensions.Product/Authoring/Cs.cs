using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation;
using Poly.Introspection;

namespace Poly.Extensions.Product;

/// <summary>
/// Typed wrapper around an AbstractSyntax expression node. A <see cref="Stmt"/> cannot be passed where an
/// <see cref="Expr"/> is expected, so statement-in-expression mistakes fail at compile time instead of in the writer.
/// </summary>
internal readonly record struct Expr(Node Node) {
    public static implicit operator Node(Expr expression) => expression.Node;

    public Expr Member(string memberName) => Cs.Member(this, memberName);
    public Expr Call(string methodName, params Expr[] arguments) => Cs.Call(this, methodName, arguments);
    public Expr Invoke(params Expr[] arguments) => new(new Invoke(Node, arguments.Select(a => a.Node).ToArray()));
    public Expr CallGeneric(string methodName, IReadOnlyList<Node> typeArguments, params Expr[] arguments) =>
        Cs.GenericCall(this, methodName, typeArguments, arguments);
    public Expr Await() => new(new Poly.AbstractSyntax.Nodes.Await(Node));
    public Expr CastTo(Node type) => Cs.Cast(this, type);
    public Stmt AsStatement() => Cs.Eval(this);
}

/// <summary>Typed wrapper around an AbstractSyntax statement node.</summary>
internal readonly record struct Stmt(Node Node) {
    public static implicit operator Node(Stmt statement) => statement.Node;
}

/// <summary>
/// A named binding handle. Declaring a parameter or local returns one, and every expression or assignment names
/// the binding through this handle instead of repeating a raw identifier string.
/// </summary>
internal readonly record struct VarRef(string Name, Node Declaration) {
    public static implicit operator Expr(VarRef variable) => new(variable.Declaration);
    public static implicit operator Node(VarRef variable) => variable.Declaration;

    public Expr Member(string memberName) => Cs.Member(this, memberName);
    public Expr Call(string methodName, params Expr[] arguments) => Cs.Call((Expr)this, methodName, arguments);
    public Expr CastTo(Node type) => Cs.Cast(this, type);
    public Stmt Assign(Expr value) => Cs.Assign(this, value);
}

/// <summary>A declared parameter plus the handle its body uses to reference it.</summary>
internal readonly record struct Param(Parameter Node, VarRef Ref) {
    public string Name => Node.Name;
    public static implicit operator Parameter(Param parameter) => parameter.Node;
    public static implicit operator VarRef(Param parameter) => parameter.Ref;
    public static implicit operator Expr(Param parameter) => new(parameter.Node);

    public Expr Member(string memberName) => Cs.Member(this, memberName);
    public Expr Call(string methodName, params Expr[] arguments) => Cs.Call(this, methodName, arguments);
}

/// <summary>Fluent method declaration builder; converts to a <see cref="MethodDefinitionNode"/> on assignment.</summary>
internal sealed class MethodBuilder(string name, Node returnType) {
    private readonly List<Param> _parameters = [];
    private Stmt? _body;
    private AccessModifier _access = AccessModifier.Public;
    private bool _isStatic;
    private bool _isAsync;
    private bool _isOverride;

    public MethodBuilder With(params Param[] parameters) {
        _parameters.AddRange(parameters);
        return this;
    }

    public MethodBuilder Body(Stmt body) {
        _body = body;
        return this;
    }

    public MethodBuilder Access(AccessModifier access) {
        _access = access;
        return this;
    }

    public MethodBuilder Private() => Access(AccessModifier.Private);
    public MethodBuilder Public() => Access(AccessModifier.Public);

    public MethodBuilder Static(bool value = true) {
        _isStatic = value;
        return this;
    }

    public MethodBuilder Async(bool value = true) {
        _isAsync = value;
        return this;
    }

    public MethodBuilder Override(bool value = true) {
        _isOverride = value;
        return this;
    }

    public MethodDefinitionNode Build() =>
        new(name, returnType,
            Parameters: _parameters.Count == 0 ? null : _parameters.Select(p => p.Node).ToList(),
            Body: _body?.Node,
            IsStatic: _isStatic,
            IsAsync: _isAsync,
            IsOverride: _isOverride,
            AccessModifier: _access);

    public static implicit operator MethodDefinitionNode(MethodBuilder builder) => builder.Build();
}

/// <summary>
/// Small authoring layer for generators: typed expressions and statements over <c>Poly.AbstractSyntax</c>.
/// It emits the same nodes as hand-assembled trees, just without raw identifier strings or untyped <c>Node</c> slots.
/// </summary>
internal static class Cs {
    // ── Types ──────────────────────────────────────────────────

    public static Node Type(string name) => new TypeReference(name);
    public static Node NamedType(string name, string? ns = null, params Node[] typeArguments) =>
        new NamedTypeReference(name, ns, typeArguments.Length == 0 ? null : typeArguments);
    public static Node ClrType(Type type) => TypeReference.To(type);
    public static Node Optional(Node innerType) => new OptionalTypeReference(innerType);
    public static Node Void => Type("void");
    public static Node String => ClrType(typeof(string));
    public static Node Bool => ClrType(typeof(bool));
    public static Node Int => ClrType(typeof(int));

    // ── Expressions ────────────────────────────────────────────

    public static Expr Null => new(new Constant(null));
    public static Expr True => BoolValue(true);
    public static Expr False => BoolValue(false);
    public static Expr This => new(new ThisReference());

    public static Expr Const(object? value) => new(new Constant(value));
    public static Expr Str(string value) => new(new Constant(value));
    public static Expr BoolValue(bool value) => new(new Constant(value));
    public static Expr IntValue(int value) => new(new Constant(value));

    public static Expr Static(Node type) => new(type);
    public static Expr TypeOf(Node type) => new(new TypeOf(type));

    public static Expr Member(Expr target, string memberName) => new(new Member(target.Node, memberName));
    public static Expr Call(Expr target, string methodName, params Expr[] arguments) =>
        new(new Invoke(new Member(target.Node, methodName), argumentNodes(arguments)));
    public static Expr GenericCall(Expr target, string methodName, IReadOnlyList<Node> typeArguments, params Expr[] arguments) =>
        new(new Invoke(new Member(target.Node, methodName), argumentNodes(arguments)) {
            TypeArguments = typeArguments,
        });

    public static Expr New(Node type, params Expr[] arguments) =>
        new(new New(type, argumentNodes(arguments)));

    public static Expr Await(Expr operand) => new(new Poly.AbstractSyntax.Nodes.Await(operand.Node));
    public static Expr Cast(Expr operand, Node targetType) => new(new TypeCast(operand.Node, targetType));
    public static Expr Not(Expr value) => new(new Poly.AbstractSyntax.Nodes.Not(value.Node));
    public static Expr Equal(Expr left, Expr right) => new(new Equal(left.Node, right.Node));
    public static Expr NotEqual(Expr left, Expr right) => new(new NotEqual(left.Node, right.Node));
    public static Expr And(Expr left, Expr right) => new(new Poly.AbstractSyntax.Nodes.And(left.Node, right.Node));
    public static Expr Or(Expr left, Expr right) => new(new Poly.AbstractSyntax.Nodes.Or(left.Node, right.Node));
    public static Expr Add(Expr left, Expr right) => new(new Poly.AbstractSyntax.Nodes.Add(left.Node, right.Node));
    public static Expr TypeIs(Expr operand, Node targetType, string? variableName = null) =>
        new(new TypeIs(operand.Node, targetType) { VariableName = variableName });
    public static Expr Lambda(Param parameter, Expr body) => Lambda([parameter], body);
    public static Expr Lambda(IReadOnlyList<Param> parameters, Expr body) =>
        new(new Lambda(parameters.Select(p => p.Node).ToList(), body.Node));

    // ── Declarations ───────────────────────────────────────────

    public static Param Param(string name, Node? type, Expr? defaultValue = null) {
        var node = new Parameter(name, type, defaultValue?.Node);
        return new Param(node, new VarRef(name, node));
    }

    public static VarRef Local(string name, Node? type = null) =>
        new(name, new Variable(name) { DeclaredType = type });

    public static FieldDefinitionNode Field(string name, Node type, Expr? initializer = null,
        bool isReadOnly = false, AccessModifier access = AccessModifier.Private) =>
        new(name, type, initializer?.Node, IsReadOnly: isReadOnly, AccessModifier: access);

    public static MethodBuilder Method(string name, Node returnType) => new(name, returnType);

    public static TypeDefinitionNode Class(string name, params MethodDefinitionNode[] methods) =>
        new(name, Methods: methods);

    // ── Statements ─────────────────────────────────────────────

    public static Stmt Block(params Stmt[] statements) => Block((IEnumerable<Stmt>)statements, []);
    public static Stmt Block(IEnumerable<Stmt> statements) => Block(statements, []);
    public static Stmt Block(IEnumerable<Stmt> statements, IEnumerable<VarRef> locals) =>
        new(new Block(statements.Select(s => s.Node), locals.Select(l => l.Declaration)));

    public static Stmt If(Expr condition, Stmt thenBranch, Stmt? elseBranch = null) =>
        new(new IfStatement(condition.Node, thenBranch.Node, elseBranch?.Node));
    public static Stmt If(Expr condition, IEnumerable<Stmt> thenBranch) =>
        If(condition, Block(thenBranch, []));
    public static Stmt If(Expr condition, IEnumerable<Stmt> thenBranch, IEnumerable<Stmt> elseBranch) =>
        If(condition, Block(thenBranch, []), Block(elseBranch, []));

    public static Stmt ForEach(VarRef loopVariable, Expr collection, Stmt body) {
        if (loopVariable.Declaration is not Variable variable)
            throw new InvalidOperationException($"'{loopVariable.Name}' is not a local loop variable.");
        return new Stmt(new ForEachLoop(variable, collection.Node, body.Node));
    }

    public static Stmt Return(Expr? value = null) => new(new Return(value?.Node));
    public static Stmt Throw(Expr exception) => new(new ThrowStatement(exception.Node));
    public static Stmt ThrowNew(Node exceptionType, params Expr[] arguments) =>
        Throw(New(exceptionType, arguments));
    public static Stmt Break() => new(new BreakStatement());
    public static Stmt Continue() => new(new ContinueStatement());

    public static Stmt Assign(VarRef target, Expr value) => Assign((Expr)target, value);
    public static Stmt Assign(Expr target, Expr value) => new(new Assignment(target.Node, value.Node));

    /// <summary>An expression used as a statement (an invocation or assignment).</summary>
    public static Stmt Eval(Expr expression) => new(expression.Node);

    private static Node[] argumentNodes(Expr[] arguments) =>
        arguments.Length == 0 ? [] : arguments.Select(a => a.Node).ToArray();
}
