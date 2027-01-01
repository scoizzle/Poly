using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Ontology;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Lowering;

// Authored failure messages (#1982): the `or` tail of a guard or policy, lowered into the failure branch.
public sealed partial class DomainModuleLowering {
    /// <summary>
    /// The authored message of a failing guard: the use's own tail (<paramref name="use"/>, a require of a policy
    /// or an inline guard), else the policy definition's. An inline template is the default; a catalog tail
    /// takes the catalog's locale entry for its key (the failure code when no key is written). Each captured
    /// placeholder is lowered by <paramref name="lower"/> in the guard's scope. Null when nothing is authored,
    /// so the failure keeps today's generated wording.
    /// </summary>
    internal static FailureLowering.AuthoredMessage? AuthoredMessageFor(
        Policy use, Policy? definition, string code, Domain domain,
        Func<DomainExpression, LoweredExpression> lower) {
        var message = use.Message ?? definition?.Message;
        if (message is null)
            return null;
        string template;
        string? key = null;
        if (message.Template is { } inline) {
            template = inline.Text;
        }
        else {
            key = message.Key ?? code;
            var catalog = domain.MessageCatalogs.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, message.Catalog, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"Failure message catalog '{message.Catalog}' is not declared.");
            var entry = catalog.Entries.FirstOrDefault(candidate =>
                candidate is { Culture: null, Title: false } && string.Equals(candidate.Key, key, StringComparison.Ordinal));
            if (entry is null)
                return null;
            template = entry.Template.Text;
        }
        var statements = new List<Node>();
        var variables = new List<Variable>();
        var arguments = new List<(string, Node)>(message.Arguments.Count);
        foreach (var argument in message.Arguments) {
            var lowered = lower(argument.Value);
            statements.AddRange(lowered.Statements);
            variables.AddRange(lowered.Variables);
            arguments.Add((argument.Name, lowered.Value));
        }
        return new FailureLowering.AuthoredMessage(template, key, arguments, statements, variables);
    }

    /// <summary>The failure node with an authored message's value statements in front of it.</summary>
    internal static Node WithAuthoredStatements(Node failure, FailureLowering.AuthoredMessage? authored) =>
        authored is { Statements.Count: > 0 } or { Variables.Count: > 0 }
            ? new Block([.. authored.Statements, failure], authored.Variables)
            : failure;

    /// <summary>Lowers a captured placeholder in an action guard's scope (parameters, entity state, actor).</summary>
    private static Func<DomainExpression, LoweredExpression> ActionMessageArgumentLowering(
        Action action, Entity entity, Domain domain, INodeMetadataProvider analysis, LocalNames names,
        Node actionResultType, string guardText, Node subject) =>
        expression => new DomainExpressionLoweringPass(
                InlineGuardContext(action, entity, domain, analysis, names, actionResultType, guardText,
                    quantifierHelpers: null, aggregateFacts: null))
            .LowerExpression(expression, subject);

    /// <summary>Lowers a captured placeholder in an entity policy's scope on <paramref name="subject"/> (Create).</summary>
    private static Func<DomainExpression, LoweredExpression> EntityMessageArgumentLowering(
        Entity entity, Domain domain, INodeMetadataProvider analysis, Node subject) =>
        expression => new DomainExpressionLoweringPass(new LoweringContext(
                new ThisReference(),
                analysis,
                domain,
                EnumPropertyNames: GetEnumPropertyNames(entity, domain, analysis),
                NavigationNameResolver: EffectLoweringPass.BuildNavigationNameResolver(entity, domain, analysis),
                IsCollectionNavigation: EffectLoweringPass.BuildIsCollectionNavigation(entity, domain, analysis),
                PropertyTypeResolver: EffectLoweringPass.BuildPropertyTypeResolver(entity, domain, analysis),
                SourceEntityName: entity.Name))
            .LowerExpression(expression, subject);
}
