using System.Globalization;

using Poly.Interpretation.Vm.Abi;
using Poly.Introspection.CommonLanguageRuntime;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Meaning;

namespace Poly.DomainModeling.Runtime;

public sealed partial class ModuleInstanceExecutor {
    /// <summary>
    /// Tool-layer value → module argument. Three steps: entity-typed parameters take
    /// instance ids; JSON-ish scalars become the declared domain type (dates, guids,
    /// integral Number, Decimal, Boolean); then the module parameter's own CLR shape
    /// (0/1 Boolean, primitive conversion) so the VM reads the value the way a bag read
    /// would. A null Text stays null: null is the absence of a value and an empty string is
    /// a value (owner ruling 2026-11-13), so the module, not this door, answers Required.
    /// </summary>
    private object? CoerceValue(
        Parameter parameter, string? domainTypeName, object? raw, string label, string? elementPath,
        bool namedTypeFailure = false) {
        if (EntityTypeOf(parameter.TypeReference) is { } entityType)
            return ResolveEntityValue(entityType.Name, entityType.IsCollection, raw, label, elementPath);

        if (raw is not null && domainTypeName is not null)
            raw = CoerceJsonValue(label, domainTypeName, raw, elementPath);
        if (namedTypeFailure && raw is not null && domainTypeName is not null
            && IsWrongTypedCreateScalar(domainTypeName, raw))
            throw HostArgument($"{label} expects {domainTypeName}; got '{raw}'.", elementPath);

        // An optional parameter (default null) keeps its null: coercing it would turn an
        // absent Date/Time/Duration into a zero of the underlying primitive.
        if (raw is null && parameter.DefaultValue is Constant { Value: null } && !IsTextLike(parameter))
            return null;
        if (raw is null && IsTextLike(parameter))
            return null;
        var typeName = ParameterTypeName(parameter);
        if (string.Equals(typeName, "Boolean", StringComparison.Ordinal))
            raw = raw switch {
                long l and (0L or 1L) => l == 1L,
                int i and (0 or 1) => i == 1,
                _ => raw
            };
        if (PrimitiveForParameter(parameter) is not { } primitive)
            return raw;
        return DictionaryBackedValue.TryCoerceReadValue(raw, primitive) switch {
            CoercedValue coerced => coerced.Value,
            NotIntegralNumber refusal =>
                // A non-integral Number is a host failure, not the bag-read throw a wrong type is.
                throw HostArgument(refusal.Message, elementPath),
            // Any other incompatible value keeps the guard's own throw a caller sees today.
            IncompatibleValue refusal => throw new IncompatibleValueException(refusal.Message),
        };
    }

    private (string Name, bool IsCollection)? EntityTypeOf(Node? typeReference) {
        if (typeReference is OptionalTypeReference optional)
            return EntityTypeOf(optional.InnerType);
        if (typeReference is NamedTypeReference { TypeArguments: [NamedTypeReference element] }
            && IsEntityName(element.TypeName))
            return (element.TypeName, true);
        var name = typeReference switch {
            NamedTypeReference named => named.TypeName,
            TypeReference type => type.TypeName,
            _ => null
        };
        return name is not null && IsEntityName(name) ? (name, false) : null;
    }

    private bool IsEntityName(string name) =>
        _module.Any(t => string.Equals(t.Name, name, StringComparison.Ordinal))
        && _domain.Types.OfType<Ontology.Entity>().Any(e => string.Equals(e.Name, name, StringComparison.Ordinal));

    private object? ResolveEntityValue(
        string entityName, bool isCollection, object? raw, string label, string? elementPath) {
        if (raw is null)
            return isCollection ? new List<object>() : null;
        if (!isCollection)
            return ResolveInstanceBag(entityName, raw, label, elementPath);
        if (raw is string or not System.Collections.IEnumerable)
            throw HostArgument($"{label} expects a list of '{entityName}' instance ids.", elementPath);
        var bags = new List<object>();
        foreach (var item in (System.Collections.IEnumerable)raw)
            bags.Add(ResolveInstanceBag(entityName, item, label, elementPath));
        return bags;
    }

    private object ResolveInstanceBag(
        string entityName, object? raw, string label, string? elementPath) {
        ModuleInstance? instance = null;
        var found = raw switch {
            string id => _byId.TryGetValue(id, out instance),
            ModuleInstance given => _byId.TryGetValue(given.Id, out instance),
            not null => _byBag.TryGetValue(raw, out instance),
            _ => false
        };
        if (!found || instance is null) {
            // A failed Create registers nothing. create-in used to adopt that
            // unregistered bag and fail unique against the port. Reject it here
            // so the action fails instead of linking a null.
            if (BagOf(raw) is { } bag && UniqueCollision(entityName, bag) is { } collision)
                throw HostArgument(collision, elementPath);
            throw HostArgument($"{label}: instance '{raw}' of '{entityName}' not found.", elementPath);
        }
        if (!string.Equals(instance.EntityName, entityName, StringComparison.Ordinal))
            throw HostArgument(
                $"{label}: instance '{instance.Id}' is a '{instance.EntityName}', expected '{entityName}'.",
                elementPath);
        return instance.Bag;
    }

    private static IDictionary<string, object?>? BagOf(object? raw) => raw switch {
        ModuleInstance instance => instance.Bag,
        IDictionary<string, object?> bag => bag,
        _ => null
    };

    private string? UniqueCollision(string entityName, IDictionary<string, object?> bag) {
        var entity = _domain.Types.OfType<Poly.DomainModeling.Ontology.Entity>()
            .FirstOrDefault(e => string.Equals(e.Name, entityName, StringComparison.Ordinal));
        if (entity is null)
            return null;
        var effectiveProperties = DirectRelationshipFacts.GetProperties(_domain, entity, _analysis);
        foreach (var property in effectiveProperties) {
            if (!property.Constraints.OfType<Poly.DomainModeling.Ontology.Constraints.UniqueConstraint>().Any())
                continue;
            if (!bag.TryGetValue(property.Name, out var value) || value is null)
                continue;
            var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            if (_port.Exists($"{_domain.Name}.{entityName}", property.Name, text))
                return $"Unique constraint violated: '{property.Name}' value is already used on another '{entityName}'.";
        }
        if (entity.KeyProperties.Count > 0
            && entity.KeyProperties.All(key => effectiveProperties.Any(p => string.Equals(p.Name, key, StringComparison.Ordinal)))) {
            var keyProps = entity.KeyProperties;
            var texts = new List<string>(keyProps.Count);
            foreach (var keyProp in keyProps) {
                if (!bag.TryGetValue(keyProp, out var value) || value is null)
                    return null;
                texts.Add(CanonicalKeyText(value));
            }
            var exists = keyProps.Count == 1
                ? _port.Exists($"{_domain.Name}.{entityName}", keyProps[0], texts[0])
                : _port.ExistsKey($"{_domain.Name}.{entityName}", keyProps, texts);
            if (exists)
                return $"Unique constraint violated: '{string.Join(", ", keyProps)}' value is already used on another '{entityName}'.";
        }
        return null;
    }

    private static bool IsWrongTypedCreateScalar(string typeName, object raw) => typeName switch {
        "Number" or "Int" or "Int64" or "Int32" => raw is not (long or int or decimal or double or float),
        "Boolean" or "Bool" => raw is not (bool or long or int),
        _ => false
    };

    private static object CoerceJsonValue(string label, string typeName, object raw, string? elementPath) =>
        typeName switch {
            "DateTime" or "Timestamp" => raw switch {
                DateTime => raw,
                string s when DateTime.TryParse(s, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                    out var parsed) => parsed,
                _ => throw HostArgument($"{label} expects DateTime; got '{raw}'.", elementPath)
            },
            "Date" or "DateOnly" => raw switch {
                DateOnly => raw,
                DateTime dateTime => DateOnly.FromDateTime(dateTime),
                string s when DateOnly.TryParse(s, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var parsed) => parsed,
                _ => throw HostArgument($"{label} expects Date; got '{raw}'.", elementPath)
            },
            "Time" or "TimeOnly" => raw switch {
                TimeOnly => raw,
                string s when TimeOnly.TryParse(s, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var parsed) => parsed,
                _ => throw HostArgument($"{label} expects Time; got '{raw}'.", elementPath)
            },
            "Duration" or "TimeSpan" => raw switch {
                TimeSpan => raw,
                string s when TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => throw HostArgument($"{label} expects Duration; got '{raw}'.", elementPath)
            },
            "Guid" or "Uuid" => raw switch {
                Guid => raw,
                string s when Guid.TryParse(s, out var parsed) => parsed,
                _ => throw HostArgument($"{label} expects Guid; got '{raw}'.", elementPath)
            },
            "Number" or "Int" or "Int64" or "Int32" => raw switch {
                long or int => raw,
                decimal m when m == decimal.Truncate(m) && m >= long.MinValue && m <= long.MaxValue => (long)m,
                double d when d == Math.Truncate(d) && !double.IsNaN(d) && !double.IsInfinity(d)
                    && d >= long.MinValue && d < 9223372036854775808d => (long)d,
                float f when f == Math.Truncate(f) && !float.IsNaN(f) && !float.IsInfinity(f)
                    && f >= long.MinValue && f < 9223372036854775808d => (long)f,
                // Wrong-typed values fail loud in GuardCompatible, the same message a bag read throws.
                _ => raw
            },
            "Decimal" => raw switch {
                decimal => raw,
                long or int => Convert.ToDecimal(raw, CultureInfo.InvariantCulture),
                double d => Convert.ToDecimal(d, CultureInfo.InvariantCulture),
                _ => throw HostArgument($"{label} expects Decimal; got '{raw}'.", elementPath)
            },
            "Boolean" or "Bool" => raw switch {
                bool => raw,
                0L => false,
                1L => true,
                // A non-boolean fails in GuardCompatible, not as a swallowed host failure.
                _ => raw
            },
            _ => raw
        };

    private static bool IsTextLike(Parameter parameter) =>
        parameter.TypeReference switch {
            NamedTypeReference { TypeName: "Text" or "String" or "string" } => true,
            TypeDefinitionReference stated => Poly.DomainModeling.Meaning.DomainTypeSystem.WordOf(stated.TypeDefinition) is "Text",
            TypeReference { TypeName: "Text" or "String" or "string" } => true,
            _ => false
        };

    private static string? ParameterTypeName(Parameter parameter) =>
        parameter.TypeReference switch {
            TypeDefinitionReference stated when Poly.DomainModeling.Meaning.DomainTypeSystem.WordOf(stated.TypeDefinition) is "Text" => "Text",
            TypeDefinitionReference stated when Poly.DomainModeling.Meaning.DomainTypeSystem.WordOf(stated.TypeDefinition) is "Boolean" => "Boolean",
            TypeDefinitionReference => null,
            NamedTypeReference n => n.TypeName,
            TypeReference t => t.TypeName,
            _ => null
        };

    private static Type? PrimitiveForParameter(Parameter parameter) =>
        parameter.TypeReference switch {
            TypeDefinitionReference stated => stated.TypeDefinition.GetRuntimeType(),
            NamedTypeReference n => DomainPrimitive(n.TypeName),
            TypeReference t => DomainPrimitive(t.TypeName),
            _ => null
        };

    private static Type? DomainPrimitive(string typeName) {
        var maps = new DomainTypeMap();
        return DomainTypeSystem.PreludeType(maps.Resolve(typeName), maps.IncludesTemporalMappings);
    }
}