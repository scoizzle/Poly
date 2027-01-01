using System.Text.Json;
using System.Text.RegularExpressions;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;
using Poly.Extensions.CSharp;
using Poly.Extensions.Storage;
using Poly.Introspection;

using DomainValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (Contract) — the machine-readable HTTP contract built from the same
// route table, DTO types and domain metadata the generated host consumes.
public sealed partial class MinimalApiGenerator {
    private static readonly Regex TypeIdentifierPattern = new(@"[A-Za-z_][A-Za-z0-9_]*", RegexOptions.Compiled);

    /// <summary>Builds the HTTP contract model from the host units and the domain facts behind them.</summary>
    internal HttpContractModel BuildHttpContract(MinimalApiHostUnits units, ArtifactCatalog catalog) {
        ArgumentNullException.ThrowIfNull(units);
        ArgumentNullException.ThrowIfNull(catalog);

        var types = new List<HttpContractType>();
        var typeKeys = new HashSet<(string Domain, string Name)>();
        bool AddType(HttpContractType type) {
            if (!typeKeys.Add((type.Domain, type.Name)))
                return false;
            types.Add(type);
            return true;
        }

        var dtoFacts = BuildDtoPropertyFacts();
        foreach (var dto in units.Dtos.Types)
            AddType(ContractTypeFromDto(dto, dtoFacts));

        var routedEntities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var route in Routes) {
            routedEntities.Add(route.Entity.Name);
            if (route.ParentEntity is not null)
                routedEntities.Add(route.ParentEntity.Name);
        }
        foreach (var entity in _entities.Where(entity => routedEntities.Contains(entity.Name)))
            AddType(ContractTypeFromEntity(entity, catalog));

        AddType(ProblemContractType());

        var operations = BuildContractOperations();
        AddReferencedDomainTypes(types, typeKeys, operations);

        return new HttpContractModel(
            _domainName,
            CSharpEmit.CSharpNamespace(_domain),
            types,
            operations) {
            Messages = HttpContractMessagesFacts.Build(_domain, _domainName, catalog),
        };
    }

    private sealed record ContractPropertyFacts(HttpContractConstraints? Constraints, JsonElement? Default);

    private IReadOnlyDictionary<(string Type, string Property), ContractPropertyFacts> BuildDtoPropertyFacts() {
        var facts = new Dictionary<(string Type, string Property), ContractPropertyFacts>();
        foreach (var entity in _entities) {
            var readType = ReadDtoTypeName(entity);
            foreach (var property in GetEffectiveProperties(entity)) {
                if (!IsPublicReadDtoProperty(entity, property))
                    continue;
                var clrType = GetDtoClrTypeName(property.Type.TypeName);
                facts[(readType, property.Name)] = new ContractPropertyFacts(
                    BuildContractConstraints(property.Constraints, clrType),
                    ContractDefault(property));
            }
            if (GetStorageEntity(entity).IsRoot
                && HasCreateDto(entity)
                && CreatesDirectly(_entities, entity, GetCreateSlots(entity), _storageLookup, _domain, _analysis)) {
                var createType = $"{entity.Name}Dto";
                foreach (var slot in GetScalarSlots(entity)) {
                    if (!TryGetEffectiveProperty(entity, slot.Name, out var property))
                        continue;
                    var clrType = GetDtoClrTypeName(property.Type.TypeName);
                    var effective = new List<Constraint>();
                    if (GetPropertyRange(entity, property.Name) is { } range)
                        effective.Add(range);
                    effective.AddRange(property.Constraints.Where(static c =>
                        c is LengthConstraint or PatternConstraint));
                    facts[(createType, property.Name)] = new ContractPropertyFacts(
                        BuildContractConstraints(effective, clrType),
                        ContractDefault(property));
                }
            }
            foreach (var action in GetBehaviorActions(entity)) {
                if (action.Parameters.Count == 0)
                    continue;
                var actionType = GetActionDtoName(entity, action.Name);
                var domainAction = entity.Actions.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, action.Name, StringComparison.Ordinal));
                foreach (var parameter in action.Parameters) {
                    if (parameter.IsEntityRef)
                        continue;
                    var clrType = GetDtoClrTypeName(parameter.DomainType);
                    IReadOnlyList<Constraint> envelope = domainAction is null
                        ? []
                        : _analysis.GetActionParameterEnvelope(domainAction, parameter.Name) ?? [];
                    facts[(actionType, ActionDtoPropertyName(parameter))] = new ContractPropertyFacts(
                        BuildContractConstraints(envelope, clrType),
                        null);
                }
            }
        }
        return facts;
    }

    private HttpContractType ContractTypeFromDto(
        TypeDefinitionNode dto,
        IReadOnlyDictionary<(string Type, string Property), ContractPropertyFacts> facts) {
        var properties = (dto.Properties ?? [])
            .Select(property => {
                facts.TryGetValue((dto.Name, property.Name), out var fact);
                return new HttpContractProperty(
                    JsonNamingPolicy.CamelCase.ConvertName(property.Name),
                    RenderTypeNode(property.MemberType),
                    fact?.Default,
                    fact?.Constraints);
            })
            .ToList();
        return new HttpContractType(_domainName, dto.Name, HttpContractTypeKind.Record, properties, []);
    }

    private HttpContractType ContractTypeFromEntity(Entity entity, ArtifactCatalog catalog) {
        // The printed entity type is the host's serialization shape: only its public properties are
        // on the wire (internal navigations, back-references and shadow helpers are not).
        var tree = catalog.Find(ArtifactId.Create([_domainName, entity.Name], "entity"));
        var definition = (tree?.Payload as IReadOnlyList<TypeDefinitionNode>)?
            .FirstOrDefault(type => string.Equals(type.Name, entity.Name, StringComparison.Ordinal));
        if (definition is not null) {
            var printed = (definition.Properties ?? [])
                .Where(property => property.AccessModifier == AccessModifier.Public)
                .Select(property => {
                    var fact = EntityPropertyFacts(entity, property.Name);
                    Node propertyType;
                    if (TryGetEffectiveProperty(entity, property.Name, out var domainProperty)
                        && IsPublicReadDtoProperty(entity, domainProperty)) {
                        var scalarType = ReadDtoScalarType(domainProperty);
                        propertyType = IsRequiredProperty(entity, property.Name)
                            ? scalarType
                            : new OptionalTypeReference(scalarType);
                    }
                    else {
                        propertyType = property.MemberType;
                    }
                    return new HttpContractProperty(
                        JsonNamingPolicy.CamelCase.ConvertName(property.Name),
                        RenderTypeNode(propertyType),
                        fact?.Default,
                        fact?.Constraints);
                })
                .ToList();
            return new HttpContractType(_domainName, entity.Name, HttpContractTypeKind.Record, printed, []);
        }

        var properties = new List<HttpContractProperty>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string csharpName, Node type, ContractPropertyFacts? fact = null) {
            var jsonName = JsonNamingPolicy.CamelCase.ConvertName(csharpName);
            if (!seen.Add(jsonName))
                return;
            properties.Add(new HttpContractProperty(jsonName, RenderTypeNode(type), fact?.Default, fact?.Constraints));
        }

        foreach (var property in GetEffectiveProperties(entity)) {
            if (!IsPublicReadDtoProperty(entity, property))
                continue;
            var baseType = ReadDtoScalarType(property);
            var type = IsRequiredProperty(entity, property.Name) ? baseType : new OptionalTypeReference(baseType);
            Add(property.Name, type, EntityPropertyFacts(entity, property.Name));
        }
        foreach (var navigation in entity.Navigations) {
            if (DomainAccess.NavigationAccess(entity, new NamedTypeReference(navigation.Target.TypeName), _domain) != AccessModifier.Public)
                continue;
            var navName = DomainTypeMapping.ToPascalCase(navigation.Name);
            var target = _entities.FirstOrDefault(e => string.Equals(e.Name, navigation.Target.TypeName, StringComparison.Ordinal));
            if (target is not null && !Exposed(target))
                continue;
            if (target is not null) {
                if (navigation.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany) {
                    Add(navName, new NamedTypeReference(
                        "IReadOnlyList",
                        TypeArguments: [new NamedTypeReference(target.Name)]));
                }
                else {
                    Node targetType = new NamedTypeReference(target.Name);
                    Add(navName, navigation.IsRequiredToOne() ? targetType : new OptionalTypeReference(targetType));
                }
                continue;
            }
            if (DirectRelationshipFacts.TryResolveTarget(_domain, navigation, out _, out var key)
                && key.KeyFields.Count > 0) {
                var field = key.KeyFields[0];
                var clrType = ContractValueShape.IsBuiltInClrType(field.TypeName)
                    ? ContractValueShape.ClrTypeName(field.TypeName)
                    : field.TypeName;
                Node type = ClrTypeNode(clrType);
                if (!navigation.IsRequiredToOne())
                    type = new OptionalTypeReference(type);
                Add(navName + field.Name, type, EntityPropertyFacts(entity, navigation.Name + field.Name));
            }
        }
        if (StageProperty(entity) is { } stage)
            Add(stage.Name, ClrTypeNode(GetDtoClrTypeName(stage.TypeName)));

        return new HttpContractType(_domainName, entity.Name, HttpContractTypeKind.Record, properties, []);
    }

    internal static HttpContractType ProblemContractType() {
        IReadOnlyList<HttpContractProperty> properties = [
            new("type", "string?", null),
            new("title", "string?", null),
            new("status", "int", null),
            new("detail", "string?", null),
            new("instance", "string?", null),
            new("code", "string?", null),
            new("alias", "string?", null),
            new("elementPath", "string?", null),
            new("guard", "string?", null),
            new("messageKey", "string?", null),
            new("arguments", "IReadOnlyDictionary<string, object?>?", null),
        ];
        return new HttpContractType("", "Problem", HttpContractTypeKind.Record, properties, []);
    }

    private IReadOnlyList<HttpContractOperation> BuildContractOperations() {
        var routes = Routes;
        var candidates = routes.Select(OperationIdCandidate).ToList();
        var operationIds = ResolveOperationIds(routes, candidates);
        var operations = new List<HttpContractOperation>(routes.Count);
        for (var i = 0; i < routes.Count; i++) {
            var route = routes[i];
            var pathParameters = route.RouteParameters
                .Select(name => {
                    var key = RouteKeyFor(_storageLookup[route.ParameterEntities[name].Name]);
                    var constraints = key.Property is { } keyProperty
                        ? BuildContractConstraints(keyProperty.Constraints, key.ClrType)
                        : null;
                    return new HttpContractParameter(name, key.ClrType, constraints);
                })
                .ToList();
            var (response, notFoundNullCode) = route.Kind switch {
                ApiRouteKind.List => ($"IReadOnlyList<{route.Entity.Name}ReadDto>", (string?)null),
                ApiRouteKind.Detail => ($"{route.Entity.Name}ReadDto?", ApiRouteTable.NotFoundCode(_domainName, route.Entity.Name)),
                ApiRouteKind.Create => (CreateResponseType(route.Entity), (string?)null),
                ApiRouteKind.ChildList => ($"IReadOnlyList<{route.Entity.Name}ReadDto>", (string?)null),
                ApiRouteKind.ChildDetail => ($"{route.Entity.Name}ReadDto?", ApiRouteTable.NotFoundCode(_domainName, route.Entity.Name)),
                ApiRouteKind.Action => (ActionResponseType(RouteAction(route)), (string?)null),
                _ => throw new InvalidOperationException($"Unknown API route kind '{route.Kind}'."),
            };
            operations.Add(new HttpContractOperation(
                operationIds[i],
                route.Method,
                route.Template,
                pathParameters,
                route.RequestDto,
                response,
                route.Kind switch {
                    ApiRouteKind.Create => 201,
                    ApiRouteKind.Action when response is null => 204,
                    _ => 200,
                },
                notFoundNullCode,
                route.FailureCodes ?? []));
        }
        return operations;
    }

    private string OperationIdCandidate(ApiRoute route) => route.Kind switch {
        ApiRouteKind.List => $"List{Pluralizer.Pluralize(route.Entity.Name)}Async",
        ApiRouteKind.Detail => $"Get{route.Entity.Name}Async",
        ApiRouteKind.Create => $"Create{route.Entity.Name}Async",
        ApiRouteKind.ChildList => $"List{route.ParentEntity!.Name}{Pluralizer.Pluralize(route.Entity.Name)}Async",
        ApiRouteKind.ChildDetail => $"Get{route.ParentEntity!.Name}{route.Entity.Name}Async",
        ApiRouteKind.Action => $"{route.Entity.Name}{DomainTypeMapping.ToPascalCase(route.ActionName!)}Async",
        _ => throw new InvalidOperationException($"Unknown API route kind '{route.Kind}'."),
    };

    private IReadOnlyList<string> ResolveOperationIds(IReadOnlyList<ApiRoute> routes, IReadOnlyList<string> candidates) {
        var prefix = IdentifierStem(_domainName);
        var names = candidates.Select(candidate => prefix + candidate).ToList();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names) {
            if (!used.Add(name))
                throw new InvalidOperationException(
                    $"Domain '{_domainName}' produces HTTP operation id '{name}' more than once; rename the colliding entity or action.");
        }
        return names;
    }

    private static string IdentifierStem(string name) {
        var parts = name.Split(['.', '-', '_', ' '], StringSplitOptions.RemoveEmptyEntries);
        return string.Concat(parts.Select(part => DomainTypeMapping.ToPascalCase(part)));
    }

    private BehaviorAction? RouteAction(ApiRoute route) {
        if (route.ActionName is null
            || !_behaviorLookup.TryGetValue(route.Entity.Name, out var behavior))
            return null;
        var matching = behavior.Actions
            .Where(action => string.Equals(action.Name, route.ActionName, StringComparison.Ordinal))
            .ToList();
        return matching.Count == 0 ? null : RepresentativeAction(matching);
    }

    private string CreateResponseType(Entity entity) =>
        entity.Properties.Any(property => ConstraintRules.IsNamedStructMember(_domain, property))
            ? $"{entity.Name}ReadDto"
            : entity.Name;

    private string? ActionResponseType(BehaviorAction? action) {
        if (action is null || action.IsVoid || action.ResultTypeName is not { } result)
            return null;
        if (_entities.Any(entity => string.Equals(entity.Name, result, StringComparison.Ordinal)))
            return result;
        if (_enumLookup.ContainsKey(result))
            return result;
        if (_domain.Types.OfType<DomainValueType>().Any(type => string.Equals(type.Name, result, StringComparison.Ordinal)))
            return result;
        if (_domain.ImportedContracts.Any(contract =>
                contract.Enums.Any(type => string.Equals(type.Name, result, StringComparison.Ordinal))
                || contract.Types.Any(type => string.Equals(type.Name, result, StringComparison.Ordinal))))
            return result;
        return StorageTypeName(result);
    }

    private void AddReferencedDomainTypes(
        List<HttpContractType> types,
        HashSet<(string Domain, string Name)> typeKeys,
        IReadOnlyList<HttpContractOperation> operations) {
        var localEnums = _domain.Types.OfType<EnumType>()
            .GroupBy(type => type.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var localValues = _domain.Types.OfType<DomainValueType>()
            .GroupBy(type => type.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var localStages = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var entity in _entities) {
            if (_storageLookup.TryGetValue(entity.Name, out var store)
                && store.HasStages
                && store.StageEnumTypeName is { } stageEnum)
                localStages.TryAdd(stageEnum, [.. entity.Stages.Select(stage => stage.Name)]);
        }
        var importedEnums = new Dictionary<string, (string Domain, EnumType Type)>(StringComparer.Ordinal);
        var importedValues = new Dictionary<string, (string Domain, DomainValueType Type)>(StringComparer.Ordinal);
        var importedRefs = new Dictionary<string, (string Domain, HttpContractType Type)>(StringComparer.Ordinal);
        foreach (var contract in _domain.ImportedContracts) {
            foreach (var enumType in contract.Enums)
                importedEnums.TryAdd(enumType.Name, (contract.SourceIdentifier, enumType));
            foreach (var valueType in contract.Types)
                importedValues.TryAdd(valueType.Name, (contract.SourceIdentifier, valueType));
            foreach (var key in contract.EntityKeys) {
                var properties = ContractValueShape.EntityReferenceMembers(contract, key)
                    .Select(member => new HttpContractProperty(
                        JsonNamingPolicy.CamelCase.ConvertName(member.Name),
                        ContractValueShape.IsBuiltInClrType(member.TypeName)
                            ? ContractValueShape.ClrTypeName(member.TypeName)
                            : member.TypeName,
                        null))
                    .ToList();
                importedRefs.TryAdd(key.ReferenceTypeName, (
                    contract.SourceIdentifier,
                    new HttpContractType(
                        contract.SourceIdentifier, key.ReferenceTypeName, HttpContractTypeKind.Record, properties, [])));
            }
        }

        var pending = new Queue<string>();
        var queued = new HashSet<string>(StringComparer.Ordinal);
        void EnqueueTypeString(string? typeString) {
            if (string.IsNullOrEmpty(typeString))
                return;
            foreach (Match match in TypeIdentifierPattern.Matches(typeString)) {
                if (queued.Add(match.Value))
                    pending.Enqueue(match.Value);
            }
        }

        foreach (var type in types) {
            foreach (var property in type.Properties)
                EnqueueTypeString(property.Type);
        }
        foreach (var operation in operations) {
            EnqueueTypeString(operation.Request);
            EnqueueTypeString(operation.Response);
            foreach (var parameter in operation.PathParameters)
                EnqueueTypeString(parameter.Type);
        }

        while (pending.Count > 0) {
            var name = pending.Dequeue();
            if (localEnums.TryGetValue(name, out var localEnum)) {
                AddReferencedType(new HttpContractType(
                    _domainName, localEnum.Name, HttpContractTypeKind.Enum, [], localEnum.MemberNames));
                continue;
            }
            if (localStages.TryGetValue(name, out var stageMembers)) {
                AddReferencedType(new HttpContractType(
                    _domainName, name, HttpContractTypeKind.Enum, [], stageMembers));
                continue;
            }
            if (localValues.TryGetValue(name, out var localValue)) {
                var contractType = LocalValueContractType(localValue);
                if (AddReferencedType(contractType)) {
                    foreach (var property in contractType.Properties)
                        EnqueueTypeString(property.Type);
                }
                continue;
            }
            if (importedEnums.TryGetValue(name, out var importedEnum)) {
                AddReferencedType(new HttpContractType(
                    importedEnum.Domain, importedEnum.Type.Name, HttpContractTypeKind.Enum, [], importedEnum.Type.MemberNames));
                continue;
            }
            if (importedValues.TryGetValue(name, out var importedValue)) {
                var contractType = ImportedValueContractType(importedValue.Domain, importedValue.Type);
                if (AddReferencedType(contractType)) {
                    foreach (var property in contractType.Properties)
                        EnqueueTypeString(property.Type);
                }
                continue;
            }
            if (importedRefs.TryGetValue(name, out var importedRef)) {
                if (AddReferencedType(importedRef.Type)) {
                    foreach (var property in importedRef.Type.Properties)
                        EnqueueTypeString(property.Type);
                }
            }
        }

        bool AddReferencedType(HttpContractType type) {
            if (!typeKeys.Add((type.Domain, type.Name)))
                return false;
            types.Add(type);
            return true;
        }
    }

    private HttpContractType LocalValueContractType(DomainValueType valueType) {
        var properties = valueType.Properties
            .Select(property => {
                var clrType = GetDtoClrTypeName(property.Type.TypeName);
                return new HttpContractProperty(
                    JsonNamingPolicy.CamelCase.ConvertName(DomainTypeMapping.ToPascalCase(property.Name)),
                    clrType,
                    ContractDefault(property),
                    BuildContractConstraints(property.Constraints, clrType));
            })
            .ToList();
        return new HttpContractType(_domainName, valueType.Name, HttpContractTypeKind.Record, properties, []);
    }

    private HttpContractType ImportedValueContractType(string domain, DomainValueType valueType) {
        var properties = valueType.Properties
            .Select(property => {
                var clrType = ContractValueShape.IsBuiltInClrType(property.Type.TypeName)
                    ? ContractValueShape.ClrTypeName(property.Type.TypeName)
                    : property.Type.TypeName;
                return new HttpContractProperty(
                    JsonNamingPolicy.CamelCase.ConvertName(ContractValueShape.PropertyName(property.Name)),
                    clrType,
                    ContractDefault(property),
                    BuildContractConstraints(property.Constraints, clrType));
            })
            .ToList();
        return new HttpContractType(domain, valueType.Name, HttpContractTypeKind.Record, properties, []);
    }

    private static string RenderTypeNode(Node node) => node switch {
        TypeDefinitionReference definition => RenderDefinitionType(definition.TypeDefinition),
        TypeReference reference => reference.TypeName,
        NamedTypeReference named => RenderNamedType(named),
        OptionalTypeReference optional => RenderTypeNode(optional.InnerType) + "?",
        _ => node.ToString() ?? "object",
    };

    private static string RenderDefinitionType(ITypeDefinition definition) =>
        CSharpTypeNames.SpellingOf(definition) ?? definition.Name;

    private static string RenderNamedType(NamedTypeReference named) {
        var name = named.Namespace is { Length: > 0 } ns ? $"{ns}.{named.TypeName}" : named.TypeName;
        if (named.TypeArguments is not { Count: > 0 } arguments)
            return name;
        return $"{name}<{string.Join(", ", arguments.Select(RenderTypeNode))}>";
    }

    private ContractPropertyFacts? EntityPropertyFacts(Entity entity, string propertyName) {
        if (!TryGetEffectiveProperty(entity, propertyName, out var property))
            return null;
        var clrType = GetDtoClrTypeName(property.Type.TypeName);
        return new ContractPropertyFacts(
            BuildContractConstraints(property.Constraints, clrType),
            ContractDefault(property));
    }

    private static HttpContractConstraints? BuildContractConstraints(IEnumerable<Constraint> constraints, string clrType) {
        int? minLength = null;
        int? maxLength = null;
        JsonElement? minimum = null;
        JsonElement? maximum = null;
        string? pattern = null;
        foreach (var constraint in constraints) {
            switch (constraint) {
                case LengthConstraint length when clrType == "string":
                    minLength = length.MinLength;
                    maxLength = length.MaxLength;
                    break;
                case RangeConstraint range when IsNumericClrType(clrType):
                    if (range.Minimum is not null)
                        minimum = JsonSerializer.SerializeToElement(range.Minimum);
                    if (range.Maximum is not null)
                        maximum = JsonSerializer.SerializeToElement(range.Maximum);
                    break;
                case PatternConstraint patternConstraint when clrType == "string":
                    pattern = patternConstraint.Pattern;
                    break;
            }
        }
        var result = new HttpContractConstraints(minLength, maxLength, minimum, maximum, pattern);
        return result.IsEmpty ? null : result;
    }

    private JsonElement? ContractDefault(Property property) {
        var expression = property.Constraints.OfType<DefaultValueConstraint>().FirstOrDefault()?.Expression;
        if (expression is null)
            return null;
        object? value = expression switch {
            Literal literal => NormalizeDefaultLiteral(literal.Value),
            PropertyAccess access when IsEnumMember(property.Type.TypeName, access.Name) => access.Name,
            _ => null,
        };
        return value is null ? null : JsonSerializer.SerializeToElement(value);
    }

    private static object? NormalizeDefaultLiteral(object? value) => value switch {
        null => null,
        char character => character.ToString(),
        _ => value,
    };

    private bool IsEnumMember(string domainType, string member) {
        if (_enumLookup.TryGetValue(domainType, out var localEnum))
            return localEnum.MemberNames.Contains(member, StringComparer.Ordinal);
        foreach (var contract in _domain.ImportedContracts) {
            foreach (var enumType in contract.Enums) {
                if (string.Equals(enumType.Name, domainType, StringComparison.Ordinal))
                    return enumType.MemberNames.Contains(member, StringComparer.Ordinal);
            }
        }
        return false;
    }
}