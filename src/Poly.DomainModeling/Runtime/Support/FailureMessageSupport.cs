using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation;

using static Poly.DomainModeling.Runtime.Support.SupportSyntax;

namespace Poly.DomainModeling.Runtime.Support;

/// <summary>
/// Builds the <c>Poly.Runtime</c> failure-message family (#1982) as Syntax, so the VM runs, and every
/// generated app and typed client prints, the one formatter:
/// <list type="bullet">
/// <item><c>FailureMessageArgument(Name, Value)</c>: one captured placeholder value.</item>
/// <item><c>FailureMessageFormat.Format(template, arguments, provider)</c>: substitutes <c>{path}</c> and
/// <c>{path:format}</c> placeholders (<c>{{</c>/<c>}}</c> escape a brace) and returns null for a malformed
/// template, a placeholder with no captured value or an unknown format, so a caller falls through to its
/// next message source.</item>
/// <item><c>IFailureMessageSource</c>: the optional async host provider of templates.</item>
/// </list>
/// The format set is closed and target-free in the model (<c>number</c>, <c>number(n)</c>, <c>date</c>,
/// <c>datetime</c>); the .NET format strings exist only here, in the .NET lowering.
/// </summary>
internal static class FailureMessageSupport {
    internal static IEnumerable<TypeDefinitionNode> Build() {
        yield return Argument();
        yield return Format();
        yield return Source();
    }

    private static Node ArgumentType => N("FailureMessageArgument");

    internal static Node ArgumentsType => ArrayOf(ArgumentType);

    private static Node ProviderType => TypeReference.To(typeof(IFormatProvider));

    private static TypeDefinitionNode Argument() {
        var name = new Parameter("name", StrType);
        var value = new Parameter("value", Optional(ObjType));
        return new TypeDefinitionNode(
            "FailureMessageArgument",
            RuntimeNamespace,
            Constructors: [new ConstructorDefinitionNode([name, value], B(
                RequireNotNull(name, "name"),
                Set(Prop(new ThisReference(), "Name"), name),
                Set(Prop(new ThisReference(), "Value"), value)))],
            Properties: [
                AutoProperty("Name", StrType),
                AutoProperty("Value", Optional(ObjType)),
            ],
            Form: TypeDeclarationForm.Record,
            Semantics: TypeDefinitionSemantics.ImmutableValue,
            AccessModifier: AccessModifier.Public) { IsSealed = true };
    }

    private static TypeDefinitionNode Source() {
        var valueTask = new NamedTypeReference("System.Threading.Tasks.ValueTask", TypeArguments: [Optional(StrType)]);
        return new TypeDefinitionNode(
            "IFailureMessageSource",
            RuntimeNamespace,
            Form: TypeDeclarationForm.Interface,
            Methods: [
                Method("TryGetTemplateAsync", valueTask, [
                    Param("key", StrType),
                    Param("culture", StrType),
                    Param("cancellationToken", TypeReference.To(typeof(CancellationToken))),
                ]),
            ]);
    }

    private static TypeDefinitionNode Format() =>
        new("FailureMessageFormat", RuntimeNamespace, Methods: [FormatMethod(), FormatValueMethod()]) { IsStatic = true };

    private static Node Int(int value) => new Constant(value);

    private static Node Str(string value) => new Constant(value);

    private static Node Plus(Node left, Node right) => new Add(left, right);

    private static Node Minus(Node left, Node right) => new Subtract(left, right);

    private static Node StringType => TypeReference.To(typeof(string));

    // string.CompareOrdinal(text, index, pair, 0, 2) == 0: the two characters at index are the pair.
    private static Node PairAt(Node text, Node index, string pair) =>
        Eq(Call(StringType, "CompareOrdinal", text, index, Str(pair), Int(0), Int(2)), Int(0));

    /// <summary>
    /// Scans from brace to brace with <c>IndexOf</c>, appending the literal run before each brace, so the body
    /// reads no single characters.
    /// </summary>
    private static MethodDefinitionNode FormatMethod() {
        var template = Param("template", StrType);
        var arguments = Param("arguments", Optional(ArgumentsType));
        var provider = Param("provider", ProviderType);
        var builder = new Variable("builder");
        var i = new Variable("i");
        var open = new Variable("open");
        var close = new Variable("close");
        var next = new Variable("next");
        var end = new Variable("end");
        var body = new Variable("body");
        var colon = new Variable("colon");
        var name = new Variable("name");
        var format = new Variable("format");
        var found = new Variable("found");
        var value = new Variable("value");
        var j = new Variable("j");
        var text = new Variable("text");
        var builderType = TypeReference.To(typeof(StringBuilder));
        Node Append(Node piece) => Call(builder, "Append", piece);

        var lookup = new WhileLoop(
            new LessThan(j, Prop(arguments, "Length")),
            B(
                If(Eq(Prop(new IndexAccess(arguments, j), "Name"), name), B(
                    Set(value, Prop(new IndexAccess(arguments, j), "Value")),
                    Set(found, True),
                    new BreakStatement())),
                Set(j, Plus(j, Int(1)))));

        var loop = new WhileLoop(new LessThan(i, Prop(template, "Length")), B(
            Set(open, Call(template, "IndexOf", Str("{"), i, TypeMember(TypeReference.To(typeof(StringComparison)), "Ordinal"))),
            Set(close, Call(template, "IndexOf", Str("}"), i, TypeMember(TypeReference.To(typeof(StringComparison)), "Ordinal"))),
            If(AndAlso(new LessThan(open, Int(0)), new LessThan(close, Int(0))), B(
                Append(Call(template, "Substring", i)),
                new BreakStatement())),
            Set(next, Cond(new LessThan(open, Int(0)), close,
                Cond(new LessThan(close, Int(0)), open, Call(TypeReference.To(typeof(Math)), "Min", open, close)))),
            Append(Call(template, "Substring", i, Minus(next, i))),
            If(Eq(next, close), B(
                If(PairAt(template, next, "}}"), B(Append(Str("}")), Set(i, Plus(next, Int(2))), new ContinueStatement())),
                Ret(Null))),
            If(PairAt(template, next, "{{"), B(Append(Str("{")), Set(i, Plus(next, Int(2))), new ContinueStatement())),
            Set(end, Call(template, "IndexOf", Str("}"), Plus(next, Int(1)), TypeMember(TypeReference.To(typeof(StringComparison)), "Ordinal"))),
            If(new LessThan(end, Int(0)), Ret(Null)),
            Set(body, Call(template, "Substring", Plus(next, Int(1)), Minus(Minus(end, next), Int(1)))),
            Set(colon, Call(body, "IndexOf", Str(":"), TypeMember(TypeReference.To(typeof(StringComparison)), "Ordinal"))),
            Set(name, Cond(new LessThan(colon, Int(0)),
                Call(body, "Trim"),
                Call(Call(body, "Substring", Int(0), colon), "Trim"))),
            Set(format, Cond(new LessThan(colon, Int(0)),
                Cast(Null, Optional(StrType)),
                Call(Call(body, "Substring", Plus(colon, Int(1))), "Trim"))),
            Set(found, False),
            Set(value, Cast(Null, Optional(ObjType))),
            Set(j, Int(0)),
            If(IsNotNull(arguments), lookup),
            If(new Poly.AbstractSyntax.Nodes.Not(found), Ret(Null)),
            Set(text, Call(N("FailureMessageFormat"), "FormatValue", value, format, provider)),
            If(IsNull(text), Ret(Null)),
            Append(text),
            Set(i, Plus(end, Int(1)))));

        return Method("Format", Optional(StrType), [template, arguments, provider], new Block([
            RequireNotNull(template, "template"),
            RequireNotNull(provider, "provider"),
            SetLocal(builder, builderType, new New(builderType)),
            SetLocal(i, IntType, Int(0)),
            SetLocal(open, IntType, Int(0)),
            SetLocal(close, IntType, Int(0)),
            SetLocal(next, IntType, Int(0)),
            SetLocal(end, IntType, Int(0)),
            SetLocal(body, StrType, Str("")),
            SetLocal(colon, IntType, Int(0)),
            SetLocal(name, StrType, Str("")),
            SetLocal(format, Optional(StrType), Cast(Null, Optional(StrType))),
            SetLocal(found, BoolType, False),
            SetLocal(value, Optional(ObjType), Cast(Null, Optional(ObjType))),
            SetLocal(j, IntType, Int(0)),
            SetLocal(text, Optional(StrType), Cast(Null, Optional(StrType))),
            loop,
            Ret(Call(builder, "ToString")),
        ], [builder, i, open, close, next, end, body, colon, name, format, found, value, j, text]), isStatic: true);
    }

    private static MethodDefinitionNode FormatValueMethod() {
        var value = Param("value", Optional(ObjType));
        var format = Param("format", Optional(StrType));
        var provider = Param("provider", ProviderType);
        Node Formatted(Node pattern) => Call(StringType, "Format", provider, pattern, value);
        Node Is(string name) => Eq(format, Str(name));
        var ordinal = TypeMember(TypeReference.To(typeof(StringComparison)), "Ordinal");
        var digits = AndAlso(
            AndAlso(Eq(Prop(format, "Length"), Int(9)), Call(format, "StartsWith", Str("number("), ordinal)),
            AndAlso(Call(format, "EndsWith", Str(")"), ordinal),
                Call(TypeReference.To(typeof(char)), "IsDigit", format, Int(7))));
        return Method("FormatValue", Optional(StrType), [value, format, provider], B(
            If(IsNull(value), Ret(Str(""))),
            If(IsNull(format), Ret(Formatted(Str("{0}")))),
            If(Is("number"), Ret(Formatted(Str("{0:N}")))),
            If(Is("date"), Ret(Formatted(Str("{0:d}")))),
            If(Is("datetime"), Ret(Formatted(Str("{0:g}")))),
            If(digits, Ret(Formatted(Plus(Plus(Str("{0:N"), Call(format, "Substring", Int(7), Int(1))), Str("}"))))),
            Ret(Null)), isStatic: true, access: AccessModifier.Private);
    }
}
