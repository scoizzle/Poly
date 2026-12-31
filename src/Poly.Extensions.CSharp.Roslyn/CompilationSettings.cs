using System.Text.Json;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.Extensions.Ingestion;

namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>The request's named options, checked before any document is read.</summary>
internal sealed record CompilationSettings(
    CSharpParseOptions Parse, NullableContextOptions Nullable, string GlobalUsings, bool IncludeExplicit, OutputKind? OutputKind,
    IReadOnlyList<string> SourceGeneratorAssemblies, IReadOnlyList<string> AdditionalFiles,
    IReadOnlyList<string> ExcludedInputs,
    IReadOnlyList<string> UnsupportedDocuments, string RootNamespace, string AssemblyName,
    IReadOnlyDictionary<string, string> BuildProperties,
    IReadOnlyDictionary<string, ReportDiagnostic> SpecificDiagnosticOptions,
    ReportDiagnostic GeneralDiagnosticOption) {
    internal const string SourceGeneratorsOption = "SourceGenerators";
    internal const string AdditionalFilesOption = "AdditionalFiles";
    internal const string ExcludedInputsOption = "ExcludedInputs";
    internal const string UnsupportedDocumentsOption = "UnsupportedDocuments";
    internal const string RootNamespaceOption = "RootNamespace";
    internal const string AssemblyNameOption = "AssemblyName";
    internal const string BuildPropertiesOption = "BuildProperties";

    public static CompilationSettings Read(SourcePackageRequest request) => Read(request.Options);

    public static CompilationSettings Read(IReadOnlyDictionary<string, string> options) {
        var language = LanguageVersion.Preview;
        var nullable = NullableContextOptions.Enable;
        var (symbols, usings, includeExplicit, output) = (Array.Empty<string>(), "", false, (OutputKind?)null);
        IReadOnlyList<string> generators = [];
        IReadOnlyList<string> additionalFiles = [];
        IReadOnlyList<string> excludedInputs = [];
        IReadOnlyList<string> unsupported = [];
        var rootNamespace = "";
        var assemblyName = "";
        IReadOnlyDictionary<string, string> buildProperties = new Dictionary<string, string>(StringComparer.Ordinal);
        var noWarn = "";
        var warningsAsErrors = "";
        var warningsNotAsErrors = "";
        var treatWarningsAsErrors = false;
        foreach (var (name, value) in options) {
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
                case SourceGeneratorsOption:
                    generators = SplitList(value);
                    break;
                case AdditionalFilesOption:
                    additionalFiles = SplitList(value);
                    break;
                case ExcludedInputsOption:
                    excludedInputs = Split(value, ';');
                    break;
                case UnsupportedDocumentsOption:
                    unsupported = SplitList(value);
                    break;
                case RootNamespaceOption:
                    rootNamespace = value;
                    break;
                case AssemblyNameOption:
                    assemblyName = value;
                    break;
                case BuildPropertiesOption:
                    try {
                        buildProperties = JsonSerializer.Deserialize<Dictionary<string, string>>(value)
                            ?? new Dictionary<string, string>(StringComparer.Ordinal);
                    }
                    catch (JsonException) {
                        throw Invalid();
                    }
                    break;
                case RoslynCSharpFrontEnd.NoWarnOption:
                    noWarn = value;
                    break;
                case RoslynCSharpFrontEnd.WarningsAsErrorsOption:
                    warningsAsErrors = value;
                    break;
                case RoslynCSharpFrontEnd.WarningsNotAsErrorsOption:
                    warningsNotAsErrors = value;
                    break;
                case RoslynCSharpFrontEnd.TreatWarningsAsErrorsOption:
                case RoslynCSharpFrontEnd.WarnAsErrorOption:
                    if (!bool.TryParse(value.Trim(), out var warnAsError))
                        throw Invalid();
                    treatWarningsAsErrors |= warnAsError;
                    break;
                default:
                    throw new ArgumentException($"C# has no option '{name}'.", "request");
            }

            ArgumentException Invalid() => new($"'{value}' is not a value of the option '{name}'.", "request");
        }
        var specificDiagnostics = new Dictionary<string, ReportDiagnostic>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in DiagnosticIds(warningsAsErrors))
            specificDiagnostics[id] = ReportDiagnostic.Error;
        foreach (var id in DiagnosticIds(warningsNotAsErrors))
            specificDiagnostics[id] = ReportDiagnostic.Default;
        // Suppression wins over promotion, as it does in csc.
        foreach (var id in DiagnosticIds(noWarn))
            specificDiagnostics[id] = ReportDiagnostic.Suppress;
        var generalDiagnostic = treatWarningsAsErrors ? ReportDiagnostic.Error : ReportDiagnostic.Default;
        return new(new CSharpParseOptions(language, preprocessorSymbols: symbols), nullable, usings, includeExplicit, output,
            generators, additionalFiles, excludedInputs, unsupported, rootNamespace, assemblyName, buildProperties,
            specificDiagnostics, generalDiagnostic);
    }

    internal CSharpCompilationOptions CompilationOptions(OutputKind outputKind) =>
        new CSharpCompilationOptions(outputKind, allowUnsafe: true, nullableContextOptions: Nullable)
            .WithSpecificDiagnosticOptions(SpecificDiagnosticOptions)
            .WithGeneralDiagnosticOption(GeneralDiagnosticOption);

    // Roslyn's ErrorFacts.NullableWarnings for C# 5.12; csc expands the "nullable" group token in
    // /nowarn and /warnaserror to these IDs.
    private static readonly string[] NullableWarningIds = [
        "CS8597", "CS8600", "CS8601", "CS8602", "CS8603", "CS8604", "CS8605", "CS8607", "CS8608",
        "CS8609", "CS8610", "CS8611", "CS8612", "CS8613", "CS8614", "CS8615", "CS8616", "CS8617",
        "CS8618", "CS8619", "CS8620", "CS8621", "CS8622", "CS8624", "CS8625", "CS8629", "CS8631",
        "CS8633", "CS8634", "CS8643", "CS8644", "CS8645", "CS8655", "CS8667", "CS8670", "CS8714",
        "CS8762", "CS8763", "CS8764", "CS8765", "CS8766", "CS8767", "CS8768", "CS8769", "CS8770",
        "CS8774", "CS8775", "CS8776", "CS8777", "CS8819", "CS8824", "CS8825", "CS8847", "CS9158",
        "CS9159", "CS9264",
    ];

    private static IEnumerable<string> DiagnosticIds(string value) {
        foreach (var token in Split(value, ';', ',')) {
            if (token.Equals("nullable", StringComparison.OrdinalIgnoreCase)) {
                foreach (var id in NullableWarningIds)
                    yield return id;
                continue;
            }
            if (NormalizeDiagnosticId(token) is { } normalized)
                yield return normalized;
        }
    }

    private static string? NormalizeDiagnosticId(string value) {
        var token = value.Trim();
        if (token.Length == 0)
            return null;
        if (token.All(char.IsAsciiDigit))
            return "CS" + token;
        if (token.Length > 2 && token.StartsWith("CS", StringComparison.OrdinalIgnoreCase) && token[2..].All(char.IsAsciiDigit))
            return "CS" + token[2..];
        return token;
    }

    private static string[] Split(string value, params char[] separators) =>
        value.Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string[] SplitList(string value) =>
        value.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
