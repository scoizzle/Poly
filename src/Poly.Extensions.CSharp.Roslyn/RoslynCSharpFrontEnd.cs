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
using Poly.Interpretation.Contracts;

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
        var ledger = new List<CoverageLedgerEntry>();
        var documents = new List<SourceDocument>();
        var trees = new List<SyntaxTree>();
        foreach (var unsupported in settings.UnsupportedDocuments)
            ledger.Add(new CoverageLedgerEntry(CoverageEntryKind.DocumentNotRead, "razor", "unsupported", unsupported));
        foreach (var path in request.Documents) {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] bytes;
            try {
                bytes = request.Contents.TryGetValue(path, out var content)
                    ? Encoding.UTF8.GetBytes(content)
                    : File.ReadAllBytes(Path.Combine(request.Root, path));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
                ledger.Add(new(CoverageEntryKind.DocumentNotRead, "document", CodeOf(exception), path));
                continue;
            }
            documents.Add(new(path, Convert.ToHexStringLower(SHA256.HashData(bytes))));
            trees.Add(CSharpSyntaxTree.ParseText(SourceText.From(bytes, bytes.Length), settings.Parse, path, cancellationToken));
        }

        var references = new List<AssemblyMetadata>();
        try {
            foreach (var path in request.References) {
                cancellationToken.ThrowIfCancellationRequested();
                if (Load(path, out var code) is { } metadata)
                    references.Add(metadata);
                else
                    ledger.Add(new(CoverageEntryKind.ReferenceUnresolved, Path.GetFileName(path) is { Length: > 0 } name ? name : "reference", code));
            }
            var compilation = Compile(request.Id, trees, references, settings, cancellationToken);
            if (settings.SourceGeneratorAssemblies.Count > 0) {
                var generated = RoslynSourceGenerators.Run(compilation, settings, cancellationToken);
                compilation = generated.Compilation;
                ledger.AddRange(generated.Ledger);
            }
            var membersWithErrors = AddErrors(compilation, trees, ledger, settings.UnsupportedDocuments, cancellationToken);
            var facts = new List<ConversionFact>();
            var failures = new List<FailurePathFact>();
            var findings = new List<AnalysisFinding>();
            var callables = new List<CallableFact>();
            var boundaryCandidates = new List<BoundaryCandidateFact>();
            var members = 0;
            var report = new RoslynTreeReport();
            foreach (var tree in trees) {
                var coverage = new RoslynCoverage(tree.FilePath, compilation.GetSemanticModel(tree));
                coverage.Walk(cancellationToken);
                ledger.AddRange(coverage.Ledger);
                members += coverage.Members.Count;
                RoslynTreeDocument? lowered = null;
                try {
                    lowered = RoslynTreeAnalyzer.Analyze(
                        tree.FilePath, tree, compilation, settings.IncludeExplicit, membersWithErrors[tree], cancellationToken);
                    report.Documents.Add(lowered);
                }
                catch (InsufficientExecutionStackException) {
                    report.Gaps.Add(new RoslynGap("document", "too-complex", tree.FilePath, null, null));
                }
                catch (Exception exception) when (exception is not OperationCanceledException) {
                    report.Gaps.Add(new RoslynGap("document", "lowering-failed:" + exception.GetType().Name, tree.FilePath, null, null));
                }
                if (lowered is null)
                    continue;
                facts.AddRange(lowered.TreeFacts);
                report.TreeDerivedFacts.AddRange(lowered.TreeFacts);
                report.Gaps.AddRange(lowered.Gaps);
                boundaryCandidates.AddRange(lowered.BoundaryCandidates);
                report.BoundaryCandidates.AddRange(lowered.BoundaryCandidates);
            }
            var contractFields = new List<ContractFieldFact>();
            foreach (var document in report.Documents) {
                foreach (var field in document.Analysis.GetContractFields()) {
                    var location = field.Node.Location;
                    if (location is not { Line: > 0, Column: > 0 } located
                        || (located.HasEndPosition
                            && (located.EndLine < located.Line
                                || (located.EndLine == located.Line && located.EndColumn < located.Column)))) {
                        report.Gaps.Add(new RoslynGap(
                            "contract-field", "tree-unsited", document.Document, null, field.Field.Origin.Member));
                        continue;
                    }
                    contractFields.Add(new ContractFieldFact(
                        LanguageName, SourceSpan.From(document.Document, located), field.Field,
                        field.Supported, field.GapCode));
                }
            }
            var catalogs = report.Documents
                .Select(static document => document.Analysis.GetModuleMetadata<FailurePathCatalogMetadata>())
                .OfType<FailurePathCatalogMetadata>()
                .ToList();
            if (catalogs.Count > 0) {
                var resolution = FailurePathSummarizer.Resolve(catalogs);
                var docFailures = report.Documents.ToDictionary(static document => document, static _ => new List<FailurePathFact>());
                var docFailureFindings = report.Documents.ToDictionary(static document => document, static _ => new List<AnalysisFinding>());
                var nodeDocuments = new Dictionary<NodeId, RoslynTreeDocument>();
                foreach (var document in report.Documents) {
                    foreach (var key in document.Sites.Keys) {
                        if (key.IsImplicit)
                            nodeDocuments[key.Node] = document;
                    }
                }
                foreach (var failure in resolution.Findings) {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!nodeDocuments.TryGetValue(failure.Node.Id, out var document))
                        continue;
                    if (!document.Sites.TryGetValue((failure.Node.Id, true), out var site)) {
                        var location = failure.Node.Location;
                        report.Gaps.Add(new RoslynGap(
                            $"failure-node:{failure.Node.GetType().Name}", "tree-unsited", document.Document,
                            location is { } located
                                ? new SourceSpan(document.Document, located.Line, located.Column, located.EndLine, located.EndColumn)
                                : null,
                            null));
                        continue;
                    }
                    var fact = FailurePathFactAdapter.From(failure, LanguageName, site.Span, site.Member);
                    if (site.Member is not null && document.ErrorMembers?.Contains(site.Member) == true) {
                        fact = new FailurePathFact(fact.Language, fact.Span, fact.Member, fact.Kind, fact.Site, fact.Category,
                            fact.Handler, fact.Propagation, fact.Crossing, fact.Traits | FailurePathTraits.UnsoundRegion,
                            fact.Code, fact.Severity, fact.Message, fact.Transaction, fact.Occurrence);
                    }
                    docFailures[document].Add(fact);
                    docFailureFindings[document].Add(AnalysisFinding.ForFailure(fact));
                }
                foreach (var document in report.Documents) {
                    var conversions = document.TreeFindings
                        .Where(static finding => finding.FactKind == AnalysisFactKinds.Conversion).ToList();
                    document.TreeFailures = docFailures[document];
                    document.TreeFindings = [.. conversions, .. docFailureFindings[document]];
                    findings.AddRange(document.TreeFindings);
                    failures.AddRange(document.TreeFailures);
                    report.TreeDerivedFailures.AddRange(document.TreeFailures);
                    report.TreeDerivedFindings.AddRange(document.TreeFindings);
                }
                callables.AddRange(resolution.Callables.Select(CallableFactAdapter.From));
            }
            foreach (var gap in report.Gaps) {
                ledger.Add(new CoverageLedgerEntry(
                    CoverageEntryKind.ConstructNotWalked, gap.Construct, gap.Code, gap.Document, gap.Span, gap.Member));
            }
            return (new IngestResult(new SourcePackage(request.Id, LanguageName, request.Root, request.Revision, documents), Producer, facts,
                new CoverageLedger(ledger), members, failures, findings, callables, boundaryCandidates,
                contractFields: contractFields), report);
        }
        finally {
            foreach (var metadata in references)
                metadata.Dispose();
        }
    }

    /// <summary>Runs the same ingest and also returns the internal tree lowering report for conformance tests.</summary>
    internal (IngestResult Result, RoslynTreeReport Report) IngestWithTreeReport(
        SourcePackageRequest request, CancellationToken cancellationToken = default) =>
        IngestCore(request, cancellationToken);

    private static CSharpCompilation Compile(
        string id, List<SyntaxTree> trees, List<AssemblyMetadata> references, CompilationSettings settings,
        CancellationToken cancellationToken) {
        var output = settings.OutputKind ?? (trees.Any(tree =>
                ((CompilationUnitSyntax)tree.GetRoot(cancellationToken)).Members.Any(static member => member is GlobalStatementSyntax))
            ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary);
        IEnumerable<SyntaxTree> sources = settings.GlobalUsings.Length == 0
            ? trees : [.. trees, CSharpSyntaxTree.ParseText(settings.GlobalUsings, settings.Parse, cancellationToken: cancellationToken)];
        // The id is the assembly's name, so a reference's InternalsVisibleTo applies; a name cannot hold a path character.
        return CSharpCompilation.Create(
            settings.AssemblyName is { Length: > 0 } assemblyName ? assemblyName : id.Replace('/', '_').Replace('\\', '_').Replace(':', '_').Trim(),
            sources, references.Select(static metadata => metadata.GetReference()),
            new CSharpCompilationOptions(output, allowUnsafe: true, nullableContextOptions: settings.Nullable));
    }

    /// <summary>Ledgers each distinct error once per document and returns, for each tree, the members that hold one.</summary>
    private static Dictionary<SyntaxTree, HashSet<string>> AddErrors(
        CSharpCompilation compilation, List<SyntaxTree> trees, List<CoverageLedgerEntry> ledger,
        IReadOnlyList<string> unsupportedDocuments, CancellationToken cancellationToken) {
        var members = trees.ToDictionary(static tree => tree, static _ => new HashSet<string>(StringComparer.Ordinal));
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
            .Where(static diagnostic => diagnostic is { Severity: DiagnosticSeverity.Error, IsSuppressed: false })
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
            MarkMember(tree, root, model, span);
        }
        return members;

        void MarkMember(SyntaxTree tree, SyntaxNode root, SemanticModel model, TextSpan span) {
            Mark(root.FindNode(span));
            // A missing token is reported where the next one starts, which can be past the member that lacks it.
            if (span.Start > 0)
                Mark(root.FindToken(span.Start - 1).Parent);

            void Mark(SyntaxNode? node) {
                if (node is not null && CSharpSpelling.MemberOf(node, model) is { } member)
                    members[tree].Add(member);
            }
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

    private static AssemblyMetadata? Load(string path, out string code) {
        code = "not-an-assembly";
        try {
            // Into memory, so a build can replace the file while it is read.
            var image = ImmutableCollectionsMarshal.AsImmutableArray(File.ReadAllBytes(path));
            using (var reader = new PEReader(image)) {
                if (!reader.HasMetadata || !reader.GetMetadataReader().IsAssembly)
                    return null;
            }
            return AssemblyMetadata.CreateFromImage(image);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
            code = CodeOf(exception);
            return null;
        }
        catch (Exception exception) when (exception is BadImageFormatException or ArgumentException) {
            return null;
        }
    }

    private static string CodeOf(Exception exception) =>
        exception is FileNotFoundException or DirectoryNotFoundException ? "not-found" : "unreadable";
}
