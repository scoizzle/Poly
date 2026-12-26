using System.Collections;

using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1543: the generated DbContext restores stage subscriptions when EF materializes the aggregate, without an HTTP
/// host. Subscribers and watched targets are re-registered from <c>ChangeTracker.Tracked</c> after relationship fixup;
/// registration is idempotent and works for forward, reverse and one-way relationships.
/// </summary>
public class DbContextSubscriptionRestoreTests {
    private const string AuthoringFixture = """
        domain Authoring
        uses sqlite

        Document: entity {
          revision: Number default(1)
          lastNote: Text optional
          proposals: many Proposal
          Propose: action (note: Text) -> Proposal {
            create in proposals { Note: note }
          }
          when proposals Accepted as p {
            assign revision to revision + 1
            assign lastNote to p Note
          }
        }

        Proposal: entity {
          Note: Text optional
          document: Document
          Open: stage {
            Accept: action { transition to Accepted }
          }
          Accepted: stage { }
        }
        """;

    private const string OneWayFixture = """
        domain Watch
        uses sqlite

        Owner: entity {
          Code: Text
          Closed: Number default(0)
          tickets: many Ticket
          Open: action (code: Text) -> Ticket { create in tickets { Code: code } }
          when tickets Done { assign Closed to Closed + 1 }
        }

        Ticket: entity {
          Code: Text
          Live: stage {
            Close: action { transition to Done }
          }
          Done: stage { }
        }
        """;

    private const string SelfWatchedFixture = """
        domain Tree
        uses sqlite

        Job: entity {
          Fired: Number default(0)
          jobs: many Job
          Open: stage {
            Finish: action { transition to Done }
            when all jobs Done { assign Fired to Fired + 1 }
          }
          Done: stage { }
        }
        """;

    private const string InverseCollectionFixture = """
        domain Watching
        uses sqlite

        Document: entity {
          Revision: Number default(1)
          proposals: many Proposal
          Add: action (note: Text) -> Proposal { create in proposals { Note: note } }
          Open: stage {
            Close: action { transition to Closed }
          }
          Closed: stage { }
        }

        Proposal: entity {
          Note: Text optional
          document: Document via proposals
          when document Closed { assign Note to "closed" }
        }
        """;

    private static long LongProperty(object entity, string name) =>
        Convert.ToInt64(GeneratedEntity.Property(entity, name), System.Globalization.CultureInfo.InvariantCulture);

    private static string? TextProperty(object entity, string name) =>
        GeneratedEntity.Property(entity, name) as string;

    private static object SingleChild(object parent, string navigation) =>
        ((IEnumerable)GeneratedEntity.Property(parent, navigation)!).Cast<object>().Single();

    private static EfModel SeedAuthoring(int proposals, string name) {
        var model = EfModel.Create(AuthoringFixture, name).EnsureSchema();
        var document = GeneratedEntity.Create(model, "Document");
        for (var i = 0; i < proposals; i++) {
            var note = "note-" + (i + 1);
            GeneratedEntity.Invoke(model, document, "Propose", ("note", note));
        }
        model.Db.Add(document);
        model.Db.SaveChanges();
        model.Db.ChangeTracker.Clear();
        return model;
    }

    [Test]
    public async Task TrackedEntity_LoadedInsideSuppressedScope_DoesNotBumpVersion() {
        using var model = SeedAuthoring(proposals: 1, "AuthoringTrackingNoBump");
        using var context = model.NewContext();
        var token = PrintedSupport.ActionScopeCall(model.Assembly, "Begin")!;
        var document = GeneratedEntity.LoadWithInclude(model, context, "Document", "Proposals");
        PrintedSupport.ActionScopeCall(model.Assembly, "Commit", token);
        await context.SaveChangesAsync();

        using var command = model.Connection.CreateCommand();
        command.CommandText = "SELECT Version FROM Documents WHERE Id = 1";
        await Assert.That(Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture))
            .IsEqualTo(0L);
        command.CommandText = "SELECT Version FROM Proposals WHERE Id = 1";
        await Assert.That(Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture))
            .IsEqualTo(0L);
    }

    [Test]
    public async Task GeneratedCode_CompilesWithWarningsAsErrors() {
        var authoring = EfModel.WarningsAsErrors(AuthoringFixture, "Authoring");
        var oneWay = EfModel.WarningsAsErrors(OneWayFixture, "Watch");
        var selfWatched = EfModel.WarningsAsErrors(SelfWatchedFixture, "Tree");
        await Assert.That(authoring.Count).IsEqualTo(0);
        await Assert.That(oneWay.Count).IsEqualTo(0);
        await Assert.That(selfWatched.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ForwardLoad_DocumentIncludeProposals_AcceptRunsReactionAndPersists() {
        using var model = SeedAuthoring(proposals: 1, "AuthoringForward");
        using var context = model.NewContext();
        var document = GeneratedEntity.LoadWithInclude(model, context, "Document", "Proposals");
        var proposal = SingleChild(document, "Proposals");

        GeneratedEntity.Invoke(model, proposal, "Accept");

        await Assert.That(LongProperty(document, "revision")).IsEqualTo(2L);
        await Assert.That(TextProperty(document, "lastNote")).IsEqualTo("note-1");
        await context.SaveChangesAsync();

        using var reload = model.NewContext();
        var persisted = GeneratedEntity.LoadWithInclude(model, reload, "Document", "Proposals");
        var persistedProposal = SingleChild(persisted, "Proposals");
        await Assert.That(LongProperty(persisted, "revision")).IsEqualTo(2L);
        await Assert.That(TextProperty(persisted, "lastNote")).IsEqualTo("note-1");
        await Assert.That(GeneratedEntity.Property(persistedProposal, "CurrentStage")!.ToString()).IsEqualTo("Accepted");
    }

    [Test]
    public async Task ReverseLoad_ProposalIncludeDocument_AcceptRunsReactionAndPersists() {
        using var model = SeedAuthoring(proposals: 1, "AuthoringReverse");
        using var context = model.NewContext();
        var proposal = GeneratedEntity.LoadWithInclude(model, context, "Proposal", "Document");
        var document = GeneratedEntity.Property(proposal, "Document")!;

        GeneratedEntity.Invoke(model, proposal, "Accept");

        await Assert.That(LongProperty(document, "revision")).IsEqualTo(2L);
        await Assert.That(TextProperty(document, "lastNote")).IsEqualTo("note-1");
        await context.SaveChangesAsync();

        using var reload = model.NewContext();
        var persisted = GeneratedEntity.LoadWithInclude(model, reload, "Proposal", "Document");
        var persistedDocument = GeneratedEntity.Property(persisted, "Document")!;
        await Assert.That(LongProperty(persistedDocument, "revision")).IsEqualTo(2L);
        await Assert.That(GeneratedEntity.Property(persisted, "CurrentStage")!.ToString()).IsEqualTo("Accepted");
    }

    [Test]
    public async Task ReloadAndRegisterTwice_HandlerFiresOncePerTransition() {
        using var model = SeedAuthoring(proposals: 2, "AuthoringTwice");
        using (var context = model.NewContext()) {
            var document = GeneratedEntity.LoadWithInclude(model, context, "Document", "Proposals");
            GeneratedEntity.InitializeSubscriptions(document);
            GeneratedEntity.InitializeSubscriptions(document);
            var proposals = ((IEnumerable)GeneratedEntity.Property(document, "Proposals")!).Cast<object>().ToList();
            GeneratedEntity.Invoke(model, proposals[0], "Accept");
            await Assert.That(LongProperty(document, "revision")).IsEqualTo(2L);
            await context.SaveChangesAsync();
        }

        using (var context = model.NewContext()) {
            var document = GeneratedEntity.LoadWithInclude(model, context, "Document", "Proposals");
            GeneratedEntity.InitializeSubscriptions(document);
            GeneratedEntity.InitializeSubscriptions(document);
            var proposals = ((IEnumerable)GeneratedEntity.Property(document, "Proposals")!).Cast<object>().ToList();
            var open = proposals.Single(p => GeneratedEntity.Property(p, "CurrentStage")!.ToString() == "Open");
            GeneratedEntity.Invoke(model, open, "Accept");
            await Assert.That(LongProperty(document, "revision")).IsEqualTo(3L);
            await context.SaveChangesAsync();
        }

        using var reload = model.NewContext();
        var persisted = GeneratedEntity.LoadWithInclude(model, reload, "Document", "Proposals");
        await Assert.That(LongProperty(persisted, "revision")).IsEqualTo(3L);
    }

    [Test]
    public async Task ForwardLoad_MultipleChildren_RestoresEverySubscription() {
        using var model = SeedAuthoring(proposals: 3, "AuthoringMultiChild");
        using var context = model.NewContext();
        var document = GeneratedEntity.LoadWithInclude(model, context, "Document", "Proposals");
        var proposals = ((IEnumerable)GeneratedEntity.Property(document, "Proposals")!).Cast<object>().ToList();

        foreach (var proposal in proposals)
            GeneratedEntity.Invoke(model, proposal, "Accept");

        await Assert.That(LongProperty(document, "revision")).IsEqualTo(4L);
        await context.SaveChangesAsync();
    }

    [Test]
    public async Task ForwardLoad_TwoDocuments_RegistersOnlyTheOwningSubscriber() {
        using var model = EfModel.Create(AuthoringFixture, "AuthoringTwoDocuments").EnsureSchema();
        var first = GeneratedEntity.Create(model, "Document", ("lastNote", "docA"));
        GeneratedEntity.Invoke(model, first, "Propose", ("note", "noteA"));
        var second = GeneratedEntity.Create(model, "Document", ("lastNote", "docB"));
        GeneratedEntity.Invoke(model, second, "Propose", ("note", "noteB"));
        model.Db.AddRange(first, second);
        model.Db.SaveChanges();
        model.Db.ChangeTracker.Clear();

        using var context = model.NewContext();
        var documents = GeneratedEntity.LoadAllWithInclude(model, context, "Document", "Proposals");
        var docA = documents.Single(d => TextProperty(d, "lastNote") == "docA");
        var docB = documents.Single(d => TextProperty(d, "lastNote") == "docB");
        var proposalB = SingleChild(docB, "Proposals");

        GeneratedEntity.Invoke(model, proposalB, "Accept");

        await Assert.That(LongProperty(docB, "revision")).IsEqualTo(2L);
        await Assert.That(TextProperty(docB, "lastNote")).IsEqualTo("noteB");
        await Assert.That(LongProperty(docA, "revision")).IsEqualTo(1L);
        await Assert.That(TextProperty(docA, "lastNote")).IsEqualTo("docA");
    }

    /// <summary>#1556: dispatch over the target's inverse collection resolves the singular subscriber end:
    /// a no-tracking Document load finds its Proposals through the target collection at notify time.</summary>
    [Test]
    public async Task NoTrackingLoad_InverseCollectionSubscribers_NotifyResolvesThroughCollection() {
        using var model = EfModel.Create(InverseCollectionFixture, "Watching").EnsureSchema();
        var document = GeneratedEntity.Create(model, "Document");
        GeneratedEntity.Invoke(model, document, "Add", ("note", "open"));
        model.Db.Add(document);
        model.Db.SaveChanges();
        model.Db.ChangeTracker.Clear();

        using var context = model.NewContext();
        var loaded = GeneratedEntity.LoadWithIncludeNoTracking(model, context, "Document", "Proposals");
        var proposal = SingleChild(loaded, "Proposals");
        await Assert.That(context.ChangeTracker.Entries().Any()).IsFalse();

        GeneratedEntity.Invoke(model, loaded, "Close");

        await Assert.That(TextProperty(proposal, "Note")).IsEqualTo("closed");
        await Assert.That(GeneratedEntity.Property(loaded, "CurrentStage")!.ToString()).IsEqualTo("Closed");
    }

    /// <summary>#1556: a no-tracking load never fires <c>ChangeTracker.Tracked</c>, so the registry stays empty;
    /// the target resolves its subscriber through the inverse navigation at notify time and the reaction fires.</summary>
    [Test]
    public async Task NoTrackingForwardLoad_DocumentIncludeProposals_AcceptRunsReaction() {
        using var model = SeedAuthoring(proposals: 1, "AuthoringNoTrackingForward");
        using var context = model.NewContext();
        var document = GeneratedEntity.LoadWithIncludeNoTracking(model, context, "Document", "Proposals");
        var proposal = SingleChild(document, "Proposals");
        await Assert.That(context.ChangeTracker.Entries().Any()).IsFalse()
            .Because("AsNoTracking must not track the loaded graph");

        GeneratedEntity.Invoke(model, proposal, "Accept");

        await Assert.That(LongProperty(document, "revision")).IsEqualTo(2L);
        await Assert.That(TextProperty(document, "lastNote")).IsEqualTo("note-1");
    }

    /// <summary>#1556: the reverse no-tracking load resolves subscribers through the target's inverse collection
    /// when it is the subscriber end that was not tracked.</summary>
    [Test]
    public async Task NoTrackingReverseLoad_ProposalIncludeDocument_AcceptRunsReaction() {
        using var model = SeedAuthoring(proposals: 1, "AuthoringNoTrackingReverse");
        using var context = model.NewContext();
        var proposal = GeneratedEntity.LoadWithIncludeNoTracking(model, context, "Proposal", "Document");
        var document = GeneratedEntity.Property(proposal, "Document")!;
        await Assert.That(context.ChangeTracker.Entries().Any()).IsFalse();

        GeneratedEntity.Invoke(model, proposal, "Accept");

        await Assert.That(LongProperty(document, "revision")).IsEqualTo(2L);
        await Assert.That(TextProperty(document, "lastNote")).IsEqualTo("note-1");
    }

    [Test]
    public async Task OneWayRelationship_NoBackNavigation_RestoresSubscriberOnMaterialization() {
        using var model = EfModel.Create(OneWayFixture, "Watch").EnsureSchema();
        var owner = GeneratedEntity.Create(model, "Owner", ("Code", "o1"));
        GeneratedEntity.Invoke(model, owner, "Open", ("code", "t1"));
        model.Db.Add(owner);
        model.Db.SaveChanges();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var loadedOwner = GeneratedEntity.LoadWithInclude(model, context, "Owner", "Tickets");
            var ticket = SingleChild(loadedOwner, "Tickets");
            GeneratedEntity.Invoke(model, ticket, "Close");
            await Assert.That(LongProperty(loadedOwner, "Closed")).IsEqualTo(1L);
            await context.SaveChangesAsync();
        }

        using var reload = model.NewContext();
        var persistedOwner = GeneratedEntity.LoadWithInclude(model, reload, "Owner", "Tickets");
        var persistedTicket = SingleChild(persistedOwner, "Tickets");
        await Assert.That(LongProperty(persistedOwner, "Closed")).IsEqualTo(1L);
        await Assert.That(GeneratedEntity.Property(persistedTicket, "CurrentStage")!.ToString()).IsEqualTo("Done");
    }
}
