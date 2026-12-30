using System.Globalization;
using System.Runtime.CompilerServices;

using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Interpretation;

using Syntactic = Poly.AbstractSyntax.Nodes;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Contract;
using Poly.DomainModeling.Meaning;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// The one writer for constraint-validation guards shared by the Create factory
/// and the assign composer. It owns the condition, message, presence predicate,
/// ordering, and type gates for required, range, length, pattern, equality, and
/// the enum slot/member checks. Call sites own only the failure node and whether
/// length checks sit in a Block. <c>unique</c> stays storage-owned (create in
/// <c>UniqueConstraintCompiler.Compile</c>, assign via its <c>AssignObligations</c>
/// and <c>AfterApply</c>); <see cref="CoverageOf"/> names that owner so
/// it cannot bypass the one-writer claim silently.
/// </summary>
internal static class ConstraintCheckWriter {
    internal enum Kind {
        Required,
        RangeMinimum,
        RangeMaximum,
        LengthMinimum,
        LengthMaximum,
        Pattern,
        Equality,
        EnumMember,
    }

    /// <summary>
    /// One guard. <see cref="Condition"/> is the violation condition without the
    /// applicability guard; <see cref="Presence"/> is the guard that makes the
    /// check applicable (create optional <c>value != null</c>, assign optional length
    /// and pattern <c>value != null</c>), or null when the check always applies.
    /// </summary>
    internal sealed record Check(Kind Kind, Node Condition, Node? Presence, Node Message) {
        /// <summary><c>Presence &amp;&amp; Condition</c>, or <c>Condition</c> alone.</summary>
        internal Node GuardedCondition =>
            Presence is null ? Condition : new Syntactic.And(Presence, Condition);
    }

    /// <summary>How a value check gets its applicability guard.</summary>
    internal enum PresencePolicy {
        /// <summary>Create optional slot: every value check is <c>value != null &amp;&amp; …</c>.</summary>
        CreateSlot,

        /// <summary>Assign: an optional value's length checks group under <c>value != null</c>, pattern under <c>value != null</c>.</summary>
        AssignValue,
    }

    /// <summary>The order a property's checks take in the emitted tree.</summary>
    internal enum CheckOrder {
        /// <summary>Declaration order, then the enum member guard (create).</summary>
        Declaration,

        /// <summary>Required, range, length, pattern, equality, enum (assign's historical order).</summary>
        Category,
    }

    /// <summary>
    /// A named output dialect, not a consumer-named flag. Create prints
    /// <c>string.…</c> and names the offending enum value; assign prints
    /// <c>System.String.…</c> and names the property only.
    /// Presence and order are data on the dialect, so a third style cannot silently
    /// inherit the other one's rules.
    /// </summary>
    internal sealed record ConstraintCheckStyle(
        Func<Node> StringStatic,
        Func<Node> RegexStatic,
        bool NamesEnumValue,
        PresencePolicy Presence,
        CheckOrder Order) {
        internal static readonly ConstraintCheckStyle Create = new(
            () => TypeReference.To(typeof(string)),
            () => new NamedTypeReference("System.Text.RegularExpressions.Regex"),
            NamesEnumValue: true,
            Presence: PresencePolicy.CreateSlot,
            Order: CheckOrder.Declaration);

        internal static readonly ConstraintCheckStyle Assign = new(
            () => TypeReference.To<string>(),
            () => TypeReference.To<System.Text.RegularExpressions.Regex>(),
            NamesEnumValue: false,
            Presence: PresencePolicy.AssignValue,
            Order: CheckOrder.Category);
    }

    /// <summary>
    /// Requiredness is the one published fact: a property is required unless it
    /// carries <c>optional</c>, and required means non-null for every type. An assigned
    /// value of a non-nullable CLR value type has no null to refuse, so the gate is
    /// whether the value can be null. Reads <see cref="EntityStructureMetadata.RequiredPropertyNames"/>;
    /// a missing structure bag throws — it does not recompute. Does not read
    /// <c>DefaultValueConstraint</c> or <c>RequiredPropertiesMetadata</c>.
    /// </summary>
    internal static bool RequiredApplies(
        Entity entity, Property prop, Domain domain, INodeMetadataProvider analysis) {
        var structure = analysis.GetStructure(entity)
            ?? throw new InvalidOperationException(
                $"EntityStructureMetadata is required to decide requiredness of '{entity.Name}.{prop.Name}'; analysis published none.");
        var required = structure.RequiredPropertyNames;
        if (!required.Contains(prop.Name))
            return false;
        if (IsText(prop, domain))
            return true;
        return IsNullableDomainType(prop.Type.TypeName, domain);
    }

    /// <summary>
    /// All constraint checks for one property. The style selects the order: create
    /// uses declaration order (constraints, then enum membership); assign uses
    /// its historical category order (required, range, length, pattern, equality, enum).
    /// <paramref name="nullableValue"/> is the slot's optionality (create, or assign to an optional property);
    /// <paramref name="includeRequired"/> is false on create, where <see cref="RequiredSlotCheck"/>
    /// guards every Required slot before its value is read (assign passes true).
    /// </summary>
    internal static IReadOnlyList<Check> ChecksFor(
        Entity entity,
        Property prop,
        Domain domain,
        INodeMetadataProvider analysis,
        ConstraintCheckStyle style,
        Node value,
        bool nullableValue,
        bool includeRequired,
        bool skipEnumMemberCheck = false) =>
        ChecksFor(prop, RequiredApplies(entity, prop, domain, analysis), domain, analysis, style, value,
            nullableValue, includeRequired, entity.Name, skipEnumMemberCheck);

    /// <summary>
    /// The checks for one value-type member. A value-type member is required unless it carries
    /// <see cref="OptionalConstraint"/> (the DSL marks it required, so this is the API shape);
    /// there is no <see cref="EntityStructureMetadata"/> to read, so <paramref name="required"/>
    /// is the caller's published requiredness fact.
    /// </summary>
    internal static IReadOnlyList<Check> ChecksForValueMember(
        Property prop,
        bool required,
        Domain domain,
        INodeMetadataProvider analysis,
        ConstraintCheckStyle style,
        Node value,
        bool nullableValue,
        bool includeRequired,
        bool skipEnumMemberCheck = false) =>
        ChecksFor(prop, required && (CanBeNull(prop, domain) || IsEnum(prop, domain, analysis)), domain, analysis,
            style, value, nullableValue, includeRequired, ownerName: null, skipEnumMemberCheck);

    private static IReadOnlyList<Check> ChecksFor(
        Property prop,
        bool requiredApplies,
        Domain domain,
        INodeMetadataProvider analysis,
        ConstraintCheckStyle style,
        Node value,
        bool nullableValue,
        bool includeRequired,
        string? ownerName,
        bool skipEnumMemberCheck = false) {
        var checks = new List<Check>();
        var system = TargetOf(domain);
        // Fail closed: a constraint whose applicability the target cannot decide is never silently left unguarded.
        if (!system.DecidesConstraintApplicability()
            && prop.Constraints.Any(static c => c is RangeConstraint or LengthConstraint or PatternConstraint))
            throw new InvalidOperationException(
                $"The target type system '{system.GetType().Name}' declares no constraint applicability, so the constraints on '{QualifiedName(ownerName, prop)}' cannot be guarded.");
        var isText = system.LengthApplies(prop.Type.TypeName);
        var isNumber = system.RangeApplies(prop.Type.TypeName);
        var isBinaryFloat = isNumber && system.Bind(prop.Type.TypeName) is { } bound && system.Spell(bound) is "Float" or "Float32";
        var isAssign = style.Presence == PresencePolicy.AssignValue;

        // Optional slot (create, or assign to an optional property): value constraints only apply to a present value.
        Node? CreatePresence() =>
            nullableValue ? new NotEqual(value, new Constant(null)) : null;

        // Assign's value presence: a required property's value is non-null already (the Required guard
        // above returned), so a `!= null` conjunct there is dead and leaves the local maybe-null
        // (CS8601). Length and pattern share the one rule.
        Node? AssignValuePresence() => isAssign
            ? (requiredApplies
                ? null
                : new NotEqual(value, new Constant(null)))
            : CreatePresence();

        if (includeRequired && requiredApplies)
            checks.Add(RequiredCheck(prop.Name, value));

        var ruleTypeName = ConstraintRules.RuleTypeName(domain, prop.Type, prop.Constraints);
        Node? RuleField(string field) => ruleTypeName is null
            ? null
            : new Member(new NamedTypeReference(ruleTypeName), field);
        Node BoundMessage(string prefix, string field, string suffix, string literalValue) {
            var member = RuleField(field);
            return member is null
                ? new Constant(prefix + literalValue + suffix)
                : new Invoke(new Member(TypeReference.To<string>(), "Concat"),
                    [new Constant(prefix), member, new Constant(suffix)]);
        }

        var patternIndex = 0;
        var equalityIndex = 0;
        foreach (var constraint in prop.Constraints) {
            switch (constraint) {
                case RangeConstraint r when isNumber:
                    if (r.Minimum is not null && RangeBound(r.Minimum, isBinaryFloat) is { } minVal)
                        checks.Add(new Check(Kind.RangeMinimum,
                            new LessThan(value, RuleField(ConstraintRules.MinimumField) ?? minVal),
                            CreatePresence(),
                            BoundMessage($"'{prop.Name}' must be >= ", ConstraintRules.MinimumField, ".", FormatConstraintValue(r.Minimum))));
                    if (r.Maximum is not null && RangeBound(r.Maximum, isBinaryFloat) is { } maxVal)
                        checks.Add(new Check(Kind.RangeMaximum,
                            new GreaterThan(value, RuleField(ConstraintRules.MaximumField) ?? maxVal),
                            CreatePresence(),
                            BoundMessage($"'{prop.Name}' must be <= ", ConstraintRules.MaximumField, ".", FormatConstraintValue(r.Maximum))));
                    break;

                case LengthConstraint l when isText:
                    var lenAccess = new Member(value, "Length");
                    // Assign optional length groups under one `value != null` guard (an empty
                    // string is a value, so its length is checked); create carries per-check
                    // presence instead.
                    var lengthPresence = AssignValuePresence();
                    if (l.MinLength > 0)
                        checks.Add(new Check(Kind.LengthMinimum,
                            new LessThan(lenAccess, RuleField(ConstraintRules.MinLengthField) ?? new Constant(l.MinLength)),
                            lengthPresence,
                            BoundMessage($"'{prop.Name}' must be at least ", ConstraintRules.MinLengthField,
                                $" {(l.MinLength == 1 ? "character" : "characters")}.", l.MinLength.ToString(CultureInfo.InvariantCulture))));
                    if (l.MaxLength < int.MaxValue)
                        checks.Add(new Check(Kind.LengthMaximum,
                            new GreaterThan(lenAccess, RuleField(ConstraintRules.MaxLengthField) ?? new Constant(l.MaxLength)),
                            lengthPresence,
                            BoundMessage($"'{prop.Name}' must be at most ", ConstraintRules.MaxLengthField,
                                $" {(l.MaxLength == 1 ? "character" : "characters")}.", l.MaxLength.ToString(CultureInfo.InvariantCulture))));
                    break;

                case PatternConstraint p when isText:
                    // The Required guard above already returned, so a required value needs no
                    // `!= null` conjunct here (it was dead, and left the value maybe-null: CS8601).
                    var matchPattern = RuleField(ConstraintRules.MatchPatternField(patternIndex))
                        ?? new Constant(PatternSemantics.EndAnchored(p.Pattern));
                    patternIndex++;
                    checks.Add(new Check(Kind.Pattern,
                        new Syntactic.Not(
                            new Invoke(
                                new Member(style.RegexStatic(), "IsMatch"),
                                [value, matchPattern])),
                        AssignValuePresence(),
                        new Constant($"'{prop.Name}' does not match the required pattern.")));
                    break;

                case EqualityConstraint eq:
                    if (eq.ExpectedValue is not null) {
                        var expected = RuleField(ConstraintRules.EqualsField(equalityIndex))
                            ?? new Constant(eq.ExpectedValue);
                        equalityIndex++;
                        checks.Add(new Check(Kind.Equality,
                            new NotEqual(value, expected),
                            CreatePresence(),
                            BoundMessage($"'{prop.Name}' must equal ", ConstraintRules.EqualsField(equalityIndex - 1), ".",
                                FormatConstraintValue(eq.ExpectedValue))));
                    }
                    break;

                // A create-time mint marker, not a value guard.
                case PrefixedConstraint:
                    break;
            }
        }

        if (!skipEnumMemberCheck
            && !IsPinnedToEnumMember(prop, domain, analysis)
            && DomainModuleLowering.TryResolveEnumType(domain, analysis, prop.Type.TypeName, out var enumType)
            && enumType is { MemberNames.Count: > 0 }) {
            var notMember = new Syntactic.Not(new Invoke(
                new Member(TypeReference.To(typeof(Enum)), "IsDefined"),
                new TypeOf(new NamedTypeReference(enumType.Name)),
                value));
            var message = style.NamesEnumValue
                ? (Node)new Invoke(new Member(style.StringStatic(), "Concat"), [
                    new Constant("'"),
                    value,
                    new Constant($"' is not a valid member of {enumType.Name} for property '{prop.Name}'.")])
                : new Constant($"'{prop.Name}' is not a valid member of {enumType.Name}.");
            checks.Add(new Check(Kind.EnumMember, notMember, CreatePresence(), message));
        }

        if (style.Order == CheckOrder.Category)
            checks = [.. checks.OrderBy(c => CategoryRank(c.Kind))];
        return checks;
    }

    /// <summary>
    /// True when an equality constraint already restricts the value to one declared
    /// member of its enum type; the generic membership guard cannot fail after it.
    /// </summary>
    private static bool IsPinnedToEnumMember(
        Property prop, Domain domain, INodeMetadataProvider analysis) =>
        DomainModuleLowering.TryResolveEnumType(domain, analysis, prop.Type.TypeName, out var enumType)
        && enumType is { MemberNames.Count: > 0 }
        && prop.Constraints.OfType<EqualityConstraint>().Any(eq =>
            eq.ExpectedValue is string expected
            && enumType.MemberNames.Contains(expected, StringComparer.Ordinal));

    /// <summary>
    /// The create guard for a Required slot of any shape (scalar, navigation or collection):
    /// <c>value == null</c> fails <c>Required</c> with <c>'{Name}' is required.</c> on <c>Entity.{Name}</c>.
    /// It runs before the slot's value is read, so the slot's constraint checks see a non-null value.
    /// A slot kind decides whether it applies; the slot's type and shape never do.
    /// </summary>
    internal static Check RequiredSlotCheck(CreateSlot slot, Node value) => RequiredCheck(slot.Name, value);

    internal static Check RequiredCheck(string name, Node value) =>
        new(Kind.Required, new Equal(value, new Constant(null)), null, new Constant($"'{name}' is required."));

    private static readonly Coverage RequiredCoverage = Coverage.Checks(Kind.Required);
    private static readonly Coverage RangeCoverage = Coverage.Checks(Kind.RangeMinimum, Kind.RangeMaximum);
    private static readonly Coverage LengthCoverage = Coverage.Checks(Kind.LengthMinimum, Kind.LengthMaximum);
    private static readonly Coverage PatternCoverage = Coverage.Checks(Kind.Pattern);
    private static readonly Coverage EqualityCoverage = Coverage.Checks(Kind.Equality);
    private static readonly Coverage UniqueCoverage = Coverage.OwnedBy(
        "storage port: unique property create guard in UniqueConstraintCompiler.Compile and assign via AssignObligations + AfterApply; declared key(...) create and key-assign guards in DomainModuleLowering.Invariants and EffectLoweringPass.Assign");
    private static readonly Coverage OptionalCoverage = Coverage.NoGuard(
        "marker: optionality is a requiredness fact, not a guard");
    private static readonly Coverage DefaultValueCoverage = Coverage.NoGuard(
        "marker: the default feeds requiredness and default lowering, not a guard");
    private static readonly Coverage RelationalCoverage = Coverage.NoGuard(
        "marker: an analysis-derived relation between two properties (#367 A-6); policies lower the guard, not this fact");
    private static readonly Coverage PrefixedCoverage = Coverage.NoGuard(
        "marker: a create-time minted identity; the Create factory mints the value and no value guard exists");

    /// <summary>
    /// Every coverage row, one per <see cref="Constraint"/> record, derived from the exhaustive
    /// <see cref="CoverageOf"/> switch so the list cannot fall out of step with it.
    /// </summary>
    internal static IReadOnlyList<Coverage> AllCoverage { get; } = BuildAllCoverage();

    private static Coverage[] BuildAllCoverage() =>
        [.. typeof(Constraint).Assembly.GetTypes()
            .Where(type => !type.IsAbstract && typeof(Constraint).IsAssignableFrom(type))
            .OrderBy(type => type.Name, StringComparer.Ordinal)
            .Select(type => CoverageOf((Constraint)RuntimeHelpers.GetUninitializedObject(type)))];

    /// <summary>
    /// The writer's coverage of <paramref name="constraint"/>. Exhaustive over the closed
    /// <see cref="Constraint"/> hierarchy, so a new constraint record without a coverage row is
    /// CS8509. <see cref="Coverage.Kinds"/> are the checks <see cref="ChecksFor"/> can emit for
    /// that record; an empty list means this writer emits no guard, and <see cref="Coverage.Owner"/>
    /// names the writer that does (or, with a <c>marker:</c> prefix, says why no guard exists).
    /// </summary>
    internal static Coverage CoverageOf(Constraint constraint) {
        ArgumentNullException.ThrowIfNull(constraint);
        return constraint switch {
            RequiredConstraint => RequiredCoverage,
            RangeConstraint => RangeCoverage,
            LengthConstraint => LengthCoverage,
            PatternConstraint => PatternCoverage,
            EqualityConstraint => EqualityCoverage,
            UniqueConstraint => UniqueCoverage,
            OptionalConstraint => OptionalCoverage,
            DefaultValueConstraint => DefaultValueCoverage,
            PrefixedConstraint => PrefixedCoverage,
            RelationalConstraint => RelationalCoverage,
        };
    }

    /// <summary>
    /// One constraint record's check kinds, or the writer that owns its guard instead.
    /// <see cref="Marker"/> says the record is a fact no guard can express (optionality,
    /// a default, a derived relation), so no library has to compile it; a row with no
    /// kinds and no marker names a writer, and needs that writer's library loaded.
    /// The factories make an invalid combination unrepresentable.
    /// </summary>
    internal sealed record Coverage {
        private Coverage(IReadOnlyList<Kind> kinds, string? owner, bool marker) {
            Kinds = kinds;
            Owner = owner;
            Marker = marker;
        }

        public IReadOnlyList<Kind> Kinds { get; }
        public string? Owner { get; }
        public bool Marker { get; }

        public static Coverage Checks(params Kind[] kinds) {
            ArgumentNullException.ThrowIfNull(kinds);
            if (kinds.Length == 0)
                throw new ArgumentException("A checks row needs at least one kind.", nameof(kinds));
            return new Coverage(kinds, null, false);
        }

        public static Coverage OwnedBy(string owner) {
            ArgumentException.ThrowIfNullOrWhiteSpace(owner);
            if (owner.StartsWith("marker:", StringComparison.Ordinal))
                throw new ArgumentException("A non-marker owner must not start with 'marker:'.", nameof(owner));
            return new Coverage([], owner, false);
        }

        public static Coverage NoGuard(string owner) {
            ArgumentException.ThrowIfNullOrWhiteSpace(owner);
            if (!owner.StartsWith("marker:", StringComparison.Ordinal))
                throw new ArgumentException("A marker owner must start with 'marker:'.", nameof(owner));
            return new Coverage([], owner, true);
        }
    }

    /// <summary>The checks this writer emits for <paramref name="constraint"/>, empty when another writer owns it.</summary>
    internal static IReadOnlyList<Kind> KindsFor(Constraint constraint) =>
        CoverageOf(constraint).Kinds;

    /// <summary>
    /// Explicit so it runs before any member is used: every <see cref="Kind"/> has a failure kind and a pass rank.
    /// Both maps end in a throwing default, so a kind added later fails here, the first time anything writes a check,
    /// rather than only when a document happens to need that kind. An unmapped kind is a bug, not an answer, so
    /// nothing catches it.
    /// </summary>
    static ConstraintCheckWriter() {
        foreach (var kind in Enum.GetValues<Kind>()) {
            _ = FailureKindOf(kind);
            _ = CategoryRank(kind);
        }
    }

    /// <summary>The closed <see cref="FailureKind"/> a failing check reports; equality is a <c>Constraint</c>.</summary>
    internal static FailureKind FailureKindOf(Kind kind) => kind switch {
        Kind.Required => FailureKind.Required,
        Kind.RangeMinimum or Kind.RangeMaximum => FailureKind.Range,
        Kind.LengthMinimum or Kind.LengthMaximum => FailureKind.Length,
        Kind.Pattern => FailureKind.Pattern,
        Kind.Equality => FailureKind.Constraint,
        Kind.EnumMember => FailureKind.Enum,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Constraint check kind has no failure kind.")
    };

    /// <summary>The failure <paramref name="check"/> reports, on <c>Entity.Property</c>; no guard (a constraint check carries none).</summary>
    internal static FailureLowering.Spec FailureSpec(
        Check check, string entityName, string propertyName, string? domainName = null) {
        var kind = FailureKindOf(check.Kind);
        return new(kind, check.Message, $"{entityName}.{propertyName}",
            Code: FailureCodes.At(domainName, $"{entityName}.{propertyName}", kind));
    }

    /// <summary>Assign's historical pass order: required, range, length, pattern, equality, enum.</summary>
    private static int CategoryRank(Kind kind) => kind switch {
        Kind.Required => 0,
        Kind.RangeMinimum or Kind.RangeMaximum => 1,
        Kind.LengthMinimum or Kind.LengthMaximum => 2,
        Kind.Pattern => 3,
        Kind.Equality => 4,
        Kind.EnumMember => 5,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unranked constraint check kind.")
    };

    /// <summary>Converts a constraint bound to a Syntax <see cref="Constant"/> (merged numeric converters).</summary>
    /// <summary>
    /// A range bound as the constant its guard compares against. A fractional bound is a decimal; beside a binary
    /// floating property (Float, Double) there is no operator, so it is compared in the property's own number, as C#'s
    /// explicit conversion would (#998 T7). The failure message keeps the declared bound.
    /// </summary>
    private static Constant? RangeBound(object value, bool binaryFloat) =>
        binaryFloat && value is decimal fraction ? new Constant((double)fraction) : ToConstant(value);

    internal static Constant? ToConstant(object? value) {
        if (value is null) return null;
        if (value is long l) return new Constant(l);
        if (value is int i) return new Constant((long)i);
        if (value is double d) return d == Math.Floor(d) ? new Constant((long)d) : new Constant(d);
        if (value is decimal m) return new Constant(m);
        if (value is string s) return new Constant(s);
        if (value is bool b) return new Constant(b);
        return new Constant(value.ToString());
    }

    /// <summary>Formats a constraint bound for a validation message. Invariant, so the message
    /// text is the same whatever the culture that simulates or emits it.</summary>
    internal static string FormatConstraintValue(object? value) => value switch {
        null => "?",
        double d => d == Math.Floor(d) ? d.ToString("F0", CultureInfo.InvariantCulture) : d.ToString("G", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "?"
    };

    // The domain's session target decides which constraints apply (#998 T7); GuardClosedProperties asks the same one.
    private static Poly.Introspection.ITypeSystem TargetOf(Domain domain) => RuntimeAnalysisCache.Session(domain).TargetTypeSystem;

    private static bool IsText(Property prop, Domain domain) => TargetOf(domain).LengthApplies(prop.Type.TypeName);

    /// <summary>A required value can still be null in CLR terms: Text/Binary or any nullable domain type.</summary>
    private static bool CanBeNull(Property prop, Domain domain) =>
        IsText(prop, domain) || IsNullableDomainType(prop.Type.TypeName, domain);

    /// <summary>An enum has no absence in CLR, so the lowered module reads an omitted member as null.</summary>
    private static bool IsEnum(Property prop, Domain domain, INodeMetadataProvider analysis) =>
        DomainModuleLowering.TryResolveEnumType(domain, analysis, prop.Type.TypeName, out _);

    private static string QualifiedName(string? ownerName, Property prop) =>
        ownerName is null ? prop.Name : $"{ownerName}.{prop.Name}";

    /// <summary>True when the domain type maps to a nullable CLR type (string or reference type).</summary>
    private static bool IsNullableDomainType(string typeName, Domain domain) {
        if (DomainEnums.ByName(domain).ContainsKey(typeName))
            return false;
        if (ContractValueShape.IsWorkspaceContractValueType(domain, typeName))
            return false;
        return !RuntimeAnalysisCache.IsNonNullableValueType(domain, typeName);
    }
}