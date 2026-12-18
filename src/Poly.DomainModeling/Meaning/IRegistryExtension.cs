namespace Poly.DomainModeling.Meaning;

/// <summary>
/// Front-end state attached to a session registry (for example the DSL front end's grammar
/// contributors, folds and print mappings). The registry clones the state with itself, so a
/// session copy never shares mutable front-end tables with its builder.
/// </summary>
public interface IRegistryExtension {
    /// <summary>A deep-enough copy for a cloned registry; later registrations on either side stay separate.</summary>
    IRegistryExtension Clone();
}
