using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Introspection;

namespace Poly.Tests.Interpretation;

/// <summary>
/// The Poly.Runtime result family as Syntax: DomainFailureKind, DomainFailure, IDomainResult,
/// DomainResult and DomainResult&lt;T&gt;, matching the generated support scaffold (sealed records, private
/// constructors, static factories, get-only/computed properties, PrintMembers, and the sealed
/// default interface property). 16c owns the real RuntimeSupport; this is the proof's builder.
/// </summary>
internal static class RuntimeShapeSyntax {
    internal const string Ns = "Poly.Runtime";

    internal static Node T(string name, params Node[] args) =>
        new NamedTypeReference(name, Ns, args.Length == 0 ? null : args);
    private static Node Opt(Node inner) => new OptionalTypeReference(inner);
    private static Node Str => TypeReference.To(typeof(string));
    private static Node Bool => TypeReference.To(typeof(bool));
    private static Node Obj => TypeReference.To(typeof(object));
    private static Node ThisM(string name) => new Member(new ThisReference(), name);
    private static Node TypeM(string type, string name) => new Member(T(type), name);
    private static Node Call(Node receiver, string name, params Node[] args) =>
        new Invoke(new Member(receiver, name), args);
    private static Node StaticCall(string type, string name, params Node[] args) => Call(T(type), name, args);
    private static Parameter P(string name, Node? type = null, Node? defaultValue = null) => new(name, type, defaultValue);
    private static Block ExprBody(Node value) => new([new Return(value)]);

    private static Node ErrorIsNull => new Equal(ThisM("Error"), new Constant(null));
    private static Node ErrorRender =>
        new Conditional(
            new Not(new Equal(ThisM("Error"), new Constant(null))),
            Call(ThisM("Error"), "Render"),
            new Constant(null));

    internal static IReadOnlyList<TypeDefinitionNode> All() => [
        FailureKind(), Failure(), Interface(), Result(), ResultOfT(),
    ];

    private static TypeDefinitionNode FailureKind() {
        string[] names = ["Required", "Range", "Length", "Pattern", "Enum", "Unique", "Stage", "Policy",
            "Link", "Arithmetic", "Argument", "Cascade", "Conflict", "Constraint"];
        return new TypeDefinitionNode("DomainFailureKind", Ns, Form: TypeDeclarationForm.Enum,
            Fields: [.. names.Select(name => new FieldDefinitionNode(
                name, T("DomainFailureKind"), new Constant(name), IsStatic: true, IsConst: true))]);
    }

    private static TypeDefinitionNode Failure() {
        var kind = P("kind", T("DomainFailureKind"));
        var message = P("message", Str);
        var elementPath = P("elementPath", Opt(Str));
        var guard = P("guard", Opt(Str));
        var code = P("code", Opt(Str));
        var ctor = new ConstructorDefinitionNode(
            [kind, message, elementPath, guard, code],
            new Block([
                new Assignment(ThisM("Kind"), kind),
                new Assignment(ThisM("Message"), message),
                new Assignment(ThisM("ElementPath"), new Conditional(new Equal(elementPath, new Constant(null)), new Constant(null), elementPath)),
                new Assignment(ThisM("Guard"), guard),
                new Assignment(ThisM("Code"), new Conditional(new Equal(code, new Constant(null)), new Invoke(new Member(kind, "ToString")), code)),
            ]),
            AccessModifier: AccessModifier.Private);

        var factories = new List<MethodDefinitionNode>();
        foreach (var (name, kindName) in new[] {
            ("Required", "Required"), ("Range", "Range"), ("Length", "Length"), ("Pattern", "Pattern"),
            ("Enum", "Enum"), ("Unique", "Unique"), ("Stage", "Stage"), ("Policy", "Policy"),
            ("Link", "Link"), ("Arithmetic", "Arithmetic"), ("Argument", "Argument"),
            ("Cascade", "Cascade"), ("Conflict", "Conflict"), ("Constraint", "Constraint"),
        }) {
            var factoryParams = new[] {
                P("message", Str),
                P("elementPath", Opt(Str), new Constant(null)),
                P("guard", Opt(Str), new Constant(null)),
                P("code", Opt(Str), new Constant(null)),
            };
            factories.Add(new MethodDefinitionNode(name, T("DomainFailure"),
                factoryParams,
                ExprBody(new New(T("DomainFailure"), TypeM("DomainFailureKind", kindName),
                    factoryParams[0], factoryParams[1], factoryParams[2], factoryParams[3])),
                IsStatic: true));
        }

        var atParam = P("elementPath", Str);
        var at = new MethodDefinitionNode("At", T("DomainFailure"), [atParam],
            ExprBody(new New(T("DomainFailure"), ThisM("Kind"), ThisM("Message"), atParam, ThisM("Guard"), ThisM("Code"))));
        var render = new MethodDefinitionNode("Render", Str, [], new Block([new Return(ThisM("Message"))]));

        return new TypeDefinitionNode(
            "DomainFailure", Ns,
            Form: TypeDeclarationForm.Record,
            Semantics: TypeDefinitionSemantics.ImmutableValue,
            AccessModifier: AccessModifier.Public)
        {
            IsSealed = true,
            Properties = [
                new PropertyDefinitionNode("Kind", T("DomainFailureKind"), Getter: new PropertyGetterDefinitionNode()),
                new PropertyDefinitionNode("Message", Str, Getter: new PropertyGetterDefinitionNode()),
                new PropertyDefinitionNode("ElementPath", Opt(Str), Getter: new PropertyGetterDefinitionNode()),
                new PropertyDefinitionNode("Guard", Opt(Str), Getter: new PropertyGetterDefinitionNode()),
                new PropertyDefinitionNode("Code", Str, Getter: new PropertyGetterDefinitionNode()),
            ],
            Constructors = [ctor],
            Methods = [.. factories, at, render],
        };
    }

    private static TypeDefinitionNode Interface() => new(
        "IDomainResult", Ns,
        Form: TypeDeclarationForm.Interface,
        Properties: [
            new PropertyDefinitionNode("IsSuccess", Bool,
                Getter: new PropertyGetterDefinitionNode(ErrorIsNull)) { IsSealed = true },
            new PropertyDefinitionNode("Error", Opt(T("DomainFailure")), Getter: new PropertyGetterDefinitionNode()),
            new PropertyDefinitionNode("ErrorMessage", Opt(Str), Getter: new PropertyGetterDefinitionNode()),
        ]);

    private static TypeDefinitionNode Result() {
        var error = P("error", Opt(T("DomainFailure")));
        var ctor = new ConstructorDefinitionNode(
            [error],
            new Block([new Assignment(ThisM("Error"), error)]),
            AccessModifier: AccessModifier.Private);
        var success = new MethodDefinitionNode("Success", T("DomainResult"), [],
            ExprBody(new New(T("DomainResult"), new TypeCast(new Constant(null), Opt(T("DomainFailure"))))), IsStatic: true);
        var fail1Param = P("error", T("DomainFailure"));
        var fail1 = new MethodDefinitionNode("Failure", T("DomainResult"), [fail1Param],
            ExprBody(new New(T("DomainResult"), fail1Param)), IsStatic: true);
        var fail2Param = P("message", Str);
        var fail2 = new MethodDefinitionNode("Failure", T("DomainResult"), [fail2Param],
            ExprBody(new New(T("DomainResult"), StaticCall("DomainFailure", "Constraint", fail2Param))), IsStatic: true);
        return new TypeDefinitionNode(
            "DomainResult", Ns,
            Form: TypeDeclarationForm.Record,
            Semantics: TypeDefinitionSemantics.ImmutableValue,
            AccessModifier: AccessModifier.Public)
        {
            IsSealed = true,
            Interfaces = [T("IDomainResult")],
            Properties = [
                new PropertyDefinitionNode("IsSuccess", Bool,
                    Getter: new PropertyGetterDefinitionNode(ErrorIsNull)),
                new PropertyDefinitionNode("Error", Opt(T("DomainFailure")), Getter: new PropertyGetterDefinitionNode()),
                new PropertyDefinitionNode("ErrorMessage", Opt(Str), Getter: new PropertyGetterDefinitionNode(ErrorRender)),
            ],
            Constructors = [ctor],
            Methods = [success, fail1, fail2],
        };
    }

    private static TypeDefinitionNode ResultOfT() {
        var t = new NamedTypeReference("T");
        var closedSelf = T("DomainResult", t);
        var value = P("value", t);
        var error = P("error", Opt(T("DomainFailure")));
        var selfType = new NamedTypeReference("DomainResult", Ns, TypeArguments: [t]);
        var ctor = new ConstructorDefinitionNode(
            [value, error],
            new Block([
                new Assignment(ThisM("_value"), value),
                new Assignment(ThisM("Error"), error),
            ]),
            AccessModifier: AccessModifier.Private);

        var success = new MethodDefinitionNode("Success", selfType, [value],
            ExprBody(new New(selfType, value, new Constant(null))), IsStatic: true);
        var fail1Param = P("error", T("DomainFailure"));
        var fail1 = new MethodDefinitionNode("Failure", selfType, [fail1Param],
            ExprBody(new New(selfType, new NullForgiving(new Default(t)), fail1Param)), IsStatic: true);
        var fail2Param = P("message", Str);
        var fail2 = new MethodDefinitionNode("Failure", selfType, [fail2Param],
            ExprBody(new New(selfType, new NullForgiving(new Default(t)), StaticCall("DomainFailure", "Constraint", fail2Param))), IsStatic: true);

        var valueGetter = new PropertyGetterDefinitionNode(
            new Conditional(
                ThisM("IsSuccess"),
                ThisM("_value"),
                new ThrowExpression(new New(new NamedTypeReference("InvalidOperationException", "System"),
                    new Constant("A failed DomainResult has no Value.")))));
        var tryValue = P("value", t) with { Modifier = ParameterModifier.Out };
        var tryGet = new MethodDefinitionNode("TryGetValue", Bool, [tryValue],
            new Block([
                new IfStatement(ThisM("IsSuccess"),
                    new Block([
                        new Assignment(tryValue, ThisM("_value")),
                        new Return(new Constant(true)),
                    ])),
                new Assignment(tryValue, new NullForgiving(new Default(t))),
                new Return(new Constant(false)),
            ]));

        var sb = P("builder", new NamedTypeReference("StringBuilder", "System.Text"));
        static Node AppendChain(Parameter builder, string literal, Node value) =>
            new Invoke(
                new Member(new Invoke(new Member(builder, "Append"), new Constant(literal)), "Append"),
                value);
        var printMembers = new MethodDefinitionNode("PrintMembers", Bool, [sb],
            new Block([
                AppendChain(sb, "IsSuccess = ", ThisM("IsSuccess")),
                new IfStatement(ThisM("IsSuccess"),
                    new Block([
                        AppendChain(sb, ", Value = ",
                            new TypeCast(ThisM("Value"), new OptionalTypeReference(Obj))),
                    ]),
                    new Block([
                        AppendChain(sb, ", Error = ", ThisM("Error")),
                    ])),
                new Return(new Constant(true)),
            ]),
            AccessModifier: AccessModifier.Private);

        return new TypeDefinitionNode(
            "DomainResult", Ns,
            Form: TypeDeclarationForm.Record,
            Semantics: TypeDefinitionSemantics.ImmutableValue,
            AccessModifier: AccessModifier.Public,
            GenericParameters: [new Parameter("T")])
        {
            IsSealed = true,
            Interfaces = [T("IDomainResult")],
            Fields = [
                new FieldDefinitionNode("_value", t, new NullForgiving(new Default(t)),
                    IsReadOnly: true, AccessModifier: AccessModifier.Private),
            ],
            Properties = [
                new PropertyDefinitionNode("IsSuccess", Bool,
                    Getter: new PropertyGetterDefinitionNode(ErrorIsNull)),
                new PropertyDefinitionNode("Error", Opt(T("DomainFailure")), Getter: new PropertyGetterDefinitionNode()),
                new PropertyDefinitionNode("ErrorMessage", Opt(Str), Getter: new PropertyGetterDefinitionNode(ErrorRender)),
                new PropertyDefinitionNode("Value", t, Getter: valueGetter),
            ],
            Constructors = [ctor],
            Methods = [success, fail1, fail2, tryGet, printMembers],
        };
    }
}
