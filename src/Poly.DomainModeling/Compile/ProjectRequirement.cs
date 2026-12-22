namespace Poly.DomainModeling.Compile;

/// <summary>
/// A package the project that compiles a library's files needs, registered as a session extension by the
/// library that emits them. The id and version are opaque here: core names no package.
/// </summary>
/// <param name="HostOnly">True when only a program needs it, so a build that emits no host leaves it out.</param>
public sealed record PackageRequirement(string Id, string Version, bool HostOnly = false);

/// <summary>
/// Registered as a session extension by a library that emits a program: the project that compiles it is an
/// executable built with <paramref name="Sdk"/>. Without one the project is a class library.
/// </summary>
public sealed record HostProjectRequirement(string Sdk);
