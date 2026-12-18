using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Runtime;

namespace Poly.DomainModeling.Lowering;

/// <summary>The failure-node construction storage's constraint compiler calls: the same failure seam as lowering.</summary>
public static class FailureCalls {
    /// <summary><c>Poly.Runtime.DomainFailure.&lt;Kind&gt;(message[, path[, guard]])</c>.</summary>
    public static Node Call(DomainFailureKind kind, Node message, string? elementPath = null, string? guard = null) =>
        FailureLowering.Call(new FailureLowering.Spec(kind, message, elementPath, guard));

    /// <summary><c>return resultType.Failure(&lt;call&gt;)</c>.</summary>
    public static Return Return(Node resultType, DomainFailureKind kind, Node message, string? elementPath = null, string? guard = null) =>
        FailureLowering.Return(resultType, new FailureLowering.Spec(kind, message, elementPath, guard));
}
