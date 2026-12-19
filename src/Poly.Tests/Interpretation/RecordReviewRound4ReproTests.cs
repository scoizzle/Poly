using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Round-4 review repros for slice 16b2. Owner ruling: a VM record crosses into CLR code only via
/// List&lt;T&gt; storage/iteration, arrays, ReferenceEquals and string conversions; with a record static type
/// anything else is a compile refusal, with an object or T static type a typed
/// <see cref="RecordClrBoundaryException"/>. Expected values are Roslyn's for the same C#.</summary>
public class RecordReviewRound4ReproTests {
    private const string A1 = "public record A(long X);";

    private static string Source(string types, string body) =>
        $"using System; using System.Text; using System.Collections.Generic; {types} public class H {{ public H() {{ }} {body} }} new H().M();";

    private static void Execute(string types, string body) {
        var unit = CSharpScript.ReadUnit(Source(types, body));
        var analysis = Interpreter.Analyze(unit, CSharpTypeSystem.Shared);
        var program = Interpreter.Compile(CSharpScript.ProgramBlock(unit), analysis, CompilationMode.Normal);
        using var exec = Interpreter.Execute(program, _ => { });
    }

    private static string Run(string types, string body) =>
        CSharpScript.Run(Source(types, body)) is { Success: true } r ? r.Value! : "FAILED";

    // Control: this route surfaces the guard's typed exception where the guard does fire today.
    [Test]
    public async Task Control_ObjectTyped_ConvertToString_ThrowsBoundary() =>
        await Assert.That(() => Execute(A1, "public string M() { object o = new A(1); return Convert.ToString(o); }"))
            .Throws<RecordClrBoundaryException>();

    // The runtime guard must throw, not hand the CLR a record-equality wrapper (RecordRuntime.RecordValueKey).

    [Test]
    public async Task Record_ObjectTyped_HashSetOfObjectAdd_ThrowsBoundary() =>
        await Assert.That(() => Execute(A1, "public long M() { object o = new A(1); var h = new HashSet<object>(); h.Add(o); return h.Count; }"))
            .Throws<RecordClrBoundaryException>();

    [Test]
    public async Task Record_ObjectTyped_StaticObjectEquals_ThrowsBoundary() =>
        await Assert.That(() => Execute(A1, "public bool M() { object o = new A(1); object p = new A(1); return object.Equals(o, p); }"))
            .Throws<RecordClrBoundaryException>();

    // What the wrapper does today: it escapes the set as a foreign CLR object.

    [Test]
    public async Task Record_ObjectTyped_HashSetEnumeration_DoesNotYieldWrapper() =>
        await Assert.That(Run(A1, "public string M() { object o = new A(1); var h = new HashSet<object>(); h.Add(o); var sb = new StringBuilder(); foreach (var x in h) sb.Append(x); return sb.ToString(); }"))
            .IsNotEqualTo("\"Poly.Interpretation.Vm.Abi.RecordRuntime+RecordValueKey\"");

    [Test]
    public async Task Record_ObjectTyped_HashSetEnumeration_KeepsIdentity() =>
        await Assert.That(Run(A1, "public bool M() { object o = new A(1); var h = new HashSet<object>(); h.Add(o); var r = false; foreach (var x in h) r = object.ReferenceEquals(x, o); return r; }"))
            .IsNotEqualTo("false");

    // Records nested inside a CLR collection cross without the guard and compare by reference.

    [Test]
    public async Task Record_InsideListOfObject_HashSetConstructor_ThrowsBoundary() =>
        await Assert.That(() => Execute(A1, "public long M() { var l = new List<object>(); l.Add(new A(1)); l.Add(new A(1)); return new HashSet<object>(l).Count; }"))
            .Throws<RecordClrBoundaryException>();

    [Test]
    public async Task Record_InsideListOfObject_UnionWith_ThrowsBoundary() =>
        await Assert.That(() => Execute(A1, "public long M() { var h = new HashSet<object>(); h.Add(1L); var l = new List<object>(); l.Add(new A(1)); l.Add(new A(1)); h.UnionWith(l); return h.Count; }"))
            .Throws<RecordClrBoundaryException>();

    // 16c support-code allow-list.

    [Test]
    public async Task List_OfRecord_ToArray_IsAllowed() =>
        await Assert.That(Run(A1, "public string M() { var l = new List<A>(); l.Add(new A(1)); var a = l.ToArray(); return a[0].ToString(); }"))
            .IsEqualTo("\"A { X = 1 }\"");

    [Test]
    public async Task List_OfClass_ToArray_IsAllowed() =>
        await Assert.That(Run("public class C { public C() { } public long V = 2; }", "public long M() { var l = new List<C>(); l.Add(new C()); var a = l.ToArray(); return a[0].V; }"))
            .IsEqualTo("2");

    [Test]
    public async Task List_OfRecord_CopyConstructorFromEnumerable_IsAllowed() =>
        await Assert.That(Run(A1, "public string M() { var l = new List<A>(); l.Add(new A(1)); IEnumerable<A> e = l; var c = new List<A>(e); return c.Count.ToString() + c[0].ToString(); }"))
            .IsEqualTo("\"1A { X = 1 }\"");

    [Test]
    public async Task List_OfRecordProperty_CopyConstructorAddForeach_IsAllowed() =>
        await Assert.That(Run("public record Item(long V); public record Frame { public List<Item> Created { get; init; } }",
            "public long M() { var f = new Frame() with { Created = new List<Item>() }; f.Created.Add(new Item(1)); var copy = new List<Item>(f.Created); copy.Add(new Item(2)); long s = 0; foreach (var i in copy) s = s + i.V; return s; }"))
            .IsEqualTo("3");

    [Test]
    public async Task Record_PrintMembers_StringBuilderAppendObject_IsAllowed() =>
        await Assert.That(Run("public sealed record A(long X) { private bool PrintMembers(StringBuilder builder) { object o = this.X; builder.Append(\"X=\"); builder.Append(o); return true; } }",
            "public string M() => new A(4).ToString();")).IsEqualTo("\"A { X=4 }\"");
}
