using Poly.AbstractSyntax;

namespace Poly.DomainModeling.Compile;

/// <summary>
/// A typed refusal from an artifact contributor: a clearly domain-shape problem during
/// emission, carrying the message, the domain element path it is about, and the source
/// location when one is available. Registered as an <c>artifact-refusal</c> artifact in the
/// catalog so produce-stage callers report it as a positioned <c>DSL0004</c> instead of a
/// domain-root guess.
/// </summary>
public sealed record ArtifactRefusal(
    string Message,
    string ElementPath,
    SourceLocation? Location = null) {
    /// <summary>The catalog artifact type a refused contribution registers.</summary>
    public const string ArtifactType = "artifact-refusal";
}

/// <summary>
/// What an <see cref="IArtifactContributor"/> returns for one compilation: either the
/// artifacts it contributes, or the typed refusal that stopped its emission. A refusal is an
/// expected shape outcome, not an exception.
/// </summary>
public sealed record ArtifactContribution {
    private ArtifactContribution(IReadOnlyList<Artifact> artifacts, ArtifactRefusal? refusal) {
        Artifacts = artifacts;
        Refusal = refusal;
    }

    /// <summary>The artifacts the contributor produced; empty for a refusal.</summary>
    public IReadOnlyList<Artifact> Artifacts { get; }

    /// <summary>The refusal, or null when the contribution succeeded.</summary>
    public ArtifactRefusal? Refusal { get; }

    /// <summary>True when the contributor refused to emit.</summary>
    public bool IsRefusal => Refusal is not null;

    /// <summary>A successful contribution copying <paramref name="artifacts"/>; rejects null entries.</summary>
    public static ArtifactContribution From(IReadOnlyList<Artifact> artifacts) {
        ArgumentNullException.ThrowIfNull(artifacts);
        var copy = artifacts.ToArray();
        if (copy.Any(artifact => artifact is null))
            throw new ArgumentException("Artifacts must not contain null.", nameof(artifacts));
        return new ArtifactContribution(copy, null);
    }

    /// <summary>A successful contribution from the given artifacts.</summary>
    public static ArtifactContribution From(params Artifact[] artifacts) =>
        From((IReadOnlyList<Artifact>)(artifacts ?? throw new ArgumentNullException(nameof(artifacts))));

    /// <summary>A typed refusal with no artifacts.</summary>
    public static ArtifactContribution Refused(ArtifactRefusal refusal) {
        ArgumentNullException.ThrowIfNull(refusal);
        return new ArtifactContribution([], refusal);
    }

    /// <summary>A typed refusal carrying <paramref name="message"/>, <paramref name="elementPath"/> and optional <paramref name="location"/>.</summary>
    public static ArtifactContribution Refused(
        string message, string elementPath, SourceLocation? location = null) =>
        Refused(new ArtifactRefusal(message, elementPath, location));
}
