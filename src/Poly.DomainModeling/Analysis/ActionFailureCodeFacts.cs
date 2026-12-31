using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Contract;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// The canonical #1835 failure codes a routed composition action can actually produce: its own
/// model guards/constraints/parameters, the exported preconditions/parameters/fields/stages of
/// each cross-domain action it invokes, and the canonical not-found code of its response view.
/// Used to fail closed when a modeled <c>failure</c> mapping names a code that cannot fire.
/// </summary>
internal static class ActionFailureCodeFacts {
    public static IReadOnlySet<string> Collect(
        Domain domain,
        Entity entity,
        Action action,
        DomainView? responseView) {
        var codes = new HashSet<string>(StringComparer.Ordinal);
        var domainName = domain.Name;
        var actionPath = $"{entity.Name}.{action.Name}";
        AddOwnActionCodes(domain, entity, action, actionPath, codes);

        var parameterTypes = action.Parameters.Count > 0
            ? action.Parameters.ToDictionary(parameter => parameter.Name, parameter => parameter.Type.TypeName, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var effect in WalkEffects(action.Effects)) {
            if (effect is not InvokeActionEffect invoke)
                continue;
            if (invoke.TargetRelationship is not { } root)
                continue;
            if (CrossDomainAccess.ResolveRoot(domain, entity, parameterTypes, root, out var target, out _)
                != CrossDomainRootStatus.Resolved)
                continue;
            if (!CrossDomainAccess.TryResolvePublicAction(target, invoke.ActionName, out var contractAction, out _))
                continue;
            AddContractActionCodes(target, contractAction, codes);
        }

        if (responseView is { NotFoundNull: true })
            codes.Add(FailureCodes.ViewNotFound(domainName, responseView.Name));
        return codes;
    }

    private static IEnumerable<Effect> WalkEffects(IEnumerable<Effect> effects) {
        foreach (var effect in effects) {
            yield return effect;
            foreach (var child in effect.Children) {
                if (child is Effect nested) {
                    foreach (var descendant in WalkEffects([nested]))
                        yield return descendant;
                }
            }
        }
    }

    private static void AddOwnActionCodes(
        Domain domain,
        Entity entity,
        Action action,
        string actionPath,
        HashSet<string> codes) {
        var domainName = domain.Name;
        foreach (var policy in action.Policies) {
            if (policy.IsInlineGuard) {
                if (!policy.HasAuthoredName)
                    continue;
                codes.Add(FailureCodes.Element(domainName, actionPath, policy.Name));
                codes.Add(FailureCodes.Element(domainName, actionPath, $"{policy.Name}.{FailureKind.Arithmetic}"));
                continue;
            }
            var name = PolicyNegation.TryGetNegated(policy.Name, out var realName) ? realName : policy.Name;
            codes.Add(FailureCodes.Element(domainName, actionPath, name));
            codes.Add(FailureCodes.At(domainName, $"{entity.Name}.{name}", FailureKind.Arithmetic));
        }
        foreach (var parameter in action.Parameters) {
            if (parameter.Constraints.OfType<OptionalConstraint>().Any())
                continue;
            codes.Add(FailureCodes.Element(domainName, actionPath, $"{parameter.Name}.{FailureKind.Required}"));
        }
        foreach (var property in entity.Properties) {
            var path = $"{entity.Name}.{property.Name}";
            if (!property.Constraints.OfType<OptionalConstraint>().Any())
                codes.Add(FailureCodes.At(domainName, path, FailureKind.Required));
            var isEnum = domain.Types.OfType<EnumType>().Any(type =>
                    string.Equals(type.Name, property.Type.TypeName, StringComparison.Ordinal))
                || domain.ImportedContracts.Any(contract => contract.Enums.Any(type =>
                    string.Equals(type.Name, property.Type.TypeName, StringComparison.Ordinal)));
            if (isEnum)
                codes.Add(FailureCodes.At(domainName, path, FailureKind.Enum));
            foreach (var constraint in property.Constraints) {
                switch (constraint) {
                    case LengthConstraint:
                        codes.Add(FailureCodes.At(domainName, path, FailureKind.Length));
                        break;
                    case RangeConstraint:
                        codes.Add(FailureCodes.At(domainName, path, FailureKind.Range));
                        break;
                    case PatternConstraint or PrefixedConstraint:
                        codes.Add(FailureCodes.At(domainName, path, FailureKind.Pattern));
                        break;
                    case EqualityConstraint:
                        codes.Add(FailureCodes.At(domainName, path, FailureKind.Constraint));
                        break;
                    case UniqueConstraint:
                        codes.Add(FailureCodes.At(domainName, path, FailureKind.Unique));
                        break;
                }
            }
        }
        foreach (var navigation in entity.Navigations) {
            var path = $"{entity.Name}.{navigation.Name}";
            codes.Add(FailureCodes.At(domainName, path, FailureKind.Required));
            codes.Add(FailureCodes.At(domainName, path, FailureKind.Link));
        }
    }

    private static void AddContractActionCodes(
        CrossDomainAccessTarget target,
        ContractEntityAction action,
        HashSet<string> codes) {
        var producer = string.IsNullOrWhiteSpace(target.Contract.SourceIdentifier)
            ? target.Contract.Name
            : target.Contract.SourceIdentifier;
        var actionPath = $"{target.Entity}.{action.Name}";
        foreach (var precondition in action.Preconditions) {
            var name = PolicyNegation.TryGetNegated(precondition.Name, out var realName)
                ? realName
                : precondition.Name;
            codes.Add(FailureCodes.Element(producer, actionPath, name));
            codes.Add(FailureCodes.Element(producer, actionPath, $"{name}.{FailureKind.Arithmetic}"));
        }
        foreach (var parameter in action.Parameters)
            codes.Add(FailureCodes.Element(producer, actionPath, $"{parameter.Name}.{FailureKind.Required}"));
        if (target.Surface is { } surface) {
            foreach (var stage in surface.Stages)
                codes.Add(FailureCodes.Element(producer, actionPath, $"Stage.{stage}"));
            foreach (var field in surface.Fields)
                AddConstraintCodes(producer, $"{target.Entity}.{field.Name}", codes);
            foreach (var key in target.Key.KeyFields)
                AddConstraintCodes(producer, $"{target.Entity}.{key.Name}", codes);
        }
    }

    private static void AddConstraintCodes(string producer, string path, HashSet<string> codes) {
        codes.Add(FailureCodes.At(producer, path, FailureKind.Required));
        codes.Add(FailureCodes.At(producer, path, FailureKind.Enum));
        codes.Add(FailureCodes.At(producer, path, FailureKind.Length));
        codes.Add(FailureCodes.At(producer, path, FailureKind.Range));
        codes.Add(FailureCodes.At(producer, path, FailureKind.Pattern));
        codes.Add(FailureCodes.At(producer, path, FailureKind.Constraint));
        codes.Add(FailureCodes.At(producer, path, FailureKind.Unique));
    }
}
