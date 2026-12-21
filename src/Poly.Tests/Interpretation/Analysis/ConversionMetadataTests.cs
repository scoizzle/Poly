using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;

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
                double d = x;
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

        var declaration = body.Nodes.OfType<Assignment>()
            .Single(a => a.Destination is Variable v && v.Name == "d");
        var declarationCast = (TypeCast)declaration.Value;
        var declarationMeta = analysis.GetConversionMetadata(declarationCast);
        await Assert.That(declarationMeta).IsNotNull();
        await Assert.That(declarationMeta!.IsImplicit).IsTrue();
        await Assert.That(declarationMeta.Kind).IsEqualTo(ConversionKind.Numeric);
        await Assert.That(declarationMeta.SourceType.FullName).IsEqualTo("System.Int32");
        await Assert.That(declarationMeta.TargetType.FullName).IsEqualTo("System.Double");
        await Assert.That(declarationMeta.Span).IsNotNull();

        var memberAssignment = body.Nodes.OfType<Assignment>()
            .Single(a => a.Destination is Member m && m.MemberName == "D");
        var memberMeta = analysis.GetConversionMetadata(memberAssignment);
        await Assert.That(memberMeta).IsNotNull();
        await Assert.That(memberMeta!.IsImplicit).IsTrue();
        await Assert.That(memberMeta.Kind).IsEqualTo(ConversionKind.Numeric);
        await Assert.That(memberMeta.Span).IsNotNull();

        var takeDeclaration = body.Nodes.OfType<Assignment>()
            .Single(a => a.Destination is Variable v && v.Name == "r");
        var takeInvoke = (Invoke)((TypeCast)takeDeclaration.Value).Operand;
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

}
