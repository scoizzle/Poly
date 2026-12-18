using Poly.Introspection;

namespace Poly.DomainModeling.Analysis;

/// <summary>The generated surface a target-specific reserved name lands on.</summary>
public enum ReservedSurface {
    /// <summary>A name the generated language itself reserves (for example an enclosing type's own name).</summary>
    Language,

    /// <summary>A member the target emitter generates on the entity type.</summary>
    Member,

    /// <summary>A top-level type the target emitter generates next to the entity types.</summary>
    Type,

    /// <summary>A type the generated body calls by simple name from expression position.</summary>
    Reference,

    /// <summary>A namespace the generated target source imports.</summary>
    Namespace,
}

/// <summary>One target-specific name the generated surface reserves, and why.</summary>
public sealed record ReservedNameRule(string Name, ReservedSurface Surface, string Reason);

/// <summary>A type system's contribution of target-specific reserved generated names.</summary>
public interface IReservedNameProvider : ITypeSystemRule {
    IReadOnlyList<ReservedNameRule> Rows { get; }
}
