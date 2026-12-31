using System.Text.Json.Nodes;

using Poly.Extensions.CSharp.Roslyn;
using Poly.Hosting.Conversions;
using Poly.Hosting.Review;
using Poly.Mcp;

namespace Poly.Tests.Hosting;

/// <summary><c>poly_impact</c>'s in-process answers, path boundary and workspace cache invalidation. The wire is
/// <c>Poly.IntegrationTests.Mcp.ImpactToolTests</c>' job.</summary>
public class PolyImpactToolTests {
    private static string Write(string directory, string relative, string text) {
        var path = Path.Combine(directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static string Fixture() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(dir, "Lib/Target.cs", "namespace Lib; public class Target { public static int Value() => 1; }");
        Write(dir, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(dir, "App/Use.cs", "using Lib; public class Use { public int Run() => Target.Value(); }");
        Write(dir, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);
        return dir;
    }

    private static ImpactRequest Request(
        string symbol, string path, IReadOnlyList<string>? references = null, string sites = "all", bool includeTests = true) =>
        new(symbol, path, null, references ?? [], sites, includeTests);

    private static async Task<JsonNode> Answer(
        ImpactTool tool, string symbol, string path, IReadOnlyList<string>? references = null,
        string sites = "all", bool includeTests = true) =>
        JsonNode.Parse((await tool.AnswerAsync(Request(symbol, path, references, sites, includeTests), default)).Json.GetRawText())!;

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
    public async Task WorkspaceCache_IsReusedAndInvalidatesWhenAFileChanges() {
        var root = Fixture();
        var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

        var first = await Answer(tool, "Lib.Target.Value", "Test.slnx");
        await Assert.That(first["references"]!.AsArray().Count(static hit => (string)hit!["kind"]! == "call")).IsEqualTo(1);
        await Assert.That((int)first["references"]!.AsArray().Single(hit => (string)hit!["kind"]! == "call")!["line"]!).IsEqualTo(1);

        Write(root, "App/Use.cs", """
            using Lib;
            public class Use {
                public int Run() => Target.Value();
                public int Again() => Target.Value();
            }
            """);
        var second = await Answer(tool, "Lib.Target.Value", "Test.slnx");
        await Assert.That(second["references"]!.AsArray().Count(static hit => (string)hit!["kind"]! == "call")).IsEqualTo(2);
        await Assert.That(second["references"]!.AsArray().Any(static hit => (int)hit!["line"]! == 4)).IsTrue();

        Write(root, "App/Extra.cs", "using Lib; public class Extra { public int Run() => Target.Value(); }");
        var third = await Answer(tool, "Lib.Target.Value", "Test.slnx");
        await Assert.That(third["references"]!.AsArray().Any(static hit =>
            (string)hit!["file"]! == "Extra.cs" && (string)hit["kind"]! == "call")).IsTrue();
    }

    [Test]
    public async Task PathsAndReferencesOutsideTheCodeRoot_AreRefused() {
        var root = Fixture();
        var outer = Path.GetDirectoryName(root)!;
        var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

        foreach (var request in new[] {
            Request("Lib.Target.Value", "../outside.slnx"),
            Request("Lib.Target.Value", "../other/Test.slnx"),
        }) {
            try {
                await tool.AnswerAsync(request, default);
                throw new InvalidOperationException("expected refusal");
            }
            catch (ImpactRefusedException refusal) {
                await Assert.That(refusal.ErrorCode).IsEqualTo("PATH_REFUSED");
            }
        }

        var outside = Write(outer, Path.GetFileName(root) + "-outside.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>");
        try {
            await tool.AnswerAsync(new ImpactRequest("Lib.Target.Value", "Test.slnx", null, [outside]), default);
            throw new InvalidOperationException("expected refusal");
        }
        catch (ImpactRefusedException refusal) {
            await Assert.That(refusal.ErrorCode).IsEqualTo("PATH_REFUSED");
        }
        finally {
            File.Delete(outside);
        }
    }

    [Test]
    public async Task ProjectReferenceOutsideTheRoot_IsNotReadAndIsLedgered() {
        var root = Fixture();
        var outer = Path.GetDirectoryName(root)!;
        var outside = Path.Combine(outer, "outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try {
            Write(outside, "Outside.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
            Write(outside, "Outside.cs", "using Lib; public class OutsideUse { public int Run() => Target.Value(); }");
            Write(root, "App/App.csproj", $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /><ProjectReference Include="../../{{Path.GetFileName(outside)}}/Outside.csproj" /></ItemGroup>
                </Project>
                """);
            var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

            var answer = await Answer(tool, "Lib.Target.Value", "Test.slnx");

            await Assert.That(answer["references"]!.AsArray().Any(hit => ((string)hit!["file"]!).Contains("Outside", StringComparison.Ordinal))).IsFalse();
            await Assert.That((bool)answer["coverage"]!["complete"]!).IsFalse();
            await Assert.That(answer["coverage"]!["entries"]!.AsArray().Any(entry => (string)entry!["code"]! == "outside-root")).IsTrue();
            await Assert.That(answer["scope"]!["projects"]!.AsArray().Any(project => ((string)project!).Contains("Outside", StringComparison.Ordinal))).IsFalse();
            var skipped = await Answer(tool, "Lib.Target.Value", "Test.slnx", includeTests: false);
            await Assert.That(skipped["scope"]!["skippedProjects"]!.AsArray().Any(project => ((string)project!).Contains("Outside", StringComparison.Ordinal))).IsFalse();
        }
        finally {
            Directory.Delete(outside, recursive: true);
        }
    }
    [Test]
    public async Task Workspace_MetadataOverloadsAreAmbiguousInsteadOfPickingFirst() {
        var root = Fixture();
        var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

        var answer = await Answer(tool, "System.Console.WriteLine", "Test.slnx");

        await Assert.That((string)answer["status"]!).IsEqualTo("ambiguous");
        await Assert.That(answer["candidates"]!.AsArray().Count).IsGreaterThan(1);
    }

    [Test]
    public async Task OutsideHintPathAssemblyIsNotReadAndIsLedgered() {
        var root = Fixture();
        var outer = Path.GetDirectoryName(root)!;
        var outside = Path.Combine(outer, "outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        var dll = Path.Combine(outside, "Secret.dll");
        File.Copy(typeof(Poly.Mcp.ImpactAnswer).Assembly.Location, dll);
        try {
            Write(root, "App/App.csproj", $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="../Lib/Lib.csproj" />
                    <Reference Include="Secret"><HintPath>{{dll}}</HintPath></Reference>
                  </ItemGroup>
                </Project>
                """);
            var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

            var answer = await Answer(tool, "Poly.Mcp.ImpactAnswer", "Test.slnx");

            await Assert.That((string)answer["status"]!).IsEqualTo("notFound");
            await Assert.That((bool)answer["coverage"]!["complete"]!).IsFalse();
            await Assert.That(answer["coverage"]!["entries"]!.AsArray().Any(entry => (string)entry!["code"]! == "outside-root")).IsTrue();
        }
        finally {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Test]
    public async Task SymlinkedAssemblyInReferenceDirectoryIsNotRead() {
        if (OperatingSystem.IsWindows())
            return;
        var root = Fixture();
        var outer = Path.GetDirectoryName(root)!;
        var outside = Path.Combine(outer, "outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        var dll = Path.Combine(outside, "Secret.dll");
        File.Copy(typeof(Poly.Mcp.ImpactAnswer).Assembly.Location, dll);
        try {
            var lib = Path.Combine(root, "lib");
            Directory.CreateDirectory(lib);
            File.CreateSymbolicLink(Path.Combine(lib, "Secret.dll"), dll);
            var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

            var answer = await Answer(tool, "Poly.Mcp.ImpactAnswer", "Test.slnx", ["lib"]);

            await Assert.That((string)answer["status"]!).IsEqualTo("notFound");
            await Assert.That(answer["coverage"]!["entries"]!.AsArray().Any(entry => (string)entry!["code"]! == "outside-root")).IsTrue();
        }
        finally {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Test]
    public async Task CsprojGlobalUsingAliasIsSearched() {
        var root = Fixture();
        Write(root, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <Using Include="Lib.Target" Alias="G" />
                <ProjectReference Include="../Lib/Lib.csproj" />
              </ItemGroup>
            </Project>
            """);
        Write(root, "App/GlobalAlias.cs", "public class GlobalAliasUse { public int Run() => G.Value(); }");
        var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

        var answer = await Answer(tool, "Lib.Target", "Test.slnx");

        await Assert.That(answer["references"]!.AsArray().Any(hit =>
            (string)hit!["file"]! == "GlobalAlias.cs" && (string)hit["kind"]! == "type")).IsTrue().Because(answer.ToJsonString());
    }

    [Test]
    public async Task MetadataNamePrefilterReadFailureFallsBackToFullLookup() {
        var dir = HostingTestSupport.TempDir();
        var copy = Path.Combine(dir, "Copied.dll");
        File.Copy(typeof(CSharpWorkspaceIndex).Assembly.Location, copy);
        var project = new CSharpWorkspaceProject("P", Path.Combine(dir, "P.csproj"), [], [copy], [],
            new Dictionary<string, string>());
        using var index = new CSharpWorkspaceIndex([project]);
        File.WriteAllBytes(copy, [0, 1, 2, 3]);

        var answer = index.Search("Poly.Extensions.CSharp.Roslyn.CSharpReferenceAnswer");

        await Assert.That(answer.Status).IsEqualTo("resolved");
    }

    [Test]
    public async Task WorkspaceCache_InvalidatesWhenAncestorDirectoryBuildPropsAppears() {
        var root = HostingTestSupport.TempDir();
        Write(root, "sub/Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(root, "sub/Lib/Widget.cs", """
            namespace L;
            public class Widget {
                internal int InternalValue() => 1;
            }
            """);
        Write(root, "sub/App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(root, "sub/App/Use.cs", "public class Use { }");
        Write(root, "sub/Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);
        var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

        var first = await Answer(tool, "L.Widget.InternalValue", "sub/Test.slnx");
        await Assert.That(first["dependentProjects"]!.AsArray().Count).IsEqualTo(0).Because(first.ToJsonString());

        Write(root, "Directory.Build.props", """
            <Project><ItemGroup><InternalsVisibleTo Include="App" /></ItemGroup></Project>
            """);
        var second = await Answer(tool, "L.Widget.InternalValue", "sub/Test.slnx");

        await Assert.That(second["dependentProjects"]!.AsArray().Select(item => (string)item!).ToList())
            .IsEquivalentTo(new[] { "App/App.csproj" }).Because(second.ToJsonString());
    }

    private static string WriteFixture() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(dir, "Lib/Model.cs", """
            namespace Lib;
            public class Model {
                public int Initialized = 10;
                public int Property { get; set; } = 20;
                public int Assigned;
                public int Mutated;
                public int Incremented;
                public int OutField;
                public int ReadField;
                public int TupleA;
                public int TupleB;
                public int TupleProperty { get; set; }
                public int Read() => ReadField + Assigned + Initialized + Mutated + Incremented + OutField + Property;
                public void Write(ref int r, out int o) { r = 4; o = 5; }
                public void Use() {
                    Assigned = 1;
                    Mutated += 2;
                    Incremented++;
                    var copy = new Model { Property = 30 };
                    Write(ref Mutated, out OutField);
                    (TupleA, TupleB) = (1, 2);
                    (TupleProperty, TupleA) = (3, 4);
                    var read = ReadField + Initialized + Property;
                }
            }
            """);
        Write(dir, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(dir, "App/Use.cs", "public class Use { }");
        Write(dir, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);
        return dir;
    }

    [Test]
    public async Task Writes_ListsAssignmentsInitializersCompoundOutRefIncrementAndExcludesReadsAndDeclarations() {
        var root = WriteFixture();
        var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));
        var sourceLines = File.ReadAllLines(Path.Combine(root, "Lib", "Model.cs"));

        int LineOf(string text) => Array.FindIndex(sourceLines, line => line.Contains(text, StringComparison.Ordinal)) + 1;
        var readLine = LineOf("public int Read()");
        var writeCallLine = LineOf("Write(ref Mutated, out OutField);");
        var initializerLine = LineOf("public int Initialized = 10;");
        var propertyInitializerLine = LineOf("public int Property { get; set; } = 20;");
        var objectInitializerLine = LineOf("new Model { Property = 30 }");

        var initialized = await Answer(tool, "Lib.Model.Initialized", "Test.slnx");
        var initializedWrites = initialized["writes"]!.AsArray();
        await Assert.That(initializedWrites.Count).IsEqualTo(1).Because(initialized.ToJsonString());
        await Assert.That((int)initializedWrites[0]!["line"]!).IsEqualTo(initializerLine);
        await Assert.That((string)initializedWrites[0]!["kind"]!).IsEqualTo("write");
        await Assert.That(initializedWrites.Any(hit => (int)hit!["line"]! == readLine)).IsFalse();
        await Assert.That(initialized["references"]!.AsArray().Any(hit =>
            (string)hit!["kind"]! == "declaration" && (int)hit["line"]! == initializerLine)).IsTrue();
        await Assert.That(initialized["references"]!.AsArray().Any(hit =>
            (string)hit!["kind"]! == "reference" && (int)hit["line"]! == readLine)).IsTrue();
        await Assert.That(initialized["references"]!.AsArray().Any(hit =>
            (string)hit!["kind"]! == "write" && (int)hit["line"]! == initializerLine)).IsTrue();

        var property = await Answer(tool, "Lib.Model.Property", "Test.slnx");
        var propertyWrites = property["writes"]!.AsArray();
        await Assert.That(propertyWrites.Select(hit => (int)hit!["line"]!).Order().ToList())
            .IsEquivalentTo(new[] { propertyInitializerLine, objectInitializerLine }.Order().ToList()).Because(property.ToJsonString());
        await Assert.That(propertyWrites.All(hit => (string)hit!["kind"]! == "write")).IsTrue();
        await Assert.That(propertyWrites.Any(hit => (int)hit!["line"]! == readLine)).IsFalse();
        await Assert.That(property["references"]!.AsArray().Any(hit =>
            (string)hit!["kind"]! == "write" && (int)hit["line"]! == objectInitializerLine)).IsTrue();

        var assigned = await Answer(tool, "Lib.Model.Assigned", "Test.slnx");
        var assignedWrites = assigned["writes"]!.AsArray();
        await Assert.That(assignedWrites.Count).IsEqualTo(1).Because(assigned.ToJsonString());
        await Assert.That((int)assignedWrites[0]!["line"]!).IsEqualTo(LineOf("Assigned = 1;"));
        await Assert.That(assignedWrites.Any(hit => (int)hit!["line"]! == readLine)).IsFalse();

        var mutated = await Answer(tool, "Lib.Model.Mutated", "Test.slnx");
        await Assert.That(mutated["writes"]!.AsArray().Select(hit => (int)hit!["line"]!).Order().ToList())
            .IsEquivalentTo(new[] { LineOf("Mutated += 2;"), writeCallLine }.Order().ToList()).Because(mutated.ToJsonString());

        var incremented = await Answer(tool, "Lib.Model.Incremented", "Test.slnx");
        await Assert.That(incremented["writes"]!.AsArray().Select(hit => (int)hit!["line"]!).ToList())
            .IsEquivalentTo(new[] { LineOf("Incremented++;") }).Because(incremented.ToJsonString());

        var outField = await Answer(tool, "Lib.Model.OutField", "Test.slnx");
        await Assert.That(outField["writes"]!.AsArray().Select(hit => (int)hit!["line"]!).ToList())
            .IsEquivalentTo(new[] { writeCallLine }).Because(outField.ToJsonString());

        var tupleA = await Answer(tool, "Lib.Model.TupleA", "Test.slnx");
        await Assert.That(tupleA["writes"]!.AsArray().Select(hit => (int)hit!["line"]!).Order().ToList())
            .IsEquivalentTo(new[] { LineOf("(TupleA, TupleB) = (1, 2);"), LineOf("(TupleProperty, TupleA) = (3, 4);") }.Order().ToList())
            .Because(tupleA.ToJsonString());
        await Assert.That(tupleA["writes"]!.AsArray().All(hit => (string)hit!["kind"]! == "write")).IsTrue();

        var tupleProperty = await Answer(tool, "Lib.Model.TupleProperty", "Test.slnx");
        await Assert.That(tupleProperty["writes"]!.AsArray().Select(hit => (int)hit!["line"]!).ToList())
            .IsEquivalentTo(new[] { LineOf("(TupleProperty, TupleA) = (3, 4);") }).Because(tupleProperty.ToJsonString());
        await Assert.That((string)tupleProperty["writes"]![0]!["kind"]!).IsEqualTo("write");

        var writesOnly = await Answer(tool, "Lib.Model.Property", "Test.slnx", sites: "writes");
        await Assert.That(writesOnly["references"]!.AsArray().Count).IsEqualTo(2).Because(writesOnly.ToJsonString());
        await Assert.That(writesOnly["references"]!.AsArray().All(hit => (string)hit!["kind"]! == "write")).IsTrue();
        await Assert.That(writesOnly["projects"]!.AsArray().Any(project => (bool)project!["isTest"]!)).IsFalse();
        await Assert.That(writesOnly["writes"]!.AsArray().Count).IsEqualTo(2);

        var allSites = await Answer(tool, "Lib.Model.Property", "Test.slnx");
        await Assert.That(allSites["references"]!.AsArray().Any(hit => (string)hit!["kind"]! == "declaration")).IsTrue();
        await Assert.That(allSites["references"]!.AsArray().Any(hit => (string)hit!["kind"]! == "reference")).IsTrue();
        await Assert.That(allSites["references"]!.AsArray().Count).IsGreaterThan(writesOnly["references"]!.AsArray().Count);

        var callersSites = await Answer(tool, "Lib.Model.Property", "Test.slnx", sites: "callers");
        await Assert.That(callersSites["references"]!.AsArray().All(hit => (string)hit!["kind"]! == "call")).IsTrue();
        await Assert.That(callersSites["writes"]!.AsArray().Count).IsEqualTo(2);
    }

    [Test]
    public async Task PackageWrites_ClassifyAssignmentAndExcludeReadsAndDeclarations() {
        var root = HostingTestSupport.TempDir();
        Write(root, "a.cs", """
            public class C {
                public int F;
                public void M() {
                    F = 1;
                    var read = F;
                }
            }
            """);
        var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

        var answer = await Answer(tool, "C.F", "a.cs");

        await Assert.That((string)answer["status"]!).IsEqualTo("resolved").Because(answer.ToJsonString());
        await Assert.That(answer["writes"]!.AsArray().Count).IsEqualTo(1).Because(answer.ToJsonString());
        await Assert.That((int)answer["writes"]![0]!["line"]!).IsEqualTo(4);
        await Assert.That((string)answer["writes"]![0]!["kind"]!).IsEqualTo("write");
        await Assert.That(answer["references"]!.AsArray().Any(hit =>
            (string)hit!["kind"]! == "write" && (int)hit["line"]! == 4)).IsTrue();
        await Assert.That(answer["references"]!.AsArray().Any(hit =>
            (string)hit!["kind"]! == "reference" && (int)hit["line"]! == 5)).IsTrue();
        await Assert.That(answer["references"]!.AsArray().Any(hit =>
            (string)hit!["kind"]! == "declaration" && (int)hit["line"]! == 2)).IsTrue();
    }

    [Test]
    public async Task PackageIncludeTestsFalse_FiltersTestHitsAndReportsSkippedTests() {
        var root = HostingTestSupport.TempDir();
        Write(root, "Loose/Calc.cs", "public class Calc { public int Add(int a, int b) => a + b; }");
        Write(root, "Loose/CalcTests.cs", "public class CalcTests { public int Uses(Calc c) => c.Add(1, 2); }");
        var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

        var withTests = await Answer(tool, "Calc.Add", "Loose");
        await Assert.That((string)withTests["status"]!).IsEqualTo("resolved").Because(withTests.ToJsonString());
        await Assert.That(withTests["tests"]!.AsArray().Count).IsEqualTo(1).Because(withTests.ToJsonString());
        await Assert.That(withTests["tests"]!.AsArray().All(hit => (bool)hit!["isTest"]!)).IsTrue();

        var withoutTests = await Answer(tool, "Calc.Add", "Loose", includeTests: false);
        await Assert.That((string)withoutTests["status"]!).IsEqualTo("resolved").Because(withoutTests.ToJsonString());
        await Assert.That(withoutTests["tests"]!.AsObject()["skipped"]!.GetValue<bool>()).IsTrue();
        await Assert.That((bool)withoutTests["summary"]!["testsSkipped"]!).IsTrue();
        await Assert.That((int)withoutTests["summary"]!["tests"]!).IsEqualTo(0);
        await Assert.That(withoutTests["references"]!.AsArray().Any(hit =>
            ((string)hit!["file"]!).EndsWith("CalcTests.cs", StringComparison.Ordinal) || (bool)hit["isTest"]!)).IsFalse();
        await Assert.That(withoutTests["callers"]!.AsArray().Any(hit => (bool)hit!["isTest"]!)).IsFalse();
        await Assert.That(withoutTests["writes"]!.AsArray().Any(hit => (bool)hit!["isTest"]!)).IsFalse();
        await Assert.That(withoutTests["projects"]!.AsArray().Any(project => (bool)project!["isTest"]!)).IsFalse();
        await Assert.That(withoutTests["references"]!.AsArray().Any(hit =>
            ((string)hit!["file"]!).EndsWith("Calc.cs", StringComparison.Ordinal) && (string)hit["kind"]! == "declaration")).IsTrue();
        await Assert.That((bool)withoutTests["coverage"]!["complete"]!).IsFalse();
        await Assert.That(withoutTests["coverage"]!["entries"]!.AsArray().Any(entry =>
            (string)entry!["construct"]! == "tests" && (string)entry["code"]! == "includeTests=false")).IsTrue()
            .Because(withoutTests.ToJsonString());
    }

    private static string TestFixture() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(dir, "Lib/Target.cs", "namespace Lib; public class Target { public static int Value() => 1; }");
        Write(dir, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(dir, "App/Use.cs", "using Lib; public class Use { public int Run() => Target.Value(); }");
        Write(dir, "Tests/Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(dir, "Tests/TargetTests.cs", "using Lib; public class TargetTests { public void Uses() { var x = Target.Value(); } }");
        Write(dir, "Test.slnx", """
            <Solution>
              <Project Path="Lib/Lib.csproj" />
              <Project Path="App/App.csproj" />
              <Project Path="Tests/Tests.csproj" />
            </Solution>
            """);
        return dir;
    }

    [Test]
    public async Task IncludeTests_DefaultIncludesTestsAndFalseSkipsThemWithSkippedCoverage() {
        var root = TestFixture();
        var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

        var withTests = await Answer(tool, "Lib.Target.Value", "Test.slnx");
        await Assert.That(withTests["tests"]!.AsArray().Count).IsEqualTo(1).Because(withTests.ToJsonString());
        await Assert.That(withTests["projects"]!.AsArray().Any(project => (string)project!["project"]! == "Tests/Tests.csproj")).IsTrue();
        await Assert.That((bool)withTests["coverage"]!["complete"]!).IsTrue();
        await Assert.That(withTests["scope"]!["skippedProjects"]!.AsArray().Count).IsEqualTo(0);
        await Assert.That(withTests["scope"]!["projects"]!.AsArray().Any(project => (string)project! == "Tests/Tests.csproj")).IsTrue();

        Write(root, "Tests/Unparseable.cs", "using Lib; public class Broken { void M() { Target.Value(1);");
        var withoutTests = await Answer(tool, "Lib.Target.Value", "Test.slnx", includeTests: false);
        await Assert.That(withoutTests["tests"]!.AsObject()["skipped"]!.GetValue<bool>()).IsTrue().Because(withoutTests.ToJsonString());
        await Assert.That(withoutTests["references"]!.AsArray().Any(hit => (string)hit!["project"]! == "Tests/Tests.csproj")).IsFalse();
        await Assert.That(withoutTests["projects"]!.AsArray().Any(project => (string)project!["project"]! == "Tests/Tests.csproj")).IsFalse();
        await Assert.That((bool)withoutTests["coverage"]!["complete"]!).IsFalse();
        await Assert.That(withoutTests["coverage"]!["entries"]!.AsArray().Any(entry =>
            (string)entry!["construct"]! == "tests"
            && (string)entry["code"]! == "includeTests=false"
            && (string?)entry["file"] == "Tests/Tests.csproj")).IsTrue().Because(withoutTests.ToJsonString());
        await Assert.That(withoutTests["coverage"]!["entries"]!.AsArray().Any(entry =>
            ((string?)entry!["file"] ?? "").Contains("Unparseable", StringComparison.Ordinal))).IsFalse();
        await Assert.That(withoutTests["scope"]!["skippedProjects"]!.AsArray().Select(item => (string)item!).ToList())
            .IsEquivalentTo(new[] { "Tests/Tests.csproj" });
        await Assert.That(withoutTests["scope"]!["projects"]!.AsArray().Any(project => (string)project! == "Tests/Tests.csproj")).IsFalse();
        await Assert.That((bool)withoutTests["summary"]!["testsSkipped"]!).IsTrue();
    }

    [Test]
    public async Task NotFound_ReportsReasonCandidatesScopeAndSkippedDocumentTypoCandidate() {
        var root = Fixture();
        var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

        var typo = await Answer(tool, "Lib.Target.Valu", "Test.slnx");
        await Assert.That((string)typo["status"]!).IsEqualTo("notFound");
        await Assert.That((string)typo["reason"]!).IsEqualTo("noDeclaration");
        await Assert.That(typo["candidates"]!.AsArray().Select(item => (string)item!).ToList()
            .Count(candidate => candidate.Contains("Lib.Target.Value", StringComparison.Ordinal))).IsGreaterThan(0).Because(typo.ToJsonString());
        await Assert.That((string)typo["scope"]!["mode"]!).IsEqualTo("workspace");
        await Assert.That((string?)typo["scope"]!["root"]).IsNotNull();
        await Assert.That((string)typo["scope"]!["path"]!).IsEqualTo("Test.slnx");
        await Assert.That(typo["scope"]!["projects"]!.AsArray().Select(item => (string)item!).ToList())
            .Contains("Lib/Lib.csproj");
        await Assert.That(typo["history"]).IsNull();

        Write(root, "App/CallsRun.cs", "public class CallsRun { public int Go(Use u) => u.Run(); }");
        var commonTypo = await Answer(tool, "Nope.Run", "Test.slnx");
        await Assert.That((string)commonTypo["status"]!).IsEqualTo("notFound").Because(commonTypo.ToJsonString());
        await Assert.That((string)commonTypo["reason"]!).IsEqualTo("noDeclaration");
        await Assert.That((bool)commonTypo["coverage"]!["complete"]!).IsTrue().Because(commonTypo.ToJsonString());
        await Assert.That(commonTypo["coverage"]!["entries"]!.AsArray().Any(entry =>
            (string)entry!["code"]! == "unresolved")).IsFalse();

        var skippedRoot = Fixture();
        Write(skippedRoot, "App/DeepDeclare.cs", TooComplexSource("public class Hidden { public static int Ping() => 1; }"));
        var skippedTool = new ImpactTool(new ImpactQueries(false, new CodeRoot(skippedRoot)));
        var nearMiss = await Answer(skippedTool, "Hidden.Pin", "Test.slnx");
        await Assert.That((string)nearMiss["status"]!).IsEqualTo("notFound");
        await Assert.That(nearMiss["candidates"]!.AsArray().Select(item => (string)item!).ToList()
            .Count(candidate => candidate.Contains("Ping", StringComparison.Ordinal))).IsGreaterThan(0).Because(nearMiss.ToJsonString());
    }

    [Test]
    public async Task Unresolved_WhenTextMatchesButNoDeclarationBounds() {
        var root = Fixture();
        Write(root, "Lib/Other.cs", "namespace Lib; public class Widget { } public class Other { public int Use(Widget w) => w.Missing; }");
        var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

        var answer = await Answer(tool, "Lib.Widget.Missing", "Test.slnx");

        await Assert.That((string)answer["status"]!).IsEqualTo("unresolved");
        await Assert.That((string)answer["reason"]!).IsEqualTo("textMatchUnbound");
        await Assert.That((bool)answer["coverage"]!["complete"]!).IsFalse();
        await Assert.That(answer["coverage"]!["entries"]!.AsArray().Any(entry =>
            (string)entry!["code"]! == "unresolved" && (string?)entry["file"] == "Lib/Other.cs")).IsTrue().Because(answer.ToJsonString());
        await Assert.That((string)answer["scope"]!["mode"]!).IsEqualTo("workspace");
    }

    [Test]
    public async Task ImplicitMemberCoverage_OrdinaryDocumentMakesImplicitlyCallableTargetsIncomplete() {
        var root = HostingTestSupport.TempDir();
        Write(root, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(root, "Lib/Target.cs", """
            namespace Lib;
            public class Target {
                public Target GetEnumerator() => this;
                public bool MoveNext() => false;
                public int Current => 0;
                public void Dispose() { }
            }
            """);
        Write(root, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(root, "App/Use.cs", """
            using Lib;
            public class Use {
                public void Run(Target t) {
                    foreach (var x in t) { }
                    using (t) { }
                }
            }
            """);
        Write(root, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);
        var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

        foreach (var query in (string[])["Lib.Target.GetEnumerator", "Lib.Target.Dispose"]) {
            var answer = await Answer(tool, query, "Test.slnx");
            await Assert.That((string)answer["status"]!).IsEqualTo("resolved").Because($"{query}: {answer.ToJsonString()}");
            await Assert.That((bool)answer["coverage"]!["complete"]!).IsFalse().Because($"{query}: {answer.ToJsonString()}");
            await Assert.That(answer["coverage"]!["entries"]!.AsArray().Any(entry =>
                (string)entry!["construct"]! == "implicit-member-uses"
                && (string)entry["code"]! == "not-walked")).IsTrue().Because($"{query}: {answer.ToJsonString()}");
        }
    }

    [Test]
    public async Task WorkspaceCache_EvictsLeastRecentlyUsedEntry() {
        var root = HostingTestSupport.TempDir();
        var projects = new List<string>();
        foreach (var name in (string[])["A", "B", "C", "D", "E"]) {
            Write(root, $"{name}/{name}.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            Write(root, $"{name}/{name}.cs", $"public class {name} {{ public int Value() => 1; }}");
            projects.Add(Write(root, $"{name}/{name}.slnx", $"<Solution><Project Path=\"{name}.csproj\" /></Solution>"));
        }
        var queries = new ImpactQueries(false, new CodeRoot(root));
        var tool = new ImpactTool(queries);
        foreach (var name in (string[])["A", "B", "C", "D"]) {
            var path = Path.GetRelativePath(root, projects[Array.IndexOf((string[])["A", "B", "C", "D", "E"], name)]).Replace('\\', '/');
            await Answer(tool, $"{name}.Value", path);
        }
        await Answer(tool, "A.Value", "A/A.slnx");
        await Answer(tool, "E.Value", "E/E.slnx");

        var cache = (System.Collections.IDictionary)typeof(ImpactQueries)
            .GetField("_cache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(queries)!;
        var keys = cache.Keys.Cast<string>().ToList();
        await Assert.That(keys.Count).IsEqualTo(4);
        await Assert.That(keys.Any(key => key.Contains("A/A.slnx", StringComparison.Ordinal))).IsTrue();
        await Assert.That(keys.Any(key => key.Contains("B/B.slnx", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task RepeatedQueries_WithBuildOutput_IgnoreBuildOutputAndKeepCacheBounded() {
        var root = Fixture();
        Write(root, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><Compile Include="**/*.cs" /></ItemGroup>
            </Project>
            """);
        Write(root, "Lib/obj/Debug/net11.0/BuildOnly.cs",
            "using Lib; public class BuildOnly { public int Run() => Target.Value(); }");
        Write(root, "App/bin/Debug/net11.0/BinOnly.cs",
            "using Lib; public class BinOnly { public int Run() => Target.Value(); }");
        var solutions = Enumerable.Range(0, 5).Select(i => {
            var name = $"Alt{i}.slnx";
            Write(root, name, """
                <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
                """);
            return name;
        }).ToList();
        var queries = new ImpactQueries(false, new CodeRoot(root));
        var tool = new ImpactTool(queries);

        for (var i = 0; i < 12; i++) {
            Write(root, "App/Use.cs", $$"""
                using Lib;
                public class Use {
                    public int Run() => Target.Value();
                    // revision {{i}}
                }
                """);
            var answer = await Answer(tool, "Lib.Target.Value", solutions[i % solutions.Count]);
            await Assert.That((string)answer["status"]!).IsEqualTo("resolved").Because(answer.ToJsonString());
            var files = answer["references"]!.AsArray()
                .Select(static hit => (string)hit!["file"]!)
                .ToList();
            await Assert.That(files).Contains("Use.cs");
            await Assert.That(files.Any(static file => file.Contains("BuildOnly", StringComparison.Ordinal)
                || file.Contains("BinOnly", StringComparison.Ordinal))).IsFalse().Because(answer.ToJsonString());
        }
        var sunk = await Answer(tool, "BuildOnly.Run", "Test.slnx");
        await Assert.That((string)sunk["status"]!).IsEqualTo("notFound");

        var cache = (System.Collections.IDictionary)typeof(ImpactQueries)
            .GetField("_cache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(queries)!;
        await Assert.That(cache.Count).IsEqualTo(4);
        await Assert.That(cache.Keys.Cast<string>().Count(key => key.Contains(".slnx", StringComparison.Ordinal))).IsEqualTo(4);
    }

    [Test]
    public async Task RepeatedMetadataAndMissingQueries_KeepWorkspaceCacheBounded() {
        var root = Fixture();
        var solutions = Enumerable.Range(0, 5).Select(i => {
            var name = $"Alt{i}.slnx";
            Write(root, name, """
                <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
                """);
            return name;
        }).ToList();
        var queries = new ImpactQueries(false, new CodeRoot(root));
        var tool = new ImpactTool(queries);
        var symbols = (string[])["System.String", "System.Nope", "System.Console.WriteLine", "System.Math.Max(int, int)"];
        for (var i = 0; i < solutions.Count; i++)
            await Answer(tool, symbols[i % symbols.Length], solutions[i]);
        var cache = (System.Collections.IDictionary)typeof(ImpactQueries)
            .GetField("_cache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(queries)!;
        await Assert.That(cache.Count).IsEqualTo(4);
        await Assert.That(cache.Keys.Cast<string>().Any(key => key.Contains("Alt0.slnx", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task Workspace_MetadataNestedTypesAndGenericSignaturesResolve() {
        var root = Fixture();
        var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));
        foreach (var symbol in (string[])[
            "System.Environment.SpecialFolder.Desktop",
            "Environment.SpecialFolder.Desktop",
            "SpecialFolder.Desktop",
            "System.Collections.Generic.List<T>.Enumerator.MoveNext()",
            "System.Collections.Generic.List<T>.Add(T)",
            "System.Collections.Generic.List<T>.this[int]",
        ]) {
            var answer = await Answer(tool, symbol, "Test.slnx");
            await Assert.That((string)answer["status"]!).IsEqualTo("resolved").Because($"{symbol}: {answer.ToJsonString()}");
        }
    }

    [Test]
    public async Task ImplicitMemberCoverage_SkippedDocumentMakesEveryImplicitlyCallableTargetIncomplete() {
        var root = HostingTestSupport.TempDir();
        Write(root, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(root, "Lib/Target.cs", """
            namespace Lib;
            public class Target {
                public Target GetEnumerator() => this;
                public bool MoveNext() => false;
                public int Current => 0;
                public void Dispose() { }
                public void Deconstruct(out int a, out int b) { a = 0; b = 0; }
                public Target GetAwaiter() => this;
                public bool IsCompleted => true;
                public void GetResult() { }
                public void Add(int value) { }
                public static implicit operator int(Target value) => 0;
            }
            """);
        Write(root, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(root, "App/DeepImplicit.cs", "using Lib;\n" + TooComplexSource("""
            public class ImplicitUse {
                public void Run(Target t) {
                    foreach (var x in t) { }
                    using (t) { }
                    var (a, b) = t;
                    int c = t;
                }
            }
            """));
        Write(root, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);
        var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

        foreach (var query in (string[])[
            "Lib.Target.GetEnumerator",
            "Lib.Target.Dispose",
            "Lib.Target.Deconstruct",
            "Lib.Target.GetAwaiter",
            "Lib.Target.Add",
            "Lib.Target.op_Implicit",
        ]) {
            var answer = await Answer(tool, query, "Test.slnx");
            await Assert.That((string)answer["status"]!).IsEqualTo("resolved").Because($"{query}: {answer.ToJsonString()}");
            await Assert.That((bool)answer["coverage"]!["complete"]!).IsFalse().Because($"{query}: {answer.ToJsonString()}");
            await Assert.That(answer["coverage"]!["entries"]!.AsArray().Any(entry =>
                (string)entry!["code"]! == "too-complex" && (string)entry["file"]! == "App/DeepImplicit.cs"))
                .IsTrue().Because($"{query}: {answer.ToJsonString()}");
        }
    }

    [Test]
    public async Task Workspace_DeepInterpolationHole_FallsBackWithCoverageGapInsteadOfOverflowing() {
        var root = Fixture();
        var expression = new string('(', 5000) + "Target.Value()" + new string(')', 5000);
        Write(root, "App/Deep.cs",
            "using Lib;\npublic class Deep { public string M() => $\"{" + expression + "}\"; }\n");
        var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

        var answer = await Answer(tool, "Lib.Target.Value", "Test.slnx");

        await Assert.That((string)answer["status"]!).IsEqualTo("resolved").Because(answer.ToJsonString());
        await Assert.That((bool)answer["coverage"]!["complete"]!).IsFalse().Because(answer.ToJsonString());
        await Assert.That(answer["coverage"]!["entries"]!.AsArray().Any(entry =>
            (string)entry!["code"]! == "too-complex" && (string)entry["file"]! == "App/Deep.cs"))
            .IsTrue().Because(answer.ToJsonString());

        var nearMissTool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));
        var nearMiss = await Answer(nearMissTool, "Lib.Target.Valu", "Test.slnx");
        await Assert.That((string)nearMiss["status"]!).IsEqualTo("notFound").Because(nearMiss.ToJsonString());
        await Assert.That(nearMiss["coverage"]!["entries"]!.AsArray().Any(entry =>
            (string)entry!["code"]! == "too-complex" && (string)entry["file"]! == "App/Deep.cs"))
            .IsTrue().Because(nearMiss.ToJsonString());
    }

    [Test]
    public async Task Workspace_CodePrefilter_FindsReferencesAfterInterpolatedAndRawStrings() {
        var root = HostingTestSupport.TempDir();
        Write(root, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(root, "Lib/Api.cs", "namespace Lib; public static class Api { public static void Target() { } }");
        Write(root, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        var cases = new Dictionary<string, string> {
            ["Interpolated.cs"] = "public class C { public void M() { var s = $\"{1}\" + Lib.Api.Target(); } }",
            ["Apostrophe.cs"] = "public class C { public void M() { var s = $\"don't {Lib.Api.Target()}\"; } }",
            ["Url.cs"] = "public class C { public void M() { var s = $\"http://x/{Lib.Api.Target()}\"; } }",
            ["RawInterpolated.cs"] = "public class C { public void M() { var s = $\"\"\"\n{1}\n\"\"\"; Lib.Api.Target(); var t = \"\"\"raw\"\"\"; } }",
            ["RawFour.cs"] = "public class C { public void M() { var s = \"\"\"\"a\"\"\"b\"\"\"\"; Lib.Api.Target(); } }",
        };
        foreach (var (name, source) in cases)
            Write(root, $"App/{name}", source);
        Write(root, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);
        var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

        var answer = await Answer(tool, "Lib.Api.Target", "Test.slnx");

        await Assert.That((string)answer["status"]!).IsEqualTo("resolved").Because(answer.ToJsonString());
        var callFiles = answer["references"]!.AsArray()
            .Where(static hit => (string)hit!["kind"]! == "call")
            .Select(static hit => (string)hit!["file"]!)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var name in cases.Keys)
            await Assert.That(callFiles).Contains(name).Because($"{name}: {answer.ToJsonString()}");
    }
}
