using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>
/// Counts a document's syntax nesting depth iteratively before Roslyn binds it. The compiler recurses once per
/// statement, type and expression nesting level, and its remaining-stack probe does not reliably fire before a
/// 512 KB worker stack overflows on macOS, so documents past this bound are refused with a <c>too-complex</c>
/// ledger entry instead of letting the host abort inside a worker thread.
/// </summary>
internal static class RoslynSyntaxDepth {
    internal const int MaxDepth = 512;

    public static bool ExceedsLimit(SyntaxNode root, CancellationToken cancellationToken = default) {
        var pending = new Stack<(SyntaxNode Node, int Depth)>();
        pending.Push((root, 1));
        while (pending.TryPop(out var item)) {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.Depth > MaxDepth)
                return true;
            foreach (var child in item.Node.ChildNodes()) {
                // Roslyn parses a left-associative binary expression as a spine and binds it without one frame per
                // term; keep those chains flat so a long sum is not mistaken for control-flow nesting.
                // A fluent call chain wraps each link in an invocation over a member access. Counting both wrapper
                // levels doubles the nesting of a chain that binds one link at a time (DslGrammar's table builder),
                // so the invocation wrapper stays at its member access's level and each link still costs one.
                var increment = item.Node is BinaryExpressionSyntax && child is BinaryExpressionSyntax
                    || item.Node is InvocationExpressionSyntax && child is MemberAccessExpressionSyntax ? 0 : 1;
                pending.Push((child, item.Depth + increment));
            }
        }
        return false;
    }
}
