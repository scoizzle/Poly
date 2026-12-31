using System.Text.Json.Nodes;

using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.Ingestion;
using Poly.Hosting;
using Poly.Tests.DomainModeling.Analysis;
using Poly.Tests.Ingestion;

namespace Poly.Tests.Hosting;

/// <summary>The review commands: <c>outline</c>, <c>refs</c>, <c>graph</c>, <c>dead</c> and <c>eval</c>.</summary>
public class ReviewCommandTests {
    private static (int Exit, string Out, string Err) Run(string[] args, string? stdin = null) {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = PolyApp.Run(args, stdin is null ? TextReader.Null : new StringReader(stdin), stdin is not null, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static string Write(string directory, string relative, string text) {
        var path = Path.Combine(directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static string CSharpSample(string directory) => Write(directory, "a.cs", """
        namespace Demo;
        public class Greeter {
            public int Count { get; set; }
            public string Run(int x) => Helper(x);
            private string Helper(int x) => x > 0 ? "ok" : "no";
            public void Uses() { Run(1); Helper(2); var f = Helper; }
        }
        enum Color { Red, Green }
        """);

    private static string DeadSample(string directory) => Write(directory, "dead.poly", """
        domain Sample

        Owner: entity {
          Title: Text
          Never: Text optional
          items: many Item
          Open: stage {
            Set: action { assign Title to "x" }
            Go: action { transition to Done }
          }
          Done: stage { }
          Ghost: stage { }
          when items Dead { assign Title to "y" }
        }

        Item: entity {
          Label: Text
          Touch: action { assign Label to "x" }
          Start: stage { }
          Dead: stage { }
        }
        """);

    [Test]
    public async Task Outline_CSharpFile_ReportsTypesMembersAndSignaturesInTextAndJson() {
        var dir = HostingTestSupport.TempDir();
        var file = CSharpSample(dir);

        var jsonRun = Run(["outline", file, "--format", "json"]);
        await Assert.That(jsonRun.Exit).IsEqualTo(0).Because(jsonRun.Err);
        var items = JsonNode.Parse(jsonRun.Out)!.AsArray();
        var greeter = items.Single(item => (string)item!["kind"]! == "class" && (string)item["name"]! == "Greeter")!;
        await Assert.That((string)greeter["signature"]!).IsEqualTo("class Demo.Greeter");
        await Assert.That((int)greeter["line"]!).IsEqualTo(2);
        await Assert.That(greeter["container"]!.GetValue<string>()).IsEqualTo("Demo");
        var run = items.Single(item => (string)item!["kind"]! == "method" && (string)item["name"]! == "Run")!;
        await Assert.That((string)run["signature"]!).Contains("string Demo.Greeter.Run(int x)");
        await Assert.That(items.Any(item => (string)item!["kind"]! == "enum-member" && (string)item["name"]! == "Red")).IsTrue();

        var textRun = Run(["outline", file]);
        await Assert.That(textRun.Exit).IsEqualTo(0);
        await Assert.That(textRun.Out).Contains("class  class Demo.Greeter");
        await Assert.That(textRun.Out).Contains("method  string Demo.Greeter.Run(int x)");
        await Assert.That(textRun.Out).Contains("enum-member  Red");
    }

    [Test]
    public async Task Outline_CSharp_SymbolFilterKeepsTypeAndDirectMembers() {
        var dir = HostingTestSupport.TempDir();
        var file = CSharpSample(dir);

        var run = Run(["outline", file, "--symbol", "Greeter", "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var names = JsonNode.Parse(run.Out)!.AsArray().Select(item => (string)item!["name"]!).ToList();
        await Assert.That(names).Contains("Greeter");
        await Assert.That(names).Contains("Helper");
        await Assert.That(names).DoesNotContain("Color");
    }

    [Test]
    public async Task Outline_Poly_ReportsDomainEntitiesStagesAndSignatures() {
        var dir = HostingTestSupport.TempDir();
        var file = DeadSample(dir);

        var run = Run(["outline", file, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var items = JsonNode.Parse(run.Out)!.AsArray();
        await Assert.That(items.Any(item => (string)item!["kind"]! == "domain" && (string)item["name"]! == "Sample")).IsTrue();
        await Assert.That(items.Any(item => (string)item!["kind"]! == "entity" && (string)item["name"]! == "Owner")).IsTrue();
        await Assert.That(items.Any(item => (string)item!["kind"]! == "stage" && (string)item["name"]! == "Ghost")).IsTrue();
        await Assert.That(items.Any(item => (string)item!["kind"]! == "property"
            && (string)item["signature"]! == "Never: Text optional")).IsTrue();
        await Assert.That(items.Any(item => (string)item!["kind"]! == "action"
            && (string)item["signature"]! == "Go: action()")).IsTrue();
        await Assert.That(items.Any(item => (string)item!["kind"]! == "subscription"
            && (string)item["signature"]! == "when items Dead")).IsTrue();

        var text = Run(["outline", file]);
        await Assert.That(text.Exit).IsEqualTo(0);
        await Assert.That(text.Out).Contains("entity  Owner: entity");
        await Assert.That(text.Out).Contains("stage  stage Ghost");
        await Assert.That(text.Out).DoesNotContain("primitive  primitive");
    }

    [Test]
    public async Task Outline_Actor_ReportsActorKindAndKeyClaimModifiers() {
        var dir = HostingTestSupport.TempDir();
        var file = Write(dir, "actor.poly", """
            domain Actors
            Employee: actor {
              Email: Text key
              Department: Text claim
            }
            """);

        var run = Run(["outline", file, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var items = JsonNode.Parse(run.Out)!.AsArray();
        await Assert.That(items.Any(item => (string)item!["kind"]! == "actor" && (string)item["name"]! == "Employee"
            && (string)item["signature"]! == "Employee: actor")).IsTrue();
        await Assert.That(items.Any(item => (string)item!["kind"]! == "property"
            && (string)item["signature"]! == "Email: Text key")).IsTrue();
        await Assert.That(items.Any(item => (string)item!["kind"]! == "property"
            && (string)item["signature"]! == "Department: Text claim")).IsTrue();
    }

    [Test]
    public async Task Outline_DirectoryWorkspace_ResolvesSiblingUses() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "billing.poly", """
            domain Billing

            Ledger: public entity {
              Total: Number
              Charge: public action (request: Number) {
              }
            }
            """);
        Write(dir, "mcp.poly", """
            domain Mcp
            uses billing

            Meter: entity { Id: Text }
            """);

        var run = Run(["outline", dir, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var items = JsonNode.Parse(run.Out)!.AsArray();
        await Assert.That(items.Any(item => (string)item!["kind"]! == "domain" && (string)item["name"]! == "Billing")).IsTrue();
        await Assert.That(items.Any(item => (string)item!["kind"]! == "domain" && (string)item["name"]! == "Mcp"
            && (string)item["signature"]! == "domain Mcp uses billing")).IsTrue();
        await Assert.That(items.Any(item => (string)item!["kind"]! == "entity" && (string)item["name"]! == "Meter")).IsTrue();
    }

    [Test]
    public async Task Outline_PolyDirectoryWithNestedGeneratedCSharp_ReportsThePolyWorkspace() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "sample.poly", """
            domain Sample
            Item: entity { Name: Text }
            """);
        Write(dir, Path.Combine("generated", "Sample.cs"),
            "// <auto-generated/>\nnamespace Generated; public sealed class Item { }");

        var run = Run(["outline", dir, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var items = JsonNode.Parse(run.Out)!.AsArray();
        await Assert.That(items.Any(item =>
            (string)item!["kind"]! == "domain" && (string)item["name"]! == "Sample")).IsTrue();
        await Assert.That(items.Any(item => (string)item!["kind"]! == "class")).IsFalse();
    }

    [Test]
    public async Task Outline_PolyDirectoryWithBuildOutputInGeneratedProject_StillOutlinesPoly() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "sample.poly", """
            domain Sample
            Item: entity { Name: Text }
            """);
        Write(dir, Path.Combine("generated-review", "Authoring", "Authoring.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>");
        Write(dir, Path.Combine("generated-review", "Authoring", "Generated.cs"),
            "// <auto-generated/>\nnamespace Authoring; public sealed class Generated { }");
        Write(dir, Path.Combine("generated-review", "Authoring", "obj", "Debug", "net11.0", "Authoring.AssemblyInfo.cs"),
            "using System.Reflection;\n[assembly: AssemblyCompany(\"X\")]");
        Write(dir, Path.Combine("generated-review", "Authoring", "bin", "Debug", "net11.0", "BuildOutput.cs"),
            "public sealed class BuildOutput { }");

        var run = Run(["outline", dir, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var items = JsonNode.Parse(run.Out)!.AsArray();
        await Assert.That(items.Any(item => (string)item!["kind"]! == "domain" && (string)item["name"]! == "Sample")).IsTrue();
        await Assert.That(items.Any(item => (string)item!["name"]! is "Generated" or "BuildOutput")).IsFalse();
    }

    [Test]
    public async Task Outline_DirectoryWithTopLevelPolyAndNestedCSharpSources_StillOutlinesTheCSharp() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "model.poly", """
            domain Mixed
            Thing: entity { name: Text }
            """);
        Write(dir, Path.Combine("src", "Service.cs"),
            "namespace App;\npublic class Service { public void Run() {} }\n");

        var run = Run(["outline", dir]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        await Assert.That(run.Out).Contains("Service");
    }

    [Test]
    public async Task Outline_DirectoryWorkspace_IncludesCommitGroupsBoundaryAndCycleFacts() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "producer.poly", """
            domain Producer
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text
              Draft: stage {
                Publish: internal action { transition to Published }
              }
              Published: stage { }
            }
            """);
        Write(dir, "consumer.poly", """
            domain Consumer
            uses sqlserver
            uses producer

            Tracker: entity key(Id) {
              Id: Text length(1, 64)
              run: Run optional
              flag: Boolean default(false)
              when run Published { assign flag to true }
            }
            """);
        Write(dir, "cycle.poly", """
            domain Cycle
            uses sqlite

            A: entity key(Id) {
              Id: Text
              b: B optional
              Count: Number default(0)
              when b One {
                if (Count >= 0) {
                  assign Count to Count + 1
                  invoke b.Toggle
                  invoke b.Toggle
                }
              }
            }

            B: entity key(Id) {
              Id: Text
              Idle: stage {
                Toggle: action { transition to One }
              }
              One: stage {
                Toggle: action { transition to Idle }
              }
            }
            """);

        var jsonRun = Run(["outline", dir, "--format", "json"]);
        await Assert.That(jsonRun.Exit).IsEqualTo(0).Because(jsonRun.Err);
        var items = JsonNode.Parse(jsonRun.Out)!.AsArray();
        var groups = items.Where(item => (string)item!["kind"]! == "commit-group").ToList();
        await Assert.That(groups.Count).IsEqualTo(2);
        var boundary = groups.Single(item => (string)item!["name"]! == "boundary:Producer.Run.Published")!;
        await Assert.That((bool)boundary["isBoundary"]!).IsTrue();
        await Assert.That((string)boundary["boundaryReason"]!).Contains("sqlite").And.Contains("sqlserver");
        var steps = boundary["subscriberSteps"]!.AsArray();
        await Assert.That(steps.Count).IsEqualTo(1);
        await Assert.That((string)steps[0]!).Contains("Consumer.Tracker");
        var backstop = groups.Single(item => ((string)item!["name"]!).Contains("Cycle.B.One"))!;
        await Assert.That((bool)backstop["requiresCycleBackstop"]!).IsTrue();
        await Assert.That((bool)backstop["cycleTerminationProven"]!).IsFalse();

        var textRun = Run(["outline", dir]);
        await Assert.That(textRun.Exit).IsEqualTo(0).Because(textRun.Err);
        await Assert.That(textRun.Out).Contains("commit-group  commit-group boundary:Producer.Run.Published");
        await Assert.That(textRun.Out).Contains("reason=");
        await Assert.That(textRun.Out).Contains("requiresCycleBackstop=True");
    }

    [Test]
    public async Task Outline_Poly_ExposesNonSqlGuardRefusalsWithTypedReasonsAndPaths() {
        var dir = HostingTestSupport.TempDir();
        var file = Write(dir, "refusals.poly", GuardSqlPassTests.RefusalFixture);

        var jsonRun = Run(["outline", file, "--format", "json"]);
        await Assert.That(jsonRun.Exit).IsEqualTo(0).Because(jsonRun.Err);
        var items = JsonNode.Parse(jsonRun.Out)!.AsArray();
        var refusals = items.Where(item => (string)item!["kind"]! == "sql-guard-refusal").ToList();
        await Assert.That(refusals.Count).IsGreaterThanOrEqualTo(5);
        var reasons = refusals.Select(item => (string)item!["reasonKind"]!).ToHashSet();
        await Assert.That(reasons).Contains("DateTimeParameterComparison");
        await Assert.That(reasons).Contains("CompositeEquality");
        await Assert.That(reasons).Contains("StringCollation");
        await Assert.That(reasons).Contains("StringLength");
        await Assert.That(reasons).Contains("ArithmeticOverflow");

        var date = refusals.Single(item =>
            (string)item!["reasonKind"]! == "DateTimeParameterComparison"
            && (string?)item["actionName"] == "DateCompare"
            && (string?)item["siteKind"] == "ActionPolicy");
        await Assert.That((string)date!["entityName"]!).IsEqualTo("Ledger");
        await Assert.That((string)date["guardName"]!).Contains("none entries where due");
        await Assert.That((string)date["elementPath"]!).Contains("DateCompare");
        await Assert.That((string)date["message"]!).Contains("DateTime comparison");
        await Assert.That(refusals.Any(item =>
            (string?)item!["siteKind"] == "AggregateFact"
            && (string?)item["actionName"] == "DateCompare"
            && (string?)item["reasonKind"] == "DateTimeParameterComparison")).IsTrue();

        var textRun = Run(["outline", file]);
        await Assert.That(textRun.Exit).IsEqualTo(0).Because(textRun.Err);
        await Assert.That(textRun.Out).Contains("sql-guard-refusal");
        await Assert.That(textRun.Out).Contains("reason=DateTimeParameterComparison");
        await Assert.That(textRun.Out).Contains("reason=ArithmeticOverflow");
    }

    [Test]
    public async Task Outline_Poly_ReportsSqlGuardActionEntryReadAndQueryLoadPlans() {
        var dir = HostingTestSupport.TempDir();
        var file = Write(dir, "plans.poly", """
            domain OutlinePlans
            uses sqlite

            Mode: enum { Open, Closed }

            Entry: entity {
              due: Date
              Score: Number default(0)
              ledger: Ledger
            }

            Ledger: entity key(Id) {
              Id: Text unique
              status: Mode default(Open)
              entries: many Entry
              SetMode(mode: Mode): action
                require status == mode
              { }
              AddProjected(scoreText: Number, dueDate: Date): action
                require none entries where Score == scoreText
              { create in entries { Score: scoreText due: dueDate } }
              AddFiltered(at: Date, minScore: Number, tag: Text): action
                require Length(tag) > 0
                require none entries where due >= at and Score >= minScore
              { }
            }
            """);

        var jsonRun = Run(["outline", file, "--format", "json"]);
        await Assert.That(jsonRun.Exit).IsEqualTo(0).Because(jsonRun.Err);
        var items = JsonNode.Parse(jsonRun.Out)!.AsArray();

        var enumGuard = items.Single(item =>
            (string)item!["kind"]! == "sql-guard"
            && (string?)item["siteKind"] == "ActionPolicy"
            && (string?)item["actionName"] == "SetMode")!;
        await Assert.That((string)enumGuard["entityName"]!).IsEqualTo("Ledger");
        await Assert.That((string)enumGuard["guardName"]!).Contains("status");
        await Assert.That((string)enumGuard["elementPath"]!).Contains("SetMode");
        await Assert.That((string)enumGuard["sqlPredicate"]!).IsEqualTo("x.Status == mode");
        await Assert.That(enumGuard["reasonKind"]).IsNull();
        await Assert.That(enumGuard["message"]).IsNull();

        var projected = items.Single(item =>
            (string)item!["kind"]! == "query-load-plan"
            && (string?)item["siteKind"] == "Action"
            && (string?)item["actionName"] == "AddProjected")!;
        await Assert.That((bool)projected["projectsAggregateFacts"]!).IsTrue();
        await Assert.That(projected["projectedFactParameters"]!.AsArray().Select(node => (string)node!).ToList())
            .Contains("noEntriesScore");
        await Assert.That(projected["rootPlans"]!.AsArray().Any(node => ((string)node!).Contains("this:Ledger"))).IsTrue();
        await Assert.That(projected["loadedRowsFallback"]!.GetValue<string>()).Contains("collectionIncludes=[Entries filtered=True");

        var filtered = items.Single(item =>
            (string)item!["kind"]! == "query-load-plan"
            && (string?)item["siteKind"] == "Action"
            && (string?)item["actionName"] == "AddFiltered")!;
        var collectionIncludes = filtered["collectionIncludes"]!.AsArray().Select(node => (string)node!).ToList();
        await Assert.That(collectionIncludes.Any(text =>
            text.Contains("Entries filtered=True") && text.Contains("Score >= minScore"))).IsTrue();
        await Assert.That(filtered["hydrationPaths"]!.AsArray().Select(node => (string)node!).ToList()).Contains("entries");
        await Assert.That(filtered["factDecisions"]!.AsArray().Select(node => (string)node!).ToList()
            .Any(text => text.Contains("refusal=DateTimeParameterComparison"))).IsTrue();
        await Assert.That((string)filtered["shape"]!).IsEqualTo("Single");

        var readPlan = items.Single(item =>
            (string)item!["kind"]! == "action-read-plan"
            && (string?)item["siteKind"] == "Action"
            && (string?)item["actionName"] == "AddFiltered")!;
        await Assert.That((string)readPlan["entityName"]!).IsEqualTo("Ledger");
        await Assert.That((string)readPlan["readRoots"]!).Contains("this").And.Contains("Entries");

        var entry = items.Single(item =>
            (string)item!["kind"]! == "action-entry-plan"
            && (string?)item["actionName"] == "AddFiltered")!;
        await Assert.That(entry["entryGuards"]!.AsArray().Select(node => (string)node!).ToList()
            .Any(text => text.StartsWith("Policy:"))).IsTrue();
        await Assert.That(entry["validationParameters"]!.AsArray().Select(node => (string)node!).ToList()).Contains("tag");

        var textRun = Run(["outline", file]);
        await Assert.That(textRun.Exit).IsEqualTo(0).Because(textRun.Err);
        await Assert.That(textRun.Out).Contains("sql-guard  sql-guard ActionPolicy entity=Ledger action=SetMode");
        await Assert.That(textRun.Out).Contains("predicate=x.Status == mode");
        await Assert.That(textRun.Out).Contains("query-load-plan  query-load-plan Action entity=Ledger action=AddProjected");
        await Assert.That(textRun.Out).Contains("projectsFacts=True");
        await Assert.That(textRun.Out).Contains("collectionIncludes=[Entries filtered=True");
        await Assert.That(textRun.Out).Contains("action-read-plan  action-read-plan Action entity=Ledger");
        await Assert.That(textRun.Out).Contains("action-entry-plan  action-entry-plan entity=Ledger action=AddFiltered");
    }

    [Test]
    public async Task Outline_ActionEntryPlan_ReportsHoistedInvariantsAndGuardOrder() {
        var dir = HostingTestSupport.TempDir();
        var file = Write(dir, "hoist.poly", """
            domain OutlineHoist

            Item: entity {
              Qty: Number range(0, 100) default(0)
              Done: Boolean default(false)
              Flag: Boolean default(true)
              Low: policy { Qty <= 10 }
              HasDone: policy { Done }
              DoneOrFlag: policy { Done or Flag }
              Go: action require Low require HasDone require DoneOrFlag {
                assign Qty to Qty - 1
                assign Done to false
              }
            }
            """);

        var jsonRun = Run(["outline", file, "--format", "json"]);
        await Assert.That(jsonRun.Exit).IsEqualTo(0).Because(jsonRun.Err);
        var items = JsonNode.Parse(jsonRun.Out)!.AsArray();
        var entry = items.Single(item =>
            (string)item!["kind"]! == "action-entry-plan" && (string?)item["actionName"] == "Go")!;
        await Assert.That(entry["entryGuards"]!.AsArray().Select(node => (string)node!).ToList())
            .IsEquivalentTo(new[] { "Policy:Low", "Policy:HasDone", "Policy:DoneOrFlag" });
        await Assert.That(entry["hoistedInvariants"]!.AsArray().Select(node => (string)node!).ToList())
            .Contains("DoneOrFlag => Flag");
        await Assert.That(entry["validationShapes"]!.AsArray().Count).IsEqualTo(2);
        await Assert.That((string)entry["signature"]!).Contains("hoisted=[DoneOrFlag => Flag]");

        var textRun = Run(["outline", file]);
        await Assert.That(textRun.Exit).IsEqualTo(0).Because(textRun.Err);
        await Assert.That(textRun.Out).Contains("action-entry-plan  action-entry-plan entity=Item action=Go");
        await Assert.That(textRun.Out).Contains("DoneOrFlag => Flag");
    }

    [Test]
    public async Task Outline_DirectoryWorkspace_ReportsCreateRootsAndCrossDomainReads() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "producer.poly", """
            domain Producer
            uses sqlite

            Proposal: internal entity key(Id) {
              Id: Text unique
              Title: Text
              Noop: internal action { }
            }
            """);
        Write(dir, "consumer.poly", """
            domain Consumer
            uses sqlite
            uses producer

            Region: entity key(Id) {
              Id: Text unique
              Name: Text
            }

            Course: entity {
              Code: Text unique
              region: Region
            }

            Section: entity key(Id) {
              Id: Text unique
              course: Course
              Link: Proposal optional
              Copy: Text default("")
              Open: stage { entry { assign Copy to course region Name } }
              Go: action {
                invoke Link.Noop
                assign Copy to Link.Title
              }
            }
            """);

        var jsonRun = Run(["outline", dir, "--format", "json"]);
        await Assert.That(jsonRun.Exit).IsEqualTo(0).Because(jsonRun.Err);
        var items = JsonNode.Parse(jsonRun.Out)!.AsArray();
        var crossRead = items.Single(item =>
            (string)item!["kind"]! == "action-read-plan"
            && (string?)item["siteKind"] == "Action"
            && (string?)item["entityName"] == "Section"
            && (string?)item["actionName"] == "Go")!;
        var crossDomain = crossRead["crossDomainReads"]!.AsArray().Select(node => (string)node!).ToList();
        await Assert.That(crossDomain).Contains("Invoke Proposal.Noop via Link");
        await Assert.That(crossDomain).Contains("MemberRead Proposal via Link");

        var createRead = items.Single(item =>
            (string)item!["kind"]! == "action-read-plan"
            && (string?)item["siteKind"] == "Create"
            && (string?)item["entityName"] == "Section")!;
        await Assert.That((string)createRead["readRoots"]!).Contains("course{Region}");

        var createLoad = items.Single(item =>
            (string)item!["kind"]! == "query-load-plan"
            && (string?)item["siteKind"] == "Create"
            && (string?)item["entityName"] == "Section")!;
        var rootPlans = createLoad["rootPlans"]!.AsArray().Select(node => (string)node!).ToList();
        await Assert.That(rootPlans.Any(text =>
            text.Contains("course:Course") && text.Contains("shape=Single") && text.Contains("includes=[Region]"))).IsTrue();
        await Assert.That(createLoad["includePaths"]!.AsArray().Count).IsEqualTo(0);

        var textRun = Run(["outline", dir]);
        await Assert.That(textRun.Exit).IsEqualTo(0).Because(textRun.Err);
        await Assert.That(textRun.Out).Contains("action-read-plan Create entity=Section");
        await Assert.That(textRun.Out).Contains("course:Course shape=Single");
        await Assert.That(textRun.Out).Contains("includes=[Region]");
    }

    [Test]
    public async Task Dead_DirectoryWorkspace_ResolvesSiblingUses() {
        var dir = HostingTestSupport.TempDir();
        DeadSample(dir);
        Write(dir, "mcp.poly", """
            domain Mcp
            uses sample

            Meter: entity { Id: Text }
            """);
        // The sibling id is the lower-case domain name; the fixture domain is "Sample".

        var run = Run(["dead", dir]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        await Assert.That(run.Out).Contains("summary:");
    }

    [Test]
    public async Task Outline_InvalidInput_ExitsOne() {
        var dir = HostingTestSupport.TempDir();
        var bad = Write(dir, "bad.poly", "not a domain @");
        string[][] invocations = [
            ["outline", Path.Combine(dir, "missing.cs")],
            ["outline", bad],
            ["outline", bad, "--format", "xml"],
        ];
        foreach (var args in invocations) {
            var run = Run(args);
            await Assert.That(run.Exit).IsEqualTo(1).Because(string.Join(' ', args));
            await Assert.That(run.Out).IsEmpty();
            await Assert.That(run.Err).StartsWith("poly: ");
        }
    }

    [Test]
    public async Task Refs_ReportsDeclarationReferencesAndCallers() {
        var dir = HostingTestSupport.TempDir();
        var file = CSharpSample(dir);

        var jsonRun = Run(["refs", "Helper", file, "--format", "json"]);
        await Assert.That(jsonRun.Exit).IsEqualTo(0).Because(jsonRun.Err);
        var json = JsonNode.Parse(jsonRun.Out)!;
        await Assert.That((string)json["symbol"]!).IsEqualTo("Demo.Greeter.Helper(int)");
        await Assert.That((string)json["symbolKind"]!).IsEqualTo("Method");
        var references = json["references"]!.AsArray();
        await Assert.That(references.Count).IsEqualTo(4);
        await Assert.That(references.Any(item => (string)item!["kind"]! == "declaration" && (int)item["line"]! == 5)).IsTrue();
        await Assert.That(references.Count(item => (string)item!["kind"]! == "call")).IsEqualTo(2);
        await Assert.That(references.Any(item => (string)item!["kind"]! == "reference" && (int)item["line"]! == 6)).IsTrue();
        await Assert.That(references.Any(item => (string)item!["member"]! == "Greeter.Run(int)" && (int)item["line"]! == 4)).IsTrue();

        var callerRun = Run(["refs", "Helper", file, "--callers", "--format", "json"]);
        await Assert.That(callerRun.Exit).IsEqualTo(0);
        var callers = JsonNode.Parse(callerRun.Out)!["references"]!.AsArray();
        await Assert.That(callers.Count).IsEqualTo(2);
        await Assert.That(callers.All(item => (string)item!["kind"]! == "call")).IsTrue();

        var textRun = Run(["refs", file, "Helper"]);
        await Assert.That(textRun.Exit).IsEqualTo(0);
        await Assert.That(textRun.Out).Contains("a.cs:5  declaration  Greeter  private string Helper(int x)");
        await Assert.That(textRun.Out).Contains("call");
        await Assert.That(textRun.Out).DoesNotContain("Demo.Greeter.Helper(int)");
    }

    [Test]
    public async Task Refs_Directory_ResolvesCallsAcrossFiles() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "A.cs", "namespace Demo; public class A { public static int Target() => 1; }");
        Write(dir, "B.cs", "namespace Demo; public class B { public int Use() => A.Target(); }");

        var run = Run(["refs", "Target", dir, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var references = JsonNode.Parse(run.Out)!["references"]!.AsArray();
        await Assert.That(references.Any(item => (string)item!["file"]! == "A.cs" && (string)item["kind"]! == "declaration")).IsTrue();
        await Assert.That(references.Any(item => (string)item!["file"]! == "B.cs" && (string)item["kind"]! == "call")).IsTrue();
    }

    [Test]
    public async Task Refs_MissingAmbiguousOrBadInput_ExitsOne() {
        var dir = HostingTestSupport.TempDir();
        var file = Write(dir, "a.cs", "class C { void M(int x) { } void M(string x) { } void U() { M(1); M(\"a\"); } }");
        string[][] invocations = [
            ["refs", "Missing", file],
            ["refs", "C.M", file],
            ["refs", "M", Path.Combine(dir, "missing.cs")],
        ];
        foreach (var args in invocations) {
            var run = Run(args);
            await Assert.That(run.Exit).IsEqualTo(1).Because(string.Join(' ', args));
            await Assert.That(run.Out).IsEmpty();
            await Assert.That(run.Err).StartsWith("poly: ");
        }
    }

    [Test]
    public async Task Graph_Solution_ReportsEdgesUnreferencedAndMissing() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "A/A.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"../B/B.csproj\" /></ItemGroup></Project>");
        Write(dir, "B/B.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        Write(dir, "C/C.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"../Missing/M.csproj\" /></ItemGroup></Project>");
        var solution = Write(dir, "Test.slnx", """
            <Solution>
              <Project Path="A/A.csproj" />
              <Project Path="B/B.csproj" />
              <Project Path="C/C.csproj" />
            </Solution>
            """);

        var jsonRun = Run(["graph", solution, "--format", "json"]);
        await Assert.That(jsonRun.Exit).IsEqualTo(0).Because(jsonRun.Err);
        var json = JsonNode.Parse(jsonRun.Out)!;
        await Assert.That(json["projects"]!.AsArray().Count).IsEqualTo(4);
        var edges = json["edges"]!.AsArray();
        await Assert.That(edges.Count).IsEqualTo(2);
        await Assert.That(edges.Any(edge => (string)edge!["from"]! == "A/A.csproj" && (string)edge["to"]! == "B/B.csproj"
            && (bool)edge["exists"]!)).IsTrue();
        await Assert.That(edges.Any(edge => (string)edge!["to"]! == "Missing/M.csproj" && !(bool)edge["exists"]!)).IsTrue();
        var unreferenced = json["unreferenced"]!.AsArray().Select(item => (string)item!).ToList();
        await Assert.That(unreferenced).IsEquivalentTo(new[] { "A/A.csproj", "C/C.csproj" });
        await Assert.That(json["missing"]!.AsArray().Count).IsEqualTo(1);
        var b = json["projects"]!.AsArray().Single(project => (string)project!["name"]! == "B")!;
        await Assert.That(b["referencedBy"]!.AsArray().Select(item => (string)item!).ToList()).IsEquivalentTo(new[] { "A/A.csproj" });
        await Assert.That((bool)b["unreferenced"]!).IsFalse();

        var textRun = Run(["graph", solution]);
        await Assert.That(textRun.Exit).IsEqualTo(0);
        await Assert.That(textRun.Out).Contains("A/A.csproj -> B/B.csproj");
        await Assert.That(textRun.Out).Contains("unreferenced:");
        await Assert.That(textRun.Out).Contains("C/C.csproj");
    }

    [Test]
    public async Task Graph_ProjectFile_IncludesTransitiveReferences() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "C/C.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        Write(dir, "B/B.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"../C/C.csproj\" /></ItemGroup></Project>");
        var a = Write(dir, "A/A.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"../B/B.csproj\" /></ItemGroup></Project>");

        var run = Run(["graph", a, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var json = JsonNode.Parse(run.Out)!;
        await Assert.That(json["projects"]!.AsArray().Select(project => (string)project!["path"]!).ToList())
            .IsEquivalentTo(new[] { "A/A.csproj", "B/B.csproj", "C/C.csproj" });
        await Assert.That(json["edges"]!.AsArray().Count).IsEqualTo(2);
        await Assert.That(json["unreferenced"]!.AsArray().Select(item => (string)item!).ToList())
            .IsEquivalentTo(new[] { "A/A.csproj" });
    }

    [Test]
    public async Task Graph_BadInput_ExitsOne() {
        var dir = HostingTestSupport.TempDir();
        var malformed = Write(dir, "bad.slnx", "<Solution");
        var text = Write(dir, "notes.txt", "not a project graph");
        foreach (var args in new[] { new[] { "graph", Path.Combine(dir, "missing.slnx") }, ["graph", malformed], ["graph", text] }) {
            var run = Run(args);
            await Assert.That(run.Exit).IsEqualTo(1).Because(string.Join(' ', args));
            await Assert.That(run.Out).IsEmpty();
            await Assert.That(run.Err).StartsWith("poly: ");
        }
    }

    [Test]
    public async Task Dead_ReportsUnreachableStagesSubscriptionAndNeverAssignedField() {
        var dir = HostingTestSupport.TempDir();
        var file = DeadSample(dir);

        var jsonRun = Run(["dead", file, "--format", "json"]);
        await Assert.That(jsonRun.Exit).IsEqualTo(0).Because(jsonRun.Err);
        var json = JsonNode.Parse(jsonRun.Out)!;
        await Assert.That((int)json["summary"]!["unreachableStages"]!).IsEqualTo(2);
        await Assert.That((int)json["summary"]!["unreachableSubscriptions"]!).IsEqualTo(1);
        await Assert.That((int)json["summary"]!["neverAssignedProperties"]!).IsEqualTo(1);
        var issues = json["issues"]!.AsArray();
        await Assert.That(issues.Any(item => (string)item!["kind"]! == "unreachable-stage"
            && (string)item["entity"]! == "Owner" && (string)item["stage"]! == "Ghost")).IsTrue();
        await Assert.That(issues.Any(item => (string)item!["kind"]! == "unreachable-stage"
            && (string)item["entity"]! == "Item" && (string)item["stage"]! == "Dead")).IsTrue();
        await Assert.That(issues.Any(item => (string)item!["kind"]! == "unreachable-subscription"
            && (string)item["entity"]! == "Owner")).IsTrue();
        await Assert.That(issues.Any(item => (string)item!["kind"]! == "never-assigned-property"
            && (string)item["entity"]! == "Owner" && (string)item["property"]! == "Never")).IsTrue();
        await Assert.That(issues.Any(item => (string)item!["stage"]! == "Done" || (string?)item["property"] == "Title")).IsFalse();

        var textRun = Run(["dead", file]);
        await Assert.That(textRun.Exit).IsEqualTo(0);
        await Assert.That(textRun.Out).Contains("unreachable-stage");
        await Assert.That(textRun.Out).Contains("Owner.Never");
        await Assert.That(textRun.Out).Contains("summary: 4 issue(s)");
    }

    [Test]
    public async Task Dead_DirectoryAndStdin_ReadDomainsAndInvalidInputExitsOne() {
        var dir = HostingTestSupport.TempDir();
        DeadSample(dir);
        var valid = Run(["dead", dir, "--format", "json"]);
        await Assert.That(valid.Exit).IsEqualTo(0).Because(valid.Err);
        await Assert.That((int)JsonNode.Parse(valid.Out)!["summary"]!["issues"]!).IsEqualTo(4);

        var stdin = Run(["dead", "--format", "json"], "domain Piped\n\nThing: entity {\n  Name: Text\n}\n");
        await Assert.That(stdin.Exit).IsEqualTo(0).Because(stdin.Err);
        await Assert.That((int)JsonNode.Parse(stdin.Out)!["summary"]!["neverAssignedProperties"]!).IsEqualTo(0);

        var bad = Write(dir, "bad.poly", "not a domain @");
        var badRun = Run(["dead", bad]);
        await Assert.That(badRun.Exit).IsEqualTo(1);
        await Assert.That(badRun.Out).IsEmpty();
        await Assert.That(badRun.Err).StartsWith("poly: ");
    }

    [Test]
    public async Task Dead_CreateInitializedAndRequiredProperties_AreNotFlagged() {
        var dir = HostingTestSupport.TempDir();
        var file = Write(dir, "authoring.poly", """
            domain Authoring
            uses persistence

            Document: entity key(Id) {
              Id: Text unique
              Name: Text
              Kind: Text default("x")
              OptionalBound: Text optional
              OptionalUnset: Text optional
              proposals: many Proposal
              CreateOne: action (proposalId: Text) {
                create in proposals { Id: proposalId  Kind: "made" }
              }
            }

            Proposal: entity key(Id) {
              Id: Text unique
              Kind: Text
              document: Document
            }
            """);

        var run = Run(["dead", file, "--format", "json"]);
        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var json = JsonNode.Parse(run.Out)!;
        await Assert.That((int)json["summary"]!["neverAssignedProperties"]!).IsEqualTo(2);
        var flagged = json["issues"]!.AsArray()
            .Where(item => (string)item!["kind"]! == "never-assigned-property")
            .Select(item => (string)item!["entity"]! + "." + (string)item["property"]!)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        await Assert.That(flagged).IsEquivalentTo(new[] {
            "Document.OptionalBound",
            "Document.OptionalUnset",
        });
    }

    [Test]
    public async Task Dead_GeneratedPrefixedIdentity_IsNotFlaggedAsNeverAssigned() {
        var dir = HostingTestSupport.TempDir();
        var file = Write(dir, "minted.poly", """
            domain Minted
            uses persistence

            Item: entity key(Id) {
              Id: Text unique prefixed("item_")
              Label: Text
            }
            """);

        var run = Run(["dead", file, "--format", "json"]);
        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var json = JsonNode.Parse(run.Out)!;
        await Assert.That((int)json["summary"]!["neverAssignedProperties"]!).IsEqualTo(0);
    }

    [Test]
    public async Task Eval_Expression_ReportsFoldedNodeResultTypeAndValue() {
        var jsonRun = Run(["eval", "1 + 2 * 3", "--format", "json"]);
        await Assert.That(jsonRun.Exit).IsEqualTo(0).Because(jsonRun.Err);
        var json = JsonNode.Parse(jsonRun.Out)!;
        await Assert.That((bool)json["success"]!).IsTrue();
        await Assert.That((string)json["foldedNode"]!).Contains("7");
        await Assert.That(json["foldedNode"]!.GetValue<string>()).DoesNotContain("2 * 3");
        await Assert.That((string)json["resultType"]!).IsEqualTo("System.Int32");
        await Assert.That((string)json["value"]!).IsEqualTo("7");
        await Assert.That(json["diagnostics"]!.AsArray().Count).IsEqualTo(0);

        var textRun = Run(["eval", "int x = 5; x * 2"]);
        await Assert.That(textRun.Exit).IsEqualTo(0).Because(textRun.Err);
        await Assert.That(textRun.Out).Contains("folded:");
        await Assert.That(textRun.Out).Contains("result type: System.Int32");
        await Assert.That(textRun.Out).Contains("value: 10");

        var exprRun = Run(["eval", "--expr", "40 + 2", "--format", "json"]);
        await Assert.That(exprRun.Exit).IsEqualTo(0);
        await Assert.That((string)JsonNode.Parse(exprRun.Out)!["value"]!).IsEqualTo("42");

        var stdinRun = Run(["eval", "--format", "json"], "6 * 7");
        await Assert.That(stdinRun.Exit).IsEqualTo(0);
        await Assert.That((string)JsonNode.Parse(stdinRun.Out)!["value"]!).IsEqualTo("42");
    }

    [Test]
    public async Task Eval_InvalidSnippet_ReportsDiagnosticsAndExitsOne() {
        var jsonRun = Run(["eval", "1 +", "--format", "json"]);
        await Assert.That(jsonRun.Exit).IsEqualTo(1);
        var json = JsonNode.Parse(jsonRun.Out)!;
        await Assert.That((bool)json["success"]!).IsFalse();
        await Assert.That(json["foldedNode"]).IsNull();
        await Assert.That(json["diagnostics"]!.AsArray().Count).IsGreaterThan(0);

        var textRun = Run(["eval", "missingName + 1"]);
        await Assert.That(textRun.Exit).IsEqualTo(1);
        await Assert.That(textRun.Out).Contains("1:1  error CS0103  ");

        var badFormat = Run(["eval", "1 + 1", "--format", "xml"]);
        await Assert.That(badFormat.Exit).IsEqualTo(1);
        await Assert.That(badFormat.Out).IsEmpty();
        await Assert.That(badFormat.Err).StartsWith("poly: ");
    }

    [Test]
    public async Task Refs_ExtensionMethodCalledInReducedForm_ReportsCallSite() {
        var dir = HostingTestSupport.TempDir();
        var file = Write(dir, "a.cs", """
            namespace Demo;
            public static class Ext { public static int Twice(this int x) => x * 2; }
            public class U { public int M() => 3.Twice(); }
            """);
        var run = Run(["refs", "Twice", file, "--callers", "--format", "json"]);
        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        await Assert.That(JsonNode.Parse(run.Out)!["references"]!.AsArray().Count).IsEqualTo(1).Because(run.Out);
    }

    // refs binds only names that can carry the symbol and formats only candidates that can match; these are the forms
    // that do not carry the symbol's own name.
    [Test]
    public async Task Refs_FormsWithoutTheSymbolsName_StillResolveAndReport() {
        var dir = HostingTestSupport.TempDir();
        var file = Write(dir, "a.cs", """
            using Alias = Demo.Foo;
            namespace Demo;
            public class Foo { }
            public class U {
                public void M(int? limit = null) {
                    var made = Make();
                    Alias other = made;
                }
                private static Foo Make() => new();
            }
            """);

        var type = Run(["refs", "Foo", file, "--format", "json"]);
        await Assert.That(type.Exit).IsEqualTo(0).Because(type.Err);
        var typeLines = JsonNode.Parse(type.Out)!["references"]!.AsArray()
            .Where(static hit => (string)hit!["kind"]! == "type").Select(static hit => (int)hit!["line"]!).ToList();
        await Assert.That(typeLines).Contains(6).Because(type.Out);
        await Assert.That(typeLines).Contains(7).Because(type.Out);

        var keyword = Run(["refs", "string", file, "--format", "json"]);
        await Assert.That(keyword.Exit).IsEqualTo(0).Because(keyword.Err);
        await Assert.That((string)JsonNode.Parse(keyword.Out)!["symbolKind"]!).IsEqualTo("NamedType");

        var parameter = Run(["refs", "int? limit = null", file, "--format", "json"]);
        await Assert.That(parameter.Exit).IsEqualTo(0).Because(parameter.Err);
        await Assert.That(JsonNode.Parse(parameter.Out)!["references"]!.AsArray()
            .Any(static hit => (string)hit!["kind"]! == "declaration" && (int)hit["line"]! == 5)).IsTrue().Because(parameter.Out);
    }

    [Test]
    public async Task Refs_Constructor_ReportsObjectCreationCallSite() {
        var dir = HostingTestSupport.TempDir();
        var file = Write(dir, "a.cs", """
            namespace Demo;
            public class Foo { public Foo(int x) { } }
            public class U { public Foo M() => new Foo(1); }
            """);
        var run = Run(["refs", "Foo.Foo", file, "--callers", "--format", "json"]);
        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        await Assert.That(JsonNode.Parse(run.Out)!["references"]!.AsArray().Count).IsEqualTo(1).Because(run.Out);
    }

    [Test]
    public async Task Refs_AttributeClass_ReportsAttributeUsage() {
        var dir = HostingTestSupport.TempDir();
        var file = Write(dir, "a.cs", """
            namespace Demo;
            public sealed class MarkerAttribute : System.Attribute { }
            [Marker] public class U { }
            """);
        var run = Run(["refs", "MarkerAttribute", file, "--format", "json"]);
        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        await Assert.That(JsonNode.Parse(run.Out)!["references"]!.AsArray().Any(item => (int)item!["line"]! == 3)).IsTrue().Because(run.Out);
    }

    [Test]
    public async Task Refs_TypeWithExplicitConstructor_ResolvesToTheType() {
        var dir = HostingTestSupport.TempDir();
        var file = Write(dir, "foo.cs", """
            namespace Demo;
            public class Foo { public Foo(int x) { } }
            public class U { public Foo M() => new Foo(1); }
            """);

        var typeRun = Run(["refs", "Foo", file, "--format", "json"]);
        await Assert.That(typeRun.Exit).IsEqualTo(0).Because(typeRun.Err);
        var typeAnswer = JsonNode.Parse(typeRun.Out)!;
        await Assert.That((string)typeAnswer["symbolKind"]!).IsEqualTo("NamedType");
        await Assert.That((string)typeAnswer["symbol"]!).IsEqualTo("Demo.Foo");

        var constructorRun = Run(["refs", "Foo(int)", file, "--callers", "--format", "json"]);
        await Assert.That(constructorRun.Exit).IsEqualTo(0).Because(constructorRun.Err);
        await Assert.That(JsonNode.Parse(constructorRun.Out)!["references"]!.AsArray().Count).IsEqualTo(1);
    }

    [Test]
    public async Task Refs_UnresolvedQualifiedSymbol_SuggestsNearbyContainer() {
        var dir = HostingTestSupport.TempDir();
        var file = Write(dir, "Emitter.Records.cs", """
            namespace Demo;
            public static partial class Emitter {
                private sealed class Dispatcher {
                    public static int Lookup(int x) => x;
                }
                public static int Use() => Dispatcher.Lookup(1);
            }
            public class Unrelated { public int Reach() => 0; }
            """);

        var request = new SourcePackageRequest("Demo", dir, ["Emitter.Records.cs"], references: RoslynPackage.Core);

        var wrongFileQualifier = Run(["refs", "Emitter.Records.Lookup", file]);
        await Assert.That(wrongFileQualifier.Exit).IsEqualTo(1);
        await Assert.That(wrongFileQualifier.Out).IsEmpty();
        await Assert.That(wrongFileQualifier.Err).StartsWith("poly: ");
        await Assert.That(wrongFileQualifier.Err).Contains("Demo.Emitter.Dispatcher.Lookup");
        await Assert.That(wrongFileQualifier.Err).DoesNotContain("Unrelated");

        var qualifierMiss = Assert.Throws<SymbolNotFoundException>(() =>
            CSharpReviewQueries.References(request, "Emitter.Records.Lookup"));
        await Assert.That(qualifierMiss.Query).IsEqualTo("Emitter.Records.Lookup");
        await Assert.That(qualifierMiss.Candidates).Contains("Demo.Emitter.Dispatcher.Lookup(int)");
        await Assert.That(qualifierMiss.Candidates.Any(candidate => candidate.Contains("Unrelated"))).IsFalse();

        var typo = Run(["refs", "Emitter.Dispatcher.Lookp", file]);
        await Assert.That(typo.Exit).IsEqualTo(1);
        await Assert.That(typo.Out).IsEmpty();
        await Assert.That(typo.Err).StartsWith("poly: ");
        var typoMiss = Assert.Throws<SymbolNotFoundException>(() =>
            CSharpReviewQueries.References(request, "Emitter.Dispatcher.Lookp"));
        await Assert.That(typoMiss.Query).IsEqualTo("Emitter.Dispatcher.Lookp");
        await Assert.That(typoMiss.Candidates).Contains("Demo.Emitter.Dispatcher.Lookup(int)");

        var resolved = Run(["refs", "Demo.Emitter.Dispatcher.Lookup", file, "--format", "json"]);
        await Assert.That(resolved.Exit).IsEqualTo(0).Because(resolved.Err);
        await Assert.That(JsonNode.Parse(resolved.Out)!["references"]!.AsArray()
            .Any(item => (string)item!["kind"]! == "call")).IsTrue();

        var missing = Run(["refs", "NoSuchSymbolHere", file]);
        await Assert.That(missing.Exit).IsEqualTo(1);
        await Assert.That(missing.Out).IsEmpty();
        await Assert.That(missing.Err).StartsWith("poly: ");
        var bareMiss = Assert.Throws<SymbolNotFoundException>(() => CSharpReviewQueries.References(request, "NoSuchSymbolHere"));
        await Assert.That(bareMiss.Query).IsEqualTo("NoSuchSymbolHere");
        await Assert.That(bareMiss.Candidates).IsEmpty();
    }

    // ResolveSymbol skips declarations whose name cannot match the query; an unresolved qualified query still
    // scores those declarations so near-match hints stay complete.
    [Test]
    public async Task Refs_UnresolvedQualifiedSymbol_SuggestsDeclarationsSkippedByPrefilter() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "a.cs", """
            namespace Demo;
            public class Widget {
                public int Counter;
                public int Use(int limit) { int local = 1; return Counter + limit + local; }
            }
            """);

        var request = new SourcePackageRequest("Demo", dir, ["a.cs"], references: RoslynPackage.Core);

        var fieldMiss = Assert.Throws<SymbolNotFoundException>(() =>
            CSharpReviewQueries.References(request, "Demo.Widget.Counterr"));
        await Assert.That(fieldMiss.Candidates).Contains("Demo.Widget.Counter");

        var localMiss = Assert.Throws<SymbolNotFoundException>(() =>
            CSharpReviewQueries.References(request, "Demo.Widget.locl"));
        await Assert.That(localMiss.Candidates).Contains("local");
    }

    [Test]
    public async Task Refs_ExplicitInterfaceProperty_ResolvesByShortDisplayName() {
        var dir = HostingTestSupport.TempDir();
        var file = Write(dir, "a.cs", """
            namespace Demo;
            public class Bar : System.Collections.IEnumerator {
                object System.Collections.IEnumerator.Current => 1;
                public bool MoveNext() => false;
                public void Reset() { }
            }
            """);

        var run = Run(["refs", "Bar.IEnumerator.Current", file, "--format", "json"]);
        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        await Assert.That(JsonNode.Parse(run.Out)!["references"]!.AsArray()
            .Any(static hit => (string)hit!["kind"]! == "declaration" && (int)hit["line"]! == 3)).IsTrue().Because(run.Out);
    }

    [Test]
    public async Task Refs_AttributeConstructor_ReportsShortNameReferenceInsideQualifiedAttribute() {
        var dir = HostingTestSupport.TempDir();
        var file = Write(dir, "a.cs", """
            namespace Demo;
            public sealed class FooAttribute : System.Attribute { public FooAttribute() { } }
            [Demo.Foo] public class U { }
            """);

        var run = Run(["refs", "Demo.FooAttribute.FooAttribute()", file, "--format", "json"]);
        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var references = JsonNode.Parse(run.Out)!["references"]!.AsArray();
        await Assert.That(references.Any(static hit =>
            (string)hit!["kind"]! == "call" && (string)hit["text"]! == "Demo.Foo" && (int)hit["line"]! == 3)).IsTrue().Because(run.Out);
        await Assert.That(references.Any(static hit =>
            (string)hit!["kind"]! == "reference" && (string)hit["text"]! == "Foo" && (int)hit["line"]! == 3)).IsTrue().Because(run.Out);
    }

    [Test]
    public async Task Refs_MetadataNestedTypesGenericSignaturesAndNearMatchMethodCandidates() {
        var dir = HostingTestSupport.TempDir();
        var file = Write(dir, "Use.cs", """
            using System.Collections.Generic;
            namespace Shop;
            class Repo {
                void Save(System.IO.Stream s) { }
                void Load(int id) { }
                void Uses() {
                    var xs = new List<int>();
                    xs.Add(1);
                    var e = xs.GetEnumerator();
                    e.MoveNext();
                    var folder = System.Environment.SpecialFolder.Desktop;
                }
            }
            """);

        foreach (var query in (string[])[
            "System.Environment.SpecialFolder.Desktop",
            "Environment.SpecialFolder.Desktop",
            "SpecialFolder.Desktop",
            "System.Collections.Generic.List<T>.Enumerator.MoveNext()",
            "System.Collections.Generic.List<T>.Add(T)",
            "System.Collections.Generic.List<T>.this[int]",
        ]) {
            var run = Run(["refs", query, file, "--format", "json"]);
            await Assert.That(run.Exit).IsEqualTo(0).Because($"{query}: {run.Err}");
            await Assert.That((string)JsonNode.Parse(run.Out)!["status"]!).IsEqualTo("resolved").Because($"{query}: {run.Out}");
        }

        var save = Run(["refs", "Shop.Repo.Sav", file]);
        await Assert.That(save.Exit).IsEqualTo(1);
        await Assert.That(save.Err).Contains("Shop.Repo.Save(System.IO.Stream)").Because(save.Err);
        var load = Run(["refs", "Shop.Repo.Lod", file]);
        await Assert.That(load.Exit).IsEqualTo(1);
        await Assert.That(load.Err).Contains("Shop.Repo.Load(int)").Because(load.Err);
    }

    [Test]
    public async Task Refs_WithReference_ResolvesMetadataSymbolAndReportsCallSites() {
        var dir = HostingTestSupport.TempDir();
        var source = Write(dir, "a.cs", """
            using Poly.Compilation;
            public class C {
                public object Kind() => typeof(HostCompilation);
                public HostCompilation Make() => HostCompilation.CreateCompiler(null!, null!, null);
            }
            """);

        var jsonRun = Run(["refs", "Poly.Compilation.HostCompilation", dir, "--reference", AppContext.BaseDirectory, "--format", "json"]);
        await Assert.That(jsonRun.Exit).IsEqualTo(0).Because(jsonRun.Err);
        var answer = JsonNode.Parse(jsonRun.Out)!;
        await Assert.That((string)answer["symbol"]!).IsEqualTo("Poly.Compilation.HostCompilation");
        var references = answer["references"]!.AsArray();
        await Assert.That(references.Any(static hit => (string)hit!["file"]! == "a.cs" && (string)hit["kind"]! == "type")).IsTrue().Because(jsonRun.Out);
        await Assert.That(references.Any(static hit => (string)hit!["kind"]! == "declaration (metadata)"
            && (string)hit["file"]! == "Poly.Compilation.dll")).IsTrue().Because(jsonRun.Out);

        var textRun = Run(["refs", "Poly.Compilation.HostCompilation", dir, "--reference", AppContext.BaseDirectory]);
        await Assert.That(textRun.Exit).IsEqualTo(0).Because(textRun.Err);
        await Assert.That(textRun.Out).Contains("declaration (metadata) Poly.Compilation.dll");
        await Assert.That(textRun.Out).Contains("a.cs:");

        var callerRun = Run(["refs", "Poly.Compilation.HostCompilation.CreateCompiler", dir, "--reference", AppContext.BaseDirectory, "--callers", "--format", "json"]);
        await Assert.That(callerRun.Exit).IsEqualTo(0).Because(callerRun.Err);
        await Assert.That(JsonNode.Parse(callerRun.Out)!["references"]!.AsArray().Any(static hit =>
            (string)hit!["file"]! == "a.cs" && (string)hit["kind"]! == "call")).IsTrue().Because(callerRun.Out);
        _ = source;
    }

    [Test]
    public async Task Eval_LocalFunction_FailsClosedWithPositionedUnsupportedConstruct() {
        var jsonRun = Run(["eval", "int G(int n) => n + 1; return G(10);", "--format", "json"]);

        await Assert.That(jsonRun.Exit).IsEqualTo(1);
        var diagnostics = JsonNode.Parse(jsonRun.Out)!["diagnostics"]!.AsArray();
        var diagnostic = diagnostics.Single()!;
        await Assert.That((string)diagnostic["severity"]!).IsEqualTo("error");
        await Assert.That((string)diagnostic["code"]!).IsEqualTo("UnsupportedConstruct");
        await Assert.That((string)diagnostic["message"]!).Contains("Local function");
        await Assert.That(((int)diagnostic["line"]!, (int)diagnostic["column"]!)).IsEqualTo((1, 1));
        await Assert.That(diagnostics.Any(static item => ((string)item!["message"]!).Contains("not declared"))).IsFalse();

        var textRun = Run(["eval", "int G(int n) => n + 1; return G(10);"]);
        await Assert.That(textRun.Exit).IsEqualTo(1);
        await Assert.That(textRun.Out).StartsWith("1:1  error UnsupportedConstruct  ");
    }

    [Test]
    public async Task Eval_Diagnostics_AreStructuredObjectsWithPositionAndCode() {
        var undeclaredRun = Run(["eval", "missingName + 1", "--format", "json"]);
        await Assert.That(undeclaredRun.Exit).IsEqualTo(1);
        var undeclared = JsonNode.Parse(undeclaredRun.Out)!["diagnostics"]!.AsArray().Single()!;
        await Assert.That((string)undeclared["severity"]!).IsEqualTo("error");
        await Assert.That((string)undeclared["code"]!).IsEqualTo("CS0103");
        await Assert.That((string)undeclared["message"]!).Contains("not declared");
        await Assert.That(((int)undeclared["line"]!, (int)undeclared["column"]!)).IsEqualTo((1, 1));
        await Assert.That(undeclared["endLine"]!.GetValue<int>()).IsEqualTo(1);
        await Assert.That(undeclared["endColumn"]!.GetValue<int>()).IsGreaterThan(1);

        var grammarRun = Run(["eval", "new int[]{1,2,3}", "--format", "json"]);
        await Assert.That(grammarRun.Exit).IsEqualTo(1);
        var grammar = JsonNode.Parse(grammarRun.Out)!["diagnostics"]!.AsArray().Single()!;
        await Assert.That((string)grammar["code"]!).IsEqualTo("GrammarException");
        await Assert.That((string)grammar["message"]!).DoesNotContain("(line ");
        await Assert.That(((int)grammar["line"]!, (int)grammar["column"]!)).IsEqualTo((1, 10));

        var spacedRun = Run(["eval", "   missingName + 1", "--format", "json"]);
        var spaced = JsonNode.Parse(spacedRun.Out)!["diagnostics"]!.AsArray().Single()!;
        await Assert.That(((int)spaced["line"]!, (int)spaced["column"]!)).IsEqualTo((1, 4));

        var linesRun = Run(["eval", "\n\nmissingName + 1", "--format", "json"]);
        var lines = JsonNode.Parse(linesRun.Out)!["diagnostics"]!.AsArray().Single()!;
        await Assert.That(((int)lines["line"]!, (int)lines["column"]!)).IsEqualTo((3, 1));
    }

    [Test]
    public async Task Outline_SymbolFilterOnGenericType_KeepsDirectMembers() {
        var dir = HostingTestSupport.TempDir();
        var file = Write(dir, "a.cs", """
            namespace Demo;
            public class Repo<T> { public T Get() => default!; }
            """);
        var run = Run(["outline", file, "--symbol", "Repo", "--format", "json"]);
        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        await Assert.That(JsonNode.Parse(run.Out)!.AsArray().Select(item => (string)item!["name"]!).ToList()).Contains("Get").Because(run.Out);
    }
    private static string ImpactSolution(string directory) {
        Write(directory, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
            </Project>
            """);
        Write(directory, "Lib/Target.cs", """
            namespace Lib;
            public class Target {
                public static int Value(int x) => x + 1;
            }
            """);
        Write(directory, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(directory, "App/Use.cs", """
            using Lib;
            public class Use {
                public int Run(int n) => Target.Value(n);
            }
            """);
        Write(directory, "Tests/Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><IsTestProject>true</IsTestProject></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(directory, "Tests/TargetTests.cs", """
            using Lib;
            public class TargetTests {
                public void Uses() { var x = Target.Value(2); }
            }
            """);
        Write(directory, "Unrelated/Unrelated.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(directory, "Unrelated/Target.cs", "namespace Other; public class Target { public static int Value(int x) => x; }");
        return Write(directory, "Test.slnx", """
            <Solution>
              <Project Path="Lib/Lib.csproj" />
              <Project Path="App/App.csproj" />
              <Project Path="Tests/Tests.csproj" />
              <Project Path="Unrelated/Unrelated.csproj" />
            </Solution>
            """);
    }

    [Test]
    public async Task Refs_Solution_ReportsDeclarationGroupsCallersTestsAndDependents() {
        var dir = HostingTestSupport.TempDir();
        var solution = ImpactSolution(dir);

        var jsonRun = Run(["refs", "Lib.Target.Value", solution, "--format", "json"]);

        await Assert.That(jsonRun.Exit).IsEqualTo(0).Because(jsonRun.Err);
        var json = JsonNode.Parse(jsonRun.Out)!;
        await Assert.That((string)json["status"]!).IsEqualTo("resolved");
        await Assert.That((string)json["symbol"]!).IsEqualTo("Lib.Target.Value(int)");
        await Assert.That((string)json["declaringProject"]!).IsEqualTo("Lib/Lib.csproj");
        await Assert.That(json["declaration"]!["file"]!.GetValue<string>()).IsEqualTo("Target.cs");
        var projects = json["projects"]!.AsArray();
        await Assert.That(projects.Select(project => (string)project!["project"]!).ToList())
            .IsEquivalentTo(new[] { "App/App.csproj", "Lib/Lib.csproj", "Tests/Tests.csproj" });
        var app = projects.Single(project => (string)project!["project"]! == "App/App.csproj")!;
        var member = app["files"]!.AsArray().Single()!["members"]!.AsArray().Single()!;
        await Assert.That((string)member["member"]!).IsEqualTo("Use.Run(int)");
        await Assert.That((string)member["references"]!.AsArray().Single()!["kind"]!).IsEqualTo("call");
        await Assert.That(app["isTest"]!.GetValue<bool>()).IsFalse();
        var testsProject = projects.Single(project => (string)project!["project"]! == "Tests/Tests.csproj")!;
        await Assert.That(testsProject["isTest"]!.GetValue<bool>()).IsTrue();
        await Assert.That(json["callers"]!.AsArray().Count).IsEqualTo(2);
        var tests = json["tests"]!.AsArray();
        await Assert.That(tests.Count).IsEqualTo(1);
        await Assert.That((string)tests.Single()!["project"]!).IsEqualTo("Tests/Tests.csproj");
        await Assert.That((string)tests.Single()!["file"]!).IsEqualTo("TargetTests.cs");
        await Assert.That(json["dependentProjects"]!.AsArray().Select(item => (string)item!).ToList())
            .IsEquivalentTo(new[] { "App/App.csproj", "Tests/Tests.csproj" });
        await Assert.That((bool)json["coverage"]!["complete"]!).IsTrue();

        var textRun = Run(["refs", "Lib.Target.Value", solution]);
        await Assert.That(textRun.Exit).IsEqualTo(0).Because(textRun.Err);
        await Assert.That(textRun.Out).Contains("project App/App.csproj");
        await Assert.That(textRun.Out).Contains("Tests (1):");
        await Assert.That(textRun.Out).Contains("Dependent projects (2):");
        await Assert.That(textRun.Out).Contains("Coverage: complete");
    }

    [Test]
    public async Task Refs_Solution_AmbiguousNameReturnsCandidatesInsteadOfGuessing() {
        var dir = HostingTestSupport.TempDir();
        var solution = ImpactSolution(dir);

        var jsonRun = Run(["refs", "Target", solution, "--format", "json"]);

        await Assert.That(jsonRun.Exit).IsEqualTo(1);
        var json = JsonNode.Parse(jsonRun.Out)!;
        await Assert.That((string)json["status"]!).IsEqualTo("ambiguous");
        await Assert.That(json["candidates"]!.AsArray().Select(item => (string)item!).ToList())
            .IsEquivalentTo(new[] { "Lib.Target", "Other.Target" });
        await Assert.That(json["references"]!.AsArray().Count).IsEqualTo(0);

        var textRun = Run(["refs", "Target", solution]);
        await Assert.That(textRun.Exit).IsEqualTo(1);
        await Assert.That(textRun.Err).Contains("Lib.Target").And.Contains("Other.Target");
    }

    [Test]
    public async Task Refs_Solution_CoverageLedgerRecordsMissingProjectReference() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Missing/Missing.csproj" /></ItemGroup>
            </Project>
            """);
        Write(dir, "App/Thing.cs", "public class Thing { public int Value() => 1; public int Use() => Value(); }");
        var project = Path.Combine(dir, "App", "App.csproj");

        var run = Run(["refs", "Thing.Value", project, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var json = JsonNode.Parse(run.Out)!;
        await Assert.That(json["references"]!.AsArray().Any(item => (string)item!["kind"]! == "call")).IsTrue();
        await Assert.That((bool)json["coverage"]!["complete"]!).IsFalse();
        await Assert.That(json["coverage"]!["entries"]!.AsArray().Any(entry =>
            (string)entry!["kind"]! == "ReferenceUnresolved"
            && ((string)entry["construct"]!).Contains("Missing.csproj"))).IsTrue().Because(run.Out);
    }

    [Test]
    public async Task Refs_Project_ReportsProjectRelativeFilesAndProjectMode() {
        var dir = HostingTestSupport.TempDir();
        ImpactSolution(dir);
        var project = Path.Combine(dir, "App", "App.csproj");

        var run = Run(["refs", "Lib.Target.Value", project, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var json = JsonNode.Parse(run.Out)!;
        await Assert.That((string)json["mode"]!).IsEqualTo("workspace");
        var hit = json["references"]!.AsArray().Single(item => (string)item!["kind"]! == "call")!;
        await Assert.That((string)hit["file"]!).IsEqualTo("Use.cs");
        await Assert.That((string)hit["project"]!).IsEqualTo("App/App.csproj");
    }

    [Test]
    public async Task Refs_Solution_ConsumerAliasIsSearchedAndReported() {
        var dir = HostingTestSupport.TempDir();
        var solution = ImpactSolution(dir);
        Write(dir, "App/Alias.cs", """
            using T = Lib.Target;
            public class AliasUse {
                public int Run() => T.Value(3);
            }
            """);

        var run = Run(["refs", "Lib.Target", solution, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var json = JsonNode.Parse(run.Out)!;
        await Assert.That(json["references"]!.AsArray().Any(hit =>
            (string)hit!["project"]! == "App/App.csproj"
            && (string)hit["file"]! == "Alias.cs"
            && (string)hit["kind"]! == "type")).IsTrue().Because(run.Out);
    }

    [Test]
    public async Task Refs_Solution_ReferencesThroughFactoryVarAndChainedCallsAreFound() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(dir, "Lib/Widget.cs", "namespace L; public class Widget { public void Ping() { } }");
        Write(dir, "Lib/Factory.cs", "namespace L; public static class Factory { public static Widget Make() => new Widget(); }");
        Write(dir, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(dir, "App/Use.cs", """
            using L;
            public class U {
                public void Direct(Widget w) { w.Ping(); }
                public void ViaFactory() { var w = Factory.Make(); w.Ping(); }
                public void Chained() { Factory.Make().Ping(); }
            }
            """);
        var solution = Write(dir, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);

        var run = Run(["refs", "L.Widget.Ping", solution, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var calls = JsonNode.Parse(run.Out)!["references"]!.AsArray()
            .Where(static hit => (string)hit!["kind"]! == "call").ToList();
        await Assert.That(calls.Count).IsEqualTo(3).Because(run.Out);
        await Assert.That(calls.Select(hit => (string)hit!["member"]!).ToList())
            .IsEquivalentTo(new[] { "U.Chained()", "U.Direct(Widget)", "U.ViaFactory()" });
    }

    [Test]
    public async Task Refs_Solution_SameFqnInTwoProjectsIsAmbiguousWithProjects() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>
            """);
        Write(dir, "Lib/Helper.cs", "namespace N; internal static class Helper { public static void Run() { } }");
        Write(dir, "Lib/Use.cs", "public class LibUse { public void A() => N.Helper.Run(); }");
        Write(dir, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(dir, "App/Helper.cs", "namespace N; internal static class Helper { public static void Run() { } }");
        Write(dir, "App/Use.cs", "public class AppUse { public void B() => N.Helper.Run(); }");
        var solution = Write(dir, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);

        var run = Run(["refs", "N.Helper.Run", solution, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(1);
        var json = JsonNode.Parse(run.Out)!;
        await Assert.That((string)json["status"]!).IsEqualTo("ambiguous");
        var candidates = json["candidates"]!.AsArray().Select(item => (string)item!).ToList();
        await Assert.That(candidates.Count).IsEqualTo(2).Because(run.Out);
        await Assert.That(candidates.Any(candidate => candidate.Contains("Lib/Lib.csproj"))).IsTrue();
        await Assert.That(candidates.Any(candidate => candidate.Contains("App/App.csproj"))).IsTrue();
    }

    [Test]
    public async Task Refs_Solution_DefineOptionAppliesToWorkspaceCompilation() {
        var dir = HostingTestSupport.TempDir();
        ImpactSolution(dir);
        Write(dir, "App/Defined.cs", """
            using Lib;
            public class Defined {
            #if ONLY_WITH_DEFINE
                public int Run() => Target.Value(5);
            #endif
            }
            """);
        var solution = Path.Combine(dir, "Test.slnx");

        var plain = Run(["refs", "Lib.Target.Value", solution, "--format", "json"]);
        await Assert.That(plain.Exit).IsEqualTo(0).Because(plain.Err);
        await Assert.That(JsonNode.Parse(plain.Out)!["references"]!.AsArray()
            .Any(hit => (string)hit!["file"]! == "Defined.cs")).IsFalse();

        var defined = Run(["refs", "Lib.Target.Value", solution, "--define", "ONLY_WITH_DEFINE", "--format", "json"]);
        await Assert.That(defined.Exit).IsEqualTo(0).Because(defined.Err);
        await Assert.That(JsonNode.Parse(defined.Out)!["references"]!.AsArray()
            .Any(hit => (string)hit!["file"]! == "Defined.cs" && (string)hit["kind"]! == "call")).IsTrue().Because(defined.Out);
    }

    [Test]
    public async Task Refs_Package_AmbiguousCandidatesKeepSignaturesIntact() {
        var dir = HostingTestSupport.TempDir();
        var file = Write(dir, "a.cs", "class C { void M(int a, int b) { } void M(string a, string b) { } void U() { M(1, 2); } }");

        var run = Run(["refs", "C.M", file]);

        await Assert.That(run.Exit).IsEqualTo(1);
        await Assert.That(run.Err).Contains("C.M(int, int)").And.Contains("C.M(string, string)");
    }

    private static string AccessibilitySolution(string directory, bool friend) {
        Write(directory, "Lib/Lib.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup>{(friend ? "<InternalsVisibleTo Include=\"App\" />" : "")}</ItemGroup>
            </Project>
            """);
        Write(directory, "Lib/Widget.cs", """
            namespace L;
            public class Widget {
                public int PublicValue() => 1;
                private int PrivateValue() => 2;
                internal int InternalValue() => 3;
                public int UsePrivate() => PrivateValue();
                public int UseInternal() => InternalValue();
            }
            """);
        Write(directory, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(directory, "App/Use.cs", friend ? """
            using L;
            public class Use {
                public int Run(Widget w) => w.PublicValue() + w.InternalValue();
            }
            """ : """
            using L;
            public class Use {
                public int Run(Widget w) => w.PublicValue();
            }
            """);
        return Write(directory, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);
    }

    [Test]
    public async Task Refs_Solution_PrivateAndInternalMembersListOnlyReachableProjects() {
        var dir = HostingTestSupport.TempDir();
        var solution = AccessibilitySolution(dir, friend: false);

        foreach (var symbol in (string[])["L.Widget.PrivateValue", "L.Widget.InternalValue"]) {
            var run = Run(["refs", symbol, solution, "--format", "json"]);
            await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
            var json = JsonNode.Parse(run.Out)!;
            await Assert.That(json["dependentProjects"]!.AsArray().Count).IsEqualTo(0).Because(symbol);
            await Assert.That(json["references"]!.AsArray().All(hit => (string)hit!["project"]! == "Lib/Lib.csproj")).IsTrue().Because(symbol);
        }

        var publicRun = Run(["refs", "L.Widget.PublicValue", solution, "--format", "json"]);
        await Assert.That(publicRun.Exit).IsEqualTo(0).Because(publicRun.Err);
        await Assert.That(JsonNode.Parse(publicRun.Out)!["dependentProjects"]!.AsArray()
            .Select(item => (string)item!).ToList()).IsEquivalentTo(new[] { "App/App.csproj" });

        var friendDir = HostingTestSupport.TempDir();
        var friendSolution = AccessibilitySolution(friendDir, friend: true);
        var friendRun = Run(["refs", "L.Widget.InternalValue", friendSolution, "--format", "json"]);
        await Assert.That(friendRun.Exit).IsEqualTo(0).Because(friendRun.Err);
        var friendJson = JsonNode.Parse(friendRun.Out)!;
        await Assert.That(friendJson["dependentProjects"]!.AsArray().Select(item => (string)item!).ToList())
            .IsEquivalentTo(new[] { "App/App.csproj" });
        await Assert.That(friendJson["references"]!.AsArray().Any(hit =>
            (string)hit!["project"]! == "App/App.csproj" && (string)hit["kind"]! == "call")).IsTrue().Because(friendRun.Out);
    }

    [Test]
    public async Task Refs_Solution_PrivateProtectedIsReachableFromFriendAssemblies() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><InternalsVisibleTo Include="App" /></ItemGroup>
            </Project>
            """);
        Write(dir, "Lib/Widget.cs", """
            namespace L;
            public class Widget {
                private protected int PrivateProtectedValue() => 1;
                public int Use() => PrivateProtectedValue();
            }
            """);
        Write(dir, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(dir, "App/Use.cs", """
            using L;
            public class Use : Widget {
                public int Run() => PrivateProtectedValue();
            }
            """);
        Write(dir, "Other/Other.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(dir, "Other/Other.cs", "using L; public class OtherUse { public int Run() => new Widget().Use(); }");
        var solution = Write(dir, "Test.slnx", """
            <Solution>
              <Project Path="Lib/Lib.csproj" />
              <Project Path="App/App.csproj" />
              <Project Path="Other/Other.csproj" />
            </Solution>
            """);

        var run = Run(["refs", "L.Widget.PrivateProtectedValue", solution, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var json = JsonNode.Parse(run.Out)!;
        await Assert.That(json["dependentProjects"]!.AsArray().Select(item => (string)item!).ToList())
            .IsEquivalentTo(new[] { "App/App.csproj" }).Because(run.Out);
        await Assert.That(json["references"]!.AsArray().Any(hit =>
            (string)hit!["project"]! == "App/App.csproj" && (string)hit["kind"]! == "call")).IsTrue().Because(run.Out);
    }

    [Test]
    public async Task Refs_Solution_ProtectedMemberOfInternalTypeIsInternal() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(dir, "Lib/Widget.cs", """
            namespace L;
            internal class Widget {
                protected int ProtectedValue() => 1;
                public int Use() => ProtectedValue();
            }
            """);
        Write(dir, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(dir, "App/Use.cs", """
            public class Widget { }
            public class Use : Widget { }
            """);
        var solution = Write(dir, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);

        var nonFriend = Run(["refs", "L.Widget.ProtectedValue", solution, "--format", "json"]);
        await Assert.That(nonFriend.Exit).IsEqualTo(0).Because(nonFriend.Err);
        await Assert.That(JsonNode.Parse(nonFriend.Out)!["dependentProjects"]!.AsArray().Count).IsEqualTo(0).Because(nonFriend.Out);

        var friendDir = HostingTestSupport.TempDir();
        Write(friendDir, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><InternalsVisibleTo Include="App" /></ItemGroup>
            </Project>
            """);
        Write(friendDir, "Lib/Widget.cs", """
            namespace L;
            internal class Widget {
                protected int ProtectedValue() => 1;
                public int Use() => ProtectedValue();
            }
            """);
        Write(friendDir, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(friendDir, "App/Use.cs", """
            using L;
            public class Use : Widget {
                public int Run() => ProtectedValue();
            }
            """);
        var friendSolution = Write(friendDir, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);
        var friend = Run(["refs", "L.Widget.ProtectedValue", friendSolution, "--format", "json"]);
        await Assert.That(friend.Exit).IsEqualTo(0).Because(friend.Err);
        var friendJson = JsonNode.Parse(friend.Out)!;
        await Assert.That(friendJson["dependentProjects"]!.AsArray().Select(item => (string)item!).ToList())
            .IsEquivalentTo(new[] { "App/App.csproj" }).Because(friend.Out);
        await Assert.That(friendJson["references"]!.AsArray().Any(hit =>
            (string)hit!["project"]! == "App/App.csproj" && (string)hit["kind"]! == "call")).IsTrue().Because(friend.Out);
    }

    [Test]
    public async Task Refs_Solution_ProtectedDerivationFollowsIndirectInheritanceAndAliases() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(dir, "Lib/Widget.cs", """
            namespace L;
            public class Base {
                protected int Value() => 1;
                public int Use() => Value();
            }
            public class Middle : Base { }
            """);
        Write(dir, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(dir, "App/Use.cs", """
            using B = L.Base;
            public class Deep : L.Middle {
                public int Run() => Value();
            }
            public class AliasUse : B {
                public int Run() => Value();
            }
            """);
        var solution = Write(dir, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);

        var run = Run(["refs", "L.Base.Value", solution, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var json = JsonNode.Parse(run.Out)!;
        await Assert.That(json["dependentProjects"]!.AsArray().Select(item => (string)item!).ToList())
            .IsEquivalentTo(new[] { "App/App.csproj" }).Because(run.Out);
        await Assert.That(json["references"]!.AsArray().Count(hit =>
            (string)hit!["project"]! == "App/App.csproj" && (string)hit["kind"]! == "call")).IsEqualTo(2).Because(run.Out);
    }

    [Test]
    public async Task Refs_Solution_SettingsFromPropsTargetsAndImportedFilesDriveReachability() {
        foreach (var kind in (string[])["props", "targets", "import"]) {
            var dir = HostingTestSupport.TempDir();
            var settings = """
                <Project>
                  <PropertyGroup><AssemblyName>CustomLib</AssemblyName></PropertyGroup>
                  <ItemGroup><InternalsVisibleTo Include="CustomApp" /></ItemGroup>
                </Project>
                """;
            var import = "";
            if (kind == "props") {
                Write(dir, "Lib/Directory.Build.props", settings);
            }
            else if (kind == "targets") {
                Write(dir, "Lib/Directory.Build.targets", settings);
            }
            else {
                Write(dir, "Lib/Shared.props", settings);
                import = """<Import Project="Shared.props" />""";
            }
            Write(dir, "Lib/Lib.csproj", $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  {import}
                  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            Write(dir, "Lib/Widget.cs", """
                namespace L;
                public class Widget {
                    internal int InternalValue() => 1;
                    public int Use() => InternalValue();
                }
                """);
            Write(dir, "App/App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net11.0</TargetFramework><AssemblyName>CustomApp</AssemblyName></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
                </Project>
                """);
            Write(dir, "App/Use.cs", "using L; public class Use { public int Run(Widget w) => w.InternalValue(); }");
            var solution = Write(dir, "Test.slnx", """
                <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
                """);

            var run = Run(["refs", "L.Widget.InternalValue", solution, "--format", "json"]);

            await Assert.That(run.Exit).IsEqualTo(0).Because($"{kind}: {run.Err}");
            var json = JsonNode.Parse(run.Out)!;
            await Assert.That(json["dependentProjects"]!.AsArray().Select(item => (string)item!).ToList())
                .IsEquivalentTo(new[] { "App/App.csproj" }).Because($"{kind}: {run.Out}");
            await Assert.That(json["references"]!.AsArray().Any(hit =>
                (string)hit!["project"]! == "App/App.csproj" && (string)hit["kind"]! == "call")).IsTrue().Because($"{kind}: {run.Out}");
        }
    }

    [Test]
    public async Task Refs_Solution_UnreadableProjectSettingsFallBackToFullClosure() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="Missing.props" />
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(dir, "Lib/Widget.cs", """
            namespace L;
            public class Widget {
                internal int InternalValue() => 1;
            }
            """);
        Write(dir, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(dir, "App/Use.cs", "public class Use { }");
        var solution = Write(dir, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);

        var run = Run(["refs", "L.Widget.InternalValue", solution, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var json = JsonNode.Parse(run.Out)!;
        await Assert.That(json["dependentProjects"]!.AsArray().Select(item => (string)item!).ToList())
            .IsEquivalentTo(new[] { "App/App.csproj" }).Because(run.Out);
    }

    [Test]
    public async Task Refs_Solution_MetadataPrefilterAcceptsGenericQualifiedAndSignatureForms() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(dir, "Lib/Target.cs", "namespace Lib; public class Target { public static int Value() => 1; }");
        var solution = Write(dir, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /></Solution>
            """);

        foreach (var query in (string[])["System.Collections.Generic.List", "System.Console.Out", "System.Math.Max(int, int)"]) {
            var run = Run(["refs", query, solution, "--format", "json"]);
            await Assert.That(run.Exit).IsEqualTo(0).Because($"{query}: {run.Err}");
            await Assert.That((string)JsonNode.Parse(run.Out)!["status"]!).IsEqualTo("resolved").Because($"{query}: {run.Out}");
        }
    }

    [Test]
    public async Task Refs_Solution_SourceDeclarationsAreFoundForEveryMayDeclareKind() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(dir, "Lib/Box.cs", """
            namespace L;
            public class Box {
                public Box(int value) { }
                ~Box() { }
                public int this[int index] => index;
                public static Box operator +(Box left, Box right) => left;
                public void Run() {
                    foreach (var item in new[] { 1 }) {
                        var (designated, other) = (item, 2);
                        int sum = designated + other;
                    }
                }
            }
            """);
        var solution = Write(dir, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /></Solution>
            """);

        foreach (var (query, expectedKind) in ((string, string)[])[
            ("L.Box.Box(int)", "Method"),
            ("L.Box.~Box()", "Method"),
            ("L.Box.Item", "Property"),
            ("L.Box.op_Addition", "Method"),
            ("item", "Local"),
            ("designated", "Local"),
        ]) {
            var run = Run(["refs", query, solution, "--format", "json"]);
            await Assert.That(run.Exit).IsEqualTo(0).Because($"{query}: {run.Err}");
            var json = JsonNode.Parse(run.Out)!;
            await Assert.That((string)json["status"]!).IsEqualTo("resolved").Because($"{query}: {run.Out}");
            await Assert.That((string)json["symbolKind"]!).IsEqualTo(expectedKind).Because($"{query}: {run.Out}");
        }
    }

    [Test]
    public async Task Refs_Solution_ConditionalFriendGrantStillFindsTheFriendCall() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><InternalsVisibleTo Include="App" Condition="'$(Foo)' == ''" /></ItemGroup>
            </Project>
            """);
        Write(dir, "Lib/Widget.cs", """
            namespace L;
            public class Widget {
                internal int InternalValue() => 1;
                public int Use() => InternalValue();
            }
            """);
        Write(dir, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(dir, "App/Use.cs", "using L; public class Use { public int Run(Widget w) => w.InternalValue(); }");
        var solution = Write(dir, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);

        var run = Run(["refs", "L.Widget.InternalValue", solution, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var json = JsonNode.Parse(run.Out)!;
        await Assert.That(json["references"]!.AsArray().Any(hit =>
            (string)hit!["project"]! == "App/App.csproj" && (string)hit["kind"]! == "call")).IsTrue().Because(run.Out);
        await Assert.That(json["dependentProjects"]!.AsArray().Select(item => (string)item!).ToList())
            .IsEquivalentTo(new[] { "App/App.csproj" }).Because(run.Out);
    }

    private static string TooComplexSource(string extra) {
        var deep = new System.Text.StringBuilder("class Deep { void M(int x) { ");
        for (var i = 0; i < 600; i++)
            deep.Append("if (x > ").Append(i).Append(") { ");
        deep.Append("x++; ");
        for (var i = 0; i < 600; i++)
            deep.Append("} ");
        deep.Append("} ").Append(extra).Append(" }");
        return deep.ToString();
    }

    [Test]
    public async Task Refs_Solution_FluentChainDocumentIsSearchedAndComplete() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        var chain = new System.Text.StringBuilder("new Chain()");
        for (var i = 0; i < 260; i++)
            chain.Append(".Step()");
        Write(dir, "Lib/Chain.cs", $"namespace L; public class Chain {{ public Chain Step() => this; public static Chain Build() => {chain}; }}");
        Write(dir, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(dir, "App/Use.cs", "using L; public class Use { public Chain Make() => Chain.Build(); }");
        var solution = Write(dir, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);

        var run = Run(["refs", "L.Chain.Step", solution, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var json = JsonNode.Parse(run.Out)!;
        await Assert.That((bool)json["coverage"]!["complete"]!).IsTrue().Because(run.Out);
        await Assert.That((string)json["declaration"]!["file"]!).IsEqualTo("Chain.cs");
        await Assert.That(json["references"]!.AsArray().Count(static hit => (string)hit!["kind"]! == "call")).IsEqualTo(260);
    }

    [Test]
    public async Task Refs_Solution_TooComplexDocumentWithoutQueryText_IsNotAGap() {
        var dir = HostingTestSupport.TempDir();
        var solution = ImpactSolution(dir);
        Write(dir, "App/DeepNoise.cs", TooComplexSource(""));

        var run = Run(["refs", "Lib.Target.Value", solution, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var json = JsonNode.Parse(run.Out)!;
        await Assert.That((bool)json["coverage"]!["complete"]!).IsTrue().Because(run.Out);
    }

    [Test]
    public async Task Refs_Solution_TooComplexDocumentReferencingQuery_IsAGap() {
        var dir = HostingTestSupport.TempDir();
        var solution = ImpactSolution(dir);
        Write(dir, "App/DeepUse.cs", "using Lib;\n" + TooComplexSource("public int Run() => Target.Value(1);"));

        var run = Run(["refs", "Lib.Target.Value", solution, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var json = JsonNode.Parse(run.Out)!;
        await Assert.That((bool)json["coverage"]!["complete"]!).IsFalse().Because(run.Out);
        await Assert.That(json["coverage"]!["entries"]!.AsArray().Any(entry =>
            (string)entry!["code"]! == "too-complex" && (string)entry["file"]! == "App/DeepUse.cs")).IsTrue().Because(run.Out);
        await Assert.That(json["references"]!.AsArray().Any(hit =>
            (string)hit!["file"]! == "DeepUse.cs")).IsFalse().Because(run.Out);
    }

    [Test]
    public async Task Refs_Solution_TooComplexDocumentReferencingTargetThroughAlias_IsAGap() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(dir, "Lib/Target.cs", "namespace L; public class Target { public static int Value(int x) => x; }");
        Write(dir, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <Using Include="L.Target" Alias="G" />
                <ProjectReference Include="../Lib/Lib.csproj" />
              </ItemGroup>
            </Project>
            """);
        Write(dir, "App/DeepAlias.cs", TooComplexSource("public int Run() => G.Value(1);"));
        var solution = Write(dir, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);

        var run = Run(["refs", "L.Target", solution, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var json = JsonNode.Parse(run.Out)!;
        await Assert.That((bool)json["coverage"]!["complete"]!).IsFalse().Because(run.Out);
        await Assert.That(json["coverage"]!["entries"]!.AsArray().Any(entry =>
            (string)entry!["code"]! == "too-complex" && (string)entry["file"]! == "App/DeepAlias.cs")).IsTrue().Because(run.Out);
    }

    [Test]
    public async Task Refs_Solution_TooComplexDocumentReferencingTargetThroughSourceGlobalAlias_IsAGap() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(dir, "Lib/Target.cs", "namespace L; public class Target { public static int Value(int x) => x; }");
        Write(dir, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(dir, "App/Aliases.cs", "global using G = L.Target;");
        Write(dir, "App/DeepAlias.cs", TooComplexSource("public int Run() => G.Value(1);"));
        var solution = Write(dir, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);

        var run = Run(["refs", "L.Target", solution, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var json = JsonNode.Parse(run.Out)!;
        await Assert.That((bool)json["coverage"]!["complete"]!).IsFalse().Because(run.Out);
        await Assert.That(json["coverage"]!["entries"]!.AsArray().Any(entry =>
            (string)entry!["code"]! == "too-complex" && (string)entry["file"]! == "App/DeepAlias.cs")).IsTrue().Because(run.Out);
    }

    [Test]
    public async Task Refs_Solution_SourceGlobalAliasReferencesAreSearched() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(dir, "Lib/Target.cs", "namespace L; public class Target { public static int Value(int x) => x; }");
        Write(dir, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(dir, "App/Aliases.cs", "global using G = L.Target;");
        Write(dir, "App/Use.cs", "public class Use { public int Run() => G.Value(1); public G Field = null!; }");
        var solution = Write(dir, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);

        var run = Run(["refs", "L.Target", solution, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var json = JsonNode.Parse(run.Out)!;
        await Assert.That(json["references"]!.AsArray().Any(hit =>
            (string)hit!["file"]! == "Use.cs" && (string)hit["kind"]! == "type")).IsTrue().Because(run.Out);
    }

    [Test]
    public async Task Refs_Solution_TooComplexDocumentDeclaringQueriedSymbol_RemainsAGapWhenNotFound() {
        var dir = HostingTestSupport.TempDir();
        var solution = ImpactSolution(dir);
        Write(dir, "App/DeepDeclare.cs", TooComplexSource("public class Hidden { public static int Ping() => 1; }"));

        var run = Run(["refs", "Hidden.Ping", solution, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(1);
        var json = JsonNode.Parse(run.Out)!;
        await Assert.That((string)json["status"]!).IsEqualTo("notFound");
        await Assert.That((bool)json["coverage"]!["complete"]!).IsFalse().Because(run.Out);
        await Assert.That(json["coverage"]!["entries"]!.AsArray().Any(entry =>
            (string)entry!["code"]! == "too-complex" && (string)entry["file"]! == "App/DeepDeclare.cs")).IsTrue().Because(run.Out);
    }

    [Test]
    public async Task Refs_Solution_RecordPositionalPropertyFindsPropertyUse() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(dir, "Lib/Person.cs", "namespace L; public record Person(string Name);");
        Write(dir, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(dir, "App/Use.cs", "using L; public class Use { public int Run(Person p) => p.Name.Length; }");
        var solution = Write(dir, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);

        var run = Run(["refs", "L.Person.Name", solution, "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var json = JsonNode.Parse(run.Out)!;
        await Assert.That((string)json["symbolKind"]!).IsEqualTo("Property").Because(run.Out);
        await Assert.That(json["references"]!.AsArray().Any(hit =>
            (string)hit!["project"]! == "App/App.csproj" && (string)hit!["file"]! == "Use.cs")).IsTrue().Because(run.Out);
    }

    [Test]
    public async Task Refs_Solution_ConstructorsResolveByCtorAndStaticCtorNames() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(dir, "Lib/Widget.cs", "namespace L; public class Widget { static Widget() { } public Widget() { } }");
        Write(dir, "Lib/Vector.cs", "namespace L; public class Vector { public Vector() { } }");
        var solution = Write(dir, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /></Solution>
            """);

        var ctor = Run(["refs", ".ctor", solution, "--format", "json"]);
        await Assert.That(ctor.Exit).IsEqualTo(1);
        var ctorJson = JsonNode.Parse(ctor.Out)!;
        await Assert.That((string)ctorJson["status"]!).IsEqualTo("ambiguous").Because(ctor.Out);
        await Assert.That(ctorJson["candidates"]!.AsArray().Any(candidate => ((string)candidate!).Contains("Widget.Widget()", StringComparison.Ordinal))).IsTrue().Because(ctor.Out);
        await Assert.That(ctorJson["candidates"]!.AsArray().Any(candidate => ((string)candidate!).Contains("Vector.Vector()", StringComparison.Ordinal))).IsTrue().Because(ctor.Out);

        foreach (var query in (string[])["L.Widget..cctor", ".cctor"]) {
            var staticCtor = Run(["refs", query, solution, "--format", "json"]);
            await Assert.That(staticCtor.Exit).IsEqualTo(0).Because($"{query}: {staticCtor.Err}");
            var json = JsonNode.Parse(staticCtor.Out)!;
            await Assert.That((string)json["status"]!).IsEqualTo("resolved").Because($"{query}: {staticCtor.Out}");
            await Assert.That((string)json["symbolKind"]!).IsEqualTo("Method").Because($"{query}: {staticCtor.Out}");
        }
    }

    [Test]
    public async Task Refs_Solution_ProtectedNestedTypeCountsOuterDerivation() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(dir, "Lib/Outer.cs", """
            namespace L;
            public class Outer {
                protected class Inner {
                    public void M() { }
                }
            }
            """);
        Write(dir, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(dir, "App/Use.cs", "using L; public class D : Outer { public void Run(Inner i) => i.M(); }");
        var solution = Write(dir, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);

        foreach (var query in (string[])["L.Outer.Inner", "L.Outer.Inner.M"]) {
            var run = Run(["refs", query, solution, "--format", "json"]);
            await Assert.That(run.Exit).IsEqualTo(0).Because($"{query}: {run.Err}");
            var json = JsonNode.Parse(run.Out)!;
            await Assert.That(json["dependentProjects"]!.AsArray().Select(item => (string)item!).ToList())
                .IsEquivalentTo(new[] { "App/App.csproj" }).Because($"{query}: {run.Out}");
        }
    }

    [Test]
    public async Task Outline_Poly_IncludesAggregateCommitGroupAndCrossAggregateWriteFacts() {
        var dir = HostingTestSupport.TempDir();
        var file = Write(dir, "aggregate.poly", """
            domain Demo

            Root: entity key(Id) {
              Id: Text
              Name: Text default("")
              children: many Child
              other: Other optional
              Rename: action { assign Name to "renamed" }
              TouchOther: action { invoke other.Change }
            }

            Child: entity key(Id) {
              Id: Text
              root: Root
              flag: Boolean default(false)
              Draft: stage {
                Publish: action { transition to Published }
              }
              Published: stage { }
            }

            Other: entity key(Id) {
              Id: Text
              Name: Text default("")
              Change: action { assign Name to "changed" }
            }

            Watcher: entity {
              seen: Boolean default(false)
              child: Child optional
              when child Published { assign seen to true }
            }
            """);

        var run = Run(["outline", file, "--format", "json"]);
        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        var items = JsonNode.Parse(run.Out)!.AsArray();
        var group = items.Single(item => (string)item!["kind"]! == "commit-group")!;
        await Assert.That((string)group["name"]!).IsEqualTo("inline:Demo.Root.Published");
        await Assert.That((string)group["producerAggregateRoot"]!).IsEqualTo("Root");
        await Assert.That((string)group["container"]!).IsEqualTo("Demo.Root");
        await Assert.That((bool)group["crossesAggregateBoundary"]!).IsTrue();
        await Assert.That(group["crossAggregateWrites"]!.AsArray().Select(node => (string)node!)
            .Any(text => text.Contains("Watcher", StringComparison.Ordinal))).IsTrue();

        var touchOther = items.Single(item => (string)item!["kind"]! == "action"
            && (string)item["name"]! == "TouchOther")!;
        await Assert.That((bool)touchOther["crossesAggregateBoundary"]!).IsTrue();
        await Assert.That(touchOther["crossAggregateWrites"]!.AsArray().Select(node => (string)node!)
            .Any(text => text.Contains("Other", StringComparison.Ordinal))).IsTrue();
        var rename = items.Single(item => (string)item!["kind"]! == "action"
            && (string)item["name"]! == "Rename")!;
        await Assert.That((bool)rename["crossesAggregateBoundary"]!).IsFalse();

        var text = Run(["outline", file]);
        await Assert.That(text.Exit).IsEqualTo(0).Because(text.Err);
        await Assert.That(text.Out).Contains("commit-group  commit-group inline:Demo.Root.Published");
        await Assert.That(text.Out).Contains("crossesAggregateBoundary=True");
    }

}