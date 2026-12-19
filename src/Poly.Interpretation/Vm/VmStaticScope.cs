using Poly.Interpretation.Vm.Abi;

namespace Poly.Interpretation.Vm;

/// <summary>
/// A static-state scope shared by every <see cref="VmProgram"/> a host compiles from one
/// simulation's declared type set. Static fields live here, not in the process, so two
/// independent simulations stay isolated while bodies compiled separately for one module
/// (an action, its create factory, a policy) see the same static state. Pass one scope to
/// each <see cref="Interpreter"/> compile for the module; without one, compiles over the
/// same <see cref="Poly.AbstractSyntax.Analysis.AnalysisResult"/> share a scope and
/// independent analyses stay isolated.
/// </summary>
public sealed class VmStaticScope {
    internal StaticState State { get; } = new();
}
