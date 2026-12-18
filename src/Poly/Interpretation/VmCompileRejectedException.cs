using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;

namespace Poly.Interpretation;

/// <summary>
/// The VM's compile refusal: the analysis or the emitter rejected the program. The type is the fact a caller
/// branches on; the message is <c>VM compile rejected: </c> and the reason, formatted here and nowhere else.
/// </summary>
public class VmCompileRejectedException : InvalidOperationException {
    private const string Prefix = "VM compile rejected: ";

    /// <summary>A refusal with its reason, the node it names when one is known, and the analysis code it carries.</summary>
    public VmCompileRejectedException(string reason, Exception? innerException = null, Node? at = null, string? code = null)
        : base(Prefix + reason, innerException) {
        ArgumentNullException.ThrowIfNull(reason);
        Reason = reason;
        At = at;
        Code = code;
    }

    /// <summary>A refusal that restates an analysis error diagnostic.</summary>
    public VmCompileRejectedException(Diagnostic diagnostic)
        : this(diagnostic.Message, at: diagnostic.Node, code: diagnostic.Code) { }

    /// <summary>Why the program was refused, without the prefix.</summary>
    public string Reason { get; }

    /// <summary>The node the refusal names, when the thrower had one.</summary>
    public Node? At { get; }

    /// <summary>The analysis diagnostic code, when the refusal restates an analysis error.</summary>
    public string? Code { get; }

    /// <summary>The reason an exception states: a VM refusal's own reason, so a refusal that wraps another names the
    /// prefix once; any other exception's message.</summary>
    public static string ReasonOf(Exception exception) =>
        exception is VmCompileRejectedException rejected ? rejected.Reason : exception.Message;
}
