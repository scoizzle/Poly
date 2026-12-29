using System.Text.Json;

using Poly.Hosting.Conversions;
using Poly.Mcp;

namespace Poly.Hosting.Review;

/// <summary>Answers <c>poly_impact</c> with the <c>poly refs</c> query inside a <see cref="CodeRoot"/>, reusing loaded workspace state.</summary>
internal sealed class ImpactTool(ImpactQueries queries) {
    internal async Task<ImpactAnswer> AnswerAsync(ImpactRequest request, CancellationToken cancellationToken) {
        try {
            var result = await queries.RunAsync(new ImpactQueryRequest(
                request.Symbol, request.Path, request.Framework, request.References, request.LangVersion, request.Defines,
                request.Callers), cancellationToken);
            using var document = JsonDocument.Parse(ImpactReport.Json(result));
            return new ImpactAnswer(document.RootElement.Clone(), ImpactReport.Text(result));
        }
        catch (PathRefusedException ex) {
            throw new ImpactRefusedException("PATH_REFUSED", ex.Message);
        }
        catch (PackageInputException ex) {
            throw new ImpactRefusedException("INVALID_ARGUMENT", ex.Message);
        }
    }
}
