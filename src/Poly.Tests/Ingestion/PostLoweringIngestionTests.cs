using Microsoft.CodeAnalysis;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Interpretation.Contracts;
using Poly.Introspection;

namespace Poly.Tests.Ingestion;

/// <summary>The shared post-lowering entry: contributed analyzers, the shared conversion pass and the site map.</summary>
public class PostLoweringIngestionTests {
    private static readonly OracleType Text = new OracleCharacterType(OracleCharacterKind.Varchar2, 10);
    private static readonly OracleType Number = new OracleNumberType();

    private static SourcePackage Package(string language = "demo") =>
        new("Demo", language, "/work", null, [new SourceDocument("pkg.pkb", new string('a', 64))]);

    private sealed class StampTypes(Dictionary<Node, ITypeDefinition> types, List<string>? passOrder = null,
        IReadOnlyList<CoverageLedgerEntry>? published = null, string passName = "StampTypes") : INodeAnalyzer {
        public string PassName => passName;

        public void Analyze(AnalysisContext context, Node node) {
            passOrder?.Add(PassName);
            foreach (var (typed, type) in types)
                context.SetResolvedType(typed, type);
            if (published is not null)
                CoverageLedgerMetadata.Append(context, published);
        }
    }

    private static (Node Root, Assignment Assignment, Variable Value, Variable Target) AssignmentTree(ITypeDefinition target, ITypeDefinition source) {
        var targetVariable = new Variable("target");
        var value = new Variable("value");
        var assignment = new Assignment(targetVariable, value);
        var root = new CompilationUnitNode([], null, [], [new Block([assignment])]);
        return (root, assignment, value, targetVariable);
    }

    [Test]
    public async Task Ingest_RunsContributedAnalyzers_RecordsFactsFromSites_AndCountsMembers() {
        var (root, assignment, value, target) = AssignmentTree(Number, Text);
        var passOrder = new List<string>();
        var inputLedger = new List<CoverageLedgerEntry>();
        var published = new[] {
            new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, "construct", "X1", "pkg.pkb",
                new SourceSpan("pkg.pkb", 3, 1, 3, 2)),
        };
        var sites = new Dictionary<(NodeId, bool), ConversionSite> {
            [(assignment.Id, true)] = new("assignment", new SourceSpan("pkg.pkb", 2, 1, 2, 5), "PKG.P"),
        };
        var result = PostLoweringIngestion.Ingest(
            root, OracleTypeSystem.Shared, [new StampTypes(new() { [value] = Text, [target] = Number }, passOrder, published)],
            sites, Package(), "demo@1", inputLedger, members: coverage => coverage.Entries.Count == 1 ? 3 : 0);

        var fact = result.Conversions.Single();
        await Assert.That((fact.Language, fact.SourceType, fact.TargetType, fact.Site, fact.Member))
            .IsEqualTo(("demo", "VARCHAR2(10)", "NUMBER", "assignment", "PKG.P"));
        await Assert.That((fact.Span.Line, fact.Span.Column, fact.Span.EndLine, fact.Span.EndColumn)).IsEqualTo((2, 1, 2, 5));
        await Assert.That(passOrder.SequenceEqual(["StampTypes"])).IsTrue();
        await Assert.That(inputLedger).IsEmpty();
        await Assert.That(result.Coverage.Entries.Select(static entry => entry.Code).SequenceEqual(["X1"])).IsTrue();
        await Assert.That((result.Totals.Members, result.Totals.MembersCovered)).IsEqualTo((3, 3));
    }

    [Test]
    public async Task Ingest_PublishesAnalyzerLedgerMetadataOnceAndLeavesTheSeedLedgerUnchanged() {
        var (root, assignment, _, _) = AssignmentTree(Number, Text);
        var seed = new List<CoverageLedgerEntry> {
            new(CoverageEntryKind.DocumentNotRead, "document", "seed", "other.pkb"),
        };
        var snapshot = seed.ToArray();
        var published = new List<CoverageLedgerEntry> {
            new(CoverageEntryKind.ConstructNotWalked, "construct", "X2", "pkg.pkb", new SourceSpan("pkg.pkb", 4, 1, 4, 2)),
            new(CoverageEntryKind.ConstructNotWalked, "construct", "X1", "pkg.pkb", new SourceSpan("pkg.pkb", 3, 1, 3, 2)),
        };
        var sites = new Dictionary<(NodeId, bool), ConversionSite> {
            [(assignment.Id, true)] = new("assignment", new SourceSpan("pkg.pkb", 2, 1, 2, 5)),
        };
        var stamp = () => new StampTypes(new() { [assignment.Value] = Text, [assignment.Destination] = Number },
            passOrder: null, published: published);

        var first = PostLoweringIngestion.Ingest(root, OracleTypeSystem.Shared, [stamp()], sites,
            Package(), "demo@1", seed, members: _ => 0);
        var second = PostLoweringIngestion.Ingest(root, OracleTypeSystem.Shared, [stamp()], sites,
            Package(), "demo@1", seed, members: _ => 0);

        await Assert.That(seed).IsEquivalentTo(snapshot);
        await Assert.That(published.Count).IsEqualTo(2);
        await Assert.That(first.Coverage.Entries.Select(static entry => entry.Code).SequenceEqual(["seed", "X1", "X2"])).IsTrue();
        await Assert.That(first.Coverage.Entries).IsEquivalentTo(second.Coverage.Entries);
    }

    [Test]
    public async Task Ingest_TwoAnalyzersPublishingCoverageLedgers_KeepsBothEntries() {
        var (root, assignment, value, target) = AssignmentTree(Number, Text);
        var first = new StampTypes(new() { [value] = Text, [target] = Number }, published: [
            new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, "construct", "A1", "pkg.pkb",
                new SourceSpan("pkg.pkb", 3, 1, 3, 2)),
        ]);
        var second = new StampTypes(new(), passName: "PublishSecond", published: [
            new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, "construct", "B1", "pkg.pkb",
                new SourceSpan("pkg.pkb", 4, 1, 4, 2)),
        ]);
        var sites = new Dictionary<(NodeId, bool), ConversionSite> {
            [(assignment.Id, true)] = new("assignment", new SourceSpan("pkg.pkb", 2, 1, 2, 5)),
        };

        var result = PostLoweringIngestion.Ingest(root, OracleTypeSystem.Shared, [first, second], sites,
            Package(), "demo@1", [], members: _ => 0);

        await Assert.That(result.Coverage.Entries.Select(static entry => entry.Code).SequenceEqual(["A1", "B1"])).IsTrue();
    }

    [Test]
    public async Task Ingest_ExplicitConversion_IsAFactOnlyWhenRequested() {
        var source = new Variable("source");
        var targetType = new OracleNumberType();
        var cast = new TypeCast(source, new TypeDefinitionReference(targetType));
        var root = new CompilationUnitNode([], null, [], [new Block([cast])]);
        var stamp = new StampTypes(new() { [source] = Text, [cast.TargetTypeReference] = targetType });
        var sites = new Dictionary<(NodeId, bool), ConversionSite> {
            [(cast.Id, false)] = new(ConversionSites.Cast, new SourceSpan("pkg.pkb", 3, 2, 3, 9), "PKG.P"),
        };

        var implicitOnly = PostLoweringIngestion.Ingest(root, OracleTypeSystem.Shared, [stamp], sites,
            Package(), "demo@1", [], members: _ => 0);
        var withExplicit = PostLoweringIngestion.Ingest(root, OracleTypeSystem.Shared, [stamp], sites,
            Package(), "demo@1", [], members: _ => 0, includeExplicit: true);
        var filtered = PostLoweringIngestion.Ingest(root, OracleTypeSystem.Shared, [stamp], sites,
            Package(), "demo@1", [], members: _ => 0, includeExplicit: true, includeConversion: static _ => false);

        await Assert.That(implicitOnly.Conversions).IsEmpty();
        await Assert.That(withExplicit.Conversions.Single().Site).IsEqualTo(ConversionSites.Cast);
        await Assert.That(withExplicit.Conversions.Single().IsImplicit).IsFalse();
        await Assert.That(filtered.Conversions).IsEmpty();
    }

    [Test]
    public async Task Ingest_RecordedConversionWithoutASite_IsRefused() {
        var (root, _, value, target) = AssignmentTree(Number, Text);
        var stamp = new StampTypes(new() { [value] = Text, [target] = Number });

        await Assert.That(() => PostLoweringIngestion.Ingest(root, OracleTypeSystem.Shared, [stamp],
            new Dictionary<(NodeId, bool), ConversionSite>(), Package(), "demo@1", [], members: _ => 0))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Ingest_IncludeConversion_FiltersRecordedFacts() {
        var (root, assignment, value, target) = AssignmentTree(Number, Text);
        var stamp = new StampTypes(new() { [value] = Text, [target] = Number });
        var sites = new Dictionary<(NodeId, bool), ConversionSite> {
            [(assignment.Id, true)] = new("assignment", new SourceSpan("pkg.pkb", 1, 1, 1, 4)),
        };
        var skipped = PostLoweringIngestion.Ingest(root, OracleTypeSystem.Shared, [stamp], sites,
            Package(), "demo@1", [], members: _ => 0, includeConversion: conversion => conversion.Kind is not ConversionKind.BuiltIn);
        var kept = PostLoweringIngestion.Ingest(root, OracleTypeSystem.Shared, [stamp], sites,
            Package(), "demo@1", [], members: _ => 0, includeConversion: conversion => conversion.Kind is ConversionKind.BuiltIn);

        await Assert.That(skipped.Conversions).IsEmpty();
        await Assert.That(kept.Conversions.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ConversionSite_NameMustNotBeEmpty() =>
        await Assert.That(() => new ConversionSite(" ", new SourceSpan("pkg.pkb", 1, 1, 1, 1))).Throws<ArgumentException>();

    private sealed class RoslynFixture : IDisposable {
        private readonly RoslynPackage _package;
        private readonly RoslynPackageLoad _loaded;

        public RoslynFixture(string source) {
            _package = new RoslynPackage(("A.cs", source));
            var request = new SourcePackageRequest("Demo", _package.Root, _package.Documents, references: RoslynPackage.Core);
            _loaded = RoslynPackageLoader.Load(request, default);
            var compilation = RoslynPackageLoader.Compile(request, _loaded.Trees, _loaded.References, default);
            Types = new RoslynTypeSystem(compilation);
            var tree = _loaded.Trees.Single();
            var model = compilation.GetSemanticModel(tree);
            Document = new RoslynLowering("A.cs", tree, model, compilation, Types, default).Lower();
            Package = new SourcePackage("Demo", "csharp", _package.Root, null, _loaded.Documents);
            Binder = new RoslynBinder(Document.Types, Document.Members, Document.Constants);
        }

        public RoslynLoweredDocument Document { get; }
        public RoslynTypeSystem Types { get; }
        public RoslynBinder Binder { get; }
        public SourcePackage Package { get; }

        public PostLoweringDocument AsDocument(
            IReadOnlyDictionary<(NodeId Node, bool IsImplicit), ConversionSite>? sites = null,
            IReadOnlyDictionary<NodeId, ConversionSite>? failureSites = null,
            IReadOnlySet<string>? unsoundMembers = null) =>
            new("A.cs", Document.Root, [Binder], sites ?? Document.Sites, failureSites, unsoundMembers);

        public IngestResult Ingest(
            SourcePackage? package = null,
            IReadOnlyDictionary<(NodeId Node, bool IsImplicit), ConversionSite>? sites = null,
            IReadOnlyDictionary<NodeId, ConversionSite>? failureSites = null,
            IReadOnlySet<string>? unsoundMembers = null) =>
            PostLoweringIngestion.Ingest(
                Document.Root, Types, [Binder], sites ?? Document.Sites, package ?? Package, "demo@1", [],
                members: _ => 100, failureSites: failureSites, unsoundMembers: unsoundMembers);

        public PostLoweringPackageResult IngestPackage(
            IReadOnlyDictionary<(NodeId Node, bool IsImplicit), ConversionSite>? sites = null,
            IReadOnlyDictionary<NodeId, ConversionSite>? failureSites = null,
            IReadOnlySet<string>? unsoundMembers = null) =>
            PostLoweringIngestion.IngestPackage(
                [AsDocument(sites, failureSites, unsoundMembers)], Types, Package, "demo@1", [],
                members: _ => 100);

        public void Dispose() {
            foreach (var reference in _loaded.References)
                reference.Dispose();
            _package.Dispose();
        }
    }

    private static IEnumerable<Node> Descendants(Node node) {
        yield return node;
        foreach (var child in node.Children)
            foreach (var descendant in Descendants(child))
                yield return descendant;
    }

    [Test]
    public async Task IngestPackage_RecordedConversionWithoutASite_IsAnUnsitedLedgerEntry() {
        var (root, _, value, target) = AssignmentTree(Number, Text);
        var stamp = new StampTypes(new() { [value] = Text, [target] = Number });
        var result = PostLoweringIngestion.IngestPackage(
            [new PostLoweringDocument("pkg.pkb", root, [stamp], new Dictionary<(NodeId, bool), ConversionSite>())],
            OracleTypeSystem.Shared, Package(), "demo@1", [], members: _ => 0);

        var entry = result.Result.Coverage.Entries.Single();
        await Assert.That(result.Result.Conversions).IsEmpty();
        await Assert.That((entry.Kind, entry.Construct, entry.Code, entry.Document)).IsEqualTo((
            CoverageEntryKind.ConstructNotWalked, "conversion-node:Assignment",
            PostLoweringIngestion.TreeUnsitedCode, "pkg.pkb"));
        await Assert.That(result.Documents.Single().Unsited.Single()).IsEqualTo(entry);
    }

    [Test]
    public async Task IngestAndIngestPackage_FailureWithoutASite_RecordTheSameTreeUnsitedEntry() {
        using var fixture = new RoslynFixture("class C { void M() { try { } catch (System.Exception) { } } }");
        var noSites = new Dictionary<NodeId, ConversionSite>();
        var single = fixture.Ingest(failureSites: noSites);
        var package = fixture.IngestPackage(failureSites: noSites);

        await Assert.That(single.Failures).IsEmpty();
        await Assert.That(package.Result.Failures).IsEmpty();
        var singleEntry = single.Coverage.Entries.Single();
        var packageEntry = package.Result.Coverage.Entries.Single();
        await Assert.That((singleEntry.Kind, singleEntry.Construct, singleEntry.Code, singleEntry.Document, singleEntry.Span))
            .IsEqualTo((CoverageEntryKind.ConstructNotWalked, packageEntry.Construct,
                PostLoweringIngestion.TreeUnsitedCode, "A.cs", packageEntry.Span));
        await Assert.That(singleEntry).IsEqualTo(packageEntry);
        await Assert.That(packageEntry.Construct).StartsWith("failure-node:");
    }

    [Test]
    public async Task IngestAndIngestPackage_NullFailureSites_FallBackToTheImplicitConversionSites() {
        using var fixture = new RoslynFixture("class C { void M() { try { } catch (System.Exception) { } } }");
        var body = Descendants(fixture.Document.Root).OfType<TryCatchFinally>().Single().CatchClauses!.Single().Body;
        var sites = new Dictionary<(NodeId Node, bool IsImplicit), ConversionSite>(fixture.Document.Sites) {
            [(body.Id, true)] = new("handler", new SourceSpan("A.cs", 9, 7, 9, 8), "C.M"),
        };

        var single = fixture.Ingest(sites: sites, failureSites: null);
        var package = fixture.IngestPackage(sites: sites, failureSites: null);

        var singleFailure = single.Failures.Single();
        var packageFailure = package.Result.Failures.Single();
        await Assert.That((singleFailure.Site, singleFailure.Member, singleFailure.Span.Line, singleFailure.Span.Column))
            .IsEqualTo(("csharp.catch.empty", "C.M", 9, 7));
        await Assert.That(packageFailure).IsEqualTo(singleFailure);
        await Assert.That(single.Coverage.Entries.Any(static entry => entry.Construct.StartsWith("failure-node:", StringComparison.Ordinal))).IsFalse();
        await Assert.That(package.Result.Coverage.Entries.Any(static entry => entry.Construct.StartsWith("failure-node:", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task Ingest_AndIngestPackage_PublishBoundaryCandidatesAndHonorUnsoundMembers() {
        using var boundary = new RoslynFixture("""
            namespace System.Data.Common { public class DbCommand { public string CommandText { get; set; } = ""; } }
            namespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = "BEGIN PKG.PROC(); END;"; } } }
            """);
        var single = boundary.Ingest();
        var package = boundary.IngestPackage();
        var singleCandidate = single.BoundaryCandidates.Single();
        var packageCandidate = package.Result.BoundaryCandidates.Single();
        await Assert.That(singleCandidate.CommandText).IsEqualTo("BEGIN PKG.PROC(); END;");
        await Assert.That(singleCandidate.CommandText).IsEqualTo(packageCandidate.CommandText);
        await Assert.That(singleCandidate.Site).IsEqualTo(packageCandidate.Site);

        using var failure = new RoslynFixture("class C { void M() { try { } catch (System.Exception) { } } }");
        var member = failure.Ingest().Failures.Single().Member!;
        var members = new HashSet<string> { member };
        await Assert.That(failure.Ingest(unsoundMembers: members).Failures.Single().Traits.HasFlag(FailurePathTraits.UnsoundRegion)).IsTrue();
        await Assert.That(failure.IngestPackage(unsoundMembers: members).Result.Failures.Single().Traits.HasFlag(FailurePathTraits.UnsoundRegion)).IsTrue();
    }

    [Test]
    public async Task IngestPackage_UnsoundMemberRebuild_PreservesLossSuppressedOnRangeGuardedCast() {
        using var package = new RoslynPackage(("A.cs", """
            class C {
                byte Guarded(int x) {
                    if (x < 0 || x > 255) return 0;
                    byte b = (byte)x;
                    int bad = "s";
                    return b;
                }
            }
            """));
        var result = package.Ingest(options: (RoslynCSharpFrontEnd.IncludeExplicitOption, "true"));
        var cast = result.Conversions.Single(static fact =>
            fact.SourceType == "int" && fact.TargetType == "byte" && !fact.IsImplicit);

        await Assert.That(cast.Traits.HasFlag(ConversionTraits.UnsoundRegion)).IsTrue();
        await Assert.That(cast.LossSuppressed).IsTrue();
    }

    [Test]
    public async Task IngestAndIngestPackage_BoundaryCandidateWithoutASite_IsOneTreeUnsitedEntryAndNoBoundaryFact() {
        using var fixture = new RoslynFixture("""
            namespace System.Data.Common { public class DbCommand { public string CommandText { get; set; } = ""; } }
            namespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = "BEGIN PKG.PROC(); END;"; } } }
            """);
        var candidateNode = Descendants(fixture.Document.Root).OfType<Assignment>().Single();
        var sites = new Dictionary<(NodeId Node, bool IsImplicit), ConversionSite>(fixture.Document.Sites);
        await Assert.That(sites.Remove((candidateNode.Id, true))).IsTrue();
        var single = fixture.Ingest(sites: sites);
        var package = fixture.IngestPackage(sites: sites);

        await Assert.That(single.BoundaryCandidates).IsEmpty();
        await Assert.That(package.Result.BoundaryCandidates).IsEmpty();
        var singleEntry = single.Coverage.Entries.Single(static entry => entry.Construct.StartsWith("boundary-node:", StringComparison.Ordinal));
        var packageEntry = package.Result.Coverage.Entries.Single(static entry => entry.Construct.StartsWith("boundary-node:", StringComparison.Ordinal));
        await Assert.That((singleEntry.Kind, singleEntry.Construct, singleEntry.Code, singleEntry.Document))
            .IsEqualTo((CoverageEntryKind.ConstructNotWalked, "boundary-node:Assignment",
                PostLoweringIngestion.TreeUnsitedCode, "A.cs"));
        await Assert.That(packageEntry).IsEqualTo(singleEntry);
        await Assert.That(single.Coverage.Entries.Count(static entry => entry.Construct == "boundary-node:Assignment")).IsEqualTo(1);
    }

    private static (Node Root, PlSqlContractFieldNode Node) ContractTree(SourceLocation? location, string? document = "pkg.pkb") {
        var node = new PlSqlContractFieldNode(
            document!, ContractFieldRole.Variable, "X", "P.X", null, "P.X", null, null, false) { Location = location };
        return (new CompilationUnitNode([], null, [], [node]), node);
    }

    private static IngestResult IngestContract(
        SourceLocation? location, string? document = "pkg.pkb",
        string contractFieldUnsitedCode = PostLoweringIngestion.TreeUnsitedCode) {
        var (root, _) = ContractTree(location, document);
        return PostLoweringIngestion.Ingest(
            root, OracleTypeSystem.Shared, [], new Dictionary<(NodeId, bool), ConversionSite>(),
            Package(), "demo@1", [], members: _ => 100, contractFieldUnsitedCode: contractFieldUnsitedCode);
    }

    [Test]
    public async Task ContractField_WithMissingOrMalformedLocation_IsUnsitedWithTheNamedCode() {
        (SourceLocation? Location, string? Document)[] cases = [
            (null, "pkg.pkb"),
            (new SourceLocation(0, 1, 1, 1), "pkg.pkb"),
            (new SourceLocation(1, 0, 1, 1), "pkg.pkb"),
            (new SourceLocation(2, 1, 1, 1), "pkg.pkb"),
            (new SourceLocation(2, 3, 2, 2), "pkg.pkb"),
            (new SourceLocation(2, 1, 2, 4), null),
        ];
        foreach (var (location, document) in cases) {
            var result = IngestContract(location, document);
            var entry = result.Coverage.Entries.Single();
            await Assert.That(result.ContractFields).IsEmpty();
            await Assert.That((entry.Kind, entry.Construct, entry.Code, entry.Member)).IsEqualTo((
                CoverageEntryKind.ConstructNotWalked, "contract-field",
                PostLoweringIngestion.TreeUnsitedCode, "P.X"));
            await Assert.That(entry.Document).IsEqualTo(document is null ? null : document);

            var plsql = IngestContract(location, document, PlSqlPackageFrontEnd.ContractFieldUnsitedCode);
            await Assert.That(plsql.Coverage.Entries.Single().Code).IsEqualTo(PlSqlPackageFrontEnd.ContractFieldUnsitedCode);
        }
        await Assert.That(PlSqlPackageFrontEnd.ContractFieldUnsitedCode).IsEqualTo("plsql-unsited");
    }

    [Test]
    public async Task ContractField_WithUsableLocation_IsPublished_AndExtraFieldsAreSharedByBothEntryPoints() {
        var valid = new SourceLocation(3, 4, 3, 9);
        var single = IngestContract(valid);
        var fact = single.ContractFields.Single();
        await Assert.That((fact.Language, fact.Span!.Line, fact.Span.Column, fact.Span.EndLine, fact.Span.EndColumn))
            .IsEqualTo(("demo", 3, 4, 3, 9));

        var (root, _) = ContractTree(valid);
        var package = PostLoweringIngestion.IngestPackage(
            [new PostLoweringDocument("pkg.pkb", root, [], new Dictionary<(NodeId, bool), ConversionSite>())],
            OracleTypeSystem.Shared, Package(), "demo@1", [], members: _ => 100);
        var column = new ContractField(
            "EXTRA", new ContractScalar("oracle", "NUMBER", ContractScalarFamily.Decimal), new ContractBounds(),
            ContractNullability.Unknown,
            new ContractFieldOrigin(ContractFieldRole.Column, "T.EXTRA", "T.EXTRA", "T.EXTRA",
                new ContractColumnRef(null, "T", "EXTRA"), null, false));
        var extra = new ContractFieldFact("demo", null, column);
        var withExtra = PostLoweringIngestion.Ingest(
            root, OracleTypeSystem.Shared, [], new Dictionary<(NodeId, bool), ConversionSite>(),
            Package(), "demo@1", [], members: _ => 100, extraContractFields: [extra]);
        var packagedWithExtra = PostLoweringIngestion.IngestPackage(
            [new PostLoweringDocument("pkg.pkb", root, [], new Dictionary<(NodeId, bool), ConversionSite>())],
            OracleTypeSystem.Shared, Package(), "demo@1", [], members: _ => 100, extraContractFields: [extra]);

        await Assert.That(withExtra.ContractFields.Select(static item => item.Field.Origin.Identity).ToHashSet())
            .IsEquivalentTo(["P.X", "T.EXTRA"]);
        await Assert.That(packagedWithExtra.Result.ContractFields.Select(static item => item.Field.Origin.Identity).ToHashSet())
            .IsEquivalentTo(["P.X", "T.EXTRA"]);
        await Assert.That(package.Result.ContractFields.Single().Field.Origin.Identity).IsEqualTo("P.X");
    }
}