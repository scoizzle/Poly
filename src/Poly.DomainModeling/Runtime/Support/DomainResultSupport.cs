using Poly.AbstractSyntax;

using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Lowering;
using Poly.Interpretation;

using static Poly.DomainModeling.Runtime.Support.SupportSyntax;

namespace Poly.DomainModeling.Runtime.Support;

/// <summary>
/// Builds the <c>Poly.Runtime</c> result/failure family as real Syntax records: sealed
/// <c>DomainFailure</c>, <c>DomainResult</c> and <c>DomainResult&lt;T&gt;</c>, with the
/// sealed default interface property <c>IDomainResult.IsSuccess</c>. The failure-kind enum
/// comes from <see cref="DomainFailureKindSupport"/>.
/// </summary>
internal static class DomainResultSupport {
    internal static IEnumerable<TypeDefinitionNode> Build() {
        yield return IDomainResult();
        yield return DomainFailure();
        yield return DomainResult();
        yield return DomainResultOfT();
    }

    private static Node ErrorIsNull => Eq(Prop(new ThisReference(), "Error"), Null);
    private static Node ErrorIsNotNull => new NotEqual(Prop(new ThisReference(), "Error"), Null);
    private static Node ThisMember(string name) => Prop(new ThisReference(), name);
    private static Node TypeMemberOf(string type, string name) => TypeMember(N(type), name);
    private static Node StaticCallOf(string type, string name, params Node[] arguments) =>
        Call(N(type), name, arguments);

    private static TypeDefinitionNode IDomainResult() {
        return new TypeDefinitionNode(
            "IDomainResult",
            RuntimeNamespace,
            Form: TypeDeclarationForm.Interface,
            Properties: [
                new PropertyDefinitionNode("IsSuccess", BoolType,
                    Getter: new PropertyGetterDefinitionNode()),
                new PropertyDefinitionNode("Error", Optional(N("DomainFailure")),
                    Getter: new PropertyGetterDefinitionNode()),
                new PropertyDefinitionNode("ErrorMessage", Optional(StrType),
                    Getter: new PropertyGetterDefinitionNode()),
            ]);
    }

    private static TypeDefinitionNode DomainFailure() {
        var kind = new Parameter("kind", N("DomainFailureKind"));
        var message = new Parameter("message", StrType);
        var elementPath = new Parameter("elementPath", Optional(StrType));
        var guard = new Parameter("guard", Optional(StrType));
        var code = new Parameter("code", StrType);
        var messageKey = new Parameter("messageKey", Optional(StrType));
        var messageTemplate = new Parameter("messageTemplate", Optional(StrType));
        var arguments = new Parameter("arguments", Optional(FailureMessageSupport.ArgumentsType));
        var ctor = new ConstructorDefinitionNode(
            [kind, message, elementPath, guard, code, messageKey, messageTemplate, arguments],
            B(
                Set(ThisMember("Kind"), kind),
                RequireNotNull(message, "message"),
                Set(ThisMember("Message"), message),
                Set(ThisMember("ElementPath"), Cond(StrIsNullOrEmpty(elementPath), Null, elementPath)),
                Set(ThisMember("Guard"), guard),
                RequireNotNull(code, "code"),
                Set(ThisMember("Code"), code),
                Set(ThisMember("MessageKey"), messageKey),
                Set(ThisMember("MessageTemplate"), messageTemplate),
                Set(ThisMember("Arguments"), arguments)),
            AccessModifier: AccessModifier.Private);

        var factories = Enum.GetValues<FailureKind>()
            .OrderBy(static kindValue => (int)kindValue)
            .Select(kindValue => Factory(kindValue.ToString(), kindValue.ToString()))
            .ToArray();

        return new TypeDefinitionNode(
            "DomainFailure",
            RuntimeNamespace,
            Constructors: [ctor],
            Properties: [
                AutoProperty("Kind", N("DomainFailureKind")),
                AutoProperty("Message", StrType),
                AutoProperty("ElementPath", Optional(StrType)),
                AutoProperty("Guard", Optional(StrType)),
                AutoProperty("Code", StrType),
                AutoProperty("MessageKey", Optional(StrType)),
                AutoProperty("MessageTemplate", Optional(StrType)),
                AutoProperty("Arguments", Optional(FailureMessageSupport.ArgumentsType)),
            ],
            Methods: [
                .. factories,
                AtMethod(),
                WithPathMethod(),
                TemplatedMethod(),
                RenderMethod(),
            ],
            Form: TypeDeclarationForm.Record,
            Semantics: TypeDefinitionSemantics.ImmutableValue,
            AccessModifier: AccessModifier.Public) { IsSealed = true };
    }

    private static MethodDefinitionNode Factory(string name, string kindName) {
        var message = new Parameter("message", StrType);
        var elementPath = new Parameter("elementPath", Optional(StrType), Null);
        var guard = new Parameter("guard", Optional(StrType), Null);
        var code = new Parameter("code", Optional(StrType), Null);
        return Method(name, N("DomainFailure"), [message, elementPath, guard, code], B(
            Ret(new New(N("DomainFailure"),
                TypeMemberOf("DomainFailureKind", kindName),
                message,
                elementPath,
                guard,
                new Coalesce(code, new Constant(kindName)),
                Cast(Null, Optional(StrType)),
                Cast(Null, Optional(StrType)),
                Cast(Null, Optional(FailureMessageSupport.ArgumentsType))))), isStatic: true);
    }

    /// <summary>
    /// <c>Templated(template, key, arguments)</c> (#1982): the failure with its authored message. The message is
    /// the default template rendered in the invariant culture (a host localizes it later from the key, template
    /// and arguments it keeps); a template that does not render keeps today's generated wording.
    /// </summary>
    private static MethodDefinitionNode TemplatedMethod() {
        var template = new Parameter("template", StrType);
        var messageKey = new Parameter("messageKey", Optional(StrType));
        var arguments = new Parameter("arguments", Optional(FailureMessageSupport.ArgumentsType));
        var rendered = Call(N("FailureMessageFormat"), "Format", template, arguments,
            TypeMember(TypeReference.To(typeof(System.Globalization.CultureInfo)), "InvariantCulture"));
        return Method("Templated", N("DomainFailure"), [template, messageKey, arguments], B(
            RequireNotNull(template, "template"),
            Ret(new New(N("DomainFailure"),
                ThisMember("Kind"),
                new Coalesce(rendered, ThisMember("Message")),
                ThisMember("ElementPath"),
                ThisMember("Guard"),
                ThisMember("Code"),
                messageKey,
                template,
                arguments))));
    }


    private static MethodDefinitionNode AtMethod() {
        var elementPath = new Parameter("elementPath", StrType);
        var path = new Variable("path") { DeclaredType = StrType };
        return Method("At", N("DomainFailure"), [elementPath], new Block([
            If(StrIsNullOrEmpty(elementPath),
                ThrowNew(typeof(ArgumentException),
                    new Constant("An element path segment is required."), new Constant("elementPath"))),
            SetLocal(path, StrType,
                Cond(StrIsNullOrEmpty(ThisMember("ElementPath")),
                    elementPath,
                    new Add(new Add(elementPath, new Constant(".")), ThisMember("ElementPath")))),
            Ret(new New(N("DomainFailure"),
                ThisMember("Kind"),
                ThisMember("Message"),
                path,
                ThisMember("Guard"),
                ThisMember("Code"),
                ThisMember("MessageKey"),
                ThisMember("MessageTemplate"),
                ThisMember("Arguments")))
        ], [path]));
    }

    private static MethodDefinitionNode WithPathMethod() {
        var elementPath = new Parameter("elementPath", StrType);
        return Method("WithPath", N("DomainFailure"), [elementPath], new Block([
            If(StrIsNullOrEmpty(elementPath),
                ThrowNew(typeof(ArgumentException),
                    new Constant("An element path segment is required."), new Constant("elementPath"))),
            Ret(new New(N("DomainFailure"),
                ThisMember("Kind"),
                ThisMember("Message"),
                elementPath,
                ThisMember("Guard"),
                ThisMember("Code"),
                ThisMember("MessageKey"),
                ThisMember("MessageTemplate"),
                ThisMember("Arguments")))
        ]));
    }

    private static MethodDefinitionNode RenderMethod() =>
        Method("Render", StrType, body: B(Ret(ThisMember("Message"))));

    private static TypeDefinitionNode DomainResult() {
        var error = new Parameter("error", Optional(N("DomainFailure")));
        var ctor = new ConstructorDefinitionNode(
            [error],
            B(Set(ThisMember("Error"), error)),
            AccessModifier: AccessModifier.Private);
        var failError = new Parameter("error", N("DomainFailure"));
        var failMessage = new Parameter("message", StrType);
        return new TypeDefinitionNode(
            "DomainResult",
            RuntimeNamespace,
            Constructors: [ctor],
            Interfaces: [N("IDomainResult")],
            Properties: [
                new PropertyDefinitionNode("IsSuccess", BoolType,
                    Getter: new PropertyGetterDefinitionNode(ErrorIsNull)),
                new PropertyDefinitionNode("Error", Optional(N("DomainFailure")),
                    Getter: new PropertyGetterDefinitionNode()),
                new PropertyDefinitionNode("ErrorMessage", Optional(StrType),
                    Getter: new PropertyGetterDefinitionNode(
                        Cond(ErrorIsNotNull, Call(ThisMember("Error"), "Render"), Null))),
            ],
            Methods: [
                Method("Success", N("DomainResult"), body: B(
                    Ret(new New(N("DomainResult"), Cast(Null, Optional(N("DomainFailure")))))),
                    isStatic: true),
                Method("Failure", N("DomainResult"), [failError], B(
                    RequireNotNull(failError, "error"),
                    Ret(new New(N("DomainResult"), failError))), isStatic: true),
                Method("Failure", N("DomainResult"), [failMessage], B(
                    RequireNotNull(failMessage, "message"),
                    Ret(new New(N("DomainResult"),
                        StaticCallOf("DomainFailure", "Constraint", failMessage)))), isStatic: true),
            ],
            Form: TypeDeclarationForm.Record,
            Semantics: TypeDefinitionSemantics.ImmutableValue,
            AccessModifier: AccessModifier.Public) { IsSealed = true };
    }

    private static TypeDefinitionNode DomainResultOfT() {
        var t = new NamedTypeReference("T");
        var self = N("DomainResult", t);
        var value = new Parameter("value", t);
        var error = new Parameter("error", Optional(N("DomainFailure")));
        var failError = new Parameter("error", N("DomainFailure"));
        var failMessage = new Parameter("message", StrType);
        var ctor = new ConstructorDefinitionNode(
            [value, error],
            B(
                Set(ThisMember("_value"), value),
                Set(ThisMember("Error"), error)),
            AccessModifier: AccessModifier.Private);

        var valueGetter = new PropertyGetterDefinitionNode(
            Cond(ThisMember("IsSuccess"),
                ThisMember("_value"),
                ThrowNewExpr(typeof(InvalidOperationException),
                    new Constant("A failed DomainResult has no Value."))));

        var outValue = new Parameter("value", t) {
            Modifier = ParameterModifier.Out,
            Attributes = [new AttributeNode("MaybeNullWhen", [new Constant(false)])],
        };
        var tryGetValue = Method("TryGetValue", BoolType, [outValue], new Block([
            If(ThisMember("IsSuccess"), B(
                Set(outValue, ThisMember("_value")),
                Ret(True))),
            Set(outValue, new NullForgiving(new Default(t))),
            Ret(False),
        ]));

        var printMembers = PrintMembersMethod();

        return new TypeDefinitionNode(
            "DomainResult",
            RuntimeNamespace,
            GenericParameters: [new Parameter("T")],
            Constructors: [ctor],
            Fields: [
                new FieldDefinitionNode("_value", t, new NullForgiving(new Default(t)),
                    IsReadOnly: true, AccessModifier: AccessModifier.Private),
            ],
            Interfaces: [N("IDomainResult")],
            Properties: [
                new PropertyDefinitionNode("IsSuccess", BoolType,
                    Getter: new PropertyGetterDefinitionNode(ErrorIsNull)),
                new PropertyDefinitionNode("Error", Optional(N("DomainFailure")),
                    Getter: new PropertyGetterDefinitionNode()),
                new PropertyDefinitionNode("ErrorMessage", Optional(StrType),
                    Getter: new PropertyGetterDefinitionNode(
                        Cond(ErrorIsNotNull, Call(ThisMember("Error"), "Render"), Null))),
                new PropertyDefinitionNode("Value", t, Getter: valueGetter),
            ],
            Methods: [
                Method("Success", self, [value], B(
                    Ret(new New(self, value, Null))),
                    isStatic: true),
                Method("Failure", self, [failError], B(
                    RequireNotNull(failError, "error"),
                    Ret(new New(self, new NullForgiving(new Default(t)), failError))),
                    isStatic: true),
                Method("Failure", self, [failMessage], B(
                    RequireNotNull(failMessage, "message"),
                    Ret(new New(self,
                        new NullForgiving(new Default(t)),
                        StaticCallOf("DomainFailure", "Constraint", failMessage)))),
                    isStatic: true),
                tryGetValue,
                printMembers,
            ],
            Form: TypeDeclarationForm.Record,
            Semantics: TypeDefinitionSemantics.ImmutableValue,
            AccessModifier: AccessModifier.Public) { IsSealed = true };
    }

    private static MethodDefinitionNode PrintMembersMethod() {
        var builder = new Parameter("builder", NamedFull("System.Text.StringBuilder"));
        Node Append(string literal, Node value) =>
            new Invoke(
                new Member(new Invoke(new Member(builder, "Append"), new Constant(literal)), "Append"),
                value);
        var method = Method("PrintMembers", BoolType, [builder], B(
            Append("IsSuccess = ", ThisMember("IsSuccess")),
            If(ThisMember("IsSuccess"),
                B(Append(", Value = ", ThisMember("Value"))),
                B(Append(", Error = ", ThisMember("Error")))),
            Ret(True)),
            isStatic: false, access: AccessModifier.Private);
        return method with {
            Attributes = [new AttributeNode(
                "System.Diagnostics.CodeAnalysis.SuppressMessage(\"Style\", \"IDE0051:Remove unused private members\", Justification = \"Invoked by the compiler-generated record ToString().\")",
                [])],
        };
    }

    private static NamedTypeReference NamedFull(string fullName, params Node[] typeArguments) =>
        new(fullName, TypeArguments: typeArguments.Length == 0 ? null : typeArguments);
}
