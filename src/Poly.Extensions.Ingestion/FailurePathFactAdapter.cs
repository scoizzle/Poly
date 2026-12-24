using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Extensions.Ingestion;

/// <summary>The bridge from the shared failure-path analysis metadata to the persisted fact.</summary>
public static class FailurePathFactAdapter {
    /// <summary>Maps one shared finding to a fact. The front end supplies the language, the package document
    /// span and the enclosing member, because the metadata names no package path.</summary>
    public static FailurePathFact From(
        FailurePathMetadata metadata, string language, SourceSpan span, string? member = null) {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(span);
        return new FailurePathFact(
            language, span, member, metadata.Kind, metadata.Site, metadata.Category, metadata.Handler,
            metadata.Propagation, metadata.Crossing, metadata.Traits, metadata.Code, metadata.Severity,
            metadata.Message, metadata.Transaction);
    }
}
