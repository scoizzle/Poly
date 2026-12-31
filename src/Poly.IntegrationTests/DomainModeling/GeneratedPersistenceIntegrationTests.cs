using System.Collections;
using System.Reflection;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.EntityFrameworkCore;

using Poly.Compilation;
using Poly.DomainModeling.Compile;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// End to end over generated C# and real EF Core SQLite, with no HTTP host: #1542 optimistic concurrency on the
/// generated DbContext save path, and #1543 subscription restoration after EF materialization.
/// </summary>
public sealed class GeneratedPersistenceIntegrationTests {
    private const string ConcurrencyFixture = """
        domain Ledger
        uses sqlite

        Document: public entity {
          Title: Text
          Revision: Number default(1)
          ApplyDirect: public action (nextTitle: Text) {
            assign Title to nextTitle
            assign Revision to Revision + 1
          }
        }
        """;

    private const string SubscriptionFixture = """
        domain Authoring
        uses sqlite

        Document: public entity {
          revision: Number default(1)
          lastNote: Text optional
          proposals: many Proposal
          Propose: public action (note: Text) -> Proposal {
            create in proposals { Note: note }
          }
          when proposals Accepted as p {
            assign revision to revision + 1
            assign lastNote to p Note
          }
        }

        Proposal: public entity {
          Note: Text optional
          document: Document
          Open: stage {
            Accept: public action { transition to Accepted }
          }
          Accepted: stage { }
        }
        """;

    private const string OneWayFixture = """
        domain Watch
        uses sqlite

        Owner: public entity {
          Code: Text
          Closed: Number default(0)
          tickets: many Ticket
          Open: public action (code: Text) -> Ticket { create in tickets { Code: code } }
          when tickets Done { assign Closed to Closed + 1 }
        }

        Ticket: public entity {
          Code: Text
          Live: stage {
            Close: public action { transition to Done }
          }
          Done: stage { }
        }
        """;

    private const string SingularInverseNotifyPersistenceFixture = """
        domain S
        uses persistence

        Document: public entity {
          Revision: Number default(1)
          proposals: many Proposal
          receipts: many Receipt
          Propose: public action (note: Text) -> Proposal {
            create in proposals { Note: note }
          }
          AddReceipt: public action {
            create in receipts { Code: "r" }
          }
          when proposals Accepted as p {
            invoke AddReceipt
            assign Revision to Revision + 1
          }
        }

        Proposal: public entity {
          Note: Text optional
          document: Document
          Open: stage {
            Accept: public action { transition to Accepted }
          }
          Accepted: stage { }
        }

        Receipt: public entity { Code: Text unique default("r") }
        """;

    private const string CollectionInverseNotifyPersistenceFixture = """
        domain C
        uses persistence

        Document: public entity {
          proposals: many Proposal
          Add: public action (note: Text) -> Proposal {
            create in proposals { Note: note }
          }
          Open: stage {
            Close: public action { transition to Closed }
          }
          Closed: stage { }
        }

        Proposal: public entity {
          Count: Number default(0)
          Note: Text optional
          receipts: many Receipt
          AddReceipt: public action {
            create in receipts { Code: "r" }
            assign Count to Count + 1
          }
          document: Document via proposals
          when document Closed {
            invoke AddReceipt
            assign Note to "closed"
          }
        }

        Receipt: public entity { Code: Text unique default("r") }
        """;

    private const string ProviderNeutralFixture = """
        domain Limits
        uses persistence
        LimitDecision: public entity key(Id) {
          Id: Text unique prefixed("ldec_")
          domainName: Text length(1, 1024)
          allowed: Boolean default(false)
          amount: Number range(0, 100)
        }
        """;


    private const string Wave6PersistenceFixture = """
        domain Recovery
        uses sqlite

        Ledger: public entity key(Id) {
          Id: Text unique
          Name: Text default("v1")
          Rev: Number default(0)
          Closed: Boolean default(false)
          Gate: policy { Rev < 1 }
          Open: policy { not Closed }
          Close: public action { assign Closed to true }
          entries: many Entry
          Rename(next: Text): action {
            assign Name to next
          }
          ClobberAndFail(next: Text): action {
            assign Name to next
            create in entries { Code: next }
          }
          AddEntry(code: Text): action require Open {
            create in entries { Code: code }
          }
        }

        Entry: public entity key(Id) {
          Id: Text unique prefixed("ent_")
          Code: Text unique length(1, 20)
        }
        """;

    private static string? TextPropertyForRecovery(object entity, string name) =>
        GeneratedEntity.Property(entity, name) as string;

    private static long LongProperty(object entity, string name) =>
        Convert.ToInt64(GeneratedEntity.Property(entity, name), System.Globalization.CultureInfo.InvariantCulture);

    private static string? TextProperty(object entity, string name) =>
        GeneratedEntity.Property(entity, name) as string;

    private static object SingleChild(object parent, string navigation) =>
        ((IEnumerable)GeneratedEntity.Property(parent, navigation)!).Cast<object>().Single();

    private static string Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    private static long StateVersion(DbContext db, object entity) =>
        (long)db.Entry(entity).Property(DbContextGenerator.VersionProperty).CurrentValue!;

    private static EfModel SeedDocuments() {
        var model = EfModel.Create(ConcurrencyFixture, "Ledger").EnsureSchema();
        var document = GeneratedEntity.Create(model, "Document", ("Title", "initial"));
        model.Db.Add(document);
        model.Db.SaveChanges();
        model.Db.ChangeTracker.Clear();
        return model;
    }

    private static EfModel SeedAuthoring(int proposals, string name) {
        var model = EfModel.Create(SubscriptionFixture, name).EnsureSchema();
        var document = GeneratedEntity.Create(model, "Document");
        for (var i = 0; i < proposals; i++)
            GeneratedEntity.Invoke(model, document, "Propose", ("note", "note-" + (i + 1)));
        model.Db.Add(document);
        model.Db.SaveChanges();
        model.Db.ChangeTracker.Clear();
        return model;
    }

    private static IReadOnlyList<Microsoft.CodeAnalysis.Diagnostic> WarningsAsErrors(string poly, string name) {
        var result = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.AuthoringSeed))
            .Compile(poly, name + ".poly");
        if (!result.Succeeded) {
            throw new InvalidOperationException(
                "poly refused the fixture: " + string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        }
        var trees = result.Files
            .Where(f => f.FileName.EndsWith(".cs", StringComparison.Ordinal) && f.FileName != "Program.cs")
            .Select(f => CSharpSyntaxTree.ParseText(f.Source, path: f.FileName))
            .ToArray();
        // The integration output carries the Fulfillment sample's own Poly.Runtime types; exclude that
        // assembly so the freshly emitted runtime is compiled without CS0436 type-conflict diagnostics.
        var references = RoslynReferences.Platform
            .Where(reference => !string.Equals(Path.GetFileName(reference.Display), "Fulfillment.dll", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            .WithGeneralDiagnosticOption(ReportDiagnostic.Error);
        return CSharpCompilation.Create(name, trees, references, options).GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .ToArray();
    }

    [Test]
    public async Task GeneratedCode_CompilesWithWarningsAsErrors() {
        var concurrency = WarningsAsErrors(ConcurrencyFixture, "Ledger");
        var subscriptions = WarningsAsErrors(SubscriptionFixture, "Authoring");
        var oneWay = WarningsAsErrors(OneWayFixture, "Watch");
        await Assert.That(concurrency.Count).IsEqualTo(0)
            .Because(string.Join("\n", concurrency.Take(10)));
        await Assert.That(subscriptions.Count).IsEqualTo(0)
            .Because(string.Join("\n", subscriptions.Take(10)));
        await Assert.That(oneWay.Count).IsEqualTo(0)
            .Because(string.Join("\n", oneWay.Take(10)));
    }

    [Test]
    public async Task InverseNavigationNotify_HandlerWithContributedPersistencePort_CompilesAndRuns() {
        // #1572: the handler assigns a unique property, so persistence contributes `db` through the notify
        // dispatcher's pattern-bound subscriber variable and the generated C# must compile clean and run under EF.
        var singularErrors = WarningsAsErrors(SingularInverseNotifyPersistenceFixture, "SingularInverseNotify");
        var collectionErrors = WarningsAsErrors(CollectionInverseNotifyPersistenceFixture, "CollectionInverseNotify");
        await Assert.That(singularErrors.Count).IsEqualTo(0)
            .Because(string.Join("\n", singularErrors.Take(10)));
        await Assert.That(collectionErrors.Count).IsEqualTo(0)
            .Because(string.Join("\n", collectionErrors.Take(10)));

        using (var model = EfModel.Create(SingularInverseNotifyPersistenceFixture, "SingularInverseNotify").EnsureSchema()) {
            var document = GeneratedEntity.Create(model, "Document");
            GeneratedEntity.Invoke(model, document, "Propose", ("note", "n"));
            model.Db.Add(document);
            await model.Db.SaveChangesAsync();
            model.Db.ChangeTracker.Clear();

            using var context = model.NewContext();
            var proposal = GeneratedEntity.LoadWithIncludeNoTracking(model, context, "Proposal", "Document");
            var subscriber = GeneratedEntity.Property(proposal, "Document")!;
            GeneratedEntity.Invoke(model, proposal, "Accept");

            await Assert.That(LongProperty(subscriber, "Revision")).IsEqualTo(2L);
            var receipts = ((IEnumerable)GeneratedEntity.Property(subscriber, "Receipts")!).Cast<object>().ToList();
            await Assert.That(receipts.Count).IsEqualTo(1);
            await Assert.That(TextProperty(receipts[0], "Code")).IsEqualTo("r");
        }

        using (var model = EfModel.Create(CollectionInverseNotifyPersistenceFixture, "CollectionInverseNotify").EnsureSchema()) {
            var document = GeneratedEntity.Create(model, "Document");
            GeneratedEntity.Invoke(model, document, "Add", ("note", "open"));
            model.Db.Add(document);
            await model.Db.SaveChangesAsync();
            model.Db.ChangeTracker.Clear();

            using var context = model.NewContext();
            var loaded = GeneratedEntity.LoadWithIncludeNoTracking(model, context, "Document", "Proposals");
            var proposal = SingleChild(loaded, "Proposals");
            GeneratedEntity.Invoke(model, loaded, "Close");

            await Assert.That(TextProperty(proposal, "Note")).IsEqualTo("closed");
            await Assert.That(LongProperty(proposal, "Count")).IsEqualTo(1L);
            var receipts = ((IEnumerable)GeneratedEntity.Property(proposal, "Receipts")!).Cast<object>().ToList();
            await Assert.That(receipts.Count).IsEqualTo(1);
            await Assert.That(TextProperty(receipts[0], "Code")).IsEqualTo("r");
        }
    }

    [Test]
    public async Task ProviderNeutralPersistence_EnsureCreatedUnderSqlite() {
        using var model = EfModel.Create(ProviderNeutralFixture, "LimitsNeutral").EnsureSchema();
        await Assert.That(model.BuildError).IsNull();
        var decision = GeneratedEntity.Create(model, "LimitDecision", ("domainName", "tenant-a"), ("amount", 5L));
        model.Db.Add(decision);
        await model.Db.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM LimitDecisions")).IsEqualTo("1");
    }

    [Test]
    public async Task TwoContexts_LoadModifySave_SecondThrowsConcurrencyAndFirstWins() {
        using var model = SeedDocuments();
        using var first = model.NewContext();
        using var second = model.NewContext();
        var firstDocument = GeneratedEntity.LoadSingle(model, first, "Document");
        var secondDocument = GeneratedEntity.LoadSingle(model, second, "Document");

        GeneratedEntity.Invoke(model, firstDocument, "ApplyDirect", ("nextTitle", "A"));
        GeneratedEntity.Invoke(model, secondDocument, "ApplyDirect", ("nextTitle", "B"));

        await first.SaveChangesAsync();
        await Assert.That(Scalar(model, "SELECT Title FROM Documents WHERE Id = 1")).IsEqualTo("A");
        await Assert.That(Scalar(model, "SELECT Version FROM Documents WHERE Id = 1")).IsEqualTo("1");

        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
        await Assert.That(exception).IsNotNull();
        await Assert.That(Scalar(model, "SELECT Title FROM Documents WHERE Id = 1")).IsEqualTo("A");
        await Assert.That(Scalar(model, "SELECT Version FROM Documents WHERE Id = 1")).IsEqualTo("1");
    }

    [Test]
    public async Task SequentialSaves_BumpVersionFromRefreshedOriginal() {
        using var model = EfModel.Create(ConcurrencyFixture, "Ledger").EnsureSchema();
        var document = GeneratedEntity.Create(model, "Document", ("Title", "first"));
        model.Db.Add(document);
        await model.Db.SaveChangesAsync();
        await Assert.That(StateVersion(model.Db, document)).IsEqualTo(0L);

        GeneratedEntity.Invoke(model, document, "ApplyDirect", ("nextTitle", "second"));
        await model.Db.SaveChangesAsync();
        await Assert.That(StateVersion(model.Db, document)).IsEqualTo(1L);
        await Assert.That(Scalar(model, "SELECT Version FROM Documents WHERE Id = 1")).IsEqualTo("1");

        GeneratedEntity.Invoke(model, document, "ApplyDirect", ("nextTitle", "third"));
        await model.Db.SaveChangesAsync();
        await Assert.That(StateVersion(model.Db, document)).IsEqualTo(2L);
        await Assert.That(Scalar(model, "SELECT Version FROM Documents WHERE Id = 1")).IsEqualTo("2");
    }

    [Test]
    public async Task ForwardLoad_DocumentIncludeProposals_RunsReactionAndPersists() {
        using var model = SeedAuthoring(proposals: 1, "AuthoringForward");
        using (var context = model.NewContext()) {
            var document = GeneratedEntity.LoadWithInclude(model, context, "Document", "Proposals");
            var proposal = SingleChild(document, "Proposals");
            GeneratedEntity.Invoke(model, proposal, "Accept");
            await Assert.That(LongProperty(document, "revision")).IsEqualTo(2L);
            await Assert.That(TextProperty(document, "lastNote")).IsEqualTo("note-1");
            await context.SaveChangesAsync();
        }

        using var reload = model.NewContext();
        var persisted = GeneratedEntity.LoadWithInclude(model, reload, "Document", "Proposals");
        var persistedProposal = SingleChild(persisted, "Proposals");
        await Assert.That(LongProperty(persisted, "revision")).IsEqualTo(2L);
        await Assert.That(TextProperty(persisted, "lastNote")).IsEqualTo("note-1");
        await Assert.That(GeneratedEntity.Property(persistedProposal, "CurrentStage")!.ToString()).IsEqualTo("Accepted");
    }

    [Test]
    public async Task ReverseLoad_ProposalIncludeDocument_RunsReactionAndPersists() {
        using var model = SeedAuthoring(proposals: 1, "AuthoringReverse");
        using (var context = model.NewContext()) {
            var proposal = GeneratedEntity.LoadWithInclude(model, context, "Proposal", "Document");
            var document = GeneratedEntity.Property(proposal, "Document")!;
            GeneratedEntity.Invoke(model, proposal, "Accept");
            await Assert.That(LongProperty(document, "revision")).IsEqualTo(2L);
            await Assert.That(TextProperty(document, "lastNote")).IsEqualTo("note-1");
            await context.SaveChangesAsync();
        }

        using var reload = model.NewContext();
        var persisted = GeneratedEntity.LoadWithInclude(model, reload, "Proposal", "Document");
        var persistedDocument = GeneratedEntity.Property(persisted, "Document")!;
        await Assert.That(LongProperty(persistedDocument, "revision")).IsEqualTo(2L);
        await Assert.That(GeneratedEntity.Property(persisted, "CurrentStage")!.ToString()).IsEqualTo("Accepted");
    }

    /// <summary>#1556: generated C# loaded with AsNoTracking has an empty registry and no tracked hook; the
    /// inverse navigation resolves the subscriber at notify time and the reaction still fires.</summary>
    [Test]
    public async Task NoTrackingLoad_DocumentIncludeProposals_RunsReaction() {
        using var model = SeedAuthoring(proposals: 1, "AuthoringNoTracking");
        using var context = model.NewContext();
        var document = GeneratedEntity.LoadWithIncludeNoTracking(model, context, "Document", "Proposals");
        var proposal = SingleChild(document, "Proposals");
        await Assert.That(context.ChangeTracker.Entries().Any()).IsFalse();

        GeneratedEntity.Invoke(model, proposal, "Accept");

        await Assert.That(LongProperty(document, "revision")).IsEqualTo(2L);
        await Assert.That(TextProperty(document, "lastNote")).IsEqualTo("note-1");
    }

    [Test]
    public async Task NoTrackingLoad_ProposalIncludeDocument_RunsReaction() {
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
    public async Task OneWayRelationship_RestoresSubscriberOnMaterialization() {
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
    [Test]
    public async Task FailedAction_DiscardsScopedContext_AndFreshContextPersistsCleanState() {
        using var model = EfModel.Create(Wave6PersistenceFixture, "Wave6NestedOuter").EnsureSchema();
        var ledger = GeneratedEntity.Create(model, "Ledger", ("Id", "l1"));
        model.Db.Add(ledger);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var loaded = GeneratedEntity.LoadWithInclude(model, context, "Ledger", "Entries");
            GeneratedEntity.Invoke(model, loaded, "Rename", ("next", "v2"));
            await Assert.That(TextProperty(loaded, "Name")).IsEqualTo("v2");

            var failed = GeneratedEntity.InvokeResult(model, loaded, "ClobberAndFail", ("next", "too-long-code-value-for-column"));
            await Assert.That((bool)failed.GetType().GetProperty("IsSuccess")!.GetValue(failed)!).IsFalse();
            // The pure POCO may have mutated in memory, but the request returns failure before SaveChanges;
            // its scoped DbContext is discarded, so nothing reaches the database.
        }

        using (var reload = model.NewContext()) {
            var persisted = GeneratedEntity.LoadWithInclude(model, reload, "Ledger", "Entries");
            await Assert.That(TextProperty(persisted, "Name")).IsEqualTo("v1");
            await Assert.That(LongProperty(persisted, "Rev")).IsEqualTo(0L);
            await Assert.That(((IEnumerable)GeneratedEntity.Property(persisted, "Entries")!).Cast<object>().Count()).IsEqualTo(0);
        }

        using (var retry = model.NewContext()) {
            var fresh = GeneratedEntity.LoadWithInclude(model, retry, "Ledger", "Entries");
            GeneratedEntity.Invoke(model, fresh, "Rename", ("next", "v3"));
            await retry.SaveChangesAsync();
        }

        using (var reload = model.NewContext()) {
            var persisted = GeneratedEntity.LoadWithInclude(model, reload, "Ledger", "Entries");
            await Assert.That(TextProperty(persisted, "Name")).IsEqualTo("v3");
            await Assert.That(LongProperty(persisted, "Rev")).IsEqualTo(0L);
            await Assert.That(((IEnumerable)GeneratedEntity.Property(persisted, "Entries")!).Cast<object>().Count()).IsEqualTo(0);
        }
    }

    [Test]
    public async Task FailedSaveChangesAsync_DiscardsScopedContext_AndFreshContextRetrySucceedsWithDatabaseUniqueIndex() {
        using var model = EfModel.Create(Wave6PersistenceFixture, "Wave6FailedSave").EnsureSchema();
        var firstSeed = GeneratedEntity.Create(model, "Ledger", ("Id", "l1"));
        var secondSeed = GeneratedEntity.Create(model, "Ledger", ("Id", "l2"));
        model.Db.AddRange(firstSeed, secondSeed);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        static object InvokeAddEntry(object entity, DbContext db, string code) {
            var method = entity.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Single(candidate => candidate.Name == "AddEntry");
            var arguments = method.GetParameters().Select(parameter =>
                parameter.Name == "code" ? (object?)code
                : parameter.ParameterType.IsInstanceOfType(db) ? db
                : throw new InvalidOperationException($"Unexpected parameter '{parameter.Name}'.")).ToArray();
            return method.Invoke(entity, arguments)!;
        }

        using (var first = model.NewContext()) {
            var firstLedger = GeneratedEntity.LoadAllWithInclude(model, first, "Ledger", "Entries").Single(ledger => TextPropertyForRecovery(ledger, "Id") == "l1");
            InvokeAddEntry(firstLedger, first, "dup");
            using var other = model.NewContext();
            var otherLedger = GeneratedEntity.LoadAllWithInclude(model, other, "Ledger", "Entries").Single(ledger => TextPropertyForRecovery(ledger, "Id") == "l2");
            InvokeAddEntry(otherLedger, other, "dup");
            await other.SaveChangesAsync();
            await Assert.ThrowsAsync<DbUpdateException>(() => first.SaveChangesAsync());
            // The failed request's scoped context is discarded; no reservation or unbump state is kept in memory.
        }

        using (var verify = model.NewContext()) {
            var persisted = GeneratedEntity.LoadAllWithInclude(model, verify, "Ledger", "Entries").Single(ledger => TextPropertyForRecovery(ledger, "Id") == "l1");
            await Assert.That(((IEnumerable)GeneratedEntity.Property(persisted, "Entries")!).Cast<object>().Count()).IsEqualTo(0);
        }

        using (var retry = model.NewContext()) {
            var fresh = GeneratedEntity.LoadAllWithInclude(model, retry, "Ledger", "Entries").Single(ledger => TextPropertyForRecovery(ledger, "Id") == "l1");
            InvokeAddEntry(fresh, retry, "dup-2");
            await retry.SaveChangesAsync();
        }

        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Entries WHERE Code = 'dup'")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Entries WHERE Code = 'dup-2'")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT Version FROM Ledgers WHERE Id = 'l1'")).IsEqualTo("1");
    }

}
