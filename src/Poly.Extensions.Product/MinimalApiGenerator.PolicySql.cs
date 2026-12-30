using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Action = Poly.DomainModeling.Ontology.Action;
using Poly.Extensions.Storage;
using Poly.Interpretation;

using SN = Poly.AbstractSyntax.Nodes;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (PolicySql) — lowers a policy/guard DomainExpression to a single
// EF-translatable LINQ predicate over one entity row. The predicate is a bijection with the
// in-memory policy semantics: nullable comparisons are two-valued, string equality uses the
// provider's binary collation, and anything whose SQL shape cannot promise parity refuses so
// the caller keeps the AsNoTracking load-and-evaluate path.
public sealed partial class MinimalApiGenerator {
    private sealed class SqlPolicyRefusal(string message) : Exception(message);

    private enum SqlValueKind { Boolean, Integer, Decimal, Float, String, Enum, DateTime, Entity, Null, Other }

    private sealed record SqlValue(
        Node Node,
        SqlValueKind Kind,
        bool Nullable,
        string? EntityName = null,
        string? EnumName = null,
        string? ClrType = null) {
        public long Min { get; init; } = long.MinValue;
        public long Max { get; init; } = long.MaxValue;
        /// <summary>False when a string value reads a column whose SQL DATALENGTH is not UTF-16 bytes
        /// (e.g. an explicitly declared varchar/char/text SQL Server column), so DataLength/2 and the
        /// length equality guard cannot promise C# ordinal semantics.</summary>
        public bool Utf16StringLengthSql { get; init; } = true;
    }

    private sealed record NormalizedDateTimeParameter(string ParameterName, string LocalName);

    /// <summary>
    /// Translates <paramref name="expression"/> against one row of <paramref name="entity"/>.
    /// Returns null when any node cannot be promised to agree with the in-memory evaluation.
    /// </summary>
    private Node? TryTranslatePolicyPredicate(
        Entity entity,
        Node subject,
        DomainExpression expression,
        IReadOnlyDictionary<string, SqlValue>? parameters = null,
        IReadOnlyDictionary<string, Entity>? parameterEntities = null,
        bool allowArithmetic = true) {
        try {
            var translator = new PolicySqlTranslator(this, entity.Name, subject, parameters, parameterEntities, allowArithmetic);
            var value = translator.TranslatePredicate(expression, entity.Name, subject);
            return translator.ToBool(value);
        }
        catch (SqlPolicyRefusal) {
            return null;
        }
    }

    private Node? TryTranslateGuardCollectionBody(
        Entity rootEntity,
        Node rootSubject,
        Entity targetEntity,
        Node targetSubject,
        DomainExpression expression,
        IReadOnlyDictionary<string, SqlValue>? parameters,
        IReadOnlyDictionary<string, Entity>? parameterEntities) {
        try {
            var translator = new PolicySqlTranslator(this, rootEntity.Name, rootSubject, parameters, parameterEntities,
                allowArithmetic: true);
            return translator.TranslateBody(expression, targetEntity.Name, targetSubject);
        }
        catch (SqlPolicyRefusal) {
            return null;
        }
    }

    private SqlValue? TryTranslateGuardValue(
        Entity rootEntity,
        Node rootSubject,
        DomainExpression expression,
        IReadOnlyDictionary<string, SqlValue>? parameters,
        IReadOnlyDictionary<string, Entity>? parameterEntities) {
        try {
            var translator = new PolicySqlTranslator(this, rootEntity.Name, rootSubject, parameters, parameterEntities,
                allowArithmetic: true);
            return translator.TranslateValue(expression, rootEntity.Name, rootSubject);
        }
        catch (SqlPolicyRefusal) {
            return null;
        }
    }

    private IReadOnlyDictionary<string, SqlValue> BuildPolicyParameterValues(Action action,
        IReadOnlyDictionary<string, Entity> parameterEntities,
        ISet<string>? usedLocalNames = null,
        List<NormalizedDateTimeParameter>? normalizedDateTimes = null) {
        var values = new Dictionary<string, SqlValue>(StringComparer.Ordinal);
        foreach (var parameter in action.Parameters) {
            var nullable = parameter.Constraints.Any(static c => c is OptionalConstraint);
            if (parameterEntities.TryGetValue(parameter.Name, out var entity)) {
                values[parameter.Name] = new SqlValue(new Variable(parameter.Name), SqlValueKind.Entity, nullable, entity.Name);
                continue;
            }
            var kind = SqlKindOf(parameter.Type.TypeName, out var enumName);
            var clr = SqlClrOf(parameter.Type.TypeName);
            Node parameterNode = new Variable(parameter.Name);
            if (normalizedDateTimes is not null && kind == SqlValueKind.DateTime
                && string.Equals(clr, "DateTime", StringComparison.Ordinal)) {
                // The entity guard normalizes every DateTime operand through DateTimeInstant.ToUtc; a
                // query parameter keeps its caller's Kind unless the handler normalizes it before the
                // query. Bind the SQL predicate to that normalized local so the column converter and
                // the stored UTC instant compare the same instant.
                var localName = parameter.Name + "Utc";
                var suffix = 2;
                while (usedLocalNames is not null && !usedLocalNames.Add(localName))
                    localName = parameter.Name + "Utc" + suffix++;
                normalizedDateTimes.Add(new NormalizedDateTimeParameter(parameter.Name, localName));
                parameterNode = new Variable(localName);
            }
            values[parameter.Name] = new SqlValue(parameterNode, kind, nullable, null, enumName, clr);
        }
        return values;
    }

    private SqlValueKind SqlKindOf(string domainType, out string? enumName) {
        enumName = null;
        if (_enumLookup.TryGetValue(domainType, out _)) {
            enumName = domainType;
            return SqlValueKind.Enum;
        }
        if (_domain.Types.OfType<Entity>().Any(e => string.Equals(e.Name, domainType, StringComparison.Ordinal)))
            return SqlValueKind.Entity;
        var clr = StorageTypeName(domainType);
        return clr switch {
            "string" or "char" => SqlValueKind.String,
            "bool" => SqlValueKind.Boolean,
            "long" or "int" or "short" or "byte" or "sbyte" or "uint" or "ulong" or "ushort" => SqlValueKind.Integer,
            "decimal" => SqlValueKind.Decimal,
            "double" or "float" => SqlValueKind.Float,
            "DateTime" or "DateOnly" or "TimeOnly" or "TimeSpan" => SqlValueKind.DateTime,
            _ => SqlValueKind.Other,
        };
    }

    private string SqlClrOf(string domainType) => StorageTypeName(domainType);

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

    private sealed class PolicySqlTranslator {
        private readonly MinimalApiGenerator _gen;
        private readonly string _rootEntityName;
        private readonly Node _rootSubject;
        private readonly IReadOnlyDictionary<string, SqlValue> _parameters;
        private readonly IReadOnlyDictionary<string, Entity> _parameterEntities;
        private readonly bool _allowArithmetic;
        private readonly HashSet<string> _activePolicies = new(StringComparer.Ordinal);
        private int _nextLambda;
        private bool _inPredicate;

        public PolicySqlTranslator(
            MinimalApiGenerator gen,
            string rootEntityName,
            Node rootSubject,
            IReadOnlyDictionary<string, SqlValue>? parameters,
            IReadOnlyDictionary<string, Entity>? parameterEntities,
            bool allowArithmetic) {
            _gen = gen;
            _allowArithmetic = allowArithmetic;
            _rootEntityName = rootEntityName;
            _rootSubject = rootSubject;
            _parameters = parameters ?? new Dictionary<string, SqlValue>(StringComparer.Ordinal);
            _parameterEntities = parameterEntities ?? new Dictionary<string, Entity>(StringComparer.Ordinal);
        }

        private SqlValueKind KindOf(string domainType, out string? enumName) =>
            _gen.SqlKindOf(domainType, out enumName);

        public SqlValue Translate(DomainExpression expression) => Translate(expression, _rootEntityName, _rootSubject);

        public Node TranslateBody(DomainExpression expression, string entityName, Node subject) =>
            ToBool(TranslatePredicate(expression, entityName, subject));

        public SqlValue TranslateValue(DomainExpression expression, string entityName, Node subject) =>
            InContext(inPredicate: false, () => Translate(expression, entityName, subject));

        public SqlValue TranslatePredicate(DomainExpression expression, string entityName, Node subject) =>
            InContext(inPredicate: true, () => Translate(expression, entityName, subject));

        private SqlValue InContext(bool inPredicate, Func<SqlValue> translate) {
            var previous = _inPredicate;
            _inPredicate = inPredicate;
            try {
                return translate();
            }
            finally {
                _inPredicate = previous;
            }
        }

        private SqlValue Translate(DomainExpression expression, string entityName, Node subject) {
            switch (expression) {
                case PropertyAccess property:
                    return TranslateProperty(property, entityName, subject);
                case ParameterAccess parameter:
                    if (_parameters.TryGetValue(parameter.Name, out var value))
                        return value;
                    throw new SqlPolicyRefusal($"Unknown parameter '{parameter.Name}'.");
                case Literal literal:
                    return TranslateLiteral(literal);
                case MemberAccess access: {
                        var target = Translate(access.Target, entityName, subject);
                        if (target.Kind is SqlValueKind.Other or SqlValueKind.Null)
                            throw new SqlPolicyRefusal($"Member access on '{target.Kind}' is not translatable.");
                        return new SqlValue(
                            new Member(target.Node, DomainTypeMapping.ToPascalCase(access.MemberName)),
                            SqlValueKind.Other,
                            target.Nullable,
                            target.EntityName);
                    }
                case RelationshipNavigation navigation:
                    return TranslateNavigation(navigation, entityName, subject);
                case OwnedAccess owned: {
                        var relationship = ResolveNavigation(entityName, owned.OwnedName);
                        if (IsCollection(relationship))
                            throw new SqlPolicyRefusal("Owned access through a collection is not supported.");
                        var member = new Member(subject, DomainTypeMapping.ToPascalCase(relationship.Name));
                        var ownedValue = Translate(owned.Inner, relationship.Target.TypeName, member);
                        return relationship.IsRequiredToOne() ? ownedValue : ownedValue with { Nullable = true };
                    }
                case Comparison comparison:
                    return TranslateComparison(comparison, entityName, subject);
                case Poly.DomainModeling.Ontology.And and:
                    return new SqlValue(
                        new SN.And(ToBool(Translate(and.Left, entityName, subject)), ToBool(Translate(and.Right, entityName, subject))),
                        SqlValueKind.Boolean, false);
                case Poly.DomainModeling.Ontology.Or or:
                    return new SqlValue(
                        new SN.Or(ToBool(Translate(or.Left, entityName, subject)), ToBool(Translate(or.Right, entityName, subject))),
                        SqlValueKind.Boolean, false);
                case Poly.DomainModeling.Ontology.Not not:
                    return new SqlValue(new SN.Not(ToBool(Translate(not.Operand, entityName, subject))), SqlValueKind.Boolean, false);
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
                case Poly.DomainModeling.Ontology.Add add:
                    return TranslateArithmetic(entityName, subject, add.Left, add.Right, ArithmeticKind.Add);
                case Poly.DomainModeling.Ontology.Subtract subtract:
                    return TranslateArithmetic(entityName, subject, subtract.Left, subtract.Right, ArithmeticKind.Subtract);
                case FunctionCall { Name: "Length", Arguments.Count: 1 } length:
                    return TranslateLength(length.Arguments[0], entityName, subject);
                default:
                    throw new SqlPolicyRefusal($"Expression '{expression.GetType().Name}' is not SQL-translatable.");
            }
        }

        private SqlValue TranslateLiteral(Literal literal) {
            if (literal.Value is null)
                return new SqlValue(new Constant(null!), SqlValueKind.Null, true);
            var kind = literal.Value switch {
                bool => SqlValueKind.Boolean,
                string => SqlValueKind.String,
                long or int or short or byte or sbyte or uint or ulong or ushort => SqlValueKind.Integer,
                decimal => SqlValueKind.Decimal,
                double or float => SqlValueKind.Float,
                DateTime => SqlValueKind.DateTime,
                _ => SqlValueKind.Other,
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
            var value = new SqlValue(new Constant(literal.Value), kind, false, null, null, clr);
            return kind == SqlValueKind.Integer && literal.Value is not null
                ? value with {
                    Min = Convert.ToInt64(literal.Value, System.Globalization.CultureInfo.InvariantCulture),
                    Max = Convert.ToInt64(literal.Value, System.Globalization.CultureInfo.InvariantCulture),
                }
                : value;
        }

        private SqlValue TranslateProperty(PropertyAccess property, string entityName, Node subject) {
            var entity = EntityNamed(entityName) ?? throw new SqlPolicyRefusal($"Unknown entity '{entityName}'.");
            if (_gen.TryGetEffectiveProperty(entity, property.Name, out var declared))
                return PropertyValue(entity, subject, declared);
            if (TryResolvePolicy(entity, property.Name, out var policy, out var owner)) {
                return ExpandPolicy(owner, policy, subject);
            }
            if (entity.Navigations.FirstOrDefault(n =>
                    string.Equals(n.Name, property.Name, StringComparison.Ordinal)) is { } navigation) {
                if (IsCollection(navigation))
                    throw new SqlPolicyRefusal($"Collection navigation '{property.Name}' used as a value.");
                return new SqlValue(
                    new Member(subject, DomainTypeMapping.ToPascalCase(navigation.Name)),
                    SqlValueKind.Entity,
                    !navigation.IsRequiredToOne(),
                    navigation.Target.TypeName);
            }
            // An outer action parameter only resolves a name the current entity or quantifier item
            // does not declare (#1643): a collection-item property such as ExcludedRow.factPresent
            // must not lose to an action parameter with the same name.
            if (_parameters.TryGetValue(property.Name, out var parameter))
                return parameter;
            throw new SqlPolicyRefusal($"Property or policy '{property.Name}' not found on '{entityName}'.");
        }

        private SqlValue PropertyValue(Entity entity, Node subject, Property property) {
            var kind = KindOf(property.Type.TypeName, out var enumName);
            var nullable = property.Constraints.Any(static c => c is OptionalConstraint);
            var propertyValue = new SqlValue(
                new Member(subject, DomainTypeMapping.ToPascalCase(property.Name)),
                kind,
                nullable,
                kind == SqlValueKind.Entity ? property.Type.TypeName : null,
                enumName,
                _gen.SqlClrOf(property.Type.TypeName)) {
                Utf16StringLengthSql = kind != SqlValueKind.String
                    || _gen.StringColumnSupportsUtf16LengthSql(entity, property),
            };
            if (kind == SqlValueKind.Integer) {
                long min = long.MinValue;
                long max = long.MaxValue;
                foreach (var range in property.Constraints.OfType<RangeConstraint>()) {
                    if (range.Minimum is long lower)
                        min = Math.Max(min, lower);
                    else if (range.Minimum is int lowerInt)
                        min = Math.Max(min, lowerInt);
                    if (range.Maximum is long upper)
                        max = Math.Min(max, upper);
                    else if (range.Maximum is int upperInt)
                        max = Math.Min(max, upperInt);
                }
                propertyValue = propertyValue with { Min = min, Max = max };
            }
            return propertyValue;
        }

        private SqlValue ExpandPolicy(Entity owner, Policy policy, Node subject) {
            var key = owner.Name + "." + policy.Name;
            if (!_activePolicies.Add(key))
                throw new SqlPolicyRefusal($"Policy '{key}' is recursive.");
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

        public Node ToBool(SqlValue value) {
            if (value.Kind != SqlValueKind.Boolean)
                throw new SqlPolicyRefusal($"Expected a boolean expression, got {value.Kind}.");
            return value.Nullable ? new Equal(value.Node, new Constant(true)) : value.Node;
        }

        private static SqlValue ToBoolValue(SqlValue value) =>
            value.Kind != SqlValueKind.Boolean
                ? throw new SqlPolicyRefusal($"Expected a boolean expression, got {value.Kind}.")
                : value.Nullable ? new SqlValue(new Equal(value.Node, new Constant(true)), SqlValueKind.Boolean, false) : value;

        private Relationship ResolveNavigation(string entityName, string relationshipName) {
            var entity = EntityNamed(entityName) ?? throw new SqlPolicyRefusal($"Unknown entity '{entityName}'.");
            var relationship = entity.Navigations.FirstOrDefault(n =>
                string.Equals(n.Name, relationshipName, StringComparison.Ordinal));
            if (relationship is null)
                throw new SqlPolicyRefusal($"Navigation '{entityName}.{relationshipName}' not found.");
            return relationship;
        }

        private static bool IsCollection(Relationship relationship) =>
            relationship.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;

        private Entity? EntityNamed(string name) =>
            _gen._domain.Types.OfType<Entity>().FirstOrDefault(e =>
                string.Equals(e.Name, name, StringComparison.Ordinal));

        private SqlValue TranslateNavigation(RelationshipNavigation navigation, string entityName, Node subject) {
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
                var entity = EntityNamed(currentEntity) ?? throw new SqlPolicyRefusal($"Unknown entity '{currentEntity}'.");
                var relationship = entity.Navigations.FirstOrDefault(n =>
                    string.Equals(n.Name, hop.RelationshipName, StringComparison.Ordinal));
                if (relationship is null && isFirst
                    && _parameterEntities.TryGetValue(hop.RelationshipName, out var parameterEntity)) {
                    if (!_parameters.TryGetValue(hop.RelationshipName, out var parameter))
                        throw new SqlPolicyRefusal($"Parameter '{hop.RelationshipName}' has no value.");
                    currentEntity = parameterEntity.Name;
                    currentSubject = parameter.Node;
                    if (parameter.Nullable)
                        pathGuards.Add(new NotEqual(currentSubject, new Constant(null!)));
                    continue;
                }
                if (relationship is null)
                    throw new SqlPolicyRefusal($"Navigation '{currentEntity}.{hop.RelationshipName}' not found.");
                if (IsCollection(relationship))
                    throw new SqlPolicyRefusal($"Path-prefix through collection '{hop.RelationshipName}' is not supported.");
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

        private SqlValue TranslatePathComparison(
            Comparison comparison, PropertyAccess leftLeaf, string targetEntityName, Node targetSubject, IReadOnlyList<Node> pathGuards) {
            var targetEntity = EntityNamed(targetEntityName)
                ?? throw new SqlPolicyRefusal($"Unknown entity '{targetEntityName}'.");
            if (!_gen.TryGetEffectiveProperty(targetEntity, leftLeaf.Name, out var leftProperty))
                throw new SqlPolicyRefusal($"Property '{leftLeaf.Name}' not found on '{targetEntityName}'.");
            var left = PropertyValue(targetEntity, targetSubject, leftProperty);
            if (pathGuards.Count > 0)
                left = ThroughPath(left, pathGuards);

            SqlValue right;
            try {
                // Caller preference (mirrors ExpressionTypeInference.ChoosePathComparisonRightScope):
                // an unqualified right operand binds to the enclosing entity when it declares the
                // name, falling back to the related target's scope.
                var rootEntity = EntityNamed(_rootEntityName)
                    ?? throw new SqlPolicyRefusal($"Unknown entity '{_rootEntityName}'.");
                right = TranslateComparisonOperand(comparison.Right, _rootEntityName, _rootSubject, left.EnumName, rootEntity);
            }
            catch (SqlPolicyRefusal) {
                right = TranslateComparisonOperand(comparison.Right, targetEntityName, targetSubject, left.EnumName, targetEntity);
            }
            return CombineComparison(comparison.Kind, left, right);
        }

        /// <summary>
        /// Wraps a path read in its optional-hop presence guard with a nullable-typed conditional, so the
        /// expression is null-safe in memory and compiles without a nullable dereference warning while EF
        /// still translates the LEFT JOIN comparison.
        /// </summary>
        private static SqlValue ThroughPath(SqlValue value, IReadOnlyList<Node> guards) {
            var guard = guards[0];
            for (var i = 1; i < guards.Count; i++)
                guard = new SN.And(guard, guards[i]);
            Node inner = value.Kind switch {
                SqlValueKind.Boolean => ClrTypeNode("bool"),
                SqlValueKind.Integer => ClrTypeNode(value.ClrType ?? "long"),
                SqlValueKind.String => ClrTypeNode("string"),
                SqlValueKind.Decimal => ClrTypeNode("decimal"),
                SqlValueKind.Float => ClrTypeNode(value.ClrType ?? "double"),
                SqlValueKind.DateTime => ClrTypeNode(value.ClrType ?? "DateTime"),
                SqlValueKind.Enum => new NamedTypeReference(value.EnumName ?? value.ClrType ?? "object"),
                SqlValueKind.Entity => new NamedTypeReference(value.EntityName ?? value.ClrType ?? "object"),
                SqlValueKind.Other => ClrTypeNode(value.ClrType ?? "object"),
                _ => ClrTypeNode("object"),
            };
            var nullableType = new OptionalTypeReference(inner);
            var conditional = new Conditional(guard, value.Node, new Default(nullableType));
            return value with { Node = conditional, Nullable = true };
        }

        private SqlValue TranslateComparison(Comparison comparison, string entityName, Node subject) {
            var entity = EntityNamed(entityName) ?? throw new SqlPolicyRefusal($"Unknown entity '{entityName}'.");
            // A count compared only for emptiness is an EXISTS that stops at the first matching row, not a COUNT(*)
            // over every child row: `count c [where p] == 0` is `!c.Any(p)`, `count c [where p] > 0` is `c.Any(p)`.
            if (ActionAggregateFacts.TryGetEmptinessTest(comparison, out var tested, out var nonEmpty))
                return TranslateEmptiness(entityName, subject, tested, nonEmpty);
            if (TryTranslateStringLengthEmptiness(comparison, entityName, subject, out var lengthEmptiness))
                return lengthEmptiness;
            var leftEnum = EnumTypeOf(comparison.Left, entityName);
            var rightEnum = EnumTypeOf(comparison.Right, entityName);
            // The other side's enum type adapts a bare member name literally.
            var left = TranslateComparisonOperand(comparison.Left, entityName, subject, rightEnum, entity);
            var right = TranslateComparisonOperand(comparison.Right, entityName, subject, leftEnum, entity);
            return CombineComparison(comparison.Kind, left, right);
        }

        private bool TryTranslateStringLengthEmptiness(Comparison comparison, string entityName, Node subject,
            out SqlValue result) {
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
            if (text.Kind != SqlValueKind.String)
                return false;
            var dialect = _gen._storageModel.Dialect;
            if (!dialect.SupportsProviderSensitiveStringSql)
                return false;
            if (dialect.StringEqualityPushdown == StorageStringEqualityPushdown.BinaryCollationWithLengthGuard
                && !text.Utf16StringLengthSql)
                return false;
            // Length lowers over `(value ?? "")`, so an absent optional string is empty in C#.
            Node node = empty.Value
                ? (text.Nullable
                    ? (Node)new SN.Or(new Equal(text.Node, new Constant(null!)), new Equal(text.Node, new Constant("")))
                    : new Equal(text.Node, new Constant("")))
                : (text.Nullable
                    ? (Node)new SN.And(new NotEqual(text.Node, new Constant(null!)), new NotEqual(text.Node, new Constant("")))
                    : new NotEqual(text.Node, new Constant("")));
            result = new SqlValue(node, SqlValueKind.Boolean, false);
            return true;
        }

        private string? EnumTypeOf(DomainExpression expression, string entityName) {
            switch (expression) {
                case PropertyAccess property: {
                        var entity = EntityNamed(entityName);
                        if (entity is null || !_gen.TryGetEffectiveProperty(entity, property.Name, out var declared))
                            return null;
                        return _gen._enumLookup.ContainsKey(declared.Type.TypeName) ? declared.Type.TypeName : null;
                    }
                case ParameterAccess parameter:
                    if (_parameters.TryGetValue(parameter.Name, out var value) && value.Kind == SqlValueKind.Enum)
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
                            && _gen.TryGetEffectiveProperty(targetEntity, propertyLeaf.Name, out var target)
                            && _gen._enumLookup.ContainsKey(target.Type.TypeName)
                            ? target.Type.TypeName
                            : null;
                    }
                default:
                    return null;
            }
        }

        private SqlValue TranslateComparisonOperand(
            DomainExpression expression, string entityName, Node subject, string? enumHint, Entity entity) {
            if (enumHint is not null && TryTranslateEnumMember(expression, enumHint, entityName, out var enumValue))
                return enumValue;
            return Translate(expression, entityName, subject);
        }

        private bool TryTranslateEnumMember(
            DomainExpression expression, string enumTypeName, string entityName, out SqlValue value) {
            value = null!;
            if (!_gen._enumLookup.TryGetValue(enumTypeName, out var enumType))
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
            if (expression is PropertyAccess && ((entity is not null && _gen.TryGetEffectiveProperty(entity, memberName, out _))
                || _parameters.ContainsKey(memberName)))
                return false;
            value = new SqlValue(
                new Member(new NamedTypeReference(enumType.Name), memberName),
                SqlValueKind.Enum, false, null, enumType.Name);
            return true;
        }

        private static bool TrySimplifyBooleanComparison(ComparisonKind kind, SqlValue left, SqlValue right, out SqlValue result) {
            result = null!;
            if (kind is not (ComparisonKind.Equal or ComparisonKind.NotEqual)
                || left.Kind != SqlValueKind.Boolean || right.Kind != SqlValueKind.Boolean)
                return false;
            bool constant;
            SqlValue other;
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
            result = new SqlValue(negate ? new SN.Not(other.Node) : other.Node, SqlValueKind.Boolean, false);
            return true;
        }

        private SqlValue CombineComparison(ComparisonKind kind, SqlValue left, SqlValue right) {
            if (left.Kind == SqlValueKind.Null || right.Kind == SqlValueKind.Null) {
                if (left.Kind == SqlValueKind.Null && right.Kind == SqlValueKind.Null) {
                    var isEqual = kind is ComparisonKind.Equal or ComparisonKind.LessThanOrEqual or ComparisonKind.GreaterThanOrEqual;
                    if (kind == ComparisonKind.NotEqual)
                        isEqual = false;
                    if (kind is ComparisonKind.LessThan or ComparisonKind.GreaterThan)
                        isEqual = false;
                    return new SqlValue(new Constant(isEqual), SqlValueKind.Boolean, false);
                }
                var side = left.Kind == SqlValueKind.Null ? right : left;
                if (kind is ComparisonKind.LessThan or ComparisonKind.LessThanOrEqual
                    or ComparisonKind.GreaterThan or ComparisonKind.GreaterThanOrEqual)
                    return new SqlValue(new Constant(false), SqlValueKind.Boolean, false);
                var equal = kind == ComparisonKind.Equal;
                if (!side.Nullable) {
                    // A non-nullable value-type/property read is never null; reference reads keep the test.
                    if (side.Kind is SqlValueKind.Integer or SqlValueKind.Decimal or SqlValueKind.Float
                        or SqlValueKind.Boolean or SqlValueKind.DateTime or SqlValueKind.Enum)
                        return new SqlValue(new Constant(!equal), SqlValueKind.Boolean, false);
                }
                var nullTest = equal
                    ? (Node)new Equal(side.Node, new Constant(null!))
                    : new NotEqual(side.Node, new Constant(null!));
                return new SqlValue(nullTest, SqlValueKind.Boolean, false);
            }

            if (kind is ComparisonKind.Equal or ComparisonKind.NotEqual
                && (left.Kind is SqlValueKind.Other || right.Kind is SqlValueKind.Other))
                throw new SqlPolicyRefusal("Equality on a composite value cannot promise SQL parity.");

            if (kind is ComparisonKind.LessThan or ComparisonKind.LessThanOrEqual
                or ComparisonKind.GreaterThan or ComparisonKind.GreaterThanOrEqual) {
                if (left.Kind is SqlValueKind.String or SqlValueKind.Boolean or SqlValueKind.Enum
                    or SqlValueKind.Entity or SqlValueKind.Other
                    || right.Kind is SqlValueKind.String or SqlValueKind.Boolean or SqlValueKind.Enum
                    or SqlValueKind.Entity or SqlValueKind.Other)
                    throw new SqlPolicyRefusal("Ordering comparison on a non-ordered value cannot promise ordinal parity.");
            }
            if ((left.Kind == SqlValueKind.DateTime || right.Kind == SqlValueKind.DateTime)
                && (DependsOnActionParameter(left.Node) || DependsOnActionParameter(right.Node))) {
                // The entity method normalizes every DateTime operand through DateTimeInstant.ToUtc; a query
                // parameter keeps its caller's Kind in SQL, so the guard falls back to the in-memory method.
                throw new SqlPolicyRefusal("DateTime comparison with an action parameter cannot promise instant parity in SQL.");
            }

            if (TrySimplifyBooleanComparison(kind, left, right, out var boolean))
                return boolean;

            var l = left.Node;
            var r = right.Node;
            var dialect = _gen._storageModel.Dialect;
            if (kind is ComparisonKind.Equal or ComparisonKind.NotEqual
                && (left.Kind == SqlValueKind.String || right.Kind == SqlValueKind.String)) {
                if (!dialect.SupportsProviderSensitiveStringSql)
                    throw new SqlPolicyRefusal(
                        $"String comparison cannot promise ordinal semantics on provider '{dialect.Name}'.");
                if (dialect.StringEqualityPushdown == StorageStringEqualityPushdown.BinaryCollationWithLengthGuard
                    && ((left.Kind == SqlValueKind.String && !left.Utf16StringLengthSql)
                        || (right.Kind == SqlValueKind.String && !right.Utf16StringLengthSql)))
                    throw new SqlPolicyRefusal(
                        "String equality on a non-Unicode text column cannot promise UTF-16 DataLength parity in SQL.");
                if (left.Kind == SqlValueKind.String && l is not Constant)
                    l = _gen.SqlCollate(l);
                if (right.Kind == SqlValueKind.String && r is not Constant)
                    r = _gen.SqlCollate(r);
            }

            Node BaseCompare() {
                if (kind is ComparisonKind.Equal or ComparisonKind.NotEqual
                    && left.Kind == SqlValueKind.String && right.Kind == SqlValueKind.String
                    && dialect.StringEqualityPushdown == StorageStringEqualityPushdown.BinaryCollationWithLengthGuard) {
                    // SQL Server '=' pads trailing spaces under every collation; ordinal C# does not.
                    // Equal lengths together with the binary collation compare the full strings exactly.
                    Node compare = kind == ComparisonKind.Equal ? new Equal(l, r) : new NotEqual(l, r);
                    var sameLength = new Equal(_gen.SqlDataLength(left.Node), _gen.SqlDataLength(right.Node));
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
                    _ => throw new SqlPolicyRefusal($"Comparison kind '{kind}' is not supported."),
                };
            }

            if (kind == ComparisonKind.Equal) {
                if (left.Nullable && right.Nullable) {
                    var bothNull = new SN.And(new Equal(left.Node, new Constant(null!)), new Equal(right.Node, new Constant(null!)));
                    var bothPresent = new SN.And(
                        new NotEqual(left.Node, new Constant(null!)),
                        new SN.And(new NotEqual(right.Node, new Constant(null!)), BaseCompare()));
                    return new SqlValue(new SN.Or(bothNull, bothPresent), SqlValueKind.Boolean, false);
                }
                if (left.Nullable)
                    return _inPredicate
                        ? new SqlValue(BaseCompare(), SqlValueKind.Boolean, false)
                        : new SqlValue(new SN.And(new NotEqual(left.Node, new Constant(null!)), BaseCompare()), SqlValueKind.Boolean, false);
                if (right.Nullable)
                    return _inPredicate
                        ? new SqlValue(BaseCompare(), SqlValueKind.Boolean, false)
                        : new SqlValue(new SN.And(new NotEqual(right.Node, new Constant(null!)), BaseCompare()), SqlValueKind.Boolean, false);
                return new SqlValue(BaseCompare(), SqlValueKind.Boolean, false);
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
                    return new SqlValue(new SN.Or(exactlyOneNull, bothPresentDiff), SqlValueKind.Boolean, false);
                }
                if (left.Nullable)
                    return new SqlValue(
                        new SN.Or(new Equal(left.Node, new Constant(null!)), BaseCompare()), SqlValueKind.Boolean, false);
                if (right.Nullable)
                    return new SqlValue(
                        new SN.Or(new Equal(right.Node, new Constant(null!)), BaseCompare()), SqlValueKind.Boolean, false);
                return new SqlValue(BaseCompare(), SqlValueKind.Boolean, false);
            }

            Node ordered = BaseCompare();
            if (left.Nullable)
                ordered = new SN.And(new NotEqual(left.Node, new Constant(null!)), ordered);
            if (right.Nullable)
                ordered = new SN.And(new NotEqual(right.Node, new Constant(null!)), ordered);
            return new SqlValue(ordered, SqlValueKind.Boolean, false);
        }

        private SqlValue Quantifier(string entityName, Node subject, string relationshipName, DomainExpression body, QuantifierKind kind) {
            var relationship = ResolveNavigation(entityName, relationshipName);
            if (!IsCollection(relationship))
                throw new SqlPolicyRefusal($"Quantifier '{relationshipName}' is not a collection.");
            var navigation = new Member(subject, DomainTypeMapping.ToPascalCase(relationship.Name));
            var param = new Parameter($"item{_nextLambda++}");
            var translatedBody = ToBool(TranslatePredicate(body, relationship.Target.TypeName, param));
            var predicate = new Lambda([param], translatedBody);
            return kind switch {
                QuantifierKind.Any => new SqlValue(
                    new Invoke(new Member(navigation, "Any"), predicate), SqlValueKind.Boolean, false),
                QuantifierKind.None => new SqlValue(
                    new SN.Not(new Invoke(new Member(navigation, "Any"), predicate)), SqlValueKind.Boolean, false),
                QuantifierKind.All => new SqlValue(
                    new SN.And(
                        new Invoke(new Member(navigation, "Any")),
                        new Invoke(new Member(navigation, "All"), predicate)),
                    SqlValueKind.Boolean, false),
                _ => throw new SqlPolicyRefusal("Unsupported quantifier kind."),
            };
        }

        private SqlValue TranslateEmptiness(string entityName, Node subject, CountExpr count, bool nonEmpty) {
            var relationship = ResolveNavigation(entityName, count.RelationshipName);
            if (!IsCollection(relationship))
                throw new SqlPolicyRefusal($"count '{count.RelationshipName}' is not a collection.");
            var navigation = new Member(subject, DomainTypeMapping.ToPascalCase(relationship.Name));
            Node any;
            if (count.Body is null) {
                any = new Invoke(new Member(navigation, "Any"));
            }
            else {
                var param = new Parameter($"item{_nextLambda++}");
                var body = ToBool(TranslatePredicate(count.Body, relationship.Target.TypeName, param));
                any = new Invoke(new Member(navigation, "Any"), new Lambda([param], body));
            }
            return new SqlValue(nonEmpty ? any : new SN.Not(any), SqlValueKind.Boolean, false);
        }

        private SqlValue TranslateCount(string entityName, Node subject, CountExpr count) {
            var relationship = ResolveNavigation(entityName, count.RelationshipName);
            if (!IsCollection(relationship))
                throw new SqlPolicyRefusal($"count '{count.RelationshipName}' is not a collection.");
            var navigation = new Member(subject, DomainTypeMapping.ToPascalCase(relationship.Name));
            Node rawCount;
            if (count.Body is null) {
                rawCount = new Member(navigation, "Count");
            }
            else {
                var param = new Parameter($"item{_nextLambda++}");
                var body = ToBool(TranslatePredicate(count.Body, relationship.Target.TypeName, param));
                rawCount = new Invoke(new Member(navigation, "Count"), new Lambda([param], body));
            }
            return new SqlValue(rawCount, SqlValueKind.Integer, false, null, null, "int") {
                Min = 0,
                Max = int.MaxValue,
            };
        }

        private SqlValue TranslateSum(string entityName, Node subject, SumExpr sum) {
            var relationship = ResolveNavigation(entityName, sum.RelationshipName);
            if (!IsCollection(relationship))
                throw new SqlPolicyRefusal($"sum '{sum.RelationshipName}' is not a collection.");
            var target = EntityNamed(relationship.Target.TypeName)
                ?? throw new SqlPolicyRefusal($"Unknown sum target '{relationship.Target.TypeName}'.");
            if (!_gen.TryGetEffectiveProperty(target, sum.PropertyName, out var property))
                throw new SqlPolicyRefusal($"Sum property '{sum.PropertyName}' not found on '{target.Name}'.");
            var kind = KindOf(property.Type.TypeName, out _);
            if (kind is not (SqlValueKind.Integer or SqlValueKind.Decimal or SqlValueKind.Float))
                throw new SqlPolicyRefusal($"Sum property '{sum.PropertyName}' is not numeric.");
            var nullable = property.Constraints.Any(static c => c is OptionalConstraint);
            var param = new Parameter($"item{_nextLambda++}");
            Node member = new Member(param, DomainTypeMapping.ToPascalCase(property.Name));
            object zero = kind switch {
                SqlValueKind.Decimal => 0m,
                SqlValueKind.Float => 0.0,
                _ => 0L,
            };
            Node nullableMember = new TypeCast(member, new OptionalTypeReference(ChosenClrType(kind)));
            if (nullable)
                nullableMember = new Coalesce(nullableMember, new Constant(kind == SqlValueKind.Decimal ? 0m : kind == SqlValueKind.Float ? 0.0 : 0L));
            var navigation = new Member(subject, DomainTypeMapping.ToPascalCase(relationship.Name));
            var sumNode = new Invoke(
                new Member(navigation, "Sum"),
                new Lambda([param], nullableMember));
            var coalesced = new Coalesce(sumNode, new Constant(zero));
            return new SqlValue(coalesced, kind, false, null, null, nullable ? "long" : null);
        }

        private static Node ChosenClrType(SqlValueKind kind) => kind switch {
            SqlValueKind.Integer => TypeReference.To(typeof(long)),
            SqlValueKind.Decimal => TypeReference.To(typeof(decimal)),
            SqlValueKind.Float => TypeReference.To(typeof(double)),
            _ => TypeReference.To(typeof(long)),
        };

        private SqlValue TranslateExists(string entityName, Node subject, DomainExpression target, bool negated) {
            if (target is PropertyAccess property) {
                var entity = EntityNamed(entityName);
                var relationship = entity?.Navigations.FirstOrDefault(n =>
                    string.Equals(n.Name, property.Name, StringComparison.Ordinal));
                if (relationship is not null && IsCollection(relationship)) {
                    var navigation = new Member(subject, DomainTypeMapping.ToPascalCase(relationship.Name));
                    var any = new Invoke(new Member(navigation, "Any"));
                    return new SqlValue(negated ? new SN.Not(any) : any, SqlValueKind.Boolean, false);
                }
                if (entity is not null && _gen.TryGetEffectiveProperty(entity, property.Name, out var declared)) {
                    var value = PropertyValue(entity, subject, declared);
                    if (!value.Nullable && value.Kind is not (SqlValueKind.String or SqlValueKind.Entity or SqlValueKind.Other))
                        return new SqlValue(new Constant(negated), SqlValueKind.Boolean, false);
                    Node test = new Equal(value.Node, new Constant(null!));
                    if (!negated)
                        test = new SN.Not(test);
                    return new SqlValue(test, SqlValueKind.Boolean, false);
                }
            }
            throw new SqlPolicyRefusal("Exists target is not translatable.");
        }

        private enum ArithmeticKind { Add, Subtract }

        private SqlValue TranslateArithmetic(string entityName, Node subject, DomainExpression leftExpr, DomainExpression rightExpr, ArithmeticKind kind) {
            if (!_allowArithmetic)
                throw new SqlPolicyRefusal("Arithmetic in a mutation guard keeps the in-memory checked evaluation.");
            var left = Translate(leftExpr, entityName, subject);
            var right = Translate(rightExpr, entityName, subject);
            if (left.Kind != SqlValueKind.Integer || right.Kind != SqlValueKind.Integer)
                throw new SqlPolicyRefusal("Only integral arithmetic with provable bounds can promise checked-overflow parity.");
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
                throw new SqlPolicyRefusal("Arithmetic bounds can overflow, so the in-memory checked failure would diverge.");
            Node node = kind == ArithmeticKind.Add
                ? new SN.Add(left.Node, right.Node)
                : new SN.Subtract(left.Node, right.Node);
            return new SqlValue(node, SqlValueKind.Integer, left.Nullable || right.Nullable, null, null, left.ClrType) {
                Min = (long)min,
                Max = (long)max,
            };
        }

        private SqlValue TranslateLength(DomainExpression argument, string entityName, Node subject) {
            var value = Translate(argument, entityName, subject);
            if (value.Kind != SqlValueKind.String)
                throw new SqlPolicyRefusal("Length expects a string.");
            if (!value.Nullable && value.Node is Constant { Value: string literal })
                return new SqlValue(new Constant((long)literal.Length), SqlValueKind.Integer, false, null, null, "long");
            Node text = value.Nullable ? new Coalesce(value.Node, new Constant("")) : value.Node;
            var dialect = _gen._storageModel.Dialect;
            if (!dialect.SupportsUtf16StringLengthSql || !value.Utf16StringLengthSql)
                throw new SqlPolicyRefusal(
                    $"Length cannot promise UTF-16 code-unit string.Length parity on provider '{dialect.Name}'.");
            return new SqlValue(new SN.Divide(_gen.SqlDataLength(text), new Constant(2)), SqlValueKind.Integer, false, null, null, "long");
        }

        private bool DependsOnActionParameter(Node node) {
            if (node is Variable variable && _parameters.ContainsKey(variable.Name))
                return true;
            foreach (var child in node.Children)
                if (DependsOnActionParameter(child))
                    return true;
            return false;
        }
    }

    private enum QuantifierKind { Any, None, All }
}
