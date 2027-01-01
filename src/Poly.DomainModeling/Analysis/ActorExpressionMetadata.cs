using Poly.AbstractSyntax.Analysis;

namespace Poly.DomainModeling.Analysis;

/// <summary>The kind of member read rooted at the reserved <c>actor</c> expression root (#1504 D4).</summary>
internal enum ActorMemberKind {
    /// <summary><c>actor.Id</c>: the principal subject id, independent of any actor property named Id.</summary>
    PrincipalId,

    /// <summary>A <c>claim</c> property: read from the principal claims first, then the stored actor row.</summary>
    Claim,

    /// <summary>A non-claim property of the actor entity: read from the resolved actor row.</summary>
    ActorProperty,

    /// <summary>A navigation of the actor entity: read from the resolved actor row.</summary>
    ActorNavigation,

    /// <summary>A property reached through an actor navigation.</summary>
    RelatedProperty,

    /// <summary>A navigation reached through an actor navigation.</summary>
    RelatedNavigation,
}

/// <summary>The actor entity type inferred for a bare <see cref="Ontology.ActorReference"/> (#1504 D3).</summary>
internal sealed record ActorReferenceMetadata(string ActorEntityName) : IAnalysisMetadata;

/// <summary>The resolved member of an <c>actor.&lt;Member&gt;</c> chain (#1504 D4).</summary>
internal sealed record ActorMemberMetadata(
    string? ActorEntityName,
    string? TargetEntityName,
    ActorMemberKind Kind,
    string MemberName,
    bool RequiresResolvedActor,
    bool TargetCanBeNull = false) : IAnalysisMetadata;

/// <summary>The actor key properties an identity comparison compares instead of object references (#1504 D4).</summary>
internal sealed record ActorIdentityComparisonMetadata(
    string? LeftKeyProperty,
    string? RightKeyProperty) : IAnalysisMetadata;

/// <summary>
/// A property read inside an actor entity's own policy body (#1504 slice 5): the principal key or a
/// claim property reads from the host principal first (and falls back to the stored row when the
/// actor is stored), mirroring <c>actor.&lt;Member&gt;</c>.
/// </summary>
internal sealed record ActorSelfPropertyMetadata(
    string ActorEntityName,
    string PropertyName,
    bool IsKey,
    bool IsClaim,
    bool PrincipalOnly) : IAnalysisMetadata;
