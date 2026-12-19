using Poly.AbstractSyntax;
using Poly.Interpretation;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Runtime.Support;

/// <summary>
/// Shared constructors and small builders for the support scaffold's Syntax trees.
/// Every helper builds a plain AST node; there is no ambient state here.
/// </summary>
internal static class SupportSyntax {
    internal const string RuntimeNamespace = "Poly.Runtime";

    internal static Node VoidType => new TypeReference("void");
    internal static Node ObjType => TypeReference.To(typeof(object));
    internal static Node StrType => TypeReference.To(typeof(string));
    internal static Node BoolType => TypeReference.To(typeof(bool));
    internal static Node IntType => TypeReference.To(typeof(int));
    internal static Node LongType => TypeReference.To(typeof(long));
    internal static Node CharType => TypeReference.To(typeof(char));
    internal static Node ExcType => TypeReference.To(typeof(Exception));

    internal static Node Optional(Node inner) => new OptionalTypeReference(inner);

    /// <summary>A reference to a support type in the <c>Poly.Runtime</c> namespace.</summary>
    internal static NamedTypeReference N(string name, params Node[] typeArguments) =>
        new(name, RuntimeNamespace, typeArguments.Length == 0 ? null : typeArguments);

    /// <summary>A fully qualified BCL type, optionally closed over type arguments.</summary>
    internal static NamedTypeReference Clr(string fullName, params Node[] typeArguments) =>
        new(fullName, TypeArguments: typeArguments.Length == 0 ? null : typeArguments);

    internal static Node ArrayOf(Node element) =>
        new CollectionTypeReference(element, CollectionKind.Array);

    internal static Node ListOf(Node element) =>
        Clr("System.Collections.Generic.List", element);

    internal static Node IReadOnlyListOf(Node element) =>
        new NamedTypeReference("IReadOnlyList", TypeArguments: [element]);

    internal static Node SyntaxListOf(Node element) =>
        new NamedTypeReference("List", TypeArguments: [element]);

    internal static Node Null => new Constant(null);
    internal static Node True => new Constant(true);
    internal static Node False => new Constant(false);
    internal static Node Zero => new Constant(0);
    internal static Node ZeroLong => new Constant(0L);

    internal static Parameter Param(string name, Node? type = null, Node? defaultValue = null) =>
        new(name, type, defaultValue);

    internal static Member Prop(Node target, string name) => new(target, name);
    internal static Member TypeMember(Node type, string name) => new(type, name);

    internal static Invoke Call(Node target, string name, params Node[] arguments) =>
        new(new Member(target, name), arguments);

    internal static Invoke StaticCall(Type type, string name, params Node[] arguments) =>
        new(new Member(TypeReference.To(type), name), arguments);

    internal static Assignment Set(Node destination, Node value) => new(destination, value);

    internal static Return Ret(Node? value = null) => new(value);

    internal static IfStatement If(Node condition, Node thenBranch, Node? elseBranch = null) =>
        new(condition, thenBranch, elseBranch);

    internal static Block B(params Node[] nodes) => new(nodes);

    internal static Node Cond(Node condition, Node ifTrue, Node ifFalse) =>
        new Conditional(condition, ifTrue, ifFalse);
    internal static Node Eq(Node left, Node right) => new Equal(left, right);
    internal static Node Neq(Node left, Node right) => new NotEqual(left, right);
    internal static Node AndAlso(Node left, Node right) => new And(left, right);
    internal static Node OrElse(Node left, Node right) => new Or(left, right);
    internal static Node NotExpr(Node value) => new Not(value);
    internal static Node IsNull(Node value) => new Equal(value, Null);
    internal static Node IsNotNull(Node value) => new NotEqual(value, Null);

    internal static Node ThrowNew(Type exceptionType, params Node[] arguments) =>
        new ThrowStatement(new New(TypeReference.To(exceptionType), arguments));

    internal static Node ThrowNewExpr(Type exceptionType, params Node[] arguments) =>
        new ThrowExpression(new New(TypeReference.To(exceptionType), arguments));

    internal static Node StrIsNullOrEmpty(Node value) =>
        OrElse(IsNull(value), Eq(Prop(value, "Length"), new Constant(0)));

    internal static bool IsNullOrEmptyStr(Node value) =>
        value is Constant { Value: null };

    internal static Node TypeIsPattern(Node operand, Node targetType, string variableName) =>
        new TypeIs(operand, targetType) { VariableName = variableName };

    internal static Node IsType(Node operand, Node targetType) => new TypeIs(operand, targetType);

    internal static Node AsType(Node operand, Node targetType) => new TypeAs(operand, targetType);

    internal static Node Cast(Node operand, Node targetType) => new TypeCast(operand, targetType);

    internal static ConstructorDefinitionNode Ctor(
        IReadOnlyList<Parameter>? parameters,
        Node? body,
        AccessModifier access = AccessModifier.Public) =>
        new(parameters, body, AccessModifier: access);

    internal static MethodDefinitionNode Method(
        string name,
        Node returnType,
        IReadOnlyList<Parameter>? parameters = null,
        Node? body = null,
        bool isStatic = false,
        bool isOverride = false,
        AccessModifier access = AccessModifier.Public,
        IReadOnlyList<Parameter>? genericParameters = null) =>
        new(name, returnType, parameters, body, isStatic, IsOverride: isOverride,
            GenericParameters: genericParameters, AccessModifier: access);

    internal static PropertyDefinitionNode GetterProperty(
        string name,
        Node type,
        Node? getterBody = null,
        bool isStatic = false,
        AccessModifier access = AccessModifier.Public) =>
        new(name, type,
            Getter: new PropertyGetterDefinitionNode(getterBody),
            IsStatic: isStatic,
            AccessModifier: access);

    internal static PropertyDefinitionNode AutoProperty(
        string name,
        Node type,
        bool hasSetter = false,
        bool isStatic = false,
        AccessModifier access = AccessModifier.Public) =>
        new(name, type,
            Getter: new PropertyGetterDefinitionNode(),
            Setter: hasSetter ? new PropertySetterDefinitionNode() : null,
            IsStatic: isStatic,
            AccessModifier: access);

    internal static FieldDefinitionNode ConstField(string name, Node type, Node value, AccessModifier access = AccessModifier.Public) =>
        new(name, type, value, IsStatic: true, IsConst: true, AccessModifier: access);

    internal static Node SetLocal(Variable variable, Node type, Node value) =>
        Set(variable, Cast(value, type));

    internal static FieldDefinitionNode Field(
        string name,
        Node type,
        Node? defaultValue = null,
        bool isStatic = false,
        bool isReadOnly = false,
        AccessModifier access = AccessModifier.Public) =>
        new(name, type, defaultValue, isStatic, isReadOnly, AccessModifier: access);

    /// <summary><c>if (value == null) throw new ArgumentNullException(name);</c></summary>
    internal static IfStatement RequireNotNull(Node value, string parameterName) =>
        If(IsNull(value), ThrowNew(typeof(ArgumentNullException), new Constant(parameterName)));

    /// <summary>A <c>Monitor.Enter(gate)</c> + try/finally <c>Monitor.Exit(gate)</c> body.</summary>
    internal static Block Locked(Node gate, Node body) =>
        B(
            StaticCall(typeof(Monitor), "Enter", gate),
            new TryCatchFinally(body, FinallyBlock: B(StaticCall(typeof(Monitor), "Exit", gate))));
}
