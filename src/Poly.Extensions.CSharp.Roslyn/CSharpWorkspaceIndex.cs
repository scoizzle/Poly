using System.Reflection.Metadata;
using System.Text;
using System.Text.RegularExpressions;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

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
    IReadOnlyDictionary<string, string> Options);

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

    private sealed record RawDocument(string File, string Text);

    private sealed class ProjectState(
        CSharpWorkspaceProject project, CompilationSettings settings,
        List<RawDocument> documents, List<SyntaxTree> globalTrees, List<MetadataReference> externalReferences) {
        internal CSharpWorkspaceProject Project { get; } = project;
        internal CompilationSettings Settings { get; } = settings;
        internal List<RawDocument> Documents { get; } = documents;
        internal List<SyntaxTree> GlobalTrees { get; } = globalTrees;
        internal List<MetadataReference> ExternalReferences { get; } = externalReferences;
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
        _projects = [.. projects.DistinctBy(static project => project.Name)];
        _byName = _projects.ToDictionary(static project => project.Name, StringComparer.Ordinal);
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
            }
            var globals = new List<SyntaxTree>();
            if (settings.GlobalUsings.Length > 0)
                globals.Add(CSharpSyntaxTree.ParseText(settings.GlobalUsings, settings.Parse, "__GlobalUsings.cs", cancellationToken: cancellationToken));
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
    }

    private bool ParseAllDocuments(ProjectState state, CancellationToken cancellationToken) {
        var added = false;
        foreach (var document in state.Documents) {
            cancellationToken.ThrowIfCancellationRequested();
            if (state.TreeByFile.ContainsKey(document.File))
                continue;
            if (ParseDocument(state, document, cancellationToken))
                added = true;
        }
        return added;
    }

    private bool ParseDocument(ProjectState state, RawDocument document, CancellationToken cancellationToken) {
        if (state.TreeByFile.ContainsKey(document.File))
            return false;
        var tree = CSharpSyntaxTree.ParseText(SourceText.From(document.Text), state.Settings.Parse, document.File,
            cancellationToken: cancellationToken);
        if (RoslynSyntaxDepth.ExceedsLimit(tree.GetRoot(cancellationToken), cancellationToken)) {
            _coverage.Add(new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, "document", "too-complex", document.File));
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
        return ExecutionStack.RunOnParseStack(() => SearchCore(query, cancellationToken));
    }

    private CSharpReferenceAnswer SearchCore(string query, CancellationToken cancellationToken) {
        var (matches, matchedProjects, candidatesForMiss) = ResolveSourceSymbol(query, cancellationToken);
        ISymbol? target;
        string? declaringProject = null;
        var metadataTarget = false;
        if (matches.Count == 0) {
            var (metadataMatches, metadataProject) = ResolveMetadataSymbol(query);
            if (metadataMatches.Count == 0)
                return new CSharpReferenceAnswer(query, query, "", []) {
                    Status = "notFound",
                    Candidates = candidatesForMiss,
                    Coverage = Coverage(),
                };
            var collapsedMetadata = CSharpReviewQueries.CollapseTypeWithItsConstructors(metadataMatches);
            if (collapsedMetadata is null && metadataMatches.Count > 1) {
                var metadataDisplays = CandidateDisplays(metadataMatches.Select(static item =>
                    (item, (string?)item.ContainingAssembly?.Name)));
                return new CSharpReferenceAnswer(query, query, "", []) {
                    Status = "ambiguous",
                    Candidates = metadataDisplays,
                    Coverage = Coverage(),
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
                    Coverage = Coverage(),
                };
            }
            target = collapsed ?? matches[0];
            declaringProject = matchedProjects[matches.IndexOf(target)];
            target = target.OriginalDefinition;
        }

        var searchable = declaringProject is null || metadataTarget
            ? _projects.Select(static project => project.Name).ToList()
            : DependentClosure(declaringProject);
        var hitList = new List<CSharpReferenceHit>();
        if (target.DeclaringSyntaxReferences.IsEmpty) {
            hitList.Add(new(BuildMetadataFileName(target), 0, 0, 0, 0, "declaration (metadata)", target.Name, null) {
                Project = declaringProject,
            });
        }
        foreach (var declaration in target.DeclaringSyntaxReferences) {
            cancellationToken.ThrowIfCancellationRequested();
            var location = declaration.GetSyntax(cancellationToken).GetLocation();
            AddWorkspaceHit(hitList, location, "declaration", target.Name,
                CSharpReviewQueries.EnclosingMember(GetCompilation(declaringProject!), location), declaringProject);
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
            foreach (var (document, documentNames) in matchingDocuments) {
                cancellationToken.ThrowIfCancellationRequested();
                if (!state.TreeByFile.TryGetValue(document.File, out var tree) || tree is null)
                    continue;
                var model = compilation.GetSemanticModel(tree);
                foreach (var node in tree.GetRoot(cancellationToken).DescendantNodes()) {
                    cancellationToken.ThrowIfCancellationRequested();
                    switch (node) {
                        case AttributeSyntax attribute:
                            if (model.GetSymbolInfo(attribute, cancellationToken).Symbol is IMethodSymbol attributeConstructor
                                && (MatchesTarget(attributeConstructor, identity)
                                    || target is INamedTypeSymbol attributeType
                                    && SymbolEqualityComparer.Default.Equals(attributeConstructor.ContainingType, attributeType)))
                                AddWorkspaceHit(hitList, attribute.Name.GetLocation(), "call", attribute.Name.ToString(),
                                    Enclosing(compilation, attribute.Name.GetLocation()), projectName);
                            break;
                        case SimpleNameSyntax name when name.Parent is not AttributeSyntax && documentNames.Contains(name.Identifier.ValueText):
                            var info = model.GetSymbolInfo(name, cancellationToken);
                            var found = info.Symbol;
                            if (found is null || !MatchesTarget(found, identity))
                                break;
                            var kind = IsCallSiteFor(name, target) ? "call"
                                : target is ITypeSymbol or INamespaceSymbol ? "type"
                                : "reference";
                            AddWorkspaceHit(hitList, name.GetLocation(), kind, name.ToString(),
                                Enclosing(compilation, name.GetLocation()), projectName);
                            break;
                        case ObjectCreationExpressionSyntax creation when target is IMethodSymbol { MethodKind: MethodKind.Constructor }:
                            if (model.GetSymbolInfo(creation, cancellationToken).Symbol is IMethodSymbol creationConstructor
                                && MatchesTarget(creationConstructor, identity))
                                AddWorkspaceHit(hitList, creation.Type.GetLocation(), "call", creation.Type.ToString(),
                                    Enclosing(compilation, creation.Type.GetLocation()), projectName);
                            break;
                        case ImplicitObjectCreationExpressionSyntax implicitCreation when target is IMethodSymbol { MethodKind: MethodKind.Constructor }:
                            if (model.GetSymbolInfo(implicitCreation, cancellationToken).Symbol is IMethodSymbol implicitConstructor
                                && MatchesTarget(implicitConstructor, identity))
                                AddWorkspaceHit(hitList, implicitCreation.NewKeyword.GetLocation(), "call", "new()",
                                    Enclosing(compilation, implicitCreation.NewKeyword.GetLocation()), projectName);
                            break;
                        case ConstructorInitializerSyntax initializer when target is IMethodSymbol { MethodKind: MethodKind.Constructor }:
                            if (model.GetSymbolInfo(initializer, cancellationToken).Symbol is IMethodSymbol initializerConstructor
                                && MatchesTarget(initializerConstructor, identity))
                                AddWorkspaceHit(hitList, initializer.ThisOrBaseKeyword.GetLocation(), "call",
                                    initializer.ThisOrBaseKeyword.ValueText,
                                    Enclosing(compilation, initializer.ThisOrBaseKeyword.GetLocation()), projectName);
                            break;
                        case ElementAccessExpressionSyntax element when target is IPropertySymbol { Parameters.IsEmpty: false }:
                            if (model.GetSymbolInfo(element, cancellationToken).Symbol is IPropertySymbol indexer
                                && MatchesTarget(indexer, identity))
                                AddWorkspaceHit(hitList, element.ArgumentList.GetLocation(), "call", "[]",
                                    Enclosing(compilation, element.ArgumentList.GetLocation()), projectName);
                            break;
                        case BinaryExpressionSyntax binary when target is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator }:
                            if (model.GetSymbolInfo(binary, cancellationToken).Symbol is IMethodSymbol binaryOperator
                                && MatchesTarget(binaryOperator, identity))
                                AddWorkspaceHit(hitList, binary.OperatorToken.GetLocation(), "call", binary.OperatorToken.Text,
                                    Enclosing(compilation, binary.OperatorToken.GetLocation()), projectName);
                            break;
                        case PrefixUnaryExpressionSyntax prefix when target is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator }:
                            if (model.GetSymbolInfo(prefix, cancellationToken).Symbol is IMethodSymbol unaryOperator
                                && MatchesTarget(unaryOperator, identity))
                                AddWorkspaceHit(hitList, prefix.OperatorToken.GetLocation(), "call", prefix.OperatorToken.Text,
                                    Enclosing(compilation, prefix.OperatorToken.GetLocation()), projectName);
                            break;
                        case PostfixUnaryExpressionSyntax postfix when target is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator }:
                            if (model.GetSymbolInfo(postfix, cancellationToken).Symbol is IMethodSymbol postfixOperator
                                && MatchesTarget(postfixOperator, identity))
                                AddWorkspaceHit(hitList, postfix.OperatorToken.GetLocation(), "call", postfix.OperatorToken.Text,
                                    Enclosing(compilation, postfix.OperatorToken.GetLocation()), projectName);
                            break;
                        case CastExpressionSyntax cast when target is IMethodSymbol { MethodKind: MethodKind.Conversion }:
                            if (model.GetSymbolInfo(cast, cancellationToken).Symbol is IMethodSymbol conversion
                                && MatchesTarget(conversion, identity))
                                AddWorkspaceHit(hitList, cast.Type.GetLocation(), "call", cast.Type.ToString(),
                                    Enclosing(compilation, cast.Type.GetLocation()), projectName);
                            break;
                    }
                }
            }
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
        return new CSharpReferenceAnswer(query, target.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
            target.Kind.ToString(), ordered) {
            Status = "resolved",
            DeclaringProject = declaringProject,
            DependentProjects = declaringProject is null || metadataTarget ? [] : DependentClosure(declaringProject)
                .Where(name => !string.Equals(name, declaringProject, StringComparison.Ordinal))
                .Order(StringComparer.Ordinal).ToList(),
            Coverage = Coverage(),
        };

        string? Enclosing(Compilation compilation, Location location) =>
            CSharpReviewQueries.EnclosingMember(compilation, location);

        static bool IsCallSiteFor(SimpleNameSyntax name, ISymbol target) =>
            CSharpReviewQueries.IsCallSite(name, target);
    }

    private static List<string> DeclarationTokens(string query) {
        var segment = query.Contains('.') ? query[(query.LastIndexOf('.') + 1)..] : query;
        var tokens = Regex.Matches(segment, "[A-Za-z_][A-Za-z0-9_]*")
            .Select(static match => match.Value)
            .Where(static token => !_keywords.Contains(token))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (tokens.Count == 0)
            tokens = [.. Regex.Matches(query, "[A-Za-z_][A-Za-z0-9_]*").Select(static match => match.Value)
                .Distinct(StringComparer.Ordinal)];
        return tokens;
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
            if (!MayDeclare(node))
                continue;
            if ((CSharpReviewQueries.DeclaredName(node) ?? CSharpReviewQueries.DeclarationSyntaxName(node)) is { } declared
                && !CSharpReviewQueries.MayMatchName(declared, query))
                continue;
            return true;
        }
        return false;
    }

    private static bool MayDeclare(SyntaxNode node) => node is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax
        or MethodDeclarationSyntax or ConstructorDeclarationSyntax or DestructorDeclarationSyntax
        or PropertyDeclarationSyntax or IndexerDeclarationSyntax or EventDeclarationSyntax
        or OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax or EnumMemberDeclarationSyntax
        or LocalFunctionStatementSyntax or ParameterSyntax or VariableDeclaratorSyntax
        or SingleVariableDesignationSyntax or ForEachStatementSyntax;

    private (List<ISymbol> Matches, List<string> Projects, IReadOnlyList<string> Candidates) ResolveSourceSymbol(
        string query, CancellationToken cancellationToken) {
        var matches = new List<ISymbol>();
        var matchedProjects = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var tokens = DeclarationTokens(query);
        foreach (var project in _projects) {
            cancellationToken.ThrowIfCancellationRequested();
            var state = _states[project.Name];
            var matchingDocs = state.Documents.Where(document => ContainsAnyToken(document.Text, tokens)).ToList();
            if (matchingDocs.Count == 0)
                continue;
            var candidateTrees = new List<SyntaxTree>();
            foreach (var document in matchingDocs) {
                cancellationToken.ThrowIfCancellationRequested();
                var tree = state.TreeByFile.TryGetValue(document.File, out var parsed)
                    ? parsed
                    : ParseDocument(state, document, cancellationToken) ? state.TreeByFile[document.File] : null;
                if (tree is not null && HasCandidateDeclaration(tree, query, cancellationToken))
                    candidateTrees.Add(tree);
            }
            if (candidateTrees.Count == 0)
                continue;
            var compilation = GetCompilation(project.Name, cancellationToken);
            foreach (var candidateTree in candidateTrees) {
                cancellationToken.ThrowIfCancellationRequested();
                if (!state.TreeByFile.TryGetValue(candidateTree.FilePath, out var tree) || tree is null)
                    continue;
                SemanticModel? model = null;
                foreach (var node in tree.GetRoot(cancellationToken).DescendantNodes()) {
                    if ((CSharpReviewQueries.DeclaredName(node) ?? CSharpReviewQueries.DeclarationSyntaxName(node)) is { } declared
                        && !CSharpReviewQueries.MayMatchName(declared, query))
                        continue;
                    if (!MayDeclare(node))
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
        IReadOnlyList<string> candidates = [];
        if (matches.Count == 0 && query.Contains('.')) {
            var pool = new List<ISymbol>();
            var poolSeen = new HashSet<string>(StringComparer.Ordinal);
            var poolTokens = Regex.Matches(query, "[A-Za-z_][A-Za-z0-9_]*")
                .Select(static match => match.Value).Where(static token => !_keywords.Contains(token))
                .Distinct(StringComparer.Ordinal).ToList();
            foreach (var project in _projects) {
                cancellationToken.ThrowIfCancellationRequested();
                var state = _states[project.Name];
                if (!state.Documents.Any(document => ContainsAnyToken(document.Text, poolTokens)))
                    continue;
                var compilation = GetCompilation(project.Name, cancellationToken);
                var trees = MatchingDocuments(state, document => ContainsAnyToken(document.Text, poolTokens), cancellationToken);
                if (trees.Count == 0)
                    continue;
                foreach (var tree in trees) {
                    var model = compilation.GetSemanticModel(tree);
                    foreach (var node in tree.GetRoot(cancellationToken).DescendantNodes()) {
                        if (!MayDeclare(node))
                            continue;
                        foreach (var symbol in CSharpReviewQueries.DeclaredSymbols(node, model, cancellationToken)) {
                            if (symbol is not null && poolSeen.Add(SymbolIdentity(symbol)))
                                pool.Add(symbol);
                        }
                    }
                }
            }
            candidates = CSharpReviewQueries.MissingSymbolCandidates(query, pool);
        }
        return (matches, matchedProjects, candidates);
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

    private (List<ISymbol> Matches, string? Project) ResolveMetadataSymbol(string query) {
        foreach (var candidateProject in _projects) {
            var compilation = GetCompilation(candidateProject.Name);
            var metadataMatches = new List<ISymbol>();
            var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var reference in compilation.References) {
                if (compilation.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol assembly)
                    CSharpReviewQueries.CollectMetadataSymbols(assembly.GlobalNamespace, seen, metadataMatches);
            }
            var matches = metadataMatches.Where(symbol => CSharpReviewQueries.MayMatch(symbol, query) && CSharpReviewQueries.Matches(symbol, query))
                .GroupBy(SymbolIdentity, StringComparer.Ordinal).Select(static group => group.First()).ToList();
            if (matches.Count > 0)
                return (matches, null);
        }
        return ([], null);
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
            var references = new List<MetadataReference>(state.ExternalReferences);
            foreach (var referencedName in state.Project.ProjectReferences) {
                if (!string.Equals(referencedName, projectName, StringComparison.Ordinal)
                    && _byName.ContainsKey(referencedName))
                    references.Add(GetCompilation(referencedName, cancellationToken).ToMetadataReference());
            }
            var outputKind = OutputKindFor(state);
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
        project.Name.Replace('/', '_').Replace('\\', '_') is { Length: > 0 } name ? name : "Workspace";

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
        foreach (var document in state.Documents) {
            var aliases = new List<(string Alias, string Target)>();
            foreach (Match match in Regex.Matches(document.Text,
                @"\busing\s+(?<alias>@?[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<target>[^;]+);")) {
                var alias = match.Groups["alias"].Value;
                aliases.Add((alias.StartsWith('@') ? alias[1..] : alias, match.Groups["target"].Value));
            }
            if (aliases.Count > 0)
                perDocument[document.File] = aliases;
        }
        var globalAliases = new List<(string Alias, string Target)>();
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
        List<CSharpReferenceHit> hits, Location location, string kind, string text, string? member, string? project) {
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

    private IReadOnlyList<CoverageLedgerEntry> Coverage() => new CoverageLedger(_coverage).Entries;

    public void Dispose() {
        _referenceByPath.Clear();
    }
}
