namespace Poly.Interpretation.Vm.Abi;

/// <summary>
/// The lambda bridge's own compile refusal. A type, so the quote entry tells it from a raw refusal it must restate
/// without reading the message; it stays an <see cref="InvalidOperationException"/> with the same text for every caller.
/// </summary>
internal sealed class LambdaBridgeRefusalException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);