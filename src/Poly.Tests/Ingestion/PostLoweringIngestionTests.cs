using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Tests.Ingestion;

/// <summary>The shared post-lowering entry: contributed analyzers, the shared conversion pass and the site map.</summary>
public class PostLoweringIngestionTests {
    private static readonly OracleType Text = new OracleCharacterType(OracleCharacterKind.Varchar2, 10);
    private static readonly OracleType Number = new OracleNumberType();

    private static SourcePackage Package(string language = "demo") =>
        new("Demo", language, "/work", null, [new SourceDocument("pkg.pkb", new string('a', 64))]);

    private sealed class StampTypes(Dictionary<Node, ITypeDefinition> types, List<string>? passOrder = null,
        List<CoverageLedgerEntry>? ledger = null, string? addedCode = null) : INodeAnalyzer {
        public string PassName => "StampTypes";

        public void Analyze(AnalysisContext context, Node node) {
            passOrder?.Add(PassName);
            foreach (var (typed, type) in types)
                context.SetResolvedType(typed, type);
            if (addedCode is not null)
                ledger?.Add(new(CoverageEntryKind.ConstructNotWalked, "construct", addedCode, "pkg.pkb"));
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
        var ledger = new List<CoverageLedgerEntry>();
        var sites = new Dictionary<(NodeId, bool), ConversionSite> {
            [(assignment.Id, true)] = new("assignment", new SourceSpan("pkg.pkb", 2, 1, 2, 5), "PKG.P"),
        };
        var result = PostLoweringIngestion.Ingest(
            root, OracleTypeSystem.Shared, [new StampTypes(new() { [value] = Text, [target] = Number }, passOrder, ledger, "X1")],
            sites, Package(), "demo@1", ledger, members: coverage => coverage.Entries.Count == 1 ? 3 : 0);

        var fact = result.Conversions.Single();
        await Assert.That((fact.Language, fact.SourceType, fact.TargetType, fact.Site, fact.Member))
            .IsEqualTo(("demo", "VARCHAR2(10)", "NUMBER", "assignment", "PKG.P"));
        await Assert.That((fact.Span.Line, fact.Span.Column, fact.Span.EndLine, fact.Span.EndColumn)).IsEqualTo((2, 1, 2, 5));
        await Assert.That(passOrder.SequenceEqual(["StampTypes"])).IsTrue();
        await Assert.That(result.Coverage.Entries.Select(static entry => entry.Code).SequenceEqual(["X1"])).IsTrue();
        await Assert.That((result.Totals.Members, result.Totals.MembersCovered)).IsEqualTo((3, 3));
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
}
