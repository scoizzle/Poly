using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.Ingestion;

namespace Poly.Tests.Ingestion;

public class RoslynLoweringFailureShapeTests {
    private static RoslynTreeDocument Lower(string source) {
        using var package = new RoslynPackage(("A.cs", source));
        var request = new SourcePackageRequest(
            "Demo", package.Root, package.Documents, references: RoslynPackage.Core);
        var (_, report) = new RoslynCSharpFrontEnd().IngestWithTreeReport(request);
        return report.Documents.Single();
    }

    private static IEnumerable<Node> Descendants(Node node) {
        yield return node;
        foreach (var child in node.Children)
            foreach (var descendant in Descendants(child))
                yield return descendant;
    }

    [Test]
    public async Task Lowering_DistinguishesBareThrowFromThrowNullAndThrowExpression() {
        const string source = """
            class C {
                void Bare() { try { } catch { throw; } }
                void Null() { throw null; }
                void Ex(System.Exception ex) { throw ex; }
                int Conditional(bool b, System.Exception ex) => b ? 1 : throw ex;
            }
            """;
        var lowered = Lower(source);
        var throws = Descendants(lowered.Root).OfType<ThrowStatement>()
            .OrderBy(static node => node.Location!.Value.Line).ToArray();
        await Assert.That(throws.Length).IsEqualTo(3);
        await Assert.That(throws[0].IsRethrow).IsTrue();
        await Assert.That(throws[0].Exception).IsTypeOf<Constant>();
        await Assert.That(throws[1].IsRethrow).IsFalse();
        await Assert.That(throws[2].IsRethrow).IsFalse();
        await Assert.That(Descendants(lowered.Root).OfType<ThrowExpression>().Any()).IsTrue();
    }

    [Test]
    public async Task Lowering_PreservesCatchWhenFilter() {
        const string source = """
            class C {
                int M(int x) {
                    try { return x; }
                    catch (System.Exception ex) when (x > 0) { return 1; }
                }
            }
            """;
        var lowered = Lower(source);
        var clause = Descendants(lowered.Root).OfType<TryCatchFinally>().Single().CatchClauses!.Single();
        await Assert.That(clause.Filter).IsNotNull();
        await Assert.That(clause.Filter!.Location).IsNotNull();
        await Assert.That(clause.Filter).IsTypeOf<GreaterThan>();
        await Assert.That(lowered.Gaps).IsEmpty();
    }

    [Test]
    public async Task Lowering_PreservesAsyncModifierOnLambdaForms() {
        const string source = """
            class C {
                System.Func<System.Threading.Tasks.Task> A = async () => { };
                System.Func<int, System.Threading.Tasks.Task> B = async x => { };
                System.Func<int, System.Threading.Tasks.Task> D = async (x) => { };
                System.Func<int, System.Threading.Tasks.Task> E = async delegate (int x) { };
                System.Func<int, int> F = x => x;
            }
            """;
        var lowered = Lower(source);
        var lambdas = Descendants(lowered.Root).OfType<Lambda>().ToArray();
        await Assert.That(lambdas.Length).IsEqualTo(5);
        await Assert.That(lambdas.Count(static lambda => lambda.IsAsync)).IsEqualTo(4);
        await Assert.That(lambdas.Single(static lambda => !lambda.IsAsync).IsAsync).IsFalse();
    }
}
