using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation;

using static Poly.DomainModeling.Runtime.Support.SupportSyntax;

namespace Poly.DomainModeling.Runtime.Support;

/// <summary>
/// Builds the host-supplied <c>Poly.Runtime.Principal</c> (#1504 slice 2) as a BCL-only
/// support type: a subject id, roles and claims copied on construction so the host cannot
/// mutate a principal after handing it over. The generated type is platform-neutral; no
/// target or .NET auth names appear here.
/// </summary>
internal static class PrincipalSupport {
    internal static TypeDefinitionNode Definition() {
        var id = Param("id", StrType);
        var roles = Param("roles", Optional(IReadOnlyListOf(StrType)), Null);
        var claims = Param("claims", Optional(ReadOnlyDictionaryType()), Null);
        var ctor = new ConstructorDefinitionNode(
            [id, roles, claims],
            B(
                If(Call(TypeReference.To(typeof(string)), "IsNullOrWhiteSpace", id),
                    ThrowNew(typeof(ArgumentException), new Constant("A principal id is required."), new Constant("id"))),
                Set(Prop(new ThisReference(), "Id"), id),
                Set(Prop(new ThisReference(), "Roles"), Call(N("Principal"), "CopyRoles", roles)),
                Set(Prop(new ThisReference(), "Claims"), Call(N("Principal"), "CopyClaims", claims))));

        return new TypeDefinitionNode(
            "Principal",
            RuntimeNamespace,
            Constructors: [ctor],
            Properties: [
                AutoProperty("Id", StrType),
                AutoProperty("Roles", IReadOnlyListOf(StrType)),
                AutoProperty("Claims", ReadOnlyDictionaryType()),
            ],
            Methods: [
                CopyRoles(),
                CopyClaims(),
                HasRole(),
                Claim(),
            ]) { IsSealed = true };
    }

    private static Node ReadOnlyDictionaryType() =>
        Clr("System.Collections.Generic.IReadOnlyDictionary", StrType, StrType);

    private static MethodDefinitionNode CopyRoles() {
        var roles = Param("roles", Optional(IReadOnlyListOf(StrType)));
        var copy = new Variable("copy") { DeclaredType = ListOf(StrType) };
        var role = new Variable("role");
        return Method(
            "CopyRoles",
            IReadOnlyListOf(StrType),
            [roles],
            new Block([
                SetLocal(copy, ListOf(StrType), new New(ListOf(StrType))),
                If(IsNotNull(roles), B(
                    new ForEachLoop(role, roles, B(
                        If(IsNull(role),
                            ThrowNew(typeof(ArgumentException), new Constant("A role element must not be null."), new Constant("roles"))),
                        Call(copy, "Add", role))))),
                Ret(copy),
            ], [copy]),
            isStatic: true,
            access: AccessModifier.Private);
    }

    private static MethodDefinitionNode HasRole() {
        var role = Param("role", StrType);
        var candidate = new Variable("candidate");
        return Method(
            "HasRole",
            BoolType,
            [role],
            new Block([
                new ForEachLoop(candidate, Prop(new ThisReference(), "Roles"),
                    B(If(Eq(candidate, role), B(Ret(True))))),
                Ret(False),
            ]));
    }

    private static MethodDefinitionNode Claim() {
        var name = Param("name", StrType);
        var claim = new Variable("claim");
        return Method(
            "Claim",
            Optional(StrType),
            [name],
            new Block([
                new ForEachLoop(claim, Prop(new ThisReference(), "Claims"),
                    B(If(Eq(Prop(claim, "Key"), name), B(Ret(Prop(claim, "Value")))))),
                Ret(Null),
            ]));
    }

    private static MethodDefinitionNode CopyClaims() {
        var claims = Param("claims", Optional(ReadOnlyDictionaryType()));
        var dictionaryType = Clr("System.Collections.Generic.Dictionary", StrType, StrType);
        var copy = new Variable("copy") { DeclaredType = dictionaryType };
        var claim = new Variable("claim");
        return Method(
            "CopyClaims",
            ReadOnlyDictionaryType(),
            [claims],
            new Block([
                SetLocal(copy, dictionaryType, new New(dictionaryType)),
                If(IsNotNull(claims), B(
                    new ForEachLoop(claim, claims, B(
                        If(IsNull(Prop(claim, "Value")),
                            ThrowNew(typeof(ArgumentException), new Constant("A claim value must not be null."), new Constant("claims"))),
                        Call(copy, "Add", Prop(claim, "Key"), Prop(claim, "Value")))))),
                Ret(copy),
            ], [copy]),
            isStatic: true,
            access: AccessModifier.Private);
    }
}
