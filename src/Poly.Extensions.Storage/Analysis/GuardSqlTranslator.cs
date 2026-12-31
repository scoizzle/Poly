using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.Interpretation;

using Action = Poly.DomainModeling.Ontology.Action;
using OntologyAdd = Poly.DomainModeling.Ontology.Add;
using OntologySubtract = Poly.DomainModeling.Ontology.Subtract;
using SN = Poly.AbstractSyntax.Nodes;

namespace Poly.Extensions.Storage;

/// <summary>
/// Pure expression-to-SQL predicate/decision translation over one row of a domain entity.
/// Produces AST nodes only; storage dialect facts, column shapes and analysis metadata decide
/// whether a predicate can promise parity with the in-memory policy semantics. Every refusal
/// carries a typed <see cref="SqlGuardRefusal"/>.
/// </summary>
internal sealed class GuardSqlTranslator {
    private readonly Domain _domain;
    private readonly StorageModel _storageModel;
    private readonly IReadOnlyDictionary<string, StorageEntity> _storageLookup;
    private readonly IReadOnlyDictionary<string, EnumType> _enumLookup;
    private readonly TypeMappingRegistry _typeMaps;
    private readonly INodeMetadataProvider _analysis;
    private readonly string _rootEntityName;
    private readonly Node _rootSubject;
    private readonly IReadOnlyDictionary<string, SqlGuardValue> _parameters;
    private readonly IReadOnlyDictionary<string, Entity> _parameterEntities;
    private readonly IReadOnlyDictionary<string, GuardNumericBounds>? _parameterBounds;
    private readonly bool _allowArithmetic;
    private readonly HashSet<string> _activePolicies = new(StringComparer.Ordinal);
    private int _nextLambda;
    private bool _inPredicate;
    private DomainExpression? _overflowRewriteRoot;

    public GuardSqlTranslator(
        Domain domain,
        StorageModel storageModel,
        IReadOnlyDictionary<string, StorageEntity> storageLookup,
        IReadOnlyDictionary<string, EnumType> enumLookup,
        TypeMappingRegistry typeMaps,
        INodeMetadataProvider analysis,
        string rootEntityName,
        Node rootSubject,
        IReadOnlyDictionary<string, SqlGuardValue>? parameters,
        IReadOnlyDictionary<string, Entity>? parameterEntities,
        bool allowArithmetic = true,
        IReadOnlyDictionary<string, GuardNumericBounds>? parameterBounds = null) {
        _domain = domain;
        _storageModel = storageModel;
        _storageLookup = storageLookup;
        _enumLookup = enumLookup;
        _typeMaps = typeMaps;
        _analysis = analysis;
        _rootEntityName = rootEntityName;
        _rootSubject = rootSubject;
        _parameters = parameters ?? new Dictionary<string, SqlGuardValue>(StringComparer.Ordinal);
        _parameterEntities = parameterEntities ?? new Dictionary<string, Entity>(StringComparer.Ordinal);
        _parameterBounds = parameterBounds;
        _allowArithmetic = allowArithmetic;
    }

    private SqlGuardValue WithParameterBounds(string name, SqlGuardValue value) =>
        _parameterBounds is not null && _parameterBounds.TryGetValue(name, out var bounds)
            ? value with { Min = bounds.Min, Max = bounds.Max }
            : value;

    public SqlGuardValue Translate(DomainExpression expression) => Translate(expression, _rootEntityName, _rootSubject);

    public Node TranslatePredicate(DomainExpression expression, string entityName, Node subject) =>
        ToBool(TranslatePredicateValue(expression, entityName, subject));

    public Node TranslateRootPredicate(DomainExpression expression) {
        // The checked-overflow rewrite is sound only for a guard/policy that is one comparison: a
        // C# overflow fails a bool policy predicate as false (and fails an action guard closed), so
        // rewriting a comparison under not/or/quantifiers could turn that failure into a passing branch.
        // The SQL predicate records guard satisfaction; an action guard still reports its checked
        // Arithmetic failure in the entity method, never the SQL boolean.
        var previous = _overflowRewriteRoot;
        _overflowRewriteRoot = expression is Comparison ? expression : null;
        try {
            return ToBool(TranslatePredicateValue(expression, _rootEntityName, _rootSubject));
        }
        finally {
            _overflowRewriteRoot = previous;
        }
    }

    private SqlGuardValue TranslatePredicateValue(DomainExpression expression, string entityName, Node subject) =>
        InContext(inPredicate: true, () => Translate(expression, entityName, subject));

    public SqlGuardValue TranslateValue(DomainExpression expression, string entityName, Node subject) =>
        InContext(inPredicate: false, () => Translate(expression, entityName, subject));

    public SqlGuardValue TranslateRootValue(DomainExpression expression) =>
        TranslateValue(expression, _rootEntityName, _rootSubject);

    private SqlGuardValue InContext(bool inPredicate, Func<SqlGuardValue> translate) {
        var previous = _inPredicate;
        _inPredicate = inPredicate;
        try {
            return translate();
        }
        finally {
            _inPredicate = previous;
        }
    }

    private static GuardSqlRefusalException Refuse(SqlGuardRefusalKind kind, string message) =>
        new(new SqlGuardRefusal(kind, message));

    private SqlValueKindResult KindOf(string domainType) =>
        ClassifyType(_domain, _enumLookup, _typeMaps, domainType);

    internal static SqlValueKindResult ClassifyType(
        Domain domain,
        IReadOnlyDictionary<string, EnumType> enumLookup,
        TypeMappingRegistry typeMaps,
        string domainType) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(enumLookup);
        ArgumentNullException.ThrowIfNull(typeMaps);
        if (enumLookup.ContainsKey(domainType))
            return new SqlValueKindResult(SqlGuardValueKind.Enum, EnumName: domainType);
        if (domain.Types.OfType<Entity>().Any(e => string.Equals(e.Name, domainType, StringComparison.Ordinal)))
            return new SqlValueKindResult(SqlGuardValueKind.Entity, null);
        var clr = typeMaps.ToClrTypeName(domainType);
        var kind = clr switch {
            "string" or "char" => SqlGuardValueKind.String,
            "bool" => SqlGuardValueKind.Boolean,
            "long" or "int" or "short" or "byte" or "sbyte" or "uint" or "ulong" or "ushort" => SqlGuardValueKind.Integer,
            "decimal" => SqlGuardValueKind.Decimal,
            "double" or "float" => SqlGuardValueKind.Float,
            "DateTime" or "DateOnly" or "TimeOnly" or "TimeSpan" => SqlGuardValueKind.DateTime,
            _ => SqlGuardValueKind.Other,
        };
        return new SqlValueKindResult(kind, null, clr);
    }

    internal readonly record struct SqlValueKindResult(SqlGuardValueKind Kind, string? EnumName, string? ClrType = null);

    private string SqlClrOf(string domainType) => _typeMaps.ToClrTypeName(domainType);

    private Node SqlCollate(Node expression) =>
        new Invoke(
            new Member(new Member(new NamedTypeReference("Microsoft.EntityFrameworkCore.EF"), "Functions"), "Collate"),
            expression,
            new Constant(_storageModel.Dialect.OrdinalStringCollation!));

    private Node SqlDataLength(Node expression) =>
        new Invoke(
            new Member(new Member(new NamedTypeReference("Microsoft.EntityFrameworkCore.EF"), "Functions"), "DataLength"),
            expression);

    private bool StringColumnSupportsUtf16LengthSql(Entity entity, Property property) {
        if (!_storageLookup.TryGetValue(entity.Name, out var store))
            return false;
        var column = store.Columns.FirstOrDefault(candidate =>
            ReferenceEquals(candidate.Source, property)
            || string.Equals(candidate.Source.Name, property.Name, StringComparison.OrdinalIgnoreCase));
        return column is not null && _storageModel.Dialect.SupportsUtf16StringLengthSqlFor(column);
    }

    private bool TryGetEffectiveProperty(Entity entity, string name, out Property property) =>
        DirectRelationshipFacts.TryGetProperty(_domain, entity, name, _analysis, out property);

    private SqlGuardValue Translate(DomainExpression expression, string entityName, Node subject) {
        switch (expression) {
            case PropertyAccess property:
                return TranslateProperty(property, entityName, subject);
            case ParameterAccess parameter:
                if (_parameters.TryGetValue(parameter.Name, out var value))
                    return WithParameterBounds(parameter.Name, value);
                throw Refuse(SqlGuardRefusalKind.UnknownParameter, $"Unknown parameter '{parameter.Name}'.");
            case Literal literal:
                return TranslateLiteral(literal);
            case MemberAccess access: {
                    var target = Translate(access.Target, entityName, subject);
                    if (target.Kind is SqlGuardValueKind.Other or SqlGuardValueKind.Null)
                        throw Refuse(SqlGuardRefusalKind.UnsupportedMemberAccess,
                            $"Member access '{StructuralExpressionPrinter.PrintExpression(access)}' is not SQL-translatable.");
                    return new SqlGuardValue(
                        new Member(target.Node, DomainTypeMapping.ToPascalCase(access.MemberName)),
                        SqlGuardValueKind.Other,
                        target.Nullable,
                        target.EntityName);
                }
            case RelationshipNavigation navigation:
                return TranslateNavigation(navigation, entityName, subject);
            case OwnedAccess owned: {
                    var relationship = ResolveNavigation(entityName, owned.OwnedName);
                    if (IsCollection(relationship))
                        throw Refuse(SqlGuardRefusalKind.OwnedCollectionPath,
                            "Owned access through a collection is not supported.");
                    var member = new Member(subject, DomainTypeMapping.ToPascalCase(relationship.Name));
                    var ownedValue = Translate(owned.Inner, relationship.Target.TypeName, member);
                    return relationship.IsRequiredToOne() ? ownedValue : ownedValue with { Nullable = true };
                }
            case Comparison comparison:
                return TranslateComparison(comparison, entityName, subject);
            case Poly.DomainModeling.Ontology.And and:
                return new SqlGuardValue(
                    new SN.And(ToBool(Translate(and.Left, entityName, subject)), ToBool(Translate(and.Right, entityName, subject))),
                    SqlGuardValueKind.Boolean, false);
            case Poly.DomainModeling.Ontology.Or or:
                return new SqlGuardValue(
                    new SN.Or(ToBool(Translate(or.Left, entityName, subject)), ToBool(Translate(or.Right, entityName, subject))),
                    SqlGuardValueKind.Boolean, false);
            case Poly.DomainModeling.Ontology.Not not:
                return new SqlGuardValue(new SN.Not(ToBool(Translate(not.Operand, entityName, subject))),
                    SqlGuardValueKind.Boolean, false);
            case AnyExpr any:
                return Quantifier(entityName, subject, any.RelationshipName, any.Body, QuantifierKind.Any);
            case NoneExpr none:
                return Quantifier(entityName, subject, none.RelationshipName, none.Body, QuantifierKind.None);
            case AllExpr all:
                return Quantifier(entityName, subject, all.RelationshipName, all.Body, QuantifierKind.All);
            case CountExpr count:
                return TranslateCount(entityName, subject, count);
            case SumExpr sum:
                return TranslateSum(entityName, subject, sum);
            case Exists exists:
                return TranslateExists(entityName, subject, exists.Target, negated: false);
            case NotExists notExists:
                return TranslateExists(entityName, subject, notExists.Target, negated: true);
            case OntologyAdd add:
                return TranslateArithmetic(entityName, subject, add.Left, add.Right, ArithmeticKind.Add);
            case OntologySubtract subtract:
                return TranslateArithmetic(entityName, subject, subtract.Left, subtract.Right, ArithmeticKind.Subtract);
            case FunctionCall { Name: "Length", Arguments.Count: 1 } length:
                return TranslateLength(length.Arguments[0], entityName, subject);
            default:
                throw Refuse(SqlGuardRefusalKind.UnsupportedExpression,
                    $"Expression '{expression.GetType().Name}' is not SQL-translatable.");
        }
    }

    private SqlGuardValue TranslateLiteral(Literal literal) {
        if (literal.Value is null)
            return new SqlGuardValue(new Constant(null!), SqlGuardValueKind.Null, true);
        var kind = literal.Value switch {
            bool => SqlGuardValueKind.Boolean,
            string => SqlGuardValueKind.String,
            long or int or short or byte or sbyte or uint or ulong or ushort => SqlGuardValueKind.Integer,
            decimal => SqlGuardValueKind.Decimal,
            double or float => SqlGuardValueKind.Float,
            DateTime => SqlGuardValueKind.DateTime,
            _ => SqlGuardValueKind.Other,
        };
        var clr = literal.Value switch {
            bool => "bool",
            string => "string",
            long or int or short or byte or sbyte or uint or ulong or ushort => "long",
            decimal => "decimal",
            double or float => "double",
            DateTime => "DateTime",
            _ => null,
        };
        var value = new SqlGuardValue(new Constant(literal.Value), kind, false, null, null, clr);
        return kind == SqlGuardValueKind.Integer && literal.Value is not null
            ? value with {
                Min = Convert.ToInt64(literal.Value, System.Globalization.CultureInfo.InvariantCulture),
                Max = Convert.ToInt64(literal.Value, System.Globalization.CultureInfo.InvariantCulture),
            }
            : value;
    }

    private SqlGuardValue TranslateProperty(PropertyAccess property, string entityName, Node subject) {
        var entity = EntityNamed(entityName)
            ?? throw Refuse(SqlGuardRefusalKind.UnknownEntity, $"Unknown entity '{entityName}'.");
        if (TryGetEffectiveProperty(entity, property.Name, out var declared))
            return PropertyValue(entity, subject, declared);
        if (TryResolvePolicy(entity, property.Name, out var policy, out var owner))
            return ExpandPolicy(owner, policy, subject);
        if (entity.Navigations.FirstOrDefault(n =>
                string.Equals(n.Name, property.Name, StringComparison.Ordinal)) is { } navigation) {
            if (IsCollection(navigation))
                throw Refuse(SqlGuardRefusalKind.CollectionNavigationValue,
                    $"Collection navigation '{property.Name}' used as a value.");
            return new SqlGuardValue(
                new Member(subject, DomainTypeMapping.ToPascalCase(navigation.Name)),
                SqlGuardValueKind.Entity,
                !navigation.IsRequiredToOne(),
                navigation.Target.TypeName);
        }
        // An outer action parameter only resolves a name the current entity or quantifier item
        // does not declare (#1643): a collection-item property such as ExcludedRow.factPresent
        // must not lose to an action parameter with the same name.
        if (_parameters.TryGetValue(property.Name, out var parameter))
            return WithParameterBounds(property.Name, parameter);
        throw Refuse(SqlGuardRefusalKind.UnknownPropertyOrPolicy,
            $"Property or policy '{property.Name}' not found on '{entityName}'.");
    }

    private SqlGuardValue PropertyValue(Entity entity, Node subject, Property property) {
        var kindInfo = KindOf(property.Type.TypeName);
        var kind = kindInfo.Kind;
        var enumName = kindInfo.EnumName;
        var nullable = property.Constraints.Any(static c => c is OptionalConstraint);
        var propertyValue = new SqlGuardValue(
            new Member(subject, DomainTypeMapping.ToPascalCase(property.Name)),
            kind,
            nullable,
            kind == SqlGuardValueKind.Entity ? property.Type.TypeName : null,
            enumName,
            SqlClrOf(property.Type.TypeName)) {
            Utf16StringLengthSql = kind != SqlGuardValueKind.String
                || StringColumnSupportsUtf16LengthSql(entity, property),
        };
        if (kind == SqlGuardValueKind.Integer) {
            long min = long.MinValue;
            long max = long.MaxValue;
            foreach (var range in property.Constraints.OfType<RangeConstraint>()) {
                if (TryNumericBound(range.Minimum, out var lower))
                    min = Math.Max(min, lower);
                if (TryNumericBound(range.Maximum, out var upper))
                    max = Math.Min(max, upper);
            }
            propertyValue = propertyValue with { Min = min, Max = max };
        }
        return propertyValue;
    }

    private SqlGuardValue ExpandPolicy(Entity owner, Policy policy, Node subject) {
        var key = owner.Name + "." + policy.Name;
        if (!_activePolicies.Add(key))
            throw Refuse(SqlGuardRefusalKind.RecursivePolicy, $"Policy '{key}' is recursive.");
        try {
            return ToBoolValue(Translate(policy.Expression, owner.Name, subject));
        }
        finally {
            _activePolicies.Remove(key);
        }
    }

    private static bool TryResolvePolicy(Entity entity, string name, out Policy policy, out Entity owner) {
        policy = entity.Policies.Concat(entity.Stages.SelectMany(stage => stage.Policies))
            .FirstOrDefault(candidate => !candidate.IsInlineGuard
                && string.Equals(candidate.Name, name, StringComparison.Ordinal))!;
        owner = entity;
        return policy is not null;
    }

    public Node ToBool(SqlGuardValue value) {
        if (value.Kind != SqlGuardValueKind.Boolean)
            throw Refuse(SqlGuardRefusalKind.ExpectedBoolean, $"Expected a boolean expression, got {value.Kind}.");
        return value.Nullable ? new Equal(value.Node, new Constant(true)) : value.Node;
    }

    private static SqlGuardValue ToBoolValue(SqlGuardValue value) =>
        value.Kind != SqlGuardValueKind.Boolean
            ? throw Refuse(SqlGuardRefusalKind.ExpectedBoolean, $"Expected a boolean expression, got {value.Kind}.")
            : value.Nullable ? new SqlGuardValue(new Equal(value.Node, new Constant(true)), SqlGuardValueKind.Boolean, false) : value;

    private Relationship ResolveNavigation(string entityName, string relationshipName) {
        var entity = EntityNamed(entityName)
            ?? throw Refuse(SqlGuardRefusalKind.UnknownEntity, $"Unknown entity '{entityName}'.");
        var relationship = entity.Navigations.FirstOrDefault(n =>
            string.Equals(n.Name, relationshipName, StringComparison.Ordinal));
        if (relationship is null)
            throw Refuse(SqlGuardRefusalKind.UnknownNavigation, $"Navigation '{entityName}.{relationshipName}' not found.");
        return relationship;
    }

    private static bool IsCollection(Relationship relationship) =>
        relationship.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;

    private Entity? EntityNamed(string name) =>
        _domain.Types.OfType<Entity>().FirstOrDefault(e =>
            string.Equals(e.Name, name, StringComparison.Ordinal));

    private SqlGuardValue TranslateNavigation(RelationshipNavigation navigation, string entityName, Node subject) {
        // Flatten an outer-to-inner hop chain, ending at the leaf expression.
        var hops = new List<RelationshipNavigation>();
        DomainExpression tail = navigation;
        while (tail is RelationshipNavigation next) {
            hops.Add(next);
            tail = next.TargetProperty;
        }

        var currentEntity = entityName;
        var currentSubject = subject;
        var pathGuards = new List<Node>();
        for (var i = 0; i < hops.Count; i++) {
            var hop = hops[i];
            var isFirst = i == 0;
            var entity = EntityNamed(currentEntity)
                ?? throw Refuse(SqlGuardRefusalKind.UnknownEntity, $"Unknown entity '{currentEntity}'.");
            var relationship = entity.Navigations.FirstOrDefault(n =>
                string.Equals(n.Name, hop.RelationshipName, StringComparison.Ordinal));
            if (relationship is null && isFirst
                && _parameterEntities.TryGetValue(hop.RelationshipName, out var parameterEntity)) {
                if (!_parameters.TryGetValue(hop.RelationshipName, out var parameter))
                    throw Refuse(SqlGuardRefusalKind.MissingPathParameter,
                        $"Parameter '{hop.RelationshipName}' has no value.");
                currentEntity = parameterEntity.Name;
                currentSubject = parameter.Node;
                if (parameter.Nullable)
                    pathGuards.Add(new NotEqual(currentSubject, new Constant(null!)));
                continue;
            }
            if (relationship is null)
                throw Refuse(SqlGuardRefusalKind.UnknownNavigation,
                    $"Navigation '{currentEntity}.{hop.RelationshipName}' not found.");
            if (IsCollection(relationship))
                throw Refuse(SqlGuardRefusalKind.CollectionPathPrefix,
                    $"Path-prefix through collection '{hop.RelationshipName}' is not supported.");
            var receiver = pathGuards.Count > 0 ? new NullForgiving(currentSubject) : currentSubject;
            currentSubject = new Member(receiver, DomainTypeMapping.ToPascalCase(relationship.Name));
            currentEntity = relationship.Target.TypeName;
            if (!relationship.IsRequiredToOne())
                pathGuards.Add(new NotEqual(currentSubject, new Constant(null!)));
        }
        var safeSubject = pathGuards.Count > 0 ? new NullForgiving(currentSubject) : currentSubject;

        if (tail is Comparison pathComparison && pathComparison.Left is PropertyAccess leaf) {
            return TranslatePathComparison(pathComparison, leaf, currentEntity, safeSubject, pathGuards);
        }

        var value = Translate(tail, currentEntity, safeSubject);
        if (pathGuards.Count > 0)
            value = ThroughPath(value, pathGuards);
        return value;
    }

    private SqlGuardValue TranslatePathComparison(
        Comparison comparison, PropertyAccess leftLeaf, string targetEntityName, Node targetSubject,
        IReadOnlyList<Node> pathGuards) {
        var targetEntity = EntityNamed(targetEntityName)
            ?? throw Refuse(SqlGuardRefusalKind.UnknownEntity, $"Unknown entity '{targetEntityName}'.");
        if (!TryGetEffectiveProperty(targetEntity, leftLeaf.Name, out var leftProperty))
            throw Refuse(SqlGuardRefusalKind.UnknownPathProperty,
                $"Property '{leftLeaf.Name}' not found on '{targetEntityName}'.");
        var left = PropertyValue(targetEntity, targetSubject, leftProperty);
        if (pathGuards.Count > 0)
            left = ThroughPath(left, pathGuards);

        SqlGuardValue right;
        try {
            // Caller preference (mirrors ExpressionTypeInference.ChoosePathComparisonRightScope):
            // an unqualified right operand binds to the enclosing entity when it declares the
            // name, falling back to the related target's scope.
            var rootEntity = EntityNamed(_rootEntityName)
                ?? throw Refuse(SqlGuardRefusalKind.UnknownEntity, $"Unknown entity '{_rootEntityName}'.");
            right = TranslateComparisonOperand(
                comparison.Right, _rootEntityName, _rootSubject, left.EnumName, rootEntity);
        }
        catch (GuardSqlRefusalException) {
            right = TranslateComparisonOperand(
                comparison.Right, targetEntityName, targetSubject, left.EnumName, targetEntity);
        }
        return CombineComparison(comparison.Kind, left, right);
    }

    /// <summary>
    /// Wraps a path read in its optional-hop presence guard with a nullable-typed conditional, so the
    /// expression is null-safe in memory and compiles without a nullable dereference warning while EF
    /// still translates the LEFT JOIN comparison.
    /// </summary>
    private static SqlGuardValue ThroughPath(SqlGuardValue value, IReadOnlyList<Node> guards) {
        var guard = guards[0];
        for (var i = 1; i < guards.Count; i++)
            guard = new SN.And(guard, guards[i]);
        Node inner = value.Kind switch {
            SqlGuardValueKind.Boolean => ClrTypeNode("bool"),
            SqlGuardValueKind.Integer => ClrTypeNode(value.ClrType ?? "long"),
            SqlGuardValueKind.String => ClrTypeNode("string"),
            SqlGuardValueKind.Decimal => ClrTypeNode("decimal"),
            SqlGuardValueKind.Float => ClrTypeNode(value.ClrType ?? "double"),
            SqlGuardValueKind.DateTime => ClrTypeNode(value.ClrType ?? "DateTime"),
            SqlGuardValueKind.Enum => new NamedTypeReference(value.EnumName ?? value.ClrType ?? "object"),
            SqlGuardValueKind.Entity => new NamedTypeReference(value.EntityName ?? value.ClrType ?? "object"),
            SqlGuardValueKind.Other => ClrTypeNode(value.ClrType ?? "object"),
            _ => ClrTypeNode("object"),
        };
        var nullableType = new OptionalTypeReference(inner);
        var conditional = new Conditional(guard, value.Node, new Default(nullableType));
        return value with { Node = conditional, Nullable = true };
    }

    private static Node ClrTypeNode(string clrType) => clrType switch {
        "bool" => TypeReference.To(typeof(bool)),
        "byte" => TypeReference.To(typeof(byte)),
        "char" => TypeReference.To(typeof(char)),
        "decimal" => TypeReference.To(typeof(decimal)),
        "double" => TypeReference.To(typeof(double)),
        "float" => TypeReference.To(typeof(float)),
        "int" => TypeReference.To(typeof(int)),
        "long" => TypeReference.To(typeof(long)),
        "object" => TypeReference.To(typeof(object)),
        "sbyte" => TypeReference.To(typeof(sbyte)),
        "short" => TypeReference.To(typeof(short)),
        "string" => TypeReference.To(typeof(string)),
        "uint" => TypeReference.To(typeof(uint)),
        "ulong" => TypeReference.To(typeof(ulong)),
        "ushort" => TypeReference.To(typeof(ushort)),
        _ => new TypeReference(clrType),
    };

    private SqlGuardValue TranslateComparison(Comparison comparison, string entityName, Node subject) {
        var entity = EntityNamed(entityName)
            ?? throw Refuse(SqlGuardRefusalKind.UnknownEntity, $"Unknown entity '{entityName}'.");
        // A count compared only for emptiness is an EXISTS that stops at the first matching row, not a COUNT(*)
        // over every child row: `count c [where p] == 0` is `!c.Any(p)`, `count c [where p] > 0` is `c.Any(p)`.
        if (ActionAggregateFacts.TryGetEmptinessTest(comparison, out var tested, out var nonEmpty))
            return TranslateEmptiness(entityName, subject, tested, nonEmpty);
        if (TryTranslateStringLengthEmptiness(comparison, entityName, subject, out var lengthEmptiness))
            return lengthEmptiness;
        var leftEnum = EnumTypeOf(comparison.Left, entityName);
        var rightEnum = EnumTypeOf(comparison.Right, entityName);
        // The other side's enum type adapts a bare member name literally.
        SqlGuardValue left;
        SqlGuardValue right;
        try {
            left = TranslateComparisonOperand(comparison.Left, entityName, subject, rightEnum, entity);
            right = TranslateComparisonOperand(comparison.Right, entityName, subject, leftEnum, entity);
        }
        catch (GuardSqlRefusalException ex) when (ex.Refusal.Kind == SqlGuardRefusalKind.ArithmeticOverflow) {
            if (ReferenceEquals(comparison, _overflowRewriteRoot)
                && TryTranslateOverflowSafeArithmeticComparison(
                    comparison, entityName, subject, out var rewritten))
                return rewritten;
            throw;
        }
        return CombineComparison(comparison.Kind, left, right);
    }

    /// <summary>
    /// Rewrites a checked arithmetic comparison into an equivalent subtraction comparison when the
    /// original addition cannot promise no overflow. For <c>a + b &lt;= c</c> (and <c>&lt;</c>) the
    /// checked comparison is true exactly when <c>a &lt;= c - b</c> (or <c>&lt;</c>), provided
    /// <c>c - b</c> is exact and the sum cannot underflow (upper overflow already makes the
    /// mathematical sum exceed every <c>c</c>, so the rewritten comparison is false as well). For
    /// <c>a + b == c</c> the rewrite <c>a == c - b</c> is exact for every overflow direction: an
    /// overflowing sum cannot equal a 64-bit <c>c</c>. <c>&gt;</c>, <c>&gt;=</c> and <c>!=</c>
    /// keep the no-overflow requirement.
    /// </summary>
    private bool TryTranslateOverflowSafeArithmeticComparison(
        Comparison comparison, string entityName, Node subject, out SqlGuardValue result) {
        result = null!;
        var leftIsArithmetic = comparison.Left is OntologyAdd or OntologySubtract;
        var rightIsArithmetic = comparison.Right is OntologyAdd or OntologySubtract;
        if (leftIsArithmetic == rightIsArithmetic)
            return false;
        var arithmeticExpression = leftIsArithmetic ? comparison.Left : comparison.Right;
        var otherExpression = leftIsArithmetic ? comparison.Right : comparison.Left;
        var kind = leftIsArithmetic ? comparison.Kind : FlipComparisonKind(comparison.Kind);
        if (arithmeticExpression is not OntologyAdd add)
            return false;
        if (kind is not (ComparisonKind.LessThanOrEqual or ComparisonKind.LessThan or ComparisonKind.Equal))
            return false;
        if (add.Left is OntologyAdd or OntologySubtract
            || add.Right is OntologyAdd or OntologySubtract)
            return false;
        SqlGuardValue a;
        SqlGuardValue b;
        SqlGuardValue c;
        try {
            a = Translate(add.Left, entityName, subject);
            b = Translate(add.Right, entityName, subject);
            c = Translate(otherExpression, entityName, subject);
        }
        catch (GuardSqlRefusalException) {
            return false;
        }
        if (a.Kind != SqlGuardValueKind.Integer || b.Kind != SqlGuardValueKind.Integer
            || c.Kind != SqlGuardValueKind.Integer)
            return false;
        if (a.Nullable || b.Nullable || c.Nullable)
            return false;
        var lowerSumFits = (decimal)a.Min + b.Min >= long.MinValue;
        if (kind is not ComparisonKind.Equal && !lowerSumFits)
            return false;
        // Prefer moving the right operand across; fall back to the left operand.
        if (SubtractFitsInInt64(c, b)) {
            result = RewrittenComparison(kind, a, c, b);
            return true;
        }
        if (SubtractFitsInInt64(c, a)) {
            result = RewrittenComparison(kind, b, c, a);
            return true;
        }
        return false;

        static bool SubtractFitsInInt64(SqlGuardValue minuend, SqlGuardValue subtrahend) {
            var low = (decimal)minuend.Min - subtrahend.Max;
            var high = (decimal)minuend.Max - subtrahend.Min;
            return low >= long.MinValue && high <= long.MaxValue;
        }

        static SqlGuardValue RewrittenComparison(
            ComparisonKind comparisonKind, SqlGuardValue left, SqlGuardValue rightMinuend, SqlGuardValue rightSubtrahend) {
            Node rightNode = new SN.Subtract(rightMinuend.Node, rightSubtrahend.Node);
            Node node = comparisonKind switch {
                ComparisonKind.LessThanOrEqual => new LessThanOrEqual(left.Node, rightNode),
                ComparisonKind.LessThan => new LessThan(left.Node, rightNode),
                ComparisonKind.Equal => new Equal(left.Node, rightNode),
                _ => throw new InvalidOperationException($"Unexpected rewritten comparison '{comparisonKind}'."),
            };
            return new SqlGuardValue(node, SqlGuardValueKind.Boolean, false);
        }
    }

    internal static ComparisonKind FlipComparisonKind(ComparisonKind kind) => kind switch {
        ComparisonKind.LessThan => ComparisonKind.GreaterThan,
        ComparisonKind.LessThanOrEqual => ComparisonKind.GreaterThanOrEqual,
        ComparisonKind.GreaterThan => ComparisonKind.LessThan,
        ComparisonKind.GreaterThanOrEqual => ComparisonKind.LessThanOrEqual,
        _ => kind,
    };

    internal static bool TryNumericBound(object? value, out long result) {
        switch (value) {
            case long l: result = l; return true;
            case int i: result = i; return true;
            case short s: result = s; return true;
            case byte b: result = b; return true;
            case sbyte sb: result = sb; return true;
            case ushort us: result = us; return true;
            case uint ui: result = ui; return true;
            case ulong ul when ul <= long.MaxValue: result = (long)ul; return true;
            case decimal d when d == decimal.Truncate(d) && d >= long.MinValue && d <= long.MaxValue:
                result = (long)d;
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private bool TryTranslateStringLengthEmptiness(Comparison comparison, string entityName, Node subject,
        out SqlGuardValue result) {
        result = null!;
        FunctionCall? length = null;
        Literal? literal = null;
        var kind = comparison.Kind;
        if (comparison.Left is FunctionCall { Name: "Length", Arguments.Count: 1 } leftLength
            && comparison.Right is Literal { Value: int or long } rightLiteral) {
            length = leftLength;
            literal = (Literal)comparison.Right;
        }
        else if (comparison.Right is FunctionCall { Name: "Length", Arguments.Count: 1 } rightLength
            && comparison.Left is Literal { Value: int or long } leftLiteral) {
            length = rightLength;
            literal = (Literal)comparison.Left;
            kind = kind switch {
                ComparisonKind.LessThan => ComparisonKind.GreaterThan,
                ComparisonKind.LessThanOrEqual => ComparisonKind.GreaterThanOrEqual,
                ComparisonKind.GreaterThan => ComparisonKind.LessThan,
                ComparisonKind.GreaterThanOrEqual => ComparisonKind.LessThanOrEqual,
                _ => kind,
            };
        }
        if (length is null || literal is null)
            return false;
        var bound = Convert.ToInt64(literal.Value, System.Globalization.CultureInfo.InvariantCulture);
        bool? empty = (kind, bound) switch {
            (ComparisonKind.Equal, 0) or (ComparisonKind.LessThanOrEqual, 0) or (ComparisonKind.LessThan, 1) => true,
            (ComparisonKind.NotEqual, 0) or (ComparisonKind.GreaterThan, 0) or (ComparisonKind.GreaterThanOrEqual, 1) => false,
            _ => null,
        };
        if (empty is null)
            return false;
        var text = Translate(length.Arguments[0], entityName, subject);
        if (text.Kind != SqlGuardValueKind.String)
            return false;
        var dialect = _storageModel.Dialect;
        if (!dialect.SupportsProviderSensitiveStringSql)
            return false;
        if (dialect.StringEqualityPushdown == StorageStringEqualityPushdown.BinaryCollationWithLengthGuard
            && !text.Utf16StringLengthSql)
            return false;
        // Length lowers over `(value ?? "")`, so an absent optional string is empty in C#.
        // SQL Server '=' and '<>' pad trailing spaces, so '' would also match whitespace-only
        // values; DataLength is zero exactly for an empty string on a Unicode column.
        Node isEmpty;
        Node isNotEmpty;
        if (dialect.StringEqualityPushdown == StorageStringEqualityPushdown.BinaryCollationWithLengthGuard) {
            var dataLength = SqlDataLength(text.Node);
            isEmpty = new Equal(dataLength, new Constant(0));
            isNotEmpty = new SN.GreaterThan(dataLength, new Constant(0));
        }
        else {
            isEmpty = new Equal(text.Node, new Constant(""));
            isNotEmpty = new NotEqual(text.Node, new Constant(""));
        }
        Node node = empty.Value
            ? (text.Nullable
                ? new SN.Or(new Equal(text.Node, new Constant(null!)), isEmpty)
                : isEmpty)
            : (text.Nullable
                ? new SN.And(new NotEqual(text.Node, new Constant(null!)), isNotEmpty)
                : isNotEmpty);
        result = new SqlGuardValue(node, SqlGuardValueKind.Boolean, false);
        return true;
    }

    private string? EnumTypeOf(DomainExpression expression, string entityName) {
        switch (expression) {
            case PropertyAccess property: {
                    var entity = EntityNamed(entityName);
                    if (entity is not null) {
                        if (TryGetEffectiveProperty(entity, property.Name, out var declared))
                            return _enumLookup.ContainsKey(declared.Type.TypeName) ? declared.Type.TypeName : null;
                        if (TryResolvePolicy(entity, property.Name, out _, out _)
                            || entity.Navigations.Any(n => string.Equals(n.Name, property.Name, StringComparison.Ordinal)))
                            return null;
                    }
                    if (_parameters.TryGetValue(property.Name, out var parameter)
                        && parameter.Kind == SqlGuardValueKind.Enum)
                        return parameter.EnumName;
                    return null;
                }
            case ParameterAccess parameter:
                if (_parameters.TryGetValue(parameter.Name, out var value) && value.Kind == SqlGuardValueKind.Enum)
                    return value.EnumName;
                return null;
            case RelationshipNavigation navigation: {
                    var leaf = navigation;
                    while (leaf.TargetProperty is RelationshipNavigation next)
                        leaf = next;
                    if (leaf.TargetProperty is not PropertyAccess propertyLeaf)
                        return null;
                    var hops = new List<RelationshipNavigation>();
                    DomainExpression tail = navigation;
                    while (tail is RelationshipNavigation next) {
                        hops.Add(next);
                        tail = next.TargetProperty;
                    }
                    var current = entityName;
                    for (var i = 0; i < hops.Count; i++) {
                        var hop = hops[i];
                        var entity = EntityNamed(current);
                        var relationship = entity?.Navigations.FirstOrDefault(n =>
                            string.Equals(n.Name, hop.RelationshipName, StringComparison.Ordinal));
                        if (relationship is null)
                            return null;
                        current = relationship.Target.TypeName;
                    }
                    var targetEntity = EntityNamed(current);
                    return targetEntity is not null
                        && TryGetEffectiveProperty(targetEntity, propertyLeaf.Name, out var target)
                        && _enumLookup.ContainsKey(target.Type.TypeName)
                        ? target.Type.TypeName
                        : null;
                }
            default:
                return null;
        }
    }

    private SqlGuardValue TranslateComparisonOperand(
        DomainExpression expression, string entityName, Node subject, string? enumHint, Entity entity) {
        if (enumHint is not null && TryTranslateEnumMember(expression, enumHint, entityName, out var enumValue))
            return enumValue;
        return Translate(expression, entityName, subject);
    }

    private bool TryTranslateEnumMember(
        DomainExpression expression, string enumTypeName, string entityName, out SqlGuardValue value) {
        value = null!;
        if (!_enumLookup.TryGetValue(enumTypeName, out var enumType))
            return false;
        var memberName = expression switch {
            PropertyAccess property => property.Name,
            Literal { Value: string text } => text,
            _ => null,
        };
        if (memberName is null || !enumType.MemberNames.Contains(memberName, StringComparer.Ordinal))
            return false;
        // A bare name that is a property or parameter in scope stays an instance read.
        var entity = EntityNamed(entityName);
        if (expression is PropertyAccess && ((entity is not null && TryGetEffectiveProperty(entity, memberName, out _))
            || _parameters.ContainsKey(memberName)))
            return false;
        value = new SqlGuardValue(
            new Member(new NamedTypeReference(enumType.Name), memberName),
            SqlGuardValueKind.Enum, false, null, enumType.Name);
        return true;
    }

    private static bool TrySimplifyBooleanComparison(
        ComparisonKind kind, SqlGuardValue left, SqlGuardValue right, out SqlGuardValue result) {
        result = null!;
        if (kind is not (ComparisonKind.Equal or ComparisonKind.NotEqual)
            || left.Kind != SqlGuardValueKind.Boolean || right.Kind != SqlGuardValueKind.Boolean)
            return false;
        bool constant;
        SqlGuardValue other;
        if (left.Node is Constant { Value: bool leftValue }) {
            constant = leftValue;
            other = right;
        }
        else if (right.Node is Constant { Value: bool rightValue }) {
            constant = rightValue;
            other = left;
        }
        else {
            return false;
        }
        if (other.Nullable || other.Node is Constant)
            return false;
        var negate = kind == ComparisonKind.Equal ? !constant : constant;
        result = new SqlGuardValue(negate ? new SN.Not(other.Node) : other.Node, SqlGuardValueKind.Boolean, false);
        return true;
    }

    private SqlGuardValue CombineComparison(ComparisonKind kind, SqlGuardValue left, SqlGuardValue right) {
        if (left.Kind == SqlGuardValueKind.Null || right.Kind == SqlGuardValueKind.Null) {
            if (left.Kind == SqlGuardValueKind.Null && right.Kind == SqlGuardValueKind.Null) {
                var isEqual = kind is ComparisonKind.Equal or ComparisonKind.LessThanOrEqual or ComparisonKind.GreaterThanOrEqual;
                if (kind == ComparisonKind.NotEqual)
                    isEqual = false;
                if (kind is ComparisonKind.LessThan or ComparisonKind.GreaterThan)
                    isEqual = false;
                return new SqlGuardValue(new Constant(isEqual), SqlGuardValueKind.Boolean, false);
            }
            var side = left.Kind == SqlGuardValueKind.Null ? right : left;
            if (kind is ComparisonKind.LessThan or ComparisonKind.LessThanOrEqual
                or ComparisonKind.GreaterThan or ComparisonKind.GreaterThanOrEqual)
                return new SqlGuardValue(new Constant(false), SqlGuardValueKind.Boolean, false);
            var equal = kind == ComparisonKind.Equal;
            if (!side.Nullable) {
                // A non-nullable value-type/property read is never null; reference reads keep the test.
                if (side.Kind is SqlGuardValueKind.Integer or SqlGuardValueKind.Decimal or SqlGuardValueKind.Float
                    or SqlGuardValueKind.Boolean or SqlGuardValueKind.DateTime or SqlGuardValueKind.Enum)
                    return new SqlGuardValue(new Constant(!equal), SqlGuardValueKind.Boolean, false);
            }
            var nullTest = equal
                ? (Node)new Equal(side.Node, new Constant(null!))
                : new NotEqual(side.Node, new Constant(null!));
            return new SqlGuardValue(nullTest, SqlGuardValueKind.Boolean, false);
        }

        if (kind is ComparisonKind.Equal or ComparisonKind.NotEqual
            && (left.Kind is SqlGuardValueKind.Other || right.Kind is SqlGuardValueKind.Other))
            throw Refuse(SqlGuardRefusalKind.CompositeEquality,
                "Equality on a composite value cannot promise SQL parity.");

        if (kind is ComparisonKind.LessThan or ComparisonKind.LessThanOrEqual
            or ComparisonKind.GreaterThan or ComparisonKind.GreaterThanOrEqual) {
            if (left.Kind is SqlGuardValueKind.String or SqlGuardValueKind.Boolean or SqlGuardValueKind.Enum
                or SqlGuardValueKind.Entity or SqlGuardValueKind.Other
                || right.Kind is SqlGuardValueKind.String or SqlGuardValueKind.Boolean or SqlGuardValueKind.Enum
                or SqlGuardValueKind.Entity or SqlGuardValueKind.Other)
                throw Refuse(SqlGuardRefusalKind.OrderedComparison,
                    "Ordering comparison on a non-ordered value cannot promise ordinal parity.");
        }
        if ((left.Kind == SqlGuardValueKind.DateTime || right.Kind == SqlGuardValueKind.DateTime)
            && (DependsOnActionParameter(left.Node) || DependsOnActionParameter(right.Node))) {
            // The entity method normalizes every DateTime operand through DateTimeInstant.ToUtc; a query
            // parameter keeps its caller's Kind in SQL, so the guard falls back to the in-memory method.
            throw Refuse(SqlGuardRefusalKind.DateTimeParameterComparison,
                "DateTime comparison with an action parameter cannot promise instant parity in SQL.");
        }

        if (TrySimplifyBooleanComparison(kind, left, right, out var boolean))
            return boolean;

        var l = left.Node;
        var r = right.Node;
        var dialect = _storageModel.Dialect;
        if (kind is ComparisonKind.Equal or ComparisonKind.NotEqual
            && (left.Kind == SqlGuardValueKind.String || right.Kind == SqlGuardValueKind.String)) {
            if (!dialect.SupportsProviderSensitiveStringSql)
                throw Refuse(SqlGuardRefusalKind.StringCollation,
                    $"String comparison cannot promise ordinal semantics on provider '{dialect.Name}'.");
            if (dialect.StringEqualityPushdown == StorageStringEqualityPushdown.BinaryCollationWithLengthGuard
                && ((left.Kind == SqlGuardValueKind.String && !left.Utf16StringLengthSql)
                    || (right.Kind == SqlGuardValueKind.String && !right.Utf16StringLengthSql)))
                throw Refuse(SqlGuardRefusalKind.NonUnicodeStringLength,
                    "String equality on a non-Unicode text column cannot promise UTF-16 DataLength parity in SQL.");
            if (left.Kind == SqlGuardValueKind.String && l is not Constant)
                l = SqlCollate(l);
            if (right.Kind == SqlGuardValueKind.String && r is not Constant)
                r = SqlCollate(r);
        }

        Node BaseCompare() {
            if (kind is ComparisonKind.Equal or ComparisonKind.NotEqual
                && left.Kind == SqlGuardValueKind.String && right.Kind == SqlGuardValueKind.String
                && dialect.StringEqualityPushdown == StorageStringEqualityPushdown.BinaryCollationWithLengthGuard) {
                // SQL Server '=' pads trailing spaces under every collation; ordinal C# does not.
                // Equal lengths together with the binary collation compare the full strings exactly.
                Node compare = kind == ComparisonKind.Equal ? new Equal(l, r) : new NotEqual(l, r);
                var sameLength = new Equal(SqlDataLength(left.Node), SqlDataLength(right.Node));
                return kind == ComparisonKind.Equal
                    ? new SN.And(compare, sameLength)
                    : new SN.Or(compare, new SN.Not(sameLength));
            }
            return kind switch {
                ComparisonKind.Equal => new Equal(l, r),
                ComparisonKind.NotEqual => new NotEqual(l, r),
                ComparisonKind.LessThan => new LessThan(l, r),
                ComparisonKind.LessThanOrEqual => new LessThanOrEqual(l, r),
                ComparisonKind.GreaterThan => new GreaterThan(l, r),
                ComparisonKind.GreaterThanOrEqual => new GreaterThanOrEqual(l, r),
                _ => throw Refuse(SqlGuardRefusalKind.UnsupportedComparison,
                    $"Comparison kind '{kind}' is not supported."),
            };
        }

        if (kind == ComparisonKind.Equal) {
            if (left.Nullable && right.Nullable) {
                var bothNull = new SN.And(new Equal(left.Node, new Constant(null!)), new Equal(right.Node, new Constant(null!)));
                var bothPresent = new SN.And(
                    new NotEqual(left.Node, new Constant(null!)),
                    new SN.And(new NotEqual(right.Node, new Constant(null!)), BaseCompare()));
                return new SqlGuardValue(new SN.Or(bothNull, bothPresent), SqlGuardValueKind.Boolean, false);
            }
            if (left.Nullable)
                return _inPredicate
                    ? new SqlGuardValue(BaseCompare(), SqlGuardValueKind.Boolean, false)
                    : new SqlGuardValue(new SN.And(new NotEqual(left.Node, new Constant(null!)), BaseCompare()),
                        SqlGuardValueKind.Boolean, false);
            if (right.Nullable)
                return _inPredicate
                    ? new SqlGuardValue(BaseCompare(), SqlGuardValueKind.Boolean, false)
                    : new SqlGuardValue(new SN.And(new NotEqual(right.Node, new Constant(null!)), BaseCompare()),
                        SqlGuardValueKind.Boolean, false);
            return new SqlGuardValue(BaseCompare(), SqlGuardValueKind.Boolean, false);
        }
        if (kind == ComparisonKind.NotEqual) {
            if (left.Nullable && right.Nullable) {
                var leftNull = new Equal(left.Node, new Constant(null!));
                var rightNull = new Equal(right.Node, new Constant(null!));
                var exactlyOneNull = new SN.Or(
                    new SN.And(leftNull, new SN.Not(rightNull)),
                    new SN.And(new SN.Not(leftNull), rightNull));
                var bothPresentDiff = new SN.And(
                    new NotEqual(left.Node, new Constant(null!)),
                    new SN.And(new NotEqual(right.Node, new Constant(null!)), BaseCompare()));
                return new SqlGuardValue(new SN.Or(exactlyOneNull, bothPresentDiff), SqlGuardValueKind.Boolean, false);
            }
            if (left.Nullable)
                return new SqlGuardValue(
                    new SN.Or(new Equal(left.Node, new Constant(null!)), BaseCompare()), SqlGuardValueKind.Boolean, false);
            if (right.Nullable)
                return new SqlGuardValue(
                    new SN.Or(new Equal(right.Node, new Constant(null!)), BaseCompare()), SqlGuardValueKind.Boolean, false);
            return new SqlGuardValue(BaseCompare(), SqlGuardValueKind.Boolean, false);
        }

        Node ordered = BaseCompare();
        if (left.Nullable)
            ordered = new SN.And(new NotEqual(left.Node, new Constant(null!)), ordered);
        if (right.Nullable)
            ordered = new SN.And(new NotEqual(right.Node, new Constant(null!)), ordered);
        return new SqlGuardValue(ordered, SqlGuardValueKind.Boolean, false);
    }

    private SqlGuardValue Quantifier(string entityName, Node subject, string relationshipName, DomainExpression body, QuantifierKind kind) {
        var relationship = ResolveNavigation(entityName, relationshipName);
        if (!IsCollection(relationship))
            throw Refuse(SqlGuardRefusalKind.QuantifierNotCollection, $"Quantifier '{relationshipName}' is not a collection.");
        var navigation = new Member(subject, DomainTypeMapping.ToPascalCase(relationship.Name));
        var param = new Parameter($"item{_nextLambda++}");
        var translatedBody = ToBool(TranslatePredicateValue(body, relationship.Target.TypeName, param));
        var predicate = new Lambda([param], translatedBody);
        return kind switch {
            QuantifierKind.Any => new SqlGuardValue(
                new Invoke(new Member(navigation, "Any"), predicate), SqlGuardValueKind.Boolean, false),
            QuantifierKind.None => new SqlGuardValue(
                new SN.Not(new Invoke(new Member(navigation, "Any"), predicate)), SqlGuardValueKind.Boolean, false),
            QuantifierKind.All => new SqlGuardValue(
                new SN.And(
                    new Invoke(new Member(navigation, "Any")),
                    new Invoke(new Member(navigation, "All"), predicate)),
                SqlGuardValueKind.Boolean, false),
            _ => throw Refuse(SqlGuardRefusalKind.UnsupportedQuantifier, "Unsupported quantifier kind."),
        };
    }

    private SqlGuardValue TranslateEmptiness(string entityName, Node subject, CountExpr count, bool nonEmpty) {
        var relationship = ResolveNavigation(entityName, count.RelationshipName);
        if (!IsCollection(relationship))
            throw Refuse(SqlGuardRefusalKind.CountNotCollection, $"count '{count.RelationshipName}' is not a collection.");
        var navigation = new Member(subject, DomainTypeMapping.ToPascalCase(relationship.Name));
        Node any;
        if (count.Body is null) {
            any = new Invoke(new Member(navigation, "Any"));
        }
        else {
            var param = new Parameter($"item{_nextLambda++}");
            var body = ToBool(TranslatePredicateValue(count.Body, relationship.Target.TypeName, param));
            any = new Invoke(new Member(navigation, "Any"), new Lambda([param], body));
        }
        return new SqlGuardValue(nonEmpty ? any : new SN.Not(any), SqlGuardValueKind.Boolean, false);
    }

    private SqlGuardValue TranslateCount(string entityName, Node subject, CountExpr count) {
        var relationship = ResolveNavigation(entityName, count.RelationshipName);
        if (!IsCollection(relationship))
            throw Refuse(SqlGuardRefusalKind.CountNotCollection, $"count '{count.RelationshipName}' is not a collection.");
        var navigation = new Member(subject, DomainTypeMapping.ToPascalCase(relationship.Name));
        Node rawCount;
        if (count.Body is null) {
            rawCount = new Member(navigation, "Count");
        }
        else {
            var param = new Parameter($"item{_nextLambda++}");
            var body = ToBool(TranslatePredicateValue(count.Body, relationship.Target.TypeName, param));
            rawCount = new Invoke(new Member(navigation, "Count"), new Lambda([param], body));
        }
        return new SqlGuardValue(rawCount, SqlGuardValueKind.Integer, false, null, null, "int") {
            Min = 0,
            Max = int.MaxValue,
        };
    }

    private SqlGuardValue TranslateSum(string entityName, Node subject, SumExpr sum) {
        var relationship = ResolveNavigation(entityName, sum.RelationshipName);
        if (!IsCollection(relationship))
            throw Refuse(SqlGuardRefusalKind.SumNotCollection, $"sum '{sum.RelationshipName}' is not a collection.");
        var target = EntityNamed(relationship.Target.TypeName)
            ?? throw Refuse(SqlGuardRefusalKind.UnknownSumTarget, $"Unknown sum target '{relationship.Target.TypeName}'.");
        if (!TryGetEffectiveProperty(target, sum.PropertyName, out var property))
            throw Refuse(SqlGuardRefusalKind.SumPropertyNotFound,
                $"Sum property '{sum.PropertyName}' not found on '{target.Name}'.");
        var kind = KindOf(property.Type.TypeName).Kind;
        if (kind is not (SqlGuardValueKind.Integer or SqlGuardValueKind.Decimal or SqlGuardValueKind.Float))
            throw Refuse(SqlGuardRefusalKind.SumNotNumeric, $"Sum property '{sum.PropertyName}' is not numeric.");
        var nullable = property.Constraints.Any(static c => c is OptionalConstraint);
        var param = new Parameter($"item{_nextLambda++}");
        Node member = new Member(param, DomainTypeMapping.ToPascalCase(property.Name));
        object zero = kind switch {
            SqlGuardValueKind.Decimal => 0m,
            SqlGuardValueKind.Float => 0.0,
            _ => 0L,
        };
        Node nullableMember = new TypeCast(member, new OptionalTypeReference(ChosenClrType(kind)));
        if (nullable)
            nullableMember = new Coalesce(nullableMember,
                new Constant(kind == SqlGuardValueKind.Decimal ? 0m : kind == SqlGuardValueKind.Float ? 0.0 : 0L));
        var navigation = new Member(subject, DomainTypeMapping.ToPascalCase(relationship.Name));
        var sumNode = new Invoke(
            new Member(navigation, "Sum"),
            new Lambda([param], nullableMember));
        var coalesced = new Coalesce(sumNode, new Constant(zero));
        return new SqlGuardValue(coalesced, kind, false, null, null, nullable ? "long" : null);
    }

    private static Node ChosenClrType(SqlGuardValueKind kind) => kind switch {
        SqlGuardValueKind.Integer => TypeReference.To(typeof(long)),
        SqlGuardValueKind.Decimal => TypeReference.To(typeof(decimal)),
        SqlGuardValueKind.Float => TypeReference.To(typeof(double)),
        _ => TypeReference.To(typeof(long)),
    };

    private SqlGuardValue TranslateExists(string entityName, Node subject, DomainExpression target, bool negated) {
        if (target is PropertyAccess property) {
            var entity = EntityNamed(entityName);
            var relationship = entity?.Navigations.FirstOrDefault(n =>
                string.Equals(n.Name, property.Name, StringComparison.Ordinal));
            if (relationship is not null && IsCollection(relationship)) {
                var navigation = new Member(subject, DomainTypeMapping.ToPascalCase(relationship.Name));
                var any = new Invoke(new Member(navigation, "Any"));
                return new SqlGuardValue(negated ? new SN.Not(any) : any, SqlGuardValueKind.Boolean, false);
            }
            if (entity is not null && TryGetEffectiveProperty(entity, property.Name, out var declared)) {
                var value = PropertyValue(entity, subject, declared);
                if (!value.Nullable && value.Kind is not (SqlGuardValueKind.String or SqlGuardValueKind.Entity or SqlGuardValueKind.Other))
                    return new SqlGuardValue(new Constant(negated), SqlGuardValueKind.Boolean, false);
                Node test = new Equal(value.Node, new Constant(null!));
                if (!negated)
                    test = new SN.Not(test);
                return new SqlGuardValue(test, SqlGuardValueKind.Boolean, false);
            }
        }
        throw Refuse(SqlGuardRefusalKind.ExistsTargetNotTranslatable, "Exists target is not translatable.");
    }

    private enum ArithmeticKind { Add, Subtract }

    private SqlGuardValue TranslateArithmetic(string entityName, Node subject, DomainExpression leftExpr,
        DomainExpression rightExpr, ArithmeticKind kind) {
        if (!_allowArithmetic)
            throw Refuse(SqlGuardRefusalKind.ArithmeticMutationChecked,
                "Arithmetic in a mutation guard keeps the in-memory checked evaluation.");
        var left = Translate(leftExpr, entityName, subject);
        var right = Translate(rightExpr, entityName, subject);
        if (left.Kind != SqlGuardValueKind.Integer || right.Kind != SqlGuardValueKind.Integer)
            throw Refuse(SqlGuardRefusalKind.ArithmeticNonIntegral,
                "Only integral arithmetic with provable bounds can promise checked-overflow parity.");
        decimal min;
        decimal max;
        if (kind == ArithmeticKind.Add) {
            min = (decimal)left.Min + right.Min;
            max = (decimal)left.Max + right.Max;
        }
        else {
            min = (decimal)left.Min - right.Max;
            max = (decimal)left.Max - right.Min;
        }
        if (min < long.MinValue || max > long.MaxValue)
            throw Refuse(SqlGuardRefusalKind.ArithmeticOverflow,
                "Arithmetic bounds can overflow, so the in-memory checked failure would diverge.");
        Node node = kind == ArithmeticKind.Add
            ? new SN.Add(left.Node, right.Node)
            : new SN.Subtract(left.Node, right.Node);
        return new SqlGuardValue(node, SqlGuardValueKind.Integer, left.Nullable || right.Nullable, null, null, left.ClrType) {
            Min = (long)min,
            Max = (long)max,
        };
    }

    private SqlGuardValue TranslateLength(DomainExpression argument, string entityName, Node subject) {
        var value = Translate(argument, entityName, subject);
        if (value.Kind != SqlGuardValueKind.String)
            throw Refuse(SqlGuardRefusalKind.LengthExpectsString, "Length expects a string.");
        if (!value.Nullable && value.Node is Constant { Value: string literal })
            return new SqlGuardValue(new Constant((long)literal.Length), SqlGuardValueKind.Integer, false, null, null, "long");
        Node text = value.Nullable ? new Coalesce(value.Node, new Constant("")) : value.Node;
        var dialect = _storageModel.Dialect;
        if (!dialect.SupportsUtf16StringLengthSql || !value.Utf16StringLengthSql)
            throw Refuse(SqlGuardRefusalKind.StringLength,
                $"Length cannot promise UTF-16 code-unit string.Length parity on provider '{dialect.Name}'.");
        return new SqlGuardValue(new SN.Divide(SqlDataLength(text), new Constant(2)),
            SqlGuardValueKind.Integer, false, null, null, "long");
    }

    private bool DependsOnActionParameter(Node node) {
        if (node is Variable variable && _parameters.ContainsKey(variable.Name))
            return true;
        foreach (var child in node.Children)
            if (DependsOnActionParameter(child))
                return true;
        return false;
    }

    private enum QuantifierKind { Any, None, All }
}

internal sealed class GuardSqlRefusalException(SqlGuardRefusal refusal) : Exception(refusal.Message) {
    public SqlGuardRefusal Refusal { get; } = refusal;
}

/// <summary>The inclusive integral range a parameter is known to satisfy when a guard is evaluated.</summary>
internal readonly record struct GuardNumericBounds(long Min, long Max);
