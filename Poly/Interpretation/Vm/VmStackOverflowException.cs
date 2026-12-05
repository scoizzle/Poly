namespace Poly.Interpretation.Vm;

/// <summary>
/// The VM's frame depth guard: a call or iterator body needs more value-stack slots than the
/// host gave the run (#1115). The message is the run's own; a host matches this type, never the
/// text, so a depth stop is never confused with a recursive cycle or another VM failure.
/// </summary>
internal sealed class VmStackOverflowException(string message) : InvalidOperationException(message);