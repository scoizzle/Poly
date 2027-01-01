using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// One authored failure message (#1982) as the lowered module raises it: the failure code, the catalog key a
/// client localizes by (null for an inline template), the default template and its placeholder paths.
/// </summary>
public sealed record AuthoredFailureMessage(string Code, string? Key, string Template, IReadOnlyList<string> Placeholders);

/// <summary>
/// Reads the authored failure messages from a lowered module: every <c>DomainFailure.&lt;Kind&gt;(…).Templated(…)</c>
/// the module raises. Producers (the HTTP contract, the typed client) read the module rather than re-deriving
/// failure codes from the model, so what they publish is what the shipped binary raises.
/// </summary>
public static class FailureMessageFacts {
    /// <summary>The module's authored messages, one per code, ordered by code.</summary>
    /// <exception cref="InvalidOperationException">One code is raised with two different templates or keys.</exception>
    public static IReadOnlyList<AuthoredFailureMessage> FromModule(IEnumerable<TypeDefinitionNode> module) {
        ArgumentNullException.ThrowIfNull(module);
        var byCode = new SortedDictionary<string, AuthoredFailureMessage>(StringComparer.Ordinal);
        var pending = new Stack<Node>();
        foreach (var type in module)
            Push(pending, type);
        while (pending.Count > 0) {
            var node = pending.Pop();
            if (TryRead(node) is { } message) {
                if (byCode.TryGetValue(message.Code, out var existing)) {
                    if (!string.Equals(existing.Template, message.Template, StringComparison.Ordinal)
                        || !string.Equals(existing.Key, message.Key, StringComparison.Ordinal))
                        throw new InvalidOperationException(
                            $"Failure code '{message.Code}' is raised with two different authored messages.");
                }
                else {
                    byCode[message.Code] = message;
                }
            }
            foreach (var child in node.Children)
                pending.Push(child);
        }
        return [.. byCode.Values];
    }

    private static void Push(Stack<Node> pending, TypeDefinitionNode type) {
        pending.Push(type);
        foreach (var member in (IEnumerable<Node>?)type.Methods ?? [])
            pending.Push(member);
        foreach (var member in (IEnumerable<Node>?)type.Constructors ?? [])
            pending.Push(member);
        foreach (var member in (IEnumerable<Node>?)type.Properties ?? [])
            pending.Push(member);
    }

    // DomainFailure.<Kind>(message[, path[, guard[, code]]]).Templated("template", key, arguments)
    private static AuthoredFailureMessage? TryRead(Node node) {
        if (node is not Invoke { Delegate: Member { MemberName: "Templated", Value: Invoke factory } } templated
            || templated.Arguments is not [Constant { Value: string template }, Constant key, ..]
            || factory.Delegate is not Member { Value: TypeReference { TypeName: "Poly.Runtime.DomainFailure" }, MemberName: var kind })
            return null;
        var code = factory.Arguments is [_, _, _, Constant { Value: string explicitCode }, ..] ? explicitCode : kind;
        return new AuthoredFailureMessage(code, key.Value as string, template, [.. MessageTemplate.Parse(template).PlaceholderPaths]);
    }
}
