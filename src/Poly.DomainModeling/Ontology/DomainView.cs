namespace Poly.DomainModeling.Ontology;

/// <summary>One named input parameter of a <see cref="DomainView"/>, typed by an authored reference.</summary>
public sealed record ViewParameter(string Name, DomainTypeReference Type);

/// <summary>
/// One read source of a <see cref="DomainView"/>: an imported public keyed entity selected by
/// matching its single key field to a view parameter.
/// </summary>
public sealed record ViewSource(string Name, string Entity, string KeyField, string ParameterName);

/// <summary>One projected field of a <see cref="DomainView"/>: a direct member read from a declared source.</summary>
public sealed record ViewField(string Name, string SourceName, string FieldName);

/// <summary>
/// A named read-only view over imported public entities: its route, optional not-found contract,
/// sources, parameters and projected fields. Slice 2 supports GET routes, single-column key
/// sources and direct source member fields; analysis owns the resolution rules.
/// </summary>
public sealed record DomainView(
    string Name,
    IReadOnlyList<ViewParameter> Parameters,
    IReadOnlyList<ViewSource> Sources,
    IReadOnlyList<ViewField> Fields,
    string RoutePath,
    string? NotFoundNullAlias,
    Visibility Visibility = Visibility.Internal,
    bool NotFoundNull = false,
    IReadOnlyList<FailureContractEntry>? Failures = null);
