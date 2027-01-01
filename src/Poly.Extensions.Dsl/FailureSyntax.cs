using Poly.DomainModeling.Ontology;
using Poly.Grammar;

using TokenKind = Poly.Extensions.Dsl.DslTokenKind;

namespace Poly.Extensions.Dsl;

// DomainResolver (Failures) — modeled failure mappings: canonical #1835 code, optional HTTP status override and alias.

public sealed partial class DomainResolver {
    private const int MinFailureStatus = 400;
    private const int MaxFailureStatus = 599;

    /// <summary>
    /// <c>failure &lt;code&gt; [status &lt;http-status&gt;] [alias "&lt;public-code&gt;"]</c> inside a view or
    /// routed action body. The code is the canonical model-derived failure code (dotted) or a
    /// kind-level failure code (one segment).
    /// </summary>
    private FailureContractEntry ParseFailureContractEntry() {
        Advance(); // 'failure'
        var code = ParseFailureCode();
        int? status = null;
        string? alias = null;
        while (Current.Kind == TokenKind.Identifier) {
            if (Peek(1).Kind == TokenKind.Colon)
                break;
            if (Current.TextEquals("status")) {
                var statusToken = Current;
                Advance();
                if (status is not null)
                    throw Error("Failure mapping declares more than one status.");
                if (Current.Kind != TokenKind.Number
                    || !int.TryParse(Current.Span, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var parsed)) {
                    throw Error($"Expected an HTTP status number after 'status', got '{Shown(Current)}'");
                }
                if (parsed < MinFailureStatus || parsed > MaxFailureStatus) {
                    throw GrammarError.Error(
                        $"Failure status {parsed} is outside the supported HTTP error range {MinFailureStatus}-{MaxFailureStatus}.",
                        statusToken.Line, statusToken.Col);
                }
                status = parsed;
                Advance();
                continue;
            }
            if (Current.TextEquals("alias")) {
                Advance();
                if (alias is not null)
                    throw Error("Failure mapping declares more than one alias.");
                if (Current.Kind != TokenKind.StringLiteral)
                    throw Error($"Expected a quoted failure alias after 'alias', got '{Shown(Current)}'");
                alias = Current.Unescape();
                if (string.IsNullOrWhiteSpace(alias))
                    throw Error("Failure alias must not be blank.");
                Advance();
                continue;
            }
            break;
        }
        MessageTemplate? message = null;
        if (IsMessageTailStartAt(0)) {
            if (Peek(1).Kind != TokenKind.StringLiteral)
                throw GrammarError.Error(
                    "A failure mapping overrides the message with a template, 'or \"…\"', not a catalog reference.",
                    Peek(1).Line, Peek(1).Col);
            message = TryParseMessageTail()!.Template;
        }
        return new FailureContractEntry(code, status, alias, message);
    }

    private string ParseFailureCode() {
        var segments = new List<string>();
        segments.Add(ExpectFailureCodeSegment());
        while (Current.Kind == TokenKind.Dot) {
            Advance();
            segments.Add(ExpectFailureCodeSegment());
        }
        return string.Join('.', segments);
    }

    private string ExpectFailureCodeSegment() {
        if (Current.Kind is TokenKind.EndOfFile or TokenKind.Number or TokenKind.StringLiteral
            || Current.Span.IsEmpty || !(char.IsLetter(Current.Span[0]) || Current.Span[0] == '_')) {
            throw Error($"Expected a failure code after 'failure', got '{Shown(Current)}'");
        }
        for (var i = 1; i < Current.Span.Length; i++) {
            var character = Current.Span[i];
            if (!char.IsLetterOrDigit(character) && character != '_')
                throw Error($"Failure code segment '{Current.Span}' is not a valid identifier.");
        }
        var segment = Current.Span.ToString();
        Advance();
        return segment;
    }
}
