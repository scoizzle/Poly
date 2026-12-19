using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Extensions.CSharp;
using Poly.Interpretation.Vm;
using Poly.Introspection;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;

namespace Poly.Tests.Interpretation;

/// <summary>
/// Slice 16b: the VM capabilities the dissolved support scaffold needs — mutable
/// per-program static state, Syntax-type tests/casts on bags, interface dispatch,
/// Syntax generics erased over bags, CLR generics closed over Syntax types, and the
/// Monitor lock shape.
/// </summary>
public class VmSupportCapabilitiesTests {
    private static AstTypeRegistry Declare(params TypeDefinitionNode[] types) {
        var analyzer = new TypeDefinitionNodeAnalyzer();
        var ctx = AnalysisContext.CreateDefault(CSharpTypeSystem.Shared);
        foreach (var type in types)
            analyzer.Analyze(ctx, type);
        return ctx.Declarations();
    }

    private static TypeReference Type(string name) => new(name);

    // ── V1: mutable static fields, per-program storage ───────────────

    private static TypeDefinitionNode CounterType(Node? initializer = null) => new(
        "Counter",
        "Sample",
        Fields: [
            new FieldDefinitionNode(
                "Value",
                TypeReference.To(typeof(long)),
                DefaultValue: initializer ?? new Constant(5L),
                IsStatic: true)
        ]);

    [Test]
    public async Task V1_StaticField_ReadsInitializer_AndWrites() {
        var source = Declare(CounterType());
        var counter = Type("Sample.Counter");
        var program = CSharpInterpreter.Compile(
            new Block([
                new Assignment(new Member(counter, "Value"), new Add(new Member(counter, "Value"), new Constant(10L))),
                new Member(counter, "Value")
            ]),
            source);

        using var exec = CSharpInterpreter.Execute(program);

        await Assert.That(exec.GetValue<long>()).IsEqualTo(15L);
    }

    [Test]
    public async Task V1_StaticField_NonConstantInitializer_Runs() {
        var source = Declare(CounterType(new Add(new Constant(2L), new Constant(3L))));
        var counter = Type("Sample.Counter");
        var program = CSharpInterpreter.Compile(new Member(counter, "Value"), source);

        using var exec = CSharpInterpreter.Execute(program);

        await Assert.That(exec.GetValue<long>()).IsEqualTo(5L);
    }

    [Test]
    public async Task V1_StaticState_IsPerProgram_NotProcessGlobal() {
        var source = Declare(CounterType());
        var counter = Type("Sample.Counter");
        var mutate = CSharpInterpreter.Compile(
            new Block([
                new Assignment(new Member(counter, "Value"), new Constant(99L)),
                new Member(counter, "Value")
            ]),
            source);
        var read = CSharpInterpreter.Compile(new Member(counter, "Value"), source);

        using (var first = CSharpInterpreter.Execute(mutate))
            await Assert.That(first.GetValue<long>()).IsEqualTo(99L);
        using (var second = CSharpInterpreter.Execute(read))
            await Assert.That(second.GetValue<long>()).IsEqualTo(5L);
    }

    [Test]
    public async Task V1_StaticReadOnlyField_Write_FailsClosed() {
        var source = Declare(new TypeDefinitionNode(
            "Counter",
            "Sample",
            Fields: [
                new FieldDefinitionNode(
                    "Value",
                    TypeReference.To(typeof(long)),
                    DefaultValue: new Constant(5L),
                    IsStatic: true,
                    IsReadOnly: true)
            ]));
        var counter = Type("Sample.Counter");

        await Assert.That(() => CSharpInterpreter.Compile(
                new Assignment(new Member(counter, "Value"), new Constant(6L)), source))
            .Throws<VmCompileRejectedException>();
    }

    // ── V2: is / casts on Syntax types over bags ─────────────────────

    private static TypeDefinitionNode MarkedInterface() => new(
        "IMarked",
        "Sample",
        Form: TypeDeclarationForm.Interface,
        Methods: [new MethodDefinitionNode("Id", TypeReference.To(typeof(long)))]);

    private static TypeDefinitionNode BaseType() => new(
        "Base",
        "Sample",
        Constructors: [new ConstructorDefinitionNode()]);

    private static TypeDefinitionNode DerivedType() => new(
        "Derived",
        "Sample",
        Constructors: [new ConstructorDefinitionNode()],
        BaseType: new NamedTypeReference("Base", "Sample"),
        Interfaces: [new NamedTypeReference("IMarked", "Sample")],
        Methods: [
            new MethodDefinitionNode(
                "Id",
                TypeReference.To(typeof(long)),
                Body: new Constant(7L))
        ]);

    private static TypeDefinitionNode OtherType() => new(
        "Other",
        "Sample",
        Constructors: [new ConstructorDefinitionNode()]);

    [Test]
    public async Task V2_TypeIs_ClassBaseInterface_OnBag() {
        var source = Declare(MarkedInterface(), BaseType(), DerivedType(), OtherType());
        var derived = new New(new NamedTypeReference("Derived", "Sample"));

        using (var isBase = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new TypeIs(derived, new NamedTypeReference("Base", "Sample")), source)))
            await Assert.That(isBase.GetValue<bool>()).IsTrue();
        using (var isOther = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new TypeIs(derived, new NamedTypeReference("Other", "Sample")), source)))
            await Assert.That(isOther.GetValue<bool>()).IsFalse();
        using (var isInterface = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new TypeIs(derived, new NamedTypeReference("IMarked", "Sample")), source)))
            await Assert.That(isInterface.GetValue<bool>()).IsTrue();
        using (var baseIsDerived = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new TypeIs(new New(new NamedTypeReference("Base", "Sample")), new NamedTypeReference("Derived", "Sample")), source)))
            await Assert.That(baseIsDerived.GetValue<bool>()).IsFalse();
    }

    [Test]
    public async Task V2_Cast_BaseSucceeds_DerivedFromBase_ThrowsInvalidCast() {
        var source = Declare(MarkedInterface(), BaseType(), DerivedType(), OtherType());
        var toBase = new TypeCast(
            new New(new NamedTypeReference("Derived", "Sample")),
            new NamedTypeReference("Base", "Sample"));

        using (var ok = CSharpInterpreter.Execute(CSharpInterpreter.Compile(toBase, source)))
            await Assert.That(ok.Result.Value).IsNotNull();

        var bad = new TypeCast(
            new New(new NamedTypeReference("Base", "Sample")),
            new NamedTypeReference("Derived", "Sample"));
        await Assert.That(() => CSharpInterpreter.Execute(CSharpInterpreter.Compile(bad, source)))
            .Throws<InvalidCastException>();
    }

    [Test]
    public async Task V2_TypeAs_Mismatch_ReturnsNull_Match_ReturnsBag() {
        var source = Declare(MarkedInterface(), BaseType(), DerivedType(), OtherType());

        var mismatch = new TypeAs(
            new New(new NamedTypeReference("Base", "Sample")),
            new NamedTypeReference("Derived", "Sample"));
        using (var no = CSharpInterpreter.Execute(CSharpInterpreter.Compile(mismatch, source)))
            await Assert.That(no.Result.Value).IsNull();

        var match = new TypeAs(
            new New(new NamedTypeReference("Derived", "Sample")),
            new NamedTypeReference("Base", "Sample"));
        using (var yes = CSharpInterpreter.Execute(CSharpInterpreter.Compile(match, source)))
            await Assert.That(yes.Result.Value).IsNotNull();
    }

    [Test]
    public async Task V2_TypeIsDeclarationPattern_BindsVariableInThenBranch() {
        var source = Declare(MarkedInterface(), BaseType(), DerivedType(), OtherType());
        var result = new Variable("result");
        var pattern = new Variable("pattern");
        var condition = new TypeIs(
            new New(new NamedTypeReference("Derived", "Sample")),
            new NamedTypeReference("IMarked", "Sample")) {
            VariableName = "pattern"
        };
        var program = new Block([
            new Assignment(result, new Constant(0L)),
            new IfStatement(
                condition,
                new Block([
                    new Assignment(result, new Invoke(new Member(pattern, "Id")))
                ]))
            ,
            result
        ], [result]);

        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program, source));

        await Assert.That(exec.GetValue<long>()).IsEqualTo(7L);
    }

    // ── V3: interface dispatch to lowered Syntax body ────────────────

    private static TypeDefinitionNode InterfaceWithId() => new(
        "IThing",
        "Sample",
        Form: TypeDeclarationForm.Interface,
        Methods: [new MethodDefinitionNode("Id", TypeReference.To(typeof(long)))]);

    private static TypeDefinitionNode ImplementingThing() => new(
        "Thing",
        "Sample",
        Constructors: [new ConstructorDefinitionNode()],
        Interfaces: [new NamedTypeReference("IThing", "Sample")],
        Methods: [
            new MethodDefinitionNode("Id", TypeReference.To(typeof(long)), Body: new Constant(11L))
        ]);

    private static TypeDefinitionNode IdCaller() => new(
        "Caller",
        "Sample",
        Methods: [
            new MethodDefinitionNode(
                "Read",
                TypeReference.To(typeof(long)),
                Parameters: [new Parameter("thing", new NamedTypeReference("IThing", "Sample"))],
                Body: new Invoke(new Member(
                    new Parameter("thing", new NamedTypeReference("IThing", "Sample")),
                    "Id")),
                IsStatic: true)
        ]);

    [Test]
    public async Task V3_InterfaceCall_OnBag_DispatchesToImplementingBody() {
        var source = Declare(InterfaceWithId(), ImplementingThing(), IdCaller());
        var call = new Invoke(
            new Member(new NamedTypeReference("Caller", "Sample"), "Read"),
            new New(new NamedTypeReference("Thing", "Sample")));

        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(call, source));

        await Assert.That(exec.GetValue<long>()).IsEqualTo(11L);
    }

    [Test]
    public async Task V3_InterfaceCall_ImplementerWithoutMethod_FailsClosed() {
        var broken = new TypeDefinitionNode(
            "Broken",
            "Sample",
            Constructors: [new ConstructorDefinitionNode()],
            Interfaces: [new NamedTypeReference("IThing", "Sample")]);
        var source = Declare(InterfaceWithId(), ImplementingThing(), IdCaller(), broken);
        var call = new Invoke(
            new Member(new NamedTypeReference("Caller", "Sample"), "Read"),
            new New(new NamedTypeReference("Broken", "Sample")));

        await Assert.That(() => CSharpInterpreter.Execute(CSharpInterpreter.Compile(call, source)))
            .Throws<InvalidOperationException>();
    }

    // ── V4: Syntax-declared generic types erased over bags ───────────

    private static TypeDefinitionNode WidgetType() => new(
        "Widget",
        "Sample",
        Properties: [new PropertyDefinitionNode("Tag", TypeReference.To(typeof(string)))],
        Constructors: [
            new ConstructorDefinitionNode(Body: new Assignment(
                new Member(new ThisReference(), "Tag"),
                new Constant("w")))
        ]);

    private static TypeDefinitionNode BoxType() {
        var t = new NamedTypeReference("T");
        var value = new Parameter("value", t);
        return new TypeDefinitionNode(
            "Box",
            "Sample",
            GenericParameters: [new Parameter("T")],
            Properties: [new PropertyDefinitionNode("Value", t)],
            Constructors: [
                new ConstructorDefinitionNode(
                    [value],
                    new Block([new Assignment(new Member(new ThisReference(), "Value"), value)]))
            ],
            Methods: [
                new MethodDefinitionNode(
                    "Of",
                    new NamedTypeReference("Box", "Sample", TypeArguments: [new NamedTypeReference("T")]),
                    Parameters: [value],
                    Body: new New(
                        new NamedTypeReference("Box", "Sample", TypeArguments: [new NamedTypeReference("T")]),
                        value),
                    IsStatic: true),
                new MethodDefinitionNode(
                    "Get",
                    t,
                    Body: new Member(new ThisReference(), "Value"))
            ]);
    }

    [Test]
    public async Task V4_SyntaxGeneric_Int_StaticFactoryAndInstanceMember() {
        var source = Declare(BoxType());
        var boxLong = new NamedTypeReference("Box", "Sample", TypeArguments: [TypeReference.To(typeof(long))]);
        var made = new Invoke(new Member(boxLong, "Of"), new Constant(42L));
        var program = CSharpInterpreter.Compile(new Invoke(new Member(made, "Get")), source);

        using var exec = CSharpInterpreter.Execute(program);

        await Assert.That(exec.GetValue<long>()).IsEqualTo(42L);
    }

    [Test]
    public async Task V4_SyntaxGeneric_Entity_ErasedBag() {
        var source = Declare(WidgetType(), BoxType());
        var widget = new NamedTypeReference("Widget", "Sample");
        var boxWidget = new NamedTypeReference("Box", "Sample", TypeArguments: [widget]);
        var made = new Invoke(new Member(boxWidget, "Of"), new New(widget));
        var program = CSharpInterpreter.Compile(
            new Member(new Invoke(new Member(made, "Get")), "Tag"), source);

        using var exec = CSharpInterpreter.Execute(program);

        await Assert.That(exec.GetValue<string>()).IsEqualTo("w");
    }

    [Test]
    public async Task V4_UnclosedGenericInstantiation_FailsClosed() {
        var source = Declare(WidgetType(), BoxType());
        var node = new New(new NamedTypeReference("Box", "Sample"));

        await Assert.That(() => CSharpInterpreter.Compile(node, source))
            .Throws<VmCompileRejectedException>();
    }

    // ── V5: CLR generics closed over a Syntax type ───────────────────

    private static NamedTypeReference FrameType() => new("Frame", "Sample");

    private static TypeDefinitionNode FrameTypeDef() => new(
        "Frame",
        "Sample",
        Properties: [new PropertyDefinitionNode("Tag", TypeReference.To(typeof(string)))],
        Constructors: [
            new ConstructorDefinitionNode(Body: new Assignment(
                new Member(new ThisReference(), "Tag"),
                new Constant("f")))
        ]);

    [Test]
    public async Task V5_AsyncLocalOfSyntaxType_RoundTripsBag() {
        var source = Declare(FrameTypeDef());
        var slotType = new NamedTypeReference(
            "System.Threading.AsyncLocal",
            TypeArguments: [new OptionalTypeReference(FrameType())]);
        var slot = new Variable("slot");
        var program = new Block([
            new Assignment(slot, new New(slotType)),
            new Assignment(new Member(slot, "Value"), new New(FrameType())),
            new Member(new TypeCast(new Member(slot, "Value"), FrameType()), "Tag")
        ], [slot]);

        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program, source));

        await Assert.That(exec.GetValue<string>()).IsEqualTo("f");
    }

    [Test]
    public async Task V5_ListOfSyntaxType_AddsAndReadsBag() {
        var source = Declare(FrameTypeDef());
        var listType = new NamedTypeReference(
            "System.Collections.Generic.List",
            TypeArguments: [FrameType()]);
        var list = new Variable("list");
        var frame = new Variable("frame");
        var program = new Block([
            new Assignment(list, new New(listType)),
            new Assignment(frame, new New(FrameType())),
            new Invoke(new Member(list, "Add"), frame),
            new Invoke(new Member(list, "Contains"), frame)
        ], [list, frame]);

        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program, source));

        await Assert.That(exec.GetValue<bool>()).IsTrue();
    }

    [Test]
    public async Task V5_AsyncLocalStaticFieldOnSyntaxType_RoundTripsBag() {
        var slotType = new NamedTypeReference(
            "System.Threading.AsyncLocal",
            TypeArguments: [new OptionalTypeReference(FrameType())]);
        var value = new Parameter("value", FrameType());
        var support = new TypeDefinitionNode(
            "FrameStore",
            "Sample",
            Fields: [
                new FieldDefinitionNode(
                    "Slot",
                    slotType,
                    DefaultValue: new New(slotType),
                    IsStatic: true)
            ],
            Methods: [
                new MethodDefinitionNode(
                    "Set",
                    TypeReference.To(typeof(void)),
                    Parameters: [value],
                    Body: new Assignment(
                        new Member(new Member(new TypeReference("Sample.FrameStore"), "Slot"), "Value"),
                        value),
                    IsStatic: true),
                new MethodDefinitionNode(
                    "GetTag",
                    TypeReference.To(typeof(string)),
                    Body: new Member(
                        new TypeCast(
                            new Member(new Member(new TypeReference("Sample.FrameStore"), "Slot"), "Value"),
                            FrameType()),
                        "Tag"),
                    IsStatic: true)
            ]);
        var source = Declare(FrameTypeDef(), support);
        var store = new TypeReference("Sample.FrameStore");
        var program = new Block([
            new Invoke(new Member(store, "Set"), new New(FrameType())),
            new Invoke(new Member(store, "GetTag"))
        ]);

        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program, source));

        await Assert.That(exec.GetValue<string>()).IsEqualTo("f");
    }

    [Test]
    public async Task V5_NullableOfSyntaxClass_FailsClosed() {
        var source = Declare(FrameTypeDef());
        var node = new New(new NamedTypeReference(
            "System.Nullable",
            TypeArguments: [FrameType()]));

        await Assert.That(() => CSharpInterpreter.Compile(node, source))
            .Throws<VmCompileRejectedException>();
    }

    // ── Locks shape: Monitor.Enter/Exit with static gate ─────────────

    [Test]
    public async Task Locks_MonitorEnterExitWithStaticObject_RunsOnVm() {
        var holder = new TypeDefinitionNode(
            "GateHolder",
            "Sample",
            Fields: [
                new FieldDefinitionNode(
                    "Gate",
                    TypeReference.To(typeof(object)),
                    DefaultValue: new New(new TypeReference("System.Object")),
                    IsStatic: true),
                new FieldDefinitionNode(
                    "Count",
                    TypeReference.To(typeof(long)),
                    DefaultValue: new Constant(0L),
                    IsStatic: true)
            ]);
        var source = Declare(holder);
        var holderRef = Type("Sample.GateHolder");
        var gate = new Member(holderRef, "Gate");
        var monitor = TypeReference.To(typeof(Monitor));
        var program = new Block([
            new Invoke(new Member(monitor, "Enter"), gate),
            new TryCatchFinally(
                new Assignment(
                    new Member(holderRef, "Count"),
                    new Add(new Member(holderRef, "Count"), new Constant(1L))),
                FinallyBlock: new Invoke(new Member(monitor, "Exit"), gate)),
            new Member(holderRef, "Count")
        ]);

        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program, source));

        await Assert.That(exec.GetValue<long>()).IsEqualTo(1L);
    }
}
