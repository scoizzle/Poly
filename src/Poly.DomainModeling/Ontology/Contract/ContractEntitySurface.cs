using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Ontology.Contract;

/// <summary>One parameter of a public producer entity action exported on the direct-call surface.</summary>
public sealed record ContractActionParameter(string Name, string TypeName);

/// <summary>
/// One public producer entity action exported on the direct-call surface. Parameters, result,
/// read-only classification, and precondition policies are the surface meaning.
/// </summary>
public sealed record ContractEntityAction(
    string Name,
    IReadOnlyList<ContractActionParameter> Parameters,
    string? ResultType,
    bool IsReadOnly,
    IReadOnlyList<Policy> Preconditions) {
    /// <summary>
    /// The producer entity stages this action can transition into. Exported so a cross-domain
    /// stage subscription can find the actions whose commit-time guarantees enter the watched stage.
    /// </summary>
    public IReadOnlyList<string> TransitionTargets { get; init; } = [];

    /// <summary>
    /// True when the action's guards, policies or effects read the host actor/principal, so a
    /// cross-domain direct call must thread the host principal to the producer (#1504 slice 6a).
    /// Neutral host fact: no target-specific name enters the contract surface or its fingerprint.
    /// </summary>
    public bool UsesActor { get; init; }
}

/// <summary>One effective scalar property exported as a readable field of a public producer entity.</summary>
public sealed record ContractEntityField(string Name, string TypeName) {
    /// <summary>True when the producer property is optional; a direct read may yield null.</summary>
    public bool IsOptional { get; init; }

    /// <summary>The exported field-level value facts (length, range, pattern, equals, nullability).</summary>
    public Poly.Interpretation.Contracts.ContractField? Field { get; init; }
}

/// <summary>
/// The direct-call surface of one public producer entity: public actions, readable fields, and
/// entity-level policy names. Not nodes, so not in <see cref="ImportedContract.Children"/>.
/// </summary>
public sealed record ContractEntitySurface(
    string Entity,
    IReadOnlyList<ContractEntityAction> Actions,
    IReadOnlyList<ContractEntityField> Fields,
    IReadOnlyList<string> Policies) {
    /// <summary>
    /// The public entity's stage names in declaration order. Exported so a cross-domain
    /// subscriber can resolve a stage-entry observable against the imported public surface.
    /// </summary>
    public IReadOnlyList<string> Stages { get; init; } = [];

    /// <summary>The public entity's designated initial stage name, when it has stages.</summary>
    public string? InitialStage { get; init; }

    /// <summary>
    /// Each public entity stage's policy/require expressions, keyed by stage name. Exported so a
    /// cross-domain stage subscription sees destination-stage commit-time guarantees.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<Policy>> StagePolicies { get; init; } =
        new Dictionary<string, IReadOnlyList<Policy>>(StringComparer.Ordinal);
}
