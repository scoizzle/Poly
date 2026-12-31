using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

using Poly.AbstractSyntax;
using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.Semantics;

using ExecutionStack = Poly.AbstractSyntax.Analysis.ExecutionStack;

namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>
/// Reads a C# package with the C# compiler's own binder and states every conversion the compiler applies. The request's
/// references are paths of assembly files. Source that does not compile still gives facts, marked as uncertain, and the
/// ledger names whatever could not be read, bound or searched.
/// </summary>
public sealed class RoslynCSharpFrontEnd : ISourcePackageFrontEnd {
    /// <summary>The language version, as the compiler's <c>-langversion</c> spells it. Default: <c>preview</c>.</summary>
    public const string LangVersionOption = "LangVersion";
    /// <summary>Preprocessor symbols, separated by <c>;</c> or <c>,</c>.</summary>
    public const string DefineConstantsOption = "DefineConstants";
    /// <summary><c>enable</c> (the default), <c>disable</c>, <c>warnings</c> or <c>annotations</c>.</summary>
    public const string NullableOption = "Nullable";
    /// <summary>Global usings the project adds, separated by <c>;</c>: <c>System.Linq</c>, <c>static System.Math</c>,
    /// <c>X=System.Int32</c>.</summary>
    public const string GlobalUsingsOption = "GlobalUsings";
    /// <summary><c>true</c> to report the conversions the source writes too. Default: <c>false</c>.</summary>
    public const string IncludeExplicitOption = "IncludeExplicit";
    /// <summary><c>exe</c> or <c>library</c>. Default: <c>exe</c> when a document has top-level statements.</summary>
    public const string OutputKindOption = "OutputKind";
    /// <summary>Diagnostic IDs the compiler does not report, separated by <c>;</c>: numeric codes may omit <c>CS</c>.</summary>
    public const string NoWarnOption = "NoWarn";
    /// <summary><c>true</c> to treat every warning as an error. Default: <c>false</c>.</summary>
    public const string TreatWarningsAsErrorsOption = "TreatWarningsAsErrors";
    /// <summary>Diagnostic IDs reported as errors, separated by <c>;</c>.</summary>
    public const string WarningsAsErrorsOption = "WarningsAsErrors";
    /// <summary>Diagnostic IDs not reported as errors even when warnings are errors, separated by <c>;</c>.</summary>
    public const string WarningsNotAsErrorsOption = "WarningsNotAsErrors";
    /// <summary>Legacy MSBuild spelling of <see cref="TreatWarningsAsErrorsOption"/>.</summary>
    public const string WarnAsErrorOption = "WarnAsError";

    internal const string LanguageName = "csharp";

    private static readonly string Producer = "csharp-roslyn@" + typeof(CSharpCompilation).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    public string Language => LanguageName;

    public IngestResult Ingest(SourcePackageRequest request, CancellationToken cancellationToken = default) =>
        IngestCore(request, cancellationToken).Result;

    private (IngestResult Result, RoslynTreeReport Report) IngestCore(
        SourcePackageRequest request, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(request);
        // The compiler's parser and the shared analysis recurse; the parse stack keeps malformed and deeply nested source
        // from aborting the process instead of becoming a ledger entry.
        return ExecutionStack.RunOnParseStack(() => IngestOnParseStack(request, cancellationToken));
    }

    private static (IngestResult Result, RoslynTreeReport Report) IngestOnParseStack(
        SourcePackageRequest request, CancellationToken cancellationToken) {
        var settings = CompilationSettings.Read(request);
        var loaded = RoslynPackageLoader.Load(request, cancellationToken);
        var ledger = loaded.Ledger.ToList();
        var documents = loaded.Documents;
        var trees = loaded.Trees;
        var references = loaded.References;
        try {
            var compilation = RoslynPackageLoader.Compile(request, trees, references, cancellationToken);
            if (settings.SourceGeneratorAssemblies.Count > 0) {
                var generated = RoslynSourceGenerators.Run(compilation, settings, cancellationToken);
                compilation = generated.Compilation;
                ledger.AddRange(generated.Ledger);
            }
            var errors = AddErrors(compilation, trees.ToList(), ledger, settings.UnsupportedDocuments, cancellationToken);
            var membersWithErrors = errors.Members;
            var unresolvedMembersByDocument = errors.UnresolvedMembers
                .Where(static pair => pair.Value.Count > 0)
                .ToDictionary(static pair => pair.Key.FilePath, static pair => pair.Value, StringComparer.Ordinal);
            var members = 0;
            var membersByDocument = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var report = new RoslynTreeReport();
            foreach (var entry in ledger.Where(static entry => entry is {
                Kind: CoverageEntryKind.ConstructNotWalked, Construct: "document", Code: "too-complex", Document: { } }))
                report.Gaps.Add(new RoslynGap(entry.Construct, entry.Code, entry.Document, entry.Span, entry.Member));
            var types = new RoslynTypeSystem(compilation);
            var package = new SourcePackage(request.Id, LanguageName, request.Root, request.Revision, documents);
            var seamDocuments = new List<PostLoweringDocument>();
            var lowered = new List<(int SeamIndex, SyntaxTree Tree, RoslynLoweredDocument Document)>();
            foreach (var tree in trees) {
                var coverage = new RoslynCoverage(tree.FilePath, compilation.GetSemanticModel(tree));
                coverage.Walk(cancellationToken);
                ledger.AddRange(coverage.Ledger);
                members += coverage.Members.Count;
                membersByDocument[tree.FilePath] = coverage.Members;
                RoslynLoweredDocument? document = null;
                try {
                    var model = compilation.GetSemanticModel(tree);
                    document = new RoslynLowering(tree.FilePath, tree, model, compilation, types, cancellationToken).Lower();
                }
                catch (InsufficientExecutionStackException) {
                    var gap = new RoslynGap("document", "too-complex", tree.FilePath, null, null);
                    report.Gaps.Add(gap);
                    ledger.Add(ToEntry(gap));
                }
                catch (Exception exception) when (exception is not OperationCanceledException) {
                    var gap = new RoslynGap("document", "lowering-failed:" + exception.GetType().Name, tree.FilePath, null, null);
                    report.Gaps.Add(gap);
                    ledger.Add(ToEntry(gap));
                }
                if (document is null)
                    continue;
                foreach (var gap in document.Gaps)
                    ledger.Add(ToEntry(gap));
                var seamIndex = seamDocuments.Count;
                seamDocuments.Add(new PostLoweringDocument(
                    tree.FilePath, document.Root,
                    [new RoslynBinder(document.Types, document.Members, document.Constants, document.CheckedArithmetic, document.WrittenVariables)],
                    document.Sites,
                    UnsoundMembers: membersWithErrors[tree].Count > 0 ? membersWithErrors[tree] : null));
                lowered.Add((seamIndex, tree, document));
            }
            if (errors.UnresolvedNames.Count > 0) {
                foreach (var tree in trees) {
                    if (!unresolvedMembersByDocument.TryGetValue(tree.FilePath, out var affected))
                        continue;
                    foreach (var entry in ledger) {
                        if (entry is { Kind: CoverageEntryKind.ConstructNotWalked, Member: { } member }
                            && entry.Document == tree.FilePath
                            && (entry.Code is "error-type" or "unresolved-element-type"
                                || membersWithErrors[tree].Contains(member)))
                            affected.Add(member);
                    }
                }
            }
            var filteredLedger = ledger.Where(entry => !IsUnresolvedReferenceNoise(entry, unresolvedMembersByDocument)).ToList();
            if (errors.UnresolvedNames.Count > 0) {
                var codes = string.Join('+', errors.UnresolvedCodes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
                foreach (var tree in trees) {
                    if (!unresolvedMembersByDocument.TryGetValue(tree.FilePath, out var affected))
                        continue;
                    var example = errors.UnresolvedExamples.GetValueOrDefault(tree) ?? errors.UnresolvedNames[0];
                    var searched = membersByDocument.GetValueOrDefault(tree.FilePath) ?? [];
                    foreach (var member in affected.Where(searched.Contains).Order(StringComparer.Ordinal)) {
                        var pooled = ledger.Where(entry => IsUnresolvedReferenceNoise(entry, unresolvedMembersByDocument)
                            && entry.Document == tree.FilePath && entry.Member == member).ToList();
                        var span = pooled.FirstOrDefault()?.Span;
                        filteredLedger.Add(new CoverageLedgerEntry(CoverageEntryKind.UnresolvedReferences,
                            "unresolved-references", codes, span is null ? null : tree.FilePath, span, member,
                            Count: pooled.Count > 0 ? pooled.Count : null, Example: example));
                    }
                }
            }
            var searchedMembers = membersByDocument
                .SelectMany(static pair => pair.Value.Select(member => new SourceMember(pair.Key, member)))
                .ToList();
            var ingestion = PostLoweringIngestion.IngestPackage(
                seamDocuments, types, package, Producer, filteredLedger, members: _ => members,
                includeExplicit: settings.IncludeExplicit, searchedMembers: searchedMembers,
                cancellationToken: cancellationToken);
            foreach (var (seamIndex, tree, document) in lowered) {
                var found = ingestion.Documents[seamIndex];
                var gaps = document.Gaps
                    .Concat(found.Unsited.Select(static entry =>
                        new RoslynGap(entry.Construct, entry.Code, entry.Document, entry.Span, entry.Member)))
                    .ToList();
                report.Gaps.AddRange(gaps);
                if (found.Analysis is null)
                    continue;
                var result = new RoslynTreeDocument {
                    Document = tree.FilePath,
                    Root = document.Root,
                    Gaps = gaps,
                    Analysis = found.Analysis,
                    TreeFacts = found.Conversions,
                    TreeFailures = found.Failures,
                    TreeFindings = found.Findings,
                    BoundaryCandidates = found.BoundaryCandidates,
                    Sites = document.Sites,
                    ErrorMembers = membersWithErrors[tree],
                };
                report.Documents.Add(result);
                report.TreeDerivedFacts.AddRange(result.TreeFacts);
                report.TreeDerivedFailures.AddRange(result.TreeFailures);
                report.TreeDerivedFindings.AddRange(result.TreeFindings);
                report.BoundaryCandidates.AddRange(result.BoundaryCandidates);
            }
            return (ingestion.Result, report);
        }
        finally {
            foreach (var metadata in references)
                metadata.Dispose();
        }
    }

    private static CoverageLedgerEntry ToEntry(RoslynGap gap) => new(
        CoverageEntryKind.ConstructNotWalked, gap.Construct, gap.Code, gap.Document, gap.Span, gap.Member);

    /// <summary>Runs the same ingest and also returns the internal tree lowering report for conformance tests.</summary>
    internal (IngestResult Result, RoslynTreeReport Report) IngestWithTreeReport(
        SourcePackageRequest request, CancellationToken cancellationToken = default) =>
        IngestCore(request, cancellationToken);

    private sealed record ErrorCoverage(
        Dictionary<SyntaxTree, HashSet<string>> Members,
        Dictionary<SyntaxTree, HashSet<string>> UnresolvedMembers,
        List<string> UnresolvedNames,
        List<string> UnresolvedCodes,
        Dictionary<SyntaxTree, string> UnresolvedExamples);

    private static bool IsUnresolvedReferenceNoise(
        CoverageLedgerEntry entry, IReadOnlyDictionary<string, HashSet<string>> unresolvedByDocument) =>
        entry is { Kind: CoverageEntryKind.ConstructNotWalked, Document: { } document, Member: { } member }
        && unresolvedByDocument.TryGetValue(document, out var members)
        && members.Contains(member);

    /// <summary>Ledgers each distinct error once per document and returns, for each tree, the members that hold one.</summary>
    private static ErrorCoverage AddErrors(
        CSharpCompilation compilation, List<SyntaxTree> trees, List<CoverageLedgerEntry> ledger,
        IReadOnlyList<string> unsupportedDocuments, CancellationToken cancellationToken) {
        var members = trees.ToDictionary(static tree => tree, static _ => new HashSet<string>(StringComparer.Ordinal));
        var unresolvedMembers = trees.ToDictionary(static tree => tree, static _ => new HashSet<string>(StringComparer.Ordinal));
        var unresolvedNames = new List<string>();
        var unresolvedCodes = new List<string>();
        var unresolvedExamples = new Dictionary<SyntaxTree, string>();
        var seen = new HashSet<(SyntaxTree?, string)>();
        var seenRazor = new HashSet<(SyntaxTree, string)>();
        var razorStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var razorDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var document in unsupportedDocuments.Where(static path => path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))) {
            razorStems.Add(Path.GetFileNameWithoutExtension(document));
            foreach (var segment in Path.GetDirectoryName(document)?.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries) ?? [])
                razorDirectories.Add(segment);
        }
        var hasRazor = razorStems.Count > 0 || razorDirectories.Count > 0;
        foreach (var error in compilation.GetDiagnostics(cancellationToken)
            .Where(static diagnostic => !diagnostic.IsSuppressed
                && (diagnostic.Severity == DiagnosticSeverity.Error || diagnostic.IsWarningAsError))
            .OrderBy(static diagnostic => diagnostic.Location.SourceSpan.Start).ThenBy(static diagnostic => diagnostic.Id, StringComparer.Ordinal)) {
            // An error in the synthetic global usings belongs to no document either.
            var tree = error.Location.SourceTree is { } located && members.ContainsKey(located) ? located : null;
            var root = tree?.GetRoot(cancellationToken);
            var model = tree is null ? null : compilation.GetSemanticModel(tree);
            var span = error.Location.SourceSpan;
            if (hasRazor && tree is not null && root is not null && model is not null
                && error.Id is "CS0234" or "CS0246"
                && IsRazorGeneratedSymbolError(root, span, razorStems, razorDirectories, cancellationToken)) {
                if (seenRazor.Add((tree, error.Id)))
                    ledger.Add(new(CoverageEntryKind.Excluded, "razor-generated-symbol", error.Id,
                        Span: RoslynSourceSpan.Of(tree.FilePath, error.Location)));
                MarkMember(tree, root, model, span);
                continue;
            }
            if (seen.Add((tree, error.Id)))
                ledger.Add(tree is null
                    ? new(CoverageEntryKind.ConstructNotWalked, "compilation", error.Id)
                    : new(CoverageEntryKind.DocumentHasErrors, "compilation", error.Id,
                        Span: RoslynSourceSpan.Of(tree.FilePath, error.Location)));
            if (tree is null || root is null || model is null)
                continue;
            var unresolved = error.Id is "CS0234" or "CS0246";
            if (unresolved) {
                var name = UnresolvedName(root, span, error.Id);
                unresolvedCodes.Add(error.Id);
                unresolvedNames.Add(name);
                unresolvedExamples.TryAdd(tree, name);
            }
            MarkMember(tree, root, model, span, unresolved ? unresolvedMembers[tree] : null, markPrevious: !unresolved);
        }
        return new ErrorCoverage(members, unresolvedMembers, unresolvedNames, unresolvedCodes, unresolvedExamples);

        void MarkMember(
            SyntaxTree tree, SyntaxNode root, SemanticModel model, TextSpan span,
            HashSet<string>? unresolved = null, bool markPrevious = true) {
            Mark(root.FindNode(span));
            // A missing token is reported where the next one starts, which can be past the member that lacks it.
            // An unresolved namespace/type names its own token, so the previous token would blame another member.
            if (markPrevious && span.Start > 0)
                Mark(root.FindToken(span.Start - 1).Parent);

            void Mark(SyntaxNode? node) {
                if (node is not null && CSharpSpelling.MemberOf(node, model) is { } member) {
                    members[tree].Add(member);
                    unresolved?.Add(member);
                }
            }
        }

        static string UnresolvedName(SyntaxNode root, TextSpan span, string code) {
            var name = root.DescendantTokens(span)
                .Where(static token => token.IsKind(SyntaxKind.IdentifierToken))
                .Select(static token => token.ValueText)
                .FirstOrDefault();
            if (!string.IsNullOrEmpty(name))
                return name;
            var token = root.FindToken(Math.Min(span.Start, Math.Max(0, root.FullSpan.End - 1)));
            return token.IsKind(SyntaxKind.IdentifierToken) ? token.ValueText : code;
        }
    }

    private static bool IsRazorGeneratedSymbolError(
        SyntaxNode root, TextSpan span, HashSet<string> razorStems, HashSet<string> razorDirectories,
        CancellationToken cancellationToken) {
        var name = root.DescendantTokens(span)
            .Where(static token => token.IsKind(SyntaxKind.IdentifierToken))
            .Select(static token => token.ValueText)
            .LastOrDefault();
        if (string.IsNullOrEmpty(name)) {
            var token = root.FindToken(Math.Min(span.Start, Math.Max(0, root.FullSpan.End - 1)));
            name = token.IsKind(SyntaxKind.IdentifierToken) ? token.ValueText : "";
        }
        return !string.IsNullOrEmpty(name) && (razorStems.Contains(name) || razorDirectories.Contains(name));
    }

}
