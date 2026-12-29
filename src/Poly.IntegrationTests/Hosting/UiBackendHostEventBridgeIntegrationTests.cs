using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// The generated Host bridges for the reference ui-backend workspace deliver all four wired
/// cross-domain flows with independently generated prefixed ids. Stateless handlers run payload
/// validation with no consumer row; stateful handlers hydrate only the rows related through the
/// generated direct relationship derived stored key and persist the change, leaving unrelated rows
/// untouched.
/// </summary>
[NotInParallel("ChildProcessSlots")]
public class UiBackendHostEventBridgeIntegrationTests {
    [Test]
    [Timeout(600_000)]
    public async Task UiBackend_GeneratedHostBridges_DeliverCrossDomainEventsWithIndependentPrefixes(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var fixture = Path.Combine(
            HostingTestSupport.RepoRoot(), "src", "Poly.IntegrationTests", "Fixtures", "UiBackend");
        var directory = HostingTestSupport.TempDir();
        foreach (var file in Directory.EnumerateFiles(fixture, "*.poly.txt"))
            File.Copy(file, Path.Combine(directory, Path.GetFileNameWithoutExtension(file)));
        var output = Path.Combine(directory, "out");

        var build = await PolyProcess.BuildAsync(directory, output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);
        var solutionBuild = await PolyProcess.RunAsync(new ChildSpec("build",
            [Path.Combine(output, "PolyWorkspace.slnx"), "-warnaserror", "-nodeReuse:false", "-p:UseSharedCompilation=false"]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
        var solutionLog = solutionBuild.Stdout + solutionBuild.Stderr;
        await Assert.That(solutionBuild.ExitCode).IsEqualTo(0).Because(solutionLog);
        await Assert.That(solutionLog.Contains(": warning ", StringComparison.OrdinalIgnoreCase)).IsFalse().Because(solutionLog);

        var cutoverEntity = await File.ReadAllTextAsync(Path.Combine(output, "Cutover", "CutoverPlan.cs"));
        await Assert.That(cutoverEntity).Contains("public string? ReportId { get; private set; }");
        await Assert.That(cutoverEntity).Contains("string? reportId = default");
        var cutoverDb = await File.ReadAllTextAsync(Path.Combine(output, "Cutover", "CutoverDbContext.cs"));
        await Assert.That(cutoverDb).Contains("b.Property(x => x.ReportId);");
        await Assert.That(cutoverDb).DoesNotContain("b.Property(x => x.ReportId).IsRequired()");
        var projectionEntity = await File.ReadAllTextAsync(Path.Combine(output, "Projection", "ProjectionResult.cs"));
        await Assert.That(projectionEntity).Contains("public string? DraftId { get; private set; }");
        await Assert.That(projectionEntity).Contains("string? draftId = default");
        var projectionDb = await File.ReadAllTextAsync(Path.Combine(output, "Projection", "ProjectionDbContext.cs"));
        await Assert.That(projectionDb).Contains("b.Property(x => x.DraftId);");
        await Assert.That(projectionDb).DoesNotContain("b.Property(x => x.DraftId).IsRequired()");

        var harness = Path.Combine(directory, "Harness");
        Directory.CreateDirectory(harness);
        await File.WriteAllTextAsync(Path.Combine(harness, "Harness.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>disable</ImplicitUsings>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../out/Host/Host.csproj" />
                <PackageReference Include="Microsoft.EntityFrameworkCore.Sqlite" Version="11.0.0" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(harness, "Program.cs"), """
            using System;
            using System.Collections.Generic;
            using System.IO;
            using System.Linq;
            using System.Reflection;
            using System.Threading;
            using System.Threading.Tasks;
            using Authoring;
            using Cutover;
            using Decomposition;
            using Limits;
            using Microsoft.EntityFrameworkCore;
            using Parity;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Generated.Kernel;
            using Poly.Runtime;
            using Projection;
            using Realtime;

            internal static class Program {
                private sealed class Port : IStoragePort {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }

                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                private static object CreateInternal(Type type, params object?[] args) {
                    var method = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                        .Single(candidate => candidate.Name == "Create"
                            && candidate.GetParameters().Length == args.Length);
                    var result = method.Invoke(null, args)
                        ?? throw new Exception($"Create {type.Name} returned null.");
                    var resultType = result.GetType();
                    if (!(bool)resultType.GetProperty("IsSuccess")!.GetValue(result)!)
                        throw new Exception($"Create {type.Name} failed: {resultType.GetProperty("ErrorMessage")?.GetValue(result)}");
                    return resultType.GetProperty("Value")!.GetValue(result)
                        ?? throw new Exception($"Create {type.Name} returned no value.");
                }

                private static void RequireOptionalDerivedKeyCreateParameter(Type type, string keyName) {
                    var method = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                        .Single(candidate => candidate.Name == "Create");
                    var parameter = method.GetParameters().SingleOrDefault(candidate => candidate.Name == keyName)
                        ?? throw new Exception($"Create {type.Name} did not expose derived key {keyName}");
                    if (!parameter.IsOptional || !parameter.HasDefaultValue || parameter.ParameterType != typeof(string))
                        throw new Exception($"Create {type.Name} did not make the derived string key {keyName} optional");
                }

                private static async Task<int> Main() {
                    var directory = Path.Combine(Path.GetTempPath(), "polyws_uibridge_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    try {
                        RequireOptionalDerivedKeyCreateParameter(typeof(CutoverPlan), "reportId");
                        RequireOptionalDerivedKeyCreateParameter(typeof(ProjectionResult), "draftId");
                        var authoringOptions = new DbContextOptionsBuilder<AuthoringDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "authoring.sqlite")).Options;
                        var decompositionOptions = new DbContextOptionsBuilder<DecompositionDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "decomposition.sqlite")).Options;
                        var realtimeOptions = new DbContextOptionsBuilder<RealtimeDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "realtime.sqlite")).Options;
                        var projectionOptions = new DbContextOptionsBuilder<ProjectionDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "projection.sqlite")).Options;
                        var parityOptions = new DbContextOptionsBuilder<ParityDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "parity.sqlite")).Options;
                        var cutoverOptions = new DbContextOptionsBuilder<CutoverDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "cutover.sqlite")).Options;
                        var limitsAccess = new LimitsResourceLimitsAccessAdapter(
                            new DbContextOptionsBuilder<LimitsDbContext>()
                                .UseSqlite("Data Source=" + Path.Combine(directory, "limits.sqlite")).Options);

                        foreach (var ensure in new Action[] {
                            () => { using var db = new AuthoringDbContext(authoringOptions); db.Database.EnsureCreated(); },
                            () => { using var db = new DecompositionDbContext(decompositionOptions); db.Database.EnsureCreated(); },
                            () => { using var db = new RealtimeDbContext(realtimeOptions); db.Database.EnsureCreated(); },
                            () => { using var db = new ProjectionDbContext(projectionOptions); db.Database.EnsureCreated(); },
                            () => { using var db = new ParityDbContext(parityOptions); db.Database.EnsureCreated(); },
                            () => { using var db = new CutoverDbContext(cutoverOptions); db.Database.EnsureCreated(); },
                        }) {
                            ensure();
                        }

                        // Flow 1: Authoring Proposal.Accept -> Decomposition/Realtime stateless handlers
                        // with independently prefixed producer ids and no consumer rows.
                        var now = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
                        var tenant = (Tenant)CreateInternal(typeof(Tenant), "tenant");
                        var project = (Project)CreateInternal(typeof(Project), "project", tenant);
                        var document = (Document)CreateInternal(typeof(Document), "demo", "domain Demo\n", now, ActorKind.Human, "author", project);
                        var proposal = (Proposal)CreateInternal(typeof(Proposal), 1L, OperationKind.Replace, "payload", ActorKind.Human, "author", document, "rationale", false);
                        var proposalId = proposal.Id;
                        if (!proposalId.StartsWith("prop_", StringComparison.Ordinal))
                            return Fail("proposal id did not use producer prefix: " + proposalId);
                        using (var db = new AuthoringDbContext(authoringOptions)) {
                            db.Set<Tenant>().Add(tenant);
                            db.Set<Project>().Add(project);
                            db.Set<Document>().Add(document);
                            db.Set<Proposal>().Add(proposal);
                            db.SaveChanges();
                        }
                        var decompAcceptBridge = new DecompositionObserveProposalAcceptedEventHandler();
                        var realtimeAcceptBridge = new RealtimeObserveProposalAcceptedEventHandler();
                        var acceptDispatcher = new AuthoringProposalAcceptedEventDispatcher {
                            DecompositionObserveProposalAcceptedHandler = decompAcceptBridge.Handle,
                            RealtimeObserveProposalAcceptedHandler = realtimeAcceptBridge.Handle,
                        };
                        using (var db = new AuthoringDbContext(authoringOptions)) {
                            var stored = db.Set<Proposal>()
                                .Include(candidate => candidate.Document)
                                .Single(candidate => candidate.Id == proposalId);
                            var accepted = stored.Accept(ActorKind.Human, "reviewer", now, acceptDispatcher);
                            if (!accepted.IsSuccess)
                                return Fail("proposal accept failed: " + accepted.ErrorMessage);
                            db.SaveChanges();
                        }
                        using (var verify = new AuthoringDbContext(authoringOptions)) {
                            if (verify.Set<Proposal>().Single(candidate => candidate.Id == proposalId).CurrentStage != ProposalStage.Accepted)
                                return Fail("accepted proposal stage was not persisted");
                        }
                        using (var verify = new DecompositionDbContext(decompositionOptions)) {
                            if (verify.Set<DecompositionWorkspace>().Count() != 0)
                                return Fail("stateless Decomposition handler created a consumer row");
                        }
                        using (var verify = new RealtimeDbContext(realtimeOptions)) {
                            if (verify.Set<DocumentFeed>().Count() != 0)
                                return Fail("stateless Realtime handler created a consumer row");
                        }

                        // Flow 3 setup: create the ParityReport first so its generated parityId
                        // seeds multiple CutoverPlan rows through the direct relationship's derived
                        // stored reportId key. Exactly one row is related to the report; the others are unrelated.
                        const string matchingRevision = "doc_rev";
                        var cutoverBridge = new CutoverObserveParityCompletedEventHandler(cutoverOptions);
                        var parityDispatcher = new ParityCompletedEventDispatcher {
                            CutoverObserveParityCompletedHandler = cutoverBridge.Handle,
                        };
                        string parityId;
                        using (var db = new ParityDbContext(parityOptions)) {
                            var actions = new ParityReportActions(db, parityDispatcher);
                            var created = await actions.CreateAsync(matchingRevision, CancellationToken.None);
                            if (!created.IsSuccess)
                                return Fail("parity report create failed: " + created.ErrorMessage);
                            parityId = created.Value.Id;
                            if (!parityId.StartsWith("parity_", StringComparison.Ordinal))
                                return Fail("parity id did not use producer prefix: " + parityId);
                        }
                        var cutoverRevisions = new[] { matchingRevision, "other_rev", "third_rev" };
                        var cutoverReportIds = new[] { parityId, "parity_other_a", "parity_other_b" };
                        var cutoverIds = new List<string>();
                        using (var db = new CutoverDbContext(cutoverOptions)) {
                            for (var index = 0; index < cutoverRevisions.Length; index++) {
                                var plan = Must(CutoverPlan.Create(
                                    documentRevision: cutoverRevisions[index],
                                    reportId: cutoverReportIds[index]));
                                if (!plan.Id.StartsWith("cutover_", StringComparison.Ordinal)
                                    || plan.Id == parityId
                                    || cutoverIds.Contains(plan.Id, StringComparer.Ordinal))
                                    return Fail("cutover id did not use an independent consumer prefix: " + plan.Id);
                                cutoverIds.Add(plan.Id);
                                db.Set<CutoverPlan>().Add(plan);
                            }
                            db.SaveChanges();
                        }
                        string matchingCutoverId;
                        using (var verify = new CutoverDbContext(cutoverOptions)) {
                            var plans = verify.Set<CutoverPlan>().ToList();
                            if (plans.Count != cutoverRevisions.Length
                                || !plans.Select(plan => plan.Id).OrderBy(id => id, StringComparer.Ordinal)
                                    .SequenceEqual(cutoverIds.OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal)
                                || plans.Select(plan => plan.DocumentRevision).Distinct(StringComparer.Ordinal).Count() != cutoverRevisions.Length
                                || plans.Select(plan => plan.ReportId).Distinct(StringComparer.Ordinal).Count() != cutoverReportIds.Length
                                || !plans.Select(plan => plan.ReportId).OrderBy(id => id, StringComparer.Ordinal)
                                    .SequenceEqual(cutoverReportIds.OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal))
                                return Fail("seeded CutoverPlan rows did not persist with distinct ids, revisions and report ids");
                            matchingCutoverId = plans.Single(plan => plan.ReportId == parityId).Id;
                            if (plans.Count(plan => plan.ReportId == parityId) != 1)
                                return Fail("seeded CutoverPlan rows did not have exactly one related row");
                            if (plans.Any(plan => plan.ParityLinked))
                                return Fail("seeded CutoverPlan rows were already parityLinked");
                        }

                        // Flow 2 setup: create the DecompositionWorkspace/Analyze first to get the
                        // generated runId, then seed multiple ProjectionResult rows of the same consumer
                        // entity with distinct ids and exactly one related through draftId == runId.
                        const string draftDomain = "demo";
                        string runId;
                        using (var db = new DecompositionDbContext(decompositionOptions)) {
                            var workspace = await new DecompositionWorkspaceActions(db, limitsAccess).CreateAsync(CancellationToken.None);
                            if (!workspace.IsSuccess)
                                return Fail("decomposition workspace create failed: " + workspace.ErrorMessage);
                            var analyzed = await new DecompositionWorkspaceActions(db, limitsAccess).AnalyzeAsync(
                                workspace.Value.Id, draftDomain, 1, CancellationToken.None);
                            if (!analyzed.IsSuccess)
                                return Fail("decomposition analyze failed: " + analyzed.ErrorMessage);
                            runId = analyzed.Value.Id;
                            if (!runId.StartsWith("drun_", StringComparison.Ordinal)
                                || runId == parityId
                                || cutoverIds.Contains(runId, StringComparer.Ordinal))
                                return Fail("producer/consumer ids were not independently prefixed");
                        }
                        var projectionDomains = new[] { draftDomain, "other_domain", "third_domain" };
                        var projectionDraftIds = new[] { runId, "drun_other_a", "drun_other_b" };
                        var projectionIds = new List<string>();
                        using (var db = new ProjectionDbContext(projectionOptions)) {
                            for (var index = 0; index < projectionDomains.Length; index++) {
                                var result = Must(ProjectionResult.Create(
                                    1,
                                    domainName: projectionDomains[index],
                                    draftId: projectionDraftIds[index]));
                                if (!result.Id.StartsWith("proj_", StringComparison.Ordinal)
                                    || result.Id == runId
                                    || result.Id == parityId
                                    || projectionIds.Contains(result.Id, StringComparer.Ordinal))
                                    return Fail("projection id did not use an independent consumer prefix: " + result.Id);
                                projectionIds.Add(result.Id);
                                db.Set<ProjectionResult>().Add(result);
                            }
                            var unlinkedProjection = Must(ProjectionResult.Create(1, domainName: "unlinked_domain"));
                            if (!unlinkedProjection.Id.StartsWith("proj_", StringComparison.Ordinal)
                                || projectionIds.Contains(unlinkedProjection.Id, StringComparer.Ordinal))
                                return Fail("unlinked projection id did not use an independent consumer prefix: " + unlinkedProjection.Id);
                            projectionIds.Add(unlinkedProjection.Id);
                            db.Set<ProjectionResult>().Add(unlinkedProjection);
                            db.SaveChanges();
                        }
                        string matchingProjectionId;
                        using (var verify = new ProjectionDbContext(projectionOptions)) {
                            var results = verify.Set<ProjectionResult>().ToList();
                            if (results.Count != projectionDomains.Length + 1
                                || !results.Select(result => result.Id).OrderBy(id => id, StringComparer.Ordinal)
                                    .SequenceEqual(projectionIds.OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal)
                                || results.Where(result => result.DraftId is not null).Select(result => result.DomainName).Distinct(StringComparer.Ordinal).Count() != projectionDomains.Length
                                || !results.Where(result => result.DraftId is not null).Select(result => result.DomainName).OrderBy(name => name, StringComparer.Ordinal)
                                    .SequenceEqual(projectionDomains.OrderBy(name => name, StringComparer.Ordinal), StringComparer.Ordinal)
                                || !results.Where(result => result.DraftId is not null).Select(result => result.DraftId!).OrderBy(id => id, StringComparer.Ordinal)
                                    .SequenceEqual(projectionDraftIds.OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal))
                                return Fail("seeded ProjectionResult rows did not persist with distinct ids, domains and draft ids");
                            matchingProjectionId = results.Single(result => result.DraftId == runId).Id;
                            if (results.Count(result => result.DraftId == runId) != 1)
                                return Fail("seeded ProjectionResult rows did not have exactly one related row");
                            if (results.Count(result => result.DraftId is null) != 1)
                                return Fail("seeded ProjectionResult rows did not include one unlinked row");
                            if (results.Any(result => result.DraftRecorded))
                                return Fail("seeded ProjectionResult rows were already draftRecorded");
                        }

                        // Flow 2: Decomposition PublishDraft (drun_...) -> Projection stateful handler.
                        // The consumer's direct relationship matches draftId == envelope.AggregateId,
                        // so only the related seeded ProjectionResult changes.
                        var projectionBridge = new ProjectionObserveDraftRecordedEventHandler(projectionOptions);
                        var draftDispatcher = new DecompositionDraftRecordedEventDispatcher {
                            ProjectionObserveDraftRecordedHandler = projectionBridge.Handle,
                        };
                        using (var db = new DecompositionDbContext(decompositionOptions)) {
                            var actions = new DecompositionRunActions(db, draftDispatcher);
                            var published = await actions.PublishDraftAsync(runId, 0, CancellationToken.None);
                            if (!published.IsSuccess)
                                return Fail("Projection event delivery failed: " + published.ErrorMessage + " (" + published.Error?.Kind + ")");
                        }
                        using (var verify = new ProjectionDbContext(projectionOptions)) {
                            var results = verify.Set<ProjectionResult>().ToList();
                            if (results.Count != projectionDomains.Length + 1
                                || !results.Select(result => result.Id).OrderBy(id => id, StringComparer.Ordinal)
                                    .SequenceEqual(projectionIds.OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal)
                                || !results.Where(result => result.DraftId is not null).Select(result => result.DomainName).OrderBy(name => name, StringComparer.Ordinal)
                                    .SequenceEqual(projectionDomains.OrderBy(name => name, StringComparer.Ordinal), StringComparer.Ordinal)
                                || !results.Where(result => result.DraftId is not null).Select(result => result.DraftId!).OrderBy(id => id, StringComparer.Ordinal)
                                    .SequenceEqual(projectionDraftIds.OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal)
                                || results.Any(result => result.Revision != 1 || result.Success || result.HasDdl))
                                return Fail("Projection event changed the seeded row count, ids, domains, draft ids or unrelated fields");
                            foreach (var row in results) {
                                var shouldMatch = row.Id == matchingProjectionId;
                                if (row.DraftRecorded != shouldMatch)
                                    return Fail($"Projection event set draftRecorded={row.DraftRecorded} on {row.DomainName} ({row.Id}); expected {shouldMatch}");
                            }
                            var unlinked = results.Single(result => result.DraftId is null);
                            if (unlinked.DraftRecorded)
                                return Fail("Projection event updated the unlinked row with a null derived key");
                        }
                        using (var verify = new DecompositionDbContext(decompositionOptions)) {
                            if (!verify.Set<DecompositionRun>().Single(run => run.Id == runId).Published)
                                return Fail("Decomposition producer state was not persisted");
                        }
                        using (var verify = new CutoverDbContext(cutoverOptions)) {
                            var plans = verify.Set<CutoverPlan>().ToList();
                            if (plans.Count != cutoverRevisions.Length
                                || !plans.Select(plan => plan.Id).OrderBy(id => id, StringComparer.Ordinal)
                                    .SequenceEqual(cutoverIds.OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal)
                                || !plans.Select(plan => plan.DocumentRevision).OrderBy(revision => revision, StringComparer.Ordinal)
                                    .SequenceEqual(cutoverRevisions.OrderBy(revision => revision, StringComparer.Ordinal), StringComparer.Ordinal)
                                || !plans.Select(plan => plan.ReportId).OrderBy(id => id, StringComparer.Ordinal)
                                    .SequenceEqual(cutoverReportIds.OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal)
                                || plans.Any(plan => plan.ParityLinked))
                                return Fail("Projection flow mutated unrelated CutoverPlan rows");
                        }
                        using (var verify = new AuthoringDbContext(authoringOptions)) {
                            if (verify.Set<Proposal>().Count() != 1 || verify.Set<Document>().Count() != 1)
                                return Fail("Projection flow mutated unrelated Authoring rows");
                        }
                        using (var verify = new RealtimeDbContext(realtimeOptions)) {
                            if (verify.Set<DocumentFeed>().Count() != 0)
                                return Fail("Projection flow mutated unrelated Realtime rows");
                        }
                        using (var verify = new ParityDbContext(parityOptions)) {
                            var reports = verify.Set<ParityReport>().ToList();
                            if (reports.Count != 1 || reports[0].Id != parityId || reports[0].Completed)
                                return Fail("Projection flow mutated the unrelated Parity report");
                        }

                        // Flow 3: Parity Report.Complete (parity_...) -> Cutover stateful handler.
                        // The consumer's direct relationship matches reportId == envelope.AggregateId,
                        // so only the related seeded CutoverPlan flips parityLinked.
                        using (var db = new ParityDbContext(parityOptions)) {
                            var actions = new ParityReportActions(db, parityDispatcher);
                            var completed = await actions.CompleteAsync(parityId, 0, CancellationToken.None);
                            if (!completed.IsSuccess)
                                return Fail("Cutover event delivery failed: " + completed.ErrorMessage + " (" + completed.Error?.Kind + ")");
                        }
                        using (var verify = new CutoverDbContext(cutoverOptions)) {
                            var plans = verify.Set<CutoverPlan>().ToList();
                            if (plans.Count != cutoverRevisions.Length
                                || !plans.Select(plan => plan.Id).OrderBy(id => id, StringComparer.Ordinal)
                                    .SequenceEqual(cutoverIds.OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal)
                                || !plans.Select(plan => plan.DocumentRevision).OrderBy(revision => revision, StringComparer.Ordinal)
                                    .SequenceEqual(cutoverRevisions.OrderBy(revision => revision, StringComparer.Ordinal), StringComparer.Ordinal)
                                || !plans.Select(plan => plan.ReportId).OrderBy(id => id, StringComparer.Ordinal)
                                    .SequenceEqual(cutoverReportIds.OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal))
                                return Fail("Cutover event changed the seeded plan count, ids, revisions or report ids");
                            foreach (var row in plans) {
                                var shouldMatch = row.Id == matchingCutoverId;
                                if (row.ParityLinked != shouldMatch)
                                    return Fail($"Cutover event set parityLinked={row.ParityLinked} on {row.DocumentRevision} ({row.Id}); expected {shouldMatch}");
                            }
                        }
                        using (var verify = new ParityDbContext(parityOptions)) {
                            var reports = verify.Set<ParityReport>().ToList();
                            if (reports.Count != 1 || reports[0].Id != parityId || !reports[0].Completed)
                                return Fail("Parity producer state was not persisted");
                        }
                        using (var verify = new ProjectionDbContext(projectionOptions)) {
                            var results = verify.Set<ProjectionResult>().ToList();
                            if (results.Count != projectionDomains.Length + 1
                                || results.Count(result => result.DraftRecorded) != 1
                                || results.Single(result => result.DraftRecorded).Id != matchingProjectionId)
                                return Fail("Cutover flow mutated an unrelated ProjectionResult row");
                        }
                        using (var verify = new AuthoringDbContext(authoringOptions)) {
                            if (verify.Set<Proposal>().Single().CurrentStage != ProposalStage.Accepted)
                                return Fail("Cutover flow mutated unrelated Authoring rows");
                        }
                        using (var verify = new DecompositionDbContext(decompositionOptions)) {
                            if (!verify.Set<DecompositionRun>().Single(run => run.Id == runId).Published)
                                return Fail("Cutover flow mutated unrelated Decomposition rows");
                        }
                        using (var verify = new RealtimeDbContext(realtimeOptions)) {
                            if (verify.Set<DocumentFeed>().Count() != 0)
                                return Fail("Cutover flow mutated unrelated Realtime rows");
                        }
                        // Flow 4: flow 1 already covered both Authoring Proposal.Accept stateless consumers
                        // (Decomposition and Realtime) with no consumer rows; re-check no extra workspace
                        // row was created beyond flow 2's one and Realtime still has none.
                        using (var verify = new DecompositionDbContext(decompositionOptions)) {
                            if (verify.Set<DecompositionWorkspace>().Count() != 1)
                                return Fail("Decomposition stateless handler created a consumer row");
                        }
                        using (var verify = new RealtimeDbContext(realtimeOptions)) {
                            if (verify.Set<DocumentFeed>().Count() != 0)
                                return Fail("Realtime stateless handler created a consumer row");
                        }
                        Console.WriteLine("ok");
                        return 0;
                    }
                    finally {
                        if (Directory.Exists(directory))
                            Directory.Delete(directory, recursive: true);
                    }
                }

                private static int Fail(string message) {
                    Console.Error.WriteLine(message);
                    return 1;
                }
            }
            """);

        var run = await PolyProcess.RunAsync(new ChildSpec("run",
            ["--project", Path.Combine(harness, "Harness.csproj"), "-nodeReuse:false", "--property:UseSharedCompilation=false"]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stdout + run.Stderr);
        await Assert.That(run.Stdout.Trim()).IsEqualTo("ok");
    }
}
