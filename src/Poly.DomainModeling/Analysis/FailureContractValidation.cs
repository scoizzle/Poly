using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Analysis;

/// <summary>Shared validation for modeled view/route failure mappings.</summary>
internal static class FailureContractValidation {
    private const int MinFailureStatus = 400;
    private const int MaxFailureStatus = 599;

    public static void Validate(
        AnalysisContext context,
        Poly.AbstractSyntax.Node location,
        IReadOnlyList<FailureContractEntry>? entries,
        string owner,
        string diagnosticCode,
        Func<string, bool>? isKnownCode = null,
        string? unknownCodeMessage = null,
        IReadOnlyDictionary<string, string>? operationAliases = null) {
        if (entries is null || entries.Count == 0)
            return;
        var codes = new HashSet<string>(StringComparer.Ordinal);
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries) {
            if (!IsValidCode(entry.Code)) {
                context.ReportError(location,
                    unknownCodeMessage
                    ?? $"{owner} failure mapping code '{entry.Code}' must be a canonical failure kind name or a dotted model-derived code.",
                    diagnosticCode);
            }
            else if (isKnownCode is not null && !isKnownCode(entry.Code)) {
                context.ReportError(location,
                    unknownCodeMessage
                    ?? $"{owner} failure mapping code '{entry.Code}' is not a failure this operation can produce.",
                    diagnosticCode);
            }
            if (!codes.Add(entry.Code)) {
                context.ReportError(location,
                    $"{owner} declares failure mapping '{entry.Code}' more than once.",
                    diagnosticCode);
            }
            if (entry.Status is { } status && (status < MinFailureStatus || status > MaxFailureStatus)) {
                context.ReportError(location,
                    $"{owner} failure mapping '{entry.Code}' status {status} is outside the supported HTTP error range {MinFailureStatus}-{MaxFailureStatus}.",
                    diagnosticCode);
            }
            if (entry.Alias is { } alias) {
                if (string.IsNullOrWhiteSpace(alias)) {
                    context.ReportError(location,
                        $"{owner} failure mapping '{entry.Code}' alias must not be blank.",
                        diagnosticCode);
                }
                else {
                    if (!aliases.Add(alias)) {
                        context.ReportError(location,
                            $"{owner} declares failure alias '{alias}' more than once.",
                            diagnosticCode);
                    }
                    if (operationAliases is not null
                        && operationAliases.TryGetValue(alias, out var existingCode)
                        && !string.Equals(existingCode, entry.Code, StringComparison.Ordinal)) {
                        context.ReportError(location,
                            $"{owner} declares failure alias '{alias}' for '{entry.Code}', which is already declared for '{existingCode}'.",
                            diagnosticCode);
                    }
                    if (isKnownCode is not null && isKnownCode(alias)) {
                        context.ReportError(location,
                            $"{owner} failure mapping alias '{alias}' duplicates a canonical failure code.",
                            diagnosticCode);
                    }
                }
            }
        }
    }

    public static bool IsKindCode(string code) =>
        Enum.TryParse<FailureKind>(code, ignoreCase: false, out var kind)
        && Enum.IsDefined(kind)
        && string.Equals(kind.ToString(), code, StringComparison.Ordinal);

    public static bool IsValidCode(string? code) {
        if (string.IsNullOrWhiteSpace(code))
            return false;
        var segments = code.Split('.');
        if (segments.Length == 1)
            return IsKindCode(segments[0]);
        if (segments.Length < 3)
            return false;
        foreach (var segment in segments) {
            if (segment.Length == 0 || !(char.IsLetter(segment[0]) || segment[0] == '_'))
                return false;
            for (var i = 1; i < segment.Length; i++) {
                if (!char.IsLetterOrDigit(segment[i]) && segment[i] != '_')
                    return false;
            }
        }
        return true;
    }
}
