using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Interpretation;

using Action = Poly.DomainModeling.Ontology.Action;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// Shared rule constants for named constrained types and property references (#1807).
/// One internal static class per named type / referenced source property carries the effective
/// value bounds as consts so generated guards, HTTP DTO attributes and EF configuration read the
/// same values instead of repeating magic numbers. Authored plain primitives keep their literal
/// output; only declarations whose effective contract comes through a named type or reference use
/// these constants.
/// </summary>
public static class ConstraintRules {
    public const string MinLengthField = "MinLength";
    public const string MaxLengthField = "MaxLength";
    public const string MinimumField = "Minimum";
    public const string MaximumField = "Maximum";
    public const string PatternFieldPrefix = "Pattern";
    public const string MatchPatternFieldPrefix = "MatchPattern";
    public const string EqualsFieldPrefix = "EqualsValue";

    public static string PatternField(int index) =>
        index == 0 ? PatternFieldPrefix : PatternFieldPrefix + (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static string MatchPatternField(int index) =>
        index == 0 ? MatchPatternFieldPrefix : MatchPatternFieldPrefix + (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static string EqualsField(int index) =>
        index == 0 ? EqualsFieldPrefix : EqualsFieldPrefix + (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// The pattern text for a generated DTO <c>[RegularExpression]</c>. DataAnnotations requires a
    /// full-string match while the domain and JSON Schema match anywhere in the value; a pattern
    /// not anchored at both ends is wrapped to preserve search semantics, with a trailing unescaped
    /// <c>$</c> rewritten to absolute end (matching <see cref="PatternSemantics"/>).
    /// </summary>
    /// <summary>The authored pattern with the shared absolute-end anchor meaning used by guards and hosts.</summary>
    public static string DomainPattern(string pattern) {
        ArgumentNullException.ThrowIfNull(pattern);
        return PatternSemantics.EndAnchored(pattern);
    }

    public static string RegularExpressionAttributePattern(string pattern) {
        ArgumentNullException.ThrowIfNull(pattern);
        if (IsStartAnchored(pattern) && IsEndAnchored(pattern) && !HasTopLevelAlternation(pattern))
            return pattern;
        return "[\\s\\S]*(?:" + PatternSemantics.EndAnchored(pattern) + ")[\\s\\S]*";
    }

    private static bool IsStartAnchored(string pattern) =>
        pattern.StartsWith('^') || pattern.StartsWith("\\A", StringComparison.Ordinal);

    private static bool IsEndAnchored(string pattern) {
        if (pattern.Length == 0)
            return false;
        if (pattern[^1] == '$')
            return BackslashRunBefore(pattern, pattern.Length - 1) % 2 == 0;
        if (pattern.Length >= 2 && pattern[^1] == 'z')
            return BackslashRunBefore(pattern, pattern.Length - 1) % 2 == 1;
        return false;
    }

    /// <summary>"^a|b$" anchors only its branches; a top-level alternation is never fully anchored.</summary>
    private static bool HasTopLevelAlternation(string pattern) {
        var depth = 0;
        var inClass = false;
        for (var i = 0; i < pattern.Length; i++) {
            var character = pattern[i];
            if (character == '\\') {
                i++;
                continue;
            }
            if (inClass) {
                if (character == ']')
                    inClass = false;
                continue;
            }
            if (character == '[') {
                inClass = true;
                continue;
            }
            if (character == '(') {
                depth++;
                continue;
            }
            if (character == ')') {
                if (depth > 0)
                    depth--;
                continue;
            }
            if (character == '|' && depth == 0)
                return true;
        }
        return false;
    }

    private static int BackslashRunBefore(string pattern, int index) {
        var count = 0;
        for (var i = index - 1; i >= 0 && pattern[i] == '\\'; i--)
            count++;
        return count;
    }

    /// <summary>True when the reference names a locally declared named constrained type (which emits a record struct).</summary>
    public static bool IsLocalNamedType(Domain domain, DomainTypeReference type) =>
        type.NamedType is { } name
        && domain.Types.OfType<NamedConstrainedType>().Any(candidate =>
            string.Equals(candidate.Name, name, StringComparison.Ordinal));

    /// <summary>
    /// A required field/property typed by a local named constrained type is its record struct.
    /// An optional slot stays the nullable base scalar so both the VM and the printed C# agree on
    /// absence without needing a nullable-of-struct wrapper in the module.
    /// </summary>
    public static bool IsNamedStructMember(Domain domain, Property property) =>
        IsLocalNamedType(domain, property.Type)
        && !property.Constraints.Any(static c => c is OptionalConstraint);

    /// <summary>
    /// The rules class name for <paramref name="type"/> when its effective value constraints equal
    /// the canonical constraints of its named type / referenced source property; otherwise null
    /// (a narrowed use keeps the existing literal representation).
    /// </summary>
    public static string? RuleTypeName(Domain domain, DomainTypeReference type, IReadOnlyList<Constraint> effectiveConstraints) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(effectiveConstraints);
        var key = KeyOf(type);
        if (key is null)
            return null;
        var plan = BuildPlan(domain);
        if (!plan.ByKey.TryGetValue(key, out var spec))
            return null;
        return SameValueFacets(spec.Constraints, effectiveConstraints) ? spec.Name : null;
    }

    /// <summary>The generated rules classes for this domain, in deterministic order.</summary>
    public static IReadOnlyList<TypeDefinitionNode> BuildRuleTypes(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        return [.. BuildPlan(domain).Specs.Select(BuildType)];
    }

    private sealed record Spec(string Key, string Name, string BaseTypeName, IReadOnlyList<Constraint> Constraints);

    private sealed class Plan {
        public Dictionary<string, Spec> ByKey { get; } = new(StringComparer.Ordinal);
        public List<Spec> Specs { get; } = [];
    }

    private static Plan BuildPlan(Domain domain) {
        var plan = new Plan();
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in domain.Types)
            usedNames.Add(type.Name);
        foreach (var contract in domain.ImportedContracts) {
            foreach (var type in contract.Types) usedNames.Add(type.Name);
            foreach (var enumType in contract.Enums) usedNames.Add(enumType.Name);
            foreach (var key in contract.EntityKeys) usedNames.Add(key.ReferenceTypeName);
        }

        string AddSpec(string key, string preferredName, string baseTypeName, IReadOnlyList<Constraint> constraints) {
            if (plan.ByKey.TryGetValue(key, out var existing))
                return existing.Name;
            var name = preferredName;
            for (var suffix = 2; !usedNames.Add(name); suffix++)
                name = preferredName + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var spec = new Spec(key, name, baseTypeName, ValueFacets(constraints));
            plan.ByKey[key] = spec;
            plan.Specs.Add(spec);
            return name;
        }

        // Named types first: local declarations (authored order), then imported named types as uses reach them.
        foreach (var named in domain.Types.OfType<NamedConstrainedType>()) {
            var (baseTypeName, constraints) = DomainTypeReferenceResolver.EffectiveNamedType(domain, named);
            AddSpec("Named:" + named.Name, named.Name + "Rules", baseTypeName, constraints);
        }

        void AddUse(DomainTypeReference type) {
            if (type.NamedType is { } namedName)
                AddNamed(namedName);
            if (type.ReferenceOwner is { } owner && type.ReferenceMember is { } member)
                AddReference(owner, member);
        }

        void AddNamed(string name) {
            var key = "Named:" + name;
            if (plan.ByKey.ContainsKey(key))
                return;
            var local = domain.Types.OfType<NamedConstrainedType>()
                .FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.Ordinal));
            if (local is not null) {
                var (baseTypeName, constraints) = DomainTypeReferenceResolver.EffectiveNamedType(domain, local);
                AddSpec(key, name + "Rules", baseTypeName, constraints);
                return;
            }
            foreach (var contract in domain.ImportedContracts) {
                var imported = contract.NamedTypes.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, name, StringComparison.Ordinal));
                if (imported is null)
                    continue;
                AddSpec(key, name + "Rules", imported.BaseTypeName,
                    imported.Field is null ? [] : DomainTypeReferenceResolver.ConstraintsFromContractField(imported.Field));
                return;
            }
        }

        void AddReference(string owner, string member) {
            var key = $"Ref:{owner}.{member}";
            if (plan.ByKey.ContainsKey(key))
                return;
            var entity = domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
                string.Equals(candidate.Name, owner, StringComparison.Ordinal));
            if (entity is not null) {
                var property = entity.Properties.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, member, StringComparison.Ordinal));
                if (property is not null) {
                    AddSpec(key, $"{owner}_{member}Rules", property.Type.TypeName, property.Constraints);
                    return;
                }
            }
            foreach (var contract in domain.ImportedContracts) {
                var surface = contract.EntitySurfaces.FirstOrDefault(candidate =>
                    string.Equals(candidate.Entity, owner, StringComparison.Ordinal));
                var field = surface?.Fields.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, member, StringComparison.Ordinal));
                if (field?.Field is null)
                    continue;
                AddSpec(key, $"{owner}_{member}Rules", field.Field.Type.Name,
                    DomainTypeReferenceResolver.ConstraintsFromContractField(field.Field));
                return;
            }
        }

        foreach (var type in domain.Types) {
            switch (type) {
                case Entity entity:
                    foreach (var property in entity.Properties)
                        AddUse(property.Type);
                    foreach (var action in entity.Actions) {
                        foreach (var parameter in action.Parameters)
                            AddUse(parameter.Type);
                        foreach (var result in action.Result.Members)
                            AddUse(result.Type);
                    }
                    foreach (var stage in entity.Stages)
                        foreach (var action in stage.Actions) {
                            foreach (var parameter in action.Parameters)
                                AddUse(parameter.Type);
                            foreach (var result in action.Result.Members)
                                AddUse(result.Type);
                        }
                    break;
                case ValueType valueType:
                    foreach (var property in valueType.Properties)
                        AddUse(property.Type);
                    break;
            }
        }
        foreach (var function in domain.Functions) {
            foreach (var parameter in function.Parameters)
                AddUse(parameter.Type);
            AddUse(function.ReturnType);
        }
        // Imported contracts' value types can also be requested in signatures.
        foreach (var contract in domain.ImportedContracts) {
            foreach (var valueType in contract.Types)
                foreach (var property in valueType.Properties)
                    AddUse(property.Type);
            foreach (var surface in contract.EntitySurfaces)
                foreach (var field in surface.Fields) {
                    if (field.Field is null)
                        continue;
                    var baseName = field.Field.Type.Name;
                    if (contract.NamedTypes.Any(named => string.Equals(named.Name, baseName, StringComparison.Ordinal)))
                        AddNamed(baseName);
                }
        }
        return plan;
    }

    private static TypeDefinitionNode BuildType(Spec spec) {
        var fields = new List<FieldDefinitionNode>();
        var patternIndex = 0;
        var equalsIndex = 0;
        foreach (var constraint in spec.Constraints) {
            switch (constraint) {
                case LengthConstraint length: {
                        fields.Add(ConstField(MinLengthField, typeof(int), length.MinLength));
                        fields.Add(ConstField(MaxLengthField, typeof(int), length.MaxLength));
                        break;
                    }
                case RangeConstraint range: {
                        var binaryFloat = spec.BaseTypeName is "Float" or "Float32";
                        if (range.Minimum is not null)
                            fields.Add(RangeField(MinimumField, range.Minimum, binaryFloat));
                        if (range.Maximum is not null)
                            fields.Add(RangeField(MaximumField, range.Maximum, binaryFloat));
                        break;
                    }
                case PatternConstraint pattern: {
                        fields.Add(ConstField(PatternField(patternIndex), typeof(string),
                            RegularExpressionAttributePattern(pattern.Pattern)));
                        fields.Add(ConstField(MatchPatternField(patternIndex), typeof(string), PatternSemantics.EndAnchored(pattern.Pattern)));
                        patternIndex++;
                        break;
                    }
                case EqualityConstraint equality when equality.ExpectedValue is not null: {
                        fields.Add(ValueField(EqualsField(equalsIndex), equality.ExpectedValue));
                        equalsIndex++;
                        break;
                    }
            }
        }
        return new TypeDefinitionNode(
            spec.Name,
            Fields: fields.Count > 0 ? fields : null,
            Form: TypeDeclarationForm.Class,
            AccessModifier: Poly.Introspection.AccessModifier.Internal) {
            IsStatic = true,
        };
    }

    private static FieldDefinitionNode ConstField(string name, Type type, object value) =>
        new(name, TypeReference.To(type), new Constant(value), IsStatic: true, IsConst: true,
            AccessModifier: Poly.Introspection.AccessModifier.Public);

    private static FieldDefinitionNode RangeField(string name, object value, bool binaryFloat) {
        if (binaryFloat && value is decimal fraction)
            return ConstField(name, typeof(double), (double)fraction);
        return value switch {
            long l => ConstField(name, typeof(long), l),
            int i => ConstField(name, typeof(long), (long)i),
            double d => ConstField(name, typeof(double), d),
            decimal m => ConstField(name, typeof(decimal), m),
            float f => ConstField(name, typeof(double), (double)f),
            _ => ConstField(name, typeof(string), value),
        };
    }

    private static FieldDefinitionNode ValueField(string name, object value) => value switch {
        string s => ConstField(name, typeof(string), s),
        bool b => ConstField(name, typeof(bool), b),
        long l => ConstField(name, typeof(long), l),
        int i => ConstField(name, typeof(long), (long)i),
        double d => ConstField(name, typeof(double), d),
        decimal m => ConstField(name, typeof(decimal), m),
        _ => ConstField(name, typeof(string), value),
    };

    private static string? KeyOf(DomainTypeReference type) {
        if (type.NamedType is { } named)
            return "Named:" + named;
        if (type.ReferenceOwner is { } owner && type.ReferenceMember is { } member)
            return $"Ref:{owner}.{member}";
        return null;
    }

    private static IReadOnlyList<Constraint> ValueFacets(IEnumerable<Constraint> constraints) =>
        [.. constraints.Where(static c => c is LengthConstraint or RangeConstraint or PatternConstraint or EqualityConstraint)];

    private static bool SameValueFacets(IReadOnlyList<Constraint> left, IReadOnlyList<Constraint> right) {
        var l = ValueFacets(left);
        var r = ValueFacets(right);
        if (l.Count != r.Count)
            return false;
        var matched = new bool[r.Count];
        foreach (var constraint in l) {
            var found = false;
            for (var i = 0; i < r.Count; i++) {
                if (matched[i] || !ConstraintMerge.Identical(constraint, r[i]))
                    continue;
                matched[i] = true;
                found = true;
                break;
            }
            if (!found)
                return false;
        }
        return true;
    }
}