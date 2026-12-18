using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.Grammar;

namespace Poly.Extensions.Dsl;

/// <summary>The built-in <c>.poly</c> text front end: parses/prints the DSL and implements <see cref="IFrontEnd"/>.</summary>
public sealed class DslFrontEnd : IFrontEnd {
    /// <summary>The shared stateless front-end instance.</summary>
    public static DslFrontEnd Instance { get; } = new();

    public string Id => "dsl";

    private sealed record Payload(DslSyntaxTree Tree, Lazy<DslOutline> Outline);

    public FrontEndDocumentResult ParseHeader(string text) {
        ArgumentNullException.ThrowIfNull(text);
        DslSyntaxTree tree;
        switch (DslSyntaxTree.TryParse(text)) {
            case ParseFailure failure:
                if (TryReadDuplicateHeader(text) is not { } tolerant)
                    return new FrontEndFailure(failure.Error);
                tree = tolerant;
                break;
            case DslSyntaxTree parsed:
                tree = parsed;
                break;
            default:
                throw new InvalidOperationException("Unreachable parse outcome.");
        }

        var useTokens = new List<FrontEndUse>(tree.Uses.Count);
        for (var i = 2; DslSyntaxTree.TryReadUse(tree.Tokens, i, out var id, out var version, out var next); i = next) {
            var idToken = tree.Tokens[i + 1];
            useTokens.Add(new FrontEndUse(id, version, idToken.Start, idToken.Length));
        }
        return new FrontEndDocument(
            tree.Name,
            tree.Uses,
            tree.UsesVersions,
            useTokens,
            new Payload(tree, new Lazy<DslOutline>(() => DslOutline.Build(text))));
    }

    public FrontEndResolveResult Resolve(
        FrontEndDocument document,
        IReadOnlyList<string> uses,
        IReadOnlyList<string?> versions,
        DomainSession session) {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(uses);
        ArgumentNullException.ThrowIfNull(versions);
        ArgumentNullException.ThrowIfNull(session);
        var payload = (Payload)document.Payload!;
        var selected = payload.Tree with { Uses = uses, UsesVersions = versions };
        return new DomainResolver(selected, session).TryResolve() switch {
            DomainChanges changes => new FrontEndChanges(changes.Items),
            ParseFailure failure => new FrontEndFailure(failure.Error),
            _ => throw new InvalidOperationException("Unreachable resolve outcome."),
        };
    }

    public FrontEndLocation? Locate(FrontEndDocument document, string text, string elementPath) {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(elementPath);
        var payload = (Payload)document.Payload!;
        return payload.Outline.Value.Locate(elementPath) is { } node
            ? new FrontEndLocation(node.StartOffset, node.Name.Length, node.Name)
            : null;
    }

    /// <summary>
    /// Tolerant header read for a duplicate <c>uses</c> id: the compiler reports the duplicate at the
    /// second id (DSL0003) instead of stopping the header parse. Returns null when the failure was not
    /// a duplicate header (the original failure stands).
    /// </summary>
    private static DslSyntaxTree? TryReadDuplicateHeader(string text) {
        if (DslTokenReader.TryReadAll(text) is not TokenList { Tokens: var tokens })
            return null;
        if (tokens.Count < 2 || tokens[0].Kind != DslTokenKind.Domain || tokens[1].Kind != DslTokenKind.Identifier)
            return null;
        var uses = new List<string>();
        var versions = new List<string?>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var duplicate = false;
        var i = 2;
        while (DslSyntaxTree.TryReadUse(tokens, i, out var id, out var version, out var next)) {
            if (!seen.Add(id))
                duplicate = true;
            uses.Add(id);
            versions.Add(version);
            i = next;
        }
        if (!duplicate)
            return null;
        return new DslSyntaxTree(tokens[1].Name(), uses, tokens) {
            UsesVersions = versions,
            HeaderEnd = i,
        };
    }
}

/// <summary>Session loading convenience for a parsed DSL tree; the neutral <see cref="LibrarySelection"/> overloads take ids.</summary>
public static class DslLibrarySelection {
    /// <summary>Loads the libraries selection chooses for the tree's <c>uses</c>.</summary>
    public static DomainSession Load(DslSyntaxTree tree, SessionOptions options) {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(options);
        return LibrarySelection.Load(LibrarySelection.Resolve(tree.Uses, options), options);
    }
}
