using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.Extensions.Ingestion;

namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>The request's named options, checked before any document is read.</summary>
internal sealed record CompilationSettings(
    CSharpParseOptions Parse, NullableContextOptions Nullable, string GlobalUsings, bool IncludeExplicit, OutputKind? OutputKind) {
    public static CompilationSettings Read(SourcePackageRequest request) {
        var language = LanguageVersion.Preview;
        var nullable = NullableContextOptions.Enable;
        var (symbols, usings, includeExplicit, output) = (Array.Empty<string>(), "", false, (OutputKind?)null);
        foreach (var (name, value) in request.Options) {
            switch (name) {
                case RoslynCSharpFrontEnd.LangVersionOption:
                    if (!LanguageVersionFacts.TryParse(value, out language))
                        throw Invalid();
                    break;
                case RoslynCSharpFrontEnd.DefineConstantsOption:
                    symbols = Split(value, ';', ',');
                    break;
                case RoslynCSharpFrontEnd.NullableOption:
                    nullable = value.ToLowerInvariant() switch {
                        "enable" => NullableContextOptions.Enable,
                        "disable" => NullableContextOptions.Disable,
                        "warnings" => NullableContextOptions.Warnings,
                        "annotations" => NullableContextOptions.Annotations,
                        _ => throw Invalid(),
                    };
                    break;
                case RoslynCSharpFrontEnd.GlobalUsingsOption:
                    usings = string.Concat(Split(value, ';').Select(static directive => $"global using {directive};\n"));
                    break;
                case RoslynCSharpFrontEnd.IncludeExplicitOption:
                    if (!bool.TryParse(value, out includeExplicit))
                        throw Invalid();
                    break;
                case RoslynCSharpFrontEnd.OutputKindOption:
                    output = value.ToLowerInvariant() switch {
                        "exe" => Microsoft.CodeAnalysis.OutputKind.ConsoleApplication,
                        "library" => Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary,
                        _ => throw Invalid(),
                    };
                    break;
                default:
                    throw new ArgumentException($"C# has no option '{name}'.", nameof(request));
            }

            ArgumentException Invalid() => new($"'{value}' is not a value of the option '{name}'.", nameof(request));
        }
        return new(new CSharpParseOptions(language, preprocessorSymbols: symbols), nullable, usings, includeExplicit, output);
    }

    private static string[] Split(string value, params char[] separators) =>
        value.Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
