using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.Extensions.Dsl;

// DomainDslPrinter partial: action declaration printing (G-00b mechanical split).
public sealed partial class DomainDslPrinter {
    private void PrintAction(Action action, string indent, string? stageName) {
        _sb.Append(indent);
        if (action.Visibility == Visibility.Public) {
            _sb.Append("public action ");
            _sb.Append(action.Name);
        }
        else {
            _sb.Append(action.Name);
            // Keep Name: kind consistency with properties/stages/policies.
            // Params decorate the action after the kind: Name: action (p: Type, ...)
            _sb.Append(": action");
        }
        if (action.Parameters.Count > 0) {
            _sb.Append(" (");
            var firstParam = true;
            foreach (var param in action.Parameters) {
                if (!firstParam) _sb.Append(", ");
                firstParam = false;
                _sb.Append(param.Name);
                _sb.Append(": ");
                _sb.Append(PrintTypeName(param.Type));
                if (param.Type.NamedType is not null || param.Type.IsPropertyReference)
                    AppendPrintedConstraints(param.DeclaredConstraints ?? param.Constraints);
            }
            _sb.Append(')');
        }

        // Print return type when non-void: -> RetType
        if (action.Result is { Members.Count: > 0 }) {
            _sb.Append(" -> ");
            _sb.Append(PrintTypeName(action.Result.Members[0].Type));
        }

        // Print require gates in source order when the action mixes named and inline guards, so the printed
        // document keeps the failure order; named-only actions keep their combined spelling.
        if (action.Policies.Any(p => p.IsInlineGuard)) {
            foreach (var policy in action.Policies) {
                string? text;
                if (policy.IsInlineGuard)
                    text = policy.HasAuthoredName
                        ? "require " + policy.Name + ": " + PrintGuardExpression(policy.Expression)
                        : "require " + PrintGuardExpression(policy.Expression);
                else if (policy.Name.StartsWith("when_", StringComparison.Ordinal)
                      || PolicyNegation.IsMarker(policy.Name))
                    continue;
                else if (PolicyNegation.TryGetNegated(policy.Name, out var realName))
                    text = "require not " + realName;
                else
                    text = "require " + policy.Name;
                _sb.AppendLine();
                _sb.Append(indent);
                _sb.Append("  ");
                _sb.Append(text);
            }
        }
        else {
            var positiveRequires = action.Policies
                .Where(p => !p.Name.StartsWith("when_", StringComparison.Ordinal)
                         && !PolicyNegation.IsMarker(p.Name))
                .Select(p => p.Name)
                .ToList();

            var negatedRequires = new List<string>();
            foreach (var policy in action.Policies)
                if (PolicyNegation.TryGetNegated(policy.Name, out var negated))
                    negatedRequires.Add(negated);

            if (positiveRequires.Count > 0) {
                _sb.AppendLine();
                _sb.Append(indent);
                _sb.Append("  require ");
                _sb.Append(string.Join(", ", positiveRequires));
            }
            foreach (var name in negatedRequires) {
                _sb.AppendLine();
                _sb.Append(indent);
                _sb.Append("  require not ");
                _sb.Append(name);
            }
        }

        _sb.AppendLine(" {");

        if (action.Route is { } route) {
            _sb.Append(indent);
            _sb.Append("  route ");
            _sb.Append(route.Method);
            _sb.Append(" \"");
            _sb.Append(EscapeStringLiteral(route.Path));
            _sb.AppendLine("\"");
            if (route.Failures is not null) {
                foreach (var failure in route.Failures)
                    PrintFailureContractEntry(failure, indent + "  ");
            }
        }

        // Effects
        foreach (var effect in action.Effects) {
            _sb.Append(indent);
            _sb.Append("  ");
            PrintEffect(effect, indent);
        }

        _sb.Append(indent);
        _sb.AppendLine("}");
    }

    /// <summary>
    /// Prints an inline guard so the parser reads it back as an expression, never as a named policy reference.
    /// A bare identifier (or its negation) would otherwise lex as a policy name list item.
    /// </summary>
    private string PrintGuardExpression(DomainExpression expression) => expression switch {
        PropertyAccess property => $"({property.Name})",
        Poly.DomainModeling.Ontology.Not { Operand: PropertyAccess property } => $"not ({property.Name})",
        Poly.DomainModeling.Ontology.NotExists => $"({PrintExpression(expression)})",
        _ => PrintExpression(expression),
    };
}