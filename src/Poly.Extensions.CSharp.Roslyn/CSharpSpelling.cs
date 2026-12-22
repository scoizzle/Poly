using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>How a fact spells types and members: qualified C#, with no assembly name and no reference nullability.</summary>
internal static class CSharpSpelling {
    public static SymbolDisplayFormat ClrType { get; } = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters);

    public static SymbolDisplayFormat Type { get; } =
        ClrType.WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    private static readonly SymbolDisplayFormat Member = Type
        .WithMemberOptions(SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeParameters
            | SymbolDisplayMemberOptions.IncludeExplicitInterface)
        .WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeParamsRefOut);

    /// <summary>The operand's type, or the word for what it is when only its target gives it one.</summary>
    public static string SourceOf(Conversion conversion, IOperation operand, ITypeSymbol? source) =>
        conversion switch {
            { IsDefaultLiteral: true } => "default",
            { IsObjectCreation: true } => "new()",
            { IsCollectionExpression: true } => "collection expression",
            { IsSwitchExpression: true } => "switch expression",
            { IsConditionalExpression: true } => "conditional expression",
            { IsInterpolatedString: true } or { IsInterpolatedStringHandler: true } => "interpolated string",
            { IsThrow: true } => "throw",
            { IsAnonymousFunction: true } => "lambda",
            { IsMethodGroup: true } => "method group",
            _ when source is not null => source.ToDisplayString(Type),
            _ when operand is ITupleOperation => "tuple",
            _ when operand.ConstantValue is { HasValue: true, Value: null } => "null",
            _ => "expression",
        };

    /// <summary>The declaration a node belongs to, never a lambda or a local function; null outside every declaration.</summary>
    public static string? MemberOf(SyntaxNode node, SemanticModel model) {
        for (var current = node; current is not null; current = current.Parent) {
            switch (current) {
                case GlobalStatementSyntax:
                    return EntryPoint((CompilationUnitSyntax)current.Parent!, model);
                case CompilationUnitSyntax unit:
                    return current == node ? EntryPoint(unit, model) : null;
                // On the assembly or the module: no declaration in the document stands for either.
                case AttributeListSyntax { Parent: CompilationUnitSyntax, Target: { } target }:
                    return $"[{target.Identifier.ValueText}]";
            }
            var declaration = current switch {
                VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax } => current,
                BaseFieldDeclarationSyntax field => field.Declaration.Variables.FirstOrDefault(),
                BaseNamespaceDeclarationSyntax => null,
                MemberDeclarationSyntax => current,
                _ => null,
            };
            if (declaration is not null && model.GetDeclaredSymbol(declaration) is { } symbol)
                // Displayed alike, the two parameterless constructors would count as one member.
                return symbol is IMethodSymbol { MethodKind: MethodKind.StaticConstructor }
                    ? $"static {symbol.ToDisplayString(Member)}" : symbol.ToDisplayString(Member);
        }
        return null;
    }

    // The compiler's own display of the entry point is a sentence, not a name.
    private static string? EntryPoint(CompilationUnitSyntax unit, SemanticModel model) =>
        model.GetDeclaredSymbol(unit) is { } entry
            ? $"{entry.ContainingType.ToDisplayString(Type)}.{entry.MetadataName}" : null;
}
