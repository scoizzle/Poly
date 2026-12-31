using System.Runtime.CompilerServices;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.Interpretation;

/// <summary>
/// What executing a node can do to the world. Flags, because the axes are independent: a node can
/// read state and throw, or write state and never throw. <see cref="Throws"/> is not a rung above
/// <see cref="Write"/>; it is the other axis.
/// </summary>
[Flags]
public enum NodeEffect {
    /// <summary>No state effect and cannot throw: the node can be deleted.</summary>
    None = 0,
    /// <summary>Reads state, or observes it (a volatile read).</summary>
    Read = 1,
    /// <summary>Writes state: a binding, a member, an element, or control flow that leaves a block.</summary>
    Write = 2,
    /// <summary>Allocates an object or an array.</summary>
    Allocate = 4,
    /// <summary>Reaches code the analysis cannot see: a call, an await, a throw, a suspension.</summary>
    External = 8,
    /// <summary>Can throw, so its execution is observable even when it changes nothing.</summary>
    Throws = 16,
}

/// <summary>The producers that answer "what does this node mean".</summary>
[Flags]
public enum Producers {
    None = 0,
    Vm = 1,
    Writer = 2,
    Reader = 4,
    Mermaid = 8,
    WriterExpanded = 16,
}

/// <summary>
/// One row of <see cref="NodeFacts"/>: the kind's name, the producers that honour it, whether the
/// kind can throw at run time, and — when the VM rejects the kind on purpose — the message the
/// rejection carries.
/// </summary>
public sealed record NodeFact(string Label, Producers Producers, NodeEffect Effects, string? RejectReason = null);

/// <summary>
/// The one table of per-kind facts: which producer honours the kind, and whether executing it can
/// throw. Data plus a totality test; it carries no behaviour.
/// <para>
/// <c>Vm</c> means the kind executes; <c>Writer</c> means the writer prints it and the printed
/// text re-reads to the same kind; <c>WriterExpanded</c> means the writer prints it as an
/// equivalent C# form that re-reads as a different, executable kind (meaning preserved, kind not);
/// <c>Reader</c> means the reader produces it from C# text; <c>Mermaid</c> means it renders with its
/// own label and keeps every child. <c>None</c> means no producer honours the kind, and
/// <see cref="NodeFact.RejectReason"/> records a deliberate VM rejection and the message it must
/// carry.
/// </para>
/// <para>
/// <see cref="NodeFact.Effects"/> is the kind's intrinsic effect, before any child runs. It is
/// deliberately conservative: an operator carries <see cref="NodeEffect.Throws"/> even where the
/// integer operator wraps, because the same kind reaches the decimal operator or a user-defined one,
/// and the table sees kinds, not operands. The flags are independent — a read can throw, a write
/// cannot — so a consumer asks for the one it needs: <c>HasStateEffect</c> to prune a branch,
/// <c>Throws</c> to decide a catch is reachable, <c>Effects == None</c> to delete a statement.
/// Composition over a subtree is <see cref="Analysis.Semantics.SideEffectAnalysisPass"/>'s job, not
/// this table's, and the table never answers for a replacement.
/// </para>
/// <para>
/// An unknown kind answers <see cref="NodeEffect.Throws"/>, and every row states its effects at the
/// call site: a new kind cannot inherit "no effect" by silence, because that is the answer that lets
/// a consumer delete code.
/// </para>
/// </summary>
public static class NodeFacts {
    private static readonly NodeFact ExtensionNodeFact =
        new(nameof(ExtensionNode), Producers.None, NodeEffect.Throws);

    /// <summary>
    /// Every AST kind's fact row, derived from the exhaustive <see cref="FactFor"/> switch so the
    /// dictionary cannot fall out of step with it. Domain objects are not AST kinds and have no row.
    /// </summary>
    public static IReadOnlyDictionary<Type, NodeFact> All { get; } = BuildAll();

    private static Dictionary<Type, NodeFact> BuildAll() {
        var all = new Dictionary<Type, NodeFact>();
        foreach (var type in typeof(Node).Assembly.GetTypes()) {
            if (type.IsAbstract || !typeof(Node).IsAssignableFrom(type)
                || type.Namespace is null
                || (type.Namespace != "Poly.AbstractSyntax" && !type.Namespace.StartsWith("Poly.AbstractSyntax.", StringComparison.Ordinal)))
                continue;
            all[type] = FactFor((Node)RuntimeHelpers.GetUninitializedObject(type));
        }
        return all;
    }

    /// <summary>
    /// The fact row for <paramref name="node"/>. The switch is exhaustive over the closed
    /// <see cref="Node"/> hierarchy, so a new AST kind without a row does not compile (CS8509).
    /// Domain objects are not AST nodes; they have no row and answer Throws (fail closed).
    /// </summary>
    public static NodeFact FactFor(Node node) {
        ArgumentNullException.ThrowIfNull(node);
        return node switch {
            Add => Fact<Add>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Throws),
            AnonymousObjectCreation => Fact<AnonymousObjectCreation>(Producers.Writer | Producers.Reader, NodeEffect.Allocate),
            And => Inert<And>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid),
            Assignment => Fact<Assignment>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Write),
            Comment => Inert<Comment>(Producers.Vm | Producers.Writer | Producers.Reader),
            AttributeNode => Inert<AttributeNode>(Producers.Writer | Producers.Reader),
            AttributedNode => Inert<AttributedNode>(Producers.None),
            Await => Fact<Await>(Producers.Vm | Producers.Writer | Producers.Reader, NodeEffect.External | NodeEffect.Throws),
            BaseConstructorInvocationNode => Inert<BaseConstructorInvocationNode>(Producers.Writer | Producers.Reader),
            BitwiseAnd => Fact<BitwiseAnd>(Producers.Vm | Producers.Writer | Producers.Reader, NodeEffect.Throws),
            BitwiseNot => Fact<BitwiseNot>(Producers.Vm | Producers.Writer | Producers.Reader, NodeEffect.Throws),
            BitwiseOr => Fact<BitwiseOr>(Producers.Vm | Producers.Writer | Producers.Reader, NodeEffect.Throws),
            BitwiseXor => Fact<BitwiseXor>(Producers.Vm | Producers.Writer | Producers.Reader, NodeEffect.Throws),
            Block => Inert<Block>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid),
            BreakStatement => Fact<BreakStatement>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Write),
            Coalesce => Inert<Coalesce>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid),
            CollectionExpression => Fact<CollectionExpression>(Producers.Vm | Producers.Writer | Producers.Reader, NodeEffect.Allocate | NodeEffect.Throws),
            CollectionTypeReference => Inert<CollectionTypeReference>(Producers.Writer | Producers.Reader),
            CompilationUnitNode => Inert<CompilationUnitNode>(Producers.Writer | Producers.Reader),
            Conditional => Inert<Conditional>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid),
            Constant => Inert<Constant>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid),
            ConstructorDefinitionNode => Inert<ConstructorDefinitionNode>(Producers.Writer | Producers.Reader),
            ContinueStatement => Fact<ContinueStatement>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Write),
            Default => Inert<Default>(Producers.Vm | Producers.Writer | Producers.Reader),
            Divide => Fact<Divide>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Throws),
            DoWhileLoop => Fact<DoWhileLoop>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Write),
            Equal => Fact<Equal>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Throws),
            FieldDefinitionNode => Inert<FieldDefinitionNode>(Producers.Writer | Producers.Reader),
            ExtensionBlockNode => Inert<ExtensionBlockNode>(Producers.Writer | Producers.Reader),
            ForEachLoop => Fact<ForEachLoop>(Producers.Vm | Producers.Writer | Producers.Reader, NodeEffect.Write | NodeEffect.Throws),
            ForLoop => Fact<ForLoop>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Write),
            GotoStatement => Fact<GotoStatement>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Write),
            GreaterThan => Fact<GreaterThan>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Throws),
            GreaterThanOrEqual => Fact<GreaterThanOrEqual>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Throws),
            IfStatement => Fact<IfStatement>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.External),
            IndexAccess => Fact<IndexAccess>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Read | NodeEffect.Throws),
            InterpolatedString => Fact<InterpolatedString>(Producers.Vm | Producers.Writer | Producers.Reader, NodeEffect.Throws),
            Invoke => Fact<Invoke>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.External | NodeEffect.Throws),
            LabelDeclaration => Fact<LabelDeclaration>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Write),
            Lambda => Inert<Lambda>(Producers.Vm | Producers.Writer | Producers.Reader),
            LessThan => Fact<LessThan>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Throws),
            LessThanOrEqual => Fact<LessThanOrEqual>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Throws),
            MapTypeReference => Inert<MapTypeReference>(Producers.Writer | Producers.Reader),
            Member => Fact<Member>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Read | NodeEffect.Throws),
            MethodDefinitionNode => Inert<MethodDefinitionNode>(Producers.Writer | Producers.Reader),
            Modulo => Fact<Modulo>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Throws),
            Multiply => Fact<Multiply>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Throws),
            NamedTypeReference => Inert<NamedTypeReference>(Producers.Writer | Producers.Reader, "Type name is not a VM value; use it as a Member/Invoke/New receiver."),
            New => Fact<New>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Allocate | NodeEffect.Throws),
            TargetTypedNew => Fact<TargetTypedNew>(Producers.Vm | Producers.Writer | Producers.Reader, NodeEffect.Allocate | NodeEffect.Throws),
            NewArray => Fact<NewArray>(Producers.Vm | Producers.Writer | Producers.Reader, NodeEffect.Allocate | NodeEffect.Throws),
            Not => Fact<Not>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Throws),
            NotEqual => Fact<NotEqual>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Throws),
            NullForgiving => Inert<NullForgiving>(Producers.Vm | Producers.Writer | Producers.Reader),
            OptionalTypeReference => Inert<OptionalTypeReference>(Producers.Writer | Producers.Reader),
            Or => Inert<Or>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid),
            Parameter => Inert<Parameter>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid),
            ParameterReference => Inert<ParameterReference>(Producers.None, "ParameterReference is not a VM value; bind a Parameter."),
            PopCount => Inert<PopCount>(Producers.Vm | Producers.WriterExpanded),
            PropertyDefinitionNode => Inert<PropertyDefinitionNode>(Producers.Writer | Producers.Reader),
            PropertyGetterDefinitionNode => Inert<PropertyGetterDefinitionNode>(Producers.Writer | Producers.Reader | Producers.Mermaid),
            PropertyInitializerDefinitionNode => Inert<PropertyInitializerDefinitionNode>(Producers.Writer | Producers.Reader | Producers.Mermaid),
            PropertySetterDefinitionNode => Inert<PropertySetterDefinitionNode>(Producers.Writer | Producers.Reader | Producers.Mermaid),
            ResolvedTypeReference => Inert<ResolvedTypeReference>(Producers.None),
            Return => Fact<Return>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Write),
            ShiftLeft => Fact<ShiftLeft>(Producers.Vm | Producers.Writer | Producers.Reader, NodeEffect.Throws),
            ShiftRight => Fact<ShiftRight>(Producers.Vm | Producers.Writer | Producers.Reader, NodeEffect.Throws),
            StridedSetBits => Fact<StridedSetBits>(Producers.Vm, NodeEffect.Write | NodeEffect.Throws),
            Subtract => Fact<Subtract>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Throws),
            SuspendNode => Fact<SuspendNode>(Producers.Vm, NodeEffect.External),
            SwitchExpression => Fact<SwitchExpression>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.External),
            SwitchStatement => Fact<SwitchStatement>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.External),
            ThisReference => Inert<ThisReference>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid),
            ThrowExpression => Fact<ThrowExpression>(Producers.Vm | Producers.Writer | Producers.Reader, NodeEffect.Throws),
            ThrowStatement => Fact<ThrowStatement>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Throws),
            TryCatchFinally => Inert<TryCatchFinally>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid),
            TypeAs => Inert<TypeAs>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid),
            TypeCast => Fact<TypeCast>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Throws),
            TypeDefinitionNode => Inert<TypeDefinitionNode>(Producers.Writer | Producers.Reader),
            TypeDefinitionReference => Inert<TypeDefinitionReference>(Producers.None, "Type name is not a VM value; use it as a Member/Invoke/New receiver."),
            TypeIs => Inert<TypeIs>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid),
            IsPattern => Fact<IsPattern>(Producers.Vm | Producers.Writer | Producers.Reader, NodeEffect.Throws),
            DiscardPattern => Inert<DiscardPattern>(Producers.Writer | Producers.Reader),
            ConstantPattern => Fact<ConstantPattern>(Producers.Writer | Producers.Reader, NodeEffect.Throws),
            RelationalPattern => Fact<RelationalPattern>(Producers.Writer | Producers.Reader, NodeEffect.Throws),
            TypePattern => Inert<TypePattern>(Producers.Writer | Producers.Reader),
            VarPattern => Inert<VarPattern>(Producers.Writer | Producers.Reader),
            LogicalPattern => Inert<LogicalPattern>(Producers.Writer | Producers.Reader),
            PropertyPattern => Fact<PropertyPattern>(Producers.Writer | Producers.Reader, NodeEffect.Read | NodeEffect.Throws),
            SlicePattern => Inert<SlicePattern>(Producers.Writer | Producers.Reader),
            ListPattern => Fact<ListPattern>(Producers.Writer | Producers.Reader, NodeEffect.Read | NodeEffect.Throws),
            TypeOf => Inert<TypeOf>(Producers.Vm | Producers.Writer | Producers.Reader),
            TypeReference => Inert<TypeReference>(Producers.Writer | Producers.Reader, "Type name is not a VM value; use it as a Member/Invoke/New receiver."),
            UnaryMinus => Fact<UnaryMinus>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Throws),
            UnionTypeReference => Inert<UnionTypeReference>(Producers.None),
            UsingStatement => Fact<UsingStatement>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.External | NodeEffect.Throws),
            Variable => Inert<Variable>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid),
            YieldStatement => Fact<YieldStatement>(Producers.Vm | Producers.Writer | Producers.Reader, NodeEffect.Write),
            WhileLoop => Fact<WhileLoop>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid, NodeEffect.Write),
            WithExpression => Fact<WithExpression>(Producers.Vm | Producers.Writer | Producers.Reader | Producers.Mermaid,
                NodeEffect.Allocate | NodeEffect.Write | NodeEffect.Throws),
            ExtensionNode => ExtensionNodeFact,
        };
    }

    /// <summary>
    /// True when executing <paramref name="node"/> can throw: the node's row says so, or a descendant
    /// does. A descendant walk stops at a <see cref="Lambda"/> or <see cref="TypeDefinitionNode"/>,
    /// because those bodies execute in their own scope. An unknown kind answers true.
    /// <para>
    /// This is the whole answer, not the root's row: <c>Or</c>, <c>Conditional</c>, <c>Coalesce</c> and
    /// a nested <c>Block</c> are inert themselves and can hold a division or a call.
    /// </para>
    /// <para>
    /// It answers for the tree it is given. A node whose replacement the analysis recorded
    /// (<c>SetNodeReplacement</c>) is judged by its own kind and children, not by the replacement, so a
    /// caller that runs after rewriting must ask about the replacement.
    /// </para>
    /// </summary>
    /// <summary>
    /// The kind's intrinsic effects: what executing a node of this kind does before any child runs.
    /// Composition is the analysis pass's job, not this table's. An unknown kind answers
    /// <see cref="NodeEffect.Throws"/>, so a kind nobody classified cannot become deletable code.
    /// </summary>
    public static NodeEffect Effects(Node node) {
        ArgumentNullException.ThrowIfNull(node);
        return FactFor(node).Effects;
    }

    /// <summary>True when the kind can throw; an unknown kind answers true.</summary>
    public static bool Throws(Node node) => (Effects(node) & NodeEffect.Throws) != 0;

    /// <summary>
    /// A kind with an effect. The effects are a required argument: a new kind cannot inherit "no
    /// effect" by silence, because that is the answer that lets a consumer delete code.
    /// </summary>
    private static NodeFact Fact<T>(Producers producers, NodeEffect effects, string? rejectReason = null) where T : Node =>
        new(typeof(T).Name, producers, effects, rejectReason);

    /// <summary>
    /// A kind whose execution cannot throw, so a catch clause over it is unreachable when nothing
    /// else in the try block throws. The claim is explicit because it is the one that lets a consumer
    /// delete code.
    /// </summary>
    private static NodeFact Inert<T>(Producers producers, string? rejectReason = null) where T : Node =>
        new(typeof(T).Name, producers, NodeEffect.None, rejectReason);
}