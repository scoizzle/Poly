using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Interpretation;

using Syntactic = Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Lowering;

// Stored actor rows (#1504 D3/D5): the minimal upsert helpers a generated host calls for a
// profile or principal-snapshot actor. The row is constructed in the entity's own class, so
// the key and claim snapshot stay private-set like every other piece of domain state.
public sealed partial class DomainModuleLowering {
    internal const string ActorNewRowMethod = "__NewStoredRow";
    internal const string ActorRefreshClaimsMethod = "__RefreshClaims";
    internal const string ActorCanCreateRowMethod = "__CanCreateStoredRow";

    private static void AddActorRowMethods(
        Entity entity, Domain domain, INodeMetadataProvider metadata, EntityStructureMetadata esm,
        List<MethodDefinitionNode> methods) {
        if (entity.Actor is not { } actor
            || esm.ActorStorage is not (ActorStorageMode.Profile or ActorStorageMode.PrincipalSnapshot)
            || metadata.GetMetadata<ParameterlessConstructorMetadata>(domain) is null)
            return;

        var principalType = new NamedTypeReference("Principal", "Poly.Runtime");
        var keyType = TypeReference.To(typeof(string));

        var key = new Parameter("key", keyType);
        var principal = new Parameter("principal", principalType);
        var row = new Variable("row");
        var body = new List<Node> {
            new Assignment(row, new New(new NamedTypeReference(entity.Name), [])),
        };
        var claims = DirectRelationshipFacts.GetProperties(domain, entity, metadata)
            .Where(property => actor.ClaimProperties.Contains(property.Name, StringComparer.Ordinal))
            .ToList();
        foreach (var property in DirectRelationshipFacts.GetProperties(domain, entity, metadata)) {
            Node? value = null;
            if (string.Equals(property.Name, actor.PrincipalKeyProperty, StringComparison.Ordinal))
                value = key;
            else if (actor.ClaimProperties.Contains(property.Name, StringComparer.Ordinal))
                value = new NullForgiving(new Invoke(new Member(principal, "Claim"), new Constant(property.Name)));
            if (value is null) {
                var defaultConstraint = property.Constraints.OfType<Poly.DomainModeling.Ontology.Constraints.DefaultValueConstraint>().FirstOrDefault();
                if (defaultConstraint is not null)
                    value = LowerDefaultConstantNode(defaultConstraint, property, domain, metadata);
            }
            if (value is not null)
                body.Add(new Assignment(new Member(row, property.Name), value));
        }
        body.Add(new Return(row));
        methods.Add(new MethodDefinitionNode(
            ActorNewRowMethod,
            new NamedTypeReference(entity.Name),
            [key, principal],
            new Block(body, [row]),
            IsStatic: true,
            AccessModifier: AccessModifier.Internal));

        var refreshPrincipal = new Parameter("principal", principalType);
        var refreshBody = new List<Node>();
        var refreshVariables = new List<Node>();
        for (var i = 0; i < claims.Count; i++) {
            var claim = claims[i];
            var claimValue = new Variable($"__claim{i}");
            refreshVariables.Add(claimValue);
            refreshBody.Add(new Assignment(claimValue,
                new Invoke(new Member(refreshPrincipal, "Claim"), new Constant(claim.Name))));
            refreshBody.Add(new IfStatement(
                new NotEqual(claimValue, new Constant(null)),
                new Block([new Assignment(new Member(new ThisReference(), claim.Name), claimValue)])));
        }
        methods.Add(new MethodDefinitionNode(
            ActorRefreshClaimsMethod,
            new TypeReference("void"),
            [refreshPrincipal],
            new Block(refreshBody, refreshVariables),
            AccessModifier: AccessModifier.Internal));

        var canCreatePrincipal = new Parameter("principal", principalType);
        var canCreateBody = new List<Node>();
        var impossible = false;
        Node? requirement = null;
        foreach (var property in DirectRelationshipFacts.GetProperties(domain, entity, metadata)) {
            if (string.Equals(property.Name, actor.PrincipalKeyProperty, StringComparison.Ordinal)
                || !EntityStructureAnalyzer.IsRequired(property))
                continue;
            if (actor.ClaimProperties.Contains(property.Name, StringComparer.Ordinal)) {
                Node hasClaim = new NotEqual(
                    new Invoke(new Member(canCreatePrincipal, "Claim"), new Constant(property.Name)),
                    new Constant(null));
                requirement = requirement is null ? hasClaim : new Syntactic.And(requirement, hasClaim);
                continue;
            }
            var defaultConstraint = property.Constraints
                .OfType<Poly.DomainModeling.Ontology.Constraints.DefaultValueConstraint>()
                .FirstOrDefault();
            if (defaultConstraint is null
                || LowerDefaultConstantNode(defaultConstraint, property, domain, metadata) is null)
                impossible = true;
        }
        if (impossible)
            canCreateBody.Add(new Return(new Constant(false)));
        else if (requirement is null)
            canCreateBody.Add(new Return(new Constant(true)));
        else
            canCreateBody.Add(new Return(requirement));
        methods.Add(new MethodDefinitionNode(
            ActorCanCreateRowMethod,
            TypeReference.To(typeof(bool)),
            [canCreatePrincipal],
            new Block(canCreateBody),
            IsStatic: true,
            AccessModifier: AccessModifier.Internal));
    }
}
