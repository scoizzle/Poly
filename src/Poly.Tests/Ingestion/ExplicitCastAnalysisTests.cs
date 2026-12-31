using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.Ingestion;

using AnalysisFinding = Poly.Extensions.Ingestion.AnalysisFinding;

namespace Poly.Tests.Ingestion;

public class ExplicitCastAnalysisTests {
    private static IngestResult Read(string source) =>
        RoslynPackage.Read("using System;\n" + source);

    private static IReadOnlyList<AnalysisFinding> Findings(IngestResult result, string code) =>
        [.. result.Findings.Where(finding => finding.Code == code)];

    private static IReadOnlyList<AnalysisFinding> ExplicitFindings(IngestResult result) =>
        [.. result.Findings.Where(finding => finding.Code is "CNV0002" or "CNV0003")];

    [Test]
    public async Task FloatingToIntegralCast_IsWarningDistinctFromImplicitInformation() {
        var result = Read("""
            class C {
                long Truncate(double d) => (long)d;
                int OutOfRange(double d) => (int)d;
                float Implicit(int i) => i;
            }
            """);
        var explicitFindings = Findings(result, "CNV0002");
        var implicitFindings = Findings(result, "CNV0001");
        await Assert.That(explicitFindings.Count).IsEqualTo(2);
        await Assert.That(explicitFindings.All(static finding =>
            finding.Severity == "hint"
            && finding.FactKind == AnalysisFactKinds.Conversion
            && finding.Category == "csharp.numeric.explicit"
            && finding.Site == ConversionSites.Cast)).IsTrue();
        await Assert.That(explicitFindings.Any(static finding =>
            finding.SourceType == "double" && finding.TargetType == "long")).IsTrue();
        await Assert.That(implicitFindings.Single().Severity).IsEqualTo("information");
    }

    [Test]
    public async Task NarrowerAndSignedUnsignedIntegralCasts_AreReported() {
        var result = Read("""
            class C {
                int FromLong(long x) => (int)x;
                byte FromInt(int x) => (byte)x;
                uint FromSigned(int x) => (uint)x;
                long FromUnsigned(ulong x) => (long)x;
            }
            """);
        var reported = Findings(result, "CNV0002");
        var targets = reported.Select(static finding => finding.TargetType).Order(StringComparer.Ordinal).ToArray();
        await Assert.That(string.Join(',', targets)).IsEqualTo("byte,int,long,uint");
    }

    [Test]
    public async Task DecimalCasts_ToIntegralAndFloating_AreReported() {
        var result = Read("""
            class C {
                int Integral(decimal x) => (int)x;
                double Precision(decimal x) => (double)x;
                float Single(decimal x) => (float)x;
            }
            """);
        var reported = Findings(result, "CNV0002");
        await Assert.That(reported.Count).IsEqualTo(3);
        await Assert.That(reported.Any(static finding => finding.SourceType == "decimal"
            && finding.TargetType == "int" && finding.Severity == "hint")).IsTrue();
        await Assert.That(reported.Any(static finding => finding.SourceType == "decimal"
            && finding.TargetType == "double")).IsTrue();
        await Assert.That(reported.Any(static finding => finding.SourceType == "decimal"
            && finding.TargetType == "float")).IsTrue();
    }

    [Test]
    public async Task LongOrUlongToDouble_IsReportedOnlyAbove2Pow53() {
        var result = Read("""
            class C {
                double Long(long x) => (double)x;
                double ULong(ulong x) => (double)x;
                double SmallConstant() => (double)5000L;
                double BoundaryConstant() => (double)9007199254740992L;
                double AboveConstant() => (double)9007199254740993L;
                double Guarded(long x) {
                    if (x < -9007199254740992L || x > 9007199254740992L) return 0;
                    return (double)x;
                }
            }
            """);
        var reported = Findings(result, "CNV0002");
        await Assert.That(reported.Count).IsEqualTo(3);
        await Assert.That(reported.Any(static finding => finding.SourceType == "long"
            && finding.TargetType == "double" && finding.Member!.EndsWith("Long(long)", StringComparison.Ordinal))).IsTrue();
        await Assert.That(reported.Any(static finding => finding.SourceType == "ulong"
            && finding.TargetType == "double" && finding.Member!.EndsWith("ULong(ulong)", StringComparison.Ordinal))).IsTrue();
        await Assert.That(reported.Any(static finding => finding.Span.Line == 7)).IsTrue();
        await Assert.That(reported.All(static finding => finding.Member is null
            || (!finding.Member.Contains("SmallConstant", StringComparison.Ordinal)
                && !finding.Member.Contains("BoundaryConstant", StringComparison.Ordinal)
                && !finding.Member.Contains("Guarded", StringComparison.Ordinal)))).IsTrue();
    }

    [Test]
    public async Task InRangeConstantsAndMasks_AreSuppressed() {
        var result = Read("""
            class C {
                byte Constant() => (byte)5;
                short NegativeConstant() => (short)-100;
                int ExactDouble() => (int)2.0;
                long ExactFloatingConstant() => (long)1e3d;
                byte Mask(int x) => (byte)(x & 0xFF);
                short ShortMask(int x) => (short)(x & 0x7FFF);
                byte BothBytes(int a, byte b) => (byte)(a & b);
                byte XorBytes(byte a, byte b) => (byte)(a ^ b);
            }
            """);
        await Assert.That(ExplicitFindings(result)).IsEmpty();
    }

    [Test]
    public async Task PriorRangeGuardsAndClamps_AreSuppressed() {
        var result = Read("""
            class C {
                byte EarlyExit(int x) {
                    if (x < 0 || x > 255) return 0;
                    return (byte)x;
                }
                byte BranchGuard(int x) {
                    if (x >= 0 && x <= 255) return (byte)x;
                    return 0;
                }
                byte PatternGuard(int x) {
                    if (x is >= 0 and <= 255) return (byte)x;
                    return 0;
                }
                byte Clamp(int x) {
                    x = Math.Clamp(x, 0, 255);
                    return (byte)x;
                }
                byte MinMax(int x) {
                    x = Math.Min(Math.Max(x, 0), 255);
                    return (byte)x;
                }
                byte Ternary(int x) {
                    x = x < 0 ? 0 : x > 255 ? 255 : x;
                    return (byte)x;
                }
            }
            """);
        await Assert.That(ExplicitFindings(result)).IsEmpty();
    }

    [Test]
    public async Task RoundedOperands_AreSuppressed() {
        var result = Read("""
            class C {
                int Floor(double d) => (int)Math.Floor(d);
                int Ceiling(double d) => (int)Math.Ceiling(d);
                int Round(double d) => (int)Math.Round(d);
                int Truncate(double d) => (int)Math.Truncate(d);
                int DecimalRound(decimal d) => (int)decimal.Round(d);
            }
            """);
        await Assert.That(ExplicitFindings(result)).IsEmpty();
    }

    [Test]
    public async Task CheckedCastsAreGuardedWhileUncheckedCastsReport() {
        var result = Read("""
            class C {
                int CheckedExpression(double d) => checked((int)d);
                int CheckedBlock(double d) { checked { return (int)d; } }
                int UncheckedExpression(double d) => unchecked((int)d);
                short CheckedArithmetic(int a, int b) { checked { return (short)(a + b); } }
                long CheckedMultiply(long a, long b) => checked(a * b);
            }
            """);
        var reported = Findings(result, "CNV0002");
        await Assert.That(reported.Count).IsEqualTo(1);
        await Assert.That(reported[0].Span.Line).IsEqualTo(5);
        await Assert.That(Findings(result, "CNV0003")).IsEmpty();
    }

    [Test]
    public async Task UncheckedArithmeticNarrowingAndOverflow_AreFlagged() {
        var result = Read("""
            class C {
                byte Sum(int a, int b) => (byte)(a + b);
                long Product(long a, long b) => a * b;
            }
            """);
        var narrowing = Findings(result, "CNV0002");
        var overflow = Findings(result, "CNV0003");
        await Assert.That(narrowing.Count).IsEqualTo(1);
        await Assert.That(narrowing[0].TargetType).IsEqualTo("byte");
        await Assert.That(overflow.Count).IsEqualTo(1);
        await Assert.That(overflow[0].Category).IsEqualTo("csharp.numeric.overflow");
        await Assert.That(overflow[0].Severity).IsEqualTo("hint");
    }

    [Test]
    public async Task FloatingNarrowingCast_IsReported() {
        var result = Read("class C { float Narrow(double d) => (float)d; }");
        var reported = Findings(result, "CNV0002");
        await Assert.That(reported.Count).IsEqualTo(1);
        await Assert.That(reported[0].SourceType).IsEqualTo("double");
        await Assert.That(reported[0].TargetType).IsEqualTo("float");
        await Assert.That(reported[0].Severity).IsEqualTo("hint");
    }

    [Test]
    public async Task SmallFractionalDivisor_DoesNotCrashOrLoseDocument() {
        var result = Read("class C { int M(double d) => (int)(d / 0.5); }");
        await Assert.That(result.Coverage.Entries).IsEmpty();
        await Assert.That(Findings(result, "CNV0002").Count).IsEqualTo(1);
    }

    [Test]
    public async Task LoopModifiedVariables_DoNotKeepPreLoopRanges() {
        var result = Read("""
            class C {
                void ForLoop(int n) { byte b = 0; for (int i = 0; i < n; i++) { b = (byte)i; } _ = b; }
                void WhileLoop(int n) { int x = 0; byte b = 0; while (n-- > 0) { b = (byte)x; x += 300; } _ = b; }
                void DoLoop(int n) { int x = 0; byte b = 0; do { b = (byte)x; x += 300; } while (n-- > 0); _ = b; }
            }
            """);
        await Assert.That(Findings(result, "CNV0002").Count).IsEqualTo(3);
    }

    [Test]
    public async Task IncrementRefOutDeconstructionAndLambdaWrites_ForgetRanges() {
        var result = Read("""
            class C {
                static void Set(out int x) { x = 1000; }
                byte Increment(int x) { if (x < 0 || x > 255) return 0; x++; return (byte)x; }
                byte OutArgument(int x) { if (x < 0 || x > 255) return 0; Set(out x); return (byte)x; }
                byte Deconstruct(int x) { if (x < 0 || x > 255) return 0; (x, _) = (1000, 1); return (byte)x; }
                byte LambdaWrite(int x) {
                    if (x < 0 || x > 255) return 0;
                    Action a = () => x = 1000;
                    a();
                    return (byte)x;
                }
            }
            """);
        await Assert.That(Findings(result, "CNV0002").Count).IsEqualTo(4);
    }

    [Test]
    public async Task BranchSwitchTryAndSavedConditionMerges_DoNotKeepStaleRanges() {
        var result = Read("""
            class C {
                static void Foo() { }
                byte SavedCondition(int x, bool c) {
                    bool ok = x >= 0 && x <= 255;
                    if (c) x = 1000;
                    if (ok) return (byte)x;
                    return 0;
                }
                byte SwitchMerge(int x, int k) {
                    if (x < 0 || x > 255) return 0;
                    switch (k) {
                        case 1: x = 1000; break;
                        case 2: x = 5; break;
                    }
                    return (byte)x;
                }
                byte TryMerge(int x) {
                    if (x < 0 || x > 255) return 0;
                    try { x = 1000; Foo(); x = 5; } catch { }
                    return (byte)x;
                }
            }
            """);
        await Assert.That(Findings(result, "CNV0002").Count).IsEqualTo(3);
    }

    [Test]
    public async Task FloatingPointDivisionAndModulo_ArePossiblyFractional() {
        var result = Read("""
            class C {
                int Modulo(double d) => (int)(d % 10);
                int Divide(double a) => (int)(a / 2.0);
                int DivideDecimal(decimal a) => (int)(a / 3m);
            }
            """);
        await Assert.That(Findings(result, "CNV0002").Count).IsEqualTo(3);
    }

    [Test]
    public async Task GuardedMultiplication_IsNotUncheckedOverflow() {
        var result = Read("""
            class C {
                long Guarded(long x) {
                    if (x < -1000 || x > 1000) return 0;
                    return x * 2;
                }
            }
            """);
        await Assert.That(Findings(result, "CNV0003")).IsEmpty();
    }

    [Test]
    public async Task CompoundAssignment_WithConstantRight_UsesConstantConvertedOperatorResult() {
        var result = Read("""
            class C {
                void BitOr(uint v, int x) { v |= 0x20; v |= x; }
                void Multiply(uint dist, int x) { dist *= 656; dist *= x; }
                void ByteOr(byte b) { b |= 0x80; }
            }
            """);
        var lossy = result.Findings.Where(static finding => finding.Code == "CNV0001"
            && finding.Traits.Contains("Lossy")).ToArray();
        // Only `v |= x` and `dist *= x` have a runtime int right operand: uint op int promotes both to long.
        await Assert.That(lossy.Length).IsEqualTo(2);
        await Assert.That(lossy.All(static finding =>
            finding.SourceType == "long" && finding.TargetType == "uint")).IsTrue();
        await Assert.That(lossy.All(static finding => finding.Span.Line == 3 || finding.Span.Line == 4)).IsTrue();
        await Assert.That(lossy.Any(static finding => finding.Span.Line == 3)).IsTrue();
        await Assert.That(lossy.Any(static finding => finding.Span.Line == 4)).IsTrue();
    }

    [Test]
    public async Task ExplicitConstantCastInParamsArgument_IsNotLossyAndKeepsBoxingSeparate() {
        var result = Read("""
            class C {
                static void Add(params object[] a) { }
                void M(int i) => Add(i, -1, (short)0, (short)0);
            }
            """);
        var rareCast = result.Findings.Where(static finding => finding.SourceType == "int"
            && finding.TargetType == "short").ToArray();
        await Assert.That(rareCast).IsEmpty();
        var boxed = result.Findings.Where(static finding => finding.SourceType == "short"
            && finding.TargetType == "object").ToArray();
        await Assert.That(boxed.Length).IsEqualTo(2);
        await Assert.That(boxed.All(static finding => finding.Category == "csharp.boxing"
            && !finding.Traits.Contains("Lossy"))).IsTrue();
    }
}
