using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Lowering;

/// <summary>The failure-node construction storage's constraint compiler calls: the same failure seam as lowering.</summary>
public static class FailureCalls {
    /// <summary><c>Poly.Runtime.DomainFailure.&lt;Kind&gt;(message[, path[, guard[, code]]])</c>.</summary>
    public static Node Call(FailureKind kind, Node message, string? elementPath = null, string? guard = null, string? code = null) =>
        FailureLowering.Call(new FailureLowering.Spec(kind, message, elementPath, guard, code));

    /// <summary><c>return resultType.Failure(&lt;call&gt;)</c>.</summary>
    public static Return Return(Node resultType, FailureKind kind, Node message, string? elementPath = null, string? guard = null, string? code = null) =>
        FailureLowering.Return(resultType, new FailureLowering.Spec(kind, message, elementPath, guard, code));
}
