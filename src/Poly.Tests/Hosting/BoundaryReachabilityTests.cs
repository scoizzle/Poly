using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Tests.Ingestion;
using Poly.Tests.PlSql;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Hosting;

public class BoundaryReachabilityTests {
    private const string SinkTypes = """
        namespace System.Data.Common
        {
            public class DbCommand
            {
                public string CommandText { get; set; } = "";
            }
        }
        namespace Dapper
        {
            public static class SqlMapper
            {
                public static int Execute(this System.Data.Common.DbCommand connection, string sql) => 0;
                public static System.Threading.Tasks.Task<int> ExecuteAsync(this System.Data.Common.DbCommand connection, string sql)
                    => System.Threading.Tasks.Task.FromResult(0);
            }
        }
        """;

    private static IngestResult Consumer(string body) {
        using var package = new RoslynPackage(("A.cs", SinkTypes + "\nnamespace Consumer { public class C { " + body + " } }"));
        return package.Ingest();
    }

    private static IngestResult Provider(string source) {
        using var package = new PlSqlSourcePackage(("pkg.pkb", source));
        return package.Ingest();
    }

    private static IngestResult SwallowProvider() => Provider("""
        CREATE OR REPLACE PACKAGE BODY PKG IS
          PROCEDURE PROC IS
          BEGIN
            NULL;
          EXCEPTION
            WHEN OTHERS THEN NULL;
          END;
        END PKG;
        /
        """);

    private static IngestResult RaiseProvider() => Provider("""
        CREATE OR REPLACE PACKAGE PKG IS
          PROCEDURE PROC;
        END PKG;
        /
        CREATE OR REPLACE PACKAGE BODY PKG IS
          PROCEDURE PROC IS
          BEGIN
            RAISE_APPLICATION_ERROR(-20001, 'boom');
          END;
        END PKG;
        /
        """);

    private static IngestResult CommitProvider() => Provider("""
        CREATE OR REPLACE PACKAGE BODY PKG IS
          PROCEDURE PROC IS
          BEGIN
            NULL;
          EXCEPTION
            WHEN OTHERS THEN COMMIT;
          END;
        END PKG;
        /
        """);

    private static BoundaryJoinResult Join(IngestResult consumer, params IngestResult[] providers) =>
        BoundaryJoin.Join(new BoundaryJoinRequest(consumer, providers, PlSqlBoundaryTextResolver.Instance));

    [Test]
    public async Task DbCommandText_LiteralSql_EmitsNeutralBoundaryCandidate() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = "BEGIN PKG.PROC(); END;"; } } }
            """));
        var result = package.Ingest();
        var candidate = result.BoundaryCandidates.Single();
        await Assert.That(candidate.SinkKind).IsEqualTo(BoundarySinkKind.DbCommandText);
        await Assert.That(candidate.CommandKind).IsEqualTo(BoundaryCommandKind.SqlText);
        await Assert.That(candidate.CommandText).IsEqualTo("BEGIN PKG.PROC(); END;");
        await Assert.That(candidate.Site).IsEqualTo("csharp.boundary.dbcommand-text");
        await Assert.That(candidate.Member).Contains("C.M");
        await Assert.That(candidate.ConsumerCallableId).IsNotEmpty();
        await Assert.That(candidate.Awaited).IsFalse();
        await Assert.That(candidate.Returned).IsFalse();
        await Assert.That(candidate.DiscardedTask).IsFalse();
        await Assert.That(candidate.AsyncVoidEnclosing).IsFalse();
        await Assert.That(candidate.CatchContext).IsEqualTo(BoundaryCatchContext.None);
    }

    [Test]
    public async Task DynamicCommandText_StayLedgered_NoInferredFact() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd, string sql) { cmd.CommandText = sql; } } }
            """));
        var consumer = package.Ingest();
        var candidate = consumer.BoundaryCandidates.Single();
        await Assert.That(candidate.CommandKind).IsEqualTo(BoundaryCommandKind.Dynamic);
        await Assert.That(candidate.CommandText).IsNull();
        var joined = Join(consumer, SwallowProvider());
        await Assert.That(joined.Facts).IsEmpty();
        await Assert.That(joined.Coverage.Any(static entry => entry.Code == "dynamic-text")).IsTrue();
    }

    [Test]
    public async Task DapperSink_ResolvedByTypeName_EmitsCandidateAndInference() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { using Dapper; public class C { public void M(System.Data.Common.DbCommand cmd) { cmd.Execute("BEGIN PKG.PROC(); END;"); } } }
            """));
        var consumer = package.Ingest();
        var candidate = consumer.BoundaryCandidates.Single();
        await Assert.That(candidate.SinkKind).IsEqualTo(BoundarySinkKind.DapperSql);
        await Assert.That(candidate.CommandKind).IsEqualTo(BoundaryCommandKind.SqlText);
        var provider = SwallowProvider();
        var joined = Join(consumer, provider);
        await Assert.That(joined.Facts.Single().Kind).IsEqualTo(FailurePathKind.BoundaryReachability);
        await Assert.That(joined.Facts.Single().Evidence).IsEqualTo(BoundaryEvidence.Inferred);
    }

    [Test]
    public async Task ProviderSwallow_RaisesWarning_WithKnownCrossingAndNullCondition() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = "BEGIN PKG.PROC(); END;"; } } }
            """));
        var consumer = package.Ingest();
        var provider = SwallowProvider();
        var providerFailureCount = provider.Failures.Count;
        var joined = Join(consumer, provider);
        await Assert.That(provider.Failures.Count).IsEqualTo(providerFailureCount);
        var fact = joined.Facts.Single(static item => item.Site == "csharp.boundary.provider-swallow");
        await Assert.That(fact.Kind).IsEqualTo(FailurePathKind.BoundaryReachability);
        await Assert.That(fact.Code).IsEqualTo("FLP0100");
        await Assert.That(fact.Severity).IsEqualTo(FailurePathSeverity.Warning);
        await Assert.That(fact.Propagation).IsEqualTo(FailurePropagation.Swallowed);
        await Assert.That(fact.Crossing!.CrossesCall).IsTrue();
        await Assert.That(fact.Crossing.Callee).IsEqualTo(provider.Callables.Single(static item => item.Member == "PKG.PROC").Id);
        await Assert.That(fact.Crossing.Boundary).IsEqualTo(consumer.BoundaryCandidates.Single().ConsumerCallableId);
        await Assert.That(fact.Crossing.Condition).IsNull();
        await Assert.That(fact.Traits.HasFlag(FailurePathTraits.Boundary)).IsTrue();
        await Assert.That(fact.Traits.HasFlag(FailurePathTraits.Interprocedural)).IsTrue();
        await Assert.That(fact.Evidence).IsEqualTo(BoundaryEvidence.Inferred);
        await Assert.That(fact.Provider).IsNotNull();
        await Assert.That(fact.Provider!.Member).IsEqualTo("PKG.PROC");
        await Assert.That(fact.Provider.Document).IsNotNull();
    }

    [Test]
    public async Task ProviderCommitInHandler_RaisesTransactionWarning() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = "BEGIN PKG.PROC(); END;"; } } }
            """));
        var joined = Join(package.Ingest(), CommitProvider());
        var fact = joined.Facts.Single(static item => item.Site == "csharp.boundary.provider-transaction");
        await Assert.That(fact.Severity).IsEqualTo(FailurePathSeverity.Warning);
        await Assert.That(fact.Transaction!.Action).IsEqualTo(FailureTransactionAction.Commit);
        await Assert.That(fact.Code).IsEqualTo("FLP0100");
    }

    [Test]
    public async Task ProviderMayRaise_ConsumerCatchAllSwallow_RaisesWarning() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd) {
                try { cmd.CommandText = "BEGIN PKG.PROC(); END;"; } catch { }
            } } }
            """));
        var consumer = package.Ingest();
        await Assert.That(consumer.BoundaryCandidates.Single().CatchContext).IsEqualTo(BoundaryCatchContext.Swallows);
        var joined = Join(consumer, RaiseProvider());
        var fact = joined.Facts.Single(static item => item.Site == "csharp.boundary.consumer-catch-all");
        await Assert.That(fact.Severity).IsEqualTo(FailurePathSeverity.Warning);
        await Assert.That(fact.Propagation).IsEqualTo(FailurePropagation.Swallowed);
        await Assert.That(fact.Handler!.CatchesAll).IsTrue();
        await Assert.That(fact.Crossing!.Condition).IsNull();
    }

    [Test]
    public async Task ProviderMayRaise_ConsumerRethrowOrReplacement_ClaimsNoCatchAllFact() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C {
                public void M(System.Data.Common.DbCommand cmd) {
                    try { cmd.CommandText = "BEGIN PKG.PROC(); END;"; } catch { throw; }
                }
                public void N(System.Data.Common.DbCommand cmd) {
                    try { cmd.CommandText = "BEGIN PKG.PROC(); END;"; } catch { throw new System.Exception("x"); }
                }
            } }
            """));
        var consumer = package.Ingest();
        await Assert.That(consumer.BoundaryCandidates.Select(static item => item.CatchContext))
            .IsEquivalentTo([BoundaryCatchContext.Rethrows, BoundaryCatchContext.ThrowsReplacement]);
        var joined = Join(consumer, RaiseProvider());
        await Assert.That(joined.Facts.Any(static item => item.Site == "csharp.boundary.consumer-catch-all")).IsFalse();
    }

    [Test]
    public async Task ProviderMayRaise_ConsumerAsyncVoid_RaisesHint() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C { public async void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = "BEGIN PKG.PROC(); END;"; } } }
            """));
        var consumer = package.Ingest();
        await Assert.That(consumer.BoundaryCandidates.Single().AsyncVoidEnclosing).IsTrue();
        var joined = Join(consumer, RaiseProvider());
        var fact = joined.Facts.Single(static item => item.Site == "csharp.boundary.consumer-async-void");
        await Assert.That(fact.Severity).IsEqualTo(FailurePathSeverity.Hint);
        await Assert.That(fact.Propagation).IsEqualTo(FailurePropagation.Unobserved);
    }

    [Test]
    public async Task ProviderMayRaise_ConsumerDroppedTask_RaisesHint() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { using Dapper; public class C { public void M(System.Data.Common.DbCommand cmd) { cmd.ExecuteAsync("BEGIN PKG.PROC(); END;"); } } }
            """));
        var consumer = package.Ingest();
        await Assert.That(consumer.BoundaryCandidates.Single().DiscardedTask).IsTrue();
        var joined = Join(consumer, RaiseProvider());
        var fact = joined.Facts.Single(static item => item.Site == "csharp.boundary.consumer-dropped-task");
        await Assert.That(fact.Severity).IsEqualTo(FailurePathSeverity.Hint);
        await Assert.That(fact.Propagation).IsEqualTo(FailurePropagation.Unobserved);
    }

    [Test]
    public async Task LiteralUnmapped_LeavesLedgerEntry_NoClaim() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = "BEGIN PKG.OTHER(); END;"; } } }
            """));
        var joined = Join(package.Ingest(), SwallowProvider());
        await Assert.That(joined.Facts).IsEmpty();
        await Assert.That(joined.Coverage.Any(static entry => entry.Code == "unmapped-endpoint")).IsTrue();
    }

    [Test]
    public async Task BoundaryMap_AddsEdge_WithDeclaredMapEvidence_AndValidatesEndpoints() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd, string sql) { cmd.CommandText = sql; } } }
            """));
        var consumer = package.Ingest();
        var provider = SwallowProvider();
        var map = BoundaryMap.Parse("""
            {"version":1,"edges":[{"consumer":"Consumer.C.M","provider":"PKG.PROC"}]}
            """);
        var joined = BoundaryJoin.Join(new BoundaryJoinRequest(consumer, [provider], PlSqlBoundaryTextResolver.Instance, map));
        var fact = joined.Facts.Single(static item => item.Site == "csharp.boundary.provider-swallow");
        await Assert.That(fact.Evidence).IsEqualTo(BoundaryEvidence.DeclaredMap);
        var resolved = map.Resolve(provider.Callables);
        await Assert.That(resolved.Single().Endpoint.CallableId).IsEqualTo(provider.Callables.Single(static item => item.Member == "PKG.PROC").Id);
        var invalid = BoundaryMap.Parse("""{"version":1,"edges":[{"provider":"PKG.MISSING"}]}""");
        await Assert.That(() => invalid.Resolve(provider.Callables)).Throws<BoundaryMapException>();
    }

    [Test]
    public async Task ExplicitMap_Malformed_IsRefused() {
        await Assert.That(() => BoundaryMap.Parse("not json")).Throws<BoundaryMapException>();
        await Assert.That(() => BoundaryMap.Parse("""{"version":2,"edges":[]}""")).Throws<BoundaryMapException>();
        await Assert.That(() => BoundaryMap.Parse("""{"version":1,"edges":[{"consumer":"C","extra":"x"}]}""")).Throws<BoundaryMapException>();
        await Assert.That(() => BoundaryMap.Parse("""{"version":1,"edges":[{"consumer":"C"}]}""")).Throws<BoundaryMapException>();
    }

    [Test]
    public async Task ExplicitMap_ContradictingInference_LeavesConflictAndNoDerivedFact() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = "BEGIN PKG.PROC(); END;"; } } }
            """));
        var consumer = package.Ingest();
        var provider = Provider("""
            CREATE OR REPLACE PACKAGE BODY PKG IS
              PROCEDURE PROC IS BEGIN NULL; END;
              PROCEDURE OTHER IS BEGIN NULL; EXCEPTION WHEN OTHERS THEN NULL; END;
            END PKG;
            /
            """);
        var map = BoundaryMap.Parse("""{"version":1,"edges":[{"consumer":"Consumer.C.M","provider":"PKG.OTHER"}]}""");
        var joined = BoundaryJoin.Join(new BoundaryJoinRequest(consumer, [provider], PlSqlBoundaryTextResolver.Instance, map));
        await Assert.That(joined.Facts).IsEmpty();
        await Assert.That(joined.Coverage.Any(static entry => entry.Code == "conflict")).IsTrue();
    }

    [Test]
    public async Task OracleCommandConstructorAndEntityFrameworkSink_AreResolvedByTypeName() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Oracle.ManagedDataAccess.Client
            {
                public class OracleCommand { public OracleCommand(string commandText) { } }
            }
            namespace Microsoft.EntityFrameworkCore
            {
                public static class RelationalDatabaseFacadeExtensions
                {
                    public static int ExecuteSqlRaw(this object facade, string sql) => 0;
                }
            }
            namespace Consumer { using Microsoft.EntityFrameworkCore; public class C {
                public void M() { new Oracle.ManagedDataAccess.Client.OracleCommand("BEGIN PKG.PROC(); END;"); }
                public void N(object db) { db.ExecuteSqlRaw("BEGIN PKG.PROC(); END;"); }
            } }
            """));
        var result = package.Ingest();
        var candidates = result.BoundaryCandidates;
        await Assert.That(candidates.Any(static item => item.SinkKind == BoundarySinkKind.OracleCommandConstructor)).IsTrue();
        await Assert.That(candidates.Any(static item => item.SinkKind == BoundarySinkKind.EntityFrameworkSql)).IsTrue();
        var joined = Join(result, SwallowProvider());
        await Assert.That(joined.Facts.Count(static item => item.Site == "csharp.boundary.provider-swallow")).IsEqualTo(2);
    }

    [Test]
    public async Task Resolver_ReadsBeginCallSelectAndSimpleForms_AndNeverThrowsOnMalformedText() {
        var provider = Provider("""
            CREATE OR REPLACE PACKAGE BODY PKG IS
              PROCEDURE PROC(P NUMBER) IS BEGIN NULL; END;
            END PKG;
            /
            """);
        var callables = provider.Callables;
        var resolver = PlSqlBoundaryTextResolver.Instance;
        foreach (var text in new[] {
            "BEGIN PKG.PROC(1); END;",
            "CALL PKG.PROC(1);",
            "SELECT PKG.PROC(1) FROM dual;",
            "PKG.PROC(1)",
        }) {
            var resolution = resolver.Resolve(text, callables);
            await Assert.That(resolution.Unparseable).IsFalse().Because(text);
            await Assert.That(resolution.Calls.Single().Outcome).IsEqualTo(BoundaryCallResolution.Resolved).Because(text);
        }
        var malformed = resolver.Resolve("(((", callables);
        await Assert.That(malformed.Calls.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ProviderOrder_AndRoots_AreDeterministic() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = "BEGIN PKG.PROC(); END;"; } } }
            """));
        var consumer = package.Ingest();
        var first = SwallowProvider();
        var second = Provider("""
            CREATE OR REPLACE PACKAGE BODY OTHERPKG IS
              PROCEDURE RUN IS BEGIN NULL; EXCEPTION WHEN OTHERS THEN COMMIT; END;
            END OTHERPKG;
            /
            """);
        var forward = BoundaryJoin.Join(new BoundaryJoinRequest(consumer, [first, second], PlSqlBoundaryTextResolver.Instance));
        var reverse = BoundaryJoin.Join(new BoundaryJoinRequest(consumer, [second, first], PlSqlBoundaryTextResolver.Instance));
        await Assert.That(forward.Facts.Select(static item => item.Id).ToArray()).IsEquivalentTo(reverse.Facts.Select(static item => item.Id).ToArray());
        await Assert.That(forward.Coverage.Count).IsEqualTo(reverse.Coverage.Count);
    }

    [Test]
    public async Task OverloadedProvider_FailureOfOtherOverload_IsLedgeredNotClaimed() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = "BEGIN PKG.PROC(1); END;"; } } }
            """));
        // The one-argument overload the consumer calls is clean; only the two-argument overload commits in a handler.
        var provider = Provider("""
            CREATE OR REPLACE PACKAGE BODY PKG IS
              PROCEDURE PROC(a NUMBER) IS
              BEGIN
                NULL;
              END;
              PROCEDURE PROC(a NUMBER, b NUMBER) IS
              BEGIN
                NULL;
              EXCEPTION
                WHEN OTHERS THEN COMMIT;
              END;
            END PKG;
            /
            """);
        var joined = Join(package.Ingest(), provider);
        await Assert.That(joined.Facts).IsEmpty();
        await Assert.That(joined.Coverage.Any(static entry => entry.Code == "provider-overload-unattributed")).IsTrue();
    }

    [Test]
    public async Task SameCallableInTwoProviders_IsLedgeredNotPickedByPackageOrder() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = "BEGIN PKG.PROC(); END;"; } } }
            """));
        var consumer = package.Ingest();
        var clean = Provider("""
            CREATE OR REPLACE PACKAGE BODY PKG IS
              PROCEDURE PROC IS BEGIN NULL; END;
            END PKG;
            /
            """);
        var commits = CommitProvider();
        foreach (var providers in new[] { new[] { clean, commits }, new[] { commits, clean } }) {
            var joined = Join(consumer, providers);
            await Assert.That(joined.Facts).IsEmpty();
            await Assert.That(joined.Coverage.Any(static entry => entry.Code == "provider-duplicate")).IsTrue();
        }
    }

    [Test]
    public async Task ProviderFindings_StayUnchanged_ConsumerDoesNotGainProviderFindings() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = "BEGIN PKG.PROC(); END;"; } } }
            """));
        var provider = CommitProvider();
        var before = provider.Findings.Select(static item => item.Id).ToArray();
        var joined = Join(package.Ingest(), provider);
        await Assert.That(provider.Findings.Select(static item => item.Id).ToArray()).IsEquivalentTo(before);
        await Assert.That(joined.Findings.All(static item => item.Kind == nameof(FailurePathKind.BoundaryReachability))).IsTrue();
    }

    [Test]
    public async Task PinnedProvider_AutomaticInferenceFromSyntheticConsumer_CallsPinnedProvider() {
        var loggerSpec = Path.Combine(HostingTestSupport.RepoRoot(), "src/Poly.Tests/Fixtures/PublicSources/plsql/Logger/logger.pks.txt");
        var loggerBody = Path.Combine(HostingTestSupport.RepoRoot(), "src/Poly.Tests/Fixtures/PublicSources/plsql/Logger/logger.pkb.txt");
        await Assert.That(File.Exists(loggerSpec)).IsTrue();
        await Assert.That(File.Exists(loggerBody)).IsTrue();

        using var providerPackage = new PlSqlSourcePackage(
            ("logger.pks", File.ReadAllText(loggerSpec)), ("logger.pkb", File.ReadAllText(loggerBody)));
        var provider = providerPackage.Ingest();
        await Assert.That(provider.Callables.Count).IsGreaterThan(0);
        var isNumber = provider.Callables.FirstOrDefault(static item => item.Member == "LOGGER.IS_NUMBER");
        await Assert.That(isNumber).IsNotNull();

        // The consumer is synthetic: no pinned public C# client calls this PL/SQL provider with literal SQL.
        using var consumerPackage = new RoslynPackage(("Consumer.cs", SinkTypes + """
            namespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = "BEGIN LOGGER.IS_NUMBER('x'); END;"; } } }
            """));
        var consumer = consumerPackage.Ingest();
        var inferred = BoundaryJoin.Join(new BoundaryJoinRequest(consumer, [provider], PlSqlBoundaryTextResolver.Instance));
        await Assert.That(inferred.Coverage.Any(static entry => entry.Code == "unmapped-endpoint")).IsFalse();
        var swallow = inferred.Facts.FirstOrDefault(static item => item.Site == "csharp.boundary.provider-swallow");
        await Assert.That(swallow).IsNotNull();
        await Assert.That(swallow!.Crossing!.Callee).IsEqualTo(isNumber!.Id);
    }

    [Test]
    public async Task PinnedConsumer_ExplicitMapWithNoConsumer_StaysLedgeredWithNoFacts() {
        var csharpFixture = Path.Combine(HostingTestSupport.RepoRoot(), "src/Poly.Tests/Fixtures/PublicSources/csharp/Polly/ReloadableComponent.cs.txt");
        var loggerSpec = Path.Combine(HostingTestSupport.RepoRoot(), "src/Poly.Tests/Fixtures/PublicSources/plsql/Logger/logger.pks.txt");
        var loggerBody = Path.Combine(HostingTestSupport.RepoRoot(), "src/Poly.Tests/Fixtures/PublicSources/plsql/Logger/logger.pkb.txt");
        await Assert.That(File.Exists(csharpFixture)).IsTrue();
        await Assert.That(File.Exists(loggerSpec)).IsTrue();
        await Assert.That(File.Exists(loggerBody)).IsTrue();

        using var providerPackage = new PlSqlSourcePackage(
            ("logger.pks", File.ReadAllText(loggerSpec)), ("logger.pkb", File.ReadAllText(loggerBody)));
        var provider = providerPackage.Ingest();
        var isNumber = provider.Callables.Single(static item => item.Member == "LOGGER.IS_NUMBER");

        // The pinned C# consumer has no literal SQL calling a provider package; an explicit map with no consumer
        // stays honestly ledgered and derives no fact.
        using var pinnedConsumerPackage = new RoslynPackage(("ReloadableComponent.cs", File.ReadAllText(csharpFixture)));
        var pinnedConsumer = pinnedConsumerPackage.Ingest(references: RoslynPackage.Platform);
        var map = BoundaryMap.Parse($$"""{"version":1,"edges":[{"providerCallableId":"{{isNumber.Id}}"}]}""");
        var pinnedJoin = BoundaryJoin.Join(new BoundaryJoinRequest(pinnedConsumer, [provider], PlSqlBoundaryTextResolver.Instance, map));
        await Assert.That(pinnedJoin.Coverage.Any(static entry => entry.Code == "map-no-consumer")).IsTrue();
        await Assert.That(pinnedJoin.Facts).IsEmpty();
    }

    // ── S8 review regressions ──

    [Test]
    public async Task SinkInCatchBody_IsNotAttributedToThatCatch_OuterCatchStillApplies() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C {
                public void M(System.Data.Common.DbCommand cmd) {
                    try { cmd.CommandText = "BEGIN PKG.PROC(); END;"; }
                    catch (System.Exception) { cmd.CommandText = "BEGIN PKG.PROC(); END;"; }
                }
                public void N(System.Data.Common.DbCommand cmd) {
                    try {
                        try { cmd.CommandText = "BEGIN PKG.PROC(); END;"; }
                        catch (System.Exception) { cmd.CommandText = "BEGIN PKG.PROC(); END;"; }
                    }
                    catch (System.Exception) { }
                }
            } }
            """));
        var consumer = package.Ingest();
        var candidates = consumer.BoundaryCandidates;
        await Assert.That(candidates.Count).IsEqualTo(4);
        // M: the try sink is swallowed by its catch; the catch-body sink has no enclosing catch.
        await Assert.That(candidates[0].CatchContext).IsEqualTo(BoundaryCatchContext.Swallows);
        await Assert.That(candidates[1].CatchContext).IsEqualTo(BoundaryCatchContext.None);
        await Assert.That(candidates[1].Handler).IsNull();
        // N: both sinks are swallowed by the outer catch-all; the inner catch does not keep its own body attributed to itself.
        await Assert.That(candidates[2].CatchContext).IsEqualTo(BoundaryCatchContext.Swallows);
        await Assert.That(candidates[3].CatchContext).IsEqualTo(BoundaryCatchContext.Swallows);
        await Assert.That(candidates[3].Handler!.CatchesAll).IsTrue();
        var joined = Join(consumer, RaiseProvider());
        var catchAll = joined.Facts.Where(static item => item.Site == "csharp.boundary.consumer-catch-all").ToList();
        await Assert.That(catchAll.Count).IsEqualTo(3);
    }

    [Test]
    public async Task LambdaAndLocalFunctionInsideTry_AreNotProtectedByTheEnclosingTryCatch() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C {
                public void Lambda(System.Data.Common.DbCommand cmd) {
                    try { System.Action a = () => { cmd.CommandText = "BEGIN PKG.PROC(); END;"; }; a(); }
                    catch (System.Exception) { }
                }
                public void Local(System.Data.Common.DbCommand cmd) {
                    try {
                        void L() { cmd.CommandText = "BEGIN PKG.PROC(); END;"; }
                        L();
                    }
                    catch (System.Exception) { }
                }
            } }
            """));
        var consumer = package.Ingest();
        await Assert.That(consumer.BoundaryCandidates.Count).IsEqualTo(2);
        await Assert.That(consumer.BoundaryCandidates.All(static candidate =>
            candidate.CatchContext == BoundaryCatchContext.None && candidate.Handler is null)).IsTrue();
        var joined = Join(consumer, RaiseProvider());
        await Assert.That(joined.Facts.Any(static item => item.Site == "csharp.boundary.consumer-catch-all")).IsFalse();
    }

    [Test]
    public async Task AsyncLambdaInAsyncTaskMethod_IsAsyncVoid_AndSyncLambdaInAsyncVoidIsNot() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C {
                public async System.Threading.Tasks.Task M(System.Data.Common.DbCommand cmd) {
                    System.Action a = async () => {
                        cmd.CommandText = "BEGIN PKG.PROC(); END;";
                        await System.Threading.Tasks.Task.Delay(1);
                    };
                    a();
                }
                public async void N(System.Data.Common.DbCommand cmd) {
                    System.Action a = () => { cmd.CommandText = "BEGIN PKG.PROC(); END;"; };
                    a();
                }
            } }
            """));
        var consumer = package.Ingest();
        var candidates = consumer.BoundaryCandidates;
        await Assert.That(candidates.Count).IsEqualTo(2);
        await Assert.That(candidates[0].AsyncVoidEnclosing).IsTrue();
        await Assert.That(candidates[1].AsyncVoidEnclosing).IsFalse();
        var joined = Join(consumer, RaiseProvider());
        await Assert.That(joined.Facts.Count(static item => item.Site == "csharp.boundary.consumer-async-void")).IsEqualTo(1);
    }

    [Test]
    public async Task DroppedTaskInsideReturnedLambda_IsStillDiscardedTask() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { using Dapper; public class C {
                public System.Action M(System.Data.Common.DbCommand cmd) {
                    return () => { cmd.ExecuteAsync("BEGIN PKG.PROC(); END;"); };
                }
            } }
            """));
        var consumer = package.Ingest();
        var candidate = consumer.BoundaryCandidates.Single();
        await Assert.That(candidate.DiscardedTask).IsTrue();
        await Assert.That(candidate.Returned).IsFalse();
    }

    [Test]
    public async Task NestedTry_CatchResolutionWalksOutwardToOuterCatchAll_AndFailsClosedWhenAmbiguous() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C {
                public void FinallyOnly(System.Data.Common.DbCommand cmd) {
                    try { try { cmd.CommandText = "BEGIN PKG.PROC(); END;"; } finally { } }
                    catch (System.Exception) { }
                }
                public void InnerRethrow(System.Data.Common.DbCommand cmd) {
                    try {
                        try { cmd.CommandText = "BEGIN PKG.PROC(); END;"; }
                        catch (System.InvalidOperationException) { throw; }
                    }
                    catch (System.Exception) { }
                }
                public void InnerCatchAllRethrow(System.Data.Common.DbCommand cmd) {
                    try { try { cmd.CommandText = "BEGIN PKG.PROC(); END;"; } catch { throw; } }
                    catch (System.Exception) { }
                }
                public void AmbiguousSpecific(System.Data.Common.DbCommand cmd) {
                    try {
                        try { cmd.CommandText = "BEGIN PKG.PROC(); END;"; }
                        catch (System.InvalidOperationException) { throw; }
                    }
                    catch (System.ArgumentException) { }
                }
            } }
            """));
        var consumer = package.Ingest();
        var candidates = consumer.BoundaryCandidates;
        await Assert.That(candidates.Count).IsEqualTo(4);
        foreach (var index in new[] { 0, 1, 2 }) {
            await Assert.That(candidates[index].CatchContext).IsEqualTo(BoundaryCatchContext.Swallows).Because(index.ToString());
            await Assert.That(candidates[index].Handler!.CatchesAll).IsTrue().Because(index.ToString());
        }
        await Assert.That(candidates[3].CatchContext).IsNotEqualTo(BoundaryCatchContext.Swallows);
    }

    [Test]
    public async Task ProviderNormalTransactionControl_DerivesNoProviderTransactionFinding() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = "BEGIN PKG.PROC(); END;"; } } }
            """));
        var provider = Provider("""
            CREATE OR REPLACE PACKAGE BODY PKG IS
              PROCEDURE PROC IS
              BEGIN
                UPDATE T SET X = 1;
                COMMIT;
                ROLLBACK;
              END;
            END PKG;
            /
            """);
        await Assert.That(provider.Failures.Any(static fact => fact.Kind == FailurePathKind.TransactionInHandler)).IsFalse();
        var joined = Join(package.Ingest(), provider);
        await Assert.That(joined.Facts.Any(static item => item.Site == "csharp.boundary.provider-transaction")).IsFalse();
        await Assert.That(joined.Facts).IsEmpty();
    }

    [Test]
    public async Task ProviderSpecificSwallow_KeepsHintSeverityOnDerivedFinding() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = "BEGIN PKG.PROC(); END;"; } } }
            """));
        var provider = Provider("""
            CREATE OR REPLACE PACKAGE BODY PKG IS
              PROCEDURE PROC IS
                x NUMBER;
                e1 EXCEPTION;
              BEGIN
                NULL;
              EXCEPTION
                WHEN e1 THEN x := 1;
              END;
            END PKG;
            /
            """);
        var providerFact = provider.Failures.Single(static fact => fact.Kind == FailurePathKind.SwallowedFailure);
        await Assert.That(providerFact.Severity).IsEqualTo(FailurePathSeverity.Hint);
        var joined = Join(package.Ingest(), provider);
        var derived = joined.Facts.Single(static item => item.Site == "csharp.boundary.provider-swallow");
        await Assert.That(derived.Severity).IsEqualTo(FailurePathSeverity.Hint);
        await Assert.That(derived.Handler!.CatchesAll).IsFalse();
    }

    [Test]
    public async Task Resolver_ResolvesMultiArgumentSelectAndWhereCalls_AndCallFreeSqlIsNotLedgered() {
        var provider = Provider("""
            CREATE OR REPLACE PACKAGE BODY PKG IS
              FUNCTION F(A NUMBER, B NUMBER) RETURN NUMBER IS BEGIN RETURN A + B; END;
            END PKG;
            /
            """);
        var callables = provider.Callables;
        var resolver = PlSqlBoundaryTextResolver.Instance;
        foreach (var text in new[] {
            "SELECT PKG.F(1, 2) FROM dual;",
            "SELECT 1 FROM dual WHERE PKG.F(1, 2) > 0;",
        }) {
            var resolution = resolver.Resolve(text, callables);
            await Assert.That(resolution.Unparseable).IsFalse().Because(text);
            await Assert.That(resolution.Calls.Single().Call).IsEqualTo(new BoundaryRoutineRef("PKG.F", 2)).Because(text);
            await Assert.That(resolution.Calls.Single().Outcome).IsEqualTo(BoundaryCallResolution.Resolved).Because(text);
        }

        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd) {
                cmd.CommandText = "INSERT INTO HR.EMP (ID) VALUES (1)";
            } } }
            """));
        var joined = Join(package.Ingest(), provider);
        await Assert.That(joined.Facts).IsEmpty();
        await Assert.That(joined.Coverage.Any(static entry => entry.Construct == "boundary-command")).IsFalse();

        // A broken call-like text is an honest unparseable ledger entry, never a silent call-free result.
        using var malformedPackage = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd) {
                cmd.CommandText = "BEGIN PKG.F((";
            } } }
            """));
        var malformed = Join(malformedPackage.Ingest(), provider);
        await Assert.That(malformed.Facts).IsEmpty();
        await Assert.That(malformed.Coverage.Any(static entry =>
            entry.Construct == "boundary-command" && entry.Code == "unparseable-command")).IsTrue();
    }

    [Test]
    public async Task Resolver_DeeplyNestedOrOversizedText_IsBoundedAndHonest() {
        var provider = Provider("""
            CREATE OR REPLACE PACKAGE BODY PKG IS
              FUNCTION F(A NUMBER) RETURN NUMBER IS BEGIN RETURN A; END;
            END PKG;
            /
            """);
        var resolver = PlSqlBoundaryTextResolver.Instance;
        var nested = string.Concat(Enumerable.Repeat("PKG.F(", 3000));
        var nestedResolution = resolver.Resolve(nested, provider.Callables);
        await Assert.That(nestedResolution.Calls).IsEmpty();
        await Assert.That(nestedResolution.Unparseable).IsTrue();

        var big = "SELECT " + string.Join(", ", Enumerable.Repeat("1", 20000)) + " FROM dual;";
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var bigResolution = resolver.Resolve(big, provider.Callables);
        stopwatch.Stop();
        await Assert.That(bigResolution.Calls).IsEmpty();
        await Assert.That(bigResolution.Unparseable).IsFalse();
        await Assert.That(stopwatch.Elapsed).IsLessThan(TimeSpan.FromSeconds(5));

        // A real call-like qualification in oversized text is ledgered as unparseable, never silently call-free.
        var oversizedCall = "SELECT " + string.Join(", ", Enumerable.Repeat("1", 12000)) + ", PKG.F(1) FROM dual;";
        var callResolution = resolver.Resolve(oversizedCall, provider.Callables);
        await Assert.That(callResolution.Calls).IsEmpty();
        await Assert.That(callResolution.Unparseable).IsTrue();
    }

    [Test]
    public async Task DeclaredMapMatchingDynamicSink_SuppressesDynamicTextLedger() {
        using var package = new RoslynPackage(("A.cs", SinkTypes + """
            namespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd, string sql) { cmd.CommandText = sql; } } }
            """));
        var consumer = package.Ingest();
        var provider = SwallowProvider();
        var map = BoundaryMap.Parse("""{"version":1,"edges":[{"consumer":"Consumer.C.M","provider":"PKG.PROC"}]}""");
        var joined = BoundaryJoin.Join(new BoundaryJoinRequest(consumer, [provider], PlSqlBoundaryTextResolver.Instance, map));
        var fact = joined.Facts.Single(static item => item.Site == "csharp.boundary.provider-swallow");
        await Assert.That(fact.Evidence).IsEqualTo(BoundaryEvidence.DeclaredMap);
        await Assert.That(joined.Coverage.Any(static entry => entry.Code == "dynamic-text")).IsFalse();

        // A map edge for another site or consumer does not match this sink.
        var mismatched = BoundaryMap.Parse("""{"version":1,"edges":[{"site":"csharp.boundary.dapper","provider":"PKG.PROC"}]}""");
        var unmatched = BoundaryJoin.Join(new BoundaryJoinRequest(consumer, [provider], PlSqlBoundaryTextResolver.Instance, mismatched));
        await Assert.That(unmatched.Facts).IsEmpty();
        await Assert.That(unmatched.Coverage.Any(static entry => entry.Code == "map-no-consumer")).IsTrue();
        await Assert.That(unmatched.Coverage.Any(static entry => entry.Code == "dynamic-text")).IsTrue();

        // An edge with no consumer or site matches any sink, as documented.
        var anySink = BoundaryMap.Parse("""{"version":1,"edges":[{"provider":"PKG.PROC"}]}""");
        var matched = BoundaryJoin.Join(new BoundaryJoinRequest(consumer, [provider], PlSqlBoundaryTextResolver.Instance, anySink));
        await Assert.That(matched.Facts.Any(static item => item.Evidence == BoundaryEvidence.DeclaredMap)).IsTrue();
    }
}
