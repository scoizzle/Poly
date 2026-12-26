using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

public class UnlinkedComparisonAgreeTests {
    private const string AdvisorDsl = """
        domain Shop
        Advisor: entity {
          Age: Number
        }
        Customer: entity {
          Age: Number
          Ready: Boolean default(false)
          advisor: Advisor optional
          YoungerThanAdvisor: policy { Age < advisor Age }
          Promote: action require YoungerThanAdvisor {
            assign Ready to true
          }
        }
        """;

    [Test]
    public async Task UnlinkedAdvisorComparisons_AnswerTheAbsentRule_OnSimulateAndPrintedCsharp() {
        var (domain, analysis, exec) = EvolvedDomain.Executable("""
            domain Shop
            Advisor: entity {
              Name: Text
              Age: Number
            }
            Customer: entity {
              Name: Text
              Age: Number
              advisor: Advisor optional
              YoungerThanAdvisor: policy { Age < advisor Age }
              AtMostAdvisor: policy { Age <= advisor Age }
              OlderThanAdvisor: policy { Age > advisor Age }
              AtLeastAdvisor: policy { Age >= advisor Age }
              AdvisorUnderThirty: policy { advisor Age < 30 }
              NamedPat: policy { advisor Name is "Pat" }
              NotPat: policy { advisor Name is not "Pat" }
              SameName: policy { Name is advisor Name }
              ArithmeticYounger: policy { Age + 1 < advisor Age }
              NotYounger: policy { not (Age < advisor Age) }
            }
            """);
        Entity E(string name) => domain.Types.OfType<Entity>().First(e => e.Name == name);
        var customerE = E("Customer");
        var customer = exec.Create((customerE).Name, new Dictionary<string, object?> { ["Name"] = "Pat", ["Age"] = 20L }).Instance!;
        var asm = ExportedCSharp.CompileAndLoad(
            new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean())));
        var printed = ExportedCSharp.CreateEntity(asm, "Customer", ("name", "Pat"), ("age", 20L));

        // #936: a read through the unlinked advisor is absent, and the guide's optional-value rule decides
        // every operator. An ordering and `==` are false, `!=` is true, and `not` of a false comparison is true.
        var expected = new Dictionary<string, bool> {
            ["YoungerThanAdvisor"] = false,
            ["AtMostAdvisor"] = false,
            ["OlderThanAdvisor"] = false,
            ["AtLeastAdvisor"] = false,
            ["AdvisorUnderThirty"] = false,
            ["NamedPat"] = false,
            ["NotPat"] = true,
            ["SameName"] = false,
            ["ArithmeticYounger"] = false,
            ["NotYounger"] = true,
        };
        foreach (var (policyName, answer) in expected) {
            var sim = exec.EvaluatePolicy(customer, (customerE.Policies.First(p => p.Name == policyName)).Name);
            var print = (bool)printed.GetType().GetMethod(policyName, PrintedMembers.Any)!.Invoke(printed, null)!;
            await Assert.That(sim).IsEqualTo(answer).Because($"simulate {policyName}");
            await Assert.That(print).IsEqualTo(answer).Because($"print {policyName}");
        }
    }

    [Test]
    public async Task UnlinkedAdvisorGuard_BlocksAction_OnSimulateAndPrintedCsharp() {
        var (domain, analysis, exec) = EvolvedDomain.Executable(AdvisorDsl);
        Entity E(string name) => domain.Types.OfType<Entity>().First(e => e.Name == name);
        var customer = exec.Create("Customer", new Dictionary<string, object?> { ["Age"] = 20L, ["Ready"] = false }).Instance!;
        var policy = E("Customer").Policies.First(p => p.Name == "YoungerThanAdvisor");
        var simPolicy = exec.EvaluatePolicy(customer, (policy).Name);
        await Assert.That(simPolicy).IsFalse();

        var sim = exec.Invoke(customer, "Promote");
        await Assert.That(sim.Succeeded).IsFalse();
        await Assert.That((bool)customer.Bag["Ready"]!).IsFalse();

        var asm = ExportedCSharp.CompileAndLoad(
            new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean())));
        var printed = ExportedCSharp.CreateEntity(asm, "Customer", ("age", 20L), ("ready", false));
        var printPolicy = (bool)printed.GetType().GetMethod("YoungerThanAdvisor", PrintedMembers.Any)!.Invoke(printed, null)!;
        await Assert.That(printPolicy).IsFalse();
        var result = printed.GetType().GetMethod("Promote", PrintedMembers.Any)!.Invoke(printed, null)!;
        await Assert.That((bool)result.GetType().GetProperty("IsSuccess", PrintedMembers.Any)!.GetValue(result)!).IsFalse();
        await Assert.That((bool)printed.GetType().GetProperty("Ready", PrintedMembers.Any)!.GetValue(printed)!).IsFalse();
    }

    private const string MultiHopDsl = """
        domain Shop
        Mentor: entity {
          Age: Number
        }
        Advisor: entity {
          Age: Number
          mentor: Mentor optional
        }
        Customer: entity {
          Age: Number
          advisor: Advisor optional
          YoungerThanMentor: policy { Age < advisor mentor Age }
          MentorPositive: policy { advisor mentor Age > 0 }
          MentorOlder: policy { advisor mentor Age > Age }
        }
        """;

    [Test]
    public async Task MultiHopValuePath_UnlinkedInnerHop_IsFalse_OnSimulateAndPrintedCsharp() {
        var (domain, analysis, exec) = EvolvedDomain.Executable(MultiHopDsl);
        Entity E(string name) => domain.Types.OfType<Entity>().First(e => e.Name == name);
        var asm = ExportedCSharp.CompileAndLoad(
            new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean())));

        var mentor = exec.Create("Mentor", new Dictionary<string, object?> { ["Age"] = 30L }).Instance!;
        var advisor = exec.Create("Advisor", new Dictionary<string, object?> { ["Age"] = 25L }).Instance!;
        var customer = exec.Create("Customer", new Dictionary<string, object?> { ["Age"] = 20L }).Instance!;
        var printedMentor = ExportedCSharp.CreateEntity(asm, "Mentor", ("age", 30L));
        var printedAdvisor = ExportedCSharp.CreateEntity(asm, "Advisor", ("age", 25L));
        var printedCustomer = ExportedCSharp.CreateEntity(asm, "Customer", ("age", 20L));
        void WireAdvisor() {
            exec.Link("advisor", customer, advisor);
            printedCustomer.GetType().GetProperty("Advisor", PrintedMembers.Any)!.SetValue(printedCustomer, printedAdvisor);
        }
        void WireMentor() {
            exec.Link("mentor", advisor, mentor);
            printedAdvisor.GetType().GetProperty("Mentor", PrintedMembers.Any)!.SetValue(printedAdvisor, printedMentor);
        }

        // No advisor: no path can read through the chain.
        await AssertBothFalse();

        // Advisor linked, mentor unlinked: the outer guard alone is not enough.
        WireAdvisor();
        await AssertBothFalse();

        // Both linked: value hops compare real values. The folded `> Age` form
        // resolves its right side on the path, so it compares a value to itself.
        WireMentor();
        await AssertPolicy("YoungerThanMentor", expected: true);   // 20 < 30
        await AssertPolicy("MentorPositive", expected: true);      // 30 > 0
        await AssertPolicy("MentorOlder", expected: false);        // 30 > 30

        async Task AssertBothFalse() {
            await AssertPolicy("YoungerThanMentor", expected: false);
            await AssertPolicy("MentorPositive", expected: false);
            await AssertPolicy("MentorOlder", expected: false);
        }

        async Task AssertPolicy(string name, bool expected) {
            var policy = E("Customer").Policies.First(p => p.Name == name);
            var sim = exec.EvaluatePolicy(customer, (policy).Name);
            var print = (bool)printedCustomer.GetType().GetMethod(name, PrintedMembers.Any)!.Invoke(printedCustomer, null)!;
            await Assert.That(sim).IsEqualTo(expected).Because($"simulate {name}");
            await Assert.That(print).IsEqualTo(expected).Because($"print {name}");
        }
    }

    [Test]
    public async Task HopReachedTwice_IsGuardedOnce_AndIsFalseWhenInnerHopUnlinked() {
        var (domain, analysis, exec) = EvolvedDomain.Executable("""
            domain Shop
            Mentor: entity {
              Age: Number
            }
            Advisor: entity {
              Age: Number
              mentor: Mentor optional
            }
            Customer: entity {
              Age: Number
              advisor: Advisor optional
              YoungerThanBoth: policy { Age < advisor Age + advisor mentor Age }
            }
            """);
        Entity E(string name) => domain.Types.OfType<Entity>().First(e => e.Name == name);
        var source = new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean()));
        var body = ExportedCSharp.ExtractMethod(source, "internal DomainResult<bool> __ResultOfYoungerThanBoth()");
        await Assert.That(body.Split("__present2 = true;").Length - 1).IsEqualTo(1).Because(body);
        await Assert.That(body).Contains("Poly.Runtime.ActionScope.RequireVersion(this.Advisor);");
        await Assert.That(body).Contains("Poly.Runtime.ActionScope.RequireVersion(this.Advisor.Mentor);");

        var advisor = exec.Create("Advisor", new Dictionary<string, object?> { ["Age"] = 25L }).Instance!;
        var customer = exec.Create("Customer", new Dictionary<string, object?> { ["Age"] = 20L }).Instance!;
        exec.Link("advisor", customer, advisor);

        var asm = ExportedCSharp.CompileAndLoad(source);
        var printedAdvisor = ExportedCSharp.CreateEntity(asm, "Advisor", ("age", 25L));
        var printedCustomer = ExportedCSharp.CreateEntity(asm, "Customer", ("age", 20L));
        printedCustomer.GetType().GetProperty("Advisor", PrintedMembers.Any)!.SetValue(printedCustomer, printedAdvisor);

        var sim = exec.EvaluatePolicy(customer, (E("Customer").Policies.First(p => p.Name == "YoungerThanBoth")).Name);
        var print = (bool)printedCustomer.GetType().GetMethod("YoungerThanBoth", PrintedMembers.Any)!.Invoke(printedCustomer, null)!;
        await Assert.That(sim).IsFalse();
        await Assert.That(print).IsFalse();
    }

    [Test]
    [Arguments("Ready is (not advisor Active)", true)]
    [Arguments("Ready is (advisor Active and Ready)", false)]
    [Arguments("Ready is (advisor Active or Ready)", true)]
    public async Task HopInsideLogicalOperand_AnswersTheAbsentRule_OnSimulateAndPrintedCsharp(
        string condition, bool expected) {
        var (domain, analysis, exec) = EvolvedDomain.Executable($$"""
            domain Shop
            Advisor: entity {
              Active: Boolean default(false)
            }
            Customer: entity {
              Ready: Boolean default(true)
              advisor: Advisor optional
              P: policy { {{condition}} }
            }
            """);
        var customerE = domain.Types.OfType<Entity>().First(e => e.Name == "Customer");
        var customer = exec.Create((customerE).Name, new Dictionary<string, object?>()).Instance!;
        var sim = exec.EvaluatePolicy(customer, (customerE.Policies.First(p => p.Name == "P")).Name);

        var asm = ExportedCSharp.CompileAndLoad(
            new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean())));
        var printed = ExportedCSharp.CreateEntity(asm, "Customer");
        var print = (bool)printed.GetType().GetMethod("P", PrintedMembers.Any)!.Invoke(printed, null)!;

        // A read through the unlinked advisor is absent, and an absent optional Boolean in a condition is
        // not true (#936), so `not` over it is true and an `or` falls through to its other operand.
        await Assert.That(sim).IsEqualTo(expected).Because($"simulate {condition}");
        await Assert.That(print).IsEqualTo(expected).Because($"print {condition}");
    }

    // Advisor Age 25, Mentor Age 30, Customer Age 20. With both linked the value is
    // 60 and 55 respectively, so the comparison is true; any unlinked hop makes it false.
    [Test]
    [Arguments("Age < (advisor where mentor Age * 2)", false, false, false)]
    [Arguments("Age < (advisor where mentor Age * 2)", true, false, false)]
    [Arguments("Age < (advisor where mentor Age * 2)", true, true, true)]
    [Arguments("Age < (advisor where Age + mentor Age)", false, false, false)]
    [Arguments("Age < (advisor where Age + mentor Age)", true, false, false)]
    [Arguments("Age < (advisor where Age + mentor Age)", true, true, true)]
    public async Task HopInsideNavigationTargetArithmetic_AgreesOnSimulateAndPrintedCsharp(
        string condition, bool linkAdvisor, bool linkMentor, bool expected) {
        var (domain, analysis, exec) = EvolvedDomain.Executable($$"""
            domain Shop
            Mentor: entity {
              Age: Number
            }
            Advisor: entity {
              Age: Number
              mentor: Mentor optional
            }
            Customer: entity {
              Age: Number
              advisor: Advisor optional
              P: policy { {{condition}} }
            }
            """);
        Entity E(string name) => domain.Types.OfType<Entity>().First(e => e.Name == name);
        var mentor = exec.Create("Mentor", new Dictionary<string, object?> { ["Age"] = 30L }).Instance!;
        var advisor = exec.Create("Advisor", new Dictionary<string, object?> { ["Age"] = 25L }).Instance!;
        var customer = exec.Create("Customer", new Dictionary<string, object?> { ["Age"] = 20L }).Instance!;
        var asm = ExportedCSharp.CompileAndLoad(
            new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean())));
        var printedMentor = ExportedCSharp.CreateEntity(asm, "Mentor", ("age", 30L));
        var printedAdvisor = ExportedCSharp.CreateEntity(asm, "Advisor", ("age", 25L));
        var printedCustomer = ExportedCSharp.CreateEntity(asm, "Customer", ("age", 20L));
        if (linkAdvisor) {
            exec.Link("advisor", customer, advisor);
            printedCustomer.GetType().GetProperty("Advisor", PrintedMembers.Any)!.SetValue(printedCustomer, printedAdvisor);
        }
        if (linkMentor) {
            exec.Link("mentor", advisor, mentor);
            printedAdvisor.GetType().GetProperty("Mentor", PrintedMembers.Any)!.SetValue(printedAdvisor, printedMentor);
        }

        var sim = exec.EvaluatePolicy(customer, (E("Customer").Policies.First(p => p.Name == "P")).Name);
        var print = (bool)printedCustomer.GetType().GetMethod("P", PrintedMembers.Any)!.Invoke(printedCustomer, null)!;
        await Assert.That(sim).IsEqualTo(expected);
        await Assert.That(print).IsEqualTo(expected);
    }

    [Test]
    public async Task UnlinkedHop_RightOperandInRelatedScope_IsAbsent_OnSimulateAndPrintedCsharp() {
        var (domain, analysis, exec) = EvolvedDomain.Executable("""
            domain Shop
            Advisor: entity {
              Age: Number
              Rank: Number
            }
            Customer: entity {
              Age: Number
              advisor: Advisor optional
              AgeIsRank: policy { advisor Age == Rank }
              AgeNotRank: policy { advisor Age != Rank }
            }
            """);
        var customer = exec.Create("Customer", new Dictionary<string, object?> { ["Age"] = 20L }).Instance!;
        var asm = ExportedCSharp.CompileAndLoad(
            new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean())));
        var printed = ExportedCSharp.CreateEntity(asm, "Customer", ("age", 20L));

        foreach (var (name, expected) in new[] { ("AgeIsRank", true), ("AgeNotRank", false) }) {
            var sim = exec.EvaluatePolicy(customer, name);
            var print = (bool)printed.GetType().GetMethod(name, PrintedMembers.Any)!.Invoke(printed, null)!;
            await Assert.That(sim).IsEqualTo(expected).Because($"simulate {name}");
            await Assert.That(print).IsEqualTo(expected).Because($"print {name}");
        }
    }

    [Test]
    public async Task UnlinkedHop_OptionalRightOperand_DoesNotDereferenceNull_OnSimulateAndPrintedCsharp() {
        var (domain, analysis, exec) = EvolvedDomain.Executable("""
            domain Shop
            Advisor: entity {
              Age: Number
              Score: Number optional
            }
            Customer: entity {
              advisor: Advisor optional
              AgeIsScore: policy { advisor Age == Score }
            }
            """);
        var customer = exec.Create("Customer", new Dictionary<string, object?>()).Instance!;
        var asm = ExportedCSharp.CompileAndLoad(
            new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean())));
        var printed = ExportedCSharp.CreateEntity(asm, "Customer");

        var sim = exec.EvaluatePolicy(customer, "AgeIsScore");
        var print = (bool)printed.GetType().GetMethod("AgeIsScore", PrintedMembers.Any)!.Invoke(printed, null)!;
        await Assert.That(sim).IsTrue();
        await Assert.That(print).IsTrue();
    }
}
