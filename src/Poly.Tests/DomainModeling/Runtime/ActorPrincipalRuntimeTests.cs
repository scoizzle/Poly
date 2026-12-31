using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Runtime;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Runtime;

/// <summary>
/// #1504 slice 2: the optional host Principal on executor entry points and the default
/// principal-to-actor resolution contract (ordinal key equality, fail closed, host override).
/// </summary>
public sealed class ActorPrincipalRuntimeTests {
    private const string Actors = """
        domain ActorResolve
        Employee: actor {
          Email: Text key
          Department: Text claim
          DisplayName: Text optional
        }
        Order: entity {
          Title: Text
        }
        """;

    private static ModuleInstanceExecutor ExecutorFor(string poly, IActorResolver? resolver = null) {
        var lowered = StorageDomain.Lowered(poly);
        return resolver is null ? new ModuleInstanceExecutor(lowered) : new ModuleInstanceExecutor(lowered, resolver);
    }

    [Test]
    public async Task ResolveActor_NoPrincipal_IsNoPrincipal_EvenWhenAnActorHasTheKey() {
        var executor = ExecutorFor(Actors);
        var created = executor.Create("Employee", new Dictionary<string, object?> {
            ["Email"] = "alice@example.com",
            ["Department"] = "ops",
        });
        await Assert.That(created.Succeeded).IsTrue();

        var resolution = executor.ResolveActor("Employee", principal: null);

        await Assert.That(resolution.Status).IsEqualTo(ActorResolutionStatus.NoPrincipal);
        await Assert.That(resolution.Instance).IsNull();
        await Assert.That(resolution.IsResolved).IsFalse();
    }

    [Test]
    public async Task ResolveActor_ComparesPrincipalKeyOrdinally_AndResolvesExactlyOne() {
        var executor = ExecutorFor(Actors);
        var alice = executor.Create("Employee", new Dictionary<string, object?> {
            ["Email"] = "Alice@example.com",
            ["Department"] = "ops",
        }).Instance!;
        executor.Create("Employee", new Dictionary<string, object?> {
            ["Email"] = "bob@example.com",
            ["Department"] = "eng",
        });

        var resolved = executor.ResolveActor("Employee", new Principal("Alice@example.com"));
        var caseMismatch = executor.ResolveActor("Employee", new Principal("alice@example.com"));
        var missing = executor.ResolveActor("Employee", new Principal("carol@example.com"));

        await Assert.That(resolved.Status).IsEqualTo(ActorResolutionStatus.Resolved);
        await Assert.That(ReferenceEquals(resolved.Instance, alice)).IsTrue();
        await Assert.That(caseMismatch.Status).IsEqualTo(ActorResolutionStatus.Missing);
        await Assert.That(missing.Status).IsEqualTo(ActorResolutionStatus.Missing);
    }

    [Test]
    public async Task ResolveActor_DuplicateMatchingKeys_FailClosedAsAmbiguous_NeverFirstMatch() {
        var first = new ModuleInstance("1", "Employee",
            new Dictionary<string, object?> { ["Email"] = "alice@example.com", ["Department"] = "ops" });
        var second = new ModuleInstance("2", "Employee",
            new Dictionary<string, object?> { ["Email"] = "alice@example.com", ["Department"] = "eng" });
        var resolution = OrdinalKeyActorResolver.Instance.Resolve(new ActorResolutionRequest(
            new Principal("alice@example.com"), "Employee", "Email", ["Department"], [first, second]));

        await Assert.That(resolution.Status).IsEqualTo(ActorResolutionStatus.Ambiguous);
        await Assert.That(resolution.Instance).IsNull();
    }


    [Test]
    public async Task ResolveActor_PrincipalOnlyActor_IsNeverResolvedFromARow() {
        const string principalOnly = """
            domain PrincipalOnlyActors
            Auditor: actor {
              Subject: Text key
              Region: Text claim
            }
            """;
        var executor = ExecutorFor(principalOnly);
        var created = executor.Create("Auditor", new Dictionary<string, object?> {
            ["Subject"] = "alice@example.com",
            ["Region"] = "ops",
        });
        if (created.Succeeded) {
            var resolution = executor.ResolveActor("Auditor", new Principal("alice@example.com"));
            await Assert.That(resolution.Status).IsEqualTo(ActorResolutionStatus.Missing);
            await Assert.That(resolution.Instance).IsNull();
        }
        else {
            // A principal-only actor is reference-less and need not be creatable in the simulator.
            await Assert.That(executor.ResolveActor("Auditor", new Principal("alice@example.com")).Status)
                .IsEqualTo(ActorResolutionStatus.Missing);
        }
    }

    [Test]
    public async Task ResolveActor_UnknownOrNonActorEntity_Throws() {
        var executor = ExecutorFor(Actors);

        await Assert.That(() => executor.ResolveActor("Missing", new Principal("a")))
            .Throws<ArgumentException>();
        await Assert.That(() => executor.ResolveActor("Order", new Principal("a")))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task ResolveActor_HostOverride_ReplacesTheDefaultLookup() {
        var executor = ExecutorFor(Actors);
        var actor = executor.Create("Employee", new Dictionary<string, object?> {
            ["Email"] = "alice@example.com",
            ["Department"] = "ops",
        }).Instance!;
        var overrideResolver = new FixedResolver(actor);
        var overridden = new ModuleInstanceExecutor(StorageDomain.Lowered(Actors), overrideResolver);

        var resolution = overridden.ResolveActor("Employee", new Principal("someone-else"));

        await Assert.That(resolution.Status).IsEqualTo(ActorResolutionStatus.Resolved);
        await Assert.That(ReferenceEquals(resolution.Instance, actor)).IsTrue();
        await Assert.That(overrideResolver.Requests.Count).IsEqualTo(1);
        await Assert.That(overrideResolver.Requests[0].PrincipalKeyProperty).IsEqualTo("Email");
    }

    private sealed class FixedResolver(ModuleInstance actor) : IActorResolver {
        public List<ActorResolutionRequest> Requests { get; } = [];

        public ActorResolution Resolve(ActorResolutionRequest request) {
            Requests.Add(request);
            return ActorResolution.Resolved(actor);
        }
    }

    private const string PolicyOrder = """
        domain ActorResolve
        Employee: actor {
          Email: Text key
          Department: Text claim
        }
        Order: entity {
          Title: Text
          Always: policy { true }
          Noop: action { }
        }
        """;

    [Test]
    public async Task EntryPoints_AcceptOptionalPrincipal_WithPolicyAndAction() {
        var executor = ExecutorFor(PolicyOrder);
        var principal = new Principal("alice@example.com", ["reviewer"], new Dictionary<string, string> {
            ["Department"] = "ops",
        });

        var created = executor.Create("Order", new Dictionary<string, object?> { ["Title"] = "A" }, principal);
        var order = created.Instance!;
        var invoked = executor.Invoke(order, "Noop", null, principal);
        var evaluated = executor.EvaluatePolicy(order, "Always", principal);
        var tried = executor.TryEvaluatePolicy(order, "Always", principal);

        await Assert.That(created.Succeeded).IsTrue();
        await Assert.That(invoked.Succeeded).IsTrue();
        await Assert.That(evaluated).IsTrue();
        await Assert.That(tried is PolicyEvaluated).IsTrue();
        var plain = executor.Create("Order", new Dictionary<string, object?> { ["Title"] = "B" });
        await Assert.That(plain.Succeeded).IsTrue();
        await Assert.That(executor.EvaluatePolicy(plain.Instance!, "Always")).IsTrue();
    }
}
