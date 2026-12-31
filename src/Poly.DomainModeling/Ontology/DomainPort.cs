namespace Poly.DomainModeling.Ontology;

/// <summary>One parameter of a <see cref="PortOperation"/>: a path binding or the JSON request body.</summary>
public sealed record PortParameter(string Name, DomainTypeReference Type);

/// <summary>
/// One in-process port operation: an explicit HTTP method/path, declared parameters and a local
/// value result type. The generated host routes the operation to a typed <c>I&lt;Port&gt;Port</c>
/// interface whose implementation is supplied through DI.
/// </summary>
public sealed record PortOperation(
    string Name,
    string Method,
    string Path,
    IReadOnlyList<PortParameter> Parameters,
    DomainTypeReference ResultType);

/// <summary>A named group of in-process port operations declared by a non-persistent composition domain.</summary>
public sealed record DomainPort(
    string Name,
    IReadOnlyList<PortOperation> Operations,
    Visibility Visibility = Visibility.Internal);
