namespace Poly.Extensions.Dsl;

/// <summary>
/// Restores <c>internal</c> as an ordinary member/expression name: the scanner lexes it as
/// <see cref="DslTokenKind.Internal"/> so the visibility slot can match it, and this pass turns every
/// other occurrence back into an <see cref="DslTokenKind.Identifier"/> — the token it was before
/// <c>internal</c> became a visibility keyword. Visibility slots stay <see cref="DslTokenKind.Internal"/>:
/// the post-colon mark before a declaration kind (<c>Name: internal entity</c>, <c>Pay: internal action</c>)
/// and the <c>contract internal</c> source kind.
/// </summary>
internal static class DslNameTokens {
    internal static IReadOnlyList<DslToken> Normalize(IReadOnlyList<DslToken> tokens) {
        var needsChange = false;
        for (var i = 0; i < tokens.Count; i++) {
            if (tokens[i].Kind == DslTokenKind.Internal && !InVisibilitySlot(tokens, i)) {
                needsChange = true;
                break;
            }
        }
        if (!needsChange)
            return tokens;

        var normalized = new List<DslToken>(tokens.Count);
        for (var i = 0; i < tokens.Count; i++) {
            var token = tokens[i];
            normalized.Add(token.Kind == DslTokenKind.Internal && !InVisibilitySlot(tokens, i)
                ? token with { Kind = DslTokenKind.Identifier }
                : token);
        }
        return normalized;
    }

    internal static List<DslToken> Normalize(List<DslToken> tokens) {
        for (var i = 0; i < tokens.Count; i++) {
            if (tokens[i].Kind == DslTokenKind.Internal && !InVisibilitySlot(tokens, i))
                tokens[i] = tokens[i] with { Kind = DslTokenKind.Identifier };
        }
        return tokens;
    }

    private static bool InVisibilitySlot(IReadOnlyList<DslToken> tokens, int index) {
        if (index == 0)
            return false;
        var token = tokens[index];
        var previous = tokens[index - 1];

        // `Name: contract internal source version` — the contract source kind, not a declaration mark.
        if (previous.Kind == DslTokenKind.Identifier
            && previous.TextEquals("contract")
            && index >= 2
            && tokens[index - 2].Kind == DslTokenKind.Colon)
            return true;

        if (previous.Kind != DslTokenKind.Colon)
            return false;

        // `Name: internal action` (entity-level and stage actions).
        var next = index + 1 < tokens.Count ? tokens[index + 1] : default;
        if (next.Kind == DslTokenKind.Action)
            return true;

        // `Name: internal entity|value|enum|view|hub|port|seed|function` and `<Name>: internal <Type>`.
        // The mark sits on the same line as the kind; a name holding a type called `internal`
        // (`X: internal` followed by the next declaration) is not a mark.
        if (index + 1 >= tokens.Count || next.Line != token.Line)
            return false;
        if (next.Kind is DslTokenKind.Entity or DslTokenKind.Enum
            or DslTokenKind.Text or DslTokenKind.NumberType or DslTokenKind.BooleanType)
            return true;
        if (next.Kind != DslTokenKind.Identifier)
            return false;
        return index + 2 >= tokens.Count || tokens[index + 2].Kind != DslTokenKind.Colon;
    }
}
