using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Language;

namespace Poly.DomainModeling.Queries;

/// <summary>
/// What a document export reads besides the <see cref="Domain"/>: the <see cref="DomainSession"/> whose
/// print tables spell library expressions (temporal <c>Now</c>, <c>Today - 3 Days</c>) and the
/// <see cref="AnalysisResult"/> of the same compilation. A field-free record, so equality and
/// <c>with</c> copy only these three values; an exporter builds one printer per call from
/// <see cref="TryCreatePrinter"/>. With no <see cref="Session"/> the session is
/// <see cref="RuntimeAnalysisCache.Session"/> for the domain, resolved only when an expression is printed.
/// </summary>
/// <param name="Domain">The domain to export.</param>
/// <param name="Session">The session that prints expressions; null resolves it from the domain.</param>
/// <param name="Analysis">The analysis of the same compilation. Unread until D-04 (the published create rule).</param>
public sealed record DomainExportContext(
    Domain Domain,
    DomainSession? Session = null,
    AnalysisResult? Analysis = null) {
    internal PrinterOutcome TryCreatePrinter() {
        if (Session is { } session)
            return new ReadyPrinter(new DomainDslPrinter(session));
        // The lazy session load reports an unloadable extension by throwing; ask the failure-returning load
        // first, so the export can name the policy instead of catching. A loadable set resolves the same
        // cached session as before.
        switch (LibrarySelection.TryLoad(Domain.Extensions, SessionOptions.Bare(LibraryCatalog.Core))) {
            case SessionLoadFailure failure:
                return new PrinterLoadFailure(failure.Error);
            case DomainSession:
                return new ReadyPrinter(new DomainDslPrinter(RuntimeAnalysisCache.Session(Domain)));
        }
        throw new UnreachableException("Unreachable session load outcome.");
    }
}

/// <summary>
/// A lazily resolved printer, or the failure its session load reported. The lazy value never throws for an
/// unloadable extension, so a caller reads the failure case instead of catching it.
/// </summary>
internal union PrinterOutcome(ReadyPrinter, PrinterLoadFailure);

/// <summary>A printer built from the export's session.</summary>
internal sealed record ReadyPrinter(DomainDslPrinter Printer);

/// <summary>The session-load failure a printer could not be built past.</summary>
internal sealed record PrinterLoadFailure(Exception Error);