using Poly.AbstractSyntax;

namespace Poly.DomainModeling.Ontology;

/// <summary>
/// Base type for all objects that participate in the V3 domain model tree and can be analyzed.
/// </summary>
public abstract record DomainObject : ExtensionNode;