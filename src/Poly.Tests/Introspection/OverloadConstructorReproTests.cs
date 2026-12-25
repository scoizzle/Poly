using Poly.Extensions.CSharp;

namespace Poly.Tests.Introspection;

public class OverloadConstructorReproTests {
    private static async Task Runs(string source, string expected) {
        var run = CSharpScript.Run(source);
        await Assert.That(run.Success).IsTrue().Because(string.Join(" | ", run.Diagnostics));
        await Assert.That(run.Value).IsEqualTo(expected);
    }

    [Test]
    [Arguments("new C(null, 1, 2).V", "2")]
    [Arguments("new C(null).V", "0")]
    public async Task ParamsConstructor_NullLiteralArgument_BindsAndExpands(string expression, string expected) =>
        await Runs($$"""
            public class C {
                public int V;
                public C(string s, params int[] r) { this.V = r.Length; }
            }
            {{expression}};
            """, expected);

    [Test]
    public async Task ParamsConstructor_ObjectArray_NullLiteralFirst_BindsAndExpands() => await Runs("""
        public class C {
            public int V;
            public C(params object[] r) { this.V = r.Length; }
        }
        new C(null, 1).V;
        """, "2");

    [Test]
    public async Task ParamsConstructor_StringArray_NullLiteralTrailing_BindsAndExpands() => await Runs("""
        public class C {
            public int V;
            public C(params string[] r) { this.V = r.Length; }
        }
        new C("a", null).V;
        """, "2");

    [Test]
    public async Task ParamsConstructor_NullableDateAndStrings_BindsAndExpands() => await Runs("""
        public class C {
            public int V;
            public C(System.DateTime? d, params string[] r) { this.V = r.Length; }
        }
        new C(null, "a").V;
        """, "1");

    [Test]
    public async Task RecordPrimaryConstructor_WithParamsAndNullLiteral_Binds() => await Runs("""
        public record R(string S, params int[] N);
        new R(null, 1, 2).N.Length;
        """, "2");

    [Test]
    public async Task Constructor_NullFirstArgument_ObjectVersusLong_BindsLong_AsCSharp() => await Runs("""
        public class C {
            public int V;
            public C(string s, object o) { this.V = 1; }
            public C(string s, long l) { this.V = 2; }
        }
        new C(null, 5).V;
        """, "2");

    [Test]
    public async Task Constructor_NullArgument_ObjectVersusString_BindsString_AsCSharp() => await Runs("""
        public class C {
            public int V;
            public C(object o) { this.V = 1; }
            public C(string s) { this.V = 2; }
        }
        new C(null).V;
        """, "2");
}
