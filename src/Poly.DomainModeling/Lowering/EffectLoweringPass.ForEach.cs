using Poly.AbstractSyntax;
using Poly.DomainModeling.Ontology.Effects;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Lowering;

// ForEachEffect.
public sealed partial class EffectLoweringPass {
    /// <summary>The entity each enclosing <c>for</c> binder iterates, by binder name (read by <c>MayBeAbsent</c>).</summary>
    private IReadOnlyDictionary<string, string>? _binderEntities;

    /// <summary>
    /// Lowers the general <c>for x in Rel [where cond] { effects }</c> (#409) to a fail-fast
    /// <c>foreach</c> over the source's collection navigation, the same loop as the fan-out.
    /// A <c>where</c> that is false skips the record (<c>continue</c>). The body runs once
    /// per remaining record, in storage order; an <c>invoke binder.Action</c> in it targets
    /// the loop variable and returns the caller's failure on the first failing record.
    /// Zero records — an empty collection or a <c>where</c> that matched none — is a no-op.
    /// </summary>
    protected override Node ForEach(ForEachEffect e) {
        var navMember = SnapshotNavigation(
            e.RelationshipName,
            new Member(Subject, DomainModuleLowering.ToPascalCase(e.RelationshipName)));
        var loopVar = _names.Next("target");

        var mergedParams = new Dictionary<string, Node>(StringComparer.Ordinal);
        if (_context.Parameters is not null)
            foreach (var kv in _context.Parameters)
                mergedParams[kv.Key] = kv.Value;
        mergedParams[e.BinderName] = loopVar;
        // The body's source is whatever stage the runtime instance is in at that
        // iteration, not the stage that declared the loop: seed the dynamic (null)
        // cursor, the per-stage exit switch.
        var iteratedEntityName = _entity.Navigations.FirstOrDefault(n =>
                string.Equals(n.Name, e.RelationshipName, StringComparison.Ordinal))?.Target.TypeName;
        Dictionary<string, string>? binderEntityTypes = null;
        if (_context.ParameterEntityTypes is { Count: > 0 } outerEntityTypes)
            binderEntityTypes = new Dictionary<string, string>(outerEntityTypes, StringComparer.Ordinal);
        if (iteratedEntityName is not null) {
            binderEntityTypes ??= new Dictionary<string, string>(StringComparer.Ordinal);
            binderEntityTypes[e.BinderName] = iteratedEntityName;
        }
        var bodyContext = _context with {
            Parameters = mergedParams,
            SourceStageName = null,
            ParameterEntityTypes = binderEntityTypes,
        };

        var binders = new Dictionary<string, Node>(_loopBinders ?? new Dictionary<string, Node>(), StringComparer.Ordinal) {
            [e.BinderName] = loopVar
        };
        // The fresh pass has an empty _exitsInlining: carry the exit-inline flags so a hop in
        // a for inside an exit block does not re-inline that exit without end.
        var bodyPass = new EffectLoweringPass(_entity, bodyContext) {
            _loopBinders = binders,
            _binderEntities = _entity.Navigations.FirstOrDefault(n =>
                    string.Equals(n.Name, e.RelationshipName, StringComparison.Ordinal))?.Target.TypeName is { } iterated
                ? new Dictionary<string, string>(_binderEntities ?? new Dictionary<string, string>(), StringComparer.Ordinal) {
                    [e.BinderName] = iterated
                }
                : _binderEntities,
            _inSourceExitInline = _inSourceExitInline,
            _enclosingHopTarget = _enclosingHopTarget
        };

        var loopBody = new List<Node>();
        var loopLocals = new List<Node>();
        if (e.Where is not null) {
            var where = new DomainExpressionLoweringPass(bodyContext).LowerCondition(e.Where, Subject);
            loopBody.AddRange(where.Statements);
            loopLocals.AddRange(where.Variables);
            loopBody.Add(new IfStatement(
                new Poly.AbstractSyntax.Nodes.Not(where.Value),
                new Block([new ContinueStatement()])));
        }
        foreach (var sub in e.Body) {
            var lowered = bodyPass.RoutePlaced(sub);
            CollectNode(loopBody, loopLocals, lowered);
        }

        // A body that can change stage (a hop, or a self-invoke whose callee hops) leaves the
        // runtime stage unknown once the loop ends: the body's own cursor is a separate pass,
        // so the enclosing cursor is dynamic for the rest of this body too.
        ClearCursorIf(CanChangeStage(e.Body));

        return new Block([
            RequireCollection(e.RelationshipName),
            new ForEachLoop(loopVar, navMember, new Block(loopBody, loopLocals))
        ]);
    }

    /// <summary>Records a collection read that a lowered effect loops over, so an unloaded navigation fails closed
    /// at save instead of iterating an empty in-memory collection (#1580).</summary>
    private Node RequireCollection(string relationshipName) {
        var navigation = DomainModuleLowering.ToPascalCase(relationshipName);
        return new Invoke(
            new Member(new TypeReference("Poly.Runtime.ActionScope"), "RequireCollection"),
            Subject,
            new Constant(navigation),
            new Member(new Member(Subject, navigation), "Count"));
    }

    /// <summary>
    /// Iterates a copy of a collection navigation. The printed C# getter is a cached read-only view
    /// (one allocation per entity), while the loop body may add to the same navigation; materializing
    /// a List here restores the snapshot semantics the getter's former per-access copy provided on
    /// both hosts (#607, #1553).
    /// </summary>
    private Node SnapshotNavigation(string relationshipName, Node navMember) {
        var targetName = _entity.Navigations.FirstOrDefault(n =>
            string.Equals(n.Name, relationshipName, StringComparison.Ordinal))?.Target.TypeName;
        if (targetName is null)
            return navMember;
        return new New(
            new NamedTypeReference("List", TypeArguments: [new NamedTypeReference(targetName)]),
            navMember);
    }
}