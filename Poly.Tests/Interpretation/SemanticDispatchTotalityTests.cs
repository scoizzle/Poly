using System.Reflection;
using System.Text.RegularExpressions;

using Poly.Ast;
using Poly.Interpretation;

namespace Poly.Tests.Interpretation;

/// <summary>
/// The semantic dispatch sites are decisions, not accidents. Every concrete Ast kind is either
/// named by a site's source or is listed here with the reason that site does not handle it, so
/// adding a kind fails this test until each site has decided.
/// <para>
/// The VM emitter, the C# writer and the Mermaid renderer already take their decision from
/// <see cref="NodeFacts"/>; the site rows below point at those flags instead of copying them.
/// </para>
/// </summary>
public class SemanticDispatchTotalityTests {
    private sealed record Site(
        string Name,
        string[] Files,
        Producers? Producer,
        Func<Type, bool> InScope,
        IReadOnlyDictionary<string, string> OptOut);

    /// <summary>Expression kinds: the only shapes a value fold evaluates. Statements and
    /// declarations are outside this site by its own contract.</summary>
    private static readonly Func<Type, bool> ExpressionKinds =
        t => typeof(Poly.Ast.Nodes.Expression).IsAssignableFrom(t);

    private static readonly Func<Type, bool> AllKinds = _ => true;

    private static readonly IReadOnlyDictionary<string, string> ConstantFoldingOptOut =
        new Dictionary<string, string>(StringComparer.Ordinal) {
            ["Assignment"] = "a fold evaluates a value; an assignment writes a place",
            ["Await"] = "suspension is an effect, not a value the fold evaluates",
            ["Default"] = "default(T) reads the analysis type, not a constant",
            ["IndexAccess"] = "an element read can throw or alias another write; not folded",
            ["InterpolatedString"] = "the literal text is not a fold result; holes are folded where they are reached",
            ["New"] = "an allocation is observable",
            ["NewArray"] = "an allocation is observable",
            ["NullForgiving"] = "the operand is folded where it appears; the wrapper is preserved by analysis",
            ["PopCount"] = "an intrinsic the VM lowers, not a folded constant",
            ["SuspendNode"] = "a suspension boundary",
            ["ThisReference"] = "the instance is not a constant",
            ["ThrowExpression"] = "a throw is observable",
            ["TypeAs"] = "a runtime type test",
            ["TypeIs"] = "a runtime type test",
            ["TypeOf"] = "a type token is typed by analysis, not folded",
        };

    private static readonly Site[] Sites = [
        new("AbiEmitter (VM)", ["Poly/Interpretation/Vm/Abi"], Producers.Vm, AllKinds,
            new Dictionary<string, string>(StringComparer.Ordinal)),
        new("CSharpWriter", ["Poly/Interpretation/CSharp/CSharpWriter.cs"], Producers.Writer, AllKinds,
            new Dictionary<string, string>(StringComparer.Ordinal)),
        new("MermaidAstGenerator", ["Poly/Interpretation/Mermaid/MermaidAstGenerator.cs"], Producers.Mermaid, AllKinds,
            new Dictionary<string, string>(StringComparer.Ordinal)),
        new("ConstantFoldingPass", ["Poly/Interpretation/Analysis/ConstantFolding/ConstantFoldingPass.cs"],
            Producer: null, ExpressionKinds, ConstantFoldingOptOut),
    ];

    [Test]
    public async Task EverySemanticDispatchSite_DecidesEveryKind() {
        var repo = GetRepoRoot();
        var failures = new List<string>();
        foreach (var site in Sites) {
            var text = StripCommentsAndStrings(string.Join('\n', site.Files.SelectMany(file =>
                File.Exists(Path.Combine(repo, file))
                    ? [File.ReadAllText(Path.Combine(repo, file))]
                    : Directory.EnumerateFiles(Path.Combine(repo, file), "*.cs", SearchOption.AllDirectories))));
            foreach (var kind in ConcreteAstKinds().Where(site.InScope)) {
                if (site.Producer is not null) {
                    // The producer table is the site's decision: a claimed kind is handled, an
                    // unclaimed one is recorded as not handled by that producer.
                    if (!NodeFacts.All.ContainsKey(kind))
                        failures.Add($"{site.Name}: {kind.Name} has no NodeFacts decision");
                    continue;
                }

                if (Regex.IsMatch(text, $@"\b{Regex.Escape(kind.Name)}\b", RegexOptions.CultureInvariant))
                    continue;
                if (site.OptOut.TryGetValue(kind.Name, out var reason) && !string.IsNullOrWhiteSpace(reason))
                    continue;
                failures.Add($"{site.Name}: {kind.Name} is neither named in {string.Join(", ", site.Files)} nor opted out with a reason");
            }
        }

        await Assert.That(string.Join(Environment.NewLine, failures)).IsEmpty()
            .Because("adding an Ast kind must decide every semantic dispatch site" + Environment.NewLine
                + string.Join(Environment.NewLine, failures));
    }

    private static Type[] ConcreteAstKinds() =>
        [.. typeof(Node).Assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && typeof(Node).IsAssignableFrom(t)
                && t.Namespace is not null
                && (t.Namespace == "Poly.Ast" || t.Namespace.StartsWith("Poly.Ast.", StringComparison.Ordinal)))
            .OrderBy(t => t.Name, StringComparer.Ordinal)];

    private static string StripCommentsAndStrings(string text) {
        text = Regex.Replace(text, @"//[^\n]*", "");
        text = Regex.Replace(text, @"/\*.*?\*/", "", RegexOptions.Singleline);
        text = Regex.Replace(text, @"""(\\.|[^""\\])*""", "\"\"");
        return text;
    }

    private static string GetRepoRoot() =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
}