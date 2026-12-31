using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Storage;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1504 slice 2: the actor-row storage contract per storage class. Principal-only stores no
/// row; profile gets its own table with all columns; principal-snapshot gets a minimal row with
/// the principal key and claim snapshot; both stored rows share their key with the generated
/// identity principal row in the .NET lowering.
/// </summary>
public sealed class ActorStorageContractTests {
    private const string Actors = """
        domain ActorStorageContract
        Auditor: actor {
          Subject: Text key
          Region: Text claim
        }
        ProfileActor: actor {
          Email: Text key
          DisplayName: Text
        }
        SnapshotActor: actor {
          Email: Text key
          Department: Text claim
        }
        Ticket: entity {
          Title: Text
          Reviewer: SnapshotActor optional
        }
        """;

    private static StorageModel Analyze(string poly) {
        var (domain, analysis) = EvolvedDomain.FromDsl(poly);
        if (analysis.HasErrors)
            throw new InvalidOperationException(string.Join("; ", analysis.Diagnostics.Select(d => d.Message)));
        var analyzed = TestCatalogs.Analyze(domain);
        var topology = EffectTopologyPass.Scan(domain);
        var aggregate = OwnershipAggregatePass.BuildAggregate(domain, null, topology);
        return new StorageAnalyzer(domain, analyzed).Analyze(aggregate, topology);
    }

    [Test]
    public async Task ActorRows_FollowStorageMode_AndShareTheIdentityKeyWhenStored() {
        var storage = Analyze(Actors);

        var auditor = storage.ActorStorage.Single(row => row.ActorType == "Auditor");
        await Assert.That(auditor.Mode).IsEqualTo(ActorStorageMode.PrincipalOnly);
        await Assert.That(auditor.TableName).IsNull();
        await Assert.That(auditor.StoredColumns).IsEmpty();
        await Assert.That(auditor.SharedKeyLink).IsFalse();
        await Assert.That(auditor.PrincipalKeyProperty).IsEqualTo("Subject");
        await Assert.That(auditor.ClaimProperties).IsEquivalentTo(new[] { "Region" });

        var profile = storage.ActorStorage.Single(row => row.ActorType == "ProfileActor");
        await Assert.That(profile.Mode).IsEqualTo(ActorStorageMode.Profile);
        await Assert.That(profile.TableName).IsEqualTo("ProfileActors");
        await Assert.That(profile.StoredColumns).IsEquivalentTo(new[] { "Email", "DisplayName" });
        await Assert.That(profile.SharedKeyLink).IsTrue();

        var snapshot = storage.ActorStorage.Single(row => row.ActorType == "SnapshotActor");
        await Assert.That(snapshot.Mode).IsEqualTo(ActorStorageMode.PrincipalSnapshot);
        await Assert.That(snapshot.TableName).IsEqualTo("SnapshotActors");
        await Assert.That(snapshot.StoredColumns).IsEquivalentTo(new[] { "Email", "Department" });
        await Assert.That(snapshot.SharedKeyLink).IsTrue();

        await Assert.That(storage.ActorStorage.Any(row => row.ActorType == "Ticket")).IsFalse();
        await Assert.That(storage.Entities.Any(entity => entity.Name == "Auditor")).IsFalse();
        await Assert.That(storage.Entities.Any(entity => entity.Name == "ProfileActor")).IsTrue();
        await Assert.That(storage.Entities.Any(entity => entity.Name == "SnapshotActor")).IsTrue();
    }

    [Test]
    public async Task ActorRows_MatchSliceOneClassification() {
        var (domain, analysis) = EvolvedDomain.FromDsl(Actors);
        var storage = Analyze(Actors);

        foreach (var entity in domain.Types.OfType<Entity>().Where(e => e.Actor is not null)) {
            var metadataMode = analysis.GetMetadata<EntityStructureMetadata>(entity)!.ActorStorage;
            var row = storage.ActorStorage.Single(candidate => candidate.ActorType == entity.Name);
            await Assert.That(row.Mode).IsEqualTo(metadataMode!.Value);
            await Assert.That(row.PrincipalKeyProperty).IsEqualTo(entity.Actor!.PrincipalKeyProperty);
            await Assert.That(row.ClaimProperties).IsEquivalentTo(entity.Actor.ClaimProperties);
        }
    }

    [Test]
    public async Task ActorStorageContract_CarriesNoTargetSpecificIdentityNames() {
        var storage = Analyze(Actors);
        var rendered = string.Join("\n", storage.ActorStorage.Select(row =>
            $"{row.ActorType}|{row.Mode}|{row.TableName}|{row.PrincipalKeyProperty}|{string.Join(",", row.StoredColumns)}|{row.SharedKeyLink}"));
        await Assert.That(rendered).DoesNotContain("IdentityUser");
        await Assert.That(rendered).DoesNotContain("ApplicationUser");
        await Assert.That(rendered).DoesNotContain("ClaimsPrincipal");
    }
}
