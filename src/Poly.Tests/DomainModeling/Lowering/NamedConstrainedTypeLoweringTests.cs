using Poly.Compilation;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.Extensions.Storage;
using Poly.Tests.TestHelpers;

using Action = Poly.DomainModeling.Ontology.Action;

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

        ProjectName: public Text length(1, 256)
        PublicCode: public Text length(2, 12)

        Project: public entity key(Id) {
          Id: Text unique
          Name: ProjectName
          Copy: Project.Name
          Code: PublicCode
          Note: ProjectName optional
          Rename: public action (nameText: Project.Name)
            require Length(nameText) <= 256
          {
            assign Name to nameText
          }
          RenameNamed: public action (nameText: ProjectName) {
            assign Name to nameText
          }
          Echo: public action (x: PublicCode) {
            assign Name to x
          }
        }

        Ledger: public entity key(Id) {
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
        await Assert.That(types).Contains("public readonly record struct ProjectName(string Value);");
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

    [Test]
    public async Task OptionalNamedParameter_PresenceIsNotImplied_EntryValidationHasNoRequired_AndRuntimeAgrees() {
        const string poly = """
            domain Lab
            Project: public entity {
              Name: Text length(1, 20)
              Memo: Text optional length(1, 20)
              SetMemo: public action (memo: Project.Name optional)
                require memo != null
              { assign Memo to memo }
              TryClear: public action (memo: Project.Name optional) { assign Memo to memo }
            }
            """;
        var (domain, analysis) = EvolvedDomain.FromDsl(poly);
        var project = domain.Types.OfType<Entity>().Single(e => e.Name == "Project");
        var setMemo = project.Actions.Single(a => a.Name == "SetMemo");
        var envelope = analysis.GetActionParameterEnvelope(setMemo, "memo")!;
        await Assert.That(envelope.OfType<RequiredConstraint>().Any()).IsFalse();
        await Assert.That(envelope.OfType<LengthConstraint>().Any()).IsTrue();
        await Assert.That(analysis.RequireActionEntryPlan(setMemo).SatisfiedEntryGuards.Any()).IsFalse();

        var host = MinimalApiGeneratorFixture.For(
            poly.Replace("domain Lab", "domain Lab\nuses sqlite\nuses http", StringComparison.Ordinal));
        var dtos = host.GenerateHostUnits("LabDbContext").Dtos.Render();
        var setDtoStart = dtos.IndexOf("record SetMemoDto", StringComparison.Ordinal);
        await Assert.That(setDtoStart).IsGreaterThanOrEqualTo(0);
        var setDto = dtos[setDtoStart..];
        var setDtoEnd = setDto.IndexOf('}', setDto.IndexOf('{') + 1);
        setDto = setDto[..(setDtoEnd + 1)];
        await Assert.That(setDto).DoesNotContain("[Required]");
        await Assert.That(setDto).Contains("MaxLength");

        var (_, _, exec) = EvolvedDomain.Executable(poly);
        var created = exec.Create("Project", new Dictionary<string, object?> { ["Name"] = "Alpha" });
        await Assert.That(created.Succeeded).IsTrue().Because(created.Error ?? "");
        var instance = created.Instance!;
        var seeded = exec.Invoke(instance, "SetMemo", new Dictionary<string, object?> { ["memo"] = "Old" });
        await Assert.That(seeded.Succeeded).IsTrue().Because(seeded.Error ?? "");
        var guardedNull = exec.Invoke(instance, "SetMemo", new Dictionary<string, object?> { ["memo"] = null });
        await Assert.That(guardedNull.Succeeded).IsFalse();
        await Assert.That(guardedNull.Failure!.Kind).IsEqualTo(FailureKind.Policy);
        await Assert.That(guardedNull.Failure.ElementPath).IsEqualTo("Project.SetMemo");
        await Assert.That((string)instance.Bag["Memo"]!).IsEqualTo("Old");

        var plainNull = exec.Invoke(instance, "TryClear", new Dictionary<string, object?> { ["memo"] = null });
        await Assert.That(plainNull.Succeeded).IsTrue().Because(plainNull.Error ?? "");
        await Assert.That(instance.Bag["Memo"]).IsNull();
    }

    [Test]
    public async Task OptionalParameterAssignedToRequiredTarget_StillReportsEffectNullability() {
        var result = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.AuthoringSeed))
            .Compile("""
                domain Lab
                Project: entity {
                  Name: Text length(1, 20)
                  Memo: Text optional length(1, 20)
                  SetName: action (memo: Project.Memo optional) {
                    assign Name to memo
                  }
                }
                """, "OptionalFlow.poly");
        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Diagnostics.Any(d => d.Code == DomainModelDiagnosticCodes.ObservedFlowNullability)).IsTrue()
            .Because(string.Join("; ", result.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Test]
    public async Task InvalidUnusedNamedTypeDeclaration_IsDiagnosed() {
        var compiler = new PolyCompiler(ProductCatalog.Catalog,
            new SessionOptions(ProductCatalog.Catalog, ProductCatalog.AuthoringSeed));
        var length = compiler.Compile("""
            domain Lab
            Unused: Text length(5, 1)
            Item: entity { Name: Text }
            """, "BadLength.poly");
        await Assert.That(length.Succeeded).IsFalse();
        await Assert.That(length.Diagnostics.Any(d =>
            d.Code is DomainModelDiagnosticCodes.ConstraintSatisfiability or "DMCS001" or "DMTYPE003")).IsTrue()
            .Because(string.Join("; ", length.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var pattern = compiler.Compile("""
            domain Lab
            Unused: public Text pattern("[")
            Item: entity { Name: Text }
            """, "BadPattern.poly");
        await Assert.That(pattern.Succeeded).IsFalse();
        await Assert.That(pattern.Diagnostics.Any(d => d.IsError)).IsTrue();
    }

    [Test]
    public async Task ParameterConstraintImplication_DoesNotTreatEntityPropertyAccessAsParameter() {
        var (domain, _) = EvolvedDomain.FromDsl("""
            domain Lab
            Code: Text length(1, 20)
            Item: entity {
              value: Text
              code: Code
              Set: action (value: Item.code) { assign value to value }
            }
            """);
        var entity = domain.Types.OfType<Entity>().Single();
        var action = entity.Actions.Single(a => a.Name == "Set");
        var propertyCondition = new FunctionCall("Length", [DomainExpression.Property("value")]);
        var propertyGuard = new Comparison(
            propertyCondition, DomainExpression.Literal(20L), ComparisonKind.LessThanOrEqual);
        await Assert.That(ParameterConstraintImplication.IsImpliedByParameters(
            action, propertyGuard, domain, entity)).IsFalse();
        var parameterGuard = new Comparison(
            new FunctionCall("Length", [DomainExpression.Parameter("value")]),
            DomainExpression.Literal(20L), ComparisonKind.LessThanOrEqual);
        await Assert.That(ParameterConstraintImplication.IsImpliedByParameters(
            action, parameterGuard, domain, entity)).IsTrue();
    }

    [Test]
    public async Task RemoveConstraintFromNormalizedProperty_RemovesLocalConstraintAndRestoresInheritedContract() {
        var (domain, _) = EvolvedDomain.FromDsl("""
            domain Lab
            Project: entity {
              Name: Text length(1, 10)
              Alias: Project.Name length(2, 5)
            }
            """);
        var entity = domain.Types.OfType<Entity>().Single();
        var alias = entity.Properties.Single(p => p.Name == "Alias");
        await Assert.That(alias.DeclaredConstraints).IsNotNull();
        var local = alias.DeclaredConstraints!.OfType<LengthConstraint>().Single();
        var removed = new DomainEvolution(TestCatalogs.Core, domain).ApplyAndAnalyze([
            new RemoveConstraintFromPropertyChange("Project", "Alias", local),
        ]);
        await Assert.That(removed.Succeeded).IsTrue()
            .Because(string.Join("; ", removed.Analysis.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var updated = removed.Root!.Types.OfType<Entity>().Single().Properties.Single(p => p.Name == "Alias");
        await Assert.That(updated.DeclaredConstraints!.OfType<LengthConstraint>().Any()).IsFalse();
        var effective = updated.Constraints.OfType<LengthConstraint>().Single();
        await Assert.That(effective.MaxLength).IsEqualTo(10);
    }

}
