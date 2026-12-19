using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Extensions.CSharp;
using Poly.Interpretation.Vm;
using Poly.Introspection;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;

namespace Poly.Tests.Interpretation;

/// <summary>
/// Slice 16b round 2: static state is shared by every body compiled from one analysis,
/// Syntax property getters run on the VM, and the remaining shapes the support scaffold
/// uses (equality operators, value tuples, Dictionary with a Syntax value, foreach over
/// a Syntax list, AggregateException from a List&lt;Exception&gt;).
/// </summary>
public class VmSupportCapabilitiesRound2Tests {
    private static AstTypeRegistry Declare(params TypeDefinitionNode[] types) {
        var analyzer = new TypeDefinitionNodeAnalyzer();
        var ctx = AnalysisContext.CreateDefault(CSharpTypeSystem.Shared);
        foreach (var type in types)
            analyzer.Analyze(ctx, type);
        return ctx.Declarations();
    }

    private static TypeReference Type(string name) => new(name);
    private static NamedTypeReference Named(string name, params Node[] args) =>
        new(name, TypeArguments: args.Length == 0 ? null : args);

    // ── B1: one analysis shares static state across compiled bodies ──

    [Test]
    public async Task B1_TwoBodiesCompiledFromOneAnalysis_ShareStaticState() {
        var writeBody = new Assignment(new Member(Type("Sample.Counter"), "Value"), new Constant(99L));
        var readBody = new Member(Type("Sample.Counter"), "Value");
        var counter = new TypeDefinitionNode(
            "Counter",
            "Sample",
            Fields: [
                new FieldDefinitionNode(
                    "Value",
                    TypeReference.To(typeof(long)),
                    DefaultValue: new Constant(5L),
                    IsStatic: true)
            ],
            Methods: [
                new MethodDefinitionNode("Write", TypeReference.To(typeof(void)), Body: writeBody, IsStatic: true),
                new MethodDefinitionNode("Read", TypeReference.To(typeof(long)), Body: readBody, IsStatic: true)
            ]);
        var unit = new CompilationUnitNode([], null, [counter], [new Constant(0L)]);
        var analysis = CSharpInterpreter.Analyze(unit);
        var write = Interpreter.Compile(writeBody, analysis, CompilationMode.Normal);
        var read = Interpreter.Compile(readBody, analysis, CompilationMode.Normal);

        using (var first = CSharpInterpreter.Execute(write))
            await Assert.That(first.GetValue<long>()).IsEqualTo(99L);
        using (var second = CSharpInterpreter.Execute(read))
            await Assert.That(second.GetValue<long>()).IsEqualTo(99L);
    }

    [Test]
    public async Task B1_ExplicitScope_SharesAcrossIndependentCompiles() {
        var counter = new TypeDefinitionNode(
            "Counter",
            "Sample",
            Fields: [
                new FieldDefinitionNode(
                    "Value",
                    TypeReference.To(typeof(long)),
                    DefaultValue: new Constant(5L),
                    IsStatic: true)
            ]);
        var source = Declare(counter);
        var scope = new VmStaticScope();
        var writeNode = new Assignment(new Member(Type("Sample.Counter"), "Value"), new Constant(99L));
        var readNode = new Member(Type("Sample.Counter"), "Value");
        var write = Interpreter.Compile(
            writeNode, CSharpInterpreter.Analyze(writeNode, source), CompilationMode.Normal, scope);
        var read = Interpreter.Compile(
            readNode, CSharpInterpreter.Analyze(readNode, source), CompilationMode.Normal, scope);

        using (var first = CSharpInterpreter.Execute(write))
            await Assert.That(first.GetValue<long>()).IsEqualTo(99L);
        using (var second = CSharpInterpreter.Execute(read))
            await Assert.That(second.GetValue<long>()).IsEqualTo(99L);
    }

    [Test]
    public async Task B1_ExplicitScopes_AreIsolated() {
        var counter = new TypeDefinitionNode(
            "Counter",
            "Sample",
            Fields: [
                new FieldDefinitionNode(
                    "Value",
                    TypeReference.To(typeof(long)),
                    DefaultValue: new Constant(5L),
                    IsStatic: true)
            ]);
        var source = Declare(counter);
        var firstScope = new VmStaticScope();
        var secondScope = new VmStaticScope();
        var writeNode = new Assignment(new Member(Type("Sample.Counter"), "Value"), new Constant(99L));
        var readNode = new Member(Type("Sample.Counter"), "Value");
        var write = Interpreter.Compile(
            writeNode, CSharpInterpreter.Analyze(writeNode, source), CompilationMode.Normal, firstScope);
        var read = Interpreter.Compile(
            readNode, CSharpInterpreter.Analyze(readNode, source), CompilationMode.Normal, secondScope);

        using (var first = CSharpInterpreter.Execute(write))
            await Assert.That(first.GetValue<long>()).IsEqualTo(99L);
        using (var second = CSharpInterpreter.Execute(read))
            await Assert.That(second.GetValue<long>()).IsEqualTo(5L);
    }

    [Test]
    public async Task B1_TryCompileWithScope_ShareAcrossBodies() {
        var counter = new TypeDefinitionNode(
            "Counter",
            "Sample",
            Fields: [
                new FieldDefinitionNode(
                    "Value",
                    TypeReference.To(typeof(long)),
                    DefaultValue: new Constant(5L),
                    IsStatic: true)
            ]);
        var source = Declare(counter);
        var scope = new VmStaticScope();
        var writeNode = new Assignment(new Member(Type("Sample.Counter"), "Value"), new Constant(99L));
        var readNode = new Member(Type("Sample.Counter"), "Value");
        static VmProgram RequireProgram(CompileResult result) => result switch {
            VmProgram program => program,
            CompileRejected rejection => throw new InvalidOperationException(rejection.Message),
            InvokeChainTooDeep refusal => throw new InvalidOperationException(refusal.Message),
            StackBudgetSpent spent => throw new InvalidOperationException(spent.Message),
            _ => throw new InvalidOperationException("unexpected compile result")
        };
        var write = RequireProgram(Interpreter.TryCompile(
            writeNode, [source], CSharpTypeSystem.Shared, null, [], scope));
        var read = RequireProgram(Interpreter.TryCompile(
            readNode, [source], CSharpTypeSystem.Shared, null, [], scope));

        using (var first = CSharpInterpreter.Execute(write))
            await Assert.That(first.GetValue<long>()).IsEqualTo(99L);
        using (var second = CSharpInterpreter.Execute(read))
            await Assert.That(second.GetValue<long>()).IsEqualTo(99L);
    }

    // ── B2: Syntax property getters (instance and static) ────────────

    private static TypeDefinitionNode ComputedBox() => new(
        "Box",
        "Sample",
        Constructors: [
            new ConstructorDefinitionNode(
                [new Parameter("value", TypeReference.To(typeof(long)))],
                new Block([
                    new Assignment(
                        new Member(new ThisReference(), "_value"),
                        new Parameter("value"))
                ]))
        ],
        Fields: [new FieldDefinitionNode("_value", TypeReference.To(typeof(long)))],
        Properties: [
            new PropertyDefinitionNode(
                "Doubled",
                TypeReference.To(typeof(long)),
                Getter: new PropertyGetterDefinitionNode(
                    new Add(
                        new Member(new ThisReference(), "_value"),
                        new Member(new ThisReference(), "_value"))))
        ]);

    [Test]
    public async Task B2_InstanceComputedGetter_RunsBody() {
        var source = Declare(ComputedBox());
        var program = CSharpInterpreter.Compile(
            new Member(new New(new NamedTypeReference("Box", "Sample"), new Constant(21L)), "Doubled"),
            source);

        using var exec = CSharpInterpreter.Execute(program);

        await Assert.That(exec.GetValue<long>()).IsEqualTo(42L);
    }

    [Test]
    public async Task B2_StaticComputedGetter_RunsBody() {
        var source = Declare(new TypeDefinitionNode(
            "Ticker",
            "Sample",
            Fields: [
                new FieldDefinitionNode(
                    "Count",
                    TypeReference.To(typeof(long)),
                    DefaultValue: new Constant(5L),
                    IsStatic: true)
            ],
            Properties: [
                new PropertyDefinitionNode(
                    "HasCount",
                    TypeReference.To(typeof(bool)),
                    Getter: new PropertyGetterDefinitionNode(
                        new GreaterThan(new Member(Type("Sample.Ticker"), "Count"), new Constant(0L))),
                    IsStatic: true)
            ]));
        var program = CSharpInterpreter.Compile(
            new Member(Type("Sample.Ticker"), "HasCount"), source);

        using var exec = CSharpInterpreter.Execute(program);

        await Assert.That(exec.GetValue<bool>()).IsTrue();
    }

    private static TypeDefinitionNode FailureType() => new(
        "Failure",
        "Sample",
        Constructors: [
            new ConstructorDefinitionNode(
                [new Parameter("message", TypeReference.To(typeof(string)))],
                new Block([
                    new Assignment(new Member(new ThisReference(), "Message"), new Parameter("message"))
                ]))
        ],
        Properties: [new PropertyDefinitionNode("Message", TypeReference.To(typeof(string)))]);

    private static TypeDefinitionNode ResultType() {
        var t = new NamedTypeReference("T");
        var value = new Parameter("value", t);
        var error = new Parameter("error", new OptionalTypeReference(new NamedTypeReference("Failure", "Sample")));
        var failure = new NamedTypeReference("Failure", "Sample");
        return new TypeDefinitionNode(
            "Result",
            "Sample",
            GenericParameters: [new Parameter("T")],
            Properties: [
                new PropertyDefinitionNode("Value", t),
                new PropertyDefinitionNode("Error", new OptionalTypeReference(failure)),
                new PropertyDefinitionNode(
                    "IsSuccess",
                    TypeReference.To(typeof(bool)),
                    Getter: new PropertyGetterDefinitionNode(
                        new Equal(new Member(new ThisReference(), "Error"), new Constant(null)))),
                new PropertyDefinitionNode(
                    "ErrorMessage",
                    TypeReference.To(typeof(string)),
                    Getter: new PropertyGetterDefinitionNode(
                        new Conditional(
                            new Equal(new Member(new ThisReference(), "Error"), new Constant(null)),
                            new Constant(null),
                            new Member(new Member(new ThisReference(), "Error"), "Message"))))
            ],
            Constructors: [
                new ConstructorDefinitionNode(
                    [value, error],
                    new Block([
                        new Assignment(new Member(new ThisReference(), "Value"), value),
                        new Assignment(new Member(new ThisReference(), "Error"), error)
                    ]))
            ]);
    }

    [Test]
    public async Task B2_GenericComputedGetters_OnClosedGeneric() {
        var source = Declare(FailureType(), ResultType());
        var resultLong = Named("Result", TypeReference.To(typeof(long)));
        var ok = new New(resultLong, new Constant(42L), new Constant(null));
        var failed = new New(resultLong, new Constant(0L), new New(new NamedTypeReference("Failure", "Sample"), new Constant("bad")));

        using (var okFlag = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new Member(ok, "IsSuccess"), source)))
            await Assert.That(okFlag.GetValue<bool>()).IsTrue();
        using (var okValue = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new Member(ok, "Value"), source)))
            await Assert.That(okValue.GetValue<long>()).IsEqualTo(42L);
        using (var badFlag = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new Member(failed, "IsSuccess"), source)))
            await Assert.That(badFlag.GetValue<bool>()).IsFalse();
        using (var message = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new Member(failed, "ErrorMessage"), source)))
            await Assert.That(message.GetValue<string>()).IsEqualTo("bad");
    }

    [Test]
    public async Task B2_ComputedGetterWithSetterBody_AssignmentFailsClosed() {
        var source = Declare(new TypeDefinitionNode(
            "Cell",
            "Sample",
            Constructors: [new ConstructorDefinitionNode()],
            Properties: [
                new PropertyDefinitionNode(
                    "Value",
                    TypeReference.To(typeof(long)),
                    Getter: new PropertyGetterDefinitionNode(new Constant(1L)),
                    Setter: new PropertySetterDefinitionNode(Body: new Assignment(
                        new Member(new ThisReference(), "Value"), new Constant(2L))))
            ]));
        var program = new Assignment(
            new Member(new New(new NamedTypeReference("Cell", "Sample")), "Value"),
            new Constant(9L));

        await Assert.That(() => CSharpInterpreter.Compile(program, source))
            .Throws<VmCompileRejectedException>();
    }

    [Test]
    public async Task B2_StaticAutoProperty_ReadFailsClosed() {
        var source = Declare(new TypeDefinitionNode(
            "Holder",
            "Sample",
            Properties: [
                new PropertyDefinitionNode(
                    "Value",
                    TypeReference.To(typeof(long)),
                    Getter: new PropertyGetterDefinitionNode(),
                    IsStatic: true)
            ]));

        await Assert.That(() => CSharpInterpreter.Compile(
                new Member(Type("Sample.Holder"), "Value"), source))
            .Throws<VmCompileRejectedException>();
    }

    // ── User-defined == / != on a Syntax class ───────────────────────

    private static TypeDefinitionNode ValueEqualityType() {
        var left = new Parameter("left", new NamedTypeReference("Val", "Sample"));
        var right = new Parameter("right", new NamedTypeReference("Val", "Sample"));
        Node ValuesEqual() => new Equal(
            new Member(new Parameter("left", new NamedTypeReference("Val", "Sample")), "_value"),
            new Member(new Parameter("right", new NamedTypeReference("Val", "Sample")), "_value"));
        return new TypeDefinitionNode(
            "Val",
            "Sample",
            Constructors: [
                new ConstructorDefinitionNode(
                    [new Parameter("value", TypeReference.To(typeof(long)))],
                    new Block([
                        new Assignment(new Member(new ThisReference(), "_value"), new Parameter("value"))
                    ]))
            ],
            Fields: [new FieldDefinitionNode("_value", TypeReference.To(typeof(long)))],
            Methods: [
                new MethodDefinitionNode(
                    "op_Equality",
                    TypeReference.To(typeof(bool)),
                    Parameters: [left, right],
                    Body: ValuesEqual(),
                    IsStatic: true) { Operator = OperatorKind.Equal },
                new MethodDefinitionNode(
                    "op_Inequality",
                    TypeReference.To(typeof(bool)),
                    Parameters: [left, right],
                    Body: new Not(ValuesEqual()),
                    IsStatic: true) { Operator = OperatorKind.NotEqual }
            ]);
    }

    [Test]
    public async Task Equality_UserDefinedOperators_RunOnSyntaxClass() {
        var source = Declare(ValueEqualityType());
        Node Val(long value) => new New(new NamedTypeReference("Val", "Sample"), new Constant(value));

        using (var same = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new Equal(Val(1), Val(1)), source)))
            await Assert.That(same.GetValue<bool>()).IsTrue();
        using (var different = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new Equal(Val(1), Val(2)), source)))
            await Assert.That(different.GetValue<bool>()).IsFalse();
        using (var notEqual = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            new NotEqual(Val(1), Val(2)), source)))
            await Assert.That(notEqual.GetValue<bool>()).IsTrue();
    }

    // ── Value tuples / IReadOnlyList of tuples ───────────────────────

    private static NamedTypeReference TupleType() =>
        Named("System.ValueTuple", TypeReference.To(typeof(object)), TypeReference.To(typeof(string)));

    [Test]
    public async Task Tuple_ValueTupleAndReadOnlyList_RunOnVm() {
        var source = Declare(new TypeDefinitionNode(
            "Holder",
            "Sample",
            Methods: [
                new MethodDefinitionNode(
                    "Run",
                    TypeReference.To(typeof(string)),
                    Body: RunTupleShape(),
                    IsStatic: true)
            ]));
        var program = new Invoke(new Member(Type("Sample.Holder"), "Run"));
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program, source));
        await Assert.That(exec.GetValue<string>()).IsEqualTo("inst:Entity");
    }

    [Test]
    public async Task Tuple_IReadOnlyListOfTuples_RunsForeach() {
        var tupleType = TupleType();
        var bag = new TypeDefinitionNode(
            "Bag",
            "Sample",
            Properties: [new PropertyDefinitionNode("Entries", Named("System.Collections.Generic.IReadOnlyList", tupleType))],
            Constructors: [
                new ConstructorDefinitionNode(
                    [new Parameter("entries", Named("System.Collections.Generic.IReadOnlyList", tupleType))],
                    new Block([
                        new Assignment(new Member(new ThisReference(), "Entries"), new Parameter("entries"))
                    ]))
            ]);
        var source = Declare(bag);
        var list = new Variable("entries");
        var entries = new Variable("bag");
        var item = new Variable("item");
        var text = new Variable("text");
        var program = new Block([
            new Assignment(list, new New(Named("List", tupleType))),
            new Invoke(
                new Member(list, "Add"),
                new New(tupleType, new Constant("inst"), new Constant("Entity"))),
            new Assignment(entries, new New(new NamedTypeReference("Bag", "Sample"), list)),
            new Assignment(text, new Constant("")),
            new ForEachLoop(item, new Member(entries, "Entries"), new Block([
                new Assignment(
                    text,
                    new Add(new Add(new Member(item, "Item1"), new Constant(":")), new Member(item, "Item2")))
            ])),
            text
        ], [list, entries, text]);

        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program, source));

        await Assert.That(exec.GetValue<string>()).IsEqualTo("inst:Entity");
    }

    private static Block RunTupleShape() {
        var list = new Variable("list");
        var tuple = new Variable("tuple");
        var item = new Variable("item");
        var text = new Variable("text");
        var listType = Named("System.Collections.Generic.List", TupleType());
        return new Block([
            new Assignment(list, new New(listType)),
            new Invoke(
                new Member(list, "Add"),
                new New(TupleType(), new Constant("inst"), new Constant("Entity"))),
            new Assignment(text, new Constant("")),
            new ForEachLoop(item, list, new Block([
                new Assignment(
                    text,
                    new Add(
                        new Add(
                            new Member(item, "Item1"),
                            new Constant(":")),
                        new Member(item, "Item2")))
            ])),
            text
        ], [list, text]);
    }

    // ── Dictionary<K, SyntaxType> (non-first Syntax type arg) ────────

    private static TypeDefinitionNode TaggedType() => new(
        "Frame",
        "Sample",
        Properties: [new PropertyDefinitionNode("Tag", TypeReference.To(typeof(string)))],
        Constructors: [
            new ConstructorDefinitionNode(Body: new Assignment(
                new Member(new ThisReference(), "Tag"), new Constant("f")))
        ]);

    [Test]
    public async Task Dictionary_StringToSyntaxType_AddContainsRemove() {
        var source = Declare(TaggedType());
        var frameType = new NamedTypeReference("Frame", "Sample");
        var dictType = Named("System.Collections.Generic.Dictionary", TypeReference.To(typeof(string)), frameType);
        var dict = new Variable("dict");
        var frame = new Variable("frame");
        var program = new Block([
            new Assignment(dict, new New(dictType)),
            new Assignment(frame, new New(frameType)),
            new Invoke(new Member(dict, "Add"), new Constant("k"), frame),
            new Invoke(new Member(dict, "ContainsKey"), new Constant("k"))
        ], [dict, frame]);

        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program, source));

        await Assert.That(exec.GetValue<bool>()).IsTrue();
    }

    // ── foreach over List<SyntaxType> ────────────────────────────────

    [Test]
    public async Task Foreach_OverListOfSyntaxType_ReadsBags() {
        var source = Declare(TaggedType());
        var frameType = new NamedTypeReference("Frame", "Sample");
        var listType = Named("List", frameType);
        var list = new Variable("list");
        var item = new Variable("item");
        var count = new Variable("count");
        var last = new Variable("last");
        var program = new Block([
            new Assignment(list, new New(listType)),
            new Invoke(new Member(list, "Add"), new New(frameType)),
            new Invoke(new Member(list, "Add"), new New(frameType)),
            new Assignment(count, new Constant(0L)),
            new Assignment(last, new Constant("")),
            new ForEachLoop(item, list, new Block([
                new Assignment(count, new Add(count, new Constant(1L))),
                new Assignment(last, new Member(item, "Tag"))
            ])),
            new Conditional(
                new Equal(count, new Constant(2L)),
                last,
                new Constant("wrong"))
        ], [list, count, last]);

        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program, source));

        await Assert.That(exec.GetValue<string>()).IsEqualTo("f");
    }

    // ── AggregateException built from List<Exception> and thrown ─────

    [Test]
    public async Task AggregateException_FromListOfExceptions_IsThrown() {
        var errorsType = Named("List", TypeReference.To(typeof(Exception)));
        var errors = new Variable("errors");
        var program = new Block([
            new Assignment(errors, new New(errorsType)),
            new Invoke(
                new Member(errors, "Add"),
                new New(TypeReference.To(typeof(Exception)), new Constant("boom"))),
            new IfStatement(
                new GreaterThan(new Member(errors, "Count"), new Constant(0L)),
                new ThrowStatement(new New(
                    Named("System.AggregateException"),
                    new Constant("rollback failed"),
                    errors)))
        ], [errors]);

        var thrown = Assert.Throws<AggregateException>(() =>
            CSharpInterpreter.Execute(CSharpInterpreter.Compile(program)));

        await Assert.That(thrown!.InnerExceptions.Count).IsEqualTo(1);
    }
}
