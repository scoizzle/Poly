using Poly.Tests.TestHelpers;

namespace Poly.Tests.Interpretation.Vm.Abi;

/// <summary>One conversion row in the Roslyn-differential corpus.</summary>
/// <param name="Id">Stable row identifier.</param>
/// <param name="Issue">The open issue pinning a known VM-vs-Roslyn divergence, or null when the row agrees.</param>
/// <param name="Roslyn">Recorded Roslyn outcome: <c>value:Type:Text</c>, <c>error:CSxxxx</c>, or <c>throw:Type</c>.</param>
/// <param name="Vm">Recorded VM outcome in the same spelling.</param>
/// <param name="Types">Row-specific declarations added after the shared prelude.</param>
/// <param name="Body">The body of <c>Ops.Run()</c>, which returns <c>long</c>.</param>
public sealed record ConversionCorpusRow(
    string Id,
    int? Issue,
    string Roslyn,
    string Vm,
    string Types,
    string Body) {
    public override string ToString() => Id;
}

public class ConversionCorpusTests {
    private const string PreludeTypes = """
        public class Host {
            public sbyte SB; public byte B; public short S; public ushort US; public int I; public uint U; public long L; public ulong UL;
            public float F; public double D; public decimal M; public char C; public bool Flag; public string Str; public object Obj;
            public sbyte? SBN; public byte? BN; public short? SN; public ushort? USN; public int? IN; public uint? UN; public long? LN; public ulong? ULN;
            public float? FN; public double? DN; public decimal? MN; public char? CN; public bool? FlagN;
            public System.DayOfWeek E; public System.DayOfWeek? EN;
            public byte PB { get; set; }
            public short PS { get; set; }
            public int? PIN { get; set; }
            public uint PUI { get; set; }
            public ulong PUL { get; set; }
            public object PObj { get; set; }
            public Host() { }
            public byte TakeB(byte b) => b;
            public short TakeS(short s) => s;
            public ushort TakeUS(ushort s) => s;
            public uint TakeU(uint u) => u;
            public ulong TakeUL(ulong u) => u;
            public int TakeN(int? n) => n ?? -1;
            public int TakeD(double d) => (int)d;
            public int TakeO(object o) => o == null ? -1 : (int)o;
        }
        """;

    public static IEnumerable<ConversionCorpusRow> Rows => ConversionCorpusData.Rows;

    private static string Declarations(ConversionCorpusRow row) =>
        PreludeTypes + "\n" + row.Types + "\n" + $$"""
            public class Ops {
                public Ops() { }
                public long Run() { {{row.Body}} }
            }
            """;

    private static string AssemblyName(ConversionCorpusRow row) =>
        "ConversionCorpus_" + new string([.. row.Id.Select(static c => char.IsLetterOrDigit(c) ? c : '_')]);

    [Test]
    public async Task RowIds_AreUnique() {
        var duplicates = Rows.GroupBy(static row => row.Id, StringComparer.Ordinal)
            .Where(static group => group.Count() > 1)
            .Select(static group => group.Key)
            .ToArray();
        await Assert.That(string.Join(", ", duplicates)).IsEmpty();
    }

    [Test]
    [MethodDataSource(nameof(Rows))]
    public async Task Row_MatchesRecordedRoslynAndVm(ConversionCorpusRow row) {
        var declarations = Declarations(row);
        var roslyn = ConversionDifferential.RunRoslyn(declarations, "Ops", "Run", AssemblyName(row));
        var vm = ConversionDifferential.RunVm(declarations + "\nnew Ops().Run();");
        await Assert.That(roslyn).IsEqualTo(row.Roslyn).Because($"recorded Roslyn outcome drift for {row.Id}");
        await Assert.That(vm).IsEqualTo(row.Vm).Because($"recorded VM outcome drift for {row.Id}");
        var agrees = ConversionDifferential.Agrees(roslyn, vm);
        if (row.Issue is { } issue) {
            await Assert.That(agrees).IsFalse()
                .Because($"{row.Id} agrees now; remove its #{issue} known-divergence pin");
        }
        else {
            await Assert.That(agrees).IsTrue()
                .Because($"{row.Id} disagrees with Roslyn: VM={vm}, Roslyn={roslyn}");
        }
    }

}
