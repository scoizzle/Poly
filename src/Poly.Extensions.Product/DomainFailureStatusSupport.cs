using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Lowering;
using Poly.Extensions.CSharp;
using Poly.Interpretation;

namespace Poly.Extensions.Product;

/// <summary>
/// The HTTP status table for the support scaffold's <c>Poly.Runtime.DomainFailureKind</c>.
/// It is a product concern (only HTTP hosts call it), so it is not part of the shared
/// support scaffold; the HTTP artifact contributor emits it as <c>Poly.Runtime.Http.cs</c>.
/// </summary>
public static class DomainFailureStatusSupport {
    internal const string FileName = "Poly.Runtime.Http.cs";

    /// <summary>The emitted HTTP status table as one block-named compilation unit.</summary>
    internal static CompilationUnitNode Unit() =>
        new([], "Poly.Runtime", [Definition(), FailureProblemDefinition("Poly.Runtime")], null);

    /// <summary>The single-project host's unit: the status table and <c>FailureProblem</c>.</summary>
    public static string Source() => new CSharpWriter(name => name, "Poly.Runtime").Write(Unit());

    /// <summary>The status table alone, for a runtime library with no ASP.NET Core reference (a workspace).</summary>
    public static string StatusSource() =>
        new CSharpWriter(name => name, "Poly.Runtime").Write(new CompilationUnitNode([], "Poly.Runtime", [Definition()], null));

    /// <summary>The file name of <see cref="ProblemSource"/> in a workspace web project.</summary>
    public const string ProblemFileName = "Poly.Runtime.Problem.cs";

    /// <summary><c>FailureProblem</c> alone in <paramref name="ns"/>, for a web project apart from the runtime library.</summary>
    public static string ProblemSource(string ns) =>
        new CSharpWriter(name => name, ns).Write(new CompilationUnitNode([], ns, [FailureProblemDefinition(ns)], null));

    private static readonly IReadOnlyList<(FailureKind Kind, int Status)> Rows = [
        (FailureKind.Link, 409),
        (FailureKind.Conflict, 409),
        (FailureKind.Unique, 409),
        (FailureKind.Cascade, 500),
        (FailureKind.Required, 400),
        (FailureKind.Stage, 409),
        (FailureKind.Policy, 422),
        (FailureKind.Range, 400),
        (FailureKind.Length, 400),
        (FailureKind.Pattern, 400),
        (FailureKind.Enum, 400),
        (FailureKind.Arithmetic, 400),
        (FailureKind.Argument, 400),
        (FailureKind.Constraint, 400),
        (FailureKind.MissingHandler, 500),
        (FailureKind.MissingTarget, 500),
        (FailureKind.Unauthenticated, 401),
        (FailureKind.Forbidden, 403),
    ];

    /// <summary>The one HTTP status mapping for a domain failure kind; throws for an unknown kind.</summary>
    public static int HttpStatus(FailureKind kind) {
        foreach (var (candidate, status) in Rows) {
            if (candidate == kind)
                return status;
        }
        throw new ArgumentOutOfRangeException(nameof(kind), kind, "No HTTP status is defined for this domain failure kind.");
    }

    /// <summary>
    /// The same canonical kind table, with an optional modeled route override. The override only
    /// changes the wire status after the kind is known to be a real member of the closed table.
    /// </summary>
    public static int HttpStatus(FailureKind kind, int? statusOverride) =>
        statusOverride ?? HttpStatus(kind);

    private static TypeDefinitionNode Definition() {
        var kind = new Parameter("kind", SupportType("DomainFailureKind"));
        var body = new List<Node>();
        foreach (var (failureKind, status) in Rows) {
            var name = failureKind.ToString();
            body.Add(new IfStatement(
                new Equal(kind, new Member(SupportType("DomainFailureKind"), name)),
                new Block([new Return(new Constant(status))])));
        }
        body.Add(new ThrowStatement(new New(
            new NamedTypeReference("System.ArgumentOutOfRangeException"),
            new Constant("kind"),
            kind,
            new Constant("No HTTP status is defined for this domain failure kind."))));
        var http = new MethodDefinitionNode(
            "Http",
            TypeReference.To(typeof(int)),
            [kind],
            new Block(body),
            IsStatic: true);
        var overrideStatus = new Parameter("statusOverride",
            new OptionalTypeReference(TypeReference.To(typeof(int))));
        var httpWithOverride = new MethodDefinitionNode(
            "Http",
            TypeReference.To(typeof(int)),
            [kind, overrideStatus],
            new Block(new Return(new Coalesce(
                overrideStatus,
                new Invoke(new Member(SupportType("DomainFailureStatus"), "Http"), kind)))),
            IsStatic: true);
        return new TypeDefinitionNode(
            "DomainFailureStatus",
            "Poly.Runtime",
            Methods: [http, httpWithOverride]) { IsStatic = true };
    }

    /// <summary>
    /// <c>FailureProblem</c> (#1982): the ProblemDetails result of a domain failure. The message is chosen when the
    /// response is written, so the optional async <c>IFailureMessageSource</c> is awaited only on a failure:
    /// host provider (by catalog key, else code) → route override → the domain's <c>FailureMessages.Localize</c>
    /// (with none, the failure's inline template in the request culture) → the default message. The title is the domain's localized title for the kind when it has one. The
    /// catalog key and captured arguments travel as <c>messageKey</c> and <c>arguments</c> for a client to
    /// localize itself; <c>code</c> stays the failure's identity.
    /// </summary>
    private static TypeDefinitionNode FailureProblemDefinition(string ns) {
        var failureType = SupportType("DomainFailure");
        var cultureType = new NamedTypeReference("System.Globalization.CultureInfo");
        var stringType = TypeReference.To(typeof(string));
        var optionalString = new OptionalTypeReference(stringType);
        var objectType = new OptionalTypeReference(TypeReference.To(typeof(object)));
        var dictionaryType = new NamedTypeReference("System.Collections.Generic.Dictionary", TypeArguments: [stringType, objectType]);
        var localizeType = new OptionalTypeReference(new NamedTypeReference("System.Func", TypeArguments: [failureType, cultureType, stringType]));
        var titleType = new OptionalTypeReference(new NamedTypeReference("System.Func", TypeArguments: [stringType, stringType, optionalString]));
        var sourceType = SupportType("IFailureMessageSource");
        var formatType = SupportType("FailureMessageFormat");
        var self = new ThisReference();
        Node Field(string name) => new Member(self, name);

        var failure = new Parameter("failure", failureType);
        var status = new Parameter("status", TypeReference.To(typeof(int)));
        var title = new Parameter("title", stringType);
        var extensions = new Parameter("extensions", dictionaryType);
        var routeTemplate = new Parameter("routeTemplate", optionalString);
        var localize = new Parameter("localize", localizeType);
        var titles = new Parameter("titles", titleType);
        var constructor = new ConstructorDefinitionNode(
            [failure, status, title, extensions, routeTemplate, localize, titles],
            new Block([
                new Assignment(Field("_failure"), failure),
                new Assignment(Field("_status"), status),
                new Assignment(Field("_title"), title),
                new Assignment(Field("_extensions"), extensions),
                new Assignment(Field("_routeTemplate"), routeTemplate),
                new Assignment(Field("_localize"), localize),
                new Assignment(Field("_titles"), titles),
            ]));

        var http = new Parameter("httpContext", new NamedTypeReference("Microsoft.AspNetCore.Http.HttpContext"));
        var culture = new Variable("culture");
        var detail = new Variable("detail");
        var source = new Variable("source");
        var template = new Variable("template");
        var localizedTitle = new Variable("localizedTitle");
        var arguments = new Variable("arguments");
        var index = new Variable("index");
        Node Local(Variable variable, Node type, Node value) => new Assignment(variable, new TypeCast(value, type) { IsTypeAnnotation = true });
        Node Await(Node awaitable) => new Await(new Invoke(new Member(awaitable, "ConfigureAwait"), new Constant(false)));
        Node Format(Node text) => new Invoke(new Member(formatType, "Format"), text, new Member(Field("_failure"), "Arguments"), culture);
        var failureArguments = new Member(Field("_failure"), "Arguments");
        var body = new Block([
            Local(culture, cultureType, new Member(cultureType, "CurrentUICulture")),
            Local(detail, optionalString, new TypeCast(new Constant(null), optionalString)),
            Local(source, new OptionalTypeReference(sourceType), new TypeAs(
                new Invoke(new Member(new Member(http, "RequestServices"), "GetService"), new TypeOf(sourceType)), sourceType)),
            new IfStatement(new NotEqual(source, new Constant(null)), new Block([
                Local(template, optionalString, Await(new Invoke(new Member(source, "TryGetTemplateAsync"),
                    new Coalesce(new Member(Field("_failure"), "MessageKey"), new Member(Field("_failure"), "Code")),
                    new Member(culture, "Name"),
                    new Member(http, "RequestAborted")))),
                new IfStatement(new NotEqual(template, new Constant(null)), new Block([new Assignment(detail, Format(template))])),
            ], [template])),
            new IfStatement(new Poly.AbstractSyntax.Nodes.And(new Equal(detail, new Constant(null)), new NotEqual(Field("_routeTemplate"), new Constant(null))),
                new Block([new Assignment(detail, Format(Field("_routeTemplate")))])),
            new IfStatement(new Equal(detail, new Constant(null)), new Block([new Assignment(detail,
                new Conditional(new NotEqual(Field("_localize"), new Constant(null)),
                    new Invoke(Field("_localize"), Field("_failure"), culture),
                    new Conditional(new NotEqual(new Member(Field("_failure"), "MessageTemplate"), new Constant(null)),
                        new Coalesce(Format(new NullForgiving(new Member(Field("_failure"), "MessageTemplate"))), new Member(Field("_failure"), "Message")),
                        new Member(Field("_failure"), "Message"))))])),
            Local(localizedTitle, optionalString, new Conditional(new NotEqual(Field("_titles"), new Constant(null)),
                new Invoke(Field("_titles"), new Invoke(new Member(new Member(Field("_failure"), "Kind"), "ToString")), new Member(culture, "Name")),
                new TypeCast(new Constant(null), optionalString))),
            new IfStatement(new NotEqual(new Member(Field("_failure"), "MessageKey"), new Constant(null)), new Block([
                new Assignment(new IndexAccess(Field("_extensions"), new Constant("messageKey")), new Member(Field("_failure"), "MessageKey"))])),
            new IfStatement(new NotEqual(failureArguments, new Constant(null)), new Block([
                Local(arguments, dictionaryType, new New(dictionaryType)),
                Local(index, TypeReference.To(typeof(int)), new Constant(0)),
                new WhileLoop(new LessThan(index, new Member(failureArguments, "Length")), new Block([
                    new Assignment(new IndexAccess(arguments, new Member(new IndexAccess(failureArguments, index), "Name")),
                        new Member(new IndexAccess(failureArguments, index), "Value")),
                    new Assignment(index, new Poly.AbstractSyntax.Nodes.Add(index, new Constant(1))),
                ])),
                new Assignment(new IndexAccess(Field("_extensions"), new Constant("arguments")), arguments),
            ], [arguments, index])),
            Await(new Invoke(new Member(new Invoke(
                new Member(new NamedTypeReference("Microsoft.AspNetCore.Http.Results"), "Problem"),
                detail, new Constant(null), Field("_status"), new Coalesce(localizedTitle, Field("_title")), new Constant(null), Field("_extensions")),
                "ExecuteAsync"), http)),
        ], [culture, detail, source, localizedTitle]);

        return new TypeDefinitionNode(
            "FailureProblem",
            ns,
            Interfaces: [new NamedTypeReference("Microsoft.AspNetCore.Http.IResult")],
            Constructors: [constructor],
            Fields: [
                new FieldDefinitionNode("_failure", failureType, IsReadOnly: true, AccessModifier: Poly.Introspection.AccessModifier.Private),
                new FieldDefinitionNode("_status", TypeReference.To(typeof(int)), IsReadOnly: true, AccessModifier: Poly.Introspection.AccessModifier.Private),
                new FieldDefinitionNode("_title", stringType, IsReadOnly: true, AccessModifier: Poly.Introspection.AccessModifier.Private),
                new FieldDefinitionNode("_extensions", dictionaryType, IsReadOnly: true, AccessModifier: Poly.Introspection.AccessModifier.Private),
                new FieldDefinitionNode("_routeTemplate", optionalString, IsReadOnly: true, AccessModifier: Poly.Introspection.AccessModifier.Private),
                new FieldDefinitionNode("_localize", localizeType, IsReadOnly: true, AccessModifier: Poly.Introspection.AccessModifier.Private),
                new FieldDefinitionNode("_titles", titleType, IsReadOnly: true, AccessModifier: Poly.Introspection.AccessModifier.Private),
            ],
            Methods: [new MethodDefinitionNode("ExecuteAsync", new NamedTypeReference("System.Threading.Tasks.Task"), [http], body, IsAsync: true)],
            // Internal: each web project carries its own copy, so two in one workspace never clash.
            AccessModifier: Poly.Introspection.AccessModifier.Internal) {
            IsSealed = true,
        };
    }

    private static NamedTypeReference SupportType(string name) =>
        new(name, "Poly.Runtime");
}
