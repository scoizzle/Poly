using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// The generated Host bridges for the reference ui-backend workspace deliver the active
/// cross-domain flows with independently generated prefixed ids: the Projection subscription
/// receives Decomposition PublishDraft statefully through the direct run relationship, and Cutover
/// confirms container proof by directly calling ParityReport.CheckContainerReady.
/// </summary>
[NotInParallel("ChildProcessSlots")]
public class UiBackendHostEventBridgeIntegrationTests {
    [Test]
    [Timeout(600_000)]
    public async Task UiBackend_GeneratedHostBridges_DeliverSubscriptionAndDirectCallWithIndependentPrefixes(CancellationToken cancellationToken) {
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
        await Assert.That(cutoverEntity).Contains("public bool ContainerVerified { get; private set; }");
        await Assert.That(cutoverEntity).DoesNotContain("ReportId");
        await Assert.That(cutoverEntity).Contains("ConfirmContainer(string subjectText, ParityReportRef parityReport, IParityReportAccess parityReportAccess, CancellationToken ct = default)");
        var cutoverDb = await File.ReadAllTextAsync(Path.Combine(output, "Cutover", "CutoverDbContext.cs"));
        await Assert.That(cutoverDb).Contains("b.Property(x => x.ContainerVerified)");
        await Assert.That(cutoverDb).DoesNotContain("ReportId");
        var projectionEntity = await File.ReadAllTextAsync(Path.Combine(output, "Projection", "ProjectionResult.cs"));
        await Assert.That(projectionEntity).Contains("public string? RunId { get; private set; }");
        await Assert.That(projectionEntity).DoesNotContain("DraftId");
        var projectionDb = await File.ReadAllTextAsync(Path.Combine(output, "Projection", "ProjectionDbContext.cs"));
        await Assert.That(projectionDb).Contains("b.Property(x => x.RunId);");
        await Assert.That(projectionDb).DoesNotContain("b.Property(x => x.RunId).IsRequired()");
        var integration = await File.ReadAllTextAsync(Path.Combine(output, "Host", "WorkspaceIntegration.cs"));
        await Assert.That(integration).Contains("Isub_Projection_ProjectionResult_run_action_PublishDraftSubscriberAdapter");
        await Assert.That(integration).Contains("ParityReportAccessAdapter");
        var workspaceHost = await File.ReadAllTextAsync(Path.Combine(output, "Host", "WorkspaceHost.cs"));
        await Assert.That(workspaceHost).DoesNotContain("EventDispatcher");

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
            using System.Threading;
            using System.Threading.Tasks;
            using Cutover;
            using Decomposition;
            using Limits;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Parity;
            using Poly.Generated.Host;
            using Poly.Generated.Parity;
            using Poly.Runtime;
            using Projection;

            internal static class Program {
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                private static void ExecuteScript(SqliteConnection connection, string script) {
                    using var command = connection.CreateCommand();
                    command.CommandText = script;
                    command.ExecuteNonQuery();
                }

                private static async Task<int> Main() {
                    var directory = Path.Combine(Path.GetTempPath(), "polyws_uibridge_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    try {
                        using var sharedConnection = new SqliteConnection("Data Source=" + Path.Combine(directory, "shared.sqlite"));
                        sharedConnection.Open();
                        var decompositionOptions = new DbContextOptionsBuilder<DecompositionDbContext>().UseSqlite(sharedConnection).Options;
                        var projectionOptions = new DbContextOptionsBuilder<ProjectionDbContext>().UseSqlite(sharedConnection).Options;
                        var parityOptions = new DbContextOptionsBuilder<ParityDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "parity.sqlite")).Options;
                        var cutoverOptions = new DbContextOptionsBuilder<CutoverDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "cutover.sqlite")).Options;
                        var limitsOptions = new DbContextOptionsBuilder<LimitsDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "limits.sqlite")).Options;
                        using (var db = new DecompositionDbContext(decompositionOptions))
                            ExecuteScript(sharedConnection, db.Database.GenerateCreateScript());
                        using (var db = new ProjectionDbContext(projectionOptions))
                            ExecuteScript(sharedConnection, db.Database.GenerateCreateScript());
                        using (var db = new ParityDbContext(parityOptions))
                            db.Database.EnsureCreated();
                        using (var db = new CutoverDbContext(cutoverOptions))
                            db.Database.EnsureCreated();

                        var limitsAccess = new LimitsResourceLimitsAccessAdapter(limitsOptions);

                        // Seed a DecompositionRun through the generated workspace actions.
                        string runId;
                        using (var db = new DecompositionDbContext(decompositionOptions)) {
                            var workspace = await new DecompositionWorkspaceActions(db, limitsAccess).CreateAsync(CancellationToken.None);
                            if (!workspace.IsSuccess)
                                return Fail("decomposition workspace create failed: " + workspace.ErrorMessage);
                            var workspaceId = workspace.Value.Id;
                            var analyzed = await new DecompositionWorkspaceActions(db, limitsAccess).AnalyzeAsync(
                                workspaceId, "demo", 1, CancellationToken.None);
                            if (!analyzed.IsSuccess)
                                return Fail("decomposition analyze failed: " + analyzed.ErrorMessage);
                            runId = analyzed.Value.Id;
                            if (!runId.StartsWith("drun_", StringComparison.Ordinal))
                                return Fail("decomposition run id did not use producer prefix: " + runId);
                        }

                        // Seed ProjectionResult rows: three related to distinct runs and one unlinked.
                        var projectionDomains = new[] { "demo", "other_domain", "third_domain" };
                        var projectionRunIds = new[] { runId, "drun_other_a", "drun_other_b" };
                        var projectionIds = new List<string>();
                        using (var db = new ProjectionDbContext(projectionOptions)) {
                            for (var index = 0; index < projectionDomains.Length; index++) {
                                var result = Must(ProjectionResult.Create(
                                    1,
                                    domainName: projectionDomains[index],
                                    runId: projectionRunIds[index]));
                                if (!result.Id.StartsWith("proj_", StringComparison.Ordinal)
                                    || result.Id == runId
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
                                || !results.Where(result => result.RunId is not null).Select(result => result.DomainName).OrderBy(name => name, StringComparer.Ordinal)
                                    .SequenceEqual(projectionDomains.OrderBy(name => name, StringComparer.Ordinal), StringComparer.Ordinal)
                                || !results.Where(result => result.RunId is not null).Select(result => result.RunId!).OrderBy(id => id, StringComparer.Ordinal)
                                    .SequenceEqual(projectionRunIds.OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal))
                                return Fail("seeded ProjectionResult rows did not persist with distinct ids, domains and run ids");
                            matchingProjectionId = results.Single(result => result.RunId == runId).Id;
                            if (results.Count(result => result.RunId == runId) != 1)
                                return Fail("seeded ProjectionResult rows did not have exactly one related row");
                            if (results.Count(result => result.RunId is null) != 1)
                                return Fail("seeded ProjectionResult rows did not include one unlinked row");
                            if (results.Any(result => result.DraftRecorded))
                                return Fail("seeded ProjectionResult rows were already draftRecorded");
                        }

                        // Flow 1: Decomposition Run.PublishDraft -> Projection subscription adapter.
                        var projectionSubscription = new Isub_Projection_ProjectionResult_run_action_PublishDraftSubscriberAdapter(projectionOptions);
                        using (var db = new DecompositionDbContext(decompositionOptions)) {
                            var actions = new DecompositionRunActions(db, projectionSubscription);
                            var published = await actions.PublishDraftAsync(runId, 0, CancellationToken.None);
                            if (!published.IsSuccess)
                                return Fail("Projection subscription delivery failed: " + published.ErrorMessage + " (" + published.Error?.Kind + ")");
                        }
                        using (var verify = new ProjectionDbContext(projectionOptions)) {
                            var results = verify.Set<ProjectionResult>().ToList();
                            if (results.Count != projectionDomains.Length + 1
                                || !results.Select(result => result.Id).OrderBy(id => id, StringComparer.Ordinal)
                                    .SequenceEqual(projectionIds.OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal)
                                || results.Any(result => result.Revision != 1 || result.Success || result.HasDdl))
                                return Fail("Projection subscription changed the seeded row count, ids or unrelated fields");
                            foreach (var row in results) {
                                var shouldMatch = row.Id == matchingProjectionId;
                                if (row.DraftRecorded != shouldMatch)
                                    return Fail($"Projection subscription set draftRecorded={row.DraftRecorded} on {row.DomainName} ({row.Id}); expected {shouldMatch}");
                            }
                            var unlinked = results.Single(result => result.RunId is null);
                            if (unlinked.DraftRecorded)
                                return Fail("Projection subscription updated the unlinked row with a null derived key");
                        }
                        using (var verify = new DecompositionDbContext(decompositionOptions)) {
                            if (!verify.Set<DecompositionRun>().Single(run => run.Id == runId).Published)
                                return Fail("Decomposition producer state was not persisted");
                        }

                        // Flow 2: Cutover direct call into ParityReport.CheckContainerReady.
                        string parityId;
                        using (var db = new ParityDbContext(parityOptions)) {
                            var actions = new ParityReportActions(db);
                            var created = await actions.CreateAsync("doc_rev", CancellationToken.None);
                            if (!created.IsSuccess)
                                return Fail("parity report create failed: " + created.ErrorMessage);
                            parityId = created.Value.Id;
                            if (!parityId.StartsWith("parity_", StringComparison.Ordinal))
                                return Fail("parity id did not use owner prefix: " + parityId);
                            var pinned = await actions.PinContainerAsync(parityId, "image", "tag", "image-id", CancellationToken.None);
                            if (!pinned.IsSuccess)
                                return Fail("parity container pin failed: " + pinned.ErrorMessage);
                            var completed = await actions.CompleteAsync(parityId, 0, CancellationToken.None);
                            if (!completed.IsSuccess)
                                return Fail("parity complete failed: " + completed.ErrorMessage);
                        }
                        string planId;
                        var parityAccess = new ParityReportAccessAdapter(parityOptions);
                        using (var db = new CutoverDbContext(cutoverOptions)) {
                            var actions = new CutoverPlanActions(db, parityAccess);
                            var created = await actions.CreateAsync("doc_rev", CancellationToken.None);
                            if (!created.IsSuccess)
                                return Fail("cutover plan create failed: " + created.ErrorMessage);
                            planId = created.Value.Id;
                            if (!planId.StartsWith("cutover_", StringComparison.Ordinal)
                                || planId == parityId)
                                return Fail("cutover id did not use an independent consumer prefix: " + planId);
                            var confirmed = await actions.ConfirmContainerAsync(
                                planId, "schema", new ParityReportRef { Id = parityId }, CancellationToken.None);
                            if (!confirmed.IsSuccess)
                                return Fail("Cutover direct call failed: " + confirmed.ErrorMessage + " (" + confirmed.Error?.Kind + ")");
                        }
                        using (var verify = new CutoverDbContext(cutoverOptions)) {
                            var plan = verify.Set<CutoverPlan>().Single(row => row.Id == planId);
                            if (!plan.ParityLinked || !plan.ContainerVerified)
                                return Fail("Cutover direct call did not persist parityLinked and containerVerified");
                        }
                        using (var verify = new ParityDbContext(parityOptions)) {
                            var report = verify.Set<ParityReport>().Single(row => row.Id == parityId);
                            if (!report.Completed || !report.UsesContainer)
                                return Fail("Cutover direct call mutated unrelated Parity report state");
                        }
                        using (var verify = new ProjectionDbContext(projectionOptions)) {
                            if (verify.Set<ProjectionResult>().Count(result => result.DraftRecorded) != 1)
                                return Fail("Cutover flow mutated unrelated ProjectionResult rows");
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
