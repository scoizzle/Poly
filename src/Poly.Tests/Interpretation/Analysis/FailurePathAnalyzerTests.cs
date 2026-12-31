using Microsoft.CodeAnalysis.CSharp;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;
using Poly.Extensions.PlSql.Binding;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Tests.Ingestion;
using Poly.Tests.PlSql;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Interpretation.Analysis;

public class FailurePathAnalyzerTests {
    private static (IngestResult Result, AnalysisResult Analysis, RoslynTreeDocument Document) Analyze(string source) {
        using var package = new RoslynPackage(("A.cs", source));
        var request = new SourcePackageRequest("Demo", package.Root, package.Documents, references: RoslynPackage.Core);
        var (result, report) = new RoslynCSharpFrontEnd().IngestWithTreeReport(request);
        var document = report.Documents.Single();
        return (result, document.Analysis, document);
    }

    private static IEnumerable<Node> Descendants(Node node) {
        yield return node;
        foreach (var child in node.Children)
            foreach (var descendant in Descendants(child))
                yield return descendant;
    }

    private static string RepoRoot() {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent) {
            if (File.Exists(Path.Combine(directory.FullName, "Poly.slnx")))
                return directory.FullName;
        }
        throw new DirectoryNotFoundException("Poly.slnx is not above the test output.");
    }

    private static CatchClause SingleClause(RoslynTreeDocument document) =>
        Descendants(document.Root).OfType<TryCatchFinally>().First().CatchClauses!.First();

    [Test]
    public async Task EmptyCatch_ReportsSwallowedFailureWarningAndMetadata() {
        const string source = "class C { void M() { try { } catch (System.Exception) { } } }";
        var (result, analysis, document) = Analyze(source);
        var failure = result.Failures.Single();
        await Assert.That(failure.Kind).IsEqualTo(FailurePathKind.SwallowedFailure);
        await Assert.That(failure.Code).IsEqualTo("FLP0001");
        await Assert.That(failure.Severity).IsEqualTo(FailurePathSeverity.Warning);
        await Assert.That(failure.Site).IsEqualTo("csharp.catch.empty");
        await Assert.That(failure.Category).IsEqualTo("csharp.swallowed-failure");
        await Assert.That(failure.Propagation).IsEqualTo(FailurePropagation.Swallowed);
        await Assert.That(failure.Member).IsEqualTo("C.M()");
        await Assert.That(failure.Handler).IsNotNull();
        await Assert.That(failure.Handler!.CatchesAll).IsTrue();
        await Assert.That(failure.Handler!.BodyEmpty).IsTrue();
        await Assert.That(failure.Handler!.Outcome).IsEqualTo(FailureHandlerOutcome.ReturnsNormally);
        await Assert.That(failure.Handler!.ExceptionNames.ToArray()).IsEquivalentTo(["System.Exception"]);

        await Assert.That(analysis.GetFailurePaths().Single()).IsEqualTo(analysis.GetFailurePathMetadata(SingleClause(document).Body));
        await Assert.That(analysis.FindFailurePaths(FailurePathKind.SwallowedFailure).Count).IsEqualTo(1);
        await Assert.That(analysis.FindFailurePaths(FailurePathKind.ExceptionOriginLost)).IsEmpty();
        var diagnostic = analysis.Diagnostics.Single(static item => item.Code == "FLP0001");
        await Assert.That(diagnostic.Severity).IsEqualTo(DiagnosticSeverity.Warning);
        await Assert.That(diagnostic.Node).IsEqualTo(SingleClause(document).Body);
        var catalog = analysis.GetModuleMetadata<FailurePathCatalogMetadata>()!;
        await Assert.That(catalog.Candidates.Count).IsEqualTo(1);
        await Assert.That(catalog.Findings.Count).IsEqualTo(1);
    }

    [Test]
    public async Task CatchAllNonEmptyNormalReturn_IsWarningAtReturnsNormallySite() {
        const string source = "class C { void M() { try { } catch (System.Exception) { System.Console.WriteLine(\"x\"); } } }";
        var (result, _, _) = Analyze(source);
        var failure = result.Failures.Single();
        await Assert.That(failure.Severity).IsEqualTo(FailurePathSeverity.Warning);
        await Assert.That(failure.Site).IsEqualTo("csharp.catch.returns-normally");
        await Assert.That(failure.Handler!.BodyEmpty).IsFalse();
        await Assert.That(failure.Handler!.CatchesAll).IsTrue();
        await Assert.That(failure.Handler!.HasFilter).IsFalse();
        await Assert.That(failure.Handler!.Outcome).IsEqualTo(FailureHandlerOutcome.ReturnsNormally);
    }

    [Test]
    public async Task SpecificTypedNonEmptyNormalReturn_IsHint() {
        const string source = "class C { void M() { try { } catch (System.InvalidOperationException) { System.Console.WriteLine(\"x\"); } } }";
        var (result, _, _) = Analyze(source);
        var failure = result.Failures.Single();
        await Assert.That(failure.Severity).IsEqualTo(FailurePathSeverity.Hint);
        await Assert.That(failure.Site).IsEqualTo("csharp.catch.returns-normally");
        await Assert.That(failure.Handler!.CatchesAll).IsFalse();
        await Assert.That(failure.Handler!.ExceptionNames.ToArray()).IsEquivalentTo(["System.InvalidOperationException"]);
        await Assert.That(failure.Handler!.Outcome).IsEqualTo(FailureHandlerOutcome.ReturnsNormally);
    }

    [Test]
    public async Task ReturnWithValue_IsReturnsValueOutcome() {
        const string source = "class C { int M() { try { return 0; } catch { return 1; } } }";
        var (result, _, _) = Analyze(source);
        var failure = result.Failures.Single();
        await Assert.That(failure.Handler!.Outcome).IsEqualTo(FailureHandlerOutcome.ReturnsValue);
        await Assert.That(failure.Handler!.BodyEmpty).IsFalse();
        await Assert.That(failure.Site).IsEqualTo("csharp.catch.returns-normally");
        await Assert.That(failure.Severity).IsEqualTo(FailurePathSeverity.Hint);
    }

    [Test]
    public async Task CatchAllReturningValue_IsHintNotWarning() {
        const string source = "class C { bool M() { try { return true; } catch (System.Exception) { return false; } } }";
        var (result, analysis, _) = Analyze(source);
        var failure = result.Failures.Single();
        await Assert.That(failure.Handler!.CatchesAll).IsTrue();
        await Assert.That(failure.Handler!.Outcome).IsEqualTo(FailureHandlerOutcome.ReturnsValue);
        await Assert.That(failure.Severity).IsEqualTo(FailurePathSeverity.Hint);
        await Assert.That(analysis.Diagnostics.Single(static item => item.Code == "FLP0001").Severity)
            .IsEqualTo(DiagnosticSeverity.Hint);
    }

    [Test]
    public async Task ReturnWithoutValue_IsReturnsNormallyOutcome() {
        const string source = "class C { void M() { try { } catch { return; } } }";
        var (result, _, _) = Analyze(source);
        var failure = result.Failures.Single();
        await Assert.That(failure.Handler!.Outcome).IsEqualTo(FailureHandlerOutcome.ReturnsNormally);
        await Assert.That(failure.Handler!.BodyEmpty).IsFalse();
        await Assert.That(failure.Site).IsEqualTo("csharp.catch.returns-normally");
    }

    [Test]
    public async Task FilteredCatch_IsNotCatchAll() {
        const string source = "class C { void M(int x) { try { } catch (System.Exception) when (x > 0) { System.Console.WriteLine(\"x\"); } } }";
        var (result, _, _) = Analyze(source);
        var failure = result.Failures.Single();
        await Assert.That(failure.Severity).IsEqualTo(FailurePathSeverity.Hint);
        await Assert.That(failure.Handler!.HasFilter).IsTrue();
        await Assert.That(failure.Handler!.CatchesAll).IsFalse();
        await Assert.That(failure.Site).IsEqualTo("csharp.catch.returns-normally");
    }

    [Test]
    public async Task FilterExpression_ConversionsAreRecorded() {
        const string source = """
            class C {
                long M() {
                    long x = 0;
                    try { return 0; }
                    catch (System.Exception) when ((x = 1) > 0) { return x; }
                    return x;
                }
            }
            """;
        var (result, _, _) = Analyze(source);
        var line = source.Split('\n').ToList().FindIndex(static text => text.Contains("when", StringComparison.Ordinal)) + 1;
        var filterConversion = result.Conversions.Single(static conversion =>
            conversion is { SourceType: "int", TargetType: "long", Site: "assignment" });
        await Assert.That(filterConversion.Span.Line).IsEqualTo(line);
    }

    [Test]
    public async Task LocalSourceHelperCall_ReturningNormally_ReportsInterproceduralFinding() {
        const string source = "class C { void M() { try { } catch (System.Exception) { Helper(); } } void Helper() { } }";
        var (result, analysis, document) = Analyze(source);
        var failure = result.Failures.Single();
        var callable = result.Callables.Single(static item => item.Member == "C.Helper");
        await Assert.That(failure.Kind).IsEqualTo(FailurePathKind.SwallowedFailure);
        await Assert.That(failure.Site).IsEqualTo("csharp.catch.returns-normally");
        await Assert.That(failure.Propagation).IsEqualTo(FailurePropagation.Swallowed);
        await Assert.That(failure.Traits.HasFlag(FailurePathTraits.Interprocedural)).IsTrue();
        await Assert.That(failure.Crossing!.CrossesCall).IsTrue();
        await Assert.That(failure.Crossing.Callee).IsEqualTo(callable.Id);
        await Assert.That(callable.ReturnsNormally).IsTrue();
        await Assert.That(callable.AlwaysRaises).IsFalse();
        await Assert.That(callable.Unknown).IsFalse();
        await Assert.That(analysis.GetFailurePaths().Single().Traits.HasFlag(FailurePathTraits.Interprocedural)).IsTrue();
        await Assert.That(analysis.Diagnostics.Any(static item =>
                item.Code == "FLP0001" && item.Severity == DiagnosticSeverity.Warning))
            .IsTrue();
        await Assert.That(analysis.GetFailurePathMetadata(SingleClause(document).Body)!.Crossing!.Callee)
            .IsEqualTo(callable.Id);
    }

    [Test]
    public async Task NamedParamsExpandedCall_HandlesCaughtException_ButUnusedExceptionStillFires() {
        const string source = """
            using System;
            public static class ParamsLog {
                static void LogP(object? exception, object? message, params object?[] args) { }
                public static void A() {
                    try { } catch (Exception ex) {
                        LogP(exception: ex, message: "m", "corr", ex.Message);
                    }
                }
                public static void B() {
                    try { } catch (Exception ex) {
                        var message = ex.Message;
                        LogP(exception: null, message: "m", "corr", "x");
                    }
                }
            }
            """;
        var (result, _, _) = Analyze(source);
        await Assert.That(result.Coverage.IsComplete).IsTrue();
        await Assert.That(result.Failures.Select(static failure => failure.Member ?? "").ToArray()).IsEquivalentTo(["ParamsLog.B()"]);
    }

    [Test]
    public async Task ConditionalExpressionArgument_HandlesCaughtException_ButConditionalBranchStillFires() {
        const string source = """
            using System;
            public static class CondCatch {
                static void Handle(Exception e) { }
                static void Log(string s) { }
                public static void A(bool flag) {
                    try { } catch (Exception e) {
                        Handle(e is ArgumentException ? new Exception("x", e) : new Exception("x", e));
                    }
                }
                public static void Alias() {
                    try { } catch (Exception e) {
                        Handle(e is ArgumentException a ? a : new Exception("x", e));
                    }
                }
                public static void B(bool flag) {
                    try { } catch (Exception e) {
                        Handle(flag ? new Exception("x", e) : new Exception("y"));
                    }
                }
                public static void C(bool flag) {
                    try { } catch (Exception e) {
                        if (flag) Handle(e);
                    }
                }
                public static void D() {
                    try { } catch (Exception e) {
                        var message = e.Message;
                    }
                }
                public static void E() {
                    try { } catch (Exception e) {
                        Log(e is ArgumentException ? "a" : "b");
                    }
                }
                public static bool Parse(out string error) {
                    error = "";
                    try { return true; } catch (Exception e) {
                        error = e is ArgumentException ? e.Message : $"failed: {e.Message}";
                        return false;
                    }
                }
            }
            """;
        var (result, _, _) = Analyze(source);
        await Assert.That(result.Failures.Select(static failure => failure.Member ?? "").Order(StringComparer.Ordinal).ToArray())
            .IsEquivalentTo(["CondCatch.B(bool)", "CondCatch.C(bool)", "CondCatch.D()", "CondCatch.E()"]);
    }

    [Test]
    public async Task EmptyStatementAndNestedEmptyBlock_AreBodyEmpty() {
        const string source = "class C { void A() { try { } catch { ; } } void B() { try { } catch { { } } } }";
        var (result, _, _) = Analyze(source);
        await Assert.That(result.Failures.Count).IsEqualTo(2);
        await Assert.That(result.Failures.All(static fact =>
                fact is { Site: "csharp.catch.empty", Severity: FailurePathSeverity.Warning }
                && fact.Handler is { BodyEmpty: true, Outcome: FailureHandlerOutcome.ReturnsNormally }))
            .IsTrue();
    }

    [Test]
    public async Task NestedHandlers_AreIndependentFindings() {
        const string source = """
            class C {
                void M() {
                    try { }
                    catch (System.Exception) {
                        try { }
                        catch (System.InvalidOperationException) { System.Console.WriteLine("inner"); }
                    }
                }
            }
            """;
        var (result, _, _) = Analyze(source);
        await Assert.That(result.Failures.Count).IsEqualTo(2);
        await Assert.That(result.Failures[0].Severity).IsEqualTo(FailurePathSeverity.Warning);
        await Assert.That(result.Failures[0].Site).IsEqualTo("csharp.catch.returns-normally");
        await Assert.That(result.Failures[1].Severity).IsEqualTo(FailurePathSeverity.Hint);
        await Assert.That(result.Failures[1].Site).IsEqualTo("csharp.catch.returns-normally");
        await Assert.That(result.Failures.Select(static fact => fact.Member).Distinct().Single()).IsEqualTo("C.M()");
    }

    private static AnalysisResult AnalyzeTree(Node root) =>
        SharedPackageAnalysis.Analyze(root, CSharpTypeSystem.Shared);

    private sealed record OpaqueLeaf : ExtensionNode {
        public override IEnumerable<Node> Children => [];
    }

    [Test]
    public async Task OpaqueExtensionNodeOnNormalPath_ClearsFinding() {
        var root = new TryCatchFinally(new Block(),
            [new CatchClause(null, null, new Block(new OpaqueLeaf()))]);
        var analysis = AnalyzeTree(root);
        await Assert.That(analysis.GetFailurePaths()).IsEmpty();
        var candidate = analysis.GetModuleMetadata<FailurePathCatalogMetadata>()!.Candidates.Single();
        await Assert.That(candidate.Propagation).IsEqualTo(FailurePropagation.Unknown);
        await Assert.That(candidate.Clearance).IsEqualTo(FailurePathClearance.UnknownCallee);
    }

    [Test]
    public async Task UnresolvedSpecificException_IsHintNotCatchAll() {
        var body = new Block(new Return());
        var root = new TryCatchFinally(new Block(),
            [new CatchClause(new TypeReference("Missing.CustomException"), "ex", body)]);
        var analysis = AnalyzeTree(root);
        var failure = analysis.GetFailurePaths().Single();
        await Assert.That(failure.Severity).IsEqualTo(FailurePathSeverity.Hint);
        await Assert.That(failure.Handler!.CatchesAll).IsFalse();
        await Assert.That(failure.Handler!.ExceptionNames.ToArray()).IsEquivalentTo(["Missing.CustomException"]);
        var diagnostic = analysis.Diagnostics.Single(static item => item.Code == "FLP0001");
        await Assert.That(diagnostic.Severity).IsEqualTo(DiagnosticSeverity.Hint);
    }

    [Test]
    public async Task BareCatch_RemainsCatchAllWarning() {
        var root = new TryCatchFinally(new Block(),
            [new CatchClause(null, null, new Block(new Return()))]);
        var analysis = AnalyzeTree(root);
        var failure = analysis.GetFailurePaths().Single();
        await Assert.That(failure.Severity).IsEqualTo(FailurePathSeverity.Warning);
        await Assert.That(failure.Handler!.CatchesAll).IsTrue();
        await Assert.That(failure.Site).IsEqualTo("csharp.catch.returns-normally");
    }

    [Test]
    public async Task LockCheckedAndLocalFunctionBodies_AreWalkedNotOpaque() {
        const string source = """
            class C {
                object o = new object();
                int a;
                void A() { try { } catch { lock (o) { a++; } } }
                void B() { try { } catch { checked { a++; } } }
                void C() { try { } catch { int L() => 1; } }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        await Assert.That(result.Failures.Count).IsEqualTo(3);
        await Assert.That(result.Failures.All(static failure =>
                failure.Severity == FailurePathSeverity.Warning
                && failure.Site == "csharp.catch.returns-normally"
                && failure.Propagation == FailurePropagation.Swallowed
                && failure.Handler is { CatchesAll: true, BodyEmpty: false, Outcome: FailureHandlerOutcome.ReturnsNormally }))
            .IsTrue();
        await Assert.That(analysis.GetFailurePaths().All(static item =>
                item.Clearance == FailurePathClearance.None)).IsTrue();
        await Assert.That(result.Failures.Select(static failure => failure.Member).Distinct().Count()).IsEqualTo(3);
    }

    [Test]
    public async Task ClearingCallsInsideLockAndChecked_ReportInterproceduralFindings() {
        const string source = """
            class C {
                object o = new object();
                void A() { try { } catch { lock (o) { Helper(); } } }
                void B() { try { } catch { checked { Helper(); } } }
                void Helper() { }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        await Assert.That(result.Failures.Count).IsEqualTo(2);
        await Assert.That(result.Failures.All(static failure =>
                failure.Traits.HasFlag(FailurePathTraits.Interprocedural)
                && failure.Crossing is { CrossesCall: true, Callee: not null }))
            .IsTrue();
        var candidates = analysis.GetModuleMetadata<FailurePathCatalogMetadata>()!.Candidates;
        await Assert.That(candidates.Count).IsEqualTo(2);
        await Assert.That(candidates.All(static candidate =>
                candidate.Propagation == FailurePropagation.Unknown
                && candidate.Clearance == FailurePathClearance.UnknownCallee))
            .IsTrue();
    }

    [Test]
    public async Task PartialBranchClearing_DoesNotClearTheHandler() {
        const string source = """
            class C {
                int a;
                void M() { try { } catch { if (a > 0) Foo(); } }
                void Foo() { }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        var failure = result.Failures.Single();
        await Assert.That(failure.Propagation).IsEqualTo(FailurePropagation.Swallowed);
        await Assert.That(analysis.GetFailurePaths().Single().Clearance).IsEqualTo(FailurePathClearance.None);
        await Assert.That(failure.Handler!.CatchesAll).IsTrue();
        await Assert.That(analysis.Diagnostics.Any(static item =>
                item.Code == "FLP0001" && item.Severity == DiagnosticSeverity.Warning))
            .IsTrue();
    }

    [Test]
    public async Task AllBranchesClearing_ReportInterproceduralFinding() {
        const string source = """
            class C {
                int a;
                void M() { try { } catch { if (a > 0) Foo(); else Bar(); } }
                void Foo() { }
                void Bar() { }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        var failure = result.Failures.Single();
        var callees = result.Callables.Select(static callable => callable.Id).ToHashSet(StringComparer.Ordinal);
        await Assert.That(failure.Traits.HasFlag(FailurePathTraits.Interprocedural)).IsTrue();
        await Assert.That(failure.Crossing!.CrossesCall).IsTrue();
        await Assert.That(callees.Contains(failure.Crossing.Callee!)).IsTrue();
        var candidate = analysis.GetModuleMetadata<FailurePathCatalogMetadata>()!.Candidates.Single();
        await Assert.That(candidate.Propagation).IsEqualTo(FailurePropagation.Unknown);
        await Assert.That(candidate.Clearance).IsEqualTo(FailurePathClearance.UnknownCallee);
        await Assert.That(candidate.ClearingPaths!.Count).IsEqualTo(2);
    }

    [Test]
    public async Task DirectUnknownCallThenReturn_ReportsInterproceduralFinding() {
        const string source = """
            class C {
                void M() { try { } catch { Foo(); return; } }
                void Foo() { }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        var failure = result.Failures.Single();
        await Assert.That(failure.Traits.HasFlag(FailurePathTraits.Interprocedural)).IsTrue();
        await Assert.That(failure.Crossing!.CrossesCall).IsTrue();
        await Assert.That(failure.Crossing.Callee).IsEqualTo(result.Callables.Single(static callable => callable.Member == "C.Foo").Id);
        var candidate = analysis.GetModuleMetadata<FailurePathCatalogMetadata>()!.Candidates.Single();
        await Assert.That(candidate.Propagation).IsEqualTo(FailurePropagation.Unknown);
        await Assert.That(candidate.Clearance).IsEqualTo(FailurePathClearance.UnknownCallee);
    }

    [Test]
    public async Task ReturnPaths_MustAllClearToClearTheHandler() {
        const string source = """
            class C {
                int a;
                void M() { try { } catch { if (a > 0) Foo(); return; } }
                void Foo() { }
            }
            """;
        var (result, _, _) = Analyze(source);
        await Assert.That(result.Failures.Single().Propagation).IsEqualTo(FailurePropagation.Swallowed);
    }

    [Test]
    public async Task ConstantConditionsAndInfiniteLoops_AlwaysThrowWithoutFinding() {
        const string source = """
            class C {
                int a;
                void A() { try { } catch { if (true) throw; } }
                void B() { try { } catch { while (true) { throw; } } }
                void C1() { try { } catch { for (;;) { throw; } } }
                void D() { try { } catch { while (true) { } } }
                void E() { try { } catch { while (true) { if (a > 0) throw; } } }
                void F() { try { } catch { while (true) { if (a > 0) continue; throw; } } }
                void G() { try { } catch { do { } while (true); } }
                void H() { try { } catch { do { throw; } while (false); } }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        await Assert.That(result.Failures).IsEmpty();
        await Assert.That(analysis.GetModuleMetadata<FailurePathCatalogMetadata>()!.Candidates).IsEmpty();
    }

    [Test]
    public async Task ConstantFalseConditionsAndBreakPaths_CompleteNormallyAndReport() {
        const string source = """
            class C {
                int a;
                void A() { try { } catch { if (false) throw; } }
                void B() { try { } catch { while (false) { throw; } } }
                void C1() { try { } catch { while (true) { break; } } }
                void D() { try { } catch { do { break; } while (true); } }
                void E() { try { } catch { for (; false; ) { throw; } } }
                void F() { try { } catch { while (true) { if (a > 0) break; throw; } } }
            }
            """;
        var (result, _, _) = Analyze(source);
        await Assert.That(result.Failures.Count).IsEqualTo(6);
        await Assert.That(result.Failures.All(static failure =>
                failure.Severity == FailurePathSeverity.Warning
                && failure.Site == "csharp.catch.returns-normally"
                && failure.Propagation == FailurePropagation.Swallowed
                && failure.Handler is { CatchesAll: true }))
            .IsTrue();
    }

    [Test]
    public async Task FinallyThrowOrReturn_ReplacesPendingCompletion() {
        const string source = """
            class C {
                void A() { try { } catch { try { } finally { throw new System.Exception(); } } }
                void B() { try { } catch { try { return; } finally { throw new System.Exception(); } } }
                void C1() { try { } catch { try { return; } finally { } } }
            }
            """;
        var (result, _, _) = Analyze(source);
        var failure = result.Failures.Single();
        await Assert.That(failure.Member).IsEqualTo("C.C1()");
        await Assert.That(failure.Handler!.Outcome).IsEqualTo(FailureHandlerOutcome.ReturnsNormally);
        await Assert.That(failure.Severity).IsEqualTo(FailurePathSeverity.Warning);
        await Assert.That(failure.Site).IsEqualTo("csharp.catch.returns-normally");
    }

    [Test]
    public async Task SwitchArms_BreakAndThrowFlow() {
        const string allThrowWithDefault = """
            class C {
                void M(int x) {
                    try { }
                    catch { switch (x) { case 1: throw new System.Exception(); default: throw new System.Exception(); } }
                }
            }
            """;
        var (withDefault, withDefaultAnalysis, _) = Analyze(allThrowWithDefault);
        await Assert.That(withDefault.Failures).IsEmpty();
        await Assert.That(withDefaultAnalysis.GetModuleMetadata<FailurePathCatalogMetadata>()!.Candidates).IsEmpty();

        const string throwingWithoutDefault = """
            class C {
                void M(int x) {
                    try { }
                    catch { switch (x) { case 1: throw new System.Exception(); } }
                }
            }
            """;
        var (withoutDefault, _, _) = Analyze(throwingWithoutDefault);
        await Assert.That(withoutDefault.Failures.Single().Severity).IsEqualTo(FailurePathSeverity.Warning);

        const string breakArms = """
            class C {
                void M(int x) {
                    try { }
                    catch { switch (x) { case 1: break; default: break; } }
                }
            }
            """;
        var (breaks, _, _) = Analyze(breakArms);
        await Assert.That(breaks.Failures.Single().Severity).IsEqualTo(FailurePathSeverity.Warning);

        const string mixedClearing = """
            class C {
                int a;
                void M(int x) { try { } catch { switch (x) { case 1: Foo(); break; default: break; } } }
                void Foo() { }
            }
            """;
        var (mixed, mixedAnalysis, _) = Analyze(mixedClearing);
        await Assert.That(mixed.Failures.Single().Propagation).IsEqualTo(FailurePropagation.Swallowed);
        await Assert.That(mixedAnalysis.GetModuleMetadata<FailurePathCatalogMetadata>()!.Candidates.Single().Clearance)
            .IsEqualTo(FailurePathClearance.None);
    }

    [Test]
    public async Task AllPathsThrow_ProduceNoFindingOrCandidate() {
        const string source = """
            class C {
                void A() { try { } catch { throw; } }
                void B() { try { } catch { throw new System.InvalidOperationException(); } }
                void D(bool b) { try { } catch { if (b) throw; else throw new System.InvalidOperationException(); } }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        await Assert.That(result.Failures).IsEmpty();
        await Assert.That(analysis.GetFailurePaths()).IsEmpty();
        var catalog = analysis.GetModuleMetadata<FailurePathCatalogMetadata>()!;
        await Assert.That(catalog.Candidates).IsEmpty();
    }

    [Test]
    public async Task PlSqlIngest_ProducesConversionsAndOthersNullFinding() {
        const string source = "CREATE PROCEDURE p IS n NUMBER := '1'; BEGIN n := '2'; EXCEPTION WHEN OTHERS THEN NULL; END;\n/\n";
        using var package = new PlSqlSourcePackage(("a.sql", source));
        var result = package.Ingest();
        var failure = result.Failures.Single();
        await Assert.That(failure.Kind).IsEqualTo(FailurePathKind.SwallowedFailure);
        await Assert.That(failure.Site).IsEqualTo("plsql.handler.others-null");
        await Assert.That(failure.Severity).IsEqualTo(FailurePathSeverity.Warning);
        await Assert.That(failure.Category).IsEqualTo("plsql.handler");
        await Assert.That(result.Conversions.Count(static fact => fact is { SourceType: "CHAR(1)", TargetType: "NUMBER" })).IsEqualTo(2);
        await Assert.That(result.Conversions.All(static fact => fact.Language == "plsql")).IsTrue();
    }

    [Test]
    public async Task PublicFixture_DisposeHelper_HasSwallowedCatchAndRecordedCoverage() {
        var fixture = Path.Combine(RepoRoot(), "src/Poly.Tests/Fixtures/PublicSources/csharp/Polly/DisposeHelper.cs.txt");
        using var package = new RoslynPackage(("A.cs", ""));
        File.Copy(fixture, Path.Combine(package.Root, "A.cs"), overwrite: true);
        var first = package.Ingest();
        var second = package.Ingest();
        await Assert.That(first.Failures.Select(static fact => fact.Id).SequenceEqual(second.Failures.Select(static fact => fact.Id))).IsTrue();
        var failure = first.Failures.Single();
        await Assert.That(failure.Kind).IsEqualTo(FailurePathKind.SwallowedFailure);
        await Assert.That(failure.Code).IsEqualTo("FLP0001");
        await Assert.That(failure.Severity).IsEqualTo(FailurePathSeverity.Warning);
        await Assert.That(failure.Site).IsEqualTo("csharp.catch.empty");
        await Assert.That(failure.Category).IsEqualTo("csharp.swallowed-failure");
        await Assert.That(failure.Propagation).IsEqualTo(FailurePropagation.Swallowed);
        // The fixture has no using System, so its catch(Exception) type does not resolve and is not a catch-all.
        await Assert.That(failure.Handler!.CatchesAll).IsFalse();
        await Assert.That(failure.Handler!.BodyEmpty).IsTrue();
        await Assert.That(failure.Handler!.Outcome).IsEqualTo(FailureHandlerOutcome.ReturnsNormally);
        await Assert.That(failure.Member).IsEqualTo("Polly.Utils.DisposeHelper.TryDisposeSafeAsync<T>(T, bool)");
        await Assert.That(failure.Span.Document).IsEqualTo("A.cs");
        await Assert.That(failure.Span.Line).IsEqualTo(36);
        (CoverageEntryKind Kind, string Construct, string Code, string? Document, int? Line, string? Member)[] coverage = [
            .. first.Coverage.Entries.Select(static entry => (entry.Kind, entry.Construct, entry.Code, entry.Document, entry.Span?.Line, entry.Member)),
        ];
        (CoverageEntryKind, string, string, string?, int?, string?)[] expectedCoverage = [
            (CoverageEntryKind.DocumentHasErrors, "compilation", "CS0246", "A.cs", 7, null),
            (CoverageEntryKind.DocumentHasErrors, "compilation", "CS0161", "A.cs", 7, null),
            (CoverageEntryKind.UnresolvedReferences, "unresolved-references", "CS0246", "A.cs", 31,
                "Polly.Utils.DisposeHelper.TryDisposeSafeAsync<T>(T, bool)"),
        ];
        await Assert.That(coverage.SequenceEqual(expectedCoverage)).IsTrue();
        await Assert.That(first.Coverage.IsComplete).IsFalse();
        await Assert.That(second.Coverage.Entries.Select(static entry => (entry.Kind, entry.Construct, entry.Code, entry.Document, entry.Span?.Line, entry.Member))
            .SequenceEqual(expectedCoverage)).IsTrue();
        await Assert.That(first.Conversions.Count).IsEqualTo(second.Conversions.Count);
    }

    [Test]
    public async Task PublicFixture_PlSql_StillIngestsItsConversionsAndRecordsHandlers() {
        var fixture = Path.Combine(RepoRoot(), "src/Poly.Tests/Fixtures/PublicSources/plsql/utPLSQL/ut_metadata.pkb.txt");
        using var package = new PlSqlSourcePackage(("ut_metadata.pkb", File.ReadAllText(fixture)));
        var first = package.Ingest();
        var second = package.Ingest();
        await Assert.That(first.Failures.Count).IsEqualTo(4);
        await Assert.That(first.Failures.Select(static fact => fact.Id).SequenceEqual(second.Failures.Select(static fact => fact.Id))).IsTrue();
        await Assert.That(first.Conversions.Count).IsGreaterThan(0);
        await Assert.That(first.Conversions.Select(static fact => fact.Id).SequenceEqual(second.Conversions.Select(static fact => fact.Id))).IsTrue();
        await Assert.That(first.Coverage.IsComplete).IsEqualTo(second.Coverage.IsComplete);
    }

    [Test]
    public async Task Rules_CSharpAndOracle_AnswerTheContract() {
        var compilation = CSharpCompilation.Create("Demo", references: RoslynReferences.Core);
        var types = new RoslynTypeSystem(compilation);
        var csharp = types.Rule<IFailurePathRules>()!;
        await Assert.That(csharp.Language).IsEqualTo("csharp");
        await Assert.That(csharp.Supports(FailurePathKind.SwallowedFailure)).IsTrue();
        await Assert.That(csharp.Supports(FailurePathKind.ExceptionOriginLost)).IsTrue();
        await Assert.That(csharp.Supports(FailurePathKind.UnobservedTask)).IsTrue();
        await Assert.That(csharp.Supports(FailurePathKind.AsyncVoid)).IsTrue();
        await Assert.That(csharp.Supports(FailurePathKind.TransactionInHandler)).IsFalse();
        await Assert.That(csharp.Supports(FailurePathKind.BoundaryReachability)).IsFalse();
        await Assert.That(csharp.Supports(FailurePathKind.NullNotInSubquery)).IsFalse();
        await Assert.That(csharp.Supports(FailurePathKind.NullNotInList)).IsFalse();
        await Assert.That(csharp.Supports(FailurePathKind.NullableColumnComparison)).IsFalse();
        await Assert.That(csharp.Supports(FailurePathKind.NullLiteralComparison)).IsFalse();
        await Assert.That(csharp.Supports(FailurePathKind.NullableVariableComparison)).IsFalse();
        await Assert.That(csharp.IsCatchAll(null, false)).IsTrue();
        await Assert.That(csharp.IsCatchAll(null, true)).IsFalse();
        await Assert.That(csharp.HandlerSite(true, false, false)).IsEqualTo("csharp.catch.empty");
        await Assert.That(csharp.HandlerSite(false, false, false)).IsEqualTo("csharp.catch.returns-normally");
        await Assert.That(csharp.ClassifyCall(null)).IsEqualTo(FailureCallKind.Unknown);
        await Assert.That(csharp.TaskLikeOf(types.Resolve("System.Threading.Tasks.Task")!)).IsEqualTo(FailureTaskKind.Task);
        await Assert.That(csharp.TaskLikeOf(types.Resolve("System.Threading.Tasks.Task`1")!)).IsEqualTo(FailureTaskKind.TaskOfT);
        await Assert.That(csharp.TaskLikeOf(types.Resolve("System.Threading.Tasks.ValueTask")!)).IsEqualTo(FailureTaskKind.ValueTask);
        await Assert.That(csharp.TaskLikeOf(types.Resolve("System.Threading.Tasks.ValueTask`1")!)).IsEqualTo(FailureTaskKind.ValueTaskOfT);
        await Assert.That(csharp.TaskLikeOf(types.Resolve("System.String")!)).IsEqualTo(FailureTaskKind.None);
        await Assert.That(csharp.IsVoid(types.Resolve("System.Void")!)).IsTrue();
        await Assert.That(csharp.IsVoid(types.Resolve("System.String")!)).IsFalse();

        var oracle = OracleTypeSystem.Shared.Rule<IFailurePathRules>()!;
        await Assert.That(oracle.Language).IsEqualTo("plsql");
        await Assert.That(oracle.Supports(FailurePathKind.SwallowedFailure)).IsTrue();
        await Assert.That(oracle.Supports(FailurePathKind.ExceptionOriginLost)).IsFalse();
        await Assert.That(oracle.Supports(FailurePathKind.UnobservedTask)).IsFalse();
        await Assert.That(oracle.Supports(FailurePathKind.AsyncVoid)).IsFalse();
        await Assert.That(oracle.Supports(FailurePathKind.TransactionInHandler)).IsTrue();
        await Assert.That(oracle.Supports(FailurePathKind.BoundaryReachability)).IsFalse();
        await Assert.That(oracle.Supports(FailurePathKind.NullNotInSubquery)).IsTrue();
        await Assert.That(oracle.Supports(FailurePathKind.NullNotInList)).IsTrue();
        await Assert.That(oracle.Supports(FailurePathKind.NullableColumnComparison)).IsTrue();
        await Assert.That(oracle.Supports(FailurePathKind.NullLiteralComparison)).IsTrue();
        await Assert.That(oracle.Supports(FailurePathKind.NullableVariableComparison)).IsTrue();
        await Assert.That(oracle.IsCatchAll(null, false)).IsTrue();
        await Assert.That(oracle.IsCatchAll(null, true)).IsFalse();
        await Assert.That(oracle.HandlerSite(true, true, false)).IsEqualTo("plsql.handler.others-null");
        await Assert.That(oracle.HandlerSite(false, true, false)).IsEqualTo("plsql.handler.no-reraise");
        await Assert.That(oracle.HandlerSite(true, false, false)).IsEqualTo("plsql.handler.empty-handler");
        await Assert.That(oracle.HandlerSite(false, false, false)).IsEqualTo("plsql.handler.no-reraise");
        await Assert.That(oracle.ClassifyCall(null)).IsEqualTo(FailureCallKind.Unknown);
        await Assert.That(oracle.TaskLikeOf(OracleTypeSystem.Shared.Resolve("NUMBER")!)).IsEqualTo(FailureTaskKind.None);
        await Assert.That(oracle.TransactionActionOf(new OracleTransactionMember(OracleTransactionAction.Commit)))
            .IsEqualTo(FailureTransactionAction.Commit);
        await Assert.That(oracle.TransactionActionOf(new OracleTransactionMember(OracleTransactionAction.RollbackToSavepoint)))
            .IsEqualTo(FailureTransactionAction.RollbackToSavepoint);
    }

    [Test]
    public async Task CaughtVariableThrow_ReportsExceptionOriginLostWarning() {
        const string source = "class C { void M() { try { } catch (System.Exception ex) { throw ex; } } }";
        var (result, analysis, document) = Analyze(source);
        var failure = result.Failures.Single();
        await Assert.That(failure.Kind).IsEqualTo(FailurePathKind.ExceptionOriginLost);
        await Assert.That(failure.Code).IsEqualTo("FLP0002");
        await Assert.That(failure.Site).IsEqualTo("csharp.throw.caught-variable");
        await Assert.That(failure.Category).IsEqualTo("csharp.exception-origin-lost");
        await Assert.That(failure.Severity).IsEqualTo(FailurePathSeverity.Warning);
        await Assert.That(failure.Propagation).IsEqualTo(FailurePropagation.Escapes);
        await Assert.That(failure.Member).IsEqualTo("C.M()");
        await Assert.That(failure.Crossing).IsNotNull();
        await Assert.That(failure.Crossing!.CrossesCall).IsFalse();
        await Assert.That(failure.Traits).IsEqualTo(FailurePathTraits.None);
        await Assert.That(failure.Handler).IsNotNull();
        await Assert.That(failure.Handler!.ExceptionNames.ToArray()).IsEquivalentTo(["System.Exception"]);
        await Assert.That(failure.Handler!.CatchesAll).IsTrue();
        await Assert.That(failure.Handler!.HasFilter).IsFalse();
        await Assert.That(failure.Handler!.BodyEmpty).IsFalse();
        await Assert.That(failure.Handler!.Outcome).IsEqualTo(FailureHandlerOutcome.ThrowsReplacement);

        var throwNode = Descendants(document.Root).OfType<ThrowStatement>().Single();
        await Assert.That(analysis.GetFailurePathMetadata(throwNode)).IsEqualTo(analysis.GetFailurePaths().Single());
        var diagnostic = analysis.Diagnostics.Single(static item => item.Code == "FLP0002");
        await Assert.That(diagnostic.Severity).IsEqualTo(DiagnosticSeverity.Warning);
        await Assert.That(diagnostic.Node).IsEqualTo(throwNode);
        var catalog = analysis.GetModuleMetadata<FailurePathCatalogMetadata>()!;
        await Assert.That(catalog.Candidates.Count).IsEqualTo(1);
        await Assert.That(catalog.Findings.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ThrowOrigin_NullForgivingCaughtVariable_ReportsOriginLost() {
        const string source = "class C { void M() { try { } catch (System.Exception ex) { throw ex!; } } }";
        var (result, analysis, document) = Analyze(source);
        var failure = result.Failures.Single();
        await Assert.That(failure.Kind).IsEqualTo(FailurePathKind.ExceptionOriginLost);
        await Assert.That(failure.Site).IsEqualTo("csharp.throw.caught-variable");
        await Assert.That(failure.Handler!.ExceptionNames.ToArray()).IsEquivalentTo(["System.Exception"]);
        var throwNode = Descendants(document.Root).OfType<ThrowStatement>().Single();
        await Assert.That(analysis.GetFailurePathMetadata(throwNode)).IsEqualTo(analysis.GetFailurePaths().Single());
        await Assert.That(analysis.Diagnostics.Any(static item => item.Code == "FLP0002")).IsTrue();
    }

    [Test]
    public async Task ThrowOrigin_NoFindingForBareNullOtherNewInnerAndField() {
        const string source = """
            class C {
                System.Exception ex = null!;
                void Bare() { try { } catch (System.Exception e) { throw; } }
                void Null() { throw null; }
                void Other(System.Exception other) { try { } catch (System.Exception e) { throw other; } }
                void Local(System.Exception other) { try { } catch (System.Exception e) { System.Exception copy = other; throw copy; } }
                void Inner(System.Exception inner) { try { } catch (System.Exception e) { throw new System.InvalidOperationException("x", inner); } }
                void Field() { try { } catch (System.Exception e) { throw this.ex; } }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        await Assert.That(result.Failures.Any(static fact => fact.Kind == FailurePathKind.ExceptionOriginLost)).IsFalse();
        await Assert.That(analysis.FindFailurePaths(FailurePathKind.ExceptionOriginLost)).IsEmpty();
        await Assert.That(analysis.Diagnostics.Any(static item => item.Code == "FLP0002")).IsFalse();
    }

    [Test]
    public async Task ThrowOrigin_ShadowedLocalAndLambdaParameter_DoNotMatchCatchBinding() {
        const string source = """
            class C {
                void Local() {
                    try { } catch (System.Exception ex) {
                        { var ex = new System.Exception(); throw ex; }
                    }
                }
                void Lambda() {
                    try { } catch (System.Exception ex) {
                        System.Func<System.Exception, System.Exception> f = ex => throw ex;
                        throw;
                    }
                }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        await Assert.That(result.Failures.Any(static fact => fact.Kind == FailurePathKind.ExceptionOriginLost)).IsFalse();
        await Assert.That(analysis.FindFailurePaths(FailurePathKind.ExceptionOriginLost)).IsEmpty();
    }

    [Test]
    public async Task ThrowOrigin_NestedCatchWithSameName_BindsNestedCatch() {
        const string source = """
            class C {
                void M() {
                    try { } catch (System.Exception ex) {
                        try { } catch (System.Exception ex) { throw ex; }
                    }
                }
            }
            """;
        var (result, _, _) = Analyze(source);
        var originLost = result.Failures.Where(static fact => fact.Kind == FailurePathKind.ExceptionOriginLost).Single();
        await Assert.That(originLost.Site).IsEqualTo("csharp.throw.caught-variable");
        await Assert.That(originLost.Handler!.ExceptionNames.ToArray()).IsEquivalentTo(["System.Exception"]);
    }

    [Test]
    public async Task ThrowOrigin_FilteredCatch_KeepsFilterAndReportsOriginLost() {
        const string source = "class C { void M(int x) { try { } catch (System.Exception ex) when (x > 0) { throw ex; } } }";
        var (result, _, _) = Analyze(source);
        var failure = result.Failures.Single();
        await Assert.That(failure.Kind).IsEqualTo(FailurePathKind.ExceptionOriginLost);
        await Assert.That(failure.Handler!.HasFilter).IsTrue();
        await Assert.That(failure.Handler!.CatchesAll).IsFalse();
        await Assert.That(failure.Handler!.Outcome).IsEqualTo(FailureHandlerOutcome.ThrowsReplacement);
    }

    [Test]
    public async Task ThrowOrigin_ThrowExpressionOfCaughtVariable_ReportsOriginLost() {
        const string source = """
            class C {
                int M(bool b) {
                    try { return 0; } catch (System.Exception ex) {
                        int x = b ? 1 : throw ex;
                        throw new System.Exception();
                    }
                }
            }
            """;
        var (result, analysis, document) = Analyze(source);
        var failure = result.Failures.Single();
        await Assert.That(failure.Kind).IsEqualTo(FailurePathKind.ExceptionOriginLost);
        await Assert.That(failure.Site).IsEqualTo("csharp.throw.caught-variable");
        var expression = Descendants(document.Root).OfType<ThrowExpression>().Single();
        await Assert.That(analysis.GetFailurePathMetadata(expression)).IsEqualTo(analysis.GetFailurePaths().Single());
    }

    [Test]
    public async Task AsyncVoidMethod_IsHintAtMethodSite() {
        const string source = "class C { async void A() { } }";
        var (result, analysis, document) = Analyze(source);
        var failure = result.Failures.Single();
        await Assert.That(failure.Kind).IsEqualTo(FailurePathKind.AsyncVoid);
        await Assert.That(failure.Code).IsEqualTo("FLP0004");
        await Assert.That(failure.Site).IsEqualTo("csharp.method.async-void");
        await Assert.That(failure.Category).IsEqualTo("csharp.async-failure");
        await Assert.That(failure.Severity).IsEqualTo(FailurePathSeverity.Hint);
        await Assert.That(failure.Propagation).IsEqualTo(FailurePropagation.Unobserved);
        await Assert.That(failure.Handler).IsNull();
        var method = Descendants(document.Root).OfType<MethodDefinitionNode>().Single();
        await Assert.That(analysis.GetFailurePathMetadata(method)).IsEqualTo(analysis.GetFailurePaths().Single());
        var diagnostic = analysis.Diagnostics.Single(static item => item.Code == "FLP0004");
        await Assert.That(diagnostic.Severity).IsEqualTo(DiagnosticSeverity.Hint);
        await Assert.That(diagnostic.Node).IsEqualTo(method);
    }

    [Test]
    public async Task AsyncTaskAndNonAsyncVoidMethods_ProduceNoAsyncVoidFinding() {
        const string source = """
            using System.Threading.Tasks;
            class C {
                async Task A() { await Task.Delay(1); }
                async Task<int> B() { await Task.Delay(1); return 1; }
                async ValueTask D() { await Task.Delay(1); }
                async ValueTask<int> E() { await Task.Delay(1); return 1; }
                void F() { }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        await Assert.That(result.Failures.Any(static fact => fact.Kind == FailurePathKind.AsyncVoid)).IsFalse();
        await Assert.That(analysis.FindFailurePaths(FailurePathKind.AsyncVoid)).IsEmpty();
    }

    [Test]
    public async Task AsyncLambdas_ToVoidDelegate_ReportAsyncVoidButTaskDelegateDoesNot() {
        const string source = """
            using System;
            using System.Threading.Tasks;
            class C {
                Action A = async () => { };
                Func<Task> B = async () => { await Task.Delay(1); };
                Func<Task<int>> D = async () => 1;
                Func<ValueTask> E = async () => { await Task.Delay(1); };
                void M() {
                    Action<int> a = async x => { };
                    Func<int, Task> b = async x => { await Task.Delay(1); };
                }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        var asyncVoid = result.Failures.Where(static fact => fact.Kind == FailurePathKind.AsyncVoid).ToArray();
        await Assert.That(asyncVoid.Length).IsEqualTo(2);
        await Assert.That(asyncVoid.All(static fact => fact.Site == "csharp.lambda.async-void"
            && fact.Severity == FailurePathSeverity.Hint
            && fact.Propagation == FailurePropagation.Unobserved
            && fact.Handler is null)).IsTrue();
        await Assert.That(analysis.FindFailurePaths(FailurePathKind.AsyncVoid).Count).IsEqualTo(2);
    }

    [Test]
    public async Task AsyncVoidLocalFunction_ReportsLocalFunctionSite_AsyncTaskLocalFunctionDoesNot() {
        const string source = """
            using System.Threading.Tasks;
            class C {
                void M() {
                    async void LocalVoid() { }
                    async Task LocalTask() { await Task.Delay(1); }
                    LocalTask().Wait();
                    LocalVoid();
                }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        var asyncVoid = result.Failures.Where(static fact => fact.Kind == FailurePathKind.AsyncVoid).Single();
        await Assert.That(asyncVoid.Site).IsEqualTo("csharp.local-function.async-void");
        await Assert.That(asyncVoid.Severity).IsEqualTo(FailurePathSeverity.Hint);
        await Assert.That(asyncVoid.Propagation).IsEqualTo(FailurePropagation.Unobserved);
        await Assert.That(asyncVoid.Handler).IsNull();
        await Assert.That(asyncVoid.Member).IsEqualTo("C.M()");
        await Assert.That(result.Failures.Any(static fact => fact.Kind == FailurePathKind.UnobservedTask)).IsFalse();
        await Assert.That(analysis.FindFailurePaths(FailurePathKind.UnobservedTask)).IsEmpty();
    }

    [Test]
    public async Task UnobservedTask_ExpressionStatementsAndExplicitDiscard_ReportWarningAndHint() {
        const string source = """
            using System.Threading.Tasks;
            class C {
                ValueTask GetV() => default;
                ValueTask<int> GetVt() => 1;
                void M() {
                    GetV();
                    GetVt();
                    new ValueTask(Task.CompletedTask);
                    Task.Delay(1);
                    _ = Task.Run(() => { });
                }
            }
            """;
        var (result, _, _) = Analyze(source);
        var tasks = result.Failures.Where(static fact => fact.Kind == FailurePathKind.UnobservedTask).ToArray();
        await Assert.That(tasks.Length).IsEqualTo(5);
        await Assert.That(tasks.Count(static fact => fact is { Site: "csharp.task.result-discarded", Severity: FailurePathSeverity.Warning })).IsEqualTo(4);
        await Assert.That(tasks.Count(static fact => fact is { Site: "csharp.task.explicit-discard", Severity: FailurePathSeverity.Hint })).IsEqualTo(1);
        await Assert.That(tasks.All(static fact => fact.Code == "FLP0003"
            && fact.Category == "csharp.async-failure"
            && fact.Propagation == FailurePropagation.Unobserved
            && fact.Handler is null)).IsTrue();
    }

    [Test]
    public async Task UnobservedTask_ObservingUsesSuppressFindings() {
        const string source = """
            using System.Threading.Tasks;
            class C {
                void Consume(Task task) { }
                async Task M(Task task) {
                    await Task.Delay(1);
                    var x = Task.Delay(1);
                    Consume(Task.Delay(1));
                    _ = Task.Delay(1).ConfigureAwait(false);
                    Task z = true ? Task.Delay(1) : Task.Run(() => { });
                    int r = task.ContinueWith(_ => 1).Result;
                    await Task.Delay(1).ConfigureAwait(false);
                }
                Task Return() => Task.Delay(1);
            }
            """;
        var (result, analysis, _) = Analyze(source);
        await Assert.That(result.Failures.Any(static fact => fact.Kind == FailurePathKind.UnobservedTask)).IsFalse();
        await Assert.That(analysis.FindFailurePaths(FailurePathKind.UnobservedTask)).IsEmpty();
    }

    [Test]
    public async Task UnobservedTask_NestedConditionalAndCoalesce_ProduceOneFactPerSite() {
        const string source = """
            using System.Threading.Tasks;
            class C {
                void M(bool b, Task? a) {
                    _ = b ? Task.Delay(1) : Task.Delay(2);
                    _ = a ?? Task.Delay(1);
                }
            }
            """;
        var (result, _, _) = Analyze(source);
        var tasks = result.Failures.Where(static fact => fact.Kind == FailurePathKind.UnobservedTask).ToArray();
        await Assert.That(tasks.Length).IsEqualTo(2);
        await Assert.That(tasks.Select(static fact => fact.Site)).IsEquivalentTo(
            ["csharp.task.explicit-discard", "csharp.task.explicit-discard"]);
        await Assert.That(tasks.All(static fact => fact.Severity == FailurePathSeverity.Hint)).IsTrue();
        await Assert.That(tasks.Select(static fact => fact.Span.Line).Distinct().Count()).IsEqualTo(2);
    }

    [Test]
    public async Task UnobservedTask_CustomAwaitableReturn_ProducesNoFinding() {
        const string source = """
            using System;
            using System.Runtime.CompilerServices;
            class CustomAwaitable { public Awaiter GetAwaiter() => new(); }
            class Awaiter : INotifyCompletion {
                public bool IsCompleted => true;
                public void OnCompleted(Action continuation) { }
                public void GetResult() { }
            }
            class C {
                CustomAwaitable Get() => new();
                void M() { Get(); }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        await Assert.That(result.Failures.Any(static fact => fact.Kind == FailurePathKind.UnobservedTask)).IsFalse();
        await Assert.That(analysis.FindFailurePaths(FailurePathKind.UnobservedTask)).IsEmpty();
    }

    [Test]
    public async Task UnobservedTask_InsideAsyncMethodBody_IsReported() {
        const string source = """
            using System.Threading.Tasks;
            class C {
                async Task M() {
                    Task.Delay(1);
                    await Task.Delay(1);
                }
            }
            """;
        var (result, _, _) = Analyze(source);
        var task = result.Failures.Single();
        await Assert.That(task.Kind).IsEqualTo(FailurePathKind.UnobservedTask);
        await Assert.That(task.Site).IsEqualTo("csharp.task.result-discarded");
        await Assert.That(task.Member).IsEqualTo("C.M()");
    }

    private static (IngestResult First, IngestResult Second, RoslynTreeDocument Document) AnalyzeFixture(string relativePath) {
        var fixture = Path.Combine(RepoRoot(), "src/Poly.Tests/Fixtures/PublicSources", relativePath);
        using var package = new RoslynPackage(("A.cs", ""));
        File.Copy(fixture, Path.Combine(package.Root, "A.cs"), overwrite: true);
        var request = new SourcePackageRequest("Demo", package.Root, package.Documents, references: RoslynPackage.Core);
        var (first, report) = new RoslynCSharpFrontEnd().IngestWithTreeReport(request);
        var second = new RoslynCSharpFrontEnd().Ingest(request);
        return (first, second, report.Documents.Single());
    }

    private static (CoverageEntryKind Kind, string Construct, string Code, string? Document, int? Line, string? Member)[]
        CoverageOf(IngestResult result) =>
        [.. result.Coverage.Entries.Select(static entry =>
            (entry.Kind, entry.Construct, entry.Code, entry.Document, entry.Span?.Line, entry.Member))];

    [Test]
    public async Task PublicFixture_TimeoutEngine_HasNoExceptionOriginLostAndDeterministicCoverage() {
        var (first, second, document) = AnalyzeFixture("csharp/Polly/TimeoutEngine.cs.txt");
        await Assert.That(first.Failures.Where(static fact => fact.Kind == FailurePathKind.ExceptionOriginLost)).IsEmpty();
        await Assert.That(first.Failures).IsEmpty();
        await Assert.That(first.Failures.Select(static fact => fact.Id).SequenceEqual(second.Failures.Select(static fact => fact.Id))).IsTrue();
        var coverage = CoverageOf(first);
        await Assert.That(coverage.SequenceEqual(CoverageOf(second))).IsTrue();
        await Assert.That(first.Coverage.IsComplete).IsFalse();
        await Assert.That(coverage).Contains((CoverageEntryKind.DocumentHasErrors, "compilation", "CS0246", "A.cs", 7, null));
        await Assert.That(first.Coverage.Entries.Any(static entry => entry.Kind == CoverageEntryKind.UnresolvedReferences)).IsTrue();
        await Assert.That(first.Coverage.Entries.Any(static entry => entry.Kind == CoverageEntryKind.ConstructNotWalked)).IsFalse();
        await Assert.That(document.Analysis.GetFailurePaths()).IsEmpty();
    }

    [Test]
    public async Task PublicFixture_TimeoutSpecsBase_ThrowParameterIsNotCatchVariable() {
        var (first, second, document) = AnalyzeFixture("csharp/Polly/TimeoutSpecsBase.cs.txt");
        await Assert.That(first.Failures.Where(static fact => fact.Kind == FailurePathKind.ExceptionOriginLost)).IsEmpty();
        await Assert.That(first.Failures).IsEmpty();
        var coverage = CoverageOf(first);
        await Assert.That(coverage.SequenceEqual(CoverageOf(second))).IsTrue();
        await Assert.That(first.Coverage.IsComplete).IsFalse();
        await Assert.That(coverage).Contains((CoverageEntryKind.DocumentHasErrors, "compilation", "CS0246", "A.cs", 11, null));
        await Assert.That(coverage).Contains((CoverageEntryKind.UnresolvedReferences, "unresolved-references", "CS0246", "A.cs", 102,
            "Polly.Specs.Timeout.TimeoutSpecsBase.Helper_ThrowException(Exception)"));
        await Assert.That(document.Analysis.GetFailurePaths()).IsEmpty();
    }

    [Test]
    public async Task PublicFixture_ReloadableComponent_IsDeterministicAndRecordsCoverage() {
        var (first, second, _) = AnalyzeFixture("csharp/Polly/ReloadableComponent.cs.txt");
        await Assert.That(first.Failures.Select(static fact => fact.Id).SequenceEqual(second.Failures.Select(static fact => fact.Id))).IsTrue();
        var coverage = CoverageOf(first);
        await Assert.That(coverage.SequenceEqual(CoverageOf(second))).IsTrue();
        await Assert.That(first.Coverage.IsComplete).IsFalse();
        await Assert.That(coverage).Contains((CoverageEntryKind.DocumentHasErrors, "compilation", "CS0234", "A.cs", 1, null));
        await Assert.That(first.Failures.Where(static fact => fact.Kind == FailurePathKind.ExceptionOriginLost)).IsEmpty();
    }

    [Test]
    public async Task PublicFixture_SimpleServer_ReportsAsyncVoidAndSwallowedHandlersDeterministically() {
        var (first, second, _) = AnalyzeFixture("csharp/dotnet-runtime/simple-server-Program.cs.txt");
        (FailurePathKind Kind, string Code, string Site, FailurePathSeverity Severity, int Line, string? Member)[] expected = [
            (FailurePathKind.SwallowedFailure, "FLP0001", "csharp.catch.returns-normally", FailurePathSeverity.Hint, 104, "HttpServer.Program.StartServer()"),
            (FailurePathKind.AsyncVoid, "FLP0004", "csharp.method.async-void", FailurePathSeverity.Hint, 198, "HttpServer.Program.ReceivePostAsync(HttpListenerContext)"),
            (FailurePathKind.AsyncVoid, "FLP0004", "csharp.method.async-void", FailurePathSeverity.Hint, 250, "HttpServer.Program.ServeAsync(HttpListenerContext)"),
            (FailurePathKind.SwallowedFailure, "FLP0001", "csharp.catch.returns-normally", FailurePathSeverity.Hint, 337, "HttpServer.Program.ServeAsync(HttpListenerContext)"),
            (FailurePathKind.SwallowedFailure, "FLP0001", "csharp.catch.returns-normally", FailurePathSeverity.Warning, 343, "HttpServer.Program.ServeAsync(HttpListenerContext)"),
            (FailurePathKind.SwallowedFailure, "FLP0001", "csharp.catch.returns-normally", FailurePathSeverity.Warning, 410, "HttpServer.Program.ServeAsync(HttpListenerContext)"),
        ];
        var actual = first.Failures.Select(static fact =>
            (fact.Kind, fact.Code, fact.Site, fact.Severity, fact.Span.Line, fact.Member)).ToArray();
        await Assert.That(actual.SequenceEqual(expected)).IsTrue();
        await Assert.That(first.Failures.Select(static fact => fact.Id).SequenceEqual(second.Failures.Select(static fact => fact.Id))).IsTrue();
        var coverage = CoverageOf(first);
        await Assert.That(coverage.SequenceEqual(CoverageOf(second))).IsTrue();
        await Assert.That(first.Coverage.IsComplete).IsFalse();
        await Assert.That(coverage).Contains((CoverageEntryKind.DocumentHasErrors, "compilation", "CS0234", "A.cs", 6, null));
    }

    [Test]
    public async Task UnobservedTask_UnbracedControlBodies_ReportLikeBracedBodies() {
        const string unbraced = """
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;
            class D : IDisposable { public void Dispose() { } }
            class C {
                object o = new object();
                void M(bool b, D d, IEnumerable<int> xs) {
                    if (b) Task.Delay(1);
                    else Task.Delay(2);
                    using (d) Task.Delay(3);
                    lock (o) Task.Delay(4);
                    foreach (var x in xs) Task.Delay(5);
                    while (b) Task.Delay(6);
                    for (int i = 0; i < 1; i++) Task.Delay(7);
                    do Task.Delay(8); while (b);
                }
            }
            """;
        const string braced = """
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;
            class D : IDisposable { public void Dispose() { } }
            class C {
                object o = new object();
                void M(bool b, D d, IEnumerable<int> xs) {
                    if (b) { Task.Delay(1); } else { Task.Delay(2); }
                    using (d) { Task.Delay(3); }
                    lock (o) { Task.Delay(4); }
                    foreach (var x in xs) { Task.Delay(5); }
                    while (b) { Task.Delay(6); }
                    for (int i = 0; i < 1; i++) { Task.Delay(7); }
                    do { Task.Delay(8); } while (b);
                }
            }
            """;
        var (unbracedResult, unbracedAnalysis, _) = Analyze(unbraced);
        var (bracedResult, bracedAnalysis, _) = Analyze(braced);
        var unbracedTasks = unbracedResult.Failures.Where(static fact => fact.Kind == FailurePathKind.UnobservedTask).ToArray();
        var bracedTasks = bracedResult.Failures.Where(static fact => fact.Kind == FailurePathKind.UnobservedTask).ToArray();
        await Assert.That(unbracedTasks.Length).IsEqualTo(8);
        await Assert.That(bracedTasks.Length).IsEqualTo(8);
        await Assert.That(unbracedTasks.All(static fact => fact is {
            Site: "csharp.task.result-discarded", Severity: FailurePathSeverity.Warning })).IsTrue();
        await Assert.That(unbracedTasks.Select(static fact => fact.Span.Line).Distinct().Count()).IsEqualTo(8);
        await Assert.That(unbracedAnalysis.FindFailurePaths(FailurePathKind.UnobservedTask).Count).IsEqualTo(8);
        await Assert.That(bracedAnalysis.FindFailurePaths(FailurePathKind.UnobservedTask).Count).IsEqualTo(8);
    }

    [Test]
    public async Task UnobservedTask_ConditionalAccessStatement_ReportsOnceAndVoidChainDoesNot() {
        const string source = """
            using System.Threading.Tasks;
            class C {
                Task? G() => null;
                Task? T { get; set; }
                void M(C? c) {
                    c?.G();
                    c?.T!.Wait();
                    _ = c?.G();
                }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        var tasks = result.Failures.Where(static fact => fact.Kind == FailurePathKind.UnobservedTask).ToArray();
        await Assert.That(tasks.Length).IsEqualTo(2);
        await Assert.That(tasks.Single(static fact => fact.Site == "csharp.task.result-discarded")).IsEqualTo(tasks.Single(static fact => fact.Span.Line == 6));
        await Assert.That(tasks.Single(static fact => fact.Site == "csharp.task.explicit-discard").Span.Line).IsEqualTo(8);
        await Assert.That(tasks.All(static fact => fact.Span.Line != 7)).IsTrue();
        await Assert.That(analysis.FindFailurePaths(FailurePathKind.UnobservedTask).Count).IsEqualTo(2);
    }

    [Test]
    public async Task ThrowOrigin_PatternInLambdaForInitializerAndOutVarShadowCatchBinding() {
        const string source = """
            using System;
            class C {
                void Make(out Exception e) { e = null!; }
                void Pattern() {
                    try { } catch (Exception ex) {
                        Func<object, int> f = o => o is Exception ex ? throw ex : 0;
                    }
                }
                void ForInit() {
                    try { } catch (Exception ex) {
                        Action f = () => { for (Exception ex = null!; ;) throw ex; };
                    }
                }
                void OutVar() {
                    try { } catch (Exception ex) {
                        void L() { Make(out var ex); throw ex; }
                    }
                }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        await Assert.That(result.Failures.Any(static fact => fact.Kind == FailurePathKind.ExceptionOriginLost)).IsFalse();
        await Assert.That(analysis.FindFailurePaths(FailurePathKind.ExceptionOriginLost)).IsEmpty();
        await Assert.That(analysis.Diagnostics.Any(static item => item.Code == "FLP0002")).IsFalse();
    }

    [Test]
    public async Task ThrowOrigin_LambdaCaptureAndNestedCatchOuterBinding_StillReport() {
        const string source = """
            using System;
            class C {
                void LambdaCapture() {
                    try { } catch (Exception ex) {
                        Action f = () => throw ex;
                    }
                }
                void NestedOuter() {
                    try { } catch (Exception ex) {
                        try { } catch (Exception inner) { throw ex; }
                    }
                }
            }
            """;
        var (result, _, _) = Analyze(source);
        var originLost = result.Failures.Where(static fact => fact.Kind == FailurePathKind.ExceptionOriginLost).ToArray();
        await Assert.That(originLost.Length).IsEqualTo(2);
        await Assert.That(originLost.Select(static fact => fact.Member!).ToArray()).IsEquivalentTo(["C.LambdaCapture()", "C.NestedOuter()"]);
    }

    [Test]
    public async Task ThrowOrigin_ExplicitIdentityUpcastOfCaughtVariable_ReportsAndReplacementDoesNot() {
        const string source = """
            using System;
            class C {
                void Upcast() { try { } catch (ArgumentException ex) { throw (Exception)ex; } }
                void Replacement(Exception inner) {
                    try { } catch (Exception ex) { throw (Exception)new InvalidOperationException("x", inner); }
                }
            }
            """;
        var (result, _, _) = Analyze(source);
        var failure = result.Failures.Single(static fact => fact.Kind == FailurePathKind.ExceptionOriginLost);
        await Assert.That(failure.Site).IsEqualTo("csharp.throw.caught-variable");
        await Assert.That(failure.Member).IsEqualTo("C.Upcast()");
        await Assert.That(result.Failures.Any(static fact =>
            fact is { Kind: FailurePathKind.ExceptionOriginLost } && fact.Member == "C.Replacement(Exception)")).IsFalse();
    }

    [Test]
    public async Task BreakAndContinueEscapingHandler_ReportSwallowedAndClearedBreakDoesNot() {
        const string source = """
            using System;
            using System.Collections.Generic;
            class C {
                void ContinueInLoop(IEnumerable<int> xs) {
                    foreach (var x in xs) { try { } catch (Exception) { continue; } }
                }
                void BreakInLoop(IEnumerable<int> xs) {
                    foreach (var x in xs) { try { } catch (Exception) { break; } }
                }
                void ClearBreak() {
                    for (;;) { try { } catch (Exception) { Foo(); break; } }
                }
                void Foo() { }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        var failures = result.Failures.Where(static fact => fact.Kind == FailurePathKind.SwallowedFailure).ToArray();
        await Assert.That(failures.Length).IsEqualTo(2);
        await Assert.That(failures.All(static fact => fact is {
            Site: "csharp.catch.returns-normally",
            Severity: FailurePathSeverity.Warning,
            Handler.Outcome: FailureHandlerOutcome.ReturnsNormally,
            Propagation: FailurePropagation.Swallowed,
        })).IsTrue();
        await Assert.That(failures.All(static fact => fact.Member is not null)).IsTrue();
        await Assert.That(failures.Any(static fact => fact.Member!.Contains("ContinueInLoop", StringComparison.Ordinal))).IsFalse();
        await Assert.That(failures.Any(static fact => fact.Member!.Contains("BreakInLoop", StringComparison.Ordinal))).IsTrue();
        var resolved = failures.Single(static fact => fact.Member!.Contains("ClearBreak", StringComparison.Ordinal));
        await Assert.That(resolved.Traits.HasFlag(FailurePathTraits.Interprocedural)).IsTrue();
        await Assert.That(resolved.Crossing is { CrossesCall: true, Callee: not null }).IsTrue();
        var candidates = analysis.GetModuleMetadata<FailurePathCatalogMetadata>()!.Candidates;
        await Assert.That(candidates.Count).IsEqualTo(2);
    }

    [Test]
    public async Task CompoundBitwiseAssignments_AreAlwaysEvaluated_UnlikeShortCircuit() {
        const string source = """
            using System;
            class C {
                bool ok;
                void AndAssign() { try { } catch (Exception) { ok &= Throw(); } }
                void OrAssign() { try { } catch (Exception) { ok |= Throw(); } }
                void AndShort() { try { } catch (Exception) { ok = ok && Throw(); } }
                void OrShort() { try { } catch (Exception) { ok = ok || Throw(); } }
                bool Throw() => throw new Exception();
            }
            """;
        var (result, analysis, _) = Analyze(source);
        var failures = result.Failures.Where(static fact => fact.Kind == FailurePathKind.SwallowedFailure).ToArray();
        await Assert.That(failures.Length).IsEqualTo(2);
        await Assert.That(failures.All(static fact => fact.Member is not null
            && fact.Member.Contains("Short", StringComparison.Ordinal))).IsTrue();
        var candidates = analysis.GetModuleMetadata<FailurePathCatalogMetadata>()!.Candidates;
        await Assert.That(candidates.Count).IsEqualTo(4);
        await Assert.That(candidates.Count(static candidate => candidate.Propagation == FailurePropagation.Unknown
            && candidate.Clearance == FailurePathClearance.UnknownCallee)).IsEqualTo(2);
    }

    [Test]
    public async Task LocalFunctionBodies_DoNotRunAsHandlerFlowOrClearTheHandler() {
        const string source = """
            using System;
            class C {
                void LocalThrow() {
                    try { } catch (Exception) { void L() { throw new Exception(); } }
                }
                void LocalCall() {
                    try { } catch (Exception) { void L() { Foo(); } }
                }
                void Foo() { }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        var failures = result.Failures.Where(static fact => fact.Kind == FailurePathKind.SwallowedFailure).ToArray();
        await Assert.That(failures.Length).IsEqualTo(2);
        await Assert.That(failures.All(static fact => fact is {
            Site: "csharp.catch.returns-normally",
            Severity: FailurePathSeverity.Warning,
            Propagation: FailurePropagation.Swallowed,
            Handler.Outcome: FailureHandlerOutcome.ReturnsNormally,
        })).IsTrue();
        var catalog = analysis.GetModuleMetadata<FailurePathCatalogMetadata>()!;
        await Assert.That(catalog.Candidates.Count).IsEqualTo(2);
        await Assert.That(catalog.Candidates.All(static candidate => candidate.Clearance == FailurePathClearance.None)).IsTrue();
    }

    [Test]
    public async Task ShortCircuitAndNullConditionalOperands_DoNotCountAsAlwaysExecuted() {
        const string source = """
            using System;
            class C {
                void And(bool b) { try { } catch (Exception) { var x = b && Foo(); } }
                void Or(bool b) { try { } catch (Exception) { var x = b || Foo(); } }
                void NullConditional(C c) { try { } catch (Exception) { c?.Bar(); } }
                bool Foo() => true;
                void Bar() { }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        var failures = result.Failures.Where(static fact => fact.Kind == FailurePathKind.SwallowedFailure).ToArray();
        await Assert.That(failures.Length).IsEqualTo(3);
        await Assert.That(failures.All(static fact => fact is {
            Site: "csharp.catch.returns-normally",
            Severity: FailurePathSeverity.Warning,
            Propagation: FailurePropagation.Swallowed,
            Handler.Outcome: FailureHandlerOutcome.ReturnsNormally,
        })).IsTrue();
        await Assert.That(analysis.GetModuleMetadata<FailurePathCatalogMetadata>()!.Candidates.Count).IsEqualTo(3);
    }

    // ── S7: interprocedural failure summaries within a package ──

    [Test]
    public async Task HelperAlwaysThrows_SuppressesSwallowedFinding() {
        const string source = """
            class C {
                void M() { try { } catch (System.Exception) { Thrower(); } }
                void Thrower() { throw new System.InvalidOperationException(); }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        await Assert.That(result.Failures).IsEmpty();
        await Assert.That(analysis.GetFailurePaths()).IsEmpty();
        var callable = result.Callables.Single(static item => item.Member == "C.Thrower");
        await Assert.That(callable.AlwaysRaises).IsTrue();
        await Assert.That(callable.ReturnsNormally).IsFalse();
        await Assert.That(callable.Unknown).IsFalse();
        await Assert.That(callable.ExceptionNames.SequenceEqual(["System.InvalidOperationException"])).IsTrue();
    }

    [Test]
    public async Task HelperDoesNotReturnAttribute_SuppressesSwallowedFinding() {
        const string source = """
            class C {
                void M() { try { } catch (System.Exception) { Thrower(); } }
                [System.Diagnostics.CodeAnalysis.DoesNotReturn]
                void Thrower() { while (true) { } }
            }
            """;
        var (result, _, _) = Analyze(source);
        await Assert.That(result.Failures).IsEmpty();
        var callable = result.Callables.Single(static item => item.Member == "C.Thrower");
        await Assert.That(callable.AlwaysRaises).IsTrue();
        await Assert.That(callable.Unknown).IsFalse();
    }

    [Test]
    public async Task HelperChain_PropagatesReturnsNormallyAndAlwaysRaises() {
        const string returnsSource = """
            class C {
                void M() { try { } catch (System.Exception) { A(); } }
                void A() { B(); }
                void B() { }
            }
            """;
        var (returning, _, _) = Analyze(returnsSource);
        var failure = returning.Failures.Single();
        var a = returning.Callables.Single(static item => item.Member == "C.A");
        var b = returning.Callables.Single(static item => item.Member == "C.B");
        await Assert.That(failure.Crossing!.Callee).IsEqualTo(a.Id);
        await Assert.That(a.ReturnsNormally).IsTrue();
        await Assert.That(b.ReturnsNormally).IsTrue();
        await Assert.That(a.CallEdges.SequenceEqual([b.Id])).IsTrue();

        const string throwsSource = """
            class C {
                void M() { try { } catch (System.Exception) { A(); } }
                void A() { B(); }
                void B() { throw new System.InvalidOperationException(); }
            }
            """;
        var (throwing, _, _) = Analyze(throwsSource);
        await Assert.That(throwing.Failures).IsEmpty();
        await Assert.That(throwing.Callables.Single(static item => item.Member == "C.A").AlwaysRaises).IsTrue();
        await Assert.That(throwing.Callables.Single(static item => item.Member == "C.B").AlwaysRaises).IsTrue();
    }

    [Test]
    public async Task UnresolvedAndMissingBodyHelpers_RemainCleared() {
        const string missing = "class C { void M() { try { } catch { Missing(); } } }";
        var (unresolved, _, _) = Analyze(missing);
        await Assert.That(unresolved.Failures).IsEmpty();

        const string missingBody = """
            interface I { void H(); }
            class C {
                void M(I i) { try { } catch { i.H(); } }
            }
            """;
        var (declared, _, _) = Analyze(missingBody);
        await Assert.That(declared.Failures).IsEmpty();
        await Assert.That(declared.Callables.Single(static item => item.Member == "I.H").Unknown).IsTrue();
    }

    [Test]
    public async Task ConditionalHelperWithUnknownCall_RemainsCleared() {
        const string source = """
            class C {
                void M(bool b) { try { } catch { Helper(b); } }
                void Helper(bool b) { if (b) Missing(); }
            }
            """;
        var (result, _, _) = Analyze(source);
        await Assert.That(result.Failures).IsEmpty();
        await Assert.That(result.Callables.Single(static item => item.Member == "C.Helper").Unknown).IsTrue();
    }

    [Test]
    public async Task DirectAndMutualRecursion_TerminateWithSafeUnknownSummary() {
        const string direct = """
            class C {
                void M() { try { } catch { Rec(); } }
                void Rec() { Rec(); }
            }
            """;
        var (directResult, _, _) = Analyze(direct);
        await Assert.That(directResult.Failures).IsEmpty();
        var rec = directResult.Callables.Single(static item => item.Member == "C.Rec");
        await Assert.That(rec.Unknown).IsTrue();
        await Assert.That(rec.AlwaysRaises).IsFalse();
        await Assert.That(rec.ReturnsNormally).IsFalse();

        const string mutual = """
            class C {
                void M() { try { } catch { A(); } }
                void A() { B(); }
                void B() { A(); }
            }
            """;
        var (mutualResult, _, _) = Analyze(mutual);
        await Assert.That(mutualResult.Failures).IsEmpty();
        await Assert.That(mutualResult.Callables.Count(static item => item.Unknown)).IsEqualTo(2);
    }

    [Test]
    public async Task Overloads_HaveDistinctCallableIdsAndAffectHandlersSeparately() {
        const string source = """
            class C {
                void M() { try { } catch { H(); } }
                void N() { try { } catch { H(1); } }
                void H() { }
                void H(int x) { throw new System.InvalidOperationException(); }
            }
            """;
        var (result, _, _) = Analyze(source);
        var failure = result.Failures.Single();
        var overloads = result.Callables.Where(static item => item.Member == "C.H").ToArray();
        await Assert.That(overloads.Length).IsEqualTo(2);
        await Assert.That(overloads[0].Id).IsNotEqualTo(overloads[1].Id);
        await Assert.That(overloads[0].ParameterTypes.SequenceEqual([])).IsTrue();
        await Assert.That(overloads[1].ParameterTypes.SequenceEqual(["int"])).IsTrue();
        var parameterless = overloads.Single(static item => item.ParameterTypes.Count == 0);
        var withInt = overloads.Single(static item => item.ParameterTypes.Count == 1);
        await Assert.That(failure.Member).IsEqualTo("C.M()");
        await Assert.That(failure.Crossing!.Callee).IsEqualTo(parameterless.Id);
        await Assert.That(withInt.AlwaysRaises).IsTrue();
    }

    [Test]
    public async Task CrossDocumentPackage_ResolvesHelperIdAndAffectsHandler() {
        const string first = """
            class C {
                void Returning() { try { } catch { Other.Returns(); } }
                void Throwing() { try { } catch { Other.Throws(); } }
            }
            """;
        const string second = """
            static class Other {
                public static void Returns() { }
                public static void Throws() { throw new System.InvalidOperationException(); }
            }
            """;
        using var package = new RoslynPackage(("A.cs", first), ("B.cs", second));
        var result = package.Ingest();
        var failure = result.Failures.Single();
        var returns = result.Callables.Single(static item => item.Member == "Other.Returns");
        var throws = result.Callables.Single(static item => item.Member == "Other.Throws");
        await Assert.That(failure.Member).IsEqualTo("C.Returning()");
        await Assert.That(failure.Crossing!.CrossesCall).IsTrue();
        await Assert.That(failure.Crossing.Callee).IsEqualTo(returns.Id);
        await Assert.That(failure.Traits.HasFlag(FailurePathTraits.Interprocedural)).IsTrue();
        await Assert.That(returns.ReturnsNormally).IsTrue();
        await Assert.That(throws.AlwaysRaises).IsTrue();
    }

    [Test]
    public async Task GuardedHelperBranch_DoesNotClearPathWithoutCall() {
        const string source = """
            class C {
                int a;
                void M() { try { } catch { if (a > 0) Thrower(); } }
                void Thrower() { throw new System.InvalidOperationException(); }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        var failure = result.Failures.Single();
        await Assert.That(failure.Propagation).IsEqualTo(FailurePropagation.Swallowed);
        await Assert.That(failure.Crossing!.CrossesCall).IsFalse();
        await Assert.That(failure.Traits.HasFlag(FailurePathTraits.Interprocedural)).IsFalse();
        await Assert.That(analysis.GetFailurePaths().Single().Clearance).IsEqualTo(FailurePathClearance.None);
    }

    [Test]
    public async Task ConstructorHelpers_AreSourceCallablesAndSummarized() {
        const string source = """
            class C {
                void M() { try { } catch { new Thrower(); } }
                void N() { try { } catch { new Returner(); } }
            }
            class Thrower { public Thrower() { throw new System.InvalidOperationException(); } }
            class Returner { public Returner() { } }
            """;
        var (result, _, _) = Analyze(source);
        var failure = result.Failures.Single();
        var returns = result.Callables.Single(static item => item.Member == "Returner.ctor");
        var throws = result.Callables.Single(static item => item.Member == "Thrower.ctor");
        await Assert.That(failure.Member).IsEqualTo("C.N()");
        await Assert.That(failure.Crossing!.Callee).IsEqualTo(returns.Id);
        await Assert.That(returns.ReturnsNormally).IsTrue();
        await Assert.That(throws.AlwaysRaises).IsTrue();
    }

    [Test]
    public async Task GenericMethodArity_DistinguishesOverloadsAndIsDeterministic() {
        const string first = """
            class C {
                void A() { try { } catch { H(); } }
                void B() { try { } catch { H<int>(); } }
                void H() { }
                void H<T>() { throw new System.InvalidOperationException(); }
            }
            """;
        const string second = """
            class C {
                void H<T>() { throw new System.InvalidOperationException(); }
                void H() { }
                void B() { try { } catch { H<int>(); } }
                void A() { try { } catch { H(); } }
            }
            """;
        var (firstResult, _, _) = Analyze(first);
        var (secondResult, _, _) = Analyze(second);
        var firstHelpers = firstResult.Callables
            .Where(static item => item.Member is "C.H" or "C.H<T>")
            .ToArray();
        await Assert.That(firstHelpers.Length).IsEqualTo(2);
        var plain = firstHelpers.Single(static item => item.Member == "C.H");
        var generic = firstHelpers.Single(static item => item.Member == "C.H<T>");
        await Assert.That(plain.Id).IsNotEqualTo(generic.Id);
        await Assert.That(plain.ReturnsNormally).IsTrue();
        await Assert.That(plain.Unknown).IsFalse();
        await Assert.That(generic.AlwaysRaises).IsTrue();
        await Assert.That(generic.ReturnsNormally).IsFalse();
        var firstFailure = firstResult.Failures.Single();
        await Assert.That(firstFailure.Member).IsEqualTo("C.A()");
        await Assert.That(firstFailure.Crossing!.Callee).IsEqualTo(plain.Id);

        var secondHelpers = secondResult.Callables
            .Where(static item => item.Member is "C.H" or "C.H<T>")
            .ToArray();
        await Assert.That(secondHelpers.Single(static item => item.Member == "C.H").Id).IsEqualTo(plain.Id);
        await Assert.That(secondHelpers.Single(static item => item.Member == "C.H<T>").Id).IsEqualTo(generic.Id);
        var secondFailure = secondResult.Failures.Single();
        await Assert.That(secondFailure.Member).IsEqualTo("C.A()");
        await Assert.That(secondFailure.Crossing!.Callee).IsEqualTo(plain.Id);
    }

    [Test]
    public async Task UnknownPaths_NeverProduceAlwaysRaisesSummary() {
        const string source = """
            class C {
                void M(bool b) { try { } catch { Branched(b); } }
                void N() { try { } catch { Caught(); } }
                void O() { try { } catch { Throws(); } }
                void Branched(bool b) { if (b) throw new System.InvalidOperationException(); else Missing(); }
                void Caught() { try { Missing(); } catch (System.Exception) { throw; } }
                void Throws() { throw new System.InvalidOperationException(); }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        await Assert.That(result.Failures).IsEmpty();
        await Assert.That(analysis.GetFailurePaths()).IsEmpty();
        var branched = result.Callables.Single(static item => item.Member == "C.Branched");
        var caught = result.Callables.Single(static item => item.Member == "C.Caught");
        var throws = result.Callables.Single(static item => item.Member == "C.Throws");
        await Assert.That(branched.AlwaysRaises).IsFalse();
        await Assert.That(branched.Unknown).IsTrue();
        await Assert.That(caught.AlwaysRaises).IsFalse();
        await Assert.That(caught.Unknown).IsTrue();
        await Assert.That(throws.AlwaysRaises).IsTrue();
        await Assert.That(throws.Unknown).IsFalse();
        await Assert.That(result.Callables.All(static item => !(item.AlwaysRaises && item.Unknown))).IsTrue();
    }

    [Test]
    public async Task ConstructedGenericTypeCall_ResolvesGenericDeclarationSummary() {
        const string source = """
            class G<T> { public void H() { } }
            class C {
                void M() { try { } catch { new G<int>().H(); } }
            }
            """;
        var (result, _, _) = Analyze(source);
        var helper = result.Callables.Single(static item => item.Member == "G<T>.H");
        var failure = result.Failures.Single();
        await Assert.That(helper.ReturnsNormally).IsTrue();
        await Assert.That(failure.Member).IsEqualTo("C.M()");
        await Assert.That(failure.Crossing!.Callee).IsEqualTo(helper.Id);
        await Assert.That(failure.Traits.HasFlag(FailurePathTraits.Interprocedural)).IsTrue();
    }

    [Test]
    public async Task VirtualAbstractAndOverrideHelpers_AreUnknownAndDoNotProduceFinding() {
        const string source = """
            abstract class A { public abstract void H(); }
            class V { public virtual void H() { } }
            class W : V { public override void H() { throw new System.InvalidOperationException(); } }
            class C {
                void M(V v) { try { } catch { v.H(); } }
                void N(W w) { try { } catch { w.H(); } }
                void O(A a) { try { } catch { a.H(); } }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        await Assert.That(result.Failures).IsEmpty();
        await Assert.That(analysis.GetFailurePaths()).IsEmpty();
        var helpers = result.Callables.Where(static item => item.Member.EndsWith(".H", StringComparison.Ordinal)).ToArray();
        await Assert.That(helpers.Length).IsEqualTo(3);
        await Assert.That(helpers.All(static item =>
                item.Unknown && !item.ReturnsNormally && !item.AlwaysRaises)).IsTrue();
        var candidates = analysis.GetModuleMetadata<FailurePathCatalogMetadata>()!.Candidates;
        await Assert.That(candidates.Count).IsEqualTo(3);
        await Assert.That(candidates.All(static candidate =>
                candidate.Clearance == FailurePathClearance.UnknownCallee
                && candidate.Propagation == FailurePropagation.Unknown)).IsTrue();
    }

    [Test]
    public async Task TypedCatchAndNonterminatingLoopHelpers_AreUnknownNotReturnsNormally() {
        const string source = """
            class C {
                void M() { try { } catch { Typed(); } }
                void N() { try { } catch { Forever(); } }
                void Typed() { try { throw new System.InvalidOperationException(); } catch (System.ArgumentException) { } }
                void Forever() { while (true) { } }
                void ForeverFor() { for (;;) { } }
                void ForeverDo() { do { } while (true); }
                void LoopRaises() { while (true) { throw new System.InvalidOperationException(); } }
                void LoopBreaks() { while (true) { break; } }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        await Assert.That(result.Failures.All(static fact =>
                fact.Member is not ("C.M()" or "C.N()")
                && !fact.Traits.HasFlag(FailurePathTraits.Interprocedural))).IsTrue();
        await Assert.That(analysis.GetFailurePaths().All(static fact =>
                !fact.Traits.HasFlag(FailurePathTraits.Interprocedural))).IsTrue();
        var typed = result.Callables.Single(static item => item.Member == "C.Typed");
        var forever = result.Callables.Single(static item => item.Member == "C.Forever");
        var foreverFor = result.Callables.Single(static item => item.Member == "C.ForeverFor");
        var foreverDo = result.Callables.Single(static item => item.Member == "C.ForeverDo");
        foreach (var callable in new[] { typed, forever, foreverFor, foreverDo }) {
            await Assert.That(callable.ReturnsNormally).IsFalse();
            await Assert.That(callable.Unknown).IsTrue();
            await Assert.That(callable.AlwaysRaises).IsFalse();
        }
        await Assert.That(result.Callables.Single(static item => item.Member == "C.LoopRaises").AlwaysRaises).IsTrue();
        await Assert.That(result.Callables.Single(static item => item.Member == "C.LoopBreaks").ReturnsNormally).IsTrue();
    }

    [Test]
    public async Task EarlyReturnAndReturnInsideEndlessLoop_AreNormalCompletions() {
        const string source = """
            class C {
                void M(bool x) { try { } catch { RetNoLoop(x); } }
                void N(bool x) { try { } catch { RetLoop(x); } }
                void RetNoLoop(bool x) { if (x) return; throw new System.InvalidOperationException(); }
                void RetLoop(bool x) { while (true) { if (x) return; throw new System.InvalidOperationException(); } }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        var retNoLoop = result.Callables.Single(static item => item.Member == "C.RetNoLoop");
        var retLoop = result.Callables.Single(static item => item.Member == "C.RetLoop");
        foreach (var callable in new[] { retNoLoop, retLoop }) {
            await Assert.That(callable.ReturnsNormally).IsTrue();
            await Assert.That(callable.AlwaysRaises).IsFalse();
            await Assert.That(callable.Unknown).IsFalse();
        }
        var failures = result.Failures.Where(static fact => fact.Kind == FailurePathKind.SwallowedFailure).ToArray();
        await Assert.That(failures.Length).IsEqualTo(2);
        await Assert.That(failures.Select(static fact => fact.Member ?? string.Empty).ToArray()).IsEquivalentTo(["C.M(bool)", "C.N(bool)"]);
        await Assert.That(failures.All(static fact =>
            fact.Propagation == FailurePropagation.Swallowed
            && fact.Traits.HasFlag(FailurePathTraits.Interprocedural)
            && fact.Crossing is { CrossesCall: true, Callee: not null })).IsTrue();
        await Assert.That(analysis.GetFailurePaths().Count).IsEqualTo(2);
    }

    [Test]
    public async Task CatchExceptionCatchAll_IsReturnsNormallyWhileTypedAndFilteredCatchAreUnknown() {
        const string source = """
            using System;
            class C {
                void CatchAll() { try { throw new InvalidOperationException(); } catch (Exception) { } }
                void Typed() { try { throw new InvalidOperationException(); } catch (ArgumentException) { } }
                void Filtered(bool b) { try { throw new InvalidOperationException(); } catch (Exception) when (b) { } }
            }
            """;
        var (result, _, _) = Analyze(source);
        var catchAll = result.Callables.Single(static item => item.Member == "C.CatchAll");
        var typed = result.Callables.Single(static item => item.Member == "C.Typed");
        var filtered = result.Callables.Single(static item => item.Member == "C.Filtered");
        await Assert.That(catchAll.ReturnsNormally).IsTrue();
        await Assert.That(catchAll.AlwaysRaises).IsFalse();
        await Assert.That(catchAll.Unknown).IsFalse();
        foreach (var callable in new[] { typed, filtered }) {
            await Assert.That(callable.ReturnsNormally).IsFalse();
            await Assert.That(callable.AlwaysRaises).IsFalse();
            await Assert.That(callable.Unknown).IsTrue();
        }
    }

    [Test]
    public async Task CaughtExceptionUsedForCaptureLogOrDiagnostic_IsHandledNotSwallowed() {
        const string source = """
            using System;
            using System.Runtime.ExceptionServices;
            class C {
                ExceptionDispatchInfo? pending;
                void Capture() {
                    try { throw new InvalidOperationException(); }
                    catch (Exception ex) { pending = ExceptionDispatchInfo.Capture(ex); }
                    pending?.Throw();
                }
                void Log() { try { } catch (Exception ex) { Console.WriteLine(ex); } }
                string Convert() { try { return ""; } catch (Exception ex) { return ex.Message; } }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        await Assert.That(result.Failures).IsEmpty();
        await Assert.That(analysis.GetFailurePaths()).IsEmpty();
    }

    [Test]
    public async Task ConditionalOrDiscardedExceptionUse_StillReportsSwallowedFailure() {
        const string source = """
            using System;
            class C {
                bool Verbose { get; set; }
                bool IsBusy { get; set; }
                void Conditional() { try { } catch (Exception ex) { if (Verbose) Console.WriteLine(ex); } }
                void Discarded() { try { } catch (Exception ex) { var message = ex.Message; } }
                void ResetBusy() { try { } catch { IsBusy = false; } }
            }
            """;
        var (result, _, _) = Analyze(source);
        var failures = result.Failures.Where(static fact => fact.Kind == FailurePathKind.SwallowedFailure).ToArray();
        await Assert.That(failures.Length).IsEqualTo(3);
    }

    [Test]
    public async Task CatchCallingOnlyHelper_StillReportsSwallowedFailure() {
        const string source = "class C { void M() { try { } catch (System.Exception) { Helper(); } } void Helper() { } }";
        var (result, _, _) = Analyze(source);
        await Assert.That(result.Failures.Single().Kind).IsEqualTo(FailurePathKind.SwallowedFailure);
    }

    [Test]
    public async Task ContinueHandlerInLoop_IsNotSwallowedFailure() {
        const string source = """
            class C {
                void M() {
                    while (true) {
                        try { } catch { continue; }
                    }
                }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        await Assert.That(result.Failures).IsEmpty();
        await Assert.That(analysis.GetFailurePaths()).IsEmpty();
        await Assert.That(analysis.GetModuleMetadata<FailurePathCatalogMetadata>()!.Candidates).IsEmpty();
    }

    [Test]
    public async Task SharedSwitchSectionBody_ReportsOneDeterministicFinding() {
        const string source = """
            class C {
                void M(int x) {
                    switch (x) {
                        case 1:
                        case 2:
                            try { } catch { }
                            break;
                    }
                }
            }
            """;
        var (result, analysis, _) = Analyze(source);
        var failure = result.Failures.Single();
        await Assert.That(failure.Kind).IsEqualTo(FailurePathKind.SwallowedFailure);
        await Assert.That(failure.Site).IsEqualTo("csharp.catch.empty");
        await Assert.That(result.Findings.Count(static finding => finding.Code == "FLP0001")).IsEqualTo(1);
        await Assert.That(result.Findings.Select(static finding => finding.Id).Distinct().Count()).IsEqualTo(result.Findings.Count);
        await Assert.That(analysis.GetFailurePaths().Count).IsEqualTo(1);
        await Assert.That(analysis.Diagnostics.Count(static diagnostic => diagnostic.Code == "FLP0001")).IsEqualTo(1);
        var again = Analyze(source);
        await Assert.That(again.Result.Failures.Select(static fact => fact.Id).SequenceEqual(result.Failures.Select(static fact => fact.Id))).IsTrue();
        await Assert.That(again.Result.Findings.Select(static finding => finding.Id).SequenceEqual(result.Findings.Select(static finding => finding.Id))).IsTrue();
    }

    [Test]
    public async Task TryCatchFollowedByUnconditionalThrow_DoesNotReportSwallowedFailure() {
        const string source = """
            using System;
            class C {
                void AlwaysThrows() {
                    try { } catch { }
                    throw new InvalidOperationException();
                }
                void NestedAlwaysThrows(bool condition) {
                    if (condition) {
                        try { } catch { }
                        throw new InvalidOperationException();
                    }
                }
                void BranchesThrow(bool condition) {
                    try { } catch { }
                    if (condition) throw new InvalidOperationException();
                    else throw new ArgumentException();
                }
                void ConditionalThrow(bool condition) {
                    try { } catch { }
                    if (condition) throw new InvalidOperationException();
                }
                void ContinuesNormally() {
                    try { } catch { }
                    Console.WriteLine("after");
                }
            }
            """;
        var (result, _, _) = Analyze(source);
        var failures = result.Failures.Where(static fact => fact.Kind == FailurePathKind.SwallowedFailure).ToArray();
        await Assert.That(failures.Length).IsEqualTo(2);
        await Assert.That(failures.Select(static fact => fact.Member ?? string.Empty).Order(StringComparer.Ordinal).ToArray())
            .IsEquivalentTo(["C.ConditionalThrow(bool)", "C.ContinuesNormally()"]);
    }

    [Test]
    public async Task ManyBranchingCalls_KeepConditionSetsMinimal() {
        var branches = string.Concat(
            Enumerable.Range(1, 18).Select(index =>
                $"        if (x > {index}) B(); else C();\n"));
        var source = $$"""
            class C {
                static void B() { }
                static void C() { }
                static void M(int x) {
                    if (x > 0) B();
            {{branches}}        }
            }
            """;
        var (result, _, _) = Analyze(source);
        var callable = result.Callables.Single(static item => item.Member == "C.M");
        await Assert.That(callable.ReturnsNormally).IsTrue();
        await Assert.That(callable.AlwaysRaises).IsFalse();
    }

    [Test]
    public async Task StaleRangesFromTryLoopsIncrementsAndOutArguments_DoNotHideSwallowedFailure() {
        const string source = """
            using System;
            using System.Collections.Generic;
            class C {
                static int F() => 5;
                static void W() { }
                void TryWrite() {
                    int n = 0;
                    try { n = F(); W(); } catch (Exception) { }
                    if (n == 0) throw new InvalidOperationException();
                }
                void LoopWrite(List<int> xs) {
                    int n = 0;
                    foreach (var x in xs) n = 1;
                    try { W(); } catch (Exception) { }
                    if (n == 0) throw new InvalidOperationException();
                }
                void Increment() {
                    int n = 0;
                    n++;
                    try { W(); } catch (Exception) { }
                    if (n == 0) throw new InvalidOperationException();
                }
                void OutWrite(string s) {
                    int n = 0;
                    int.TryParse(s, out n);
                    try { W(); } catch (Exception) { }
                    if (n == 0) throw new InvalidOperationException();
                }
            }
            """;
        var (result, _, _) = Analyze(source);
        var failures = result.Failures.Where(static fact => fact.Kind == FailurePathKind.SwallowedFailure).ToArray();
        await Assert.That(failures.Select(static fact => fact.Member ?? string.Empty).Order(StringComparer.Ordinal).ToArray())
            .IsEquivalentTo([
                "C.Increment()", "C.LoopWrite(System.Collections.Generic.List<int>)",
                "C.OutWrite(string)", "C.TryWrite()"
            ]);
    }

    [Test]
    public async Task TryCatchSentinelThenConditionalThrow_ReportsOnlyPathsThatDoNotThrow() {
        const string source = """
            using System;
            using System.Buffers;
            class C {
                static int F() => 0;
                [System.Diagnostics.CodeAnalysis.DoesNotReturn]
                static void InvalidEnvelope() => throw new InvalidOperationException();
                void NegativeSentinel() {
                    int d = 0;
                    try { d = F(); } catch (Exception) { d = -1; }
                    if (d < 0) throw new InvalidOperationException();
                }
                void HelperSentinel() {
                    int d = 0;
                    try { d = F(); } catch (Exception) { d = -1; }
                    if (d < 0) InvalidEnvelope();
                }
                void LengthSentinel(ReadOnlySpan<byte> destination) {
                    int decoded;
                    try { decoded = F(); } catch (Exception) { decoded = -1; }
                    if (decoded != destination.Length) InvalidEnvelope();
                }
                void ParameterSentinel(int uncompressedLength) {
                    _ = ArrayPool<byte>.Shared.Rent(uncompressedLength);
                    int decoded;
                    try { decoded = F(); } catch (Exception) { decoded = -1; }
                    if (decoded != uncompressedLength) InvalidEnvelope();
                }
                int ParameterSentinelWithReturn(int uncompressedLength) {
                    _ = ArrayPool<byte>.Shared.Rent(uncompressedLength);
                    int decoded;
                    try { decoded = F(); } catch (Exception) { decoded = -1; }
                    if (decoded != uncompressedLength) { InvalidEnvelope(); }
                    return decoded;
                }
                void UnknownSentinel(int x) {
                    int d = 0;
                    try { d = F(); } catch (Exception) { d = -1; }
                    if (d < x) throw new InvalidOperationException();
                }
                void FalseSentinel() {
                    int d = 0;
                    try { d = F(); } catch (Exception) { d = -1; }
                    if (d > 0) throw new InvalidOperationException();
                }
                void SentinelReturns() {
                    int d = 0;
                    try { d = F(); } catch (Exception) { d = -1; }
                    if (d < 0) return;
                }
                void DirectDoesNotReturn() {
                    try { } catch { }
                    InvalidEnvelope();
                }
            }
            """;
        var (result, _, _) = Analyze(source);
        var failures = result.Failures.Where(static fact => fact.Kind == FailurePathKind.SwallowedFailure).ToArray();
        await Assert.That(failures.Select(static fact => fact.Member ?? string.Empty).Order(StringComparer.Ordinal).ToArray())
            .IsEquivalentTo([
                "C.FalseSentinel()", "C.SentinelReturns()", "C.UnknownSentinel(int)"
            ]);
    }

    [Test]
    public async Task TryCatchContinuation_DoesNotCrossCallableOrLoopBoundaries() {
        const string source = """
            using System;
            class C {
                static void Work() { }
                void LoopReturns(int[] xs) {
                    foreach (var x in xs) { if (x == 0) return; try { Work(); } catch { } }
                    throw new InvalidOperationException();
                }
                Action LambdaThenThrow() { Action a = () => { try { Work(); } catch { } }; throw new InvalidOperationException(); }
                void LocalThenThrow() { void Local() { try { Work(); } catch { } } throw new InvalidOperationException(); }
            }
            """;
        var (result, _, _) = Analyze(source);
        var failures = result.Failures.Where(static fact => fact.Kind == FailurePathKind.SwallowedFailure).ToArray();
        await Assert.That(failures.Select(static fact => fact.Member ?? string.Empty).Order(StringComparer.Ordinal).ToArray())
            .IsEquivalentTo(["C.LambdaThenThrow()", "C.LocalThenThrow()", "C.LoopReturns(int[])"]);
    }
}
