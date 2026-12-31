using Poly.Compilation;
using Poly.DomainModeling.Lowering;
using Poly.Extensions.Dsl;
using Poly.Extensions.Product;
using Poly.Grammar;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1821: generated failures carry a stable model-derived code. The code is derived from the
/// domain, element path and guard/policy/constraint id, never from expression text, so reordering
/// guards or editing their expressions keeps the code stable.
/// </summary>
public sealed class FailureCodesTests {
    private const string GuardDomain = """
        domain Authoring
        Proposal: entity {
          Revision: Number default(0)
          Save: action (expectedRevision: Number)
            require StaleDraft: expectedRevision == Revision
            require NonNegative: expectedRevision >= 0
          {
            assign Revision to expectedRevision
          }
        }
        """;

    private const string ReorderedGuards = """
        domain Authoring
        Proposal: entity {
          Revision: Number default(0)
          Save: action (expectedRevision: Number)
            require NonNegative: expectedRevision >= 0
            require StaleDraft: expectedRevision == Revision
          {
            assign Revision to expectedRevision
          }
        }
        """;

    private const string EditedGuard = """
        domain Authoring
        Proposal: entity {
          Revision: Number default(0)
          Save: action (expectedRevision: Number)
            require StaleDraft: expectedRevision <= Revision
            require NonNegative: expectedRevision >= 0
          {
            assign Revision to expectedRevision
          }
        }
        """;

    private const string UnnamedGuard = """
        domain Authoring
        Proposal: entity {
          Revision: Number default(0)
          Save: action (expectedRevision: Number)
            require expectedRevision == Revision
          {
            assign Revision to expectedRevision
          }
        }
        """;

    private static ModuleFailure InvokeSave(string dsl, long expectedRevision = 5) {
        var (_, _, exec) = EvolvedDomain.Executable(dsl);
        var proposal = exec.Create("Proposal", new Dictionary<string, object?>()).Instance!;
        var outcome = exec.Invoke(proposal, "Save",
            new Dictionary<string, object?> { ["expectedRevision"] = expectedRevision });
        return outcome.Failure!;
    }

    [Test]
    public async Task NamedGuard_ReorderAndExpressionEdit_KeepTheSameCode() {
        var original = InvokeSave(GuardDomain);
        var reordered = InvokeSave(ReorderedGuards);
        var edited = InvokeSave(EditedGuard);

        const string expected = "Authoring.Proposal.Save.StaleDraft";
        await Assert.That(original.Kind).IsEqualTo(FailureKind.Policy);
        await Assert.That(original.Guard).IsEqualTo("StaleDraft");
        await Assert.That(original.Code).IsEqualTo(expected);
        await Assert.That(reordered.Code).IsEqualTo(expected);
        await Assert.That(edited.Code).IsEqualTo(expected);
    }

    [Test]
    public async Task UnnamedInlineGuard_UsesTheKindFallbackCode() {
        var failure = InvokeSave(UnnamedGuard);

        await Assert.That(failure.Kind).IsEqualTo(FailureKind.Policy);
        await Assert.That(failure.Code).IsEqualTo("Authoring.Proposal.Save.Policy");
    }

    [Test]
    public async Task ConstraintFailure_UsesDomainEntityPropertyAndKind() {
        var (_, _, exec) = EvolvedDomain.Executable("""
            domain Lab
            Widget: entity {
              Name: Text
            }
            """);

        var outcome = exec.Create("Widget", new Dictionary<string, object?>());

        await Assert.That(outcome.Succeeded).IsFalse();
        await Assert.That(outcome.Failure!.Code).IsEqualTo("Lab.Widget.Name.Required");
    }

    [Test]
    public async Task NamedPolicyRefusal_UsesDomainEntityActionAndPolicy() {
        var (_, _, exec) = EvolvedDomain.Executable("""
            domain Lab
            Ticket: entity {
              Ok: Boolean default(false)
              IsOk: policy { Ok is true }
              Go: action require IsOk { assign Ok to true }
            }
            """);
        var ticket = exec.Create("Ticket", new Dictionary<string, object?>()).Instance!;

        var outcome = exec.Invoke(ticket, "Go", new Dictionary<string, object?>());

        await Assert.That(outcome.Succeeded).IsFalse();
        await Assert.That(outcome.Failure!.Code).IsEqualTo("Lab.Ticket.Go.IsOk");
    }

    [Test]
    public async Task PolicyArithmetic_IsStableAndUsesThePolicyLocation() {
        const string dsl = """
            domain Accounting
            Box: entity {
              Value: Number default(0)
              Other: Number default(0)
              Sum: policy { Value + Other > 0 }
              Bump: action (value: Number, other: Number) {
                assign Value to value
                assign Other to other
              }
              Check: action require Sum { assign Value to Value }
            }
            """;
        var (_, _, exec) = EvolvedDomain.Executable(dsl);
        var box = exec.Create("Box", new Dictionary<string, object?>()).Instance!;
        await Assert.That(exec.Invoke(box, "Bump",
            new Dictionary<string, object?> { ["value"] = long.MaxValue, ["other"] = 1L }).Succeeded).IsTrue();
        var outcome = exec.Invoke(box, "Check", new Dictionary<string, object?>());

        await Assert.That(outcome.Succeeded).IsFalse();
        await Assert.That(outcome.Failure!.Code).IsEqualTo("Accounting.Box.Sum.Arithmetic");
        await Assert.That(outcome.Failure.Code).DoesNotContain("Sum.Sum");
        await Assert.That(PrintedModule.Source(dsl)).Contains("\"Accounting.Box.Sum.Arithmetic\"");
    }

    [Test]
    public async Task GeneratedHostUniqueMetadata_CarriesTheModelCode() {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile("""
                domain Lab
                uses sqlite
                uses http
                Widget: public entity key(Id) {
                  Id: Text
                  Code: Text unique
                  Rename: public action (code: Text) { assign Code to code }
                }
                """, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Errors ?? []));
        var support = result.Files!.Single(file => file.Source.Contains("UniqueColumns", StringComparison.Ordinal)).Source;
        await Assert.That(support).Contains("\"Lab.Widget.Code.Unique\"");
    }

    [Test]
    public async Task UniqueFailure_HasTheSameCodeForCreateAndAssign() {
        const string dsl = """
            domain Lab
            Widget: entity {
              Code: Text unique
              Rename: action (code: Text) { assign Code to code }
            }
            """;
        var (_, _, exec) = EvolvedDomain.Executable(dsl);
        await Assert.That(exec.Create("Widget", new Dictionary<string, object?> { ["Code"] = "A" }).Succeeded).IsTrue();
        var duplicate = exec.Create("Widget", new Dictionary<string, object?> { ["Code"] = "A" });

        await Assert.That(duplicate.Succeeded).IsFalse();
        await Assert.That(duplicate.Failure!.Code).IsEqualTo("Lab.Widget.Code.Unique");
        var second = exec.Create("Widget", new Dictionary<string, object?> { ["Code"] = "B" }).Instance!;
        var assigned = exec.Invoke(second, "Rename", new Dictionary<string, object?> { ["code"] = "A" });

        await Assert.That(assigned.Succeeded).IsFalse();
        await Assert.That(assigned.Failure!.Code).IsEqualTo("Lab.Widget.Code.Unique");
    }

    [Test]
    public async Task PrintedModule_EmitsTheSameLiteralCode() {
        var source = PrintedModule.Source(GuardDomain);

        await Assert.That(source).Contains("\"Authoring.Proposal.Save.StaleDraft\"");
        await Assert.That(source).Contains("\"Authoring.Proposal.Save.NonNegative\"");
    }

    [Test]
    public async Task NamedGuard_RejectsDuplicatePolicyCollisionAndReservedNames() {
        string[] invalid = [
            """
            domain Authoring
            Proposal: entity {
              Go: action require Stale: true
                require Stale: false
              { }
            }
            """,
            """
            domain Authoring
            Proposal: entity {
              IsOk: policy { true }
              Go: action require IsOk: true { }
            }
            """,
            """
            domain Authoring
            Proposal: entity {
              Go: action require Policy: true { }
            }
            """,
        ];
        foreach (var dsl in invalid) {
            var error = Assert.Throws<GrammarException>(() => new PolyDslParser(dsl).Parse());
            await Assert.That(error).IsNotNull().Because(dsl);
        }
    }

    [Test]
    public async Task NamedGuard_RejectsDuplicateGuardAcrossStages() {
        var error = Assert.Throws<GrammarException>(() => new PolyDslParser("""
            domain Authoring
            Proposal: entity {
              Open: stage {
                Save: action require Stale: true { }
              }
              Closed: stage {
                Save: action require Stale: false { }
              }
            }
            """).Parse());
        await Assert.That(error).IsNotNull();
    }

    [Test]
    public async Task NamedInlineGuard_PrintsAndParsesBack() {
        var (domain, _) = EvolvedDomain.FromDsl(GuardDomain);

        var printed = new DomainDslPrinter().Print(domain);
        var (reparsed, analysis) = EvolvedDomain.FromDsl(printed);

        await Assert.That(printed).Contains("require StaleDraft:");
        await Assert.That(analysis.Diagnostics.Where(d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error)).IsEmpty();
        await Assert.That(new DomainDslPrinter().Print(reparsed)).IsEqualTo(printed);
    }
}
