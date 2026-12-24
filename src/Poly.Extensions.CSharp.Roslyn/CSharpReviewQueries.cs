using System.Text;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

using Poly.Extensions.Ingestion;

namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>One declared symbol in a C# package, positioned in its source document.</summary>
public sealed record CSharpOutlineItem(
    string File,
    int Line,
    int Column,
    int EndLine,
    int EndColumn,
    string Kind,
    string Name,
    string Signature,
    string? Container);

/// <summary>One occurrence of a searched symbol: a declaration, a reference, a call or a type reference.</summary>
public sealed record CSharpReferenceHit(
    string File,
    int Line,
    int Column,
    int EndLine,
    int EndColumn,
    string Kind,
    string Text,
    string? Member);

/// <summary>The target symbol a reference query resolved and every occurrence it found.</summary>
public sealed record CSharpReferenceAnswer(
    string Query,
    string Symbol,
    string SymbolKind,
    IReadOnlyList<CSharpReferenceHit> References);

/// <summary>
/// Read-only symbol outline and reference queries over a C# package. It reads the same
/// <see cref="SourcePackageRequest"/> and compilation options as <see cref="RoslynCSharpFrontEnd"/>,
/// using Roslyn's own parser, binder and semantic model rather than a second C# pass.
/// </summary>
public static class CSharpReviewQueries {
    private static readonly SymbolDisplayFormat TypeDisplay = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers
            | SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    private static readonly SymbolDisplayFormat MemberDisplay = TypeDisplay
        .WithMemberOptions(SymbolDisplayMemberOptions.IncludeContainingType
            | SymbolDisplayMemberOptions.IncludeType
            | SymbolDisplayMemberOptions.IncludeParameters
            | SymbolDisplayMemberOptions.IncludeExplicitInterface)
        .WithParameterOptions(SymbolDisplayParameterOptions.IncludeType
            | SymbolDisplayParameterOptions.IncludeName
            | SymbolDisplayParameterOptions.IncludeDefaultValue
            | SymbolDisplayParameterOptions.IncludeParamsRefOut);

    /// <summary>Every type, member, stage and namespace declaration in path order, then source order.</summary>
    public static IReadOnlyList<CSharpOutlineItem> Outline(SourcePackageRequest request, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(request);
        var (compilation, trees, metadata) = Compile(request, cancellationToken);
        try {
            var items = new List<CSharpOutlineItem>();
            foreach (var tree in trees) {
                cancellationToken.ThrowIfCancellationRequested();
                var model = compilation.GetSemanticModel(tree);
                var root = tree.GetRoot(cancellationToken);
                foreach (var node in root.DescendantNodes()) {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var item in OutlineNode(node, model, tree.FilePath, cancellationToken))
                        items.Add(item);
                }
            }
            return items;
        }
        finally {
            foreach (var item in metadata)
                item.Dispose();
        }
    }

    /// <summary>
    /// Finds every occurrence of <paramref name="symbol"/> (a name, qualified member or full display
    /// string). A missing symbol throws <see cref="KeyNotFoundException"/>; an ambiguous one throws
    /// <see cref="InvalidOperationException"/> naming its candidates.
    /// </summary>
    public static CSharpReferenceAnswer References(
        SourcePackageRequest request, string symbol, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        var (compilation, trees, metadata) = Compile(request, cancellationToken);
        try {
            var target = ResolveSymbol(compilation, trees, symbol.Trim(), cancellationToken);
            var hits = new List<CSharpReferenceHit>();
            foreach (var declaration in target.DeclaringSyntaxReferences) {
                cancellationToken.ThrowIfCancellationRequested();
                var location = declaration.GetSyntax(cancellationToken).GetLocation();
                AddHit(hits, location, "declaration", target.Name, EnclosingMember(compilation, location));
            }
            foreach (var tree in trees) {
                cancellationToken.ThrowIfCancellationRequested();
                var model = compilation.GetSemanticModel(tree);
                foreach (var name in tree.GetRoot(cancellationToken).DescendantNodes().OfType<SimpleNameSyntax>()) {
                    cancellationToken.ThrowIfCancellationRequested();
                    var info = model.GetSymbolInfo(name, cancellationToken);
                    var found = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
                    if (found is null || !SameSymbol(found, target))
                        continue;
                    var kind = IsCallSite(name, target) ? "call"
                        : target is ITypeSymbol or INamespaceSymbol ? "type"
                        : "reference";
                    AddHit(hits, name.GetLocation(), kind, name.ToString(), EnclosingMember(compilation, name.GetLocation()));
                }
            }
            var ordered = hits
                .GroupBy(static hit => (hit.File, hit.Line, hit.Column, hit.EndLine, hit.EndColumn, hit.Kind))
                .Select(static group => group.First())
                .OrderBy(static hit => hit.File, StringComparer.Ordinal)
                .ThenBy(static hit => hit.Line)
                .ThenBy(static hit => hit.Column)
                .ThenBy(static hit => hit.Kind, StringComparer.Ordinal)
                .ToList();
            return new(symbol, target.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), target.Kind.ToString(), ordered);
        }
        finally {
            foreach (var item in metadata)
                item.Dispose();
        }
    }

    private static IEnumerable<CSharpOutlineItem> OutlineNode(
        SyntaxNode node, SemanticModel model, string file, CancellationToken cancellationToken) {
        switch (node) {
            case BaseNamespaceDeclarationSyntax ns: {
                    var name = ns.Name.ToString();
                    yield return Item(node, file, "namespace", name, $"namespace {name}", null);
                    break;
                }
            case BaseTypeDeclarationSyntax type when model.GetDeclaredSymbol(type, cancellationToken) is INamedTypeSymbol symbol: {
                    var keyword = type switch {
                        RecordDeclarationSyntax record => record.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword)
                            ? "record struct" : "record",
                        ClassDeclarationSyntax => "class",
                        StructDeclarationSyntax => "struct",
                        InterfaceDeclarationSyntax => "interface",
                        EnumDeclarationSyntax => "enum",
                        _ => symbol.TypeKind.ToString().ToLowerInvariant(),
                    };
                    var signature = $"{keyword} {symbol.ToDisplayString(TypeDisplay)}";
                    var bases = new List<string>();
                    if (symbol.TypeKind == TypeKind.Class
                        && symbol.BaseType is { SpecialType: not SpecialType.System_Object } baseType
                        && baseType.SpecialType != SpecialType.System_ValueType)
                        bases.Add(baseType.ToDisplayString(TypeDisplay));
                    bases.AddRange(symbol.Interfaces.Select(@interface => @interface.ToDisplayString(TypeDisplay)));
                    if (bases.Count > 0)
                        signature += " : " + string.Join(", ", bases);
                    yield return Item(node, file, keyword, symbol.Name, signature, Container(symbol));
                    break;
                }
            case DelegateDeclarationSyntax @delegate when model.GetDeclaredSymbol(@delegate, cancellationToken) is INamedTypeSymbol symbol: {
                    var invoke = symbol.DelegateInvokeMethod;
                    var signature = $"delegate {invoke?.ReturnType.ToDisplayString(TypeDisplay)} {symbol.ToDisplayString(TypeDisplay)}"
                        + (invoke is null ? "" : $"({string.Join(", ", invoke.Parameters.Select(parameter => $"{parameter.Type.ToDisplayString(TypeDisplay)} {parameter.Name}"))})");
                    yield return Item(@delegate, file, "delegate", symbol.Name, signature, Container(symbol));
                    break;
                }
            case EnumMemberDeclarationSyntax member when model.GetDeclaredSymbol(member, cancellationToken) is IFieldSymbol symbol:
                yield return Item(member, file, "enum-member", symbol.Name, symbol.Name, Container(symbol));
                break;
            case MethodDeclarationSyntax method when model.GetDeclaredSymbol(method, cancellationToken) is IMethodSymbol symbol:
                yield return Item(method, file, "method", symbol.Name,
                    symbol.ToDisplayString(MemberDisplay), Container(symbol));
                break;
            case LocalFunctionStatementSyntax local when model.GetDeclaredSymbol(local, cancellationToken) is IMethodSymbol symbol:
                yield return Item(local, file, "local-function", symbol.Name,
                    symbol.ToDisplayString(MemberDisplay), Container(symbol));
                break;
            case ConstructorDeclarationSyntax constructor when model.GetDeclaredSymbol(constructor, cancellationToken) is IMethodSymbol symbol:
                yield return Item(constructor, file, "constructor", symbol.ContainingType?.Name ?? symbol.Name,
                    symbol.ToDisplayString(MemberDisplay), Container(symbol));
                break;
            case DestructorDeclarationSyntax destructor when model.GetDeclaredSymbol(destructor, cancellationToken) is IMethodSymbol symbol:
                yield return Item(destructor, file, "destructor", symbol.ContainingType?.Name ?? symbol.Name,
                    symbol.ToDisplayString(MemberDisplay), Container(symbol));
                break;
            case PropertyDeclarationSyntax property when model.GetDeclaredSymbol(property, cancellationToken) is IPropertySymbol symbol:
                yield return Item(property, file, "property", symbol.Name,
                    symbol.ToDisplayString(MemberDisplay), Container(symbol));
                break;
            case IndexerDeclarationSyntax indexer when model.GetDeclaredSymbol(indexer, cancellationToken) is IPropertySymbol symbol:
                yield return Item(indexer, file, "indexer", "this",
                    symbol.ToDisplayString(MemberDisplay), Container(symbol));
                break;
            case EventDeclarationSyntax @event when model.GetDeclaredSymbol(@event, cancellationToken) is IEventSymbol symbol:
                yield return Item(@event, file, "event", symbol.Name,
                    symbol.ToDisplayString(MemberDisplay), Container(symbol));
                break;
            case OperatorDeclarationSyntax @operator when model.GetDeclaredSymbol(@operator, cancellationToken) is IMethodSymbol symbol:
                yield return Item(@operator, file, "operator", symbol.Name,
                    symbol.ToDisplayString(MemberDisplay), Container(symbol));
                break;
            case ConversionOperatorDeclarationSyntax conversion when model.GetDeclaredSymbol(conversion, cancellationToken) is IMethodSymbol symbol:
                yield return Item(conversion, file, "operator", symbol.Name,
                    symbol.ToDisplayString(MemberDisplay), Container(symbol));
                break;
            case FieldDeclarationSyntax field:
                foreach (var variable in field.Declaration.Variables) {
                    if (model.GetDeclaredSymbol(variable, cancellationToken) is IFieldSymbol symbol)
                        yield return Item(variable, file, "field", symbol.Name,
                            symbol.ToDisplayString(MemberDisplay), Container(symbol));
                }
                break;
            case EventFieldDeclarationSyntax field:
                foreach (var variable in field.Declaration.Variables) {
                    if (model.GetDeclaredSymbol(variable, cancellationToken) is IEventSymbol symbol)
                        yield return Item(variable, file, "event", symbol.Name,
                            symbol.ToDisplayString(MemberDisplay), Container(symbol));
                }
                break;
        }
    }

    private static CSharpOutlineItem Item(
        SyntaxNode node, string file, string kind, string name, string signature, string? container) {
        var span = node.GetLocation().GetLineSpan();
        return new(
            file,
            span.StartLinePosition.Line + 1,
            span.StartLinePosition.Character + 1,
            span.EndLinePosition.Line + 1,
            span.EndLinePosition.Character + 1,
            kind,
            name,
            signature,
            container);
    }

    private static string? Container(ISymbol symbol) {
        if (symbol.ContainingType is { } containingType)
            return containingType.ToDisplayString(TypeDisplay);
        return symbol.ContainingNamespace is { IsGlobalNamespace: false } ns
            ? ns.ToDisplayString()
            : null;
    }

    private static ISymbol ResolveSymbol(
        CSharpCompilation compilation, IReadOnlyList<SyntaxTree> trees, string query, CancellationToken cancellationToken) {
        var candidates = new List<ISymbol>();
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var tree in trees) {
            var model = compilation.GetSemanticModel(tree);
            foreach (var node in tree.GetRoot(cancellationToken).DescendantNodes()) {
                var symbols = DeclaredSymbols(node, model, cancellationToken);
                foreach (var symbol in symbols) {
                    if (symbol is not null && seen.Add(symbol))
                        candidates.Add(symbol);
                }
            }
        }
        var matches = candidates.Where(symbol => Matches(symbol, query)).ToList();
        if (matches.Count == 0)
            throw new KeyNotFoundException($"symbol '{query}' was not found in the package.");
        if (matches.Count > 1) {
            var names = string.Join(", ", matches.Select(static symbol =>
                symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)).Order(StringComparer.Ordinal));
            throw new InvalidOperationException($"symbol '{query}' is ambiguous: {names}. Use a qualified name or signature.");
        }
        return matches[0];
    }

    private static IEnumerable<ISymbol?> DeclaredSymbols(SyntaxNode node, SemanticModel model, CancellationToken cancellationToken) {
        switch (node) {
            case BaseTypeDeclarationSyntax or DelegateDeclarationSyntax or MethodDeclarationSyntax
                or ConstructorDeclarationSyntax or DestructorDeclarationSyntax or PropertyDeclarationSyntax
                or IndexerDeclarationSyntax or EventDeclarationSyntax or OperatorDeclarationSyntax
                or ConversionOperatorDeclarationSyntax or EnumMemberDeclarationSyntax or LocalFunctionStatementSyntax
                or ParameterSyntax or VariableDeclaratorSyntax or SingleVariableDesignationSyntax
                or ForEachStatementSyntax:
                yield return model.GetDeclaredSymbol(node, cancellationToken);
                break;
        }
    }

    private static bool Matches(ISymbol symbol, string query) {
        var forms = new List<string> {
            symbol.Name,
            symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
            symbol.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat),
            symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
        };
        if (symbol.ContainingType is { } type)
            forms.Add($"{type.Name}.{symbol.Name}");
        if (symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } && symbol.ContainingType is { } owner)
            forms.Add(owner.Name);
        foreach (var form in forms) {
            if (string.Equals(form, query, StringComparison.Ordinal))
                return true;
            if (query.Contains('.') && form.EndsWith("." + query, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool SameSymbol(ISymbol left, ISymbol right) =>
        SymbolEqualityComparer.Default.Equals(left.OriginalDefinition, right.OriginalDefinition);

    private static bool IsCallSite(SimpleNameSyntax name, ISymbol target) {
        if (target is not IMethodSymbol)
            return false;
        SyntaxNode? parent = name.Parent;
        if (parent is MemberAccessExpressionSyntax access && ReferenceEquals(access.Name, name))
            parent = access.Parent;
        else if (parent is MemberBindingExpressionSyntax binding && ReferenceEquals(binding.Name, name))
            parent = binding.Parent;
        return parent is InvocationExpressionSyntax;
    }

    private static string? EnclosingMember(Compilation compilation, Location location) {
        if (location.SourceTree is not { } tree)
            return null;
        var model = compilation.GetSemanticModel(tree);
        return model.GetEnclosingSymbol(location.SourceSpan.Start)?.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat);
    }

    private static void AddHit(
        List<CSharpReferenceHit> hits, Location location, string kind, string text, string? member) {
        if (!location.IsInSource || location.SourceTree is not { } tree)
            return;
        var span = location.GetLineSpan();
        hits.Add(new(
            tree.FilePath,
            span.StartLinePosition.Line + 1,
            span.StartLinePosition.Character + 1,
            span.EndLinePosition.Line + 1,
            span.EndLinePosition.Character + 1,
            kind,
            text,
            member));
    }

    private static (CSharpCompilation Compilation, IReadOnlyList<SyntaxTree> Trees, IReadOnlyList<AssemblyMetadata> Metadata)
        Compile(SourcePackageRequest request, CancellationToken cancellationToken) {
        var settings = CompilationSettings.Read(request);
        var trees = new List<SyntaxTree>();
        foreach (var path in request.Documents) {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = request.Contents.TryGetValue(path, out var content)
                ? Encoding.UTF8.GetBytes(content)
                : File.ReadAllBytes(Path.Combine(request.Root, path));
            trees.Add(CSharpSyntaxTree.ParseText(SourceText.From(bytes, bytes.Length), settings.Parse, path, cancellationToken));
        }
        var metadata = new List<AssemblyMetadata>();
        try {
            foreach (var path in request.References) {
                cancellationToken.ThrowIfCancellationRequested();
                metadata.Add(AssemblyMetadata.CreateFromImage(File.ReadAllBytes(path)));
            }
            var references = metadata.Select(static item => item.GetReference()).ToList();
            var output = settings.OutputKind ?? (trees.Any(tree =>
                    ((CompilationUnitSyntax)tree.GetRoot(cancellationToken)).Members.Any(static member => member is GlobalStatementSyntax))
                ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary);
            IEnumerable<SyntaxTree> sources = settings.GlobalUsings.Length == 0
                ? trees
                : [.. trees, CSharpSyntaxTree.ParseText(settings.GlobalUsings, settings.Parse, cancellationToken: cancellationToken)];
            var compilation = CSharpCompilation.Create(
                request.Id.Replace('/', '_').Replace('\\', '_').Replace(':', '_').Trim(),
                sources,
                references,
                new CSharpCompilationOptions(output, allowUnsafe: true, nullableContextOptions: settings.Nullable));
            return (compilation, trees, metadata);
        }
        catch {
            foreach (var item in metadata)
                item.Dispose();
            throw;
        }
    }
}
