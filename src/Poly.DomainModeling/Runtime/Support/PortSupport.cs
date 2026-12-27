using Poly.AbstractSyntax;
using Poly.Interpretation;
using Poly.AbstractSyntax.Nodes;

using static Poly.DomainModeling.Runtime.Support.SupportSyntax;

namespace Poly.DomainModeling.Runtime.Support;

/// <summary>
/// Builds the storage port interface and the canonical key codec as Syntax trees, with
/// <c>KeyCodec.Canonical(params object?[])</c> declared as the CLR does.
/// </summary>
internal static class PortSupport {
    internal static IEnumerable<TypeDefinitionNode> Build() {
        yield return IStoragePort();
        yield return KeyCodec();
    }

    private static TypeDefinitionNode IStoragePort() => new(
        "IStoragePort",
        RuntimeNamespace,
        Form: TypeDeclarationForm.Interface,
        Methods: [
            Method("Exists", BoolType, EntityPropertyValueParameters()),
            Method("ExistsKey", BoolType, KeyParameters()),
        ]);

    private static IReadOnlyList<Parameter> EntityPropertyValueParameters() => [
        Param("entity", StrType),
        Param("property", StrType),
        Param("value", StrType),
    ];

    private static IReadOnlyList<Parameter> KeyParameters() => [
        Param("entity", StrType),
        Param("properties", TextListType()),
        Param("values", TextListType()),
    ];

    private static Node TextListType() =>
        new NamedTypeReference("IReadOnlyList", TypeArguments: [StrType]);

    private static TypeDefinitionNode KeyCodec() {
        var builder = Clr("System.Text.StringBuilder");
        return new TypeDefinitionNode(
            "KeyCodec",
            RuntimeNamespace,
            Methods: [
                CanonicalArrayMethod(),
                CanonicalTripleMethod(),
                AppendPartMethod(builder),
                TextMethod(),
            ]) { IsStatic = true };
    }

    private static MethodDefinitionNode CanonicalArrayMethod() {
        var parts = new Parameter("parts", ArrayOf(Optional(ObjType))) { Modifier = ParameterModifier.Params };
        var builder = new Variable("builder");
        var part = new Variable("part");
        return Method("Canonical", StrType, [parts], new Block([
            RequireNotNull(parts, "parts"),
            Set(builder, new New(Clr("System.Text.StringBuilder"))),
            new ForEachLoop(part, parts, B(
                Call(N("KeyCodec"), "AppendPart", builder, part))),
            Ret(Call(builder, "ToString"))
        ], [builder]), isStatic: true);
    }

    private static MethodDefinitionNode CanonicalTripleMethod() {
        var entity = new Parameter("entity", StrType);
        var property = new Parameter("property", StrType);
        var value = new Parameter("value", StrType);
        // The (object?) cast makes the triple overload inapplicable, so this binds the
        // params overload's expanded form and packs the three parts into its new array.
        return Method("Canonical", StrType, [entity, property, value], B(
            Ret(Call(N("KeyCodec"), "Canonical",
                new TypeCast(entity, Optional(ObjType)), property, value))), isStatic: true);
    }

    private static MethodDefinitionNode AppendPartMethod(Node builderType) {
        var builder = new Parameter("builder", builderType);
        var part = new Parameter("part", Optional(ObjType));
        var text = new Variable("text") { DeclaredType = StrType };
        return Method("AppendPart", VoidType, [builder, part], new Block([
            If(IsNull(part), B(
                Call(builder, "Append", new Constant('~')),
                Ret())),
            SetLocal(text, StrType, Call(N("KeyCodec"), "Text", part)),
            Call(builder, "Append",
                Call(Prop(text, "Length"), "ToString", Prop(TypeReference.To(typeof(System.Globalization.CultureInfo)), "InvariantCulture"))),
            Call(builder, "Append", new Constant(':')),
            Call(builder, "Append", text)
        ], [text]), isStatic: true, access: AccessModifier.Private);
    }

    private static MethodDefinitionNode TextMethod() {
        var part = new Parameter("part", ObjType);
        return Method("Text", StrType, [part], B(
            If(IsType(part, StrType), B(Ret(Cast(part, StrType)))),
            If(IsType(part, CharType), B(Ret(Call(Cast(part, CharType), "ToString")))),
            If(IsType(part, BoolType), B(Ret(Cond(Cast(part, BoolType), new Constant("True"), new Constant("False"))))),
            If(IsType(part, TypeReference.To(typeof(IFormattable))), B(
                Ret(new Coalesce(
                    Call(Cast(part, TypeReference.To(typeof(IFormattable))), "ToString",
                        Null,
                        Prop(TypeReference.To(typeof(System.Globalization.CultureInfo)), "InvariantCulture")),
                    Prop(StrType, "Empty"))))),
            ThrowNew(typeof(ArgumentException),
                new Add(
                    new Add(new Constant("A storage key part must be a string, IFormattable, bool or char, not "),
                        Prop(Call(part, "GetType"), "FullName")),
                    new Constant(".")),
                new Constant("part"))),
            isStatic: true, access: AccessModifier.Private);
    }

}
