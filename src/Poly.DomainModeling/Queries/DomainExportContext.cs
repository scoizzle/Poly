using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Queries;

/// <summary>
/// What a document export reads besides the <see cref="Domain"/>: the <see cref="DomainSession"/> whose
/// meaning decides whether library expressions print (temporal <c>Now</c>, <c>Today - 3 Days</c>) and the
/// <see cref="AnalysisResult"/> of the same compilation. A field-free record, so equality and
/// <c>with</c> copy only these three values; an exporter builds one printer per call from
/// <see cref="TryCreatePrinter"/>. With no <see cref="Session"/> the session is
/// <see cref="RuntimeAnalysisCache.Session"/> for the domain, resolved only when an expression is printed.
/// </summary>
/// <param name="Domain">The domain to export.</param>
/// <param name="Session">The session whose expression forms decide printing; null resolves it from the domain.</param>
/// <param name="Analysis">The analysis of the same compilation. Unread until D-04 (the published create rule).</param>
public sealed record DomainExportContext(
    Domain Domain,
    DomainSession? Session = null,
    AnalysisResult? Analysis = null) {
    internal PrinterOutcome TryCreatePrinter() {
        if (Session is { } session)
            return new ReadyPrinter(AllowsTemporal(session));
        // The lazy session load reports an unloadable extension by throwing; ask the failure-returning load
        // first, so the export can name the policy instead of catching. A loadable set resolves the same
        // cached session as before.
        switch (LibrarySelection.TryLoad(Domain.Extensions, SessionOptions.Bare(LibraryCatalog.Core))) {
            case SessionLoadFailure failure:
                return new PrinterLoadFailure(failure.Error);
            case DomainSession:
                return new ReadyPrinter(AllowsTemporal(RuntimeAnalysisCache.Session(Domain)));
        }
        throw new InvalidOperationException("Unreachable session load outcome.");
    }

    private static bool AllowsTemporal(DomainSession session) =>
        session.ExpressionForms.TryRewriteIdent("Now", out _)
        || session.ExpressionForms.TryRewriteIdent("Today", out _);
}

/// <summary>
/// A resolved expression printer, or the failure its session load reported. The lazy value never throws
/// for an unloadable extension, so a caller reads the failure case instead of catching it.
/// </summary>
internal union PrinterOutcome(ReadyPrinter, PrinterLoadFailure);

/// <summary>A printer bound to the export's session (neutral structural printer with the library spelling gate).</summary>
internal sealed record ReadyPrinter(bool AllowTemporal);

/// <summary>The session-load failure a printer could not be built past.</summary>
internal sealed record PrinterLoadFailure(Exception Error);
