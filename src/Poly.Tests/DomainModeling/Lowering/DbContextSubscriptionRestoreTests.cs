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
