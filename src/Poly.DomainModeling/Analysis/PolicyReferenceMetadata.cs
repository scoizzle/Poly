using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Marks a <see cref="PropertyAccess"/> that names a policy rather than a property or parameter
/// (<c>if (Ready)</c>, <c>require parent Open</c>). The analyzer resolves the name in the entity
/// scope it was walked in, so lowering reads the resolved policy instead of re-deciding precedence:
/// a policy name wins over a same-named action parameter (the rule a named <c>require</c> already
/// follows); an entity property of the same name is the structural name collision.
/// </summary>
internal sealed record PolicyReferenceMetadata(Policy Policy, Entity Owner) : IAnalysisMetadata;
