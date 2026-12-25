using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

using Poly.Extensions.Ingestion;

namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>
/// Copies the span of a compiler location into the package's own one-based, end-exclusive coordinates, ignoring
/// <c>#line</c> directives that name files the package may not hold.
/// </summary>
internal static class RoslynSourceSpan {
    public static SourceSpan Of(string document, Location location) {
        var span = location.GetLineSpan();
        return new(document, span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1,
            span.EndLinePosition.Line + 1, span.EndLinePosition.Character + 1);
    }
}

/// <summary>
/// The narrow coverage ledger over the compiler's operations, kept after the conversion walker was removed: it states
/// each excluded operation kind, invalid conversion operation and error-typed conversion site, and counts the members
/// the document declares. It publishes no conversion fact; conversion facts come only from the shared analysis pass
/// over the lowered tree.
/// </summary>
internal sealed class RoslynCoverage(string document, SemanticModel model) {
    private readonly HashSet<IOperation> _visited = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<(string? Member, string Construct, string Code)> _uncovered = [];
    private string? _member;

    public List<CoverageLedgerEntry> Ledger { get; } = [];
    public HashSet<string> Members { get; } = new(StringComparer.Ordinal);

    public void Walk(CancellationToken cancellationToken) {
        foreach (var node in model.SyntaxTree.GetRoot(cancellationToken).DescendantNodesAndSelf()) {
            cancellationToken.ThrowIfCancellationRequested();
            IOperation? operation;
            try {
                operation = model.GetOperation(node, cancellationToken);
            }
            catch (InsufficientExecutionStackException) {
                _member = Enter(node);
                NotWalked(node, "too-complex");
                continue;
            }
            if (operation is null || _visited.Contains(operation))
                continue;
            while (operation.Parent is { } parent && !_visited.Contains(parent))
                operation = parent;
            _member = Enter(operation.Syntax);
            WalkTree(operation, cancellationToken);
        }
    }

    private string? Enter(SyntaxNode node) {
        var member = CSharpSpelling.MemberOf(node, model);
        if (member is not null)
            Members.Add(member);
        return member;
    }

    private void WalkTree(IOperation root, CancellationToken cancellationToken) {
        var pending = new Stack<IOperation>([root]);
        while (pending.TryPop(out var operation)) {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_visited.Add(operation))
                continue;
            if (OperationCoverage.ExclusionOf(operation.Kind) is { } exclusion
                && !(operation.Kind is OperationKind.None && (IsStackAlloc(operation.Syntax) || IsInNameOf(operation))))
                NotWalked(operation.Syntax, exclusion);
            CheckConversionCoverage(operation);
            foreach (var child in operation.ChildOperations)
                pending.Push(child);
        }
    }

    private void CheckConversionCoverage(IOperation operation) {
        if (operation is not IConversionOperation conversion)
            return;
        var target = conversion.Type;
        var source = conversion.Operand.Type;
        if (HasError(target) || HasError(source)) {
            NotWalked(operation.Syntax, target is null ? "unknown-target" : "error-type");
            return;
        }
        if (!conversion.GetConversion().Exists)
            NotWalked(operation.Syntax, "no-conversion");
    }

    private static bool IsStackAlloc(SyntaxNode syntax) =>
        syntax is StackAllocArrayCreationExpressionSyntax or ImplicitStackAllocArrayCreationExpressionSyntax;

    private static bool IsInNameOf(IOperation operation) {
        for (var parent = operation.Parent; parent is not null; parent = parent.Parent) {
            if (parent is INameOfOperation)
                return true;
        }
        return false;
    }

    private static bool HasError(ITypeSymbol? type) => type switch {
        null => false,
        { TypeKind: TypeKind.Error } => true,
        IArrayTypeSymbol array => HasError(array.ElementType),
        IPointerTypeSymbol pointer => HasError(pointer.PointedAtType),
        INamedTypeSymbol named => named.TypeArguments.Any(HasError) || HasError(named.ContainingType),
        _ => false,
    };

    private void NotWalked(SyntaxNode syntax, string code) {
        var construct = syntax.Kind().ToString();
        if (_uncovered.Add((_member, construct, code)))
            Ledger.Add(new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, construct, code, document,
                RoslynSourceSpan.Of(document, syntax.GetLocation()), _member));
    }
}
