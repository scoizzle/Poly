using System.Collections.Concurrent;

using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Libraries.Temporal;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;

using Action = Poly.DomainModeling.Ontology.Action;
using Duration = Poly.DomainModeling.Libraries.Temporal.Duration;

namespace Poly.Tests.DomainModeling.Parsing;

/// <summary>
/// Slice 9 B1: DSL/temporal session state is fixed at build time and a built session is read-only.
/// </summary>
public sealed class DslSessionStateTests {
    [Test]
    public async Task SharedBuiltSession_ConcurrentPrintAndParse_IsThreadSafe() {
        const int Threads = 8;
        const int Rounds = 64;
        var failures = new ConcurrentQueue<string>();

        for (var round = 0; round < Rounds; round++) {
            var session = DomainSession.ForSource(
                DslFrontEnd.Instance, "domain T\n", LibraryCatalog.ProductAuthoring, TestCatalogs.Core);
            using var barrier = new Barrier(Threads);
            var workers = Enumerable.Range(0, Threads).Select(worker =>
                Task.Factory.StartNew(() => {
                    barrier.SignalAndWait();
                    for (var iteration = 0; iteration < 4; iteration++) {
                        try {
                            var printer = new DomainDslPrinter(session);
                            var now = printer.PrintExpressionText(new Now());
                            if (now != "Now")
                                failures.Enqueue($"{round}/{worker}/{iteration}: Now printed '{now}'");

                            var date = new DateOperation(
                                new Now(), DomainExpression.Literal(-12L), DateOperationKind.AddDays);
                            var dateText = printer.PrintExpressionText(date);
                            if (dateText != "Now - 12 Days")
                                failures.Enqueue($"{round}/{worker}/{iteration}: DateOperation printed '{dateText}'");

                            var parsed = DslExpressionFragment.Resolve(
                                DslExpressionFragment.ParseExpressionFragment("Now - 12 Days"), session);
                            if (parsed is not DateOperation)
                                failures.Enqueue($"{round}/{worker}/{iteration}: parsed '{parsed.GetType().Name}'");

                            var changes = new PolyDslParser(
                                "domain D\nX: entity { Due: Date default(Now - 3 Days) }", session).Parse();
                            if (changes.Count == 0)
                                failures.Enqueue($"{round}/{worker}/{iteration}: no changes parsed");
                        }
                        catch (Exception ex) {
                            failures.Enqueue($"{round}/{worker}/{iteration}: {ex.GetType().Name}: {ex.Message}");
                        }
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
            await Task.WhenAll(workers);
            if (!failures.IsEmpty)
                break;
        }

        await Assert.That(string.Join("\n", failures.Take(20))).IsEqualTo("")
            .Because($"{failures.Count} concurrent DSL session failures: {string.Join("; ", failures.Take(5))}");
    }

    private sealed class BeforeTemporalLibrary : IDomainLibrary {
        public string Id => "before-temporal";

        public void Register(SessionBuilder builder) {
            builder.ExpressionForms.RegisterPrintMapping(new MagicPrintMapping());
        }
    }

    private sealed record MagicExpression : DomainExpression {
        public sealed override IEnumerable<Poly.AbstractSyntax.Node> Children => [];
    }

    private sealed class MagicPrintMapping : IExpressionPrintMapping {
        public Type ExpressionType => typeof(MagicExpression);

        public bool TryMap(DomainExpression expression, out PrintMapping mapping) {
            if (expression is MagicExpression) {
                mapping = new PrintMapping("expr-primary", "ident", Fill: ctx => ctx.Emit("MAGIC"));
                return true;
            }
            mapping = default;
            return false;
        }
    }

    [Test]
    public async Task LibraryBeforeExplicitTemporal_KeepsCustomAndTemporalDslForms() {
        // The custom library loads before explicit temporal and registers a DSL print form during Register.
        var catalog = new LibraryCatalog()
            .With(new BeforeTemporalLibrary())
            .With(new TemporalLibrary())
            .WithTargetTypeSystem(CSharpTypeSystem.Shared);
        var session = DomainSession.ForExtensions(["before-temporal", LibraryCatalog.TemporalId], catalog);

        var printer = new DomainDslPrinter(session);
        await Assert.That(printer.PrintTestExpression(new MagicExpression())).IsEqualTo("MAGIC");
        await Assert.That(printer.PrintTestExpression(new Now())).IsEqualTo("Now");
        await Assert.That(printer.PrintTestExpression(new Today())).IsEqualTo("Today");
        await Assert.That(printer.PrintTestExpression(new Duration(3, DurationUnit.Days))).IsEqualTo("3 Days");
        await Assert.That(printer.PrintTestExpression(new DateOperation(
                new Now(), DomainExpression.Literal(-12L), DateOperationKind.AddDays)))
            .IsEqualTo("Now - 12 Days");

        var resolved = DslExpressionFragment.Resolve(
            DslExpressionFragment.ParseExpressionFragment("Now - 12 Days"), session);
        await Assert.That(resolved).IsTypeOf<DateOperation>();
    }

    private sealed class ProbeAnnotationSyntax : IAnnotationSyntax {
        public string Keyword => "probe";

        public bool TryPrint(Facet facet, out string text) {
            text = null!;
            return false;
        }
    }

    [Test]
    public async Task BuiltSessionRegistries_AreReadOnly() {
        var session = DomainSession.ForSource(
            DslFrontEnd.Instance, "domain T\n", LibraryCatalog.ProductLanguage, TestCatalogs.Core);
        await Assert.That(session.ExpressionForms.IsReadOnly).IsTrue();
        await Assert.That(session.Annotations.IsReadOnly).IsTrue();
        await Assert.That(() => session.ExpressionForms.RegisterFold(
                "probe", _ => DomainExpression.Literal(1L)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => session.ExpressionForms.RegisterIdent("Probe", () => DomainExpression.Literal(1L)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => session.Annotations.Register(new ProbeAnnotationSyntax()))
            .Throws<InvalidOperationException>();
        await Assert.That(() => session.Annotations.RegisterGrammarContributor(_ => { }))
            .Throws<InvalidOperationException>();
    }
}
