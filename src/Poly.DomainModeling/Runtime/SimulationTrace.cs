using System.Diagnostics;

namespace Poly.DomainModeling.Runtime;

/// <summary>The domain simulation's activity source. <see cref="ModuleInstanceExecutor"/>
/// starts one activity per invoke/create (and policy evaluation) on it, with
/// <c>entity</c>, <c>method</c> and <c>element.path</c> tags; the VM run and its
/// call/statement activities nest under it as children.</summary>
internal static class SimulationTrace {
    internal const string SourceName = "Poly.DomainModeling.Simulation";
    internal static readonly ActivitySource Source = new(SourceName);
}