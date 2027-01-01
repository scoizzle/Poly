using Poly.DomainModeling.Ontology;
using Poly.Introspection.CommonLanguageRuntime;

using Add = Poly.DomainModeling.Ontology.Add;
using And = Poly.DomainModeling.Ontology.And;
using Divide = Poly.DomainModeling.Ontology.Divide;
using Modulo = Poly.DomainModeling.Ontology.Modulo;
using Multiply = Poly.DomainModeling.Ontology.Multiply;
using Negate = Poly.DomainModeling.Ontology.Negate;
using Not = Poly.DomainModeling.Ontology.Not;
using Or = Poly.DomainModeling.Ontology.Or;
using Subtract = Poly.DomainModeling.Ontology.Subtract;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Meaning;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.Analysis;

// Type inference: what an expression's type is, as an ExprType over the type model.
//
// The representation (T-04): a whole-number literal, Count, Sum, arithmetic results and
// Text + Text carry NO domain name (DomainName == null) with a family definition; a decimal literal carries
// "Decimal"; a declared or allowlisted name carries that name. Compatible applies the name rule only when
// both names are non-null, exactly as before the move.
//
// T-05a types the forms master left Unresolved: arithmetic (the CLR operator's result), path-prefix and binder
// reads (the final property's type), owned access (the owned type's member) and sum (DomainTypeModel.SumResult).
// A newly typed primitive carries no domain name (lock #679 6841065713, D1), so it meets the family rules only and
// no verdict flips in T-05a that T-05b flips back; an enum, entity or value type keeps its name.
//
// T-05b types what still kept working only through leniency (a date difference, a bare enum member, the Guid
// keyword, a navigation whose target is an expression, a path rooted at an entity-typed parameter), and an
// expression it still cannot type is Unresolved: never compatible, recorded by its consumer for DMSEM006.

internal sealed partial class ExpressionTypeAnalyzer : INodeAnalyzer {
    // ── typeless family types ───────────────────────────────────

    private static ExprType Typeless(Type clrType) =>
        new(ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(clrType)
            ?? throw new InvalidOperationException($"No CLR definition for '{clrType}'."),
            Optional: false, DomainName: null);

    private static ExprType NumberFamily => Typeless(typeof(long));

    private static ExprType TextFamily => Typeless(typeof(string));

    private static ExprType BooleanFamily => Typeless(typeof(bool));

    private static ExprType DecimalLiteral => Named(typeof(decimal), "Decimal");

    private static ExprType Named(Type clrType, string name) => Typeless(clrType) with { DomainName = name };

    private ExprType InferLiteralAware(
        AnalysisContext context,
        DomainExpression expr, string targetTypeName, Dictionary<string, EnumType> enumTypes,
        Dictionary<string, string>? props = null, Dictionary<string, string>? parameters = null) {
        // For the assign RHS / default check, a bare enum-member identifier (PropertyAccess)
        // is valid when the target is enum-typed and the name is a member.
        var target = ResolveName(context, targetTypeName, enumTypes);
        if (expr is PropertyAccess pa && Family(target) is TypeFamily.Enum
            && ResolvePropertyType(pa.Name, props, parameters) is null
            && enumTypes.TryGetValue(targetTypeName, out var enumType)
            && enumType.MemberNames.Contains(pa.Name, StringComparer.Ordinal))
            return target;
        if (expr is MatchExpr match)
            return InferMatch(context, match, props, parameters, enumTypes, target);
        return InferType(context, expr, props, parameters, enumTypes);
    }

    private ExprType InferType(
        AnalysisContext context,
        DomainExpression expr,
        Dictionary<string, string>? props,
        Dictionary<string, string>? parameters,
        Dictionary<string, EnumType> enumTypes) {
        expr = RewriteLibraryIdent(expr);
        if (context.GetMetadata<TypedExpressionMetadata>(expr) is { Binary: null } stamped
            && stamped.Type.DomainName is not null)
            return ResolveName(context, stamped.Type.DomainName, enumTypes).AsOptional(stamped.Type.Optional);

        if (_meaning.Inference.TryDispatch(
                expr,
                child => InferType(context, child, props, parameters, enumTypes).DomainName ?? "",
                out var inferredName)
            && !string.IsNullOrEmpty(inferredName)) {
            var inferred = ResolveName(context, inferredName, enumTypes);
            context.SetMetadata(expr, new TypedExpressionMetadata(inferred));
            return inferred;
        }

        // Text + Text is concatenation and yields Text.
        if (expr is Add add
            && Family(InferType(context, add.Left, props, parameters, enumTypes)) is TypeFamily.Text
            && Family(InferType(context, add.Right, props, parameters, enumTypes)) is TypeFamily.Text)
            return TextFamily;
        if (expr is Add or Subtract or Multiply or Divide or Modulo)
            return InferArithmetic(context, expr, props, parameters, enumTypes);
        if (expr is Negate negate)
            return InferNegate(context, negate, props, parameters, enumTypes);

        return expr switch {
            PropertyAccess pa => InferPropertyAccess(context, pa, props, parameters, enumTypes),
            ActorReference actor => ActorReferenceType(context, actor, props, parameters, enumTypes),
            ActorHasRole => BooleanFamily,
            QualifiedPolicyReference => BooleanFamily,
            ParameterAccess pa => parameters?.TryGetValue(pa.Name, out var pt) == true
                ? ResolveName(context, pt, enumTypes)
                : ExprType.Unresolved,
            MemberAccess ma => InferMemberAccess(context, ma, props, parameters, enumTypes),
            Literal { Value: null } => ExprType.NullLiteral,
            Literal { Value: string } => TextFamily,
            Literal { Value: bool } => BooleanFamily,
            Literal { Value: decimal } => DecimalLiteral,
            Literal { Value: long or int or double or float or short or byte } => NumberFamily,
            Exists or NotExists or Comparison or And or Or or Not => BooleanFamily,
            // A10: a quantifier or count is typed only where it has an entity to range over; a function body has none.
            AnyExpr or AllExpr or NoneExpr => QuantifiedEntity(context, expr, props) is not null ? BooleanFamily : ExprType.Unresolved,
            CountExpr => QuantifiedEntity(context, expr, props) is not null ? NumberFamily : ExprType.Unresolved,
            SumExpr sum => InferSum(context, sum, props),
            // A read through a navigation or an owned member may find nothing (an unlinked hop, an optional member). A
            // navigation to a condition (`advisor where Age < 30`) is never absent: an unlinked hop makes it false.
            RelationshipNavigation navigation => InferNavigation(context, navigation, props, parameters, enumTypes)
                .AsOptional(!IsNavigationToCondition(context, navigation, props, parameters)),
            OwnedAccess owned => InferOwned(context, owned, props, enumTypes).AsOptional(),
            MatchExpr match => InferMatch(context, match, props, parameters, enumTypes, hint: null),
            FunctionCall call => InferCall(context, call, props, parameters, enumTypes),
            _ => ExprType.Unresolved,
        };
    }

    /// <summary>
    /// A dotted read on a value type (<c>request.completed</c>): the target's value type
    /// must declare the member; the member's declared type is the result (value-type
    /// members are required, so only an optional target can make the read optional).
    /// </summary>
    private ExprType InferMemberAccess(
        AnalysisContext context, MemberAccess member,
        Dictionary<string, string>? props, Dictionary<string, string>? parameters, Dictionary<string, EnumType> enumTypes) {
        if (UseActorRoot(member)) {
            TryHandleActorMemberAccess(context, member, props, parameters, enumTypes, reportErrors: false, out var actorType);
            return actorType;
        }
        if (context.GetMetadata<CrossDomainMemberReadMetadata>(member) is { } crossRead)
            return crossRead.Field is { } readField
                ? ResolveName(context, readField.TypeName, enumTypes)
                : BooleanFamily;
        if (TryHandleCrossDomainMemberAccess(context, member, props, parameters, enumTypes, reportErrors: false, out var crossType))
            return crossType;
        var targetType = InferType(context, member.Target, props, parameters, enumTypes);
        if (FindValueType(context, targetType.DomainName) is not { } valueType)
            return ExprType.Unresolved;
        var property = valueType.Properties.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, member.MemberName, StringComparison.Ordinal));
        return property is null
            ? ExprType.Unresolved
            : ResolveName(context, property.Type.TypeName, enumTypes).AsOptional(targetType.Optional);
    }

    internal static ValueType? FindValueType(AnalysisContext context, string? typeName) {
        if (string.IsNullOrEmpty(typeName))
            return null;
        var domain = context.GetTypeLookup()?.Domain;
        if (domain is null)
            return null;
        return domain.Types.OfType<ValueType>().FirstOrDefault(type =>
                   string.Equals(type.Name, typeName, StringComparison.Ordinal))
            ?? domain.ImportedContracts
                .SelectMany(contract => contract.Types)
                .FirstOrDefault(type => string.Equals(type.Name, typeName, StringComparison.Ordinal));
    }

    // ── the forms T-05a types ───────────────────────────────────

    /// <summary>
    /// A property read: the entity's property wins, then a named policy (which wins over an action parameter, as
    /// named <c>require</c> already does), then the parameter, the <c>Guid</c> keyword, and an entity reference.
    /// A policy reference is stamped on the node so lowering lowers it to a method call without re-deciding.
    /// </summary>
    private ExprType ActorReferenceType(
        AnalysisContext context, ActorReference actor,
        Dictionary<string, string>? props, Dictionary<string, string>? parameters, Dictionary<string, EnumType> enumTypes) {
        if (context.GetMetadata<ActorReferenceMetadata>(actor) is { } cached)
            return ResolveName(context, cached.ActorEntityName, enumTypes);
        var actors = ActorEntities(context);
        return actors.Count == 1
            ? ResolveName(context, actors[0].Name, enumTypes)
            : ExprType.Unresolved;
    }

    private ExprType InferPropertyAccess(
        AnalysisContext context, PropertyAccess pa,
        Dictionary<string, string>? props, Dictionary<string, string>? parameters, Dictionary<string, EnumType> enumTypes) {
        // A named policy wins over a same-named action parameter, but only when no property owns the name.
        if (props?.ContainsKey(pa.Name) != true && StampPolicyReference(context, pa, props))
            return BooleanFamily;
        // Inside an action scope an action parameter shadows an entity property (including in a quantifier body).
        if (parameters?.TryGetValue(pa.Name, out var parameterType) == true)
            return ResolveName(context, parameterType, enumTypes);
        if (props?.TryGetValue(pa.Name, out var pt) == true)
            return ResolveName(context, pt, enumTypes).AsOptional(IsOptionalProperty(pa.Name, props));
        if (pa.Name is "Guid")
            return ResolveName(context, "Guid", enumTypes);
        return ReferencedEntity(context, pa.Name, props) is { } entityName
            ? ResolveName(context, entityName, enumTypes)
            : ExprType.Unresolved;
    }

    /// <summary>
    /// Stamps <paramref name="property"/> as a named policy reference when the scope is an entity and no property
    /// of that name exists. A policy name wins over a same-named action parameter (the existing named-<c>require</c>
    /// precedence); a property of the same name is the structural collision reported by the structural pass.
    /// </summary>
    private static bool StampPolicyReference(
        AnalysisContext context, PropertyAccess property, Dictionary<string, string>? props) {
        if (props is not EntityScope scope || scope.ContainsKey(property.Name)
            || !scope.TryGetPolicy(property.Name, out var policy))
            return false;
        if (context.GetMetadata<PolicyReferenceMetadata>(property) is null)
            context.SetMetadata(property, new PolicyReferenceMetadata(policy, scope.Entity));
        return true;
    }

    /// <summary>
    /// The property map an expression on an entity reads, plus that entity's name and the binders in scope (a
    /// <c>for</c> binder or a subscription's peer binder, each to its entity type), so a path-prefix or binder read
    /// can be typed. Every other caller passes a plain map, and those forms stay Unresolved there.
    /// </summary>
    private sealed class EntityScope : Dictionary<string, string> {
        public EntityScope(Entity entity, AnalysisContext? analysis)
            : this(ScopeProperties(analysis, entity), entity) { }

        private EntityScope(IReadOnlyList<Property> properties, Entity entity)
            // A property declared twice is a positioned DMSTR001 the structural pass reports; keep the
            // last declaration here so this pass reaches it instead of throwing on the repeated key.
            : base(properties
                .GroupBy(p => p.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Last().Type.TypeName, StringComparer.Ordinal), StringComparer.Ordinal) {
            Entity = entity;
            EntityName = entity.Name;
            Binders = new Dictionary<string, string>(StringComparer.Ordinal);
            CrossDomainBinders = new Dictionary<string, CrossDomainAccessTarget>(StringComparer.Ordinal);
            Optional = properties.Where(p => !EntityStructureAnalyzer.IsRequired(p))
                .Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            Policies = entity.Policies
                .GroupBy(p => p.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        }

        /// <summary>
        /// The scope of a hop's condition (<c>advisor where Age &lt; line Qty</c>): <paramref name="entity"/>'s properties
        /// with their declared optionality (the target exists while its condition is evaluated) and the enclosing scope's
        /// binders, which lowering resolves inside the hop too.
        /// </summary>
        public EntityScope(Entity entity, IReadOnlyDictionary<string, string> outerBinders, AnalysisContext? analysis)
            : this(entity, analysis) {
            Binders = new Dictionary<string, string>(outerBinders, StringComparer.Ordinal);
            ThroughHop = true;
        }

        public EntityScope(Entity entity, IReadOnlyDictionary<string, string> outerBinders,
            IReadOnlyDictionary<string, CrossDomainAccessTarget> outerCrossDomainBinders, AnalysisContext? analysis)
            : this(entity, analysis) {
            Binders = new Dictionary<string, string>(outerBinders, StringComparer.Ordinal);
            CrossDomainBinders = new Dictionary<string, CrossDomainAccessTarget>(outerCrossDomainBinders, StringComparer.Ordinal);
            ThroughHop = true;
        }

        private static IReadOnlyList<Property> ScopeProperties(AnalysisContext? analysis, Entity entity) =>
            analysis is not null && analysis.GetTypeLookup()?.Domain is { } domain
                ? DirectRelationshipFacts.GetProperties(domain, entity, analysis)
                : entity.Properties;

        private EntityScope(
            EntityScope outer,
            string binder,
            string entityTypeName,
            CrossDomainAccessTarget? crossDomainTarget = null) : base(outer, StringComparer.Ordinal) {
            Entity = outer.Entity;
            EntityName = outer.EntityName;
            Binders = new Dictionary<string, string>(outer.Binders, StringComparer.Ordinal) { [binder] = entityTypeName };
            var crossDomainBinders = new Dictionary<string, CrossDomainAccessTarget>(outer.CrossDomainBinders, StringComparer.Ordinal);
            if (crossDomainTarget is not null)
                crossDomainBinders[binder] = crossDomainTarget;
            CrossDomainBinders = crossDomainBinders;
            Optional = outer.Optional;
            Policies = outer.Policies;
        }

        public Entity Entity { get; }

        public string EntityName { get; }

        /// <summary>The entity's named policy definitions, resolved as Boolean expressions by <see cref="TryGetPolicy"/>.</summary>
        public IReadOnlyDictionary<string, Policy> Policies { get; }

        public bool TryGetPolicy(string name, out Policy policy) => Policies.TryGetValue(name, out policy!);

        public IReadOnlyDictionary<string, string> Binders { get; }

        public IReadOnlyDictionary<string, CrossDomainAccessTarget> CrossDomainBinders { get; }

        /// <summary>The entity's properties declared <c>optional</c>.</summary>
        public IReadOnlySet<string> Optional { get; }

        /// <summary>True for the scope of a hop's condition (see <c>NullEqualityInsideHop</c>).</summary>
        public bool ThroughHop { get; }

        public EntityScope WithBinder(string binder, string entityTypeName) => new(this, binder, entityTypeName);

        public EntityScope WithCrossDomainBinder(string binder, string entityTypeName, CrossDomainAccessTarget target) =>
            new(this, binder, entityTypeName, target);
    }

    /// <summary>The scope with <paramref name="binder"/> bound to <paramref name="entityTypeName"/>, when both are known.</summary>
    private static Dictionary<string, string> WithBinder(
        Dictionary<string, string> props, string? binder, string? entityTypeName) =>
        props is EntityScope scope && binder is not null && entityTypeName is not null
            ? scope.WithBinder(binder, entityTypeName)
            : props;

    private static Dictionary<string, string> WithBinder(
        Dictionary<string, string> props, string? binder, string? entityTypeName,
        CrossDomainAccessTarget? crossDomainTarget) =>
        props is EntityScope scope && binder is not null && entityTypeName is not null
            ? crossDomainTarget is not null
                ? scope.WithCrossDomainBinder(binder, entityTypeName, crossDomainTarget)
                : scope.WithBinder(binder, entityTypeName)
            : props;

    /// <summary>A primitive type with its domain name dropped (D1); an enum, entity, value type or unresolved name keeps it.</summary>
    private static ExprType WithoutPrimitiveName(ExprType type) =>
        Family(type) is TypeFamily.Text or TypeFamily.Number or TypeFamily.Boolean or TypeFamily.Date
            or TypeFamily.Time or TypeFamily.Duration or TypeFamily.Guid
            ? type with { DomainName = null }
            : type;

    /// <summary>
    /// Numeric arithmetic is the CLR operator's result (the lookup the stamp makes; InferType never reads the stamp
    /// back). Date plus or minus a number keeps the date's type, as the arithmetic arm accepts it; a date minus a
    /// date of one granularity is a duration. Anything else, and numeric operands with no operator (Float with
    /// Decimal), stays Unresolved: the arithmetic arm reports a non-numeric operand, and a consumer of the result
    /// records it for DMSEM006.
    /// </summary>
    private ExprType InferArithmetic(
        AnalysisContext context, DomainExpression expr,
        Dictionary<string, string>? props, Dictionary<string, string>? parameters,
        Dictionary<string, EnumType> enumTypes) {
        var operands = expr.Children.OfType<DomainExpression>().ToList();
        var left = InferType(context, operands[0], props, parameters, enumTypes);
        var right = InferType(context, operands[1], props, parameters, enumTypes);
        // Arithmetic over an operand that may be absent may be absent (the lifted operator).
        var absent = left.Optional || right.Optional;
        if (IsNumeric(left) && IsNumeric(right)) {
            var kind = expr switch {
                Add => Introspection.OperatorKind.Add,
                Subtract => Introspection.OperatorKind.Subtract,
                Multiply => Introspection.OperatorKind.Multiply,
                Modulo => Introspection.OperatorKind.Modulo,
                _ => Introspection.OperatorKind.Divide,
            };
            return context.TypeSystem.Operator(kind, left.Definition!, right.Definition) is { } resolution
                ? new ExprType(resolution.ResultTypeDefinition, Optional: false, DomainName: null).AsOptional(absent)
                : ExprType.Unresolved;
        }
        if (expr is Add or Subtract && IsDate(left) && IsNumeric(right))
            return left with { DomainName = null, Optional = absent };
        // #654: DateTime ± a Duration value keeps the DateTime (the Duration is a TimeSpan on the C# surface).
        if (expr is Add or Subtract && IsDate(left) && Family(right) is TypeFamily.Duration)
            return left with { DomainName = null, Optional = absent };
        // A date difference of one granularity is a duration (the shape rule stays in WalkExpression: T-10b).
        if (expr is Subtract && IsDate(left) && IsDate(right) && !MixedDateGranularity(left, right))
            return Typeless(typeof(TimeSpan)).AsOptional(absent);
        return ExprType.Unresolved;
    }

    /// <summary>
    /// A navigation whose final hop is a condition (<c>advisor where Age &lt; 30</c>), which lowering reads as
    /// <c>rel != null &amp;&amp; condition</c>: never absent, since an unlinked hop makes it false. The one list of
    /// condition shapes; lowering's path-prefix predicate reads it.
    /// </summary>
    internal static bool IsCondition(DomainExpression expr) => IsCondition(expr, null);

    private static bool IsCondition(DomainExpression expr, AnalysisContext? context) => expr switch {
        Comparison or And or Or or Not or Exists or NotExists or AnyExpr or AllExpr or NoneExpr => true,
        RelationshipNavigation inner => IsCondition(inner.TargetProperty, context),
        PropertyAccess property when context is not null
            => context.GetMetadata<PolicyReferenceMetadata>(property) is not null,
        _ => false,
    };

    private static bool IsNavigationToCondition(
        AnalysisContext context, RelationshipNavigation navigation,
        Dictionary<string, string>? props, Dictionary<string, string>? parameters) {
        if (IsCondition(navigation.TargetProperty, context)
            || PathLeafPolicy(context, navigation, props, parameters, out _) is not null)
            return true;
        return ResolveCrossDomainNavigationRoot(context, navigation, props, parameters,
                out var target, out _) == CrossDomainRootStatus.Resolved
            && navigation.TargetProperty is PropertyAccess leaf
            && target!.Surface is { } surface
            && surface.Policies.Contains(leaf.Name, StringComparer.Ordinal)
            && !surface.Fields.Any(field => string.Equals(field.Name, leaf.Name, StringComparison.Ordinal));
    }

    /// <summary>The target entity and policy a path-prefix expression resolves to, or null. A property of the leaf's
    /// name wins (the duplicate structural error owns a property/policy clash); otherwise the target entity's policy
    /// is the predicate the path prefix reads.</summary>
    private static Policy? PathLeafPolicy(
        AnalysisContext context, RelationshipNavigation navigation,
        Dictionary<string, string>? props, Dictionary<string, string>? parameters, out Entity targetEntity) {
        var (target, _) = ResolveNavigationRoot(context, navigation, props, parameters);
        var hop = navigation.TargetProperty;
        while (hop is RelationshipNavigation next && EntityNamed(context, target) is { } current) {
            target = StampNavigationHop(context, current, next);
            hop = next.TargetProperty;
        }
        if (hop is PropertyAccess leaf && EntityNamed(context, target) is { } entity
            && !EffectiveProperties(context, entity).Any(p => string.Equals(p.Name, leaf.Name, StringComparison.Ordinal))
            && entity.Policies.FirstOrDefault(p => string.Equals(p.Name, leaf.Name, StringComparison.Ordinal)) is { } policy) {
            targetEntity = entity;
            return policy;
        }
        targetEntity = null!;
        return null;
    }

    /// <summary>
    /// A navigation to a condition is a condition on the entity its hops reach: it is walked in that entity's scope, with the
    /// enclosing binders and the action's parameters visible as lowering sees them. A Number against Text, an ordering
    /// against `null` and a name the entity does not declare are refused as anywhere else (each failed on a host
    /// unchecked); `line Qty == null` is kept (<c>NullEqualityInsideHop</c>).
    /// </summary>
    private void CheckNavigationCondition(
        AnalysisContext context, RelationshipNavigation navigation,
        Dictionary<string, string> props, Dictionary<string, string>? parameters, Dictionary<string, EnumType> enumTypes) {
        if (!IsNavigationToCondition(context, navigation, props, parameters)) return;
        var (target, _) = ResolveNavigationRoot(context, navigation, props, parameters);
        var hop = navigation.TargetProperty;
        while (hop is RelationshipNavigation next && EntityNamed(context, target) is { } current) {
            target = StampNavigationHop(context, current, next);
            hop = next.TargetProperty;
        }
        if (EntityNamed(context, target) is not { } entity) return;
        var outerBinders = props is EntityScope outer ? outer.Binders : new Dictionary<string, string>(StringComparer.Ordinal);
        var targetProps = new EntityScope(entity, outerBinders, context);
        if (hop is Comparison comparison) {
            var rightProps = ChoosePathComparisonRightScope(context, targetProps, props, parameters, comparison.Right);
            CheckComparisonWithScopes(context, comparison, targetProps, rightProps, parameters, enumTypes,
                leftScopePath: NavigationPathPrefix(navigation));
        }
        else {
            // A policy leaf is stamped here (and its body validated where it is defined); other condition
            // shapes keep the target-scope walk they already had.
            WalkExpression(context, hop, targetProps, parameters, enumTypes);
        }
    }

    /// <summary>The authored hop path of a navigation-to-condition (e.g. <c>entitlementRef.tenant</c>).</summary>
    private static string NavigationPathPrefix(RelationshipNavigation navigation) {
        var parts = new List<string>();
        DomainExpression hop = navigation;
        while (hop is RelationshipNavigation next) {
            parts.Add(next.RelationshipName);
            hop = next.TargetProperty;
        }
        return string.Join('.', parts);
    }

    /// <summary>
    /// The scope for the right operand of a path-prefix comparison: caller preference for an
    /// unqualified property name the enclosing entity declares, or a parameter/binder-rooted path
    /// (`entitlementRef tenant Id == Id` compares the target tenant to the caller's Id), falling back
    /// to the related entity when the caller does not declare it (`document revision == Title` where
    /// only the document has Title). A bare relationship-hop path a caller also declares stays on
    /// the related entity first (ForeignRootedHopAgreeTests).
    /// </summary>
    private static Dictionary<string, string> ChoosePathComparisonRightScope(
        AnalysisContext context,
        Dictionary<string, string> targetProps,
        Dictionary<string, string> outerProps,
        Dictionary<string, string>? parameters,
        DomainExpression expr) {
        bool CallerDeclares(DomainExpression candidate) => candidate switch {
            PropertyAccess pa => parameters?.ContainsKey(pa.Name) == true
                || outerProps.ContainsKey(pa.Name)
                || (outerProps is EntityScope outer && (outer.Binders.ContainsKey(pa.Name)
                    || outer.TryGetPolicy(pa.Name, out _))),
            RelationshipNavigation rn => parameters?.ContainsKey(rn.RelationshipName) == true
                || (outerProps is EntityScope scope && scope.Binders.ContainsKey(rn.RelationshipName)),
            Literal => false,
            _ => candidate.Children.OfType<DomainExpression>().Any(CallerDeclares),
        };
        bool TargetDeclares(DomainExpression candidate) => candidate switch {
            PropertyAccess pa => targetProps.ContainsKey(pa.Name)
                || (targetProps is EntityScope scoped && (scoped.Binders.ContainsKey(pa.Name)
                    || scoped.TryGetPolicy(pa.Name, out _))),
            RelationshipNavigation rn => targetProps is EntityScope scope
                && (scope.Binders.ContainsKey(rn.RelationshipName)
                    || (EntityNamed(context, scope.EntityName) is { } related
                        && ToOneTarget(related, rn.RelationshipName) is not null)),
            Literal => false,
            _ => candidate.Children.OfType<DomainExpression>().Any(TargetDeclares),
        };
        if (CallerDeclares(expr))
            return outerProps;
        return TargetDeclares(expr) ? targetProps : outerProps;
    }

    /// <summary>The entity declared under <paramref name="name"/>, first declaration first (the provider's order).</summary>
    private static Entity? EntityNamed(AnalysisContext context, string? name) =>
        name is null
            ? null
            : context.GetTypeLookup()?.Domain.Types.OfType<Entity>()
                .FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.Ordinal));

    /// <summary>The target of <paramref name="entity"/>'s to-one navigation <paramref name="name"/>; null for a many or unknown one.</summary>
    private static string? ToOneTarget(Entity entity, string name) {
        var navigation = entity.Navigations.FirstOrDefault(n => string.Equals(n.Name, name, StringComparison.Ordinal));
        return navigation?.Cardinality is RelationshipCardinality.OneToOne or RelationshipCardinality.ManyToOne
            ? navigation.Target.TypeName
            : null;
    }

    /// <summary>The type of <paramref name="entity"/>'s property <paramref name="name"/>, with D1's naming.</summary>
    private static ExprType MemberType(
        AnalysisContext context, IEnumerable<Property> properties, string name, Dictionary<string, EnumType> enumTypes) =>
        properties.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal)) is { } property
            ? WithoutPrimitiveName(ResolveName(context, property.Type.TypeName, enumTypes))
            : ExprType.Unresolved;

    /// <summary>
    /// A path-prefix read (<c>part Qty</c>, to-one hops <c>loan book Title</c>), a binder read (<c>line Qty</c>, a peer's
    /// <c>o Code</c>) or a read rooted at an entity-typed parameter (<c>lead Name</c>): the final property's type. A hop
    /// whose target is an expression (<c>line Qty &gt; 1</c>, <c>advisor where Age &lt; mentor Age</c>) is that
    /// expression's type in the target entity's scope. A many hop, an unknown hop or property, or a scope with no entity
    /// stays Unresolved; the policy, effect and subscription passes report those shapes.
    /// </summary>
    private ExprType InferNavigation(
        AnalysisContext context, RelationshipNavigation navigation,
        Dictionary<string, string>? props, Dictionary<string, string>? parameters, Dictionary<string, EnumType> enumTypes) {
        if (context.GetMetadata<CrossDomainMemberReadMetadata>(navigation) is { } crossRead)
            return crossRead.Field is { } readField
                ? ResolveName(context, readField.TypeName, enumTypes)
                : BooleanFamily;
        if (TryHandleCrossDomainNavigation(context, navigation, props, parameters, enumTypes, reportErrors: false, out var crossType))
            return crossType;
        var (target, _) = ResolveNavigationRoot(context, navigation, props, parameters);
        var hop = navigation.TargetProperty;
        while (EntityNamed(context, target) is { } current) {
            var currentProperties = EffectiveProperties(context, current);
            switch (hop) {
                case PropertyAccess property:
                    if (currentProperties.Any(p => string.Equals(p.Name, property.Name, StringComparison.Ordinal)))
                        return MemberType(context, currentProperties, property.Name, enumTypes);
                    if (current.Policies.FirstOrDefault(p =>
                            string.Equals(p.Name, property.Name, StringComparison.Ordinal)) is { } policy) {
                        context.SetMetadata(property, new PolicyReferenceMetadata(policy, current));
                        return BooleanFamily;
                    }
                    return MemberType(context, currentProperties, property.Name, enumTypes);
                case RelationshipNavigation next:
                    target = StampNavigationHop(context, current, next);
                    hop = next.TargetProperty;
                    continue;
                default:
                    return WithoutPrimitiveName(InferType(context, hop, new EntityScope(current, context), null, enumTypes));
            }
        }
        return ExprType.Unresolved;
    }

    /// <summary>
    /// A bare name that is a binder in scope or the scope entity's to-one navigation, read as a value (an invoke
    /// argument <c>item: widget</c>): the entity it refers to. Null otherwise.
    /// </summary>
    private static string? ReferencedEntity(AnalysisContext context, string name, Dictionary<string, string>? props) =>
        props is not EntityScope scope
            ? null
            : scope.Binders.TryGetValue(name, out var bound)
                ? bound
                : EntityNamed(context, scope.EntityName) is { } entity ? ToOneTarget(entity, name) : null;

    /// <summary>
    /// The entity a navigation's first hop reaches and the parameter/binder that roots it, if any, and stamps the
    /// shared <see cref="PathRootMetadata"/> on the node. Precedence matches lowering: an in-scope binder, then an
    /// entity-typed action parameter (which shadows a same-named related-entity navigation in an action scope), then
    /// the scope entity's to-one navigation. Null when none applies.
    /// </summary>
    private static (string? EntityName, string? ParameterName) ResolveNavigationRoot(
        AnalysisContext context, RelationshipNavigation navigation,
        Dictionary<string, string>? props, Dictionary<string, string>? parameters) {
        var name = navigation.RelationshipName;
        string? entityName = null;
        string? parameterName = null;
        if (props is EntityScope scope) {
            if (scope.Binders.TryGetValue(name, out var bound)) {
                entityName = bound;
                parameterName = name;
            }
            else if (EntityNamed(context, scope.EntityName) is { } entity && ToOneTarget(entity, name) is { } toOne) {
                entityName = toOne;
            }
            else if (parameters?.TryGetValue(name, out var parameterType) == true
                     && EntityNamed(context, parameterType) is { } parameterEntity) {
                entityName = parameterEntity.Name;
                parameterName = name;
            }
        }
        else if (parameters?.TryGetValue(name, out var parameterType) == true
                 && EntityNamed(context, parameterType) is { } parameterEntity) {
            entityName = parameterEntity.Name;
            parameterName = name;
        }
        context.SetMetadata(navigation, new PathRootMetadata(parameterName, entityName));
        return (entityName, parameterName);
    }

    /// <summary>Resolves and stamps one nested path hop on <paramref name="current"/>'s to-one navigation.</summary>
    private static string? StampNavigationHop(AnalysisContext context, Entity current, RelationshipNavigation next) {
        var target = ToOneTarget(current, next.RelationshipName);
        context.SetMetadata(next, new PathRootMetadata(null, target));
        return target;
    }

    /// <summary>
    /// The entity a quantifier, <c>count</c> or <c>sum</c> ranges over: the target of the scope entity's relationship.
    /// Null without an entity scope (a function body) or for an unknown relationship (A10).
    /// </summary>
    private static Entity? QuantifiedEntity(AnalysisContext context, DomainExpression expr, Dictionary<string, string>? props) {
        var relationship = expr switch {
            AnyExpr a => a.RelationshipName,
            AllExpr a => a.RelationshipName,
            NoneExpr n => n.RelationshipName,
            CountExpr c => c.RelationshipName,
            SumExpr s => s.RelationshipName,
            _ => null,
        };
        return relationship is not null && props is EntityScope scope && EntityNamed(context, scope.EntityName) is { } entity
            ? EntityNamed(context, entity.Navigations
                .FirstOrDefault(n => string.Equals(n.Name, relationship, StringComparison.Ordinal))?.Target.TypeName)
            : null;
    }

    /// <summary>
    /// An owned access <c>Owned Member</c> (IR only; lowered as <c>this.Owned.Member</c>): the member's type on the
    /// value type of the entity's <c>Owned</c> property, or on the target of its to-one navigation <c>Owned</c>.
    /// The value type is the first declared under that name, as the provider resolves it. Anything else stays
    /// Unresolved; <c>PolicyConstraintAnalyzer</c> reports an unknown owned name.
    /// </summary>
    private static ExprType InferOwned(
        AnalysisContext context, OwnedAccess owned,
        Dictionary<string, string>? props, Dictionary<string, EnumType> enumTypes) {
        if (props is not EntityScope scope
            || EntityNamed(context, scope.EntityName) is not { } entity
            || owned.Inner is not PropertyAccess member)
            return ExprType.Unresolved;
        if (EffectiveProperties(context, entity).FirstOrDefault(p => string.Equals(p.Name, owned.OwnedName, StringComparison.Ordinal)) is { } property) {
            return context.GetTypeLookup()?.Domain.Types.OfType<Ontology.ValueType>()
                .FirstOrDefault(v => string.Equals(v.Name, property.Type.TypeName, StringComparison.Ordinal)) is { } valueType
                ? MemberType(context, valueType.Properties, member.Name, enumTypes)
                : ExprType.Unresolved;
        }
        return EntityNamed(context, ToOneTarget(entity, owned.OwnedName)) is { } target
            ? MemberType(context, EffectiveProperties(context, target), member.Name, enumTypes)
            : ExprType.Unresolved;
    }

    /// <summary>
    /// <c>sum Rel P</c>: <see cref="DomainTypeModel.SumResult"/> of <c>P</c> on the relationship's target. The type is
    /// stated on the node as <see cref="TypedExpressionMetadata"/>; its readers are the analysis-and-lowering agreement
    /// tests (<c>AnalysisGateParityTests.Sum_UnderClrOverride_AnalysisAndLoweringAgree</c> and
    /// <c>Sum_WithoutOverride_AnalysisAndLoweringAgreeOnDecimal</c>), which compare it with lowering's seed; no
    /// production pass reads it (lowering recomputes <c>SumResult</c>). A sum this cannot type (no entity scope, an
    /// unknown relationship or property, a non-numeric property) is Unresolved (T-05b, #846): the shared sum check
    /// reports a non-numeric or unknown property in every position, and a consumer records the rest for DMSEM006.
    /// </summary>
    private static ExprType InferSum(AnalysisContext context, SumExpr sum, Dictionary<string, string>? props) {
        if (QuantifiedEntity(context, sum, props) is { } target
            && EffectiveProperties(context, target).FirstOrDefault(p => string.Equals(p.Name, sum.PropertyName, StringComparison.Ordinal)) is { } property
            && ModelOf(context) is { } model
            && model.SumResult(model.OfProperty(property)) is { IsResolved: true } result) {
            context.SetMetadata(sum, new TypedExpressionMetadata(result));
            return result;
        }
        return ExprType.Unresolved;
    }

    /// <summary>
    /// Unary minus is the platform's unary operator for the operand's type: the result type the type system
    /// resolves is kept with no domain name (as arithmetic results are), and an operand with no operator stays
    /// Unresolved so the consuming site records it (DMSEM006). A nullable operand lifts, as C# does.
    /// </summary>
    private ExprType InferNegate(
        AnalysisContext context, Negate negate,
        Dictionary<string, string>? props, Dictionary<string, string>? parameters,
        Dictionary<string, EnumType> enumTypes) {
        var operand = InferType(context, negate.Operand, props, parameters, enumTypes);
        if (operand.Definition is not { } definition)
            return ExprType.Unresolved;
        return context.TypeSystem.Operator(Introspection.OperatorKind.UnaryMinus, definition, right: null)?.ResultTypeDefinition
            is { } result
            ? new ExprType(result, Optional: false, DomainName: null).AsOptional(operand.Optional)
            : ExprType.Unresolved;
    }

    /// <summary>
    /// True when <paramref name="name"/> is a property <paramref name="props"/> declares <c>optional</c>. A parameter is
    /// never optional: an action or function parameter has no <c>optional</c> form.
    /// </summary>
    private static bool IsOptionalProperty(string name, Dictionary<string, string>? props) =>
        props is EntityScope scope && scope.Optional.Contains(name);

    private static string? ResolvePropertyType(string name, Dictionary<string, string>? props, Dictionary<string, string>? parameters) {
        if (props?.TryGetValue(name, out var pt) == true) return pt;
        if (parameters?.TryGetValue(name, out var ptype) == true) return ptype;
        return null;
    }

    // ── name resolution (the one resolver) ──────────────────────

    /// <summary>
    /// The domain type model of this run: stamped on the <see cref="Domain"/> node by <see cref="Analyze"/>;
    /// resolved lazily from the type lookup's domain for a walk that did not start at the Domain root, so
    /// there is one resolver. Null when there is no domain at all.
    /// </summary>
    private static DomainTypeModel? ModelOf(AnalysisContext context) =>
        context.GetTypeLookup()?.Domain is { } domain ? DomainTypeModel.Of(context, domain) : null;

    /// <summary>
    /// Resolves a domain type name through the run's type model (<see cref="DomainTypeModel.Resolve"/>): the one
    /// resolver, so a pack override or a lowercase CLR spelling means here what it means to lowering (fork B). A name
    /// the model cannot resolve keeps its name with no definition: untyped, never compatible (T-05b).
    /// </summary>
    private static ExprType ResolveName(
        AnalysisContext context, string name, Dictionary<string, EnumType> enumTypes) {
        var model = ModelOf(context);
        if (enumTypes.TryGetValue(name, out var declaredEnum)) {
            if (model?.Resolve(name) is { IsResolved: true } enumType && Family(enumType) is TypeFamily.Enum)
                return enumType;
            // The model resolves a name first-wins, so an entity declared before an enum of the same name
            // hides it; the declared enum is still the enum (as it was before the move).
            if (context.GetTypeLookup()?.Domain is { } domain
                && new DomainTypeModel(new Domain(domain.Name, [declaredEnum]), RuntimeAnalysisCache.Session(domain).TypeMaps, context.TypeSystem)
                    .Resolve(name) is { IsResolved: true } own)
                return own;
            return new ExprType(null, false, name);
        }
        return model?.Resolve(name) is { IsResolved: true } modeled ? modeled : new ExprType(null, false, name);
    }
}