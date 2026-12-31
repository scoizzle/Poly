using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;

namespace Poly.Extensions.Product;

/// <summary>
/// Resolves the canonical code, HTTP status and public alias for modeled view not-found failures.
/// The view's <c>notFoundNull</c> declaration establishes the canonical
/// <c>{Domain}.{View}.NotFound</c> code at 404 with its optional alias; an explicit failure mapping
/// for that same canonical code may override the alias or status, and both the HTTP contract and
/// generated host read this one resolution.
/// </summary>
public static class ModeledFailureContract {
    /// <summary>The canonical model-derived not-found code of <paramref name="view"/>.</summary>
    public static string ViewNotFoundCode(Domain domain, DomainView view) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(view);
        return FailureCodes.ViewNotFound(domain.Name, view.Name);
    }

    /// <summary>The resolved status and optional alias for <paramref name="view"/>'s not-found failure.</summary>
    public static (int Status, string? Alias) ViewNotFound(Domain domain, DomainView view) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(view);
        var status = 404;
        var alias = view.NotFoundNullAlias;
        var code = ViewNotFoundCode(domain, view);
        if (view.Failures is not null) {
            foreach (var entry in view.Failures) {
                if (!string.Equals(entry.Code, code, StringComparison.Ordinal))
                    continue;
                status = entry.Status ?? status;
                alias = entry.Alias ?? alias;
            }
        }
        return (status, alias);
    }

    /// <summary>The resolved status and optional alias for a routed action's response-view not-found failure.</summary>
    public static (int Status, string? Alias) ViewNotFound(
        Domain domain,
        DomainView view,
        IReadOnlyList<FailureContractEntry>? routeFailures) {
        var resolved = ViewNotFound(domain, view);
        if (routeFailures is null)
            return resolved;
        var code = ViewNotFoundCode(domain, view);
        foreach (var entry in routeFailures) {
            if (!string.Equals(entry.Code, code, StringComparison.Ordinal))
                continue;
            resolved = (entry.Status ?? resolved.Status, entry.Alias ?? resolved.Alias);
        }
        return resolved;
    }
}
