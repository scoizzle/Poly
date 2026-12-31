using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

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
        FailureKind Kind, Node Message, string? ElementPath = null, string? Guard = null, string? Code = null);

    /// <summary><c>Poly.Runtime.DomainFailure.&lt;Kind&gt;(message[, path[, guard[, code]]])</c>.</summary>
    internal static Node Call(Spec spec) {
        var factory = new Member(new TypeReference("Poly.Runtime.DomainFailure"), spec.Kind.ToString());
        if (spec.Code is not null)
            return new Invoke(factory, spec.Message, new Constant(spec.ElementPath),
                new Constant(spec.Guard), new Constant(spec.Code));
        if (spec.Guard is not null)
            return new Invoke(factory, spec.Message, new Constant(spec.ElementPath), new Constant(spec.Guard));
        if (spec.ElementPath is not null)
            return new Invoke(factory, spec.Message, new Constant(spec.ElementPath));
        return new Invoke(factory, spec.Message);
    }

    /// <summary><c>return resultType.Failure(&lt;call&gt;)</c>; in a validation method returning
    /// <c>DomainFailure?</c> the typed failure is returned directly.</summary>
    internal static Return Return(Node resultType, Spec spec) =>
        IsFailureResult(resultType)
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
        return IsFailureResult(resultType)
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
        return IsFailureResult(resultType)
            ? new Return(error)
            : new Return(new Invoke(new Member(resultType, "Failure"), error));
    }

    private static bool IsFailureResult(Node resultType) =>
        resultType is NamedTypeReference { TypeName: "DomainFailure" };
}