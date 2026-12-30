using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Contract;

using Action = Poly.DomainModeling.Ontology.Action;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Member reads on value-type and imported-reference values (<c>payload.Code</c>, <c>entitlement.Id</c>).
/// The flow analysis keys their facts by the dotted access path (<c>payload.Code</c>) and resolves the
/// declared member shape (type and constraints) from the domain's value types or imported contract keys.
/// </summary>
internal static class MemberAccessFacts {
    internal readonly record struct MemberInfo(string TypeName, IReadOnlyList<Constraint> Constraints);

    /// <summary>The dotted path of a root access and its member hops, e.g. <c>entitlement.Id</c>.</summary>
    internal static bool TryKey(DomainExpression expression, out string key, out string rootName) {
        switch (expression) {
            case ParameterAccess parameter:
                key = parameter.Name;
                rootName = parameter.Name;
                return true;
            case PropertyAccess property:
                key = property.Name;
                rootName = property.Name;
                return true;
            case MemberAccess member when TryKey(member.Target, out var target, out rootName):
                key = $"{target}.{member.MemberName}";
                return true;
            default:
                key = "";
                rootName = "";
                return false;
        }
    }

    /// <summary>Resolves a member read's declared type and constraints, or false when the root or member does not name one.</summary>
    internal static bool TryResolveMember(
        DomainExpression expression, Entity entity, Action? action, Domain? domain, out MemberInfo info) {
        if (expression is not MemberAccess member
            || !TryResolveTypeName(member.Target, entity, action, domain, out var targetType)) {
            info = default;
            return false;
        }
        return TryLookupMember(targetType, member.MemberName, domain, out info);
    }

    private static bool TryResolveTypeName(
        DomainExpression expression, Entity entity, Action? action, Domain? domain, out string typeName) {
        switch (expression) {
            case ParameterAccess parameter:
                return TryParameterType(parameter.Name, action, out typeName);
            case PropertyAccess property:
                if (TryParameterType(property.Name, action, out typeName))
                    return true;
                var declared = domain is not null
                    && DirectRelationshipFacts.TryGetProperty(domain, entity, property.Name, null, out var found)
                        ? found
                        : entity.Properties.FirstOrDefault(p => string.Equals(p.Name, property.Name, StringComparison.Ordinal));
                if (declared is not null) {
                    typeName = declared.Type.TypeName;
                    return true;
                }
                var navigation = entity.Navigations.FirstOrDefault(n =>
                    string.Equals(n.Name, property.Name, StringComparison.Ordinal));
                if (navigation is not null) {
                    typeName = navigation.Target.TypeName;
                    return true;
                }
                typeName = "";
                return false;
            case MemberAccess member when TryResolveMember(member, entity, action, domain, out var info):
                typeName = info.TypeName;
                return true;
            default:
                typeName = "";
                return false;
        }
    }

    private static bool TryParameterType(string name, Action? action, out string typeName) {
        var parameter = action?.Parameters.FirstOrDefault(p =>
            string.Equals(p.Name, name, StringComparison.Ordinal));
        if (parameter is null) {
            typeName = "";
            return false;
        }
        typeName = parameter.Type.TypeName;
        return true;
    }

    private static bool TryLookupMember(string typeName, string memberName, Domain? domain, out MemberInfo info) {
        info = default;
        if (domain is null) return false;
        foreach (var valueType in ValueTypesOf(domain, typeName)) {
            var property = valueType.Properties.FirstOrDefault(p =>
                string.Equals(p.Name, memberName, StringComparison.Ordinal));
            if (property is not null) {
                info = new MemberInfo(property.Type.TypeName, property.Constraints);
                return true;
            }
        }
        foreach (var contract in domain.ImportedContracts) {
            var key = contract.EntityKeys.FirstOrDefault(candidate =>
                string.Equals(candidate.ReferenceTypeName, typeName, StringComparison.Ordinal));
            if (key is null) continue;
            var field = key.KeyFields.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, memberName, StringComparison.Ordinal));
            if (field is null) continue;
            info = new MemberInfo(field.TypeName, KeyConstraints(field));
            return true;
        }
        return false;
    }

    private static IEnumerable<ValueType> ValueTypesOf(Domain domain, string typeName) {
        foreach (var local in domain.Types.OfType<ValueType>())
            if (string.Equals(local.Name, typeName, StringComparison.Ordinal))
                yield return local;
        foreach (var contract in domain.ImportedContracts)
            foreach (var imported in contract.Types)
                if (string.Equals(imported.Name, typeName, StringComparison.Ordinal))
                    yield return imported;
    }

    private static IReadOnlyList<Constraint> KeyConstraints(ContractKeyField field) {
        if (field.TypeName is not ("Text" or "String")) return [];
        if (field.MinLength is null && field.MaxLength is null) return [];
        return [new LengthConstraint(field.MinLength ?? 0, field.MaxLength ?? int.MaxValue)];
    }

    /// <summary>Seeds declared facts for every member reachable through <paramref name="typeName"/> under <paramref name="rootKey"/>.</summary>
    internal static void Seed(Dictionary<string, AbstractValue> scope, string rootKey, string typeName, Domain? domain) {
        if (domain is null) return;
        SeedCore(scope, rootKey, typeName, domain, new HashSet<string>(StringComparer.Ordinal));
    }

    private static void SeedCore(
        Dictionary<string, AbstractValue> scope, string prefix, string typeName, Domain domain,
        HashSet<string> visiting) {
        if (!visiting.Add(typeName)) return;
        foreach (var (name, info) in MembersOf(typeName, domain)) {
            var key = $"{prefix}.{name}";
            if (!scope.ContainsKey(key)) {
                scope[key] = info.Constraints.Count == 0
                    ? AbstractValue.Unknown
                    : AbstractValue.From(info.Constraints);
            }
            SeedCore(scope, key, info.TypeName, domain, visiting);
        }
        visiting.Remove(typeName);
    }

    private static List<(string Name, MemberInfo Info)> MembersOf(string typeName, Domain domain) {
        var members = new List<(string, MemberInfo)>();
        foreach (var valueType in ValueTypesOf(domain, typeName)) {
            foreach (var property in valueType.Properties)
                members.Add((property.Name, new MemberInfo(property.Type.TypeName, property.Constraints)));
        }
        foreach (var contract in domain.ImportedContracts) {
            var key = contract.EntityKeys.FirstOrDefault(candidate =>
                string.Equals(candidate.ReferenceTypeName, typeName, StringComparison.Ordinal));
            if (key is null) continue;
            foreach (var field in key.KeyFields)
                members.Add((field.Name, new MemberInfo(field.TypeName, KeyConstraints(field))));
        }
        return members;
    }
}
