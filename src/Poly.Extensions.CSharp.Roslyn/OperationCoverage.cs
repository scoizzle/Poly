using System.Collections.Frozen;

using Microsoft.CodeAnalysis;

namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>
/// Every <see cref="OperationKind"/> the compiler has, as walked or excluded. A walked kind has its conversions read and
/// its children visited. An excluded kind that turns up anyway is a ledger entry, and its children are still visited.
/// </summary>
internal static class OperationCoverage {
    public static FrozenSet<OperationKind> Walked { get; } = FrozenSet.ToFrozenSet([
        OperationKind.Block, OperationKind.VariableDeclarationGroup, OperationKind.Switch, OperationKind.Loop,
        OperationKind.Labeled, OperationKind.Branch, OperationKind.Empty, OperationKind.Return, OperationKind.YieldBreak,
        OperationKind.Lock, OperationKind.Try, OperationKind.Using, OperationKind.YieldReturn,
        OperationKind.ExpressionStatement, OperationKind.LocalFunction, OperationKind.Literal, OperationKind.Conversion,
        OperationKind.Invocation, OperationKind.ArrayElementReference, OperationKind.LocalReference,
        OperationKind.ParameterReference, OperationKind.FieldReference, OperationKind.MethodReference,
        OperationKind.PropertyReference, OperationKind.EventReference, OperationKind.Unary, OperationKind.Binary,
        OperationKind.Conditional, OperationKind.Coalesce, OperationKind.AnonymousFunction, OperationKind.ObjectCreation,
        OperationKind.TypeParameterObjectCreation, OperationKind.ArrayCreation, OperationKind.InstanceReference,
        OperationKind.IsType, OperationKind.Await, OperationKind.SimpleAssignment, OperationKind.CompoundAssignment,
        OperationKind.Parenthesized, OperationKind.EventAssignment, OperationKind.ConditionalAccess,
        OperationKind.ConditionalAccessInstance, OperationKind.InterpolatedString, OperationKind.AnonymousObjectCreation,
        OperationKind.ObjectOrCollectionInitializer, OperationKind.MemberInitializer, OperationKind.NameOf,
        OperationKind.Tuple, OperationKind.DynamicObjectCreation, OperationKind.DynamicMemberReference,
        OperationKind.DynamicInvocation, OperationKind.DynamicIndexerAccess, OperationKind.TranslatedQuery,
        OperationKind.DelegateCreation, OperationKind.DefaultValue, OperationKind.TypeOf, OperationKind.SizeOf,
        OperationKind.AddressOf, OperationKind.IsPattern, OperationKind.Increment, OperationKind.Throw,
        OperationKind.Decrement, OperationKind.DeconstructionAssignment, OperationKind.DeclarationExpression,
        OperationKind.OmittedArgument, OperationKind.FieldInitializer, OperationKind.VariableInitializer,
        OperationKind.PropertyInitializer, OperationKind.ParameterInitializer, OperationKind.ArrayInitializer,
        OperationKind.VariableDeclarator, OperationKind.VariableDeclaration, OperationKind.Argument,
        OperationKind.CatchClause, OperationKind.SwitchCase, OperationKind.CaseClause,
        OperationKind.InterpolatedStringText, OperationKind.Interpolation, OperationKind.ConstantPattern,
        OperationKind.DeclarationPattern, OperationKind.TupleBinary, OperationKind.MethodBody,
        OperationKind.ConstructorBody, OperationKind.Discard, OperationKind.CoalesceAssignment, OperationKind.Range,
        OperationKind.RecursivePattern, OperationKind.DiscardPattern, OperationKind.SwitchExpression,
        OperationKind.SwitchExpressionArm, OperationKind.PropertySubpattern, OperationKind.UsingDeclaration,
        OperationKind.NegatedPattern, OperationKind.BinaryPattern, OperationKind.TypePattern,
        OperationKind.RelationalPattern, OperationKind.With, OperationKind.InterpolatedStringHandlerCreation,
        OperationKind.InterpolatedStringAddition, OperationKind.InterpolatedStringAppendLiteral,
        OperationKind.InterpolatedStringAppendFormatted, OperationKind.InterpolatedStringHandlerArgumentPlaceholder,
        OperationKind.FunctionPointerInvocation, OperationKind.ListPattern, OperationKind.SlicePattern,
        OperationKind.ImplicitIndexerReference, OperationKind.Utf8String, OperationKind.Attribute,
        OperationKind.InlineArrayAccess, OperationKind.CollectionExpression, OperationKind.Spread,
        OperationKind.CollectionExpressionElementsPlaceholder,
    ]);

    /// <summary>The kinds not searched, each with the ledger code it gets when it occurs.</summary>
    public static FrozenDictionary<OperationKind, string> Excluded { get; } = new Dictionary<OperationKind, string> {
        // The compiler states no public operation for the construct, so it may apply conversions nothing here can see.
        [OperationKind.None] = "no-operation",
        // Source that does not bind.
        [OperationKind.Invalid] = "invalid",
        [OperationKind.InterpolatedStringAppendInvalid] = "invalid",
        // CollectionElementInitializer, superseded by Invocation: naming it is a compile error, and no compiler produces it.
        [(OperationKind)52] = "obsolete",
        // Visual Basic only.
        [OperationKind.Stop] = "visual-basic",
        [OperationKind.End] = "visual-basic",
        [OperationKind.RaiseEvent] = "visual-basic",
        [OperationKind.ReDim] = "visual-basic",
        [OperationKind.ReDimClause] = "visual-basic",
        // Only in a control flow graph, never in the operation tree.
        [OperationKind.FlowCapture] = "flow-graph",
        [OperationKind.FlowCaptureReference] = "flow-graph",
        [OperationKind.IsNull] = "flow-graph",
        [OperationKind.CaughtException] = "flow-graph",
        [OperationKind.StaticLocalInitializationSemaphore] = "flow-graph",
        [OperationKind.FlowAnonymousFunction] = "flow-graph",
    }.ToFrozenDictionary();

    /// <summary>The ledger code of a kind that is not walked, or null when it is.</summary>
    public static string? ExclusionOf(OperationKind kind) =>
        Walked.Contains(kind) ? null : Excluded.GetValueOrDefault(kind, "unknown-operation");
}
