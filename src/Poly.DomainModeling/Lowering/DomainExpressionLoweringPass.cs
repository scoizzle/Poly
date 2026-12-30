using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Dispatch;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// Lowers a DomainExpression tree into the shared Syntax AST
/// (<see cref="Syntax.Nodes"/>), which the language VM executes and
/// CSharpWriter prints.
/// </summary>
/// <remarks>
/// Domain-specific nodes (OwnedAccess, RelationshipNavigation)
/// are structurally unfolded into nested Member chains.
/// Existence queries (Exists/NotExists) become null comparisons.
/// Arithmetic, boolean, and comparison nodes map 1:1 to their Syntax AST
/// counterparts. Filtered quantifiers become foreach loops whose statements
/// sit immediately before the statement that reads the result.
/// </remarks>
public sealed partial class DomainExpressionLoweringPass : DomainExpressionDispatch<LoweredExpression> {
    private readonly LoweringContext _context;
    private readonly IReadOnlyDictionary<string, Node> _parameters;
    private readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, Node>>? _peerFieldParameters;
    private readonly HashSet<string>? _actionParameterNames;
    private readonly Func<string, string>? _navigationNameResolver;
    private readonly Func<string, bool>? _isCollectionNavigation;
    private readonly Func<string, string?>? _propertyTypeResolver;
    private readonly Domain _domain;
    private readonly INodeMetadataProvider _analysis;
    private readonly ExpressionMeaning _meaning;
    private readonly ExpressionFormRegistry? _forms;
    private Node _currentSubject = null!;
    private readonly LocalNames _names;
    private readonly Dictionary<Node, PathRootMetadata> _pathMetadataOverrides;
    private IReadOnlyList<string> _activeCalls = [];
    private bool _suppressNamedMemberUnwrap;

    /// <summary>
    /// Creates a pass using context from a <see cref="LoweringContext"/>.
    /// The instance root is the <c>subject</c> passed to <see cref="LowerExpression"/>
    /// and <see cref="Lower"/> (<see cref="LoweringContext.Subject"/> is not read
    /// by this pass). Names in
    /// <see cref="LoweringContext.ActionParameterNames"/> render as bare parameters
    /// instead of <c>this.name</c>.
    /// <see cref="LoweringContext.NavigationNameResolver"/> maps DSL relationship
    /// names to generated member names (pascal-cased navs).
    /// <see cref="LoweringContext.SourceEntityName"/> is the entity used to resolve
    /// relationship targets and enum literals. For path-prefix hops and quantifier
    /// bodies, only that name and the enum map switch to the target entity; the
    /// property-type, navigation-name and collection resolvers stay scoped to the
    /// source entity, and binder roots keep the source name and enum map.
    /// </summary>
    public DomainExpressionLoweringPass(LoweringContext context) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(context.Analysis);
        ArgumentNullException.ThrowIfNull(context.Domain);
        _pathMetadataOverrides = context.PathMetadataOverrides ?? new Dictionary<Node, PathRootMetadata>();
        _context = context with { Names = context.Names ?? new LocalNames(), PathMetadataOverrides = _pathMetadataOverrides };
        _names = _context.Names!;
        _parameters = context.Parameters ?? new Dictionary<string, Node>();
        _peerFieldParameters = context.PeerFieldParameters;
        _actionParameterNames = context.ActionParameterNames;
        _navigationNameResolver = context.NavigationNameResolver;
        _isCollectionNavigation = context.IsCollectionNavigation;
        _propertyTypeResolver = context.PropertyTypeResolver;
        _domain = context.Domain;
        _analysis = context.Analysis;
        _meaning = context.Meaning ?? ExpressionMeaning.Empty;
        _forms = context.Forms;
    }

    private ExpressionMeaning EffectiveMeaning {
        get {
            if (_meaning.Lowering.Handlers.Count > 0)
                return _meaning;
            return RuntimeAnalysisCache.MeaningFor(_domain);
        }
    }

    private ExpressionFormRegistry EffectiveForms =>
        _forms ?? RuntimeAnalysisCache.FormsFor(_domain);

    /// <summary>The shared analysis path-root metadata for a node, including a synthesized path node.</summary>
    private PathRootMetadata? PathMetadata(DomainExpression node) =>
        _pathMetadataOverrides.TryGetValue(node, out var inherited)
            ? inherited
            : _analysis.GetMetadata<PathRootMetadata>(node);

    /// <summary>
    /// Resolves a subscriber-only peer field read (<c>binder field</c> or <c>binder.field</c>) to its
    /// carried scalar parameter node. Null when the expression is not a peer field read in this context.
    /// </summary>
    internal bool TryResolvePeerField(DomainExpression expression, out Node value) {
        value = null!;
        if (_peerFieldParameters is null)
            return false;
        if (expression is RelationshipNavigation navigation
            && navigation.TargetProperty is PropertyAccess leaf
            && _peerFieldParameters.TryGetValue(navigation.RelationshipName, out var navigationFields)
            && navigationFields.TryGetValue(leaf.Name, out var navigationValue)) {
            value = navigationValue;
            return true;
        }
        if (expression is MemberAccess member) {
            var root = PeerBindingRoot(member.Target);
            if (root is not null
                && _peerFieldParameters.TryGetValue(root, out var memberFields)
                && memberFields.TryGetValue(member.MemberName, out var memberValue)) {
                value = memberValue;
                return true;
            }
        }
        return false;
    }

    private static string? PeerBindingRoot(DomainExpression expression) => expression switch {
        PropertyAccess property => property.Name,
        ParameterAccess parameter => parameter.Name,
        MemberAccess member => PeerBindingRoot(member.Target),
        _ => null,
    };

    /// <summary>The bound parameter node a stamped path root names; fail closed when no binding exists.</summary>
    private Node ParameterSubject(string name) {
        if (_parameters.TryGetValue(name, out var bound)) return bound;
        if (_actionParameterNames?.Contains(name) == true) return new Parameter(name);
        throw new InvalidOperationException(
            $"Path-prefix root '{name}' names a parameter that is not bound in this lowering context.");
    }

    /// <summary>
    /// Lowers <paramref name="expression"/> to statements plus a value, using
    /// <paramref name="subject"/> as the current-instance root. Callers that emit
    /// a surrounding statement place the statements immediately before it via
    /// <see cref="LoweredExpression.Before"/>.
    /// </summary>
    public LoweredExpression LowerExpression(DomainExpression expression, Node subject) {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(subject);
        _currentSubject = subject;
        var lowered = Route(expression);
        if (expression.Location is not { Line: > 0 } location || lowered.Value.Location is not null)
            return lowered;
        return lowered with { Value = lowered.Value is Variable or Parameter ? lowered.Value : lowered.Value with { Id = lowered.Value.Id, Location = location } };
    }

    /// <summary>
    /// Lowers the expression to a single Syntax node for callers that compile it
    /// on its own (policy Evaluate, VM). When the expression produced statements,
    /// they wrap the value in a Block.
    /// </summary>
    public Node Lower(DomainExpression expression, Node subject) {
        var lowered = LowerExpression(expression, subject);
        return lowered.Statements.Count == 0
            ? lowered.Value
            : new Block([.. lowered.Statements, lowered.Value], lowered.Variables);
    }

    protected override LoweredExpression Default() => throw new NotSupportedException(
        $"DomainExpression node type is not supported");

    /// <summary>Pascal-cases a relationship hop name the resolver did not map
    /// (nested navs on target entities); uses the resolver's mapping when present.</summary>
    private string ResolveNavName(string name) {
        var resolved = _navigationNameResolver?.Invoke(name) ?? name;
        return resolved == name ? DomainModuleLowering.ToPascalCase(name) : resolved;
    }

    /// <summary>
    /// A path-prefix leaf is a predicate when it is a condition shape or a named policy reference
    /// (resolved by analysis and stamped on the leaf). A policy on a linked target is the target's
    /// predicate; an unlinked target answers false.
    /// </summary>
    private bool IsPathPrefixPredicate(DomainExpression expr) =>
        ExpressionTypeAnalyzer.IsCondition(expr)
        || (expr is PropertyAccess property
            && _analysis.GetMetadata<PolicyReferenceMetadata>(property) is not null)
        || (expr is RelationshipNavigation navigation && IsPathPrefixPredicate(navigation.TargetProperty));

    /// <summary>
    /// True when the value lowered for <paramref name="value"/> can be absent at run time: <c>null</c>, a read of an optional
    /// property (on this entity, or the final member of a to-one or binder hop), a <c>match</c> with such an arm, or arithmetic
    /// over such an operand. A parameter, a literal, a required read or a condition is never absent; an assign guard tests
    /// presence only for a value that can be absent (<c>!= null</c> over a non-nullable value is CS0472, always true).
    /// <paramref name="binderEntity"/> names the entity a <c>for</c> binder iterates; an unknown one counts as absent.
    /// </summary>
    internal bool MayBeAbsent(DomainExpression value, Func<string, string?>? binderEntity = null) {
        if (TryResolvePeerField(value, out _))
            return false;
        return value switch {
        Literal { Value: null } => true,
        PropertyAccess property => !_parameters.ContainsKey(property.Name)
            && _actionParameterNames?.Contains(property.Name) != true
            && IsOptionalMember(_context.SourceEntityName, property.Name),
        RelationshipNavigation navigation when _analysis.GetMetadata<CrossDomainMemberReadMetadata>(navigation) is not null => false,
        RelationshipNavigation navigation => !IsPathPrefixPredicate(navigation.TargetProperty)
            && NavigationReadMayBeAbsent(navigation, binderEntity),
        MatchExpr match => match.Arms.Select(a => a.Value).Append(match.Else).Any(arm => MayBeAbsent(arm, binderEntity)),
        Ontology.Add or Ontology.Subtract or Ontology.Multiply or Ontology.Divide or Ontology.Modulo
            or Ontology.Negate =>
                value.Children.OfType<DomainExpression>().Any(operand => MayBeAbsent(operand, binderEntity)),
        _ => false,
        };
    }

    private bool NavigationReadMayBeAbsent(RelationshipNavigation navigation, Func<string, string?>? binderEntity) {
        var meta = PathMetadata(navigation);
        var entityName = meta is not null
            ? meta.TargetEntityName
            : _parameters.ContainsKey(navigation.RelationshipName)
                ? (_context.ParameterEntityTypes is { } parameterTypes
                        && parameterTypes.TryGetValue(navigation.RelationshipName, out var parameterEntity)
                        ? parameterEntity
                        : binderEntity?.Invoke(navigation.RelationshipName))
                : ResolveRelationshipTarget(navigation.RelationshipName);
        var hop = navigation.TargetProperty;
        while (hop is RelationshipNavigation next) {
            var nextMeta = PathMetadata(next);
            entityName = nextMeta is not null
                ? nextMeta.TargetEntityName
                : EntityOf(entityName)?.Navigations.FirstOrDefault(n =>
                    string.Equals(n.Name, next.RelationshipName, StringComparison.Ordinal))?.Target.TypeName;
            hop = next.TargetProperty;
        }
        return hop is not PropertyAccess leaf || EntityOf(entityName) is null || IsOptionalMember(entityName, leaf.Name);
    }

    private Entity? EntityOf(string? name) =>
        name is null ? null : _domain.Types.OfType<Entity>().FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.Ordinal));

    /// <summary>True when <paramref name="relationshipName"/> is a required to-one on <paramref name="entityName"/>;
    /// the generated property is non-nullable, so path reads need no hop null check (#1600).</summary>
    private bool IsRequiredToOne(string? entityName, string relationshipName) =>
        EntityOf(entityName)?.Navigations.FirstOrDefault(n =>
            string.Equals(n.Name, relationshipName, StringComparison.Ordinal))?.IsRequiredToOne() == true;

    private bool IsOptionalMember(string? entityName, string member) =>
        EntityOf(entityName) is { } entity
        && DirectRelationshipFacts.TryGetProperty(_domain, entity, member, _analysis, out var property)
        && !EntityStructureAnalyzer.IsRequired(property);

    private LoweredExpression Route(DomainExpression expr, Node subject) {
        var saved = _currentSubject;
        _currentSubject = subject;
        try { return Route(expr); }
        finally { _currentSubject = saved; }
    }

    private bool IsCollectionNav(string name) =>
        _isCollectionNavigation?.Invoke(name) == true;

    private string? ResolveRelationshipTarget(string relationshipName) {
        if (_context.SourceEntityName is null)
            return null;
        var source = _domain.Types.OfType<Entity>().FirstOrDefault(e =>
            string.Equals(e.Name, _context.SourceEntityName, StringComparison.Ordinal));
        var rel = source?.Navigations.FirstOrDefault(n =>
            string.Equals(n.Name, relationshipName, StringComparison.Ordinal));
        return rel?.Target.TypeName;
    }

    /// <summary>
    /// Lowers <paramref name="expression"/> against <paramref name="subject"/> using
    /// <paramref name="entityName"/> as the entity whose members the subject exposes
    /// (that entity's SourceEntityName and enum map). Path-prefix hops and quantifier
    /// bodies share this so nested resolution sees the target. Shares this pass's
    /// local-name generator. A quantifier body is a <paramref name="condition"/>.
    /// </summary>
    private LoweredExpression LowerAgainstEntity(
        string? entityName, DomainExpression expression, Node subject, bool condition = false,
        Node? subjectPresence = null) {
        var nested = EntityPass(entityName);
        nested._subjectPresence = subjectPresence;
        return condition ? nested.LowerCondition(expression, subject) : nested.LowerExpression(expression, subject);
    }

    /// <summary>A lowering pass reading <paramref name="entityName"/> as its source entity and enum map.</summary>
    private DomainExpressionLoweringPass EntityPass(string? entityName) {
        IReadOnlyDictionary<string, string>? enums = _context.EnumPropertyNames;
        if (entityName is not null) {
            var targetEntity = _domain.Types.OfType<Entity>().FirstOrDefault(e =>
                string.Equals(e.Name, entityName, StringComparison.Ordinal));
            if (targetEntity is not null)
                enums = DomainModuleLowering.GetEnumPropertyNames(
                    targetEntity, _domain, _analysis);
        }
        return new DomainExpressionLoweringPass(_context with {
            EnumPropertyNames = enums,
            SourceEntityName = entityName ?? _context.SourceEntityName
        });
    }

    /// <summary>
    /// The entity and subject node reached by a path-prefix expression's navigation hops, and the
    /// leaf property it reads. Used to evaluate a path comparison's right operand in the related
    /// entity's scope when that entity declares the name, falling back to the enclosing entity.
    /// </summary>
    private bool PathTarget(RelationshipNavigation leftPath, out Entity? targetEntity, out Node targetSubject) {
        targetEntity = EntityOf(_context.SourceEntityName);
        targetSubject = _currentSubject;
        DomainExpression hop = leftPath;
        while (hop is RelationshipNavigation navigation) {
            var meta = PathMetadata(navigation);
            var parameterName = meta?.ParameterName
                ?? (meta is null && _parameters.ContainsKey(navigation.RelationshipName) ? navigation.RelationshipName : null);
            if (parameterName is not null) {
                targetSubject = ParameterSubject(parameterName);
                targetEntity = EntityOf(meta?.TargetEntityName
                    ?? (_context.ParameterEntityTypes is { } types
                        && types.TryGetValue(parameterName, out var typeName) ? typeName : null));
            }
            else {
                targetSubject = new Member(targetSubject, ResolveNavName(navigation.RelationshipName));
                targetEntity = EntityOf(meta?.TargetEntityName
                    ?? targetEntity?.Navigations.FirstOrDefault(n =>
                        string.Equals(n.Name, navigation.RelationshipName, StringComparison.Ordinal))?.Target.TypeName
                    ?? ResolveRelationshipTarget(navigation.RelationshipName));
            }
            hop = navigation.TargetProperty;
        }
        return targetEntity is not null;
    }

    /// <summary>
    /// The right operand of a path-prefix comparison resolves in the caller's scope when the caller
    /// declares the name (caller preference), and in the related entity's scope only when it does not.
    /// </summary>
    private bool RightResolvesInTargetScope(DomainExpression expr, Entity? targetEntity) {
        if (targetEntity is null) return false;
        if (CallerScopeDeclares(expr)) return false;
        switch (expr) {
            case PropertyAccess pa:
                if (_analysis.GetMetadata<PolicyReferenceMetadata>(pa) is not null)
                    return true;
                return _parameters.ContainsKey(pa.Name) != true
                    && _actionParameterNames?.Contains(pa.Name) != true
                    && DirectRelationshipFacts.TryGetProperty(_domain, targetEntity, pa.Name, _analysis, out _);
            case RelationshipNavigation rn:
                var rootMeta = PathMetadata(rn);
                if (rootMeta is not null)
                    return rootMeta.ParameterName is null
                        && targetEntity.Navigations.Any(n =>
                            string.Equals(n.Name, rn.RelationshipName, StringComparison.Ordinal));
                if (_parameters.ContainsKey(rn.RelationshipName)
                    || _actionParameterNames?.Contains(rn.RelationshipName) == true)
                    return false;
                return targetEntity.Navigations.Any(n =>
                    string.Equals(n.Name, rn.RelationshipName, StringComparison.Ordinal));
            default:
                return expr.Children.OfType<DomainExpression>().Any(child => RightResolvesInTargetScope(child, targetEntity));
        }
    }

    /// <summary>True when the enclosing entity's scope (its members, policies, binders or action parameters) declares the name.</summary>
    private bool CallerScopeDeclares(DomainExpression expr) {
        var caller = EntityOf(_context.SourceEntityName);
        switch (expr) {
            case PropertyAccess pa:
                if (_parameters.ContainsKey(pa.Name) || _actionParameterNames?.Contains(pa.Name) == true)
                    return true;
                return caller is not null
                    && (DirectRelationshipFacts.TryGetProperty(_domain, caller, pa.Name, _analysis, out _)
                        || caller.Policies.Any(p => string.Equals(p.Name, pa.Name, StringComparison.Ordinal)));
            case RelationshipNavigation rn:
                if (PathMetadata(rn)?.ParameterName is not null)
                    return true;
                return _parameters.ContainsKey(rn.RelationshipName)
                    || _actionParameterNames?.Contains(rn.RelationshipName) == true;
            case Poly.DomainModeling.Ontology.Literal:
                return false;
            default:
                return expr.Children.OfType<DomainExpression>().Any(CallerScopeDeclares);
        }
    }

    /// <summary>
    /// Lowers <paramref name="value"/> into <paramref name="target"/>'s type — the one
    /// place a value-to-target-type decision is made for an expression. Callers use it
    /// *instead of* <see cref="LowerExpression"/>, never after it. Order: a
    /// <see cref="MatchExpr"/> builds its chain against the target; a clock/session fold
    /// adapts to the target; an enum member (string literal or bare identifier) becomes
    /// qualified member access unless it shadows a property or a parameter; anything
    /// else lowers normally. An unresolvable target leaves the value untouched.
    /// </summary>
    internal LoweredExpression AdaptTo(DomainExpression value, DomainTypeReference target, Node subject) {
        var saved = _currentSubject;
        _currentSubject = subject;
        try { return Adapt(value, target); }
        finally { _currentSubject = saved; }
    }

    private LoweredExpression Adapt(DomainExpression value, DomainTypeReference target) {
        if (value is MatchExpr match)
            return LowerMatch(match, target);
        if (value is Literal { Value: null })
            return LoweredExpression.Of(TargetTypeAdapter.Adapt(new Constant(null), target, _context));

        if (EffectLoweringPass.LowerDefaultExpression(
                value, new NamedTypeReference(target.TypeName), EffectiveMeaning, EffectiveForms) is { } runtime)
            return LoweredExpression.Of(TargetTypeAdapter.Adapt(runtime, target, _context));

        if (DomainModuleLowering.TryResolveEnumType(_domain, _analysis, target.TypeName, out var enumType)
            && enumType is not null) {
            // String-literal member: Kind: "Keyword".
            if (value is Literal { Value: string member } && member.Length > 0
                && enumType.MemberNames.Contains(member, StringComparer.Ordinal))
                return LoweredExpression.Of(new Member(new NamedTypeReference(enumType.Name), member));
            // Bare identifier member: Kind: Keyword. A name that shadows a property or
            // a parameter stays an instance read (rows 7 and 8 of #495's guard set).
            if (value is PropertyAccess access && !Shadows(access.Name)
                && enumType.MemberNames.Contains(access.Name, StringComparer.Ordinal))
                return LoweredExpression.Of(new Member(new NamedTypeReference(enumType.Name), access.Name));
        }

        // No node-level rewrite for the general case: an integral literal assigned to a
        // Decimal slot is left as-is (the corpus prints 0L there; the analyzer wraps the
        // Assignment in the implicit conversion). A Conditional arm gets no such wrap, so
        // match arms are adapted in LowerMatch's Arm (#605). The only other Decimal constant
        // lowering rewrites is the default-constant arm in LowerDefaultConstantNode (#511, E5).
        // TargetTypeAdapter.Adapt stays the #683 contract for consumers that adapt an
        // already-lowered value.
        return Route(value);
    }

    /// <summary>
    /// The enum type of the other side of a comparison, when that side reads an
    /// enum-typed property. A null or empty <see cref="LoweringContext.EnumPropertyNames"/>
    /// map means "no enum properties are known here" (a function body, a nested binder):
    /// a lookup miss, not a second lowering mode.
    /// </summary>
    private DomainTypeReference? EnumTargetOf(DomainExpression expr) {
        if (expr is RelationshipNavigation navigation) {
            if (!TryResolvePathLeaf(navigation, out _, out var pathProperty)
                || pathProperty is null
                || !DomainModuleLowering.TryResolveEnumType(_domain, _analysis, pathProperty.Type.TypeName, out var pathEnum)
                || pathEnum is null)
                return null;
            return new DomainTypeReference(pathEnum.Name);
        }
        if (expr is not PropertyAccess property)
            return null;
        var enumTypeName = EnumTypeNameOf(property.Name);
        return enumTypeName is null ? null : new DomainTypeReference(enumTypeName);
    }

    /// <summary>The enum type a bare/action-parameter name or entity enum property carries, if any.</summary>
    private string? EnumTypeNameOf(string name) {
        if (_context.EnumPropertyNames?.TryGetValue(name, out var propertyEnum) == true)
            return propertyEnum;
        return _context.ActionEnumParameterNames?.TryGetValue(name, out var parameterEnum) == true
            ? parameterEnum
            : null;
    }

    /// <summary>The leaf property access of a path-prefix expression, or null.</summary>
    private static PropertyAccess? PathLeaf(DomainExpression expression) => expression switch {
        PropertyAccess leaf => leaf,
        RelationshipNavigation navigation => PathLeaf(navigation.TargetProperty),
        _ => null,
    };

    /// <summary>
    /// Resolves the entity and declared property a path-prefix expression lands on. A binder root
    /// resolves through <see cref="LoweringContext.ParameterEntityTypes"/>; an ordinary root walks
    /// relationships from the source entity. Null when any hop is unknown.
    /// </summary>
    private bool TryResolvePathLeaf(DomainExpression expr, out Entity? entity, out Property? property) {
        entity = null;
        property = null;
        if (expr is PropertyAccess direct) {
            entity = EntityOf(_context.SourceEntityName);
            if (entity is not null
                && DirectRelationshipFacts.TryGetProperty(_domain, entity, direct.Name, _analysis, out var found)) {
                property = found;
                return true;
            }
            property = null;
            return false;
        }
        if (expr is not RelationshipNavigation navigation)
            return false;
        DomainExpression hop = navigation;
        while (hop is RelationshipNavigation nav) {
            var meta = PathMetadata(nav);
            if (meta is not null) {
                entity = EntityOf(meta.TargetEntityName);
            }
            else if (_parameters.ContainsKey(nav.RelationshipName)) {
                entity = _context.ParameterEntityTypes is { } types
                    && types.TryGetValue(nav.RelationshipName, out var boundTypeName)
                    ? EntityOf(boundTypeName)
                    : null;
            }
            else if (entity is not null || hop == navigation) {
                var source = hop == navigation ? EntityOf(_context.SourceEntityName) : entity;
                entity = EntityOf(source?.Navigations.FirstOrDefault(n =>
                        string.Equals(n.Name, nav.RelationshipName, StringComparison.Ordinal))?.Target.TypeName
                    ?? ResolveRelationshipTarget(nav.RelationshipName));
            }
            hop = nav.TargetProperty;
        }
        if (hop is not PropertyAccess leaf)
            return false;
        if (entity is not null
            && DirectRelationshipFacts.TryGetProperty(_domain, entity, leaf.Name, _analysis, out var foundLeaf)) {
            property = foundLeaf;
            return true;
        }
        property = null;
        return false;
    }

    /// <summary>
    /// True when a bare name must stay an instance read instead of becoming an enum
    /// member: an action parameter of the action being lowered (parameters win in
    /// <see cref="PropertyAccess"/>), a property in the subject's enum map, or a
    /// property of the source entity. Deliberately not
    /// <see cref="LoweringContext.PropertyTypeResolver"/>: that resolver merges in the
    /// parameters of every action on the entity, so a member named like ANOTHER
    /// action's parameter would stop qualifying (B1).
    /// </summary>
    private bool Shadows(string name) =>
        _actionParameterNames?.Contains(name) == true
        || _context.EnumPropertyNames?.ContainsKey(name) == true
        || _context.ActionEnumParameterNames?.ContainsKey(name) == true
        || SourceEntityHasProperty(name);

    /// <summary>
    /// A property of the entity whose members the subject exposes
    /// (<see cref="LoweringContext.SourceEntityName"/>), resolved the way
    /// <see cref="ResolveRelationshipTarget"/> resolves its source. No domain-wide scan.
    /// </summary>
    private bool SourceEntityHasProperty(string name) => SourceProperty(name) is not null;

    /// <summary>The entity whose members the subject exposes, or null when this body is not an entity's.</summary>
    private Entity? SourceEntity() {
        if (_context.SourceEntityName is null)
            return null;
        return _domain.Types.OfType<Entity>().FirstOrDefault(e =>
            string.Equals(e.Name, _context.SourceEntityName, StringComparison.Ordinal));
    }

    /// <summary>An effective property of <see cref="SourceEntity"/>, or null.</summary>
    private Property? SourceProperty(string name) =>
        SourceEntity() is { } entity
        && DirectRelationshipFacts.TryGetProperty(_domain, entity, name, _analysis, out var property)
            ? property
            : null;
}