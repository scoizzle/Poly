using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.Interpretation;

using AccessModifier = Poly.Introspection.AccessModifier;
using Syntactic = Poly.AbstractSyntax.Nodes;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Runtime.Support;

namespace Poly.DomainModeling.Lowering;

// Invariants: policy methods, unique-property invariants, and entity-level guard methods.
public sealed partial class DomainModuleLowering {
    /// <summary>
    /// Assign of a unique property calls <c>this.EnsureUnique</c>. The same value
    /// already on this instance is Success. A different value fails closed: this method holds
    /// no storage port. It is private because no printed module calls it: the storage library
    /// rewrites every EnsureUnique-then-assign into <c>db.Exists</c>
    /// on the <c>IStoragePort</c> the action receives, and a document whose <c>uses</c> names no
    /// library that compiles <c>unique</c> is DMLIB001. It stays as the fail-closed body the
    /// lowering shape names, never as API a caller could reach (#524).
    /// </summary>
    private static MethodDefinitionNode EnsureUniqueAssignMethod(
        Entity entity, Domain domain, INodeMetadataProvider metadata) {
        var propertyName = new Parameter("propertyName", TypeReference.To(typeof(string)));
        var value = new Parameter("value", StoreJobObjectType());
        var nodes = new List<Node> {
            new IfStatement(
                new Equal(value, new Constant(null)),
                new Block([DomainResultSuccess()]))
        };
        foreach (var prop in DirectRelationshipFacts.GetProperties(domain, entity, metadata)) {
            if (!prop.Constraints.OfType<UniqueConstraint>().Any())
                continue;
            nodes.Add(new IfStatement(
                new Syntactic.And(
                    new Equal(propertyName, new Constant(prop.Name)),
                    new Invoke(
                        new Member(TypeReference.To(typeof(object)), "Equals"),
                        new Member(new ThisReference(), prop.Name),
                        value)),
                new Block([DomainResultSuccess()])));
        }
        nodes.Add(FailureLowering.Return(new NamedTypeReference("DomainResult"), new FailureLowering.Spec(
            FailureKind.Constraint, new Constant("A unique assign needs the storage port."), entity.Name)));
        return new MethodDefinitionNode(
            "EnsureUnique",
            new NamedTypeReference("DomainResult"),
            Parameters: [propertyName, value],
            Body: new Block(nodes),
            AccessModifier: AccessModifier.Private);
    }

    private static Return DomainResultSuccess() =>
        new(new Invoke(new Member(new NamedTypeReference("DomainResult"), "Success")));

    /// <summary>The internal result-typed policy evaluator; <c>__</c> is the reserved generated surface.</summary>
    internal const string PolicyResultPrefix = "__ResultOf";

    internal static string PolicyResultMethodName(string policyName) => PolicyResultPrefix + policyName;

    internal static Node BoolResultType() =>
        new NamedTypeReference("DomainResult", TypeArguments: [TypeReference.To(typeof(bool))]);

    /// <summary>
    /// Emits one bool method per entity, stage, and action policy. A require copy
    /// (same expression instance as the definition) and a <c>not_</c> use do not emit a
    /// second method; any other name clash throws (analysis reports it first).
    /// </summary>
    private static void AddPolicyMethods(
        Entity entity, Domain domain, INodeMetadataProvider metadata,
        List<MethodDefinitionNode> methods,
        Dictionary<(string Entity, string Policy), Node>? policyBodies,
        LoweringProvenance? provenance = null,
        QuantifierHelperSink? quantifierHelpers = null) {
        // ── Policies as bool methods ──────────────────────────────
        // One unqualified method per policy name. Entity, stage, and action-local
        // definitions share that namespace with the action methods. A require copy
        // (same expression instance as the definition) and a not_ use do not emit a
        // second method, whether the require sits on a stage or an action. Any other
        // name clash throws (analysis reports it first).
        var definedPolicies = new Dictionary<string, Policy>(StringComparer.Ordinal);
        var helperSink = quantifierHelpers ?? new QuantifierHelperSink();
        void AddPolicyMethod(Policy policy) {
            if (policy.IsInlineGuard)
                throw new InvalidOperationException(
                    $"Inline guard '{policy.Name}' on entity '{entity.Name}' is lowered into its action body, not as a policy method.");
            if (methods.Exists(m => string.Equals(m.Name, policy.Name, StringComparison.Ordinal)))
                throw new InvalidOperationException(
                    $"Policy '{policy.Name}' is already defined on entity '{entity.Name}'.");
            definedPolicies.Add(policy.Name, policy);
            var body = LowerExpressionToMethodBody(policy.Expression, entity, domain, analysis: metadata);
            if (body is not null)
                policyBodies?.Add((entity.Name, policy.Name), body);
            var policyPath = LoweringSourceLocations.Path(domain, policy);
            var policyLocation = LoweringSourceLocations.ForPolicy(policy);
            // #1591: an infallible policy (no arithmetic or fallible nested comparison) needs no
            // result-typed wrapper; the bool method is one readable expression (quantifiers stay
            // extracted into shared helpers). Guards call the bool method directly.
            if (IsInfalliblePolicy(entity, policy, domain, metadata)) {
                var directNode = LowerExpressionToMethodBody(
                    policy.Expression, entity, domain, metadata, helperSink, policy.Name);
                var directBody = directNode as Block ?? new Block(directNode is null ? [] : [directNode]);
                methods.Add(new MethodDefinitionNode(
                    policy.Name,
                    TypeReference.To(typeof(bool)),
                    Body: directBody,
                    AccessModifier: AccessModifier.Public));
                provenance?.AddMethod(entity.Name, policy.Name, policyPath, policyLocation);
                provenance?.AnchorSubtree(directBody, policyPath, policyLocation);
                return;
            }
            // #1549: the internal result-typed body is the one evaluation that can distinguish a
            // satisfied predicate from an arithmetic failure. Guards and expression policy references
            // call it and propagate FailureKind.Arithmetic; the public bool method keeps the documented
            // predicate answer (false when the predicate cannot be evaluated) without throwing.
            var resultMethodName = PolicyResultMethodName(policy.Name);
            var resultBody = LowerPolicyResultToMethodBody(
                policy.Expression, entity, domain, metadata, policy.Name, helperSink);
            methods.Add(new MethodDefinitionNode(
                resultMethodName,
                BoolResultType(),
                Body: resultBody,
                AccessModifier: AccessModifier.Internal));
            var resultVar = new Variable("result");
            var boolBody = new Block([
                new Assignment(resultVar, new Invoke(new Member(new ThisReference(), resultMethodName))),
                new Return(new Syntactic.And(
                    new Member(resultVar, "IsSuccess"),
                    new Member(resultVar, "Value")))
            ], [resultVar]);
            methods.Add(new MethodDefinitionNode(
                policy.Name,
                TypeReference.To(typeof(bool)),
                Body: boolBody,
                AccessModifier: AccessModifier.Public
            ));
            provenance?.AddMethod(entity.Name, resultMethodName, policyPath, policyLocation);
            provenance?.AnchorSubtree(resultBody, policyPath, policyLocation);
            provenance?.AddMethod(entity.Name, policy.Name, policyPath, policyLocation);
            provenance?.AnchorSubtree(boolBody, policyPath, policyLocation);
        }

        bool IsRequireUse(Policy policy) =>
            policy.IsInlineGuard
            || PolicyNegation.IsMarker(policy)
            || (definedPolicies.TryGetValue(policy.Name, out var existing)
                && ReferenceEquals(existing.Expression, policy.Expression));

        foreach (var policy in entity.Policies)
            AddPolicyMethod(policy);
        foreach (var stage in entity.Stages)
            foreach (var policy in stage.Policies)
                if (!IsRequireUse(policy))
                    AddPolicyMethod(policy);
        foreach (var action in entity.Actions.Concat(entity.Stages.SelectMany(s => s.Actions)))
            foreach (var policy in action.Policies)
                if (!IsRequireUse(policy))
                    AddPolicyMethod(policy);
        if (quantifierHelpers is null)
            methods.AddRange(helperSink.Methods);
    }
    // ── Declared entity keys ────────────────────────────────────────────────

    /// <summary>
    /// The declared <c>key(...)</c> members that map to scalar entity properties, in key order.
    /// Null when the entity has no declared key or when a key member is a navigation or value
    /// type (the storage mapping does not make a column key for it).
    /// </summary>
    internal static IReadOnlyList<Property>? DeclaredKeyProperties(
        Entity entity, Domain domain, INodeMetadataProvider? analysis = null) {
        if (entity.KeyProperties.Count == 0)
            return null;
        var properties = new List<Property>(entity.KeyProperties.Count);
        foreach (var name in entity.KeyProperties) {
            if (!DirectRelationshipFacts.TryGetProperty(domain, entity, name, analysis, out var property))
                return null;
            if (domain.Types.OfType<Entity>().Any(candidate =>
                    string.Equals(candidate.Name, property.Type.TypeName, StringComparison.Ordinal))
                || domain.Types.OfType<Poly.DomainModeling.Ontology.ValueType>().Any(candidate =>
                    string.Equals(candidate.Name, property.Type.TypeName, StringComparison.Ordinal)))
                return null;
            properties.Add(property);
        }
        return properties;
    }

    /// <summary>
    /// True when the session lowering this domain carries a storage constraint compiler (the
    /// library that maps <c>unique</c> to the storage port). Declared-key guards are lowered only
    /// for storage-backed domains, exactly as unique property guards are.
    /// </summary>
    internal static bool DeclaredKeyStorageBacked(Domain domain) {
        var session = RuntimeAnalysisCache.BoundSession(domain) ?? RuntimeAnalysisCache.Session(domain);
        return session.ConstraintCompilers.Any(compiler => compiler.Applies(new UniqueConstraint()));
    }

    /// <summary>The failure text a duplicate declared key produces, matching the handler's save-time mapping.</summary>
    internal static string DeclaredKeyViolation(string entity, IReadOnlyList<string> keyNames) =>
        $"Unique constraint violated: '{string.Join(", ", keyNames)}' value is already used on another '{entity}'.";

    /// <summary>The element path a declared-key failure reports: single key at Entity.Property, composite at Entity.</summary>
    internal static string DeclaredKeyPath(string entity, IReadOnlyList<string> keyNames) =>
        keyNames.Count == 1 ? $"{entity}.{keyNames[0]}" : entity;

    /// <summary>
    /// Contributed guards for declared <c>key(...)</c> designations on storage-backed domains: the
    /// create factory checks the key through <c>IStoragePort</c> before construction (single keys
    /// through <c>Exists</c>, composite keys through <c>ExistsKey</c>), and every method whose body
    /// already carries a key-assignment guard receives the threaded storage port parameter.
    /// </summary>
    internal static IReadOnlyList<MethodContribution> DeclaredKeyContributions(
        IReadOnlyList<TypeDefinitionNode> module, Domain domain) {
        if (!DeclaredKeyStorageBacked(domain))
            return [];
        var contributions = new List<MethodContribution>();
        var portType = new NamedTypeReference("Poly.Runtime.IStoragePort");
        foreach (var entity in domain.Types.OfType<Entity>().OrderBy(candidate => candidate.Name, StringComparer.Ordinal)) {
            var keyProperties = DeclaredKeyProperties(entity, domain);
            if (keyProperties is null || keyProperties.Count == 0)
                continue;
            var type = module.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, entity.Name, StringComparison.Ordinal));
            if (type is null)
                continue;
            var keyNames = keyProperties.Select(static property => property.Name).ToList();
            var createMethods = new List<string>();
            var methods = type.Methods ?? [];
            var bodyOfCreate = ActionBodyPrefix + "Create";
            if (methods.Any(method => string.Equals(method.Name, bodyOfCreate, StringComparison.Ordinal)))
                createMethods.Add(bodyOfCreate);
            else if (methods.Any(method => string.Equals(method.Name, "Create", StringComparison.Ordinal)))
                createMethods.Add("Create");
            if (methods.Any(method => string.Equals(method.Name, ActionStateCreateMethodName, StringComparison.Ordinal)))
                createMethods.Add(ActionStateCreateMethodName);

            // A single declared key whose property already carries an explicit unique constraint emits
            // the storage unique guard (ExistsWith{Property}); the declared-key probe would repeat the
            // same synchronous Any query on every create.
            if (keyProperties.Count == 1
                && !IsPolyMintedKeyProperty(keyProperties[0])
                && keyProperties[0].Constraints.OfType<UniqueConstraint>().Any())
                continue;

            foreach (var methodName in createMethods) {
                var method = methods.First(candidate =>
                    string.Equals(candidate.Name, methodName, StringComparison.Ordinal));
                var guard = DeclaredKeyCreateGuard(entity, keyProperties, type, method, domain, portType, keyNames);
                if (guard is null)
                    continue;
                contributions.Add(new MethodContribution(
                    "storage.key",
                    entity.Name,
                    methodName,
                    ContributionPlacement.BeforeConstruction,
                    [new ContributedParameter("db", portType, ThreadToCallers: true)],
                    Statements: [guard],
                    Provenance: $"{entity.Name}.{methodName} declared key({"(" + string.Join(", ", keyNames) + ")"})"));
            }

            foreach (var method in methods) {
                if (createMethods.Contains(method.Name, StringComparer.Ordinal))
                    continue;
                if (method.Body is null || !UsesStoragePortParameter(method.Body))
                    continue;
                contributions.Add(new MethodContribution(
                    "storage.key",
                    entity.Name,
                    method.Name,
                    ContributionPlacement.Start,
                    [new ContributedParameter("db", portType, ThreadToCallers: true)],
                    Provenance: $"{entity.Name}.{method.Name} declared key assignment"));
            }
        }
        return contributions;
    }

    /// <summary>A create-minted key component (prefixed or default(Guid)) cannot collide; match unique lowering.</summary>
    private static bool IsPolyMintedKeyProperty(Property property) =>
        property.Constraints.Any(static c => c is PrefixedConstraint)
        || (property.Type.TypeName is "Text" or "String" or "Uuid" or "Guid"
            && property.Constraints.OfType<DefaultValueConstraint>()
                .Any(static c => c.Expression is PropertyAccess { Name: "Guid" }));

    private static Node? DeclaredKeyCreateGuard(
        Entity entity,
        IReadOnlyList<Property> keyProperties,
        TypeDefinitionNode type,
        MethodDefinitionNode method,
        Domain domain,
        Node portType,
        IReadOnlyList<string> keyNames) {
        if (keyProperties.Any(IsPolyMintedKeyProperty))
            return null;
        var canonicalValues = new List<Node>(keyProperties.Count);
        var presence = new List<Node>();
        for (var i = 0; i < keyProperties.Count; i++) {
            var property = keyProperties[i];
            var camel = DomainTypeMapping.ToCamelCase(property.Name);
            var slotKind = EntityStructureAnalyzer.SlotKindFor(property);
            Node value;
            if (slotKind is CreateSlotKind.Optional or CreateSlotKind.Required) {
                var parameter = method.Parameters?.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, camel, StringComparison.Ordinal))
                    ?? throw new InvalidOperationException(
                        $"Declared key property '{entity.Name}.{property.Name}' has no Create parameter on '{method.Name}'.");
                value = parameter;
                if (slotKind == CreateSlotKind.Optional)
                    presence.Add(new NotEqual(parameter, new Constant(null)));
            }
            else {
                value = new Variable(EffectiveLocalName(property.Name));
            }
            var propertyDef = type.Properties?.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, property.Name, StringComparison.Ordinal))
                ?? throw new InvalidOperationException(
                    $"Declared key property '{entity.Name}.{property.Name}' is missing from the lowered module.");
            var typeNode = UnwrapType(propertyDef.MemberType);
            canonicalValues.Add(DeclaredKeyCanonicalValue(
                value, typeNode,
                RuntimeAnalysisCache.ResolveClrType(domain, property.Type.TypeName),
                domain.Types.OfType<EnumType>().Any(candidate =>
                    string.Equals(candidate.Name, property.Type.TypeName, StringComparison.Ordinal))));
        }
        var db = new Parameter("db", portType);
        var probe = DeclaredKeyProbeFor(
            domain, entity, keyNames, canonicalValues, db, names: null);
        var failure = FailureLowering.Call(new FailureLowering.Spec(
            FailureKind.Unique,
            new Constant(DeclaredKeyViolation(entity.Name, keyNames)),
            DeclaredKeyPath(entity.Name, keyNames)));
        var resultType = new NamedTypeReference("DomainResult",
            TypeArguments: [new NamedTypeReference(entity.Name)]);
        Node guard = new IfStatement(
            probe.Call,
            new Block([new Return(new Invoke(new Member(resultType, "Failure"), failure))]));
        if (presence.Count > 0) {
            Node condition = presence[0];
            for (var i = 1; i < presence.Count; i++)
                condition = new Syntactic.And(condition, presence[i]);
            guard = new IfStatement(condition, new Block([guard]));
        }
        if (probe.Prelude.Count == 0)
            return guard;
        return new Block([.. probe.Prelude, guard], [.. probe.Variables]);
    }

    internal sealed record DeclaredKeyProbe(
        Node Call, IReadOnlyList<Node> Prelude, IReadOnlyList<Node> Variables);

    /// <summary>
    /// The port probe for one declared key: a single-column key keeps the existing
    /// <c>Exists(entity, property, value)</c> contract; a composite key uses
    /// <c>ExistsKey(entity, properties, values)</c>, with its two lists built explicitly
    /// (no target-typed collection expression argument the VM's overload resolution cannot bind).
    /// </summary>
    internal static DeclaredKeyProbe DeclaredKeyProbeFor(
        Domain domain,
        Entity entity,
        IReadOnlyList<string> keyNames,
        IReadOnlyList<Node> canonicalValues,
        Node db,
        LocalNames? names) {
        var qualified = string.IsNullOrEmpty(domain.Name) ? entity.Name : $"{domain.Name}.{entity.Name}";
        if (keyNames.Count == 1) {
            return new DeclaredKeyProbe(
                new Invoke(new Member(db, "Exists"),
                    new Constant(qualified), new Constant(keyNames[0]), canonicalValues[0]),
                [], []);
        }
        var listType = new NamedTypeReference("List",
            TypeArguments: [TypeReference.To(typeof(string))]);
        var propertiesVar = names is null ? new Variable("__keyProperties") : names.Next("keyProperties");
        var valuesVar = names is null ? new Variable("__keyValues") : names.Next("keyValues");
        var prelude = new List<Node> {
            new Assignment(propertiesVar, new New(listType)),
        };
        foreach (var name in keyNames)
            prelude.Add(new Invoke(new Member(propertiesVar, "Add"), new Constant(name)));
        prelude.Add(new Assignment(valuesVar, new New(listType)));
        foreach (var value in canonicalValues)
            prelude.Add(new Invoke(new Member(valuesVar, "Add"), value));
        var call = new Invoke(new Member(db, "ExistsKey"),
            new Constant(qualified), propertiesVar, valuesVar);
        return new DeclaredKeyProbe(call, prelude, [propertiesVar, valuesVar]);
    }

    /// <summary>A cast-free canonical key text for <paramref name="value"/>, matching the generated DbContext's parser.</summary>
    internal static Node DeclaredKeyCanonicalValue(
        Node value, Node typeNode, Type? clrType, bool isEnum) {
        if (clrType == typeof(string)
            || (clrType is null && typeNode is NamedTypeReference { TypeName: "Text" or "String" }))
            return value;
        var invariant = new Member(new TypeReference("System.Globalization.CultureInfo"), "InvariantCulture");
        if (isEnum)
            return new Invoke(new Member(new TypeReference("System.Convert"), "ToString"),
                new TypeCast(value, new NamedTypeReference(EnumTypeName(typeNode, value))), invariant);
        if (clrType == typeof(DateTime))
            return new Invoke(new Member(new TypeCast(value, TypeReference.To(typeof(DateTime))), "ToString"),
                new Constant("O"), invariant);
        if (clrType == typeof(DateOnly))
            return new Invoke(new Member(new TypeCast(value, TypeReference.To(typeof(DateOnly))), "ToString"),
                new Constant("O"), invariant);
        if (clrType == typeof(TimeOnly))
            return new Invoke(new Member(new TypeCast(value, TypeReference.To(typeof(TimeOnly))), "ToString"),
                new Constant("O"), invariant);
        if (clrType == typeof(TimeSpan))
            return new Invoke(new Member(new TypeCast(value, TypeReference.To(typeof(TimeSpan))), "ToString"),
                new Constant("c"), invariant);
        if (clrType == typeof(byte[]))
            return new Invoke(
                new Member(new TypeReference("System.Convert"), "ToBase64String"),
                new TypeCast(value, TypeReference.To(typeof(byte[]))));
        return new Invoke(
            new Member(new TypeReference("System.Convert"), "ToString"),
            new TypeCast(value, typeNode), invariant);

        static string EnumTypeName(Node typeNode, Node value) => typeNode switch {
            NamedTypeReference named => named.TypeName,
            TypeDefinitionReference definition => definition.TypeDefinition.Name,
            _ => throw new InvalidOperationException("An enum key value needs a named enum type."),
        };
    }

    private static Node UnwrapType(Node type) =>
        type is OptionalTypeReference optional ? optional.InnerType : type;

    private static bool UsesStoragePortParameter(Node node) {
        if (node is Member { Value: Parameter parameter } && RuntimeSupport.IsStoragePort(parameter.TypeReference))
            return true;
        foreach (var child in node.Children) {
            if (UsesStoragePortParameter(child))
                return true;
        }
        return false;
    }

}