using Poly.Tests.Interpretation.Vm.Abi;

namespace Poly.Tests.TestHelpers;

internal static class ConversionCorpusData {
    public static IReadOnlyList<ConversionCorpusRow> Rows { get; } = [
        new(
            "const-long-return-ulong",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class ConstReturnHost { public ConstReturnHost() { } public ulong Ret() { const long k = 5; return k; } }
            """,
            Body: """
                return (long)new ConstReturnHost().Ret();
            """),
        new(
            "const-long-write-ulong",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class ConstWriteHost { public ulong U; public ConstWriteHost() { } public void Write() { const long k = 5; this.U = k; } }
            """,
            Body: """
                var h = new ConstWriteHost(); h.Write(); return (long)h.U;
            """),
        new(
            "const-long-arg-ulong-clr",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                const long k = 5; return (long)System.Math.Max(k, 0UL);
            """),
        new(
            "const-long-module-arg-ulong",
            Issue: 1290,
            Roslyn: "value:Int64:5",
            Vm: "error:VmTypeCompatibility",
            Types: "",
            Body: """
                const long k = 5; return (long)new Host().TakeUL(k);
            """),
        new(
            "const-long-negative-return-ulong",
            Issue: null,
            Roslyn: "error:CS0031",
            Vm: "error:VmCompileRejected",
            Types: """
                public class ConstNegReturnHost { public ConstNegReturnHost() { } public ulong Ret() { const long k = -1; return k; } }
            """,
            Body: """
                return (long)new ConstNegReturnHost().Ret();
            """),
        new(
            "const-long-negative-write-ulong",
            Issue: null,
            Roslyn: "error:CS0031",
            Vm: "error:VmTypeCompatibility",
            Types: """
                public class ConstNegWriteHost { public ulong U; public ConstNegWriteHost() { } public void Write() { const long k = -1; this.U = k; } }
            """,
            Body: """
                var h = new ConstNegWriteHost(); h.Write(); return (long)h.U;
            """),
        new(
            "const-long-binary-add-ulong",
            Issue: 1291,
            Roslyn: "value:Int64:6",
            Vm: "error:VmTypeCompatibility",
            Types: """
                public class ConstAddHost { public ConstAddHost() { } public ulong R() { const long k = 5; return k + 1UL; } }
            """,
            Body: """
                return (long)new ConstAddHost().R();
            """),
        new(
            "const-long-coalesce-ulong",
            Issue: 1291,
            Roslyn: "value:Int64:5",
            Vm: "error:VmCompileRejected",
            Types: """
                public class ConstCoalesceHost { public ConstCoalesceHost() { } public ulong R(ulong? n) { const long k = 5; return n ?? k; } }
            """,
            Body: """
                return (long)new ConstCoalesceHost().R(null);
            """),
        new(
            "return-int-to-double",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetIntDouble { public RetIntDouble() { } public double D() => 5; }
            """,
            Body: """
                return (long)new RetIntDouble().D();
            """),
        new(
            "return-int-to-float",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetIntFloat { public RetIntFloat() { } public float F() => 5; }
            """,
            Body: """
                return (long)new RetIntFloat().F();
            """),
        new(
            "return-int-to-decimal",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetIntDecimal { public RetIntDecimal() { } public decimal M() => 5; }
            """,
            Body: """
                return (long)new RetIntDecimal().M();
            """),
        new(
            "return-int-to-long",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetIntLong { public RetIntLong() { } public long L() => 5; }
            """,
            Body: """
                return new RetIntLong().L();
            """),
        new(
            "return-int-to-uint",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetIntUInt { public RetIntUInt() { } public uint U() => 5; }
            """,
            Body: """
                return (long)new RetIntUInt().U();
            """),
        new(
            "return-int-to-ulong",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetIntULong { public RetIntULong() { } public ulong UL() => 5; }
            """,
            Body: """
                return (long)new RetIntULong().UL();
            """),
        new(
            "return-int-to-short",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetIntShort { public RetIntShort() { } public short S() => 5; }
            """,
            Body: """
                return new RetIntShort().S();
            """),
        new(
            "return-int-to-byte",
            Issue: null,
            Roslyn: "value:Int64:7",
            Vm: "value:Int64:7",
            Types: """
                public class RetIntByte { public RetIntByte() { } public byte B() => 7; }
            """,
            Body: """
                return new RetIntByte().B();
            """),
        new(
            "return-int-to-sbyte",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetIntSByte { public RetIntSByte() { } public sbyte B() => 5; }
            """,
            Body: """
                return new RetIntSByte().B();
            """),
        new(
            "return-int-to-ushort",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetIntUShort { public RetIntUShort() { } public ushort S() => 5; }
            """,
            Body: """
                return new RetIntUShort().S();
            """),
        new(
            "return-const-int-to-short",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetConstIntShort { public RetConstIntShort() { } public short S() { const int c = 5; return c; } }
            """,
            Body: """
                return new RetConstIntShort().S();
            """),
        new(
            "return-const-int-to-byte",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetConstIntByte { public RetConstIntByte() { } public byte B() { const int c = 5; return c; } }
            """,
            Body: """
                return new RetConstIntByte().B();
            """),
        new(
            "return-const-long-positive-ulong",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetConstLongULong { public RetConstLongULong() { } public ulong UL() { const long k = 5; return k; } }
            """,
            Body: """
                return (long)new RetConstLongULong().UL();
            """),
        new(
            "return-char-to-long",
            Issue: null,
            Roslyn: "value:Int64:97",
            Vm: "value:Int64:97",
            Types: """
                public class RetCharLong { public RetCharLong() { } public long L() => 'a'; }
            """,
            Body: """
                return new RetCharLong().L();
            """),
        new(
            "return-char-to-int",
            Issue: null,
            Roslyn: "value:Int64:97",
            Vm: "value:Int64:97",
            Types: """
                public class RetCharInt { public RetCharInt() { } public int I() => 'a'; }
            """,
            Body: """
                return new RetCharInt().I();
            """),
        new(
            "return-char-to-ulong",
            Issue: null,
            Roslyn: "value:Int64:97",
            Vm: "value:Int64:97",
            Types: """
                public class RetCharULong { public RetCharULong() { } public ulong UL() => 'a'; }
            """,
            Body: """
                return (long)new RetCharULong().UL();
            """),
        new(
            "return-char-to-double",
            Issue: null,
            Roslyn: "value:Int64:97",
            Vm: "value:Int64:97",
            Types: """
                public class RetCharDouble { public RetCharDouble() { } public double D() => 'a'; }
            """,
            Body: """
                return (long)new RetCharDouble().D();
            """),
        new(
            "return-int-to-nullable-int",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetNullableInt { public RetNullableInt() { } public int? N() => 5; }
            """,
            Body: """
                var v = new RetNullableInt().N(); return v.HasValue ? (long)v.Value : -1;
            """),
        new(
            "return-int-to-nullable-double",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetNullableDouble { public RetNullableDouble() { } public double? N() => 5; }
            """,
            Body: """
                var v = new RetNullableDouble().N(); return v.HasValue ? (long)v.Value : -1;
            """),
        new(
            "return-int-to-enum-zero",
            Issue: null,
            Roslyn: "value:Int64:0",
            Vm: "value:Int64:0",
            Types: """
                public class RetEnumZero { public RetEnumZero() { } public System.DayOfWeek E() => 0; }
            """,
            Body: """
                return (int)new RetEnumZero().E();
            """),
        new(
            "return-int-to-enum-nonzero",
            Issue: null,
            Roslyn: "error:CS0266",
            Vm: "error:VmCompileRejected",
            Types: """
                public class RetEnumOne { public RetEnumOne() { } public System.DayOfWeek E() => 1; }
            """,
            Body: """
                return (int)new RetEnumOne().E();
            """),
        new(
            "return-int-to-nullable-enum-zero",
            Issue: null,
            Roslyn: "value:Int64:0",
            Vm: "value:Int64:0",
            Types: """
                public class RetNullableEnum { public RetNullableEnum() { } public System.DayOfWeek? E() => 0; }
            """,
            Body: """
                var v = new RetNullableEnum().E(); return v.HasValue ? (int)v.Value : -1;
            """),
        new(
            "return-byte-overflow",
            Issue: null,
            Roslyn: "error:CS0031",
            Vm: "error:VmCompileRejected",
            Types: """
                public class RetByteOverflow { public RetByteOverflow() { } public byte B() => 256; }
            """,
            Body: """
                return new RetByteOverflow().B();
            """),
        new(
            "return-byte-negative",
            Issue: null,
            Roslyn: "error:CS0031",
            Vm: "error:VmCompileRejected",
            Types: """
                public class RetByteNegative { public RetByteNegative() { } public byte B() => -1; }
            """,
            Body: """
                return new RetByteNegative().B();
            """),
        new(
            "return-explicit-double-to-int",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetCastInt { public RetCastInt() { } public int I() => (int)5.9; }
            """,
            Body: """
                return new RetCastInt().I();
            """),
        new(
            "return-string-null",
            Issue: null,
            Roslyn: "value:Int64:-1",
            Vm: "value:Int64:-1",
            Types: """
                public class RetStringNull { public RetStringNull() { } public string S() { return null; } }
            """,
            Body: """
                return new RetStringNull().S() == null ? -1 : 1;
            """),
        new(
            "return-nullable-conditional-taken",
            Issue: null,
            Roslyn: "value:Int64:-1",
            Vm: "value:Int64:-1",
            Types: """
                public class RetCondNull { public RetCondNull() { } public int? C(bool b) { return b ? null : 5; } }
            """,
            Body: """
                return new RetCondNull().C(true) ?? -1;
            """),
        new(
            "return-nullable-conditional-value",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetCondNull { public RetCondNull() { } public int? C(bool b) { return b ? null : 5; } }
            """,
            Body: """
                return new RetCondNull().C(false) ?? -1;
            """),
        new(
            "return-nullable-short-conditional",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetShortNullableCond { public RetShortNullableCond() { } public short? C(bool b) => b ? null : 5; }
            """,
            Body: """
                return new RetShortNullableCond().C(false) ?? -1;
            """),
        new(
            "return-object-conditional",
            Issue: null,
            Roslyn: "value:Int64:-1",
            Vm: "value:Int64:-1",
            Types: """
                public class RetObjectCond { public RetObjectCond() { } public object O(bool b) => b ? 5 : null; }
            """,
            Body: """
                var o = new RetObjectCond().O(false); return o == null ? -1 : (int)o;
            """),
        new(
            "return-async-int-from-parameter",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetAsync { public RetAsync() { } public async System.Threading.Tasks.Task<int> A(int x) { await System.Threading.Tasks.Task.CompletedTask; return x; } }
            """,
            Body: """
                return (long)new RetAsync().A(5).Result;
            """),
        new(
            "return-async-double-from-parameter",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetAsyncDouble { public RetAsyncDouble() { } public async System.Threading.Tasks.Task<double> A(int x) { await System.Threading.Tasks.Task.CompletedTask; return x; } }
            """,
            Body: """
                return (long)new RetAsyncDouble().A(5).Result;
            """),
        new(
            "return-async-nullable-conditional",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetAsyncNullable { public RetAsyncNullable() { } public async System.Threading.Tasks.Task<int?> C(bool b) { await System.Threading.Tasks.Task.CompletedTask; return b ? null : 5; } }
            """,
            Body: """
                return new RetAsyncNullable().C(false).Result ?? -1;
            """),
        new(
            "return-erased-generic-int",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class ErasedBox<T> { public ErasedBox() { } public int Get(object o) { return (int)o; } }
            """,
            Body: """
                return (int)new ErasedBox<int>().Get(5);
            """),
        new(
            "return-decimal-from-int-param",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetDecimalParam { public RetDecimalParam() { } public decimal D(int x) => x; }
            """,
            Body: """
                return (long)new RetDecimalParam().D(5);
            """),
        new(
            "return-object-from-int-param",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class RetObjectParam { public RetObjectParam() { } public object O(int x) => x; }
            """,
            Body: """
                return (int)new RetObjectParam().O(5);
            """),
        new(
            "write-double-member-literal",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                var h = new Host(); h.D = 2.5; return (int)(h.D * 2);
            """),
        new(
            "write-float-member-literal",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                var h = new Host(); h.F = 2.5f; return (int)(h.F * 2);
            """),
        new(
            "write-decimal-member-literal",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                var h = new Host(); h.M = 2.5m; return (int)(h.M * 2);
            """),
        new(
            "write-int-to-double-member",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                var h = new Host(); h.D = 5; return (int)h.D;
            """),
        new(
            "write-byte-literal",
            Issue: null,
            Roslyn: "value:Int64:7",
            Vm: "value:Int64:7",
            Types: "",
            Body: """
                var h = new Host(); h.B = 7; return h.B;
            """),
        new(
            "write-sbyte-literal",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                var h = new Host(); h.SB = 5; return h.SB;
            """),
        new(
            "write-short-const-local",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                var h = new Host(); const int c = 5; h.S = c; return h.S;
            """),
        new(
            "write-const-long-ulong",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                var h = new Host(); const long k = 5; h.UL = k; return (long)h.UL;
            """),
        new(
            "write-byte-overflow",
            Issue: null,
            Roslyn: "error:CS0031",
            Vm: "error:VmTypeCompatibility",
            Types: "",
            Body: """
                var h = new Host(); h.B = 256; return h.B;
            """),
        new(
            "write-byte-negative",
            Issue: null,
            Roslyn: "error:CS0031",
            Vm: "error:VmTypeCompatibility",
            Types: "",
            Body: """
                var h = new Host(); h.B = -1; return h.B;
            """),
        new(
            "write-nullable-int-literal",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                var h = new Host(); h.IN = 5; return h.IN ?? -1;
            """),
        new(
            "write-nullable-int-null",
            Issue: null,
            Roslyn: "value:Int64:-1",
            Vm: "value:Int64:-1",
            Types: "",
            Body: """
                var h = new Host(); h.IN = null; return h.IN ?? -1;
            """),
        new(
            "write-enum-zero",
            Issue: null,
            Roslyn: "value:Int64:0",
            Vm: "value:Int64:0",
            Types: "",
            Body: """
                var h = new Host(); h.E = 0; return (int)h.E;
            """),
        new(
            "write-enum-nonzero",
            Issue: null,
            Roslyn: "error:CS0266",
            Vm: "error:VmTypeCompatibility",
            Types: "",
            Body: """
                var h = new Host(); h.E = 1; return (int)h.E;
            """),
        new(
            "write-object-int",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                var h = new Host(); h.Obj = 5; return h.Obj == null ? -1 : (int)h.Obj;
            """),
        new(
            "write-property-short",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                var h = new Host(); h.PS = 5; return h.PS;
            """),
        new(
            "write-property-object-int",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                var h = new Host(); h.PObj = 5; return h.PObj == null ? -1 : (int)h.PObj;
            """),
        new(
            "write-nullable-property-int",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                var h = new Host(); h.PIN = 5; return h.PIN ?? -1;
            """),
        new(
            "write-array-int",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                var a = new int[1]; a[0] = 5; return a[0];
            """),
        new(
            "write-array-byte-const",
            Issue: null,
            Roslyn: "value:Int64:7",
            Vm: "value:Int64:7",
            Types: "",
            Body: """
                var a = new byte[1]; const int c = 7; a[0] = c; return a[0];
            """),
        new(
            "write-array-byte-overflow",
            Issue: 1266,
            Roslyn: "error:CS0031",
            Vm: "value:Int64:0",
            Types: "",
            Body: """
                var a = new byte[1]; a[0] = 256; return a[0];
            """),
        new(
            "write-compound-member-byte",
            Issue: null,
            Roslyn: "value:Int64:4",
            Vm: "value:Int64:4",
            Types: "",
            Body: """
                var h = new Host(); h.B = 250; h.B += 10; return h.B;
            """),
        new(
            "write-compound-member-nullable",
            Issue: null,
            Roslyn: "value:Int64:4",
            Vm: "value:Int64:4",
            Types: "",
            Body: """
                var h = new Host(); h.BN = 250; h.BN += 10; return h.BN ?? -1;
            """),
        new(
            "write-compound-member-property-byte",
            Issue: null,
            Roslyn: "value:Int64:4",
            Vm: "value:Int64:4",
            Types: "",
            Body: """
                var h = new Host(); h.PB = 250; h.PB += 10; return h.PB;
            """),
        new(
            "write-compound-local-byte",
            Issue: 1293,
            Roslyn: "value:Int64:4",
            Vm: "error:VmTypeCompatibility",
            Types: "",
            Body: """
                byte b = 250; b += 10; return b;
            """),
        new(
            "write-compound-array-byte",
            Issue: null,
            Roslyn: "value:Int64:4",
            Vm: "value:Int64:4",
            Types: "",
            Body: """
                var a = new byte[1]; a[0] = 250; a[0] += 10; return a[0];
            """),
        new(
            "write-compound-local-int-double",
            Issue: null,
            Roslyn: "error:CS0266",
            Vm: "error:VmTypeCompatibility",
            Types: "",
            Body: """
                int i = 1; i += 1.5; return i;
            """),
        new(
            "write-plain-local-byte-valid",
            Issue: null,
            Roslyn: "value:Int64:7",
            Vm: "value:Int64:7",
            Types: "",
            Body: """
                byte b = 7; return b;
            """),
        new(
            "write-plain-local-byte-negative",
            Issue: null,
            Roslyn: "error:CS0031",
            Vm: "error:VmTypeCompatibility",
            Types: "",
            Body: """
                byte b = -1; return b;
            """),
        new(
            "write-plain-local-byte-overflow",
            Issue: null,
            Roslyn: "error:CS0031",
            Vm: "error:VmTypeCompatibility",
            Types: "",
            Body: """
                byte b = 256; return b;
            """),
        new(
            "write-plain-local-int-to-short-invalid",
            Issue: null,
            Roslyn: "error:CS0266",
            Vm: "error:VmTypeCompatibility",
            Types: "",
            Body: """
                int x = 5; short s = x; return s;
            """),
        new(
            "write-plain-local-const-int-to-short",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                const int c = 5; short s = c; return s;
            """),
        new(
            "write-plain-local-const-long-to-ulong",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                const long k = 5; ulong u = k; return (long)u;
            """),
        new(
            "write-plain-local-const-long-negative-ulong",
            Issue: null,
            Roslyn: "error:CS0031",
            Vm: "error:VmTypeCompatibility",
            Types: "",
            Body: """
                const long k = -1; ulong u = k; return (long)u;
            """),
        new(
            "assign-int-to-long-local",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                int x = 5; long y = x; return y;
            """),
        new(
            "assign-int-to-double-local",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                double d = 5; return (int)d;
            """),
        new(
            "assign-int-to-nullable-local",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                int? n = 5; return n ?? -1;
            """),
        new(
            "assign-null-to-nullable-local",
            Issue: null,
            Roslyn: "value:Int64:-1",
            Vm: "value:Int64:-1",
            Types: "",
            Body: """
                int? n = null; return n ?? -1;
            """),
        new(
            "assign-char-to-long",
            Issue: null,
            Roslyn: "value:Int64:97",
            Vm: "value:Int64:97",
            Types: "",
            Body: """
                long l = 'a'; return l;
            """),
        new(
            "assign-char-to-int-const",
            Issue: null,
            Roslyn: "value:Int64:97",
            Vm: "value:Int64:97",
            Types: "",
            Body: """
                const char c = 'a'; int i = c; return i;
            """),
        new(
            "cast-int-to-double",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                double d = (double)5; return (int)d;
            """),
        new(
            "cast-double-to-int",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                return (int)5.9;
            """),
        new(
            "cast-decimal-to-int",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                return (int)5.9m;
            """),
        new(
            "cast-const-long-to-ulong-positive",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                const long k = 5; ulong u = (ulong)k; return (long)u;
            """),
        new(
            "cast-const-long-to-ulong-negative",
            Issue: 1299,
            Roslyn: "error:CS0221",
            Vm: "value:Int64:-1",
            Types: "",
            Body: """
                const long k = -1; ulong u = (ulong)k; return (long)u;
            """),
        new(
            "cast-nullable-int-unwrap",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                int? n = 5; return (int)n;
            """),
        new(
            "cast-nullable-int-null-unwrap",
            Issue: null,
            Roslyn: "throw:InvalidOperationException",
            Vm: "throw:InvalidOperationException",
            Types: "",
            Body: """
                int? n = null; return (int)n;
            """),
        new(
            "cast-invalid-string-to-int",
            Issue: null,
            Roslyn: "error:CS0030",
            Vm: "error:VmTypeCompatibility",
            Types: "",
            Body: """
                return (int)"x";
            """),
        new(
            "cast-long-to-int-truncates",
            Issue: 1299,
            Roslyn: "error:CS0221",
            Vm: "value:Int64:-1294967296",
            Types: "",
            Body: """
                return (int)(long)3000000000L;
            """),
        new(
            "cast-nullable-double-to-int",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                double? d = 5.5; return (int)(d ?? -1);
            """),
        new(
            "arg-inline-lambda-int-to-double",
            Issue: null,
            Roslyn: "error:CS0149",
            Vm: "error:VmCompileRejected",
            Types: "",
            Body: """
                return ((double p) => (int)(p * 2))(5);
            """),
        new(
            "arg-inline-lambda-int-to-nullable",
            Issue: null,
            Roslyn: "error:CS0149",
            Vm: "error:VmCompileRejected",
            Types: "",
            Body: """
                return ((int? p) => p ?? -9)(5);
            """),
        new(
            "arg-inline-lambda-int-to-object",
            Issue: null,
            Roslyn: "error:CS0149",
            Vm: "error:VmCompileRejected",
            Types: "",
            Body: """
                return ((object o) => o == null ? 1 : 0)(5);
            """),
        new(
            "arg-inline-lambda-const-long-ulong",
            Issue: null,
            Roslyn: "error:CS0149",
            Vm: "error:VmCompileRejected",
            Types: "",
            Body: """
                const long k = 5; return (long)((ulong p) => p)(k);
            """),
        new(
            "arg-inline-lambda-int-to-ulong",
            Issue: null,
            Roslyn: "error:CS0149",
            Vm: "error:VmCompileRejected",
            Types: "",
            Body: """
                return (long)((ulong p) => p)(5);
            """),
        new(
            "arg-stored-delegate-untyped-param",
            Issue: 1304,
            Roslyn: "value:Int64:3",
            Vm: "error:VmTypeCompatibility",
            Types: "",
            Body: """
                System.Func<string, int> f = s => s.Length; return f("abc");
            """),
        new(
            "arg-stored-delegate-typed-param",
            Issue: 1304,
            Roslyn: "value:Int64:6",
            Vm: "error:VmTypeCompatibility",
            Types: "",
            Body: """
                System.Func<int, int> f = (int x) => x + 1; return f(5);
            """),
        new(
            "arg-generic-closed-double",
            Issue: null,
            Roslyn: "value:Int64:4",
            Vm: "value:Int64:4",
            Types: """
                public class Box<T> { public Box() { } public T Echo(T v) => v; }
            """,
            Body: """
                var b = new Box<double>(); return (int)(b.Echo(2) * 2);
            """),
        new(
            "arg-generic-closed-long",
            Issue: null,
            Roslyn: "value:Int64:2",
            Vm: "value:Int64:2",
            Types: """
                public class Box<T> { public Box() { } public T Echo(T v) => v; }
            """,
            Body: """
                var b = new Box<long>(); return b.Echo(2);
            """),
        new(
            "arg-generic-closed-float",
            Issue: null,
            Roslyn: "value:Int64:2",
            Vm: "value:Int64:2",
            Types: """
                public class Box<T> { public Box() { } public T Echo(T v) => v; }
            """,
            Body: """
                var b = new Box<float>(); return (int)b.Echo(2);
            """),
        new(
            "arg-generic-closed-short-const",
            Issue: 1290,
            Roslyn: "value:Int64:5",
            Vm: "error:VmTypeCompatibility",
            Types: """
                public class Box<T> { public Box() { } public T Echo(T v) => v; }
            """,
            Body: """
                var b = new Box<short>(); return (long)b.Echo(5);
            """),
        new(
            "arg-generic-closed-enum-zero",
            Issue: 1290,
            Roslyn: "value:Int64:0",
            Vm: "error:VmTypeCompatibility",
            Types: """
                public class Box<T> { public Box() { } public T Echo(T v) => v; }
            """,
            Body: """
                var b = new Box<System.DayOfWeek>(); return (int)b.Echo(0);
            """),
        new(
            "arg-generic-closed-ulong-const-long",
            Issue: 1290,
            Roslyn: "value:Int64:5",
            Vm: "error:VmTypeCompatibility",
            Types: """
                public class Box<T> { public Box() { } public T Echo(T v) => v; }
            """,
            Body: """
                var b = new Box<ulong>(); const long k = 5; return (long)b.Echo(k);
            """),
        new(
            "arg-erased-generic-object-int",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class Ob<T> { public Ob() { } public object Obj(T v) { return v; } }
            """,
            Body: """
                return new Ob<int>().Obj(5) == null ? -1 : (int)new Ob<int>().Obj(5);
            """),
        new(
            "arg-constructor-int-to-double",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class CtorHost { public long V; public CtorHost(double d) { this.V = (long)d; } }
            """,
            Body: """
                var c = new CtorHost(5); return c.V;
            """),
        new(
            "arg-constructor-const-long-ulong",
            Issue: 1290,
            Roslyn: "value:Int64:5",
            Vm: "error:VmTypeCompatibility",
            Types: """
                public class CtorULongHost { public ulong V; public CtorULongHost(ulong u) { this.V = u; } }
            """,
            Body: """
                const long k = 5; var c = new CtorULongHost(k); return (long)c.V;
            """),
        new(
            "arg-clr-math-max-int-ulong",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                return (long)System.Math.Max((ulong)5, 0);
            """),
        new(
            "arg-clr-math-max-const-long-ulong",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                const long k = 5; return (long)System.Math.Max(k, 0UL);
            """),
        new(
            "arg-module-byte-literal",
            Issue: 1290,
            Roslyn: "value:Int64:7",
            Vm: "error:VmTypeCompatibility",
            Types: "",
            Body: """
                return (long)new Host().TakeB(7);
            """),
        new(
            "arg-module-byte-explicit-cast",
            Issue: null,
            Roslyn: "value:Int64:7",
            Vm: "value:Int64:7",
            Types: "",
            Body: """
                return (long)new Host().TakeB((byte)7);
            """),
        new(
            "arg-module-double-int",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                return (long)new Host().TakeD(5);
            """),
        new(
            "arg-module-nullable-int",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                return (long)new Host().TakeN(5);
            """),
        new(
            "arg-module-object-int",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                return (long)new Host().TakeO(5);
            """),
        new(
            "arg-module-invalid-null-to-double",
            Issue: null,
            Roslyn: "error:CS1503",
            Vm: "error:VmTypeCompatibility",
            Types: "",
            Body: """
                return (long)new Host().TakeD(null);
            """),
        new(
            "arg-inline-lambda-invalid-null-to-int",
            Issue: null,
            Roslyn: "error:CS0149",
            Vm: "error:VmCompileRejected",
            Types: "",
            Body: """
                return ((int p) => p)(null);
            """),
        new(
            "cond-null-arm-local-true",
            Issue: null,
            Roslyn: "value:Int64:-1",
            Vm: "value:Int64:-1",
            Types: "",
            Body: """
                bool b = true; int? n = b ? null : 5; return n == null ? -1 : (int)n;
            """),
        new(
            "cond-null-arm-local-false",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                bool b = false; int? n = b ? null : 5; return n == null ? -1 : (int)n;
            """),
        new(
            "cond-value-arm-local",
            Issue: null,
            Roslyn: "value:Int64:-1",
            Vm: "value:Int64:-1",
            Types: "",
            Body: """
                bool b = false; int? n = b ? 5 : null; return n ?? -1;
            """),
        new(
            "cond-target-default-local-false",
            Issue: null,
            Roslyn: "value:Int64:0",
            Vm: "value:Int64:0",
            Types: "",
            Body: """
                bool b = false; int? n = b ? 5 : default; return n ?? -1;
            """),
        new(
            "cond-target-default-local-true",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                bool b = true; int? n = b ? 5 : default; return n ?? -1;
            """),
        new(
            "cond-target-default-object-false",
            Issue: null,
            Roslyn: "value:Int64:0",
            Vm: "value:Int64:0",
            Types: "",
            Body: """
                bool b = false; object o = b ? 5 : default; return o == null ? -1 : (int)o;
            """),
        new(
            "cond-target-default-object-true",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                bool b = true; object o = b ? 5 : default; return o == null ? -1 : (int)o;
            """),
        new(
            "cond-explicit-nullable-int",
            Issue: null,
            Roslyn: "value:Int64:-1",
            Vm: "value:Int64:-1",
            Types: "",
            Body: """
                int? n = true ? null : (int?)5; return n == null ? -1 : 1;
            """),
        new(
            "coalesce-nullable-int-null",
            Issue: null,
            Roslyn: "value:Int64:-1",
            Vm: "value:Int64:-1",
            Types: "",
            Body: """
                int? n = null; return n ?? -1;
            """),
        new(
            "coalesce-nullable-int-value",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                int? n = 5; return n ?? -1;
            """),
        new(
            "coalesce-const-local-byte",
            Issue: null,
            Roslyn: "value:Int64:3",
            Vm: "value:Int64:3",
            Types: "",
            Body: """
                byte? nb = null; const int k = 3; var x = nb ?? k; return x;
            """),
        new(
            "coalesce-const-long-ulong",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                ulong? nb = null; const long k = 5; var x = nb ?? k; return (long)x;
            """),
        new(
            "coalesce-default-nullable",
            Issue: null,
            Roslyn: "value:Int64:0",
            Vm: "value:Int64:0",
            Types: "",
            Body: """
                int? n = null; return n ?? default;
            """),
        new(
            "equality-default-nullable",
            Issue: null,
            Roslyn: "value:Int64:1",
            Vm: "value:Int64:1",
            Types: "",
            Body: """
                int? n = null; return n == default ? 1 : 0;
            """),
        new(
            "inequality-default-nullable",
            Issue: null,
            Roslyn: "value:Int64:0",
            Vm: "value:Int64:0",
            Types: "",
            Body: """
                int? n = null; return n != default ? 1 : 0;
            """),
        new(
            "lift-int-to-nullable-int-return",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class LiftReturn { public LiftReturn() { } public int? N() { int x = 5; return x; } }
            """,
            Body: """
                return new LiftReturn().N() ?? -1;
            """),
        new(
            "lift-int-to-nullable-double-return",
            Issue: null,
            Roslyn: "value:Int64:1",
            Vm: "value:Int64:1",
            Types: """
                public class LiftDoubleReturn { public LiftDoubleReturn() { } public double? N() { int x = 5; return x; } }
            """,
            Body: """
                return new LiftDoubleReturn().N() == null ? -1 : 1;
            """),
        new(
            "lift-nullable-int-to-nullable-long",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                int? n = 5; long? l = n; return l ?? -1;
            """),
        new(
            "lift-nullable-int-null-to-nullable-long",
            Issue: null,
            Roslyn: "value:Int64:0",
            Vm: "value:Int64:0",
            Types: "",
            Body: """
                int? n = null; long? l = n; return l.HasValue ? 1 : 0;
            """),
        new(
            "lift-nullable-int-to-double",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                double? d = 5; return (int)(d ?? -1);
            """),
        new(
            "lift-int-to-double-nullable-member",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: "",
            Body: """
                var h = new Host(); h.DN = 5; return (int)(h.DN ?? -1);
            """),
        new(
            "1224-property-pg-string",
            Issue: null,
            Roslyn: "value:Int64:-1",
            Vm: "value:Int64:-1",
            Types: """
                public class Pg<T> { public Pg() { } public T P => default; }
            """,
            Body: """
                var p = new Pg<string>(); return p.P == null ? -1 : 1;
            """),
        new(
            "1224-property-pg-intnullable",
            Issue: null,
            Roslyn: "value:Int64:0",
            Vm: "value:Int64:0",
            Types: """
                public class Pg<T> { public Pg() { } public T P => default; }
            """,
            Body: """
                var p = new Pg<int?>(); return p.P.HasValue ? 1 : 0;
            """),
        new(
            "1224-property-string-default",
            Issue: null,
            Roslyn: "value:Int64:-1",
            Vm: "value:Int64:-1",
            Types: """
                public class DefProps { public DefProps() { } public string S => default; public int I => default; }
            """,
            Body: """
                return new DefProps().S == null ? -1 : 1;
            """),
        new(
            "1224-property-int-default",
            Issue: null,
            Roslyn: "value:Int64:0",
            Vm: "value:Int64:0",
            Types: """
                public class DefProps { public DefProps() { } public string S => default; public int I => default; }
            """,
            Body: """
                return new DefProps().I;
            """),
        new(
            "1224-generic-list-default",
            Issue: null,
            Roslyn: "value:Int64:-1",
            Vm: "value:Int64:-1",
            Types: """
                public class Lr<T> { public Lr() { } public System.Collections.Generic.List<T> L() { return default; } }
            """,
            Body: """
                var l = new Lr<int>().L(); return l == null ? -1 : 1;
            """),
        new(
            "1224-generic-array-default",
            Issue: null,
            Roslyn: "value:Int64:-1",
            Vm: "value:Int64:-1",
            Types: """
                public class Ar<T> { public Ar() { } public T[] A() { return default; } }
            """,
            Body: """
                var a = new Ar<int>().A(); return a == null ? -1 : 1;
            """),
        new(
            "1224-unconstrained-nullable-default",
            Issue: null,
            Roslyn: "value:Int64:3",
            Vm: "value:Int64:3",
            Types: """
                public class Lr<T> { public Lr() { } public T? N() { return default; } }
            """,
            Body: """
                return (long)new Lr<int>().N() + 3;
            """),
        new(
            "1224-generic-def-string",
            Issue: null,
            Roslyn: "value:Int64:-1",
            Vm: "value:Int64:-1",
            Types: """
                public class Bx<T> { public Bx() { } public T Def() { return default; } }
            """,
            Body: """
                return new Bx<string>().Def() == null ? -1 : 1;
            """),
        new(
            "1224-generic-def-intnullable",
            Issue: null,
            Roslyn: "value:Int64:0",
            Vm: "value:Int64:0",
            Types: """
                public class Bx<T> { public Bx() { } public T Def() { return default; } }
            """,
            Body: """
                return new Bx<int?>().Def().HasValue ? 1 : 0;
            """),
        new(
            "1224-object-from-generic",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class ObjHost<T> { public ObjHost() { } public object Obj(T v) { return v; } }
            """,
            Body: """
                var o = new ObjHost<int>().Obj(5); return o == null ? -1 : (int)o;
            """),
        new(
            "1224-async-task-int-default",
            Issue: null,
            Roslyn: "value:Int64:0",
            Vm: "value:Int64:0",
            Types: """
                public class AsyncDefaultHost { public AsyncDefaultHost() { } public async System.Threading.Tasks.Task<int> AI() { await System.Threading.Tasks.Task.CompletedTask; return default; } }
            """,
            Body: """
                return (long)new AsyncDefaultHost().AI().Result;
            """),
        new(
            "1224-async-task-string-default",
            Issue: null,
            Roslyn: "value:Int64:-1",
            Vm: "value:Int64:-1",
            Types: """
                public class AsyncDefaultHost { public AsyncDefaultHost() { } public async System.Threading.Tasks.Task<string> AS() { await System.Threading.Tasks.Task.CompletedTask; return default; } }
            """,
            Body: """
                return new AsyncDefaultHost().AS().Result == null ? -1 : 1;
            """),
        new(
            "1224-async-generic-task-default",
            Issue: null,
            Roslyn: "value:Int64:0",
            Vm: "value:Int64:0",
            Types: """
                public class AsyncGenericHost<T> { public AsyncGenericHost() { } public async System.Threading.Tasks.Task<T> AD() { await System.Threading.Tasks.Task.CompletedTask; return default; } }
            """,
            Body: """
                return (long)new AsyncGenericHost<int>().AD().Result;
            """),
        new(
            "1224-yield-default-int",
            Issue: null,
            Roslyn: "value:Int64:0",
            Vm: "value:Int64:0",
            Types: """
                public class YieldHost { public YieldHost() { } public System.Collections.Generic.IEnumerable<int> Ints() { yield return default; } }
            """,
            Body: """
                foreach (int x in new YieldHost().Ints()) { return x; } return -1;
            """),
        new(
            "1224-yield-default-string",
            Issue: null,
            Roslyn: "value:Int64:-1",
            Vm: "value:Int64:-1",
            Types: """
                public class YieldHost { public YieldHost() { } public System.Collections.Generic.IEnumerable<string> Strs() { yield return default; } }
            """,
            Body: """
                foreach (string s in new YieldHost().Strs()) { return s == null ? -1 : 1; } return 2;
            """),
        new(
            "1224-default-bool-if",
            Issue: null,
            Roslyn: "value:Int64:0",
            Vm: "value:Int64:0",
            Types: "",
            Body: """
                if (default) { return 1; } return 0;
            """),
        new(
            "1224-default-bool-while",
            Issue: null,
            Roslyn: "value:Int64:0",
            Vm: "value:Int64:0",
            Types: "",
            Body: """
                while (default) { return 1; } return 0;
            """),
        new(
            "1224-default-bool-do-while",
            Issue: null,
            Roslyn: "value:Int64:1",
            Vm: "value:Int64:1",
            Types: "",
            Body: """
                int n = 0; do { n = n + 1; } while (default); return n;
            """),
        new(
            "1224-default-bool-conditional",
            Issue: null,
            Roslyn: "value:Int64:2",
            Vm: "value:Int64:2",
            Types: "",
            Body: """
                return default ? 1 : 2;
            """),
        new(
            "1224-keyvaluepair-default",
            Issue: null,
            Roslyn: "value:Int64:1",
            Vm: "value:Int64:1",
            Types: """
                public class Kv<T> { public Kv() { } public System.Collections.Generic.KeyValuePair<T, int> K() => default; }
            """,
            Body: """
                var k = new Kv<string>().K(); return k.Key == null && k.Value == 0 ? 1 : 0;
            """),
        new(
            "1224-default-method-argument",
            Issue: null,
            Roslyn: "value:Int64:0",
            Vm: "value:Int64:0",
            Types: """
                public class MHost { public MHost() { } public int M(int x) => x; }
            """,
            Body: """
                return new MHost().M(default);
            """),
        new(
            "1224-default-array-index",
            Issue: null,
            Roslyn: "value:Int64:7",
            Vm: "value:Int64:7",
            Types: "",
            Body: """
                var a = new int[2]; a[0] = 7; return a[default];
            """),
        new(
            "1224-default-lambda-return",
            Issue: null,
            Roslyn: "value:Int64:0",
            Vm: "value:Int64:0",
            Types: "",
            Body: """
                System.Func<int> f = () => { return default; }; return f();
            """),
        new(
            "lambda-stored-nested-parameterless",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class Ln { public Ln() { } public int M() { System.Func<int> f = () => { System.Func<int> g = () => 4; return g() + 1; }; return f(); } }
            """,
            Body: """
                return new Ln().M();
            """),
        new(
            "1224-default-int-local",
            Issue: null,
            Roslyn: "value:Int64:0",
            Vm: "value:Int64:0",
            Types: "",
            Body: """
                int x = default; return x;
            """),
        new(
            "1224-default-intnullable-local",
            Issue: null,
            Roslyn: "value:Int64:-1",
            Vm: "value:Int64:-1",
            Types: "",
            Body: """
                int? q = default; return q ?? -1;
            """),
        new(
            "1224-default-double-parameter",
            Issue: null,
            Roslyn: "value:Int64:-9",
            Vm: "value:Int64:-9",
            Types: """
                public class DefaultParamHost { public DefaultParamHost() { } public int TakeNullable(int? x) { return x.HasValue ? 1 : -9; } }
            """,
            Body: """
                var h = new DefaultParamHost(); return h.TakeNullable(default);
            """),
        new(
            "1224-default-decimal-local",
            Issue: null,
            Roslyn: "value:Int64:1",
            Vm: "value:Int64:1",
            Types: "",
            Body: """
                decimal d = default; return (int)(d + 1m);
            """),
        new(
            "1224-default-double-nullable-hasvalue",
            Issue: null,
            Roslyn: "value:Int64:0",
            Vm: "value:Int64:0",
            Types: "",
            Body: """
                double? q = default; return q.HasValue ? 1 : 0;
            """),
        new(
            "1224-default-with-expression",
            Issue: null,
            Roslyn: "value:Int64:0",
            Vm: "value:Int64:0",
            Types: """
                public record Rw { public int X { get; set; } public Rw() { } }
            """,
            Body: """
                var r = new Rw(); r = r with { X = default }; return r.X;
            """),
        new(
            "1224-default-conditional-return",
            Issue: null,
            Roslyn: "value:Int64:5",
            Vm: "value:Int64:5",
            Types: """
                public class DefaultCondHost { public DefaultCondHost() { } public int? N(bool b) => b ? 5 : default; }
            """,
            Body: """
                return new DefaultCondHost().N(true) ?? -1;
            """),
    ];
}
