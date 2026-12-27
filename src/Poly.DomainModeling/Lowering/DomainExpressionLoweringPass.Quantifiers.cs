using Poly.DomainModeling.Analysis;
using Poly.Interpretation;
using Poly.DomainModeling.Ontology;

using SN = Poly.AbstractSyntax.Nodes;
using Poly.AbstractSyntax.Nodes;
using Poly.AbstractSyntax;
using Poly.DomainModeling.Meaning;

namespace Poly.DomainModeling.Lowering;

// Quantifiers: any, all, none, count and sum over a relationship collection.

public sealed partial class DomainExpressionLoweringPass {
    // Filtered any/all/none/count: a foreach over the navigation collection
    // (the same Member(subject, PascalCase(rel)) that ForEachInvoke loops over).
    // The quantifier's statements are the init + loop; its value is the result variable
    // (or sawItem && result for all, so an empty collection is false).
    // Bare `count Rel` is the collection's Count.
    protected override LoweredExpression AnyExpr(AnyExpr a) =>
        LowerFilteredQuantifier(a.RelationshipName, a.Body, QuantifierKind.Any);

    protected override LoweredExpression AllExpr(AllExpr a) =>
        LowerFilteredQuantifier(a.RelationshipName, a.Body, QuantifierKind.All);

    protected override LoweredExpression NoneExpr(NoneExpr n) =>
        LowerFilteredQuantifier(n.RelationshipName, n.Body, QuantifierKind.None);

    protected override LoweredExpression CountExpr(CountExpr c) {
        if (c.Body is null) {
            if (_context.QuantifierHelpers is { } helpers && _currentSubject is ThisReference) {
                var relationshipName = c.RelationshipName;
                var name = helpers.GetOrAdd("Count", relationshipName, "\0bare", helperName =>
                    new MethodDefinitionNode(
                        helperName,
                        TypeReference.To(typeof(int)),
                        Body: new Block([
                            RequireCollection(relationshipName),
                            new Return(new Member(
                                new Member(new ThisReference(), ResolveNavName(relationshipName)), "Count")),
                        ]),
                        AccessModifier: Poly.Introspection.AccessModifier.Private));
                if (_quantifierLocals is { } cache) {
                    if (cache.TryGetValue(name, out var cached))
                        return LoweredExpression.Of(cached);
                    var countValue = _names.Next("count");
                    cache[name] = countValue;
                    return new LoweredExpression(
                        [new Assignment(countValue, new Invoke(new Member(new ThisReference(), name)))],
                        [countValue],
                        countValue);
                }
                return LoweredExpression.Of(new Invoke(new Member(new ThisReference(), name)));
            }
            return new LoweredExpression(
                [RequireCollection(c.RelationshipName)],
                [],
                new Member(new Member(_currentSubject, ResolveNavName(c.RelationshipName)), "Count"));
        }
        return LowerFilteredQuantifier(c.RelationshipName, c.Body, QuantifierKind.Count);
    }

    protected override LoweredExpression SumExpr(SumExpr s) {
        var collection = new Member(_currentSubject, ResolveNavName(s.RelationshipName));
        var item = _names.Next("item");
        var result = _names.Next("result");
        return new LoweredExpression(
            [
                RequireCollection(s.RelationshipName),
                new Assignment(result, new Constant(SumSeed(s))),
                new ForEachLoop(item, collection,
                    new Block([
                        new Assignment(result, new SN.Add(result, new Member(item, s.PropertyName))),
                    ])),
            ],
            [result],
            result);
    }

    /// <summary>Records that the evaluation read this collection on the subject (with the count it saw), so the
    /// generated DbContext can fail closed at save when the navigation was not loaded instead of letting the guard
    /// pass vacuously (#1580).</summary>
    private Node RequireCollection(string relationshipName) {
        var navigation = ResolveNavName(relationshipName);
        return new Invoke(
            new Member(new TypeReference("Poly.Runtime.ActionScope"), "RequireCollection"),
            _currentSubject,
            new Constant(navigation),
            new Member(new Member(_currentSubject, navigation), "Count"));
    }

    /// <summary>
    /// The accumulator's zero in the sum's own type (#510): <see cref="DomainTypeModel.SumResult"/> over the
    /// session's type maps, the type analysis gives the sum. A property the model cannot type keeps <c>0L</c>;
    /// analysis reports a non-numeric sum.
    /// </summary>
    private object SumSeed(SumExpr sum) {
        var target = ResolveRelationshipTarget(sum.RelationshipName);
        var property = _domain.Types.OfType<Entity>()
            .FirstOrDefault(e => string.Equals(e.Name, target, StringComparison.Ordinal))?
            .Properties.FirstOrDefault(p => string.Equals(p.Name, sum.PropertyName, StringComparison.Ordinal));
        if (property is null) return 0L;
        var model = new DomainTypeModel(_domain, RuntimeAnalysisCache.Session(_domain).TypeMaps, RuntimeAnalysisCache.Session(_domain).TargetTypeSystem);
        return model.KindOf(model.SumResult(model.OfProperty(property))) switch {
            NumericKind.Decimal => 0m,
            NumericKind.Float64 => 0.0,
            _ => 0L,
        };
    }

    private enum QuantifierKind { Any, All, None, Count }

    /// <summary>
    /// One quantifier: <c>result = init; foreach (var itemN in collection) { body; if (...) }</c>,
    /// value is <c>result</c>.
    /// <list type="bullet">
    /// <item><c>any</c>: true at the first match; false when nothing matches or there are no items.</item>
    /// <item><c>all</c>: false at the first miss; also false when there are no items (via sawItem).</item>
    /// <item><c>none</c>: false at the first match; true otherwise.</item>
    /// <item><c>count … where</c>: the number of matching items.</item>
    /// </list>
    /// </summary>
    private LoweredExpression LowerFilteredQuantifier(
        string relationshipName, DomainExpression body, QuantifierKind kind) {
        var collection = new Member(_currentSubject, ResolveNavName(relationshipName));
        var item = _names.Next("item");
        var bodyLowered = LowerQuantifierBody(relationshipName, body, item);

        var result = _names.Next(kind switch {
            QuantifierKind.Any => "any",
            QuantifierKind.All => "all",
            QuantifierKind.None => "none",
            _ => "count",
        });
        Node initial = kind switch {
            QuantifierKind.Any => new Constant(false),
            QuantifierKind.All => new Constant(true),
            QuantifierKind.None => new Constant(true),
            _ => new Constant(0L),
        };
        Node onItem = kind switch {
            QuantifierKind.Any => new IfStatement(bodyLowered.Value, new Block([
                new Assignment(result, new Constant(true)), new BreakStatement()])),
            QuantifierKind.All => new IfStatement(new SN.Not(bodyLowered.Value), new Block([
                new Assignment(result, new Constant(false)), new BreakStatement()])),
            QuantifierKind.None => new IfStatement(bodyLowered.Value, new Block([
                new Assignment(result, new Constant(false)), new BreakStatement()])),
            _ => new IfStatement(bodyLowered.Value, new Block([
                new Assignment(result, new SN.Add(result, new Constant(1L)))])),
        };

        if (kind == QuantifierKind.All) {
            // `all` over no items is false, so the loop also records that it saw one.
            var sawItem = _names.Next("sawItem");
            Node[] statements = [
                RequireCollection(relationshipName),
                new Assignment(result, initial),
                new Assignment(sawItem, new Constant(false)),
                new ForEachLoop(item, collection,
                    new Block(
                        [.. bodyLowered.Statements, new Assignment(sawItem, new Constant(true)), onItem],
                        bodyLowered.Variables)),
            ];
            var allValue = new SN.And(sawItem, result);
            return ExtractOrInlineQuantifier(
                statements, [result, sawItem], allValue, TypeReference.To(typeof(bool)), "All", relationshipName,
                ShapeOf(body));
        }

        Node[] loopStatements = [
            RequireCollection(relationshipName),
            new Assignment(result, initial),
            new ForEachLoop(item, collection,
                new Block([.. bodyLowered.Statements, onItem], bodyLowered.Variables)),
        ];
        var countType = kind == QuantifierKind.Count
            ? TypeReference.To(typeof(long))
            : TypeReference.To(typeof(bool));
        var hint = kind switch {
            QuantifierKind.Any => "Any",
            QuantifierKind.None => "None",
            _ => "Count",
        };
        return ExtractOrInlineQuantifier(loopStatements, [result], result, countType, hint, relationshipName, ShapeOf(body));
    }

    private static string ShapeOf(DomainExpression body) => StructuralExpressionPrinter.PrintExpression(body);

    private static bool ContainsReturn(Node node) =>
        node is Return || node.AnyChild(ContainsReturn);

    private static bool ContainsParameter(Node node) =>
        node is Parameter || node.AnyChild(ContainsParameter);

    private LoweredExpression ExtractOrInlineQuantifier(
        IReadOnlyList<Node> statements, IReadOnlyList<Variable> variables, Node value, Node returnType,
        string kind, string relationshipName, string shape) {
        if (_context.QuantifierHelpers is not { } helpers || _currentSubject is not ThisReference
            || statements.Any(ContainsReturn)
            || statements.Any(ContainsParameter) || ContainsParameter(value))
            return new LoweredExpression(statements, variables, value);
        var name = helpers.GetOrAdd(kind, relationshipName, shape, helperName =>
            new MethodDefinitionNode(
                helperName, returnType, Body: new Block([.. statements, new Return(value)], variables),
                AccessModifier: Poly.Introspection.AccessModifier.Private));
        return LoweredExpression.Of(new Invoke(new Member(new ThisReference(), name)));
    }

    /// <summary>
    /// Lowers a quantifier body against the loop's <paramref name="item"/>, using the
    /// related entity's enum properties. Nested quantifiers in the body produce
    /// statements that run inside the outer loop, once per item, and share this
    /// pass's local-name generator so names stay unique.
    /// </summary>
    private LoweredExpression LowerQuantifierBody(
        string relationshipName, DomainExpression body, Variable item) {
        var lowered = LowerAgainstEntity(ResolveRelationshipTarget(relationshipName), body, item, condition: true);
        var targetEntity = EntityOf(ResolveRelationshipTarget(relationshipName));
        if (targetEntity is null)
            return lowered;
        var versions = ConcurrencyDependencyFacts.For(_domain)
            .QuantifierReadVersionStatements(targetEntity, body, item);
        return versions.Count == 0
            ? lowered
            : lowered with { Statements = [.. versions, .. lowered.Statements] };
    }
}