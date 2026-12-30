using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

using Poly.Extensions.Ingestion;

using ExecutionStack = Poly.AbstractSyntax.Analysis.ExecutionStack;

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
    string? Member) {
    /// <summary>The workspace project that owns this occurrence, when the query spans projects.</summary>
    public string? Project { get; init; }
}

/// <summary>The target symbol a reference query resolved and every occurrence it found.</summary>
public sealed record CSharpReferenceAnswer(
    string Query,
    string Symbol,
    string SymbolKind,
    IReadOnlyList<CSharpReferenceHit> References) {
    /// <summary><c>resolved</c>, <c>ambiguous</c> or <c>notFound</c> for a workspace query.</summary>
    public string Status { get; init; } = "resolved";

    /// <summary>Nearby or ambiguous symbol displays when <see cref="Status"/> is not <c>resolved</c>.</summary>
    public IReadOnlyList<string> Candidates { get; init; } = [];

    /// <summary>The project that declares the symbol, when it is declared in workspace source.</summary>
    public string? DeclaringProject { get; init; }

    /// <summary>Projects that can depend on the declaring project, transitively.</summary>
    public IReadOnlyList<string> DependentProjects { get; init; } = [];

    /// <summary>What the workspace query could not read or resolve.</summary>
    public IReadOnlyList<CoverageLedgerEntry> Coverage { get; init; } = [];
}

/// <summary>A reference query named no symbol in the package, with ranked display candidates when the query was qualified.</summary>
public sealed class SymbolNotFoundException : KeyNotFoundException {
    public SymbolNotFoundException(string query, IReadOnlyList<string> candidates)
        : base(BuildMessage(query, candidates)) {
        Query = query;
        Candidates = candidates;
    }

    /// <summary>The symbol query that matched nothing.</summary>
    public string Query { get; }

    /// <summary>Ranked symbol displays near the query; empty for a bare unqualified name or no near match.</summary>
    public IReadOnlyList<string> Candidates { get; }

    private static string BuildMessage(string query, IReadOnlyList<string> candidates) {
        const string message = "was not found in the package.";
        return candidates.Count == 0
            ? $"symbol '{query}' {message}"
            : $"symbol '{query}' {message} Did you mean: {string.Join(", ", candidates)}?";
    }
}

/// <summary>A symbol query matched more than one symbol; <see cref="Candidates"/> carries the displays as data.</summary>
public sealed class AmbiguousSymbolException : InvalidOperationException {
    public AmbiguousSymbolException(string query, IReadOnlyList<string> candidates)
        : base(BuildMessage(query, candidates)) {
        Query = query;
        Candidates = candidates;
    }

    /// <summary>The symbol query that matched more than one symbol.</summary>
    public string Query { get; }

    /// <summary>The matching symbol displays, in ordinal order.</summary>
    public IReadOnlyList<string> Candidates { get; }

    private static string BuildMessage(string query, IReadOnlyList<string> candidates) =>
        $"symbol '{query}' is ambiguous: {string.Join(", ", candidates)}. Use a qualified name or signature.";
}

/// <summary>
/// Read-only symbol outline and reference queries over a C# package. It reads the same
/// <see cref="SourcePackageRequest"/> and compilation options as <see cref="RoslynCSharpFrontEnd"/>,
/// using Roslyn's own parser, binder and semantic model rather than a second C# pass.
/// </summary>
public static partial class CSharpReviewQueries {
    internal static readonly SymbolDisplayFormat TypeDisplay = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers
            | SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    internal static readonly SymbolDisplayFormat QualifiedTypeDisplay = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    internal static readonly SymbolDisplayFormat MemberDisplay = TypeDisplay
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
        return ExecutionStack.RunOnParseStack(() => OutlineCore(request, cancellationToken));
    }

    private static IReadOnlyList<CSharpOutlineItem> OutlineCore(SourcePackageRequest request, CancellationToken cancellationToken) {
        var (compilation, trees, metadata, ledger) = Compile(request, cancellationToken);
        try {
            FailIfUnreadable(request, ledger);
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
    /// string). A missing symbol throws <see cref="SymbolNotFoundException"/>; an ambiguous one throws
    /// <see cref="InvalidOperationException"/> naming its candidates.
    /// </summary>
    public static CSharpReferenceAnswer References(
        SourcePackageRequest request, string symbol, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        return ExecutionStack.RunOnParseStack(() => ReferencesCore(request, symbol, cancellationToken));
    }

    private static CSharpReferenceAnswer ReferencesCore(
        SourcePackageRequest request, string symbol, CancellationToken cancellationToken) {
        var (compilation, trees, metadata, ledger) = Compile(request, cancellationToken);
        try {
            FailIfUnreadable(request, ledger);
            var target = ResolveSymbol(compilation, trees, symbol.Trim(), request, cancellationToken);
            var hits = new List<CSharpReferenceHit>();
            var names = BindableNames(target, trees, cancellationToken);
            if (target.DeclaringSyntaxReferences.IsEmpty)
                hits.Add(new(MetadataFileName(target, request), 0, 0, 0, 0, "declaration (metadata)", target.Name, null));
            foreach (var declaration in target.DeclaringSyntaxReferences) {
                cancellationToken.ThrowIfCancellationRequested();
                var syntax = declaration.GetSyntax(cancellationToken);
                var location = syntax.GetLocation();
                AddHit(hits, location, "declaration", target.Name, EnclosingMember(compilation, location));
                if (DeclarationWriteLocation(syntax, target) is { } writeLocation)
                    AddHit(hits, writeLocation, "write", target.Name, EnclosingMember(compilation, writeLocation));
            }
            foreach (var tree in trees) {
                cancellationToken.ThrowIfCancellationRequested();
                if (!MayContainName(tree, names, cancellationToken))
                    continue;
                var model = compilation.GetSemanticModel(tree);
                foreach (var node in tree.GetRoot(cancellationToken).DescendantNodes()) {
                    cancellationToken.ThrowIfCancellationRequested();
                    switch (node) {
                        case AttributeSyntax attribute:
                            if (model.GetSymbolInfo(attribute, cancellationToken).Symbol is IMethodSymbol attributeConstructor
                                && (SameSymbol(attributeConstructor, target)
                                    || target is INamedTypeSymbol attributeType
                                    && SymbolEqualityComparer.Default.Equals(attributeConstructor.ContainingType, attributeType)))
                                AddHit(hits, attribute.Name.GetLocation(), "call", attribute.Name.ToString(),
                                    EnclosingMember(compilation, attribute.Name.GetLocation()));
                            break;
                        case SimpleNameSyntax name when name.Parent is not AttributeSyntax && names.Contains(name.Identifier.ValueText):
                            var info = model.GetSymbolInfo(name, cancellationToken);
                            var found = info.Symbol;
                            if (found is null || !SameSymbol(found, target))
                                break;
                            var kind = IsCallSite(name, target) ? "call"
                                : IsWriteSite(name, target) ? "write"
                                : target is ITypeSymbol or INamespaceSymbol ? "type"
                                : "reference";
                            AddHit(hits, name.GetLocation(), kind, name.ToString(), EnclosingMember(compilation, name.GetLocation()));
                            break;
                        case ObjectCreationExpressionSyntax creation when target is IMethodSymbol { MethodKind: MethodKind.Constructor }:
                            if (model.GetSymbolInfo(creation, cancellationToken).Symbol is IMethodSymbol creationConstructor
                                && SameSymbol(creationConstructor, target))
                                AddHit(hits, creation.Type.GetLocation(), "call", creation.Type.ToString(),
                                    EnclosingMember(compilation, creation.Type.GetLocation()));
                            break;
                        case ImplicitObjectCreationExpressionSyntax implicitCreation when target is IMethodSymbol { MethodKind: MethodKind.Constructor }:
                            if (model.GetSymbolInfo(implicitCreation, cancellationToken).Symbol is IMethodSymbol implicitConstructor
                                && SameSymbol(implicitConstructor, target))
                                AddHit(hits, implicitCreation.NewKeyword.GetLocation(), "call", "new()",
                                    EnclosingMember(compilation, implicitCreation.NewKeyword.GetLocation()));
                            break;
                        case ConstructorInitializerSyntax initializer when target is IMethodSymbol { MethodKind: MethodKind.Constructor }:
                            if (model.GetSymbolInfo(initializer, cancellationToken).Symbol is IMethodSymbol initializerConstructor
                                && SameSymbol(initializerConstructor, target))
                                AddHit(hits, initializer.ThisOrBaseKeyword.GetLocation(), "call",
                                    initializer.ThisOrBaseKeyword.ValueText, EnclosingMember(compilation, initializer.ThisOrBaseKeyword.GetLocation()));
                            break;
                        case ElementAccessExpressionSyntax element when target is IPropertySymbol { Parameters.IsEmpty: false }:
                            if (model.GetSymbolInfo(element, cancellationToken).Symbol is IPropertySymbol indexer
                                && SameSymbol(indexer, target))
                                AddHit(hits, element.ArgumentList.GetLocation(), "call", "[]",
                                    EnclosingMember(compilation, element.ArgumentList.GetLocation()));
                            break;
                        case BinaryExpressionSyntax binary when target is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator }:
                            if (model.GetSymbolInfo(binary, cancellationToken).Symbol is IMethodSymbol binaryOperator
                                && SameSymbol(binaryOperator, target))
                                AddHit(hits, binary.OperatorToken.GetLocation(), "call", binary.OperatorToken.Text,
                                    EnclosingMember(compilation, binary.OperatorToken.GetLocation()));
                            break;
                        case PrefixUnaryExpressionSyntax prefix when target is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator }:
                            if (model.GetSymbolInfo(prefix, cancellationToken).Symbol is IMethodSymbol unaryOperator
                                && SameSymbol(unaryOperator, target))
                                AddHit(hits, prefix.OperatorToken.GetLocation(), "call", prefix.OperatorToken.Text,
                                    EnclosingMember(compilation, prefix.OperatorToken.GetLocation()));
                            break;
                        case PostfixUnaryExpressionSyntax postfix when target is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator }:
                            if (model.GetSymbolInfo(postfix, cancellationToken).Symbol is IMethodSymbol postfixOperator
                                && SameSymbol(postfixOperator, target))
                                AddHit(hits, postfix.OperatorToken.GetLocation(), "call", postfix.OperatorToken.Text,
                                    EnclosingMember(compilation, postfix.OperatorToken.GetLocation()));
                            break;
                        case CastExpressionSyntax cast when target is IMethodSymbol { MethodKind: MethodKind.Conversion }:
                            if (model.GetSymbolInfo(cast, cancellationToken).Symbol is IMethodSymbol conversion
                                && SameSymbol(conversion, target))
                                AddHit(hits, cast.Type.GetLocation(), "call", cast.Type.ToString(),
                                    EnclosingMember(compilation, cast.Type.GetLocation()));
                            break;
                    }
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

    /// <summary>
    /// The identifier texts a simple name bound to <paramref name="target"/> can carry, so only those names are bound
    /// rather than every name in the package. A name binds to a symbol of its own spelling, with four exceptions kept
    /// here: a constructor's or type's name, an attribute type's name without the <c>Attribute</c> suffix, an alias
    /// (which binds to what it aliases), and the contextual keywords that bind to a type (<c>var</c>, <c>dynamic</c>,
    /// <c>nint</c>, <c>nuint</c>).
    /// </summary>
    internal static HashSet<string> BindableNames(ISymbol target, IReadOnlyList<SyntaxTree> trees, CancellationToken cancellationToken) {
        var names = new HashSet<string>(StringComparer.Ordinal) { target.Name };
        if (target is IMethodSymbol { MethodKind: MethodKind.Constructor, ContainingType: { } owner })
            AddTypeNames(names, owner);
        if (target is ITypeSymbol type)
            AddTypeNames(names, type);
        if (target is ITypeSymbol)
            names.UnionWith(["var", "dynamic", "nint", "nuint"]);
        foreach (var tree in trees) {
            cancellationToken.ThrowIfCancellationRequested();
            var usings = tree.GetRoot(cancellationToken)
                .DescendantNodes(static node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                .OfType<UsingDirectiveSyntax>();
            foreach (var directive in usings) {
                if (directive.Alias is { } alias)
                    names.Add(alias.Name.Identifier.ValueText);
            }
        }
        return names;
    }

    internal static void AddTypeNames(HashSet<string> names, ISymbol type) {
        names.Add(type.Name);
        if (type.Name.EndsWith("Attribute", StringComparison.Ordinal) && type.Name.Length > "Attribute".Length)
            names.Add(type.Name[..^"Attribute".Length]);
    }

    private static void FailIfUnreadable(SourcePackageRequest request, IReadOnlyList<CoverageLedgerEntry> ledger) {
        var failure = ledger.FirstOrDefault(static entry =>
            entry.Kind is CoverageEntryKind.DocumentNotRead or CoverageEntryKind.ReferenceUnresolved);
        if (failure is not null)
            throw new InvalidOperationException(
                $"{request.Id}: could not read {failure.Document ?? failure.Construct} ({failure.Code}).");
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
        CSharpCompilation compilation, IReadOnlyList<SyntaxTree> trees, string query, SourcePackageRequest request,
        CancellationToken cancellationToken) {
        var candidates = new List<ISymbol>();
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var tree in trees) {
            var model = compilation.GetSemanticModel(tree);
            foreach (var node in tree.GetRoot(cancellationToken).DescendantNodes()) {
                // A declaration's symbol binds its whole body: skip a declaration whose name cannot match.
                if (!MayNodeMatch(node, query))
                    continue;
                var symbols = DeclaredSymbols(node, model, cancellationToken);
                foreach (var symbol in symbols) {
                    if (symbol is not null && seen.Add(symbol))
                        candidates.Add(symbol);
                }
            }
        }
        // A parameter's minimally qualified form can end with its default value, so parameters are always compared in full.
        var matches = candidates.Where(symbol => (symbol is IParameterSymbol || MayMatch(symbol, query)) && Matches(symbol, query)).ToList();
        PreferSynthesizedProperties(matches);
        IReadOnlyList<ISymbol>? metadataCandidates = null;
        if (matches.Count == 0) {
            var lookup = LookupMetadataSymbols(compilation, query, cancellationToken);
            metadataCandidates = lookup.Candidates;
            matches = [.. lookup.Matches];
        }
        if (matches.Count == 0) {
            if (query.Contains('.')) {
                // The prefilters above skipped declarations that cannot match; unresolved qualified queries still
                // score every declared symbol so near-match hints stay complete.
                foreach (var tree in trees) {
                    cancellationToken.ThrowIfCancellationRequested();
                    var model = compilation.GetSemanticModel(tree);
                    foreach (var node in tree.GetRoot(cancellationToken).DescendantNodes()) {
                        var symbols = DeclaredSymbols(node, model, cancellationToken);
                        foreach (var symbol in symbols) {
                            if (symbol is not null && seen.Add(symbol))
                                candidates.Add(symbol);
                        }
                    }
                }
            }
            IEnumerable<ISymbol> pool = metadataCandidates is null ? candidates : candidates.Concat(metadataCandidates);
            throw new SymbolNotFoundException(query, MissingSymbolCandidates(query, pool));
        }
        if (CollapseTypeWithItsConstructors(matches) is { } type)
            return type;
        if (matches.Count > 1) {
            var ambiguousCandidates = matches.Select(static symbol =>
                symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)).Order(StringComparer.Ordinal).ToList();
            throw new AmbiguousSymbolException(query, ambiguousCandidates);
        }
        return matches[0];
    }

    internal sealed record MetadataLookup(IReadOnlyList<ISymbol> Matches, IReadOnlyList<ISymbol> Candidates);

    private static readonly Dictionary<string, SpecialType> SpecialTypeKeywords = new(StringComparer.Ordinal) {
        ["bool"] = SpecialType.System_Boolean,
        ["byte"] = SpecialType.System_Byte,
        ["sbyte"] = SpecialType.System_SByte,
        ["char"] = SpecialType.System_Char,
        ["decimal"] = SpecialType.System_Decimal,
        ["double"] = SpecialType.System_Double,
        ["float"] = SpecialType.System_Single,
        ["int"] = SpecialType.System_Int32,
        ["uint"] = SpecialType.System_UInt32,
        ["long"] = SpecialType.System_Int64,
        ["ulong"] = SpecialType.System_UInt64,
        ["short"] = SpecialType.System_Int16,
        ["ushort"] = SpecialType.System_UInt16,
        ["object"] = SpecialType.System_Object,
        ["string"] = SpecialType.System_String,
        ["void"] = SpecialType.System_Void,
    };

    /// <summary>
    /// Finds metadata symbols matching <paramref name="query"/> without materializing every symbol of every
    /// referenced assembly. A qualified type or nested-type name resolves directly through Roslyn's metadata type
    /// map; only a query whose type cannot be named directly walks the metadata namespaces, and that walk filters
    /// members by name before inspecting them. <see cref="MetadataLookup.Candidates"/> holds the members of the
    /// directly resolved candidate type so near-match hints never retain the whole reference closure.
    /// </summary>
    internal static MetadataLookup LookupMetadataSymbols(
        Compilation compilation, string query, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(compilation);
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var matches = new List<ISymbol>();
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var candidates = new List<ISymbol>();
        var candidateSeen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        void AddMatch(ISymbol symbol) {
            if (MayMatch(symbol, query) && Matches(symbol, query) && seen.Add(symbol))
                matches.Add(symbol);
        }
        void AddCandidate(ISymbol symbol) {
            if (candidateSeen.Add(symbol))
                candidates.Add(symbol);
        }

        var foundType = false;
        var memberName = QueryMemberName(query);
        var inspectAllMembers = query.Contains("this[", StringComparison.Ordinal)
            || query.Contains('[', StringComparison.Ordinal) && memberName is "this";
        void AddConstructors(INamedTypeSymbol type, bool @static) {
            if (@static) {
                foreach (var constructor in type.StaticConstructors)
                    AddMatch(constructor);
            }
            else {
                foreach (var constructor in type.InstanceConstructors)
                    AddMatch(constructor);
            }
        }
        void InspectType(INamedTypeSymbol type, string? memberName, bool allMembers = false) {
            foundType = true;
            AddMatch(type);
            AddCandidate(type);
            foreach (var member in type.GetMembers())
                AddCandidate(member);
            if (memberName is null)
                return;
            if (memberName is ".cctor" or "cctor")
                AddConstructors(type, @static: true);
            else if (memberName is ".ctor" or "ctor" || string.Equals(memberName, type.Name, StringComparison.Ordinal))
                AddConstructors(type, @static: false);
            if (allMembers) {
                foreach (var member in type.GetMembers())
                    AddMatch(member);
                foreach (var nested in type.GetTypeMembers())
                    AddMatch(nested);
                return;
            }
            foreach (var member in type.GetMembers(memberName))
                AddMatch(member);
            foreach (var nested in type.GetTypeMembers(memberName))
                AddMatch(nested);
        }

        if (SpecialTypeKeywords.TryGetValue(query, out var specialType)) {
            var symbol = compilation.GetSpecialType(specialType);
            if (symbol.TypeKind != TypeKind.Error)
                InspectType(symbol, null);
        }

        var openParen = TopLevelOpenParen(query);
        var head = openParen >= 0 ? query[..openParen] : query;
        var segments = SplitTopLevelSegments(head);
        if (segments.Count > 1 && !query.StartsWith('.')) {
            for (var typeCount = segments.Count; typeCount >= 1; typeCount--) {
                foreach (var metadataName in TypeMetadataNames(segments, typeCount)) {
                    foreach (var type in TypesByMetadataName(compilation, metadataName))
                        InspectType(type, memberName, inspectAllMembers);
                }
            }
        }

        var fallbackMemberName = memberName;
        if (!foundType && !StartsInKnownNamespace(compilation, query)) {
            fallbackMemberName ??= query;
            foreach (var reference in compilation.References) {
                cancellationToken.ThrowIfCancellationRequested();
                if (compilation.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol assembly)
                    VisitNamespace(assembly.GlobalNamespace);
            }
        }
        return new(matches, candidates);

        void VisitNamespace(INamespaceSymbol ns) {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var member in ns.GetMembers()) {
                cancellationToken.ThrowIfCancellationRequested();
                switch (member) {
                    case INamespaceSymbol child:
                        VisitNamespace(child);
                        break;
                    case INamedTypeSymbol type:
                        VisitType(type);
                        break;
                }
            }
        }

        void VisitType(INamedTypeSymbol type) {
            cancellationToken.ThrowIfCancellationRequested();
            AddMatch(type);
            if (fallbackMemberName is not null) {
                if (fallbackMemberName is ".cctor" or "cctor")
                    AddConstructors(type, @static: true);
                else if (fallbackMemberName is ".ctor" or "ctor" || string.Equals(fallbackMemberName, type.Name, StringComparison.Ordinal))
                    AddConstructors(type, @static: false);
                if (inspectAllMembers) {
                    foreach (var member in type.GetMembers())
                        AddMatch(member);
                }
                else {
                    foreach (var member in type.GetMembers(fallbackMemberName))
                        AddMatch(member);
                }
            }
            foreach (var nested in type.GetTypeMembers())
                VisitType(nested);
        }
    }

    /// <summary>
    /// True when a dotted query's leading identifier names a metadata namespace. A fully namespace-qualified
    /// query that missed the direct type lookup cannot be a shorthand member reference in some other namespace.
    /// </summary>
    private static bool StartsInKnownNamespace(Compilation compilation, string query) {
        var segments = SplitTopLevelSegments(query);
        if (segments.Count < 2)
            return false;
        var first = DecomposeSegment(segments[0]).Name;
        foreach (var child in compilation.GlobalNamespace.GetNamespaceMembers()) {
            if (string.Equals(child.Name, first, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static IReadOnlyList<string> SplitTopLevelSegments(string query) {
        var segments = new List<string>();
        var angle = 0;
        var paren = 0;
        var bracket = 0;
        var start = 0;
        for (var i = 0; i < query.Length; i++) {
            switch (query[i]) {
                case '<':
                    angle++;
                    break;
                case '>':
                    if (angle > 0)
                        angle--;
                    break;
                case '(':
                    paren++;
                    break;
                case ')':
                    if (paren > 0)
                        paren--;
                    break;
                case '[':
                    bracket++;
                    break;
                case ']':
                    if (bracket > 0)
                        bracket--;
                    break;
                case '.' when angle == 0 && paren == 0 && bracket == 0:
                    if (i > start)
                        segments.Add(query[start..i]);
                    start = i + 1;
                    break;
            }
        }
        if (start < query.Length)
            segments.Add(query[start..]);
        return segments;
    }

    private static (string Name, int Arity) DecomposeSegment(string segment) {
        var open = segment.IndexOf('<');
        if (open <= 0)
            return (segment, 0);
        var depth = 0;
        var arity = 1;
        var close = -1;
        for (var i = open; i < segment.Length; i++) {
            if (segment[i] == '<') {
                depth++;
            }
            else if (segment[i] == '>') {
                depth--;
                if (depth == 0) {
                    close = i;
                    break;
                }
            }
            else if (segment[i] == ',' && depth == 1) {
                arity++;
            }
        }
        return close > open ? (segment[..open], arity) : (segment, 0);
    }

    private static IEnumerable<string> TypeMetadataNames(IReadOnlyList<string> segments, int count) {
        var names = new string[count];
        for (var i = 0; i < count; i++) {
            var (name, arity) = DecomposeSegment(segments[i]);
            names[i] = arity > 0 ? $"{name}`{arity}" : name;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var typeStart = count - 1; typeStart >= 0; typeStart--) {
            var candidate = string.Join('.', names[..typeStart])
                + (typeStart > 0 ? "." : "")
                + string.Join('+', names[typeStart..]);
            if (seen.Add(candidate))
                yield return candidate;
        }
    }

    private static IEnumerable<INamedTypeSymbol> TypesByMetadataName(Compilation compilation, string name) {
        var direct = compilation.GetTypesByMetadataName(name);
        if (!direct.IsEmpty) {
            foreach (var type in direct)
                yield return type;
            yield break;
        }
        if (name.Contains('`'))
            yield break;
        for (var arity = 1; arity <= 32; arity++) {
            foreach (var type in compilation.GetTypesByMetadataName($"{name}`{arity}"))
                yield return type;
        }
    }

    private static int TopLevelOpenParen(string query) {
        var angle = 0;
        for (var i = 0; i < query.Length; i++) {
            switch (query[i]) {
                case '<':
                    angle++;
                    break;
                case '>':
                    if (angle > 0)
                        angle--;
                    break;
                case '(' when angle == 0:
                    return i;
            }
        }
        return -1;
    }

    private static string? QueryMemberName(string query) {
        if (query.EndsWith(".cctor", StringComparison.Ordinal))
            return ".cctor";
        if (query.EndsWith(".ctor", StringComparison.Ordinal))
            return ".ctor";
        var angle = 0;
        var paren = 0;
        var bracket = 0;
        var dot = -1;
        for (var i = 0; i < query.Length; i++) {
            switch (query[i]) {
                case '<':
                    angle++;
                    break;
                case '>':
                    if (angle > 0)
                        angle--;
                    break;
                case '(':
                    paren++;
                    break;
                case ')':
                    if (paren > 0)
                        paren--;
                    break;
                case '[':
                    bracket++;
                    break;
                case ']':
                    if (bracket > 0)
                        bracket--;
                    break;
                case '.' when angle == 0 && paren == 0 && bracket == 0:
                    dot = i;
                    break;
            }
        }
        if (dot < 0 || dot + 1 >= query.Length)
            return null;
        var segment = query[(dot + 1)..];
        var end = segment.IndexOfAny(['<', '(', '[']);
        if (end >= 0)
            segment = segment[..end];
        return segment.Length == 0 ? null : segment;
    }

    /// <summary>A bare type name means the type, not its own constructors; a constructor still needs its signature or a qualified owner.</summary>
    internal static INamedTypeSymbol? CollapseTypeWithItsConstructors(IReadOnlyList<ISymbol> matches) {
        INamedTypeSymbol? onlyType = null;
        foreach (var symbol in matches) {
            if (symbol is INamedTypeSymbol type) {
                if (onlyType is not null)
                    return null;
                onlyType = type;
            }
            else if (symbol is not IMethodSymbol { MethodKind: MethodKind.Constructor } constructor
                || constructor.ContainingType is not { } owner
                || (onlyType is not null && !SymbolEqualityComparer.Default.Equals(owner, onlyType))) {
                return null;
            }
        }
        if (onlyType is null)
            return null;
        foreach (var symbol in matches) {
            if (symbol is IMethodSymbol constructor
                && !SymbolEqualityComparer.Default.Equals(constructor.ContainingType, onlyType))
                return null;
        }
        return onlyType;
    }

    private static string MetadataFileName(ISymbol target, SourcePackageRequest request) {
        var assembly = target.ContainingAssembly?.Name;
        if (!string.IsNullOrEmpty(assembly)) {
            foreach (var path in request.References) {
                if (string.Equals(Path.GetFileNameWithoutExtension(path), assembly, StringComparison.OrdinalIgnoreCase))
                    return Path.GetFileName(path);
            }
            return assembly + ".dll";
        }
        return target.Name;
    }

    internal static bool MayDeclareNode(SyntaxNode node) => node is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax
        or MethodDeclarationSyntax or ConstructorDeclarationSyntax or DestructorDeclarationSyntax
        or PropertyDeclarationSyntax or IndexerDeclarationSyntax or EventDeclarationSyntax
        or OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax or EnumMemberDeclarationSyntax
        or LocalFunctionStatementSyntax or ParameterSyntax or VariableDeclaratorSyntax
        or SingleVariableDesignationSyntax or ForEachStatementSyntax;

    /// <summary>A syntax-only necessary condition for a declaration node to declare a symbol matching <paramref name="query"/>.</summary>
    internal static bool MayNodeMatch(SyntaxNode node, string query) {
        if (!MayDeclareNode(node))
            return false;
        if ((DeclaredName(node) ?? DeclarationSyntaxName(node)) is { } declared) {
            if (MayMatchName(declared, query))
                return true;
            return node switch {
                ConstructorDeclarationSyntax => query.Contains(".ctor", StringComparison.Ordinal)
                    || query.Contains(".cctor", StringComparison.Ordinal),
                DestructorDeclarationSyntax => query.Contains('~') || query.Contains("Finalize", StringComparison.Ordinal),
                _ => false,
            };
        }
        return node switch {
            IndexerDeclarationSyntax => true,
            OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax => true,
            ParameterSyntax parameter
                when query.Contains('=') || MayMatchName(parameter.Identifier.ValueText, query) => true,
            _ => false,
        };
    }

    internal static IEnumerable<ISymbol?> DeclaredSymbols(SyntaxNode node, SemanticModel model, CancellationToken cancellationToken) {
        switch (node) {
            case ParameterSyntax parameter:
                var parameterSymbol = model.GetDeclaredSymbol(node, cancellationToken);
                yield return parameterSymbol;
                if (SynthesizedRecordProperty(parameterSymbol) is { } property)
                    yield return property;
                yield break;
            case BaseTypeDeclarationSyntax or DelegateDeclarationSyntax or MethodDeclarationSyntax
                or ConstructorDeclarationSyntax or DestructorDeclarationSyntax or PropertyDeclarationSyntax
                or IndexerDeclarationSyntax or EventDeclarationSyntax or OperatorDeclarationSyntax
                or ConversionOperatorDeclarationSyntax or EnumMemberDeclarationSyntax or LocalFunctionStatementSyntax
                or VariableDeclaratorSyntax or SingleVariableDesignationSyntax
                or ForEachStatementSyntax:
                yield return model.GetDeclaredSymbol(node, cancellationToken);
                yield break;
        }

        static ISymbol? SynthesizedRecordProperty(ISymbol? symbol) {
            if (symbol is not IParameterSymbol parameter)
                return null;
            var owner = parameter.ContainingSymbol switch {
                INamedTypeSymbol type => type,
                IMethodSymbol method => method.ContainingType,
                _ => parameter.ContainingType,
            };
            if (owner is not { IsRecord: true })
                return null;
            return owner.GetMembers(parameter.Name).OfType<IPropertySymbol>().FirstOrDefault();
        }
    }

    /// <summary>A qualified record positional member resolves to the synthesized property, not its constructor parameter.</summary>
    internal static void PreferSynthesizedProperties(List<ISymbol> matches, List<string>? aligned = null) {
        if (!matches.Any(static symbol => symbol is IPropertySymbol))
            return;
        for (var index = matches.Count - 1; index >= 0; index--) {
            if (matches[index] is not IParameterSymbol parameter)
                continue;
            var shadowed = matches.Any(other => other is IPropertySymbol property
                && string.Equals(property.Name, parameter.Name, StringComparison.Ordinal)
                && SymbolEqualityComparer.Default.Equals(property.ContainingType,
                    parameter.ContainingSymbol is IMethodSymbol method ? method.ContainingType : parameter.ContainingType));
            if (!shadowed)
                continue;
            matches.RemoveAt(index);
            aligned?.RemoveAt(index);
        }
    }

    internal static string QualifiedName(ISymbol symbol) {
        if (symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor && constructor.ContainingType is { } owner)
            return $"{owner.ToDisplayString(QualifiedTypeDisplay)}.{owner.Name}";
        if (symbol.ContainingType is { } type)
            return $"{type.ToDisplayString(QualifiedTypeDisplay)}.{symbol.Name}";
        if (symbol.ContainingNamespace is { IsGlobalNamespace: false } ns)
            return $"{ns.ToDisplayString()}.{symbol.Name}";
        return symbol.Name;
    }

    internal static IReadOnlyList<string> MissingSymbolCandidates(
        string query, IEnumerable<ISymbol> candidates, IEnumerable<string>? extraDisplays = null) {
        if (!query.Contains('.'))
            return [];
        var segments = query.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0)
            return [];
        var lastName = segments[^1];
        var scored = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var symbol in candidates) {
            if (symbol is INamespaceSymbol)
                continue;
            var name = symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor
                ? constructor.ContainingType?.Name ?? symbol.Name
                : symbol.Name;
            Score(name, QualifiedName(symbol), symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat));
        }
        if (extraDisplays is not null) {
            foreach (var display in extraDisplays) {
                if (string.IsNullOrWhiteSpace(display))
                    continue;
                var head = display;
                var signature = head.IndexOfAny(['(', '[']);
                if (signature >= 0)
                    head = head[..signature];
                var name = head[(head.LastIndexOf('.') + 1)..];
                Score(name, head, display);
            }
        }
        if (scored.Count == 0)
            return [];
        return scored
            .OrderByDescending(static pair => pair.Value)
            .ThenBy(static pair => pair.Key, StringComparer.Ordinal)
            .Take(5)
            .Select(static pair => pair.Key)
            .ToList();

        void Score(string name, string qualifiedName, string display) {
            if (!CouldScoreCandidateName(name, lastName))
                return;
            var score = string.Equals(name, lastName, StringComparison.Ordinal) ? 100
                : string.Equals(name, lastName, StringComparison.OrdinalIgnoreCase) ? 80
                : lastName.Length >= 3 && name.Contains(lastName, StringComparison.OrdinalIgnoreCase) ? 30
                : 20;
            score += qualifiedName.Split('.', StringSplitOptions.RemoveEmptyEntries)
                .Count(segment => segments[..^1].Contains(segment, StringComparer.Ordinal)) * 10;
            if (!scored.TryGetValue(display, out var existing) || score > existing)
                scored[display] = score;
        }
    }

    /// <summary>True when a declaration with <paramref name="name"/> can score as a near-match suggestion for <paramref name="lastName"/>.</summary>
    internal static bool CouldScoreCandidateName(string name, string lastName) {
        if (name.Length == 0 || lastName.Length == 0)
            return false;
        if (string.Equals(name, lastName, StringComparison.Ordinal)
            || string.Equals(name, lastName, StringComparison.OrdinalIgnoreCase))
            return true;
        if (lastName.Length >= 3 && name.Contains(lastName, StringComparison.OrdinalIgnoreCase))
            return true;
        return name.Length >= 3 && lastName.Length >= 3
            && EditDistance(name, lastName) <= Math.Min(3, Math.Max(1, lastName.Length / 3));
    }

    private static int EditDistance(string left, string right) {
        left = left.ToLowerInvariant();
        right = right.ToLowerInvariant();
        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];
        for (var j = 0; j <= right.Length; j++)
            previous[j] = j;
        for (var i = 1; i <= left.Length; i++) {
            current[0] = i;
            for (var j = 1; j <= right.Length; j++) {
                var cost = left[i - 1] == right[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }
            (previous, current) = (current, previous);
        }
        return previous[right.Length];
    }
    /// <summary>
    /// A cheap necessary condition for <see cref="Matches"/> on any symbol but a parameter, so the display strings are
    /// built only for symbols that can match. Every form <see cref="Matches"/> compares for a namespace, type or member
    /// ends with the symbol's name (a constructor's: its own or its type's) or with <c>)</c>, <c>]</c>, <c>&gt;</c> or
    /// <c>?</c>, except a special type's, which is its keyword (<c>string</c>), so a special type is always compared.
    /// An explicit interface member's name is the full interface path, but its short display form uses the interface's
    /// simple name, so a dotted name is always compared too.
    /// </summary>
    internal static bool MayMatch(ISymbol symbol, string query) =>
        symbol is ITypeSymbol { SpecialType: not SpecialType.None }
        || symbol.Name.Contains('.')
        || MayMatchName(symbol.Name, query)
        || (symbol.MetadataName.Length > 0 && !string.Equals(symbol.MetadataName, symbol.Name, StringComparison.Ordinal)
            && MayMatchName(symbol.MetadataName, query))
        || symbol is IMethodSymbol { MethodKind: MethodKind.Constructor, ContainingType: { } owner } && MayMatchName(owner.Name, query);

    /// <summary>
    /// Whether a symbol named <paramref name="name"/>, whose every form ends with that name (after a dot, a space, an
    /// <c>@</c> or nothing) or with <c>)</c>, <c>]</c>, <c>&gt;</c> or <c>?</c>, can match <paramref name="query"/>. A
    /// query ending in one of those is always compared in full; otherwise the query is a form or a dot-separated suffix
    /// of one, so it is the name, ends with the name after one of those separators, or the name ends with a dot and the
    /// query.
    /// </summary>
    internal static bool MayMatchName(string name, string query) {
        if (name.Length == 0 || query is [.., ')' or ']' or '>' or '?'])
            return true;
        if (query.Length > name.Length)
            return query.EndsWith(name, StringComparison.Ordinal) && query[^(name.Length + 1)] is '.' or ' ' or '@'
                || name.EndsWith("." + query, StringComparison.Ordinal);
        return string.Equals(query, name, StringComparison.Ordinal) || name.EndsWith("." + query, StringComparison.Ordinal);
    }

    /// <summary>
    /// The name a field, local, local function or parameter declaration declares, when every form of its symbol ends with
    /// that name or with <c>)</c>; null for any other node, and for a parameter with a default value or attributes, whose
    /// minimally qualified form can end with the value (<c>int? t = null</c>).
    /// </summary>
    internal static string? DeclaredName(SyntaxNode node) => node switch {
        VariableDeclaratorSyntax variable => variable.Identifier.ValueText,
        SingleVariableDesignationSyntax designation => designation.Identifier.ValueText,
        ForEachStatementSyntax forEach => forEach.Identifier.ValueText,
        LocalFunctionStatementSyntax local => local.Identifier.ValueText,
        ParameterSyntax { Default: null, AttributeLists.Count: 0 } parameter => parameter.Identifier.ValueText,
        _ => null,
    };

    /// <summary>The identifier a type or member declaration carries, for a syntax-only necessary-condition skip.</summary>
    internal static string? DeclarationSyntaxName(SyntaxNode node) => node switch {
        BaseTypeDeclarationSyntax type => type.Identifier.ValueText,
        DelegateDeclarationSyntax @delegate => @delegate.Identifier.ValueText,
        MethodDeclarationSyntax method => method.Identifier.ValueText,
        ConstructorDeclarationSyntax constructor => constructor.Identifier.ValueText,
        DestructorDeclarationSyntax destructor => destructor.Identifier.ValueText,
        PropertyDeclarationSyntax property => property.Identifier.ValueText,
        EventDeclarationSyntax @event => @event.Identifier.ValueText,
        EnumMemberDeclarationSyntax member => member.Identifier.ValueText,
        _ => null,
    };

    internal static bool MayContainName(SyntaxTree tree, HashSet<string> names, CancellationToken cancellationToken) {
        var text = tree.GetText(cancellationToken).ToString();
        // Every file has var/dynamic; when the target also has a real name, only a file carrying that name can refer to it.
        var candidates = names.Count > 1
            ? names.Where(static name => name is not ("var" or "dynamic" or "nint" or "nuint"))
            : names;
        foreach (var name in candidates) {
            if (text.Contains(name, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    internal static bool Matches(ISymbol symbol, string query) {
        var forms = new List<string> {
            symbol.Name,
            symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
            symbol.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat),
            symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
        };
        if (symbol.ContainingType is { } type) {
            forms.Add($"{type.Name}.{symbol.Name}");
            if (symbol.MetadataName.Length > 0 && !string.Equals(symbol.MetadataName, symbol.Name, StringComparison.Ordinal)) {
                forms.Add(symbol.MetadataName);
                forms.Add($"{type.Name}.{symbol.MetadataName}");
                forms.Add($"{type.ToDisplayString(TypeDisplay)}.{symbol.MetadataName}");
                if (symbol.ContainingNamespace is { IsGlobalNamespace: false } metadataNamespace)
                    forms.Add($"{metadataNamespace.ToDisplayString()}.{type.Name}.{symbol.MetadataName}");
            }
        }
        if (symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor && constructor.ContainingType is { } owner) {
            forms.Add(owner.Name);
            forms.Add($"{owner.Name}.{owner.Name}");
            forms.Add($"{owner.ToDisplayString(TypeDisplay)}.{owner.Name}");
            var parameterTypes = string.Join(", ", constructor.Parameters.Select(parameter => parameter.Type.ToDisplayString(TypeDisplay)));
            forms.Add($"{owner.Name}({parameterTypes})");
            forms.Add($"{owner.ToDisplayString(TypeDisplay)}.{owner.Name}({parameterTypes})");
        }
        forms.Add(QualifiedName(symbol));
        foreach (var form in forms) {
            if (string.Equals(form, query, StringComparison.Ordinal))
                return true;
            if (query.Contains('.') && form.EndsWith("." + query, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    internal static bool SameSymbol(ISymbol left, ISymbol right) =>
        SymbolEqualityComparer.Default.Equals(Normalize(left), Normalize(right));

    internal static ISymbol Normalize(ISymbol symbol) {
        if (symbol is IMethodSymbol { ReducedFrom: { } reduced })
            symbol = reduced;
        return symbol.OriginalDefinition;
    }

    internal static bool IsCallSite(SimpleNameSyntax name, ISymbol target) {
        if (target is not IMethodSymbol)
            return false;
        SyntaxNode? parent = name.Parent;
        if (parent is MemberAccessExpressionSyntax access && ReferenceEquals(access.Name, name))
            parent = access.Parent;
        else if (parent is MemberBindingExpressionSyntax binding && ReferenceEquals(binding.Name, name))
            parent = binding.Parent;
        return parent is InvocationExpressionSyntax;
    }

    /// <summary>
    /// Whether a simple name bound to a field or property is a write site: the left side of an assignment
    /// (including compound, coalescing, object/with initializer and tuple assignment), an increment or decrement,
    /// or an <c>out</c>/<c>ref</c> argument.
    /// </summary>
    internal static bool IsWriteSite(SimpleNameSyntax name, ISymbol target) {
        if (target is not (IFieldSymbol or IPropertySymbol))
            return false;
        SyntaxNode expression = name;
        if (name.Parent is MemberAccessExpressionSyntax access && ReferenceEquals(access.Name, name))
            expression = access;
        else if (name.Parent is MemberBindingExpressionSyntax binding && ReferenceEquals(binding.Name, name))
            expression = binding;
        var current = expression;
        while (true) {
            if (current.Parent is AssignmentExpressionSyntax assignment && assignment.Left == current)
                return true;
            if (current.Parent is ArgumentSyntax { Parent: TupleExpressionSyntax tuple } tupleArgument
                && tupleArgument.Expression == current) {
                current = tuple;
                continue;
            }
            if (current.Parent is TupleExpressionSyntax parentTuple
                && parentTuple.Arguments.Any(item => item.Expression == current)) {
                current = parentTuple;
                continue;
            }
            if (current.Parent is ParenthesizedExpressionSyntax parenthesized && parenthesized.Expression == current) {
                current = parenthesized;
                continue;
            }
            break;
        }
        current = expression;
        while (current.Parent is ParenthesizedExpressionSyntax parenthesized && parenthesized.Expression == current)
            current = parenthesized;
        if (current.Parent is PrefixUnaryExpressionSyntax prefix && prefix.Operand == current
            && prefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression)
            return true;
        if (current.Parent is PostfixUnaryExpressionSyntax postfix && postfix.Operand == current
            && postfix.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression)
            return true;
        if (current.Parent is ArgumentSyntax argument && argument.Expression == current
            && argument.RefKindKeyword.Kind() is SyntaxKind.OutKeyword or SyntaxKind.RefKeyword)
            return true;
        return false;
    }

    /// <summary>The declaration's initializer, when a field or property declaration writes the field or property there.</summary>
    internal static Location? DeclarationWriteLocation(SyntaxNode declaration, ISymbol target) {
        if (target is not (IFieldSymbol or IPropertySymbol))
            return null;
        return declaration switch {
            VariableDeclaratorSyntax { Initializer: not null } variable => variable.Identifier.GetLocation(),
            PropertyDeclarationSyntax { Initializer: not null } property => property.Identifier.GetLocation(),
            _ => null,
        };
    }

    internal static string? EnclosingMember(Compilation compilation, Location location) {
        if (location.SourceTree is not { } tree)
            return null;
        var model = compilation.GetSemanticModel(tree);
        return model.GetEnclosingSymbol(location.SourceSpan.Start)?.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat);
    }

    internal static void AddHit(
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

    private static (CSharpCompilation Compilation, IReadOnlyList<SyntaxTree> Trees, IReadOnlyList<AssemblyMetadata> Metadata,
        IReadOnlyList<CoverageLedgerEntry> Ledger) Compile(SourcePackageRequest request, CancellationToken cancellationToken) {
        var loaded = RoslynPackageLoader.Load(request, cancellationToken);
        var compilation = RoslynPackageLoader.Compile(request, loaded.Trees, loaded.References, cancellationToken);
        return (compilation, loaded.Trees, loaded.References, loaded.Ledger);
    }
}
