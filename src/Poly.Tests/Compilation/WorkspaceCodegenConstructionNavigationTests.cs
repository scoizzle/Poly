using System.Reflection;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// #1649: workspace construction-invariant policies may read constructor-supplied to-one
/// references, the generated Create factory enforces them before attaching peers, the
/// simulator agrees, and an unsupported construction-invariant shape fails closed at analysis.
/// </summary>
public sealed class WorkspaceCodegenConstructionNavigationTests {
    private const string Fixture = """
        domain NavigationPolicies

        SubscriptionStatus: enum { Active, Ended }

        CutoverPlan: entity key(Id) {
          Id: Text unique prefixed("plan_")
          containerVerified: Boolean default(false)
        }

        CutoverSlice: entity key(Id) {
          Id: Text unique prefixed("slice_")
          name: Text length(1, 256)
          mayMove: Boolean default(false)
          reason: Text length(0, 256) default("")
          plan: CutoverPlan

          BlockedHasReason: policy { mayMove or Length(reason) > 0 }
          ReadyHasNoReason: policy { not mayMove or Length(reason) == 0 }
          ReadyRequiresContainerProof: policy { not mayMove or plan containerVerified == true }
        }

        DeploymentProfile: entity key(Id) {
          Id: Text unique prefixed("dprof_")
          isReady: Boolean default(false)

          Ready: policy { isReady }
          NotReady: policy { not isReady }
        }

        ReadinessDecision: entity key(Id) {
          Id: Text unique prefixed("rdec_")
          ready: Boolean default(false)
          reasonCount: Number range(0,) default(0)
          profile: DeploymentProfile

          ReadyNoReasons: policy { not ready or reasonCount == 0 }
          BlockedHasReasons: policy { ready or reasonCount > 0 }
          ReadyOnlyWhenProfileReady: policy { not ready or profile Ready }
          BlockedWhenProfileNotReady: policy { ready or profile NotReady }
        }

        ProjectionResult: entity key(Id) {
          Id: Text unique prefixed("proj_")
          mappingDigest: Text length(64, 64)
        }

        MappingReview: entity key(Id) {
          Id: Text unique prefixed("mrev_")
          proposalKey: Text length(1, 128)
          digest: Text length(64, 64)
          accepted: Boolean default(false)
          noOp: Boolean default(false)
          proposedByAgent: Boolean default(false)
          decidedByHuman: Boolean default(false)
          rationalePrefixMatches: Boolean default(false)
          projection: ProjectionResult

          DigestMatches: policy { digest == projection mappingDigest }
          EffectiveReview: policy {
            accepted
            and noOp
            and proposedByAgent
            and decidedByHuman
            and rationalePrefixMatches
            and digest == projection mappingDigest
          }
        }

        PolyRun: entity key(Id) {
          Id: Text unique prefixed("run_")
          attested: Boolean default(false)
        }

        CharacterizationCase: entity key(Id) {
          Id: Text unique prefixed("case_")
          caseId: Text length(1, 128)
          hasRun: Boolean default(false)
          run: PolyRun optional
          runAttested: Boolean default(false)

          RunAttestedInStore: policy { not hasRun or not runAttested or run is null or run attested }
        }

        DocumentFeed: entity key(Id) {
          Id: Text unique prefixed("doc_")
          revision: Number range(1,) default(1)
        }

        ChangeSubscription: entity key(Id) {
          Id: Text unique prefixed("sub_")
          sinceRevision: Number range(0,) default(0)
          cursor: Number range(0,) default(0)
          status: SubscriptionStatus default(Active)
          document: DocumentFeed

          CursorOrdered: policy { cursor >= sinceRevision }
          CursorAtOrBeforeHead: policy { cursor <= document revision }
        }
        """;

    private static WorkspaceCompiler Workspace() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

    private static WorkspaceCompileResult Compile(params (string File, string Source)[] documents) {
        var compiled = Workspace().Compile(
            [.. documents.Select(document => new WorkspaceDocument(document.File, document.Source))]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Where(diagnostic => diagnostic.IsError).Select(d => $"{d.Code}: {d.Message}")));
        return compiled;
    }

    private static string FileOf(WorkspaceCompileResult compiled, string domain, string fileName) =>
        compiled.Documents.Single(unit => unit.DomainName == domain)
            .Files.Single(file => file.FileName == fileName).Source;

    private static (Assembly Assembly, Dictionary<string, string> Files) CompileWorkspaceAssembly(
        WorkspaceCompileResult compiled, string probeSource) {
        var directory = HostingTestSupport.TempDir();
        var aliasesByDomain = WorkspaceCSharpGenerator.ContractAliasesByDomain(compiled.Documents);
        var files = new List<(string FileName, string Source)>();
        var mergedAliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var unit in compiled.Documents) {
            var domainName = unit.DomainName!;
            var aliases = aliasesByDomain[domainName];
            foreach (var (name, target) in aliases)
                mergedAliases.TryAdd(name, target);
            var plan = ProjectOutput.Plan(
                unit,
                directory,
                projectReferences: null,
                workspace: new WorkspaceDomainProjection(
                    ["../Poly.Runtime/Poly.Runtime.csproj", "../Contracts/Contracts.csproj"],
                    aliases.Keys.ToHashSet(StringComparer.Ordinal),
                    aliases));
            var output = plan switch {
                ProjectOutput planned => planned,
                ProjectOutputRefusal refusal => throw new InvalidOperationException(refusal.Message),
                _ => throw new InvalidOperationException("Unexpected output plan."),
            };
            output.Write();
            foreach (var path in output.WrittenFiles.Where(path =>
                path.EndsWith(".cs", StringComparison.Ordinal)
                && !string.Equals(Path.GetFileName(path), "GlobalUsings.cs", StringComparison.Ordinal)))
                files.Add(($"{domainName}/{Path.GetFileName(path)}", File.ReadAllText(path)));
        }
        if (mergedAliases.Count > 0)
            files.Add(("GlobalUsings.cs", WorkspaceCSharpGenerator.ContractAliasSource(mergedAliases)));
        var workspace = WorkspaceOutput.Plan(compiled.Documents, directory) switch {
            WorkspaceOutput planned => planned,
            WorkspaceOutputRefusal refusal => throw new InvalidOperationException(refusal.Message),
            _ => throw new InvalidOperationException("Unexpected workspace plan."),
        };
        workspace.Write();
        foreach (var path in workspace.WrittenFiles.Where(path => path.EndsWith(".cs", StringComparison.Ordinal)))
            files.Add((Path.GetRelativePath(directory, path), File.ReadAllText(path)));
        files.Add(("Wave6Probe.cs", probeSource));
        var assembly = ExportedCSharp.CompileAndLoad(files);
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (assembly, texts);
    }

    private static string RunProbe(Assembly assembly) =>
        assembly.GetType("Wave6Probe.Probe")!.GetMethod("Run")!.Invoke(null, null) as string ?? "";

    [Test]
    public async Task NavigationReadingConstructionPolicies_EnforcedInCreate_AndSimulatorAgrees() {
        var compiled = Compile(("navigationpolicies.poly", Fixture));
        var sliceSource = FileOf(compiled, "NavigationPolicies", "CutoverSlice.cs");
        await Assert.That(sliceSource).Contains("blocked by policy 'ReadyRequiresContainerProof'");
        await Assert.That(FileOf(compiled, "NavigationPolicies", "ReadinessDecision.cs"))
            .Contains("blocked by policy 'ReadyOnlyWhenProfileReady'");
        await Assert.That(FileOf(compiled, "NavigationPolicies", "MappingReview.cs"))
            .Contains("blocked by policy 'EffectiveReview'");
        await Assert.That(FileOf(compiled, "NavigationPolicies", "CharacterizationCase.cs"))
            .Contains("blocked by policy 'RunAttestedInStore'");
        await Assert.That(FileOf(compiled, "NavigationPolicies", "ChangeSubscription.cs"))
            .Contains("blocked by policy 'CursorAtOrBeforeHead'");

        const string probe = """
            using System;
            using NavigationPolicies;
            using Poly.Runtime;

            namespace Wave6Probe;
            public static class Probe
            {
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value! : throw new Exception(result.ErrorMessage);

                private static string ExpectFailure<T>(DomainResult<T> result, string policy, string path)
                {
                    if (result.IsSuccess)
                        return $"expected {policy} failure";
                    if (result.Error?.Kind != DomainFailureKind.Policy
                        || result.Error.Guard != policy
                        || result.Error.ElementPath != path)
                        return $"{policy}: kind={result.Error?.Kind} guard={result.Error?.Guard} path={result.Error?.ElementPath}";
                    return "";
                }

                public static string Run()
                {
                    var verified = Must(CutoverPlan.Create(containerVerified: true));
                    var unverified = Must(CutoverPlan.Create(containerVerified: false));
                    var badSlice = CutoverSlice.Create(name: "s", plan: unverified, mayMove: true, reason: "");
                    var sliceFailure = ExpectFailure(badSlice, "ReadyRequiresContainerProof", "CutoverSlice.Create");
                    if (sliceFailure.Length > 0) return sliceFailure;
                    var goodSlice = Must(CutoverSlice.Create(name: "s", plan: verified, mayMove: true, reason: ""));
                    if (!ReferenceEquals(goodSlice.Plan, verified))
                        return "constructor-supplied plan reference was not preserved";

                    var readyProfile = Must(DeploymentProfile.Create(isReady: true));
                    var blockedProfile = Must(DeploymentProfile.Create(isReady: false));
                    var early = ReadinessDecision.Create(profile: blockedProfile, ready: true, reasonCount: 0);
                    var earlyFailure = ExpectFailure(early, "ReadyOnlyWhenProfileReady", "ReadinessDecision.Create");
                    if (earlyFailure.Length > 0) return earlyFailure;
                    var unblocked = ReadinessDecision.Create(profile: readyProfile, ready: false, reasonCount: 1);
                    var unblockedFailure = ExpectFailure(unblocked, "BlockedWhenProfileNotReady", "ReadinessDecision.Create");
                    if (unblockedFailure.Length > 0) return unblockedFailure;
                    _ = Must(ReadinessDecision.Create(profile: readyProfile, ready: true, reasonCount: 0));
                    _ = Must(ReadinessDecision.Create(profile: blockedProfile, ready: false, reasonCount: 1));

                    var digest = new string('a', 64);
                    var otherDigest = new string('b', 64);
                    var projection = Must(ProjectionResult.Create(mappingDigest: digest));
                    var mismatched = MappingReview.Create(proposalKey: "p1", digest: otherDigest, projection: projection);
                    var mismatchFailure = ExpectFailure(mismatched, "DigestMatches", "MappingReview.Create");
                    if (mismatchFailure.Length > 0) return mismatchFailure;
                    var ineffective = MappingReview.Create(proposalKey: "p2", digest: digest, projection: projection);
                    var effectiveFailure = ExpectFailure(ineffective, "EffectiveReview", "MappingReview.Create");
                    if (effectiveFailure.Length > 0) return effectiveFailure;
                    _ = Must(MappingReview.Create(
                        proposalKey: "p3", digest: digest, projection: projection,
                        accepted: true, noOp: true, proposedByAgent: true, decidedByHuman: true,
                        rationalePrefixMatches: true));

                    var unattested = Must(PolyRun.Create(attested: false));
                    var attested = Must(PolyRun.Create(attested: true));
                    var unattestedCase = CharacterizationCase.Create(
                        caseId: "c1", hasRun: true, run: unattested, runAttested: true);
                    var attestFailure = ExpectFailure(unattestedCase, "RunAttestedInStore", "CharacterizationCase.Create");
                    if (attestFailure.Length > 0) return attestFailure;
                    _ = Must(CharacterizationCase.Create(
                        caseId: "c2", hasRun: true, run: attested, runAttested: true));
                    _ = Must(CharacterizationCase.Create(
                        caseId: "c3", hasRun: true, run: unattested, runAttested: false));
                    _ = Must(CharacterizationCase.Create(caseId: "c4", hasRun: true, runAttested: true));

                    var feed = Must(DocumentFeed.Create(revision: 3));
                    var ahead = ChangeSubscription.Create(document: feed, sinceRevision: 2, cursor: 4);
                    var cursorFailure = ExpectFailure(ahead, "CursorAtOrBeforeHead", "ChangeSubscription.Create");
                    if (cursorFailure.Length > 0) return cursorFailure;
                    var goodSubscription = Must(ChangeSubscription.Create(
                        document: feed, sinceRevision: 2, cursor: 3, status: SubscriptionStatus.Active));
                    if (!ReferenceEquals(goodSubscription.Document, feed) || goodSubscription.Cursor != 3)
                        return "subscription constructor fields were not preserved";
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");

        var simulator = new WorkspaceSimulator(compiled);
        var plan = simulator.Create("navigationpolicies", "CutoverPlan", new Dictionary<string, object?> {
            ["containerVerified"] = false,
        });
        await Assert.That(plan.Succeeded).IsTrue().Because(plan.Message ?? "");
        var refusedSlice = simulator.Create("navigationpolicies", "CutoverSlice", new Dictionary<string, object?> {
            ["name"] = "s",
            ["plan"] = plan.InstanceId!,
            ["mayMove"] = true,
            ["reason"] = "",
        });
        await Assert.That(refusedSlice.Succeeded).IsFalse();
        await Assert.That(refusedSlice.Failure?.Kind)
            .IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Policy);
        await Assert.That(refusedSlice.Failure?.Guard).IsEqualTo("ReadyRequiresContainerProof");
        await Assert.That(refusedSlice.Failure?.ElementPath).IsEqualTo("CutoverSlice.Create");

        var verifiedPlan = simulator.Create("navigationpolicies", "CutoverPlan", new Dictionary<string, object?> {
            ["containerVerified"] = true,
        });
        await Assert.That(verifiedPlan.Succeeded).IsTrue().Because(verifiedPlan.Message ?? "");
        var acceptedSlice = simulator.Create("navigationpolicies", "CutoverSlice", new Dictionary<string, object?> {
            ["name"] = "s",
            ["plan"] = verifiedPlan.InstanceId!,
            ["mayMove"] = true,
            ["reason"] = "",
        });
        await Assert.That(acceptedSlice.Succeeded).IsTrue().Because(acceptedSlice.Message ?? "");

        var feedStep = simulator.Create("navigationpolicies", "DocumentFeed", new Dictionary<string, object?> {
            ["revision"] = 3L,
        });
        await Assert.That(feedStep.Succeeded).IsTrue().Because(feedStep.Message ?? "");
        var refusedSubscription = simulator.Create("navigationpolicies", "ChangeSubscription", new Dictionary<string, object?> {
            ["document"] = feedStep.InstanceId!,
            ["sinceRevision"] = 2L,
            ["cursor"] = 4L,
        });
        await Assert.That(refusedSubscription.Succeeded).IsFalse();
        await Assert.That(refusedSubscription.Failure?.Kind)
            .IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Policy);
        await Assert.That(refusedSubscription.Failure?.Guard).IsEqualTo("CursorAtOrBeforeHead");
    }

    [Test]
    public async Task LogicallyEquivalentSpellings_ClassifyTheSame() {
        var compiled = Compile(("equivalent.poly", """
            domain Equivalent

            Container: entity key(Id) {
              Id: Text unique prefixed("cont_")
              verified: Boolean default(false)
            }

            Item: entity key(Id) {
              Id: Text unique prefixed("item_")
            }

            Slice: entity key(Id) {
              Id: Text unique prefixed("sl_")
              mayMove: Boolean default(false)
              container: Container
              items: many Item

              NavigationOr: policy { not mayMove or container verified == true }
              NavigationNotAnd: policy { not (mayMove and container verified != true) }
              QuantifierOr: policy { not mayMove or count items == 0 }
              QuantifierNotAnd: policy { not (mayMove and count items > 0) }
            }
            """));
        var source = FileOf(compiled, "Equivalent", "Slice.cs");
        await Assert.That(source).Contains("blocked by policy 'NavigationOr'");
        await Assert.That(source).Contains("blocked by policy 'NavigationNotAnd'");
        await Assert.That(source).DoesNotContain("blocked by policy 'QuantifierOr'");
        await Assert.That(source).DoesNotContain("blocked by policy 'QuantifierNotAnd'");
        await Assert.That(source).Contains("public bool QuantifierOr()");
        await Assert.That(source).Contains("public bool QuantifierNotAnd()");
    }

    [Test]
    public async Task QuantifierReadingImplications_StayPredicates_WithoutDiagnostic() {
        var compiled = Compile(("quantifier.poly", """
            domain QuantifierPredicates

            Thing: entity key(Id) {
              Id: Text unique prefixed("thing_")
              done: Boolean default(false)
              items: many Item

              CleanOr: policy { not done or count items == 0 }
              CleanNotAnd: policy { not (done and count items > 0) }
            }

            Item: entity key(Id) {
              Id: Text unique prefixed("item_")
              thing: Thing
            }
            """));
        var source = FileOf(compiled, "QuantifierPredicates", "Thing.cs");
        await Assert.That(source).Contains("public bool CleanOr()");
        await Assert.That(source).Contains("public bool CleanNotAnd()");
        await Assert.That(source).DoesNotContain("blocked by policy 'CleanOr'");
        await Assert.That(source).DoesNotContain("blocked by policy 'CleanNotAnd'");
    }

    [Test]
    public async Task UnsupportedConstructionInvariantShapes_FailClosedAtAnalysis() {
        var cases = new (string Name, string Policy, string Source)[] {
            ("nested path", "Nested", """
                domain Bad

                Leaf: entity key(Id) {
                  Id: Text unique prefixed("leaf_")
                  flag: Boolean default(false)
                }

                Mid: entity key(Id) {
                  Id: Text unique prefixed("mid_")
                  leaf: Leaf
                }

                Root: entity key(Id) {
                  Id: Text unique prefixed("root_")
                  ok: Boolean default(false)
                  mid: Mid

                  Nested: policy { not ok or mid leaf flag }
                }
                """),
        };
        foreach (var (name, policyName, source) in cases) {
            var compiled = Workspace().Compile([new WorkspaceDocument("bad.poly", source)]);
            await Assert.That(compiled.Succeeded).IsFalse().Because(name);
            var diagnostic = compiled.Diagnostics.Single(d => d.Code == "DMSTR013");
            await Assert.That(diagnostic.IsError).IsTrue();
            await Assert.That(diagnostic.Placed).IsTrue();
            await Assert.That(diagnostic.Line).IsGreaterThan(0);
            await Assert.That(diagnostic.Message).Contains(policyName);
        }
    }
}
