using System.Reflection;

namespace Poly.Tests.DomainModeling.Runtime;

/// <summary>
/// #572: a create (or a link) that puts a child into a collection sets the child's paired
/// singular inverse on both hosts. The org-chart shape from the issue: the parent's
/// <c>Create(reports: [kid])</c> leaves <c>boss.Reports</c> holding the kid, so
/// <c>kid.Manager</c> must be the boss rather than null.
/// </summary>
public class CreateCollectionInverseParityTests {
    const string OrgChart = """
        domain Org

        Employee: entity {
          Email: Text
          manager: Employee optional
          reports: many Employee via manager
        }
        """;

    [Test]
    public async Task DroppedCollection_IsNotPubliclyProjected_AndManagerStaysWriteOnly() {
        var scenario = ParityScenario.FromDsl(OrgChart, "ParityCreateCollectionInverse");

        var (simulate, printed) = scenario.Run(side => {
            var kid = side.Create("Employee", ("Email", "kid@x.com"));
            side.Create("Employee", ("Email", "boss@x.com"));
            side.Use(kid);
        });

        await Assert.That(ParityScenario.Differences(simulate, printed)).IsEmpty();
        foreach (var outcomes in new[] { simulate, printed }) {
            await Assert.That(outcomes[1].Success).IsTrue()
                .Because($"create failed: {outcomes[1].ExceptionType} {outcomes[1].Message}");
            await Assert.That(outcomes[1].State["reports"]).IsEqualTo("0");
            await Assert.That(outcomes[2].State["manager"]).IsEqualTo("0");
        }
        var employee = scenario.PrintedAssembly.GetTypes().Single(type => type.Name == "Employee");
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        await Assert.That(employee.GetProperty("Reports", any)).IsNull();
        var manager = employee.GetProperty("Manager", any);
        await Assert.That(manager).IsNotNull();
        await Assert.That(manager!.GetMethod!.IsAssembly).IsTrue();
    }

    [Test]
    public async Task PublicCreate_StartsTheCollectionEmpty_AndDoesNotRepointAChild() {
        // #526: the public Create factory no longer accepts a child collection, so an existing child
        // keeps its prior manager and the new employee starts with no reports on both hosts.
        var scenario = ParityScenario.FromDsl(OrgChart, "ParityCreateCollectionSecondOwner");

        var (simulate, printed) = scenario.Run(side => {
            var kid = side.Create("Employee", ("Email", "kid@x.com"));
            side.Create("Employee", ("Email", "first@x.com"));
            side.Create("Employee", ("Email", "second@x.com"));
            side.Use(kid);
        });

        await Assert.That(ParityScenario.Differences(simulate, printed)).IsEmpty();
        foreach (var outcomes in new[] { simulate, printed }) {
            await Assert.That(outcomes[1].Success).IsTrue()
                .Because($"create failed: {outcomes[1].ExceptionType} {outcomes[1].Message}");
            await Assert.That(outcomes[2].Success).IsTrue();
            await Assert.That(outcomes[2].State["reports"]).IsEqualTo("0");
            await Assert.That(outcomes[3].State["manager"]).IsEqualTo("0");
        }
    }
}