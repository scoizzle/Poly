using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Tests.Interpretation.Analysis;

public class ConversionMetadataTests {
    private const string Types = """
        public class Host {
            public Host() { }
            public double Take(double d) => d;
        }
        public class Over {
            public Over() { }
            public int Take(long x) => 0;
            public int Take(string s) => 1;
        }
        public class Ops {
            public double F = 1;
            public double D { get; set; }
            public Ops() { }
            public long Run() {
                int x = 1;
                double d = 0;
                d = x;
                this.D = x;
                var h = new Host();
                double r = h.Take(x);
                return (long)r;
            }
            public long Ret() { return 1; }
            public int Picked() => new Over().Take(1);
        }
        """;

    private static (CompilationUnitNode Unit, AnalysisResult Analysis) Analyze(string types = Types) {
        var unit = CSharpScript.ReadUnit(types);
        return (unit, CSharpInterpreter.Analyze(unit));
    }

    private static IEnumerable<Node> Walk(Node node) {
        yield return node;
        foreach (var child in node.Children)
            foreach (var descendant in Walk(child))
                yield return descendant;
    }

    private static MethodDefinitionNode Method(CompilationUnitNode unit, string name) =>
        unit.Types.SelectMany(static type => type.Methods ?? [])
            .Single(method => method.Name == name);

    [Test]
    public async Task Run_RecordsImplicitAndExplicitConversions_WithTypesKindAndSpan() {
        var (unit, analysis) = Analyze();
        var run = Method(unit, "Run");
        var body = (Block)run.Body!;

        var localAssignment = body.Nodes.OfType<Assignment>()
            .Single(a => a.Destination is Variable v && v.Name == "d"
                && a.Value is Variable source && source.Name == "x");
        var localMeta = analysis.GetConversionMetadata(localAssignment);
        await Assert.That(localMeta).IsNotNull();
        await Assert.That(localMeta!.IsImplicit).IsTrue();
        await Assert.That(localMeta.Kind).IsEqualTo(ConversionKind.Numeric);
        await Assert.That(localMeta.SourceType.FullName).IsEqualTo("System.Int32");
        await Assert.That(localMeta.TargetType.FullName).IsEqualTo("System.Double");
        await Assert.That(localMeta.Span).IsNotNull();

        var memberAssignment = body.Nodes.OfType<Assignment>()
            .Single(a => a.Destination is Member m && m.MemberName == "D");
        var memberMeta = analysis.GetConversionMetadata(memberAssignment);
        await Assert.That(memberMeta).IsNotNull();
        await Assert.That(memberMeta!.IsImplicit).IsTrue();
        await Assert.That(memberMeta.Kind).IsEqualTo(ConversionKind.Numeric);
        await Assert.That(memberMeta.Span).IsNotNull();

        var takeDeclaration = body.Nodes.OfType<Assignment>()
            .Single(a => a.Destination is Variable v && v.Name == "r");
        var takeInvoke = (Invoke)takeDeclaration.Value;
        var argumentMeta = analysis.GetConversionMetadata(takeInvoke.Arguments[0]);
        await Assert.That(argumentMeta).IsNotNull();
        await Assert.That(argumentMeta!.IsImplicit).IsTrue();
        await Assert.That(argumentMeta.Kind).IsEqualTo(ConversionKind.Numeric);
        await Assert.That(argumentMeta.SourceType.FullName).IsEqualTo("System.Int32");
        await Assert.That(argumentMeta.TargetType.FullName).IsEqualTo("System.Double");
        await Assert.That(argumentMeta.Span).IsNotNull();

        var returnNode = (Return)body.Nodes[^1];
        var cast = (TypeCast)returnNode.Value!;
        var explicitMeta = analysis.GetConversionMetadata(cast);
        await Assert.That(explicitMeta).IsNotNull();
        await Assert.That(explicitMeta!.IsExplicit).IsTrue();
        await Assert.That(explicitMeta.Kind).IsEqualTo(ConversionKind.Numeric);
        await Assert.That(explicitMeta.SourceType.FullName).IsEqualTo("System.Double");
        await Assert.That(explicitMeta.TargetType.FullName).IsEqualTo("System.Int64");
        await Assert.That(explicitMeta.Span).IsNotNull();
    }

    [Test]
    public async Task Queries_ReturnCatalogAndFilterByImplicitOrExplicit() {
        var (_, analysis) = Analyze();
        var all = analysis.GetConversions();
        var implicitConversions = analysis.FindImplicitConversions();
        var explicitConversions = analysis.FindExplicitConversions();

        await Assert.That(all.Count).IsGreaterThan(0);
        await Assert.That(implicitConversions.Count).IsGreaterThan(0);
        await Assert.That(explicitConversions.Count).IsGreaterThan(0);
        await Assert.That(all.All(static c => c.Node is not null)).IsTrue();
        await Assert.That(all.Any(static c => c.Span is not null)).IsTrue();
        await Assert.That(implicitConversions.All(static c => c.IsImplicit && !c.IsExplicit)).IsTrue();
        await Assert.That(explicitConversions.All(static c => c.IsExplicit && !c.IsImplicit)).IsTrue();
        await Assert.That(all.Any(c => c.Kind is ConversionKind.Numeric && c.IsImplicit)).IsTrue();
        await Assert.That(all.Any(c => c.Kind is ConversionKind.Numeric && c.IsExplicit)).IsTrue();
    }

    [Test]
    public async Task ArgumentConversion_IsRecordedOnlyForTheSelectedOverload() {
        var (unit, analysis) = Analyze();
        var picked = Method(unit, "Picked");
        var invoke = Walk(picked).OfType<Invoke>().Single(i => i.Delegate is Member m && m.MemberName == "Take");
        var conversions = analysis.GetConversions()
            .Where(c => Walk(invoke).Any(node => ReferenceEquals(node, c.Node)))
            .ToArray();
        await Assert.That(conversions.Length).IsEqualTo(1);
        await Assert.That(conversions[0].IsImplicit).IsTrue();
        await Assert.That(conversions[0].Kind).IsEqualTo(ConversionKind.Numeric);
        await Assert.That(conversions[0].SourceType.FullName).IsEqualTo("System.Int32");
        await Assert.That(conversions[0].TargetType.FullName).IsEqualTo("System.Int64");
    }

    [Test]
    public async Task FieldInitializerAndReturnConversion_AreRecordedImplicit() {
        var (unit, analysis) = Analyze();
        var ops = unit.Types.Single(t => t.Name == "Ops");
        var field = ops.Fields!.Single(f => f.Name == "F");
        var fieldMeta = analysis.GetConversionMetadata(field);
        await Assert.That(fieldMeta).IsNotNull();
        await Assert.That(fieldMeta!.IsImplicit).IsTrue();
        await Assert.That(fieldMeta.Kind).IsEqualTo(ConversionKind.Numeric);
        await Assert.That(fieldMeta.SourceType.FullName).IsEqualTo("System.Int32");
        await Assert.That(fieldMeta.TargetType.FullName).IsEqualTo("System.Double");

        var ret = Method(unit, "Ret");
        var returnNode = Walk(ret).OfType<Return>().Single();
        var returnMeta = analysis.GetConversionMetadata(returnNode);
        await Assert.That(returnMeta).IsNotNull();
        await Assert.That(returnMeta!.IsImplicit).IsTrue();
        await Assert.That(returnMeta.Kind).IsEqualTo(ConversionKind.Numeric);
        await Assert.That(returnMeta.SourceType.FullName).IsEqualTo("System.Int32");
        await Assert.That(returnMeta.TargetType.FullName).IsEqualTo("System.Int64");
    }

    [Test]
    public async Task ConditionalArm_RecordsNullableLiftImplicitConversion() {
        const string source = """
            public class Ops {
                public Ops() { }
                public int? M(bool b) { return b ? null : 5; }
            }
            """;
        var (unit, analysis) = Analyze(source);
        var method = Method(unit, "M");
        var arm = Walk(method).OfType<Conditional>().Single().IfFalse;
        var meta = analysis.GetConversionMetadata(arm);
        await Assert.That(meta).IsNotNull();
        await Assert.That(meta!.IsImplicit).IsTrue();
        await Assert.That(meta.Kind).IsEqualTo(ConversionKind.NullableLift);
        await Assert.That(meta.TargetType.FullName).Contains("Nullable");
    }

    [Test]
    [Arguments("public long M(long l) { var x = (int)l; return x; }", "System.Int64", "System.Int32")]
    [Arguments("public long M(int i) { var y = (long)i; return y; }", "System.Int32", "System.Int64")]
    public async Task VarDeclaration_SourceExplicitCast_RecordsExplicit(string member, string source, string target) {
        var unit = CSharpScript.ReadUnit("public class P { public P() { } " + member + " }");
        var analysis = CSharpInterpreter.Analyze(unit);
        await Assert.That(analysis.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray()).IsEmpty();
        var body = (Block)unit.Types.Single().Methods!.Single(m => m.Name == "M").Body!;
        var cast = (TypeCast)body.Nodes.OfType<Assignment>().First().Value;
        var meta = analysis.GetConversionMetadata(cast);
        await Assert.That(meta).IsNotNull();
        await Assert.That(meta!.IsExplicit).IsTrue();
        await Assert.That(meta.SourceType.FullName).IsEqualTo(source);
        await Assert.That(meta.TargetType.FullName).IsEqualTo(target);
    }

    [Test]
    public async Task TypedDeclaration_UserExplicitCast_RecordsTheExplicitCast() {
        const string source = """
            public class P {
                public P() { }
                public long M(long l) { int x = (int)l; return x; }
            }
            """;
        var (unit, analysis) = Analyze(source);
        var method = unit.Types.Single(t => t.Name == "P").Methods!.Single(m => m.Name == "M");
        var body = (Block)method.Body!;
        var declaration = body.Nodes.OfType<Assignment>().First();
        await Assert.That(((Variable)declaration.Destination).DeclaredType).IsNotNull();
        var cast = (TypeCast)declaration.Value;
        var meta = analysis.GetConversionMetadata(cast);
        await Assert.That(meta).IsNotNull();
        await Assert.That(meta!.IsExplicit).IsTrue();
        await Assert.That(meta.SourceType.FullName).IsEqualTo("System.Int64");
        await Assert.That(meta.TargetType.FullName).IsEqualTo("System.Int32");
    }

    [Test]
    public async Task TypedDeclaration_Initializer_RecordsImplicit() {
        const string source = """
            public class P {
                public P() { }
                public double M(long l) { double d = l; return d; }
            }
            """;
        var (unit, analysis) = Analyze(source);
        var method = unit.Types.Single(t => t.Name == "P").Methods!.Single(m => m.Name == "M");
        var body = (Block)method.Body!;
        var declaration = body.Nodes.OfType<Assignment>().First();
        await Assert.That(((Variable)declaration.Destination).DeclaredType).IsNotNull();
        await Assert.That(declaration.Value).IsTypeOf<Variable>();
        var meta = analysis.GetConversionMetadata(declaration);
        await Assert.That(meta).IsNotNull();
        await Assert.That(meta!.IsImplicit).IsTrue();
        await Assert.That(meta.Kind).IsEqualTo(ConversionKind.Numeric);
        await Assert.That(meta.SourceType.FullName).IsEqualTo("System.Int64");
        await Assert.That(meta.TargetType.FullName).IsEqualTo("System.Double");
        await Assert.That(meta.Span).IsNotNull();
    }

    [Test]
    public async Task TypedDeclaration_WrittenAndReread_StaysImplicit() {
        const string source = """
            public class P {
                public P() { }
                public long M(int x) { long y = x; return y; }
            }
            """;
        var written = CSharpLanguage.Write(CSharpScript.ReadUnit(source));
        await Assert.That(written).Contains("long y = x;");
        var reread = CSharpScript.ReadUnit(written);
        var analysis = CSharpInterpreter.Analyze(reread);
        await Assert.That(analysis.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray()).IsEmpty();
        var body = (Block)reread.Types.Single(t => t.Name == "P").Methods!.Single(m => m.Name == "M").Body!;
        var declaration = body.Nodes.OfType<Assignment>().First();
        await Assert.That(((Variable)declaration.Destination).DeclaredType).IsNotNull();
        await Assert.That(declaration.Value).IsTypeOf<Variable>();
        var meta = analysis.GetConversionMetadata(declaration);
        await Assert.That(meta).IsNotNull();
        await Assert.That(meta!.IsImplicit).IsTrue();
        await Assert.That(meta.SourceType.FullName).IsEqualTo("System.Int32");
        await Assert.That(meta.TargetType.FullName).IsEqualTo("System.Int64");
    }

    [Test]
    public async Task TypedDeclaration_InvalidConversion_WrittenAndReread_StaysRefused() {
        const string source = """
            public class P {
                public P() { }
                public void M() { int x = 5; short s = x; }
            }
            """;
        var written = CSharpLanguage.Write(CSharpScript.ReadUnit(source));
        await Assert.That(written).Contains("short s = x;");
        var analysis = CSharpInterpreter.Analyze(CSharpScript.ReadUnit(written));
        await Assert.That(analysis.Diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error)).IsTrue();
    }

    [Test]
    public async Task NativeIntegerAssignment_InsertedCast_RecordsImplicit() {
        var x = new Variable("x");
        var first = new Assignment(x, new Constant((nint)0));
        var second = new Assignment(x, new Constant(1));
        var root = new Block([first, second, x], [x]);
        var analysis = CSharpInterpreter.Analyze(root);
        await Assert.That(analysis.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray()).IsEmpty();
        var meta = analysis.GetConversionMetadata(second);
        await Assert.That(meta).IsNotNull();
        await Assert.That(meta!.IsImplicit).IsTrue();
        await Assert.That(meta.Kind).IsEqualTo(ConversionKind.NativeInteger);
        await Assert.That(meta.SourceType.FullName).IsEqualTo("System.Int32");
        await Assert.That(meta.TargetType.FullName).IsEqualTo(typeof(nint).FullName);
    }

    [Test]
    public async Task OperatorOperands_RecordImplicitNumericConversions() {
        const string source = """
            public class P {
                public P() { }
                public bool Less(int i, long l) => i < l;
                public long Shift(long l, byte b) => l << b;
            }
            """;
        var (unit, analysis) = Analyze(source);
        var less = Method(unit, "Less");
        var comparison = Walk(less).OfType<LessThan>().Single();
        var leftMeta = analysis.GetConversionMetadata(comparison.LeftHandValue);
        await Assert.That(leftMeta).IsNotNull();
        await Assert.That(leftMeta!.IsImplicit).IsTrue();
        await Assert.That(leftMeta.SourceType.FullName).IsEqualTo("System.Int32");
        await Assert.That(leftMeta.TargetType.FullName).IsEqualTo("System.Int64");

        var shift = Method(unit, "Shift");
        var shiftNode = Walk(shift).OfType<ShiftLeft>().Single();
        var countMeta = analysis.GetConversionMetadata(shiftNode.RightHandValue);
        await Assert.That(countMeta).IsNotNull();
        await Assert.That(countMeta!.IsImplicit).IsTrue();
        await Assert.That(countMeta.SourceType.FullName).IsEqualTo("System.Byte");
        await Assert.That(countMeta.TargetType.FullName).IsEqualTo("System.Int32");
    }

    [Test]
    public async Task Coalesce_Foreach_ParamsAndDefaults_RecordImplicitConversions() {
        const string source = """
            public class Params {
                public Params() { }
                public long Take(params long[] xs) => xs[0];
            }
            public class P {
                public P() { }
                public long Coalesce(long? l) => l ?? 1;
                public long Loop(int[] values) {
                    long sum = 0;
                    foreach (long value in values) sum += value;
                    return sum;
                }
                public long Expanded() {
                    var p = new Params();
                    return p.Take(1, 2);
                }
                public long Default(long x = 1) => x;
            }
            """;
        var (unit, analysis) = Analyze(source);
        var coalesce = Walk(Method(unit, "Coalesce")).OfType<Coalesce>().Single();
        var coalesceMeta = analysis.GetConversionMetadata(coalesce.RightHandValue);
        await Assert.That(coalesceMeta).IsNotNull();
        await Assert.That(coalesceMeta!.IsImplicit).IsTrue();
        await Assert.That(coalesceMeta.SourceType.FullName).IsEqualTo("System.Int32");
        await Assert.That(coalesceMeta.TargetType.FullName).IsEqualTo("System.Int64");

        var loop = Walk(Method(unit, "Loop")).OfType<ForEachLoop>().Single();
        var loopMeta = analysis.GetConversionMetadata(loop);
        await Assert.That(loopMeta).IsNotNull();
        await Assert.That(loopMeta!.IsImplicit).IsTrue();
        await Assert.That(loopMeta.SourceType.FullName).IsEqualTo("System.Int32");
        await Assert.That(loopMeta.TargetType.FullName).IsEqualTo("System.Int64");

        var expanded = Walk(Method(unit, "Expanded")).OfType<Invoke>().Single(i => i.Delegate is Member m && m.MemberName == "Take");
        await Assert.That(expanded.Arguments.Count).IsEqualTo(2);
        foreach (var argument in expanded.Arguments) {
            var meta = analysis.GetConversionMetadata(argument);
            await Assert.That(meta).IsNotNull();
            await Assert.That(meta!.IsImplicit).IsTrue();
            await Assert.That(meta.SourceType.FullName).IsEqualTo("System.Int32");
            await Assert.That(meta.TargetType.FullName).IsEqualTo("System.Int64");
        }

        var defaulted = Method(unit, "Default").Parameters!.Single();
        var defaultMeta = analysis.GetConversionMetadata(defaulted);
        await Assert.That(defaultMeta).IsNotNull();
        await Assert.That(defaultMeta!.IsImplicit).IsTrue();
        await Assert.That(defaultMeta.SourceType.FullName).IsEqualTo("System.Int32");
        await Assert.That(defaultMeta.TargetType.FullName).IsEqualTo("System.Int64");
    }

    [Test]
    public async Task IndexerAndWithAssignments_RecordImplicitConversions() {
        const string source = """
            using System.Collections.Generic;
            public record Line(long X);
            public class P {
                public P() { }
                public long Index() {
                    var xs = new List<byte>();
                    byte i = 0;
                    return xs[i];
                }
                public long With() {
                    var line = new Line(1);
                    var copy = line with { X = 2 };
                    return copy.X;
                }
            }
            """;
        var (unit, analysis) = Analyze(source);
        var index = Walk(Method(unit, "Index")).OfType<IndexAccess>().Single();
        var indexMeta = analysis.GetConversionMetadata(index.Arguments[0]);
        await Assert.That(indexMeta).IsNotNull();
        await Assert.That(indexMeta!.IsImplicit).IsTrue();
        await Assert.That(indexMeta.SourceType.FullName).IsEqualTo("System.Byte");
        await Assert.That(indexMeta.TargetType.FullName).IsEqualTo("System.Int32");

        var with = Walk(Method(unit, "With")).OfType<WithExpression>().Single();
        var withMeta = analysis.GetConversionMetadata(with.Assignments[0].Value);
        await Assert.That(withMeta).IsNotNull();
        await Assert.That(withMeta!.IsImplicit).IsTrue();
        await Assert.That(withMeta.SourceType.FullName).IsEqualTo("System.Int32");
        await Assert.That(withMeta.TargetType.FullName).IsEqualTo("System.Int64");
    }

    [Test]
    public async Task SwitchArm_RecordsImplicitCommonTypeConversion() {
        var arm = new Constant(2);
        var switchNode = new SwitchStatement(
            new Constant(1L),
            [new SwitchCase(new Constant(1L), arm)],
            new Constant(3L));
        var root = new Block([new Return(switchNode)]);
        var analysis = CSharpInterpreter.Analyze(root);
        await Assert.That(analysis.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray()).IsEmpty();
        var meta = analysis.GetConversionMetadata(arm);
        await Assert.That(meta).IsNotNull();
        await Assert.That(meta!.IsImplicit).IsTrue();
        await Assert.That(meta.SourceType.FullName).IsEqualTo("System.Int32");
        await Assert.That(meta.TargetType.FullName).IsEqualTo("System.Int64");
    }


    [Test]
    [Arguments("public int M(decimal m) { var i = (int)m; return i; }", false, "op_Explicit")]
    [Arguments("public decimal M(int i) { decimal m = 0m; m = i; return m; }", true, "op_Implicit")]
    public async Task DeclaredConversion_RewrittenToInvoke_StillRecordsDeclared(string member, bool isImplicit, string method) {
        var (_, analysis) = Analyze("public class P { public P() { } " + member + " }");
        var declared = analysis.GetConversions().Where(c => c.Kind == ConversionKind.Declared).ToArray();
        await Assert.That(declared).HasSingleItem();
        await Assert.That(declared[0].IsImplicit).IsEqualTo(isImplicit);
        await Assert.That(declared[0].Method!.Name).IsEqualTo(method);
    }

    [Test]
    public async Task NullLiteral_ToReferenceType_RecordsImplicitConversion() {
        const string source = """
            public class P {
                public P() { }
                public string? Field = null;
                public string? Prop { get; set; }
                public void Take(object? s) { }
                public string? Return() => null;
                public void Run() { this.Prop = null; this.Take(null); }
            }
            """;
        var (_, analysis) = Analyze(source);
        await Assert.That(analysis.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray()).IsEmpty();
        var conversions = analysis.GetConversions()
            .Where(static c => c.SourceType.FullName == "null")
            .ToArray();
        await Assert.That(conversions.Length).IsEqualTo(4);
        await Assert.That(conversions.Count(static c => c.TargetType.FullName == "System.String")).IsEqualTo(3);
        await Assert.That(conversions.Count(static c => c.TargetType.FullName == "System.Object")).IsEqualTo(1);
        await Assert.That(conversions.All(static c => c.IsImplicit
            && c.Kind is ConversionKind.ReferenceOrBoxing
            && c.Category == "csharp.null"
            && c.Traits is ConversionTraits.None)).IsTrue();
    }

    [Test]
    public async Task NullLiteral_ToValueTypeTarget_RecordsNoConversion() {
        const string source = """
            public class P {
                public P() { }
                public int M() { int x = null; return x; }
            }
            """;
        var (_, analysis) = Analyze(source);
        await Assert.That(analysis.GetConversions().Where(static c => c.SourceType.FullName == "null").ToArray()).IsEmpty();
        var rule = CSharpTypeSystem.Shared.Rule<INullLiteralConversionRules>();
        await Assert.That(rule).IsNotNull();
        var stringType = CSharpTypeSystem.Shared.Resolve("System.String")!;
        var intType = CSharpTypeSystem.Shared.Resolve("System.Int32")!;
        await Assert.That(rule!.NullLiteralConversion(stringType)).IsEqualTo(ConversionKind.ReferenceOrBoxing);
        var nullableInt = ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(typeof(int?));
        await Assert.That(rule.NullLiteralConversion(nullableInt)).IsEqualTo(ConversionKind.BuiltIn);
        await Assert.That(rule.NullLiteralConversion(intType)).IsNull();
    }

    [Test]
    public async Task NullLiteral_ToNullableTarget_RecordsImplicitConversion() {
        const string source = """
            public class P {
                public P() { }
                public int? Field = null;
                public int? Return() => null;
            }
            """;
        var (_, analysis) = Analyze(source);
        await Assert.That(analysis.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray()).IsEmpty();
        var conversions = analysis.GetConversions()
            .Where(static c => c.SourceType.FullName == "null")
            .ToArray();
        await Assert.That(conversions.Length).IsEqualTo(2);
        await Assert.That(conversions.All(static c => c.IsImplicit
            && c.Kind is ConversionKind.BuiltIn
            && c.TargetType.FullName.Contains("Nullable")
            && c.Category == "csharp.null"
            && c.Traits is ConversionTraits.None)).IsTrue();
    }

    [Test]
    public async Task ConstantNonNegativeInt_ToUIntPtrAndNullable_RecordsNumericConstantConversions() {
        const string source = """
            public class P {
                public P() { }
                public System.UIntPtr Direct() => 5;
                public System.UIntPtr? Nullable() => 5;
            }
            """;
        var (_, analysis) = Analyze(source);
        await Assert.That(analysis.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray()).IsEmpty();
        var conversions = analysis.GetConversions()
            .Where(static c => c.SourceType.FullName == "System.Int32" && c.TargetType.FullName.Contains("UIntPtr"))
            .ToArray();
        await Assert.That(conversions.Length).IsEqualTo(2);

        var direct = conversions.Single(static c => c.TargetType.FullName == "System.UIntPtr");
        await Assert.That(direct.IsImplicit).IsTrue();
        await Assert.That(direct.Kind).IsEqualTo(ConversionKind.Numeric);
        await Assert.That(direct.InnerKind).IsEqualTo(ConversionKind.None);
        await Assert.That(direct.Method).IsNull();
        await Assert.That(direct.Category).IsEqualTo("csharp.numeric.constant");
        await Assert.That(direct.Traits).IsEqualTo(ConversionTraits.None);

        var nullable = conversions.Single(static c => c.TargetType.FullName.Contains("Nullable"));
        await Assert.That(nullable.IsImplicit).IsTrue();
        await Assert.That(nullable.Kind).IsEqualTo(ConversionKind.NullableLifted);
        await Assert.That(nullable.InnerKind).IsEqualTo(ConversionKind.Numeric);
        await Assert.That(nullable.Method).IsNull();
        await Assert.That(nullable.Category).IsEqualTo("csharp.nullable.lifted");
        await Assert.That(nullable.Traits).IsEqualTo(ConversionTraits.None);
    }

    [Test]
    [Arguments("public class P { public P() { } public System.UIntPtr M() { System.UIntPtr n = -1; return n; } }")]
    [Arguments("public class P { public P() { } public System.UIntPtr? M() { System.UIntPtr? n = -1; return n; } }")]
    public async Task ConstantNegativeInt_ToUIntPtrAndNullable_IsRejected(string source) {
        var (_, analysis) = Analyze(source);
        await Assert.That(analysis.Diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error)).IsTrue();
    }

    [Test]
    public async Task ConstantCastToNullable_RecordsInnerAndLift_WhileImplicitStaysOneFact() {
        const string source = """
            public class P {
                public P() { }
                public byte? Cast() => (byte?)5;
                public byte? Implicit() => 5;
                public byte? Variable(int x) => (byte?)x;
                public int? Identity() => (int?)5;
            }
            """;
        var (unit, analysis) = Analyze(source);
        await Assert.That(analysis.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray()).IsEmpty();

        var cast = Walk(Method(unit, "Cast")).OfType<TypeCast>().Single();
        var castFacts = analysis.GetConversions().Where(c => ReferenceEquals(c.Node, cast)).ToArray();
        await Assert.That(castFacts.Length).IsEqualTo(2);
        var inner = castFacts.Single(static c => c.SourceType.FullName == "System.Int32");
        await Assert.That(inner.TargetType.FullName).IsEqualTo("System.Byte");
        await Assert.That(inner.IsImplicit).IsTrue();
        await Assert.That(inner.Kind).IsEqualTo(ConversionKind.Numeric);
        await Assert.That(inner.InnerKind).IsEqualTo(ConversionKind.None);
        await Assert.That(inner.Method).IsNull();
        await Assert.That(inner.Constant).IsEqualTo(5);
        await Assert.That(inner.Category).IsEqualTo("csharp.numeric.constant");
        await Assert.That(inner.Traits).IsEqualTo(ConversionTraits.None);
        await Assert.That(inner.Span).IsEqualTo(cast.Location);

        var outer = castFacts.Single(static c => c.TargetType.FullName.Contains("Nullable"));
        await Assert.That(outer.SourceType.FullName).IsEqualTo("System.Byte");
        await Assert.That(outer.IsImplicit).IsFalse();
        await Assert.That(outer.Kind).IsEqualTo(ConversionKind.NullableLift);
        await Assert.That(outer.InnerKind).IsEqualTo(ConversionKind.None);
        await Assert.That(outer.Method).IsNull();
        await Assert.That(outer.Constant).IsNull();
        await Assert.That(outer.Category).IsEqualTo("csharp.nullable.lift");
        await Assert.That(outer.Traits).IsEqualTo(ConversionTraits.None);
        await Assert.That(outer.Span).IsEqualTo(cast.Location);

        var implicitMethodNodes = Walk(Method(unit, "Implicit")).ToHashSet(System.Collections.Generic.ReferenceEqualityComparer.Instance);
        var implicitReturn = analysis.GetConversions().Single(c => implicitMethodNodes.Contains(c.Node));
        await Assert.That(implicitReturn.SourceType.FullName).IsEqualTo("System.Int32");
        await Assert.That(implicitReturn.TargetType.FullName).Contains("Nullable");
        await Assert.That(implicitReturn.IsImplicit).IsTrue();
        await Assert.That(implicitReturn.Kind).IsEqualTo(ConversionKind.NullableLifted);
        await Assert.That(implicitReturn.InnerKind).IsEqualTo(ConversionKind.Numeric);
        await Assert.That(implicitReturn.Category).IsEqualTo("csharp.nullable.lifted");
        await Assert.That(implicitReturn.Traits).IsEqualTo(ConversionTraits.None);

        var variable = Walk(Method(unit, "Variable")).OfType<TypeCast>().Single();
        var variableFacts = analysis.GetConversions().Where(c => ReferenceEquals(c.Node, variable)).ToArray();
        await Assert.That(variableFacts.Length).IsEqualTo(1);
        await Assert.That(variableFacts[0].Kind).IsEqualTo(ConversionKind.NullableLifted);
        await Assert.That(variableFacts[0].InnerKind).IsEqualTo(ConversionKind.Numeric);
        await Assert.That(variableFacts[0].IsImplicit).IsFalse();

        var identity = Walk(Method(unit, "Identity")).OfType<TypeCast>().Single();
        var identityFacts = analysis.GetConversions().Where(c => ReferenceEquals(c.Node, identity)).ToArray();
        await Assert.That(identityFacts.Length).IsEqualTo(1);
        await Assert.That(identityFacts[0].Kind).IsEqualTo(ConversionKind.NullableLift);
        await Assert.That(identityFacts[0].IsImplicit).IsFalse();
    }

    [Test]
    [Arguments("System.UIntPtr?", "(-1)")]
    [Arguments("System.IntPtr?", "3000000000")]
    public async Task ConstantCastToNullable_OutOfRange_RecordsOnlyTheNullableCast(string target, string constant) {
        var source = $"public class P {{ public P() {{ }} public {target} M() => ({target}){constant}; }}";
        var analysis = CSharpInterpreter.Analyze(CSharpScript.ReadUnit(source));
        var facts = analysis.GetConversions().Where(static conversion => conversion.Kind is not ConversionKind.Identity).ToArray();
        await Assert.That(facts.Length).IsEqualTo(1);
        await Assert.That(facts[0].IsExplicit).IsTrue();
        await Assert.That(facts[0].Kind).IsEqualTo(ConversionKind.NullableLifted);
    }


    [Test]
    public async Task SwitchExpression_TargetTypedConstantArms_AreConstantNotLossy() {
        const string source = """
            public class P {
                public P() { }
                public short M(bool b) => b switch { true => 0, false => 1 };
            }
            """;
        var (unit, analysis) = Analyze(source);
        await Assert.That(analysis.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray()).IsEmpty();
        var method = Method(unit, "M");
        var switchExpression = Walk(method).OfType<SwitchExpression>().Single();
        var armMetas = switchExpression.Arms
            .Select(arm => analysis.GetConversionMetadata(arm.Value))
            .ToArray();
        await Assert.That(armMetas.All(static meta => meta is not null)).IsTrue();
        foreach (var meta in armMetas) {
            await Assert.That(meta!.IsImplicit).IsTrue();
            await Assert.That(meta.Kind).IsEqualTo(ConversionKind.Numeric);
            await Assert.That(meta.SourceType.FullName).IsEqualTo("System.Int32");
            await Assert.That(meta.TargetType.FullName).IsEqualTo("System.Int16");
            await Assert.That(meta.Category).IsEqualTo("csharp.numeric.constant");
            await Assert.That(meta.Traits).IsEqualTo(ConversionTraits.None);
        }
        await Assert.That(analysis.GetConversions().Any(static c => c.Traits.HasFlag(ConversionTraits.Lossy))).IsFalse();
    }

    [Test]
    public async Task CompoundAssignment_InRangeSmallIntegralBitwise_IsRangePreserving() {
        const string source = """
            public class P {
                public P() { }
                public byte N(byte a, byte b) { a ^= b; return a; }
            }
            """;
        var (unit, analysis) = Analyze(source);
        await Assert.That(analysis.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray()).IsEmpty();
        var method = Method(unit, "N");
        var assignment = Walk(method).OfType<Assignment>().Single(static a => a.IsCompound);
        var meta = analysis.GetConversionMetadata(assignment);
        await Assert.That(meta).IsNotNull();
        await Assert.That(meta!.IsImplicit).IsTrue();
        await Assert.That(meta.SourceType.FullName).IsEqualTo("System.Int32");
        await Assert.That(meta.TargetType.FullName).IsEqualTo("System.Byte");
        await Assert.That(meta.Category).IsEqualTo("csharp.numeric.explicit");
        await Assert.That(meta.Traits).IsEqualTo(ConversionTraits.None);
        await Assert.That(meta.RangePreserving).IsTrue();
    }

    [Test]
    public async Task CompoundAssignment_TrulyLossyResult_StaysLossy() {
        const string source = """
            public class P {
                public P() { }
                public byte N(byte a) { a += 1; return a; }
            }
            """;
        var (unit, analysis) = Analyze(source);
        await Assert.That(analysis.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray()).IsEmpty();
        var method = Method(unit, "N");
        var assignment = Walk(method).OfType<Assignment>().Single(static a => a.IsCompound);
        var meta = analysis.GetConversionMetadata(assignment);
        await Assert.That(meta).IsNotNull();
        await Assert.That(meta!.Category).IsEqualTo("csharp.numeric.explicit");
        await Assert.That(meta.Traits).IsEqualTo(ConversionTraits.Lossy);
        await Assert.That(meta.RangePreserving).IsFalse();
    }
}
