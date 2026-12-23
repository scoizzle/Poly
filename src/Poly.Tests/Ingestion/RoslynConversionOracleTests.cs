using System.Collections.Concurrent;
using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

using Poly.Extensions.CSharp;
using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Tests.TestHelpers;

using DiagnosticSeverity = Microsoft.CodeAnalysis.DiagnosticSeverity;

namespace Poly.Tests.Ingestion;

/// <summary>The front end against two independent answers: the compiler's own analyzer driver for which conversions there
/// are, and Poly's conversion rule table for what each one is.</summary>
public class RoslynConversionOracleTests {
    private const string GrammarUsings =
        "System;System.Collections.Generic;System.IO;System.Linq;System.Net.Http;System.Threading;System.Threading.Tasks";

    private static readonly string Repo = FindRepo();

    // Without two shapes the driver gets wrong, which Member_ForEachKindOfRoot_IsItsDeclaration covers: it visits a field
    // attribute once for each field of the declaration, and no attribute or default value of a lambda or local function.
    private const string Fixture = """
        using System; using System.Collections.Generic; using System.Linq; using System.Threading.Tasks;
        [Mark(1, P = 2)] class Mark : Attribute { public Mark(long x) { } public object? P { get; set; } }
        struct W { public static implicit operator long(W w) => 1; public static explicit operator W(int i) => default; }
        enum E : byte { A = 1, B }
        class Base { public Base(long x) { } }
        class C([Mark(3)] int q, long r = 4) : Base(q) {
            [Mark(5)] long _f = 6; long _g = 7;
            long P => 8;
            object Q { get; set; } = 9;
            long this[long i] { get => (int)i; set => _f = _g + r; }
            C() : this(1) { }
            object All(byte b, short s, int? ni, W w, W? wn, object o, dynamic d, string? t, List<int> li, (int, short) pair) {
                long x = b; double y = w; int z = (int)w; W v = (W)b; long? l = wn; decimal m = s; m += b; b += 1; x += b; ni += 1;
                (long g, object h) = (1, 2); (x, h) = pair; (long, object) tt = pair; (long n, object k) named = (1, 2);
                foreach (long e in li) { x = e; } foreach (object e in new[] { 1 }) { } foreach ((long e, var f) in new[] { pair }) { }
                long c = ni ?? 5; object u = t ?? o; ni ??= 3; long[] sp = [.. li, 1]; List<object> lo = [1, "a"];
                Func<long> fl = () => 1; Action act = () => Take(b, 1, s); act += Run; Delegate dg = Run; object cast = (object)(Action)Run;
                Span<int> span = new int[b]; ReadOnlySpan<char> text = "abc"; int di = d; if (o is 5 or 6L) { } if (s is > 5 and not 7) { }
                switch (s) { case 1: break; case 2 when s < x: return 1; } var q2 = from i in li where i > x select (long)i;
                E e0 = 0; int ie = (int)E.A; FormattableString fs = $"{b}"; string cat = "a" + b + 'c'; long tern = o is null ? 1 : 2L;
                object sw = b switch { 1 => 1, _ => "x" }; List<int> fresh = new(b); object? none = null; int dv = default;
                long Local(long p) { return ((Func<int, long>)(p => p + r))(b); }
                Local(b); return o ?? throw new Exception();
            }
            static void Take(params object[] x) { }
            static void Run() { }
            async Task<long> Wait(IAsyncEnumerable<int> x) { await foreach (long i in x) { } return await Task.FromResult(1); }
            IEnumerable<object> Each() { yield return 1; }
        }
        """;

    [Test]
    public async Task ImplicitConversions_RichFixture_AreTheAnalyzerDrivers() {
        using var package = new RoslynPackage(("Fixture.cs", Fixture));
        await AssertAgrees(package.Ingest(references: RoslynPackage.Platform), [("Fixture.cs", Fixture)], atLeast: 70);
    }

    [Test]
    public async Task ImplicitConversions_PolyGrammarSources_AreTheAnalyzerDriversAndComplete() {
        var directory = Path.Combine(Repo, "src", "Poly.Grammar");
        (string Path, string Text)[] sources = [
            .. Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
                .Select(file => (Path: Path.GetRelativePath(directory, file).Replace('\\', '/'), Text: File.ReadAllText(file)))
                .Where(static file => !file.Path.StartsWith("obj/", StringComparison.Ordinal) && !file.Path.StartsWith("bin/", StringComparison.Ordinal)),
        ];
        (string, string)[] options = [(RoslynCSharpFrontEnd.GlobalUsingsOption, GrammarUsings)];
        using (var package = new RoslynPackage(sources)) {
            // A front end runs no source generator, so the half of the method one writes is missing, and the ledger says so.
            var alone = package.Ingest(references: RoslynPackage.Platform, options: options);
            await Assert.That(alone.Coverage.Entries.Where(static entry => entry.Kind is CoverageEntryKind.DocumentHasErrors)
                .Select(static entry => $"{entry.Code} {entry.Document}")).IsEquivalentTo(["CS8795 MatchFailure.cs"]);
            await Assert.That(alone.Coverage.Entries.All(static entry => entry.Kind is CoverageEntryKind.DocumentHasErrors
                || entry is { Kind: CoverageEntryKind.ConstructNotWalked, Construct: "argument-modifier", Code: "not-lowered" })).IsTrue();
            await Assert.That(alone.Coverage.Entries.Count(static entry => entry.Kind is CoverageEntryKind.ConstructNotWalked)).IsGreaterThan(0);
            await Assert.That(alone.Totals.DocumentsRead).IsEqualTo(sources.Length);
        }

        sources = [.. sources, ("Generated.cs", """
            namespace Poly.Grammar;
            partial class MatchFailure<TToken, TTokenKind> {
                private static partial System.Text.RegularExpressions.Regex Placeholder() => new("");
            }
            """)];
        using var whole = new RoslynPackage(sources);
        var result = whole.Ingest(references: RoslynPackage.Platform, options: options);
        await Assert.That(result.Coverage.Entries.All(static entry => entry is {
            Kind: CoverageEntryKind.ConstructNotWalked, Construct: "argument-modifier", Code: "not-lowered",
        })).IsTrue();
        await Assert.That(result.Coverage.Entries).IsNotEmpty();
        await Assert.That(result.Totals.DocumentsRead).IsEqualTo(sources.Length);
        var gapMembers = result.Coverage.Entries.Where(static entry => entry.Member is not null)
            .Select(static entry => (entry.Document, entry.Member)).Distinct().Count();
        await Assert.That(gapMembers).IsGreaterThan(0);
        await Assert.That(result.Totals.MembersCovered).IsEqualTo(result.Totals.Members - gapMembers);
        await AssertAgrees(result, sources, atLeast: 200);
    }

    /// <summary>The facts are exactly the driver's conversion operations, plus one for each conversion another operation
    /// states, counted here by where it is.</summary>
    private static async Task AssertAgrees(IngestResult result, (string Path, string Text)[] sources, int atLeast) {
        var collector = await Collect(sources);
        await Assert.That(collector.Conversions.Count).IsGreaterThanOrEqualTo(atLeast);
        var remaining = result.Conversions.ToList();
        var missing = new List<string>();
        foreach (var conversion in collector.Conversions) {
            var index = remaining.FindIndex(fact => $"{Position(fact.Span)} {fact.SourceType} -> {fact.TargetType}" == conversion);
            if (index >= 0)
                remaining.RemoveAt(index);
            else
                missing.Add(conversion);
        }
        await Assert.That(string.Join("\n", missing)).IsEmpty();
        // The shared pass states the null literal's conversion in a constant pattern (`is null` / `is not null`),
        // which the analyzer driver's conversion action does not surface. Pin those facts exactly, and require every
        // other remaining fact to be one of the driver's stated non-conversion operations.
        var patternNulls = PatternNullPositions(sources);
        var driverPositions = collector.Conversions.Select(static conversion => conversion[..conversion.IndexOf(' ')]).ToHashSet();
        var expectedPatternNulls = patternNulls.Except(driverPositions).Order(StringComparer.Ordinal).ToArray();
        var patternNullFacts = remaining
            .Where(fact => fact.SourceType == "null" && fact.Site == ConversionSites.Operand && patternNulls.Contains(Position(fact.Span)))
            .ToArray();
        await Assert.That(string.Join("\n", patternNullFacts.Select(static fact => Position(fact.Span)).Distinct().Order(StringComparer.Ordinal)))
            .IsEqualTo(string.Join("\n", expectedPatternNulls));
        await Assert.That(patternNullFacts.All(static fact => fact.Category == "csharp.null" && fact.IsImplicit)).IsTrue();
        var others = remaining
            .Where(fact => !(fact.SourceType == "null" && fact.Site == ConversionSites.Operand && patternNulls.Contains(Position(fact.Span))))
            .Select(static fact => Position(fact.Span)).Order(StringComparer.Ordinal);
        await Assert.That(string.Join("\n", others)).IsEqualTo(string.Join("\n", collector.Others.Order(StringComparer.Ordinal)));
    }

    private static string Position(SourceSpan span) => $"{span.Document}:{span.Line}:{span.Column}-{span.EndLine}:{span.EndColumn}";

    private static HashSet<string> PatternNullPositions((string Path, string Text)[] sources) {
        var parse = new CSharpParseOptions(LanguageVersion.Preview);
        var positions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in sources) {
            var tree = CSharpSyntaxTree.ParseText(source.Text, parse, source.Path);
            foreach (var pattern in tree.GetRoot().DescendantNodes().OfType<ConstantPatternSyntax>()) {
                if (pattern.Expression is not LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression })
                    continue;
                var span = pattern.Expression.GetLocation().GetLineSpan();
                positions.Add($"{source.Path}:{span.StartLinePosition.Line + 1}:{span.StartLinePosition.Character + 1}-{span.EndLinePosition.Line + 1}:{span.EndLinePosition.Character + 1}");
            }
        }
        return positions;
    }

    private static async Task<ConversionCollector> Collect((string Path, string Text)[] sources) {
        var parse = new CSharpParseOptions(LanguageVersion.Preview);
        var usings = string.Concat(GrammarUsings.Split(';').Select(static name => $"global using {name};"));
        var compilation = CSharpCompilation.Create("Oracle",
            [.. sources.Select(source => CSharpSyntaxTree.ParseText(source.Text, parse, source.Path)), CSharpSyntaxTree.ParseText(usings, parse)],
            RoslynReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, nullableContextOptions: NullableContextOptions.Enable));
        await Assert.That(compilation.GetDiagnostics().Where(static diagnostic => diagnostic.Severity is DiagnosticSeverity.Error)).IsEmpty();
        var collector = new ConversionCollector();
        var failures = await compilation.WithAnalyzers([collector]).GetAnalyzerDiagnosticsAsync();
        await Assert.That(failures).IsEmpty();
        return collector;
    }

    // Run by this test and loaded by no compiler, so the rules for a shipped analyzer's assembly do not apply.
#pragma warning disable RS1036, RS1041
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    private sealed class ConversionCollector : DiagnosticAnalyzer {
#pragma warning restore RS1036, RS1041
        private static readonly SymbolDisplayFormat Format = new(
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
            genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
            miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

        public ConcurrentBag<string> Conversions { get; } = [];
        public ConcurrentBag<string> Others { get; } = [];

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
            [new("ORACLE", "Oracle", "Oracle", "Test", DiagnosticSeverity.Hidden, isEnabledByDefault: true)];

        public override void Initialize(Microsoft.CodeAnalysis.Diagnostics.AnalysisContext context) {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze);
            context.EnableConcurrentExecution();
            context.RegisterOperationAction(OnConversion, OperationKind.Conversion);
            context.RegisterOperationAction(OnOther, OperationKind.DelegateCreation, OperationKind.Coalesce, OperationKind.CoalesceAssignment, OperationKind.Spread,
                OperationKind.CompoundAssignment, OperationKind.DeconstructionAssignment, OperationKind.Loop);
        }

        private void OnConversion(OperationAnalysisContext context) {
            var operation = (IConversionOperation)context.Operation;
            if (operation.IsImplicit && operation.GetConversion() is { Exists: true, IsIdentity: false } conversion)
                Conversions.Add($"{At(operation.Syntax)} {Source(operation, conversion)} -> {operation.Type!.ToDisplayString(Format)}");
        }

        private static string Source(IConversionOperation operation, Conversion conversion) => operation.Operand switch {
            _ when conversion.IsDefaultLiteral => "default",
            _ when conversion.IsObjectCreation => "new()",
            _ when conversion.IsConditionalExpression => "conditional expression",
            _ when conversion.IsSwitchExpression => "switch expression",
            _ when conversion.IsInterpolatedString => "interpolated string",
            ICollectionExpressionOperation => "collection expression",
            IThrowOperation => "throw",
            ITupleOperation tuple => operation.SemanticModel!.GetTypeInfo(tuple.Syntax).Type!.ToDisplayString(Format),
            { Type: { } type } => type.ToDisplayString(Format),
            _ => "null",
        };

        private void OnOther(OperationAnalysisContext context) {
            switch (context.Operation) {
                case IDelegateCreationOperation { IsImplicit: true }:
                    Others.Add(At(context.Operation.Syntax));
                    break;
                case ICoalesceOperation coalesce when !coalesce.ValueConversion.IsIdentity:
                    Others.Add(At(coalesce.Value.Syntax));
                    break;
                // An int stored in an int?: the value is not nullable where the target is.
                case ICoalesceAssignmentOperation { Target.Type: { IsValueType: true } target } assignment
                    when !SymbolEqualityComparer.Default.Equals(target, assignment.Type):
                    Others.Add(At(assignment.Value.Syntax));
                    break;
                case ISpreadOperation spread when !spread.ElementConversion.IsIdentity:
                    Others.Add(At(spread.Syntax));
                    break;
                case ICompoundAssignmentOperation compound:
                    if (!compound.InConversion.IsIdentity)
                        Others.Add(At(compound.Target.Syntax));
                    if (!compound.OutConversion.IsIdentity)
                        Others.Add(At(compound.Syntax));
                    break;
                case IForEachLoopOperation { LoopControlVariable: IVariableDeclaratorOperation variable, Syntax: Microsoft.CodeAnalysis.CSharp.Syntax.ForEachStatementSyntax loop }
                    when !SymbolEqualityComparer.Default.Equals(
                        variable.Symbol.Type, context.Operation.SemanticModel!.GetForEachStatementInfo(loop).ElementType):
                    Others.Add(At(loop.Type));
                    break;
                // The fixture deconstructs one pair whose elements both change type, and one in a loop whose first does.
                case IDeconstructionAssignmentOperation { Value: not ITupleOperation, Target: ITupleOperation target }:
                    foreach (var element in target.Elements)
                        Others.Add(At(element.Syntax));
                    break;
                case IForEachLoopOperation { LoopControlVariable: ITupleOperation target }:
                    Others.Add(At(target.Elements[0].Syntax));
                    break;
            }
        }

        private static string At(SyntaxNode syntax) {
            var span = syntax.GetLocation().GetLineSpan();
            return $"{span.Path}:{span.StartLinePosition.Line + 1}:{span.StartLinePosition.Character + 1}-{span.EndLinePosition.Line + 1}:{span.EndLinePosition.Character + 1}";
        }
    }

    private static readonly string[] Numbers = [
        "sbyte", "byte", "short", "ushort", "int", "uint", "long", "ulong", "nint", "nuint", "char", "float", "double", "decimal",
    ];

    /// <summary>Where Poly's rule table states something the compiler does not do. Each names both answers, so the row fails
    /// when either changes.</summary>
    private static string? KnownDisagreement(string source, string target, bool isCast) => (source, target, isCast) switch {
        // The compiler reads the value (and throws when there is none); it does not call Nullable<T>'s op_Explicit.
        _ when isCast && source == target + "?" =>
            $"Declared/None/csharp.nullable.unwrap/MayFail/System.Nullable`1[[{ClrName(target)}]].op_Explicit",
        // C# 11 ignores IntPtr's and UIntPtr's own operators: these conversions are built in, as the table says without the "?".
        ("long", "nint?", true) or ("nint", "int?", true) => "NullableLifted/Declared/csharp.nullable.lifted/Lossy/System.IntPtr.op_Explicit",
        ("ulong", "nuint?", true) or ("nuint", "uint?", true) => "NullableLifted/Declared/csharp.nullable.lifted/Lossy/System.UIntPtr.op_Explicit",
        _ => null,
    };

    [Test]
    public async Task Classification_EveryNumericPair_IsTheRuleTables() {
        string[] types = [.. Numbers, .. Numbers.Select(static type => type + "?")];
        (string Source, string Target, bool IsCast)[] pairs = [
            .. from isCast in new[] { false, true } from source in types from target in types where source != target select (source, target, isCast),
            .. types.Where(static type => type is not ("int" or "int?")).Select(static target => ("5", target, false)),
            // The compiler casts a constant to a nullable type in two steps, each a fact; the table states one.
            .. Numbers.Where(static type => type is not "int").Select(static target => ("5", target, true)),
        ];
        var result = RoslynPackage.Read(string.Concat(pairs.Select(static (pair, index) =>
            $"class P{index} {{ {Method(pair)} }}\n")));
        var facts = result.Conversions.ToLookup(static fact => fact.Span.Line);
        var differences = new List<string>();
        var compared = 0;
        for (var i = 0; i < pairs.Length; i++) {
            var pair = pairs[i];
            var fact = facts[i + 1].Single();
            // A pair with no implicit conversion does not compile without its cast.
            if (fact.Traits.HasFlag(ConversionTraits.UnsoundRegion))
                continue;
            compared++;
            var table = FromRuleTable(pair);
            var known = KnownDisagreement(pair.Source, pair.Target, pair.IsCast);
            if (known is null ? table != Describe(fact) : table != known || table == Describe(fact))
                differences.Add($"{pair}: compiler {Describe(fact)}, table {table}, listed {known}");
        }
        await Assert.That(string.Join("\n", differences)).IsEmpty();
        await Assert.That(compared).IsGreaterThan(900);
    }

    private static string Method((string Source, string Target, bool IsCast) pair) {
        var parameter = pair.Source == "5" ? "" : pair.Source + " x";
        return $"public {pair.Target} M({parameter}) {{ return {(pair.IsCast ? $"({pair.Target})" : "")}{(pair.Source == "5" ? "5" : "x")}; }}";
    }

    private static string Describe(ConversionFact fact) => $"{fact.Kind}/{fact.InnerKind}/{fact.Category}/{fact.Traits}/{fact.Method}";

    private static string FromRuleTable((string Source, string Target, bool IsCast) pair) {
        // Poly's reader has no nint keyword.
        var member = Method(pair).Replace("nuint", "System.UIntPtr").Replace("nint", "System.IntPtr");
        var analysis = CSharpInterpreter.Analyze(CSharpScript.ReadUnit("public class P { public P() { } " + member + " }"));
        return string.Join(" & ", analysis.GetConversions().Where(static conversion => conversion.Kind is not ConversionKind.Identity)
            .Select(conversion => Describe(ConversionFactAdapter.From(
                conversion, analysis.TypeSystem, "csharp", new SourceSpan("P.cs", 1, 1, 1, 1), ConversionSites.Return))));
    }

    private static string ClrName(string keyword) => keyword switch {
        "nint" => "System.IntPtr",
        "nuint" => "System.UIntPtr",
        _ => CSharpTypeNames.TypeOf(keyword)!.FullName!,
    };

    private static string FindRepo() {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent) {
            if (File.Exists(Path.Combine(directory.FullName, "Poly.slnx")))
                return directory.FullName;
        }
        throw new DirectoryNotFoundException("Poly.slnx is not above the test output.");
    }
}
