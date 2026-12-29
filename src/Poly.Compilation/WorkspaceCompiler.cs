using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.ContractFill;
using Poly.DomainModeling.Ontology.Contract;
using Poly.Extensions.CSharp;
using Poly.Extensions.Dsl;

namespace Poly.Compilation;

/// <summary>One .poly source in a directory workspace: its path and its text.</summary>
public sealed record WorkspaceDocument(string File, string Text);

/// <summary>
/// The outcome of compiling a directory workspace. <see cref="Documents"/> has one result per
/// input document, in input order, including documents refused before compilation by the
/// workspace graph checks (duplicate domain names, cycles, colliding sibling ids, unknown uses).
/// </summary>
public sealed record WorkspaceCompileResult(IReadOnlyList<CompileResult> Documents) {
    public bool Succeeded => Documents.All(document => document.Succeeded);
    public IReadOnlyList<CompileDiagnostic> Diagnostics =>
        [.. Documents.SelectMany(document => document.Diagnostics)];
}

/// <summary>
/// Compiles a directory workspace: a set of <c>.poly</c> documents with unique domain names.
/// Each document's sibling domain id is the lower-case domain name; <c>uses &lt;id&gt;</c>
/// resolves a sibling before the library catalog. The workspace builds the sibling graph, refuses
/// duplicate names, cycles, colliding library ids and unknown ids, then compiles each domain once
/// in topological order. A compiled dependency's surface is produced by the existing
/// <see cref="InternalDomainProducer"/> and registered as an ordinary surface-only
/// <see cref="ContractContribution"/> in a workspace catalog overlay, so consumers seed it through
/// the same <c>ImportedContract</c> / pin / fingerprint analysis path a library uses.
/// </summary>
public sealed class WorkspaceCompiler {
    private readonly LibraryCatalog _catalog;
    private readonly SessionOptions _options;
    private readonly IFrontEnd _frontEnd;
    private readonly InternalDomainProducer _producer = new();
    private readonly object _gate = new();

    public WorkspaceCompiler(LibraryCatalog catalog, SessionOptions options, IFrontEnd? frontEnd = null) {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(options);
        if (!ReferenceEquals(catalog, options.Catalog))
            throw new ArgumentException(
                "The catalog must be the one the session options resolve against.", nameof(catalog));
        _frontEnd = frontEnd ?? DslFrontEnd.Instance;
        _options = options with {
            Authoring = true,
            WorkspaceDomainApi = true,
            TargetTypeSystem = options.TargetTypeSystem ?? CSharpTypeSystem.Shared,
        };
        _catalog = catalog;
    }

    /// <summary>Compiles every document and produces artifacts, like <see cref="PolyCompiler.Compile"/>.</summary>
    public WorkspaceCompileResult Compile(
        IReadOnlyList<WorkspaceDocument> documents, string? target = null, CancellationToken cancel = default) {
        ArgumentNullException.ThrowIfNull(documents);
        lock (_gate)
            return ExecutionStack.RunOnParseStack(() => Run(documents, produce: true, target, cancel));
    }

    /// <summary>Analyzes every document without lowering or producing, like <see cref="PolyCompiler.Analyze"/>.</summary>
    public WorkspaceCompileResult Analyze(
        IReadOnlyList<WorkspaceDocument> documents, string? target = null, CancellationToken cancel = default) {
        ArgumentNullException.ThrowIfNull(documents);
        lock (_gate)
            return ExecutionStack.RunOnParseStack(() => Run(documents, produce: false, target, cancel));
    }

    private WorkspaceCompileResult Run(
        IReadOnlyList<WorkspaceDocument> documents, bool produce, string? target, CancellationToken cancel) {
        if (_catalog.TargetError(target) is { } targetError)
            return TargetFailure(documents, targetError);

        var nodes = documents.Select((document, index) => new Node(index, document)).ToList();
        foreach (var node in nodes) {
            cancel.ThrowIfCancellationRequested();
            if (_frontEnd.ParseHeader(node.Source.Text) is FrontEndDocument header && header.Name.Length > 0) {
                node.Header = header;
                node.DomainId = header.Name.ToLowerInvariant();
            }
        }

        var docsById = nodes
            .Where(node => node.DomainId is not null)
            .GroupBy(node => node.DomainId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

        ValidateDuplicates(docsById);
        ValidateLibraryCollisions(nodes);
        ValidateUses(nodes, docsById);
        ValidateCycles(nodes, docsById);
        PropagateInvalidDependencies(nodes, docsById);
        var usedSiblingIds = nodes
            .Where(node => node.Header is not null && !node.Invalid)
            .SelectMany(node => node.SiblingUses)
            .ToHashSet(StringComparer.Ordinal);

        var results = new CompileResult?[documents.Count];
        foreach (var node in nodes) {
            cancel.ThrowIfCancellationRequested();
            if (node.Header is null) {
                // A header that did not parse belongs to no workspace graph; the compiler reports
                // its exact parse/empty-document diagnostic unchanged.
                var compiler = new PolyCompiler(_catalog, _options, _frontEnd);
                results[node.Index] = produce
                    ? compiler.Compile(node.Source.Text, node.Source.File, cancel, target)
                    : compiler.Analyze(node.Source.Text, node.Source.File, cancel, target);
            }
            else if (node.Invalid) {
                results[node.Index] = Failed(node, node.GraphDiagnostics);
            }
        }

        var workspaceCatalog = _catalog;
        var failedDomains = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in TopologicalOrder(nodes)) {
            cancel.ThrowIfCancellationRequested();
            var failed = node.SiblingUses.FirstOrDefault(failedDomains.Contains);
            if (failed is not null) {
                var diagnostic = UseDiagnostic(node, failed, DiagnosticCodes.Refused,
                    $"Domain '{node.Header!.Name}' uses sibling domain '{failed}', which failed to compile.");
                var failedResult = Failed(node, [diagnostic]);
                results[node.Index] = failedResult;
                failedDomains.Add(node.DomainId!);
                continue;
            }

            var options = _options with { Catalog = workspaceCatalog };
            var compiler = new PolyCompiler(workspaceCatalog, options, _frontEnd);
            var unit = produce
                ? compiler.Compile(node.Source.Text, node.Source.File, cancel, target)
                : compiler.Analyze(node.Source.Text, node.Source.File, cancel, target);
            if (!unit.Succeeded || unit.Domain is null) {
                results[node.Index] = unit;
                failedDomains.Add(node.DomainId!);
                continue;
            }

            if (!usedSiblingIds.Contains(node.DomainId!)) {
                results[node.Index] = unit;
                continue;
            }

            ImportedContract surface;
            try {
                surface = _producer.Produce(unit.Domain);
            }
            // BOUNDARY: the producer's documented refusal for an unsupported public shape is
            // InvalidOperationException; any other exception is a bug and must not become a DSL error.
            catch (InvalidOperationException ex) {
                var diagnostic = new DiagnosticBuilder(node.Source.File, node.Source.Text).Unplaced(
                    Severities.Error, DiagnosticCodes.Refused,
                    $"Domain '{unit.DomainName ?? node.DomainId}' cannot be exported as a sibling contract: {ex.Message}");
                results[node.Index] = FailedWith(unit, diagnostic);
                failedDomains.Add(node.DomainId!);
                continue;
            }

            if (SurfacePayloadProblem(surface) is { } payloadProblem) {
                var diagnostic = new DiagnosticBuilder(node.Source.File, node.Source.Text).Unplaced(
                    Severities.Error, DiagnosticCodes.Refused,
                    $"Domain '{unit.DomainName ?? node.DomainId}' cannot export public action " +
                    $"'{payloadProblem.Action}' as a sibling contract: payload type '{payloadProblem.Type}' " +
                    "is not a primitive or a value type/enum on its surface.");
                results[node.Index] = FailedWith(unit, diagnostic);
                failedDomains.Add(node.DomainId!);
                continue;
            }

            workspaceCatalog = workspaceCatalog.With(new SiblingDomainLibrary(node.DomainId!, surface));
            results[node.Index] = unit;
        }

        var completed = results.Select(result => result!).ToList();
        WorkspaceCSharpGenerator.ReprintAsyncContractEventProducers(completed);
        WorkspaceCSharpGenerator.ReprintCrossDomainProducerHandlers(completed);
        return new WorkspaceCompileResult(completed);
    }

    private WorkspaceCompileResult TargetFailure(IReadOnlyList<WorkspaceDocument> documents, string message) {
        var units = documents.Select(document => new CompileResult(
            document.File,
            null,
            [new DiagnosticBuilder(document.File, document.Text).Unplaced(
                Severities.Error, DiagnosticCodes.UnknownTarget, message)],
            [],
            null,
            null,
            null,
            null)).ToList();
        return new WorkspaceCompileResult(units);
    }

    private static void ValidateDuplicates(IReadOnlyDictionary<string, List<Node>> docsById) {
        foreach (var (_, group) in docsById) {
            if (group.Count < 2)
                continue;
            var files = string.Join(", ", group.Select(node => node.Source.File).OrderBy(file => file, StringComparer.Ordinal));
            foreach (var node in group) {
                var message =
                    $"Domain name '{node.Header!.Name}' is declared by more than one document ({files}). " +
                    "Domain names must be unique in a workspace.";
                node.GraphDiagnostics.Add(new DiagnosticBuilder(node.Source.File, node.Source.Text)
                    .Unplaced(Severities.Error, DiagnosticCodes.Refused, message));
                node.Invalid = true;
            }
        }
    }

    private void ValidateLibraryCollisions(IReadOnlyList<Node> nodes) {
        foreach (var node in nodes) {
            if (node.DomainId is not { } id)
                continue;
            if (!_catalog.Contains(id) && !_catalog.IsUnavailable(id))
                continue;
            var message =
                $"Domain '{node.Header!.Name}' maps to sibling domain id '{id}', which collides with " +
                $"library id '{id}' in the catalog. Sibling domain ids and library ids must not collide.";
            node.GraphDiagnostics.Add(new DiagnosticBuilder(node.Source.File, node.Source.Text)
                .Unplaced(Severities.Error, DiagnosticCodes.Refused, message));
            node.Invalid = true;
        }
    }

    private void ValidateUses(IReadOnlyList<Node> nodes, IReadOnlyDictionary<string, List<Node>> docsById) {
        foreach (var node in nodes) {
            if (node.Header is not { } header)
                continue;
            var known = _catalog.KnownIds
                .Concat(docsById.Keys.Where(id => !string.Equals(id, node.DomainId, StringComparison.Ordinal)))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToArray();
            var knownList = string.Join(", ", known);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var uses = header.Uses;
            var tokens = header.UsesTokens;
            for (var i = 0; i < uses.Count; i++) {
                var id = uses[i];
                var token = i < tokens.Count ? tokens[i] : null;
                if (!seen.Add(id)) {
                    AddUseError(node, token, DiagnosticCodes.DuplicateExtension,
                        $"Domain lists extension '{id}' more than once.");
                    node.Invalid = true;
                    continue;
                }
                if (docsById.ContainsKey(id)) {
                    node.SiblingUses.Add(id);
                    continue;
                }
                if (_catalog.Contains(id))
                    continue;
                if (_catalog.IsUnavailable(id)) {
                    AddUseError(node, token, DiagnosticCodes.UnknownExtension,
                        _catalog.ExtensionError(id)!);
                    node.Invalid = true;
                    continue;
                }
                AddUseError(node, token, DiagnosticCodes.UnknownExtension,
                    $"Unknown domain extension '{id}'. Known ids: {knownList}.");
                node.Invalid = true;
            }
        }
    }

    private static void ValidateCycles(IReadOnlyList<Node> nodes, IReadOnlyDictionary<string, List<Node>> docsById) {
        var graph = new Dictionary<string, Node>(StringComparer.Ordinal);
        foreach (var node in nodes) {
            if (node.DomainId is { } id && docsById[id].Count == 1)
                graph[id] = node;
        }

        var index = 0;
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        var lowLink = new Dictionary<string, int>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var cyclic = new List<List<string>>();

        foreach (var id in graph.Keys.OrderBy(value => value, StringComparer.Ordinal))
            if (!indices.ContainsKey(id))
                StrongConnect(id);

        foreach (var component in cyclic) {
            var orderedIds = component.OrderBy(value => value, StringComparer.Ordinal).ToList();
            var idsInComponent = orderedIds.ToHashSet(StringComparer.Ordinal);
            foreach (var id in orderedIds) {
                var node = graph[id];
                var dependency = node.SiblingUses.First(target => idsInComponent.Contains(target));
                var message =
                    $"Domain '{node.Header!.Name}' is part of a uses cycle ({string.Join(", ", orderedIds)}). " +
                    "A workspace domain graph must be acyclic.";
                AddUseError(node, FindUseToken(node, dependency), DiagnosticCodes.Refused, message);
                node.Invalid = true;
            }
        }
        return;

        void StrongConnect(string id) {
            indices[id] = index;
            lowLink[id] = index;
            index++;
            stack.Push(id);
            onStack.Add(id);

            var node = graph[id];
            foreach (var target in node.SiblingUses.OrderBy(value => value, StringComparer.Ordinal)) {
                if (!graph.ContainsKey(target))
                    continue;
                if (!indices.ContainsKey(target)) {
                    StrongConnect(target);
                    lowLink[id] = Math.Min(lowLink[id], lowLink[target]);
                }
                else if (onStack.Contains(target)) {
                    lowLink[id] = Math.Min(lowLink[id], indices[target]);
                }
            }

            if (lowLink[id] != indices[id])
                return;
            var component = new List<string>();
            string member;
            do {
                member = stack.Pop();
                onStack.Remove(member);
                component.Add(member);
            } while (!string.Equals(member, id, StringComparison.Ordinal));
            if (component.Count > 1 || node.SiblingUses.Contains(id, StringComparer.Ordinal))
                cyclic.Add(component);
        }
    }

    private static void PropagateInvalidDependencies(
        IReadOnlyList<Node> nodes, IReadOnlyDictionary<string, List<Node>> docsById) {
        var changed = true;
        while (changed) {
            changed = false;
            foreach (var node in nodes) {
                if (node.Header is null || node.Invalid)
                    continue;
                var bad = node.SiblingUses.FirstOrDefault(dependency =>
                    docsById.TryGetValue(dependency, out var targets) && targets.Any(target => target.Invalid));
                if (bad is null)
                    continue;
                var message =
                    $"Domain '{node.Header.Name}' uses sibling domain '{bad}', which failed workspace validation.";
                AddUseError(node, FindUseToken(node, bad), DiagnosticCodes.Refused, message);
                node.Invalid = true;
                changed = true;
            }
        }
    }

    private static IReadOnlyList<Node> TopologicalOrder(IReadOnlyList<Node> nodes) {
        var remaining = nodes
            .Where(node => node.Header is not null && !node.Invalid)
            .ToList();
        var ordered = new List<Node>();
        var done = new HashSet<string>(StringComparer.Ordinal);
        while (remaining.Count > 0) {
            var next = remaining
                .Where(node => node.SiblingUses.All(done.Contains))
                .OrderBy(node => node.DomainId, StringComparer.Ordinal)
                .FirstOrDefault();
            if (next is null) {
                // Cycle validation already refused every cyclic component; this is a programming error.
                throw new InvalidOperationException("Workspace domain graph has an unrefused cycle.");
            }
            ordered.Add(next);
            remaining.Remove(next);
            done.Add(next.DomainId!);
        }
        return ordered;
    }

    private static FrontEndUse? FindUseToken(Node node, string id) {
        if (node.Header is not { } header)
            return null;
        for (var i = 0; i < header.Uses.Count && i < header.UsesTokens.Count; i++) {
            if (string.Equals(header.Uses[i], id, StringComparison.Ordinal))
                return header.UsesTokens[i];
        }
        return null;
    }

    private static void AddUseError(Node node, FrontEndUse? use, string code, string message) {
        var builder = new DiagnosticBuilder(node.Source.File, node.Source.Text);
        node.GraphDiagnostics.Add(use is null
            ? builder.Unplaced(Severities.Error, code, message)
            : builder.Span(use.Start, use.Length, Severities.Error, code, message, ""));
    }

    private static CompileDiagnostic UseDiagnostic(Node node, string id, string code, string message) =>
        FindUseToken(node, id) is { } use
            ? new DiagnosticBuilder(node.Source.File, node.Source.Text)
                .Span(use.Start, use.Length, Severities.Error, code, message, "")
            : new DiagnosticBuilder(node.Source.File, node.Source.Text)
                .Unplaced(Severities.Error, code, message);

    private static CompileResult Failed(Node node, IReadOnlyList<CompileDiagnostic> diagnostics) =>
        new(node.Source.File, node.Header?.Name, diagnostics, [], null, null, null, null);

    private static CompileResult FailedWith(CompileResult unit, CompileDiagnostic diagnostic) =>
        unit with {
            Diagnostics = [.. unit.Diagnostics, diagnostic],
            Files = [],
        };

    private static (string Action, string Type)? SurfacePayloadProblem(ImportedContract surface) {
        foreach (var endpoint in surface.Endpoints) {
            var type = endpoint.PayloadType.TypeName;
            if (type is "Text" or "Number" or "Boolean")
                continue;
            if (surface.Types.Any(candidate => string.Equals(candidate.Name, type, StringComparison.Ordinal)))
                continue;
            if (surface.Enums.Any(candidate => string.Equals(candidate.Name, type, StringComparison.Ordinal)))
                continue;
            return (endpoint.SourceName ?? endpoint.Name, type);
        }
        return null;
    }

    private sealed class Node(int index, WorkspaceDocument source) {
        public int Index { get; } = index;
        public WorkspaceDocument Source { get; } = source;
        public FrontEndDocument? Header { get; set; }
        public string? DomainId { get; set; }
        public bool Invalid { get; set; }
        public List<CompileDiagnostic> GraphDiagnostics { get; } = [];
        public List<string> SiblingUses { get; } = [];
    }

    private sealed class SiblingDomainLibrary(string id, ImportedContract surface) : IDomainLibrary {
        public string Id => id;

        public void Register(SessionBuilder builder) {
            ArgumentNullException.ThrowIfNull(builder);
            builder.AddContract(surface);
        }
    }
}
