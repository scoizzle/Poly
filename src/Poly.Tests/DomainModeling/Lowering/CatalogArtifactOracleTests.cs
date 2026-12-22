using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.Extensions.Http;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;
using Poly.Extensions.Storage.Sqlite;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// C10 oracle: the interpreter runs the tree the lowering catalog published. A sample is
/// lowered once; the executor then creates instances and invokes actions, and every
/// method it compiled is held against the entity artifact's method of the same name.
/// A parameterless body must be the very node the catalog holds; a parameterised body is
/// the catalog body with its typed parameters bound, so it must print the same and have
/// the same node count. The executor takes its module only from
/// <c>RuntimeAnalysisCache.GetOrLower</c> (its constructor), so one domain with both method
/// shapes covers the mechanism; a sweep over every golden domain re-proved it per domain.
/// </summary>
public class CatalogArtifactOracleTests {
    static readonly LibraryCatalog ProbeCatalog = TestCatalogs.Core
        .With(new SqliteLibrary())
        .With(new HttpLibrary());
    static readonly string[] ProbeSeed = [.. ProductCatalog.AuthoringSeed, "sqlite"];

    [Test]
    public async Task Skipped_StoredValueTypeProperty_StillProducesDmstr006() {
        var domain = GoldenDomains.Skipped.Single(d => d.Name == "restaurant");
        var (succeeded, errors) = Analyze(File.ReadAllText(domain.FullPath));
        await Assert.That(succeeded).IsFalse().Because(domain.SkipReason!);
        await Assert.That(errors.Any(e => e.Code == "DMSTR006")).IsTrue().Because(domain.SkipReason!);
    }

    [Test]
    public async Task Skipped_NestedInvokeTypeMismatch_StillFailsWithATypeError() {
        var domain = GoldenDomains.Skipped.Single(d => d.Name == "nested-invoke-type-mismatch");
        var (succeeded, errors) = Analyze(File.ReadAllText(domain.FullPath));
        await Assert.That(succeeded).IsFalse().Because(domain.SkipReason!);
        await Assert.That(errors.Any(e => e.Code == "DMSEM003")).IsTrue().Because(domain.SkipReason!);
    }

    [Test]
    public async Task EveryProbeOnDisk_IsLowerableOrSkipped() {
        var accounted = GoldenDomains.Lowerable.Select(d => d.Path)
            .Concat(GoldenDomains.Skipped.Select(d => d.Path))
            .ToHashSet(StringComparer.Ordinal);
        var unaccounted = new[] { "docs/probes", "demo/live" }
            .SelectMany(dir => Directory.EnumerateFiles(
                Path.Combine(GoldenDomains.RepoRoot, dir), "*.poly", SearchOption.AllDirectories))
            .Where(path => !path.StartsWith(GoldenDomains.SwarmDirectory, StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(GoldenDomains.RepoRoot, path).Replace('\\', '/'))
            .Where(path => !accounted.Contains(path))
            .Order(StringComparer.Ordinal)
            .ToList();
        await Assert.That(unaccounted).IsEmpty()
            .Because("every probe on disk must be in GoldenDomains.Lowerable or Skipped: "
                + string.Join(", ", unaccounted));
    }

    [Test]
    public async Task ExecutedBodies_AreTheCatalogArtifactBodies() {
        const string poly = """
            domain Oracle
            Item: entity {
              Name: Text
              Qty: Number default(0)
              Bump: action { assign Qty to Qty + 1 }
              Rename(name: Text): action { assign Name to name }
              Add(n: Number): action { assign Qty to Qty + n }
            }
            """;
        var mismatches = new List<string>();
        var compiled = Check("Oracle", poly, mismatches);
        await Assert.That(mismatches).IsEmpty();
        // A floor, so an oracle whose synthesized instance fails to create cannot pass vacuously.
        await Assert.That(compiled).IsGreaterThanOrEqualTo(3);
    }

    [Test]
    public async Task ExecutedBody_AfterSecondInvoke_IsStillTheCatalogBody() {
        const string poly = """
            domain Sub
            Order: entity {
              Code: Text
              Total: Number default(0)
              ledger: Ledger via orders
              Open: stage { Close: action { transition to Closed } }
              Closed: stage { }
            }
            Ledger: entity {
              Name: Text
              orders: many Order
              Seen: Number default(0)
              when orders Closed {
                assign Seen to Seen + 1
              }
              Add: action { create in orders { Code: "a" } }
            }
            """;
        var (domain, catalog) = LowerSample(poly);
        var executor = ModuleExec.For(domain);
        var ledger = executor.Create("Ledger", new Dictionary<string, object?> { ["Name"] = "l" }).Instance!;
        _ = executor.Invoke(ledger, "Add");
        _ = executor.Invoke(ledger, "Add");
        var body = executor.CompiledBodyFor("Ledger", "Add");
        var artifact = MethodsOf(catalog, "Ledger").Single(m => m.Name == "Add" && !m.IsStatic);
        await Assert.That(body).IsNotNull();
        await Assert.That(ReferenceEquals(body, artifact.Body)).IsTrue();
    }

    // ── harness ───────────────────────────────────────────────────────────────

    static int Check(string relativePath, string poly, List<string> mismatches) {
        Domain domain;
        ArtifactCatalog catalog;
        try {
            (domain, catalog) = LowerSample(poly);
        }
        catch (InvalidOperationException ex) {
            mismatches.Add($"{relativePath}: does not lower: {ex.Message}");
            return 0;
        }
        var executor = ModuleExec.For(domain);
        Exercise(executor, domain, mismatches);

        var count = 0;
        foreach (var entity in domain.Types.OfType<Entity>()) {
            foreach (var method in MethodsOf(catalog, entity.Name)) {
                var body = executor.CompiledBodyFor(entity.Name, method.Name);
                if (body is null || method.Body is null)
                    continue;
                count++;
                var where = $"{relativePath}: {entity.Name}.{method.Name}";
                if ((method.Parameters?.Count ?? 0) == 0) {
                    if (!ReferenceEquals(body, method.Body))
                        mismatches.Add($"{where}: executed body is not the catalog body");
                    continue;
                }
                var expected = ModuleMethodBinding.BindTypedParameters(entity.Name, method).Tree;
                var printedExpected = new CSharpGenerator().Generate(expected);
                var printedExecuted = new CSharpGenerator().Generate(body);
                if (!string.Equals(printedExpected, printedExecuted, StringComparison.Ordinal)
                    || NodeCount(expected) != NodeCount(body))
                    mismatches.Add($"{where}: executed body differs from the catalog body with parameters bound");
            }
        }
        return count;
    }

    static (Domain Domain, ArtifactCatalog Catalog) LowerSample(string poly) {
        var session = DomainSession.ForSource(DslFrontEnd.Instance, poly, ProbeSeed, ProbeCatalog);
        var changes = DomainCompilation.WithSeed(new PolyDslParser(poly, session).Parse(), ProbeSeed);
        var outcome = new DomainEvolution(TestCatalogs.Core, new Domain("_", [])).ApplyAndAnalyze(changes, session: session);
        if (!outcome.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                outcome.Analysis.Diagnostics
                    .Where(d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error)
                    .Select(d => d.Message)));
        _ = session.Lower(outcome.Root!, outcome.Analysis.RequireClean());
        return (outcome.Root!, session.ArtifactCatalog);
    }

    // The analysis verdict a skipped probe is held to, without lowering it.
    static (bool Succeeded, List<Poly.AbstractSyntax.Analysis.Diagnostic> Errors) Analyze(string poly) {
        var session = DomainSession.ForSource(DslFrontEnd.Instance, poly, ProbeSeed, ProbeCatalog);
        var changes = DomainCompilation.WithSeed(new PolyDslParser(poly, session).Parse(), ProbeSeed);
        var outcome = new DomainEvolution(TestCatalogs.Core, new Domain("_", [])).ApplyAndAnalyze(changes, session: session);
        var errors = outcome.Analysis.Diagnostics
            .Where(d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error)
            .ToList();
        return (outcome.Succeeded, errors);
    }

    static IEnumerable<MethodDefinitionNode> MethodsOf(ArtifactCatalog catalog, string entityName) =>
        catalog.Artifacts
            .Where(a => a.Descriptor.Id.Type == DomainSession.EntityType
                && a.Payload is IEnumerable<TypeDefinitionNode>)
            .SelectMany(a => (IEnumerable<TypeDefinitionNode>)a.Payload!)
            .Where(t => t.Name == entityName)
            .SelectMany(t => t.Methods ?? []);

    // Creates one instance per entity (repeated passes, so entity-typed values and required
    // to-one links find a target) and invokes every action on it. A failed outcome is expected:
    // the executor compiles the method before it runs it, and the compiled body is what is read.
    // An exception escaping the executor is not a domain outcome and is recorded as a mismatch.
    static void Exercise(ModuleInstanceExecutor executor, Domain domain, List<string> mismatches) {
        var entities = domain.Types.OfType<Entity>().ToList();
        var made = new Dictionary<string, ModuleInstance>(StringComparer.Ordinal);
        for (var pass = 0; pass < Math.Max(2, entities.Count); pass++) {
            foreach (var entity in entities) {
                if (made.ContainsKey(entity.Name))
                    continue;
                // Entry-assigned properties are not Create parameters, so they are not supplied.
                var entryAssigned = EntityStructureAnalyzer.ComputeEntryAssignedPropertyNames(entity);
                var values = entity.Properties.Where(p => !entryAssigned.Contains(p.Name)).ToDictionary(
                    p => p.Name, p => SynthesizeFor(domain, made, p), StringComparer.OrdinalIgnoreCase);
                // L-15a: a required to-one is passed, as an entity-typed property is, so the
                // entity is created once its target exists.
                foreach (var nav in entity.Navigations.Where(n => n.IsRequiredToOne()))
                    values[nav.Name] = made.GetValueOrDefault(nav.Target.TypeName);
                try {
                    if (executor.Create(entity.Name, values) is { Succeeded: true, Instance: { } instance })
                        made[entity.Name] = instance;
                }
                catch (Exception ex) {
                    mismatches.Add($"{entity.Name}: create threw {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        foreach (var entity in entities) {
            if (!made.TryGetValue(entity.Name, out var instance))
                continue;
            foreach (var action in entity.Actions.Concat(entity.Stages.SelectMany(s => s.Actions))) {
                var args = ArgsOf(domain, made, action);
                for (var i = 0; i < 2; i++) {
                    try { _ = executor.Invoke(instance, action.Name, args); }
                    catch (Exception ex) {
                        mismatches.Add($"{entity.Name}.{action.Name}: invoke threw {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }
        }
    }

    static Dictionary<string, object?> ArgsOf(Domain domain, Dictionary<string, ModuleInstance> made, Action action) =>
        action.Parameters.ToDictionary(
            p => p.Name, p => Synthesize(domain, made, p.Type.TypeName), StringComparer.OrdinalIgnoreCase);

    // A property value that satisfies the property's own length and pattern constraints where a
    // simple candidate does, so a constrained root is created and its dependents find their target.
    static object? SynthesizeFor(Domain domain, Dictionary<string, ModuleInstance> made, Property property) {
        var value = Synthesize(domain, made, property.Type.TypeName);
        if (value is not string)
            return value;
        var length = property.Constraints.OfType<LengthConstraint>().FirstOrDefault();
        var pattern = property.Constraints.OfType<PatternConstraint>().FirstOrDefault();
        var min = Math.Max(1, length?.MinLength ?? 1);
        string[] candidates = [new string('x', min), "a@b.c", "ABC-1234", "AB123", "12345", "12345678", "MD-123456",
            "WH-123", "ABCDEFGH123456789"];
        foreach (var candidate in candidates) {
            if (length is not null && (candidate.Length < length.MinLength || candidate.Length > length.MaxLength))
                continue;
            if (pattern is not null && !System.Text.RegularExpressions.Regex.IsMatch(candidate, pattern.Pattern))
                continue;
            return candidate;
        }
        return value;
    }

    static object? Synthesize(Domain domain, Dictionary<string, ModuleInstance> made, string typeName) {
        if (made.TryGetValue(typeName, out var instance))
            return instance.Id;
        if (domain.Types.OfType<EnumType>().FirstOrDefault(e => e.Name == typeName) is { MemberNames: [var first, ..] })
            return first;
        return typeName switch {
            "Text" => "x",
            "Number" => 1,
            "Decimal" => 1m,
            "Boolean" => true,
            "Date" => "2026-01-01",
            "DateTime" => "2026-01-01T00:00:00Z",
            "Time" => "00:00:00",
            "Duration" => "1",
            "Guid" => Guid.NewGuid().ToString(),
            _ => null
        };
    }

    static int NodeCount(Node node) =>
        1 + node.Children.Where(c => c is not null).Sum(c => NodeCount(c!));
}