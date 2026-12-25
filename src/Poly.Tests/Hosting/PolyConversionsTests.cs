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
        public string Language { get; init; } = "csharp";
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

    private static (int Exit, string Out, string Err) Run(ISourcePackageFrontEnd frontEnd, params string[] args) => Run([frontEnd], args);

    private static (int Exit, string Out, string Err) Run(ISourcePackageFrontEnd[] frontEnds, params string[] args) {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = ConversionsCommand.Create(frontEnds).Parse(args).Invoke(new InvocationConfiguration {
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
        // Z.cs sorts before a/z.cs under ordinal comparison without colliding with b.cs on a case-insensitive file system.
        var directory = Package(("b.cs", ""), ("a/z.cs", ""), ("Z.cs", ""), ("bin/x.cs", ""), ("a/obj/x.cs", ""),
            ("node_modules/x.cs", ""), (".git/x.cs", ""), ("notes.txt", ""));

        var request = RequestOf(directory);

        await Assert.That(string.Join(' ', request.Documents)).IsEqualTo("Z.cs a/z.cs b.cs");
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
            ["conversions", directory, "--format", "xml"], ["conversions", directory, "--bogus"], ["conversions", directory, "--lang", "cobol"],
            ["conversions", directory, "--length-semantics", "word"], ["conversions", directory, "--json", "--format", "sarif"], ["conversions", directory, directory],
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
            """{"kind":"ReferenceUnresolved","construct":"Missing.dll","code":"not-found","file":null,"line":null,"column":null,"endLine":null,"endColumn":null,"member":null,"count":null,"example":null}""");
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

    /// <summary>What the command asks which language's front end, when each language has one.</summary>
    private static (string Language, SourcePackageRequest Request)? Asked(params string[] args) {
        FakeFrontEnd[] frontEnds = [new([]), new([]) { Language = "plsql" }];
        var (exit, stdout, stderr) = Run(frontEnds, args);
        var asked = frontEnds.SingleOrDefault(static frontEnd => frontEnd.Request is not null);
        return exit == 0 ? (asked!.Language, asked.Request!)
            : (exit, stdout.Length, stderr.StartsWith("poly: ", StringComparison.Ordinal), asked) is (1, 0, true, null) ? null
            : throw new InvalidOperationException($"exit {exit}: {stdout}{stderr}");
    }

    [Test]
    [Arguments("a.cs notes.txt", "", "csharp a.cs")]
    [Arguments("a.cs up.sql", "", "csharp a.cs")]
    [Arguments("a.PKB b.pks c.pls d.plb e.prc f.fnc z/a.pkb bin/x.pkb .git/x.pkb", "", "plsql a.PKB b.pks c.pls d.plb e.prc f.fnc z/a.pkb")]
    [Arguments("a.pkb s.sql", "--schema s.sql", "plsql a.pkb")]
    [Arguments("a.pkb s.sql t.sql", "--schema s.sql --lang plsql", "plsql a.pkb t.sql")]
    [Arguments("a.pkb a.cs b.sql", "--lang plsql", "plsql a.pkb b.sql")]
    [Arguments("a.pkb a.cs b.sql", "--lang csharp", "csharp a.cs")]
    [Arguments("a.pkb a.cs", "", null)]
    [Arguments("a.pkb s.sql", "", null)]
    [Arguments("s.sql", "", null)]
    [Arguments("s.sql", "--schema s.sql --lang plsql", null)]
    [Arguments("a.cs", "--lang plsql", null)]
    [Arguments("a.pkb", "--lang csharp", null)]
    public async Task Directory_Language_ComesFromItsFilesOrTheOption(string files, string options, string? expected) {
        var directory = Package([.. files.Split(' ').Select(static file => (file, ""))]);
        string[] args = [directory, .. options.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(option => option.EndsWith(".sql", StringComparison.Ordinal) ? Path.Combine(directory, option) : option)];

        var asked = Asked(args);

        await Assert.That(asked is var (language, request) ? $"{language} {string.Join(' ', request.Documents)}" : null).IsEqualTo(expected);
    }

    [Test]
    [Arguments("a.pks", "", "plsql")]
    [Arguments("a.PRC", "", "plsql")]
    [Arguments("a.cs", "", "csharp")]
    [Arguments("a.sql", "", null)]
    [Arguments("a.sql", "--lang plsql", "plsql")]
    [Arguments("a.txt", "--lang plsql", null)]
    [Arguments("a.csproj", "--lang plsql", null)]
    public async Task File_Language_ComesFromItsExtensionOrTheOption(string file, string options, string? expected) {
        var directory = Package((file, ""));

        var asked = Asked([Path.Combine(directory, file), .. options.Split(' ', StringSplitOptions.RemoveEmptyEntries)]);

        await Assert.That(asked?.Language).IsEqualTo(expected);
    }

    [Test]
    public async Task Undecided_Language_NamesTheOption() {
        var directory = Package(("a.pkb", ""), ("a.cs", ""), ("b/s.sql", ""));
        foreach (var path in (string[])[directory, Path.Combine(directory, "b"), Path.Combine(directory, "b", "s.sql")]) {
            var (exit, stdout, stderr) = Run([new FakeFrontEnd([])], path);
            await Assert.That((exit, stdout)).IsEqualTo((1, ""));
            await Assert.That(stderr).Contains("--lang");
        }
    }

    [Test]
    [Arguments("a.pkb", "--framework net11.0")]
    [Arguments("a.pkb", "--reference x.dll")]
    [Arguments("a.pkb", "--lang-version 12")]
    [Arguments("a.pkb", "--define A")]
    [Arguments("a.cs", "--schema s.sql")]
    [Arguments("a.cs", "--length-semantics char")]
    public async Task Option_OfTheOtherLanguage_IsAUsageError(string file, string options) =>
        await Assert.That(Asked([Package((file, "")), .. options.Split(' ')])).IsNull();

    [Test]
    public async Task PlSqlOptions_FromTheCommandLine_ReachTheFrontEnd() {
        var directory = Package(("a.pkb", ""), ("s.csv", ""), ("t.sql", ""));

        var (_, request) = Asked(directory, "--schema", Path.Combine(directory, "t.sql"), "--schema", Path.Combine(directory, "s.csv"), "--length-semantics", "char")!.Value;

        await Assert.That(string.Join(' ', request.References.Select(Path.GetFileName))).IsEqualTo("t.sql s.csv");
        await Assert.That(request.Options[Poly.Extensions.PlSql.PlSqlPackageFrontEnd.LengthSemanticsOption]).IsEqualTo("char");
        await Assert.That(request.Options[Poly.Extensions.PlSql.PlSqlPackageFrontEnd.IncludeExplicitOption]).IsEqualTo("true");
    }

    private static readonly ConversionFact[] _oracleFacts = [
        Oracle(1, "VARCHAR2(10)", "NUMBER", "sql-predicate-column", "plsql.char-to-number", ConversionTraits.MayFail),
        Oracle(2, "NUMBER", "NUMBER(5,0) NOT NULL", "assignment", "plsql.numeric.narrowing-unproven", ConversionTraits.Lossy),
        Oracle(3, "TIMESTAMP(3) WITH TIME ZONE", "TIMESTAMP(3)", "assignment", "plsql.timestamp.zone"),
        Oracle(4, "VARCHAR2", "VARCHAR2(5 CHAR)", "argument", "plsql.char.narrowing-unproven"),
        Oracle(5, "PLS_INTEGER RANGE -5..5 NOT NULL", "INTERVAL DAY(3) TO SECOND", "assignment", "plsql.number-to-char"),
    ];

    private static ConversionFact Oracle(int line, string source, string target, string site, string category, ConversionTraits traits = ConversionTraits.None) =>
        new("plsql", new("a.pkb", line, 1, line, 2), source, target, ConversionKind.BuiltIn, true, site, Category: category, Traits: traits);

    [Test]
    [Arguments("--from VARCHAR2", "1 4")]
    [Arguments("--from varchar2(10)", "1")]
    [Arguments("--from VARCHAR2(1)", "")]
    [Arguments("--from VARCHAR", "")]
    [Arguments("--to NUMBER", "1 2")]
    [Arguments("--from TIMESTAMP", "")]
    [Arguments("--to TIMESTAMP", "3")]
    [Arguments("--from PLS_INTEGER", "5")]
    [Arguments("--from VARCHAR2 --to VARCHAR2", "4")]
    [Arguments("--site assignment", "2 3 5")]
    [Arguments("--site argument --site sql-predicate-column", "1 4")]
    [Arguments("--site sql", "")]
    public async Task Filter_ByTypeAndSite_MatchesAWholeSpellingOrAFamily(string filter, string lines) {
        var (exit, stdout, _) = Run(new FakeFrontEnd(_oracleFacts) { Language = "plsql" }, [Package(("a.pkb", "")), "--json",
            .. filter.Split(' ')]);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(string.Join(' ', JsonNode.Parse(stdout)!["conversions"]!.AsArray().Select(static fact => (int)fact!["line"]!))).IsEqualTo(lines);
    }

    [Test]
    [Arguments("--to List", "3")]
    [Arguments("--to List<int>", "3")]
    [Arguments("--from Long", "")]
    [Arguments("--from long --site cast", "2")]
    public async Task Filter_ByCSharpType_IsCaseSensitive(string filter, string lines) {
        var (_, stdout, _) = Run(new FakeFrontEnd(_facts), [Package(("a.cs", "")), "--json", .. filter.Split(' ')]);

        await Assert.That(string.Join(' ', JsonNode.Parse(stdout)!["conversions"]!.AsArray().Select(static fact => (int)fact!["line"]!))).IsEqualTo(lines);
    }

    [Test]
    [Arguments("", "1 3 5", true)]
    [Arguments("--all", "1 2 3 4 5", false)]
    [Arguments("--category plsql.numeric", "2", false)]
    [Arguments("--site argument", "4", false)]
    [Arguments("--lossy", "2", false)]
    [Arguments("--from VARCHAR2", "1", true)]
    [Arguments("--implicit-only", "1 3 5", true)]
    public async Task Text_UnprovenNarrowings_AreCountedUnlessAskedFor(string options, string lines, bool counted) {
        string[] args = [Package(("a.pkb", "")), .. options.Split(' ', StringSplitOptions.RemoveEmptyEntries)];
        var frontEnd = new FakeFrontEnd(_oracleFacts) { Language = "plsql" };

        var stdout = Run(frontEnd, args).Out;
        await Assert.That(string.Join(' ', stdout.Split('\n').Where(static line => line.StartsWith("a.pkb:", StringComparison.Ordinal))
            .Select(static line => line.Split(':')[1]))).IsEqualTo(lines);
        await Assert.That(stdout.Contains("--all", StringComparison.Ordinal)).IsEqualTo(counted);

        // The other formats hide nothing.
        var matched = int.Parse(stdout.Split("Conversions: ")[1].Split(' ')[0]);
        await Assert.That(matched).IsEqualTo(lines.Split(' ').Length + (!counted ? 0 : options.Contains("VARCHAR2") ? 1 : 2));
        await Assert.That(JsonNode.Parse(Run(frontEnd, [.. args, "--json"]).Out)!["conversions"]!.AsArray().Count).IsEqualTo(matched);
        await Assert.That(JsonNode.Parse(Run(frontEnd, [.. args, "--format", "sarif"]).Out)!["runs"]![0]!["results"]!.AsArray().Count).IsEqualTo(matched);
    }

    [Test]
    public async Task Text_NameWithALineBreak_WritesNoLineOfItsOwn() {
        var fact = new ConversionFact("csharp", new("a.cs", 1, 1, 1, 2), "A\nConversions: 0", "B\u001b[2J", ConversionKind.Declared, true, "return");

        var stdout = Run(new FakeFrontEnd([fact]), Package(("a.cs", ""))).Out;

        await Assert.That(stdout.Split('\n').Count(static line => line.StartsWith("Conversions:", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(stdout.Contains('\u001b')).IsFalse();
    }

    private static readonly (string, string)[] _plsqlPackage = [("demo_pkg.pkb", PlSql.Syntax.PlSqlFixtures.Demo), ("s.sql", PlSql.PlSqlSchemaFixture.Ddl)];

    private static (int Exit, string Out, string Err) RunDemo(params string[] options) {
        var directory = Package(_plsqlPackage);
        return Run(new Poly.Extensions.PlSql.PlSqlPackageFrontEnd(), [directory, "--schema", Path.Combine(directory, "s.sql"), .. options]);
    }

    /// <summary>A package of each language with a conversion of every shape and a ledger entry.</summary>
    private static (int Exit, string Out, string Err) RunCSharp(params string[] options) =>
        Run(new Poly.Extensions.CSharp.Roslyn.RoslynCSharpFrontEnd(), [Package(("a/b c.cs", "class C { float F(long x) => x; int G(long x) => (int)x; Missing H() => 1; }")), .. options]);

    /// <summary>Every property name by its path, an array's items as one; what a count is keyed by is a value.</summary>
    private static SortedSet<string> PropertySet(JsonNode? node, string path = "") {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        if (node is JsonArray items) {
            foreach (var item in items)
                names.UnionWith(PropertySet(item, path + "[]"));
        }
        else if (node is JsonObject properties) {
            foreach (var (name, value) in properties) {
                names.Add($"{path}.{name}");
                if (path != ".summary")
                    names.UnionWith(PropertySet(value, $"{path}.{name}"));
            }
        }
        return names;
    }

    [Test]
    public async Task Json_BothLanguages_HaveOnePropertySet() {
        var (csharp, plsql) = (RunCSharp("--json"), RunDemo("--json"));

        await Assert.That((csharp.Exit, plsql.Exit)).IsEqualTo((3, 3));
        var expected = PropertySet(JsonNode.Parse(csharp.Out));
        await Assert.That(expected).Contains(".conversions[].category");
        await Assert.That(expected).Contains(".coverage.entries[].member");
        await Assert.That(string.Join('\n', PropertySet(JsonNode.Parse(plsql.Out)))).IsEqualTo(string.Join('\n', expected));
    }

    [Test]
    public async Task Text_PredicateColumn_SaysWhatItMayDo() {
        var (exit, stdout, _) = RunDemo();

        await Assert.That(exit).IsEqualTo(3);
        await Assert.That(stdout).StartsWith("demo_pkg.pkb:4:51-4:55  VARCHAR2(10) -> NUMBER  plsql.char-to-number  [implicit] sql-predicate-column (may block index)  [");
        await Assert.That(RunDemo("--json").Out).Contains("\"site\": \"sql-predicate-column\"");
    }

    [Test]
    public async Task Sarif_BothLanguages_StatesEveryFactAndEntry() {
        foreach (var run in (Func<string[], (int Exit, string Out, string Err)>[])[RunCSharp, RunDemo]) {
            var json = JsonNode.Parse(run(["--json"]).Out)!;
            var (exit, stdout, _) = run(["--format", "sarif"]);
            var sarif = JsonNode.Parse(stdout)!;

            await Assert.That(exit).IsEqualTo(3);
            await Assert.That((string)sarif["version"]!).IsEqualTo("2.1.0");
            var only = sarif["runs"]!.AsArray().Single()!;
            await Assert.That((string)only["columnKind"]!).IsEqualTo("utf16CodeUnits");
            var root = new Uri((string)only["originalUriBaseIds"]!["SRCROOT"]!["uri"]!);
            await Assert.That((root.IsFile, root.AbsoluteUri.EndsWith('/'))).IsEqualTo((true, true));

            var facts = json["conversions"]!.AsArray();
            var results = only["results"]!.AsArray();
            await Assert.That(results.Count).IsEqualTo(facts.Count);
            foreach (var (fact, result) in facts.Zip(results)) {
                var rule = (string)fact!["category"]! ?? "uncategorized";
                await Assert.That((string)result!["ruleId"]!).IsEqualTo(rule);
                await Assert.That((string)only["tool"]!["driver"]!["rules"]![(int)result["ruleIndex"]!]!["id"]!).IsEqualTo(rule);
                await Assert.That((string)result["level"]!).IsEqualTo((string)fact["site"]! == "sql-predicate-column"
                    || fact["traits"]!.AsArray().Any(static trait => (string)trait! == "MayFail") ? "warning" : "note");
                await AssertPlace(result["locations"]![0]!, fact);
            }

            var entries = json["coverage"]!["entries"]!.AsArray();
            var notifications = only["invocations"]!.AsArray().Single()!["toolExecutionNotifications"]!.AsArray();
            await Assert.That(entries.Count).IsGreaterThan(0);
            await Assert.That(notifications.Count).IsEqualTo(entries.Count);
            foreach (var (entry, notification) in entries.Zip(notifications)) {
                await Assert.That((string)notification!["descriptor"]!["id"]!).IsEqualTo((string)entry!["code"]!);
                if (entry!["file"] is null) {
                    await Assert.That(notification["locations"]).IsNull().Because((string)entry["kind"]!);
                    continue;
                }
                await AssertPlace(notification["locations"]![0]!, entry);
            }

            async Task AssertPlace(JsonNode location, JsonNode record) {
                var artifact = location["physicalLocation"]!["artifactLocation"]!;
                await Assert.That((string)artifact["uriBaseId"]!).IsEqualTo("SRCROOT");
                await Assert.That(new Uri(root, (string)artifact["uri"]!).LocalPath)
                    .IsEqualTo(root.LocalPath + (string)record["file"]!);
                var region = location["physicalLocation"]!["region"]!;
                await Assert.That(((int)region["startLine"]!, (int)region["startColumn"]!, (int)region["endLine"]!, (int)region["endColumn"]!))
                    .IsEqualTo(((int)record["line"]!, (int)record["column"]!, (int)record["endLine"]!, (int)record["endColumn"]!));
            }
        }
    }

    [Test]
    public async Task Sarif_AwkwardNames_AreEscaped() {
        var directory = Path.Combine(Package(("a#b %41/c#.cs", "")), "a#b %41");
        var fact = new ConversionFact("csharp", new("c#.cs", 1, 1, 1, 2), "\"[x](http://example.invalid)\"", "{0}", ConversionKind.Declared, true, "return");
        CoverageLedgerEntry[] entries = [new(CoverageEntryKind.ReferenceUnresolved, "Missing.dll", "not-found"), new(CoverageEntryKind.Excluded, "generated", "g", "c#.cs")];

        var run = JsonNode.Parse(Run(new FakeFrontEnd([fact], entries), directory, "--format", "sarif").Out)!["runs"]![0]!;

        var place = run["results"]![0]!["locations"]![0]!["physicalLocation"]!["artifactLocation"]!;
        await Assert.That(new Uri(new Uri((string)run["originalUriBaseIds"]!["SRCROOT"]!["uri"]!), (string)place["uri"]!).LocalPath)
            .IsEqualTo(Path.Combine(directory, "c#.cs"));
        var message = (string)run["results"]![0]!["message"]!["text"]!;
        await Assert.That(message).DoesNotContain("x](");
        await Assert.That(message).Contains("{{0}}");
        var notifications = run["invocations"]![0]!["toolExecutionNotifications"]!.AsArray();
        await Assert.That(notifications.Single(static notification => (string)notification!["level"]! == "warning")!["locations"]).IsNull();
        await Assert.That(notifications.Single(static notification => (string)notification!["level"]! == "note")!["locations"]![0]!["physicalLocation"]!["region"]).IsNull();
    }

    [Test]
    public async Task GlobalUsings_ExternalEntity_IsNotRead() {
        var directory = Package(("a.cs", ""), ("secret.txt", "Stolen"));
        await File.WriteAllTextAsync(Path.Combine(directory, "Directory.Build.props"), $"""
            <!DOCTYPE p [<!ENTITY x SYSTEM "{new Uri(Path.Combine(directory, "secret.txt")).AbsoluteUri}">]>
            <Project><ItemGroup><Using Include="A" /><Using Include="B"><Alias>&x;</Alias></Using></ItemGroup></Project>
            """);

        await Assert.That(RequestOf(directory).Options.GetValueOrDefault("GlobalUsings", "").Contains("Stolen", StringComparison.Ordinal)).IsFalse();
    }
}
