using Poly.Extensions.Storage;
using System.Globalization;

using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;

namespace Poly.Tests.TestHelpers;

/// <summary>
/// Binds a domain to a storage-enabled session and returns the module executor.
/// Not an instance runtime: callers use <see cref="ModuleInstanceExecutor"/> directly.
/// </summary>
static class ModuleExec {
    public static ModuleInstanceExecutor For(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        // A domain that already has a module keeps it. Lowering again under a second session
        // would evict the compilation the caller is about to run — `Bind` refuses it now.
        if (RuntimeAnalysisCache.TryGetModule(domain, out _))
            return new ModuleInstanceExecutor(domain);
        // A domain already compiled against a library session (a probe compiler, a
        // vendor pack) keeps that compilation too.
        var bound = RuntimeAnalysisCache.Session(domain);
        if (bound.ConstraintCompilers.Any(c => c is not BuiltinConstraintCompiler)) {
            var boundAnalysis = bound.Analyze(domain);
            if (boundAnalysis.HasErrors)
                throw new InvalidOperationException(string.Join("; ", boundAnalysis.Diagnostics
                    .Where(d => d.Severity == DiagnosticSeverity.Error)
                    .Select(d => d.Message)));
            _ = RuntimeAnalysisCache.GetOrLower(domain, bound, boundAnalysis.RequireClean());
            return new ModuleInstanceExecutor(domain);
        }
        var builder = SessionBuilder.CreateEmpty().WithHostTargetTypeSystem(CSharpTypeSystem.Shared);
        builder.LoadCore();
        var ids = domain.Extensions.Count > 0
            ? domain.Extensions
            : ProductCatalog.AuthoringSeed;
        foreach (var id in ids) {
            if (string.Equals(id, "persistence", StringComparison.Ordinal))
                continue;
            builder.Load(TestCatalogs.Core.Resolve(id));
        }
        builder.Load(new PersistenceEmitLibrary());
        var session = builder.Build();
        var analysis = session.Analyze(domain);
        if (analysis.HasErrors)
            throw new InvalidOperationException(string.Join("; ", analysis.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .Select(d => d.Message)));
        _ = RuntimeAnalysisCache.GetOrLower(domain, session, analysis.RequireClean());
        return new ModuleInstanceExecutor(domain);
    }
}

/// <summary>Reads a module bag the way a test used to read an instance. Not a runtime type.</summary>
static class ModuleReads {
    public static string? Stage(ModuleInstance instance) =>
        instance.Bag.TryGetValue("CurrentStage", out var stage) && stage is not null
            ? Convert.ToString(stage, CultureInfo.InvariantCulture)
            : null;

    public static IReadOnlyList<ModuleInstance> Related(
        ModuleInstanceExecutor executor, string relationship, ModuleInstance instance) =>
        [.. executor.LinkedTargets(relationship, instance), .. executor.LinkedSources(relationship, instance)];
}

/// <summary>
/// The printed side's <c>Poly.Runtime.IStoragePort</c> double: the single-source VM
/// <c>InMemoryStoragePort</c> behind the executor's journaled port, so the printed <c>Create</c>
/// and the simulator cannot drift on the key encoding.
/// </summary>
sealed class RecordingStoragePort : Poly.DomainModeling.Runtime.IPort {
    readonly Poly.DomainModeling.Runtime.ModuleStoragePort _inner = new(CSharpTypeSystem.Shared);

    public bool Exists(string entity, string property, string value) =>
        _inner.Exists(entity, property, value);

    public bool HoldsKey(string entity, string property, string value) =>
        _inner.HoldsKey(entity, property, value);

    public bool TryReserve(string entity, string property, string value) =>
        _inner.TryReserve(entity, property, value);

    public void Release(string entity, string property, string value) =>
        _inner.Release(entity, property, value);

    public void Record(string entity, string property, string value) =>
        _inner.Record(entity, property, value);

    public bool TrackKey(string entity, string property, string value) =>
        _inner.TrackKey(entity, property, value);

    public void UntrackKey(string entity, string property, string value) =>
        _inner.UntrackKey(entity, property, value);
}