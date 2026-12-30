using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.Extensions.CSharp;

/// <summary>C# source code generator. Produces readable C# code from analyzed
/// AST nodes through the grammar-backed <see cref="CSharpWriter"/>.</summary>
/// <remarks>This is a thin compatibility façade: the implementation is the
/// Poly.Grammar C# language surface (<see cref="CSharpLanguage"/>), where the
/// pattern table drives both printing and reading. New call sites should use
/// <see cref="CSharpLanguage"/> directly.
///
/// The generated code uses modern C# features (nullable enable, switch
/// expressions, pattern matching) and is formatted with standard indentation.
/// <para><b>Round-trip invariant:</b> the writer is the inverse of the reader for every
/// node the language accepts; throwing away semantics on print or inventing a shape the
/// reader cannot read is a language bug. The conversion-boundary suites compile the
/// printed output with Roslyn and compare its values with the interpreter's on the same
/// source.</para></remarks>
public sealed class CSharpGenerator {
    private readonly CSharpWriter _writer;

    /// <summary>Creates a generator without analysis metadata. Some type-aware
    /// features (e.g. resolved member names) may be unavailable.</summary>
    public CSharpGenerator() => _writer = new CSharpWriter();

    /// <summary>Creates a generator with semantic analysis results for
    /// type-aware code generation.</summary>
    /// <param name="analysisResult">The semantic analysis result.</param>
    public CSharpGenerator(AnalysisResult analysisResult) => _writer = new CSharpWriter(analysisResult);

    /// <summary>Generates C# source code for a single AST node.</summary>
    /// <param name="node">The node to generate (expression, statement, block,
    /// or type definition).</param>
    /// <returns>Formatted C# source code.</returns>
    public string Generate(Node node) => _writer.Write(node);

    /// <summary>Generates C# source code for a single expression node, without a
    /// statement wrapper or terminator.</summary>
    /// <param name="node">The expression node to generate.</param>
    /// <returns>The C# expression text.</returns>
    public string GenerateExpression(Node node) => _writer.WriteExpression(node);

    /// <summary>Generates C# source code for a complete compilation unit: an
    /// auto-generated banner, one nullable directive, and System-first usings.</summary>
    /// <param name="unit">The compilation unit to generate.</param>
    /// <returns>Formatted C# source code.</returns>
    public string Generate(CompilationUnitNode unit) => _writer.Write(unit);

    /// <summary>Generates C# source code for a collection of type definitions.</summary>
    /// <param name="typeDefs">The type definitions to emit.</param>
    /// <returns>Formatted C# source code with nullable enabled.</returns>
    public string Generate(IReadOnlyList<TypeDefinitionNode> typeDefs) => _writer.Write(typeDefs);

    /// <summary>Generates C# source code for type definitions preceded by
    /// optional test statements (e.g. usage examples or setup code).</summary>
    /// <param name="typeDefs">The type definitions to emit.</param>
    /// <param name="testStatements">Optional statements to emit before the
    /// type definitions (typically usage or setup code).</param>
    /// <returns>Formatted C# source code.</returns>
    public string Generate(IReadOnlyList<TypeDefinitionNode> typeDefs, IReadOnlyList<Node>? testStatements) =>
        _writer.Write(typeDefs, testStatements);
}