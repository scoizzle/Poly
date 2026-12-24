using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Tests.Ingestion;

public class RoslynTreeLoweringTests {
    private static readonly string Repo = FindRepo();

    private static (IngestResult Result, RoslynTreeReport Report) Read(string source, bool includeExplicit = true) {
        using var package = new RoslynPackage(("A.cs", source));
        var request = new SourcePackageRequest(
            "Demo", package.Root, package.Documents, references: RoslynPackage.Core,
            options: new Dictionary<string, string> {
                [RoslynCSharpFrontEnd.IncludeExplicitOption] = includeExplicit ? "true" : "false",
            });
        return new RoslynCSharpFrontEnd().IngestWithTreeReport(request);
    }

    private static IEnumerable<Node> Descendants(Node node) {
        yield return node;
        foreach (var child in node.Children)
            foreach (var descendant in Descendants(child))
                yield return descendant;
    }

    private static string Describe(ConversionFact fact) =>
        $"{fact.SourceType} -> {fact.TargetType}: {fact.Kind}"
        + (fact.InnerKind is ConversionKind.None ? "" : $"/{fact.InnerKind}")
        + $" {fact.Category} return {(fact.IsImplicit ? "implicit" : "explicit")}";

    private static string FindRepo() {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent) {
            if (File.Exists(Path.Combine(directory.FullName, "Poly.slnx")))
                return directory.FullName;
        }
        throw new DirectoryNotFoundException("Poly.slnx is not above the test output.");
    }

    private static (string Path, string Text)[] RepoSources(string project) {
        var root = Path.Combine(Repo, "src", project);
        return [
            .. Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                .Select(file => (Path: Path.GetRelativePath(root, file).Replace('\\', '/'), Text: File.ReadAllText(file)))
                .Where(static file => !file.Path.StartsWith("obj/", StringComparison.Ordinal)
                    && !file.Path.StartsWith("bin/", StringComparison.Ordinal)),
        ];
    }

    [Test]
    public async Task Lowering_Patterns_UseTheSharedNodesAndNoMarkers() {
        const string source = """
            class C {
                bool M(object o, long x, long[] a) {
                    if (o is string t && t.Length > 0) return true;
                    if (x is > 5 and < 10) return true;
                    if (x is not 7) return true;
                    if (o is _) return true;
                    if (o is var v) return v is not null;
                    if (a is [1, .., 3]) return true;
                    bool b = x switch { > 0 => true, _ => false };
                    return o is C { };
                }
            }
            """;
        var (_, report) = Read(source);
        var lowered = report.Documents.Single(static document => document.Document == "A.cs");
        var nodes = Descendants(lowered.Root).ToArray();
        await Assert.That(nodes.OfType<IsPattern>().Any()).IsTrue();
        await Assert.That(nodes.OfType<TypePattern>().Any()).IsTrue();
        await Assert.That(nodes.OfType<ConstantPattern>().Any()).IsTrue();
        await Assert.That(nodes.OfType<RelationalPattern>().Any()).IsTrue();
        await Assert.That(nodes.OfType<LogicalPattern>().Any()).IsTrue();
        await Assert.That(nodes.OfType<DiscardPattern>().Any()).IsTrue();
        await Assert.That(nodes.OfType<VarPattern>().Any()).IsTrue();
        await Assert.That(nodes.OfType<ListPattern>().Any()).IsTrue();
        await Assert.That(nodes.OfType<SlicePattern>().Any()).IsTrue();
        await Assert.That(nodes.OfType<PropertyPattern>().Any()).IsTrue();
        await Assert.That(nodes.OfType<SwitchExpression>().Any()).IsTrue();
        await Assert.That(nodes.OfType<RoslynExpressionFormNode>().Any()).IsFalse();
        await Assert.That(lowered.Gaps).IsEmpty();
    }

    [Test]
    public async Task Lowering_RealDocument_ProducesPolyNodeTreeWithLocationsAndTypes() {
        const string source = """
            class C {
                long M(int x) {
                    long y = x;
                    if (y > 0) { return x; }
                    return y;
                }
            }
            """;
        var (_, report) = Read(source);
        var lowered = report.Documents.Single(static document => document.Document == "A.cs");
        await Assert.That(lowered.Root).IsTypeOf<CompilationUnitNode>();
        var type = lowered.Root.Types.Single();
        await Assert.That(type.Name).IsEqualTo("C");
        var method = type.Methods!.Single();
        await Assert.That(method.Name).IsEqualTo("M");
        await Assert.That(method.Body).IsTypeOf<Block>();

        var nodes = Descendants(lowered.Root).ToArray();
        await Assert.That(nodes.OfType<Assignment>().Any()).IsTrue();
        await Assert.That(nodes.OfType<IfStatement>().Any()).IsTrue();
        await Assert.That(nodes.OfType<Return>().Count()).IsEqualTo(2);
        await Assert.That(nodes.All(static node => node.Location is not null)).IsTrue();
        // The shared analysis metadata records the resolved types, not a C#-private metadata record.
        var local = nodes.OfType<Variable>().First(static variable => variable.Name == "y");
        var resolved = lowered.Analysis.GetResolvedType(local);
        await Assert.That(resolved).IsNotNull();
        await Assert.That(lowered.Analysis.TypeSystem.Spell(resolved!)).IsEqualTo("long");
    }

    [Test]
    public async Task Lowering_UnsupportedConstructs_AreListedAsGaps() {
        const string source = """
            class C {
                long M(int x) => x;
                object N(int x) {
                    return new { Value = x };
                }
            }
            """;
        var (result, report) = Read(source);
        var lowered = report.Documents.Single(static document => document.Document == "A.cs");
        var gaps = lowered.Gaps.Select(static gap => $"{gap.Construct} {gap.Code}").ToArray();
        await Assert.That(gaps.Any(static gap => gap.Contains("AnonymousObjectCreationExpression", StringComparison.Ordinal))).IsTrue();
        // A construct the tree does not represent publishes no fact; the shared tree path is the only authority.
        await Assert.That(result.Conversions.Select(static fact => (fact.SourceType, fact.TargetType, fact.Site)))
            .IsEquivalentTo([("int", "long", "return")]);
    }

    [Test]
    public async Task Lowering_CollectionSwitchAndTargetNew_UseSharedNodes() {
        const string source = """
            using System.Collections.Generic;
            class C {
                long[] A() => [1, 2];
                long[] B(long[] xs) => [.. xs];
                List<int> L() => new();
                object S(bool b) => b switch { true => 1, _ => "" };
            }
            """;
        var (result, report) = Read(source);
        var lowered = report.Documents.Single(static document => document.Document == "A.cs");
        var nodes = Descendants(lowered.Root).ToArray();
        await Assert.That(nodes.OfType<CollectionExpression>().Count()).IsEqualTo(2);
        await Assert.That(nodes.OfType<TargetTypedNew>().Count()).IsEqualTo(1);
        await Assert.That(nodes.OfType<SwitchExpression>().Count()).IsEqualTo(1);
        var facts = result.Conversions.Select(static fact => (fact.SourceType, fact.TargetType, fact.Category)).ToArray();
        await Assert.That(facts.Any(static fact => fact.SourceType == "collection expression" && fact.Category == "csharp.collection-expression")).IsTrue();
        await Assert.That(facts.Any(static fact => fact.SourceType == "new()" && fact.Category == "csharp.target-typed-new")).IsTrue();
        await Assert.That(facts.Any(static fact => fact.SourceType == "switch expression" && fact.Category == "csharp.switch")).IsTrue();
    }

    [Test]
    public async Task Lowering_RepeatedUnsupportedConstructs_KeepEachGapSpan() {
        const string source = """
            class C {
                object M(int x) {
                    var a = new { Value = x };
                    var b = new { Value = x };
                    return a;
                }
            }
            """;
        var (_, report) = Read(source);
        var lowered = report.Documents.Single(static document => document.Document == "A.cs");
        var gaps = lowered.Gaps.Where(static gap => gap.Construct.Contains("AnonymousObjectCreationExpression", StringComparison.Ordinal)).ToArray();
        await Assert.That(gaps.Length).IsEqualTo(2);
        await Assert.That(gaps.Select(static gap => gap.Span).Distinct().Count()).IsEqualTo(2);
        await Assert.That(report.Gaps.Any(static gap => gap.Code == "walker-fallback")).IsFalse();
    }

    [Test]
    public async Task Lowering_ParameterReferencesAndStaticFields_AreNotDeclarationsOrThis() {
        const string source = """
            class C {
                static int S = 1;
                int M(int p) => S + p;
            }
            """;
        var (_, report) = Read(source);
        var lowered = report.Documents.Single(static document => document.Document == "A.cs");
        var method = lowered.Root.Types.Single().Methods!.Single();
        var body = method.Body!;
        var nodes = Descendants(body).ToArray();
        await Assert.That(nodes.OfType<Variable>().Any(static variable => variable.Name == "p")).IsTrue();
        await Assert.That(nodes.OfType<Parameter>().Any(static parameter => parameter.Name == "p")).IsFalse();
        var fieldMember = nodes.OfType<Member>().Single(static member => member.MemberName == "S");
        await Assert.That(fieldMember.Value).IsNotTypeOf<ThisReference>();
    }

    [Test]
    public async Task SharedAnalysis_OnLoweredTree_FindsExpectedConversions() {
        const string source = "class C { long M(int x) => x; }";
        var (_, report) = Read(source);
        var lowered = report.Documents.Single(static document => document.Document == "A.cs");
        var conversions = lowered.Analysis.GetConversions();
        await Assert.That(conversions.Count).IsGreaterThan(0);
        var conversion = conversions.Single(static item => item.SourceType.FullName == "System.Int32"
            && item.TargetType.FullName == "System.Int64");
        await Assert.That(conversion.Kind).IsEqualTo(ConversionKind.Numeric);
        await Assert.That(conversion.Category).IsEqualTo("csharp.numeric.widening");
        await Assert.That(conversion.IsImplicit).IsTrue();
        await Assert.That(lowered.TreeFacts.Any(static fact => fact.SourceType == "int" && fact.TargetType == "long")).IsTrue();
    }

    [Test]
    public async Task SharedAnalysis_CoversNullReferenceAndStatementBodies() {
        const string source = """
            using System;
            using System.Collections.Generic;
            class Disposable : IDisposable { public void Dispose() { } }
            class C {
                string? Null() => null;
                object Reference(string s) => s;
                void Accept(IEnumerable<string> values) { }
                void Call(List<string> values) { Accept(values); }
                long Bodies(List<int> values) {
                    long total = 0;
                    foreach (int value in values) { total = value; }
                    try { total = (long)values[0]; }
                    catch (Exception) { total = 1; }
                    finally { total = 2; }
                    switch (total) {
                        case 1: total = 3; break;
                        default: total = 4; break;
                    }
                    using (var disposable = new Disposable()) { total = 5; }
                    return total;
                }
            }
            """;
        var (result, report) = Read(source);
        var derived = report.TreeDerivedFacts.ToArray();
        var expected = new[] {
            ("null", "string", ConversionSites.Return, "csharp.null"),
            ("string", "object", ConversionSites.Return, "csharp.reference"),
            ("System.Collections.Generic.List<string>", "System.Collections.Generic.IEnumerable<string>",
                ConversionSites.Argument, "csharp.reference"),
        };
        foreach (var (sourceType, targetType, site, category) in expected)
            await Assert.That(derived.Any(fact => fact.SourceType == sourceType && fact.TargetType == targetType
                && fact.Site == site && fact.Category == category)).IsTrue();
        // Every conversion inside foreach, try/catch/finally, switch and using is on the tree.
        await Assert.That(derived.Any(static fact => fact.SourceType == "int" && fact.TargetType == "long"
            && fact.Site == ConversionSites.Assignment)).IsTrue();
        await Assert.That(derived.Any(static fact => fact.SourceType == "int" && fact.TargetType == "long"
            && fact.Site == ConversionSites.Cast)).IsTrue();
        await Assert.That(result.Conversions.Count).IsGreaterThanOrEqualTo(derived.Length);
    }

    [Test]
    public async Task RepresentativeFacts_FromTreeAnalysis_MatchExistingOutputAndArePinned() {
        const string source = "class C { long M(int x) => x; byte N() => 5; object O(int x) => x; }";
        var (result, report) = Read(source);
        var facts = result.Conversions.ToArray();
        await Assert.That(string.Join("\n", facts.Select(static fact => Describe(fact)).Order(StringComparer.Ordinal)))
            .IsEqualTo(string.Join("\n", new[] {
                "int -> long: Numeric csharp.numeric.widening return implicit",
                "int -> byte: Numeric csharp.numeric.constant return implicit",
                "int -> object: ReferenceOrBoxing csharp.boxing return implicit",
            }.Order(StringComparer.Ordinal)));
        await Assert.That(report.TreeDerivedFacts.Count).IsEqualTo(3)
            .Because("every representative conversion is produced by the shared conversion pass on the lowered tree");
        await Assert.That(report.TreeDerivedFacts.Select(static fact => fact.Id).Order(StringComparer.Ordinal)
            .SequenceEqual(facts.Select(static fact => fact.Id).Order(StringComparer.Ordinal))).IsTrue();
    }

    [Test]
    public async Task RealRepoSources_MostPublishedFacts_ComeFromSharedPass() {
        const string usings = "System;System.Collections.Generic;System.IO;System.Linq;System.Net.Http;System.Threading;System.Threading.Tasks;";
        var references = RoslynPackage.Platform.Concat(Directory.GetFiles(AppContext.BaseDirectory, "Poly.*.dll")).ToArray();
        foreach (var project in new[] { "Poly.Introspection", "Poly.Grammar", "Poly.Extensions.Ingestion" }) {
            var sources = RepoSources(project);
            using var package = new RoslynPackage(sources);
            var request = new SourcePackageRequest("Demo", package.Root, package.Documents, references: references,
                options: new Dictionary<string, string> { [RoslynCSharpFrontEnd.GlobalUsingsOption] = usings });
            var (result, report) = new RoslynCSharpFrontEnd().IngestWithTreeReport(request);
            var total = result.Conversions.Count;
            var shared = report.TreeDerivedFacts.Count;
            await Assert.That(total).IsGreaterThan(0).Because($"{project} must publish conversions");
            await Assert.That(shared).IsEqualTo(total)
                .Because($"{project}: every published fact comes from the shared pass on the lowered tree");
        }
    }

    [Test]
    public async Task Lowering_CompoundBoolAssignments_UseBitwiseNodes() {
        const string source = """
            class C {
                bool ok;
                void M() {
                    ok &= true;
                    ok |= false;
                    bool a = ok & true;
                    bool o = ok | false;
                }
            }
            """;
        var (_, report) = Read(source);
        var lowered = report.Documents.Single(static document => document.Document == "A.cs");
        var nodes = Descendants(lowered.Root).ToArray();
        await Assert.That(nodes.OfType<BitwiseAnd>().Count()).IsEqualTo(2);
        await Assert.That(nodes.OfType<BitwiseOr>().Count()).IsEqualTo(2);
        await Assert.That(nodes.OfType<And>().Any()).IsFalse();
        await Assert.That(nodes.OfType<Or>().Any()).IsFalse();
        await Assert.That(lowered.Gaps).IsEmpty();
    }

    [Test]
    public async Task Lowering_PreservesAsyncLocalFunctionAndDiscardShape() {
        const string source = """
            using System.Threading.Tasks;
            class C {
                void M() {
                    async void LocalVoid() { }
                    async Task LocalTask() { await Task.Delay(1); }
                    LocalTask().Wait();
                    LocalVoid();
                    _ = Task.Delay(1);
                }
            }
            """;
        var (_, report) = Read(source);
        var lowered = report.Documents.Single(static document => document.Document == "A.cs");
        var nodes = Descendants(lowered.Root).ToArray();
        var locals = nodes.OfType<Lambda>().Where(static lambda => lambda.IsLocalFunction).ToArray();
        await Assert.That(locals.Length).IsEqualTo(2);
        await Assert.That(locals.All(static lambda => lambda.IsAsync)).IsTrue();
        var types = locals.Select(lambda => lowered.Analysis.GetResolvedType(lambda)?.FullName ?? "").ToArray();
        await Assert.That(types).IsEquivalentTo(["System.Void", "System.Threading.Tasks.Task"]);
        await Assert.That(nodes.OfType<Assignment>().Any(static assignment =>
            assignment.Destination is Variable { Name: "_" })).IsTrue();
        await Assert.That(lowered.Gaps).IsEmpty();
    }
}
