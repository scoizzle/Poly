using Poly.AbstractSyntax.Analysis;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Published by a persistence surface pass when entity types should also emit a private
/// parameterless constructor for host materialization. Lowering reads this neutral fact
/// instead of naming a storage metadata type.
/// </summary>
public sealed record ParameterlessConstructorMetadata : IAnalysisMetadata;
