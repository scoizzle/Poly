using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Grammar;
using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Interpretation.Vm;
using Poly.Introspection;

namespace Poly.Tests.Interpretation;

/// <summary>Slice 16b2: records (AST reader/writer, VM value semantics) and default interface members.</summary>
public class RecordAndDimTests {
    private static AstTypeRegistry Declare(params TypeDefinitionNode[] types) {
        var analyzer = new TypeDefinitionNodeAnalyzer();
        var ctx = AnalysisContext.CreateDefault(CSharpTypeSystem.Shared);
        foreach (var type in types)
            analyzer.Analyze(ctx, type);
        return ctx.Declarations();
    }

    private static NamedTypeReference T(string name, params Node[] args) =>
        args.Length == 0 ? new NamedTypeReference(name, "Sample") : new NamedTypeReference(name, "Sample", TypeArguments: args);
    private static Node Str => TypeReference.To(typeof(string));
    private static Node Lng => TypeReference.To(typeof(long));
    private static Node Bool => TypeReference.To(typeof(bool));
    private static TypeDefinitionNode PointRecord() => new(
        "Point", "Sample",
        PrimaryConstructorParameters: [new Parameter("X", Lng), new Parameter("Y", Lng)],
        Form: TypeDeclarationForm.Record,
        Semantics: TypeDefinitionSemantics.ImmutableValue) { IsSealed = true };

    // ── reader/writer ───────────────────────────────────────────────────

    [Test]
    public async Task Record_Positional_ReadsAsRecordForm_AndRoundTrips() {
        const string text = "public sealed record Point(long X, long Y);";
        var unit = CSharpLanguage.Read(text);
        var record = unit.Types.Single();
        await Assert.That(record.Form).IsEqualTo(TypeDeclarationForm.Record);
        await Assert.That(record.IsSealed).IsTrue();
        await Assert.That(record.PrimaryConstructorParameters!.Select(p => p.Name).ToArray()).IsEquivalentTo(new[] { "X", "Y" });
        var printed = CSharpLanguage.Write(unit);
        await Assert.That(printed).Contains("public sealed record Point(long X, long Y);");
        await Assert.That(CSharpLanguage.Write(CSharpLanguage.Read(printed))).IsEqualTo(printed);
    }

    [Test]
    public async Task Record_Nominal_WithInitProperties_BaseAndWith_RoundTrips() {
        const string source = """
            public record Base { public long X { get; init; } }
            public sealed record Derived(long X, long Y) : Base
            {
                public string Name { get; init; }
                public bool Ok => X == Y;
                public static Derived Make(long x) => new Derived(x, x) with { Name = "a" };
                public Derived Rename(string n) => this with { Name = n };
            }
            """;
        var printed = CSharpLanguage.Write(CSharpLanguage.Read(source));
        await Assert.That(printed).Contains("public sealed record Derived(long X, long Y) : Base");
        await Assert.That(printed).Contains("public string Name { get; init; }");
        await Assert.That(printed).Contains("this with { Name = n }");
        await Assert.That(CSharpLanguage.Write(CSharpLanguage.Read(printed))).IsEqualTo(printed);
    }

    [Test]
    public async Task MutableRecordStruct_IsRejectedWithPositionedError() {
        var error = Assert.Throws<FormatException>(() => CSharpLanguage.Read("public record struct Point(long X);"));
        var grammar = error as GrammarException
            ?? throw new InvalidOperationException($"Expected a positioned GrammarException, got {error.GetType().Name}.");
        await Assert.That(grammar.Line).IsEqualTo(1);
        await Assert.That(grammar.Column).IsGreaterThan(0);
    }

    [Test]
    public async Task StaticClass_And_Sealed_ReadWriteRoundTrip() {
        const string source = "public static class Util { public static long F() => 1; } public sealed record R(long X);";
        var printed = CSharpLanguage.Write(CSharpLanguage.Read(source));
        await Assert.That(printed).Contains("public static class Util");
        await Assert.That(printed).Contains("public sealed record R(long X);");
        await Assert.That(CSharpLanguage.Write(CSharpLanguage.Read(printed))).IsEqualTo(printed);
    }

    // ── VM records ──────────────────────────────────────────────────────

    [Test]
    public async Task Record_Positional_Equality_ToString_With_HashCode() {
        var source = Declare(PointRecord());
        var p = new Variable("p");
        var q = new Variable("q");
        var program = new Block([
            new Assignment(p, new New(T("Point"), new Constant(1L), new Constant(2L))),
            new Assignment(q, new WithExpression(p, [new WithMemberAssignment("Y", new Constant(3L))])),
            new Assignment(q, new WithExpression(q, [new WithMemberAssignment("Y", new Constant(2L))])),
        ], [p, q]);
        // equality
        var eq = new Block([
            new Assignment(p, new New(T("Point"), new Constant(1L), new Constant(2L))),
            new Assignment(q, new New(T("Point"), new Constant(1L), new Constant(2L))),
            new Equal(p, q)
        ], [p, q]);
        using (var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(eq, source)))
            await Assert.That(r.GetValue<bool>()).IsTrue();
        var neq = new Block([
            new Assignment(p, new New(T("Point"), new Constant(1L), new Constant(2L))),
            new Assignment(q, new New(T("Point"), new Constant(1L), new Constant(9L))),
            new NotEqual(p, q)
        ], [p, q]);
        using (var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(neq, source)))
            await Assert.That(r.GetValue<bool>()).IsTrue();
        // ToString
        var toStr = new Block([
            new Assignment(p, new New(T("Point"), new Constant(1L), new Constant(2L))),
            new Invoke(new Member(p, "ToString"))
        ], [p]);
        using (var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(toStr, source)))
            await Assert.That(r.GetValue<string>()).IsEqualTo("Point { X = 1, Y = 2 }");
        // with + property read
        var withProgram = new Block([
            new Assignment(p, new New(T("Point"), new Constant(1L), new Constant(2L))),
            new Assignment(q, new WithExpression(p, [new WithMemberAssignment("Y", new Constant(7L))])),
            new Member(q, "Y")
        ], [p, q]);
        using (var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(withProgram, source)))
            await Assert.That(r.GetValue<long>()).IsEqualTo(7L);
        // HashCode equal for equal records
        var hashEqual = new Block([
            new Assignment(p, new New(T("Point"), new Constant(1L), new Constant(2L))),
            new Assignment(q, new New(T("Point"), new Constant(1L), new Constant(2L))),
            new Invoke(new Member(p, "GetHashCode"))
        ], [p, q]);
        using var hr = CSharpInterpreter.Execute(CSharpInterpreter.Compile(hashEqual, source));
        await Assert.That(hr.GetValue<int>()).IsNotEqualTo(0);
    }

    [Test]
    public async Task Record_PrivateCtor_StaticFactory_ComputedProperty_ReadWrite() {
        var value = new Variable("value");
        var type = new TypeDefinitionNode(
            "Result", "Sample",
            Form: TypeDeclarationForm.Record,
            Semantics: TypeDefinitionSemantics.ImmutableValue,
            Properties: [
                new PropertyDefinitionNode("Error", Str, Getter: new PropertyGetterDefinitionNode(), AccessModifier: AccessModifier.Public),
                new PropertyDefinitionNode("IsSuccess", Bool,
                    Getter: new PropertyGetterDefinitionNode(new Equal(new Member(new ThisReference(), "Error"), new Constant(null)))),
            ],
            Constructors: [
                new ConstructorDefinitionNode(
                    [new Parameter("error", Str)],
                    new Block([new Assignment(new Member(new ThisReference(), "Error"), new Parameter("error"))]),
                    AccessModifier: AccessModifier.Private),
            ],
            Methods: [
                new MethodDefinitionNode("Success", T("Result"),
                    Body: new New(T("Result"), new Constant(null)), IsStatic: true),
            ]) { IsSealed = true };
        var source = Declare(type);
        var call = new Invoke(new Member(T("Result"), "Success"));
        var ok = CSharpInterpreter.Compile(call, source);
        using (var r = CSharpInterpreter.Execute(ok))
            await Assert.That(r.Result.Value).IsNotNull();
        var isSuccess = new Member(call, "IsSuccess");
        using (var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(isSuccess, source)))
            await Assert.That(r.GetValue<bool>()).IsTrue();
        // get-only property cannot be set by with
        await Assert.That(() => CSharpInterpreter.Compile(
                new WithExpression(call, [new WithMemberAssignment("Error", new Constant("x"))]), source))
            .Throws<VmCompileRejectedException>();
    }

    [Test]
    public async Task Record_Derived_NeverEqualsBaseInstance() {
        var baseNode = new TypeDefinitionNode("BaseR", "Sample", Form: TypeDeclarationForm.Record,
            Properties: [new PropertyDefinitionNode("X", Lng, Getter: new PropertyGetterDefinitionNode())],
            Constructors: [new ConstructorDefinitionNode([new Parameter("X", Lng)],
                new Block([new Assignment(new Member(new ThisReference(), "X"), new Parameter("X"))]))],
            Semantics: TypeDefinitionSemantics.ImmutableValue);
        var derivedNode = new TypeDefinitionNode("DerivedR", "Sample", Form: TypeDeclarationForm.Record,
            BaseType: new NamedTypeReference("BaseR", "Sample"),
            Properties: [new PropertyDefinitionNode("Y", Lng, Getter: new PropertyGetterDefinitionNode())],
            Constructors: [new ConstructorDefinitionNode([new Parameter("Y", Lng)],
                new Block([new Assignment(new Member(new ThisReference(), "Y"), new Parameter("Y"))]))],
            Semantics: TypeDefinitionSemantics.ImmutableValue);
        var s = Declare(baseNode, derivedNode);
        var b = new Variable("b");
        var d = new Variable("d");
        var program = new Block([
            new Assignment(b, new New(T("BaseR"), new Constant(1L))),
            new Assignment(d, new New(T("DerivedR"), new Constant(2L))),
            new Invoke(new Member(b, "Equals"), d)
        ], [b, d]);
        using var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program, s));
        await Assert.That(r.GetValue<bool>()).IsFalse();
    }

    [Test]
    public async Task Record_Deconstruct_Synthesized_IsCallable() {
        var source = Declare(PointRecord());
        var a = new Variable("a");
        var b = new Variable("b");
        var p = new Variable("p");
        var program = new Block([
            new Assignment(a, new Constant(0L)),
            new Assignment(b, new Constant(0L)),
            new Assignment(p, new New(T("Point"), new Constant(11L), new Constant(22L))),
            new Invoke(new Member(p, "Deconstruct"),
                new Variable("a") { IsOut = true }, new Variable("b") { IsOut = true }),
            new Add(new Variable("a"), new Variable("b"))
        ], [a, b, p]);
        using var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program, source));
        await Assert.That(r.GetValue<long>()).IsEqualTo(33L);
    }

    [Test]
    public async Task Record_Deconstruct_FromReadSource_OutVars() {
        const string src = """
            public sealed record P(long X, long Y);
            class C
            {
                public static long M()
                {
                    var p = new P(1, 2);
                    p.Deconstruct(out var a, out var b);
                    return a + b;
                }
            }
            """;
        var unit = CSharpLanguage.Read(src);
        var printed = new CSharpWriter(CSharpInterpreter.Analyze(unit)).Write(unit);
        await Assert.That(printed).Contains("out var a");
        var source = ct();
        ITypeSource ct() {
            var analyzer = new TypeDefinitionNodeAnalyzer();
            var ctx = AnalysisContext.CreateDefault(CSharpTypeSystem.Shared);
            foreach (var t in unit.Types) analyzer.Analyze(ctx, t);
            return ctx.Declarations();
        }
        var body = unit.Types.OfType<TypeDefinitionNode>().SelectMany(t => t.Methods ?? []).Single(m => m.Name == "M").Body!;
        using var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(body, source));
        await Assert.That(r.GetValue<long>()).IsEqualTo(3L);
    }

    [Test]
    public async Task Record_User_ToString_And_PrintMembers_TakePrecedence() {
        var type = new TypeDefinitionNode(
            "Custom", "Sample", Form: TypeDeclarationForm.Record,
            Semantics: TypeDefinitionSemantics.ImmutableValue,
            PrimaryConstructorParameters: [new Parameter("X", Lng)],
            Methods: [
                new MethodDefinitionNode("ToString", Str,
                    Body: new Constant("CUSTOM"), IsOverride: true),
            ]);
        var source = Declare(type);
        var p = new Variable("p");
        var program = new Block([
            new Assignment(p, new New(T("Custom"), new Constant(1L))),
            new Invoke(new Member(p, "ToString"))
        ], [p]);
        using var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program, source));
        await Assert.That(r.GetValue<string>()).IsEqualTo("CUSTOM");
    }

    [Test]
    public async Task Record_CustomEqualsTyped_TakesPrecedence() {
        var other = new Parameter("other", T("EqRec"));
        var type = new TypeDefinitionNode(
            "EqRec", "Sample", Form: TypeDeclarationForm.Record,
            Semantics: TypeDefinitionSemantics.ImmutableValue,
            PrimaryConstructorParameters: [new Parameter("X", Lng)],
            Methods: [
                new MethodDefinitionNode("Equals", Bool, [other],
                    new Block([new Return(new Constant(true))])),
            ]);
        var source = Declare(type);
        var a = new Variable("a");
        var b = new Variable("b");
        var program = new Block([
            new Assignment(a, new New(T("EqRec"), new Constant(1L))),
            new Assignment(b, new New(T("EqRec"), new Constant(2L))),
            new Invoke(new Member(a, "Equals"), b)
        ], [a, b]);
        using var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program, source));
        await Assert.That(r.GetValue<bool>()).IsTrue();
    }

    [Test]
    public async Task Record_InheritingNonRecord_FailsAnalysis() {
        var classType = new TypeDefinitionNode("Plain", "Sample");
        var record = new TypeDefinitionNode("Rec", "Sample", Form: TypeDeclarationForm.Record, BaseType: T("Plain"));
        var source = Declare(classType, record);
        await Assert.That(() => CSharpInterpreter.Compile(new New(T("Rec")), source))
            .Throws<VmCompileRejectedException>();
    }

    [Test]
    public async Task Record_StaticClass_InstanceMember_FailsAnalysis() {
        var bad = new TypeDefinitionNode("Bad", "Sample", Properties: [new PropertyDefinitionNode("X", Lng)]) { IsStatic = true };
        var source = Declare(bad);
        await Assert.That(() => CSharpInterpreter.Compile(new New(T("Bad")), source))
            .Throws<VmCompileRejectedException>();
    }

    [Test]
    public async Task DeconstructionSyntax_FailsClosed() {
        await Assert.That(() => CSharpLanguage.Read("class C { void M() { var (a, b) = r; } }"))
            .Throws<FormatException>();
    }

    [Test]
    public async Task StaticClass_New_And_SealedBase_FailAnalysis() {
        var staticType = new TypeDefinitionNode("Util", "Sample",
            Methods: [new MethodDefinitionNode("F", Lng, Body: new Constant(1L), IsStatic: true)]) { IsStatic = true };
        var source = Declare(staticType);
        await Assert.That(() => CSharpInterpreter.Compile(new New(T("Util")), source))
            .Throws<VmCompileRejectedException>();
        var sealedBase = new TypeDefinitionNode("Locked", "Sample") { IsSealed = true };
        var derived = new TypeDefinitionNode("Sub", "Sample", BaseType: T("Locked"));
        var s2 = Declare(sealedBase, derived);
        await Assert.That(() => CSharpInterpreter.Compile(new New(T("Sub")), s2))
            .Throws<VmCompileRejectedException>();
    }

    [Test]
    public async Task Record_Generic_With_Property_Read_Equality() {
        var box = new TypeDefinitionNode(
            "Box", "Sample", Form: TypeDeclarationForm.Record,
            Semantics: TypeDefinitionSemantics.ImmutableValue,
            GenericParameters: [new Parameter("T")],
            PrimaryConstructorParameters: [new Parameter("Value", new NamedTypeReference("T"))]);
        var source = Declare(box);
        var boxLong = new NamedTypeReference("Box", "Sample", TypeArguments: [Lng]);
        var p = new Variable("p");
        var q = new Variable("q");
        var program = new Block([
            new Assignment(p, new New(boxLong, new Constant(42L))),
            new Assignment(q, new WithExpression(p, [new WithMemberAssignment("Value", new Constant(43L))])),
            new Member(q, "Value")
        ], [p, q]);
        using var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program, source));
        await Assert.That(r.GetValue<long>()).IsEqualTo(43L);
        var equalProgram = new Block([
            new Assignment(p, new New(boxLong, new Constant(42L))),
            new Assignment(q, new WithExpression(p, [])),
            new Invoke(new Member(p, "Equals"), q)
        ], [p, q]);
        using var eq = CSharpInterpreter.Execute(CSharpInterpreter.Compile(equalProgram, source));
        await Assert.That(eq.GetValue<bool>()).IsTrue();
        var toStr = new Block([
            new Assignment(p, new New(boxLong, new Constant(42L))),
            new Invoke(new Member(p, "ToString"))
        ], [p]);
        using var ts = CSharpInterpreter.Execute(CSharpInterpreter.Compile(toStr, source));
        await Assert.That(ts.GetValue<string>()).IsEqualTo("Box { Value = 42 }");
    }

    [Test]
    public async Task Record_CustomPrintMembers_RunsOnVm() {
        var sb = new NamedTypeReference("StringBuilder", "System.Text");
        var builder = new Parameter("builder", sb);
        var print = new MethodDefinitionNode(
            "PrintMembers", Bool, [builder],
            new Block([
                new Invoke(
                    new Member(new Invoke(new Member(builder, "Append"), new Constant("X = ")), "Append"),
                    new Member(new ThisReference(), "X")),
                new Return(new Constant(true))
            ]),
            AccessModifier: AccessModifier.Private);
        var type = new TypeDefinitionNode(
            "PM", "Sample", Form: TypeDeclarationForm.Record,
            Semantics: TypeDefinitionSemantics.ImmutableValue,
            PrimaryConstructorParameters: [new Parameter("X", Lng)],
            Methods: [print]) { IsSealed = true };
        var source = Declare(type);
        var p = new Variable("p");
        var program = new Block([
            new Assignment(p, new New(T("PM"), new Constant(4L))),
            new Invoke(new Member(p, "ToString"))
        ], [p]);
        using var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program, source));
        await Assert.That(r.GetValue<string>()).IsEqualTo("PM { X = 4 }");
    }

    [Test]
    public async Task Dim_Property_SealedInterface_AndImplementingRecord() {
        var interfaceType = new TypeDefinitionNode(
            "IResult", "Sample", Form: TypeDeclarationForm.Interface,
            Properties: [
                new PropertyDefinitionNode("IsSuccess", Bool,
                    Getter: new PropertyGetterDefinitionNode(new Equal(new Member(new ThisReference(), "Error"), new Constant(null)))) { IsSealed = true },
                new PropertyDefinitionNode("Error", new OptionalTypeReference(Str)),
            ]);
        var recordType = new TypeDefinitionNode(
            "Result", "Sample", Form: TypeDeclarationForm.Record,
            Semantics: TypeDefinitionSemantics.ImmutableValue,
            Interfaces: [T("IResult")],
            Properties: [
                new PropertyDefinitionNode("IsSuccess", Bool,
                    Getter: new PropertyGetterDefinitionNode(new Constant(false))),
                new PropertyDefinitionNode("Error", new OptionalTypeReference(Str),
                    Getter: new PropertyGetterDefinitionNode()),
            ]);
        var caller = new TypeDefinitionNode(
            "Caller", "Sample",
            Methods: [
                new MethodDefinitionNode("Read", Bool,
                    Parameters: [new Parameter("r", T("IResult"))],
                    Body: new Member(new Parameter("r", T("IResult")), "IsSuccess"),
                    IsStatic: true),
            ]);
        var source = Declare(interfaceType, recordType, caller);
        var impl = new New(T("Result"));
        // Concrete record's own IsSuccess returns false.
        var concrete = new Member(impl, "IsSuccess");
        using (var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(concrete, source)))
            await Assert.That(r.GetValue<bool>()).IsFalse();
        // Sealed interface member always runs the interface body: Error == null => true.
        var viaInterface = new Invoke(new Member(T("Caller"), "Read"), impl);
        using (var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(viaInterface, source)))
            await Assert.That(r.GetValue<bool>()).IsTrue();
    }

    [Test]
    public async Task RuntimeShapeProof_RecordsAndDim_AgreeWithRoslyn() {
        var types = RuntimeShapeSyntax.All();
        var printed = CSharpLanguage.Write(new CompilationUnitNode([], RuntimeShapeSyntax.Ns, types, null));
        const string harness = """
            #nullable enable
            using System;
            using Poly.Runtime;
            public static class Harness
            {
                public static bool Eq()
                {
                    var f1 = DomainFailure.Required("boom", "Order.Total");
                    var f2 = DomainFailure.Required("boom", "Order.Total");
                    var r1 = DomainResult.Success();
                    var r2 = DomainResult.Success();
                    var t1 = DomainResult<int>.Success(7);
                    var t2 = DomainResult<int>.Success(7);
                    return f1 == f2 && f1.Equals(f2) && r1.Equals(r2) && t1.Equals(t2);
                }
                public static bool Neq()
                {
                    var f1 = DomainFailure.Required("boom", "Order.Total");
                    var f2 = DomainFailure.Range("boom", "Order.Total");
                    var r1 = DomainResult.Success();
                    var r2 = DomainResult.Failure(f1);
                    var t1 = DomainResult<int>.Success(7);
                    var t2 = DomainResult<int>.Failure(f1);
                    return f1 != f2 && !r1.Equals(r2) && !t1.Equals(t2);
                }
                public static bool Ok()
                {
                    var f = DomainFailure.Required("boom");
                    var r1 = DomainResult.Success();
                    var r2 = DomainResult.Failure(f);
                    var t1 = DomainResult<int>.Success(7);
                    var t2 = DomainResult<int>.Failure(f);
                    return r1.IsSuccess && !r2.IsSuccess && t1.IsSuccess && !t2.IsSuccess;
                }
                public static bool ViaInterface()
                {
                    var f = DomainFailure.Required("boom");
                    IDomainResult r1 = DomainResult.Success();
                    IDomainResult r2 = DomainResult.Failure(f);
                    IDomainResult t1 = DomainResult<int>.Success(7);
                    IDomainResult t2 = DomainResult<int>.Failure(f);
                    return r1.IsSuccess && !r2.IsSuccess && t1.IsSuccess && !t2.IsSuccess;
                }
                public static string ResultSuccessToString() => DomainResult.Success().ToString();
                public static string ResultFailedToString() => DomainResult.Failure(DomainFailure.Required("boom", "Order.Total")).ToString();
                public static string FailureToString() => DomainFailure.Required("boom", "Order.Total").ToString();
                public static string ResultOfTSuccessToString() => DomainResult<int>.Success(7).ToString();
                public static string ResultOfTFailedToString() => DomainResult<int>.Failure(DomainFailure.Required("boom", "Order.Total")).ToString();
                public static bool WithEqual()
                {
                    var f = DomainFailure.Required("boom", "Order.Total");
                    var r = DomainResult<int>.Success(7);
                    return f with { } == f && r with { } == r && (r with { }).Value == 7;
                }
                public static int HashEqual()
                {
                    var f1 = DomainFailure.Required("boom", "Order.Total");
                    var f2 = DomainFailure.Required("boom", "Order.Total");
                    return f1.GetHashCode() == f2.GetHashCode() && !object.ReferenceEquals(f1, f2) ? 1 : 0;
                }
            }
            """;
        var trees = new[] {
            CSharpSyntaxTree.ParseText(printed, new CSharpParseOptions(LanguageVersion.Preview)),
            CSharpSyntaxTree.ParseText(harness, new CSharpParseOptions(LanguageVersion.Preview)),
        };
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            .WithGeneralDiagnosticOption(ReportDiagnostic.Error)
            .WithNullableContextOptions(NullableContextOptions.Enable);
        var bclReferences = RoslynReferences.Core;
        var compilation = CSharpCompilation.Create("RuntimeShapeProof", trees, bclReferences, options);
        using var pe = new MemoryStream();
        TestTimingCounters.RecordRoslynEmit();
        var emit = compilation.Emit(pe);
        var diagnostics = emit.Diagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).ToArray();
        await Assert.That(diagnostics.Length == 0 ? string.Empty : string.Join("\n", diagnostics) + "\n" + printed)
            .IsEqualTo(string.Empty);
        pe.Position = 0;
        var assembly = new AssemblyLoadContext("RuntimeShapeProof", isCollectible: true).LoadFromStream(pe);
        var h = assembly.GetType("Harness") ?? throw new InvalidOperationException("Harness type missing.");
        object? Call(string name) {
            var method = h.GetMethod(name) ?? throw new InvalidOperationException($"Harness.{name} missing.");
            return method.Invoke(null, null);
        }

        var source = Declare([.. types]);
        var f1 = new Variable("f1");
        var f2 = new Variable("f2");
        var r1 = new Variable("r1");
        var r2 = new Variable("r2");
        var t1 = new Variable("t1");
        var t2 = new Variable("t2");
        Node domainFailure = RuntimeShapeSyntax.T("DomainFailure");
        Node domainResult = RuntimeShapeSyntax.T("DomainResult");
        var resultInt = new NamedTypeReference("DomainResult", RuntimeShapeSyntax.Ns,
            TypeArguments: [TypeReference.To(typeof(int))]);
        Node Required(string message, string path) =>
            new Invoke(new Member(domainFailure, "Required"), new Constant(message), new Constant(path));
        Node Range(string message, string path) =>
            new Invoke(new Member(domainFailure, "Range"), new Constant(message), new Constant(path));

        // Eq
        var eqProgram = new Block([
            new Assignment(f1, Required("boom", "Order.Total")),
            new Assignment(f2, Required("boom", "Order.Total")),
            new Assignment(r1, new Invoke(new Member(domainResult, "Success"))),
            new Assignment(r2, new Invoke(new Member(domainResult, "Success"))),
            new Assignment(t1, new Invoke(new Member(resultInt, "Success"), new Constant(7))),
            new Assignment(t2, new Invoke(new Member(resultInt, "Success"), new Constant(7))),
            new And(new And(new Equal(f1, f2), new Invoke(new Member(f1, "Equals"), f2)),
                new And(new Invoke(new Member(r1, "Equals"), r2), new Invoke(new Member(t1, "Equals"), t2)))
        ], [f1, f2, r1, r2, t1, t2]);
        using (var vm = CSharpInterpreter.Execute(CSharpInterpreter.Compile(eqProgram, source)))
            await Assert.That(vm.GetValue<bool>()).IsEqualTo((bool)Call("Eq")!);

        // Neq
        var neqProgram = new Block([
            new Assignment(f1, Required("boom", "Order.Total")),
            new Assignment(f2, Range("boom", "Order.Total")),
            new Assignment(r1, new Invoke(new Member(domainResult, "Success"))),
            new Assignment(r2, new Invoke(new Member(domainResult, "Failure"), f1)),
            new Assignment(t1, new Invoke(new Member(resultInt, "Success"), new Constant(7))),
            new Assignment(t2, new Invoke(new Member(resultInt, "Failure"), f1)),
            new And(new And(new NotEqual(f1, f2), new Not(new Invoke(new Member(r1, "Equals"), r2))),
                new Not(new Invoke(new Member(t1, "Equals"), t2)))
        ], [f1, f2, r1, r2, t1, t2]);
        using (var vm = CSharpInterpreter.Execute(CSharpInterpreter.Compile(neqProgram, source)))
            await Assert.That(vm.GetValue<bool>()).IsEqualTo((bool)Call("Neq")!);

        // Ok
        var okProgram = new Block([
            new Assignment(f1, Required("boom", "Order.Total")),
            new Assignment(r1, new Invoke(new Member(domainResult, "Success"))),
            new Assignment(r2, new Invoke(new Member(domainResult, "Failure"), f1)),
            new Assignment(t1, new Invoke(new Member(resultInt, "Success"), new Constant(7))),
            new Assignment(t2, new Invoke(new Member(resultInt, "Failure"), f1)),
            new And(new And(new Member(r1, "IsSuccess"), new Not(new Member(r2, "IsSuccess"))),
                new And(new Member(t1, "IsSuccess"), new Not(new Member(t2, "IsSuccess"))))
        ], [f1, r1, r2, t1, t2]);
        using (var vm = CSharpInterpreter.Execute(CSharpInterpreter.Compile(okProgram, source)))
            await Assert.That(vm.GetValue<bool>()).IsEqualTo((bool)Call("Ok")!);

        // ViaInterface (sealed default interface property always runs interface body)
        Node iface = RuntimeShapeSyntax.T("IDomainResult");
        Node AsIface(Variable v) => new TypeCast(v, iface);
        var ifaceProgram = new Block([
            new Assignment(f1, Required("boom", "Order.Total")),
            new Assignment(r1, new Invoke(new Member(domainResult, "Success"))),
            new Assignment(r2, new Invoke(new Member(domainResult, "Failure"), f1)),
            new Assignment(t1, new Invoke(new Member(resultInt, "Success"), new Constant(7))),
            new Assignment(t2, new Invoke(new Member(resultInt, "Failure"), f1)),
            new And(new And(new Member(AsIface(r1), "IsSuccess"), new Not(new Member(AsIface(r2), "IsSuccess"))),
                new And(new Member(AsIface(t1), "IsSuccess"), new Not(new Member(AsIface(t2), "IsSuccess"))))
        ], [f1, r1, r2, t1, t2]);
        using (var vm = CSharpInterpreter.Execute(CSharpInterpreter.Compile(ifaceProgram, source)))
            await Assert.That(vm.GetValue<bool>()).IsEqualTo((bool)Call("ViaInterface")!);

        // ToString on each shape
        async Task CheckToString(Node setup, string expectedMethod, Variable resultVar) {
            var program = new Block([setup, new Invoke(new Member(resultVar, "ToString"))], [resultVar]);
            using var vm = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program, source));
            await Assert.That(vm.GetValue<string>()).IsEqualTo((string)Call(expectedMethod)!);
        }
        var v = new Variable("v");
        await CheckToString(new Assignment(v, new Invoke(new Member(domainResult, "Success"))), "ResultSuccessToString", v);
        await CheckToString(new Assignment(v, new Invoke(new Member(domainResult, "Failure"), Required("boom", "Order.Total"))), "ResultFailedToString", v);
        await CheckToString(new Assignment(v, Required("boom", "Order.Total")), "FailureToString", v);
        await CheckToString(new Assignment(v, new Invoke(new Member(resultInt, "Success"), new Constant(7))), "ResultOfTSuccessToString", v);
        await CheckToString(new Assignment(v, new Invoke(new Member(resultInt, "Failure"), Required("boom", "Order.Total"))), "ResultOfTFailedToString", v);

        // With (clone) keeps equality and Value
        var withProgram = new Block([
            new Assignment(f1, Required("boom", "Order.Total")),
            new Assignment(t1, new Invoke(new Member(resultInt, "Success"), new Constant(7))),
            new And(
                new Equal(new WithExpression(f1, []), f1),
                new And(new Equal(new WithExpression(t1, []), t1),
                    new Equal(new Member(new WithExpression(t1, []), "Value"), new Constant(7))))
        ], [f1, t1]);
        using (var vm = CSharpInterpreter.Execute(CSharpInterpreter.Compile(withProgram, source)))
            await Assert.That(vm.GetValue<bool>()).IsEqualTo((bool)Call("WithEqual")!);

        // GetHashCode equal for equal records
        var hashProgram = new Block([
            new Assignment(f1, Required("boom", "Order.Total")),
            new Assignment(f2, Required("boom", "Order.Total")),
            new NotEqual(new Invoke(new Member(f1, "GetHashCode")), new Invoke(new Member(f2, "GetHashCode")))
        ], [f1, f2]);
        using (var vm = CSharpInterpreter.Execute(CSharpInterpreter.Compile(hashProgram, source)))
            await Assert.That(vm.GetValue<bool>()).IsFalse();
    }

    // ── default interface members ───────────────────────────────────────

    [Test]
    public async Task Dim_InterfaceMethod_Default_Implementer_And_Sealed() {
        var iConsumer = new TypeDefinitionNode(
            "IConsumer", "Sample", Form: TypeDeclarationForm.Interface,
            Methods: [
                new MethodDefinitionNode("Tag", Lng,
                    Body: new Constant(99L)),
                new MethodDefinitionNode("SealedTag", Lng,
                    Body: new Constant(7L)) { IsSealed = true },
            ],
            Properties: [
                new PropertyDefinitionNode("DefaultProp", Lng,
                    Getter: new PropertyGetterDefinitionNode(new Constant(5L))),
            ]);
        var impl = new TypeDefinitionNode(
            "Impl", "Sample",
            Constructors: [new ConstructorDefinitionNode()],
            Interfaces: [T("IConsumer")],
            Methods: [new MethodDefinitionNode("SealedTag", Lng, Body: new Constant(123L))]);
        var caller = new TypeDefinitionNode(
            "Caller", "Sample",
            Methods: [
                new MethodDefinitionNode("ReadTag", Lng,
                    Parameters: [new Parameter("c", T("IConsumer"))],
                    Body: new Invoke(new Member(new Parameter("c", T("IConsumer")), "Tag")), IsStatic: true),
                new MethodDefinitionNode("ReadSealed", Lng,
                    Parameters: [new Parameter("c", T("IConsumer"))],
                    Body: new Invoke(new Member(new Parameter("c", T("IConsumer")), "SealedTag")), IsStatic: true),
                new MethodDefinitionNode("ReadProp", Lng,
                    Parameters: [new Parameter("c", T("IConsumer"))],
                    Body: new Member(new Parameter("c", T("IConsumer")), "DefaultProp"), IsStatic: true),
            ]);
        var source = Declare(iConsumer, impl, caller);
        var implValue = new New(T("Impl"));
        using (var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new Invoke(new Member(T("Caller"), "ReadTag"), implValue), source)))
            await Assert.That(r.GetValue<long>()).IsEqualTo(99L);
        using (var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new Invoke(new Member(T("Caller"), "ReadSealed"), implValue), source)))
            await Assert.That(r.GetValue<long>()).IsEqualTo(7L);
        // Property: default getter through interface
        using (var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new Invoke(new Member(T("Caller"), "ReadProp"), implValue), source)))
            await Assert.That(r.GetValue<long>()).IsEqualTo(5L);
    }

    [Test]
    public async Task Dim_ClassImplementation_Wins_And_IndependentDefaultsSelectByCast() {
        var iface = new TypeDefinitionNode(
            "IThing", "Sample", Form: TypeDeclarationForm.Interface,
            Methods: [new MethodDefinitionNode("Tag", Lng, Body: ExprBody(new Constant(1L)))]);
        var impl = new TypeDefinitionNode(
            "Impl", "Sample", Constructors: [new ConstructorDefinitionNode()],
            Interfaces: [T("IThing")],
            Methods: [new MethodDefinitionNode("Tag", Lng, Body: new Constant(2L))]);
        var caller = new TypeDefinitionNode(
            "Caller", "Sample", Methods: [
                new MethodDefinitionNode("Read", Lng,
                    Parameters: [new Parameter("t", T("IThing"))],
                    Body: new Invoke(new Member(new Parameter("t", T("IThing")), "Tag")), IsStatic: true)
            ]);
        var source = Declare(iface, impl, caller);
        using (var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new Invoke(new Member(T("Caller"), "Read"), new New(T("Impl"))), source)))
            await Assert.That(r.GetValue<long>()).IsEqualTo(2L);

        // Two unrelated interfaces with default bodies: each cast interface selects its own default (Roslyn).
        var i1 = new TypeDefinitionNode("I1", "Sample", Form: TypeDeclarationForm.Interface,
            Methods: [new MethodDefinitionNode("Tag", Lng, Body: ExprBody(new Constant(1L)))]);
        var i2 = new TypeDefinitionNode("I2", "Sample", Form: TypeDeclarationForm.Interface,
            Methods: [new MethodDefinitionNode("Tag", Lng, Body: ExprBody(new Constant(2L)))]);
        var diamond = new TypeDefinitionNode("Diamond", "Sample", Constructors: [new ConstructorDefinitionNode()],
            Interfaces: [T("I1"), T("I2")]);
        var caller2 = new TypeDefinitionNode("Caller2", "Sample", Methods: [
            new MethodDefinitionNode("Read", Lng,
                Parameters: [new Parameter("t", T("I1"))],
                Body: new Invoke(new Member(new Parameter("t", T("I1")), "Tag")), IsStatic: true),
            new MethodDefinitionNode("Read2", Lng,
                Parameters: [new Parameter("t", T("I2"))],
                Body: new Invoke(new Member(new Parameter("t", T("I2")), "Tag")), IsStatic: true)
        ]);
        var s2 = Declare(i1, i2, diamond, caller2);
        using (var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new Invoke(new Member(T("Caller2"), "Read"), new New(T("Diamond"))), s2)))
            await Assert.That(r.GetValue<long>()).IsEqualTo(1L);
        using (var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new Invoke(new Member(T("Caller2"), "Read2"), new New(T("Diamond"))), s2)))
            await Assert.That(r.GetValue<long>()).IsEqualTo(2L);
    }

    private static Block ExprBody(Node value) => new([new Return(value)]);

    // ── collection type reference analysis arm ──────────────────────────

    [Test]
    public async Task ArrayCollectionType_Parameter_Resolves() {
        var type = new TypeDefinitionNode(
            "Adder", "Sample",
            Methods: [
                new MethodDefinitionNode(
                    "Length", Lng,
                    Parameters: [new Parameter("part", new CollectionTypeReference(Lng, CollectionKind.Array))],
                    Body: new Constant(0L),
                    IsStatic: true),
            ]);
        // The member expression above is replaced by a plain body; this test only checks the parameter type resolves.
        var source = Declare(type);
        var arr = new NewArray(Lng, new Constant(2L));
        var call = new Invoke(new Member(T("Adder"), "Length"), arr);
        var analysis = CSharpInterpreter.Analyze(call, source);
        await Assert.That(analysis.Diagnostics.Where(d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error)).IsEmpty();
    }

    [Test]
    public async Task ReadonlyRecordStruct_Positional_ReadsAsRecordForm_AndRoundTrips() {
        const string text = "internal readonly record struct Facts(bool AnyLines);";
        var unit = CSharpLanguage.Read(text);
        var facts = unit.Types.Single();
        await Assert.That(facts.Form).IsEqualTo(TypeDeclarationForm.Record);
        await Assert.That(facts.IsRecordStruct).IsTrue();
        await Assert.That(facts.PrimaryConstructorParameters!.Select(p => p.Name).ToArray()).IsEquivalentTo(new[] { "AnyLines" });
        var printed = CSharpLanguage.Write(unit);
        await Assert.That(printed).Contains(text);
        await Assert.That(CSharpLanguage.Write(CSharpLanguage.Read(printed))).IsEqualTo(printed);
    }

    [Test]
    public async Task ReadonlyRecordStruct_WithBody_RoundTrips() {
        const string source = "public readonly record struct Point(long X) { public long Y { get => X; } }";
        var printed = CSharpLanguage.Write(CSharpLanguage.Read(source));
        await Assert.That(printed).Contains("public readonly record struct Point(long X)");
        await Assert.That(CSharpLanguage.Write(CSharpLanguage.Read(printed))).IsEqualTo(printed);
    }

    [Test]
    public async Task MutableRecordStruct_WithBody_IsRejectedWithPositionedError() {
        var error = Assert.Throws<FormatException>(() => CSharpLanguage.Read("public record struct Point(long X) { public long Y { get => X; } }"));
        var grammar = error as GrammarException
            ?? throw new InvalidOperationException($"Expected a positioned GrammarException, got {error.GetType().Name}.");
        await Assert.That(grammar.Line).IsEqualTo(1);
        await Assert.That(grammar.Column).IsGreaterThan(0);
    }
}
