using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;

namespace Poly.Extensions.Product;

/// <summary>Builds the contract's target-neutral failure-message set from a domain's lowered entity trees and catalogs.</summary>
internal static class HttpContractMessagesFacts {
    public static HttpContractMessages Build(Domain domain, string domainName, ArtifactCatalog? catalog) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentException.ThrowIfNullOrWhiteSpace(domainName);

        var module = new List<TypeDefinitionNode>();
        if (catalog is not null) {
            foreach (var entity in domain.Types.OfType<Entity>()) {
                var tree = catalog.Find(ArtifactId.Create([domainName, entity.Name], "entity"));
                if (tree?.Payload is IReadOnlyList<TypeDefinitionNode> types)
                    module.AddRange(types);
            }
        }
        var authored = FailureMessageFacts.FromModule(module)
            .Select(static message => new HttpContractMessage(
                message.Code, message.Key, message.Template, message.Placeholders))
            .ToList();

        var templates = new SortedDictionary<string, SortedDictionary<string, string>>(StringComparer.Ordinal);
        var titles = new SortedDictionary<string, SortedDictionary<string, string>>(StringComparer.Ordinal);
        var locales = new List<string>();
        foreach (var messageCatalog in domain.MessageCatalogs) {
            if (!locales.Contains(messageCatalog.Locale, StringComparer.Ordinal))
                locales.Add(messageCatalog.Locale);
            foreach (var entry in messageCatalog.Entries) {
                var culture = entry.Culture ?? messageCatalog.Locale;
                var byCulture = entry.Title ? titles : templates;
                if (!byCulture.TryGetValue(culture, out var entries))
                    byCulture[culture] = entries = new SortedDictionary<string, string>(StringComparer.Ordinal);
                entries.TryAdd(entry.Key, entry.Template.Text);
            }
        }

        return new HttpContractMessages(
            authored,
            locales,
            templates.ToDictionary(
                static pair => pair.Key,
                static pair => (IReadOnlyDictionary<string, string>)pair.Value,
                StringComparer.Ordinal),
            titles.ToDictionary(
                static pair => pair.Key,
                static pair => (IReadOnlyDictionary<string, string>)pair.Value,
                StringComparer.Ordinal));
    }
}
