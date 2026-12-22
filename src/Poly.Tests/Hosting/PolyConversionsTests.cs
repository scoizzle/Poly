using System.CommandLine;
using System.Text.Json.Nodes;

using Poly.Extensions.Ingestion;
using Poly.Hosting;
using Poly.Hosting.Conversions;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Tests.Hosting;

public class PolyConversionsTests {
    private const string Hash = "0000000000000000000000000000000000000000000000000000000000000000";

    /// <summary>Reads every document as holding <paramref name="facts"/>' conversions, and keeps the request.</summary>
    private sealed class FakeFrontEnd(IReadOnlyList<ConversionFact> facts, params CoverageLedgerEntry[] entries) : ISourcePackageFrontEnd {
        public string Language => "csharp";
        public SourcePackageRequest? Request { get; private set; }

        public IngestResult Ingest(SourcePackageRequest request, CancellationToken cancellationToken = default) {
            Request = request;
            var unread = entries.Where(static entry => entry.Kind == CoverageEntryKind.DocumentNotRead).Select(static entry => entry.Document);
            return new(
                new SourcePackage(request.Id, Language, request.Root, request.Revision,
                    request.Documents.Except(unread).Select(static path => new SourceDocument(path!, Hash))),
                "fake@1", facts, new CoverageLedger(entries), members: 3);
        }
    }

    private static readonly ConversionFact[] _facts = [
        new("csharp", new("a.cs", 1, 5, 1, 6), "long", "float", ConversionKind.Numeric, true, ConversionSites.Return,
            Category: "csharp.numeric.lossy", Traits: ConversionTraits.Lossy, Member: "C.F(long)"),
        new("csharp", new("a.cs", 2, 5, 2, 12), "long", "int", ConversionKind.Numeric, false, ConversionSites.Cast,
            Category: "csharp.numeric", Traits: ConversionTraits.Lossy | ConversionTraits.MayFail),
        new("csharp", new("a.cs", 3, 5, 3, 6), "Money", "List<int>", ConversionKind.Declared, true, ConversionSites.Argument,
            Category: "csharp.numerics", Method: "Money.op_Implicit"),
        new("csharp", new("a.cs", 4, 5, 4, 6), "string", "object", ConversionKind.ReferenceOrBoxing, true, ConversionSites.Argument),
    ];

    private static readonly CoverageLedgerEntry[] _entries = [
        new(CoverageEntryKind.ReferenceUnresolved, "Missing.dll", "not-found"),
        new(CoverageEntryKind.DocumentNotRead, "document", "unreadable", "b.cs"),
        new(CoverageEntryKind.ConstructNotWalked, "QueryClause", "not-walked", Span: new("a.cs", 9, 1, 9, 4), Member: "C.G()"),
    ];

    private static (int Exit, string Out, string Err) Run(ISourcePackageFrontEnd frontEnd, params string[] args) {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = ConversionsCommand.Create(frontEnd).Parse(args).Invoke(new InvocationConfiguration {
            Output = stdout, Error = stderr, EnableDefaultExceptionHandler = false,
        });
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static string Package(params (string Path, string Text)[] files) {
        var directory = HostingTestSupport.TempDir();
        foreach (var (path, text) in files) {
            var file = Path.Combine(directory, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }
        return directory;
    }

    private static SourcePackageRequest RequestOf(params string[] args) {
        var frontEnd = new FakeFrontEnd([]);
        var (exit, _, err) = Run(frontEnd, args);
        return exit == 0 ? frontEnd.Request! : throw new InvalidOperationException($"exit {exit}: {err}");
    }

    [Test]
    public async Task Directory_Recursive_SkipsBuildOutputAndSortsOrdinally() {
        var directory = Package(("b.cs", ""), ("a/z.cs", ""), ("B.cs", ""), ("bin/x.cs", ""), ("a/obj/x.cs", ""),
            ("node_modules/x.cs", ""), (".git/x.cs", ""), ("notes.txt", ""));

        var request = RequestOf(directory);

        await Assert.That(string.Join(' ', request.Documents)).IsEqualTo("B.cs a/z.cs b.cs");
        await Assert.That(request.Root).IsEqualTo(directory);
        await Assert.That(request.Id).IsEqualTo(Path.GetFileName(directory));
        await Assert.That(request.Revision).IsNull();
    }

    [Test]
    public async Task Directory_LinkedDirectory_IsNotFollowed() {
        if (OperatingSystem.IsWindows())
            return; // creating a link there needs a privilege
        var directory = Package(("a.cs", ""));
        Directory.CreateSymbolicLink(Path.Combine(directory, "loop"), directory);

        await Assert.That(string.Join(' ', RequestOf(directory).Documents)).IsEqualTo("a.cs");
    }

    [Test]
    public async Task File_RequestsOnlyThatFile() {
        var directory = Package(("a.cs", ""), ("b.cs", ""));

        var request = RequestOf(Path.Combine(directory, "b.cs"));

        await Assert.That(string.Join(' ', request.Documents)).IsEqualTo("b.cs");
        await Assert.That(request.Root).IsEqualTo(directory);
        await Assert.That(request.Id).IsEqualTo("b.cs");
    }

    [Test]
    public async Task RoslynFrontEnd_ThroughTheCommand_PrintsTheFactAndRefusesABadOption() {
        var directory = Package(("a.cs", "class C { float F(long x) => x; }"));

        var (exit, output, _) = Run(new Poly.Extensions.CSharp.Roslyn.RoslynCSharpFrontEnd(), directory, "--lossy");
        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(output).StartsWith("a.cs:1:30-1:31  long -> float  csharp.numeric.lossy  [implicit] return  [Lossy]\n");
        await Assert.That(output).Contains("Coverage: complete\n  documents: 1/1 read, 0 with errors\n  members: 1/1 covered\n");

        var refused = Run(new Poly.Extensions.CSharp.Roslyn.RoslynCSharpFrontEnd(), directory, "--lang-version", "nonsense");
        await Assert.That((refused.Exit, refused.Out)).IsEqualTo((1, ""));
    }

    [Test]
    public async Task Input_NotAPackage_ExitsOneWithoutReading() {
        var directory = Package(("bin/a.cs", ""), ("notes.txt", ""), ("sub/a.cs", ""));
        string[][] invocations = [
            [directory + "/none"],
            [Path.Combine(directory, "bin", "none.cs")],
            [Path.Combine(directory, "notes.txt")],
            [Package(("bin/a.cs", ""))],
            [directory, "--reference", directory + "/none.dll"],
            [directory, "--framework", "net11.0"],
        ];
        foreach (var args in invocations) {
            var frontEnd = new FakeFrontEnd([]);
            var (exit, stdout, stderr) = Run(frontEnd, args);

            await Assert.That(exit).IsEqualTo(1).Because(string.Join(' ', args));
            await Assert.That(stdout).IsEmpty();
            await Assert.That(stderr).StartsWith("poly: ");
            await Assert.That(frontEnd.Request).IsNull();
        }
    }

    [Test]
    public async Task Usage_UnknownTraitFormatOrNoPath_ExitsOne() {
        var directory = Package(("a.cs", ""));
        string[][] invocations = [
            ["conversions"], ["conversions", directory, "--trait", "sideways"], ["conversions", directory, "--trait", "none"],
            ["conversions", directory, "--format", "xml"], ["conversions", directory, "--bogus"], ["conversions", directory, directory],
        ];
        foreach (var args in invocations) {
            var stdout = new StringWriter();
            var stderr = new StringWriter();

            await Assert.That(PolyApp.Run(args, TextReader.Null, false, stdout, stderr)).IsEqualTo(1).Because(string.Join(' ', args));
            await Assert.That(stdout.ToString()).IsEmpty();
            await Assert.That(stderr.ToString()).StartsWith("poly: ");
        }
        var unknown = new StringWriter();
        PolyApp.Run(["conversions", directory, "--trait", "sideways"], TextReader.Null, false, TextWriter.Null, unknown);
        foreach (var name in Enum.GetNames<ConversionTraits>().Except([nameof(ConversionTraits.None)]))
            await Assert.That(unknown.ToString()).Contains(name);
    }

    [Test]
    public async Task Options_FromTheCommandLine_ReachTheFrontEnd() {
        var directory = Package(("a.cs", ""));

        var plain = RequestOf(directory).Options;
        await Assert.That(string.Join(' ', plain.Select(static pair => $"{pair.Key}={pair.Value}"))).IsEqualTo("IncludeExplicit=true");

        var stated = RequestOf(directory, "--lang-version", "12", "--define", "A", "--define", "B", "--implicit-only").Options;
        await Assert.That(stated["LangVersion"]).IsEqualTo("12");
        await Assert.That(stated["DefineConstants"]).IsEqualTo("A;B");
        await Assert.That(stated["IncludeExplicit"]).IsEqualTo("true").Because("a filter does not change what was found");
    }

    [Test]
    public async Task GlobalUsings_OfTheProjectsAround_AreReadLiterally() {
        const string sdk = "System;System.Collections.Generic;System.IO;System.Linq;System.Net.Http;System.Threading;System.Threading.Tasks";
        var directory = Package(
            ("Directory.Build.props", "<Project><PropertyGroup><ImplicitUsings>true</ImplicitUsings></PropertyGroup></Project>"),
            ("broken/Broken.csproj", "<Project"),
            ("broken/a.cs", ""),
            ("app/App.csproj", """
                <Project><ItemGroup>
                  <Using Include="System.Math" Static="true" /><Using Include="System.Text"><Alias>T</Alias></Using>
                  <Using Include="System.Linq;$(Extra)" />
                </ItemGroup></Project>
                """),
            ("app/deep/a.cs", ""));

        await Assert.That(RequestOf(directory).Options["GlobalUsings"]).IsEqualTo(sdk + ";static System.Math;T=System.Text");
        await Assert.That(RequestOf(Path.Combine(directory, "broken")).Options["GlobalUsings"]).IsEqualTo(sdk);
        await Assert.That(RequestOf(Path.Combine(directory, "app", "deep", "a.cs")).Options["GlobalUsings"])
            .IsEqualTo("static System.Math;T=System.Text;System.Linq");
    }

    [Test]
    public async Task References_RuntimeThenStated_AreManagedAndNotRepeated() {
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var directory = Package(("a.cs", ""), ("lib/native.dll", "not an assembly"));
        var library = Path.Combine(directory, "lib");
        File.Copy(typeof(ConversionFact).Assembly.Location, Path.Combine(library, "Extra.dll"));
        File.Copy(typeof(object).Assembly.Location, Path.Combine(library, "System.Private.CoreLib.dll"));

        var plain = RequestOf(directory).References;
        await Assert.That(plain).Contains(typeof(object).Assembly.Location);
        await Assert.That(plain.All(file => Path.GetDirectoryName(file) == runtime)).IsTrue();

        var added = RequestOf(directory, "--reference", library).References.Except(plain).ToList();
        await Assert.That(string.Join(' ', added)).IsEqualTo(Path.Combine(library, "Extra.dll"));
    }

    [Test]
    [Arguments("", "1 2 3 4")]
    [Arguments("--implicit-only", "1 3 4")]
    [Arguments("--lossy", "1 2")]
    [Arguments("--trait may-fail", "2")]
    [Arguments("--trait MayFail --trait LOSSY", "2")]
    [Arguments("--category csharp.numeric", "1 2")]
    [Arguments("--category csharp.numeric.lossy --category csharp.numerics", "1 3")]
    [Arguments("--category csharp.numeric --lossy --implicit-only", "1")]
    public async Task Filter_ListsMatchingAndKeepsCoverage(string filter, string lines) {
        var directory = Package(("a.cs", ""), ("b.cs", ""));
        var args = filter.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        var (exit, stdout, _) = Run(new FakeFrontEnd(_facts, _entries), [directory, "--json", .. args]);
        var json = JsonNode.Parse(stdout)!;

        await Assert.That(string.Join(' ', json["conversions"]!.AsArray().Select(static fact => (int)fact!["line"]!))).IsEqualTo(lines);
        await Assert.That((int)json["summary"]!["found"]!).IsEqualTo(4);
        await Assert.That((int)json["summary"]!["matched"]!).IsEqualTo(lines.Split(' ').Length);
        await Assert.That(json["coverage"]!["entries"]!.AsArray().Count).IsEqualTo(3);
        await Assert.That(exit).IsEqualTo(3);
    }

    [Test]
    public async Task Json_StatesEveryField() {
        var directory = Package(("a.cs", ""), ("b.cs", ""));

        var (_, stdout, stderr) = Run(new FakeFrontEnd(_facts, _entries), directory, "--format", "json");
        var json = JsonNode.Parse(stdout)!;

        await Assert.That(stderr).IsEmpty();
        await Assert.That(stdout).Contains("List<int>");
        await Assert.That(json["package"]!.ToJsonString()).IsEqualTo(new JsonObject {
            ["id"] = Path.GetFileName(directory), ["language"] = "csharp", ["root"] = directory, ["revision"] = null,
        }.ToJsonString());
        await Assert.That((string)json["producer"]!).IsEqualTo("fake@1");
        await Assert.That(json["summary"]!.ToJsonString()).IsEqualTo(
            """{"found":4,"matched":4,"implicit":3,"explicit":1,"byKind":{"Numeric":2,"Declared":1,"ReferenceOrBoxing":1},"by"""
            + """Category":{"csharp.numeric":1,"csharp.numeric.lossy":1,"csharp.numerics":1,"uncategorized":1},"byTrait":{"Lossy":2,"MayFail":1}}""");
        var fact = json["conversions"]![0]!.AsObject();
        await Assert.That((string)fact["id"]!).IsEqualTo(_facts[0].Id);
        fact.Remove("id");
        await Assert.That(fact.ToJsonString()).IsEqualTo(
            """{"file":"a.cs","line":1,"column":5,"endLine":1,"endColumn":6,"source":"long","target":"float","kind":"Numeric","innerKind":"None","cat"""
            + """egory":"csharp.numeric.lossy","implicit":true,"site":"return","method":null,"traits":["Lossy"],"member":"C.F(long)","constant":null,"occurrence":0}""");
        await Assert.That(json["coverage"]!["complete"]!.GetValue<bool>()).IsFalse();
        await Assert.That(json["coverage"]!["totals"]!.ToJsonString()).IsEqualTo(
            """{"documents":2,"documentsRead":1,"documentsWithErrors":0,"members":3,"membersCovered":2}""");
        await Assert.That(json["coverage"]!["entries"]![0]!.ToJsonString()).IsEqualTo(
            """{"kind":"ReferenceUnresolved","construct":"Missing.dll","code":"not-found","file":null,"line":null,"column":null,"endLine":null,"endColumn":null,"member":null}""");
        await Assert.That((int)json["coverage"]!["entries"]![1]!["line"]!).IsEqualTo(9);
    }

    [Test]
    public async Task Text_ListsConversionsSummaryAndCoverage() {
        var directory = Package(("a.cs", ""), ("b.cs", ""));

        var (exit, stdout, _) = Run(new FakeFrontEnd(_facts, _entries), directory);

        await Assert.That(exit).IsEqualTo(3);
        await Assert.That(stdout).IsEqualTo("""
            a.cs:1:5-1:6  long -> float  csharp.numeric.lossy  [implicit] return  [Lossy]
            a.cs:2:5-2:12  long -> int  csharp.numeric  [explicit] cast  [Lossy, MayFail]
            a.cs:3:5-3:6  Money -> List<int>  csharp.numerics  [implicit] argument  via Money.op_Implicit
            a.cs:4:5-4:6  string -> object  uncategorized  [implicit] argument

            Conversions: 4 matched, 4 found
            By category:
              1  csharp.numeric
              1  csharp.numeric.lossy
              1  csharp.numerics
              1  uncategorized
            By trait:
              2  Lossy
              1  MayFail

            Coverage: partial
              documents: 1/2 read, 0 with errors
              members: 2/3 covered
            Not covered:
              1  ConstructNotWalked not-walked
              1  DocumentNotRead unreadable
              1  ReferenceUnresolved not-found
            Entries:
              -  ReferenceUnresolved not-found  Missing.dll
              a.cs:9:1-9:4  ConstructNotWalked not-walked  QueryClause  in C.G()
              b.cs  DocumentNotRead unreadable  document

            """.ReplaceLineEndings("\n"));
    }

    [Test]
    public async Task Text_CompleteResult_ExitsZeroAndSaysSo() {
        var (exit, stdout, _) = Run(new FakeFrontEnd([]), Package(("a.cs", "")));

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout).IsEqualTo(
            "Conversions: 0 matched, 0 found\n\nCoverage: complete\n  documents: 1/1 read, 0 with errors\n  members: 3/3 covered\n");
    }
}
