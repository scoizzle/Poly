using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

using AccessModifier = Poly.Introspection.AccessModifier;
using Syntactic = Poly.AbstractSyntax.Nodes;
using ValueType = Poly.DomainModeling.Ontology.ValueType;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Lowering;

// Properties: property/field emission, value-type shapes, and property default lowering.
public sealed partial class DomainModuleLowering {
    internal static TypeDefinitionNode BuildValueTypeTypeDef(
        ValueType valueType, Domain domain, INodeMetadataProvider metadata, AccessModifier access) {
        var props = new List<PropertyDefinitionNode>();
        var members = ContractValueShape.Members(valueType, name => TryResolveEnumType(domain, metadata, name, out _));
        foreach (var member in members) {
            var prop = valueType.Properties.First(candidate =>
                string.Equals(candidate.Name, member.DomainName, StringComparison.Ordinal));
            var propRef = MapDomainTypeRef(prop.Type, domain, metadata);
            // A value member is required unless it is marked optional, and the DSL marks none
            // optional. An enum is a CLR value type with no way to carry absence, so the printed
            // record declares it nullable and the action-boundary guard enforces requiredness,
            // the way Create's nullable slot parameter does. The shape (member name, enum
            // nullability) comes from the shared contract shape so workspace Contracts and local
            // scaffolding cannot drift.
            if (member.IsEnum)
                propRef = new OptionalTypeReference(propRef);
            props.Add(new PropertyDefinitionNode(
                member.DomainName, propRef,
                Getter: new PropertyGetterDefinitionNode(),
                // An empty initializer node requests the `init` accessor without a `= ...` value.
                Initializer: new Syntactic.PropertyInitializerDefinitionNode())
            {
                // #1563: a value member is required rather than `= default!`, so an omission is a
                // compile-time error and a reflection/default-constructed record still carries null
                // for the action-boundary guard to refuse (never a silent 0 / "" value).
                IsRequired = !prop.Constraints.OfType<OptionalConstraint>().Any(),
            });
        }
        return new TypeDefinitionNode(
            valueType.Name,
            Properties: props,
            Form: Poly.AbstractSyntax.Nodes.TypeDeclarationForm.Record,
            Semantics: Syntactic.TypeDefinitionSemantics.ImmutableValue,
            AccessModifier: access
        );
    }

    /// <summary>
    /// True when the mapped CLR type is a non-nullable reference type (<c>Text → string</c> and
    /// <c>Binary → byte[]</c>, or a value-type record member), which the parameterless
    /// EF-materialization ctor leaves unset and would otherwise raise CS8618.
    /// </summary>
    private static bool IsNonNullableReferenceScalar(
        Node propRef, Property property, Domain domain, INodeMetadataProvider metadata) {
        if (propRef is TypeDefinitionReference stated
            && Poly.DomainModeling.Meaning.DomainTypeSystem.WordOf(stated.TypeDefinition) is "Text" or "Binary")
            return true;
        if (propRef is OptionalTypeReference)
            return false;
        if (metadata.GetTypeLookup(domain)?.Types.TryGetValue(property.Type.TypeName, out var resolved) == true
            && resolved is ValueType)
            return true;
        return false;
    }

    private static bool IsDomainValueType(Domain domain, string typeName) =>
        domain.Types.OfType<ValueType>().Any(v =>
            string.Equals(v.Name, typeName, StringComparison.Ordinal));

    /// <summary>
    /// Lowers a <see cref="DefaultValueConstraint"/> to its C# constant/enum node,
    /// used as an optional-parameter default on the Create/CreateNav/ctor signatures.
    /// Returns null for runtime defaults (now/today/guid) — those use a
    /// <c>T? = null</c> sentinel and a <c>?? &lt;runtime&gt;</c> coalesce in the ctor
    /// body. Shared with the create-in call site so signature and call stay in lockstep.
    /// </summary>
    internal static Node? LowerDefaultConstantNode(
        DefaultValueConstraint defaultValue,
        Property prop,
        Domain domain,
        INodeMetadataProvider metadata) {
        if (defaultValue.Expression is Literal lit) {
            // A Decimal property's literal default becomes a Decimal constant, so the
            // VM's range guard compares Decimal to Decimal (#511). The arm is local
            // because this function's inputs are (domain, metadata) only.
            if (TargetTypeAdapter.IsDecimal(domain, prop.Type.TypeName)) {
                switch (lit.Value) {
                    case long integral:
                        return new Constant((decimal)integral);
                    case int narrow:
                        return new Constant((decimal)narrow);
                }
            }
            return new Constant(lit.Value);
        }
        if (defaultValue.Expression is PropertyAccess pa) {
            if (TryResolveEnumType(domain, metadata, prop.Type.TypeName, out var enumType)
                && enumType is not null
                && enumType.MemberNames.Contains(pa.Name, StringComparer.Ordinal)) {
                return new Member(new NamedTypeReference(enumType.Name), pa.Name);
            }
            // Non-keyword, non-enum-member PropertyAccess default cannot be lowered —
            // fail loud instead of silently dropping the constraint (which would turn
            // the property into a required Create parameter).
            throw new NotSupportedException(
                $"default({pa.Name}) on property '{prop.Name}' (type '{prop.Type.TypeName}') cannot be lowered: " +
                $"'{pa.Name}' is not a member of an enum that '{prop.Name}' is typed with.");
        }
        return null;
    }

    /// <summary>
    /// Emits the scalar property definitions in declaration order. The constructor and
    /// <c>Create</c> slots are built from <see cref="EntityStructureMetadata.CreateSlots"/>
    /// in <c>AddCreateFactory</c>.
    /// </summary>
    private static void AddEntityProperties(
        Entity entity, Domain domain, INodeMetadataProvider metadata,
        EntityStructureMetadata esm, List<PropertyDefinitionNode> props) {
        foreach (var prop in DirectRelationshipFacts.GetProperties(domain, entity, metadata)) {
            var propRef = MapDomainTypeRef(prop.Type, domain, metadata);
            // Requiredness is the published fact: required is the default, `optional`
            // is its opt-out. No constraint re-scan decides nullability.
            var isRequired = esm.RequiredPropertyNames.Contains(prop.Name);
            var propertyType = isRequired ? propRef : new OptionalTypeReference(propRef);
            var isDomainValue = IsDomainValueType(domain, prop.Type.TypeName);
            List<Node>? constraints = null;
            if (isRequired)
                constraints = [new Constant("required")];

            // CS8618: the parameterless materialization ctor does not assign
            // reference properties. Text uses `default!`. A required domain value record
            // is default-constructed so a missing initializer is still non-null.
            Syntactic.PropertyInitializerDefinitionNode? initializer = null;
            if (IsNonNullableReferenceScalar(propertyType, prop, domain, metadata))
                initializer = new Syntactic.PropertyInitializerDefinitionNode(
                    new Syntactic.NullForgiving(new Syntactic.Default()));
            else if (isDomainValue && isRequired)
                initializer = new Syntactic.PropertyInitializerDefinitionNode(new New(propRef));

            props.Add(new PropertyDefinitionNode(
                prop.Name, propertyType,
                Getter: new PropertyGetterDefinitionNode(),
                // private set — domain state changes only through the Create factory /
                // action effects (no same-assembly backdoor mutability).
                Setter: new PropertySetterDefinitionNode(
                    AccessModifier: AccessModifier.Private),
                Initializer: initializer,
                Constraints: constraints
            ));
        }
    }
}