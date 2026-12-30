using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;

using Action = Poly.DomainModeling.Ontology.Action;
using ValueType = Poly.DomainModeling.Ontology.ValueType;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// The one rule that maps DSL <see cref="Visibility"/> to C# access (Q13, #659): an entity, value type or
/// action is <c>public</c> iff it is marked <c>public</c>, otherwise <c>internal</c>. Enums carry no mark and
/// stay public; a stage enum follows its entity. A member of a public type whose signature names an internal
/// domain type is demoted to <c>internal</c> (<see cref="Demote"/>). <see cref="ForInfrastructure"/> is the
/// host clamp: L-22's minimal seam, which P-17 replaces with the final host shape.
/// </summary>
public static class DomainAccess {
    /// <summary>True when this domain is a generated workspace project whose host/owning service references it.</summary>
    public static bool WorkspaceDomainApi(Domain domain) =>
        RuntimeAnalysisCache.BoundSession(domain)?.Options.WorkspaceDomainApi == true;

    internal static AccessModifier ForEntity(Domain domain, Entity entity) =>
        WorkspaceDomainApi(domain) ? AccessModifier.Public : Of(entity.Visibility);

    internal static AccessModifier ForValue(Domain domain, ValueType valueType) =>
        WorkspaceDomainApi(domain) ? AccessModifier.Public : Of(valueType.Visibility);

    internal static AccessModifier ForNamed(Domain domain, NamedConstrainedType namedType) =>
        WorkspaceDomainApi(domain) ? AccessModifier.Public : Of(namedType.Visibility);

    internal static AccessModifier ForAction(Domain domain, Action action) =>
        WorkspaceDomainApi(domain) ? AccessModifier.Public : Of(action.Visibility);

    /// <summary>A type the host generates (DbContext, DTOs): internal iff any named domain type is internal.</summary>
    public static AccessModifier ForInfrastructure(Domain domain, IEnumerable<string> domainTypeNames) {
        if (WorkspaceDomainApi(domain))
            return AccessModifier.Public;
        var names = domainTypeNames.ToHashSet(StringComparer.Ordinal);
        return domain.Types.Any(t => names.Contains(t.Name) && IsInternal(t))
            ? AccessModifier.Internal
            : AccessModifier.Public;
    }

    /// <summary>Internal when any of the types is (or wraps) an internal domain entity or value type.</summary>
    internal static AccessModifier Demote(AccessModifier declared, Domain domain, params Node?[] types) =>
        declared == AccessModifier.Public
        && !WorkspaceDomainApi(domain)
        && types.Any(t => t is not null && ExposesInternal(t, domain))
            ? AccessModifier.Internal
            : declared;

    /// <summary>The post-load subscription hook: public in a workspace domain project, internal in a single domain.</summary>
    internal static AccessModifier ForDomainHook(Domain domain) =>
        WorkspaceDomainApi(domain) ? AccessModifier.Public : AccessModifier.Internal;

    /// <summary>
    /// A navigation stays <c>public</c> on every owner but a public one, where it is <c>internal</c> when its
    /// target is not public (L-22b): the public surface stays closed, and the pack maps the navigation explicitly.
    /// A workspace domain project exposes its whole domain API publicly.
    /// </summary>
    public static AccessModifier NavigationAccess(Entity owner, Node target, Domain domain) =>
        WorkspaceDomainApi(domain) || ForEntity(domain, owner) != AccessModifier.Public
            ? AccessModifier.Public
            : Demote(AccessModifier.Public, domain, target);

    internal static bool ExposesInternal(Node type, Domain domain) => type switch {
        NamedTypeReference named =>
            domain.Types.Any(t => t.Name == named.TypeName && IsInternal(t))
            || (named.TypeArguments?.Any(a => ExposesInternal(a, domain)) ?? false),
        OptionalTypeReference optional => ExposesInternal(optional.InnerType, domain),
        _ => false,
    };

    private static bool IsInternal(DomainType type) => type switch {
        Entity entity => entity.Visibility != Visibility.Public,
        ValueType valueType => valueType.Visibility != Visibility.Public,
        _ => false,
    };

    private static AccessModifier Of(Visibility visibility) =>
        visibility == Visibility.Public ? AccessModifier.Public : AccessModifier.Internal;
}