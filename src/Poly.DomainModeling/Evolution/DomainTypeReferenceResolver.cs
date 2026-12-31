using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;
using Poly.DomainModeling.Ontology.Contract;
using Poly.Interpretation.Contracts;

using Action = Poly.DomainModeling.Ontology.Action;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.Evolution;

/// <summary>
/// Resolves authored named constrained type uses and <c>Owner.Property</c> property
/// references into canonical base scalar/enum type names, effective constraints and
/// recorded issues. Runs after every evolution batch; pure and idempotent (a domain
/// already normalized resolves to identical nodes).
/// </summary>
internal sealed class DomainTypeReferenceResolver {
    private readonly Domain _domain;
    private readonly Dictionary<string, Entity> _entities = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DomainType> _typesByName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NamedConstrainedType> _namedTypes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NamedResolution> _namedCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PropertyResolution> _propertyCache = new(StringComparer.Ordinal);

    private sealed record TypeRefResolution(
        string? BaseTypeName,
        IReadOnlyList<Constraint> InheritedValueConstraints,
        bool IsReferenceUse,
        string? NamedTypeName,
        TypeResolutionIssue? Issue);

    private sealed record NamedResolution(
        string? BaseTypeName,
        IReadOnlyList<Constraint> ValueConstraints,
        TypeResolutionIssue? Issue);

    private sealed record PropertyResolution(
        string? BaseTypeName,
        IReadOnlyList<Constraint> ValueConstraints,
        TypeResolutionIssue? Issue);

    private DomainTypeReferenceResolver(Domain domain) {
        _domain = domain;
        foreach (var entity in domain.Types.OfType<Entity>())
            _entities[entity.Name] = entity;
        foreach (var type in domain.Types)
            _typesByName[type.Name] = type;
        foreach (var named in domain.Types.OfType<NamedConstrainedType>())
            _namedTypes[named.Name] = named;
    }

    public static Domain Resolve(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        var resolver = new DomainTypeReferenceResolver(domain);
        return resolver.NormalizeDomain();
    }

    /// <summary>The canonical base type and effective value constraints of a named constrained type.</summary>
    public static (string BaseTypeName, IReadOnlyList<Constraint> Constraints) EffectiveNamedType(
        Domain domain, NamedConstrainedType named) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(named);
        var resolver = new DomainTypeReferenceResolver(domain);
        var resolved = resolver.ResolveNamedType(named.Name, new List<string>());
        return (resolved.BaseTypeName ?? named.BaseType.TypeName, resolved.ValueConstraints);
    }

    public static IReadOnlyList<Constraint> ConstraintsFromContractField(ContractField field) {
        ArgumentNullException.ThrowIfNull(field);
        var constraints = new List<Constraint>();
        if (field.MinLength is not null || field.Bounds.Length is not null)
            constraints.Add(new LengthConstraint(field.MinLength ?? 0, field.Bounds.Length ?? int.MaxValue));
        if (field.RangeMinimum is not null || field.RangeMaximum is not null)
            constraints.Add(new RangeConstraint(field.RangeMinimum, field.RangeMaximum));
        foreach (var pattern in field.Patterns)
            constraints.Add(new PatternConstraint(pattern));
        foreach (var value in field.EqualsValues)
            constraints.Add(new EqualityConstraint(value));
        return constraints;
    }

    private Domain NormalizeDomain() {
        var changed = false;
        var types = new List<DomainType>(_domain.Types.Count);
        foreach (var type in _domain.Types) {
            switch (type) {
                case Entity entity: {
                        var normalized = NormalizeEntity(entity);
                        changed |= !ReferenceEquals(normalized, entity);
                        types.Add(normalized);
                        break;
                    }
                case ValueType valueType: {
                        var normalized = NormalizeValueType(valueType);
                        changed |= !ReferenceEquals(normalized, valueType);
                        types.Add(normalized);
                        break;
                    }
                case NamedConstrainedType namedType: {
                        var normalized = NormalizeNamedType(namedType);
                        changed |= !ReferenceEquals(normalized, namedType);
                        types.Add(normalized);
                        break;
                    }
                default:
                    types.Add(type);
                    break;
            }
        }

        var functions = new List<DomainFunction>(_domain.Functions.Count);
        foreach (var function in _domain.Functions) {
            var normalized = NormalizeFunction(function);
            changed |= !ReferenceEquals(normalized, function);
            functions.Add(normalized);
        }

        var views = new List<DomainView>(_domain.Views.Count);
        foreach (var view in _domain.Views) {
            var normalized = NormalizeView(view);
            changed |= !ReferenceEquals(normalized, view);
            views.Add(normalized);
        }

        var hubs = new List<DomainHub>(_domain.Hubs.Count);
        foreach (var hub in _domain.Hubs) {
            var normalized = NormalizeHub(hub);
            changed |= !ReferenceEquals(normalized, hub);
            hubs.Add(normalized);
        }

        var ports = new List<DomainPort>(_domain.Ports.Count);
        foreach (var port in _domain.Ports) {
            var normalized = NormalizePort(port);
            changed |= !ReferenceEquals(normalized, port);
            ports.Add(normalized);
        }

        return changed
            ? _domain with { Types = types, Functions = functions, Views = views, Hubs = hubs, Ports = ports }
            : _domain;
    }

    private DomainHub NormalizeHub(DomainHub hub) {
        var changed = false;
        var groups = new List<HubGroup>(hub.Groups.Count);
        foreach (var group in hub.Groups) {
            var type = NormalizeStandaloneReference(group.KeyType);
            if (!ReferenceEquals(type, group.KeyType)) {
                changed = true;
                groups.Add(group with { KeyType = type });
            }
            else {
                groups.Add(group);
            }
        }
        IReadOnlyList<HubField> NormalizeFields(IReadOnlyList<HubField> fields) {
            var result = new List<HubField>(fields.Count);
            foreach (var field in fields) {
                var type = NormalizeStandaloneReference(field.Type);
                if (!ReferenceEquals(type, field.Type)) {
                    changed = true;
                    result.Add(field with { Type = type });
                }
                else {
                    result.Add(field);
                }
            }
            return result;
        }
        var subscriptions = new List<HubSubscription>(hub.Subscriptions.Count);
        foreach (var subscription in hub.Subscriptions)
            subscriptions.Add(subscription with { Parameters = NormalizeFields(subscription.Parameters) });
        var notices = new List<HubNotice>(hub.Notices.Count);
        foreach (var notice in hub.Notices)
            notices.Add(notice with { Fields = NormalizeFields(notice.Fields) });
        var presence = hub.Presence is { } existing
            ? existing with { Fields = NormalizeFields(existing.Fields) }
            : null;
        return changed
            ? hub with { Groups = groups, Subscriptions = subscriptions, Notices = notices, Presence = presence }
            : hub;
    }

    private DomainPort NormalizePort(DomainPort port) {
        var changed = false;
        var operations = new List<PortOperation>(port.Operations.Count);
        foreach (var operation in port.Operations) {
            var parameters = new List<PortParameter>(operation.Parameters.Count);
            foreach (var parameter in operation.Parameters) {
                var type = NormalizeStandaloneReference(parameter.Type);
                if (!ReferenceEquals(type, parameter.Type)) {
                    changed = true;
                    parameters.Add(parameter with { Type = type });
                }
                else {
                    parameters.Add(parameter);
                }
            }
            var resultType = NormalizeStandaloneReference(operation.ResultType);
            if (!ReferenceEquals(resultType, operation.ResultType))
                changed = true;
            operations.Add(operation with { Parameters = parameters, ResultType = resultType });
        }
        return changed ? port with { Operations = operations } : port;
    }

    private DomainView NormalizeView(DomainView view) {
        var changed = false;
        var parameters = new List<ViewParameter>(view.Parameters.Count);
        foreach (var parameter in view.Parameters) {
            var type = NormalizeStandaloneReference(parameter.Type);
            if (!ReferenceEquals(type, parameter.Type)) {
                changed = true;
                parameters.Add(parameter with { Type = type });
            }
            else {
                parameters.Add(parameter);
            }
        }
        return changed ? view with { Parameters = parameters } : view;
    }

    private Entity NormalizeEntity(Entity entity) {
        var changed = false;
        var properties = NormalizeProperties(entity.Properties, entity.Name, ref changed);
        var actions = new List<Action>(entity.Actions.Count);
        foreach (var action in entity.Actions) {
            var normalized = NormalizeAction(action, entity.Name);
            changed |= !ReferenceEquals(normalized, action);
            actions.Add(normalized);
        }
        var stages = new List<Stage>(entity.Stages.Count);
        foreach (var stage in entity.Stages) {
            var stageChanged = false;
            var stageActions = new List<Action>(stage.Actions.Count);
            foreach (var action in stage.Actions) {
                var normalized = NormalizeAction(action, entity.Name);
                stageChanged |= !ReferenceEquals(normalized, action);
                stageActions.Add(normalized);
            }
            if (stageChanged) {
                changed = true;
                stages.Add(stage with { Actions = stageActions });
            }
            else {
                stages.Add(stage);
            }
        }
        return changed ? entity with { Properties = properties, Actions = actions, Stages = stages } : entity;
    }

    private ValueType NormalizeValueType(ValueType valueType) {
        var changed = false;
        var properties = NormalizeProperties(valueType.Properties, valueType.Name, ref changed);
        return changed ? valueType with { Properties = properties } : valueType;
    }

    private IReadOnlyList<Property> NormalizeProperties(
        IReadOnlyList<Property> properties, string ownerName, ref bool changed) {
        var result = new List<Property>(properties.Count);
        foreach (var property in properties) {
            var normalized = NormalizeProperty(property, $"{ownerName}.{property.Name}");
            changed |= !ReferenceEquals(normalized, property);
            result.Add(normalized);
        }
        return changed ? result : properties;
    }

    private Property NormalizeProperty(Property property, string subject) {
        var authoredLocal = property.DeclaredConstraints ?? property.Constraints;
        var resolved = ResolveTypeRef(property.Type, new List<string>());
        if (!resolved.IsReferenceUse) {
            if (property.DeclaredConstraints is null)
                return property;
            return property with {
                Constraints = property.DeclaredConstraints,
                DeclaredConstraints = null,
            };
        }

        var localValue = ValueFacets(authoredLocal);
        var nonValue = authoredLocal.Where(static c => !IsValueFacet(c)).ToList();
        var merged = MergeValue(resolved.InheritedValueConstraints, localValue, subject);
        var issue = resolved.Issue ?? merged.Issue;
        var effective = new List<Constraint>(merged.Constraints.Count + nonValue.Count);
        effective.AddRange(merged.Constraints);
        effective.AddRange(nonValue);
        var newType = property.Type with {
            TypeName = resolved.BaseTypeName ?? property.Type.TypeName,
            NamedType = resolved.NamedTypeName,
            Issue = issue,
        };
        var sameType = SameReference(property.Type, newType);
        var sameConstraints = SameConstraintList(property.Constraints, effective);
        var sameDeclared = property.DeclaredConstraints is not null
            && SameConstraintList(property.DeclaredConstraints, authoredLocal);
        if (sameType && sameConstraints && sameDeclared)
            return property;
        return property with {
            Type = sameType ? property.Type : newType,
            Constraints = sameConstraints ? property.Constraints : effective,
            DeclaredConstraints = property.DeclaredConstraints ?? authoredLocal,
        };
    }

    private Action NormalizeAction(Action action, string ownerName) {
        var changed = false;
        var parameters = new List<Property>(action.Parameters.Count);
        foreach (var parameter in action.Parameters) {
            var normalized = NormalizeProperty(parameter, $"{ownerName}.{action.Name}.{parameter.Name}");
            changed |= !ReferenceEquals(normalized, parameter);
            parameters.Add(normalized);
        }
        var result = NormalizeInvocationResult(action.Result, $"{ownerName}.{action.Name}");
        changed |= !ReferenceEquals(result, action.Result);
        return changed ? action with { Parameters = parameters, Result = result } : action;
    }

    private InvocationResult NormalizeInvocationResult(InvocationResult result, string subject) {
        var changed = false;
        var members = new List<InvocationResult.Member>(result.Members.Count);
        foreach (var member in result.Members) {
            var normalized = NormalizeMember(member, $"{subject}.{member.Name}");
            changed |= !ReferenceEquals(normalized, member);
            members.Add(normalized);
        }
        return changed ? result with { Members = members } : result;
    }

    private InvocationResult.Member NormalizeMember(InvocationResult.Member member, string subject) {
        var authoredLocal = member.DeclaredConstraints ?? member.Constraints;
        var resolved = ResolveTypeRef(member.Type, new List<string>());
        if (!resolved.IsReferenceUse) {
            if (member.DeclaredConstraints is null)
                return member;
            return member with {
                Constraints = member.DeclaredConstraints,
                DeclaredConstraints = null,
            };
        }
        var localValue = ValueFacets(authoredLocal);
        var nonValue = authoredLocal.Where(static c => !IsValueFacet(c)).ToList();
        var merged = MergeValue(resolved.InheritedValueConstraints, localValue, subject);
        var issue = resolved.Issue ?? merged.Issue;
        var effective = new List<Constraint>(merged.Constraints.Count + nonValue.Count);
        effective.AddRange(merged.Constraints);
        effective.AddRange(nonValue);
        var newType = member.Type with {
            TypeName = resolved.BaseTypeName ?? member.Type.TypeName,
            NamedType = resolved.NamedTypeName,
            Issue = issue,
        };
        var sameType = SameReference(member.Type, newType);
        var sameConstraints = SameConstraintList(member.Constraints, effective);
        var sameDeclared = member.DeclaredConstraints is not null
            && SameConstraintList(member.DeclaredConstraints, authoredLocal);
        if (sameType && sameConstraints && sameDeclared)
            return member;
        return member with {
            Type = sameType ? member.Type : newType,
            Constraints = sameConstraints ? member.Constraints : effective,
            DeclaredConstraints = member.DeclaredConstraints ?? authoredLocal,
        };
    }

    private DomainFunction NormalizeFunction(DomainFunction function) {
        var changed = false;
        var parameters = new List<Property>(function.Parameters.Count);
        foreach (var parameter in function.Parameters) {
            var normalized = NormalizeProperty(parameter, $"{function.Name}.{parameter.Name}");
            changed |= !ReferenceEquals(normalized, parameter);
            parameters.Add(normalized);
        }
        var returnType = NormalizeStandaloneReference(function.ReturnType);
        changed |= !ReferenceEquals(returnType, function.ReturnType);
        return changed ? function with { Parameters = parameters, ReturnType = returnType } : function;
    }

    private NamedConstrainedType NormalizeNamedType(NamedConstrainedType named) {
        var stack = new List<string> { TypeKey(named.Name) };
        var baseResolved = ResolveTypeRef(named.BaseType, stack);
        var validationIssue = baseResolved.Issue is null
            ? ValidateScalarBase(baseResolved.BaseTypeName, $"named type '{named.Name}' base")
            : null;
        var local = ValueFacets(named.Constraints);
        var merged = MergeValue(baseResolved.InheritedValueConstraints, local, named.Name);
        var issue = baseResolved.Issue ?? validationIssue ?? merged.Issue;
        var newBase = named.BaseType with {
            TypeName = baseResolved.BaseTypeName ?? named.BaseType.TypeName,
            NamedType = baseResolved.NamedTypeName,
            Issue = issue,
        };
        if (SameReference(named.BaseType, newBase))
            return named;
        return named with { BaseType = newBase };
    }

    private DomainTypeReference NormalizeStandaloneReference(DomainTypeReference reference) {
        var resolved = ResolveTypeRef(reference, new List<string>());
        if (!resolved.IsReferenceUse)
            return reference;
        var newRef = reference with {
            TypeName = resolved.BaseTypeName ?? reference.TypeName,
            NamedType = resolved.NamedTypeName,
            Issue = resolved.Issue,
        };
        return SameReference(reference, newRef) ? reference : newRef;
    }

    private TypeRefResolution ResolveTypeRef(DomainTypeReference reference, List<string> stack) {
        if (reference.ReferenceOwner is { } owner && reference.ReferenceMember is { } member) {
            var property = ResolveProperty(owner, member, stack);
            return new TypeRefResolution(property.BaseTypeName, property.ValueConstraints, true, null, property.Issue);
        }

        string? namedName = reference.NamedType;
        if (namedName is null
            && (_namedTypes.ContainsKey(reference.TypeName) || FindImportedNamedType(reference.TypeName) is not null))
            namedName = reference.TypeName;

        if (namedName is not null) {
            var named = ResolveNamedType(namedName, stack);
            return new TypeRefResolution(named.BaseTypeName, named.ValueConstraints, true, namedName, named.Issue);
        }

        return new TypeRefResolution(reference.TypeName, [], false, null, null);
    }

    private NamedResolution ResolveNamedType(string name, List<string> stack) {
        if (_namedCache.TryGetValue(name, out var cached))
            return cached;
        var key = TypeKey(name);
        if (stack.Contains(key, StringComparer.Ordinal)) {
            var issue = CycleIssue(stack, key);
            return new NamedResolution(null, [], issue);
        }
        if (_namedTypes.TryGetValue(name, out var named)) {
            stack.Add(key);
            var baseResolved = ResolveTypeRef(named.BaseType, stack);
            stack.RemoveAt(stack.Count - 1);
            if (baseResolved.Issue is not null)
                return new NamedResolution(baseResolved.BaseTypeName, [], baseResolved.Issue);
            var validation = ValidateScalarBase(baseResolved.BaseTypeName, $"named type '{name}' base");
            if (validation is not null)
                return new NamedResolution(baseResolved.BaseTypeName, [], validation);
            var local = ValueFacets(named.Constraints);
            var merged = MergeValue(baseResolved.InheritedValueConstraints, local, name);
            var result = new NamedResolution(baseResolved.BaseTypeName, merged.Constraints, merged.Issue);
            if (result.Issue is null)
                _namedCache[name] = result;
            return result;
        }
        if (FindImportedNamedType(name) is { } imported) {
            var baseName = imported.Field?.Type.Name ?? imported.BaseTypeName;
            var constraints = imported.Field is null
                ? new TypeResolutionIssue(
                    DomainModelDiagnosticCodes.UnexportedContractTypeReference,
                    $"Named type '{name}' on contract does not carry exported field facts.")
                : null;
            var result = new NamedResolution(
                baseName,
                imported.Field is null ? [] : ConstraintsFromContractField(imported.Field),
                constraints);
            if (result.Issue is null)
                _namedCache[name] = result;
            return result;
        }
        return new NamedResolution(
            null,
            [],
            new TypeResolutionIssue(
                DomainModelDiagnosticCodes.InvalidTypeReference,
                $"Named type '{name}' is not declared in this domain or on an imported contract."));
    }

    private PropertyResolution ResolveProperty(string owner, string member, List<string> stack) {
        var cacheKey = $"{owner}.{member}";
        if (_propertyCache.TryGetValue(cacheKey, out var cached))
            return cached;
        var key = PropertyKey(owner, member);
        if (stack.Contains(key, StringComparer.Ordinal))
            return new PropertyResolution(null, [], CycleIssue(stack, key));

        if (_entities.TryGetValue(owner, out var entity)) {
            var property = entity.Properties.FirstOrDefault(p =>
                string.Equals(p.Name, member, StringComparison.Ordinal));
            if (property is null)
                return new PropertyResolution(
                    null,
                    [],
                    new TypeResolutionIssue(
                        DomainModelDiagnosticCodes.InvalidTypeReference,
                        $"Property reference '{owner}.{member}' names no property on entity '{owner}'."));
            stack.Add(key);
            var typeResolved = ResolveTypeRef(property.Type, stack);
            stack.RemoveAt(stack.Count - 1);
            if (typeResolved.Issue is not null)
                return new PropertyResolution(typeResolved.BaseTypeName, [], typeResolved.Issue);
            var validation = ValidateScalarBase(typeResolved.BaseTypeName, $"property reference '{owner}.{member}'");
            if (validation is not null)
                return new PropertyResolution(typeResolved.BaseTypeName, [], validation);
            var local = ValueFacets(property.DeclaredConstraints ?? property.Constraints);
            var merged = MergeValue(typeResolved.InheritedValueConstraints, local, cacheKey);
            var propertyResult = new PropertyResolution(typeResolved.BaseTypeName, merged.Constraints, merged.Issue);
            if (propertyResult.Issue is null)
                _propertyCache[cacheKey] = propertyResult;
            return propertyResult;
        }

        var contract = _domain.ImportedContracts.FirstOrDefault(c =>
            c.EntitySurfaces.Any(s => string.Equals(s.Entity, owner, StringComparison.Ordinal))
            || c.Entities.Contains(owner, StringComparer.Ordinal));
        if (contract is null) {
            return new PropertyResolution(
                null,
                [],
                new TypeResolutionIssue(
                    DomainModelDiagnosticCodes.InvalidTypeReference,
                    $"Property reference '{owner}.{member}' names unknown owner '{owner}'."));
        }
        var surface = contract.EntitySurfaces.FirstOrDefault(s =>
            string.Equals(s.Entity, owner, StringComparison.Ordinal));
        if (surface is null) {
            return new PropertyResolution(
                null,
                [],
                new TypeResolutionIssue(
                    DomainModelDiagnosticCodes.UnexportedContractTypeReference,
                    $"Property reference '{owner}.{member}' targets contract entity '{owner}' with no exported field surface."));
        }
        var entityField = surface.Fields.FirstOrDefault(f =>
            string.Equals(f.Name, member, StringComparison.Ordinal));
        if (entityField is null) {
            return new PropertyResolution(
                null,
                [],
                new TypeResolutionIssue(
                    DomainModelDiagnosticCodes.UnexportedContractTypeReference,
                    $"Property reference '{owner}.{member}' names field '{member}' not exported by contract entity '{owner}'."));
        }
        if (entityField.Field is null) {
            return new PropertyResolution(
                null,
                [],
                new TypeResolutionIssue(
                    DomainModelDiagnosticCodes.UnexportedContractTypeReference,
                    $"Property reference '{owner}.{member}' targets exported field '{member}' without exported field facts."));
        }
        var baseName = entityField.Field.Type.Name;
        var importedResult = new PropertyResolution(
            baseName,
            ConstraintsFromContractField(entityField.Field),
            null);
        _propertyCache[cacheKey] = importedResult;
        return importedResult;
    }

    private ContractNamedType? FindImportedNamedType(string name) {
        foreach (var contract in _domain.ImportedContracts) {
            foreach (var named in contract.NamedTypes) {
                if (string.Equals(named.Name, name, StringComparison.Ordinal))
                    return named;
            }
        }
        return null;
    }

    private TypeResolutionIssue? ValidateScalarBase(string? baseName, string subject) {
        if (string.IsNullOrWhiteSpace(baseName))
            return new TypeResolutionIssue(
                DomainModelDiagnosticCodes.InvalidTypeReference,
                $"{Capitalize(subject)} has no resolvable base type.");
        if (_typesByName.TryGetValue(baseName, out var type)) {
            if (type is Entity or ValueType)
                return new TypeResolutionIssue(
                    DomainModelDiagnosticCodes.InvalidTypeReference,
                    $"{Capitalize(subject)} targets {(type is Entity ? "entity" : "value")} type '{baseName}', which is not a scalar or enum type.");
            if (type is PrimitiveType or EnumType or NamedConstrainedType)
                return null;
        }
        if (_domain.ImportedContracts.Any(c => c.Enums.Any(e => string.Equals(e.Name, baseName, StringComparison.Ordinal))))
            return null;
        return new TypeResolutionIssue(
            DomainModelDiagnosticCodes.InvalidTypeReference,
            $"{Capitalize(subject)} references unknown or invalid type '{baseName}'.");
    }

    private static string Capitalize(string text) =>
        string.IsNullOrEmpty(text) ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private (List<Constraint> Constraints, TypeResolutionIssue? Issue) MergeValue(
        IReadOnlyList<Constraint> inherited, IReadOnlyList<Constraint> local, string subject) {
        var result = new List<Constraint>(inherited);
        TypeResolutionIssue? issue = null;
        foreach (var incoming in local) {
            if (result.Any(existing => ConstraintMerge.Identical(existing, incoming)))
                continue;
            var handled = false;
            for (var i = 0; i < result.Count; i++) {
                var existing = result[i];
                if (existing.GetType() != incoming.GetType())
                    continue;
                var merge = existing.MergeResult(incoming);
                if (merge.IsEmpty) {
                    issue ??= new TypeResolutionIssue(
                        DomainModelDiagnosticCodes.UnsatisfiableTypeConstraints,
                        $"Type constraints for '{subject}' are unsatisfiable: {Describe(existing)} and {Describe(incoming)} have no common value.");
                    handled = true;
                    break;
                }
                if (merge.IsNet) {
                    result[i] = merge.Net!;
                    handled = true;
                    break;
                }
                // Unmergeable: a different pattern coexists as a conjunction; other
                // unmergeable same-kind constraints also both survive.
            }
            if (!handled)
                result.Add(incoming);
        }
        return (result, issue);
    }

    private static string Describe(Constraint constraint) =>
        ConstraintValidation.Describe(constraint);

    private static bool IsValueFacet(Constraint constraint) =>
        constraint is LengthConstraint or RangeConstraint or PatternConstraint or EqualityConstraint;

    private static List<Constraint> ValueFacets(IEnumerable<Constraint> constraints) =>
        [.. constraints.Where(IsValueFacet)];

    private static string TypeKey(string name) => $"Type:{name}";

    private static string PropertyKey(string owner, string member) => $"Prop:{owner}.{member}";

    private static TypeResolutionIssue CycleIssue(List<string> stack, string repeatedKey) {
        var start = stack.IndexOf(repeatedKey);
        var parts = start >= 0
            ? stack.Skip(start).Select(FormatKey).Append(FormatKey(repeatedKey)).ToList()
            : [FormatKey(repeatedKey), FormatKey(repeatedKey)];
        return new TypeResolutionIssue(
            DomainModelDiagnosticCodes.TypeReferenceCycle,
            $"Type reference cycle: {string.Join(" -> ", parts)}.");
    }

    private static string FormatKey(string key) {
        var colon = key.IndexOf(':');
        return colon >= 0 ? key[(colon + 1)..] : key;
    }

    private static bool SameReference(DomainTypeReference left, DomainTypeReference right) =>
        string.Equals(left.TypeName, right.TypeName, StringComparison.Ordinal)
        && string.Equals(left.NamedType, right.NamedType, StringComparison.Ordinal)
        && string.Equals(left.ReferenceOwner, right.ReferenceOwner, StringComparison.Ordinal)
        && string.Equals(left.ReferenceMember, right.ReferenceMember, StringComparison.Ordinal)
        && SameIssue(left.Issue, right.Issue);

    private static bool SameIssue(TypeResolutionIssue? left, TypeResolutionIssue? right) =>
        string.Equals(left?.Code, right?.Code, StringComparison.Ordinal)
        && string.Equals(left?.Message, right?.Message, StringComparison.Ordinal);

    private static bool SameConstraintList(IReadOnlyList<Constraint> left, IReadOnlyList<Constraint> right) {
        if (left.Count != right.Count)
            return false;
        for (var i = 0; i < left.Count; i++) {
            if (!ConstraintMerge.Identical(left[i], right[i]))
                return false;
        }
        return true;
    }
}
