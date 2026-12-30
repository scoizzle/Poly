using Poly.Compilation;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.Extensions.Storage;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// Slice 2 of #1807: named constrained scalar types lower to readonly record structs with EF
/// HasConversion and shared rule constants; property references stay plain scalars carrying the
/// same shared constants; inherited constraints validate once at action entry and SQL guards
/// implied by entry constraints are satisfied-at-entry rather than refused.
/// </summary>
public sealed class NamedConstrainedTypeLoweringTests {
    private const string Fixture = """
        domain Billing
        uses sqlite
        uses http

        ProjectName: Text length(1, 256)
        public PublicCode: Text length(2, 12)

        Project: entity key(Id) {
          Id: Text unique
          Name: ProjectName
          Copy: Project.Name
          Code: PublicCode
          Note: ProjectName optional
          Rename: action (nameText: Project.Name)
            require Length(nameText) <= 256
          {
            assign Name to nameText
          }
          RenameNamed: action (nameText: ProjectName) {
            assign Name to nameText
          }
          Echo: action (x: PublicCode) {
            assign Name to x
          }
        }

        Ledger: entity key(Id) {
          Id: Text unique
          total: Number
          OwnerName: Project.Name
        }
        """;

    private static readonly string CoreFixture = Fixture
        .Replace("uses sqlite\n", "uses persistence\n")
        .Replace("uses http\n", "");

    private static HostCompilation.CompileResult Compile(string poly = Fixture) =>
        new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(poly, CompileMode.All, DbmsPack.Sqlite);

    private static string File(HostCompilation.CompileResult result, string name) =>
        result.Files!.Single(file => file.FileName == name).Source;

    [Test]
    public async Task NamedType_GeneratesRecordStruct_SharedRules_Conversion_AndConstants() {
        var result = Compile();
        await Assert.That(result.Success).IsTrue();
        var types = File(result, "Poly.Types.cs");
        await Assert.That(types).Contains("internal readonly record struct ProjectName(string Value);");
        await Assert.That(types).Contains("public readonly record struct PublicCode(string Value);");
        await Assert.That(types).Contains("internal static class ProjectNameRules");
        await Assert.That(types).Contains("public const int MinLength = 1;");
        await Assert.That(types).Contains("public const int MaxLength = 256;");
        await Assert.That(types).Contains("internal static class Project_NameRules");

        var project = File(result, "Project.cs");
        await Assert.That(project).Contains("public ProjectName Name { get; private set; }");
        await Assert.That(project).Contains("public string Copy { get; private set; }");
        await Assert.That(project).Contains("new ProjectName(name)");
        await Assert.That(project).Contains("Project_NameRules.MaxLength");
        await Assert.That(project).DoesNotContain("blocked by guard");

        var db = File(result, "BillingDbContext.cs");
        await Assert.That(db).Contains("HasConversion(v => v.Value, v => new ProjectName(v))");
        await Assert.That(db).Contains("HasMaxLength(ProjectNameRules.MaxLength)");
        await Assert.That(db).Contains("HasMaxLength(Project_NameRules.MaxLength)");
        await Assert.That(db).Contains("CK_Projects_copy_length");
        await Assert.That(db).Contains("CK_Ledgers_ownerName_length");

        var dtos = File(result, "BillingDtos.cs");
        await Assert.That(dtos).Contains("[MaxLength(Project_NameRules.MaxLength)]");
        await Assert.That(dtos).Contains("[MinLength(PublicCodeRules.MinLength)]");
    }

    [Test]
    public async Task ActionParameterEnvelope_IncludesDeclaredEffectiveConstraints() {
        var (domain, analysis) = EvolvedDomain.FromDsl(CoreFixture);
        var action = domain.Types.OfType<Entity>().Single(e => e.Name == "Project")
            .Actions.Single(a => a.Name == "Rename");
        var envelope = analysis.GetActionParameterEnvelope(action, "nameText")!;
        var length = envelope.OfType<LengthConstraint>().Single();
        await Assert.That((length.MinLength, length.MaxLength)).IsEqualTo((1, 256));
        await Assert.That(envelope.OfType<RequiredConstraint>().Any()).IsTrue();

        var generator = MinimalApiGeneratorFixture.For(Fixture);
        var dtos = generator.GenerateHostUnits("BillingDbContext").Dtos.Render();
        await Assert.That(dtos).Contains("[MaxLength(Project_NameRules.MaxLength)]");
    }

    [Test]
    public async Task EntryValidation_NamedAndReferenceParameters_ReportConstraintFailureAtParameterPath() {
        var (domain, _, exec) = EvolvedDomain.Executable(CoreFixture);
        var project = domain.Types.OfType<Entity>().Single(e => e.Name == "Project");

        var tooLong = new string('x', 257);
        var rejected = exec.Create(project.Name, new Dictionary<string, object?> {
            ["Id"] = "p1", ["Name"] = tooLong, ["Copy"] = "ok", ["Code"] = "AB",
        });
        await Assert.That(rejected.Succeeded).IsFalse();
        await Assert.That(rejected.Failure!.Kind).IsEqualTo(FailureKind.Length);
        await Assert.That(rejected.Failure.ElementPath).IsEqualTo("Project.Name");
        await Assert.That(rejected.Error).Contains("must be at most 256");

        var instance = exec.Create(project.Name, new Dictionary<string, object?> {
            ["Id"] = "p1", ["Name"] = "Project", ["Copy"] = "ok", ["Code"] = "AB",
        }).Instance!;
        var rename = exec.Invoke(instance, "Rename", new Dictionary<string, object?> { ["nameText"] = tooLong });
        await Assert.That(rename.Succeeded).IsFalse();
        await Assert.That(rename.Failure!.Kind).IsEqualTo(FailureKind.Length);
        await Assert.That(rename.Failure.ElementPath).IsEqualTo("Project.Rename.nameText");
        await Assert.That(rename.Failure.Guard).IsNull();

        var named = exec.Invoke(instance, "RenameNamed", new Dictionary<string, object?> { ["nameText"] = tooLong });
        await Assert.That(named.Succeeded).IsFalse();
        await Assert.That(named.Failure!.Kind).IsEqualTo(FailureKind.Length);
        await Assert.That(named.Failure.ElementPath).IsEqualTo("Project.RenameNamed.nameText");

        var ok = exec.Invoke(instance, "Rename", new Dictionary<string, object?> { ["nameText"] = "Renamed" });
        await Assert.That(ok.Succeeded).IsTrue().Because(ok.Error ?? "");

        var echo = exec.Invoke(instance, "Echo", new Dictionary<string, object?> { ["x"] = "ABCDEFGHIJKLM" });
        await Assert.That(echo.Succeeded).IsFalse();
        await Assert.That(echo.Failure!.Kind).IsEqualTo(FailureKind.Length);
        await Assert.That(echo.Failure.ElementPath).IsEqualTo("Project.Echo.x");
    }

    [Test]
    public async Task AssignFromSameContractParameter_ElidesDuplicateGuard_AndAnalysisHasNoWarnings() {
        var (domain, analysis) = EvolvedDomain.FromDsl("""
            domain Lab
            Code: Text length(1, 20) pattern("[A-Z]+")
            Item: entity {
              Code: Code
              Rename: action (value: Item.Code) {
                assign Code to value
              }
            }
            """);
        var diagnostics = analysis.Diagnostics.Where(d =>
            d.Severity is Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Warning or Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error
            && d.Code is DomainModelDiagnosticCodes.ConstraintUndecided or DomainModelDiagnosticCodes.EffectConstraintViolation).ToList();
        await Assert.That(diagnostics).IsEmpty();
        var cs = new Poly.Extensions.CSharp.CSharpGenerator().Generate(
            DomainProgramProjection.ToSyntax(domain, analysis.RequireClean()));
        var body = cs[cs.IndexOf("internal DomainResult Rename", StringComparison.Ordinal)..];
        body = body[..body.IndexOf("return DomainResult.Success", StringComparison.Ordinal)];
        await Assert.That(body).DoesNotContain("'Code' must be");
        await Assert.That(body).DoesNotContain("does not match");
        await Assert.That(body).Contains("new Code(");

        var exec = ModuleExec.For(domain);
        var item = exec.Create("Item", new Dictionary<string, object?> { ["Code"] = "ABC" }).Instance!;
        var bad = exec.Invoke(item, "Rename", new Dictionary<string, object?> { ["value"] = "abc" });
        await Assert.That(bad.Succeeded).IsFalse();
        await Assert.That(bad.Failure!.Kind).IsEqualTo(FailureKind.Pattern);
        var good = exec.Invoke(item, "Rename", new Dictionary<string, object?> { ["value"] = "XYZ" });
        await Assert.That(good.Succeeded).IsTrue().Because(good.Error ?? "");
    }

    [Test]
    public async Task GuardSqlPass_InlineGuardImpliedByParameter_IsSatisfiedAtEntry_NotRefusedOrHydrated() {
        var (domain, analysis) = EvolvedDomain.FromDsl(CoreFixture);
        var plan = analysis.GetSqlGuardPlan(domain)!;
        var guard = plan.Guards.Single(g => g.ActionName == "Rename" && g.GuardName == "Length(nameText) <= 256");
        await Assert.That(guard.SatisfiedAtEntry).IsTrue();
        await Assert.That(guard.Predicate).IsNull();
        await Assert.That(guard.Refusal).IsNull();
        await Assert.That(plan.HydrationRequirements.Any(h => h.ActionName == "Rename")).IsFalse();
        await Assert.That(plan.FindActionPlan("Project", "Rename")!.HydrationRequirements.Any()).IsFalse();
    }

    [Test]
    public async Task Narrowing_IntersectsAndRuntimeEnforcesLocalBound() {
        var (domain, _, exec) = EvolvedDomain.Executable("""
            domain Billing
            ProjectName: Text length(1, 256)
            Project: entity {
              Name: Text length(1, 256)
              Short: Project.Name length(1, 64)
              NamedShort: ProjectName length(1, 64)
            }
            """);
        var project = domain.Types.OfType<Entity>().Single();
        var shortProp = project.Properties.Single(p => p.Name == "Short");
        await Assert.That(shortProp.Constraints.OfType<LengthConstraint>().Single().MaxLength).IsEqualTo(64);
        var namedShort = project.Properties.Single(p => p.Name == "NamedShort");
        await Assert.That(namedShort.Constraints.OfType<LengthConstraint>().Single().MaxLength).IsEqualTo(64);

        var rejected = exec.Create("Project", new Dictionary<string, object?> {
            ["Name"] = "ok", ["Short"] = new string('x', 65), ["NamedShort"] = "ok",
        });
        await Assert.That(rejected.Succeeded).IsFalse();
        await Assert.That(rejected.Failure!.Kind).IsEqualTo(FailureKind.Length);
        await Assert.That(rejected.Error).Contains("must be at most 64");

        var accepted = exec.Create("Project", new Dictionary<string, object?> {
            ["Name"] = "ok", ["Short"] = new string('x', 64), ["NamedShort"] = "ok",
        });
        await Assert.That(accepted.Succeeded).IsTrue().Because(accepted.Error ?? "");
    }

    [Test]
    public async Task EmptyIntersection_ReportsDmtype003_AndCycleUnknownReportPathDiagnostics() {
        static IReadOnlyList<CompileDiagnostic> CompileErrors(string poly) {
            var result = new PolyCompiler(ProductCatalog.Catalog,
                    new SessionOptions(ProductCatalog.Catalog, ProductCatalog.AuthoringSeed))
                .Compile(poly, "Diag.poly");
            return [.. result.Diagnostics];
        }
        var empty = CompileErrors("""
            domain Billing
            Project: entity {
              Name: Text length(1, 5)
              Narrow: Project.Name length(10, 20)
            }
            """);
        await Assert.That(empty.Any(d => d.Code == DomainModelDiagnosticCodes.UnsatisfiableTypeConstraints)).IsTrue();

        var cycle = CompileErrors("""
            domain Billing
            A: entity { x: B.y }
            B: entity { y: A.x }
            """);
        await Assert.That(cycle.Any(d => d.Code == DomainModelDiagnosticCodes.TypeReferenceCycle)).IsTrue();

        var unknown = CompileErrors("""
            domain Billing
            Owner: entity { Missing: Owner.Nope }
            """);
        await Assert.That(unknown.Any(d => d.Code == DomainModelDiagnosticCodes.InvalidTypeReference)).IsTrue();
    }

    [Test]
    public async Task OptionalNamedProperty_OmittedIsAbsent_ReadsAsNullableBaseScalar() {
        var (domain, _, exec) = EvolvedDomain.Executable("""
            domain Lab
            ProjectName: Text length(1, 20)
            Item: entity {
              Name: ProjectName optional
              Rename: action (value: ProjectName) { assign Name to value }
              Clear: action { assign Name to null }
              Check: policy { Name is null or Length(Name) <= 20 }
            }
            """);
        var item = exec.Create("Item", new Dictionary<string, object?>()).Instance!;
        await Assert.That(item.Bag["Name"]).IsNull();
        await Assert.That(exec.EvaluatePolicy(item, "Check")).IsTrue();

        var set = exec.Invoke(item, "Rename", new Dictionary<string, object?> { ["value"] = "Hello" });
        await Assert.That(set.Succeeded).IsTrue().Because(set.Error ?? "");
        await Assert.That(exec.EvaluatePolicy(item, "Check")).IsTrue();

        var cleared = exec.Invoke(item, "Clear");
        await Assert.That(cleared.Succeeded).IsTrue().Because(cleared.Error ?? "");
        await Assert.That(item.Bag["Name"]).IsNull();
    }
}
