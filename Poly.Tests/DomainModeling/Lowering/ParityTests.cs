using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Libraries.Http;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.Interpretation.CSharp;
using Poly.Packs.Sqlite;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// The differential: one scenario, run on the interpreter and on the printed C#, compared field by
/// field. An <c>AssertAgree</c> row is a contract. A divergence the sides still have is recorded in
/// <see cref="KnownDomainDivergences"/> (the Q-06 ledger), never in a row here.
/// </summary>
public class ParityTests {
    const string CreateFailDsl = """
        domain Lab
        Widget: entity {
          Score: Number range(1, 10) default(5)
          Bump: Number default(100)
          Draft: stage {
            entry { assign Score to Bump }
          }
        }
        """;

    const string ActionFailDsl = """
        domain Shop
        Basket: entity {
          Items: Number range(0, 3) default(3)
          AddItem: action {
            assign Items to Items + 1
          }
        }
        """;

    const string StageDsl = """
        domain Desk
        Ticket: entity {
          Note: Text default("open")
          Open: stage {
            Close: action {
              assign Note to "closed"
              transition to Closed
            }
          }
          Closed: stage { }
        }
        """;

    const string EnumDsl = """
        domain Shop
        PatronStatus: enum { Active, Suspended }
        Patron: entity {
          Status: PatronStatus default(Active)
          Open: stage {
            Suspend: action {
              assign Status to Suspended
              transition to Closed
            }
          }
          Closed: stage { }
          IsActive: policy { Status is "Active" }
        }
        """;

    const string PolicyDsl = """
        domain Library
        uses persistence
        Patron: entity {
          Name: Text
          Email: Text unique
          MaxItems: Number range(0, 20)
          loans: many Loan
          HasOverdueLoans: policy { any loans where Status is "Overdue" }
        }
        Loan: entity {
          Status: Text
        }
        """;

    const string QuantifierDsl = """
        domain Library
        uses persistence
        Patron: entity {
          Name: Text
          Email: Text unique
          MaxItems: Number range(0, 20)
          loans: many Loan
          AllActiveLoans: policy { all loans where Status is "Active" }
          NoneLostLoans: policy { none loans where Status is "Lost" }
          HasOverdueCount: policy { count loans where Status is "Overdue" > 0 }
        }
        Loan: entity {
          Status: Text
        }
        """;

    const string LinkDsl = """
        domain Shop
        Kid: entity {
          Name: Text
        }
        Parent: entity {
          Name: Text
          kids: many Kid
          AddKid: action { create in kids { Name: "x" } }
        }
        """;

    const string SingularLinkDsl = """
        domain Shop
        Child: entity {
          Name: Text
        }
        Parent: entity {
          Name: Text
          kid: Child optional
          AddKid: action { create in kid { Name: "x" } }
        }
        """;

    const string TypeCreateUnlinkedDsl = """
        domain Library
        Patron: entity {
          Name: Text
          fines: many Fine
          AssessByType: action {
            create Fine { Amount: 5 Reason: "TypeCreate" }
          }
        }
        Fine: entity {
          Amount: Number
          Reason: Text
          patron: Patron optional
        }
        """;

    const string CreateInBackRefDsl = """
        domain Library
        Patron: entity {
          Name: Text
          fines: many Fine
          HasPatronOnFine: policy { any fines where patron Name is "Bea" }
          AssessByRel: action {
            create in fines { Amount: 5 Reason: "CreateIn" }
          }
        }
        Fine: entity {
          Amount: Number
          Reason: Text
          patron: Patron
        }
        """;

    const string RangeDsl = """
        domain Lab
        Widget: entity {
          Score: Number range(1, 10) default(5)
        }
        """;

    const string RequiredDsl = """
        domain Lab
        Widget: entity {
          Name: Text
        }
        """;

    const string LengthDsl = """
        domain Lab
        Widget: entity {
          Name: Text length(3, 10)
        }
        """;

    const string PatternDsl = """
        domain Lab
        Widget: entity {
          Code: Text pattern("^[A-Z]{2}$")
        }
        """;

    const string UniqueDsl = """
        domain Lab
        uses persistence
        Widget: entity {
          Code: Text unique
        }
        """;

    const string AssignRequiredDsl = """
        domain Lab
        Person: entity {
          Name: Text
          Rename: action (name: Text) {
            assign Name to name
          }
        }
        """;

    const string AssignLengthDsl = """
        domain Lab
        Person: entity {
          Name: Text length(3, 10)
          Rename: action (name: Text) {
            assign Name to name
          }
        }
        """;

    const string AssignPatternDsl = """
        domain Lab
        Tag: entity {
          Code: Text pattern("^[A-Z]{2}$")
          Relabel: action (code: Text) {
            assign Code to code
          }
        }
        """;

    const string AssignEnumDsl = """
        domain Shop
        PatronStatus: enum { Active, Suspended }
        Patron: entity {
          Status: PatronStatus default(Active)
          SetStatus: action (status: PatronStatus) {
            assign Status to status
          }
        }
        """;

    const string GuardDsl = """
        domain Board
        Task: entity {
          Ready: Boolean default(false)
          CanPromote: policy { Ready is true }
          Promote: action
            require CanPromote
          {
            assign Ready to true
          }
        }
        """;

    [Test]
    public async Task Create_WhenEntryEffectBreaksRange_FailsTheSameWay() {
        var outcomes = await ParityScenario.FromDsl(CreateFailDsl, "ParityCreateFail")
            .AssertAgree(side => side.Create("Widget"));
        await Assert.That(outcomes[0].Success).IsFalse();
        await Assert.That(outcomes[0].FailureKind).IsEqualTo("Range");
    }

    const string SiblingContractDsl = """
        domain Shop
        Order: entity {
          Total: Number default(0)
          Pay: action (request: ChargeRequest) {
            assign Total to Total
          }
        }

        Stripe: contract internal stripe v1 {
          ChargeRequest: value {
            Amount: Number
            Currency: Text
          }
          Charge: outbound operation ChargeRequest
        }

        ChargeOrder: bind Stripe Charge to Pay request
        """;

    [Test]
    public async Task Invoke_WhenSiblingContractEndpoint_ErasesAndSucceeds() {
        var outcomes = await ParityScenario.FromDsl(SiblingContractDsl, "ParitySiblingContract")
            .AssertAgree(side => {
                side.Create("Order");
                side.Invoke("Pay", ("request", new Dictionary<string, object?> {
                    ["Amount"] = 10L,
                    ["Currency"] = "USD"
                }));
            });
        await Assert.That(outcomes[1].Success).IsTrue();
        await Assert.That(outcomes[1].Message).IsNull();
    }

    /// <summary>L-08b (owner ruling 2026-11-13): an empty string is a value, so assigning it to a required Text succeeds on both hosts.</summary>
    [Test]
    public async Task Invoke_WhenAssignEmptyToRequiredText_SucceedsTheSameWay() {
        var outcomes = await ParityScenario.FromDsl(AssignRequiredDsl, "ParityAssignRequired")
            .AssertAgree(side => {
                side.Create("Person", ("Name", "Ada"));
                side.Invoke("Rename", ("name", ""));
            });
        await Assert.That(outcomes[1].Success).IsTrue().Because(outcomes[1].Message ?? "");
        await Assert.That(outcomes[1].State["Name"]).IsEqualTo("");
    }

    [Test]
    public async Task Invoke_WhenAssignBreaksLength_FailsTheSameWay() {
        var outcomes = await ParityScenario.FromDsl(AssignLengthDsl, "ParityAssignLength")
            .AssertAgree(side => {
                side.Create("Person", ("Name", "Ada"));
                side.Invoke("Rename", ("name", "ab"));
            });
        await Assert.That(outcomes[1].Success).IsFalse();
        await Assert.That(outcomes[1].Message).IsEqualTo("'Name' must be at least 3 characters.");
        await Assert.That(outcomes[1].State["Name"]).IsEqualTo("Ada");
    }

    [Test]
    public async Task Invoke_WhenAssignBreaksPattern_FailsTheSameWay() {
        var outcomes = await ParityScenario.FromDsl(AssignPatternDsl, "ParityAssignPattern")
            .AssertAgree(side => {
                side.Create("Tag", ("Code", "AB"));
                side.Invoke("Relabel", ("code", "a1"));
            });
        await Assert.That(outcomes[1].Success).IsFalse();
        await Assert.That(outcomes[1].Message).IsEqualTo("'Code' does not match the required pattern.");
        await Assert.That(outcomes[1].State["Code"]).IsEqualTo("AB");
    }

    [Test]
    public async Task Invoke_WhenAssigningValidEnumMember_Agrees() {
        var outcomes = await ParityScenario.FromDsl(AssignEnumDsl, "ParityAssignEnum")
            .AssertAgree(side => {
                side.Create("Patron");
                side.Invoke("SetStatus", ("status", "Suspended"));
            });
        await Assert.That(outcomes[1].Success).IsTrue();
        await Assert.That(outcomes[1].State["Status"]).IsEqualTo("Suspended");
    }

    [Test]
    public async Task Create_WhenEnumMemberValid_Agrees() {
        var outcomes = await ParityScenario.FromDsl(AssignEnumDsl, "ParityCreateEnum")
            .AssertAgree(side => side.Create("Patron", ("Status", "Suspended")));
        await Assert.That(outcomes[0].Success).IsTrue();
        await Assert.That(outcomes[0].State["Status"]).IsEqualTo("Suspended");
    }

    [Test]
    public async Task Invoke_WhenAssignBreaksRange_FailsTheSameWay() {
        var outcomes = await ParityScenario.FromDsl(ActionFailDsl, "ParityActionFail")
            .AssertAgree(side => {
                side.Create("Basket");
                side.Invoke("AddItem");
            });
        await Assert.That(outcomes[1].Success).IsFalse();
        await Assert.That(outcomes[1].State["Items"]).IsEqualTo("3");
    }

    [Test]
    public async Task Invoke_WhenActionTransitions_AgreesOnStageAndProperties() {
        var outcomes = await ParityScenario.FromDsl(StageDsl, "ParityStage")
            .AssertAgree(side => {
                side.Create("Ticket");
                side.Invoke("Close");
            });
        await Assert.That(outcomes[0].State["Stage"]).IsEqualTo("Open");
        await Assert.That(outcomes[1].State["Stage"]).IsEqualTo("Closed");
        await Assert.That(outcomes[1].State["Note"]).IsEqualTo("closed");
    }

    [Test]
    public async Task Invoke_WhenAssigningEnumMember_AgreesOnStatusStageAndPolicy() {
        var outcomes = await ParityScenario.FromDsl(EnumDsl, "ParityEnum")
            .AssertAgree(side => {
                side.Create("Patron");
                side.EvaluatePolicy("IsActive");
                side.Invoke("Suspend");
                side.EvaluatePolicy("IsActive");
            });
        await Assert.That(outcomes[0].Success).IsTrue();
        await Assert.That(outcomes[0].State["Status"]).IsEqualTo("Active");
        await Assert.That(outcomes[0].State["Stage"]).IsEqualTo("Open");
        await Assert.That(outcomes[1].State["IsActive"]).IsEqualTo("True");
        await Assert.That(outcomes[2].Success).IsTrue();
        await Assert.That(outcomes[2].Message).IsNull();
        await Assert.That(outcomes[2].State["Status"]).IsEqualTo("Suspended");
        await Assert.That(outcomes[2].State["Stage"]).IsEqualTo("Closed");
        await Assert.That(outcomes[3].State["IsActive"]).IsEqualTo("False");
    }

    [Test]
    public async Task Pay_AssignsLifecycleEnum_IsPaidTrueAfterPay() {
        const string dsl = """
            domain Shop
            OrderState: enum { Pending, Paid, Shipped }
            Order: entity {
              State: OrderState default(Pending)
              IsPaid: policy { State is "Paid" }
              Pending: stage {
                Pay: action { transition to Paid }
              }
              Paid: stage { }
              Shipped: stage { }
            }
            """;
        var outcomes = await ParityScenario.FromDsl(dsl, "ParityLifecycleEnum")
            .AssertAgree(side => {
                side.Create("Order");
                side.EvaluatePolicy("IsPaid");
                side.Invoke("Pay");
                side.EvaluatePolicy("IsPaid");
            });
        await Assert.That(outcomes[0].State["State"]).IsEqualTo("Pending");
        await Assert.That(outcomes[1].State["IsPaid"]).IsEqualTo("False");
        await Assert.That(outcomes[2].State["State"]).IsEqualTo("Paid");
        await Assert.That(outcomes[3].State["IsPaid"]).IsEqualTo("True");
    }

    [Test]
    public async Task EvaluatePolicy_HasOverdueLoans_AgreesForLinkedLoans() {
        var outcomes = await ParityScenario.FromDsl(PolicyDsl, "ParityPolicy")
            .AssertAgree(side => {
                var overdue = side.Create("Loan", ("Status", "Overdue"));
                var active = side.Create("Loan", ("Status", "Active"));
                side.Create("Patron", ("Name", "Ada"), ("Email", "ada-overdue@lib.test"), ("MaxItems", 5L),
                    ("loans", new[] { overdue, active }));
                side.EvaluatePolicy("HasOverdueLoans");

                var returned = side.Create("Loan", ("Status", "Returned"));
                side.Create("Patron", ("Name", "Ada"), ("Email", "ada-clear@lib.test"), ("MaxItems", 5L),
                    ("loans", new[] { returned }));
                side.EvaluatePolicy("HasOverdueLoans");
            });
        await Assert.That(outcomes[3].State["HasOverdueLoans"]).IsEqualTo("True");
        await Assert.That(outcomes[6].State["HasOverdueLoans"]).IsEqualTo("False");
    }

    [Test]
    public async Task EvaluatePolicy_All_AgreesForLinkedLoans() {
        var outcomes = await ParityScenario.FromDsl(QuantifierDsl, "ParityAll")
            .AssertAgree(side => {
                var a1 = side.Create("Loan", ("Status", "Active"));
                var a2 = side.Create("Loan", ("Status", "Active"));
                side.Create("Patron", ("Name", "Ada"), ("Email", "ada-all@lib.test"), ("MaxItems", 5L),
                    ("loans", new[] { a1, a2 }));
                side.EvaluatePolicy("AllActiveLoans");

                var active = side.Create("Loan", ("Status", "Active"));
                var overdue = side.Create("Loan", ("Status", "Overdue"));
                side.Create("Patron", ("Name", "Ada"), ("Email", "ada-mixed@lib.test"), ("MaxItems", 5L),
                    ("loans", new[] { active, overdue }));
                side.EvaluatePolicy("AllActiveLoans");

                side.Create("Patron", ("Name", "Ada"), ("Email", "ada-empty@lib.test"), ("MaxItems", 5L));
                side.EvaluatePolicy("AllActiveLoans");
            });
        await Assert.That(outcomes[3].State["AllActiveLoans"]).IsEqualTo("True");
        await Assert.That(outcomes[7].State["AllActiveLoans"]).IsEqualTo("False");
        await Assert.That(outcomes[9].State["AllActiveLoans"]).IsEqualTo("False");
    }

    [Test]
    public async Task EvaluatePolicy_None_AgreesForLinkedLoans() {
        var outcomes = await ParityScenario.FromDsl(QuantifierDsl, "ParityNone")
            .AssertAgree(side => {
                side.Create("Patron", ("Name", "Ada"), ("Email", "ada-empty@lib.test"), ("MaxItems", 5L));
                side.EvaluatePolicy("NoneLostLoans");

                var a1 = side.Create("Loan", ("Status", "Active"));
                var a2 = side.Create("Loan", ("Status", "Active"));
                side.Create("Patron", ("Name", "Ada"), ("Email", "ada-active@lib.test"), ("MaxItems", 5L),
                    ("loans", new[] { a1, a2 }));
                side.EvaluatePolicy("NoneLostLoans");

                var lost = side.Create("Loan", ("Status", "Lost"));
                side.Create("Patron", ("Name", "Ada"), ("Email", "ada-lost@lib.test"), ("MaxItems", 5L),
                    ("loans", new[] { lost }));
                side.EvaluatePolicy("NoneLostLoans");
            });
        await Assert.That(outcomes[1].State["NoneLostLoans"]).IsEqualTo("True");
        await Assert.That(outcomes[5].State["NoneLostLoans"]).IsEqualTo("True");
        await Assert.That(outcomes[8].State["NoneLostLoans"]).IsEqualTo("False");
    }

    [Test]
    public async Task EvaluatePolicy_FilteredCount_AgreesForLinkedLoans() {
        var outcomes = await ParityScenario.FromDsl(QuantifierDsl, "ParityFilteredCount")
            .AssertAgree(side => {
                var overdue = side.Create("Loan", ("Status", "Overdue"));
                var active = side.Create("Loan", ("Status", "Active"));
                side.Create("Patron", ("Name", "Ada"), ("Email", "ada-overdue@lib.test"), ("MaxItems", 5L),
                    ("loans", new[] { overdue, active }));
                side.EvaluatePolicy("HasOverdueCount");

                side.Create("Patron", ("Name", "Ada"), ("Email", "ada-empty@lib.test"), ("MaxItems", 5L));
                side.EvaluatePolicy("HasOverdueCount");
            });
        await Assert.That(outcomes[3].State["HasOverdueCount"]).IsEqualTo("True");
        await Assert.That(outcomes[5].State["HasOverdueCount"]).IsEqualTo("False");
    }

    [Test]
    public async Task Invoke_CreateInAction_AgreesOnLinkedChildren() {
        var outcomes = await ParityScenario.FromDsl(LinkDsl, "ParityLink")
            .AssertAgree(side => {
                side.Create("Parent", ("Name", "Pat"));
                side.Invoke("AddKid");
            });
        await Assert.That(outcomes[0].State["kids"]).IsEqualTo("0");
        await Assert.That(outcomes[1].State["kids"]).IsEqualTo("1");
    }

    [Test]
    public async Task Invoke_CreateIn_SingularRel_SecondLinkFailsIdentically() {
        var outcomes = await ParityScenario.FromDsl(SingularLinkDsl, "ParitySingularLink")
            .AssertAgree(side => {
                side.Create("Parent", ("Name", "Pat"));
                side.Invoke("AddKid");
                side.Invoke("AddKid");
            });
        await Assert.That(outcomes[1].Success).IsTrue();
        await Assert.That(outcomes[1].State["kid"]).IsEqualTo("1");
        await Assert.That(outcomes[2].Success).IsFalse();
        await Assert.That(outcomes[2].Message).IsEqualTo(Relationship.LinkViolationMessage("kid"));
        await Assert.That(outcomes[2].State["kid"]).IsEqualTo("1");
    }

    [Test]
    public async Task Invoke_CreateType_UnambiguousManyRel_AgreesUnlinked() {
        var outcomes = await ParityScenario.FromDsl(TypeCreateUnlinkedDsl, "ParityTypeCreateUnlinked")
            .AssertAgree(side => {
                side.Create("Patron", ("Name", "Ada"));
                side.Invoke("AssessByType");
            });
        await Assert.That(outcomes[0].State["fines"]).IsEqualTo("0");
        await Assert.That(outcomes[1].Success).IsTrue();
        await Assert.That(outcomes[1].State["fines"]).IsEqualTo("0");
    }

    [Test]
    public async Task Invoke_CreateIn_UnambiguousBackRef_AgreesLinkedBothWays() {
        var outcomes = await ParityScenario.FromDsl(CreateInBackRefDsl, "ParityCreateInBackRef")
            .AssertAgree(side => {
                side.Create("Patron", ("Name", "Bea"));
                side.Invoke("AssessByRel");
                side.EvaluatePolicy("HasPatronOnFine");
            });
        await Assert.That(outcomes[0].State["fines"]).IsEqualTo("0");
        await Assert.That(outcomes[1].Success).IsTrue();
        await Assert.That(outcomes[1].State["fines"]).IsEqualTo("1");
        await Assert.That(outcomes[2].State["HasPatronOnFine"]).IsEqualTo("True");
    }

    [Test]
    public async Task Invoke_SelfRelCreateInChildren_LinksChildAndCountsOne() {
        var outcomes = await ParityScenario.FromDsl("""
            domain SelfRel
            Account: entity {
              Name: Text
              parent: Account optional
              children: many Account
              Active: stage {
                AddChild: action { create in children { Name: "x" } }
              }
            }
            """, "ParitySelfRelCreateInChildren")
            .AssertAgree(side => {
                side.Create("Account", ("Name", "root"));
                side.Invoke("AddChild");
                side.UseLinked("children");
            });
        await Assert.That(outcomes[0].State["children"]).IsEqualTo("0");
        await Assert.That(outcomes[1].State["children"]).IsEqualTo("1");
        await Assert.That(outcomes[1].State["parent"]).IsEqualTo("0");
        await Assert.That(outcomes[2].State["parent"]).IsEqualTo("1");
        await Assert.That(outcomes[2].State["children"]).IsEqualTo("0");
    }

    [Test]
    public async Task Invoke_SelfRelCreateInParent_LinksParentAndCountsOne() {
        var outcomes = await ParityScenario.FromDsl("""
            domain SelfRel
            Account: entity {
              Name: Text
              parent: Account optional
              children: many Account via parent
              Active: stage {
                AddParent: action { create in parent { Name: "x" } }
              }
            }
            """, "ParitySelfRelCreateInParent")
            .AssertAgree(side => {
                side.Create("Account", ("Name", "root"));
                side.Invoke("AddParent");
                side.UseLinked("parent");
            });
        await Assert.That(outcomes[0].State["parent"]).IsEqualTo("0");
        await Assert.That(outcomes[1].State["parent"]).IsEqualTo("1");
        await Assert.That(outcomes[1].State["children"]).IsEqualTo("0");
        // The new parent must not point back at the root (a cycle); the declared
        // pair puts the root in its collection instead.
        await Assert.That(outcomes[2].State["parent"]).IsEqualTo("0");
        await Assert.That(outcomes[2].State["children"]).IsEqualTo("1");
    }

    /// <summary>
    /// #482: a quantifier over a self-referential collection reads the instance's own collection, one level, exactly
    /// like a quantifier over any other collection — on the simulator and the printed C# alike. A child that has no
    /// reports of its own answers from an empty collection even though its parent has two, so nothing recurses into
    /// the children's children unless the document writes it.
    /// </summary>
    [Test]
    public async Task Policy_QuantifiersOverASelfRelationship_ReadOneLevelOnBothHosts() {
        var outcomes = await ParityScenario.FromDsl("""
            domain Org
            Employee: entity {
              Name: Text
              Salary: Number
              reports: many Employee
              HasReports: policy { count reports > 0 }
              HasMoreThanTwo: policy { count reports > 2 }
              NoneNamedZ: policy { none reports where Name == "z" }
              AnyNamedA: policy { any reports where Name == "a" }
              Payroll: policy { sum reports Salary > 25 }
            }
            """, "ParitySelfReferentialQuantifiers")
            .AssertAgree(side => {
                var root = side.Create("Employee", ("Name", "root"), ("Salary", 1L));
                var first = side.Create("Employee", ("Name", "a"), ("Salary", 10L));
                var second = side.Create("Employee", ("Name", "b"), ("Salary", 20L));
                side.Use(root);
                side.Link("reports", first, second);
                side.EvaluatePolicy("HasReports");
                side.EvaluatePolicy("HasMoreThanTwo");
                side.EvaluatePolicy("NoneNamedZ");
                side.EvaluatePolicy("AnyNamedA");
                side.EvaluatePolicy("Payroll");
                // The child's own collection is empty: the quantifier does not see the parent's two.
                side.Use(first);
                side.EvaluatePolicy("HasReports");
                side.EvaluatePolicy("Payroll");
            });
        await Assert.That(outcomes[4].State["reports"]).IsEqualTo("2");
        await Assert.That(outcomes[5].State["HasReports"]).IsEqualTo("True");
        await Assert.That(outcomes[6].State["HasMoreThanTwo"]).IsEqualTo("False");
        await Assert.That(outcomes[7].State["NoneNamedZ"]).IsEqualTo("True");
        await Assert.That(outcomes[8].State["AnyNamedA"]).IsEqualTo("True");
        await Assert.That(outcomes[9].State["Payroll"]).IsEqualTo("True");
        await Assert.That(outcomes[11].State["HasReports"]).IsEqualTo("False");
        await Assert.That(outcomes[12].State["Payroll"]).IsEqualTo("False");
    }

    /// <summary>
    /// #584: the same shape with no declaration. `parent` and `children` are two candidate
    /// navigations of one target type, so the pairing is ambiguous and nothing is wired —
    /// the new parent is not silently handed a collection the caller never named.
    /// </summary>
    [Test]
    public async Task Invoke_SelfRelCreateInParent_UndeclaredPairing_WiresNothing() {
        var outcomes = await ParityScenario.FromDsl("""
            domain SelfRel
            Account: entity {
              Name: Text
              parent: Account optional
              children: many Account
              Active: stage {
                AddParent: action { create in parent { Name: "x" } }
              }
            }
            """, "ParitySelfRelCreateInParentUndeclared")
            .AssertAgree(side => {
                side.Create("Account", ("Name", "root"));
                side.Invoke("AddParent");
                side.UseLinked("parent");
            });
        await Assert.That(outcomes[1].State["parent"]).IsEqualTo("1");
        await Assert.That(outcomes[2].State["children"]).IsEqualTo("0");
    }

    [Test]
    public async Task Create_WhenFirstStageEntryTransitions_UpdatesLifecycleEnumOnBothSides() {
        var outcomes = await ParityScenario.FromDsl("""
            domain Shop
            OrderState: enum { Draft, Paid }
            Order: entity {
              State: OrderState default(Draft)
              Draft: stage {
                entry { transition to Paid }
              }
              Paid: stage { }
            }
            """, "ParityEntryTransitionLifecycleEnum")
            .AssertAgree(side => side.Create("Order"));
        await Assert.That(outcomes[0].State["Stage"]).IsEqualTo("Paid");
        await Assert.That(outcomes[0].State["State"]).IsEqualTo("Paid");
    }

    [Test]
    public async Task SingleStageEntity_AgreesOnStage() {
        var outcomes = await ParityScenario.FromDsl("""
            domain Shop
            Patron: entity {
              Name: Text
              Active: stage {
                Ping: action { }
              }
            }
            """, "ParityImplicitStage")
            .AssertAgree(side => {
                side.Create("Patron", ("Name", "Ada"));
                side.Invoke("Ping");
            });
        await Assert.That(outcomes[0].State["Stage"]).IsEqualTo("Active");
        await Assert.That(outcomes[1].State["Stage"]).IsEqualTo("Active");
    }

    [Test]
    public async Task Invoke_SingularCreateIn_AttachesThisToTargetInverseCollection() {
        var outcomes = await ParityScenario.FromDsl("""
            domain Orders
            Order: entity {
              Code: Text
              items: many Item
            }
            Item: entity {
              Name: Text
              order: Order optional
              Active: stage {
                Add: action { create in order { Code: "x" } }
              }
            }
            """, "ParitySingularCreateInAttach")
            .AssertAgree(side => {
                side.Create("Order", ("Code", "o1"));
                side.Create("Item", ("Name", "i1"));
                side.Invoke("Add");
                side.UseLinked("order");
            });
        await Assert.That(outcomes[2].State["order"]).IsEqualTo("1");
        await Assert.That(outcomes[3].State["items"]).IsEqualTo("1");
    }

    [Test]
    public async Task Create_ForSecondEntity_RecordsThatEntitysState() {
        var outcomes = await ParityScenario.FromDsl(ActionFailDsl, "ParitySecondCreate")
            .AssertAgree(side => {
                side.Create("Basket", ("Items", 1L));
                side.Create("Basket", ("Items", 2L));
            });
        await Assert.That(outcomes[0].State["Items"]).IsEqualTo("1");
        await Assert.That(outcomes[1].State["Items"]).IsEqualTo("2");
    }

    [Test]
    public async Task AssertAgree_WhenStepsNameSomethingMissing_ThrowsInsteadOfAgreeing() {
        var scenario = ParityScenario.FromDsl(StageDsl, "ParityHarnessFault");
        Task Agree(Action<ParitySide> steps) => scenario.AssertAgree(steps);
        await Assert.That(() => Agree(side => { side.Create("Ticket"); side.Invoke("NoSuchAction"); })).Throws<ArgumentException>();
        await Assert.That(() => Agree(side => side.Create("NoSuchEntity"))).Throws<ArgumentException>();
        await Assert.That(() => Agree(side => side.Invoke("Close"))).Throws<ArgumentException>();
    }

    const string WhenAnyDsl = """
        domain Watch
        Loan: entity {
          Code: Text
          patron: Patron via loans optional
          Draft: stage {
            Overdue: action { transition to Overdue }
          }
          Overdue: stage { }
        }
        Patron: entity {
          Flag: Text
          loans: many Loan
          when any loans Overdue {
            assign Flag to "FIRED"
          }
        }
        """;

    const string WhenAllDsl = """
        domain Watch
        WorkItem: entity {
          Code: Text
          board: Board via items optional
          Draft: stage {
            Prep: action { transition to Ready }
            Finish: action { transition to Done }
          }
          Ready: stage {
            Finish: action { transition to Done }
          }
          Done: stage { }
        }
        Board: entity {
          Fires: Number default(0)
          items: many WorkItem
          when all items Ready, Done {
            assign Fires to Fires + 1
          }
        }
        """;

    const string TrackingDsl = """
        domain Watch
        Paper: entity {
          Title: Text
          trs: many Tr via Tracks
          A: stage {
            Advance: action { transition to B }
          }
          B: stage { }
        }
        Tr: entity {
          Tracks: Paper
          P: stage {
            when Tracks B {
              transition to Q
            }
          }
          Q: stage { }
        }
        """;

    const string PeerReadDsl = """
        domain Watch
        Paper: entity {
          Title: Text
          trs: many Tr via Tracks
          A: stage {
            Advance: action { transition to B }
          }
          B: stage { }
        }
        Tr: entity {
          Label: Text default("")
          Tracks: Paper
          P: stage {
            when Tracks B as paper {
              assign Label to paper Title
            }
          }
        }
        """;

    [Test]
    public async Task Invoke_WhenAnyLinkedLoanOverdue_SubscriberAssigns() {
        var outcomes = await ParityScenario.FromDsl(WhenAnyDsl, "ParityWhenAny")
            .AssertAgree(side => {
                var loan = side.Create("Loan", ("Code", "L1"));
                var patron = side.Create("Patron", ("Flag", "NONE"), ("loans", new[] { loan }));
                side.Use(loan);
                side.Invoke("Overdue");
                side.Use(patron);
            });
        await Assert.That(outcomes[1].State["Flag"]).IsEqualTo("NONE");
        await Assert.That(outcomes[4].State["Flag"]).IsEqualTo("FIRED");
    }

    [Test]
    public async Task Invoke_WhenAllLinkedItemsReachWatchedStages_FiresOnce() {
        var outcomes = await ParityScenario.FromDsl(WhenAllDsl, "ParityWhenAll")
            .AssertAgree(side => {
                var item1 = side.Create("WorkItem", ("Code", "T1"));
                var item2 = side.Create("WorkItem", ("Code", "T2"));
                var board = side.Create("Board", ("items", new[] { item1, item2 }));
                side.Use(item1);
                side.Invoke("Prep");
                side.Use(board);
                side.Use(item2);
                side.Invoke("Finish");
                side.Use(board);
            });
        await Assert.That(outcomes[5].State["Fires"]).IsEqualTo("0");
        await Assert.That(outcomes[8].State["Fires"]).IsEqualTo("1");
    }

    // A stage-scoped subscription whose handler transitions the subscriber.
    [Test]
    public async Task Invoke_WhenTrackedPeerTransitions_SubscriberTransitionsToo() {
        var outcomes = await ParityScenario.FromDsl(TrackingDsl, "ParityTracking")
            .AssertAgree(side => {
                var paper = side.Create("Paper", ("Title", "p"));
                var tr = side.Create("Tr", ("Tracks", paper));
                side.Use(paper);
                side.Invoke("Advance");
                side.Use(tr);
            });
        await Assert.That(outcomes[1].State["Stage"]).IsEqualTo("P");
        await Assert.That(outcomes[4].State["Stage"]).IsEqualTo("Q");
    }

    [Test]
    public async Task Invoke_WhenTwoSubscribersTrackOnePeer_BothTransition() {
        var outcomes = await ParityScenario.FromDsl(TrackingDsl, "ParityTrackingTwo")
            .AssertAgree(side => {
                var paper = side.Create("Paper", ("Title", "p"));
                var first = side.Create("Tr", ("Tracks", paper));
                var second = side.Create("Tr", ("Tracks", paper));
                side.Use(paper);
                side.Invoke("Advance");
                side.Use(first);
                side.Use(second);
            });
        await Assert.That(outcomes[5].State["Stage"]).IsEqualTo("Q");
        await Assert.That(outcomes[6].State["Stage"]).IsEqualTo("Q");
    }

    [Test]
    public async Task Invoke_WhenPeerHandlerReadsPeerProperty_Agrees() {
        var outcomes = await ParityScenario.FromDsl(PeerReadDsl, "ParityPeerRead")
            .AssertAgree(side => {
                var paper = side.Create("Paper", ("Title", "hello"));
                var tr = side.Create("Tr", ("Tracks", paper));
                side.Use(paper);
                side.Invoke("Advance");
                side.Use(tr);
            });
        await Assert.That(outcomes[1].State["Label"]).IsEqualTo("");
        await Assert.That(outcomes[4].State["Label"]).IsEqualTo("hello");
    }

    const string EqualityDsl = """
        domain Shop
        Order: entity {
          Status: Text
          Level: Number
          Code: Text default("Active")
        }
        """;

    const string EntryAssignedDsl = """
        domain Shop
        Job: entity {
          Tag: Text
          Mark: Text
          Open: stage { entry { assign Mark to "x" } }
        }
        """;

    // Injected so Level's expected value is int 5 against a long property (create-time widening).
    static ParityScenario EqualityScenario(string dsl, string assemblyName, params (string Property, object Expected)[] equalities) {
        var domain = EvolvedDomain.FromDsl(dsl).Domain;
        var entity = domain.Types.OfType<Entity>().Single();
        entity = entity with {
            Properties = [.. entity.Properties.Select(p => p with {
                Constraints = [.. p.Constraints, .. equalities.Where(e => e.Property == p.Name).Select(e => new EqualityConstraint(e.Expected))]
            })]
        };
        return ParityScenario.FromDomain(domain with { Types = [.. domain.Types.Select(t => t is Entity ? entity : t)] }, assemblyName);
    }

    // Status must be "Active"; Level must be 5 (an int, while the property holds a long).
    static ParityScenario OrderScenario(string assemblyName) =>
        EqualityScenario(EqualityDsl, assemblyName, ("Status", "Active"), ("Level", 5));

    [Test]
    public async Task Create_WhenEqualityHolds_Agrees() {
        var outcomes = await OrderScenario("ParityEqualityHolds")
            .AssertAgree(side => side.Create("Order", ("Status", "Active"), ("Level", 5L)));
        await Assert.That(outcomes[0].Success).IsTrue();
    }

    [Test]
    [Arguments("Closed", 5L, "'Status' must equal Active.")]
    [Arguments("active", 5L, "'Status' must equal Active.")]
    [Arguments("Active", 6L, "'Level' must equal 5.")]
    public async Task Create_WhenEqualityViolated_FailsWithTheSameMessage(string status, long level, string message) {
        var outcomes = await OrderScenario("ParityEqualityViolated")
            .AssertAgree(side => side.Create("Order", ("Status", status), ("Level", level)));
        await Assert.That(outcomes[0].Success).IsFalse();
        await Assert.That(outcomes[0].Message).IsEqualTo(message);
    }

    [Test]
    public async Task Create_WhenDefaultViolatesEquality_FailsWithTheSameMessage() {
        // G1: a default that violates == is an analysis Error; Export and Create both refuse it.
        var domain = EvolvedDomain.FromDsl(EqualityDsl).Domain;
        var entity = domain.Types.OfType<Entity>().Single();
        entity = entity with {
            Properties = [.. entity.Properties.Select(p => p.Name == "Code"
                ? p with { Constraints = [.. p.Constraints, new EqualityConstraint("Other")] }
                : p)]
        };
        domain = domain with { Types = [.. domain.Types.Select(t => t is Entity ? entity : t)] };
        var analysis = DomainModelAnalyzer.Analyze(domain);
        await Assert.That(analysis.HasErrors).IsTrue();
        var first = analysis.Diagnostics.First(d => d.Severity == DiagnosticSeverity.Error).Message;
        await Assert.That(first).Contains("Code");

        var exportEx = Assert.Throws<InvalidOperationException>(
            () => DomainProgramProjection.ToSyntax(domain, analysis.RequireClean()));
        await Assert.That(exportEx!.Message).IsEqualTo(first);

        var createEx = Assert.Throws<InvalidOperationException>(() => ModuleExec.For(domain));
        await Assert.That(createEx!.Message).IsEqualTo(first);
    }

    // The DSL cannot author a stage policy. Same fixture as
    // DomainSessionTests.Lower_StagePolicy_IsMethodAndActionGuard.
    static Domain StagePolicyDomain(bool ready) {
        var result = new DomainEvolution(DomainFactory.Create("D")).Evolve()
            .AddEntity("Item")
            .AddStage("Item", "Open")
            .AddPolicyToStage("Item", "Open", "Ready", DomainExpression.Literal(ready))
            .AddActionToStage("Item", "Open", "Go")
            .Apply();
        if (!result.Succeeded)
            throw new InvalidOperationException(result.FailureSummary);
        return result.Root;
    }

    // Action-local policy via AddPolicyToAction, not on entity.Policies.
    static Domain ActionLocalPolicyDomain() {
        var result = new DomainEvolution(DomainFactory.Create("D")).Evolve()
            .AddEntity("Item")
            .AddStage("Item", "Open")
            .AddActionToStage("Item", "Open", "Go")
            .AddPolicyToAction("Item", "Go", "Ok", DomainExpression.Literal(false))
            .Apply();
        if (!result.Succeeded)
            throw new InvalidOperationException(result.FailureSummary);
        return result.Root;
    }

    static string PrintedCSharp(Domain domain) {
        var analysis = DomainModelAnalyzer.Analyze(domain);
        return new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean()));
    }

    [Test]
    public async Task Invoke_WhenStagePolicyIsTrue_Agrees() {
        var outcomes = await ParityScenario.FromDomain(StagePolicyDomain(true), "ParityStagePolicyTrue")
            .AssertAgree(side => {
                side.Create("Item");
                side.Invoke("Go");
            });
        await Assert.That(outcomes[1].Success).IsTrue();
    }

    // Guard blocks are the module Failure string on both sides. The old simulate
    // path dropped that string into FailedGuards; that split left with DEI.
    // A stage requirement is an invariant (#576): a create may not falsify it, and an action that stays
    // in the stage may not either (#577). The fixture therefore falsifies it through the entity the
    // policy reads — now authorable in the DSL, which the builder above predates.
    private const string StagePolicyFalseDsl = """
        domain D
        Room: entity {
          Occupied: Boolean default(false)
          Occupy: action { assign Occupied to true }
        }
        Item: entity {
          room: Room optional
          Ready: policy { room Occupied is false }
          Open: stage require Ready {
            Go: action { }
          }
        }
        """;

    [Test]
    public async Task Invoke_WhenStagePolicyIsFalse_BothSidesFail() {
        var source = PrintedCSharp(EvolvedDomain.FromDsl(StagePolicyFalseDsl).Domain);
        await Assert.That(source).Contains("bool Ready(");
        await Assert.That(source).Contains("blocked by policy 'Ready'");

        var outcomes = await ParityScenario.FromDsl(StagePolicyFalseDsl, "ParityStagePolicyFalse")
            .AssertAgree(side => {
                var room = side.Create("Room");
                var item = side.Create("Item", ("room", room));
                side.Use(room);
                side.Invoke("Occupy");
                side.Use(item);
                side.Invoke("Go");
            });
        await Assert.That(outcomes[5].Success).IsFalse();
        await Assert.That(outcomes[5].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[5].FailureGuard).IsEqualTo("Ready");
    }

    [Test]
    public async Task Invoke_WhenActionLocalPolicyIsFalse_BothSidesFail() {
        var domain = ActionLocalPolicyDomain();
        var item = domain.Types.OfType<Entity>().Single(e => e.Name == "Item");
        await Assert.That(item.Policies).IsEmpty();
        await Assert.That(item.Stages.Single().Policies).IsEmpty();
        await Assert.That(item.Stages.Single().Actions.Single().Policies.Single().Name).IsEqualTo("Ok");

        var source = PrintedCSharp(domain);
        await Assert.That(source).Contains("bool Ok(");
        await Assert.That(source).Contains("blocked by policy 'Ok'");

        var outcomes = await ParityScenario.FromDomain(domain, "ParityActionLocalPolicyFalse")
            .AssertAgree(side => {
                side.Create("Item");
                side.Invoke("Go");
            });
        await Assert.That(outcomes[1].Success).IsFalse();
        await Assert.That(outcomes[1].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[1].FailureGuard).IsEqualTo("Ok");
    }

    // Known gaps: the sides differ today. Each row pins the exact differences so a fix turns it red;
    // then replace it with an AssertAgree row.

    [Test]
    public async Task Create_WhenOutOfRange_FailsWithTheSameMessage() {
        var outcomes = await ParityScenario.FromDsl(RangeDsl, "ParityCreateRange")
            .AssertAgree(side => side.Create("Widget", ("Score", 99L)));
        await Assert.That(outcomes[0].Success).IsFalse();
        await Assert.That(outcomes[0].FailureKind).IsEqualTo("Range");
    }

    [Test]
    public async Task Create_WhenRequiredOmitted_FailsWithTheSameMessage() {
        var outcomes = await ParityScenario.FromDsl(RequiredDsl, "ParityCreateRequired")
            .AssertAgree(side => side.Create("Widget"));
        await Assert.That(outcomes[0].Success).IsFalse();
        await Assert.That(outcomes[0].FailureKind).IsEqualTo("Required");
    }

    [Test]
    public async Task Create_WhenLengthTooShort_FailsWithTheSameMessage() {
        var outcomes = await ParityScenario.FromDsl(LengthDsl, "ParityCreateLength")
            .AssertAgree(side => side.Create("Widget", ("Name", "ab")));
        await Assert.That(outcomes[0].Success).IsFalse();
        await Assert.That(outcomes[0].FailureKind).IsEqualTo("Length");
    }

    [Test]
    public async Task Create_WhenPatternMisses_FailsWithTheSameMessage() {
        var outcomes = await ParityScenario.FromDsl(PatternDsl, "ParityCreatePattern")
            .AssertAgree(side => side.Create("Widget", ("Code", "a1")));
        await Assert.That(outcomes[0].Success).IsFalse();
        await Assert.That(outcomes[0].FailureKind).IsEqualTo("Pattern");
    }

    // Unique is outside CreateFactoryCheckPrefix, so simulate still throws from the store.
    // Printed Create fails with the same message instead of the EnsureUnique Success stub.
    [Test]
    public async Task Create_WhenDuplicateUnique_FailsWithTheSameMessage() {
        var (simulate, printed) = ParityScenario.FromDsl(UniqueDsl, "ParityCreateDuplicateUnique")
            .Run(side => {
                side.Create("Widget", ("Code", "A"));
                side.Create("Widget", ("Code", "A"));
                side.Create("Widget", ("Code", "B"));
            });
        await Assert.That(simulate[0].Success).IsTrue();
        await Assert.That(printed[0].Success).IsTrue();
        await Assert.That(simulate[1].Success).IsFalse();
        await Assert.That(printed[1].Success).IsFalse();
        await Assert.That(printed[1].Message).IsEqualTo(simulate[1].Message);
        await Assert.That(printed[1].Message).Contains("Unique constraint violated");
        await Assert.That(printed[1].Message).Contains("'Code'");
        await Assert.That(simulate[2].Success).IsTrue();
        await Assert.That(printed[2].Success).IsTrue();
    }

    [Test]
    public async Task Create_WhenDefaultOmitted_LandsOnBothSides() {
        var outcomes = await ParityScenario.FromDsl(RangeDsl, "ParityCreateDefault")
            .AssertAgree(side => side.Create("Widget"));
        await Assert.That(outcomes[0].Success).IsTrue();
        await Assert.That(outcomes[0].State["Score"]).IsEqualTo("5");
    }

    // The simulator's guard mapping left with DEI. Both sides now report the module Failure.
    [Test]
    public async Task Invoke_WhenRequireBlocks_BothSidesNameThePolicy() {
        var outcomes = await ParityScenario.FromDsl(GuardDsl, "ParityGapGuard")
            .AssertAgree(side => { side.Create("Task"); side.Invoke("Promote"); });
        await Assert.That(outcomes[1].Success).IsFalse();
        await Assert.That(outcomes[1].Message).Contains("blocked by policy 'CanPromote'");
    }

    [Test]
    public async Task Create_WhenEqualityOnEntryAssignedProperty_Succeeds() {
        var outcomes = await EqualityScenario(EntryAssignedDsl, "ParityEntryAssigned", ("Mark", "x"))
            .AssertAgree(side => side.Create("Job", ("Tag", "t")));
        await Assert.That(outcomes[0].Success).IsTrue();
    }

    [Test]
    public async Task Invoke_FirstStageEntryTransition_SimulateAndPrintedAgree() {
        var dsl = await File.ReadAllTextAsync(Path.Combine(FindRepoRoot(), "docs/probes/dogfood/entry-transition-in-first-stage.poly"));
        var outcomes = await ParityScenario.FromDsl(dsl, "ParityEntryTransition")
            .AssertAgree(side => side.Create("Z", ("Tag", "t")));
        await Assert.That(outcomes[0].Success).IsTrue();
        await Assert.That(outcomes[0].State["Stage"]).IsEqualTo("B");
    }

    [Test]
    public async Task Create_WhenFirstStageEntryMixesAssignAndTransition_Agrees() {
        const string dsl = """
            domain Entry
            Z: entity {
              Tag: Text
              Note: Text
              Log: Text
              A: stage {
                entry {
                  assign Note to "before"
                  transition to B
                  assign Log to "after"
                }
              }
              B: stage { }
            }
            """;
        var outcomes = await ParityScenario.FromDsl(dsl, "ParityEntryTransitionMixed")
            .AssertAgree(side => side.Create("Z", ("Tag", "t"), ("Note", ""), ("Log", "")));
        await Assert.That(outcomes[0].Success).IsTrue();
        await Assert.That(outcomes[0].State["Stage"]).IsEqualTo("B");
        await Assert.That(outcomes[0].State["Note"]).IsEqualTo("before");
        await Assert.That(outcomes[0].State["Log"]).IsEqualTo("after");
    }

    // Paper A→B notifies Tr P→Q; that handler Notify{Q}Subscribers drives W P→R.
    [Test]
    public async Task Invoke_WhenSubscriberCascade_BothReachR() {
        const string cascade = """

            W: entity {
              Tracks: Tr
              P: stage { when Tracks Q { transition to R } }
              R: stage { }
            }
            """;
        var outcomes = await ParityScenario.FromDsl(
                // S-13a: Tr states the explicit inverse of W.Tracks; TrackingDsl itself stays as the other rows use it.
                TrackingDsl.Replace("  Tracks: Paper\n", "  Tracks: Paper\n  ws: many W via Tracks\n") + cascade,
                "ParityCascade")
            .AssertAgree(side => {
                var paper = side.Create("Paper", ("Title", "p"));
                var tr = side.Create("Tr", ("Tracks", paper));
                var w = side.Create("W", ("Tracks", tr));
                side.Use(paper);
                side.Invoke("Advance");
                side.Use(tr);
                side.Use(w);
            });
        await Assert.That(outcomes[5].State["Stage"]).IsEqualTo("Q");
        await Assert.That(outcomes[6].State["Stage"]).IsEqualTo("R");
    }

    // A failing create inside a when-handler returns its failure (L-04a; it threw before). L-03c: the failed result
    // reaches the action wrapper, which rolls the frame back, so the transition that fired the handler is undone on both
    // hosts: the loan is Active again. The scope-only run is X-04's evidence: the simulator's module restores it with no executor
    // transaction, so keepConstraintMutations decides nothing any more.
    [Test]
    public async Task Invoke_WhenSubscriptionCreateFails_Agrees() {
        const string dsl = """
            domain Library
            Patron: entity {
              Name: Text
              loans: many Loan
              fines: many Fine
              when loans Overdue as loan {
                create in fines { Amount: (loan Amount) Reason: "Overdue" }
              }
            }
            Loan: entity {
              Amount: Number range(0, 500) default(1)
              patron: Patron via loans optional
              Active: stage {
                MarkOverdue: action { transition to Overdue }
              }
              Overdue: stage { }
            }
            Fine: entity {
              Amount: Number range(0, 10) default(0)
              Reason: Text
            }
            """;
        var scenario = ParityScenario.FromDsl(dsl, "ParitySubscriptionCreateFail");
        var outcomes = await scenario
            .AssertAgree(side => {
                var loan = side.Create("Loan", ("Amount", 50L));
                var patron = side.Create("Patron", ("Name", "Ada"), ("loans", new[] { loan! }));
                side.Use(loan);
                side.Invoke("MarkOverdue");
                side.Use(loan);
                side.Use(patron);
            });
        await Assert.That(outcomes[3].Success).IsFalse();
        await Assert.That(outcomes[3].Message).IsEqualTo("'Amount' must be <= 10.");
        // L-04a: the handler's failed create is returned, not thrown, so the step fails with a typed Range failure.
        await Assert.That(outcomes[3].ExceptionType).IsNull();
        await Assert.That(outcomes[3].FailureKind).IsEqualTo("Range");
        await Assert.That(outcomes[4].State["Stage"]).IsEqualTo("Active");
        await Assert.That(outcomes[4].State["Amount"]).IsEqualTo("50");
        await Assert.That(outcomes[5].State["fines"]).IsEqualTo("0");

        var scopeOnly = await scenario.AssertAgree(side => {
            var loan = side.Create("Loan", ("Amount", 50L));
            side.Create("Patron", ("Name", "Ada"), ("loans", new[] { loan! }));
            side.Use(loan);
            side.InvokeScopeOnly("MarkOverdue");
            side.Use(loan);
        });
        await Assert.That(scopeOnly[3].ExceptionType).IsNull();
        await Assert.That(scopeOnly[3].FailureKind).IsEqualTo("Range");
        await Assert.That(scopeOnly[4].State["Stage"]).IsEqualTo("Active");
    }

    [Test]
    public async Task Invoke_WhenNestedActionSubscriptionCreateFails_Agrees() {
        const string dsl = """
            domain Library
            Patron: entity {
              Name: Text
              loans: many Loan
              fines: many Fine
              when loans Overdue as loan {
                create in fines { Amount: (loan Amount) Reason: "Overdue" }
              }
            }
            Loan: entity {
              Amount: Number range(0, 500) default(1)
              patron: Patron via loans optional
              Active: stage {
                Go: action { invoke MarkOverdue }
                MarkOverdue: action { transition to Overdue }
              }
              Overdue: stage { }
            }
            Fine: entity {
              Amount: Number range(0, 10) default(0)
              Reason: Text
            }
            """;
        var scenario = ParityScenario.FromDsl(dsl, "ParityNestedSubscriptionCreateFail");
        var outcomes = await scenario
            .AssertAgree(side => {
                var loan = side.Create("Loan", ("Amount", 50L));
                var patron = side.Create("Patron", ("Name", "Ada"), ("loans", new[] { loan! }));
                side.Use(loan);
                side.Invoke("Go");
                side.Use(loan);
                side.Use(patron);
            });
        await Assert.That(outcomes[3].Success).IsFalse();
        await Assert.That(outcomes[3].Message).IsEqualTo("'Amount' must be <= 10.");
        // L-04a: the handler's failed create is returned, not thrown, so the step fails with a typed Range failure.
        await Assert.That(outcomes[3].ExceptionType).IsNull();
        await Assert.That(outcomes[3].FailureKind).IsEqualTo("Range");
        // L-03c: the nested wrapper's finally rolls the shared frame back on the throw, as in the row above.
        await Assert.That(outcomes[4].State["Stage"]).IsEqualTo("Active");
        await Assert.That(outcomes[5].State["fines"]).IsEqualTo("0");

        var scopeOnly = await scenario.AssertAgree(side => {
            var loan = side.Create("Loan", ("Amount", 50L));
            side.Create("Patron", ("Name", "Ada"), ("loans", new[] { loan! }));
            side.Use(loan);
            side.InvokeScopeOnly("Go");
            side.Use(loan);
        });
        await Assert.That(scopeOnly[4].State["Stage"]).IsEqualTo("Active");
    }

    // Each Differences row differs from the baseline in exactly one field, so deleting that field's compare turns it red.
    static ParityOutcome Step(bool success = true, string? message = null, string? exceptionType = null, string? stage = "Open") =>
        new("invoke Close", success, message, exceptionType, new Dictionary<string, string?> { ["Stage"] = stage });

    static async Task AssertDifference(ParityOutcome simulate, ParityOutcome printed, string expected) =>
        await Assert.That(ParityScenario.Differences([simulate], [printed])).IsEquivalentTo([expected]);

    [Test]
    public async Task Differences_WhenIdentical_IsEmpty() =>
        await Assert.That(ParityScenario.Differences([Step()], [Step()])).IsEmpty();

    [Test]
    public async Task Differences_WhenStepCountDiffers_Reports() {
        var differences = ParityScenario.Differences([Step(), Step()], [Step()]);
        await Assert.That(differences).Contains("step count differs (simulate 2, printed 1)");
    }

    [Test]
    public Task Differences_WhenSuccessDiffers_Reports() =>
        AssertDifference(Step(), Step(success: false), "invoke Close: success differs (simulate 'True', printed 'False')");

    [Test]
    public Task Differences_WhenFailureMessageDiffers_Reports() =>
        AssertDifference(Step(message: "a"), Step(message: "b"), "invoke Close: failure message differs (simulate 'a', printed 'b')");

    [Test]
    public Task Differences_WhenExceptionTypeDiffers_Reports() =>
        AssertDifference(Step(exceptionType: "X"), Step(exceptionType: "Y"), "invoke Close: exception type differs (simulate 'X', printed 'Y')");

    [Test]
    public Task Differences_WhenStateValueDiffers_Reports() =>
        AssertDifference(Step(stage: "Open"), Step(stage: "Closed"), "invoke Close: 'Stage' differs (simulate 'Open', printed 'Closed')");

    [Test]
    public async Task Differences_WhenStateMemberIsMissingOnOneSide_Reports() {
        var withoutState = Step() with { State = new Dictionary<string, string?>() };
        await AssertDifference(Step(), withoutState, "invoke Close: 'Stage' differs (simulate 'Open', printed '(absent)')");
    }

    // Probes that are not expected to print compilable C#.
    // nested-invoke-type-mismatch: type error by design.
    // restaurant: stores a domain `value` type as an entity property (DMSTR006).
    static readonly string[] InvalidProbes = ["nested-invoke-type-mismatch.poly", "restaurant.poly"];

    // Probes declare `uses`; parse them with the product authoring seed and the
    // shipped library catalog (the same construction VmAnalyzerReportTests uses),
    // so a probe that reaches for temporal/storage/http loads here too.
    static readonly ExtensionCatalog ProbeCatalog = ExtensionCatalog.Core
        .With(new SqliteLibrary())
        .With(new HttpLibrary());
    static readonly string[] ProbeSeed = [.. ExtensionCatalog.ProductAuthoring, "sqlite"];

    public static IEnumerable<string> PrintableProbes() {
        var root = FindRepoRoot();
        return Directory.EnumerateFiles(Path.Combine(root, "docs/probes"), "*.poly", SearchOption.AllDirectories)
            .Where(path => !InvalidProbes.Contains(Path.GetFileName(path)))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Order(StringComparer.Ordinal);
    }

    [Test]
    public async Task PrintableProbes_FindsTheSamples() =>
        await Assert.That(PrintableProbes().Count()).IsGreaterThanOrEqualTo(10);

    // Every other probe must print C# that compiles; a probe that cannot yet is a B1 gap and is listed in InvalidProbes by name.
    [Test]
    [MethodDataSource(nameof(PrintableProbes))]
    public async Task PrintedCSharpCompiles(string relativePath) =>
        await Assert.That(await Print(relativePath, "Print_" + Path.GetFileNameWithoutExtension(relativePath))).IsNotNull();

    [Test]
    public async Task PrintedCSharp_ForTypeMismatchProbe_IsRejected() =>
        await Assert.That(async () => await Print("docs/probes/dogfood/nested-invoke-type-mismatch.poly", "Print_Mismatch"))
            .Throws<InvalidOperationException>();

    // CompileAndLoad throws with the compiler errors when the printed code does not compile.
    static async Task<System.Reflection.Assembly> Print(string relativePath, string assemblyName) {
        var poly = await File.ReadAllTextAsync(Path.Combine(FindRepoRoot(), relativePath));
        var (domain, analysis) = LoadProbe(poly);
        var cs = new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean()));
        return ExportedCSharp.CompileAndLoad(cs, assemblyName);
    }

    static (Domain Domain, AnalysisResult Analysis) LoadProbe(string poly) {
        var session = DomainSession.ForSource(poly, ProbeSeed, ProbeCatalog);
        var changes = DomainCompilation.WithSeed(new PolyDslParser(poly, session).Parse(), ProbeSeed);
        var outcome = new DomainEvolution(new Domain("_", [])).ApplyAndAnalyze(changes, session: session);
        if (!outcome.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                outcome.Analysis.Diagnostics
                    .Where(d => d.Severity == Poly.Analysis.DiagnosticSeverity.Error)
                    .Select(d => d.Message)));
        return (outcome.Root!, outcome.Analysis);
    }

    static string FindRepoRoot() {
        var dir = AppContext.BaseDirectory;
        while (dir is not null) {
            if (File.Exists(Path.Combine(dir, "Poly.sln"))
                || File.Exists(Path.Combine(dir, "docs/CORE.md")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new InvalidOperationException("Could not find repo root from " + AppContext.BaseDirectory);
    }
}