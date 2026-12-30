using System.Collections.Concurrent;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.RegularExpressions;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

using Poly.Diagnostics;
using Poly.Extensions.Ingestion;

using ExecutionStack = Poly.AbstractSyntax.Analysis.ExecutionStack;

namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>One source document of a workspace project.</summary>
public sealed record CSharpWorkspaceDocument(
    /// <summary>The document path relative to the workspace root, with '/' separators.</summary>
    string File,
    /// <summary>The absolute path read when <see cref="Text"/> is null.</summary>
    string FullPath,
    /// <summary>Document text when the caller holds it in memory.</summary>
    string? Text = null);

/// <summary>One project of a workspace, with its compile options and project references.</summary>
public sealed record CSharpWorkspaceProject(
    /// <summary>The workspace-relative project path, the project's stable identity in the answer.</summary>
    string Name,
    /// <summary>The absolute project file path.</summary>
    string File,
    IReadOnlyList<CSharpWorkspaceDocument> Documents,
    /// <summary>Metadata references (full paths) besides project references.</summary>
    IReadOnlyList<string> References,
    /// <summary>Referenced project names (<see cref="Name"/>) within this workspace.</summary>
    IReadOnlyList<string> ProjectReferences,
    IReadOnlyDictionary<string, string> Options) {
    /// <summary>Assembly names granted internal access by the project file's InternalsVisibleTo items.</summary>
    public IReadOnlyList<string> InternalsVisibleTo { get; init; } = [];

    /// <summary>True when the project's accessibility-relevant settings could not be read completely.</summary>
    public bool AccessibilityUncertain { get; init; }
}

/// <summary>
/// A loaded multi-project C# workspace: one compilation per project (with project references chained as compilation
/// references), text-prefiltered symbol resolution, and reference search limited to projects that can depend on the
/// declaring project. Construct once, search many symbols; dispose when the workspace's files change.
/// </summary>
public sealed class CSharpWorkspaceIndex : IDisposable {
    private readonly IReadOnlyList<CSharpWorkspaceProject> _projects;
    private readonly Dictionary<string, CSharpWorkspaceProject> _byName;
    private readonly Dictionary<string, ProjectState> _states = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MetadataReference?> _referenceByPath = new(StringComparer.Ordinal);
    private readonly List<CoverageLedgerEntry> _coverage = [];
    private readonly Dictionary<string, List<string>> _dependents = new(StringComparer.Ordinal);
    private readonly HashSet<string> _compiling = [];
    private const int SearchCacheLimit = 64;
    private readonly Dictionary<string, CSharpReferenceAnswer> _searchCache = new(StringComparer.Ordinal);
    private readonly Queue<string> _searchCacheOrder = new();
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, IReadOnlyList<ISymbol>> _metadataSymbolsByProject = new(StringComparer.Ordinal);
    private HashSet<string>? _metadataNames;
    private bool _metadataNamesUnavailable;

    private sealed record RawDocument(string File, string Text);

    private sealed record SkippedDocument(RawDocument Document, SyntaxTree Tree, CoverageLedgerEntry Entry);

    private sealed class ProjectState(
        CSharpWorkspaceProject project, CompilationSettings settings,
        List<RawDocument> documents, List<SyntaxTree> globalTrees, List<MetadataReference> externalReferences) {
        internal CSharpWorkspaceProject Project { get; } = project;
        internal CompilationSettings Settings { get; } = settings;
        internal List<RawDocument> Documents { get; } = documents;
        internal List<SyntaxTree> GlobalTrees { get; } = globalTrees;
        internal List<MetadataReference> ExternalReferences { get; } = externalReferences;
        internal List<SkippedDocument> Skipped { get; } = [];
        internal List<SyntaxTree> ParsedTrees { get; } = [];
        internal Dictionary<string, SyntaxTree?> TreeByFile { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, List<(string Alias, string Target)>>? DocumentAliases { get; set; }
        internal List<(string Alias, string Target)>? GlobalAliases { get; set; }
    }

    private readonly HashSet<string> _parseErrors = new(StringComparer.Ordinal);
    private static readonly HashSet<string> _keywords = new(StringComparer.Ordinal) {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const",
        "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern",
        "false", "finally", "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface",
        "internal", "is", "lock", "long", "namespace", "new", "null", "object", "operator", "out", "override",
        "params", "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
        "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true", "try", "typeof",
        "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual", "void", "volatile", "while",
    };

    public CSharpWorkspaceIndex(IReadOnlyList<CSharpWorkspaceProject> projects, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(projects);
        using var span = PolyTracing.Start("query.impact.index");
        _projects = [.. projects.DistinctBy(static project => project.Name)];
        _byName = _projects.ToDictionary(static project => project.Name, StringComparer.Ordinal);
        span?.SetTag("projects", _projects.Count);
        var loadedDocuments = 0;
        foreach (var project in _projects) {
            cancellationToken.ThrowIfCancellationRequested();
            var settings = CompilationSettings.Read(project.Options);
            var documents = new List<RawDocument>();
            var documented = new HashSet<string>(StringComparer.Ordinal);
            foreach (var document in project.Documents) {
                cancellationToken.ThrowIfCancellationRequested();
                if (!documented.Add(document.File))
                    continue;
                string text;
                try {
                    text = document.Text ?? File.ReadAllText(document.FullPath);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
                    _coverage.Add(new CoverageLedgerEntry(CoverageEntryKind.DocumentNotRead, "document",
                        exception is FileNotFoundException or DirectoryNotFoundException ? "not-found" : "unreadable", document.File));
                    continue;
                }
                documents.Add(new(document.File, text));
                loadedDocuments++;
            }
            var globals = new List<SyntaxTree>();
            if (settings.GlobalUsings.Length > 0)
                globals.Add(CSharpSyntaxTree.ParseText(settings.GlobalUsings, settings.Parse, "__GlobalUsings.cs", cancellationToken: cancellationToken));
            if (project.InternalsVisibleTo.Count > 0) {
                var attributes = string.Concat(project.InternalsVisibleTo.Select(friend =>
                    $"[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"{friend.Replace("\\", "\\\\").Replace("\"", "\\\"")}\")]\n"));
                globals.Add(CSharpSyntaxTree.ParseText(attributes, settings.Parse, "__AssemblyInfo.cs", cancellationToken: cancellationToken));
            }
            var external = new List<MetadataReference>();
            foreach (var path in project.References.Distinct(StringComparer.Ordinal)) {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_referenceByPath.TryGetValue(path, out var reference)) {
                    try {
                        reference = MetadataReference.CreateFromFile(path);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException) {
                        reference = null;
                        _coverage.Add(new CoverageLedgerEntry(CoverageEntryKind.ReferenceUnresolved,
                            Path.GetFileName(path) is { Length: > 0 } name ? name : "reference",
                            exception is FileNotFoundException or DirectoryNotFoundException ? "not-found" : "unreadable"));
                    }
                    _referenceByPath[path] = reference;
                }
                if (reference is not null)
                    external.Add(reference);
            }
            _states[project.Name] = new(project, settings, documents, globals, external);
        }
        span?.SetTag("documents", loadedDocuments);
        span?.SetTag("references", _referenceByPath.Count);
    }

    private bool ParseAllDocuments(ProjectState state, CancellationToken cancellationToken) {
        if (state.TreeByFile.Count == state.Documents.Count)
            return false;
        using var span = PolyTracing.Start("query.impact.parse");
        span?.SetTag("project", state.Project.Name);
        var added = false;
        var parsed = 0;
        foreach (var document in state.Documents) {
            cancellationToken.ThrowIfCancellationRequested();
            if (state.TreeByFile.ContainsKey(document.File))
                continue;
            if (ParseDocument(state, document, cancellationToken)) {
                added = true;
                parsed++;
            }
        }
        span?.SetTag("documents", parsed);
        span?.SetTag("documents.total", state.Documents.Count);
        return added;
    }

    private bool ParseDocument(ProjectState state, RawDocument document, CancellationToken cancellationToken) {
        if (state.TreeByFile.ContainsKey(document.File))
            return false;
        var tree = CSharpSyntaxTree.ParseText(SourceText.From(document.Text), state.Settings.Parse, document.File,
            cancellationToken: cancellationToken);
        if (RoslynSyntaxDepth.ExceedsLimit(tree.GetRoot(cancellationToken), cancellationToken)) {
            state.Skipped.Add(new(document, tree,
                new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, "document", "too-complex", document.File)));
            state.TreeByFile[document.File] = null;
            return true;
        }
        if (_parseErrors.Add(state.Project.Name + "\u001f" + document.File)) {
            var parseError = tree.GetDiagnostics(cancellationToken)
                .FirstOrDefault(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            if (parseError is not null)
                _coverage.Add(new CoverageLedgerEntry(CoverageEntryKind.DocumentHasErrors, "document", parseError.Id, document.File));
        }
        state.TreeByFile[document.File] = tree;
        state.ParsedTrees.Add(tree);
        lock (_cacheGate) {
            _searchCache.Clear();
            _searchCacheOrder.Clear();
        }
        return true;
    }

    private void EnsureParsedClosure(string projectName, CancellationToken cancellationToken, ref bool added) {
        var pending = new Stack<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        pending.Push(projectName);
        while (pending.TryPop(out var current)) {
            if (!seen.Add(current) || !_states.TryGetValue(current, out var state))
                continue;
            if (ParseAllDocuments(state, cancellationToken))
                added = true;
            foreach (var referenced in state.Project.ProjectReferences) {
                if (_states.ContainsKey(referenced))
                    pending.Push(referenced);
            }
        }
    }

    /// <summary>
    /// Finds the declaration of <paramref name="symbol"/> and every occurrence the projects that can depend on it
    /// contain. An ambiguous name returns candidates instead of choosing one.
    /// </summary>
    public CSharpReferenceAnswer Search(string symbol, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        var query = symbol.Trim();
        using var span = PolyTracing.Start("query.impact.search");
        span?.SetTag("symbol", query);
        lock (_cacheGate) {
            if (_searchCache.TryGetValue(query, out var cached)) {
                span?.SetTag("cached", true);
                span?.SetTag("status", cached.Status);
                span?.SetTag("references", cached.References.Count);
                return cached;
            }
        }
        span?.SetTag("cached", false);
        try {
            var answer = ExecutionStack.RunOnParseStack(() => SearchCore(query, cancellationToken));
            span?.SetTag("status", answer.Status);
            span?.SetTag("references", answer.References.Count);
            span?.SetTag("projects", answer.DependentProjects.Count);
            lock (_cacheGate) {
                if (!_searchCache.ContainsKey(query)) {
                    while (_searchCache.Count >= SearchCacheLimit && _searchCacheOrder.TryDequeue(out var oldest))
                        _searchCache.Remove(oldest);
                    _searchCache[query] = answer;
                    _searchCacheOrder.Enqueue(query);
                }
            }
            return answer;
        }
        catch (Exception ex) {
            PolyTracing.RecordException(span, ex);
            throw;
        }
    }

    private CSharpReferenceAnswer SearchCore(string query, CancellationToken cancellationToken) {
        var tokens = DeclarationTokens(query);
        var (matches, matchedProjects, candidatesForMiss) = ResolveSourceSymbol(query, cancellationToken);
        ISymbol? target;
        string? declaringProject = null;
        var metadataTarget = false;
        if (matches.Count == 0) {
            var (metadataMatches, metadataProject) = ResolveMetadataSymbol(query, cancellationToken);
            if (metadataMatches.Count == 0) {
                if (TextMatchesUnbound(tokens, cancellationToken, out var textFile)) {
                    var coverage = CoverageFor(query, tokens, cancellationToken: cancellationToken).ToList();
                    coverage.Add(new CoverageLedgerEntry(CoverageEntryKind.ReferenceUnresolved, "symbol", "unresolved", textFile));
                    return new CSharpReferenceAnswer(query, query, "", []) {
                        Status = "unresolved",
                        Candidates = candidatesForMiss,
                        Coverage = new CoverageLedger(coverage).Entries,
                    };
                }
                return new CSharpReferenceAnswer(query, query, "", []) {
                    Status = "notFound",
                    Candidates = candidatesForMiss,
                    Coverage = CoverageFor(query, tokens, cancellationToken: cancellationToken),
                };
            }
            var collapsedMetadata = CSharpReviewQueries.CollapseTypeWithItsConstructors(metadataMatches);
            if (collapsedMetadata is null && metadataMatches.Count > 1) {
                var metadataDisplays = CandidateDisplays(metadataMatches.Select(static item =>
                    (item, (string?)item.ContainingAssembly?.Name)));
                return new CSharpReferenceAnswer(query, query, "", []) {
                    Status = "ambiguous",
                    Candidates = metadataDisplays,
                    Coverage = CoverageFor(query, tokens, cancellationToken: cancellationToken),
                };
            }
            target = collapsedMetadata ?? metadataMatches[0];
            declaringProject = metadataProject;
            metadataTarget = true;
        }
        else {
            var collapsed = CSharpReviewQueries.CollapseTypeWithItsConstructors(matches);
            if (collapsed is null && matches.Count > 1) {
                var displays = CandidateDisplays(matches.Select((item, index) => (item, (string?)matchedProjects[index])));
                return new CSharpReferenceAnswer(query, query, "", []) {
                    Status = "ambiguous",
                    Candidates = displays,
                    Coverage = CoverageFor(query, tokens, cancellationToken: cancellationToken),
                };
            }
            target = collapsed ?? matches[0];
            declaringProject = matchedProjects[matches.IndexOf(target)];
            target = target.OriginalDefinition;
        }

        var searchable = declaringProject is null || metadataTarget
            ? _projects.Select(static project => project.Name).ToList()
            : DependentClosure(declaringProject);
        var hitList = new ConcurrentBag<CSharpReferenceHit>();
        if (target.DeclaringSyntaxReferences.IsEmpty) {
            hitList.Add(new(BuildMetadataFileName(target), 0, 0, 0, 0, "declaration (metadata)", target.Name, null) {
                Project = declaringProject,
            });
        }
        foreach (var declaration in target.DeclaringSyntaxReferences) {
            cancellationToken.ThrowIfCancellationRequested();
            var syntax = declaration.GetSyntax(cancellationToken);
            var location = syntax.GetLocation();
            AddWorkspaceHit(hitList, location, "declaration", target.Name,
                CSharpReviewQueries.EnclosingMember(GetCompilation(declaringProject!), location), declaringProject);
            if (CSharpReviewQueries.DeclarationWriteLocation(syntax, target) is { } writeLocation)
                AddWorkspaceHit(hitList, writeLocation, "write", target.Name,
                    CSharpReviewQueries.EnclosingMember(GetCompilation(declaringProject!), writeLocation), declaringProject);
        }
        var names = CSharpReviewQueries.BindableNames(target, target.DeclaringSyntaxReferences
            .Select(static reference => reference.SyntaxTree)
            .Distinct()
            .ToList(), cancellationToken);
        if (target.Name.Contains('.') && target.Name[(target.Name.LastIndexOf('.') + 1)..] is { Length: > 0 } shortName)
            names.Add(shortName);
        var targetNames = new HashSet<string>(
            names.Where(static name => name is not ("var" or "dynamic" or "nint" or "nuint")), StringComparer.Ordinal);
        if (targetNames.Count == 0)
            targetNames = new HashSet<string>(names, StringComparer.Ordinal);
        var identity = SymbolIdentity(target);
        foreach (var projectName in searchable) {
            cancellationToken.ThrowIfCancellationRequested();
            var state = _states[projectName];
            var matchingDocuments = new List<(RawDocument Document, HashSet<string> Names)>();
            EnsureAliasCaches(state);
            foreach (var document in state.Documents) {
                var documentNames = new HashSet<string>(names, StringComparer.Ordinal);
                AddMatchingAliases(documentNames, state.GlobalAliases!, targetNames);
                if (state.DocumentAliases!.TryGetValue(document.File, out var documentAliases))
                    AddMatchingAliases(documentNames, documentAliases, targetNames);
                if (ContainsAnyName(document.Text, documentNames))
                    matchingDocuments.Add((document, documentNames));
            }
            if (matchingDocuments.Count == 0)
                continue;
            var compilation = GetCompilation(projectName, cancellationToken);
            using var bindSpan = PolyTracing.Start("query.impact.bind");
            bindSpan?.SetTag("project", projectName);
            bindSpan?.SetTag("documents", matchingDocuments.Count);
            Parallel.ForEach(matchingDocuments, new ParallelOptions {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Environment.ProcessorCount,
            }, matching => {
                var (document, documentNames) = matching;
                if (!state.TreeByFile.TryGetValue(document.File, out var tree) || tree is null)
                    return;
                var model = compilation.GetSemanticModel(tree);
                foreach (var node in tree.GetRoot(cancellationToken).DescendantNodes()) {
                    cancellationToken.ThrowIfCancellationRequested();
                    switch (node) {
                        case AttributeSyntax attribute:
                            if (BoundSymbols(model.GetSymbolInfo(attribute, cancellationToken))
                                .OfType<IMethodSymbol>()
                                .Any(attributeConstructor => MatchesTarget(attributeConstructor, identity)
                                    || target is INamedTypeSymbol attributeType
                                    && SymbolEqualityComparer.Default.Equals(attributeConstructor.ContainingType, attributeType)))
                                AddWorkspaceHit(hitList, attribute.Name.GetLocation(), "call", attribute.Name.ToString(),
                                    Enclosing(model, attribute.Name.GetLocation()), projectName);
                            break;
                        case SimpleNameSyntax name when name.Parent is not AttributeSyntax && documentNames.Contains(name.Identifier.ValueText):
                            var info = model.GetSymbolInfo(name, cancellationToken);
                            if (!BoundSymbols(info).Any(found => MatchesTarget(found, identity)))
                                break;
                            var kind = IsCallSiteFor(name, target) ? "call"
                                : CSharpReviewQueries.IsWriteSite(name, target) ? "write"
                                : target is ITypeSymbol or INamespaceSymbol ? "type"
                                : "reference";
                            AddWorkspaceHit(hitList, name.GetLocation(), kind, name.ToString(),
                                Enclosing(model, name.GetLocation()), projectName);
                            break;
                        case ObjectCreationExpressionSyntax creation when target is IMethodSymbol { MethodKind: MethodKind.Constructor }:
                            if (BoundSymbols(model.GetSymbolInfo(creation, cancellationToken))
                                .OfType<IMethodSymbol>().Any(creationConstructor => MatchesTarget(creationConstructor, identity)))
                                AddWorkspaceHit(hitList, creation.Type.GetLocation(), "call", creation.Type.ToString(),
                                    Enclosing(model, creation.Type.GetLocation()), projectName);
                            break;
                        case ImplicitObjectCreationExpressionSyntax implicitCreation when target is IMethodSymbol { MethodKind: MethodKind.Constructor }:
                            if (BoundSymbols(model.GetSymbolInfo(implicitCreation, cancellationToken))
                                .OfType<IMethodSymbol>().Any(implicitConstructor => MatchesTarget(implicitConstructor, identity)))
                                AddWorkspaceHit(hitList, implicitCreation.NewKeyword.GetLocation(), "call", "new()",
                                    Enclosing(model, implicitCreation.NewKeyword.GetLocation()), projectName);
                            break;
                        case ConstructorInitializerSyntax initializer when target is IMethodSymbol { MethodKind: MethodKind.Constructor }:
                            if (BoundSymbols(model.GetSymbolInfo(initializer, cancellationToken))
                                .OfType<IMethodSymbol>().Any(initializerConstructor => MatchesTarget(initializerConstructor, identity)))
                                AddWorkspaceHit(hitList, initializer.ThisOrBaseKeyword.GetLocation(), "call",
                                    initializer.ThisOrBaseKeyword.ValueText,
                                    Enclosing(model, initializer.ThisOrBaseKeyword.GetLocation()), projectName);
                            break;
                        case ElementAccessExpressionSyntax element when target is IPropertySymbol { Parameters.IsEmpty: false }:
                            if (BoundSymbols(model.GetSymbolInfo(element, cancellationToken))
                                .OfType<IPropertySymbol>().Any(indexer => MatchesTarget(indexer, identity)))
                                AddWorkspaceHit(hitList, element.ArgumentList.GetLocation(), "call", "[]",
                                    Enclosing(model, element.ArgumentList.GetLocation()), projectName);
                            break;
                        case BinaryExpressionSyntax binary when target is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator }:
                            if (BoundSymbols(model.GetSymbolInfo(binary, cancellationToken))
                                .OfType<IMethodSymbol>().Any(binaryOperator => MatchesTarget(binaryOperator, identity)))
                                AddWorkspaceHit(hitList, binary.OperatorToken.GetLocation(), "call", binary.OperatorToken.Text,
                                    Enclosing(model, binary.OperatorToken.GetLocation()), projectName);
                            break;
                        case PrefixUnaryExpressionSyntax prefix when target is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator }:
                            if (BoundSymbols(model.GetSymbolInfo(prefix, cancellationToken))
                                .OfType<IMethodSymbol>().Any(unaryOperator => MatchesTarget(unaryOperator, identity)))
                                AddWorkspaceHit(hitList, prefix.OperatorToken.GetLocation(), "call", prefix.OperatorToken.Text,
                                    Enclosing(model, prefix.OperatorToken.GetLocation()), projectName);
                            break;
                        case PostfixUnaryExpressionSyntax postfix when target is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator }:
                            if (BoundSymbols(model.GetSymbolInfo(postfix, cancellationToken))
                                .OfType<IMethodSymbol>().Any(postfixOperator => MatchesTarget(postfixOperator, identity)))
                                AddWorkspaceHit(hitList, postfix.OperatorToken.GetLocation(), "call", postfix.OperatorToken.Text,
                                    Enclosing(model, postfix.OperatorToken.GetLocation()), projectName);
                            break;
                        case CastExpressionSyntax cast when target is IMethodSymbol { MethodKind: MethodKind.Conversion }:
                            if (BoundSymbols(model.GetSymbolInfo(cast, cancellationToken))
                                .OfType<IMethodSymbol>().Any(conversion => MatchesTarget(conversion, identity)))
                                AddWorkspaceHit(hitList, cast.Type.GetLocation(), "call", cast.Type.ToString(),
                                    Enclosing(model, cast.Type.GetLocation()), projectName);
                            break;
                    }
                }
            });
        }
        var ordered = hitList
            .GroupBy(static hit => (hit.Project, hit.File, hit.Line, hit.Column, hit.EndLine, hit.EndColumn, hit.Kind))
            .Select(static group => group.First())
            .OrderBy(static hit => hit.Project, StringComparer.Ordinal)
            .ThenBy(static hit => hit.File, StringComparer.Ordinal)
            .ThenBy(static hit => hit.Line)
            .ThenBy(static hit => hit.Column)
            .ThenBy(static hit => hit.Kind, StringComparer.Ordinal)
            .ToList();
        IReadOnlyList<string> accessibleDependents = declaringProject is null || metadataTarget
            ? []
            : AccessibleDependentProjects(target, declaringProject, cancellationToken);
        var hitProjects = ordered
            .Select(static hit => hit.Project)
            .Where(project => project is not null && !string.Equals(project, declaringProject, StringComparison.Ordinal))
            .Select(static project => project!)
            .ToHashSet(StringComparer.Ordinal);
        var dependentProjects = accessibleDependents.Concat(hitProjects)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        return new CSharpReferenceAnswer(query, target.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
            target.Kind.ToString(), ordered) {
            Status = "resolved",
            DeclaringProject = declaringProject,
            DependentProjects = dependentProjects,
            Coverage = CoverageFor(query, tokens, searchable, names, targetNames, target, cancellationToken),
        };

        static string? Enclosing(SemanticModel model, Location location) =>
            model.GetEnclosingSymbol(location.SourceSpan.Start)?.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat);

        static bool IsCallSiteFor(SimpleNameSyntax name, ISymbol target) =>
            CSharpReviewQueries.IsCallSite(name, target);

        static IEnumerable<ISymbol> BoundSymbols(SymbolInfo info) =>
            info.Symbol is { } symbol ? info.CandidateSymbols.Prepend(symbol) : info.CandidateSymbols;
    }

    private static List<string> DeclarationTokens(string query) {
        var tokens = Regex.Matches(query, "[A-Za-z_][A-Za-z0-9_]*")
            .Select(static match => match.Value)
            .Where(static token => !_keywords.Contains(token))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (tokens.Count == 0)
            tokens = [.. Regex.Matches(query, "[A-Za-z_][A-Za-z0-9_]*").Select(static match => match.Value)
                .Distinct(StringComparer.Ordinal)];
        return tokens;
    }

    private static bool DocumentMayDeclare(string text, string query, IReadOnlyList<string> tokens) {
        if (ContainsAnyToken(text, tokens))
            return true;
        var segment = query.Contains('.') ? query[(query.LastIndexOf('.') + 1)..] : query;
        if (segment is "ctor" or "cctor")
            return true;
        if ((segment.Equals("Item", StringComparison.Ordinal) || query.Contains("this[", StringComparison.OrdinalIgnoreCase))
            && text.Contains("this[", StringComparison.Ordinal))
            return true;
        if ((segment.StartsWith("op_", StringComparison.Ordinal) || query.Contains("operator", StringComparison.OrdinalIgnoreCase)
            || query.Contains("implicit", StringComparison.OrdinalIgnoreCase) || query.Contains("explicit", StringComparison.OrdinalIgnoreCase))
            && text.Contains("operator", StringComparison.Ordinal))
            return true;
        if ((query.Contains('~') || segment.Equals("Finalize", StringComparison.Ordinal)) && text.Contains('~'))
            return true;
        return false;
    }

    private static bool ContainsAnyToken(string text, IReadOnlyList<string> tokens) {
        foreach (var token in tokens) {
            if (text.Contains(token, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool ContainsAnyName(string text, HashSet<string> names) {
        var candidates = names.Count > 1
            ? names.Where(static name => name is not ("var" or "dynamic" or "nint" or "nuint"))
            : names;
        foreach (var name in candidates) {
            if (text.Contains(name, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool HasCandidateDeclaration(SyntaxTree tree, string query, CancellationToken cancellationToken) {
        foreach (var node in tree.GetRoot(cancellationToken).DescendantNodes()) {
            if (CSharpReviewQueries.MayNodeMatch(node, query))
                return true;
        }
        return false;
    }

    private (List<ISymbol> Matches, List<string> Projects, IReadOnlyList<string> Candidates) ResolveSourceSymbol(
        string query, CancellationToken cancellationToken) {
        var matches = new List<ISymbol>();
        var matchedProjects = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var tokens = DeclarationTokens(query);
        foreach (var project in _projects) {
            cancellationToken.ThrowIfCancellationRequested();
            var state = _states[project.Name];
            var matchingDocs = state.Documents.Where(document => DocumentMayDeclare(document.Text, query, tokens)).ToList();
            if (matchingDocs.Count == 0)
                continue;
            var candidateTrees = new List<SyntaxTree>();
            using (var parseSpan = PolyTracing.Start("query.impact.parse")) {
                parseSpan?.SetTag("project", project.Name);
                var parsedCount = 0;
                foreach (var document in matchingDocs) {
                    cancellationToken.ThrowIfCancellationRequested();
                    var hasTree = state.TreeByFile.TryGetValue(document.File, out var parsed);
                    var tree = hasTree
                        ? parsed
                        : ParseDocument(state, document, cancellationToken) ? state.TreeByFile[document.File] : null;
                    if (!hasTree)
                        parsedCount++;
                    if (tree is not null && HasCandidateDeclaration(tree, query, cancellationToken))
                        candidateTrees.Add(tree);
                }
                parseSpan?.SetTag("documents", parsedCount);
                parseSpan?.SetTag("documents.total", state.Documents.Count);
            }
            if (candidateTrees.Count == 0)
                continue;
            var compilation = GetCompilation(project.Name, cancellationToken);
            using var bindSpan = PolyTracing.Start("query.impact.bind");
            bindSpan?.SetTag("project", project.Name);
            bindSpan?.SetTag("documents", candidateTrees.Count);
            foreach (var candidateTree in candidateTrees) {
                cancellationToken.ThrowIfCancellationRequested();
                if (!state.TreeByFile.TryGetValue(candidateTree.FilePath, out var tree) || tree is null)
                    continue;
                SemanticModel? model = null;
                foreach (var node in tree.GetRoot(cancellationToken).DescendantNodes()) {
                    if (!CSharpReviewQueries.MayNodeMatch(node, query))
                        continue;
                    foreach (var symbol in CSharpReviewQueries.DeclaredSymbols(node, model ??= compilation.GetSemanticModel(tree), cancellationToken)) {
                        if (symbol is null || !CSharpReviewQueries.Matches(symbol, query))
                            continue;
                        var key = SymbolIdentity(symbol);
                        if (seen.Add(key)) {
                            matches.Add(symbol);
                            matchedProjects.Add(project.Name);
                        }
                    }
                }
            }
        }
        CSharpReviewQueries.PreferSynthesizedProperties(matches, matchedProjects);
        IReadOnlyList<string> candidates = [];
        if (matches.Count == 0 && query.Contains('.')) {
            var pool = new List<ISymbol>();
            var poolSeen = new HashSet<string>(StringComparer.Ordinal);
            var extraDisplays = new List<string>();
            var extraSeen = new HashSet<string>(StringComparer.Ordinal);
            var poolTokens = Regex.Matches(query, "[A-Za-z_][A-Za-z0-9_]*")
                .Select(static match => match.Value).Where(static token => !_keywords.Contains(token))
                .Distinct(StringComparer.Ordinal).ToList();
            foreach (var project in _projects) {
                cancellationToken.ThrowIfCancellationRequested();
                var state = _states[project.Name];
                foreach (var skipped in state.Skipped) {
                    if (!ContainsAnyToken(skipped.Document.Text, poolTokens))
                        continue;
                    foreach (var node in skipped.Tree.GetRoot(cancellationToken).DescendantNodes()) {
                        if (!CSharpReviewQueries.MayDeclareNode(node))
                            continue;
                        var name = CSharpReviewQueries.DeclaredName(node) ?? CSharpReviewQueries.DeclarationSyntaxName(node);
                        if (string.IsNullOrEmpty(name))
                            continue;
                        var container = SyntaxContainer(node);
                        var display = container is null ? name : $"{container}.{name}";
                        if (extraSeen.Add(display))
                            extraDisplays.Add(display);
                    }
                }
                if (!state.Documents.Any(document => ContainsAnyToken(document.Text, poolTokens)))
                    continue;
                var compilation = GetCompilation(project.Name, cancellationToken);
                var trees = MatchingDocuments(state, document => ContainsAnyToken(document.Text, poolTokens), cancellationToken);
                if (trees.Count == 0)
                    continue;
                foreach (var tree in trees) {
                    var model = compilation.GetSemanticModel(tree);
                    foreach (var node in tree.GetRoot(cancellationToken).DescendantNodes()) {
                        if (!CSharpReviewQueries.MayDeclareNode(node))
                            continue;
                        foreach (var symbol in CSharpReviewQueries.DeclaredSymbols(node, model, cancellationToken)) {
                            if (symbol is not null && poolSeen.Add(SymbolIdentity(symbol)))
                                pool.Add(symbol);
                        }
                    }
                }
            }
            candidates = CSharpReviewQueries.MissingSymbolCandidates(query, pool, extraDisplays);
        }
        return (matches, matchedProjects, candidates);
    }

    private static string? SyntaxContainer(SyntaxNode node) {
        var parts = new List<string>();
        for (var current = node.Parent; current is not null; current = current.Parent) {
            switch (current) {
                case BaseNamespaceDeclarationSyntax ns:
                    var name = ns.Name.ToString();
                    if (name.Length > 0)
                        parts.Add(name);
                    break;
                case BaseTypeDeclarationSyntax type:
                    parts.Add(type.Identifier.ValueText);
                    break;
                case DelegateDeclarationSyntax @delegate:
                    parts.Add(@delegate.Identifier.ValueText);
                    break;
            }
        }
        if (parts.Count == 0)
            return null;
        parts.Reverse();
        return string.Join('.', parts);
    }

    private static List<SyntaxTree> MatchingDocuments(
        ProjectState state, Func<RawDocument, bool> include, CancellationToken cancellationToken) {
        var trees = new List<SyntaxTree>();
        foreach (var document in state.Documents) {
            cancellationToken.ThrowIfCancellationRequested();
            if (!include(document))
                continue;
            if (state.TreeByFile.TryGetValue(document.File, out var tree) && tree is not null)
                trees.Add(tree);
        }
        return trees;
    }

    private (List<ISymbol> Matches, string? Project) ResolveMetadataSymbol(string query, CancellationToken cancellationToken) {
        var lookupNames = MetadataLookupNames(query);
        if (lookupNames.Count > 0) {
            EnsureMetadataNames(cancellationToken);
            if (!_metadataNamesUnavailable && !lookupNames.Any(_metadataNames!.Contains))
                return ([], null);
        }
        foreach (var project in _projects) {
            var symbols = EnsureMetadataSymbols(project, cancellationToken);
            var matches = symbols
                .Where(symbol => CSharpReviewQueries.MayMatch(symbol, query) && CSharpReviewQueries.Matches(symbol, query))
                .GroupBy(SymbolIdentity, StringComparer.Ordinal).Select(static group => group.First()).ToList();
            if (matches.Count > 0)
                return (matches, null);
        }
        return ([], null);
    }

    private static List<string> MetadataLookupNames(string query) =>
        [.. Regex.Matches(query, "[A-Za-z_][A-Za-z0-9_]*")
            .Select(static match => match.Value)
            .Where(static token => !_keywords.Contains(token))
            .Distinct(StringComparer.Ordinal)];

    private static void AddMetadataName(HashSet<string> names, string raw) {
        if (raw.Length == 0)
            return;
        names.Add(raw);
        var tick = raw.IndexOf('`');
        if (tick > 0)
            names.Add(raw[..tick]);
        if (raw.Contains('.', StringComparison.Ordinal)) {
            foreach (var part in raw.Split('.', StringSplitOptions.RemoveEmptyEntries)) {
                names.Add(part);
                var partTick = part.IndexOf('`');
                if (partTick > 0)
                    names.Add(part[..partTick]);
            }
        }
    }

    private void EnsureMetadataNames(CancellationToken cancellationToken) {
        if (_metadataNames is not null)
            return;
        var names = new HashSet<string>(StringComparer.Ordinal) { "dynamic", "nint", "nuint", "var" };
        foreach (var (path, reference) in _referenceByPath) {
            if (reference is null)
                continue;
            cancellationToken.ThrowIfCancellationRequested();
            try {
                using var stream = File.OpenRead(path);
                using var pe = new PEReader(stream);
                if (!pe.HasMetadata) {
                    _metadataNamesUnavailable = true;
                    continue;
                }
                var reader = pe.GetMetadataReader();
                foreach (var handle in reader.TypeDefinitions) {
                    var definition = reader.GetTypeDefinition(handle);
                    AddMetadataName(names, reader.GetString(definition.Name));
                    var ns = reader.GetString(definition.Namespace);
                    if (ns.Length > 0) {
                        foreach (var segment in ns.Split('.', StringSplitOptions.RemoveEmptyEntries))
                            names.Add(segment);
                    }
                }
                foreach (var handle in reader.MethodDefinitions)
                    AddMetadataName(names, reader.GetString(reader.GetMethodDefinition(handle).Name));
                foreach (var handle in reader.FieldDefinitions)
                    AddMetadataName(names, reader.GetString(reader.GetFieldDefinition(handle).Name));
                foreach (var handle in reader.PropertyDefinitions)
                    AddMetadataName(names, reader.GetString(reader.GetPropertyDefinition(handle).Name));
                foreach (var handle in reader.EventDefinitions)
                    AddMetadataName(names, reader.GetString(reader.GetEventDefinition(handle).Name));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or BadImageFormatException or InvalidOperationException or ArgumentException) {
                _metadataNamesUnavailable = true;
            }
        }
        _metadataNames = names;
    }

    private IReadOnlyList<ISymbol> EnsureMetadataSymbols(CSharpWorkspaceProject project, CancellationToken cancellationToken) {
        if (_metadataSymbolsByProject.TryGetValue(project.Name, out var existing))
            return existing;
        var references = _states[project.Name].ExternalReferences.Distinct().ToList();
        var compilation = CSharpCompilation.Create("__ImpactMetadata", [], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var symbols = new List<ISymbol>();
        foreach (var reference in references) {
            cancellationToken.ThrowIfCancellationRequested();
            if (compilation.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol assembly)
                CSharpReviewQueries.CollectMetadataSymbols(assembly.GlobalNamespace, seen, symbols);
        }
        _metadataSymbolsByProject[project.Name] = symbols;
        return symbols;
    }

    private enum AccessKind { Private, Internal, Protected, ProtectedOrInternal, Public }

    private List<string> AccessibleDependentProjects(ISymbol target, string declaringProject, CancellationToken cancellationToken) {
        var dependents = DependentClosure(declaringProject)
            .Where(name => !string.Equals(name, declaringProject, StringComparison.Ordinal)).ToList();
        var access = EffectiveAccessibility(target);
        if (access == AccessKind.Public)
            return dependents;
        if (access == AccessKind.Private)
            return [];
        if (_byName[declaringProject].AccessibilityUncertain
            || dependents.Any(name => _byName[name].AccessibilityUncertain))
            return dependents;
        var friendNames = new HashSet<string>(_byName[declaringProject].InternalsVisibleTo, StringComparer.OrdinalIgnoreCase);
        foreach (var friend in SourceFriendAssemblies(declaringProject, cancellationToken))
            friendNames.Add(friend);
        var friendProjects = dependents
            .Where(name => friendNames.Contains(AssemblyName(_byName[name]))).ToList();
        if (access == AccessKind.Internal)
            return friendProjects;
        var derived = dependents.Where(name => DerivesFrom(_byName[name], target, cancellationToken)).ToList();
        if (access == AccessKind.Protected)
            return derived;
        return dependents.Where(name => friendProjects.Contains(name) || derived.Contains(name)).ToList();
    }

    private IEnumerable<string> SourceFriendAssemblies(string declaringProject, CancellationToken cancellationToken) =>
        GetCompilation(declaringProject, cancellationToken).Assembly.GetAttributes()
            .Where(static attribute => attribute.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.InternalsVisibleToAttribute")
            .Select(static attribute => attribute.ConstructorArguments.FirstOrDefault().Value)
            .OfType<string>()
            .Select(static value => value.Split(',')[0].Trim());

    private static AccessKind EffectiveAccessibility(ISymbol target) {
        if (target is ILocalSymbol or IParameterSymbol or IRangeVariableSymbol or ITypeParameterSymbol or ILabelSymbol
            or IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction })
            return AccessKind.Private;
        var rank = AccessKind.Public;
        for (ISymbol? current = target; current is not null and not INamespaceSymbol; current = current.ContainingSymbol) {
            var next = current.DeclaredAccessibility switch {
                Accessibility.Private => AccessKind.Private,
                Accessibility.ProtectedAndInternal => AccessKind.Internal,
                Accessibility.Internal => AccessKind.Internal,
                Accessibility.Protected => AccessKind.Protected,
                Accessibility.ProtectedOrInternal => AccessKind.ProtectedOrInternal,
                _ => AccessKind.Public,
            };
            if (next < rank)
                rank = next;
        }
        return rank;
    }

    private bool DerivesFrom(CSharpWorkspaceProject project, ISymbol target, CancellationToken cancellationToken) {
        var requiredTypes = new List<INamedTypeSymbol>();
        for (ISymbol? current = target; current is not null and not INamespaceSymbol; current = current.ContainingSymbol) {
            if (current.DeclaredAccessibility is not (Accessibility.Protected or Accessibility.ProtectedOrInternal or Accessibility.ProtectedAndInternal))
                continue;
            var container = current is INamedTypeSymbol type ? type.ContainingType : current.ContainingType;
            if (container is not null
                && !requiredTypes.Any(existing => SymbolEqualityComparer.Default.Equals(existing, container.OriginalDefinition)))
                requiredTypes.Add(container.OriginalDefinition);
        }
        if (requiredTypes.Count == 0)
            return false;
        var compilation = GetCompilation(project.Name, cancellationToken);
        return requiredTypes.Any(requiredType => DerivesInNamespace(compilation.Assembly.GlobalNamespace, requiredType, cancellationToken));

        static bool DerivesInNamespace(INamespaceSymbol ns, INamedTypeSymbol targetType, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            foreach (var type in ns.GetTypeMembers()) {
                if (DerivesFromType(type, targetType, token))
                    return true;
            }
            foreach (var child in ns.GetNamespaceMembers()) {
                if (DerivesInNamespace(child, targetType, token))
                    return true;
            }
            return false;
        }

        static bool DerivesFromType(INamedTypeSymbol type, INamedTypeSymbol targetType, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            for (var candidate = type; candidate is not null; candidate = candidate.BaseType) {
                if (candidate.BaseType is not null && SymbolEqualityComparer.Default.Equals(candidate.BaseType.OriginalDefinition, targetType))
                    return true;
                if (targetType.TypeKind == TypeKind.Interface
                    && candidate.AllInterfaces.Any(@interface => SymbolEqualityComparer.Default.Equals(@interface.OriginalDefinition, targetType)))
                    return true;
            }
            foreach (var nested in type.GetTypeMembers()) {
                if (DerivesFromType(nested, targetType, token))
                    return true;
            }
            return false;
        }
    }

    private List<string> DependentClosure(string declaringProject) {
        if (_dependents.Count == 0) {
            foreach (var project in _projects) {
                foreach (var reference in project.ProjectReferences) {
                    if (!_byName.ContainsKey(reference))
                        continue;
                    if (!_dependents.TryGetValue(reference, out var list))
                        _dependents[reference] = list = [];
                    list.Add(project.Name);
                }
            }
        }
        var result = new List<string>();
        var queue = new Queue<string>();
        queue.Enqueue(declaringProject);
        var seen = new HashSet<string>(StringComparer.Ordinal) { declaringProject };
        while (queue.TryDequeue(out var current)) {
            result.Add(current);
            if (!_dependents.TryGetValue(current, out var dependents))
                continue;
            foreach (var dependent in dependents) {
                if (seen.Add(dependent))
                    queue.Enqueue(dependent);
            }
        }
        return result;
    }

    private CSharpCompilation GetCompilation(string project, CancellationToken cancellationToken = default) {
        if (_compilations.TryGetValue(project, out var existing))
            return existing;
        var added = false;
        EnsureParsedClosure(project, cancellationToken, ref added);
        if (added)
            _compilations.Clear();
        return BuildCompilation(project, cancellationToken);
    }

    private readonly Dictionary<string, CSharpCompilation> _compilations = new(StringComparer.Ordinal);

    private CSharpCompilation BuildCompilation(string projectName, CancellationToken cancellationToken) {
        if (_compilations.TryGetValue(projectName, out var existing))
            return existing;
        if (!_compiling.Add(projectName)) {
            // A project-reference cycle is not a build order; compile without the back edge.
            var state = _states[projectName];
            return CSharpCompilation.Create(AssemblyName(state.Project), [.. state.ParsedTrees, .. state.GlobalTrees], state.ExternalReferences,
                new CSharpCompilationOptions(OutputKindFor(state), allowUnsafe: true, nullableContextOptions: state.Settings.Nullable));
        }
        try {
            var state = _states[projectName];
            using var span = PolyTracing.Start("query.impact.compile");
            span?.SetTag("project", projectName);
            span?.SetTag("documents", state.ParsedTrees.Count + state.GlobalTrees.Count);
            var references = new List<MetadataReference>(state.ExternalReferences);
            foreach (var referencedName in state.Project.ProjectReferences) {
                if (!string.Equals(referencedName, projectName, StringComparison.Ordinal)
                    && _byName.ContainsKey(referencedName))
                    references.Add(GetCompilation(referencedName, cancellationToken).ToMetadataReference());
            }
            var outputKind = OutputKindFor(state);
            span?.SetTag("references", references.Count);
            var compilation = CSharpCompilation.Create(
                AssemblyName(state.Project), [.. state.ParsedTrees, .. state.GlobalTrees], references,
                new CSharpCompilationOptions(outputKind, allowUnsafe: true, nullableContextOptions: state.Settings.Nullable));
            _compilations[projectName] = compilation;
            return compilation;
        }
        finally {
            _compiling.Remove(projectName);
        }

        static OutputKind OutputKindFor(ProjectState state) => state.Settings.OutputKind
            ?? (state.ParsedTrees.Any(static tree => tree.GetRoot().DescendantNodes().Any(static node => node is GlobalStatementSyntax))
                ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary);
    }

    private static string AssemblyName(CSharpWorkspaceProject project) =>
        project.Options.TryGetValue("AssemblyName", out var configured) && !string.IsNullOrWhiteSpace(configured)
            ? configured.Trim()
            : Path.GetFileNameWithoutExtension(project.File) is { Length: > 0 } name ? name : "Workspace";

    private string BuildMetadataFileName(ISymbol target) {
        var assembly = target.ContainingAssembly?.Name;
        if (string.IsNullOrEmpty(assembly))
            return target.Name;
        foreach (var path in _referenceByPath.Keys) {
            if (string.Equals(Path.GetFileNameWithoutExtension(path), assembly, StringComparison.OrdinalIgnoreCase))
                return Path.GetFileName(path);
        }
        return assembly + ".dll";
    }

    private static void EnsureAliasCaches(ProjectState state) {
        if (state.DocumentAliases is not null && state.GlobalAliases is not null)
            return;
        var perDocument = new Dictionary<string, List<(string Alias, string Target)>>(StringComparer.Ordinal);
        var globalAliases = new List<(string Alias, string Target)>();
        foreach (var document in state.Documents) {
            var aliases = new List<(string Alias, string Target)>();
            foreach (Match match in Regex.Matches(document.Text,
                @"(?<global>\bglobal\s+)?\busing\s+(?<alias>@?[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<target>[^;]+);")) {
                var alias = match.Groups["alias"].Value;
                var entry = (alias.StartsWith('@') ? alias[1..] : alias, match.Groups["target"].Value);
                if (match.Groups["global"].Success)
                    globalAliases.Add(entry);
                else
                    aliases.Add(entry);
            }
            if (aliases.Count > 0)
                perDocument[document.File] = aliases;
        }
        foreach (Match match in Regex.Matches(state.Settings.GlobalUsings,
            @"\busing\s+(?<alias>@?[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<target>[^;]+);")) {
            var alias = match.Groups["alias"].Value;
            globalAliases.Add((alias.StartsWith('@') ? alias[1..] : alias, match.Groups["target"].Value));
        }
        state.DocumentAliases = perDocument;
        state.GlobalAliases = globalAliases;
    }

    private static void AddMatchingAliases(
        HashSet<string> names, List<(string Alias, string Target)> aliases, HashSet<string> targetNames) {
        foreach (var (alias, target) in aliases) {
            foreach (var name in targetNames) {
                if (target.Contains(name, StringComparison.Ordinal)) {
                    names.Add(alias);
                    break;
                }
            }
        }
    }

    private static IReadOnlyList<string> CandidateDisplays(IEnumerable<(ISymbol Symbol, string? Context)> candidates) {
        var entries = candidates.Select(static item =>
            (Display: item.Symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), item.Context)).ToList();
        return [.. entries.GroupBy(static entry => entry.Display, StringComparer.Ordinal)
            .SelectMany(group => group.Count() == 1
                ? [group.Key]
                : group.Select(entry => entry.Context is null ? group.Key : $"{group.Key} [{entry.Context}]"))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];
    }

    private static string SymbolIdentity(ISymbol symbol) {
        var normalized = CSharpReviewQueries.Normalize(symbol);
        var display = normalized.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        if (normalized.ContainingSymbol is { } container and not INamespaceSymbol)
            display = container.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat) + "." + display;
        return (normalized.ContainingAssembly?.Name ?? "") + "|" + normalized.Kind + "|" + display;
    }

    private static bool MatchesTarget(ISymbol found, string identity) =>
        string.Equals(SymbolIdentity(found), identity, StringComparison.Ordinal);

    private static void AddWorkspaceHit(
        ConcurrentBag<CSharpReferenceHit> hits, Location location, string kind, string text, string? member, string? project) {
        if (!location.IsInSource || location.SourceTree is not { } tree)
            return;
        var span = location.GetLineSpan();
        hits.Add(new CSharpReferenceHit(
            tree.FilePath,
            span.StartLinePosition.Line + 1,
            span.StartLinePosition.Character + 1,
            span.EndLinePosition.Line + 1,
            span.EndLinePosition.Character + 1,
            kind,
            text,
            member) {
            Project = project,
        });
    }

    /// <summary>
    /// The workspace's gaps that could affect this lookup. A document refused as too complex is reported only when
    /// its text could declare the queried symbol or, in a project the lookup searches, reference the resolved target
    /// (directly, through an alias, or implicitly through a foreach/using/deconstruction/await/collection-initializer/
    /// conversion). A skipped document that cannot mention the symbol is not a gap for this query.
    /// </summary>
    private IReadOnlyList<CoverageLedgerEntry> CoverageFor(
        string query, IReadOnlyList<string> tokens, List<string>? searchable = null,
        IReadOnlyCollection<string>? names = null, HashSet<string>? targetNames = null,
        ISymbol? target = null, CancellationToken cancellationToken = default) {
        var entries = new List<CoverageLedgerEntry>(_coverage);
        var implicitCallable = IsImplicitCallable(target);
        if (implicitCallable)
            entries.Add(new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, "implicit-member-uses", "not-walked"));
        foreach (var state in _states.Values) {
            if (state.Skipped.Count == 0)
                continue;
            var inSearchableClosure = searchable is not null && searchable.Contains(state.Project.Name);
            if (inSearchableClosure)
                EnsureAliasCaches(state);
            foreach (var skipped in state.Skipped) {
                var text = skipped.Document.Text;
                if (DocumentMayDeclare(text, query, tokens)
                    && HasCandidateDeclaration(skipped.Tree, query, cancellationToken)) {
                    entries.Add(skipped.Entry);
                    continue;
                }
                if (!inSearchableClosure)
                    continue;
                if (implicitCallable) {
                    entries.Add(skipped.Entry);
                    continue;
                }
                if (names is null || targetNames is null)
                    continue;
                var documentNames = new HashSet<string>(names, StringComparer.Ordinal);
                AddMatchingAliases(documentNames, state.GlobalAliases!, targetNames);
                if (state.DocumentAliases!.TryGetValue(skipped.Document.File, out var aliases))
                    AddMatchingAliases(documentNames, aliases, targetNames);
                if (ContainsAnyName(text, documentNames))
                    entries.Add(skipped.Entry);
            }
        }
        return new CoverageLedger(entries).Entries;
    }

    private bool TextMatchesUnbound(IReadOnlyList<string> tokens, CancellationToken cancellationToken, out string? file) {
        file = null;
        if (tokens.Count == 0)
            return false;
        var last = tokens[^1];
        foreach (var state in _states.Values) {
            var skippedFiles = state.Skipped.Select(static skipped => skipped.Document.File).ToHashSet(StringComparer.Ordinal);
            foreach (var document in state.Documents) {
                cancellationToken.ThrowIfCancellationRequested();
                if (skippedFiles.Contains(document.File))
                    continue;
                if (!ContainsIdentifier(document.Text, last))
                    continue;
                if (!state.TreeByFile.TryGetValue(document.File, out var tree) || tree is null) {
                    if (!ParseDocument(state, document, cancellationToken))
                        continue;
                    tree = state.TreeByFile.GetValueOrDefault(document.File);
                    if (tree is null)
                        continue;
                }
                var compilation = GetCompilation(state.Project.Name, cancellationToken);
                var model = compilation.GetSemanticModel(tree);
                foreach (var name in tree.GetRoot(cancellationToken).DescendantNodes().OfType<SimpleNameSyntax>()) {
                    if (!string.Equals(name.Identifier.ValueText, last, StringComparison.Ordinal))
                        continue;
                    var info = model.GetSymbolInfo(name, cancellationToken);
                    if (info.Symbol is null) {
                        file = document.File;
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static bool ContainsIdentifier(string text, string name) {
        var index = 0;
        while ((index = text.IndexOf(name, index, StringComparison.Ordinal)) >= 0) {
            var before = index == 0 || !IsIdentifierPart(text[index - 1]);
            var afterIndex = index + name.Length;
            var after = afterIndex >= text.Length || !IsIdentifierPart(text[afterIndex]);
            if (before && after)
                return true;
            index += name.Length;
        }
        return false;
    }

    private static bool IsIdentifierPart(char value) => char.IsLetterOrDigit(value) || value == '_';

    private static bool IsImplicitCallable(ISymbol? target) => target switch {
        IMethodSymbol { MethodKind: MethodKind.Conversion or MethodKind.UserDefinedOperator } => true,
        IMethodSymbol method => method.Name is "GetEnumerator" or "MoveNext" or "Current" or "Dispose" or "DisposeAsync"
            or "Deconstruct" or "GetAwaiter" or "IsCompleted" or "GetResult" or "Add" or "GetPinnableReference",
        IPropertySymbol property => property.Name is "Current",
        _ => false,
    };

    public void Dispose() {
        _referenceByPath.Clear();
    }
}
