using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// #1982: the compile-time checks on authored failure messages and message catalogs. A catalog tail must
/// find a locale entry (the default message every culture falls back to); keys are unique per culture across
/// the domain's catalogs; a culture entry captures no placeholder its locale entry does not; an entry nothing
/// raises is a warning; a placeholder is a scalar value; a catalog name cannot shadow a member an <c>or</c>
/// operand could name. Catalog findings sit on the domain, use findings on the policy that carries the tail.
/// </summary>
internal sealed class FailureMessageAnalyzer : INodeAnalyzer {
    public const string Id = "DomainFailureMessages";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [typeof(TypedExpressionMetadata)];
    public IReadOnlyList<Type> Produces => [];

    private static readonly HashSet<Type> ScalarTypes = [
        typeof(string), typeof(bool), typeof(byte), typeof(short), typeof(int), typeof(long), typeof(float), typeof(double),
        typeof(decimal), typeof(Guid), typeof(DateTime), typeof(DateTimeOffset), typeof(DateOnly), typeof(TimeOnly), typeof(TimeSpan),
    ];

    private static readonly HashSet<string> ScalarTypeNames = [.. ScalarTypes.Select(static type => type.FullName!)];

    private sealed record Use(Policy Policy, Entity Entity, Action? Action);

    public void Analyze(AnalysisContext context, Node node) {
        if (node is not Domain domain)
            return;
        var uses = Uses(domain).ToList();
        CheckCatalogs(context, domain, uses);
        foreach (var use in uses)
            CheckArguments(context, domain, use);
    }

    private static IEnumerable<Use> Uses(Domain domain) {
        foreach (var entity in domain.Types.OfType<Entity>()) {
            foreach (var policy in entity.Policies.Where(static policy => policy.Message is not null))
                yield return new Use(policy, entity, null);
            foreach (var stage in entity.Stages) {
                foreach (var policy in stage.Policies.Where(static policy => policy.Message is not null))
                    yield return new Use(policy, entity, null);
            }
            foreach (var action in entity.Actions.Concat(entity.Stages.SelectMany(static stage => stage.Actions))) {
                foreach (var policy in action.Policies.Where(static policy => policy.Message is not null))
                    yield return new Use(policy, entity, action);
            }
        }
    }

    private static void CheckCatalogs(AnalysisContext context, Domain domain, IReadOnlyList<Use> uses) {
        if (domain.MessageCatalogs.Count == 0)
            return;
        CheckNames(context, domain);

        var seen = new Dictionary<(string Culture, bool Title, string Key), string>();
        // A failure carries its key, not its catalog, so a key belongs to one catalog whatever the cultures.
        var owner = new Dictionary<(bool Title, string Key), string>();
        foreach (var catalog in domain.MessageCatalogs) {
            foreach (var entry in catalog.Entries) {
                if (owner.TryGetValue((entry.Title, entry.Key), out var declaring) && declaring != catalog.Name) {
                    context.ReportError(domain,
                        $"Message key '{entry.Key}' is declared in catalogs '{declaring}' and '{catalog.Name}'; a key belongs to one catalog.",
                        DomainModelDiagnosticCodes.FailureMessageDuplicateKey);
                    continue;
                }
                owner[(entry.Title, entry.Key)] = catalog.Name;
                var slot = (entry.Culture ?? catalog.Locale, entry.Title, entry.Key);
                if (seen.TryGetValue(slot, out var first)) {
                    context.ReportError(domain,
                        $"Message key '{entry.Key}' is declared twice for culture \"{slot.Item1}\" (catalogs '{first}' and '{catalog.Name}').",
                        DomainModelDiagnosticCodes.FailureMessageDuplicateKey);
                    continue;
                }
                seen[slot] = catalog.Name;
            }

            var locale = catalog.Entries
                .Where(static entry => entry.Culture is null)
                .GroupBy(static entry => (entry.Title, entry.Key))
                .ToDictionary(static group => group.Key, static group => group.First());
            foreach (var entry in catalog.Entries.Where(static entry => entry.Culture is not null)) {
                if (!locale.TryGetValue((entry.Title, entry.Key), out var fallback)) {
                    context.ReportError(domain,
                        $"Message catalog '{catalog.Name}' declares '{entry.Key}' for culture \"{entry.Culture}\" but not for its locale \"{catalog.Locale}\", so other cultures have no message.",
                        DomainModelDiagnosticCodes.FailureMessageMissingKey);
                    continue;
                }
                var captured = fallback.Template.PlaceholderPaths.ToHashSet(StringComparer.Ordinal);
                foreach (var placeholder in entry.Template.PlaceholderPaths.Where(path => !captured.Contains(path)))
                    context.ReportError(domain,
                        $"Message '{entry.Key}' for culture \"{entry.Culture}\" uses '{{{placeholder}}}', which its locale entry does not capture.",
                        DomainModelDiagnosticCodes.FailureMessagePlaceholderMismatch);
            }

            var catalogUses = uses.Where(use => string.Equals(use.Policy.Message!.Catalog, catalog.Name, StringComparison.Ordinal)).ToList();
            foreach (var use in catalogUses)
                CheckKey(context, domain, catalog, use, locale);
            foreach (var entry in locale.Values.Where(static entry => !entry.Title)) {
                if (!catalogUses.Any(use => Raises(domain, use, entry.Key)))
                    context.ReportWarning(domain,
                        $"Message '{entry.Key}' in catalog '{catalog.Name}' is never raised by a guard or policy.",
                        DomainModelDiagnosticCodes.FailureMessageUnusedEntry);
            }
        }
    }

    private static void CheckKey(
        AnalysisContext context, Domain domain, MessageCatalog catalog, Use use,
        IReadOnlyDictionary<(bool Title, string Key), MessageCatalogEntry> locale) {
        if (use.Policy.Message!.Key is { } key) {
            if (!locale.ContainsKey((false, key)))
                context.ReportError(use.Policy,
                    $"Message catalog '{catalog.Name}' has no locale entry '{key}'.",
                    DomainModelDiagnosticCodes.FailureMessageMissingKey);
            return;
        }
        if (use.Action is null) {
            context.ReportError(use.Policy,
                $"Policy '{use.Policy.Name}' fails under one code per action that requires it, so 'or {catalog.Name}' cannot key one entry; name a key: or {catalog.Name}.key.",
                DomainModelDiagnosticCodes.FailureMessageMissingKey);
            return;
        }
        if (!locale.Keys.Any(slot => !slot.Title && Raises(domain, use, slot.Key)))
            context.ReportError(use.Policy,
                $"Message catalog '{catalog.Name}' has no locale entry for the failure code of '{use.Policy.Name}'; key it by the code, or name a key: or {catalog.Name}.key.",
                DomainModelDiagnosticCodes.FailureMessageMissingKey);
    }

    // The use raises the entry: it names the key, or it is code-keyed and the key is one of its codes.
    private static bool Raises(Domain domain, Use use, string key) =>
        use.Policy.Message!.Key is { } named
            ? string.Equals(named, key, StringComparison.Ordinal)
            : FailureMessageKeys.CouldBeCode(key, domain.Name, use.Entity.Name, use.Action?.Name, use.Policy.Name);

    private static void CheckNames(AnalysisContext context, Domain domain) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in domain.Types) {
            names.Add(type.Name);
            if (type is not Entity entity)
                continue;
            foreach (var property in entity.Properties) names.Add(property.Name);
            foreach (var navigation in entity.Navigations) names.Add(navigation.Name);
            foreach (var policy in entity.Policies) names.Add(policy.Name);
            foreach (var action in entity.Actions.Concat(entity.Stages.SelectMany(static stage => stage.Actions))) {
                foreach (var parameter in action.Parameters)
                    names.Add(parameter.Name);
            }
        }
        foreach (var catalog in domain.MessageCatalogs.Where(catalog => names.Contains(catalog.Name)))
            context.ReportError(domain,
                $"Message catalog '{catalog.Name}' has the name of a type or member, so 'or {catalog.Name}' would be ambiguous; rename the catalog.",
                DomainModelDiagnosticCodes.FailureMessageCatalogNameCollision);
    }

    private static void CheckArguments(AnalysisContext context, Domain domain, Use use) {
        var formats = Placeholders(domain, use)
            .Where(static placeholder => placeholder.Format is not null)
            .ToLookup(static placeholder => placeholder.Path, static placeholder => placeholder.Format!, StringComparer.Ordinal);
        foreach (var argument in use.Policy.Message!.Arguments) {
            var navigation = argument.Value is PropertyAccess access
                && use.Entity.Navigations.Any(candidate => string.Equals(candidate.Name, access.Name, StringComparison.Ordinal));
            if (navigation) {
                ReportNotInterpolable(context, use.Policy, argument.Name);
                continue;
            }
            if (context.GetMetadata<TypedExpressionMetadata>(argument.Value) is not { Type: { IsResolved: true } type })
                continue;
            var clr = type.Declared is null && type.Definition is { } definition && ScalarTypeNames.Contains(definition.FullName)
                ? definition.FullName
                : null;
            if (type.Declared is not DomainDeclaration.Enum && clr is null) {
                ReportNotInterpolable(context, use.Policy, argument.Name);
                continue;
            }
            foreach (var format in formats[argument.Name].Distinct(StringComparer.Ordinal).Where(format => !FormatFits(format, clr)))
                context.ReportError(use.Policy,
                    $"Message placeholder '{{{argument.Name}:{format}}}' does not fit its value: number formats take a number, date a date, datetime a date and time.",
                    DomainModelDiagnosticCodes.FailureMessagePlaceholderNotInterpolable);
        }
    }

    private static readonly HashSet<string> NumberTypeNames = [.. new[] {
        typeof(byte), typeof(short), typeof(int), typeof(long), typeof(float), typeof(double), typeof(decimal),
    }.Select(static type => type.FullName!)];

    private static readonly HashSet<string> DateTimeTypeNames = [typeof(DateTime).FullName!, typeof(DateTimeOffset).FullName!];

    // A closed-set format renders only the value kinds it is for; an enum (no CLR scalar) takes none.
    private static bool FormatFits(string format, string? clr) => clr is not null && (format switch {
        "date" => DateTimeTypeNames.Contains(clr) || clr == typeof(DateOnly).FullName,
        "datetime" => DateTimeTypeNames.Contains(clr),
        _ => NumberTypeNames.Contains(clr),
    });

    // Every template the use can render: its inline default, or the catalog entries it raises in every culture.
    private static IEnumerable<MessagePlaceholder> Placeholders(Domain domain, Use use) {
        var message = use.Policy.Message!;
        var templates = message.Template is { } inline
            ? [inline]
            : domain.MessageCatalogs
                .Where(catalog => string.Equals(catalog.Name, message.Catalog, StringComparison.Ordinal))
                .SelectMany(static catalog => catalog.Entries)
                .Where(entry => !entry.Title && Raises(domain, use, entry.Key))
                .Select(static entry => entry.Template);
        return templates.SelectMany(static template => template.Parts.OfType<MessagePlaceholder>());
    }

    private static void ReportNotInterpolable(AnalysisContext context, Policy policy, string placeholder) =>
        context.ReportError(policy,
            $"Message placeholder '{{{placeholder}}}' is not a scalar value; a message can show text, numbers, booleans, dates, times, ids and enums.",
            DomainModelDiagnosticCodes.FailureMessagePlaceholderNotInterpolable);
}
