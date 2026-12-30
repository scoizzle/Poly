using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Compile;
using Poly.Extensions.Storage;

namespace Poly.Compilation;

/// <summary>
/// Controls which extension ids a host compilation loads when source lists no <c>uses</c>.
/// CompileMode never invents a process door; HTTP host files require <c>uses http</c>
/// (or an honest seed of that catalog id) and the HTTP analysis bag.
/// </summary>
public enum CompileMode {
    /// <summary>Entity type definitions only (language seed).</summary>
    Entities,
    /// <summary>Language seed plus persistence (vendor from <see cref="DbmsPack"/>).</summary>
    Db,
    /// <summary>Same persistence seed as <see cref="Db"/>. Does not seed <c>http</c>.</summary>
    All,
}

/// <summary>
/// DBMS pack selection for storage defaults (type maps + conventions).
/// Annotation keywords (<c>column</c>/<c>table</c>) come from the core Sql pack
/// in all cases; this selects vendor default projections only.
/// </summary>
public enum DbmsPack {
    /// <summary>Core generic SQL defaults (varchar, boolean, timestamp, …).</summary>
    Generic,
    /// <summary>SQLite affinities / EF Core SQLite types (first shippable pack).</summary>
    Sqlite,
    /// <summary>SQL Server types (nvarchar, bit, datetime2, …).</summary>
    SqlServer,
}

/// <summary>
/// The one host-compilation factory in <see cref="Poly.Compilation"/>: CLI, LSP, MCP and the demo
/// all build through this type. It owns the seed alias (<c>authoring</c> = implicit set) and the
/// catalog-plus-options pairing; it composes no fixed catalog of its own. The catalog-factory
/// constructor also serves hosts that pick a <see cref="CompileMode"/> and a <see cref="DbmsPack"/>.
/// </summary>
public sealed class HostCompilation {
    private readonly Func<string?, LibraryCatalog> _catalogFactory;
    private readonly IReadOnlyList<string> _implicitIds;
    private readonly List<IDomainLibrary> _extraLibraries = [];
    private readonly List<string> _hostIds = [];
    private readonly List<IArtifactContributor> _extraArtifacts = [];

    /// <summary>
    /// Creates the host compiler recipe over <paramref name="catalogFactory"/>: the composition
    /// root's wired catalog for a host vendor (<c>sqlite</c>, <c>sqlserver</c>, or the generic
    /// storage id), and <paramref name="implicitIds"/> for a document that lists no <c>uses</c>.
    /// </summary>
    public HostCompilation(Func<string?, LibraryCatalog> catalogFactory, IReadOnlyList<string> implicitIds) {
        ArgumentNullException.ThrowIfNull(catalogFactory);
        ArgumentNullException.ThrowIfNull(implicitIds);
        _catalogFactory = catalogFactory;
        _implicitIds = [.. implicitIds];
    }

    /// <summary>
    /// Builds the one <see cref="PolyCompiler"/> for a fixed host catalog. CLI, LSP and MCP use this
    /// factory so the seed alias and options pair are decided in one place. A named seed other than
    /// the implicit-set alias <c>authoring</c> resolves through <see cref="LibraryCatalog.Seed"/>.
    /// </summary>
    public static PolyCompiler CreateCompiler(
        LibraryCatalog catalog,
        IReadOnlyList<string> implicitIds,
        string? seed = null,
        string? defaultDomainName = null,
        string? purpose = null) {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(implicitIds);
        return new PolyCompiler(catalog, new SessionOptions(catalog, SeedIds(catalog, implicitIds, seed))) {
            DefaultDomainName = defaultDomainName,
            Purpose = purpose,
        };
    }

    /// <summary>
    /// Builds the one <see cref="WorkspaceCompiler"/> recipe, mirroring
    /// <see cref="CreateCompiler"/>: the same catalog and seed resolution, over directory workspaces.
    /// </summary>
    public static WorkspaceCompiler CreateWorkspaceCompiler(
        LibraryCatalog catalog,
        IReadOnlyList<string> implicitIds,
        string? seed = null) {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(implicitIds);
        return new WorkspaceCompiler(catalog, new SessionOptions(catalog, SeedIds(catalog, implicitIds, seed)));
    }

    private static IReadOnlyList<string> SeedIds(
        LibraryCatalog catalog, IReadOnlyList<string> implicitIds, string? seed) =>
        seed is null || string.Equals(seed.Trim(), "authoring", StringComparison.OrdinalIgnoreCase)
            ? implicitIds
            : catalog.Seed(seed);

    /// <summary>
    /// Result of a compilation attempt. On success, <see cref="Catalog"/> is the catalog
    /// the files were written from, including contributed text files. Null when compile failed.
    /// </summary>
    public sealed record CompileResult(
        bool Success,
        IReadOnlyList<(string FileName, string Source)>? Files,
        IReadOnlyList<string>? Errors,
        ArtifactCatalog? Catalog = null
    );

    /// <summary>
    /// Loads an extra library for subsequent compiles. The library is on the
    /// same session as parse and analyze — not a side bag. Use this for libraries
    /// not already in the catalog; select a catalog-provided library by id with
    /// <see cref="AddHostId"/>. A library id that is already in the catalog, or
    /// supplied more than once by the caller, is refused at compile.
    /// </summary>
    public HostCompilation Load(IDomainLibrary library) {
        ArgumentNullException.ThrowIfNull(library);
        _extraLibraries.Add(library);
        return this;
    }

    /// <summary>
    /// Seeds a catalog-provided extension id as a host-loaded library for subsequent
    /// compiles, alongside any <see cref="Load"/> library ids. The id resolves against
    /// the catalog instead of loading a duplicate library. Repeated ids join
    /// <see cref="SessionOptions.HostIds"/> once, in first-seen order.
    /// </summary>
    public HostCompilation AddHostId(string id) {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        _hostIds.Add(id);
        return this;
    }

    /// <summary>
    /// Registers a one-off artifact contributor (not a <c>uses</c> id).
    /// </summary>
    public HostCompilation AddArtifactContributor(IArtifactContributor contributor) {
        ArgumentNullException.ThrowIfNull(contributor);
        _extraArtifacts.Add(contributor);
        return this;
    }

    /// <summary>
    /// Compiles .poly DSL text into C# source files (entities only — default mode).
    /// </summary>
    public CompileResult Compile(string polyText) =>
        Compile(polyText, CompileMode.Entities, DbmsPack.Generic);

    /// <summary>
    /// Compiles .poly DSL text into C# source files with the given mode
    /// and generic SQL storage defaults.
    /// </summary>
    public CompileResult Compile(string polyText, CompileMode mode) =>
        Compile(polyText, mode, DbmsPack.Generic);

    /// <summary>
    /// Compiles .poly. One session: seed (or source <c>uses</c>) plus
    /// <see cref="Load"/> libraries and <see cref="AddHostId"/> ids. <paramref name="dbms"/>
    /// seeds the vendor id and selects the Minimal API provider when the HTTP bag is present.
    /// </summary>
    public CompileResult Compile(string polyText, CompileMode mode, DbmsPack dbms) =>
        CompileCore(polyText, mode, dbms, _extraLibraries);

    /// <summary>
    /// Compiles .poly with extra libraries on the same session.
    /// <see cref="DbmsPack"/> is derived from known vendor ids for Program.cs.
    /// </summary>
    public CompileResult Compile(string polyText, CompileMode mode, params IDomainLibrary[] libraries) {
        ArgumentNullException.ThrowIfNull(libraries);
        IReadOnlyList<IDomainLibrary> extras = [.. _extraLibraries, .. libraries];
        return CompileCore(polyText, mode, ResolveDbms(extras), extras);
    }

    private CompileResult CompileCore(
        string polyText,
        CompileMode mode,
        DbmsPack dbms,
        IReadOnlyList<IDomainLibrary> extraLibraries) {
        if (string.IsNullOrWhiteSpace(polyText))
            return Fail("DSL text is empty.");

        // The compile is Poly.Compilation over the composition root's wired catalog. The DbmsPack
        // always wins for the Minimal API provider, so its vendor is the host vendor the catalog
        // is built with, and it is the storage vendor library selection puts in place of generic
        // persistence.
        var entities = mode is CompileMode.Entities;
        var vendor = VendorOf(dbms);
        var catalog = _catalogFactory(vendor);
        ArgumentNullException.ThrowIfNull(catalog);
        if (DuplicateLibraryError(catalog, extraLibraries) is { } duplicateError)
            return Fail(duplicateError);
        // Selection binds the host vendor here, not in the catalog: Entities mode applies none.
        catalog = catalog.WithSelectionRule(new StorageLibrarySelectionRule(entities ? null : vendor));
        foreach (var library in extraLibraries)
            catalog = catalog.With(library);

        var hostIds = _hostIds
            .Concat(extraLibraries.Select(library => library.Id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var options = new SessionOptions(
            catalog, entities ? catalog.Seed("authoring") : _implicitIds) {
            HostIds = hostIds,
        };
        var compiled = new PolyCompiler(catalog, options).Compile(polyText);
        if (!compiled.Succeeded)
            return Fail(compiled);

        try {
            var domain = compiled.Domain!;
            var files = compiled.Files.ToList();
            var artifacts = compiled.Catalog
                ?? throw new InvalidOperationException("A successful compile produced no artifact catalog.");
            // Emit already ran session.Artifacts. An extra that is that same instance
            // is skipped. Running it again would register the same artifact id.
            foreach (var contributor in _extraArtifacts) {
                if (compiled.Session!.Artifacts.Contains(contributor))
                    continue;
                var contribution = contributor.Contribute(domain, compiled.Analysis!, artifacts);
                if (contribution.Refusal is { } refusal)
                    return Fail(refusal.Message);
                foreach (var artifact in contribution.Artifacts)
                    artifacts.Register(FromContributor(contributor, artifact));
            }
            // Emit already returned its files. Appending the catalog copies would duplicate them.
            var seen = new HashSet<string>(files.Select(f => f.FileName), StringComparer.Ordinal);
            foreach (var artifact in artifacts.Artifacts) {
                if (artifact.Descriptor.Id.Type != ContributedFile.Type)
                    continue;
                var name = ContributedFile.FileName(artifact);
                if (!seen.Add(name))
                    continue;
                files.Add((name, ContributedFile.Text(artifact)));
            }
            return new CompileResult(Success: true, Files: files, Errors: null, Catalog: artifacts);
        }
        catch (Exception ex) {
            return Fail($"Code generation failed: {ex.Message}");
        }
    }

    private static string? DuplicateLibraryError(LibraryCatalog catalog, IReadOnlyList<IDomainLibrary> libraries) {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var library in libraries) {
            if (!seen.Add(library.Id))
                return $"Library '{library.Id}' was supplied more than once.";
            if (catalog.Contains(library.Id))
                return $"Library '{library.Id}' is already in the catalog. Select catalog libraries by id with {nameof(AddHostId)} instead of loading a library.";
        }
        return null;
    }

    private static readonly DbmsPack[] VendorPacks = [DbmsPack.Sqlite, DbmsPack.SqlServer];

    /// <summary>
    /// The library id a <see cref="DbmsPack"/> names: the vendor library, or generic persistence.
    /// The one pack-to-vendor mapping; selection does the rest.
    /// </summary>
    private static string VendorOf(DbmsPack dbms) => dbms switch {
        DbmsPack.Sqlite => "sqlite",
        DbmsPack.SqlServer => "sqlserver",
        _ => PersistenceEmitLibrary.LibraryId,
    };

    /// <summary>
    /// Derives the Minimal API provider selection from loaded library ids
    /// (last matching known id wins; unknown libraries fall back to generic).
    /// </summary>
    private static DbmsPack ResolveDbms(IReadOnlyCollection<IDomainLibrary> libraries) {
        var dbms = DbmsPack.Generic;
        foreach (var library in libraries) {
            foreach (var pack in VendorPacks) {
                if (string.Equals(library.Id, VendorOf(pack), StringComparison.Ordinal))
                    dbms = pack;
            }
        }
        return dbms;
    }

    /// <summary>Parses CLI/host DBMS pack names (fail-closed on unknown).</summary>
    public static DbmsPack ParseDbmsPack(string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return name.Trim().ToLowerInvariant() switch {
            "generic" or "sql" or "core" => DbmsPack.Generic,
            "sqlite" or "sqlite3" => DbmsPack.Sqlite,
            "sqlserver" or "mssql" or "sql-server" => DbmsPack.SqlServer,
            var other => throw new FormatException(
                $"Unknown DBMS pack '{other}'. Valid values: generic, sqlite, sqlserver"),
        };
    }

    private static CompileResult Fail(string message) =>
        new(Success: false, Files: null, Errors: [message]);

    private static CompileResult Fail(Poly.Compilation.CompileResult compiled) {
        var errors = compiled.Diagnostics
            .Where(d => d.IsError)
            .Select(d => d.Code == DiagnosticCodes.Parse ? $"Parse error: {d.Message}" : d.Message)
            .ToList();
        return new CompileResult(Success: false, Files: null, Errors: errors.Count > 0 ? errors : ["Analysis rejected the domain."]);
    }

    /// <summary>
    /// The catalog producer is the contributor that was registered, not a name it chose.
    /// A return that is not a contributed text file or a generator tree fails closed.
    /// </summary>
    private static Artifact FromContributor(IArtifactContributor contributor, Artifact artifact) {
        ArgumentNullException.ThrowIfNull(contributor);
        ArgumentNullException.ThrowIfNull(artifact);
        var type = artifact.Descriptor.Id.Type;
        var file = type == ContributedFile.Type && artifact.Payload is string;
        var tree = type == GeneratedTree.Type && artifact.Payload is CompilationUnitNode;
        if (!file && !tree)
            throw new InvalidOperationException(
                $"Contributor '{contributor.GetType().Name}' returned '{artifact.Descriptor.Id}', which is not a contributed text file or tree.");
        return new Artifact(
            new ArtifactDescriptor(artifact.Descriptor.Id, contributor.GetType().Name, artifact.Descriptor.References),
            artifact.Payload);
    }
}
