using System.Globalization;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Ontology;
using Poly.Interpretation;

using static Poly.DomainModeling.Runtime.Support.SupportSyntax;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// Lowers a domain's message catalogs (#1982) into one static <c>FailureMessages</c> type, so the simulator and
/// every generated host localize a failure with the same body:
/// <list type="bullet">
/// <item><c>Template(key, culture)</c>: the catalog template for a key in a culture, falling back from the
/// culture to each parent culture (<c>fr-CA</c> → <c>fr</c>) and then to each catalog's locale entries.</item>
/// <item><c>Title(kind, culture)</c>: the localized ProblemDetails title for a failure kind, with the same
/// fallback.</item>
/// <item><c>Localize(failure, culture)</c>: renders the failure's catalog template for the culture (else its
/// inline template) with its captured arguments and the culture's formatting, else its default message.</item>
/// </list>
/// </summary>
public static class FailureMessageCatalogLowering {
    private const string TitlePrefix = "title:";

    /// <summary>The name of the domain's lowered catalog type, unique among the domain's own type names.</summary>
    public static string TypeName(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        var used = new HashSet<string>(domain.Types.Select(static type => type.Name), StringComparer.Ordinal);
        var name = "FailureMessages";
        for (var suffix = 2; used.Contains(name); suffix++)
            name = "FailureMessages" + suffix.ToString(CultureInfo.InvariantCulture);
        return name;
    }

    /// <summary>
    /// The lowered catalog type, or null when the domain authors no failure message. A domain with inline
    /// messages only gets <c>Localize</c> alone, which renders the inline template in the culture.
    /// </summary>
    public static TypeDefinitionNode? BuildType(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        var catalogs = domain.MessageCatalogs.Count > 0;
        if (!catalogs && !HasAuthoredMessages(domain))
            return null;
        var name = TypeName(domain);
        return new TypeDefinitionNode(
            name,
            Methods: catalogs
                ? [TemplateMethod(name), TitleMethod(name), LocalizeMethod(name, catalogs), ResolveMethod(name), FindMethod(domain), FindLocaleMethod(domain)]
                : [LocalizeMethod(name, catalogs)],
            Form: TypeDeclarationForm.Class,
            AccessModifier: Poly.Introspection.AccessModifier.Public) { IsStatic = true };
    }

    /// <summary>Whether any policy or guard of the domain carries an <c>or</c> message.</summary>
    public static bool HasAuthoredMessages(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        return domain.Types.OfType<Entity>().Any(static entity =>
            entity.Policies
                .Concat(entity.Stages.SelectMany(static stage => stage.Policies))
                .Concat(entity.Actions.SelectMany(static action => action.Policies))
                .Concat(entity.Stages.SelectMany(static stage => stage.Actions).SelectMany(static action => action.Policies))
                .Any(static policy => policy.Message is not null));
    }

    private static Node Str(string value) => new Constant(value);

    private static Node Self(string name) => new NamedTypeReference(name);

    private static Node Ordinal => TypeMember(TypeReference.To(typeof(StringComparison)), "Ordinal");

    private static MethodDefinitionNode TemplateMethod(string typeName) {
        var key = Param("key", StrType);
        var culture = Param("culture", StrType);
        return Method("Template", Optional(StrType), [key, culture], B(
            RequireNotNull(key, "key"),
            RequireNotNull(culture, "culture"),
            Ret(Call(Self(typeName), "Resolve", key, culture))), isStatic: true);
    }

    private static MethodDefinitionNode TitleMethod(string typeName) {
        var kind = Param("kind", StrType);
        var culture = Param("culture", StrType);
        return Method("Title", Optional(StrType), [kind, culture], B(
            RequireNotNull(kind, "kind"),
            RequireNotNull(culture, "culture"),
            Ret(Call(Self(typeName), "Resolve", new Poly.AbstractSyntax.Nodes.Add(Str(TitlePrefix), kind), culture))), isStatic: true);
    }

    // Walks the culture to each parent (cutting at the last '-'), then the catalogs' locale entries.
    private static MethodDefinitionNode ResolveMethod(string typeName) {
        var key = Param("key", StrType);
        var culture = Param("culture", StrType);
        var current = new Variable("current");
        var found = new Variable("found");
        var dash = new Variable("dash");
        var loop = new WhileLoop(True, B(
            Set(found, Call(Self(typeName), "Find", key, current)),
            If(IsNotNull(found), Ret(found)),
            Set(dash, Call(current, "LastIndexOf", Str("-"), Ordinal)),
            If(new LessThan(dash, new Constant(0)), new BreakStatement()),
            Set(current, Call(current, "Substring", new Constant(0), dash))));
        return Method("Resolve", Optional(StrType), [key, culture], new Block([
            SetLocal(current, StrType, culture),
            SetLocal(found, Optional(StrType), Cast(Null, Optional(StrType))),
            SetLocal(dash, IntType, new Constant(0)),
            loop,
            Ret(Call(Self(typeName), "FindLocale", key)),
        ], [current, found, dash]), isStatic: true, access: Poly.Introspection.AccessModifier.Private);
    }

    private static MethodDefinitionNode LocalizeMethod(string typeName, bool catalogs) {
        var failure = Param("failure", N("DomainFailure"));
        var culture = Param("culture", TypeReference.To(typeof(CultureInfo)));
        var template = new Variable("template");
        var text = new Variable("text");
        var messageKey = Prop(failure, "MessageKey");
        return Method("Localize", StrType, [failure, culture], new Block([
            RequireNotNull(failure, "failure"),
            RequireNotNull(culture, "culture"),
            .. catalogs
                ? (Node[])[
                    SetLocal(template, Optional(StrType), Cond(IsNotNull(messageKey),
                        Call(Self(typeName), "Resolve", messageKey, Prop(culture, "Name")),
                        Cast(Null, Optional(StrType)))),
                    If(IsNull(template), Set(template, Prop(failure, "MessageTemplate"))),
                ]
                : [SetLocal(template, Optional(StrType), Prop(failure, "MessageTemplate"))],
            If(IsNull(template), Ret(Prop(failure, "Message"))),
            SetLocal(text, Optional(StrType), Call(N("FailureMessageFormat"), "Format", template, Prop(failure, "Arguments"), culture)),
            Ret(Cond(IsNull(text), Prop(failure, "Message"), text)),
        ], [template, text]), isStatic: true);
    }

    // culture switch { "fr" => key switch { "orders.notReady" => "...", _ => null }, _ => null }
    private static MethodDefinitionNode FindMethod(Domain domain) {
        var key = Param("key", StrType);
        var culture = Param("culture", StrType);
        var byCulture = new SortedDictionary<string, SortedDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var catalog in domain.MessageCatalogs) {
            foreach (var entry in catalog.Entries) {
                var entryCulture = entry.Culture ?? catalog.Locale;
                if (!byCulture.TryGetValue(entryCulture, out var entries))
                    byCulture[entryCulture] = entries = new SortedDictionary<string, string>(StringComparer.Ordinal);
                entries.TryAdd(EntryKey(entry), entry.Template.Text);
            }
        }
        var arms = byCulture
            .Select(pair => new SwitchExpressionArm(new ConstantPattern(Str(pair.Key)), null, KeySwitch(key, pair.Value)))
            .Append(new SwitchExpressionArm(new DiscardPattern(), null, Cast(Null, Optional(StrType))))
            .ToList();
        return Method("Find", Optional(StrType), [key, culture], B(Ret(new SwitchExpression(culture, arms))),
            isStatic: true, access: Poly.Introspection.AccessModifier.Private);
    }

    private static MethodDefinitionNode FindLocaleMethod(Domain domain) {
        var key = Param("key", StrType);
        var entries = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var catalog in domain.MessageCatalogs) {
            foreach (var entry in catalog.Entries.Where(static entry => entry.Culture is null))
                entries.TryAdd(EntryKey(entry), entry.Template.Text);
        }
        return Method("FindLocale", Optional(StrType), [key], B(Ret(KeySwitch(key, entries))),
            isStatic: true, access: Poly.Introspection.AccessModifier.Private);
    }

    private static string EntryKey(MessageCatalogEntry entry) => entry.Title ? TitlePrefix + entry.Key : entry.Key;

    private static Node KeySwitch(Node key, IReadOnlyDictionary<string, string> entries) =>
        new SwitchExpression(key, [
            .. entries.Select(pair => new SwitchExpressionArm(new ConstantPattern(Str(pair.Key)), null, Str(pair.Value))),
            new SwitchExpressionArm(new DiscardPattern(), null, Cast(Null, Optional(StrType))),
        ]);
}
