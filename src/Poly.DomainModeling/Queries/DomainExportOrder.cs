using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;

using Entity = Poly.DomainModeling.Ontology.Entity;
using EnumType = Poly.DomainModeling.Ontology.EnumType;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.Queries;

/// <summary>
/// Declaration order for document projections (Q12). Projections list what the model lists, in
/// the order it lists it; nothing here sorts for determinism.
/// </summary>
internal static class DomainExportOrder {
    /// <summary>
    /// Entities, value types and enums in <see cref="Domain.Types"/> order, followed by the
    /// imported contract's value types, enums and key-based reference types; primitive types
    /// excluded. A same-named local declaration wins (analysis reports the clash).
    /// </summary>
    public static IReadOnlyList<DomainType> Types(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        var types = new List<DomainType>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(DomainType type) {
            if (seen.Add(type.Name))
                types.Add(type);
        }
        foreach (var type in domain.Types.Where(t => t is Entity or ValueType or EnumType))
            Add(type);

        // Imported types that the domain actually names (transitively through imported value
        // types and reference key fields), not every sibling surface type.
        var pending = new Queue<string>(ReferencedNames(domain));
        var contracts = domain.ImportedContracts;
        while (pending.Count > 0) {
            var name = pending.Dequeue();
            foreach (var contract in contracts) {
                if (contract.Types.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal)) is { } valueType) {
                    Add(valueType);
                    foreach (var property in valueType.Properties)
                        pending.Enqueue(property.Type.TypeName);
                }
                if (contract.Enums.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.Ordinal)) is { } enumType)
                    Add(enumType);
                if (contract.EntityKeys.FirstOrDefault(key => string.Equals(key.ReferenceTypeName, name, StringComparison.Ordinal)) is { } entityKey) {
                    Add(entityKey.ToReferenceValueType());
                    foreach (var field in entityKey.KeyFields)
                        pending.Enqueue(field.TypeName);
                }
            }
        }
        return types;
    }

    /// <summary>
    /// Declaration-order members with each cross-domain direct relationship replaced by the
    /// scalar key property Poly derives for it, so document exports publish that stored column.
    /// </summary>
    public static IReadOnlyList<OrderedMember> EffectiveMembers(Domain domain, Entity entity) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(entity);
        var members = new List<OrderedMember>();
        foreach (var member in EntityDeclarationOrder.Members(entity)) {
            if (member.Node is Relationship relationship
                && DirectRelationshipFacts.TryGetDerivedProperty(domain, relationship, null, out var derived)) {
                members.Add(new OrderedMember(EntityMemberKind.Property, derived));
                continue;
            }
            members.Add(member);
        }
        return members;
    }

    private static IEnumerable<string> ReferencedNames(Domain domain) {
        foreach (var type in domain.Types) {
            var properties = type is Entity entityForProperties
                ? DirectRelationshipFacts.GetProperties(domain, entityForProperties)
                : type.Properties;
            foreach (var property in properties)
                yield return property.Type.TypeName;
            if (type is Entity entity) {
                foreach (var navigation in entity.Navigations)
                    yield return navigation.Target.TypeName;
                foreach (var action in entity.Actions.Concat(entity.Stages.SelectMany(stage => stage.Actions))) {
                    foreach (var parameter in action.Parameters)
                        yield return parameter.Type.TypeName;
                    foreach (var member in action.Result.Members)
                        yield return member.Type.TypeName;
                }
            }
        }
        foreach (var function in domain.Functions) {
            foreach (var parameter in function.Parameters)
                yield return parameter.Type.TypeName;
            yield return function.ReturnType.TypeName;
        }
    }

    public static IReadOnlyDictionary<string, DomainType> ByName(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        var byName = new Dictionary<string, DomainType>(StringComparer.Ordinal);
        foreach (var type in domain.Types)
            byName.TryAdd(type.Name, type);
        foreach (var type in Types(domain))
            byName.TryAdd(type.Name, type);
        return byName;
    }
}