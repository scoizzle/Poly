using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// The only AST-facing constructor of a typed failure. Lowering never builds a
/// <c>DomainResult.Failure("…")</c> string by hand: it asks this seam for the
/// <c>Poly.Runtime.DomainFailure.&lt;Kind&gt;(message[, path[, guard]])</c> call, so the kind,
/// the element path and the guard travel with the message.
/// The receiver is a fully qualified name (the support type is printed into the generated
/// app's own <c>Poly.Runtime</c> namespace), so it needs no using, but the leading <c>Poly</c>
/// is a simple name in expression position, so a member named <c>Poly</c> would shadow it:
/// <c>ReservedNames</c> reserves <c>Poly</c> as a generated-reference member name. Trailing
/// null arguments are omitted: the VM and printed C# both fill the optional parameters.
/// </summary>
internal static class FailureLowering {
    /// <summary>One failure before it is placed in a body. <see cref="Kind"/> is the closed failure-kind vocabulary;
    /// <see cref="Code"/> is the model-derived stable code (<see cref="FailureCodes"/>).</summary>
    internal readonly record struct Spec(
        FailureKind Kind, Node Message, string? ElementPath = null, string? Guard = null, string? Code = null,
        AuthoredMessage? Authored = null);

    /// <summary>
    /// An authored failure message (#1982): the default template (the inline template, or the catalog's
    /// locale entry), the catalog key a host localizes by (null for an inline template) and the captured
    /// placeholder values, already lowered in the guard's scope. <see cref="Statements"/> and
    /// <see cref="Variables"/> compute those values and belong just before the failure.
    /// </summary>
    internal sealed record AuthoredMessage(
        string Template,
        string? Key,
        IReadOnlyList<(string Name, Node Value)> Arguments,
        IReadOnlyList<Node> Statements,
        IReadOnlyList<Variable> Variables);

    /// <summary><c>Poly.Runtime.DomainFailure.&lt;Kind&gt;(message[, path[, guard[, code]]])</c>, then
    /// <c>.Templated(template, key, [arguments])</c> for an authored message.</summary>
    internal static Node Call(Spec spec) {
        var factory = new Member(new TypeReference("Poly.Runtime.DomainFailure"), spec.Kind.ToString());
        Node call = spec.Code is not null
            ? new Invoke(factory, spec.Message, new Constant(spec.ElementPath), new Constant(spec.Guard), new Constant(spec.Code))
            : spec.Guard is not null
                ? new Invoke(factory, spec.Message, new Constant(spec.ElementPath), new Constant(spec.Guard))
                : spec.ElementPath is not null
                    ? new Invoke(factory, spec.Message, new Constant(spec.ElementPath))
                    : new Invoke(factory, spec.Message);
        if (spec.Authored is not { } authored)
            return call;
        var argumentType = new TypeReference("Poly.Runtime.FailureMessageArgument");
        Node arguments = authored.Arguments.Count == 0
            ? new Constant(null)
            : new TypeCast(
                new CollectionExpression([.. authored.Arguments.Select(argument => new CollectionElement(
                    new New(argumentType,
                        new Constant(argument.Name),
                        new TypeCast(argument.Value, new OptionalTypeReference(TypeReference.To(typeof(object)))))))]),
                new CollectionTypeReference(argumentType, CollectionKind.Array));
        return new Invoke(new Member(call, "Templated"),
            new Constant(authored.Template), new Constant(authored.Key), arguments);
    }

    /// <summary><c>return resultType.Failure(&lt;call&gt;)</c>; in a validation method returning
    /// <c>DomainFailure?</c> the typed failure is returned directly.</summary>
    internal static Return Return(Node resultType, Spec spec) =>
        resultType is NamedTypeReference { TypeName: "DomainFailure" }
            ? new Return(Call(spec))
            : new Return(new Invoke(new Member(resultType, "Failure"), Call(spec)));

    /// <summary>
    /// <c>return resultType.Failure(child.Error!)</c>, or <c>child.Error!.At(prefix)</c> when
    /// <paramref name="callerPath"/> is given: kind, message and guard survive the rewrap.
    /// </summary>
    internal static Return Propagate(Node resultType, Node resultVar, string? callerPath = null) {
        Node error = new NullForgiving(new Member(resultVar, "Error"));
        if (callerPath is not null)
            error = new Invoke(new Member(error, "At"), new Constant(callerPath));
        return resultType is NamedTypeReference { TypeName: "DomainFailure" }
            ? new Return(error)
            : new Return(new Invoke(new Member(resultType, "Failure"), error));
    }

    /// <summary>
    /// <c>return resultType.Failure(child.Error!.WithPath(path))</c>: preserve kind, message and guard,
    /// and replace the element path with the caller action's location (a policy evaluated in its own
    /// scope reports the guarded action, not a doubled entity/policy path).
    /// </summary>
    internal static Return PropagateWithPath(Node resultType, Node resultVar, string elementPath) {
        var error = new Invoke(
            new Member(new NullForgiving(new Member(resultVar, "Error")), "WithPath"),
            new Constant(elementPath));
        return resultType is NamedTypeReference { TypeName: "DomainFailure" }
            ? new Return(error)
            : new Return(new Invoke(new Member(resultType, "Failure"), error));
    }
}