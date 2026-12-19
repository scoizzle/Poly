namespace Poly.Interpretation;

/// <summary>
/// Thrown when a VM record instance reaches a CLR boundary that has no VL record value
/// semantics (an object parameter, unconstrained type parameter, or interface no record
/// implements). The message names the record type.
/// </summary>
public sealed class RecordClrBoundaryException : InvalidOperationException {
    public RecordClrBoundaryException(string recordType, string boundary)
        : base($"record '{recordType}' has no CLR-side value semantics at boundary '{boundary}'.") {
        RecordType = recordType;
        Boundary = boundary;
    }

    public string RecordType { get; }
    public string Boundary { get; }
}
