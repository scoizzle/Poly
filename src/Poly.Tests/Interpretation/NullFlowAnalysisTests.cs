using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Extensions.CSharp.Roslyn;
using Poly.Interpretation.Analysis.Nullability;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Interpretation;

/// <summary>
/// Reference null-state flow through the shared pass: real C# snippets are read, analyzed with
/// C#'s type system, and queried at uses and statement points.
/// </summary>
public class NullFlowAnalysisTests {
    private static AnalysisResult Analyze(string source) =>
        CSharpInterpreter.Analyze(CSharpLanguage.Read(source));

    private static IEnumerable<Node> Walk(Node node) {
        yield return node;
        foreach (var child in node.Children)
            foreach (var descendant in Walk(child))
                yield return descendant;
    }

    private static IReadOnlyList<Variable> Uses(Node root, string name) =>
    [
        .. Walk(root).OfType<Variable>()
            .Where(variable => variable.Name == name)
            .DistinctBy(static variable => variable.Id)
            .OrderBy(static variable => variable.Location?.Line ?? 0)
            .ThenBy(static variable => variable.Location?.Column ?? 0),
    ];

    private static Parameter ParameterNamed(Node root, string name) =>
        Walk(root).OfType<Parameter>().First(parameter => parameter.Name == name);

    [Test]
    public async Task LiteralsAndAssignments_PublishStates() {
        const string source = """
            class C {
                void M() {
                    string? maybe = null;
                    string never = "x";
                    maybe;
                    never;
                }
            }
            """;
        var unit = CSharpLanguage.Read(source);
        var result = CSharpInterpreter.Analyze(unit);
        var maybe = Uses(unit, "maybe");
        var never = Uses(unit, "never");

        await Assert.That(result.GetNullState(maybe[^1])).IsEqualTo(NullState.MaybeNull);
        await Assert.That(result.GetNullState(never[^1])).IsEqualTo(NullState.NotNull);
        var nullLiteral = Walk(unit).OfType<Constant>().First(static constant => constant.Value is null);
        await Assert.That(result.GetNullState(nullLiteral)).IsEqualTo(NullState.MaybeNull);
        var nonNullLiteral = Walk(unit).OfType<Constant>().First(static constant => constant.Value is "x");
        await Assert.That(result.GetNullState(nonNullLiteral)).IsEqualTo(NullState.NotNull);
    }

    [Test]
    public async Task Parameters_GetDeclaredAnnotationStateFromTheTypeSystem() {
        const string source = """
            class C {
                void M(string? maybe, string never, int? count) {
                    maybe;
                    never;
                    count;
                }
            }
            """;
        var unit = CSharpLanguage.Read(source);
        var result = CSharpInterpreter.Analyze(unit);

        await Assert.That(result.GetNullState(Uses(unit, "maybe")[^1])).IsEqualTo(NullState.MaybeNull);
        await Assert.That(result.GetNullState(Uses(unit, "never")[^1])).IsEqualTo(NullState.NotNull);
        await Assert.That(result.GetNullState(Uses(unit, "count")[^1])).IsEqualTo(NullState.MaybeNull);
        await Assert.That(result.GetNullState(ParameterNamed(unit, "maybe"))).IsEqualTo(NullState.MaybeNull);
    }

    [Test]
    public async Task BranchRefinement_AndMergeAfterIf() {
        const string source = """
            class C {
                void M(string? s) {
                    if (s != null) {
                        s;
                    }
                    s;
                }
            }
            """;
        var unit = CSharpLanguage.Read(source);
        var result = CSharpInterpreter.Analyze(unit);
        var uses = Uses(unit, "s");

        // uses: parameter not a Variable; condition use, then-branch use, after-if use.
        await Assert.That(uses.Count).IsEqualTo(3);
        await Assert.That(result.GetNullState(uses[0])).IsEqualTo(NullState.MaybeNull);
        await Assert.That(result.GetNullState(uses[1])).IsEqualTo(NullState.NotNull);
        await Assert.That(result.GetNullState(uses[2])).IsEqualTo(NullState.MaybeNull);
    }

    [Test]
    public async Task GuardReturn_RefinesFallingThroughPathToNotNull() {
        const string source = """
            class C {
                void M(string? s) {
                    if (s == null) { return; }
                    s;
                }
            }
            """;
        var unit = CSharpLanguage.Read(source);
        var result = CSharpInterpreter.Analyze(unit);
        var after = Uses(unit, "s")[^1];

        await Assert.That(result.GetNullState(after)).IsEqualTo(NullState.NotNull);
    }

    [Test]
    public async Task GuardThrow_RefinesFallingThroughPathToNotNull() {
        const string source = """
            class C {
                void M(string? s) {
                    if (s is null) { throw new System.InvalidOperationException("null"); }
                    s;
                }
            }
            """;
        var unit = CSharpLanguage.Read(source);
        var result = CSharpInterpreter.Analyze(unit);
        var after = Uses(unit, "s")[^1];

        await Assert.That(result.GetNullState(after)).IsEqualTo(NullState.NotNull);
    }

    [Test]
    public async Task IsNotNullGuard_AndNegatedGuard_RefineTheBranch() {
        const string source = """
            class C {
                void M(string? s) {
                    if (s is not null) {
                        s;
                    }
                    if (!(s is not null)) { return; }
                    s;
                }
            }
            """;
        var unit = CSharpLanguage.Read(source);
        var result = CSharpInterpreter.Analyze(unit);
        var uses = Uses(unit, "s");

        // condition, then-branch, second condition operand, final use
        await Assert.That(uses.Count).IsEqualTo(4);
        await Assert.That(result.GetNullState(uses[1])).IsEqualTo(NullState.NotNull);
        await Assert.That(result.GetNullState(uses[3])).IsEqualTo(NullState.NotNull);
    }

    [Test]
    public async Task NullForgiving_TurnsTheOperandAndResultNotNull() {
        const string source = """
            class C {
                void M(string? s) {
                    var t = s!;
                    t;
                    s;
                }
            }
            """;
        var unit = CSharpLanguage.Read(source);
        var result = CSharpInterpreter.Analyze(unit);
        var forgiving = Walk(unit).OfType<NullForgiving>().Single();

        await Assert.That(result.GetNullState(forgiving)).IsEqualTo(NullState.NotNull);
        await Assert.That(result.GetNullState(Uses(unit, "t")[^1])).IsEqualTo(NullState.NotNull);
        await Assert.That(result.GetNullState(Uses(unit, "s")[^1])).IsEqualTo(NullState.NotNull);
    }

    [Test]
    public async Task Coalesce_AndCoalesceAssignment_ProduceNotNull() {
        const string source = """
            class C {
                void M(string? s, string? maybe) {
                    var fromLiteral = s ?? "fallback";
                    var fromMaybe = s ?? maybe;
                    s ??= "assigned";
                    fromLiteral;
                    fromMaybe;
                    s;
                }
            }
            """;
        var unit = CSharpLanguage.Read(source);
        var result = CSharpInterpreter.Analyze(unit);

        await Assert.That(result.GetNullState(Uses(unit, "fromLiteral")[^1])).IsEqualTo(NullState.NotNull);
        await Assert.That(result.GetNullState(Uses(unit, "fromMaybe")[^1])).IsEqualTo(NullState.MaybeNull);
        await Assert.That(result.GetNullState(Uses(unit, "s")[^1])).IsEqualTo(NullState.NotNull);
    }

    [Test]
    public async Task LoopFixedPoint_DoesNotLeakBodyAssignmentPastSkippableLoop() {
        const string source = """
            class C {
                void M(string? s, bool again) {
                    while (again) {
                        s = "x";
                        s;
                    }
                    s;
                    do {
                        s = "y";
                    } while (again);
                    s;
                }
            }
            """;
        var unit = CSharpLanguage.Read(source);
        var result = CSharpInterpreter.Analyze(unit);
        var uses = Uses(unit, "s");

        // Uses: condition none (no s), assignment destination + body use, after while, do body destination, after do.
        var insideBody = uses[1];
        await Assert.That(result.GetNullState(insideBody)).IsEqualTo(NullState.NotNull);
        var afterWhile = uses[2];
        await Assert.That(result.GetNullState(afterWhile)).IsEqualTo(NullState.MaybeNull);
        var afterDoWhile = uses[^1];
        // The do body always runs and assigns "y" before the condition is tested.
        await Assert.That(result.GetNullState(afterDoWhile)).IsEqualTo(NullState.NotNull);
    }

    [Test]
    public async Task DoWhileFixedPoint_BodyAlwaysRunsSoExitIsNotNull() {
        const string source = """
            class C {
                void M(string? s, bool again) {
                    do {
                        s = "y";
                    } while (again);
                    s;
                }
            }
            """;
        var unit = CSharpLanguage.Read(source);
        var result = CSharpInterpreter.Analyze(unit);

        await Assert.That(result.GetNullState(Uses(unit, "s")[^1])).IsEqualTo(NullState.NotNull);
    }

    [Test]
    public async Task Switch_RefinesNullCaseAndDefaultMerge() {
        const string source = """
            class C {
                void M(string? s) {
                    switch (s) {
                        case null:
                            s;
                            break;
                        default:
                            s;
                            break;
                    }
                    s;
                }
            }
            """;
        var unit = CSharpLanguage.Read(source);
        var result = CSharpInterpreter.Analyze(unit);
        var uses = Uses(unit, "s");

        // switch value, case null body use, default body use, after switch
        await Assert.That(uses.Count).IsEqualTo(4);
        await Assert.That(result.GetNullState(uses[1])).IsEqualTo(NullState.MaybeNull);
        await Assert.That(result.GetNullState(uses[2])).IsEqualTo(NullState.NotNull);
        await Assert.That(result.GetNullState(uses[3])).IsEqualTo(NullState.MaybeNull);
    }

    [Test]
    public async Task OrdinaryCallAndMemberRead_AreConservativeForReferences() {
        const string source = """
            class C {
                string Name = "x";
                string Get() => "y";
                void M(C c) {
                    var name = c.Name;
                    var got = c.Get();
                    name;
                    got;
                }
            }
            """;
        var unit = CSharpLanguage.Read(source);
        var result = CSharpInterpreter.Analyze(unit);

        await Assert.That(result.GetNullState(Uses(unit, "name")[^1])).IsEqualTo(NullState.MaybeNull);
        await Assert.That(result.GetNullState(Uses(unit, "got")[^1])).IsEqualTo(NullState.MaybeNull);
    }

    [Test]
    public async Task StatementPointMetadata_ReportsStateAfterStatement() {
        const string source = """
            class C {
                void M(string? s) {
                    if (s == null) { return; }
                    s;
                }
            }
            """;
        var unit = CSharpLanguage.Read(source);
        var result = CSharpInterpreter.Analyze(unit);
        var method = unit.Types.Single().Methods!.Single();
        var parameter = method.Parameters!.Single();
        var body = (Block)method.Body!;
        var guard = (IfStatement)body.Nodes[0];

        await Assert.That(result.GetNullStateAfter(guard, parameter)).IsEqualTo(NullState.NotNull);
        await Assert.That(result.GetNullStateAfter(body, parameter)).IsEqualTo(NullState.NotNull);
    }

    [Test]
    public async Task VmAndPrintedCSharp_KeepBehaviorForNullChecksAndCoalesce() {
        var isNull = CSharpScript.Run("string? s = null;\ns is null");
        await Assert.That(isNull.Success).IsTrue().Because(string.Join("; ", isNull.Diagnostics));
        await Assert.That(isNull.Value).IsEqualTo("true");

        var isNotNull = CSharpScript.Run("string? s = null;\ns ??= \"ok\";\ns is not null ? s : \"no\"");
        await Assert.That(isNotNull.Success).IsTrue().Because(string.Join("; ", isNotNull.Diagnostics));
        await Assert.That(isNotNull.Value).IsEqualTo("\"ok\"");

        const string source = "class C { bool M(string? s) { return s is not null; } }";
        var printed = CSharpLanguage.Write(CSharpLanguage.Read(source));
        await Assert.That(printed).Contains("!= null").And.DoesNotContain("is not null");
        var again = CSharpLanguage.Write(CSharpLanguage.Read(printed));
        await Assert.That(again).IsEqualTo(printed);
    }

    [Test]
    public async Task RoslynTypeSystem_ReportsAnnotatedReferenceNullability() {
        const string source = "class C { void M(string? maybe, string never, int? count, int plain) { } }";
        var tree = CSharpSyntaxTree.ParseText(source,
            CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview));
        var compilation = CSharpCompilation.Create(
            "NullabilityProbe", [tree],
            RoslynReferences.Core,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));
        var model = compilation.GetSemanticModel(tree);
        var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var parameters = method.ParameterList.Parameters
            .Select(parameter => (IParameterSymbol)model.GetDeclaredSymbol(parameter)!)
            .ToArray();
        var system = new RoslynTypeSystem(compilation);
        INullabilityRules rules = system;
        var maybe = system.Define(parameters[0].Type)!;
        var never = system.Define(parameters[1].Type)!;
        var count = system.Define(parameters[2].Type)!;
        var plain = system.Define(parameters[3].Type)!;

        await Assert.That(rules.IsReferenceType(maybe)).IsTrue();
        await Assert.That(rules.IsReferenceType(never)).IsTrue();
        await Assert.That(rules.IsReferenceType(count)).IsFalse();
        await Assert.That(rules.DeclaredNullState(maybe, annotated: false)).IsEqualTo(NullState.MaybeNull);
        await Assert.That(rules.DeclaredNullState(never, annotated: false)).IsEqualTo(NullState.NotNull);
        await Assert.That(rules.DeclaredNullState(count, annotated: false)).IsEqualTo(NullState.MaybeNull);
        await Assert.That(rules.DeclaredNullState(plain, annotated: false)).IsEqualTo(NullState.NotNull);
    }

    [Test]
    public async Task NullStates_LatticeAndGuardsFailClosed() {
        await Assert.That(NullStates.Join(NullState.NotNull, NullState.NotNull)).IsEqualTo(NullState.NotNull);
        await Assert.That(NullStates.Join(NullState.NotNull, NullState.MaybeNull)).IsEqualTo(NullState.MaybeNull);
        await Assert.That(NullStates.Join(NullState.MaybeNull, NullState.Unknown)).IsEqualTo(NullState.Unknown);
        await Assert.That(NullStates.Join(NullState.NotNull, NullState.Unknown)).IsEqualTo(NullState.Unknown);
        await Assert.That(NullStates.IsNotNull(NullState.Unknown)).IsFalse();
        await Assert.That(NullStates.MayBeNull(NullState.Unknown)).IsTrue();
        await Assert.That(NullStates.Normalize((NullState)99)).IsEqualTo(NullState.Unknown);
    }
}
