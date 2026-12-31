using System.Reflection;

using Microsoft.EntityFrameworkCore;

using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// Query-cost budgets for the generated handlers: only the root row is read for projected
/// facts, reference facts replace Include parents, and uniqueness is enforced by the database
/// index at save instead of a create-time SELECT probe.
/// </summary>
public sealed class QueryCostIntegrationTests {
    private const string ParityFixture = """
        domain Parity
        uses sqlite

        ParityRow: public entity key(Id) {
          Id: Text unique prefixed("row_")
          label: Text default("")
          report: ParityReport
        }

        ParityReport: public entity key(Id) {
          Id: Text unique prefixed("parity_")
          completed: Boolean default(false)
          rows: many ParityRow
          AddRow: public action (label: Text) -> ParityRow {
            create in rows { label: label }
          }
          Complete: public action (rowCount: Number)
            require not completed
            require rowCount >= 0
            require rowCount == count rows
          {
            assign completed to true
          }
        }
        """;

    private const string DeploymentFixture = """
        domain Deployment
        uses sqlite

        IssuePrecondition: public entity key(Id) {
          Id: Text unique prefixed("pre_")
          issue: Text default("")
          profile: DeploymentProfile
        }

        ReadinessProbe: public entity key(Id) {
          Id: Text unique prefixed("probe_")
          active: Boolean default(false)
          profile: DeploymentProfile
        }

        DeploymentProfile: public entity key(Id) {
          Id: Text unique prefixed("prof_")
          evaluated: Boolean default(false)
          preconditions: many IssuePrecondition
          probes: many ReadinessProbe

          Ready: policy {
            count preconditions where issue != "" == 2
            and count probes where active == true == 1
          }

          AddPrecondition: public action (issueText: Text) -> IssuePrecondition {
            create in preconditions { issue: issueText }
          }

          AddProbe: public action (activeValue: Boolean) -> ReadinessProbe {
            create in probes { active: activeValue }
          }

          Evaluate: public action ()
            require count preconditions > 0
            require count probes > 0
            require Ready
          {
            assign evaluated to true
          }
        }
        """;

    private const string ShardFixture = """
        domain DurableStorage
        uses sqlite

        Shard: public entity key(Id) {
          Id: Text unique prefixed("shard_")
          blocked: Boolean default(false)
          deleted: Boolean default(false)
          documents: many ShardDocument
          NotBlocked: policy { not blocked }
          NotDeleted: policy { not deleted }

          AddDocument: public action (version: Number) -> ShardDocument
            require version >= 1
          {
            create in documents { formatVersion: version }
          }
        }

        FormatLedgerEntry: public entity key(Id) {
          Id: Text unique prefixed("fled_")
          step: Text default("")
          detail: Text default("")
          document: ShardDocument
        }

        ShardDocument: public entity key(Id) {
          Id: Text unique prefixed("doc_")
          formatVersion: Number range(1,) default(1)
          blocked: Boolean default(false)
          unreadable: Boolean default(false)
          shard: Shard
          formatLedger: many FormatLedgerEntry
          NotBlocked: policy { not blocked }

          ApplyFormatMigration: public action (stepFrom: Number, stepTo: Number, stepName: Text)
            require NotBlocked
            require shard NotBlocked
            require shard NotDeleted
            require stepFrom == formatVersion
          {
            assign formatVersion to stepTo
            create in formatLedger { step: stepName }
          }

          FailFormatMigration: public action (stepFrom: Number, stepTo: Number, stepName: Text, reasonText: Text)
            require NotBlocked
            require shard NotBlocked
            require shard NotDeleted
            require stepFrom == formatVersion
          {
            assign blocked to true
            create in formatLedger {
              step: stepName
              detail: reasonText
            }
          }

          FailLoad: public action (reasonText: Text)
            require NotBlocked
            require shard NotDeleted
          {
            assign blocked to true
            assign unreadable to true
            create in formatLedger {
              step: "load"
              detail: reasonText
            }
          }
        }
        """;

    private const string UniqueActionsFixture = """
        domain UniqueActions
        uses sqlite

        ExtractedAction: public entity key(Id) {
          Id: Text unique prefixed("xact_")
          proposalKey: Text unique length(1, 64)
          procedureName: Text length(1, 64)
        }

        MappingReview: public entity key(Id) {
          Id: Text unique prefixed("mrev_")
          proposalKey: Text unique length(1, 128)
          result: ProjectionResult
        }

        ProjectionResult: public entity key(Id) {
          Id: Text unique prefixed("proj_")
          reviews: many MappingReview
          ApplyReview: public action (proposalKeyText: Text) -> MappingReview {
            create in reviews { proposalKey: proposalKeyText }
          }
        }

        BackupRecord: public entity key(Id) {
          Id: Text unique prefixed("bak_")
          destination: Text unique length(1, 128)
          shard: Shard
        }

        Shard: public entity key(Id) {
          Id: Text unique prefixed("shard_")
          backups: many BackupRecord
          Backup: public action (destinationText: Text) -> BackupRecord {
            create in backups { destination: destinationText }
          }
        }

        PublicApiEntry: public entity key(Id) {
          Id: Text unique prefixed("api_")
          member: Text unique length(1, 128)
          surface: PublicApiSurface
        }

        PublicApiSurface: public entity key(Id) {
          Id: Text unique prefixed("surface_")
          entries: many PublicApiEntry
          Declare: public action (memberName: Text) -> PublicApiEntry {
            create in entries { member: memberName }
          }
        }

        CrossDomainReference: public entity key(callerDocumentId, calleeName) {
          callerDocumentId: Text length(1, 128)
          calleeName: Text length(1, 128)
        }

        CrossDomainReferenceLedger: public entity key(Id) {
          Id: Text unique prefixed("led_")
          references: many CrossDomainReference
          Record: public action (callerDocumentId: Text, calleeName: Text) -> CrossDomainReference {
            create in references {
              callerDocumentId: callerDocumentId
              calleeName: calleeName
            }
          }
        }

        IndexedDocument: public entity key(Id) {
          Id: Text unique prefixed("idx_")
          documentId: Text unique length(1, 128)
          tenant: Tenant
        }

        Tenant: public entity key(Id) {
          Id: Text unique prefixed("ten_")
          documents: many IndexedDocument
          RegisterDocument: public action (newDocumentId: Text) -> IndexedDocument {
            create in documents { documentId: newDocumentId }
          }
        }
        """;

    private const string NarrowCreateFixture = """
        domain NarrowCreate
        uses sqlite

        Region: public entity key(Id) {
          Id: Text unique prefixed("reg_")
          name: Text length(1, 64)
        }

        Note: public entity key(Id) {
          Id: Text unique prefixed("not_")
          body: Text default("")
          course: Course optional
        }

        Course: public entity key(Id) {
          Id: Text unique prefixed("crs_")
          code: Text unique length(1, 64)
          count: Number default(0)
          region: Region
          notes: many Note
          CountNotes: public action { assign count to count notes }
        }

        Section: public entity key(Id) {
          Id: Text unique prefixed("sec_")
          code: Text unique length(1, 64)
          label: Text default("")
          course: Course
          HasNorth: policy { course region name is "North" }
          Open: stage require HasNorth {
            entry { assign label to course region name }
          }
        }

        UnreadSection: public entity key(Id) {
          Id: Text unique prefixed("usec_")
          code: Text unique length(1, 64)
          course: Course
        }
        """;

    private static object NewHandler(EfModel model, DbContext db, string name) {
        var type = model.Assembly.GetTypes().Single(t => t.Name == name);
        return Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [db], null)!;
    }

    private static async Task<object> InvokeHandler(EfModel model, DbContext db, string handler, string method,
        params object?[] args) {
        var instance = NewHandler(model, db, handler);
        var info = instance.GetType().GetMethod(method,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"No handler method {handler}.{method}.");
        var parameters = info.GetParameters();
        var call = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++) {
            if (i < args.Length)
                call[i] = args[i];
            else if (parameters[i].HasDefaultValue)
                call[i] = parameters[i].DefaultValue;
            else if (parameters[i].ParameterType == typeof(CancellationToken))
                call[i] = CancellationToken.None;
            else
                call[i] = null;
        }
        var task = (Task)info.Invoke(instance, call)!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static bool Succeeded(object result) =>
        (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;

    private static (string? Kind, string? Path, string? Message) FailureShape(object result) {
        var error = result.GetType().GetProperty("Error")!.GetValue(result);
        if (error is null)
            return (null, null, null);
        return (error.GetType().GetProperty("Kind")!.GetValue(error)?.ToString(),
            error.GetType().GetProperty("ElementPath")!.GetValue(error) as string,
            error.GetType().GetProperty("Message")!.GetValue(error) as string);
    }

    private static string Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    private static IReadOnlyList<string> TrackedTypes(DbContext context) =>
        [.. context.ChangeTracker.Entries()
            .Select(entry => entry.Metadata.ClrType.Name)
            .Order(StringComparer.Ordinal)];

    [Test]
    public async Task ParityComplete_ProjectsTheRowCount_OneSelectOneRowNoChildTracked() {
        using var model = EfModel.Create(ParityFixture, "QueryParityComplete").EnsureSchema();
        var report = GeneratedEntity.Create(model, "ParityReport");
        var reportId = (string)GeneratedEntity.Property(report, "Id")!;
        model.Db.Add(report);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        using (var seed = model.NewContext()) {
            for (var i = 0; i < 4; i++)
                await Assert.That(Succeeded(await InvokeHandler(model, seed, "ParityReportActions", "AddRowAsync",
                    reportId, $"row-{i}"))).IsTrue();
        }

        var oracle = new QueryCostOracle();
        using var context = oracle.NewContext(model);
        var result = await InvokeHandler(model, context, "ParityReportActions", "CompleteAsync", reportId, 4L);
        var cost = oracle.Capture(context);

        await Assert.That(Succeeded(result)).IsTrue();
        await Assert.That(cost.SelectCount).IsEqualTo(1);
        await Assert.That(cost.RowsRead).IsEqualTo(1);
        await Assert.That(TrackedTypes(context)).IsEquivalentTo(new[] { "ParityReport" });
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM ParityRows")).IsEqualTo("4");
    }

    [Test]
    public async Task DeploymentEvaluate_ProjectsPreconditionAndProbeFacts_OneSelectOneRowNoChildTracked() {
        using var model = EfModel.Create(DeploymentFixture, "QueryDeploymentEvaluate").EnsureSchema();
        var profile = GeneratedEntity.Create(model, "DeploymentProfile");
        var profileId = (string)GeneratedEntity.Property(profile, "Id")!;
        model.Db.Add(profile);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        using (var seed = model.NewContext()) {
            await Assert.That(Succeeded(await InvokeHandler(model, seed, "DeploymentProfileActions",
                "AddPreconditionAsync", profileId, "#7"))).IsTrue();
            await Assert.That(Succeeded(await InvokeHandler(model, seed, "DeploymentProfileActions",
                "AddPreconditionAsync", profileId, "#9"))).IsTrue();
            await Assert.That(Succeeded(await InvokeHandler(model, seed, "DeploymentProfileActions",
                "AddProbeAsync", profileId, true))).IsTrue();
        }

        var oracle = new QueryCostOracle();
        using var context = oracle.NewContext(model);
        var result = await InvokeHandler(model, context, "DeploymentProfileActions", "EvaluateAsync", profileId);
        var cost = oracle.Capture(context);

        await Assert.That(Succeeded(result)).IsTrue();
        await Assert.That(cost.SelectCount).IsEqualTo(1);
        await Assert.That(cost.RowsRead).IsEqualTo(1);
        await Assert.That(TrackedTypes(context)).IsEquivalentTo(new[] { "DeploymentProfile" });
        await Assert.That(Scalar(model, "SELECT evaluated FROM DeploymentProfiles")).IsEqualTo("1");
    }

    private static async Task<(EfModel Model, string DocumentId)> SeedShardDocument(string name) {
        var model = EfModel.Create(ShardFixture, name).EnsureSchema();
        var shard = GeneratedEntity.Create(model, "Shard");
        var document = GeneratedEntity.Create(model, "ShardDocument", ("shard", shard), ("formatVersion", 1L));
        model.Db.Add(shard);
        model.Db.Add(document);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        return (model, (string)GeneratedEntity.Property(document, "Id")!);
    }

    [Test]
    public async Task ShardDocument_ApplyFormatMigration_OneSelectOneRowOnlyDocumentAndLedgerTracked() {
        var (model, documentId) = await SeedShardDocument("QueryShardApply");
        using var owned = model;
        var oracle = new QueryCostOracle();
        using var context = oracle.NewContext(model);
        var result = await InvokeHandler(model, context, "ShardDocumentActions", "ApplyFormatMigrationAsync",
            documentId, 1L, 2L, "v2");
        var cost = oracle.Capture(context);

        var failure = FailureShape(result);
        await Assert.That(Succeeded(result)).IsTrue().Because($"{failure.Kind} {failure.Path} {failure.Message}");
        await Assert.That(cost.SelectCount).IsEqualTo(1);
        await Assert.That(cost.RowsRead).IsEqualTo(1);
        await Assert.That(TrackedTypes(context)).IsEquivalentTo(new[] { "FormatLedgerEntry", "ShardDocument" });
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Shards")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT formatVersion FROM ShardDocuments")).IsEqualTo("2");
    }

    [Test]
    public async Task ShardDocument_FailFormatMigration_OneSelectOneRowOnlyDocumentAndLedgerTracked() {
        var (model, documentId) = await SeedShardDocument("QueryShardFailFormat");
        using var owned = model;
        var oracle = new QueryCostOracle();
        using var context = oracle.NewContext(model);
        var result = await InvokeHandler(model, context, "ShardDocumentActions", "FailFormatMigrationAsync",
            documentId, 1L, 2L, "v2", "broken");
        var cost = oracle.Capture(context);

        await Assert.That(Succeeded(result)).IsTrue();
        await Assert.That(cost.SelectCount).IsEqualTo(1);
        await Assert.That(cost.RowsRead).IsEqualTo(1);
        await Assert.That(TrackedTypes(context)).IsEquivalentTo(new[] { "FormatLedgerEntry", "ShardDocument" });
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Shards")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT blocked FROM ShardDocuments")).IsEqualTo("1");
    }

    [Test]
    public async Task ShardDocument_FailLoad_OneSelectOneRowOnlyDocumentAndLedgerTracked() {
        var (model, documentId) = await SeedShardDocument("QueryShardFailLoad");
        using var owned = model;
        var oracle = new QueryCostOracle();
        using var context = oracle.NewContext(model);
        var result = await InvokeHandler(model, context, "ShardDocumentActions", "FailLoadAsync",
            documentId, "bad log");
        var cost = oracle.Capture(context);

        await Assert.That(Succeeded(result)).IsTrue();
        await Assert.That(cost.SelectCount).IsEqualTo(1);
        await Assert.That(cost.RowsRead).IsEqualTo(1);
        await Assert.That(TrackedTypes(context)).IsEquivalentTo(new[] { "FormatLedgerEntry", "ShardDocument" });
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Shards")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT unreadable FROM ShardDocuments")).IsEqualTo("1");
    }

    private static async Task<QueryCostResult> MeasureDuplicateAction(
        EfModel model, string handler, string method, params object?[] args) {
        var oracle = new QueryCostOracle();
        using var context = oracle.NewContext(model);
        var result = await InvokeHandler(model, context, handler, method, args);
        var cost = oracle.Capture(context);
        await Assert.That(Succeeded(result)).IsFalse();
        await Assert.That(FailureShape(result).Kind).IsEqualTo("Unique");
        return cost;
    }

    [Test]
    public async Task UniqueCreatePrechecksRemoved_ProjectionApplyReview_NoUniquenessProbeSelect() {
        using var model = EfModel.Create(UniqueActionsFixture, "QueryUniqueProjection").EnsureSchema();
        var projection = GeneratedEntity.Create(model, "ProjectionResult");
        var id = (string)GeneratedEntity.Property(projection, "Id")!;
        model.Db.Add(projection);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var firstOracle = new QueryCostOracle();
        using (var first = firstOracle.NewContext(model)) {
            var created = await InvokeHandler(model, first, "ProjectionResultActions", "ApplyReviewAsync", id, "p1");
            await Assert.That(Succeeded(created)).IsTrue();
            await Assert.That(firstOracle.Capture(first).SelectCount).IsEqualTo(1);
        }
        var duplicateCost = await MeasureDuplicateAction(model, "ProjectionResultActions", "ApplyReviewAsync", id, "p1");
        await Assert.That(duplicateCost.SelectCount).IsEqualTo(1);
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM MappingReviews")).IsEqualTo("1");
    }

    [Test]
    public async Task UniqueCreatePrechecksRemoved_ShardBackup_NoUniquenessProbeSelect() {
        using var model = EfModel.Create(UniqueActionsFixture, "QueryUniqueBackup").EnsureSchema();
        var shard = GeneratedEntity.Create(model, "Shard");
        var id = (string)GeneratedEntity.Property(shard, "Id")!;
        model.Db.Add(shard);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var firstOracle = new QueryCostOracle();
        using (var first = firstOracle.NewContext(model)) {
            var created = await InvokeHandler(model, first, "ShardActions", "BackupAsync", id, "dest-1");
            await Assert.That(Succeeded(created)).IsTrue();
            await Assert.That(firstOracle.Capture(first).SelectCount).IsEqualTo(1);
        }
        var duplicateCost = await MeasureDuplicateAction(model, "ShardActions", "BackupAsync", id, "dest-1");
        await Assert.That(duplicateCost.SelectCount).IsEqualTo(1);
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM BackupRecords")).IsEqualTo("1");
    }

    [Test]
    public async Task UniqueCreatePrechecksRemoved_ExtractedActionCreate_NoUniquenessProbeSelect() {
        using var model = EfModel.Create(UniqueActionsFixture, "QueryUniqueExtracted").EnsureSchema();

        var firstOracle = new QueryCostOracle();
        using (var first = firstOracle.NewContext(model)) {
            var created = await InvokeHandler(model, first, "ExtractedActionActions", "CreateAsync", "p1", "proc");
            await Assert.That(Succeeded(created)).IsTrue();
            await Assert.That(firstOracle.Capture(first).SelectCount).IsEqualTo(0);
        }
        var duplicateCost = await MeasureDuplicateAction(model, "ExtractedActionActions", "CreateAsync", "p1", "proc");
        await Assert.That(duplicateCost.SelectCount).IsEqualTo(0);
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM ExtractedActions")).IsEqualTo("1");
    }

    [Test]
    public async Task UniqueCreatePrechecksRemoved_PublicApiSurfaceDeclare_NoUniquenessProbeSelect() {
        using var model = EfModel.Create(UniqueActionsFixture, "QueryUniqueDeclare").EnsureSchema();
        var surface = GeneratedEntity.Create(model, "PublicApiSurface");
        var id = (string)GeneratedEntity.Property(surface, "Id")!;
        model.Db.Add(surface);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var firstOracle = new QueryCostOracle();
        using (var first = firstOracle.NewContext(model)) {
            var created = await InvokeHandler(model, first, "PublicApiSurfaceActions", "DeclareAsync", id, "m1");
            await Assert.That(Succeeded(created)).IsTrue();
            await Assert.That(firstOracle.Capture(first).SelectCount).IsEqualTo(1);
        }
        var duplicateCost = await MeasureDuplicateAction(model, "PublicApiSurfaceActions", "DeclareAsync", id, "m1");
        await Assert.That(duplicateCost.SelectCount).IsEqualTo(1);
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM PublicApiEntries")).IsEqualTo("1");
    }

    [Test]
    public async Task UniqueCreatePrechecksRemoved_CrossDomainReferenceLedgerRecord_NoUniquenessProbeSelect() {
        using var model = EfModel.Create(UniqueActionsFixture, "QueryUniqueLedger").EnsureSchema();
        var ledger = GeneratedEntity.Create(model, "CrossDomainReferenceLedger");
        var id = (string)GeneratedEntity.Property(ledger, "Id")!;
        model.Db.Add(ledger);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var firstOracle = new QueryCostOracle();
        using (var first = firstOracle.NewContext(model)) {
            var created = await InvokeHandler(model, first, "CrossDomainReferenceLedgerActions", "RecordAsync",
                id, "doc-a", "member-a");
            await Assert.That(Succeeded(created)).IsTrue();
            await Assert.That(firstOracle.Capture(first).SelectCount).IsEqualTo(1);
        }
        var duplicateCost = await MeasureDuplicateAction(model, "CrossDomainReferenceLedgerActions", "RecordAsync",
            id, "doc-a", "member-a");
        await Assert.That(duplicateCost.SelectCount).IsEqualTo(1);
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM CrossDomainReferences")).IsEqualTo("1");
    }

    [Test]
    public async Task UniqueCreatePrechecksRemoved_TenantRegisterDocument_NoUniquenessProbeSelect() {
        using var model = EfModel.Create(UniqueActionsFixture, "QueryUniqueTenant").EnsureSchema();
        var tenant = GeneratedEntity.Create(model, "Tenant");
        var id = (string)GeneratedEntity.Property(tenant, "Id")!;
        model.Db.Add(tenant);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var firstOracle = new QueryCostOracle();
        using (var first = firstOracle.NewContext(model)) {
            var created = await InvokeHandler(model, first, "TenantActions", "RegisterDocumentAsync", id, "doc-1");
            await Assert.That(Succeeded(created)).IsTrue();
            await Assert.That(firstOracle.Capture(first).SelectCount).IsEqualTo(1);
        }
        var duplicateCost = await MeasureDuplicateAction(model, "TenantActions", "RegisterDocumentAsync", id, "doc-1");
        await Assert.That(duplicateCost.SelectCount).IsEqualTo(1);
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM IndexedDocuments")).IsEqualTo("1");
    }

    private static async Task<string> SeedNarrowCourse(EfModel model, string code, string regionName, int notes) {
        var region = GeneratedEntity.Create(model, "Region", ("name", regionName));
        var course = GeneratedEntity.Create(model, "Course", ("code", code), ("region", region));
        model.Db.Add(region);
        model.Db.Add(course);
        for (var i = 0; i < notes; i++) {
            var note = GeneratedEntity.Create(model, "Note", ("body", $"note-{i}"), ("course", course));
            model.Db.Add(note);
        }
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        return (string)GeneratedEntity.Property(course, "Id")!;
    }

    [Test]
    public async Task RootCreate_UnreferencedRequiredLinkNavigations_LoadsOnlyTheLinkRow() {
        using var model = EfModel.Create(NarrowCreateFixture, "QueryCreateNarrowUnread").EnsureSchema();
        var courseId = await SeedNarrowCourse(model, "c1", "North", notes: 3);

        var oracle = new QueryCostOracle();
        using var context = oracle.NewContext(model);
        var result = await InvokeHandler(model, context, "UnreadSectionActions", "CreateAsync", "u1", courseId);
        var cost = oracle.Capture(context);

        var failure = FailureShape(result);
        await Assert.That(Succeeded(result)).IsTrue().Because($"{failure.Kind} {failure.Path} {failure.Message}");
        await Assert.That(cost.SelectCount).IsEqualTo(1);
        await Assert.That(cost.RowsRead).IsEqualTo(1);
        await Assert.That(cost.Statements.Single().CommandText).DoesNotContain("Regions");
        await Assert.That(cost.Statements.Single().CommandText).DoesNotContain("Notes");
        await Assert.That(TrackedTypes(context)).IsEquivalentTo(new[] { "Course", "UnreadSection" });
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM UnreadSections")).IsEqualTo("1");
    }

    [Test]
    public async Task RootCreate_StageGuardReadingThroughRequiredLink_LoadsAndEnforcesGuard() {
        using var model = EfModel.Create(NarrowCreateFixture, "QueryCreateNarrowGuard").EnsureSchema();
        var northCourse = await SeedNarrowCourse(model, "north", "North", notes: 2);
        var southCourse = await SeedNarrowCourse(model, "south", "South", notes: 2);

        var oracle = new QueryCostOracle();
        using (var context = oracle.NewContext(model)) {
            var result = await InvokeHandler(model, context, "SectionActions", "CreateAsync", "s1", northCourse);
            var cost = oracle.Capture(context);
            var failure = FailureShape(result);
            await Assert.That(Succeeded(result)).IsTrue().Because($"{failure.Kind} {failure.Path} {failure.Message}");
            await Assert.That(cost.SelectCount).IsEqualTo(1);
            await Assert.That(cost.RowsRead).IsEqualTo(1);
            await Assert.That(cost.Statements.Single().CommandText).Contains("Regions");
            await Assert.That(cost.Statements.Single().CommandText).DoesNotContain("Notes");
            var created = result.GetType().GetProperty("Value")!.GetValue(result)!;
            await Assert.That(GeneratedEntity.Property(created, "label")).IsEqualTo("North");
        }

        var southOracle = new QueryCostOracle();
        using (var context = southOracle.NewContext(model)) {
            var result = await InvokeHandler(model, context, "SectionActions", "CreateAsync", "s2", southCourse);
            var cost = southOracle.Capture(context);
            var failure = FailureShape(result);
            await Assert.That(Succeeded(result)).IsFalse();
            await Assert.That(failure.Kind).IsEqualTo("Policy");
            await Assert.That(cost.SelectCount).IsEqualTo(1);
            await Assert.That(cost.Statements.Single().CommandText).Contains("Regions");
            await Assert.That(cost.Statements.Single().CommandText).DoesNotContain("Notes");
        }

        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Sections")).IsEqualTo("1");
    }
}