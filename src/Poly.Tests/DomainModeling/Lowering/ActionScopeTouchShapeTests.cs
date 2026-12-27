using Poly.DomainModeling.Analysis;
using Poly.DomainModeling;
using Poly.DomainModeling.Evolution;
using Poly.Extensions.Http;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;
using Poly.Extensions.Storage.Sqlite;

using Poly.Interpretation;
namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// L-03c (#683): where the module touches an entity. <c>ActionScope.Touch(this)</c> sits at the entry of each mutator
/// (the action wrapper, a subscription handler, <c>Attach*</c>, <c>Register*Subscriber</c>), the factory records what it
/// created with <c>ActionScope.Create</c>, and the notify cascade restores its entry depth on the way out. A closed-set
/// tripwire holds every mutator the exporter emits to that rule, so a new one without a Touch fails here.
/// </summary>
public class ActionScopeTouchShapeTests {
    private const string Dsl = """
        domain T
        Shelf: entity {
          Label: Text
          books: many Book
          when books Out { assign Label to "out" }
        }
        Book: entity {
          Code: Text
          shelf: Shelf
          In: stage { Lend: action { transition to Out } }
          Out: stage { entry { transition to Back } }
          Back: stage { }
        }
        Watcher: entity {
          Label: Text
          books: many Book
          when books Out { assign Label to "watcher" }
        }
        Owner: entity {
          Label: Text
          Count: Number default(0)
          Busy: stage {
            Bump: action { assign Count to Count + 1 }
          }
          Idle: stage { }
        }
        """;

    // The handler's Touch is in the body the simulator runs, not only in the printed text.
    [Test]
    public async Task Handler_TouchIsInTheModuleBodyTheSimulatorRuns() {
        var (domain, analysis) = EvolvedDomain.FromDsl(Dsl);
        var shelf = DomainProgramProjection.ToSyntax(domain, analysis.RequireClean()).Single(t => t.Name == "Shelf");
        var handler = shelf.Methods!.Single(m => m.Name.StartsWith("WhenEach", StringComparison.Ordinal));

        await Assert.That(new CSharpGenerator().Generate(handler.Body!)).Contains("ActionScope.Touch(this)");
    }

    // ── the closed-set tripwire (amendment 2) ──────────────────────────

    static readonly LibraryCatalog ProbeCatalog = TestCatalogs.Core.With(new SqliteLibrary()).With(new HttpLibrary());
    static readonly string[] ProbeSeed = [.. ProductCatalog.AuthoringSeed, "sqlite"];

    /// <summary>
    /// Methods that write <c>this</c> with no Touch of their own, each with its reason. Anything else that writes
    /// <c>this</c> must Touch first, or be a <c>__BodyOf</c> body whose wrapper does.
    /// </summary>
    internal static readonly IReadOnlyList<(Func<string, bool> Matches, string Reason)> AllowList = [
        (name => name == "__Restore", "the scope's own restore"),
        (name => name is "EnterNotifyCascade" or "ExitNotifyCascade",
            "the cascade depth; the exit assigns the entry depth back (F2), so a rollback never needs it"),
        (name => name is "NoteAutomaticStage" or "ClearAutomaticStageChain",
            "the automatic-stage chain; every trigger clears it first, so it is not observable after an action (G8)"),
    ];

    /// <summary>
    /// <c>Create{Nav}</c> (the allow-list entry used to be any name starting with <c>Create</c>): an instance method
    /// returning <c>DomainResult&lt;T&gt;</c> that calls <c>T.Create(…)</c>. Lowered create-in calls it from an action
    /// body or a handler, which touched <c>this</c> first.
    /// </summary>
    internal static bool IsCreateNav(MethodDefinitionNode method) =>
        method.Name.StartsWith("Create", StringComparison.Ordinal)
        && method.ReturnType is NamedTypeReference { TypeName: "DomainResult", TypeArguments.Count: 1 }
        && method.Body is not null
        && PreOrder(method.Body).Any(n => n is Invoke { Delegate: Member { MemberName: "Create", Value: NamedTypeReference } });

    private static bool IsReceiverVariable(Node? node) => node is Variable or Parameter;

    /// <summary>A write through a receiver that is not <c>this</c>: a peer (`peer.X = …`) or an alias (`var a = this; a.X = …`).</summary>
    private static bool IsWriteThroughOther(Node node) => node switch {
        Assignment { Destination: Member { Value: var receiver } } => IsReceiverVariable(receiver),
        Invoke { Delegate: Member { MemberName: "Add" or "Clear" or "Remove" or "Insert" or "RemoveAt", Value: Member { Value: var receiver } } } =>
            IsReceiverVariable(receiver),
        _ => false,
    };

    internal static IEnumerable<TypeDefinitionNode> Lower(string poly) {
        var session = DomainSession.ForSource(DslFrontEnd.Instance, poly, ProbeSeed, ProbeCatalog);
        var changes = DomainCompilation.WithSeed(new PolyDslParser(poly, session).Parse(), ProbeSeed);
        var outcome = new DomainEvolution(TestCatalogs.Core, new Domain("_", [])).ApplyAndAnalyze(changes, session: session);
        if (!outcome.Succeeded)
            throw new InvalidOperationException(string.Join("; ", outcome.Analysis.Diagnostics
                .Where(d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error)
                .Select(d => d.Message)));
        _ = session.Lower(outcome.Root!, outcome.Analysis.RequireClean());
        return session.ArtifactCatalog.Artifacts
            .Where(a => a.Descriptor.Id.Type == DomainSession.EntityType && a.Payload is IEnumerable<TypeDefinitionNode>)
            .SelectMany(a => (IEnumerable<TypeDefinitionNode>)a.Payload!);
    }

    internal static IEnumerable<Node> PreOrder(Node node) {
        yield return node;
        foreach (var child in node.Children) {
            if (child is null)
                continue;
            foreach (var descendant in PreOrder(child))
                yield return descendant;
        }
    }

    private static bool IsThisField(Node? node) => node switch {
        Member { Value: ThisReference } => true,
        TypeCast { Operand: Member { Value: ThisReference } } => true,
        _ => false,
    };

    private static bool IsWriteToThis(Node node) => node switch {
        Assignment { Destination: var target } => IsThisField(target),
        Invoke { Delegate: Member { MemberName: "Add" or "Clear" or "Remove" or "Insert" or "RemoveAt", Value: var list } } =>
            IsThisField(list),
        _ => false,
    };

    private static bool IsTouchOfThis(Node node) =>
        node is Invoke { Delegate: Member { MemberName: "Touch", Value: var receiver }, Arguments: [ThisReference] }
        && receiver is TypeReference { TypeName: "Poly.Runtime.ActionScope" };

    /// <summary>Every method that writes <c>this</c> before (or without) touching it, as <c>Type.Method</c>.</summary>
    internal static List<string> Violations(IEnumerable<TypeDefinitionNode> types) {
        var violations = new List<string>();
        foreach (var type in types) {
            var methods = type.Methods ?? [];
            static bool TouchesBeforeWriting(MethodDefinitionNode method, bool requireWrite) {
                var nodes = PreOrder(method.Body!).ToList();
                var write = nodes.FindIndex(IsWriteToThis);
                var touch = nodes.FindIndex(IsTouchOfThis);
                if (write < 0)
                    return !requireWrite || touch >= 0;
                return touch >= 0 && touch < write;
            }
            foreach (var method in methods) {
                if (method.Body is null || method.IsStatic)
                    continue;
                if (PreOrder(method.Body).Any(IsWriteThroughOther)) {
                    violations.Add($"{type.Name}.{method.Name}");
                    continue;
                }
                if (!PreOrder(method.Body).Any(IsWriteToThis))
                    continue;
                if (TouchesBeforeWriting(method, requireWrite: true))
                    continue;
                if (method.Name.StartsWith(DomainModuleLowering.ActionBodyPrefix, StringComparison.Ordinal)) {
                    var wrapperName = method.Name[DomainModuleLowering.ActionBodyPrefix.Length..];
                    var wrapper = methods.FirstOrDefault(m => m.Name == wrapperName && m.Body is not null);
                    if (wrapper is not null && TouchesBeforeWriting(wrapper, requireWrite: false)
                        && PreOrder(wrapper.Body!).Any(IsTouchOfThis))
                        continue;
                }
                if (AllowList.Any(entry => entry.Matches(method.Name)) || IsCreateNav(method))
                    continue;
                violations.Add($"{type.Name}.{method.Name}");
            }
        }
        return violations;
    }

    public static IEnumerable<string> Samples() => GoldenDomains.Lowerable.Select(d => d.Path).Order(StringComparer.Ordinal);

    [Test]
    [MethodDataSource(nameof(Samples))]
    public async Task EveryMutator_TouchesThisBeforeItWrites(string relativePath) {
        var types = Lower(File.ReadAllText(Path.Combine(GoldenDomains.RepoRoot, relativePath))).ToList();

        await Assert.That(string.Join(", ", Violations(types))).IsEqualTo("");
    }

    // The tripwire is not vacuous: every mutator kind is in the probe module, and stripping one Touch is named.
    [Test]
    public async Task Tripwire_WhenOneTouchIsStripped_NamesThatMethod() {
        var types = Lower(Dsl).ToList();
        var methods = types.SelectMany(t => t.Methods ?? []).Select(m => m.Name).ToList();
        foreach (var kind in new[] { "Bump", "__BodyOfBump", "AttachBooks", "WhenEachBookOut", "__Restore", "EnterNotifyCascade" })
            await Assert.That(methods).Contains(kind);
        await Assert.That(methods.Any(m => m.StartsWith("Register", StringComparison.Ordinal))).IsTrue();
        await Assert.That(string.Join(", ", Violations(types))).IsEqualTo("");

        foreach (var (typeName, methodName) in new[] {
                     ("Shelf", "AttachBooks"), ("Shelf", "WhenEachBookOut"), ("Owner", "Bump") }) {
            var stripped = types.Select(t => t.Name != typeName ? t : t with {
                Methods = [.. t.Methods!.Select(m => m.Name != methodName ? m : m with { Body = Strip(m.Body!) })]
            }).ToList();
            var named = methodName == "Bump" ? "Owner.__BodyOfBump" : $"{typeName}.{methodName}";
            await Assert.That(Violations(stripped)).Contains(named);
        }
    }

    // L-04a (L-03c nit 2): a Register*Subscriber with its Touch stripped is named, and a write through a peer or an alias
    // is a violation by construction.
    [Test]
    public async Task Tripwire_WhenARegisterTouchIsStripped_NamesIt() {
        var types = Lower(Dsl).ToList();
        var (typeName, register) = types.SelectMany(t => (t.Methods ?? []).Select(m => (Type: t.Name, Method: m.Name)))
            .First(x => x.Method.StartsWith("Register", StringComparison.Ordinal));
        var stripped = types.Select(t => t.Name != typeName ? t : t with {
            Methods = [.. t.Methods!.Select(m => m.Name != register ? m : m with { Body = Strip(m.Body!) })]
        }).ToList();

        await Assert.That(Violations(types)).DoesNotContain($"{typeName}.{register}");
        await Assert.That(Violations(stripped)).Contains($"{typeName}.{register}");
    }

    [Test]
    public async Task Tripwire_WhenAMethodWritesAPeerOrThroughAnAlias_NamesIt() {
        static MethodDefinitionNode Method(string name, Node body) => new(name, new TypeReference("void"), Body: new Block([new Invoke(new Member(new TypeReference("Poly.Runtime.ActionScope"), "Touch"), new ThisReference()), body]));
        var peer = Method("PeerWrite", new Assignment(new Member(new Parameter("peer"), "X"), new Constant(1)));
        var alias = Method("AliasWrite", new Block([
            new Assignment(new Variable("self"), new ThisReference()),
            new Assignment(new Member(new Variable("self"), "X"), new Constant(1)),
        ]));
        var ok = Method("ThisWrite", new Assignment(new Member(new ThisReference(), "X"), new Constant(1)));
        var type = new TypeDefinitionNode("T", Methods: [peer, alias, ok]);

        await Assert.That(string.Join(", ", Violations([type]))).IsEqualTo("T.PeerWrite, T.AliasWrite");
    }

    // A non-Create{Nav} method named Create* gets no free pass any more.
    [Test]
    public async Task Tripwire_WhenAMethodIsNamedCreateButIsNotACreateNav_ItIsStillChecked() {
        var method = new MethodDefinitionNode("CreateOops", new TypeReference("void"),
            Body: new Block([new Assignment(new Member(new ThisReference(), "X"), new Constant(1))]));

        await Assert.That(string.Join(", ", Violations([new TypeDefinitionNode("T", Methods: [method])]))).IsEqualTo("T.CreateOops");
    }

    private static Node Strip(Node body) => body switch {
        Block block => new Block([.. block.Nodes.Where(n => !IsTouchOfThis(n)).Select(Strip)], block.Variables),
        TryCatchFinally tcf => tcf with { TryBlock = Strip(tcf.TryBlock) },
        _ => body,
    };
}