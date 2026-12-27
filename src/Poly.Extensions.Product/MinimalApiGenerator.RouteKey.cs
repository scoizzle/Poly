using Poly.Extensions.Storage;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.Extensions.CSharp;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (RouteKey) — the one place the generated host reads an entity's route key.
public sealed partial class MinimalApiGenerator {
    /// <summary>An entity's route key: the route parameter name, its CLR type, and the natural-key
    /// property (null for a shadow key).</summary>
    internal readonly record struct RouteKey(string Name, string ClrType, Property? Property);

    /// <summary>The only reader of an entity's key for route templates, the load-by-key lookup, the
    /// <c>Location</c> header and the <c>.http</c> sample. In a workspace domain the route key is the
    /// declared single <c>key(...)</c> property, else the legacy unique property, else an <c>Id</c>
    /// property, else the shadow key — kept in lockstep with
    /// <c>WorkspaceCSharpGenerator.EventHandlerKeyProperty</c> and the generated handler signatures.
    /// A single-domain host keeps the first <c>unique</c> property, else the shadow key.</summary>
    internal static RouteKey RouteKeyFor(Domain domain, StorageEntity store) {
        if (DomainAccess.WorkspaceDomainApi(domain)) {
            var entity = store.Source;
            if (entity.KeyProperties.Count == 1) {
                var declared = entity.Properties.FirstOrDefault(property =>
                    string.Equals(property.Name, entity.KeyProperties[0], StringComparison.Ordinal));
                if (declared is not null)
                    return new RouteKey(DomainTypeMapping.ToCamelCase(declared.Name),
                        ClrTypeName(domain, declared.Type.TypeName), declared);
            }
            if (store.KeyProperty is null) {
                var id = entity.Properties.FirstOrDefault(property =>
                    string.Equals(property.Name, "Id", StringComparison.Ordinal));
                if (id is not null)
                    return new RouteKey("id", ClrTypeName(domain, id.Type.TypeName), id);
            }
        }
        return new(store.KeyName, store.KeyClrType, store.KeyProperty);
    }

    private RouteKey RouteKeyFor(StorageEntity store) => RouteKeyFor(_domain, store);

    private static string ClrTypeName(Domain domain, string domainType) =>
        CSharpEmit.QualifyForHost(domain, RuntimeAnalysisCache.Session(domain).StorageTypeMaps.ToClrTypeName(domainType));

    /// <summary>The <c>Location</c> key segment for a created row: the key's text, culture-invariant,
    /// escaped as one path segment. A Date key is ISO 8601 (<c>2026-01-05</c>), which the route binds back.
    /// DateTime and TimeOnly keys keep the plain invariant text: they are untested until #923 lets a
    /// DateTime/Time host compile. An unset optional key is the empty segment, as before the escape.</summary>
    private static Node RouteKeySegment(RouteKey key, Node keyValue) {
        var optional = key.Property?.Constraints.OfType<OptionalConstraint>().Any() == true;
        Node text = key.ClrType switch {
            "string" => optional ? new Coalesce(keyValue, new Constant("")) : keyValue,
            "DateOnly" when optional => new Conditional(
                new Member(keyValue, "HasValue"),
                new Invoke(new Member(new Member(keyValue, "Value"), "ToString"), new Constant("O"), InvariantCulture()),
                new Constant("")),
            "DateOnly" => new Invoke(new Member(keyValue, "ToString"), new Constant("O"), InvariantCulture()),
            _ => new Invoke(new Member(new TypeReference("System.Convert"), "ToString"), keyValue, InvariantCulture()),
        };
        return new Invoke(new Member(new TypeReference("System.Uri"), "EscapeDataString"), text);
    }

    private static Node InvariantCulture() =>
        new Member(new TypeReference("System.Globalization.CultureInfo"), "InvariantCulture");
}