using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Storage;

using SN = Poly.AbstractSyntax.Nodes;
using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (PolicySql) — renders SQL guard predicates and values from the storage
// GuardSqlPass plan. All expression-to-SQL translation and refusal classification lives in the
// storage pass; product only substitutes handler-local names into the published AST nodes.
public sealed partial class MinimalApiGenerator {
    private sealed record NormalizedDateTimeParameter(string ParameterName, string LocalName);

    private sealed record SqlGuardRenderContext(
        IReadOnlyDictionary<string, string> VariableRenames,
        IReadOnlyList<NormalizedDateTimeParameter> NormalizedDateTimes) {
        public Node Render(Node node, string? itemName = null) =>
            RenderSqlGuardNode(node, VariableRenames, itemName);

        public Node? RenderOptional(Node? node, string? itemName = null) =>
            node is null ? null : Render(node, itemName);
    }

    private SqlGuardPlan GuardSqlPlan => _analysis.RequireSqlGuardPlan(_domain);

    private Node SqlCollate(Node expression) =>
        new Invoke(
            new Member(new Member(new NamedTypeReference("Microsoft.EntityFrameworkCore.EF"), "Functions"), "Collate"),
            expression,
            new Constant(_storageModel.Dialect.OrdinalStringCollation!));

    private Node SqlDataLength(Node expression) =>
        new Invoke(
            new Member(new Member(new NamedTypeReference("Microsoft.EntityFrameworkCore.EF"), "Functions"), "DataLength"),
            expression);

    private SqlGuardActionPlan RequireGuardSqlActionPlan(Entity entity, Action definition) =>
        GuardSqlPlan.FindActionPlan(entity, definition)
        ?? throw new InvalidOperationException(
            $"SqlGuardPlanMetadata has no plan for action '{entity.Name}.{definition.Name}'.");

    private static SqlGuardRenderContext BuildGuardRenderContext(
        SqlGuardActionPlan actionPlan, ISet<string> usedNames) {
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        var normalized = new List<NormalizedDateTimeParameter>();
        foreach (var parameter in actionPlan.Parameters) {
            if (!parameter.IsNormalizedDateTime)
                continue;
            var localName = parameter.Name + "Utc";
            var suffix = 2;
            while (!usedNames.Add(localName))
                localName = parameter.Name + "Utc" + suffix++;
            renames[parameter.NormalizedLocalName!] = localName;
            normalized.Add(new NormalizedDateTimeParameter(parameter.Name, localName));
        }
        return new SqlGuardRenderContext(renames, normalized);
    }

    private static Node RenderSqlGuardNode(
        Node node, IReadOnlyDictionary<string, string> variableRenames, string? itemName) {
        switch (node) {
            case Variable variable when variableRenames.TryGetValue(variable.Name, out var renamed):
                return new Variable(renamed) {
                    IsConst = variable.IsConst,
                    IsOut = variable.IsOut,
                    OutVar = variable.OutVar,
                    OutType = variable.OutType is null ? null : RenderSqlGuardNode(variable.OutType, variableRenames, itemName),
                    DeclaredType = variable.DeclaredType is null ? null : RenderSqlGuardNode(variable.DeclaredType, variableRenames, itemName),
                };
            case Variable or Constant or NamedTypeReference or OptionalTypeReference or TypeReference:
                return node;
            case Parameter parameter: {
                    var name = itemName is not null
                        && string.Equals(parameter.Name, SqlGuardPlan.CanonicalItemParameterName, StringComparison.Ordinal)
                            ? itemName
                            : parameter.Name;
                    var typeReference = parameter.TypeReference is null
                        ? null
                        : RenderSqlGuardNode(parameter.TypeReference, variableRenames, itemName);
                    var defaultValue = parameter.DefaultValue is null
                        ? null
                        : RenderSqlGuardNode(parameter.DefaultValue, variableRenames, itemName);
                    return new Parameter(name, typeReference, defaultValue) {
                        Modifier = parameter.Modifier,
                        Attributes = parameter.Attributes,
                    };
                }
            case Member member:
                return new Member(RenderSqlGuardNode(member.Value, variableRenames, itemName), member.MemberName);
            case Invoke invoke:
                return new Invoke(
                    RenderSqlGuardNode(invoke.Delegate, variableRenames, itemName),
                    [.. invoke.Arguments.Select(argument => RenderSqlGuardNode(argument, variableRenames, itemName))]) {
                    TypeArguments = [.. invoke.TypeArguments.Select(argument =>
                        RenderSqlGuardNode(argument, variableRenames, itemName))],
                };
            case Lambda lambda:
                return new Lambda(
                    [.. lambda.Parameters.Select(parameter => (Parameter)RenderSqlGuardNode(parameter, variableRenames, itemName))],
                    RenderSqlGuardNode(lambda.Body, variableRenames, itemName)) {
                    IsAsync = lambda.IsAsync,
                    IsLocalFunction = lambda.IsLocalFunction,
                };
            case Equal equal:
                return new Equal(
                    RenderSqlGuardNode(equal.LeftHandValue, variableRenames, itemName),
                    RenderSqlGuardNode(equal.RightHandValue, variableRenames, itemName));
            case NotEqual notEqual:
                return new NotEqual(
                    RenderSqlGuardNode(notEqual.LeftHandValue, variableRenames, itemName),
                    RenderSqlGuardNode(notEqual.RightHandValue, variableRenames, itemName));
            case LessThan less:
                return new LessThan(
                    RenderSqlGuardNode(less.LeftHandValue, variableRenames, itemName),
                    RenderSqlGuardNode(less.RightHandValue, variableRenames, itemName));
            case LessThanOrEqual lessOrEqual:
                return new LessThanOrEqual(
                    RenderSqlGuardNode(lessOrEqual.LeftHandValue, variableRenames, itemName),
                    RenderSqlGuardNode(lessOrEqual.RightHandValue, variableRenames, itemName));
            case GreaterThan greater:
                return new GreaterThan(
                    RenderSqlGuardNode(greater.LeftHandValue, variableRenames, itemName),
                    RenderSqlGuardNode(greater.RightHandValue, variableRenames, itemName));
            case GreaterThanOrEqual greaterOrEqual:
                return new GreaterThanOrEqual(
                    RenderSqlGuardNode(greaterOrEqual.LeftHandValue, variableRenames, itemName),
                    RenderSqlGuardNode(greaterOrEqual.RightHandValue, variableRenames, itemName));
            case SN.And and:
                return new SN.And(
                    RenderSqlGuardNode(and.LeftHandValue, variableRenames, itemName),
                    RenderSqlGuardNode(and.RightHandValue, variableRenames, itemName));
            case SN.Or or:
                return new SN.Or(
                    RenderSqlGuardNode(or.LeftHandValue, variableRenames, itemName),
                    RenderSqlGuardNode(or.RightHandValue, variableRenames, itemName));
            case SN.Not not:
                return new SN.Not(RenderSqlGuardNode(not.Value, variableRenames, itemName));
            case SN.Add add:
                return new SN.Add(
                    RenderSqlGuardNode(add.LeftHandValue, variableRenames, itemName),
                    RenderSqlGuardNode(add.RightHandValue, variableRenames, itemName));
            case SN.Subtract subtract:
                return new SN.Subtract(
                    RenderSqlGuardNode(subtract.LeftHandValue, variableRenames, itemName),
                    RenderSqlGuardNode(subtract.RightHandValue, variableRenames, itemName));
            case SN.Divide divide:
                return new SN.Divide(
                    RenderSqlGuardNode(divide.LeftHandValue, variableRenames, itemName),
                    RenderSqlGuardNode(divide.RightHandValue, variableRenames, itemName));
            case Coalesce coalesce:
                return new Coalesce(
                    RenderSqlGuardNode(coalesce.LeftHandValue, variableRenames, itemName),
                    RenderSqlGuardNode(coalesce.RightHandValue, variableRenames, itemName));
            case TypeCast cast:
                return new TypeCast(
                    RenderSqlGuardNode(cast.Operand, variableRenames, itemName),
                    RenderSqlGuardNode(cast.TargetTypeReference, variableRenames, itemName),
                    cast.IsChecked) {
                    IsTypeAnnotation = cast.IsTypeAnnotation,
                };
            case Conditional conditional:
                return new Conditional(
                    RenderSqlGuardNode(conditional.Condition, variableRenames, itemName),
                    RenderSqlGuardNode(conditional.IfTrue, variableRenames, itemName),
                    RenderSqlGuardNode(conditional.IfFalse, variableRenames, itemName));
            case Default @default:
                return new Default(@default.TargetType is null
                    ? null
                    : RenderSqlGuardNode(@default.TargetType, variableRenames, itemName));
            case NullForgiving nullForgiving:
                return new NullForgiving(RenderSqlGuardNode(nullForgiving.Operand, variableRenames, itemName));
            default:
                return node;
        }
    }

    private SqlGuardValue? TryRenderGuardValue(
        SqlGuardActionPlan actionPlan, SqlGuardRenderContext render, string rootEntityName,
        DomainExpression expression) {
        var translation = actionPlan.FindTranslation(null, SqlGuardTranslationKind.Value, expression);
        if (translation?.Value is not { } value)
            return null;
        return value with { Node = render.Render(value.Node) };
    }
}
