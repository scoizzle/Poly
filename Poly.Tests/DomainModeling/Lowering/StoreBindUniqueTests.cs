using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.Interpretation.CSharp;

namespace Poly.Tests.DomainModeling.Lowering;

public class StoreBindUniqueTests {
    [Test]
    public async Task UniqueAssign_Runtime_LowersToEnsureUniqueThenAssign() {
        var entity = PermitEntity();
        var pass = new EffectLoweringPass(entity, LoweringFixtures.Context(new Parameter("entity", new TypeReference(entity.Name)), entity));

        var lowered = pass.TryLowerVmNode(new AssignEffect(
            DomainExpression.Property("Plate"),
            DomainExpression.Property("plate")));

        await Assert.That(lowered).IsNotNull();
        var nodes = Flatten(lowered!).ToList();
        await Assert.That(nodes.Any(n =>
            n is Invoke { Delegate: Member { MemberName: "EnsureUnique" } } inv
            && inv.Arguments is [Constant { Value: "Plate" }, _])).IsTrue();
        await Assert.That(nodes.Any(n =>
            n is Assignment { Destination: Member { MemberName: "Plate" } })).IsTrue();
    }

    [Test]
    public async Task UniqueAssign_Export_LowersToEnsureUniqueThenAssign() {
        var entity = PermitEntity();
        var pass = new EffectLoweringPass(entity, LoweringFixtures.Context(new ThisReference(), entity));

        var lowered = pass.TryLowerVmNode(new AssignEffect(
            DomainExpression.Property("Plate"),
            DomainExpression.Property("plate")));
        var cs = new CSharpGenerator().Generate(lowered!);

        await Assert.That(cs).Contains("EnsureUnique");
        await Assert.That(cs).Contains("Plate");
    }

    [Test]
    public async Task Export_CreateFactory_NamesNoDeiRuntime() {
        var entity = PermitEntity();
        // C-05: a bare session is DMLIB001 for `unique`, so the domain names the library that
        // compiles it. The guard the export then holds is the storage port's, and it never names
        // the DEI runtime.
        var domain = ValidDomain.Create("Parking", [entity], extensions: ["persistence"]);
        var analysis = DomainModelAnalyzer.Analyze(domain);
        var cs = new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean()));
        var create = ExportedCSharp.ExtractMethod(cs, "static DomainResult<Permit> Create(");
        await Assert.That(create).Contains("var __created = new Permit(");
        await Assert.That(create).DoesNotContain("CheckUnique");
        await Assert.That(cs).DoesNotContain("DomainInstanceStore");
        await Assert.That(cs).DoesNotContain("PrintedCollision");
        await Assert.That(cs).DoesNotContain("PrintedRecord");
        await Assert.That(cs).Contains("EnsureUnique(string propertyName");
    }

    /// <summary>
    /// #524: the printed module exposes no <c>EnsureUnique</c> stub. It is dead — the storage library
    /// rewrites every unique assign onto the port, and a document whose <c>uses</c> names no library
    /// that compiles <c>unique</c> is DMLIB001 — so it prints private, not as API a caller can reach.
    /// What a caller does get is the create guard, and that guard is the port's.
    /// </summary>
    [Test]
    public async Task Export_UniqueProperty_ExposesNoEnsureUniqueStub() {
        var session = ParitySessions.Create();
        var changes = new PolyDslParser("""
            domain Parking
            Permit: entity {
              Plate: Text unique
              Relabel: action (plate: Text) { assign Plate to plate }
            }
            """, session).Parse();
        var evolved = new DomainEvolution(DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(changes, session: session);
        if (!evolved.Succeeded)
            throw new InvalidOperationException(string.Join("; ", evolved.Analysis.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Message)));
        var cs = new CSharpGenerator().Generate(session.Lower(evolved.Root!, evolved.Analysis.RequireClean()));

        await Assert.That(cs).DoesNotContain("public DomainResult EnsureUnique");
        await Assert.That(cs).Contains("private DomainResult EnsureUnique(string propertyName");
        await Assert.That(cs).Contains("ExistsWithPlate(");
        await Assert.That(cs).Contains("db.Exists(\"Permit\", \"Plate\", plate)");
    }

    [Test]
    public async Task NonUniqueAssign_Runtime_ChecksRequiredNotUnique() {
        var name = new Property("Name", new DomainTypeReference("Text"), []);
        var entity = new Entity("Person",
            Properties: [name],
            Actions: [], Policies: [], Stages: []);
        var pass = new EffectLoweringPass(entity, LoweringFixtures.Context(new Parameter("entity", new TypeReference(entity.Name)), entity));

        var lowered = pass.TryLowerVmNode(new AssignEffect(
            DomainExpression.Property("Name"),
            DomainExpression.Property("incoming")));

        var cs = new CSharpGenerator().Generate(lowered!);
        // L-08b: required means non-null for every type, so the required check is `== null`.
        await Assert.That(cs).Contains("== null");
        await Assert.That(cs).Contains("'Name' is required.");
        await Assert.That(cs).DoesNotContain("EnsureUnique");
    }

    [Test]
    public async Task NonUniqueAssign_SatisfiedConstant_SkipsTheGuard() {
        // D14: a literal that provably satisfies required text is not re-checked.
        var name = new Property("Name", new DomainTypeReference("Text"), []);
        var entity = new Entity("Person",
            Properties: [name],
            Actions: [], Policies: [], Stages: []);
        var pass = new EffectLoweringPass(entity, LoweringFixtures.Context(new Parameter("entity", new TypeReference(entity.Name)), entity));

        var lowered = pass.TryLowerVmNode(new AssignEffect(
            DomainExpression.Property("Name"),
            DomainExpression.Literal("Ada")));

        var cs = new CSharpGenerator().Generate(lowered!);
        await Assert.That(cs).DoesNotContain("'Name' is required.");
        await Assert.That(cs).DoesNotContain("EnsureUnique");
    }

    [Test]
    [Arguments("[]", false)]
    [Arguments("length", true)]
    public async Task NonUniqueAssign_EmptyStringConstant_SkipsTheGuardUnlessALengthRefusesIt(string constraints, bool guarded) {
        // L-08b (owner ruling): an empty string is a value, so a literal "" satisfies required;
        // only a length (or pattern) that refuses it keeps the guard.
        var name = new Property("Name", new DomainTypeReference("Text"),
            constraints == "length"
                ? new Constraint[] { new Poly.DomainModeling.Ontology.Constraints.LengthConstraint(1, 10) }
                : Array.Empty<Constraint>());
        var entity = new Entity("Person",
            Properties: [name],
            Actions: [], Policies: [], Stages: []);
        var pass = new EffectLoweringPass(entity, LoweringFixtures.Context(new Parameter("entity", new TypeReference(entity.Name)), entity));

        var lowered = pass.TryLowerVmNode(new AssignEffect(
            DomainExpression.Property("Name"),
            DomainExpression.Literal("")));

        var cs = new CSharpGenerator().Generate(lowered!);
        await Assert.That(cs.Contains("'Name' must be at least 1 characters.", StringComparison.Ordinal)).IsEqualTo(guarded);
        await Assert.That(cs.Contains("'Name' is required.", StringComparison.Ordinal)).IsEqualTo(guarded);
    }

    [Test]
    public async Task UniqueAssign_WithStorageBag_LowersToEnsureUnique() {
        var (domain, analysis) = Evolve("""
            domain Parking
            uses persistence
            Permit: entity {
              Plate: Text unique
              Relabel: action (plate: Text) {
                assign Plate to plate
              }
            }
            """);
        var entity = domain.Types.OfType<Entity>().First(e => e.Name == "Permit");
        await Assert.That(analysis.GetMetadata<Poly.DomainModeling.Analysis.StorageMappingMetadata>(domain))
            .IsNotNull();

        var pass = new EffectLoweringPass(entity, LoweringFixtures.Context(new Parameter("entity", new TypeReference(entity.Name)), entity) with { Analysis = analysis, Domain = domain });
        var lowered = pass.TryLowerVmNode(new AssignEffect(
            DomainExpression.Property("Plate"),
            DomainExpression.Property("plate")));

        await Assert.That(Flatten(lowered!).Any(n =>
            n is Invoke { Delegate: Member { MemberName: "EnsureUnique" } })).IsTrue();
    }

    [Test]
    public async Task Store_EnsureUnique_Collision_IsFailureWithoutMutatingCaller() {
        var exec = ModuleExec.For(Evolve("""
            domain Parking
            uses persistence
            Permit: entity {
              Plate: Text unique
              Relabel: action (plate: Text) { assign Plate to plate }
            }
            """).Domain);
        exec.Create("Permit", new Dictionary<string, object?> { ["Plate"] = "ABC123" });
        var other = exec.Create("Permit", new Dictionary<string, object?> { ["Plate"] = "XYZ999" }).Instance!;
        var result = exec.Invoke(other, "Relabel", new Dictionary<string, object?> { ["plate"] = "ABC123" });
        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Error).Contains("Unique");
        await Assert.That((string)other.Bag["Plate"]!).IsEqualTo("XYZ999");
    }

    [Test]
    public async Task Store_EnsureUnique_SelfValue_IsSuccess() {
        var exec = ModuleExec.For(Evolve("""
            domain Parking
            uses persistence
            Permit: entity {
              Plate: Text unique
              Relabel: action (plate: Text) { assign Plate to plate }
            }
            """).Domain);
        var existing = exec.Create("Permit", new Dictionary<string, object?> { ["Plate"] = "ABC123" }).Instance!;
        var result = exec.Invoke(existing, "Relabel", new Dictionary<string, object?> { ["plate"] = "ABC123" });
        await Assert.That(result.Succeeded).IsTrue();
    }

    [Test]
    public async Task Store_EnsureUnique_NonUniqueProperty_IsSuccess() {
        var exec = ModuleExec.For(Evolve("""
            domain People
            Person: entity {
              Name: Text
              Rename: action (name: Text) { assign Name to name }
            }
            """).Domain);
        exec.Create("Person", new Dictionary<string, object?> { ["Name"] = "Ada" });
        var b = exec.Create("Person", new Dictionary<string, object?> { ["Name"] = "Grace" }).Instance!;
        var result = exec.Invoke(b, "Rename", new Dictionary<string, object?> { ["name"] = "Ada" });
        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That((string)b.Bag["Name"]!).IsEqualTo("Ada");
    }

    [Test]
    public async Task ConditionalUniqueAssign_Runtime_LowersEnsureUniqueInsideIf() {
        var (domain, analysis) = Evolve("""
            domain Parking
            uses persistence
            Permit: entity {
              Plate: Text unique
              Relabel: action (plate: Text) {
                if (plate != "") {
                  assign Plate to plate
                }
              }
            }
            """);
        var entity = domain.Types.OfType<Entity>().First(e => e.Name == "Permit");
        var action = entity.Actions.First(a => a.Name == "Relabel");
        var pass = new EffectLoweringPass(entity, LoweringFixtures.Context(new Parameter("entity", new TypeReference(entity.Name)), entity) with { Analysis = analysis, Domain = domain });
        var lowered = pass.LowerActionBody(action.Effects);
        var cs = new CSharpGenerator().Generate(lowered!);
        await Assert.That(cs).Contains("EnsureUnique");
        await Assert.That(Flatten(lowered!).Any(n => n is IfStatement)).IsTrue();
    }

    [Test]
    public async Task UniqueAssign_WithStore_Collision_IsFailureWithoutMutating() {
        var entity = PermitWithRelabel();
        var domain = ValidDomain.Create("Parking", [entity]);
        var exec = ModuleExec.For(domain);
        var existing = exec.Create((entity).Name, new Dictionary<string, object?> { ["Plate"] = "ABC123" }).Instance!;
        var other = exec.Create((entity).Name, new Dictionary<string, object?> { ["Plate"] = "XYZ999" }).Instance!;
        var result = exec.Invoke(other, "Relabel", new Dictionary<string, object?> { ["plate"] = "ABC123" });
        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Error).Contains("Unique");
        await Assert.That((string)other.Bag["Plate"]!).IsEqualTo("XYZ999");
    }

    [Test]
    public async Task UniqueAssign_WithoutStore_SucceedsWhenNoPeers() {
        var entity = PermitWithRelabel();
        var domain = ValidDomain.Create("Parking", [entity]);
        var exec = ModuleExec.For(domain);
        var instance = exec.Create((entity).Name, new Dictionary<string, object?> { ["Plate"] = "XYZ999" }).Instance!;

        var result = exec.Invoke(instance, "Relabel", new Dictionary<string, object?> { ["plate"] = "ABC123" });
        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That((string)instance.Bag["Plate"]!).IsEqualTo("ABC123");
    }

    private static Entity PermitEntity() {
        var plate = new Property("Plate", new DomainTypeReference("Text"), [new UniqueConstraint()]);
        return new Entity("Permit",
            Properties: [plate],
            Actions: [], Policies: [], Stages: []);
    }

    private static Entity PermitWithRelabel() {
        var plate = new Property("Plate", new DomainTypeReference("Text"), [new UniqueConstraint()]);
        var relabel = new Poly.DomainModeling.Ontology.Action(
            "Relabel",
            InvocationResult.Void,
            [new Property("plate", new DomainTypeReference("Text"), [])],
            [new AssignEffect(DomainExpression.Property("Plate"), DomainExpression.Property("plate"))],
            []);
        return new Entity("Permit",
            Properties: [plate],
            Actions: [relabel], Policies: [], Stages: []);
    }

    private static (Domain Domain, AnalysisResult Analysis) Evolve(string poly) {
        if (!poly.Contains("uses persistence", StringComparison.Ordinal)) {
            var nl = poly.IndexOf('\n');
            if (nl >= 0)
                poly = poly[..(nl + 1)] + "uses persistence\n" + poly[(nl + 1)..];
        }
        var changes = new PolyDslParser(poly).Parse();
        var result = new DomainEvolution(DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(changes);
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                result.Analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
                    .Select(d => d.Message)));
        var analysis = DomainModelAnalyzer.Analyze(result.Root!);
        return (result.Root!, analysis);
    }

    private static IEnumerable<Node> Flatten(Node node) {
        yield return node;
        switch (node) {
            case Block b:
                foreach (var child in b.Nodes)
                    foreach (var n in Flatten(child))
                        yield return n;
                break;
            case IfStatement ifStmt:
                foreach (var n in Flatten(ifStmt.ThenBranch))
                    yield return n;
                if (ifStmt.ElseBranch is not null)
                    foreach (var n in Flatten(ifStmt.ElseBranch))
                        yield return n;
                break;
            case Assignment a:
                foreach (var n in Flatten(a.Value))
                    yield return n;
                foreach (var n in Flatten(a.Destination))
                    yield return n;
                break;
            case Invoke inv:
                foreach (var arg in inv.Arguments)
                    foreach (var n in Flatten(arg))
                        yield return n;
                foreach (var n in Flatten(inv.Delegate))
                    yield return n;
                break;
        }
    }
}